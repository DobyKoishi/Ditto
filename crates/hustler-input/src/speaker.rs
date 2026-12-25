//! DualSense controller speaker routing (`LARP_DS_SPEAKER` = `both` | `pad` | `off`,
//! `LARP_DS_SPEAKER_VOLUME` = `10`..=`100`).
//!
//! Creates and registers the title's mono `Pad` mix group (selector 6) before `PadHaptics`,
//! shares `haptics`'s single `OUTPUT_STEP` mixer detour to capture its samples, and routes
//! them to channel 2 of the USB 4-channel DualSense endpoint (or Opus-encoded Bluetooth
//! `0x39` reports when wireless).
//!
//! Reference: Darner `native/crates/darner-input/src/speaker.rs`, VODKA, and
//! Chris346logo/dualsense-ps5-parity (GPL-3.0-or-later).
use std::collections::VecDeque;
use std::sync::atomic::{AtomicBool, AtomicI32, AtomicU8, AtomicU32, AtomicUsize, Ordering};
use std::sync::{LazyLock, Mutex, MutexGuard, PoisonError};

use super::haptics::{GROUP_COUNT, GROUP_SIZE, GROUPS, MANAGER};

/// Retail 1.0.2.1 (`b99f876b`) audio setup and routing RVAs.
const MAKERS_CALL: usize = 0x1d2_dd9d;
const MAKERS_CALL_BYTES: [u8; 5] = [0xe8, 0x2e, 0x52, 0xf8, 0x03];
const PAD_HAPTICS_MAKER: usize = 0x5cb_2fd0;
const MAKE_GROUP: usize = 0x180_e380;
const REGISTER_GROUP: usize = 0x58f_baa0;
const GROUP_ROOM: usize = 0x10;
const REGISTERED: usize = 0x12d0;
const REGISTER_ROOM: u32 = 18;
const TITLES_OWN: u32 = 3;

const FALLBACK: usize = 0x4de_69cf;
const FALLBACK_BYTES: [u8; 5] = [0xbf, 0x02, 0x00, 0x00, 0x00];
const LOOKUP: usize = 0x4de_7250;
const LOOKUP_CALL: usize = 0x4de_6ab3;
const LOOKUP_CALL_BYTES: [u8; 5] = [0xe8, 0x98, 0x07, 0x00, 0x00];
const SELECTOR_6: usize = 0x4de_6bc0;
const SELECTOR_6_BYTES: [u8; 6] = [0x0f, 0x84, 0xf6, 0x03, 0x00, 0x00];
const SELECTOR_6_CASE: usize = 0x4de_6fbc;
const SEND: usize = 0x4de_7800;
const SEND_ENTRY: [u8; 8] = [0x48, 0x83, 0xec, 0x48, 0x83, 0xf9, 0xff, 0x74];
const PAN_SEND: usize = 0x4de_7060;
const PAN_SEND_ENTRY: [u8; 8] = [0x83, 0xf9, 0xff, 0x74, 0x3d, 0xc4, 0xe2, 0x79];

const BACKLOG: usize = 2400;
const ENABLE_SPEAKER_VOLUME: u8 = 0x20;
const ENABLE_AUDIO_CONTROL: u8 = 0x80;
const SPEAKER_VOLUME_MAX: u8 = 0x64;
const SPEAKER_VOLUME_MIN: u8 = 0x40;
const PATH_SPEAKER: u8 = 0x30;

const MODE_OFF: u8 = 0;
const MODE_PAD: u8 = 1;
const MODE_BOTH: u8 = 2;

static BASE: AtomicUsize = AtomicUsize::new(0);
static INSTALLED: AtomicBool = AtomicBool::new(false);
static GROUP: AtomicUsize = AtomicUsize::new(0);
static GROUP_ID: AtomicI32 = AtomicI32::new(i32::MIN);
static ARMED: AtomicU32 = AtomicU32::new(0);
static ROUTED: AtomicU32 = AtomicU32::new(0);
static PHONE_ROUTED: AtomicU32 = AtomicU32::new(0);
static MAIN_TOO: AtomicU32 = AtomicU32::new(1);
static LOOKUP_AT: AtomicUsize = AtomicUsize::new(0);
static SEND_AT: AtomicUsize = AtomicUsize::new(0);
static PAN_SEND_AT: AtomicUsize = AtomicUsize::new(0);
static CASE_AT: AtomicUsize = AtomicUsize::new(0);
static FALLTHROUGH_AT: AtomicUsize = AtomicUsize::new(0);
static RING: Mutex<VecDeque<f32>> = Mutex::new(VecDeque::new());

struct Owner {
    id: Option<u64>,
    jack: Option<bool>,
    asked: bool,
    path: bool,
}

static OWNER: Mutex<Owner> = Mutex::new(Owner { id: None, jack: None, asked: false, path: false });

fn lock<T>(m: &Mutex<T>) -> MutexGuard<'_, T> {
    m.lock().unwrap_or_else(PoisonError::into_inner)
}

pub(crate) fn parse_mode(word: &str) -> u8 {
    match word.trim().to_ascii_lowercase().as_str() {
        "0" | "off" | "false" | "no" | "main" => MODE_OFF,
        "pad" | "controller" => MODE_PAD,
        _ => MODE_BOTH,
    }
}

pub(crate) fn volume_byte(word: &str) -> u8 {
    let percent = word
        .trim()
        .parse::<f32>()
        .ok()
        .filter(|v| v.is_finite())
        .unwrap_or(100.0)
        .clamp(10.0, 100.0);
    let span = f32::from(SPEAKER_VOLUME_MAX - SPEAKER_VOLUME_MIN);
    SPEAKER_VOLUME_MIN + ((percent - 10.0) / 90.0 * span).round() as u8
}

static PLACE: LazyLock<AtomicU8> =
    LazyLock::new(|| AtomicU8::new(parse_mode(&std::env::var("LARP_DS_SPEAKER").unwrap_or_default())));
static VOLUME: LazyLock<AtomicU8> =
    LazyLock::new(|| AtomicU8::new(volume_byte(&std::env::var("LARP_DS_SPEAKER_VOLUME").unwrap_or_default())));

/// Updates speaker routing mode (`both`, `pad`, or `off`).
pub fn set_speaker(word: &str) {
    PLACE.store(parse_mode(word), Ordering::Relaxed);
}

/// Updates speaker volume percentage (`10`..=`100`).
pub fn set_speaker_volume(word: &str) {
    VOLUME.store(volume_byte(word), Ordering::Relaxed);
}

pub(super) fn volume() -> u8 {
    VOLUME.load(Ordering::Relaxed)
}

pub(super) fn chosen() -> bool {
    PLACE.load(Ordering::Relaxed) != MODE_OFF
}

fn both() -> bool {
    PLACE.load(Ordering::Relaxed) == MODE_BOTH
}

#[inline]
pub(super) fn armed() -> bool {
    ARMED.load(Ordering::Relaxed) != 0
}

#[inline]
pub(super) fn is_pad(group: usize) -> bool {
    group != 0 && GROUP.load(Ordering::Relaxed) == group
}

/// Pushes mono speaker samples captured from the `Pad` mix group inside `haptics::output_step`.
pub(super) fn push_frame(samples: &[f32]) {
    if !armed() || !chosen() {
        return;
    }
    let mut ring = lock(&RING);
    for &s in samples {
        if ring.len() >= BACKLOG {
            ring.pop_front();
        }
        ring.push_back(s.clamp(-1.0, 1.0));
    }
}

pub(super) fn queued() -> usize {
    lock(&RING).len()
}

pub(super) fn silent(threshold: f32) -> bool {
    lock(&RING).iter().all(|&s| s.abs() <= threshold)
}

pub(super) fn drop_oldest(count: usize) {
    let mut ring = lock(&RING);
    let n = count.min(ring.len());
    ring.drain(..n);
}

pub(super) fn drain_into(out: &mut [f32]) -> usize {
    let mut ring = lock(&RING);
    let n = out.len().min(ring.len());
    for dst in &mut out[..n] {
        *dst = ring.pop_front().unwrap_or(0.0);
    }
    out[n..].fill(0.0);
    n
}

pub(super) fn interleave(spoken: &[f32], channels: usize, out: &mut [f32]) {
    if channels < 2 {
        return;
    }
    // DualSense USB 4-channel layout: ch 1-2 = speaker (mono duplicated on ch 2), ch 3-4 = actuators.
    for (&s, frame) in spoken.iter().zip(out.chunks_exact_mut(channels)) {
        frame[1] = s.clamp(-1.0, 1.0);
    }
}

#[cfg(test)]
#[allow(dead_code)]
pub(super) fn own(id: Option<u64>) {
    let mut owner = lock(&OWNER);
    if owner.id == id {
        return;
    }
    *owner = Owner { id, jack: Some(false), asked: false, path: false };
    publish(&owner);
    ARMED.store(0, Ordering::Release);
}

pub(super) fn headphones(id: u64, plugged: bool) {
    let mut owner = lock(&OWNER);
    if owner.id != Some(id) || owner.jack == Some(plugged) {
        return;
    }
    owner.jack = Some(plugged);
    if plugged {
        owner.asked = false;
        publish(&owner);
    }
}

pub(super) fn route(stream: Option<u64>) {
    let mut owner = lock(&OWNER);
    let active = stream.is_some() && INSTALLED.load(Ordering::Acquire) && chosen() && owner.jack != Some(true);
    owner.id = stream;
    owner.asked = active;
    owner.path = active;
    if active {
        ARMED.store(1, Ordering::Release);
    }
    publish(&owner);
    if !active {
        ARMED.store(0, Ordering::Release);
    }
}

fn publish(owner: &Owner) {
    let on = owner.asked && owner.path;
    MAIN_TOO.store(u32::from(!(on && !both())), Ordering::Release);
    PHONE_ROUTED.store(u32::from(on), Ordering::Release);
    let was = ROUTED.swap(u32::from(on), Ordering::AcqRel) != 0;
    if was != on {
        lock(&RING).clear();
        if on {
            tracing::info!("controller speaker: routing phone/radio audio to DualSense speaker");
        }
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(super) enum Audio {
    Untouched,
    Speaker,
    Restored,
}

pub(super) fn audio(id: u64, before: Audio, ending: bool) -> Audio {
    let asked = {
        let owner = lock(&OWNER);
        owner.asked && owner.id == Some(id)
    };
    if !ending && asked {
        Audio::Speaker
    } else if before == Audio::Speaker {
        Audio::Restored
    } else {
        Audio::Untouched
    }
}

pub(super) fn set_report(e: &mut [u8], audio: Audio, volume: u8) {
    if e.len() <= 7 {
        return;
    }
    match audio {
        Audio::Untouched => {}
        Audio::Speaker => {
            e[0] |= ENABLE_AUDIO_CONTROL | ENABLE_SPEAKER_VOLUME;
            e[5] = volume;
            e[7] = (e[7] & !0x30) | PATH_SPEAKER;
        }
        Audio::Restored => {
            e[0] |= ENABLE_AUDIO_CONTROL;
            e[7] &= !0x30;
        }
    }
}

pub(super) fn stop() {
    ARMED.store(0, Ordering::Release);
    ROUTED.store(0, Ordering::Release);
    PHONE_ROUTED.store(0, Ordering::Release);
    lock(&RING).clear();
}

/// Installs the retail `1.0.2.1` controller-speaker mix-group hooks.
///
/// # Safety
/// The mapped image of `size` bytes at `base` must be retail 1.0.2.1 before title code executes.
pub(super) unsafe fn install(base: usize, size: usize) -> Result<(), String> {
    if !chosen() {
        tracing::info!("controller speaker: disabled (LARP_DS_SPEAKER=0)");
        return Ok(());
    }
    let sites: [(usize, &[u8]); 6] = [
        (MAKERS_CALL, &MAKERS_CALL_BYTES),
        (FALLBACK, &FALLBACK_BYTES),
        (LOOKUP_CALL, &LOOKUP_CALL_BYTES),
        (SELECTOR_6, &SELECTOR_6_BYTES),
        (SEND, &SEND_ENTRY),
        (PAN_SEND, &PAN_SEND_ENTRY),
    ];
    for (rva, bytes) in sites {
        if rva + bytes.len() > size {
            return Err(format!("title+{rva:#x} is outside the image"));
        }
        // SAFETY: verified mapped image bounds.
        if unsafe { std::slice::from_raw_parts((base + rva) as *const u8, bytes.len()) } != bytes {
            return Err(format!("title+{rva:#x} did not match expected speaker hook bytes"));
        }
    }
    BASE.store(base, Ordering::Release);
    LOOKUP_AT.store(base + LOOKUP, Ordering::Release);
    SEND_AT.store(base + SEND, Ordering::Release);
    PAN_SEND_AT.store(base + PAN_SEND, Ordering::Release);
    CASE_AT.store(base + SELECTOR_6_CASE, Ordering::Release);
    FALLTHROUGH_AT.store(base + SELECTOR_6 + SELECTOR_6_BYTES.len(), Ordering::Release);
    lock(&RING).reserve(BACKLOG);
    // SAFETY: all six sites verified immediately above.
    unsafe {
        larp_loader::call_site(base + MAKERS_CALL, &MAKERS_CALL_BYTES, make_groups as *const () as usize)
            .map_err(|e| format!("speaker group maker: {e}"))?;
        larp_loader::call_stub(base + FALLBACK, &FALLBACK_BYTES, &fallback_stub())
            .map_err(|e| format!("speaker fallback: {e}"))?;
        larp_loader::call_site(base + LOOKUP_CALL, &LOOKUP_CALL_BYTES, group_for_voice as *const () as usize)
            .map_err(|e| format!("speaker lookup: {e}"))?;
        larp_loader::jump_site(base + SELECTOR_6, &SELECTOR_6_BYTES, selector_6 as *const () as usize)
            .map_err(|e| format!("speaker selector 6: {e}"))?;
    }
    INSTALLED.store(true, Ordering::Release);
    tracing::info!(mode = PLACE.load(Ordering::Relaxed), volume = volume(), "controller speaker: hooks installed");
    Ok(())
}

fn fallback_stub() -> Vec<u8> {
    let mut code = vec![0x50, 0x9c];
    code.extend_from_slice(&[0x48, 0xb8]);
    code.extend_from_slice(&(&PHONE_ROUTED as *const AtomicU32 as u64).to_le_bytes());
    code.extend_from_slice(&[0x83, 0x38, 0x00]);
    code.extend_from_slice(&[0xbf, 0x02, 0x00, 0x00, 0x00]);
    code.extend_from_slice(&[0x74, 0x05]);
    code.extend_from_slice(&[0xbf, 0x06, 0x00, 0x00, 0x00]);
    code.extend_from_slice(&[0x9d, 0x58, 0xc3]);
    code
}

type MakeGroup = extern "system" fn(usize, *const u8, u32, u8, u8, i32) -> usize;
type RegisterGroup = extern "system" fn(usize, usize);

fn has_room(made: u32, room: u32, registered: u32) -> bool {
    let after = |count: u32| count.saturating_add(1 + TITLES_OWN);
    after(made) <= room && after(registered) <= REGISTER_ROOM
}

fn index_of(group: usize, groups: usize) -> Option<i32> {
    let offset = group.checked_sub(groups).filter(|_| groups != 0)?;
    (offset % GROUP_SIZE == 0).then(|| i32::try_from(offset / GROUP_SIZE).ok()).flatten()
}

extern "system" fn make_groups() {
    let base = BASE.load(Ordering::Acquire);
    // SAFETY: called during title audio setup on the engine's setup thread.
    unsafe {
        if INSTALLED.load(Ordering::Acquire) {
            let manager = *((base + MANAGER) as *const usize);
            if manager != 0 {
                let count = |at: usize| *((manager + at) as *const u32);
                if has_room(count(GROUP_COUNT), count(GROUP_ROOM), count(REGISTERED)) {
                    let make: MakeGroup = std::mem::transmute(base + MAKE_GROUP);
                    let register: RegisterGroup = std::mem::transmute(base + REGISTER_GROUP);
                    let group = make(manager, c"Pad".as_ptr().cast(), 1, 1, 0, -1);
                    if let Some(id) = index_of(group, *((manager + GROUPS) as *const usize)) {
                        register(manager, group);
                        GROUP.store(group, Ordering::Release);
                        GROUP_ID.store(id, Ordering::Release);
                    }
                }
            }
        }
        let titles: extern "system" fn() = std::mem::transmute(base + PAD_HAPTICS_MAKER);
        titles();
    }
}

#[unsafe(naked)]
extern "system" fn group_for_voice() {
    core::arch::naked_asm!(
        "cmp dword ptr [rip + {armed}], 0",
        "je 2f",
        "jmp {to}",
        "2:",
        "jmp qword ptr [rip + {lookup}]",
        armed = sym ARMED,
        to = sym group_for,
        lookup = sym LOOKUP_AT,
    )
}

extern "system" fn group_for(engine: usize, selector: u32, flag: u32) -> i32 {
    let id = GROUP_ID.load(Ordering::Acquire);
    if selector == 6 && id >= 0 && PHONE_ROUTED.load(Ordering::Acquire) != 0 {
        return id;
    }
    // SAFETY: original lookup function verified at install time.
    let original: extern "system" fn(usize, u32, u32) -> i32 =
        unsafe { std::mem::transmute(LOOKUP_AT.load(Ordering::Acquire)) };
    original(engine, selector, flag)
}

#[unsafe(naked)]
extern "system" fn selector_6() {
    core::arch::naked_asm!(
        // `SELECTOR_6` is `je 0x4de_6fbc`; preserve EFLAGS from the original `cmp` and only enter the case when ZF=1.
        "jne 3f",
        "cmp r15d, dword ptr [rip + {id}]",
        "jne 2f",
        "mov ecx, r15d",
        "vaddss xmm1, xmm6, xmm6",
        "mov r8, rdi",
        "xor r9d, r9d",
        "call qword ptr [rip + {send}]",
        "cmp dword ptr [rip + {main_too}], 0",
        "je 2f",
        "xor ecx, ecx",
        "vmovaps xmm1, xmm6",
        "lea r8, [rsp + 0x50]",
        "mov r9, rdi",
        "call qword ptr [rip + {pan_send}]",
        "2:",
        "jmp qword ptr [rip + {case}]",
        "3:",
        "jmp qword ptr [rip + {fallthrough}]",
        id = sym GROUP_ID,
        send = sym SEND_AT,
        main_too = sym MAIN_TOO,
        pan_send = sym PAN_SEND_AT,
        case = sym CASE_AT,
        fallthrough = sym FALLTHROUGH_AT,
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_speaker_mode_and_volume() {
        assert_eq!(parse_mode("0"), MODE_OFF);
        assert_eq!(parse_mode("off"), MODE_OFF);
        assert_eq!(parse_mode("pad"), MODE_PAD);
        assert_eq!(parse_mode("controller"), MODE_PAD);
        assert_eq!(parse_mode("both"), MODE_BOTH);
        assert_eq!(parse_mode(""), MODE_BOTH);

        assert_eq!(volume_byte("10"), SPEAKER_VOLUME_MIN);
        assert_eq!(volume_byte("0"), SPEAKER_VOLUME_MIN);
        assert_eq!(volume_byte("100"), SPEAKER_VOLUME_MAX);
        assert_eq!(volume_byte("200"), SPEAKER_VOLUME_MAX);
        assert_eq!(volume_byte("bad"), SPEAKER_VOLUME_MAX);
    }

    #[test]
    fn interleaves_speaker_on_channel_2_without_touching_actuators() {
        let mut out = [0.0f32; 8];
        out[2] = 0.5;
        out[3] = -0.5;
        interleave(&[0.25, -1.5], 4, &mut out);
        assert_eq!(out, [0.0, 0.25, 0.5, -0.5, 0.0, -1.0, 0.0, 0.0]);
    }

    #[test]
    fn sets_and_restores_output_report_audio_bits() {
        let mut report = [0u8; 16];
        set_report(&mut report, Audio::Speaker, 0x58);
        assert_eq!((report[0], report[5], report[7]), (0xA0, 0x58, 0x30));
        set_report(&mut report, Audio::Restored, 0);
        assert_eq!((report[0], report[7]), (0xA0, 0x00));
    }

    #[test]
    fn selector_6_jump_targets_match_original_je_instruction() {
        let rel = i32::from_le_bytes([
            SELECTOR_6_BYTES[2],
            SELECTOR_6_BYTES[3],
            SELECTOR_6_BYTES[4],
            SELECTOR_6_BYTES[5],
        ]);
        assert_eq!((SELECTOR_6_BYTES[0], SELECTOR_6_BYTES[1]), (0x0f, 0x84));
        assert_eq!(SELECTOR_6 + SELECTOR_6_BYTES.len(), 0x4de_6bc6);
        assert_eq!((SELECTOR_6 + SELECTOR_6_BYTES.len()) as i64 + i64::from(rel), SELECTOR_6_CASE as i64);
    }
}
