//! Experimental DLSS 5 Neural Rendering (`neural_rendering`, `neural_rendering_scale`, `LARP_DLSS5`).
//!
//! Runs after the active upscaler writes the finished picture texture when
//! `nvngx_dlssnr.dll` is present in `LARP_DLSS_NR_PATH`, `<program>/dlssnr/`,
//! `<program>/dlss/`, or `<program>/` and the GPU/driver reports `DLSSNR.Available`.
//! Cleanly passes through as a no-op when disabled or unavailable.
//!
//! Reference: LMB `crates/larp-gpu/src/nr.rs` and Darner `native/crates/darner-pc/src/render/neural.rs`
//! (GPL-3.0-or-later).
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering::Relaxed};
use std::sync::{Arc, Mutex, OnceLock};

use windows::Win32::Graphics::Direct3D12::*;

use super::compile::{self, STATE_COMMON, STATE_COPY_DEST, STATE_COPY_SRC};
use super::ngx::Ngx;
use super::retire;

pub(crate) const DLL_NAME: &str = "nvngx_dlssnr.dll";
const FEATURE_CANDIDATES: [i32; 4] = [18, 14, 16, 17];

static ENABLED: AtomicBool = AtomicBool::new(false);
static SCALE_BITS: AtomicU32 = AtomicU32::new(1.0f32.to_bits());
static GIVEN_UP: OnceLock<String> = OnceLock::new();
static DLL_DIR: OnceLock<Option<PathBuf>> = OnceLock::new();

struct NrHandle {
    ngx: Arc<Ngx>,
    handle: usize,
    size: [u32; 2],
    copy: ID3D12Resource,
}

// SAFETY: NGX handle and D3D12 resource are guarded by `STATE` mutex.
unsafe impl Send for NrHandle {}

impl Drop for NrHandle {
    fn drop(&mut self) {
        self.ngx.release_raw(self.handle);
    }
}

static STATE: Mutex<Option<NrHandle>> = Mutex::new(None);

pub(crate) fn clamp_scale(scale: f32) -> f32 {
    if !scale.is_finite() { 1.0 } else { scale.clamp(0.5, 1.0) }
}

pub(crate) fn set_enabled(on: bool) {
    let prev = ENABLED.swap(on, Relaxed);
    if !on && prev {
        let old = STATE.lock().unwrap_or_else(|e| e.into_inner()).take();
        retire::defer(old);
    }
}

pub(crate) fn set_scale(scale: f32) {
    SCALE_BITS.store(clamp_scale(scale).to_bits(), Relaxed);
}

pub(crate) fn scale() -> f32 {
    f32::from_bits(SCALE_BITS.load(Relaxed))
}

pub(crate) fn enabled() -> bool {
    ENABLED.load(Relaxed) && GIVEN_UP.get().is_none()
}

pub(crate) fn find_dll_dir(explicit: Option<&Path>, program: &Path) -> Option<PathBuf> {
    let mut dirs = Vec::new();
    if let Some(p) = explicit.filter(|p| !p.as_os_str().is_empty()) {
        if p.file_name().is_some_and(|n| n.eq_ignore_ascii_case(DLL_NAME)) {
            if let Some(parent) = p.parent() {
                dirs.push(parent.to_path_buf());
            }
        } else {
            dirs.push(p.to_path_buf());
        }
    }
    dirs.push(program.join("dlssnr"));
    dirs.push(program.join("dlssnr").join("fp16"));
    dirs.push(program.join("dlssnr").join("standard"));
    dirs.push(program.join("dlss"));
    dirs.push(program.to_path_buf());
    dirs.into_iter().find(|d| d.join(DLL_NAME).is_file())
}

pub(crate) fn init(program: &Path) {
    let explicit = std::env::var_os("LARP_DLSS_NR_PATH").map(PathBuf::from);
    let found = find_dll_dir(explicit.as_deref(), program);
    if let Some(dir) = &found {
        tracing::info!(dir = %dir.display(), "DLSS 5 neural rendering: model found");
    }
    let _ = DLL_DIR.set(found);
}

fn give_up(why: String) {
    if GIVEN_UP.set(why.clone()).is_ok() {
        tracing::warn!("DLSS 5 neural rendering: disabled for this run: {why}");
    }
}

type BarrierState = (D3D12_BARRIER_SYNC, D3D12_BARRIER_ACCESS, D3D12_BARRIER_LAYOUT);

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum CopyResourceSlot {
    Output,
    Scratch,
}

fn copy_barrier_plan() -> ([(CopyResourceSlot, BarrierState, BarrierState); 2], [(CopyResourceSlot, BarrierState, BarrierState); 2]) {
    let before_copy = [
        (CopyResourceSlot::Output, STATE_COMMON, STATE_COPY_SRC),
        (CopyResourceSlot::Scratch, STATE_COMMON, STATE_COPY_DEST),
    ];
    let after_copy = [
        (CopyResourceSlot::Scratch, STATE_COPY_DEST, STATE_COMMON),
        (CopyResourceSlot::Output, STATE_COPY_SRC, STATE_COMMON),
    ];
    (before_copy, after_copy)
}

fn make_copy(device: &ID3D12Device, desc: &D3D12_RESOURCE_DESC) -> Result<ID3D12Resource, String> {
    let width = desc.Width.min(u64::from(u32::MAX)) as u32;
    compile::create_committed_2d(device, [width, desc.Height], desc.Format, D3D12_RESOURCE_FLAG_NONE)
        .map_err(|e| format!("NR copy resource failed: {e}"))
}

/// Evaluates DLSS 5 Neural Rendering in-place on `output` (already in `COMMON` state)
/// using the initialized NGX core. Returns `Ok(true)` if applied, `Ok(false)` if skipped.
#[allow(clippy::too_many_arguments)]
pub(crate) fn apply(
    ngx: &Arc<Ngx>,
    device: &ID3D12Device,
    list: &ID3D12GraphicsCommandList7,
    output: &ID3D12Resource,
    depth: &ID3D12Resource,
    motion: &ID3D12Resource,
    size: [u32; 2],
    reset: bool,
) -> Result<bool, String> {
    if !enabled() || size[0] == 0 || size[1] == 0 {
        return Ok(false);
    }
    if DLL_DIR.get().is_none_or(Option::is_none) {
        give_up(format!("{DLL_NAME} not found (place in dlssnr\\ or dlss\\ beside the executable)"));
        return Ok(false);
    }
    let scaled = [
        ((size[0] as f32 * scale()).round() as u32).max(16),
        ((size[1] as f32 * scale()).round() as u32).max(16),
    ];
    let mut guard = STATE.lock().unwrap_or_else(|e| e.into_inner());
    let needs_create = guard.as_ref().is_none_or(|h| h.size != scaled);
    if needs_create {
        retire::defer(guard.take());
        if let Err(why) = ngx.check_nr_available() {
            give_up(why);
            return Ok(false);
        }
        // SAFETY: live D3D12 resource descriptor query.
        let desc = unsafe { output.GetDesc() };
        let copy = make_copy(device, &desc)?;
        let handle = match ngx.create_nr_feature(list, scaled, &FEATURE_CANDIDATES) {
            Ok(handle) => handle,
            Err(why) => {
                give_up(why);
                return Ok(false);
            }
        };
        tracing::info!(width = scaled[0], height = scaled[1], "DLSS 5 neural rendering: active");
        *guard = Some(NrHandle { ngx: ngx.clone(), handle, size: scaled, copy });
    }
    let Some(state) = guard.as_ref() else { return Ok(false) };
    let (before_copy, after_copy) = copy_barrier_plan();
    let resolve = |slot| match slot {
        CopyResourceSlot::Output => output,
        CopyResourceSlot::Scratch => &state.copy,
    };
    let to_copy = before_copy.map(|(slot, before, after)| compile::texture_barrier(resolve(slot), before, after));
    let to_common = after_copy.map(|(slot, before, after)| compile::texture_barrier(resolve(slot), before, after));
    // Copy finished upscaled output to scratch input before evaluating in-place.
    // SAFETY: both textures start in COMMON layout on this direct list and remain alive until GPU completion.
    unsafe {
        compile::emit_texture_barriers(list, &to_copy);
        list.CopyResource(&state.copy, output);
        compile::emit_texture_barriers(list, &to_common);
    }
    state.ngx.evaluate_nr_feature(list, state.handle, &state.copy, output, depth, motion, size, reset)?;
    Ok(true)
}

pub(crate) fn clear() {
    let old = STATE.lock().unwrap_or_else(|e| e.into_inner()).take();
    retire::defer(old);
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn scale_clamps_to_safe_bounds() {
        assert_eq!(clamp_scale(1.0), 1.0);
        assert_eq!(clamp_scale(0.75), 0.75);
        assert_eq!(clamp_scale(0.5), 0.5);
        assert_eq!(clamp_scale(0.1), 0.5);
        assert_eq!(clamp_scale(2.0), 1.0);
        assert_eq!(clamp_scale(f32::NAN), 1.0);
    }

    #[test]
    fn finds_dlssnr_in_expected_folders() {
        let root = std::env::temp_dir().join(format!("ditto-nr-test-{}", std::process::id()));
        let program = root.join("bin");
        let nr_dir = program.join("dlssnr");
        std::fs::create_dir_all(&nr_dir).unwrap();
        assert_eq!(find_dll_dir(None, &program), None);

        std::fs::write(nr_dir.join(DLL_NAME), b"x").unwrap();
        assert_eq!(find_dll_dir(None, &program), Some(nr_dir));
        std::fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn copy_barriers_transition_from_common_to_copy_and_back() {
        let (before_copy, after_copy) = copy_barrier_plan();
        assert_eq!(
            before_copy,
            [
                (CopyResourceSlot::Output, STATE_COMMON, STATE_COPY_SRC),
                (CopyResourceSlot::Scratch, STATE_COMMON, STATE_COPY_DEST),
            ]
        );
        assert_eq!(
            after_copy,
            [
                (CopyResourceSlot::Scratch, STATE_COPY_DEST, STATE_COMMON),
                (CopyResourceSlot::Output, STATE_COPY_SRC, STATE_COMMON),
            ]
        );
        for (slot, before, after) in before_copy {
            assert_eq!(before, STATE_COMMON);
            let (_, back_before, back_after) = after_copy
                .into_iter()
                .find(|(s, _, _)| *s == slot)
                .expect("matching return barrier");
            assert_eq!(back_before, after);
            assert_eq!(back_after, STATE_COMMON);
        }
    }
}
