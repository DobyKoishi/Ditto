//! Native RT & reflection tuning plus always-on Q3 safety guards for retail build 1.0.2.1 (`b99f876b`).
//!
//! Combines VODKA / Beer full-detail & raw reflection switches with LMB's `rtultra.rs` (GPL-3.0-or-later):
//! - **Always-on safety guards:** Q3 degenerate `[1, 1, 1, 1]` roughness/remap NaN guard,
//!   `SR_DESTROY` (`+0x358D170`) aliased tile-list double-free guard, `Q3 + 0xF0` probe atlas
//!   clamp (`16`, preventing neon interior mirror blowout), and `SR_UPSCALE` (`+0x6B4DF58`) sync.
//! - **`full_reflections` (`LARP_FULL_REFLECTIONS`):** switches the reflection grids at
//!   `+0x06B4_D780`, `+0x06B4_D880`, `+0x06B4_D980` from `HALF_GRID` to `FULL_GRID` and
//!   forces `SR_UPSCALE = 0` (`+0x015E_B674`) across all reflection quality levels.
//! - **`raw_reflections` (`LARP_RR_RAW`):** when DLSS Ray Reconstruction is enabled and ready,
//!   bypasses the title's spatial reflection blur (`+0x01EE_D726`), enables full-detail reflections,
//!   and applies responsive `spatial = 0` `RR_LIGHT` reflection tuning while RR actively denoises.
//!   Opt-in `LARP_TITLE_DENOISERS=0` or `LARP_RR_RAW_NO_HISTORY=1` (overridden by
//!   `LARP_RR_RAW_KEEP_HISTORY=1`) additionally applies `cut_each_frame` (`+0x0022_AF09`) and
//!   `no_screen_space` (`+0x0359_2879`).
//! - **`rt_reflections` (`LARP_RT_ULTRA`):** live presets (`off`, `crisp`, `max`, `raw`, `rr_light`).

use std::sync::atomic::{AtomicBool, AtomicU32, AtomicUsize, Ordering::*};
use std::sync::OnceLock;

use larp_game::settings::Target;

// Retail 1.0.2.1 (`b99f876b`) RVAs.
const Q3: usize = 0x06B4_DA60;
const Q3_SSR: usize = Q3;
const Q3_PROBE_ATLAS: usize = Q3 + 0xF0;
const Q3_ROUGH: [usize; 2] = [Q3 + 0x60, Q3 + 0x70];
const Q3_REMAP: [usize; 3] = [Q3 + 0x80, Q3 + 0x90, Q3 + 0xA0];
const LIVE_ROUGH: [usize; 3] = [0x06B4_DF70, 0x06B4_DF80, 0x06B4_DF90];
const LIVE_REMAP: [usize; 3] = [0x0876_E160, 0x0876_E170, 0x0876_E180];
const GI_TIER: usize = 0x06B4_DEF4;
const SR_UPSCALE: usize = 0x06B4_DF58;
const TILE_BUF_A: usize = 0x0876_E640;
const TILE_VIEW_A: usize = 0x0876_E660;
const TILE_BUF_B: usize = 0x0876_E680;
const TILE_VIEW_B: usize = 0x0876_E6A0;

const SR_FRAME_UPDATE: usize = 0x0022_AEE0;
const SR_FRAME_UPDATE_ENTRY: [u8; 6] = [0x56, 0x53, 0x48, 0x83, 0xEC, 0x28];
const SR_DESTROY: usize = 0x0358_D170;
const SR_DESTROY_ENTRY: [u8; 16] = [
    0x41, 0x57, 0x41, 0x56, 0x41, 0x55, 0x41, 0x54, 0x56, 0x57, 0x55, 0x53, 0x48, 0x83, 0xEC, 0x28,
];

// Stochastic reflection tuning globals.
const SR_MIN_ALPHA2: usize = 0x06B4_DF00;
const SR_CAP1: usize = 0x06B4_DF18;
const SR_CAP2: usize = 0x06B4_DF1C;
const SR_DENOISE: usize = 0x06B4_DF28;
const SR_MIN_BLEND: usize = 0x06B4_DF40;
const SR_RAMP: usize = 0x06B4_DF48;
const SR_TRACE4: usize = 0x06B4_E010;
const SR_SPATIAL: usize = 0x06B4_E030;
// RT global illumination globals.
const GI_SCREEN_WEIGHT: usize = 0x06B4_DC94;
const GI_SCREEN_HYST: usize = 0x06B4_DC98;
const GI_HYST1: usize = 0x06B4_DD94;
const GI_HYST2: usize = 0x06B4_DD9C;
const GI_ITERS: usize = 0x06B4_DE20;
const GI_BATCH: usize = 0x06B4_DE24;
const GI_HYST3: usize = 0x06B4_DE28;
// RT local shadows globals.
const LS_BLEND: usize = 0x06B5_31DC;
const LS_BASE1: usize = 0x06B5_321C;
const LS_BASE2: usize = 0x06B5_3224;

const STOCK_MIN_ALPHA2: [f32; 2] = [0.025, 0.05];
const STOCK_TRACE4: [f32; 4] = [75.0, 150.0, 75.0, 75.0];
const STOCK_LS: [f32; 3] = [1.0, 0.25, 0.75];
const SAFE_SSR: [u32; 2] = [32, 4];
const SAFE_ROUGH_0: [f32; 4] = [1.0, 2.0, 1.0, 1.0];
const SAFE_ROUGH_1: [f32; 4] = [0.5, 0.75, 0.5, 0.5];
const SAFE_REMAP: [f32; 4] = [0.0, 0.25, 0.0, 0.0];

// VODKA / Beer reflection grid & denoiser filter patches (`rrtitle.rs`).
const HALF_GRID: [u8; 12] = [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0];
const FULL_GRID: [u8; 12] = [0; 12];
const GRID_SITES: [(&str, usize); 3] = [
    ("reflection grid (low)", 0x06B4_D780),
    ("reflection grid (medium)", 0x06B4_D880),
    ("reflection grid (high)", 0x06B4_D980),
];
const UPSCALE_STORE: (usize, [u8; 7], [u8; 7]) = (
    0x015E_B674,
    [0x0f, 0x97, 0x05, 0xdd, 0x28, 0x56, 0x05],
    [0xc6, 0x05, 0xdd, 0x28, 0x56, 0x05, 0x00],
);
const SPATIAL_STORE: (usize, [u8; 6], [u8; 6]) = (
    0x01EE_D726,
    [0x8b, 0x8d, 0x38, 0x01, 0x00, 0x00],
    [0x31, 0xc9, 0x0f, 0x1f, 0x40, 0x00],
);
const CUT_EACH_FRAME: (usize, [u8; 6], [u8; 6]) = (
    0x0022_AF09,
    [0x0f, 0x84, 0x03, 0x01, 0x00, 0x00],
    [0x66, 0x0f, 0x1f, 0x44, 0x00, 0x00],
);
const NO_SCREEN_SPACE: (usize, [u8; 3], [u8; 3]) = (0x0359_2879, [0x0f, 0x93, 0xc0], [0xb0, 0x00, 0x90]);

#[derive(Clone, Copy, Debug, PartialEq)]
struct Tune {
    denoise: bool,
    spatial: i32,
    cap: i32,
    ramp: f32,
    min_blend: f32,
    min_alpha_scale: f32,
    trace_scale: f32,
    screen_hyst: f32,
    screen_weight: f32,
    hyst: [f32; 3],
    iters: i32,
    batch: u32,
    ls: [f32; 3],
}

const CRISP: Tune = Tune {
    denoise: true,
    spatial: 2,
    cap: 2,
    ramp: 3.0,
    min_blend: 0.15,
    min_alpha_scale: 2.0,
    trace_scale: 1.5,
    screen_hyst: 0.94,
    screen_weight: 5.0,
    hyst: [0.94, 0.90, 0.90],
    iters: 1,
    batch: 12,
    ls: STOCK_LS,
};

const MAX: Tune = Tune {
    denoise: true,
    spatial: 1,
    cap: 1,
    ramp: 2.0,
    min_blend: 0.25,
    min_alpha_scale: 3.0,
    trace_scale: 3.0,
    screen_hyst: 0.90,
    screen_weight: 4.0,
    hyst: [0.90, 0.85, 0.85],
    iters: 2,
    batch: 16,
    ls: [0.95, 0.20, 0.65],
};

const RAW: Tune = Tune {
    denoise: false,
    spatial: 0,
    cap: 1,
    ramp: 1.0,
    min_blend: 0.50,
    min_alpha_scale: 4.0,
    trace_scale: 1.5,
    screen_hyst: 0.94,
    screen_weight: 5.0,
    hyst: [0.94, 0.90, 0.90],
    iters: 1,
    batch: 12,
    ls: STOCK_LS,
};

const RR_LIGHT: Tune = Tune {
    denoise: true,
    spatial: 1,
    cap: 1,
    ramp: 2.0,
    min_blend: 0.25,
    min_alpha_scale: 2.5,
    trace_scale: 1.5,
    screen_hyst: 0.94,
    screen_weight: 5.0,
    hyst: [0.94, 0.90, 0.90],
    iters: 1,
    batch: 12,
    ls: STOCK_LS,
};

const RR_RAW_TUNE: Tune = Tune { spatial: 0, ..RR_LIGHT };

#[derive(Clone, Copy, Debug)]
struct StockGlobals {
    denoise: u8,
    spatial: i32,
    cap1: i32,
    cap2: i32,
    ramp: f32,
    min_blend: f32,
    min_alpha2: [f32; 2],
    trace4: [f32; 4],
    screen_hyst: f32,
    screen_weight: f32,
    hyst: [f32; 3],
    iters: i32,
    batch: u32,
    ls: [f32; 3],
}

static BASE: AtomicUsize = AtomicUsize::new(0);
static MODE: AtomicU32 = AtomicU32::new(0);
static FULL_ARMED: AtomicBool = AtomicBool::new(false);
static RAW_ARMED: AtomicBool = AtomicBool::new(false);
static TUNING_APPLIED: AtomicBool = AtomicBool::new(false);
static STOCK_OK: AtomicBool = AtomicBool::new(false);
static UPSCALE_OK: AtomicBool = AtomicBool::new(false);
static STOCK: OnceLock<StockGlobals> = OnceLock::new();
static LIVE_FIXES: AtomicU32 = AtomicU32::new(0);
static DOUBLE_FREES: AtomicU32 = AtomicU32::new(0);

/// Live-updates `rt_reflections` preset (`0`=off, `1`=crisp, `2`=max, `3`=raw, `4`=rr_light).
pub fn set_mode(mode: u32) {
    MODE.store(mode.min(4), Relaxed);
}

fn at<T: Copy>(base: usize, rva: usize) -> *mut T {
    (base + rva) as *mut T
}

unsafe fn read<T: Copy>(base: usize, rva: usize) -> T {
    // SAFETY: mapped title image at verified RVAs.
    unsafe { at::<T>(base, rva).read_volatile() }
}

unsafe fn write<T: Copy + PartialEq>(base: usize, rva: usize, v: T) {
    // SAFETY: mapped title image at verified RVAs.
    unsafe {
        if at::<T>(base, rva).read_volatile() != v {
            at::<T>(base, rva).write_volatile(v);
        }
    }
}

fn degenerate(v: [f32; 4]) -> bool {
    v.iter().any(|value| !value.is_finite()) || ((v[1] - v[0]).abs() < 1e-4 && v[0] > 0.5)
}

unsafe fn guard_q3(base: usize) -> u32 {
    let mut n = 0;
    // Upgrade retail Q3's 8-step SSR (`[8, 1]`) to Q2's 32 steps (`[32, 4]`) so nearby objects don't drop out.
    // SAFETY: caller passes mapped title image.
    if unsafe { read::<[u32; 2]>(base, Q3_SSR) } == [8, 1] {
        unsafe { write(base, Q3_SSR, SAFE_SSR) };
        n += 1;
    }
    let pairs = [
        (Q3_ROUGH[0], SAFE_ROUGH_0),
        (Q3_ROUGH[1], SAFE_ROUGH_1),
        (LIVE_ROUGH[0], SAFE_ROUGH_0),
        (LIVE_ROUGH[1], SAFE_ROUGH_1),
        (LIVE_ROUGH[2], SAFE_ROUGH_0),
    ];
    for (rva, safe) in pairs {
        // SAFETY: caller passes mapped title image.
        if unsafe { degenerate(read(base, rva)) } {
            unsafe { write(base, rva, safe) };
            n += 1;
        }
    }
    for rvas in [&Q3_REMAP[..], &LIVE_REMAP[..]] {
        for &rva in rvas {
            // SAFETY: caller passes mapped title image.
            if unsafe { degenerate(read(base, rva)) } {
                unsafe { write(base, rva, SAFE_REMAP) };
                n += 1;
            }
        }
    }
    // Clamp Q3 radiance probe atlas back to stock 16 (32 blows out interior mirrors).
    // SAFETY: caller passes mapped title image.
    if unsafe { read::<i32>(base, Q3_PROBE_ATLAS) } > 16 {
        unsafe { write(base, Q3_PROBE_ATLAS, 16i32) };
    }
    n
}

unsafe fn stock_mismatches(base: usize) -> Vec<&'static str> {
    let mut bad = Vec::new();
    let f = |rva| unsafe { read::<f32>(base, rva) };
    let i = |rva| unsafe { read::<i32>(base, rva) };
    let near = |a: f32, b: f32| (a - b).abs() < 1e-4;
    if !near(f(SR_RAMP), 8.0) {
        bad.push("SR ramp");
    }
    if !near(f(SR_MIN_BLEND), 0.05) {
        bad.push("SR min blend");
    }
    if !near(f(SR_MIN_ALPHA2), 0.025) || !near(f(SR_MIN_ALPHA2 + 4), 0.05) {
        bad.push("SR min alpha");
    }
    if !near(f(SR_TRACE4), 75.0) || !near(f(SR_TRACE4 + 4), 150.0) {
        bad.push("SR trace distance");
    }
    if !near(f(GI_SCREEN_HYST), 0.995) || !near(f(GI_SCREEN_WEIGHT), 8.0) {
        bad.push("screen probes");
    }
    if !near(f(GI_HYST1), 0.995) || !near(f(GI_HYST2), 0.95) || !near(f(GI_HYST3), 0.95) {
        bad.push("radiance cache");
    }
    if i(GI_ITERS) != 1 || i(GI_BATCH) != 8 {
        bad.push("radiance cache rate");
    }
    if !near(f(LS_BLEND), 1.0) || !near(f(LS_BASE1), 0.25) || !near(f(LS_BASE2), 0.75) {
        bad.push("local shadows");
    }
    bad
}

unsafe fn read_stock(base: usize) -> StockGlobals {
    // SAFETY: verified retail globals.
    unsafe {
        StockGlobals {
            denoise: read(base, SR_DENOISE),
            spatial: read(base, SR_SPATIAL),
            cap1: read(base, SR_CAP1),
            cap2: read(base, SR_CAP2),
            ramp: read(base, SR_RAMP),
            min_blend: read(base, SR_MIN_BLEND),
            min_alpha2: read(base, SR_MIN_ALPHA2),
            trace4: read(base, SR_TRACE4),
            screen_hyst: read(base, GI_SCREEN_HYST),
            screen_weight: read(base, GI_SCREEN_WEIGHT),
            hyst: [read(base, GI_HYST1), read(base, GI_HYST2), read(base, GI_HYST3)],
            iters: read(base, GI_ITERS),
            batch: read(base, GI_BATCH),
            ls: [read(base, LS_BLEND), read(base, LS_BASE1), read(base, LS_BASE2)],
        }
    }
}

unsafe fn apply_tune(base: usize, t: Tune) {
    // SAFETY: verified retail globals.
    unsafe {
        write(base, SR_DENOISE, u8::from(t.denoise));
        write(base, SR_SPATIAL, if t.denoise { t.spatial } else { 0 });
        write(base, SR_CAP1, t.cap);
        write(base, SR_CAP2, t.cap);
        write(base, SR_RAMP, t.ramp);
        write(base, SR_MIN_BLEND, t.min_blend);
        write(base, SR_MIN_ALPHA2, STOCK_MIN_ALPHA2.map(|a| (a * t.min_alpha_scale).clamp(0.005, 0.5)));
        write(base, SR_TRACE4, STOCK_TRACE4.map(|d| (d * t.trace_scale).clamp(50.0, 600.0)));
        write(base, GI_SCREEN_HYST, t.screen_hyst);
        write(base, GI_SCREEN_WEIGHT, t.screen_weight);
        write(base, GI_HYST1, t.hyst[0]);
        write(base, GI_HYST2, t.hyst[1]);
        write(base, GI_HYST3, t.hyst[2]);
        write(base, GI_ITERS, t.iters);
        write(base, GI_BATCH, t.batch);
        write(base, LS_BLEND, t.ls[0]);
        write(base, LS_BASE1, t.ls[1]);
        write(base, LS_BASE2, t.ls[2]);
    }
}

unsafe fn restore_stock(base: usize, s: &StockGlobals) {
    // SAFETY: verified retail globals.
    unsafe {
        write(base, SR_DENOISE, s.denoise);
        write(base, SR_SPATIAL, s.spatial);
        write(base, SR_CAP1, s.cap1);
        write(base, SR_CAP2, s.cap2);
        write(base, SR_RAMP, s.ramp);
        write(base, SR_MIN_BLEND, s.min_blend);
        write(base, SR_MIN_ALPHA2, s.min_alpha2);
        write(base, SR_TRACE4, s.trace4);
        write(base, GI_SCREEN_HYST, s.screen_hyst);
        write(base, GI_SCREEN_WEIGHT, s.screen_weight);
        write(base, GI_HYST1, s.hyst[0]);
        write(base, GI_HYST2, s.hyst[1]);
        write(base, GI_HYST3, s.hyst[2]);
        write(base, GI_ITERS, s.iters);
        write(base, GI_BATCH, s.batch);
        write(base, LS_BLEND, s.ls[0]);
        write(base, LS_BASE1, s.ls[1]);
        write(base, LS_BASE2, s.ls[2]);
    }
}

fn tune_for(explicit_mode: u32, raw_active: bool, rr_denoising: bool) -> Option<Tune> {
    match explicit_mode {
        1 => Some(CRISP),
        2 => Some(MAX),
        3 => Some(RAW),
        4 => Some(RR_LIGHT),
        0 if raw_active && rr_denoising => Some(RR_RAW_TUNE),
        _ => None,
    }
}

unsafe fn sync_upscale(base: usize) {
    if FULL_ARMED.load(Relaxed) || RAW_ARMED.load(Relaxed) {
        // SAFETY: verified retail global.
        unsafe { write(base, SR_UPSCALE, 0u8) };
        crate::dlss::set_full_res_reflections(true);
        return;
    }
    if UPSCALE_OK.load(Relaxed) {
        // SAFETY: verified retail global.
        let full_res = unsafe { read::<i32>(base, GI_TIER) } == 3;
        unsafe { write(base, SR_UPSCALE, u8::from(!full_res)) };
        crate::dlss::set_full_res_reflections(full_res);
    }
}

unsafe extern "C" fn on_sr_frame_update(_regs: *mut larp_loader::callhook::Regs) {
    let base = BASE.load(Relaxed);
    if base == 0 {
        return;
    }
    // SAFETY: mapped title image at verified RVAs.
    unsafe {
        let fixed = guard_q3(base);
        if fixed > 0 && LIVE_FIXES.fetch_add(1, Relaxed) < 4 {
            tracing::info!(fixed, "RT reflections: repaired degenerate Q3 reflection vector");
        }
        sync_upscale(base);
        if STOCK_OK.load(Relaxed) {
            if let Some(tune) = tune_for(MODE.load(Relaxed), RAW_ARMED.load(Relaxed), crate::dlss::rr_denoising()) {
                apply_tune(base, tune);
                TUNING_APPLIED.store(true, Relaxed);
            } else if TUNING_APPLIED.swap(false, Relaxed)
                && let Some(stock) = STOCK.get()
            {
                restore_stock(base, stock);
            }
        }
    }
}

unsafe extern "C" fn on_sr_destroy(_regs: *mut larp_loader::callhook::Regs) {
    let base = BASE.load(Relaxed);
    if base == 0 {
        return;
    }
    let mut cleared = 0;
    for (a, b) in [(TILE_BUF_A, TILE_BUF_B), (TILE_VIEW_A, TILE_VIEW_B)] {
        for k in 0..3 {
            // SAFETY: verified retail globals.
            unsafe {
                let x: u64 = read(base, a + k * 8);
                if x != 0 && x == read::<u64>(base, b + k * 8) {
                    at::<u64>(base, a + k * 8).write_volatile(0);
                    cleared += 1;
                }
            }
        }
    }
    if cleared > 0 && DOUBLE_FREES.fetch_add(1, Relaxed) < 4 {
        tracing::info!(cleared, "RT reflections: cleared aliased tile pointers before SR_DESTROY");
    }
}

fn is_truthy(val: Option<&str>) -> bool {
    matches!(
        val.map(str::trim),
        Some(s) if s.eq_ignore_ascii_case("1") || s.eq_ignore_ascii_case("on") || s.eq_ignore_ascii_case("true")
    )
}

fn is_falsy(val: Option<&str>) -> bool {
    matches!(
        val.map(str::trim),
        Some(s) if s.eq_ignore_ascii_case("0") || s.eq_ignore_ascii_case("off") || s.eq_ignore_ascii_case("false")
    )
}

/// Decides whether `CUT_EACH_FRAME` / `NO_SCREEN_SPACE` should be applied under `raw_reflections`.
/// Opt-in via `LARP_TITLE_DENOISERS=0` or `LARP_RR_RAW_NO_HISTORY=1`, always overridden by `LARP_RR_RAW_KEEP_HISTORY=1`.
fn should_wipe_history_from(
    keep_history: Option<&str>,
    no_history: Option<&str>,
    title_denoisers: Option<&str>,
) -> bool {
    if is_truthy(keep_history) {
        return false;
    }
    is_truthy(no_history) || is_falsy(title_denoisers)
}

fn wipe_history_env() -> bool {
    let keep = std::env::var("LARP_RR_RAW_KEEP_HISTORY").ok();
    let no_hist = std::env::var("LARP_RR_RAW_NO_HISTORY").ok();
    let title_den = std::env::var("LARP_TITLE_DENOISERS").ok();
    should_wipe_history_from(keep.as_deref(), no_hist.as_deref(), title_den.as_deref())
}

fn no_ssr_env() -> bool {
    match std::env::var("LARP_RR_RAW_NO_SSR").ok().as_deref().map(str::trim) {
        Some("0" | "off" | "false") => false,
        _ => true,
    }
}

/// Applies full-detail reflection grid patches (`HALF_GRID -> FULL_GRID`).
///
/// # Safety
/// `base` is the mapped retail 1.0.2.1 title image before title threads run.
unsafe fn patch_full_grids(base: usize) -> Result<(), String> {
    for (label, rva) in GRID_SITES {
        // SAFETY: by contract.
        unsafe { super::change(base, rva, &HALF_GRID, &FULL_GRID, label) }?;
    }
    Ok(())
}

/// Installs always-on Q3/SR_DESTROY guards, optional VODKA/Beer reflection patches, and live `rt_reflections` hook.
///
/// # Safety
/// Called from `engine::install` after `small::install`.
pub(super) unsafe fn install(base: usize) -> Result<(), String> {
    BASE.store(base, Relaxed);
    // SAFETY: by contract.
    let guarded = unsafe { guard_q3(base) };
    let upscale = unsafe { read::<u8>(base, SR_UPSCALE) };
    UPSCALE_OK.store(upscale == 1, Relaxed);
    if upscale != 1 {
        tracing::warn!(upscale, "RT reflections: SR_UPSCALE is not retail 1; leaving upscale switch alone");
    }
    let bad = unsafe { stock_mismatches(base) };
    if bad.is_empty() {
        let _ = STOCK.set(unsafe { read_stock(base) });
        STOCK_OK.store(true, Relaxed);
    } else {
        tracing::warn!("RT reflections: stock globals differ ({}); live presets disabled", bad.join(", "));
    }

    let want_full = crate::settings::wanted(Target::FullReflections) == Some(1.0);
    let want_raw = crate::settings::wanted(Target::RawReflections) == Some(1.0) && crate::dlss::rr_active();
    let do_full = want_full || want_raw;

    if do_full {
        // SAFETY: by contract.
        match unsafe { patch_full_grids(base).and_then(|()| super::change(base, UPSCALE_STORE.0, &UPSCALE_STORE.1, &UPSCALE_STORE.2, "reflection upscale bypass")) } {
            Ok(()) => {
                FULL_ARMED.store(true, Relaxed);
                unsafe { write(base, SR_UPSCALE, 0u8) };
                crate::dlss::set_full_res_reflections(true);
                tracing::info!("RT reflections: full-detail reflections enabled (FULL_GRID + SR_UPSCALE=0)");
            }
            Err(why) => tracing::warn!("RT reflections: full-detail reflections skipped: {why}"),
        }
    }

    if want_raw {
        // SAFETY: by contract.
        match unsafe { super::change(base, SPATIAL_STORE.0, &SPATIAL_STORE.1, &SPATIAL_STORE.2, "spatial reflection blur bypass") } {
            Ok(()) => {
                RAW_ARMED.store(true, Relaxed);
                tracing::info!("RT reflections: raw reflections armed for DLSS Ray Reconstruction (spatial filter off)");
                if wipe_history_env() {
                    let cut_res = unsafe { super::change(base, CUT_EACH_FRAME.0, &CUT_EACH_FRAME.1, &CUT_EACH_FRAME.2, "cut_each_frame") };
                    let want_no_ssr = no_ssr_env();
                    let ss_res = if want_no_ssr {
                        unsafe { super::change(base, NO_SCREEN_SPACE.0, &NO_SCREEN_SPACE.1, &NO_SCREEN_SPACE.2, "no_screen_space") }
                    } else {
                        Ok(())
                    };
                    match (cut_res, ss_res) {
                        (Ok(()), Ok(())) if want_no_ssr => tracing::info!("RT reflections: LMB Beer mode active (cut_each_frame + no_screen_space applied)"),
                        (Ok(()), Ok(())) => tracing::info!("RT reflections: Beer cut_each_frame active (SSR kept via LARP_RR_RAW_NO_SSR=0)"),
                        (c, s) => tracing::warn!(cut = ?c, screen_space = ?s, "RT reflections: partial Beer history bypass"),
                    }
                } else {
                    tracing::info!("RT reflections: keeping title reflection history and SSR (opt-in wipe via LARP_RR_RAW_NO_HISTORY=1 or LARP_TITLE_DENOISERS=0)");
                }
            }
            Err(why) => tracing::warn!("RT reflections: raw reflections skipped: {why}"),
        }
    } else if crate::settings::wanted(Target::RawReflections) == Some(1.0) && !crate::dlss::rr_active() {
        tracing::info!("RT reflections: raw_reflections = on ignored because Ray Reconstruction is not active");
    }

    if let Err(e) = unsafe { larp_loader::callhook::hook_entry(base + SR_DESTROY, &SR_DESTROY_ENTRY, on_sr_destroy) } {
        tracing::warn!("RT reflections: SR_DESTROY guard hook not placed ({e})");
    }
    if let Err(e) = unsafe { larp_loader::callhook::hook_entry(base + SR_FRAME_UPDATE, &SR_FRAME_UPDATE_ENTRY, on_sr_frame_update) } {
        tracing::warn!("RT reflections: SR_FRAME_UPDATE hook not placed ({e})");
    }
    tracing::info!(
        guarded,
        stock_ok = STOCK_OK.load(Relaxed),
        full = FULL_ARMED.load(Relaxed),
        raw = RAW_ARMED.load(Relaxed),
        mode = MODE.load(Relaxed),
        "RT reflections: installed"
    );
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn tune_selection_respects_explicit_mode_and_rr_raw() {
        assert_eq!(tune_for(0, false, false), None);
        assert_eq!(tune_for(0, false, true), None);
        assert_eq!(tune_for(0, true, false), None);
        let rr_raw = tune_for(0, true, true).expect("raw + rr_denoising should select responsive RR_RAW_TUNE");
        assert_eq!(rr_raw, RR_RAW_TUNE);
        assert_eq!(rr_raw.spatial, 0);
        assert_eq!(rr_raw.ramp, 2.0);
        assert_eq!(rr_raw.min_blend, 0.25);
        assert!(rr_raw.denoise);
        assert_eq!(tune_for(1, true, true), Some(CRISP));
        assert_eq!(tune_for(2, false, false), Some(MAX));
        assert_eq!(tune_for(3, false, false), Some(RAW));
        assert_eq!(tune_for(4, false, true), Some(RR_LIGHT));
    }

    #[test]
    fn history_wipe_is_opt_in_and_keep_history_overrides() {
        // Default: keep title temporal history and SSR.
        assert!(!should_wipe_history_from(None, None, None));
        assert!(!should_wipe_history_from(None, Some("0"), Some("1")));
        // Opt-in via LARP_RR_RAW_NO_HISTORY=1 or LARP_TITLE_DENOISERS=0.
        assert!(should_wipe_history_from(None, Some("1"), None));
        assert!(should_wipe_history_from(None, Some("true"), None));
        assert!(should_wipe_history_from(None, None, Some("0")));
        assert!(should_wipe_history_from(None, None, Some("off")));
        // LARP_RR_RAW_KEEP_HISTORY=1 always overrides opt-in wipe flags.
        assert!(!should_wipe_history_from(Some("1"), Some("1"), Some("0")));
        assert!(!should_wipe_history_from(Some("true"), Some("on"), Some("false")));
    }

    #[test]
    fn degenerate_vector_detection_and_q3_guard() {
        assert!(degenerate([1.0, 1.0, 1.0, 1.0]));
        assert!(degenerate([f32::NAN, 1.0, 1.0, 1.0]));
        assert!(!degenerate([0.75, 1.0, 0.75, 0.75]));
        assert!(!degenerate(SAFE_ROUGH_0));
        assert!(!degenerate(SAFE_ROUGH_1));
        assert!(!degenerate(SAFE_REMAP));

        let mut image = vec![0u8; 0x0876_E200];
        let base = image.as_mut_ptr() as usize;
        unsafe {
            write(base, Q3_SSR, [8u32, 1u32]);
            write(base, Q3_ROUGH[0], [1.0f32; 4]);
            write(base, Q3_ROUGH[1], [1.0f32; 4]);
            write(base, Q3_PROBE_ATLAS, 32i32);
            let fixed = guard_q3(base);
            assert!(fixed >= 3, "expected SSR + 2 roughness fixes, got {fixed}");
            assert_eq!(read::<[u32; 2]>(base, Q3_SSR), SAFE_SSR);
            assert_eq!(read::<[f32; 4]>(base, Q3_ROUGH[0]), SAFE_ROUGH_0);
            assert_eq!(read::<[f32; 4]>(base, Q3_ROUGH[1]), SAFE_ROUGH_1);
            assert_eq!(read::<i32>(base, Q3_PROBE_ATLAS), 16);
        }
    }

    #[test]
    fn full_grid_patch_replaces_all_three_rows() {
        let mut image = vec![0u8; 0x06B4_DA00];
        let base = image.as_mut_ptr() as usize;
        for &(_, rva) in &GRID_SITES {
            image[rva..rva + 12].copy_from_slice(&HALF_GRID);
        }
        unsafe { patch_full_grids(base).unwrap() };
        for &(_, rva) in &GRID_SITES {
            assert_eq!(&image[rva..rva + 12], &FULL_GRID);
        }
    }
}
