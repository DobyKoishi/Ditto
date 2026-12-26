//! VODKA-compatible Photo Mode PNG export for Xbox GDK `XAppCaptureTakeScreenshot`.
//!
//! Retail 1.0.2.1 (`b99f876b`) thunk at `+0x55D_E988` queries provider
//! `a4f1aee2-4bf1-4485-b008-a7c26d52ac27` / IID `22e672d7-b4e3-406c-bd50-8f0d25236f9e`
//! and calls vtable slot 5 (`+0x28`). When Photo Studio triggers capture, we schedule
//! a clean full-resolution PNG capture in `<data>/screenshots/photo-<ms>-<pid>-<seq>.png`.

use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};
use std::time::{SystemTime, UNIX_EPOCH};

use windows::Win32::Foundation::{E_FAIL, E_INVALIDARG, S_OK};
use windows::core::HRESULT;

/// `XAppCaptureTakeScreenshotResult` layout (250-byte UTF-8 local ID + 2-byte format bitmask = 252 bytes).
#[repr(C)]
pub(super) struct TakeScreenshotResult {
    pub(super) local_id: [u8; 250],
    pub(super) available_formats: u16,
}

const _: () = assert!(size_of::<TakeScreenshotResult>() == 252);
const _: () = assert!(std::mem::offset_of!(TakeScreenshotResult, available_formats) == 250);

/// `XAppCaptureTakeScreenshotFormatFlag::SDR` (`1`).
const FORMAT_SDR: u16 = 1;

static SHOT_SEQ: AtomicU64 = AtomicU64::new(0);

/// Resolves the active screenshots output directory, matching VODKA (`<data>/screenshots`).
pub(super) fn screenshots_dir() -> PathBuf {
    if let Some(dir) = std::env::var_os("LARP_SCREENSHOTS").filter(|v| !v.is_empty()) {
        return PathBuf::from(dir);
    }
    if let Some(data) = std::env::var_os("LARP_DATA_DIR").filter(|v| !v.is_empty()) {
        return PathBuf::from(data).join("screenshots");
    }
    let saves = &super::game().saves;
    // `<data>/<title_id>/saves` -> `<data>/screenshots`
    saves
        .parent()
        .and_then(Path::parent)
        .map(|p| p.join("screenshots"))
        .unwrap_or_else(|| saves.join("screenshots"))
}

fn next_photo_name(unix_ms: u128, pid: u32, seq: u64) -> String {
    format!("photo-{unix_ms}-{pid}-{seq}")
}

/// Replaces the title's `XAppCaptureTakeScreenshot` thunk at `+0x55D_E988`.
pub(super) extern "system" fn take_screenshot(_user: usize, result: *mut TakeScreenshotResult) -> HRESULT {
    if result.is_null() {
        return E_INVALIDARG;
    }
    let dir = screenshots_dir();
    if let Err(err) = std::fs::create_dir_all(&dir) {
        tracing::warn!(error = %err, path = %dir.display(), "screenshot: PNG not saved, could not create screenshots folder");
        return E_FAIL;
    }
    let unix_ms = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |d| d.as_millis());
    let pid = std::process::id();
    let seq = SHOT_SEQ.fetch_add(1, Relaxed);
    let id = next_photo_name(unix_ms, pid, seq);
    if id.len() >= 250 {
        tracing::warn!("screenshot ID too long");
        return E_FAIL;
    }
    let path = dir.join(format!("{id}.png"));
    crate::render::pictures::want_now(&path);
    if crate::render::frames::so_far() > 0 {
        let deadline = std::time::Instant::now() + std::time::Duration::from_millis(3000);
        let outcome = loop {
            if let Some(done) = crate::render::pictures::there(&path) {
                break Some(done);
            }
            if std::time::Instant::now() >= deadline {
                crate::render::pictures::cancel(&path);
                break None;
            }
            std::thread::sleep(std::time::Duration::from_millis(10));
        };
        match outcome {
            Some(Ok(())) => {
                tracing::info!(path = %path.display(), "screenshot: saved PNG in the data directory's screenshots folder");
            }
            Some(Err(err)) => {
                tracing::warn!(error = %err, path = %path.display(), "screenshot: PNG not saved");
                return E_FAIL;
            }
            None => {
                tracing::warn!(path = %path.display(), "screenshot: timed out waiting for rendered frame PNG");
                return E_FAIL;
            }
        }
    } else {
        tracing::info!(path = %path.display(), "screenshot: queued PNG in the data directory's screenshots folder");
    }

    let mut out = TakeScreenshotResult {
        local_id: [0; 250],
        available_formats: FORMAT_SDR,
    };
    out.local_id[..id.len()].copy_from_slice(id.as_bytes());
    // SAFETY: checked non-null; matches Xbox GDK `XAppCaptureTakeScreenshotResult` (252 bytes).
    unsafe { result.write(out) };
    S_OK
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn result_layout_and_null_guard() {
        assert_eq!(size_of::<TakeScreenshotResult>(), 252);
        assert_eq!(std::mem::offset_of!(TakeScreenshotResult, available_formats), 250);
        assert_eq!(take_screenshot(0, std::ptr::null_mut()), E_INVALIDARG);
    }

    #[test]
    fn photo_filename_matches_vodka_format() {
        assert_eq!(next_photo_name(1798105284108, 6736, 0), "photo-1798105284108-6736-0");
        assert_eq!(next_photo_name(42, 7, 3), "photo-42-7-3");
    }

    #[test]
    fn take_screenshot_populates_id_and_sdr_flag() {
        let mut out = TakeScreenshotResult { local_id: [0xAA; 250], available_formats: 0 };
        let hr = take_screenshot(0, &mut out);
        assert_eq!(hr, S_OK);
        assert_eq!(out.available_formats, FORMAT_SDR);
        let len = out.local_id.iter().position(|&b| b == 0).unwrap();
        let id = std::str::from_utf8(&out.local_id[..len]).unwrap();
        assert!(id.starts_with("photo-"));
        crate::render::pictures::cancel(&screenshots_dir().join(format!("{id}.png")));
    }
}
