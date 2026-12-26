//! Runtime HLSL compute shader compilation via `d3dcompiler_47.dll` and small Enhanced-Barrier D3D12 helpers.
//!
//! Loaded dynamically so the workspace needs no extra crate dependencies and stays `--locked` offline.

use std::ffi::{CStr, c_void};
use std::sync::OnceLock;

use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::*;
use windows::core::Interface;

use crate::d3d::err;

type D3DCompileFn = unsafe extern "system" fn(
    p_src_data: *const c_void,
    src_data_size: usize,
    p_source_name: *const i8,
    p_defines: *const c_void,
    p_include: *const c_void,
    p_entrypoint: *const i8,
    p_target: *const i8,
    flags1: u32,
    flags2: u32,
    pp_code: *mut *mut c_void,
    pp_error_msgs: *mut *mut c_void,
) -> i32;

const D3DCOMPILE_OPTIMIZATION_LEVEL3: u32 = 1 << 15;

fn load_d3dcompile() -> Result<D3DCompileFn, String> {
    static FN: OnceLock<Result<usize, String>> = OnceLock::new();
    let res = FN.get_or_init(|| {
        use windows_sys::Win32::System::LibraryLoader::{GetProcAddress, LOAD_LIBRARY_SEARCH_SYSTEM32, LoadLibraryExW};
        let name: Vec<u16> = "d3dcompiler_47.dll\0".encode_utf16().collect();
        // SAFETY: null-terminated system library name.
        let mut module = unsafe { LoadLibraryExW(name.as_ptr(), std::ptr::null_mut(), LOAD_LIBRARY_SEARCH_SYSTEM32) };
        if module.is_null() {
            // Fallback to default search order if system32 search flags fail.
            module = unsafe { LoadLibraryExW(name.as_ptr(), std::ptr::null_mut(), 0) };
        }
        if module.is_null() {
            return Err("d3dcompiler_47.dll could not be loaded".into());
        }
        // SAFETY: live module handle, null-terminated export name.
        let proc = unsafe { GetProcAddress(module, c"D3DCompile".as_ptr().cast()) }
            .ok_or_else(|| "d3dcompiler_47.dll has no D3DCompile export".to_owned())?;
        Ok(proc as usize)
    });
    match res {
        // SAFETY: verified export signature from `d3dcompiler.h`.
        Ok(ptr) => Ok(unsafe { std::mem::transmute::<usize, D3DCompileFn>(*ptr) }),
        Err(e) => Err(e.clone()),
    }
}

/// Small wrapper over `ID3DBlob` COM vtable (`Release`=2, `GetBufferPointer`=3, `GetBufferSize`=4).
struct Blob(*mut c_void);

impl Blob {
    fn as_bytes(&self) -> &[u8] {
        if self.0.is_null() {
            return &[];
        }
        // SAFETY: valid `ID3DBlob` COM interface pointer.
        unsafe {
            let vtbl = *(self.0 as *const *const usize);
            let get_ptr: unsafe extern "system" fn(*mut c_void) -> *const u8 = std::mem::transmute(*vtbl.add(3));
            let get_size: unsafe extern "system" fn(*mut c_void) -> usize = std::mem::transmute(*vtbl.add(4));
            let ptr = get_ptr(self.0);
            let len = get_size(self.0);
            if ptr.is_null() || len == 0 { &[] } else { std::slice::from_raw_parts(ptr, len) }
        }
    }
}

impl Drop for Blob {
    fn drop(&mut self) {
        if !self.0.is_null() {
            // SAFETY: valid `ID3DBlob` COM interface pointer owned by this wrapper.
            unsafe {
                let vtbl = *(self.0 as *const *const usize);
                let release: unsafe extern "system" fn(*mut c_void) -> u32 = std::mem::transmute(*vtbl.add(2));
                release(self.0);
            }
        }
    }
}

/// Compiles an HLSL shader (with embedded `[RootSignature(...)]`) into DXBC bytecode (`cs_5_1`).
pub(crate) fn compile_cs(source: &str, entry: &CStr, target: &CStr) -> Result<Vec<u8>, String> {
    let compile = load_d3dcompile()?;
    let mut code_ptr: *mut c_void = std::ptr::null_mut();
    let mut err_ptr: *mut c_void = std::ptr::null_mut();
    // SAFETY: valid UTF-8 source buffer and null-terminated entry/target strings.
    let hr = unsafe {
        compile(
            source.as_ptr().cast(),
            source.len(),
            c"hustler_rr.hlsl".as_ptr(),
            std::ptr::null(),
            std::ptr::null(),
            entry.as_ptr(),
            target.as_ptr(),
            D3DCOMPILE_OPTIMIZATION_LEVEL3,
            0,
            &mut code_ptr,
            &mut err_ptr,
        )
    };
    let code = (!code_ptr.is_null()).then_some(Blob(code_ptr));
    let errs = (!err_ptr.is_null()).then_some(Blob(err_ptr));
    if hr < 0 {
        let msg = errs
            .as_ref()
            .map(|b| String::from_utf8_lossy(b.as_bytes()).trim().to_owned())
            .filter(|s| !s.is_empty())
            .unwrap_or_else(|| format!("HRESULT {hr:#x}"));
        return Err(format!("HLSL compile failed ({}): {msg}", entry.to_string_lossy()));
    }
    let Some(code) = code else {
        return Err("HLSL compile succeeded with null bytecode blob".into());
    };
    let bytes = code.as_bytes();
    if bytes.is_empty() {
        return Err("HLSL compile produced empty bytecode".into());
    }
    Ok(bytes.to_vec())
}

/// Creates a committed 2D texture in `D3D12_BARRIER_LAYOUT_COMMON` using Enhanced Barriers.
pub(crate) fn create_committed_2d(
    device: &ID3D12Device,
    size: [u32; 2],
    format: DXGI_FORMAT,
    flags: D3D12_RESOURCE_FLAGS,
) -> Result<ID3D12Resource, String> {
    let device10: ID3D12Device10 = device.cast().map_err(err("ID3D12Device10"))?;
    let desc = D3D12_RESOURCE_DESC1 {
        Dimension: D3D12_RESOURCE_DIMENSION_TEXTURE2D,
        Width: u64::from(size[0].max(1)),
        Height: size[1].max(1),
        DepthOrArraySize: 1,
        MipLevels: 1,
        Format: format,
        SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
        Flags: flags,
        ..Default::default()
    };
    let heap = D3D12_HEAP_PROPERTIES { Type: D3D12_HEAP_TYPE_DEFAULT, ..Default::default() };
    let mut resource: Option<ID3D12Resource> = None;
    // SAFETY: valid device10 and resource descriptor.
    unsafe {
        device10
            .CreateCommittedResource3(
                &heap,
                D3D12_HEAP_FLAG_NONE,
                &desc,
                D3D12_BARRIER_LAYOUT_COMMON,
                None,
                None,
                None,
                &mut resource,
            )
            .map_err(err("CreateCommittedResource3"))?;
    }
    resource.ok_or_else(|| "CreateCommittedResource3 returned no resource".into())
}

/// Builds a whole-resource Enhanced Barrier entry for a texture.
pub(crate) fn texture_barrier(
    texture: &ID3D12Resource,
    before: (D3D12_BARRIER_SYNC, D3D12_BARRIER_ACCESS, D3D12_BARRIER_LAYOUT),
    after: (D3D12_BARRIER_SYNC, D3D12_BARRIER_ACCESS, D3D12_BARRIER_LAYOUT),
) -> D3D12_TEXTURE_BARRIER {
    D3D12_TEXTURE_BARRIER {
        SyncBefore: before.0,
        SyncAfter: after.0,
        AccessBefore: before.1,
        AccessAfter: after.1,
        LayoutBefore: before.2,
        LayoutAfter: after.2,
        // SAFETY: barrier borrows the resource pointer for the duration of `list.Barrier`.
        pResource: unsafe { std::mem::transmute_copy(texture) },
        Subresources: D3D12_BARRIER_SUBRESOURCE_RANGE { IndexOrFirstMipLevel: u32::MAX, ..Default::default() },
        Flags: D3D12_TEXTURE_BARRIER_FLAG_NONE,
    }
}

/// Emits a slice of texture barriers as one `D3D12_BARRIER_GROUP`.
pub(crate) unsafe fn emit_texture_barriers(list: &ID3D12GraphicsCommandList7, barriers: &[D3D12_TEXTURE_BARRIER]) {
    if barriers.is_empty() {
        return;
    }
    let group = D3D12_BARRIER_GROUP {
        Type: D3D12_BARRIER_TYPE_TEXTURE,
        NumBarriers: barriers.len() as u32,
        Anonymous: D3D12_BARRIER_GROUP_0 { pTextureBarriers: barriers.as_ptr() },
    };
    // SAFETY: caller ensures an open list and live barrier resources.
    unsafe { list.Barrier(&[group]) };
}

pub(crate) const STATE_COMMON: (D3D12_BARRIER_SYNC, D3D12_BARRIER_ACCESS, D3D12_BARRIER_LAYOUT) =
    (D3D12_BARRIER_SYNC_ALL, D3D12_BARRIER_ACCESS_COMMON, D3D12_BARRIER_LAYOUT_COMMON);
pub(crate) const STATE_CS_SRV: (D3D12_BARRIER_SYNC, D3D12_BARRIER_ACCESS, D3D12_BARRIER_LAYOUT) =
    (D3D12_BARRIER_SYNC_COMPUTE_SHADING, D3D12_BARRIER_ACCESS_SHADER_RESOURCE, D3D12_BARRIER_LAYOUT_SHADER_RESOURCE);
pub(crate) const STATE_CS_UAV: (D3D12_BARRIER_SYNC, D3D12_BARRIER_ACCESS, D3D12_BARRIER_LAYOUT) =
    (D3D12_BARRIER_SYNC_COMPUTE_SHADING, D3D12_BARRIER_ACCESS_UNORDERED_ACCESS, D3D12_BARRIER_LAYOUT_UNORDERED_ACCESS);
pub(crate) const STATE_COPY_SRC: (D3D12_BARRIER_SYNC, D3D12_BARRIER_ACCESS, D3D12_BARRIER_LAYOUT) =
    (D3D12_BARRIER_SYNC_COPY, D3D12_BARRIER_ACCESS_COPY_SOURCE, D3D12_BARRIER_LAYOUT_COPY_SOURCE);
pub(crate) const STATE_COPY_DEST: (D3D12_BARRIER_SYNC, D3D12_BARRIER_ACCESS, D3D12_BARRIER_LAYOUT) =
    (D3D12_BARRIER_SYNC_COPY, D3D12_BARRIER_ACCESS_COPY_DEST, D3D12_BARRIER_LAYOUT_COPY_DEST);

/// Returns a typeless depth texture's shader-readable DXGI format.
pub(crate) fn depth_srv_format(format: DXGI_FORMAT) -> DXGI_FORMAT {
    match format {
        DXGI_FORMAT_R32_TYPELESS | DXGI_FORMAT_D32_FLOAT => DXGI_FORMAT_R32_FLOAT,
        DXGI_FORMAT_R32G8X24_TYPELESS | DXGI_FORMAT_D32_FLOAT_S8X24_UINT => DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS,
        DXGI_FORMAT_R24G8_TYPELESS | DXGI_FORMAT_D24_UNORM_S8_UINT => DXGI_FORMAT_R24_UNORM_X8_TYPELESS,
        DXGI_FORMAT_R16_TYPELESS | DXGI_FORMAT_D16_UNORM => DXGI_FORMAT_R16_UNORM,
        other => other,
    }
}

/// Ensures an unordered-access or render-target format is SRV-readable (e.g. `R8G8B8A8_UNORM_SRGB` when `srgb`).
pub(crate) fn color_srv_format(format: DXGI_FORMAT, srgb: bool) -> DXGI_FORMAT {
    match (format, srgb) {
        (DXGI_FORMAT_R8G8B8A8_TYPELESS | DXGI_FORMAT_R8G8B8A8_UNORM, true) => DXGI_FORMAT_R8G8B8A8_UNORM_SRGB,
        (DXGI_FORMAT_R8G8B8A8_TYPELESS, false) => DXGI_FORMAT_R8G8B8A8_UNORM,
        (DXGI_FORMAT_R16G16B16A16_TYPELESS, _) => DXGI_FORMAT_R16G16B16A16_FLOAT,
        (DXGI_FORMAT_R11G11B10_FLOAT, _) => DXGI_FORMAT_R11G11B10_FLOAT,
        (DXGI_FORMAT_R16_TYPELESS, _) => DXGI_FORMAT_R16_FLOAT,
        (DXGI_FORMAT_R32_TYPELESS, _) => DXGI_FORMAT_R32_FLOAT,
        (other, _) => other,
    }
}

/// Creates a compute root signature and PSO from DXBC bytecode containing an embedded `[RootSignature(...)]`.
pub(crate) fn create_compute_pso(
    device: &ID3D12Device,
    dxbc: &[u8],
) -> Result<(ID3D12RootSignature, ID3D12PipelineState), String> {
    // SAFETY: valid DXBC bytecode with embedded root signature.
    let root: ID3D12RootSignature = unsafe { device.CreateRootSignature(0, dxbc) }.map_err(err("CreateRootSignature"))?;
    let desc = D3D12_COMPUTE_PIPELINE_STATE_DESC {
        pRootSignature: std::mem::ManuallyDrop::new(Some(root.clone())),
        CS: D3D12_SHADER_BYTECODE { pShaderBytecode: dxbc.as_ptr().cast(), BytecodeLength: dxbc.len() },
        ..Default::default()
    };
    // SAFETY: `pRootSignature` is manually dropped after the call.
    let pso: ID3D12PipelineState = unsafe { device.CreateComputePipelineState(&desc) }.map_err(err("CreateComputePipelineState"))?;
    drop(std::mem::ManuallyDrop::into_inner(desc.pRootSignature));
    Ok((root, pso))
}
