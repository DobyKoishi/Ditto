//! G-buffer target capture for DLSS Ray Reconstruction guides.
//!
//! Matches the title's 6-target G-buffer signature (from LMB `crates/larp-gpu/src/gbuffer.rs`):
//! - Slot 0: diffuse albedo (`DXGI_FORMAT_R8G8B8A8_UNORM` = 28 or `_SRGB` = 29)
//! - Slot 1: `R` smoothness (`1 - roughness`), `GBA` 24-bit octahedral world normal (28)
//! - Slot 2: encoded specular F0 (`28`)
//! - Slot 3: (`28`)
//! - Slot 4: motion vectors (`DXGI_FORMAT_R16G16_FLOAT` = 34)
//! - Slot 5: (`28`)
//! - Depth: non-null depth target matching G-buffer dimensions.

use std::sync::atomic::{AtomicBool, Ordering::Relaxed};
use std::sync::{Arc, Mutex, PoisonError};

use crate::render::textures::Tex;

/// How many frames a captured G-buffer stays valid before falling back to SR (e.g. menus/loading).
const FRESH_FRAMES: u64 = 8;

static WATCH: AtomicBool = AtomicBool::new(false);
static SEEN: AtomicBool = AtomicBool::new(false);
static CAPTURED: Mutex<Option<Captured>> = Mutex::new(None);

/// Captured G-buffer textures paired with the frame number they were bound on.
#[derive(Clone)]
pub(crate) struct Captured {
    pub(crate) albedo: Arc<Tex>,
    pub(crate) normals: Arc<Tex>,
    pub(crate) specular: Arc<Tex>,
    pub(crate) depth: Arc<Tex>,
    pub(crate) albedo_srgb: bool,
    pub(crate) size: [u32; 2],
    pub(crate) frame: u64,
}

/// Enables or disables G-buffer watching in `Recorder::bind_targets`.
pub(crate) fn watch(on: bool) {
    WATCH.store(on, Relaxed);
    if !on {
        clear();
    }
}

/// Returns whether the recorder should inspect bound render targets for the G-buffer signature.
#[inline]
pub(crate) fn watching() -> bool {
    WATCH.load(Relaxed)
}

/// Clears any retained G-buffer capture (releases `Arc<Tex>` references).
pub(crate) fn clear() {
    *CAPTURED.lock().unwrap_or_else(PoisonError::into_inner) = None;
}

/// Returns whether the 6 colour target formats match the title's G-buffer pass.
pub(crate) fn matches_formats(formats: [u32; 6]) -> bool {
    matches!(formats[0], 28 | 29) && formats[1..6] == [28, 28, 28, 34, 28]
}

/// Checks a newly bound target set and retains it if it matches the G-buffer signature.
/// Returns `Some(captured)` so callers can cache it on `Recorder` for same-view hits.
pub(crate) fn check_and_note(colours: &[Arc<Tex>], depth: Option<&Arc<Tex>>, frame: u64) -> Option<Captured> {
    if !watching() || colours.len() != 6 {
        return None;
    }
    let depth = depth?;
    let formats = [
        colours[0].title.format,
        colours[1].title.format,
        colours[2].title.format,
        colours[3].title.format,
        colours[4].title.format,
        colours[5].title.format,
    ];
    if !matches_formats(formats) {
        return None;
    }
    let w = colours[0].title.width as u32;
    let h = colours[0].title.height;
    if w == 0 || h == 0 {
        return None;
    }
    if colours.iter().skip(1).any(|t| t.title.width as u32 != w || t.title.height != h) {
        return None;
    }
    let captured = Captured {
        albedo: colours[0].clone(),
        normals: colours[1].clone(),
        specular: colours[2].clone(),
        depth: depth.clone(),
        albedo_srgb: formats[0] == 29,
        size: [w, h],
        frame,
    };
    note_captured(captured.clone());
    Some(captured)
}

/// Updates the retained G-buffer capture (used directly on `targets_of` cache hits with refreshed `frame`).
pub(crate) fn note_captured(mut captured: Captured) {
    if !watching() {
        return;
    }
    let mut guard = CAPTURED.lock().unwrap_or_else(PoisonError::into_inner);
    if let Some(prev) = guard.as_ref()
        && captured.frame < prev.frame
    {
        return;
    }
    if !SEEN.swap(true, Relaxed) {
        tracing::info!(
            "DLSS Ray Reconstruction: G-buffer captured ({}x{}, albedo format {})",
            captured.size[0],
            captured.size[1],
            if captured.albedo_srgb { "R8G8B8A8_UNORM_SRGB" } else { "R8G8B8A8_UNORM" },
        );
    }
    captured.frame = captured.frame.max(guard.as_ref().map_or(0, |p| p.frame));
    *guard = Some(captured);
}

/// Takes a fresh captured G-buffer covering `render` within [`FRESH_FRAMES`] of `current_frame`.
pub(crate) fn take(render: [u32; 2], current_frame: u64) -> Option<Captured> {
    let guard = CAPTURED.lock().unwrap_or_else(PoisonError::into_inner);
    let cap = guard.as_ref()?;
    if cap.size[0] < render[0] || cap.size[1] < render[1] {
        return None;
    }
    if current_frame.abs_diff(cap.frame) > FRESH_FRAMES {
        return None;
    }
    Some(cap.clone())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn recognizes_gbuffer_formats() {
        assert!(matches_formats([28, 28, 28, 28, 34, 28]));
        assert!(matches_formats([29, 28, 28, 28, 34, 28]));
        assert!(!matches_formats([28, 28, 28, 28, 28, 28]));
        assert!(!matches_formats([10, 28, 28, 28, 34, 28]));
        assert!(!matches_formats([28, 28, 34, 28, 34, 28]));
    }
}
