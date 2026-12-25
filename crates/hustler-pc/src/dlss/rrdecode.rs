//! Compute shader decoding the title's G-buffer and specular hit-distance snapshot into
//! DLSS Ray Reconstruction guide textures (`DiffuseAlbedo`, `SpecularAlbedo`, `GBuffer.Normals`,
//! `DLSSD.SpecularHitDistance`).
//!
//! Single output set in `D3D12_BARRIER_LAYOUT_COMMON` to conserve VRAM on 12 GiB cards (Direct
//! queue Enhanced Barriers serialize each frame's decode before its DLSS-RR evaluation).
//! Ported from LMB 0.8.1 (`crates/larp-gpu/src/rrdecode.rs`, GPL-3.0-or-later).

use std::sync::atomic::{AtomicBool, AtomicU8, AtomicUsize, Ordering::*};
use std::sync::{Mutex, OnceLock, PoisonError};

use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::*;
use windows::core::Interface;

use super::compile::{self, STATE_COMMON, STATE_CS_SRV, STATE_CS_UAV};
use super::gbuffer::Captured;
use super::rrhit::{GpuCamera, Snapshot};
use crate::d3d::err;

const GROUP: u32 = 8;
const HEAPS: usize = 16;
const VIEWS: u32 = 10;

const ROOT: &str = "RootConstants(num32BitConstants=20, b0), DescriptorTable(SRV(t0, numDescriptors=6), UAV(u0, numDescriptors=4))";

const SOURCE: &str = r#"
cbuffer Constants : register(b0)
{
    uint width;
    uint height;
    // bit 0: hit distance snapshot bound; bit 1: depth inverted (1 near); bit 2: depth bound;
    // bits 3..4: hit filter mode (0 = bilateral3, 1 = nearest, 2 = legacy);
    // bit 5: raw trace hit snapshot (`R16G16_FLOAT` signed hit + `R32_UINT` owner mask at `t5`).
    uint flags;
    float near_plane;
    float far_plane;
    uint hit_width;
    uint hit_height;
    uint padding;
    float3 camera_right;
    float projection_x;
    float3 camera_up;
    float projection_y;
    float3 camera_forward;
};
Texture2D<float4> albedo_in : register(t0);
Texture2D<float4> normals_in : register(t1);
Texture2D<float4> specular_in : register(t2);
Texture2D<float4> hit_in : register(t3);
Texture2D<float> depth_in : register(t4);
Texture2D<uint> owner_in : register(t5);
RWTexture2D<float4> albedo_out : register(u0);
RWTexture2D<float4> normal_roughness_out : register(u1);
RWTexture2D<float4> specular_out : register(u2);
RWTexture2D<float> hit_distance_out : register(u3);

bool traced_owner(uint packed_owner)
{
    return (packed_owner & 0x80000000u) != 0u && (packed_owner & 0x20000000u) == 0u && packed_owner != 0xffffffffu;
}

float linear_depth(float d)
{
    float rz = (flags & 2u) != 0u ? d : 1.0 - d;
    if (!(rz > 1e-6) || !isfinite(rz))
        return 0.0;
    return (near_plane * far_plane) / (near_plane + rz * (far_plane - near_plane));
}

float3 oct24(float4 t)
{
    uint3 b = (uint3)round(saturate(t.yzw) * 255.0);
    uint u = b.x | ((b.y & 15u) << 8);
    uint v = (b.y >> 4) | (b.z << 4);
    float2 e = float2(u, v) * (2.0 / 4095.0) - 1.0;
    float3 n = float3(e, 1.0 - abs(e.x) - abs(e.y));
    float f = saturate(-n.z);
    n.x += n.x >= 0.0 ? -f : f;
    n.y += n.y >= 0.0 ? -f : f;
    return normalize(n);
}

float valid_sample(float value, float fallback)
{
    return isfinite(value) && value >= 0.0 ? value : fallback;
}

float3 environment_brdf(float3 f0, float alpha, float n_dot_v)
{
    float nov = saturate(abs(n_dot_v));
    float3 x = float3(1.0, nov, nov * nov * nov);
    float3 y = float3(1.0, alpha, alpha * alpha * alpha);
    float2x2 bias_num = float2x2(0.99044, -1.28514, 1.29678, -0.755907);
    float3x3 bias_den = float3x3(1.0, 2.92338, 59.4188, 20.3225, -27.0302, 222.592, 121.563, 626.13, 316.627);
    float2x2 scale_num = float2x2(0.0365463, 3.32707, 9.0632, -9.04756);
    float3x3 scale_den = float3x3(1.0, 3.59685, -1.36772, 9.04401, -16.3174, 9.22949, 5.56589, 19.7886, -20.2123);
    float bias = dot(mul(bias_num, x.xy), y.xy) / dot(mul(bias_den, x), y);
    float scale = dot(mul(scale_num, x.xy), y.xy) / dot(mul(scale_den, float3(1.0, nov * nov, x.z)), y);
    bias *= saturate(f0.g * 50.0);
    return f0 * max(0.0, scale) + max(0.0, bias);
}

[RootSignature(LARP_RR_ROOT)]
[numthreads(8, 8, 1)]
void larp_rr_decode(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= width || id.y >= height)
        return;
    float3 alb = albedo_in[id.xy].rgb;
    float4 t = normals_in[id.xy];
    float3 s = specular_in[id.xy].rgb;
    bool with_depth = (flags & 4u) != 0u;
    float sky_rz = with_depth ? ((flags & 2u) != 0u ? depth_in[id.xy] : 1.0 - depth_in[id.xy]) : 1.0;
    bool sky = with_depth ? sky_rz <= 0.0 : (!any(alb) && !any(t) && !any(s));
    if (sky)
    {
        albedo_out[id.xy] = float4(0.5, 0.5, 0.5, 1.0);
        normal_roughness_out[id.xy] = 0.0;
        specular_out[id.xy] = float4(0.0, 0.0, 0.0, 1.0);
        hit_distance_out[id.xy] = (flags & 1u) != 0u ? 65504.0 : 0.0;
        return;
    }
    alb = float3(valid_sample(alb.x, 0.0), valid_sample(alb.y, 0.0), valid_sample(alb.z, 0.0));
    albedo_out[id.xy] = float4(alb, 1.0);
    if (!all(isfinite(t)) || any(t < 0.0))
        t = float4(0.0, 0.0, 8.0 / 255.0, 128.0 / 255.0);
    float3 normal = oct24(t);
    float rough = saturate(1.0 - t.x);
    normal_roughness_out[id.xy] = float4(normal, rough);
    s = saturate(float3(valid_sample(s.x, 0.0), valid_sample(s.y, 0.0), valid_sample(s.z, 0.0)));
    float3 squared = s * s;
    float3 f0 = squared * (2.0 - squared);
    float2 ndc = ((float2(id.xy) + 0.5) / float2(width, height) * 2.0 - 1.0) * float2(1.0, -1.0);
    float3 ray = normalize(ndc.x / projection_x * camera_right + ndc.y / projection_y * camera_up + camera_forward);
    specular_out[id.xy] = float4(environment_brdf(f0, rough * rough, dot(normal, -ray)), 1.0);

    uint filter_mode = (flags >> 3u) & 3u;
    bool raw_trace_hit = (flags & 32u) != 0u;
    float max_hit = (isfinite(far_plane) && far_plane > 1.0) ? min(far_plane, 1000.0) : 1000.0;
    float hit = (filter_mode == 2u) ? 64.0 : 0.0;
    if ((flags & 1u) != 0u && hit_width > 0u && hit_height > 0u)
    {
        int2 hit_max = int2(int(hit_width) - 1, int(hit_height) - 1);
        int2 full_max = int2(int(width) - 1, int(height) - 1);
        float2 uv = (float2(id.xy) + 0.5) / float2(width, height);
        int2 hc = clamp(int2(floor(uv * float2(hit_width, hit_height))), int2(0, 0), hit_max);
        bool has_depth = (flags & 4u) != 0u;
        float zc = has_depth ? linear_depth(depth_in[id.xy]) : 0.0;
        float eps = zc > 0.0 ? max(zc * 0.04, 0.08) : 1e9;
        if (filter_mode == 2u)
        {
            if (rough < 0.48)
            {
                float inv_sum = 0.0;
                float w_sum = 0.0;
                [unroll] for (int dy = -2; dy <= 2; ++dy)
                {
                    [unroll] for (int dx = -2; dx <= 2; ++dx)
                    {
                        int2 q = clamp(hc + int2(dx, dy), int2(0, 0), hit_max);
                        if (raw_trace_hit && !traced_owner(owner_in.Load(int3(q, 0))))
                            continue;
                        float raw = hit_in.Load(int3(q, 0)).x;
                        if (raw_trace_hit)
                        {
                            if (!isfinite(raw) || raw < 0.0 || raw <= 0.001)
                                continue;
                        }
                        float d = raw_trace_hit ? raw : abs(raw);
                        if (!isfinite(raw) || d <= 0.001)
                            continue;
                        float w = (dx == 0 && dy == 0) ? 3.0 : 1.0 / (1.0 + 0.5 * float(dx * dx + dy * dy));
                        if (has_depth && zc > 0.0 && (dx != 0 || dy != 0))
                        {
                            int2 dq = clamp(int2(((2u * uint2(q) + 1u) * uint2(width, height) - 1u) / (2u * uint2(hit_width, hit_height))), int2(0, 0), full_max);
                            float zq = linear_depth(depth_in.Load(int3(dq, 0)));
                            if (zq <= 0.0 || abs(zq - zc) > eps)
                                continue;
                        }
                        inv_sum += w / clamp(d, 0.12, 64.0);
                        w_sum += w;
                    }
                }
                if (inv_sum > 0.0)
                    hit = lerp(64.0, clamp(w_sum / inv_sum, 0.12, 64.0), saturate((0.48 - rough) / 0.12));
            }
        }
        else if (rough < 0.85)
        {
            if (filter_mode == 1u)
            {
                if (!raw_trace_hit || traced_owner(owner_in.Load(int3(hc, 0))))
                {
                    float raw = hit_in.Load(int3(hc, 0)).x;
                    if (raw_trace_hit)
                    {
                        if (isfinite(raw) && raw < 0.0)
                            hit = max_hit;
                        else if (isfinite(raw) && raw > 0.001)
                            hit = (raw >= 9999.0) ? max_hit : clamp(raw, 0.05, max_hit);
                    }
                    else
                    {
                        float d = abs(raw);
                        if (isfinite(raw) && d > 0.001)
                            hit = (d >= 9999.0) ? max_hit : clamp(d, 0.05, max_hit);
                    }
                }
            }
            else
            {
                float d_sum = 0.0;
                float w_sum = 0.0;
                bool center_miss = false;
                uint miss_count = 0u;
                [unroll] for (int dy = -1; dy <= 1; ++dy)
                {
                    [unroll] for (int dx = -1; dx <= 1; ++dx)
                    {
                        int2 q = hc + int2(dx, dy);
                        if (q.x < 0 || q.y < 0 || q.x > hit_max.x || q.y > hit_max.y)
                            continue;
                        if (raw_trace_hit && !traced_owner(owner_in.Load(int3(q, 0))))
                            continue;
                        float raw = hit_in.Load(int3(q, 0)).x;
                        if (!isfinite(raw))
                            continue;
                        bool is_miss = raw_trace_hit ? (raw < 0.0 || raw >= 9999.0) : (abs(raw) >= 9999.0);
                        float d = raw_trace_hit ? raw : abs(raw);
                        if (!is_miss && d <= 0.001)
                            continue;
                        if (dx != 0 || dy != 0)
                        {
                            int2 dq = clamp(int2(((2u * uint2(q) + 1u) * uint2(width, height) - 1u) / (2u * uint2(hit_width, hit_height))), int2(0, 0), full_max);
                            if (has_depth && zc > 0.0)
                            {
                                float zq = linear_depth(depth_in.Load(int3(dq, 0)));
                                if (zq <= 0.0 || abs(zq - zc) > eps)
                                    continue;
                            }
                            if (!has_depth)
                            {
                                float4 tq = normals_in.Load(int3(dq, 0));
                                if (!all(isfinite(tq)) || any(tq < 0.0))
                                    continue;
                                if (!any(tq) && !any(albedo_in.Load(int3(dq, 0)).rgb) && !any(specular_in.Load(int3(dq, 0)).rgb))
                                    continue;
                                if (dot(normal, oct24(tq)) < 0.90)
                                    continue;
                            }
                            else
                            {
                                float4 tq = normals_in.Load(int3(dq, 0));
                                if (!all(isfinite(tq)) || any(tq < 0.0))
                                    continue;
                                if (dot(normal, oct24(tq)) < 0.90)
                                    continue;
                            }
                        }
                        if (is_miss)
                        {
                            if (dx == 0 && dy == 0)
                                center_miss = true;
                            miss_count += 1u;
                            continue;
                        }
                        float w = (dx == 0 && dy == 0) ? 4.0 : ((dx == 0 || dy == 0) ? 2.0 : 1.0);
                        d_sum += w * clamp(d, 0.05, max_hit);
                        w_sum += w;
                    }
                }
                if (center_miss)
                    hit = max_hit;
                else if (w_sum > 0.0)
                    hit = clamp(d_sum / w_sum, 0.05, max_hit);
                else if (miss_count > 0u)
                    hit = max_hit;
            }
        }
    }
    hit_distance_out[id.xy] = hit;
}
"#;

/// Hit-distance filter mode (`LARP_RR_HIT_FILTER`).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum HitFilter {
    Bilateral3 = 0,
    Nearest = 1,
    Legacy = 2,
}

static HIT_FILTER: AtomicU8 = AtomicU8::new(HitFilter::Bilateral3 as u8);

pub(crate) fn set_hit_filter(mode: u32) {
    let val = match mode {
        1 => HitFilter::Nearest,
        2 => HitFilter::Legacy,
        _ => HitFilter::Bilateral3,
    };
    HIT_FILTER.store(val as u8, Relaxed);
}

pub(crate) fn hit_filter() -> HitFilter {
    match HIT_FILTER.load(Relaxed) {
        1 => HitFilter::Nearest,
        2 => HitFilter::Legacy,
        _ => HitFilter::Bilateral3,
    }
}

struct Pass {
    root: ID3D12RootSignature,
    pso: ID3D12PipelineState,
    heaps: [ID3D12DescriptorHeap; HEAPS],
    step: usize,
    dummy_hit: ID3D12Resource,
    dummy_owner: ID3D12Resource,
}

// SAFETY: D3D12 objects are free-threaded; descriptor heap slots rotate across `HEAPS`.
unsafe impl Send for Pass {}
// SAFETY: as above.
unsafe impl Sync for Pass {}

#[derive(Clone)]
pub(crate) struct Outputs {
    pub(crate) size: [u32; 2],
    pub(crate) albedo: ID3D12Resource,
    pub(crate) normal_roughness: ID3D12Resource,
    pub(crate) specular: ID3D12Resource,
    pub(crate) hit_distance: ID3D12Resource,
}

// SAFETY: D3D12 resources are free-threaded.
unsafe impl Send for Outputs {}

static MADE: OnceLock<Option<Pass>> = OnceLock::new();
static STARTED: AtomicBool = AtomicBool::new(false);
static NEXT_HEAP: AtomicUsize = AtomicUsize::new(0);
static OUTPUTS: Mutex<Option<Outputs>> = Mutex::new(None);

fn make_pass() -> Option<Pass> {
    let device = crate::render::device()?;
    let src = format!("#define LARP_RR_ROOT \"{ROOT}\"\n{SOURCE}");
    let dxbc = match compile::compile_cs(&src, c"larp_rr_decode", c"cs_5_1") {
        Ok(b) => b,
        Err(e) => {
            tracing::warn!("DLSS Ray Reconstruction: rrdecode compile failed: {e}");
            return None;
        }
    };
    let (root, pso) = match compile::create_compute_pso(&device, &dxbc) {
        Ok(pair) => pair,
        Err(e) => {
            tracing::warn!("DLSS Ray Reconstruction: rrdecode PSO failed: {e}");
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
        // SAFETY: plain heap creation.
        let heap: ID3D12DescriptorHeap = match unsafe { device.CreateDescriptorHeap(&desc) }.map_err(err("rrdecode heap")) {
            Ok(h) => h,
            Err(e) => {
                tracing::warn!("DLSS Ray Reconstruction: {e}");
                return None;
            }
        };
        heaps.push(heap);
    }
    let dummy_hit = match compile::create_committed_2d(&device, [1, 1], DXGI_FORMAT_R16G16B16A16_FLOAT, D3D12_RESOURCE_FLAG_NONE) {
        Ok(t) => t,
        Err(e) => {
            tracing::warn!("DLSS Ray Reconstruction: rrdecode dummy hit alloc failed: {e}");
            return None;
        }
    };
    let dummy_owner = match compile::create_committed_2d(&device, [1, 1], DXGI_FORMAT_R32_UINT, D3D12_RESOURCE_FLAG_NONE) {
        Ok(t) => t,
        Err(e) => {
            tracing::warn!("DLSS Ray Reconstruction: rrdecode dummy owner alloc failed: {e}");
            return None;
        }
    };
    // SAFETY: plain query.
    let step = unsafe { device.GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV) } as usize;
    tracing::info!("DLSS Ray Reconstruction: rrdecode compute pass ready");
    Some(Pass {
        root,
        pso,
        heaps: heaps.try_into().ok()?,
        step,
        dummy_hit,
        dummy_owner,
    })
}

/// Starts compiling the compute pass in the background (no startup stall).
pub(crate) fn prepare() {
    if MADE.get().is_some() || STARTED.swap(true, AcqRel) {
        return;
    }
    let spawned = std::thread::Builder::new().name("hustler-rr-decode".into()).spawn(|| {
        let _ = MADE.set(make_pass());
    });
    if spawned.is_err() {
        let _ = MADE.set(None);
    }
}

pub(crate) fn ready() -> bool {
    MADE.get().is_some_and(Option::is_some)
}

pub(crate) fn clear() {
    *OUTPUTS.lock().unwrap_or_else(PoisonError::into_inner) = None;
}

fn ensure_outputs(device: &ID3D12Device, size: [u32; 2]) -> Result<Outputs, String> {
    {
        let guard = OUTPUTS.lock().unwrap_or_else(PoisonError::into_inner);
        if let Some(out) = guard.as_ref()
            && out.size == size
        {
            return Ok(out.clone());
        }
    }
    let uav = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
    let out = Outputs {
        size,
        albedo: compile::create_committed_2d(device, size, DXGI_FORMAT_R16G16B16A16_FLOAT, uav)?,
        normal_roughness: compile::create_committed_2d(device, size, DXGI_FORMAT_R16G16B16A16_FLOAT, uav)?,
        specular: compile::create_committed_2d(device, size, DXGI_FORMAT_R16G16B16A16_FLOAT, uav)?,
        hit_distance: compile::create_committed_2d(device, size, DXGI_FORMAT_R16_FLOAT, uav)?,
    };
    *OUTPUTS.lock().unwrap_or_else(PoisonError::into_inner) = Some(out.clone());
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

/// Prepared descriptors and barrier resources for one `rrdecode` dispatch.
pub(crate) struct Prepared {
    pass: &'static Pass,
    heap: ID3D12DescriptorHeap,
    gpu_start: u64,
    size: [u32; 2],
    constants: [u32; 20],
    pub(crate) outputs: Outputs,
    pub(crate) has_hit: bool,
    pub(crate) srvs: [ID3D12Resource; 6],
    pub(crate) uavs: [ID3D12Resource; 4],
}

impl Prepared {
    /// Emits `rrdecode` compute work assuming `srvs` are in `CS_SRV` and `uavs` are in `CS_UAV`.
    pub(crate) unsafe fn dispatch(&self, list: &ID3D12GraphicsCommandList7) {
        // SAFETY: caller ensures open command list, live resources, and transitioned layouts.
        unsafe {
            list.SetDescriptorHeaps(&[Some(self.heap.clone())]);
            list.SetComputeRootSignature(&self.pass.root);
            list.SetPipelineState(&self.pass.pso);
            list.SetComputeRoot32BitConstants(0, self.constants.len() as u32, self.constants.as_ptr().cast(), 0);
            list.SetComputeRootDescriptorTable(1, D3D12_GPU_DESCRIPTOR_HANDLE { ptr: self.gpu_start });
            list.Dispatch(self.size[0].div_ceil(GROUP), self.size[1].div_ceil(GROUP), 1);
        }
    }
}

/// Prepares descriptors and constants for the RR guide decode compute pass without emitting barriers.
#[allow(clippy::too_many_arguments)]
pub(crate) fn prepare_record(
    device: &ID3D12Device,
    gb: &Captured,
    depth: &ID3D12Resource,
    depth_format: DXGI_FORMAT,
    render: [u32; 2],
    depth_inverted: bool,
    planes: [f32; 2],
    camera: &GpuCamera,
    proj_scale: [f32; 2],
    hit: Option<&Snapshot>,
) -> Result<Prepared, String> {
    let pass = MADE.get().and_then(Option::as_ref).ok_or("rrdecode pass not ready")?;
    let size = [render[0].min(gb.size[0]), render[1].min(gb.size[1])];
    let outputs = ensure_outputs(device, size)?;
    let heap_idx = NEXT_HEAP.fetch_add(1, Relaxed) % HEAPS;
    let heap = pass.heaps[heap_idx].clone();
    // SAFETY: valid heap created for `VIEWS` descriptors.
    let (cpu_start, gpu_start) = unsafe { (heap.GetCPUDescriptorHandleForHeapStart().ptr, heap.GetGPUDescriptorHandleForHeapStart().ptr) };
    let cpu_at = |i: usize| D3D12_CPU_DESCRIPTOR_HANDLE { ptr: cpu_start + i * pass.step };
    let (has_hit, hit_res, hit_fmt, hit_size, owner_res, raw_trace_hit) = match hit {
        Some(h) if h.size[0] > 0 && h.size[1] > 0 => {
            let (ow, is_raw) = match &h.owners {
                Some(o) => (o.clone(), true),
                None => (pass.dummy_owner.clone(), false),
            };
            (true, h.texture.clone(), compile::color_srv_format(h.format, false), h.size, ow, is_raw)
        }
        _ => (false, pass.dummy_hit.clone(), DXGI_FORMAT_R16G16B16A16_FLOAT, [0, 0], pass.dummy_owner.clone(), false),
    };
    let alb_fmt = compile::color_srv_format(DXGI_FORMAT(gb.albedo.format as i32), gb.albedo_srgb);
    let nrm_fmt = compile::color_srv_format(DXGI_FORMAT(gb.normals.format as i32), false);
    let spec_fmt = compile::color_srv_format(DXGI_FORMAT(gb.specular.format as i32), false);
    let dep_fmt = compile::depth_srv_format(depth_format);
    // SAFETY: live resources and descriptor heap slot not in flight.
    unsafe {
        device.CreateShaderResourceView(&gb.albedo.resource, Some(&srv_2d(alb_fmt)), cpu_at(0));
        device.CreateShaderResourceView(&gb.normals.resource, Some(&srv_2d(nrm_fmt)), cpu_at(1));
        device.CreateShaderResourceView(&gb.specular.resource, Some(&srv_2d(spec_fmt)), cpu_at(2));
        device.CreateShaderResourceView(&hit_res, Some(&srv_2d(hit_fmt)), cpu_at(3));
        device.CreateShaderResourceView(depth, Some(&srv_2d(dep_fmt)), cpu_at(4));
        device.CreateShaderResourceView(&owner_res, Some(&srv_2d(DXGI_FORMAT_R32_UINT)), cpu_at(5));
        device.CreateUnorderedAccessView(&outputs.albedo, None, Some(&uav_2d(DXGI_FORMAT_R16G16B16A16_FLOAT)), cpu_at(6));
        device.CreateUnorderedAccessView(&outputs.normal_roughness, None, Some(&uav_2d(DXGI_FORMAT_R16G16B16A16_FLOAT)), cpu_at(7));
        device.CreateUnorderedAccessView(&outputs.specular, None, Some(&uav_2d(DXGI_FORMAT_R16G16B16A16_FLOAT)), cpu_at(8));
        device.CreateUnorderedAccessView(&outputs.hit_distance, None, Some(&uav_2d(DXGI_FORMAT_R16_FLOAT)), cpu_at(9));
    }
    let filter_bits = (hit_filter() as u32) << 3;
    let raw_bit = u32::from(raw_trace_hit) << 5;
    let flags = u32::from(has_hit) | (u32::from(depth_inverted) << 1) | (1u32 << 2) | filter_bits | raw_bit;
    let (raw_near, raw_far) = (planes[0].min(planes[1]), planes[0].max(planes[1]));
    let near = if raw_near.is_finite() && raw_near > 0.0 { raw_near } else { 0.05 };
    let far = if raw_far.is_finite() && raw_far > near { raw_far } else { 10_000.0 };
    let (right, up, forward) = camera.basis_vectors();
    let constants: [u32; 20] = [
        size[0], size[1], flags, near.to_bits(), far.to_bits(), hit_size[0], hit_size[1], 0,
        right[0].to_bits(), right[1].to_bits(), right[2].to_bits(), proj_scale[0].to_bits(),
        up[0].to_bits(), up[1].to_bits(), up[2].to_bits(), proj_scale[1].to_bits(),
        forward[0].to_bits(), forward[1].to_bits(), forward[2].to_bits(), 0,
    ];
    let srvs = [gb.albedo.resource.clone(), gb.normals.resource.clone(), gb.specular.resource.clone(), hit_res, depth.clone(), owner_res];
    let uavs = [outputs.albedo.clone(), outputs.normal_roughness.clone(), outputs.specular.clone(), outputs.hit_distance.clone()];
    Ok(Prepared { pass, heap, gpu_start, size, constants, outputs, has_hit, srvs, uavs })
}

/// Records the RR guide decode compute pass. All input/output textures must be in `COMMON` before and remain in `COMMON` after.
/// Returns `(outputs, has_hit_distance)`.
#[allow(clippy::too_many_arguments, dead_code)]
pub(crate) fn record(
    device: &ID3D12Device,
    list: &ID3D12GraphicsCommandList7,
    gb: &Captured,
    depth: &ID3D12Resource,
    depth_format: DXGI_FORMAT,
    render: [u32; 2],
    depth_inverted: bool,
    planes: [f32; 2],
    camera: &GpuCamera,
    proj_scale: [f32; 2],
    hit: Option<&Snapshot>,
) -> Result<(Outputs, bool), String> {
    let p = prepare_record(device, gb, depth, depth_format, render, depth_inverted, planes, camera, proj_scale, hit)?;
    let to_pass = [
        compile::texture_barrier(&p.srvs[0], STATE_COMMON, STATE_CS_SRV),
        compile::texture_barrier(&p.srvs[1], STATE_COMMON, STATE_CS_SRV),
        compile::texture_barrier(&p.srvs[2], STATE_COMMON, STATE_CS_SRV),
        compile::texture_barrier(&p.srvs[3], STATE_COMMON, STATE_CS_SRV),
        compile::texture_barrier(&p.srvs[4], STATE_COMMON, STATE_CS_SRV),
        compile::texture_barrier(&p.srvs[5], STATE_COMMON, STATE_CS_SRV),
        compile::texture_barrier(&p.uavs[0], STATE_COMMON, STATE_CS_UAV),
        compile::texture_barrier(&p.uavs[1], STATE_COMMON, STATE_CS_UAV),
        compile::texture_barrier(&p.uavs[2], STATE_COMMON, STATE_CS_UAV),
        compile::texture_barrier(&p.uavs[3], STATE_COMMON, STATE_CS_UAV),
    ];
    let to_home = [
        compile::texture_barrier(&p.srvs[0], STATE_CS_SRV, STATE_COMMON),
        compile::texture_barrier(&p.srvs[1], STATE_CS_SRV, STATE_COMMON),
        compile::texture_barrier(&p.srvs[2], STATE_CS_SRV, STATE_COMMON),
        compile::texture_barrier(&p.srvs[3], STATE_CS_SRV, STATE_COMMON),
        compile::texture_barrier(&p.srvs[4], STATE_CS_SRV, STATE_COMMON),
        compile::texture_barrier(&p.srvs[5], STATE_CS_SRV, STATE_COMMON),
        compile::texture_barrier(&p.uavs[0], STATE_CS_UAV, STATE_COMMON),
        compile::texture_barrier(&p.uavs[1], STATE_CS_UAV, STATE_COMMON),
        compile::texture_barrier(&p.uavs[2], STATE_CS_UAV, STATE_COMMON),
        compile::texture_barrier(&p.uavs[3], STATE_CS_UAV, STATE_COMMON),
    ];
    // SAFETY: open command list, live resources and descriptor heap.
    unsafe {
        compile::emit_texture_barriers(list, &to_pass);
        p.dispatch(list);
        compile::emit_texture_barriers(list, &to_home);
    }
    Ok((p.outputs, p.has_hit))
}

/// Dispatches `rrdecode` and an optional `mask_combine` together with one merged entry/exit barrier batch.
pub(crate) unsafe fn dispatch_with_mask(list: &ID3D12GraphicsCommandList7, dec: &Prepared, mask: Option<&super::mask_combine::Prepared>) {
    let mut uav_ptrs = [0usize; 6];
    let mut uav_n = 0usize;
    for u in &dec.uavs {
        uav_ptrs[uav_n] = u.as_raw() as usize;
        uav_n += 1;
    }
    if let Some(m) = mask {
        for u in &m.uavs {
            uav_ptrs[uav_n] = u.as_raw() as usize;
            uav_n += 1;
        }
    }
    let aliased = mask.is_some_and(|m| {
        dec.srvs.iter().chain(&m.srvs).any(|s| uav_ptrs[..uav_n].contains(&(s.as_raw() as usize)))
    });
    if aliased {
        // Fallback: keep sequential barriers if an input unexpectedly aliases a UAV.
        let mut to_pass: [D3D12_TEXTURE_BARRIER; 10] = std::array::from_fn(|_| D3D12_TEXTURE_BARRIER::default());
        let mut to_home: [D3D12_TEXTURE_BARRIER; 10] = std::array::from_fn(|_| D3D12_TEXTURE_BARRIER::default());
        for (i, s) in dec.srvs.iter().enumerate() {
            to_pass[i] = compile::texture_barrier(s, STATE_COMMON, STATE_CS_SRV);
            to_home[i] = compile::texture_barrier(s, STATE_CS_SRV, STATE_COMMON);
        }
        for (i, u) in dec.uavs.iter().enumerate() {
            to_pass[6 + i] = compile::texture_barrier(u, STATE_COMMON, STATE_CS_UAV);
            to_home[6 + i] = compile::texture_barrier(u, STATE_CS_UAV, STATE_COMMON);
        }
        unsafe {
            compile::emit_texture_barriers(list, &to_pass);
            dec.dispatch(list);
            compile::emit_texture_barriers(list, &to_home);
            if let Some(m) = mask {
                m.dispatch_with_barriers(list);
            }
        }
        return;
    }
    let mut seen = [0usize; 16];
    let mut seen_n = 0usize;
    let mut to_pass: [D3D12_TEXTURE_BARRIER; 16] = std::array::from_fn(|_| D3D12_TEXTURE_BARRIER::default());
    let mut to_home: [D3D12_TEXTURE_BARRIER; 16] = std::array::from_fn(|_| D3D12_TEXTURE_BARRIER::default());
    let mut n = 0usize;
    let mut push = |res: &ID3D12Resource, is_uav: bool| {
        let raw = res.as_raw() as usize;
        if seen[..seen_n].contains(&raw) {
            return;
        }
        seen[seen_n] = raw;
        seen_n += 1;
        let state = if is_uav { STATE_CS_UAV } else { STATE_CS_SRV };
        to_pass[n] = compile::texture_barrier(res, STATE_COMMON, state);
        to_home[n] = compile::texture_barrier(res, state, STATE_COMMON);
        n += 1;
    };
    for s in &dec.srvs {
        push(s, false);
    }
    if let Some(m) = mask {
        for s in &m.srvs {
            push(s, false);
        }
    }
    for u in &dec.uavs {
        push(u, true);
    }
    if let Some(m) = mask {
        for u in &m.uavs {
            push(u, true);
        }
    }
    // SAFETY: disjoint SRV/UAV sets transitioned together; both passes execute in `CS_SRV`/`CS_UAV`.
    unsafe {
        compile::emit_texture_barriers(list, &to_pass[..n]);
        dec.dispatch(list);
        if let Some(m) = mask {
            m.dispatch(list);
        }
        compile::emit_texture_barriers(list, &to_home[..n]);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn oct24_cpu(t: [f32; 4]) -> [f32; 3] {
        let byte = |v: f32| (v.clamp(0.0, 1.0) * 255.0).round() as u32;
        let (x, y, z) = (byte(t[1]), byte(t[2]), byte(t[3]));
        let u = x | ((y & 15) << 8);
        let v = (y >> 4) | (z << 4);
        let mut ex = u as f32 * (2.0 / 4095.0) - 1.0;
        let mut ey = v as f32 * (2.0 / 4095.0) - 1.0;
        let ez = 1.0 - ex.abs() - ey.abs();
        let f = (-ez).clamp(0.0, 1.0);
        ex += if ex >= 0.0 { -f } else { f };
        ey += if ey >= 0.0 { -f } else { f };
        let len = (ex * ex + ey * ey + ez * ez).sqrt();
        [ex / len, ey / len, ez / len]
    }

    #[test]
    fn oct24_fallback_points_near_plus_z() {
        let n = oct24_cpu([0.0, 0.0, 8.0 / 255.0, 128.0 / 255.0]);
        assert!(n[2] > 0.99, "expected +Z normal, got {n:?}");
    }

    #[test]
    fn hit_filter_switches_modes() {
        set_hit_filter(1);
        assert_eq!(hit_filter(), HitFilter::Nearest);
        set_hit_filter(2);
        assert_eq!(hit_filter(), HitFilter::Legacy);
        set_hit_filter(0);
        assert_eq!(hit_filter(), HitFilter::Bilateral3);
    }

    #[test]
    fn raw_trace_decode_shader_compiles_with_d3dcompile() {
        let src = format!("#define LARP_RR_ROOT \"{ROOT}\"\n{SOURCE}");
        let dxbc = compile::compile_cs(&src, c"larp_rr_decode", c"cs_5_1").expect("rrdecode HLSL compiles");
        assert!(!dxbc.is_empty());
    }
}
