//! Compute pass combining title reactive/transparency masks with a 3x3 firefly contrast guard
//! (`DLSS.Input.Bias.Current.Color.Mask`) and sanitizing `InColor` (`!isfinite || < 0 -> 0`, clamp `65000.0`)
//! for DLSS Ray Reconstruction.
//!
//! Ported from LMB 0.8.1 (`crates/larp-gpu/src/dlss/mask_combine.rs`, GPL-3.0-or-later).

use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering::*};
use std::sync::{Mutex, OnceLock, PoisonError};

use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::*;
use windows::core::Interface;

use super::compile::{self, STATE_COMMON, STATE_CS_SRV, STATE_CS_UAV};
use super::retire;
use crate::d3d::err;

const GROUP: u32 = 8;
const HEAPS: usize = 16;
const VIEWS: u32 = 5;

const ROOT: &str = "RootConstants(num32BitConstants=9, b0), DescriptorTable(SRV(t0, numDescriptors=3), UAV(u0, numDescriptors=2))";

const SOURCE: &str = r#"
cbuffer Constants : register(b0)
{
    uint width;
    uint height;
    uint r_max_x;
    uint r_max_y;
    uint t_max_x;
    uint t_max_y;
    uint flags;
    uint c_max_x;
    uint c_max_y;
};
Texture2D<float4> reactive_in : register(t0);
Texture2D<float4> transparency_in : register(t1);
Texture2D<float4> color_in : register(t2);
RWTexture2D<float> mask_out : register(u0);
RWTexture2D<float4> color_out : register(u1);

static const uint FLAG_NO_REACTIVE = 1u;
static const uint FLAG_NO_TRANSPARENCY = 2u;
static const uint FLAG_WRITE_COLOR = 4u;
static const uint FLAG_WRITE_MASK = 8u;

float clean_mask(float v)
{
    return isfinite(v) ? saturate(v) : 0.0;
}

float3 sanitize_rgb(float3 c)
{
    float3 r = float3(
        isfinite(c.x) && c.x >= 0.0 ? c.x : 0.0,
        isfinite(c.y) && c.y >= 0.0 ? c.y : 0.0,
        isfinite(c.z) && c.z >= 0.0 ? c.z : 0.0
    );
    return min(r, 65000.0);
}

[RootSignature(LARP_MASK_ROOT)]
[numthreads(8, 8, 1)]
void larp_rr_mask(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= width || id.y >= height)
        return;

    float firefly = 0.0;
    uint2 cq = min(id.xy, uint2(c_max_x, c_max_y));
    float4 col = color_in.Load(int3(cq, 0));
    float3 rgb = sanitize_rgb(col.rgb);
    if ((flags & FLAG_WRITE_COLOR) != 0u)
    {
        float a = isfinite(col.a) ? col.a : 1.0;
        color_out[id.xy] = float4(rgb, a);
    }

    if ((flags & FLAG_WRITE_MASK) != 0u)
    {
        float luma = dot(rgb, float3(0.2126, 0.7152, 0.0722));
        if (luma > 4.0)
        {
            float n_sum = 0.0;
            float n_cnt = 0.0;
            [unroll] for (int dy = -1; dy <= 1; ++dy)
            {
                [unroll] for (int dx = -1; dx <= 1; ++dx)
                {
                    if (dx == 0 && dy == 0)
                        continue;
                    int2 q = clamp(int2(cq) + int2(dx, dy), int2(0, 0), int2(int(c_max_x), int(c_max_y)));
                    float3 n_rgb = sanitize_rgb(color_in.Load(int3(q, 0)).rgb);
                    n_sum += dot(n_rgb, float3(0.2126, 0.7152, 0.0722));
                    n_cnt += 1.0;
                }
            }
            if (n_cnt > 0.0)
            {
                float neighbor_mean = n_sum / n_cnt;
                if (luma > max(neighbor_mean * 2.5, 2.0))
                {
                    float ratio = luma / max(neighbor_mean, 0.25);
                    float contrast = saturate((ratio - 2.5) / 1.5);
                    firefly = saturate((luma - 4.0) / 12.0) * 0.85 * contrast;
                }
            }
        }
        uint2 rq = min(id.xy, uint2(r_max_x, r_max_y));
        uint2 tq = min(id.xy, uint2(t_max_x, t_max_y));
        float r = (flags & FLAG_NO_REACTIVE) != 0u ? 0.0 : clean_mask(reactive_in.Load(int3(rq, 0)).x);
        float4 ts = transparency_in.Load(int3(tq, 0));
        float t = (flags & FLAG_NO_TRANSPARENCY) != 0u ? 0.0 : max(clean_mask(ts.x), clean_mask(ts.w));
        mask_out[id.xy] = saturate(max(max(r, t), firefly));
    }
}
"#;

struct Pass {
    root: ID3D12RootSignature,
    pso: ID3D12PipelineState,
    heaps: [ID3D12DescriptorHeap; HEAPS],
    step: usize,
    dummy_mask: ID3D12Resource,
}

// SAFETY: D3D12 objects are free-threaded; descriptor heap slots rotate across `HEAPS`.
unsafe impl Send for Pass {}
// SAFETY: as above.
unsafe impl Sync for Pass {}

#[derive(Clone)]
pub(crate) struct Outputs {
    pub(crate) size: [u32; 2],
    pub(crate) color_format: DXGI_FORMAT,
    pub(crate) mask: ID3D12Resource,
    pub(crate) color: ID3D12Resource,
}

// SAFETY: D3D12 resources are free-threaded.
unsafe impl Send for Outputs {}

static MADE: OnceLock<Option<Pass>> = OnceLock::new();
static STARTED: AtomicBool = AtomicBool::new(false);
static NEXT_HEAP: AtomicUsize = AtomicUsize::new(0);
static OUTPUTS: Mutex<Option<Outputs>> = Mutex::new(None);

fn mask_enabled() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        !matches!(std::env::var("LARP_DLSS_RR_MASK").ok().as_deref().map(|s| s.trim().to_ascii_lowercase()).as_deref(), Some("0" | "off" | "false"))
    })
}

fn sanitize_enabled() -> bool {
    static ON: OnceLock<bool> = OnceLock::new();
    *ON.get_or_init(|| {
        !matches!(std::env::var("LARP_RR_SANITIZE_COLOR").ok().as_deref().map(|s| s.trim().to_ascii_lowercase()).as_deref(), Some("0" | "off" | "false"))
    })
}

fn make_pass() -> Option<Pass> {
    let device = crate::render::device()?;
    let src = format!("#define LARP_MASK_ROOT \"{ROOT}\"\n{SOURCE}");
    let dxbc = match compile::compile_cs(&src, c"larp_rr_mask", c"cs_5_1") {
        Ok(b) => b,
        Err(e) => {
            tracing::warn!("DLSS Ray Reconstruction: mask_combine compile failed: {e}");
            return None;
        }
    };
    let (root, pso) = match compile::create_compute_pso(&device, &dxbc) {
        Ok(pair) => pair,
        Err(e) => {
            tracing::warn!("DLSS Ray Reconstruction: mask_combine PSO failed: {e}");
            return None;
        }
    };
    let mut heaps = Vec::with_capacity(HEAPS);
    for _ in 0..HEAPS {
        let desc = D3D12_DESCRIPTOR_HEAP_DESC {
            Type: D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV,
            NumDescriptors: VIEWS,
            Flags: D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE,
            NodeMask: 0,
        };
        let heap: ID3D12DescriptorHeap = match unsafe { device.CreateDescriptorHeap(&desc) }.map_err(err("mask_combine heap")) {
            Ok(h) => h,
            Err(e) => {
                tracing::warn!("DLSS Ray Reconstruction: {e}");
                return None;
            }
        };
        heaps.push(heap);
    }
    let dummy_mask = match compile::create_committed_2d(&device, [1, 1], DXGI_FORMAT_R8_UNORM, D3D12_RESOURCE_FLAG_NONE) {
        Ok(t) => t,
        Err(e) => {
            tracing::warn!("DLSS Ray Reconstruction: mask_combine dummy alloc failed: {e}");
            return None;
        }
    };
    let step = unsafe { device.GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV) } as usize;
    tracing::info!(mask = mask_enabled(), sanitize = sanitize_enabled(), "DLSS Ray Reconstruction: mask_combine compute pass ready");
    Some(Pass {
        root,
        pso,
        heaps: heaps.try_into().ok()?,
        step,
        dummy_mask,
    })
}

pub(crate) fn prepare() {
    if (!mask_enabled() && !sanitize_enabled()) || MADE.get().is_some() || STARTED.swap(true, AcqRel) {
        return;
    }
    let spawned = std::thread::Builder::new().name("hustler-rr-mask".into()).spawn(|| {
        let _ = MADE.set(make_pass());
    });
    if spawned.is_err() {
        let _ = MADE.set(None);
    }
}

pub(crate) fn clear() {
    let old = OUTPUTS.lock().unwrap_or_else(PoisonError::into_inner).take();
    retire::defer(old);
}

fn ensure_outputs(device: &ID3D12Device, size: [u32; 2], color_format: DXGI_FORMAT) -> Result<Outputs, String> {
    {
        let guard = OUTPUTS.lock().unwrap_or_else(PoisonError::into_inner);
        if let Some(out) = guard.as_ref()
            && out.size == size
            && out.color_format == color_format
        {
            return Ok(out.clone());
        }
    }
    let uav = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
    let out = Outputs {
        size,
        color_format,
        mask: compile::create_committed_2d(device, size, DXGI_FORMAT_R8_UNORM, uav)?,
        color: compile::create_committed_2d(device, size, color_format, uav)?,
    };
    let old = OUTPUTS.lock().unwrap_or_else(PoisonError::into_inner).replace(out.clone());
    retire::defer(old);
    Ok(out)
}

fn srv_2d(format: DXGI_FORMAT) -> D3D12_SHADER_RESOURCE_VIEW_DESC {
    D3D12_SHADER_RESOURCE_VIEW_DESC {
        Format: format,
        ViewDimension: D3D12_SRV_DIMENSION_TEXTURE2D,
        Shader4ComponentMapping: D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING,
        Anonymous: D3D12_SHADER_RESOURCE_VIEW_DESC_0 {
            Texture2D: D3D12_TEX2D_SRV { MipLevels: 1, ..Default::default() },
        },
    }
}

fn uav_2d(format: DXGI_FORMAT) -> D3D12_UNORDERED_ACCESS_VIEW_DESC {
    D3D12_UNORDERED_ACCESS_VIEW_DESC {
        Format: format,
        ViewDimension: D3D12_UAV_DIMENSION_TEXTURE2D,
        Anonymous: D3D12_UNORDERED_ACCESS_VIEW_DESC_0 { Texture2D: D3D12_TEX2D_UAV { MipSlice: 0, PlaneSlice: 0 } },
    }
}

pub(crate) struct Prep {
    pub(crate) mask: Option<ID3D12Resource>,
    pub(crate) color: Option<ID3D12Resource>,
}

/// Prepared descriptors and barrier resources for one `mask_combine` dispatch.
pub(crate) struct Prepared {
    pass: &'static Pass,
    heap: ID3D12DescriptorHeap,
    gpu_start: u64,
    render: [u32; 2],
    constants: [u32; 9],
    pub(crate) prep: Prep,
    pub(crate) srvs: [ID3D12Resource; 3],
    pub(crate) uavs: [ID3D12Resource; 2],
}

impl Prepared {
    /// Emits `mask_combine` compute work assuming `srvs` are in `CS_SRV` and `uavs` are in `CS_UAV`.
    pub(crate) unsafe fn dispatch(&self, list: &ID3D12GraphicsCommandList7) {
        // SAFETY: caller ensures open command list, live resources, and transitioned layouts.
        unsafe {
            list.SetDescriptorHeaps(&[Some(self.heap.clone())]);
            list.SetComputeRootSignature(&self.pass.root);
            list.SetPipelineState(&self.pass.pso);
            list.SetComputeRoot32BitConstants(0, self.constants.len() as u32, self.constants.as_ptr().cast(), 0);
            list.SetComputeRootDescriptorTable(1, D3D12_GPU_DESCRIPTOR_HANDLE { ptr: self.gpu_start });
            list.Dispatch(self.render[0].div_ceil(GROUP), self.render[1].div_ceil(GROUP), 1);
        }
    }

    /// Emits `mask_combine` with its own `COMMON -> CS -> COMMON` barriers (fallback path).
    pub(crate) unsafe fn dispatch_with_barriers(&self, list: &ID3D12GraphicsCommandList7) {
        let mut to_pass: [D3D12_TEXTURE_BARRIER; 5] = std::array::from_fn(|_| D3D12_TEXTURE_BARRIER::default());
        let mut to_home: [D3D12_TEXTURE_BARRIER; 5] = std::array::from_fn(|_| D3D12_TEXTURE_BARRIER::default());
        let mut n = 0usize;
        for (i, s) in self.srvs.iter().enumerate() {
            if self.srvs[..i].iter().any(|prev| prev.as_raw() == s.as_raw()) {
                continue;
            }
            to_pass[n] = compile::texture_barrier(s, STATE_COMMON, STATE_CS_SRV);
            to_home[n] = compile::texture_barrier(s, STATE_CS_SRV, STATE_COMMON);
            n += 1;
        }
        for u in &self.uavs {
            to_pass[n] = compile::texture_barrier(u, STATE_COMMON, STATE_CS_UAV);
            to_home[n] = compile::texture_barrier(u, STATE_CS_UAV, STATE_COMMON);
            n += 1;
        }
        unsafe {
            compile::emit_texture_barriers(list, &to_pass[..n]);
            self.dispatch(list);
            compile::emit_texture_barriers(list, &to_home[..n]);
        }
    }
}

/// Prepares the RR bias-mask and `InColor` sanitization pass without emitting barriers.
#[allow(clippy::too_many_arguments)]
pub(crate) fn prepare_rr(
    device: &ID3D12Device,
    color: &ID3D12Resource,
    color_format: DXGI_FORMAT,
    color_size: [u32; 2],
    render: [u32; 2],
    reactive: Option<(&ID3D12Resource, DXGI_FORMAT, [u32; 2])>,
    transparency: Option<(&ID3D12Resource, DXGI_FORMAT, [u32; 2])>,
) -> Option<Prepared> {
    let do_mask = mask_enabled();
    let do_color = sanitize_enabled() && matches!(color_format, DXGI_FORMAT_R16G16B16A16_FLOAT | DXGI_FORMAT_R11G11B10_FLOAT | DXGI_FORMAT_R32G32B32A32_FLOAT);
    if !do_mask && !do_color {
        return None;
    }
    let pass = MADE.get().and_then(Option::as_ref)?;
    let outputs = ensure_outputs(device, render, color_format).ok()?;
    let heap_idx = NEXT_HEAP.fetch_add(1, Relaxed) % HEAPS;
    let heap = pass.heaps[heap_idx].clone();
    let (cpu_start, gpu_start) = unsafe { (heap.GetCPUDescriptorHandleForHeapStart().ptr, heap.GetGPUDescriptorHandleForHeapStart().ptr) };
    let cpu_at = |i: usize| D3D12_CPU_DESCRIPTOR_HANDLE { ptr: cpu_start + i * pass.step };
    let (r_res, r_fmt, r_size, no_r) = match reactive {
        Some((res, fmt, sz)) if sz[0] > 0 && sz[1] > 0 => (res.clone(), compile::color_srv_format(fmt, false), sz, false),
        _ => (pass.dummy_mask.clone(), DXGI_FORMAT_R8_UNORM, [1, 1], true),
    };
    let (t_res, t_fmt, t_size, no_t) = match transparency {
        Some((res, fmt, sz)) if sz[0] > 0 && sz[1] > 0 => (res.clone(), compile::color_srv_format(fmt, false), sz, false),
        _ => (pass.dummy_mask.clone(), DXGI_FORMAT_R8_UNORM, [1, 1], true),
    };
    unsafe {
        device.CreateShaderResourceView(&r_res, Some(&srv_2d(r_fmt)), cpu_at(0));
        device.CreateShaderResourceView(&t_res, Some(&srv_2d(t_fmt)), cpu_at(1));
        device.CreateShaderResourceView(color, Some(&srv_2d(color_format)), cpu_at(2));
        device.CreateUnorderedAccessView(&outputs.mask, None, Some(&uav_2d(DXGI_FORMAT_R8_UNORM)), cpu_at(3));
        device.CreateUnorderedAccessView(&outputs.color, None, Some(&uav_2d(color_format)), cpu_at(4));
    }
    let flags = u32::from(no_r) | (u32::from(no_t) << 1) | (u32::from(do_color) << 2) | (u32::from(do_mask) << 3);
    let constants: [u32; 9] = [
        render[0],
        render[1],
        r_size[0].saturating_sub(1),
        r_size[1].saturating_sub(1),
        t_size[0].saturating_sub(1),
        t_size[1].saturating_sub(1),
        flags,
        color_size[0].saturating_sub(1),
        color_size[1].saturating_sub(1),
    ];
    let prep = Prep {
        mask: do_mask.then_some(outputs.mask.clone()),
        color: do_color.then_some(outputs.color.clone()),
    };
    Some(Prepared {
        pass,
        heap,
        gpu_start,
        render,
        constants,
        prep,
        srvs: [r_res, t_res, color.clone()],
        uavs: [outputs.mask, outputs.color],
    })
}

/// Records the RR bias-mask and `InColor` sanitization pass. Returns empty `Prep` gracefully if not ready or disabled.
#[allow(clippy::too_many_arguments, dead_code)]
pub(crate) fn record_rr(
    device: &ID3D12Device,
    list: &ID3D12GraphicsCommandList7,
    color: &ID3D12Resource,
    color_format: DXGI_FORMAT,
    color_size: [u32; 2],
    render: [u32; 2],
    reactive: Option<(&ID3D12Resource, DXGI_FORMAT, [u32; 2])>,
    transparency: Option<(&ID3D12Resource, DXGI_FORMAT, [u32; 2])>,
) -> Prep {
    let Some(p) = prepare_rr(device, color, color_format, color_size, render, reactive, transparency) else {
        return Prep { mask: None, color: None };
    };
    unsafe { p.dispatch_with_barriers(list) };
    p.prep
}
