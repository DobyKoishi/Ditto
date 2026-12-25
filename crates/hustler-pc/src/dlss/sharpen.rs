//! Post-upscale sharpening compute pass (AMD FidelityFX CAS & anti-ringing RCAS) for DLSS and DLSS-RR.
//!
//! Runs directly on the upscaler output texture (`COMMON -> COPY_SRC -> CS_UAV -> COMMON`),
//! copying into a matched scratch texture so the pass can read the 3x3 neighborhood safely.
//! Supports both SDR `[0, 1]` and scene-referred linear HDR (`R16G16B16A16_FLOAT`, `R11G11B10_FLOAT`)
//! via an invertible perceptual `sqrt(c) / (1 + sqrt(c))` compression curve.
//! Ported from LMB 0.8.1 (`crates/larp-gpu/src/sharpen.rs` & `cas/CAS_Main.hlsl`, GPL-3.0-or-later).

use std::sync::atomic::{AtomicBool, AtomicU8, AtomicU32, AtomicUsize, Ordering::*};
use std::sync::{Mutex, OnceLock, PoisonError};

use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::*;

use super::compile::{self, STATE_COMMON, STATE_COPY_DEST, STATE_CS_SRV, STATE_CS_UAV};
use crate::d3d::err;

const GROUP: u32 = 8;
const HEAPS: usize = 16;
const VIEWS: u32 = 2;

const STATE_COPY_SRC: (D3D12_BARRIER_SYNC, D3D12_BARRIER_ACCESS, D3D12_BARRIER_LAYOUT) =
    (D3D12_BARRIER_SYNC_COPY, D3D12_BARRIER_ACCESS_COPY_SOURCE, D3D12_BARRIER_LAYOUT_COPY_SOURCE);

const ROOT: &str = "RootConstants(num32BitConstants=4, b0), DescriptorTable(SRV(t0, numDescriptors=1), UAV(u0, numDescriptors=1))";

const SOURCE: &str = r#"
cbuffer SharpenConfig : register(b0)
{
    uint kWidth;
    uint kHeight;
    float kSharpness;
    // bit 0: linear HDR mode; bit 1: RCAS anti-ringing mode (0 = CAS, 1 = RCAS)
    uint kFlags;
};

Texture2D<float4> in_texture : register(t0);
RWTexture2D<float4> out_texture : register(u0);

static const float FP16_MAX = 65504.0f;
static const float HDR_U_MAX = 0.9961081f;

float3 SanitizeSdr(float3 c)
{
    return saturate(float3(
        isfinite(c.x) ? c.x : 0.0f,
        isfinite(c.y) ? c.y : 0.0f,
        isfinite(c.z) ? c.z : 0.0f
    ));
}

float3 SanitizeHdr(float3 c)
{
    return float3(
        isfinite(c.x) ? clamp(c.x, 0.0f, FP16_MAX) : 0.0f,
        isfinite(c.y) ? clamp(c.y, 0.0f, FP16_MAX) : 0.0f,
        isfinite(c.z) ? clamp(c.z, 0.0f, FP16_MAX) : 0.0f
    );
}

float3 CompressHdr(float3 c)
{
    float3 s = sqrt(max(c, 0.0f));
    return s / (1.0f + s);
}

float3 ExpandHdr(float3 u)
{
    float3 clamped = clamp(u, 0.0f, HDR_U_MAX);
    float3 s = clamped / max(1.0f - clamped, 1e-4f);
    return min(s * s, FP16_MAX);
}

float3 LoadSample(int2 coord, int2 maxCoord, bool isHdr)
{
    int2 c = clamp(coord, int2(0, 0), maxCoord);
    float3 rgb = in_texture.Load(int3(c, 0)).rgb;
    return isHdr ? CompressHdr(SanitizeHdr(rgb)) : SanitizeSdr(rgb);
}

[RootSignature(LARP_SHARPEN_ROOT)]
[numthreads(8, 8, 1)]
void larp_sharpen(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= kWidth || id.y >= kHeight)
        return;

    int2 pos = int2(id.xy);
    int2 maxCoord = int2((int)kWidth - 1, (int)kHeight - 1);
    float4 centerRaw = in_texture.Load(int3(pos, 0));
    float s = saturate(kSharpness);
    if (s <= 0.0f)
    {
        out_texture[pos] = centerRaw;
        return;
    }

    bool isHdr = (kFlags & 1u) != 0u;
    bool isRcas = (kFlags & 2u) != 0u;

    float3 b = LoadSample(pos + int2( 0, -1), maxCoord, isHdr);
    float3 d = LoadSample(pos + int2(-1,  0), maxCoord, isHdr);
    float3 e = isHdr ? CompressHdr(SanitizeHdr(centerRaw.rgb)) : SanitizeSdr(centerRaw.rgb);
    float3 f = LoadSample(pos + int2( 1,  0), maxCoord, isHdr);
    float3 h = LoadSample(pos + int2( 0,  1), maxCoord, isHdr);

    float3 outU;
    if (isRcas)
    {
        // FidelityFX RCAS with anti-ringing lobe clamping & subtle noise suppression.
        float3 mn = min(min(b, d), min(f, h));
        float3 mx = max(max(b, d), max(f, h));
        float3 mn4 = min(mn, e);
        float3 mx4 = max(mx, e);
        float3 hitMin = mn4 / max(4.0f * mx, 1e-6f);
        float3 hitMax = (1.0f - mx4) / max(4.0f * mn - 4.0f, -1e-6f);
        float3 lobeRGB = max(-hitMin, hitMax);
        float lobe = max(-0.25f, min(min(lobeRGB.r, lobeRGB.g), lobeRGB.b)) * (s * 0.85f);
        // Denoise micro-texture contrast slightly to reduce shimmering on fine edges.
        float lumaB = dot(b, float3(0.25f, 0.5f, 0.25f));
        float lumaD = dot(d, float3(0.25f, 0.5f, 0.25f));
        float lumaE = dot(e, float3(0.25f, 0.5f, 0.25f));
        float lumaF = dot(f, float3(0.25f, 0.5f, 0.25f));
        float lumaH = dot(h, float3(0.25f, 0.5f, 0.25f));
        float nz = 0.25f * (lumaB + lumaD + lumaF + lumaH) - lumaE;
        float range = max(max(max(lumaB, lumaD), max(lumaF, lumaH)), lumaE) - min(min(min(lumaB, lumaD), min(lumaF, lumaH)), lumaE);
        nz = saturate(abs(nz) / max(range, 1e-4f));
        lobe *= (1.0f - 0.5f * nz);
        float rcpL = rcp(4.0f * lobe + 1.0f);
        outU = saturate(((b + d + f + h) * lobe + e) * rcpL);
    }
    else
    {
        // FidelityFX CAS 3x3 soft min/max adaptive sharpen.
        float3 a = LoadSample(pos + int2(-1, -1), maxCoord, isHdr);
        float3 c = LoadSample(pos + int2( 1, -1), maxCoord, isHdr);
        float3 g = LoadSample(pos + int2(-1,  1), maxCoord, isHdr);
        float3 i = LoadSample(pos + int2( 1,  1), maxCoord, isHdr);

        float3 mnRGB = min(min(min(d, e), min(f, b)), h);
        float3 mnRGB2 = min(mnRGB, min(min(a, c), min(g, i)));
        mnRGB += mnRGB2;

        float3 mxRGB = max(max(max(d, e), max(f, b)), h);
        float3 mxRGB2 = max(mxRGB, max(max(a, c), max(g, i)));
        mxRGB += mxRGB2;

        float3 rcpMRGB = rcp(max(mxRGB, 1e-6f));
        float3 ampRGB = sqrt(saturate(min(mnRGB, 2.0f - mxRGB) * rcpMRGB));

        float peak = -rcp(lerp(8.0f, 5.0f, s));
        float3 wRGB = ampRGB * peak;
        float3 rcpWeightRGB = rcp(1.0f + 4.0f * wRGB);
        float3 sharpened = saturate(((b + d + f + h) * wRGB + e) * rcpWeightRGB);
        outU = lerp(e, sharpened, s);
    }

    float3 outRgb = isHdr ? ExpandHdr(outU) : saturate(outU);
    out_texture[pos] = float4(outRgb, centerRaw.a);
}
"#;

/// Sharpener filter backend (`upscaler_sharpener`).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(u8)]
pub(crate) enum Mode {
    Cas = 0,
    Rcas = 1,
}

static STRENGTH_BITS: AtomicU32 = AtomicU32::new(0);
static MODE: AtomicU8 = AtomicU8::new(Mode::Cas as u8);

pub(crate) fn set_strength(value: f64) {
    let s = if value.is_finite() { value.clamp(0.0, 1.0) as f32 } else { 0.0 };
    STRENGTH_BITS.store(s.to_bits(), Relaxed);
}

pub(crate) fn strength() -> f32 {
    f32::from_bits(STRENGTH_BITS.load(Relaxed))
}

pub(crate) fn set_mode_index(index: u32) {
    // SettingCatalog order: 0=rcas, 1=cas, 2=nis (mapped to cas for crispness).
    let mode = match index {
        0 => Mode::Rcas,
        _ => Mode::Cas,
    };
    MODE.store(mode as u8, Relaxed);
}

pub(crate) fn mode() -> Mode {
    if MODE.load(Relaxed) == Mode::Rcas as u8 { Mode::Rcas } else { Mode::Cas }
}

pub(crate) fn parse_mode(raw: &str) -> Mode {
    match raw.trim().to_ascii_lowercase().as_str() {
        "rcas" => Mode::Rcas,
        _ => Mode::Cas,
    }
}

struct Pass {
    root: ID3D12RootSignature,
    pso: ID3D12PipelineState,
    heaps: [ID3D12DescriptorHeap; HEAPS],
    step: usize,
}

// SAFETY: D3D12 objects are free-threaded; descriptor heaps rotate across `HEAPS`.
unsafe impl Send for Pass {}
// SAFETY: as above.
unsafe impl Sync for Pass {}

struct Scratch {
    size: [u32; 2],
    format: DXGI_FORMAT,
    texture: ID3D12Resource,
}

// SAFETY: D3D12 resources are free-threaded.
unsafe impl Send for Scratch {}

static MADE: OnceLock<Option<Pass>> = OnceLock::new();
static STARTED: AtomicBool = AtomicBool::new(false);
static NEXT_HEAP: AtomicUsize = AtomicUsize::new(0);
static SCRATCH: Mutex<Option<Scratch>> = Mutex::new(None);
static LOGGED_READY: AtomicBool = AtomicBool::new(false);

fn make_pass() -> Option<Pass> {
    let device = crate::render::device()?;
    let src = format!("#define LARP_SHARPEN_ROOT \"{ROOT}\"\n{SOURCE}");
    let dxbc = match compile::compile_cs(&src, c"larp_sharpen", c"cs_5_1") {
        Ok(b) => b,
        Err(e) => {
            tracing::warn!("sharpen: HLSL compile failed: {e}");
            return None;
        }
    };
    let (root, pso) = match compile::create_compute_pso(&device, &dxbc) {
        Ok(pair) => pair,
        Err(e) => {
            tracing::warn!("sharpen: PSO create failed: {e}");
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
        let heap: ID3D12DescriptorHeap = match unsafe { device.CreateDescriptorHeap(&desc) }.map_err(err("sharpen heap")) {
            Ok(h) => h,
            Err(e) => {
                tracing::warn!("sharpen: {e}");
                return None;
            }
        };
        heaps.push(heap);
    }
    let step = unsafe { device.GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV) } as usize;
    tracing::info!(mode = ?mode(), strength = strength(), "sharpen: post-upscale CAS/RCAS pass ready");
    Some(Pass {
        root,
        pso,
        heaps: heaps.try_into().ok()?,
        step,
    })
}

pub(crate) fn prepare() {
    if MADE.get().is_some() || STARTED.swap(true, AcqRel) {
        return;
    }
    let spawned = std::thread::Builder::new().name("hustler-sharpen".into()).spawn(|| {
        let _ = MADE.set(make_pass());
    });
    if spawned.is_err() {
        let _ = MADE.set(None);
    }
}

pub(crate) fn clear() {
    *SCRATCH.lock().unwrap_or_else(PoisonError::into_inner) = None;
}

fn ensure_scratch(device: &ID3D12Device, size: [u32; 2], format: DXGI_FORMAT) -> Result<ID3D12Resource, String> {
    {
        let guard = SCRATCH.lock().unwrap_or_else(PoisonError::into_inner);
        if let Some(s) = guard.as_ref()
            && s.size == size
            && s.format == format
        {
            return Ok(s.texture.clone());
        }
    }
    let texture = compile::create_committed_2d(device, size, format, D3D12_RESOURCE_FLAG_NONE)?;
    let out = texture.clone();
    *SCRATCH.lock().unwrap_or_else(PoisonError::into_inner) = Some(Scratch { size, format, texture });
    Ok(out)
}

fn supported_format(format: DXGI_FORMAT) -> bool {
    matches!(
        format,
        DXGI_FORMAT_R16G16B16A16_FLOAT
            | DXGI_FORMAT_R11G11B10_FLOAT
            | DXGI_FORMAT_R10G10B10A2_UNORM
            | DXGI_FORMAT_R8G8B8A8_UNORM
            | DXGI_FORMAT_B8G8R8A8_UNORM
    )
}

/// Applies CAS/RCAS sharpening in-place on `output` (expected in `COMMON` before and left in `COMMON` after).
pub(crate) fn apply(
    device: &ID3D12Device,
    list: &ID3D12GraphicsCommandList7,
    output: &ID3D12Resource,
    output_format: DXGI_FORMAT,
    size: [u32; 2],
    hdr: bool,
) {
    let s = strength();
    if s <= 0.001 || size[0] == 0 || size[1] == 0 || !supported_format(output_format) {
        return;
    }
    let Some(pass) = MADE.get().and_then(Option::as_ref) else { return };
    let Ok(scratch) = ensure_scratch(device, size, output_format) else { return };
    let srv_fmt = compile::color_srv_format(output_format, false);

    let heap_idx = NEXT_HEAP.fetch_add(1, Relaxed) % HEAPS;
    let heap = pass.heaps[heap_idx].clone();
    let (cpu_start, gpu_start) = unsafe { (heap.GetCPUDescriptorHandleForHeapStart().ptr, heap.GetGPUDescriptorHandleForHeapStart().ptr) };
    let srv_desc = D3D12_SHADER_RESOURCE_VIEW_DESC {
        Format: srv_fmt,
        ViewDimension: D3D12_SRV_DIMENSION_TEXTURE2D,
        Shader4ComponentMapping: D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING,
        Anonymous: D3D12_SHADER_RESOURCE_VIEW_DESC_0 {
            Texture2D: D3D12_TEX2D_SRV { MipLevels: 1, ..Default::default() },
        },
    };
    let uav_desc = D3D12_UNORDERED_ACCESS_VIEW_DESC {
        Format: output_format,
        ViewDimension: D3D12_UAV_DIMENSION_TEXTURE2D,
        Anonymous: D3D12_UNORDERED_ACCESS_VIEW_DESC_0 { Texture2D: D3D12_TEX2D_UAV { MipSlice: 0, PlaneSlice: 0 } },
    };
    let cur_mode = mode();
    let flags = u32::from(hdr) | (u32::from(cur_mode == Mode::Rcas) << 1);
    let constants: [u32; 4] = [size[0], size[1], s.to_bits(), flags];

    // SAFETY: valid live resources in `COMMON` layout and open Direct command list.
    unsafe {
        device.CreateShaderResourceView(&scratch, Some(&srv_desc), D3D12_CPU_DESCRIPTOR_HANDLE { ptr: cpu_start });
        device.CreateUnorderedAccessView(output, None, Some(&uav_desc), D3D12_CPU_DESCRIPTOR_HANDLE { ptr: cpu_start + pass.step });

        let to_copy = [
            compile::texture_barrier(output, STATE_COMMON, STATE_COPY_SRC),
            compile::texture_barrier(&scratch, STATE_COMMON, STATE_COPY_DEST),
        ];
        compile::emit_texture_barriers(list, &to_copy);
        list.CopyResource(&scratch, output);

        let to_cs = [
            compile::texture_barrier(&scratch, STATE_COPY_DEST, STATE_CS_SRV),
            compile::texture_barrier(output, STATE_COPY_SRC, STATE_CS_UAV),
        ];
        compile::emit_texture_barriers(list, &to_cs);

        list.SetDescriptorHeaps(&[Some(heap)]);
        list.SetComputeRootSignature(&pass.root);
        list.SetPipelineState(&pass.pso);
        list.SetComputeRoot32BitConstants(0, constants.len() as u32, constants.as_ptr().cast(), 0);
        list.SetComputeRootDescriptorTable(1, D3D12_GPU_DESCRIPTOR_HANDLE { ptr: gpu_start });
        list.Dispatch(size[0].div_ceil(GROUP), size[1].div_ceil(GROUP), 1);

        let to_common = [
            compile::texture_barrier(&scratch, STATE_CS_SRV, STATE_COMMON),
            compile::texture_barrier(output, STATE_CS_UAV, STATE_COMMON),
        ];
        compile::emit_texture_barriers(list, &to_common);
    }

    if !LOGGED_READY.swap(true, Relaxed) {
        tracing::info!(?cur_mode, strength = s, hdr, ?size, "sharpen: first post-upscale pass executed");
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn clamps_strength_and_switches_modes() {
        set_strength(0.25);
        assert!((strength() - 0.25).abs() < 1e-6);
        set_strength(2.5);
        assert!((strength() - 1.0).abs() < 1e-6);
        set_strength(-1.0);
        assert_eq!(strength(), 0.0);
        set_strength(f64::NAN);
        assert_eq!(strength(), 0.0);

        set_mode_index(0);
        assert_eq!(mode(), Mode::Rcas);
        set_mode_index(1);
        assert_eq!(mode(), Mode::Cas);
        set_mode_index(2);
        assert_eq!(mode(), Mode::Cas);

        assert_eq!(parse_mode("rcas"), Mode::Rcas);
        assert_eq!(parse_mode("CAS"), Mode::Cas);
        assert_eq!(parse_mode("nis"), Mode::Cas);
    }

    #[test]
    fn accepts_hdr_and_sdr_formats_only() {
        assert!(supported_format(DXGI_FORMAT_R16G16B16A16_FLOAT));
        assert!(supported_format(DXGI_FORMAT_R11G11B10_FLOAT));
        assert!(supported_format(DXGI_FORMAT_R8G8B8A8_UNORM));
        assert!(!supported_format(DXGI_FORMAT_R16G16_FLOAT));
    }
}
