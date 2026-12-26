//! Indirect execution's arguments, bounded on the GPU before `ExecuteIndirect` reads them.
//! Ported from Darner (`DARNER_INDIRECT_CLAMP`, off by default; opt-in via `=1`/`true`/`on`/`yes` for TDR debugging).
//!
//! The title's own compute passes write most indirect argument buffers; a dropped or malformed
//! pass can leave uninitialized or all-ones memory behind, and a draw of four billion vertices
//! or a dispatch past D3D12 limits runs until Windows triggers a GPU TDR reset. Active records
//! are copied and clamped on-GPU into a per-list device-local scratch buffer just before
//! execution by a small `cs_5_1` compute shader, leaving the title's argument and count buffers
//! untouched.
//!
//! When a count buffer is given, threads at or past `min(max, count)` return immediately without
//! charging the list's budget or reading tail slots. Each list has a saturating budget (`1 << 27`
//! vertex instances or threads, compute groups counted as 64 threads, mesh groups as 128):
//! records past the budget run empty without 32-bit wraparound.

use std::collections::VecDeque;
use std::ffi::c_void;
use std::sync::OnceLock;
use std::time::Instant;

use windows::Win32::Graphics::Direct3D::ID3DBlob;
use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::{DXGI_FORMAT_UNKNOWN, DXGI_SAMPLE_DESC};
use windows::core::{HRESULT, Interface};
use windows_sys::Win32::System::LibraryLoader::{GetProcAddress, LoadLibraryA};

/// Per-list work budget in vertex instances / compute threads (`1 << 27`).
#[cfg(test)]
pub(crate) const BUDGET: u32 = 1 << 27;
/// Draw vertex/index count per instance at or above which a record is treated as unfilled garbage.
#[cfg(test)]
pub(crate) const MOST_DRAW: u32 = 1 << 23;
/// Maximum vertex/index instances per single draw record.
#[cfg(test)]
pub(crate) const MAX_DRAW_WORK: u32 = 1 << 26;
/// Maximum total compute groups per single dispatch (`1 << 20`).
#[cfg(test)]
pub(crate) const GROUPS: u32 = 1 << 20;
/// Maximum groups per dimension (D3D12 hardware limit).
#[cfg(test)]
pub(crate) const MAX_DIM: u32 = 65_535;
/// Split part count for large 1D dispatches.
#[cfg(test)]
pub(crate) const SPLIT: u32 = 4;
/// Words in the per-list budget & diagnostics buffer.
const BUDGET_WORDS: u32 = 11;
const BUDGET_BYTES: u64 = (BUDGET_WORDS as u64) * 4;
/// Initial per-list scratch buffer capacity (64 KiB, grows if needed).
const SCRATCH_INITIAL: u64 = 64 << 10;

/// HLSL `cs_5_1` clamp shader (compatible with Microsoft FXC and vkd3d-shader).
const SOURCE: &str = r#"
cbuffer Record : register(b0) {
    uint kind;
    uint stride;
    uint records;
    uint args_offset;
    // Bit 0: a count buffer bounds the records. Bit 2: one dispatch,
    // written as SPLIT records of at most 65,535 groups in x each.
    uint has_count;
    uint count_offset;
};
StructuredBuffer<uint> src_args : register(t0);
StructuredBuffer<uint> count_buf : register(t1);
RWStructuredBuffer<uint> dst_args : register(u0);
RWStructuredBuffer<uint> budget : register(u1);
static const uint BUDGET = 1u << 27;
static const uint MOST_DRAW = 1u << 23;
static const uint GROUPS = 1u << 20;
static const uint SPLIT = 4;
groupshared uint costs[64];
groupshared uint fits[64];
groupshared uint group_all_fit;
groupshared uint largest_asked;
groupshared uint all_asked;
groupshared uint changed_count;
[numthreads(64, 1, 1)]
void main(uint3 id : SV_DispatchThreadID, uint gi : SV_GroupIndex) {
    uint eff_count = records;
    bool split = (has_count & 4u) != 0;
    if ((has_count & 1u) != 0) {
        eff_count = min(eff_count, count_buf[count_offset / 4u]);
    }
    bool active = id.x < eff_count;
    uint stride_words = stride / 4u;
    uint src_at = (args_offset / 4u) + id.x * stride_words;
    uint dst_at = id.x * stride_words;
    uint rkind = kind;
    uint cost = 0;
    uint asked = 0;
    uint2 draw_counts = uint2(0, 0);
    uint3 groups = uint3(0, 0, 0);
    uint3 orig = uint3(0, 0, 0);
    if (gi == 0) {
        largest_asked = 0;
        all_asked = 0;
        changed_count = 0;
        group_all_fit = 0;
    }
    if (active && rkind <= 1) {
        uint2 want = uint2(src_args[src_at], src_args[src_at + 1u]);
        orig = uint3(want.x, want.y, 0u);
        if (want.x >= MOST_DRAW) {
            want = uint2(0, 0);
        }
        uint count = want.x;
        uint instances = min(want.y, (1u << 26) / max(count, 1u));
        cost = count * instances;
        draw_counts = uint2(count, instances);
    } else if (active && rkind == 2) {
        uint3 given = uint3(src_args[src_at], src_args[src_at + 1u], src_args[src_at + 2u]);
        orig = given;
        uint3 g = min(given, uint3(65535u, 65535u, 65535u));
        if (split && g.y <= 1u && g.z <= 1u && given.x <= GROUPS) {
            g.x = min(given.x, SPLIT * 65535u);
        }
        if (g.z != 0 && g.x * g.y > GROUPS / g.z) {
            g = uint3(0, 0, 0);
        }
        cost = split ? 0u : g.x * g.y * g.z * 64u;
        groups = g;
    } else if (active) {
        uint3 g = uint3(src_args[src_at], src_args[src_at + 1u], src_args[src_at + 2u]);
        orig = g;
        if (g.x > 65535u) {
            g = uint3(0, 0, 0);
        }
        asked = g.x;
        g = uint3(g.x, min(g.y, 1u), min(g.z, 1u));
        cost = g.x * g.y * g.z * 128u;
        groups = g;
    }
    costs[gi] = cost;
    GroupMemoryBarrierWithGroupSync();
    if (active && rkind > 2 && asked != 0) {
        uint was;
        InterlockedMax(largest_asked, asked, was);
        InterlockedAdd(all_asked, min(asked, 1u << 24), was);
    }
    uint first = id.x - gi;
    uint n = eff_count > first ? min(64u, eff_count - first) : 0u;
    if (gi == 0 && n > 0) {
        uint total_cost = 0;
        for (uint j = 0; j < n; j++) {
            uint c = costs[j];
            if (c > BUDGET - total_cost) {
                total_cost = BUDGET + 1u;
                break;
            }
            total_cost += c;
        }
        if (total_cost == 0) {
            group_all_fit = 1u;
        } else {
            uint before;
            InterlockedOr(budget[0], 0, before);
            bool all_fit = false;
            while (before < BUDGET) {
                uint next;
                if (total_cost <= BUDGET - before) {
                    next = before + total_cost;
                    all_fit = true;
                } else {
                    all_fit = false;
                    next = before;
                    for (uint j = 0; j < n; j++) {
                        uint c = costs[j];
                        if (c > 0 && next < BUDGET) {
                            next = (BUDGET - next <= c) ? BUDGET : (next + c);
                        }
                    }
                }
                if (next == before) break;
                uint prev;
                InterlockedCompareExchange(budget[0], before, next, prev);
                if (prev == before) break;
                before = prev;
            }
            if (all_fit && before < BUDGET) {
                group_all_fit = 1u;
            } else {
                uint at = before;
                for (uint k = 0; k < n; k++) {
                    uint c = costs[k];
                    uint fit = 1;
                    if (c > 0) {
                        fit = (at < BUDGET && BUDGET - at >= c) ? 1u : 0u;
                        at = (at >= BUDGET || BUDGET - at <= c) ? BUDGET : (at + c);
                    }
                    fits[k] = fit;
                }
            }
        }
    }
    GroupMemoryBarrierWithGroupSync();
    bool over = active && group_all_fit == 0u && fits[gi] == 0u;
    if (active) {
        bool changed;
        if (rkind <= 1) {
            uint2 out2 = over ? uint2(0, 0) : draw_counts;
            changed = out2.x != orig.x || out2.y != orig.y;
        } else {
            uint3 out3 = over ? uint3(0, 0, 0) : groups;
            changed = out3.x != orig.x || out3.y != orig.y || out3.z != orig.z;
        }
        if (changed) {
            uint was;
            InterlockedAdd(changed_count, 1u, was);
        }
    }
    GroupMemoryBarrierWithGroupSync();
    if (gi == 0 && n > 0) {
        uint was;
        if (rkind > 2 && all_asked != 0) {
            InterlockedMax(budget[1], largest_asked, was);
            InterlockedAdd(budget[2], all_asked, was);
        }
        InterlockedAdd(budget[6], n, was);
        if (changed_count != 0) {
            InterlockedAdd(budget[5], changed_count, was);
        }
    }
    if (!active) {
        return;
    }
    if (rkind <= 1) {
        if (over) {
            draw_counts = uint2(0, 0);
        }
        dst_args[dst_at] = draw_counts.x;
        dst_args[dst_at + 1u] = draw_counts.y;
        for (uint off = 2u; off < stride_words; off += 1u) {
            dst_args[dst_at + off] = src_args[src_at + off];
        }
    } else {
        if (over) {
            groups = uint3(0, 0, 0);
        }
        if (split) {
            for (uint part = 0; part < SPLIT; part++) {
                uint before = part * 65535u;
                uint x = groups.x > before ? min(groups.x - before, 65535u) : 0u;
                dst_args[dst_at + part * 3u] = x;
                dst_args[dst_at + part * 3u + 1u] = groups.y;
                dst_args[dst_at + part * 3u + 2u] = groups.z;
            }
            return;
        }
        dst_args[dst_at] = groups.x;
        dst_args[dst_at + 1u] = groups.y;
        dst_args[dst_at + 2u] = groups.z;
        for (uint off = 3u; off < stride_words; off += 1u) {
            dst_args[dst_at + off] = src_args[src_at + off];
        }
    }
}
"#;

/// Parses `DARNER_INDIRECT_CLAMP` (defaults to `false`; opt-in via `1`/`true`/`on`/`yes`).
pub(crate) fn flag_enabled(value: Option<&str>) -> bool {
    value.is_some_and(|v| {
        matches!(
            v.trim().to_ascii_lowercase().as_str(),
            "1" | "true" | "on" | "yes"
        )
    })
}

/// Whether GPU indirect argument clamping is enabled (`DARNER_INDIRECT_CLAMP`, default off; opt-in for TDR debugging).
pub(crate) fn enabled() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        let on = flag_enabled(std::env::var("DARNER_INDIRECT_CLAMP").ok().as_deref());
        tracing::info!(
            on,
            "indirect: GPU argument clamping is {} (DARNER_INDIRECT_CLAMP)",
            if on { "on" } else { "off" }
        );
        on
    })
}

/// Minimum record byte stride for a supported PC indirect argument `kind`:
/// - `0`: Draw (16 bytes)
/// - `1`: DrawIndexed (20 bytes)
/// - `2`: Dispatch (12 bytes)
/// - `3`: DispatchMesh (12 bytes)
pub(crate) fn min_stride(kind: u32) -> Option<u32> {
    match kind {
        0 => Some(16),
        1 => Some(20),
        2 | 3 => Some(12),
        _ => None,
    }
}

/// Validates record alignment and returns the scratch byte size `stride * records`.
pub(crate) fn validate_layout(
    (kind, stride, records): (u32, u32, u32),
    src_offset: u64,
    count_offset: Option<u64>,
) -> Option<u64> {
    let min = min_stride(kind)?;
    if stride < min || !stride.is_multiple_of(4) || !src_offset.is_multiple_of(4) {
        return None;
    }
    if count_offset.is_some_and(|off| !off.is_multiple_of(4)) {
        return None;
    }
    let bytes = u64::from(stride).checked_mul(u64::from(records))?;
    (bytes <= u64::from(u32::MAX)).then_some(bytes)
}

/// Effective indirect record count bounded by `min(max_records, count_buf)` when a count buffer is present.
#[cfg(test)]
pub(crate) fn effective_count(max_records: u32, count_value: Option<u32>) -> u32 {
    match count_value {
        Some(c) => max_records.min(c),
        None => max_records,
    }
}

/// CPU-side equivalent of the HLSL draw / draw-indexed clamp: returns `(clamped_count, clamped_instances, cost)`.
#[cfg(test)]
pub(crate) fn clamp_draw(count: u32, instances: u32) -> (u32, u32, u32) {
    if count >= MOST_DRAW {
        return (0, 0, 0);
    }
    let clamped_instances = instances.min(MAX_DRAW_WORK / count.max(1));
    let cost = count.saturating_mul(clamped_instances);
    (count, clamped_instances, cost)
}

/// CPU-side equivalent of the HLSL compute dispatch clamp: returns `(clamped_groups, cost)`.
#[cfg(test)]
pub(crate) fn clamp_dispatch(given: [u32; 3], split: bool) -> ([u32; 3], u32) {
    let mut g = [given[0].min(MAX_DIM), given[1].min(MAX_DIM), given[2].min(MAX_DIM)];
    if split && g[1] <= 1 && g[2] <= 1 && given[0] <= GROUPS {
        g[0] = given[0].min(SPLIT * MAX_DIM);
    }
    if g[2] != 0 && u64::from(g[0]) * u64::from(g[1]) > u64::from(GROUPS / g[2]) {
        g = [0, 0, 0];
    }
    let cost = if split { 0 } else { g[0].saturating_mul(g[1]).saturating_mul(g[2]).saturating_mul(64) };
    (g, cost)
}

/// CPU-side equivalent of the HLSL mesh dispatch clamp: returns `(clamped_groups, cost)`.
#[cfg(test)]
pub(crate) fn clamp_mesh(given: [u32; 3]) -> ([u32; 3], u32) {
    if given[0] > MAX_DIM {
        return ([0, 0, 0], 0);
    }
    let g = [given[0], given[1].min(1), given[2].min(1)];
    let cost = g[0].saturating_mul(g[1]).saturating_mul(g[2]).saturating_mul(128);
    (g, cost)
}

/// CPU-side model of the per-list saturating budget tracker (mirrors the HLSL group-shared CAS walk).
#[cfg(test)]
#[derive(Clone, Copy, Debug, Default)]
pub(crate) struct Budget {
    used: u32,
}

#[cfg(test)]
impl Budget {
    pub(crate) fn used(self) -> u32 {
        self.used
    }

    /// Charges a batch of record costs in lane order, saturating at [`BUDGET`] without 32-bit wraparound.
    /// Returns a `bool` per record indicating whether it fit within the list budget.
    pub(crate) fn charge_batch(&mut self, costs: &[u32]) -> Vec<bool> {
        let mut fits = Vec::with_capacity(costs.len());
        let mut at = self.used;
        for &c in costs {
            if c == 0 {
                fits.push(true);
            } else {
                let fit = at < BUDGET && BUDGET - at >= c;
                at = if at >= BUDGET || BUDGET - at <= c { BUDGET } else { at + c };
                fits.push(fit);
            }
        }
        self.used = at;
        fits
    }
}

/// Compiled GPU clamp pipeline bound to one `ID3D12Device`.
pub(crate) struct Clamp {
    root: ID3D12RootSignature,
    pso: ID3D12PipelineState,
}

// SAFETY: D3D12 root signatures and pipeline states are free-threaded.
unsafe impl Send for Clamp {}
// SAFETY: as above.
unsafe impl Sync for Clamp {}

type D3DCompileFn = unsafe extern "system" fn(
    p_src_data: *const c_void,
    src_data_size: usize,
    p_source_name: *const u8,
    p_defines: *const c_void,
    p_include: *const c_void,
    p_entrypoint: *const u8,
    p_target: *const u8,
    flags1: u32,
    flags2: u32,
    pp_code: *mut *mut c_void,
    pp_error_msgs: *mut *mut c_void,
) -> HRESULT;

fn load_d3dcompile() -> Option<D3DCompileFn> {
    static FN: OnceLock<Option<D3DCompileFn>> = OnceLock::new();
    *FN.get_or_init(|| {
        // SAFETY: loading standard Windows system DLL `d3dcompiler_47.dll` and looking up `D3DCompile`.
        unsafe {
            let module = LoadLibraryA(c"d3dcompiler_47.dll".as_ptr().cast());
            if module.is_null() {
                tracing::warn!("indirect clamp: d3dcompiler_47.dll not found; falling back to direct ExecuteIndirect");
                return None;
            }
            let proc = GetProcAddress(module, c"D3DCompile".as_ptr().cast())?;
            Some(std::mem::transmute::<unsafe extern "system" fn() -> isize, D3DCompileFn>(proc))
        }
    })
}

fn compile_hlsl(source: &str) -> Result<ID3DBlob, String> {
    let compile = load_d3dcompile().ok_or_else(|| "D3DCompile unavailable".to_owned())?;
    let mut code_ptr: *mut c_void = std::ptr::null_mut();
    let mut err_ptr: *mut c_void = std::ptr::null_mut();
    // SAFETY: valid C strings and output pointers; `D3DCompile` writes owned COM pointers on success/error.
    let hr = unsafe {
        compile(
            source.as_ptr().cast(),
            source.len(),
            c"clamp".as_ptr().cast(),
            std::ptr::null(),
            std::ptr::null(),
            c"main".as_ptr().cast(),
            c"cs_5_1".as_ptr().cast(),
            0,
            0,
            &mut code_ptr,
            &mut err_ptr,
        )
    };
    if hr.is_err() {
        let mut msg = format!("D3DCompile failed ({hr:?})");
        if !err_ptr.is_null() {
            // SAFETY: `D3DCompile` returned a valid `ID3DBlob` COM pointer.
            let err_blob = unsafe { ID3DBlob::from_raw(err_ptr) };
            // SAFETY: reading the blob's own byte buffer.
            let bytes = unsafe {
                std::slice::from_raw_parts(err_blob.GetBufferPointer().cast::<u8>(), err_blob.GetBufferSize())
            };
            msg = format!("{msg}: {}", String::from_utf8_lossy(bytes));
        }
        return Err(msg);
    }
    if !err_ptr.is_null() {
        // SAFETY: release any warning blob returned alongside success.
        let _ = unsafe { ID3DBlob::from_raw(err_ptr) };
    }
    if code_ptr.is_null() {
        return Err("D3DCompile returned null bytecode".to_owned());
    }
    // SAFETY: `D3DCompile` succeeded and returned an owned `ID3DBlob`.
    Ok(unsafe { ID3DBlob::from_raw(code_ptr) })
}

fn root_param_constants(shader_register: u32, num_32bit_values: u32) -> D3D12_ROOT_PARAMETER {
    D3D12_ROOT_PARAMETER {
        ParameterType: D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS,
        Anonymous: D3D12_ROOT_PARAMETER_0 {
            Constants: D3D12_ROOT_CONSTANTS {
                ShaderRegister: shader_register,
                RegisterSpace: 0,
                Num32BitValues: num_32bit_values,
            },
        },
        ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
    }
}

fn root_param_descriptor(param_type: D3D12_ROOT_PARAMETER_TYPE, shader_register: u32) -> D3D12_ROOT_PARAMETER {
    D3D12_ROOT_PARAMETER {
        ParameterType: param_type,
        Anonymous: D3D12_ROOT_PARAMETER_0 {
            Descriptor: D3D12_ROOT_DESCRIPTOR {
                ShaderRegister: shader_register,
                RegisterSpace: 0,
            },
        },
        ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
    }
}

fn create_root_signature(device: &ID3D12Device) -> Result<ID3D12RootSignature, String> {
    let params = [
        root_param_constants(0, 6),
        root_param_descriptor(D3D12_ROOT_PARAMETER_TYPE_SRV, 0),
        root_param_descriptor(D3D12_ROOT_PARAMETER_TYPE_SRV, 1),
        root_param_descriptor(D3D12_ROOT_PARAMETER_TYPE_UAV, 0),
        root_param_descriptor(D3D12_ROOT_PARAMETER_TYPE_UAV, 1),
    ];
    let desc = D3D12_ROOT_SIGNATURE_DESC {
        NumParameters: params.len() as u32,
        pParameters: params.as_ptr(),
        NumStaticSamplers: 0,
        pStaticSamplers: std::ptr::null(),
        Flags: D3D12_ROOT_SIGNATURE_FLAG_NONE,
    };
    let mut blob: Option<ID3DBlob> = None;
    let mut err_blob: Option<ID3DBlob> = None;
    // SAFETY: `desc` and `params` live through serialization.
    unsafe { D3D12SerializeRootSignature(&desc, D3D_ROOT_SIGNATURE_VERSION_1, &mut blob, Some(&mut err_blob)) }
        .map_err(|e| format!("D3D12SerializeRootSignature: {e}"))?;
    let blob = blob.ok_or_else(|| "D3D12SerializeRootSignature returned empty blob".to_owned())?;
    // SAFETY: reading the serialized root signature bytes.
    let bytes = unsafe { std::slice::from_raw_parts(blob.GetBufferPointer().cast::<u8>(), blob.GetBufferSize()) };
    // SAFETY: valid serialized root signature bytes on `device`.
    unsafe { device.CreateRootSignature(0, bytes) }.map_err(|e| format!("CreateRootSignature: {e}"))
}

impl Clamp {
    /// Compiles the clamp shader and creates its root signature and compute PSO on `device`.
    pub(crate) fn new(device: &ID3D12Device) -> Option<Self> {
        let code = match compile_hlsl(SOURCE) {
            Ok(c) => c,
            Err(why) => {
                tracing::warn!(why, "indirect clamp: shader compile failed; falling back to direct ExecuteIndirect");
                return None;
            }
        };
        let root = match create_root_signature(device) {
            Ok(r) => r,
            Err(why) => {
                tracing::warn!(why, "indirect clamp: root signature failed; falling back to direct ExecuteIndirect");
                return None;
            }
        };
        // SAFETY: `code` bytes live through `CreateComputePipelineState`.
        let pso = unsafe {
            let bytes = std::slice::from_raw_parts(code.GetBufferPointer().cast::<u8>(), code.GetBufferSize());
            let desc = D3D12_COMPUTE_PIPELINE_STATE_DESC {
                pRootSignature: std::mem::ManuallyDrop::new(Some(root.clone())),
                CS: D3D12_SHADER_BYTECODE {
                    pShaderBytecode: bytes.as_ptr().cast(),
                    BytecodeLength: bytes.len(),
                },
                ..Default::default()
            };
            device.CreateComputePipelineState(&desc)
        };
        match pso {
            Ok(pso) => Some(Clamp { root, pso }),
            Err(e) => {
                tracing::warn!(error = %e, "indirect clamp: CreateComputePipelineState failed; falling back to direct ExecuteIndirect");
                None
            }
        }
    }
}

/// Device-local scratch + budget pair owned for one command list recording.
struct ScratchBuf {
    args: ID3D12Resource,
    args_bytes: u64,
    args_used: u64,
    budget: ID3D12Resource,
    budget_zeroed: bool,
}

fn create_uav_buffer(device: &ID3D12Device, bytes: u64) -> Option<ID3D12Resource> {
    let heap = D3D12_HEAP_PROPERTIES {
        Type: D3D12_HEAP_TYPE_DEFAULT,
        ..Default::default()
    };
    let desc = D3D12_RESOURCE_DESC {
        Dimension: D3D12_RESOURCE_DIMENSION_BUFFER,
        Alignment: 0,
        Width: bytes.max(256),
        Height: 1,
        DepthOrArraySize: 1,
        MipLevels: 1,
        Format: DXGI_FORMAT_UNKNOWN,
        SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
        Layout: D3D12_TEXTURE_LAYOUT_ROW_MAJOR,
        Flags: D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS,
    };
    let mut res: Option<ID3D12Resource> = None;
    // SAFETY: plain default-heap UAV buffer creation in COMMON state.
    unsafe {
        device
            .CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_COMMON, None, &mut res)
            .ok()?;
    }
    res
}

/// Per-recorder pool of scratch + budget buffers so in-flight GPU lists never alias.
#[derive(Default)]
pub(crate) struct ScratchPool {
    current: Option<ScratchBuf>,
    in_flight: VecDeque<(Instant, ScratchBuf)>,
    free: Vec<ScratchBuf>,
}

impl ScratchPool {
    /// Retires the active list's scratch buffers when the command list closes.
    pub(crate) fn finish_list(&mut self, submitted: bool) {
        if let Some(mut buf) = self.current.take() {
            buf.args_used = 0;
            buf.budget_zeroed = false;
            if submitted {
                self.in_flight.push_back((Instant::now(), buf));
            } else {
                self.free.push(buf);
            }
        }
    }

    fn acquire(&mut self, device: &ID3D12Device, through: impl Fn(Instant) -> bool, need_bytes: u64) -> Option<&mut ScratchBuf> {
        while let Some((when, _)) = self.in_flight.front() {
            if !through(*when) {
                break;
            }
            if let Some((_, buf)) = self.in_flight.pop_front() {
                self.free.push(buf);
            }
        }
        if self.current.is_none() {
            let buf = self.free.pop().or_else(|| {
                let args_bytes = need_bytes.max(SCRATCH_INITIAL);
                let args = create_uav_buffer(device, args_bytes)?;
                let budget = create_uav_buffer(device, BUDGET_BYTES)?;
                Some(ScratchBuf { args, args_bytes, args_used: 0, budget, budget_zeroed: false })
            })?;
            self.current = Some(buf);
        }
        let cur = self.current.as_mut()?;
        let aligned = (cur.args_used + 3) & !3;
        if aligned + need_bytes > cur.args_bytes {
            // Current buffer full: retire old buffer after GPU completes and allocate a larger one.
            let new_bytes = (cur.args_bytes * 2).max(need_bytes.next_power_of_two()).max(SCRATCH_INITIAL);
            let new_args = create_uav_buffer(device, new_bytes)?;
            let old_args = std::mem::replace(&mut cur.args, new_args);
            let old_budget = cur.budget.clone();
            self.in_flight.push_back((
                Instant::now(),
                ScratchBuf {
                    args: old_args,
                    args_bytes: cur.args_bytes,
                    args_used: 0,
                    budget: old_budget,
                    budget_zeroed: false,
                },
            ));
            cur.args_bytes = new_bytes;
            cur.args_used = 0;
        }
        Some(cur)
    }

    /// Clamps `records` indirect argument records of `kind` (`0..=3`) from `src` into a
    /// device-local scratch slot in `list`, emits a global barrier so the clamped arguments are
    /// visible to `ExecuteIndirect`, and returns `(dst_resource, dst_offset)`.
    ///
    /// Caller must re-bind its pipeline state and compute root signature afterwards because this
    /// dispatches the clamp compute shader on `list`.
    #[allow(clippy::too_many_arguments)]
    pub(crate) fn clamp_record(
        &mut self,
        device: &ID3D12Device,
        clamp: &Clamp,
        list: &ID3D12GraphicsCommandList7,
        through: impl Fn(Instant) -> bool,
        kind: u32,
        stride: u32,
        records: u32,
        src: (&ID3D12Resource, u64),
        count: Option<(&ID3D12Resource, u64)>,
    ) -> Option<(ID3D12Resource, u64)> {
        let bytes = validate_layout((kind, stride, records), src.1, count.map(|(_, o)| o))?;
        if records == 0 {
            return None;
        }
        let cur = self.acquire(device, through, bytes)?;
        let dst_offset = (cur.args_used + 3) & !3;
        cur.args_used = dst_offset + bytes;

        let global = D3D12_GLOBAL_BARRIER {
            SyncBefore: D3D12_BARRIER_SYNC_ALL,
            SyncAfter: D3D12_BARRIER_SYNC_ALL,
            AccessBefore: D3D12_BARRIER_ACCESS_COMMON,
            AccessAfter: D3D12_BARRIER_ACCESS_COMMON,
        };
        let barrier_group = [D3D12_BARRIER_GROUP {
            Type: D3D12_BARRIER_TYPE_GLOBAL,
            NumBarriers: 1,
            Anonymous: D3D12_BARRIER_GROUP_0 { pGlobalBarriers: &global },
        }];

        // SAFETY: all GPU virtual addresses come from live committed buffers owned by `self` or `src`/`count`.
        unsafe {
            let budget_va = cur.budget.GetGPUVirtualAddress();
            if !cur.budget_zeroed {
                let zeros: [D3D12_WRITEBUFFERIMMEDIATE_PARAMETER; BUDGET_WORDS as usize] =
                    std::array::from_fn(|i| D3D12_WRITEBUFFERIMMEDIATE_PARAMETER {
                        Dest: budget_va + (i as u64) * 4,
                        Value: 0,
                    });
                list.WriteBufferImmediate(BUDGET_WORDS, zeros.as_ptr(), None);
                list.Barrier(&barrier_group);
                cur.budget_zeroed = true;
            }
            let src_va = src.0.GetGPUVirtualAddress();
            let dst_va = cur.args.GetGPUVirtualAddress() + dst_offset;
            let (has_count, count_va, count_off) = match count {
                Some((buf, off)) => (1u32, buf.GetGPUVirtualAddress(), off as u32),
                None => (0u32, src_va, 0u32),
            };
            let constants = [kind, stride, records, src.1 as u32, has_count, count_off];
            list.SetPipelineState(&clamp.pso);
            list.SetComputeRootSignature(&clamp.root);
            list.SetComputeRoot32BitConstants(0, constants.len() as u32, constants.as_ptr().cast(), 0);
            list.SetComputeRootShaderResourceView(1, src_va);
            list.SetComputeRootShaderResourceView(2, count_va);
            list.SetComputeRootUnorderedAccessView(3, dst_va);
            list.SetComputeRootUnorderedAccessView(4, budget_va);
            list.Dispatch(records.div_ceil(64), 1, 1);
            // Order the clamp UAV write before the following ExecuteIndirect read.
            list.Barrier(&barrier_group);
        }
        Some((cur.args.clone(), dst_offset))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn layout_validation_checks_kind_stride_alignment_and_overflow() {
        assert_eq!(min_stride(0), Some(16));
        assert_eq!(min_stride(1), Some(20));
        assert_eq!(min_stride(2), Some(12));
        assert_eq!(min_stride(3), Some(12));
        assert_eq!(min_stride(4), None);

        assert_eq!(validate_layout((0, 16, 4), 0, None), Some(64));
        assert_eq!(validate_layout((1, 20, 2), 8, Some(12)), Some(40));
        assert_eq!(validate_layout((2, 12, 1), 0, None), Some(12));
        assert_eq!(validate_layout((3, 12, 10), 4, Some(0)), Some(120));

        // Too-small stride, unaligned stride/offsets, and overflow are rejected.
        assert_eq!(validate_layout((0, 12, 1), 0, None), None);
        assert_eq!(validate_layout((1, 16, 1), 0, None), None);
        assert_eq!(validate_layout((0, 18, 1), 0, None), None);
        assert_eq!(validate_layout((0, 16, 1), 2, None), None);
        assert_eq!(validate_layout((0, 16, 1), 0, Some(2)), None);
        assert_eq!(validate_layout((0, 16, u32::MAX), 0, None), None);
    }

    #[test]
    fn count_buffer_bounds_effective_record_count() {
        assert_eq!(effective_count(100, None), 100);
        assert_eq!(effective_count(100, Some(12)), 12);
        assert_eq!(effective_count(100, Some(500)), 100);
        assert_eq!(effective_count(100, Some(0)), 0);
    }

    #[test]
    fn draw_clamp_rejects_unfilled_slots_and_caps_instances() {
        assert_eq!(clamp_draw(3000, 4), (3000, 4, 12_000));
        // Unfilled all-ones / >= MOST_DRAW record runs empty and charges nothing.
        assert_eq!(clamp_draw(MOST_DRAW, 1), (0, 0, 0));
        assert_eq!(clamp_draw(u32::MAX, u32::MAX), (0, 0, 0));
        // Instances capped so count * instances <= MAX_DRAW_WORK (1 << 26).
        let (c, i, cost) = clamp_draw(1024, 1_000_000);
        assert_eq!(c, 1024);
        assert_eq!(i, MAX_DRAW_WORK / 1024);
        assert_eq!(cost, c * i);
    }

    #[test]
    fn dispatch_and_mesh_clamps_enforce_hardware_limits() {
        assert_eq!(clamp_dispatch([128, 1, 1], false), ([128, 1, 1], 128 * 64));
        // Exceeding GROUPS product runs empty.
        assert_eq!(clamp_dispatch([65_535, 65_535, 1], false), ([0, 0, 0], 0));
        // Split 1D dispatch allows up to SPLIT * 65535 and charges 0 to the shared budget.
        assert_eq!(clamp_dispatch([115_200, 1, 1], true), ([115_200, 1, 1], 0));
        assert_eq!(clamp_dispatch([u32::MAX, 1, 1], true), ([65_535, 1, 1], 0));

        // Mesh dispatches are 1D and <= 65535 groups.
        assert_eq!(clamp_mesh([256, 4, 2]), ([256, 1, 1], 256 * 128));
        assert_eq!(clamp_mesh([65_536, 1, 1]), ([0, 0, 0], 0));
        assert_eq!(clamp_mesh([u32::MAX, u32::MAX, u32::MAX]), ([0, 0, 0], 0));
    }

    #[test]
    fn list_budget_saturates_without_wraparound_in_lane_order() {
        let mut budget = Budget::default();
        let half = BUDGET / 2;
        assert_eq!(budget.charge_batch(&[half, half]), vec![true, true]);
        assert_eq!(budget.used(), BUDGET);
        // Further non-zero records past the budget run empty; zero-cost records still pass.
        assert_eq!(budget.charge_batch(&[0, 1, 100]), vec![true, false, false]);
        assert_eq!(budget.used(), BUDGET);

        // Overflowing single record saturates without wrapping 32-bit unsigned arithmetic.
        let mut b2 = Budget::default();
        assert_eq!(b2.charge_batch(&[BUDGET - 10, u32::MAX, 5]), vec![true, false, false]);
        assert_eq!(b2.used(), BUDGET);
    }

    #[test]
    fn env_flag_defaults_off_and_supports_opt_in() {
        assert!(!flag_enabled(None));
        assert!(!flag_enabled(Some("")));
        assert!(!flag_enabled(Some("0")));
        assert!(!flag_enabled(Some("off")));
        assert!(!flag_enabled(Some("FALSE")));
        assert!(!flag_enabled(Some("no")));
        assert!(!flag_enabled(Some("unexpected")));

        assert!(flag_enabled(Some("1")));
        assert!(flag_enabled(Some("true")));
        assert!(flag_enabled(Some("TRUE")));
        assert!(flag_enabled(Some(" true ")));
        assert!(flag_enabled(Some("on")));
        assert!(flag_enabled(Some("ON")));
        assert!(flag_enabled(Some("yes")));
        assert!(flag_enabled(Some("YES")));
    }
}
