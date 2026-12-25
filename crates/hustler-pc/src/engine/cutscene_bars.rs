//! Live toggle for the title's cutscene letterbox bars (`cutscene_bars`, `LARP_CUTSCENE_BARS`,
//! or `LARP_NO_LETTERBOX=1`).
//!
//! Reference: Darner `native/crates/darner-pc/src/engine/cutscene_bars.rs` (GPL-3.0-or-later).
//! Flips one opcode byte (`seta cl` 0x97 <-> `setl cl` 0x9c after `vucomiss xmm1, xmm9`)
//! so scripts, HUD, and camera continue reading the true bar inset while drawing skips them.
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering::*};

const SHOWN: usize = 0x191_488c;
const CODE: [u8; 17] = [
    0x0f, 0x97, 0xc0, 0xc4, 0xc1, 0x78, 0x2e, 0xc9, 0x0f, 0x97, 0xc1, 0x08, 0xd8, 0x20, 0xc8, 0x89, 0xf1,
];
const AT: usize = 9;
const BY_THE_ENGINE: u8 = 0x97;
const NEVER: u8 = 0x9c;
const _: () = assert!(CODE[AT] == BY_THE_ENGINE && CODE[AT - 1] == 0x0f);

static BYTE: AtomicUsize = AtomicUsize::new(0);
static HIDDEN: AtomicBool = AtomicBool::new(false);

/// Shows or hides cutscene letterbox bars from the next frame.
/// Returns `false` if the code site did not match on startup.
pub fn show(on: bool) -> bool {
    let at = BYTE.load(Acquire);
    if at == 0 {
        return false;
    }
    if HIDDEN.load(Relaxed) != on {
        return true;
    }
    let byte = if on { BY_THE_ENGINE } else { NEVER };
    // SAFETY: one byte inside the verified code site; WriteProcessMemory handles protection and icache flush.
    let done = unsafe {
        use windows_sys::Win32::System::{Diagnostics::Debug::WriteProcessMemory, Threading::GetCurrentProcess};
        WriteProcessMemory(GetCurrentProcess(), at as _, (&raw const byte).cast(), 1, std::ptr::null_mut()) != 0
    };
    if done {
        HIDDEN.store(!on, Relaxed);
        tracing::info!("the engine: cutscene bars {}", if on { "shown" } else { "hidden" });
    } else {
        tracing::warn!("the engine: cutscene bars could not be updated");
    }
    done
}

fn initial_shown(setting_on: bool, no_letterbox_env: Option<&str>) -> bool {
    if no_letterbox_env.is_some_and(|v| matches!(v.trim().to_ascii_lowercase().as_str(), "1" | "on" | "true" | "yes")) {
        return false;
    }
    setting_on
}

/// Verifies the cutscene-bar site in the image mapped at `base` and applies the initial setting.
pub(super) fn install(base: usize) {
    // SAFETY: by contract, the code site is inside the mapped retail 1.0.2.1 image.
    let code = unsafe { std::slice::from_raw_parts((base + SHOWN) as *const u8, CODE.len()) };
    if code != CODE {
        tracing::warn!("the engine: cutscene bars site mismatch; leaving unchanged");
        return;
    }
    BYTE.store(base + SHOWN + AT, Release);
    let setting_on = crate::settings::wanted(larp_game::settings::Target::CutsceneBars) != Some(0.0);
    let want_shown = initial_shown(setting_on, std::env::var("LARP_NO_LETTERBOX").ok().as_deref());
    if !want_shown {
        show(false);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn no_letterbox_env_overrides_default_setting() {
        assert!(initial_shown(true, None));
        assert!(!initial_shown(false, None));
        assert!(!initial_shown(true, Some("1")));
        assert!(!initial_shown(true, Some("true")));
        assert!(initial_shown(true, Some("0")));
    }
}
