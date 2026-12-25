//! Non-16:9 output sizes (ultrawide and 16:10) for retail build 1.0.2.1 (`b99f876b`).
//!
//! The title chooses its back-buffer and window dimensions from an internal fixed mode
//! list. When a non-16:9 size is requested, replacing the primary entry makes the engine
//! build its targets, camera aspect ratio, and presentation plane at that exact size.
//! Reference: Darner `native/crates/darner-pc/src/engine/shapes.rs` (GPL-3.0-or-later).
use larp_game::settings::title_lists;

/// Mode list entry: width (u32), height (u32), and 8 trailing bytes preserved verbatim.
const ENTRY: usize = 0x0615_C100;
/// BLAKE3 digest of the original 16-byte entry in retail 1.0.2.1.
const IS: &str = "abfb5438d8153b6a0b8d08f33f4f0066e5383925b55aacc5f669131f3f51d4cf";

/// Writes `width x height` into the title's primary mode entry unless it is already listed.
///
/// # Safety
/// The program of retail build 1.0.2.1 is mapped at `base` and has not created its window yet.
pub unsafe fn fit(base: usize, width: u32, height: u32) -> Result<(), String> {
    if width == 0 || height == 0 || title_lists(width, height) {
        return Ok(());
    }
    // SAFETY: by contract, the mode table entry lies inside the mapped image.
    let old = unsafe { ((base + ENTRY) as *const [u8; 16]).read_unaligned() };
    if blake3::hash(&old).to_hex().as_str() != IS {
        return Err(format!("the engine: mode list bytes changed, cannot patch {width}x{height}"));
    }
    // SAFETY: verified against the expected 16-byte entry immediately above.
    unsafe { super::change(base, ENTRY, &old, &entry(old, width, height), "mode list") }?;
    tracing::info!("the engine: mode list patched for {width}x{height}");
    Ok(())
}

/// Returns the primary desktop dimensions in pixels when available.
pub fn desktop_resolution() -> Option<(u32, u32)> {
    #[cfg(windows)]
    {
        use windows_sys::Win32::UI::WindowsAndMessaging::{GetSystemMetrics, SM_CXSCREEN, SM_CYSCREEN};
        // SAFETY: stateless system metric queries.
        let (w, h) = unsafe { (GetSystemMetrics(SM_CXSCREEN), GetSystemMetrics(SM_CYSCREEN)) };
        (w >= 640 && h >= 360).then_some((w as u32, h as u32))
    }
    #[cfg(not(windows))]
    {
        None
    }
}

fn entry(mut is: [u8; 16], width: u32, height: u32) -> [u8; 16] {
    is[..4].copy_from_slice(&width.to_le_bytes());
    is[4..8].copy_from_slice(&height.to_le_bytes());
    is
}

#[cfg(test)]
mod tests {
    #[test]
    fn entry_replaces_dimensions_and_preserves_trailing_bytes() {
        let new = super::entry([7; 16], 3440, 1440);
        assert_eq!(new, [0x70, 0x0D, 0, 0, 0xA0, 0x05, 0, 0, 7, 7, 7, 7, 7, 7, 7, 7]);
    }
}
