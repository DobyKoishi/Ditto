//! AMD FidelityFX Super Resolution (FSR 3/4) upscaler backend.
//!
//! Forwards the engine's `ffxCreateContext` / `ffxDispatch` / `ffxQuery` / `ffxDestroyContext`
//! calls to AMD's PC libraries (`amd_fidelityfx_loader_dx12.dll` and
//! `amd_fidelityfx_upscaler_dx12.dll`) located via `LARP_FSR_PATH`, `<program>/fsr/`,
//! or `<program>/`. No AMD binaries are bundled.
//!
//! Reference: Darner `native/crates/darner-pc/src/render/fsr.rs` and `fsr_files.rs`
//! (GPL-3.0-or-later).
use std::ffi::{CStr, c_void};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};

use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::*;
use windows::core::Interface;

use super::ffx::{Create as FfxCreate, Dispatch as FfxDispatch};

pub(crate) const LOADER_DLL: &str = "amd_fidelityfx_loader_dx12.dll";
pub(crate) const UPSCALER_DLL: &str = "amd_fidelityfx_upscaler_dx12.dll";
pub(crate) const MONOLITH_DLL: &str = "amd_fidelityfx_dx12.dll";

const QUERY_VERSIONS: u64 = 4;
const QUERY_PROVIDER: u64 = 6;
const DESC_BACKEND_DX12: u64 = 2;
const DESC_CREATE_UPSCALE: u64 = 0x1_0000;
const DESC_DISPATCH_UPSCALE: u64 = 0x1_0001;

const FLAG_HDR: u32 = 1 << 0;
const FLAG_FULL_SIZE_MOTION: u32 = 1 << 1;
const FLAG_JITTERED_MOTION: u32 = 1 << 2;
const FLAG_DEPTH_INVERTED: u32 = 1 << 3;
const FLAG_AUTO_EXPOSURE: u32 = 1 << 5;

const STATE_UNORDERED_ACCESS: u32 = 1 << 1;
const STATE_COMPUTE_READ: u32 = 1 << 2;

#[repr(C)]
#[derive(Clone, Copy)]
struct Header {
    kind: u64,
    next: *mut Header,
}

const fn alone(kind: u64) -> Header {
    Header { kind, next: std::ptr::null_mut() }
}

#[repr(C)]
struct Backend {
    header: Header,
    device: *mut c_void,
}

#[repr(C)]
struct Versions {
    header: Header,
    of: u64,
    device: *mut c_void,
    count: *mut u64,
    ids: *mut u64,
    names: *mut *const i8,
}

#[repr(C)]
struct Provider {
    header: Header,
    id: u64,
    name: *const i8,
}

type MessageFn = unsafe extern "C" fn(kind: u32, text: *const u16);

#[repr(C)]
#[derive(Clone, Copy)]
struct CreateDesc {
    header: Header,
    flags: u32,
    most_render: [u32; 2],
    most_output: [u32; 2],
    message: Option<MessageFn>,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
struct ResourceDesc {
    resource: *mut c_void,
    kind: u32,
    format: u32,
    width: u32,
    height: u32,
    depth: u32,
    levels: u32,
    flags: u32,
    usage: u32,
    state: u32,
}

const EMPTY_RES: ResourceDesc = ResourceDesc {
    resource: std::ptr::null_mut(),
    kind: 0,
    format: 0,
    width: 0,
    height: 0,
    depth: 0,
    levels: 0,
    flags: 0,
    usage: 0,
    state: 0,
};

#[repr(C)]
#[derive(Clone, Copy)]
struct DispatchDesc {
    header: Header,
    list: *mut c_void,
    /// Color, depth, motion vectors, exposure, reactive mask, transparency mask, output.
    textures: [ResourceDesc; 7],
    jitter: [f32; 2],
    motion_scale: [f32; 2],
    render: [u32; 2],
    output: [u32; 2],
    enable_sharpening: u8,
    sharpness: f32,
    frame_ms: f32,
    pre_exposure: f32,
    reset: u8,
    planes: [f32; 2],
    fov_vertical: f32,
    view_space_to_meters: f32,
    flags: u32,
}

const _: () = {
    assert!(size_of::<ResourceDesc>() == 0x30);
    assert!(size_of::<CreateDesc>() == 0x30);
    assert!(size_of::<DispatchDesc>() == 0x1B0);
    assert!(std::mem::offset_of!(DispatchDesc, jitter) == 0x168);
    assert!(std::mem::offset_of!(DispatchDesc, sharpness) == 0x18C);
    assert!(std::mem::offset_of!(DispatchDesc, reset) == 0x198);
};

struct Library {
    create: unsafe extern "C" fn(*mut *mut c_void, *mut Header, *const c_void) -> u32,
    destroy: unsafe extern "C" fn(*mut *mut c_void, *const c_void) -> u32,
    query: unsafe extern "C" fn(*mut *mut c_void, *mut Header) -> u32,
    dispatch: unsafe extern "C" fn(*mut *mut c_void, *const Header) -> u32,
}

/// Active AMD FidelityFX runtime loaded for upscaling.
pub(crate) struct Fsr {
    library: Library,
    device: ID3D12Device,
    path: PathBuf,
    versions: Vec<String>,
}

// SAFETY: `Library` holds process-lifetime function pointers; callers serialize per-context.
unsafe impl Send for Fsr {}
// SAFETY: as above.
unsafe impl Sync for Fsr {}

/// A live FSR upscaling context bound to one `ffxCreateContext` handle.
pub(crate) struct FsrContext {
    library: *const Library,
    handle: *mut c_void,
    pub(crate) render: [u32; 2],
    pub(crate) output: [u32; 2],
}

// SAFETY: owned per-context handle serialized by the caller's Mutex.
unsafe impl Send for FsrContext {}

impl Drop for FsrContext {
    fn drop(&mut self) {
        if !self.handle.is_null() {
            // SAFETY: handle created by `library.create`, retired after GPU completion.
            unsafe { ((*self.library).destroy)(&mut self.handle, std::ptr::null()) };
        }
    }
}

/// Resolves candidate folders for AMD FidelityFX DLLs in priority order.
pub(crate) fn search_paths(explicit: Option<&Path>, program: &Path) -> Vec<(PathBuf, &'static str)> {
    let mut out = Vec::new();
    if let Some(dir) = explicit.filter(|p| !p.as_os_str().is_empty()) {
        out.push((dir.to_path_buf(), LOADER_DLL));
        out.push((dir.to_path_buf(), MONOLITH_DLL));
    }
    let fsr_dir = program.join("fsr");
    out.push((fsr_dir.clone(), LOADER_DLL));
    out.push((fsr_dir, MONOLITH_DLL));
    out.push((program.to_path_buf(), LOADER_DLL));
    out.push((program.to_path_buf(), MONOLITH_DLL));
    out
}

fn find_loader(explicit: Option<&Path>, program: &Path) -> Result<PathBuf, String> {
    let candidates = search_paths(explicit, program);
    for (dir, dll) in &candidates {
        let candidate = dir.join(dll);
        if !candidate.is_file() {
            continue;
        }
        // Modular loader requires the upscaler backend DLL beside it.
        if *dll == LOADER_DLL && !dir.join(UPSCALER_DLL).is_file() {
            continue;
        }
        return Ok(candidate);
    }
    Err(format!(
        "no AMD FidelityFX runtime found (expected {LOADER_DLL} + {UPSCALER_DLL} or {MONOLITH_DLL} in LARP_FSR_PATH, {} or {})",
        program.join("fsr").display(),
        program.display()
    ))
}

unsafe extern "C" fn log_message(kind: u32, text: *const u16) {
    static COUNT: AtomicU64 = AtomicU64::new(0);
    if text.is_null() || COUNT.fetch_add(1, Relaxed) >= 40 {
        return;
    }
    // SAFETY: terminated UTF-16 string valid for this callback.
    let msg = unsafe { String::from_utf16_lossy(windows::core::PCWSTR(text).as_wide()) };
    tracing::warn!(kind, "FSR: {}", msg.trim_end());
}

fn flags_from(of: &FfxCreate) -> u32 {
    let mut flags = 0u32;
    if of.hdr {
        flags |= FLAG_HDR;
    }
    if of.full_size_motion {
        flags |= FLAG_FULL_SIZE_MOTION;
    }
    if of.jittered_motion {
        flags |= FLAG_JITTERED_MOTION;
    }
    if of.depth_inverted {
        flags |= FLAG_DEPTH_INVERTED;
    }
    if of.auto_exposure {
        flags |= FLAG_AUTO_EXPOSURE;
    }
    flags
}

fn cstr(ptr: *const i8) -> String {
    if ptr.is_null() {
        return "?".to_owned();
    }
    // SAFETY: static NUL-terminated string owned by AMD's library.
    unsafe { CStr::from_ptr(ptr) }.to_string_lossy().into_owned()
}

fn query_versions(library: &Library, device: &ID3D12Device) -> Vec<String> {
    let mut count = 0u64;
    let mut ask = Versions {
        header: alone(QUERY_VERSIONS),
        of: DESC_CREATE_UPSCALE,
        device: device.as_raw(),
        count: &mut count,
        ids: std::ptr::null_mut(),
        names: std::ptr::null_mut(),
    };
    // SAFETY: stateless query with null context.
    if unsafe { (library.query)(std::ptr::null_mut(), &mut ask.header) } != 0 || count == 0 {
        return Vec::new();
    }
    let mut ids = vec![0u64; count as usize];
    let mut names = vec![std::ptr::null(); count as usize];
    ask.ids = ids.as_mut_ptr();
    ask.names = names.as_mut_ptr();
    // SAFETY: buffers sized to the returned count.
    if unsafe { (library.query)(std::ptr::null_mut(), &mut ask.header) } != 0 {
        return Vec::new();
    }
    names.into_iter().map(cstr).collect()
}

impl Fsr {
    pub(crate) fn start(device: &ID3D12Device, program: &Path) -> Result<Fsr, String> {
        use windows_sys::Win32::System::LibraryLoader::{
            GetProcAddress, LOAD_WITH_ALTERED_SEARCH_PATH, LoadLibraryExW,
        };
        let explicit = std::env::var_os("LARP_FSR_PATH").map(PathBuf::from);
        let path = find_loader(explicit.as_deref(), program)?;
        let abs = std::path::absolute(&path).map_err(|e| e.to_string())?;
        let wide: Vec<u16> = std::os::windows::ffi::OsStrExt::encode_wide(abs.as_os_str()).chain([0]).collect();
        // SAFETY: NUL-terminated absolute path; searches beside the DLL for companions.
        let module = unsafe { LoadLibraryExW(wide.as_ptr(), std::ptr::null_mut(), LOAD_WITH_ALTERED_SEARCH_PATH) };
        if module.is_null() {
            return Err(format!("{} failed to load: {}", abs.display(), std::io::Error::last_os_error()));
        }
        let find = |name: &CStr| -> Result<usize, String> {
            // SAFETY: loaded module retained for process lifetime.
            unsafe { GetProcAddress(module, name.as_ptr().cast()) }
                .map(|f| f as usize)
                .ok_or_else(|| format!("{} missing export {}", abs.display(), name.to_string_lossy()))
        };
        // SAFETY: official FidelityFX API signatures (`ffx_api.h`).
        let library = unsafe {
            Library {
                create: std::mem::transmute::<usize, unsafe extern "C" fn(*mut *mut c_void, *mut Header, *const c_void) -> u32>(find(c"ffxCreateContext")?),
                destroy: std::mem::transmute::<usize, unsafe extern "C" fn(*mut *mut c_void, *const c_void) -> u32>(find(c"ffxDestroyContext")?),
                query: std::mem::transmute::<usize, unsafe extern "C" fn(*mut *mut c_void, *mut Header) -> u32>(find(c"ffxQuery")?),
                dispatch: std::mem::transmute::<usize, unsafe extern "C" fn(*mut *mut c_void, *const Header) -> u32>(find(c"ffxDispatch")?),
            }
        };
        let versions = query_versions(&library, device);
        if versions.is_empty() {
            return Err(format!("{} reported no FSR upscaler providers for this GPU", abs.display()));
        }
        tracing::info!("FSR: loaded {} (versions: {})", abs.display(), versions.join(", "));
        Ok(Fsr { library, device: device.clone(), path: abs, versions })
    }

    pub(crate) fn summary(&self) -> String {
        format!("{} [{}]", self.path.display(), self.versions.join(", "))
    }

    pub(crate) fn create_context(&self, of: &FfxCreate, render: [u32; 2], output: [u32; 2]) -> Result<FsrContext, String> {
        let mut backend = Backend { header: alone(DESC_BACKEND_DX12), device: self.device.as_raw() };
        let mut desc = CreateDesc {
            header: Header { kind: DESC_CREATE_UPSCALE, next: &mut backend.header },
            flags: flags_from(of),
            most_render: of.most_render,
            most_output: of.most_output,
            message: Some(log_message),
        };
        let mut handle = std::ptr::null_mut();
        // SAFETY: stack descriptors remain valid throughout the call.
        let code = unsafe { (self.library.create)(&mut handle, &mut desc.header, std::ptr::null()) };
        if code != 0 || handle.is_null() {
            return Err(format!("ffxCreateContext {:?} -> {:?} failed ({code})", render, output));
        }
        let mut provider = Provider { header: alone(QUERY_PROVIDER), id: 0, name: std::ptr::null() };
        // SAFETY: newly created context handle.
        let named = unsafe { (self.library.query)(&mut handle, &mut provider.header) } == 0;
        tracing::info!(
            "FSR: created context {:?} -> {:?} (provider: {})",
            render,
            output,
            if named { cstr(provider.name) } else { "default".to_owned() }
        );
        Ok(FsrContext { library: &self.library, handle, render, output })
    }

    #[allow(clippy::too_many_arguments)]
    pub(crate) fn dispatch(
        &self,
        ctx: &mut FsrContext,
        list: &ID3D12GraphicsCommandList7,
        of: &FfxDispatch,
        textures: [Option<&ID3D12Resource>; 7],
        sharpness: f32,
        reset: bool,
    ) -> Result<(), String> {
        // FidelityFX records legacy barriers; move resources from COMMON to expected states and back.
        let mut enter = Vec::with_capacity(7);
        let mut exit = Vec::with_capacity(7);
        let mut descs = [EMPTY_RES; 7];
        for (idx, tex) in textures.into_iter().enumerate() {
            let Some(res) = tex else { continue };
            let target = if idx == 6 {
                D3D12_RESOURCE_STATE_UNORDERED_ACCESS
            } else {
                D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE
            };
            enter.push(transition(res, D3D12_RESOURCE_STATE_COMMON, target));
            exit.push(transition(res, target, D3D12_RESOURCE_STATE_COMMON));
            descs[idx] = describe_resource(res, if idx == 6 { STATE_UNORDERED_ACCESS } else { STATE_COMPUTE_READ });
        }
        let output = if of.upscale.contains(&0) { ctx.output } else { of.upscale };
        let desc = DispatchDesc {
            header: alone(DESC_DISPATCH_UPSCALE),
            list: list.as_raw(),
            textures: descs,
            jitter: of.jitter,
            motion_scale: of.motion_scale,
            render: of.render,
            output,
            enable_sharpening: u8::from(sharpness > 0.0),
            sharpness: sharpness.clamp(0.0, 1.0),
            frame_ms: of.frame_ms,
            pre_exposure: of.pre_exposure,
            reset: u8::from(reset),
            planes: of.planes,
            fov_vertical: of.angle,
            view_space_to_meters: 1.0,
            flags: 0,
        };
        // SAFETY: open D3D12 command list; resources remain alive until GPU completion.
        let code = unsafe {
            if !enter.is_empty() {
                list.ResourceBarrier(&enter);
            }
            let code = (self.library.dispatch)(&mut ctx.handle, &desc.header);
            if !exit.is_empty() {
                list.ResourceBarrier(&exit);
            }
            code
        };
        if code == 0 { Ok(()) } else { Err(format!("ffxDispatch failed ({code})")) }
    }
}

fn transition(res: &ID3D12Resource, before: D3D12_RESOURCE_STATES, after: D3D12_RESOURCE_STATES) -> D3D12_RESOURCE_BARRIER {
    D3D12_RESOURCE_BARRIER {
        Type: D3D12_RESOURCE_BARRIER_TYPE_TRANSITION,
        Flags: D3D12_RESOURCE_BARRIER_FLAG_NONE,
        Anonymous: D3D12_RESOURCE_BARRIER_0 {
            Transition: std::mem::ManuallyDrop::new(D3D12_RESOURCE_TRANSITION_BARRIER {
                pResource: unsafe { std::mem::transmute_copy(res) },
                Subresource: D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES,
                StateBefore: before,
                StateAfter: after,
            }),
        },
    }
}

fn ffx_format(format: DXGI_FORMAT) -> u32 {
    match format {
        DXGI_FORMAT_R32G32B32A32_TYPELESS => 1,
        DXGI_FORMAT_R32G32B32A32_UINT => 2,
        DXGI_FORMAT_R32G32B32A32_FLOAT => 3,
        DXGI_FORMAT_R16G16B16A16_FLOAT => 4,
        DXGI_FORMAT_R32G32_FLOAT => 6,
        DXGI_FORMAT_X32_TYPELESS_G8X24_UINT | DXGI_FORMAT_X24_TYPELESS_G8_UINT | DXGI_FORMAT_R8_UINT => 7,
        DXGI_FORMAT_R24G8_TYPELESS | DXGI_FORMAT_D24_UNORM_S8_UINT | DXGI_FORMAT_R24_UNORM_X8_TYPELESS | DXGI_FORMAT_R32_UINT => 8,
        DXGI_FORMAT_R8G8B8A8_TYPELESS => 9,
        DXGI_FORMAT_R8G8B8A8_UNORM => 10,
        DXGI_FORMAT_R8G8B8A8_SNORM => 11,
        DXGI_FORMAT_R8G8B8A8_UNORM_SRGB => 12,
        DXGI_FORMAT_B8G8R8A8_TYPELESS => 13,
        DXGI_FORMAT_B8G8R8A8_UNORM => 14,
        DXGI_FORMAT_B8G8R8A8_UNORM_SRGB => 15,
        DXGI_FORMAT_R11G11B10_FLOAT => 16,
        DXGI_FORMAT_R10G10B10A2_UNORM => 17,
        DXGI_FORMAT_R16G16_FLOAT => 18,
        DXGI_FORMAT_R16G16_UINT => 19,
        DXGI_FORMAT_R16_FLOAT => 21,
        DXGI_FORMAT_R16_UINT => 22,
        DXGI_FORMAT_D16_UNORM | DXGI_FORMAT_R16_UNORM => 23,
        DXGI_FORMAT_R16_SNORM => 24,
        DXGI_FORMAT_R8_UNORM | DXGI_FORMAT_A8_UNORM => 25,
        DXGI_FORMAT_R8G8_UNORM => 26,
        DXGI_FORMAT_R8G8_UINT => 27,
        DXGI_FORMAT_R32G8X24_TYPELESS | DXGI_FORMAT_D32_FLOAT_S8X24_UINT | DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS | DXGI_FORMAT_D32_FLOAT | DXGI_FORMAT_R32_FLOAT => 28,
        DXGI_FORMAT_R9G9B9E5_SHAREDEXP => 29,
        DXGI_FORMAT_R16G16B16A16_TYPELESS => 30,
        DXGI_FORMAT_R32G32_TYPELESS => 31,
        DXGI_FORMAT_R10G10B10A2_TYPELESS => 32,
        DXGI_FORMAT_R16G16_TYPELESS => 33,
        DXGI_FORMAT_R16_TYPELESS => 34,
        DXGI_FORMAT_R8_TYPELESS => 35,
        DXGI_FORMAT_R8G8_TYPELESS => 36,
        DXGI_FORMAT_R32_TYPELESS => 37,
        DXGI_FORMAT_R8_SNORM => 39,
        _ => 0,
    }
}

fn describe_resource(texture: &ID3D12Resource, state: u32) -> ResourceDesc {
    // SAFETY: stateless resource descriptor query.
    let desc = unsafe { texture.GetDesc() };
    let depth = match desc.Format {
        DXGI_FORMAT_D16_UNORM | DXGI_FORMAT_D32_FLOAT => 1 << 2,
        DXGI_FORMAT_D24_UNORM_S8_UINT | DXGI_FORMAT_D32_FLOAT_S8X24_UINT => 1 << 2 | 1 << 5,
        _ => 0,
    };
    let kind = match (desc.Dimension, desc.DepthOrArraySize) {
        (D3D12_RESOURCE_DIMENSION_TEXTURE1D, _) => 1,
        (D3D12_RESOURCE_DIMENSION_TEXTURE2D, 6) => 3,
        (D3D12_RESOURCE_DIMENSION_TEXTURE2D, _) => 2,
        (D3D12_RESOURCE_DIMENSION_TEXTURE3D, _) => 4,
        _ => 0,
    };
    ResourceDesc {
        resource: texture.as_raw(),
        kind,
        format: ffx_format(desc.Format),
        width: desc.Width as u32,
        height: desc.Height,
        depth: desc.DepthOrArraySize.into(),
        levels: desc.MipLevels.into(),
        flags: 0,
        usage: depth | if desc.Flags.contains(D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS) { 1 << 1 } else { 0 },
        state,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn finds_modular_or_monolith_dll_in_priority_order() {
        let root = std::env::temp_dir().join(format!("ditto-fsr-test-{}", std::process::id()));
        let program = root.join("bin");
        let explicit = root.join("custom");
        std::fs::create_dir_all(program.join("fsr")).unwrap();
        std::fs::create_dir_all(&explicit).unwrap();

        assert!(find_loader(None, &program).is_err());

        // Loader alone without upscaler backend is skipped.
        std::fs::write(program.join("fsr").join(LOADER_DLL), b"x").unwrap();
        assert!(find_loader(None, &program).is_err());

        std::fs::write(program.join("fsr").join(UPSCALER_DLL), b"x").unwrap();
        assert_eq!(find_loader(None, &program).unwrap(), program.join("fsr").join(LOADER_DLL));

        // Explicit folder overrides default.
        std::fs::write(explicit.join(MONOLITH_DLL), b"x").unwrap();
        assert_eq!(find_loader(Some(&explicit), &program).unwrap(), explicit.join(MONOLITH_DLL));

        std::fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn flags_map_from_ffx_create() {
        let create = FfxCreate {
            hdr: true,
            full_size_motion: false,
            jittered_motion: true,
            depth_inverted: true,
            auto_exposure: true,
            most_render: [1706, 960],
            most_output: [2560, 1440],
        };
        assert_eq!(flags_from(&create), FLAG_HDR | FLAG_JITTERED_MOTION | FLAG_DEPTH_INVERTED | FLAG_AUTO_EXPOSURE);
    }
}
