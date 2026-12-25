//! Experimental GPU upload heap opt-in on Windows older than 11 24H2, and
//! test override to exercise the non-ReBAR `L0` `WRITE_COMBINE` fallback path.
//!
//! Reference: Darner `native/crates/darner-pc/src/render/cvv.rs` (GPL-3.0-or-later).
use std::sync::OnceLock;

use windows::Win32::Graphics::Direct3D12::D3D12EnableExperimentalFeatures;
use windows::core::GUID;

/// First Windows build that exposes `GPU_UPLOAD` heaps without opting in (11 24H2).
const WITHOUT_ASKING: u32 = 26100;
/// `D3D12GPUUploadHeapsOnUnsupportedOS` (Agility SDK 1.615+).
const ON_OLDER_WINDOWS: GUID = GUID::from_u128(0x45dc51f3_767f_4588_b206_0baa2b16fbae);

fn parse_disabled(raw: &str) -> bool {
    matches!(raw.trim().to_ascii_lowercase().as_str(), "0" | "off" | "false" | "no")
}

fn parse_enabled(raw: &str) -> bool {
    matches!(raw.trim().to_ascii_lowercase().as_str(), "1" | "on" | "true" | "yes")
}

/// Returns `true` when `LARP_NO_REBAR=1` or `LARP_PC_RENDER_GPU_UPLOAD=0` forces
/// the non-ReBAR fallback heap path (useful for verifying fallback behavior on ReBAR hardware).
pub(crate) fn force_no_rebar() -> bool {
    static FORCED: OnceLock<bool> = OnceLock::new();
    *FORCED.get_or_init(|| {
        std::env::var("LARP_NO_REBAR").is_ok_and(|v| parse_enabled(&v))
            || std::env::var("LARP_PC_RENDER_GPU_UPLOAD").is_ok_and(|v| parse_disabled(&v))
    })
}

fn has_to_be_asked(build: Option<u32>, wine: bool) -> bool {
    !wine && build.is_some_and(|b| b < WITHOUT_ASKING)
}

fn windows_build() -> Option<u32> {
    use windows_sys::Win32::System::Registry::{HKEY_LOCAL_MACHINE, RRF_RT_REG_SZ, RegGetValueW};
    let key: Vec<u16> = "SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\0".encode_utf16().collect();
    let val: Vec<u16> = "CurrentBuildNumber\0".encode_utf16().collect();
    let mut buf = [0u16; 32];
    let mut bytes = size_of_val(&buf) as u32;
    // SAFETY: NUL-terminated static strings and stack buffer.
    let rc = unsafe { RegGetValueW(HKEY_LOCAL_MACHINE, key.as_ptr(), val.as_ptr(), RRF_RT_REG_SZ, std::ptr::null_mut(), buf.as_mut_ptr().cast(), &mut bytes) };
    if rc != 0 {
        return None;
    }
    let s = String::from_utf16_lossy(buf.split(|&c| c == 0).next().unwrap_or(&[]));
    s.trim().parse::<u32>().ok()
}

fn on_wine() -> bool {
    let name: Vec<u16> = "ntdll.dll\0".encode_utf16().collect();
    // SAFETY: static module name and ASCII export query.
    unsafe {
        let ntdll = windows_sys::Win32::System::LibraryLoader::GetModuleHandleW(name.as_ptr());
        !ntdll.is_null() && windows_sys::Win32::System::LibraryLoader::GetProcAddress(ntdll, c"wine_get_version".as_ptr().cast()).is_some()
    }
}

/// Requests `D3D12GPUUploadHeapsOnUnsupportedOS` once before device creation on
/// Windows builds older than 11 24H2. No-op on 24H2+, Wine, or if refused.
pub(super) fn ask_windows() {
    static ONCE: std::sync::Once = std::sync::Once::new();
    ONCE.call_once(|| {
        let build = windows_build();
        if !has_to_be_asked(build, on_wine()) {
            return;
        }
        let build = build.unwrap_or(0);
        // SAFETY: one parameterless experimental feature, enabled before any device exists.
        match unsafe { D3D12EnableExperimentalFeatures(1, &ON_OLDER_WINDOWS, None, None) } {
            Ok(()) => tracing::info!("PC renderer: Windows (build {build}) asked for GPU upload heaps"),
            Err(e) => tracing::info!(
                "PC renderer: Windows (build {build}) did not grant GPU upload heaps ({:#010x}); will use L0 fallback if needed",
                e.code().0
            ),
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn windows_opt_in_only_runs_before_24h2() {
        assert!(has_to_be_asked(Some(22631), false));
        assert!(!has_to_be_asked(Some(26100), false));
        assert!(!has_to_be_asked(Some(26200), false));
        assert!(!has_to_be_asked(Some(22631), true));
        assert!(!has_to_be_asked(None, false));
    }

    #[test]
    fn env_parsers_handle_common_forms() {
        assert!(parse_enabled("1") && parse_enabled(" true ") && parse_enabled("ON"));
        assert!(!parse_enabled("0") && !parse_enabled("off"));
        assert!(parse_disabled("0") && parse_disabled("OFF") && parse_disabled("false"));
        assert!(!parse_disabled("1") && !parse_disabled("on"));
    }
}
