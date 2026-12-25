//! Profile-guided optimization (PGO) counter flusher, compiled only when `HUSTLER_PROFILE_TRAIN=1`
//! alongside `-Cprofile-generate`. Ported from Darner Native (`7ff65e5` + `bd63f48`, GPL-3.0-or-later).
use std::ffi::{CString, c_char};
use std::sync::{Mutex, PoisonError};
use std::time::Duration;

unsafe extern "C" {
    fn __llvm_profile_set_filename(name: *const c_char);
    fn __llvm_profile_write_file() -> i32;
}

const EVERY: Duration = Duration::from_secs(30);
static WRITING: Mutex<bool> = Mutex::new(false);

pub(super) fn begin() {
    let dir = std::env::var_os("HUSTLER_PROFILE_DIR")
        .filter(|d| !d.is_empty())
        .map(std::path::PathBuf::from)
        .unwrap_or_else(|| std::path::PathBuf::from(r"D:\Cache\pgo"));
    let file = dir.join(format!("play-{}.profraw", std::process::id()));
    let made = std::fs::create_dir_all(&dir);
    let Some(name) = file.to_str().and_then(|n| CString::new(n).ok()).filter(|_| made.is_ok()) else {
        tracing::error!("training: cannot prepare {}", file.display());
        return;
    };
    // SAFETY: LLVM profiling runtime linked under `-Cprofile-generate`; leaked name stays valid.
    unsafe { __llvm_profile_set_filename(name.into_raw()) };
    *WRITING.lock().unwrap_or_else(PoisonError::into_inner) = true;
    tracing::info!("training: profile counters -> {}", file.display());
    let _ = std::thread::Builder::new().name("pc-training".into()).spawn(|| loop {
        std::thread::sleep(EVERY);
        write();
    });
}

pub(super) fn write() {
    let on = WRITING.lock().unwrap_or_else(PoisonError::into_inner);
    if *on {
        // SAFETY: serialized by `WRITING`.
        match unsafe { __llvm_profile_write_file() } {
            0 => tracing::info!("training: cumulative counters written"),
            err => tracing::error!("training: write failed ({err})"),
        }
    }
}
