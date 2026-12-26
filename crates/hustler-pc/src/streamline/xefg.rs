//! Intel XeSS Frame Generation (`frame_generator = xess` or `LARP_XESS_FG=2..4`).
//!
//! Uses Intel's proxy swap chain (`libxess_fg.dll` + `libxell.dll` loaded from
//! `LARP_XESS_PATH`, `<program>/xess/`, or `<program>/`) to generate and pace
//! intermediate frames with HUD-less separation. No Intel binaries are bundled.
//!
//! Reference: LMB `crates/larp-gpu/src/xefg.rs` and MrEikka/jaxe (GPL-3.0-or-later).
use std::ffi::{CStr, c_char, c_void};
use std::path::{Path, PathBuf};
use std::ptr::{null, null_mut};
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering::{Acquire, Relaxed, Release}};
use std::sync::{Mutex, OnceLock};

use windows::Win32::Foundation::{CloseHandle, HWND, WAIT_OBJECT_0};
use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::{DXGI_SWAP_CHAIN_DESC1, IDXGIFactory2, IDXGISwapChain3, IDXGISwapChain4};
use windows::Win32::System::Threading::{CreateEventW, WaitForSingleObject};
use windows::core::{GUID, Interface};

use super::Scene;

type Handle = *mut c_void;
type LogFn = unsafe extern "C" fn(*const c_char, u32, *mut c_void);

const SUCCESS: i32 = 0;
const INIT_INVERTED_DEPTH: u32 = 1 << 0;
const INIT_JITTERED_MV: u32 = 1 << 4;
const RES_HUDLESS_COLOR: u32 = 0;
const RES_DEPTH: u32 = 1;
const RES_MOTION_VECTOR: u32 = 2;
const RV_ONLY_NOW: u32 = 1;
const UI_MODE_BACKBUFFER_HUDLESS: u32 = 4;
const LOG_WARNING: u32 = 2;
const XELL_SIMULATION_START: u32 = 0;
const XELL_SIMULATION_END: u32 = 1;
const XELL_RENDERSUBMIT_START: u32 = 2;
const XELL_RENDERSUBMIT_END: u32 = 3;
const XELL_PRESENT_START: u32 = 4;
const XELL_PRESENT_END: u32 = 5;

#[repr(C)]
struct InitParams {
    application_swap_chain: *mut c_void,
    init_flags: u32,
    max_interpolated_frames: u32,
    creation_node_mask: u32,
    visible_node_mask: u32,
    temp_buffer_heap: *mut c_void,
    buffer_heap_offset: u64,
    temp_texture_heap: *mut c_void,
    texture_heap_offset: u64,
    pipeline_library: *mut c_void,
    ui_mode: u32,
}

#[repr(C)]
struct ResourceData {
    kind: u32,
    validity: u32,
    base: [u32; 2],
    size: [u32; 2],
    resource: *mut c_void,
    incoming_state: i32,
}

#[repr(C)]
struct FrameConstants {
    view: [f32; 16],
    projection: [f32; 16],
    jitter: [f32; 2],
    motion_scale: [f32; 2],
    reset_history: u32,
    frame_render_time: f32,
}

#[repr(C)]
#[derive(Default)]
struct Properties {
    required_descriptor_count: u32,
    temp_buffer_heap_size: u64,
    temp_texture_heap_size: u64,
    constant_buffer_size: u64,
    max_supported_interpolations: u32,
}

#[repr(C)]
#[derive(Default)]
struct Version {
    major: u16,
    minor: u16,
    patch: u16,
    reserved: u16,
}

#[repr(C)]
struct SleepParams {
    minimum_interval_us: u32,
    bits: u32,
}

const _: () = {
    assert!(size_of::<InitParams>() == 72);
    assert!(size_of::<ResourceData>() == 40);
    assert!(size_of::<FrameConstants>() == 152);
    assert!(size_of::<Properties>() == 40);
};

struct Api {
    create: unsafe extern "C" fn(*mut c_void, *mut Handle) -> i32,
    set_logging: unsafe extern "C" fn(Handle, u32, LogFn, *mut c_void) -> i32,
    set_latency: unsafe extern "C" fn(Handle, Handle) -> i32,
    init_from_desc: unsafe extern "C" fn(
        Handle,
        HWND,
        *const DXGI_SWAP_CHAIN_DESC1,
        *const c_void,
        *mut c_void,
        *mut c_void,
        *const InitParams,
    ) -> i32,
    swap_chain_ptr: unsafe extern "C" fn(Handle, *const GUID, *mut *mut c_void) -> i32,
    properties: unsafe extern "C" fn(Handle, *mut Properties) -> i32,
    set_interpolated: unsafe extern "C" fn(Handle, u32) -> i32,
    set_enabled: unsafe extern "C" fn(Handle, u32) -> i32,
    tag_resource: unsafe extern "C" fn(Handle, *mut c_void, u32, *const ResourceData) -> i32,
    tag_constants: unsafe extern "C" fn(Handle, u32, *const FrameConstants) -> i32,
    set_present_id: unsafe extern "C" fn(Handle, u32) -> i32,
    xell_create: unsafe extern "C" fn(*mut c_void, *mut Handle) -> i32,
    xell_sleep_mode: unsafe extern "C" fn(Handle, *const SleepParams) -> i32,
    xell_sleep: unsafe extern "C" fn(Handle, u32) -> i32,
    xell_marker: unsafe extern "C" fn(Handle, u32, u32) -> i32,
    destroy: unsafe extern "C" fn(Handle) -> i32,
    xell_destroy: unsafe extern "C" fn(Handle) -> i32,
}

struct Running {
    fg: Handle,
    xell: Handle,
    api: &'static Api,
    max_interpolated: u32,
    current_interpolated: u32,
    enabled: bool,
    present_id: u32,
    last_depth: Option<ID3D12Resource>,
    last_motion: Option<ID3D12Resource>,
}

// SAFETY: guarded by `RUNNING` mutex and used strictly on the render/present path.
unsafe impl Send for Running {}

static API: OnceLock<Result<Api, String>> = OnceLock::new();
static RUNNING: Mutex<Option<Running>> = Mutex::new(None);
static ACTIVE: AtomicBool = AtomicBool::new(false);
static WANTED_BETWEEN: AtomicU32 = AtomicU32::new(0);
static XESS_DIR: OnceLock<PathBuf> = OnceLock::new();

pub(crate) fn clamp_between(between: u32, max_interpolated: u32) -> u32 {
    between.min(3).min(max_interpolated)
}

pub(crate) fn resolve_xess_dir(explicit: Option<&Path>, program: &Path) -> Result<PathBuf, String> {
    let mut candidates = Vec::new();
    if let Some(p) = explicit.filter(|p| !p.as_os_str().is_empty()) {
        candidates.push(p.to_path_buf());
    }
    candidates.push(program.join("xess"));
    candidates.push(program.to_path_buf());
    for dir in candidates {
        if dir.join("libxess_fg.dll").is_file() && dir.join("libxell.dll").is_file() {
            return Ok(dir);
        }
    }
    Err(format!(
        "no Intel XeSS FG runtime found (expected libxess_fg.dll and libxell.dll in LARP_XESS_PATH, {} or {})",
        program.join("xess").display(),
        program.display()
    ))
}

unsafe extern "C" fn log_callback(message: *const c_char, level: u32, _: *mut c_void) {
    if message.is_null() {
        return;
    }
    // SAFETY: terminated C string owned by Intel's runtime for this call.
    let text = unsafe { CStr::from_ptr(message) }.to_string_lossy();
    if level >= 3 {
        tracing::warn!(%text, "XeSS FG");
    } else {
        tracing::info!(%text, "XeSS FG");
    }
}

fn load_api(dir: &Path) -> Result<Api, String> {
    use windows_sys::Win32::System::LibraryLoader::{
        GetProcAddress, LOAD_WITH_ALTERED_SEARCH_PATH, LoadLibraryExW,
    };
    let open = |name: &str| -> Result<_, String> {
        let full = dir.join(name);
        let wide: Vec<u16> = std::os::windows::ffi::OsStrExt::encode_wide(full.as_os_str()).chain([0]).collect();
        // SAFETY: NUL-terminated path.
        let module = unsafe { LoadLibraryExW(wide.as_ptr(), null_mut(), LOAD_WITH_ALTERED_SEARCH_PATH) };
        if module.is_null() { Err(format!("failed to load {}", full.display())) } else { Ok(module) }
    };
    let xell = open("libxell.dll")?;
    let fg = open("libxess_fg.dll")?;
    let find = |m, name: &CStr| -> Result<usize, String> {
        // SAFETY: retained module and NUL-terminated symbol name.
        unsafe { GetProcAddress(m, name.as_ptr().cast()) }
            .map(|f| f as usize)
            .ok_or_else(|| format!("missing export {}", name.to_string_lossy()))
    };
    macro_rules! sym {
        ($m:expr, $n:literal) => {
            // SAFETY: official XeSS FG / XeLL SDK signatures.
            unsafe { std::mem::transmute::<usize, _>(find($m, $n)?) }
        };
    }
    let mut ver = Version::default();
    let get_ver: unsafe extern "C" fn(*mut Version) -> i32 = sym!(fg, c"xefgSwapChainGetVersion");
    // SAFETY: valid out pointer.
    if unsafe { get_ver(&mut ver) } >= SUCCESS {
        tracing::info!("XeSS FG: loaded v{}.{}.{} from {}", ver.major, ver.minor, ver.patch, dir.display());
    }
    Ok(Api {
        create: sym!(fg, c"xefgSwapChainD3D12CreateContext"),
        set_logging: sym!(fg, c"xefgSwapChainSetLoggingCallback"),
        set_latency: sym!(fg, c"xefgSwapChainSetLatencyReduction"),
        init_from_desc: sym!(fg, c"xefgSwapChainD3D12InitFromSwapChainDesc"),
        swap_chain_ptr: sym!(fg, c"xefgSwapChainD3D12GetSwapChainPtr"),
        properties: sym!(fg, c"xefgSwapChainGetProperties"),
        set_interpolated: sym!(fg, c"xefgSwapChainSetNumInterpolatedFrames"),
        set_enabled: sym!(fg, c"xefgSwapChainSetEnabled"),
        tag_resource: sym!(fg, c"xefgSwapChainD3D12TagFrameResource"),
        tag_constants: sym!(fg, c"xefgSwapChainTagFrameConstants"),
        set_present_id: sym!(fg, c"xefgSwapChainSetPresentId"),
        xell_create: sym!(xell, c"xellD3D12CreateContext"),
        xell_sleep_mode: sym!(xell, c"xellSetSleepMode"),
        xell_sleep: sym!(xell, c"xellSleep"),
        xell_marker: sym!(xell, c"xellAddMarkerData"),
        destroy: sym!(fg, c"xefgSwapChainDestroy"),
        xell_destroy: sym!(xell, c"xellDestroyContext"),
    })
}

pub(crate) fn start(program: &Path, between: u32) -> bool {
    WANTED_BETWEEN.store(between.min(3), Relaxed);
    let explicit = std::env::var_os("LARP_XESS_PATH").map(PathBuf::from);
    let dir = match resolve_xess_dir(explicit.as_deref(), program) {
        Ok(dir) => dir,
        Err(why) => {
            tracing::warn!("XeSS FG: unavailable in this run: {why}");
            return false;
        }
    };
    let _ = XESS_DIR.set(dir.clone());
    match API.get_or_init(|| load_api(&dir)) {
        Ok(_) => true,
        Err(why) => {
            tracing::warn!("XeSS FG: failed to initialize: {why}");
            false
        }
    }
}

pub(crate) fn ready() -> bool {
    ACTIVE.load(Acquire)
}

pub(crate) fn set_between(between: u32) {
    WANTED_BETWEEN.store(between.min(3), Relaxed);
    let mut guard = RUNNING.lock().unwrap_or_else(|e| e.into_inner());
    if let Some(r) = guard.as_mut() {
        let clamped = clamp_between(between, r.max_interpolated);
        if clamped == 0 {
            if r.enabled {
                // SAFETY: live XeSS FG context.
                let _ = unsafe { (r.api.set_enabled)(r.fg, 0) };
                r.enabled = false;
            }
        } else {
            if clamped != r.current_interpolated {
                // SAFETY: live XeSS FG context.
                if unsafe { (r.api.set_interpolated)(r.fg, clamped) } >= SUCCESS {
                    r.current_interpolated = clamped;
                }
            }
            if !r.enabled {
                // SAFETY: live XeSS FG context.
                if unsafe { (r.api.set_enabled)(r.fg, 1) } >= SUCCESS {
                    r.enabled = true;
                }
            }
        }
    }
}

pub(crate) fn create_swap_chain(
    device: &ID3D12Device,
    queue: &ID3D12CommandQueue,
    factory: &IDXGIFactory2,
    hwnd: HWND,
    desc: &DXGI_SWAP_CHAIN_DESC1,
) -> Result<IDXGISwapChain3, String> {
    let api = API.get().ok_or("XeSS FG not started")?.as_ref().map_err(Clone::clone)?;
    let mut xell = null_mut();
    // SAFETY: live D3D12 device.
    if unsafe { (api.xell_create)(device.as_raw(), &mut xell) } < SUCCESS || xell.is_null() {
        return Err("xellD3D12CreateContext failed".to_owned());
    }
    // SAFETY: newly created XeLL context.
    if unsafe { (api.xell_sleep_mode)(xell, &SleepParams { minimum_interval_us: 0, bits: 1 }) } < SUCCESS {
        unsafe { (api.xell_destroy)(xell) };
        return Err("xellSetSleepMode failed".to_owned());
    }
    let mut fg = null_mut();
    // SAFETY: live D3D12 device.
    if unsafe { (api.create)(device.as_raw(), &mut fg) } < SUCCESS || fg.is_null() {
        unsafe { (api.xell_destroy)(xell) };
        return Err("xefgSwapChainD3D12CreateContext failed".to_owned());
    }
    let params = InitParams {
        application_swap_chain: null_mut(),
        init_flags: INIT_INVERTED_DEPTH,
        max_interpolated_frames: u32::MAX,
        creation_node_mask: 0,
        visible_node_mask: 0,
        temp_buffer_heap: null_mut(),
        buffer_heap_offset: 0,
        temp_texture_heap: null_mut(),
        texture_heap_offset: 0,
        pipeline_library: null_mut(),
        ui_mode: UI_MODE_BACKBUFFER_HUDLESS,
    };
    let mut chain = null_mut();
    // SAFETY: valid device/queue/factory/window handles and descriptors.
    let code = unsafe {
        let _ = (api.set_logging)(fg, LOG_WARNING, log_callback, null_mut());
        let mut rc = (api.set_latency)(fg, xell);
        if rc >= SUCCESS {
            rc = (api.init_from_desc)(fg, hwnd, desc, null(), queue.as_raw(), factory.as_raw(), &params);
        }
        if rc >= SUCCESS {
            rc = (api.swap_chain_ptr)(fg, &IDXGISwapChain4::IID, &mut chain);
        }
        rc
    };
    if code < SUCCESS || chain.is_null() {
        unsafe {
            (api.destroy)(fg);
            (api.xell_destroy)(xell);
        }
        return Err(format!("XeSS FG swap chain init failed ({code})"));
    }
    let mut props = Properties::default();
    // SAFETY: initialized XeSS FG context.
    if unsafe { (api.properties)(fg, &mut props) } < SUCCESS {
        unsafe {
            (api.destroy)(fg);
            (api.xell_destroy)(xell);
        }
        return Err("xefgSwapChainGetProperties failed".to_owned());
    }
    let max_interp = props.max_supported_interpolations.max(1);
    let wanted = WANTED_BETWEEN.load(Relaxed);
    let initial = clamp_between(wanted.max(1), max_interp);
    let enabled = wanted > 0;
    // SAFETY: initialized context.
    unsafe {
        let _ = (api.set_interpolated)(fg, initial);
        let _ = (api.set_enabled)(fg, u32::from(enabled));
    }
    let swap = unsafe { IDXGISwapChain4::from_raw(chain) }
        .cast::<IDXGISwapChain3>()
        .map_err(|e| format!("XeSS swap chain cast failed: {e}"))?;
    let mut guard = RUNNING.lock().unwrap_or_else(|e| e.into_inner());
    *guard = Some(Running {
        fg,
        xell,
        api,
        max_interpolated: max_interp,
        current_interpolated: initial,
        enabled,
        present_id: 1,
        last_depth: None,
        last_motion: None,
    });
    ACTIVE.store(true, Release);
    tracing::info!(max_multiplier = max_interp + 1, enabled, "XeSS FG: proxy swap chain active");
    Ok(swap)
}

pub(crate) fn resizing() {
    let mut guard = RUNNING.lock().unwrap_or_else(|e| e.into_inner());
    if let Some(r) = guard.as_mut() {
        r.last_depth = None;
        r.last_motion = None;
    }
}

pub(crate) fn describe(list: &ID3D12GraphicsCommandList7, depth: &ID3D12Resource, motion: &ID3D12Resource, scene: &Scene) {
    let mut guard = RUNNING.lock().unwrap_or_else(|e| e.into_inner());
    let Some(r) = guard.as_mut() else { return };
    if !r.enabled {
        return;
    }
    let id = r.present_id;
    let common = D3D12_RESOURCE_STATE_COMMON.0;
    let depth_data = ResourceData {
        kind: RES_DEPTH,
        validity: RV_ONLY_NOW,
        base: [0, 0],
        size: scene.drawn,
        resource: depth.as_raw(),
        incoming_state: common,
    };
    let mv_data = ResourceData {
        kind: RES_MOTION_VECTOR,
        validity: RV_ONLY_NOW,
        base: [0, 0],
        size: scene.drawn,
        resource: motion.as_raw(),
        incoming_state: common,
    };
    let Some((to_clip, _, _)) = super::projection(scene.planes, scene.angle, scene.drawn, scene.depth_inverted) else {
        return;
    };
    let mut proj = [0.0f32; 16];
    for (i, row) in to_clip.iter().enumerate() {
        proj[i * 4..i * 4 + 4].copy_from_slice(row);
    }
    let view = [
        1.0, 0.0, 0.0, 0.0,
        0.0, 1.0, 0.0, 0.0,
        0.0, 0.0, 1.0, 0.0,
        0.0, 0.0, 0.0, 1.0,
    ];
    let constants = FrameConstants {
        view,
        projection: proj,
        jitter: scene.jitter,
        motion_scale: scene.motion_scale,
        reset_history: u32::from(scene.reset),
        frame_render_time: 0.016667,
    };
    r.last_depth = Some(depth.clone());
    r.last_motion = Some(motion.clone());
    // SAFETY: live XeSS FG context and open command list.
    unsafe {
        let _ = (r.api.tag_resource)(r.fg, list.as_raw(), id, &depth_data);
        let _ = (r.api.tag_resource)(r.fg, list.as_raw(), id, &mv_data);
        let _ = (r.api.tag_constants)(r.fg, id, &constants);
        let _ = (r.api.set_present_id)(r.fg, id);
    }
    let _ = INIT_JITTERED_MV;
}

fn next_present_id(current: u32) -> u32 {
    current.wrapping_add(1).max(1)
}

fn xell_snapshot() -> Option<(&'static Api, Handle, u32)> {
    let guard = RUNNING.lock().unwrap_or_else(|e| e.into_inner());
    guard.as_ref().map(|r| (r.api, r.xell, r.present_id))
}

/// Tags the HUD-less scene texture before UI planes are composited onto the back buffer.
pub(crate) fn tag_hudless(list: &ID3D12GraphicsCommandList7, hudless: &ID3D12Resource, size: [u32; 2]) {
    let guard = RUNNING.lock().unwrap_or_else(|e| e.into_inner());
    let Some(r) = guard.as_ref() else { return };
    if !r.enabled {
        return;
    }
    let id = r.present_id;
    let data = ResourceData {
        kind: RES_HUDLESS_COLOR,
        validity: RV_ONLY_NOW,
        base: [0, 0],
        size,
        resource: hudless.as_raw(),
        incoming_state: D3D12_RESOURCE_STATE_COMMON.0,
    };
    // SAFETY: live context and open command list.
    unsafe {
        let _ = (r.api.tag_resource)(r.fg, list.as_raw(), id, &data);
    }
}

pub(crate) fn before_present() {
    let Some((api, xell, id)) = xell_snapshot() else { return };
    // SAFETY: live XeLL context; RUNNING lock is released before FFI calls.
    unsafe {
        let _ = (api.xell_marker)(xell, id, XELL_RENDERSUBMIT_END);
        let _ = (api.xell_marker)(xell, id, XELL_PRESENT_START);
    }
}

pub(crate) fn after_present() {
    let Some((api, xell, id)) = xell_snapshot() else { return };
    // SAFETY: live XeLL context; RUNNING lock is released before FFI call.
    unsafe {
        let _ = (api.xell_marker)(xell, id, XELL_PRESENT_END);
    }
    let mut guard = RUNNING.lock().unwrap_or_else(|e| e.into_inner());
    if let Some(r) = guard.as_mut() {
        r.present_id = next_present_id(r.present_id);
    }
}

pub(crate) fn sleep() {
    let Some((api, xell, id)) = xell_snapshot() else { return };
    // SAFETY: live XeLL context; RUNNING lock is released before blocking sleep.
    unsafe {
        let _ = (api.xell_sleep)(xell, id);
    }
}

pub(crate) fn mark(place: u32) {
    let Some((api, xell, id)) = xell_snapshot() else { return };
    let marker = match place {
        0 => XELL_SIMULATION_START,
        1 => XELL_SIMULATION_END,
        2 => XELL_RENDERSUBMIT_START,
        3 => XELL_RENDERSUBMIT_END,
        4 => XELL_PRESENT_START,
        _ => XELL_PRESENT_END,
    };
    // SAFETY: live XeLL context; RUNNING lock is released before FFI call.
    unsafe {
        let _ = (api.xell_marker)(xell, id, marker);
    }
}

#[allow(dead_code)]
pub(crate) fn drain_before_destroy(device: &ID3D12Device, queue: &ID3D12CommandQueue) -> bool {
    let Ok(fence) = (unsafe { device.CreateFence::<ID3D12Fence>(0, D3D12_FENCE_FLAG_NONE) }) else { return false };
    let Ok(event) = (unsafe { CreateEventW(None, false, false, None) }) else { return false };
    let ok = unsafe {
        queue.Signal(&fence, 1).is_ok()
            && fence.SetEventOnCompletion(1, event).is_ok()
            && WaitForSingleObject(event, 5000) == WAIT_OBJECT_0
    };
    unsafe { let _ = CloseHandle(event); }
    ok
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resolves_xess_dir_with_both_required_dlls() {
        let root = std::env::temp_dir().join(format!("ditto-xess-test-{}", std::process::id()));
        let program = root.join("bin");
        let xess = program.join("xess");
        std::fs::create_dir_all(&xess).unwrap();
        assert!(resolve_xess_dir(None, &program).is_err());

        std::fs::write(xess.join("libxess_fg.dll"), b"x").unwrap();
        assert!(resolve_xess_dir(None, &program).is_err());

        std::fs::write(xess.join("libxell.dll"), b"x").unwrap();
        assert_eq!(resolve_xess_dir(None, &program).unwrap(), xess);
        std::fs::remove_dir_all(&root).unwrap();
    }

    #[test]
    fn clamps_multiplier_to_supported_range() {
        assert_eq!(clamp_between(0, 1), 0);
        assert_eq!(clamp_between(1, 1), 1);
        assert_eq!(clamp_between(3, 1), 1);
        assert_eq!(clamp_between(3, 3), 3);
    }

    static TEST_LOCK: Mutex<()> = Mutex::new(());
    static MARKER_LOG: Mutex<Vec<(u32, u32, bool)>> = Mutex::new(Vec::new());
    static SLEEP_LOG: Mutex<Vec<(u32, bool)>> = Mutex::new(Vec::new());
    static SLEEP_HOOK: Mutex<Option<Box<dyn Fn() + Send>>> = Mutex::new(None);

    unsafe extern "C" fn stub_create(_: *mut c_void, _: *mut Handle) -> i32 { SUCCESS }
    unsafe extern "C" fn stub_set_logging(_: Handle, _: u32, _: LogFn, _: *mut c_void) -> i32 { SUCCESS }
    unsafe extern "C" fn stub_set_latency(_: Handle, _: Handle) -> i32 { SUCCESS }
    unsafe extern "C" fn stub_init_from_desc(
        _: Handle,
        _: HWND,
        _: *const DXGI_SWAP_CHAIN_DESC1,
        _: *const c_void,
        _: *mut c_void,
        _: *mut c_void,
        _: *const InitParams,
    ) -> i32 {
        SUCCESS
    }
    unsafe extern "C" fn stub_swap_chain_ptr(_: Handle, _: *const GUID, _: *mut *mut c_void) -> i32 { SUCCESS }
    unsafe extern "C" fn stub_properties(_: Handle, _: *mut Properties) -> i32 { SUCCESS }
    unsafe extern "C" fn stub_u32(_: Handle, _: u32) -> i32 { SUCCESS }
    unsafe extern "C" fn stub_tag_resource(_: Handle, _: *mut c_void, _: u32, _: *const ResourceData) -> i32 { SUCCESS }
    unsafe extern "C" fn stub_tag_constants(_: Handle, _: u32, _: *const FrameConstants) -> i32 { SUCCESS }
    unsafe extern "C" fn stub_sleep_mode(_: Handle, _: *const SleepParams) -> i32 { SUCCESS }
    unsafe extern "C" fn stub_destroy(_: Handle) -> i32 { SUCCESS }

    unsafe extern "C" fn mock_xell_sleep(_: Handle, id: u32) -> i32 {
        let unlocked = RUNNING.try_lock().is_ok();
        SLEEP_LOG.lock().unwrap_or_else(|e| e.into_inner()).push((id, unlocked));
        let hook = SLEEP_HOOK.lock().unwrap_or_else(|e| e.into_inner()).take();
        if let Some(hook) = hook {
            hook();
        }
        SUCCESS
    }

    unsafe extern "C" fn mock_xell_marker(_: Handle, id: u32, marker: u32) -> i32 {
        let unlocked = RUNNING.try_lock().is_ok();
        MARKER_LOG.lock().unwrap_or_else(|e| e.into_inner()).push((id, marker, unlocked));
        SUCCESS
    }

    static MOCK_API: Api = Api {
        create: stub_create,
        set_logging: stub_set_logging,
        set_latency: stub_set_latency,
        init_from_desc: stub_init_from_desc,
        swap_chain_ptr: stub_swap_chain_ptr,
        properties: stub_properties,
        set_interpolated: stub_u32,
        set_enabled: stub_u32,
        tag_resource: stub_tag_resource,
        tag_constants: stub_tag_constants,
        set_present_id: stub_u32,
        xell_create: stub_create,
        xell_sleep_mode: stub_sleep_mode,
        xell_sleep: mock_xell_sleep,
        xell_marker: mock_xell_marker,
        destroy: stub_destroy,
        xell_destroy: stub_destroy,
    };

    struct RunningGuard;

    impl RunningGuard {
        fn install(present_id: u32) -> Self {
            MARKER_LOG.lock().unwrap_or_else(|e| e.into_inner()).clear();
            SLEEP_LOG.lock().unwrap_or_else(|e| e.into_inner()).clear();
            *SLEEP_HOOK.lock().unwrap_or_else(|e| e.into_inner()) = None;
            let mut guard = RUNNING.lock().unwrap_or_else(|e| e.into_inner());
            *guard = Some(Running {
                fg: 0x10 as Handle,
                xell: 0x20 as Handle,
                api: &MOCK_API,
                max_interpolated: 3,
                current_interpolated: 1,
                enabled: true,
                present_id,
                last_depth: None,
                last_motion: None,
            });
            Self
        }
    }

    impl Drop for RunningGuard {
        fn drop(&mut self) {
            *RUNNING.lock().unwrap_or_else(|e| e.into_inner()) = None;
            *SLEEP_HOOK.lock().unwrap_or_else(|e| e.into_inner()) = None;
        }
    }

    #[test]
    fn hooks_safely_noop_before_swap_chain_init() {
        let _lock = TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        *RUNNING.lock().unwrap_or_else(|e| e.into_inner()) = None;
        MARKER_LOG.lock().unwrap_or_else(|e| e.into_inner()).clear();
        SLEEP_LOG.lock().unwrap_or_else(|e| e.into_inner()).clear();

        sleep();
        mark(0);
        before_present();
        after_present();

        assert!(SLEEP_LOG.lock().unwrap_or_else(|e| e.into_inner()).is_empty());
        assert!(MARKER_LOG.lock().unwrap_or_else(|e| e.into_inner()).is_empty());
    }

    #[test]
    fn sleep_releases_running_lock_and_omits_duplicate_simulation_start() {
        let _lock = TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let _running = RunningGuard::install(7);

        let (entered_tx, entered_rx) = std::sync::mpsc::channel();
        let (release_tx, release_rx) = std::sync::mpsc::channel();
        *SLEEP_HOOK.lock().unwrap_or_else(|e| e.into_inner()) = Some(Box::new(move || {
            entered_tx.send(()).unwrap();
            release_rx.recv().unwrap();
        }));

        let worker = std::thread::spawn(sleep);
        entered_rx.recv().unwrap();

        // Another thread can lock RUNNING without blocking while xell_sleep waits.
        assert!(RUNNING.try_lock().is_ok());
        resizing();

        release_tx.send(()).unwrap();
        worker.join().unwrap();

        assert_eq!(*SLEEP_LOG.lock().unwrap_or_else(|e| e.into_inner()), vec![(7, true)]);
        assert!(
            MARKER_LOG.lock().unwrap_or_else(|e| e.into_inner()).is_empty(),
            "sleep must not emit duplicate XELL_SIMULATION_START"
        );
    }

    #[test]
    fn present_hooks_emit_markers_and_advance_present_id_with_nonzero_wrap() {
        let _lock = TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        let _running = RunningGuard::install(1);

        mark(0);
        before_present();
        assert_eq!(RUNNING.lock().unwrap_or_else(|e| e.into_inner()).as_ref().unwrap().present_id, 1);

        after_present();
        assert_eq!(RUNNING.lock().unwrap_or_else(|e| e.into_inner()).as_ref().unwrap().present_id, 2);

        assert_eq!(
            *MARKER_LOG.lock().unwrap_or_else(|e| e.into_inner()),
            vec![
                (1, XELL_SIMULATION_START, true),
                (1, XELL_RENDERSUBMIT_END, true),
                (1, XELL_PRESENT_START, true),
                (1, XELL_PRESENT_END, true),
            ]
        );

        RUNNING.lock().unwrap_or_else(|e| e.into_inner()).as_mut().unwrap().present_id = u32::MAX;
        MARKER_LOG.lock().unwrap_or_else(|e| e.into_inner()).clear();

        before_present();
        after_present();
        assert_eq!(RUNNING.lock().unwrap_or_else(|e| e.into_inner()).as_ref().unwrap().present_id, 1);
        assert_eq!(
            *MARKER_LOG.lock().unwrap_or_else(|e| e.into_inner()),
            vec![
                (u32::MAX, XELL_RENDERSUBMIT_END, true),
                (u32::MAX, XELL_PRESENT_START, true),
                (u32::MAX, XELL_PRESENT_END, true),
            ]
        );
    }
}
