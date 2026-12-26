//! Specular hit-distance and GPU-synchronous camera capture for DLSS Ray Reconstruction.
//!
//! Captures at `CS_TemporalResolve2_Opaque_FrameStatistics` (`0x71883e40620a567a`) on the Direct queue:
//! - Table 1, record 2 (dword 16): RGBA16F hit-distance texture (red channel = signed world-space metres)
//! - Table 0, record 129 (dword 1032): reflection dimensions CBV (`[f32; 2]` active `[w, h]`)
//! - Table 1, record 19 (dword 152): camera CBV (51 `u32` words: RH rotation `0..16`, projection scale `16, 21`,
//!   transpose inverse `32..48`, world camera position `48..51`)
//!
//! Optionally (`LARP_RR_HIT_SOURCE=prespatial`) captures hit distance from `CS_SpatialFilter_Std`
//! (`0x63381c3250b287fa`), table 1, record 7 (dword 56).
//!
//! All coordinates use Hustler's `CreateCommittedResource3` Enhanced Barriers (`D3D12_BARRIER_LAYOUT_COMMON`).

use std::sync::atomic::{AtomicBool, Ordering::Relaxed};
use std::sync::{Mutex, OnceLock, PoisonError};

use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::*;

use super::compile::{self, STATE_COMMON, STATE_COPY_DEST};
use super::retire;

/// `CS_TemporalResolve2_Opaque_FrameStatistics`.
pub(crate) const RESOLVE_HASH: u64 = 0x7188_3e40_620a_567a;
/// Sibling resolve shader with identical `REFL_CBV`, `CAMERA_CBV`, and `HIT_VIEW` bindings.
pub(crate) const RESOLVE_ALT_HASH: u64 = 0x9a33_a94e_2820_9a2f;
/// `CS_SpatialFilter_Std`.
pub(crate) const SPATIAL_HASH: u64 = 0x6338_1c32_50b2_87fa;
/// Reflection pre-resolve/pack passes active under full-res / spatial-bypass paths
/// that bind `REFL_CBV (0, 129)` and `HIT_VIEW (1, 2)` (signed world-space hit distance).
pub(crate) const HIT_PASS_HASHES: [u64; 3] = [
    0x1069_ceb5_74bc_92ca,
    0x441c_0b39_40dd_fa2d,
    0x3499_2f2b_65a7_89a5,
];
/// Reflection trace/lighting compute shaders binding `CAMERA_CBV (1, 18)` (negated eye offset).
pub(crate) const TRACE_CAMERA_HASHES: [u64; 5] = [
    0xfd83_93c7_f4e0_e3da,
    0x7168_dd78_1ca7_efb9,
    0x1127_6d0c_8bbe_180a,
    0x4031_c6c0_5fa7_ec48,
    0xd2b1_69b8_2f67_ec5b,
];

#[inline]
pub(crate) fn is_hit_pass_hash(hash: u64) -> bool {
    HIT_PASS_HASHES.contains(&hash)
}

/// Returns whether a reflection compute dispatch may bind paired `R16G16_FLOAT` hit distance + `R32_UINT` owner mask.
#[inline]
pub(crate) fn accepts_r16g16_raw_hit(hash: u64) -> bool {
    matches!(hash, RESOLVE_HASH | RESOLVE_ALT_HASH) || is_hit_pass_hash(hash)
}

/// Returns whether `format` is the 2-channel `R16G16_FLOAT` (or typeless) hit-distance format (`DXGI_FORMAT(34)`).
#[inline]
pub(crate) fn is_r16g16_format(format: DXGI_FORMAT) -> bool {
    matches!(format, DXGI_FORMAT_R16G16_FLOAT | DXGI_FORMAT_R16G16_TYPELESS)
}

#[inline]
pub(crate) fn is_trace_camera_hash(hash: u64) -> bool {
    TRACE_CAMERA_HASHES.contains(&hash)
}

/// Hustler `Recorder::cell` indexes 32-byte view records (8 dwords each).
pub(crate) const HIT_VIEW_ENTRY: (u8, u32) = (1, 2); // dword 16 / 8
pub(crate) const RAW_OWNER_VIEW_ENTRY: (u8, u32) = (1, 4); // dword 32 / 8
pub(crate) const PRESPATIAL_VIEW_ENTRY: (u8, u32) = (1, 7); // dword 56 / 8
pub(crate) const REFL_CBV_ENTRY: (u8, u32) = (0, 129); // dword 1032 / 8
pub(crate) const CAMERA_CBV_ENTRY: (u8, u32) = (1, 19); // dword 152 / 8
pub(crate) const TRACE_CAMERA_CBV_ENTRY: (u8, u32) = (1, 18); // dword 144 / 8
pub(crate) const CAMERA_CBV_WORDS: usize = 51;

const FRESH_FRAMES: u64 = 8;
const CAMERA_RING: usize = 4;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum HitSource {
    PostSpatial,
    PreSpatial,
}

pub(crate) fn hit_source() -> HitSource {
    static SOURCE: OnceLock<HitSource> = OnceLock::new();
    *SOURCE.get_or_init(|| {
        let mode = match std::env::var("LARP_RR_HIT_SOURCE").ok().as_deref().map(|s| s.trim().to_ascii_lowercase()).as_deref() {
            Some("prespatial" | "pre" | "spatial") => HitSource::PreSpatial,
            _ => HitSource::PostSpatial,
        };
        if mode != HitSource::PostSpatial {
            tracing::info!(?mode, "DLSS Ray Reconstruction: hit distance source override (LARP_RR_HIT_SOURCE)");
        }
        mode
    })
}

static WATCH: AtomicBool = AtomicBool::new(false);
static FULL_RES_REFL: AtomicBool = AtomicBool::new(false);
static HIT_SEEN: AtomicBool = AtomicBool::new(false);
static CAM_SEEN: AtomicBool = AtomicBool::new(false);
static TRACE_CAM_SEEN: AtomicBool = AtomicBool::new(false);
static CAM_REJECTED_SAID: AtomicBool = AtomicBool::new(false);
static TRACE_CAM_REJECTED_SAID: AtomicBool = AtomicBool::new(false);

pub(crate) fn watch(on: bool) {
    WATCH.store(on, Relaxed);
    if !on {
        clear();
    }
}

#[inline]
pub(crate) fn watching() -> bool {
    WATCH.load(Relaxed)
}

pub(crate) fn set_full_res_reflections(full: bool) {
    FULL_RES_REFL.store(full, Relaxed);
}

#[inline]
pub(crate) fn full_res_reflections() -> bool {
    FULL_RES_REFL.load(Relaxed)
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
pub(crate) enum HitPriority {
    Fallback = 0,
    Primary = 1,
}

#[inline]
pub(crate) fn hit_priority_for_hash(hash: u64) -> HitPriority {
    match hash {
        RESOLVE_HASH | SPATIAL_HASH => HitPriority::Primary,
        _ => HitPriority::Fallback,
    }
}

#[inline]
pub(crate) fn should_replace_snapshot(
    prev: Option<(u64, HitPriority)>,
    frame: u64,
    priority: HitPriority,
) -> bool {
    match prev {
        None => true,
        Some((prev_frame, prev_priority)) => {
            frame > prev_frame || (frame == prev_frame && priority >= prev_priority)
        }
    }
}

#[derive(Clone)]
pub(crate) struct Snapshot {
    pub(crate) texture: ID3D12Resource,
    /// Present only for raw full-res compute trace hits (`R16G16_FLOAT` paired with `R32_UINT` owner mask).
    pub(crate) owners: Option<ID3D12Resource>,
    pub(crate) size: [u32; 2],
    pub(crate) format: DXGI_FORMAT,
    pub(crate) frame: u64,
}

// SAFETY: D3D12 resources are free-threaded.
unsafe impl Send for Snapshot {}

struct SnapshotSlot {
    texture: ID3D12Resource,
    owners: Option<ID3D12Resource>,
    size: [u32; 2],
    format: DXGI_FORMAT,
}

// SAFETY: D3D12 resources are free-threaded.
unsafe impl Send for SnapshotSlot {}

struct SnapshotState {
    active: Option<Snapshot>,
    active_priority: HitPriority,
    /// Separate reusable backing buffers per `(format, is_raw)` to avoid per-frame texture churn.
    backing: Vec<SnapshotSlot>,
}

impl SnapshotState {
    const fn new() -> Self {
        Self { active: None, active_priority: HitPriority::Fallback, backing: Vec::new() }
    }

    fn active_meta(&self) -> Option<(u64, HitPriority)> {
        self.active.as_ref().map(|s| (s.frame, self.active_priority))
    }

    fn reuse_standard(&self, size: [u32; 2], format: DXGI_FORMAT) -> Option<ID3D12Resource> {
        self.backing
            .iter()
            .find(|s| s.owners.is_none() && s.format == format && s.size == size)
            .map(|s| s.texture.clone())
    }

    fn reuse_raw(&self, size: [u32; 2], format: DXGI_FORMAT) -> Option<(ID3D12Resource, ID3D12Resource)> {
        self.backing.iter().find_map(|s| {
            let owners = s.owners.as_ref()?;
            (s.format == format && s.size == size).then(|| (s.texture.clone(), owners.clone()))
        })
    }

    fn store_backing(&mut self, slot: SnapshotSlot) -> Option<SnapshotSlot> {
        let is_raw = slot.owners.is_some();
        if let Some(existing) = self.backing.iter_mut().find(|s| s.owners.is_some() == is_raw && s.format == slot.format) {
            Some(std::mem::replace(existing, slot))
        } else {
            self.backing.push(slot);
            None
        }
    }
}

static SNAPSHOT: Mutex<SnapshotState> = Mutex::new(SnapshotState::new());
static CAMERA_RING_STATE: Mutex<CameraRing> = Mutex::new(CameraRing::new());

/// Returns whether a hit-distance capture for `(frame, priority)` should proceed.
/// Skips lower-priority water/alpha passes when a higher-priority opaque pass already captured this frame.
pub(crate) fn wants_capture(frame: u64, priority: HitPriority) -> bool {
    if !watching() {
        return false;
    }
    let guard = SNAPSHOT.lock().unwrap_or_else(PoisonError::into_inner);
    should_replace_snapshot(guard.active_meta(), frame, priority)
}

pub(crate) fn clear() {
    let retired = {
        let mut guard = SNAPSHOT.lock().unwrap_or_else(PoisonError::into_inner);
        let old_active = guard.active.take();
        guard.active_priority = HitPriority::Fallback;
        let old_backing = std::mem::take(&mut guard.backing);
        (old_active, old_backing)
    };
    if retired.0.is_some() || !retired.1.is_empty() {
        retire::defer(Some(retired));
    }
    *CAMERA_RING_STATE.lock().unwrap_or_else(PoisonError::into_inner) = CameraRing::new();
}

/// GPU-synchronous camera extracted from `71883e40620a567a` CBV `(1, 152)`,
/// converted from RH (`-Z` forward) to LH row-vector view space (`+Z` forward).
#[derive(Clone, Copy, Debug, PartialEq)]
pub(crate) struct GpuCamera {
    pub(crate) world_to_view_lh: [[f32; 4]; 4],
    pub(crate) scale: [f32; 2],
}

impl GpuCamera {
    pub(crate) fn of_constants(words: &[u32]) -> Option<Self> {
        Self::parse_constants(words, false)
    }

    /// Parses camera CBV from `CS_TraceOpaque` `(1, 18)` where the eye position is negated.
    pub(crate) fn of_trace_constants(words: &[u32]) -> Option<Self> {
        Self::parse_constants(words, true)
    }

    fn parse_constants(words: &[u32], negate_eye: bool) -> Option<Self> {
        if words.len() < CAMERA_CBV_WORDS {
            return None;
        }
        let w = |i: usize| f32::from_bits(words[i]);
        let block = |at: usize| -> [[f32; 4]; 4] { std::array::from_fn(|r| std::array::from_fn(|c| w(at + r * 4 + c))) };
        let (rotation, inverse) = (block(0), block(32));
        let dot = |a: &[f32; 4], b: &[f32; 4]| a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
        let rotation_rows = (0..3).all(|i| {
            (0..3).all(|j| (dot(&rotation[i], &rotation[j]) - f32::from(u8::from(i == j))).abs() < 1e-3) && rotation[i][3] == 0.0
        });
        let no_translation = rotation[3] == [0.0, 0.0, 0.0, 1.0] && inverse[3] == [0.0, 0.0, 0.0, 1.0];
        let transposed = (0..3).all(|i| (0..3).all(|j| (rotation[i][j] - inverse[j][i]).abs() < 1e-4));
        if !(rotation_rows && no_translation && transposed) {
            return None;
        }
        let position = if negate_eye { [-w(48), -w(49), -w(50)] } else { [w(48), w(49), w(50)] };
        if !position.iter().all(|p| p.is_finite()) {
            return None;
        }
        let scale = [w(16), w(21)].map(|s| if s.is_finite() && s > 0.0 { s } else { 0.0 });
        Self::from_rh_pose(rotation, position, scale)
    }

    pub(crate) fn from_rh_pose(rotation: [[f32; 4]; 4], position: [f32; 3], scale: [f32; 2]) -> Option<Self> {
        let mut world_to_view_lh = rotation;
        for row in world_to_view_lh.iter_mut().take(3) {
            row[2] = -row[2];
        }
        for j in 0..3 {
            world_to_view_lh[3][j] = -(0..3).map(|i| f64::from(position[i]) * f64::from(world_to_view_lh[i][j])).sum::<f64>() as f32;
        }
        world_to_view_lh[3][3] = 1.0;
        if !world_to_view_lh.iter().flatten().all(|v| v.is_finite()) {
            return None;
        }
        Some(Self { world_to_view_lh, scale })
    }

    /// World-space camera basis vectors for `rrdecode` (`right`, `up`, `forward`).
    pub(crate) fn basis_vectors(&self) -> ([f32; 3], [f32; 3], [f32; 3]) {
        let m = &self.world_to_view_lh;
        // Columns of `world_to_view_lh` upper-left 3x3 are world-space right, up, and forward.
        ([m[0][0], m[1][0], m[2][0]], [m[0][1], m[1][1], m[2][1]], [m[0][2], m[1][2], m[2][2]])
    }
}

/// Computes the LH row-vector projection matrix (`ViewToClipMatrix`) and `[proj_x, proj_y]` scales.
pub(crate) fn view_to_clip_lh(
    scale: [f32; 2],
    render: [u32; 2],
    planes: [f32; 2],
    fov_y: f32,
    depth_inverted: bool,
) -> ([[f32; 4]; 4], [f32; 2]) {
    let aspect = render[0].max(1) as f32 / render[1].max(1) as f32;
    let fallback_y = if fov_y.is_finite() && fov_y > 0.01 && fov_y < std::f32::consts::PI {
        1.0 / (fov_y * 0.5).tan()
    } else {
        1.732_050_8
    };
    let proj_y = if scale[1].is_finite() && scale[1] > 0.05 { scale[1] } else { fallback_y };
    let proj_x = if scale[0].is_finite() && scale[0] > 0.05 { scale[0] } else { proj_y / aspect };
    let (raw_near, raw_far) = (planes[0].min(planes[1]), planes[0].max(planes[1]));
    let near = if raw_near.is_finite() && raw_near > 0.0 { raw_near } else { 0.05 };
    let far = if raw_far.is_finite() && raw_far > near { raw_far } else { 10_000.0 };
    let (q, tz) = if depth_inverted {
        (-near / (far - near), (near * far) / (far - near))
    } else {
        (far / (far - near), -(near * far) / (far - near))
    };
    let mat = [
        [proj_x, 0.0, 0.0, 0.0],
        [0.0, proj_y, 0.0, 0.0],
        [0.0, 0.0, q, 1.0],
        [0.0, 0.0, tz, 0.0],
    ];
    (mat, [proj_x, proj_y])
}

#[derive(Clone, Copy)]
struct CameraEntry {
    frame: u64,
    seq: u64,
    camera: GpuCamera,
}

struct CameraRing {
    entries: [Option<CameraEntry>; CAMERA_RING],
    next_seq: u64,
}

impl CameraRing {
    const fn new() -> Self {
        Self { entries: [None; CAMERA_RING], next_seq: 0 }
    }

    fn note(&mut self, camera: GpuCamera, frame: u64) {
        self.next_seq = self.next_seq.wrapping_add(1).max(1);
        let entry = CameraEntry { frame, seq: self.next_seq, camera };
        if let Some(empty) = self.entries.iter().position(Option::is_none) {
            self.entries[empty] = Some(entry);
            return;
        }
        if let Some((victim, _)) = self
            .entries
            .iter()
            .enumerate()
            .filter_map(|(i, e)| e.map(|e| (i, e.seq)))
            .min_by_key(|&(_, seq)| seq)
        {
            self.entries[victim] = Some(entry);
        }
    }

    fn latest_fresh(&self, current_frame: u64) -> Option<GpuCamera> {
        self.entries
            .iter()
            .flatten()
            .filter(|e| current_frame.abs_diff(e.frame) <= FRESH_FRAMES)
            .max_by_key(|e| (e.frame, e.seq))
            .map(|e| e.camera)
    }
}

/// Validates and records the GPU-synchronous camera CBV words from `RESOLVE_HASH`/`RESOLVE_ALT_HASH` `(1, 152)`.
pub(crate) fn note_camera(words: &[u32], frame: u64) {
    if !watching() {
        return;
    }
    let Some(cam) = GpuCamera::of_constants(words) else {
        if !CAM_REJECTED_SAID.swap(true, Relaxed) {
            tracing::info!(
                r0 = ?[0, 1, 2, 3].map(|i| f32::from_bits(words[i])),
                eye = ?[48, 49, 50].map(|i| f32::from_bits(words[i])),
                "DLSS Ray Reconstruction: resolve camera CBV rejected by of_constants"
            );
        }
        return;
    };
    CAMERA_RING_STATE.lock().unwrap_or_else(PoisonError::into_inner).note(cam, frame);
    if !CAM_SEEN.swap(true, Relaxed) {
        tracing::info!(scale = ?cam.scale, "DLSS Ray Reconstruction: GPU-synchronous camera CBV captured");
    }
}

/// Validates and records fallback camera CBV words from `TRACE_CAMERA_HASHES` `(1, 144)` if no resolve camera exists for `frame`.
pub(crate) fn note_trace_camera(words: &[u32], frame: u64) {
    if !watching() {
        return;
    }
    let Some(cam) = GpuCamera::of_trace_constants(words) else {
        if !TRACE_CAM_REJECTED_SAID.swap(true, Relaxed) {
            tracing::info!(
                r0 = ?[0, 1, 2, 3].map(|i| f32::from_bits(words[i])),
                eye = ?[48, 49, 50].map(|i| f32::from_bits(words[i])),
                "DLSS Ray Reconstruction: trace camera CBV rejected by of_trace_constants"
            );
        }
        return;
    };
    let mut ring = CAMERA_RING_STATE.lock().unwrap_or_else(PoisonError::into_inner);
    if ring.entries.iter().flatten().any(|e| e.frame == frame) {
        return;
    }
    ring.note(cam, frame);
    drop(ring);
    if !TRACE_CAM_SEEN.swap(true, Relaxed) {
        tracing::info!(scale = ?cam.scale, "DLSS Ray Reconstruction: fallback camera CBV captured from trace pass");
    }
}

/// Returns the freshest captured camera within [`FRESH_FRAMES`] of `current_frame`.
pub(crate) fn take_camera(current_frame: u64) -> Option<GpuCamera> {
    CAMERA_RING_STATE.lock().unwrap_or_else(PoisonError::into_inner).latest_fresh(current_frame)
}

/// Returns the active snapshot texture if fresh within [`FRESH_FRAMES`] of `current_frame`.
pub(crate) fn take_snapshot(current_frame: u64) -> Option<Snapshot> {
    let guard = SNAPSHOT.lock().unwrap_or_else(PoisonError::into_inner);
    let snap = guard.active.as_ref()?;
    if current_frame.abs_diff(snap.frame) > FRESH_FRAMES {
        return None;
    }
    Some(snap.clone())
}

/// Resolves the active hit-distance region from optional `REFL_CBV` `[f32; 2]` dims or current reflection mode.
pub(crate) fn resolve_active_dims(src_size: [u32; 2], cbv_dims: Option<[f32; 2]>, full_res: bool) -> Option<[u32; 2]> {
    if src_size[0] == 0 || src_size[1] == 0 {
        return None;
    }
    if let Some([fw, fh]) = cbv_dims
        && fw.is_finite()
        && fh.is_finite()
        && fw >= 16.0
        && fh >= 16.0
    {
        let w = (fw.round() as u32).min(src_size[0]);
        let h = (fh.round() as u32).min(src_size[1]);
        if w > 0 && h > 0 {
            return Some([w, h]);
        }
    }
    if full_res {
        Some(src_size)
    } else {
        let w = (src_size[0] / 2).max(1);
        let h = (src_size[1] / 2).max(1);
        Some([w, h])
    }
}

/// Validates a candidate specular hit-distance texture format against the capture source.
/// Rejects 2-channel `R16G16_FLOAT` (34) so non-hit-distance targets never corrupt DLSS-RR.
pub(crate) fn snapshot_format(desc_format: DXGI_FORMAT, source: HitSource) -> Option<DXGI_FORMAT> {
    match source {
        HitSource::PostSpatial => match desc_format {
            DXGI_FORMAT_R16G16B16A16_FLOAT | DXGI_FORMAT_R16G16B16A16_TYPELESS => {
                Some(DXGI_FORMAT_R16G16B16A16_FLOAT)
            }
            _ => None,
        },
        HitSource::PreSpatial => match desc_format {
            DXGI_FORMAT_R16_FLOAT | DXGI_FORMAT_R16_TYPELESS => Some(DXGI_FORMAT_R16_FLOAT),
            DXGI_FORMAT_R32_FLOAT | DXGI_FORMAT_R32_TYPELESS => Some(DXGI_FORMAT_R32_FLOAT),
            DXGI_FORMAT_R16G16B16A16_FLOAT | DXGI_FORMAT_R16G16B16A16_TYPELESS => {
                Some(DXGI_FORMAT_R16G16B16A16_FLOAT)
            }
            _ => None,
        },
    }
}

/// Validates a raw full-res reflection trace pair (`R16G16_FLOAT` distance + `R32_UINT` owner mask).
pub(crate) fn raw_trace_formats(hit_format: DXGI_FORMAT, owner_format: DXGI_FORMAT) -> Option<(DXGI_FORMAT, DXGI_FORMAT)> {
    let hit = match hit_format {
        DXGI_FORMAT_R16G16_FLOAT | DXGI_FORMAT_R16G16_TYPELESS => DXGI_FORMAT_R16G16_FLOAT,
        _ => return None,
    };
    let owner = match owner_format {
        DXGI_FORMAT_R32_UINT | DXGI_FORMAT_R32_TYPELESS => DXGI_FORMAT_R32_UINT,
        _ => return None,
    };
    Some((hit, owner))
}

/// Captures a raw full-res reflection trace hit-distance texture (`R16G16_FLOAT`) and its paired
/// `R32_UINT` owner bitmask into persistent `COMMON` snapshot textures.
#[allow(clippy::too_many_arguments)]
pub(crate) fn record_raw_trace_snapshot(
    device: &ID3D12Device,
    list: &ID3D12GraphicsCommandList7,
    src_hit: &ID3D12Resource,
    src_owner: &ID3D12Resource,
    src_size: [u32; 2],
    hit_format: DXGI_FORMAT,
    owner_format: DXGI_FORMAT,
    cbv_dims: Option<[f32; 2]>,
    frame: u64,
    priority: HitPriority,
) {
    if !wants_capture(frame, priority) {
        return;
    }
    let Some((dst_hit_fmt, dst_owner_fmt)) = raw_trace_formats(hit_format, owner_format) else {
        return;
    };
    let Some(active) = resolve_active_dims(src_size, cbv_dims, full_res_reflections()) else { return };
    let existing = {
        let guard = SNAPSHOT.lock().unwrap_or_else(PoisonError::into_inner);
        guard.reuse_raw(active, dst_hit_fmt)
    };
    let (dst_hit, dst_owner, allocated) = match existing {
        Some((h, o)) => (h, o, false),
        None => {
            let h = match compile::create_committed_2d(device, active, dst_hit_fmt, D3D12_RESOURCE_FLAG_NONE) {
                Ok(tex) => tex,
                Err(e) => {
                    tracing::warn!("DLSS Ray Reconstruction: raw trace hit alloc failed: {e}");
                    return;
                }
            };
            let o = match compile::create_committed_2d(device, active, dst_owner_fmt, D3D12_RESOURCE_FLAG_NONE) {
                Ok(tex) => tex,
                Err(e) => {
                    tracing::warn!("DLSS Ray Reconstruction: raw trace owner alloc failed: {e}");
                    return;
                }
            };
            (h, o, true)
        }
    };
    // SAFETY: valid D3D12 resources in `COMMON` layout; `list` is open on the Direct queue.
    unsafe {
        let to_dest = [
            compile::texture_barrier(&dst_hit, STATE_COMMON, STATE_COPY_DEST),
            compile::texture_barrier(&dst_owner, STATE_COMMON, STATE_COPY_DEST),
        ];
        compile::emit_texture_barriers(list, &to_dest);
        let src_box = D3D12_BOX { left: 0, top: 0, front: 0, right: active[0], bottom: active[1], back: 1 };
        for (dst_res, src_res) in [(&dst_hit, src_hit), (&dst_owner, src_owner)] {
            let dst_loc = D3D12_TEXTURE_COPY_LOCATION {
                pResource: std::mem::ManuallyDrop::new(Some(dst_res.clone())),
                Type: D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX,
                Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 { SubresourceIndex: 0 },
            };
            let src_loc = D3D12_TEXTURE_COPY_LOCATION {
                pResource: std::mem::ManuallyDrop::new(Some(src_res.clone())),
                Type: D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX,
                Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 { SubresourceIndex: 0 },
            };
            list.CopyTextureRegion(&dst_loc, 0, 0, 0, &src_loc, Some(&src_box));
            drop(std::mem::ManuallyDrop::into_inner(dst_loc.pResource));
            drop(std::mem::ManuallyDrop::into_inner(src_loc.pResource));
        }
        let to_common = [
            compile::texture_barrier(&dst_hit, STATE_COPY_DEST, STATE_COMMON),
            compile::texture_barrier(&dst_owner, STATE_COPY_DEST, STATE_COMMON),
        ];
        compile::emit_texture_barriers(list, &to_common);
    }
    let (old_slot, old_active) = {
        let mut guard = SNAPSHOT.lock().unwrap_or_else(PoisonError::into_inner);
        let old_slot = if allocated {
            guard.store_backing(SnapshotSlot {
                texture: dst_hit.clone(),
                owners: Some(dst_owner.clone()),
                size: active,
                format: dst_hit_fmt,
            })
        } else {
            None
        };
        let old_active = if should_replace_snapshot(guard.active_meta(), frame, priority) {
            guard.active_priority = priority;
            guard.active.replace(Snapshot {
                texture: dst_hit,
                owners: Some(dst_owner),
                size: active,
                format: dst_hit_fmt,
                frame,
            })
        } else {
            None
        };
        (old_slot, old_active)
    };
    if old_slot.is_some() {
        retire::defer(old_slot);
    }
    if old_active.is_some() {
        retire::defer(old_active);
    }
    static RAW_HIT_SEEN: AtomicBool = AtomicBool::new(false);
    if !RAW_HIT_SEEN.swap(true, Relaxed) {
        tracing::info!(
            "DLSS Ray Reconstruction: raw trace hit-distance snapshot active ({}x{}, R16G16_FLOAT + R32_UINT)",
            active[0],
            active[1],
        );
    }
}

/// Copies the active region of the hit-distance texture (which MUST be in `COMMON` layout)
/// into the persistent snapshot texture (`COMMON -> COPY_DEST -> COMMON`).
#[allow(clippy::too_many_arguments)]
pub(crate) fn record_snapshot(
    device: &ID3D12Device,
    list: &ID3D12GraphicsCommandList7,
    src: &ID3D12Resource,
    src_size: [u32; 2],
    src_format: DXGI_FORMAT,
    cbv_dims: Option<[f32; 2]>,
    frame: u64,
    priority: HitPriority,
) {
    if !wants_capture(frame, priority) {
        return;
    }
    let source = hit_source();
    let Some(dst_format) = snapshot_format(src_format, source) else {
        static REJECTED_SAID: AtomicBool = AtomicBool::new(false);
        if !REJECTED_SAID.swap(true, Relaxed) {
            tracing::info!(
                ?src_format,
                ?source,
                ?src_size,
                "DLSS Ray Reconstruction: ignoring mismatched hit-distance format to prevent RR tile artifacts"
            );
        }
        return;
    };
    let Some(active) = resolve_active_dims(src_size, cbv_dims, full_res_reflections()) else { return };
    let existing = {
        let guard = SNAPSHOT.lock().unwrap_or_else(PoisonError::into_inner);
        guard.reuse_standard(active, dst_format)
    };
    let (dst, allocated) = match existing {
        Some(tex) => (tex, false),
        None => {
            let created = match compile::create_committed_2d(device, active, dst_format, D3D12_RESOURCE_FLAG_NONE) {
                Ok(tex) => tex,
                Err(e) => {
                    tracing::warn!("DLSS Ray Reconstruction: hit-distance snapshot alloc failed: {e}");
                    return;
                }
            };
            (created, true)
        }
    };
    // SAFETY: valid D3D12 resources in `COMMON` layout; `list` is open on the Direct queue.
    unsafe {
        let to_dest = [compile::texture_barrier(&dst, STATE_COMMON, STATE_COPY_DEST)];
        compile::emit_texture_barriers(list, &to_dest);
        let dst_loc = D3D12_TEXTURE_COPY_LOCATION {
            pResource: std::mem::ManuallyDrop::new(Some(dst.clone())),
            Type: D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX,
            Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 { SubresourceIndex: 0 },
        };
        let src_loc = D3D12_TEXTURE_COPY_LOCATION {
            pResource: std::mem::ManuallyDrop::new(Some(src.clone())),
            Type: D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX,
            Anonymous: D3D12_TEXTURE_COPY_LOCATION_0 { SubresourceIndex: 0 },
        };
        let src_box = D3D12_BOX { left: 0, top: 0, front: 0, right: active[0], bottom: active[1], back: 1 };
        list.CopyTextureRegion(&dst_loc, 0, 0, 0, &src_loc, Some(&src_box));
        drop(std::mem::ManuallyDrop::into_inner(dst_loc.pResource));
        drop(std::mem::ManuallyDrop::into_inner(src_loc.pResource));
        let to_common = [compile::texture_barrier(&dst, STATE_COPY_DEST, STATE_COMMON)];
        compile::emit_texture_barriers(list, &to_common);
    }
    let (old_slot, old_active) = {
        let mut guard = SNAPSHOT.lock().unwrap_or_else(PoisonError::into_inner);
        let old_slot = if allocated {
            guard.store_backing(SnapshotSlot {
                texture: dst.clone(),
                owners: None,
                size: active,
                format: dst_format,
            })
        } else {
            None
        };
        let old_active = if should_replace_snapshot(guard.active_meta(), frame, priority) {
            guard.active_priority = priority;
            guard.active.replace(Snapshot { texture: dst, owners: None, size: active, format: dst_format, frame })
        } else {
            None
        };
        (old_slot, old_active)
    };
    if old_slot.is_some() {
        retire::defer(old_slot);
    }
    if old_active.is_some() {
        retire::defer(old_active);
    }
    if !HIT_SEEN.swap(true, Relaxed) {
        tracing::info!(
            "DLSS Ray Reconstruction: specular hit-distance snapshot active ({}x{} from {}x{}, format {:?})",
            active[0],
            active[1],
            src_size[0],
            src_size[1],
            dst_format,
        );
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn gpu_camera_converts_rh_to_lh() {
        let mut words = [0u32; CAMERA_CBV_WORDS];
        let set = |w: &mut [u32], idx: usize, v: f32| w[idx] = v.to_bits();
        // Identity RH rotation in `0..16` and inverse in `32..48`.
        for i in 0..4 {
            set(&mut words, i * 4 + i, 1.0);
            set(&mut words, 32 + i * 4 + i, 1.0);
        }
        set(&mut words, 16, 1.2);
        set(&mut words, 21, 2.0);
        set(&mut words, 48, 10.0);
        set(&mut words, 49, 20.0);
        set(&mut words, 50, 30.0);
        let cam = GpuCamera::of_constants(&words).expect("valid camera");
        assert_eq!(cam.scale, [1.2, 2.0]);
        assert_eq!(cam.world_to_view_lh[2][2], -1.0);
        // Eye `[10, 20, 30, 1] * WTV_lh` must land at origin.
        let m = cam.world_to_view_lh;
        for c in 0..3 {
            let v = 10.0 * m[0][c] + 20.0 * m[1][c] + 30.0 * m[2][c] + m[3][c];
            assert!(v.abs() < 1e-4, "col {c} = {v}");
        }
        let (clip, [px, py]) = view_to_clip_lh(cam.scale, [1920, 1080], [0.1, 1000.0], 1.0, true);
        assert_eq!([px, py], [1.2, 2.0]);
        assert_eq!(clip[0][0], 1.2);
        assert_eq!(clip[1][1], 2.0);
        assert_eq!(clip[2][3], 1.0);
        assert!(clip[2][2] < 0.0 && clip[3][2] > 0.0);
    }

    #[test]
    fn gpu_camera_rejects_bad_matrix() {
        let words = [0u32; CAMERA_CBV_WORDS];
        assert!(GpuCamera::of_constants(&words).is_none());
    }

    #[test]
    fn view_to_clip_sorts_reverse_z_planes() {
        let (normal, s1) = view_to_clip_lh([1.2, 2.0], [1920, 1080], [0.15, 10_000.0], 1.0, true);
        let (swapped, s2) = view_to_clip_lh([1.2, 2.0], [1920, 1080], [10_000.0, 0.15], 1.0, true);
        assert_eq!(s1, s2);
        assert_eq!(normal, swapped);
    }

    #[test]
    fn trace_camera_negates_eye_offset() {
        let mut words = [0u32; CAMERA_CBV_WORDS];
        let set = |w: &mut [u32], idx: usize, v: f32| w[idx] = v.to_bits();
        for i in 0..4 {
            set(&mut words, i * 4 + i, 1.0);
            set(&mut words, 32 + i * 4 + i, 1.0);
        }
        set(&mut words, 16, 1.2);
        set(&mut words, 21, 2.0);
        set(&mut words, 48, -10.0);
        set(&mut words, 49, -20.0);
        set(&mut words, 50, -30.0);
        let cam = GpuCamera::of_trace_constants(&words).expect("valid trace camera");
        let m = cam.world_to_view_lh;
        for c in 0..3 {
            let v = 10.0 * m[0][c] + 20.0 * m[1][c] + 30.0 * m[2][c] + m[3][c];
            assert!(v.abs() < 1e-4, "col {c} = {v}");
        }
    }

    #[test]
    fn resolves_active_dims_from_cbv_or_fallback() {
        assert_eq!(resolve_active_dims([1920, 1080], Some([960.0, 540.0]), false), Some([960, 540]));
        assert_eq!(resolve_active_dims([1920, 1080], Some([9999.0, 9999.0]), false), Some([1920, 1080]));
        assert_eq!(resolve_active_dims([1920, 1080], None, false), Some([960, 540]));
        assert_eq!(resolve_active_dims([1920, 1080], None, true), Some([1920, 1080]));
        assert_eq!(resolve_active_dims([0, 0], None, true), None);
    }

    #[test]
    fn matches_hit_pass_hashes() {
        assert!(is_hit_pass_hash(0x1069_ceb5_74bc_92ca));
        assert!(is_hit_pass_hash(0x441c_0b39_40dd_fa2d));
        assert!(is_hit_pass_hash(0x3499_2f2b_65a7_89a5));
        assert!(!is_hit_pass_hash(RESOLVE_HASH));
        assert!(!is_hit_pass_hash(SPATIAL_HASH));
    }

    #[test]
    fn snapshot_format_rejects_r16g16_float_and_accepts_rgba16f() {
        assert_eq!(snapshot_format(DXGI_FORMAT_R16G16_FLOAT, HitSource::PostSpatial), None);
        assert_eq!(snapshot_format(DXGI_FORMAT_R16G16_FLOAT, HitSource::PreSpatial), None);
        assert_eq!(snapshot_format(DXGI_FORMAT_R16_FLOAT, HitSource::PostSpatial), None);
        assert_eq!(
            snapshot_format(DXGI_FORMAT_R16G16B16A16_FLOAT, HitSource::PostSpatial),
            Some(DXGI_FORMAT_R16G16B16A16_FLOAT)
        );
        assert_eq!(
            snapshot_format(DXGI_FORMAT_R16G16B16A16_TYPELESS, HitSource::PostSpatial),
            Some(DXGI_FORMAT_R16G16B16A16_FLOAT)
        );
        assert_eq!(snapshot_format(DXGI_FORMAT_R16_FLOAT, HitSource::PreSpatial), Some(DXGI_FORMAT_R16_FLOAT));
        assert_eq!(snapshot_format(DXGI_FORMAT_R32_FLOAT, HitSource::PreSpatial), Some(DXGI_FORMAT_R32_FLOAT));
    }

    #[test]
    fn raw_trace_format_pairing_accepts_r16g16f_with_r32_uint() {
        assert_eq!(
            raw_trace_formats(DXGI_FORMAT_R16G16_FLOAT, DXGI_FORMAT_R32_UINT),
            Some((DXGI_FORMAT_R16G16_FLOAT, DXGI_FORMAT_R32_UINT))
        );
        assert_eq!(
            raw_trace_formats(DXGI_FORMAT_R16G16_TYPELESS, DXGI_FORMAT_R32_TYPELESS),
            Some((DXGI_FORMAT_R16G16_FLOAT, DXGI_FORMAT_R32_UINT))
        );
        assert_eq!(raw_trace_formats(DXGI_FORMAT_R16G16_FLOAT, DXGI_FORMAT_R16_FLOAT), None);
        assert_eq!(raw_trace_formats(DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT_R32_UINT), None);
    }

    #[test]
    fn unified_r16g16_raw_hit_accepts_resolve_and_hit_pass_hashes() {
        assert!(accepts_r16g16_raw_hit(RESOLVE_HASH));
        assert!(accepts_r16g16_raw_hit(RESOLVE_ALT_HASH));
        for hash in HIT_PASS_HASHES {
            assert!(accepts_r16g16_raw_hit(hash));
        }
        assert!(!accepts_r16g16_raw_hit(SPATIAL_HASH));
        assert!(is_r16g16_format(DXGI_FORMAT_R16G16_FLOAT));
        assert!(is_r16g16_format(DXGI_FORMAT_R16G16_TYPELESS));
        assert!(!is_r16g16_format(DXGI_FORMAT_R16G16B16A16_FLOAT));
    }

    #[test]
    fn hit_priority_classifies_opaque_vs_fallback_hashes() {
        assert_eq!(hit_priority_for_hash(RESOLVE_HASH), HitPriority::Primary);
        assert_eq!(hit_priority_for_hash(SPATIAL_HASH), HitPriority::Primary);
        assert_eq!(hit_priority_for_hash(RESOLVE_ALT_HASH), HitPriority::Fallback);
        for hash in HIT_PASS_HASHES {
            assert_eq!(hit_priority_for_hash(hash), HitPriority::Fallback);
        }
        assert!(HitPriority::Primary > HitPriority::Fallback);
    }

    #[test]
    fn priority_blocks_same_frame_fallback_overwrite_and_allows_upgrade() {
        // Empty state accepts any priority.
        assert!(should_replace_snapshot(None, 10, HitPriority::Fallback));
        assert!(should_replace_snapshot(None, 10, HitPriority::Primary));
        // Primary opaque capture on frame 10 blocks same-frame Fallback (water/alpha).
        assert!(!should_replace_snapshot(Some((10, HitPriority::Primary)), 10, HitPriority::Fallback));
        // Same-frame Primary may refresh Primary, and Fallback upgrades to Primary.
        assert!(should_replace_snapshot(Some((10, HitPriority::Primary)), 10, HitPriority::Primary));
        assert!(should_replace_snapshot(Some((10, HitPriority::Fallback)), 10, HitPriority::Primary));
        assert!(should_replace_snapshot(Some((10, HitPriority::Fallback)), 10, HitPriority::Fallback));
        // Newer frame always replaces older frame; stale frame never overwrites newer frame.
        assert!(should_replace_snapshot(Some((10, HitPriority::Primary)), 11, HitPriority::Fallback));
        assert!(!should_replace_snapshot(Some((10, HitPriority::Fallback)), 9, HitPriority::Primary));
    }

    #[test]
    fn wants_capture_respects_watch_state() {
        watch(false);
        assert!(!wants_capture(10, HitPriority::Primary));
        assert!(!wants_capture(10, HitPriority::Fallback));
        watch(true);
        assert!(wants_capture(10, HitPriority::Primary));
        assert!(wants_capture(10, HitPriority::Fallback));
        watch(false);
    }
}
