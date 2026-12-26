//! LMB-compatible offline achievements capture, monotonic persistence, quiet-import window,
//! and in-game toast queue.
//!
//! Achievement updates emitted by the title's statically linked XSAPI layer are observed
//! read-only inside `system/user.rs::token_async` before returning `NO_TOKEN`. No guest
//! memory or IAT slots are patched, keeping external achievement DLLs compatible.

use std::collections::{BTreeMap, VecDeque};
use std::ffi::OsString;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Condvar, Mutex, OnceLock, PoisonError};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

pub const MAX_PAYLOAD_BYTES: usize = 64 * 1024;
pub const MAX_ACHIEVEMENT_ID: u32 = 4096;
pub const BASE_COUNT: u32 = 54;
pub const PLATINUM_ID: u32 = 1000;
/// Suppresses unlock toast bombardment during the first 60s when loading an existing save.
pub const QUIET_IMPORT_WINDOW: Duration = Duration::from_secs(60);
const MAX_PENDING_TOASTS: usize = 24;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Tier {
    Bronze,
    Silver,
    Gold,
    Mythic,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct UnlockToast {
    pub id: u32,
    pub title: &'static str,
    pub gamerscore: u16,
    pub tier: Tier,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
struct Entry {
    percent: u8,
    unlocked_at: Option<u64>,
    imported: bool,
}

struct CatalogMeta {
    id: u32,
    title: &'static str,
    gamerscore: u16,
    tier: Tier,
}

const fn meta(id: u32, title: &'static str, gamerscore: u16, tier: Tier) -> CatalogMeta {
    CatalogMeta { id, title, gamerscore, tier }
}

const CATALOG: [CatalogMeta; 55] = [
    meta(1, "Keys Arrival", 10, Tier::Bronze),
    meta(2, "Fresh Out of Parole", 10, Tier::Bronze),
    meta(3, "First Score", 10, Tier::Bronze),
    meta(4, "Vice Lights", 10, Tier::Bronze),
    meta(5, "Low Tide, High Stakes", 15, Tier::Bronze),
    meta(6, "Port Authority", 15, Tier::Bronze),
    meta(7, "Into the Hills", 15, Tier::Bronze),
    meta(8, "Neon Fallout", 15, Tier::Bronze),
    meta(9, "All Bets In", 15, Tier::Bronze),
    meta(10, "Heat Wave", 15, Tier::Bronze),
    meta(11, "Point of No Return", 15, Tier::Bronze),
    meta(12, "Sunset Over Vice", 100, Tier::Gold),
    meta(13, "State Champion", 100, Tier::Gold),
    meta(14, "Daredevil Circuit", 40, Tier::Silver),
    meta(15, "Jack of All Trades", 15, Tier::Bronze),
    meta(16, "Deadeye Discipline", 15, Tier::Bronze),
    meta(17, "Airspace Ace", 15, Tier::Bronze),
    meta(18, "Street Legend", 15, Tier::Bronze),
    meta(19, "Clean Getaway", 10, Tier::Bronze),
    meta(20, "Two-Lane Drift", 10, Tier::Bronze),
    meta(21, "Full Throttle", 10, Tier::Bronze),
    meta(22, "Coastal Flyer", 10, Tier::Bronze),
    meta(23, "Deep Water", 10, Tier::Bronze),
    meta(24, "Local Legends", 40, Tier::Silver),
    meta(25, "Good Samaritan", 10, Tier::Bronze),
    meta(26, "Night Owl", 10, Tier::Bronze),
    meta(27, "Inner Calm", 15, Tier::Bronze),
    meta(28, "Picture Perfect", 10, Tier::Bronze),
    meta(29, "Full Deck", 15, Tier::Bronze),
    meta(30, "Checked In Everywhere", 40, Tier::Silver),
    meta(31, "Challenge Accepted", 40, Tier::Silver),
    meta(32, "Custom Ride", 10, Tier::Bronze),
    meta(33, "Fresh Fit", 10, Tier::Bronze),
    meta(34, "Motorhead", 15, Tier::Bronze),
    meta(35, "Open Water", 10, Tier::Bronze),
    meta(36, "Swamp Runner", 10, Tier::Bronze),
    meta(37, "Backcountry Tracker", 10, Tier::Bronze),
    meta(38, "Silent Approach", 10, Tier::Bronze),
    meta(39, "Vault Cracker", 15, Tier::Bronze),
    meta(40, "High Roller", 10, Tier::Bronze),
    meta(41, "Cartographer", 40, Tier::Silver),
    meta(42, "Turf Cleared", 40, Tier::Silver),
    meta(43, "Partner Sync", 10, Tier::Bronze),
    meta(44, "Bounty Hunter", 10, Tier::Bronze),
    meta(45, "Off the Grid", 10, Tier::Bronze),
    meta(46, "Urban Legend", 10, Tier::Bronze),
    meta(47, "Crossroads", 20, Tier::Bronze),
    meta(48, "Air Support", 10, Tier::Bronze),
    meta(49, "Precision Driver", 10, Tier::Bronze),
    meta(50, "Arsenal Ready", 10, Tier::Bronze),
    meta(51, "Dirty Money", 15, Tier::Bronze),
    meta(52, "Big Spender", 15, Tier::Bronze),
    meta(53, "Real Estate Mogul", 15, Tier::Bronze),
    meta(54, "Leonida Royalty", 15, Tier::Bronze),
    meta(1000, "Vice Legend", 0, Tier::Mythic),
];

fn lookup_meta(id: u32) -> Option<&'static CatalogMeta> {
    CATALOG.iter().find(|m| m.id == id)
}

#[derive(Default)]
struct Store {
    title_id: String,
    json_path: Option<PathBuf>,
    txt_path: Option<PathBuf>,
    seeded_quiet_import: bool,
    quiet_until: Option<Instant>,
    entries: BTreeMap<u32, Entry>,
    toasts: VecDeque<UnlockToast>,
    generation: u64,
}

static STATE: OnceLock<Mutex<Store>> = OnceLock::new();
static SAVE_WORKER: OnceLock<Option<SaveWorker>> = OnceLock::new();
static HAS_TOAST: AtomicBool = AtomicBool::new(false);
static ENABLED: AtomicBool = AtomicBool::new(true);

fn state() -> &'static Mutex<Store> {
    STATE.get_or_init(|| Mutex::new(Store::default()))
}

fn unix_now() -> u64 {
    SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |d| d.as_secs())
}

pub(super) fn init(data_dir: &Path, title_id: u32) {
    let tid = format!("{title_id:08X}");
    let dir = data_dir.join(&tid);
    let json_path = dir.join("achievements.json");
    let txt_path = dir.join("achievements.txt");

    let mut store = Store {
        title_id: tid,
        json_path: Some(json_path.clone()),
        txt_path: Some(txt_path.clone()),
        ..Store::default()
    };

    if let Ok(bytes) = std::fs::read(&json_path) {
        if let Ok(text) = std::str::from_utf8(&bytes) {
            store.seeded_quiet_import = text.contains("\"seeded_quiet_import\": true") || text.contains("\"seeded_quiet_import\":true");
            for (id, entry) in parse_store_entries(text) {
                store.merge_entry(id, entry.percent, entry.unlocked_at, entry.imported);
            }
        }
    }
    if let Ok(text) = std::fs::read_to_string(&txt_path) {
        for (id, pct) in parse_achievements_txt(&text) {
            store.merge_entry(id, pct, None, true);
        }
    }
    if !store.seeded_quiet_import {
        store.quiet_until = Some(Instant::now() + QUIET_IMPORT_WINDOW);
    }

    tracing::info!(
        title = %store.title_id,
        tracked = store.entries.len(),
        quiet_import = store.quiet_until.is_some(),
        "achievements: offline tracker ready"
    );
    let mut guard = state().lock().unwrap_or_else(PoisonError::into_inner);
    store.generation = guard.generation;
    *guard = store;
}

impl Store {
    fn merge_entry(&mut self, id: u32, percent: u8, unlocked_at: Option<u64>, imported: bool) -> bool {
        if id == 0 || id > MAX_ACHIEVEMENT_ID {
            return false;
        }
        let pct = percent.min(100);
        let entry = self.entries.entry(id).or_default();
        let mut changed = false;
        if pct > entry.percent {
            entry.percent = pct;
            changed = true;
        }
        if entry.percent == 100 && entry.unlocked_at.is_none() && unlocked_at.is_some() {
            entry.unlocked_at = unlocked_at;
            changed = true;
        }
        if pct == 100 && !imported && entry.imported {
            entry.imported = false;
            changed = true;
        }
        changed
    }

    fn maybe_award_platinum(&mut self, now_ts: u64, quiet: bool) -> bool {
        if self.entries.get(&PLATINUM_ID).is_some_and(|e| e.percent == 100) {
            return false;
        }
        let all_done = (1..=BASE_COUNT).all(|id| self.entries.get(&id).is_some_and(|e| e.percent == 100));
        if !all_done {
            return false;
        }
        self.entries.insert(PLATINUM_ID, Entry { percent: 100, unlocked_at: Some(now_ts), imported: quiet });
        if !quiet {
            if let Some(m) = lookup_meta(PLATINUM_ID) {
                self.push_toast(UnlockToast { id: m.id, title: m.title, gamerscore: m.gamerscore, tier: m.tier });
            }
        }
        true
    }

    fn push_toast(&mut self, toast: UnlockToast) {
        if self.toasts.len() >= MAX_PENDING_TOASTS {
            self.toasts.pop_front();
        }
        self.toasts.push_back(toast);
        HAS_TOAST.store(true, Ordering::Release);
        crate::panels::notify_toast();
    }

    fn apply_updates(&mut self, updates: &[(u32, u8)], now: Instant, now_ts: u64) -> bool {
        let quiet = self.quiet_until.is_some_and(|until| now < until);
        if !quiet && self.quiet_until.take().is_some() {
            self.seeded_quiet_import = true;
        }
        let mut dirty = false;
        for &(id, pct) in updates {
            let was_done = self.entries.get(&id).is_some_and(|e| e.percent == 100);
            let clamped = pct.min(100);
            let ts = (clamped == 100).then_some(now_ts);
            if self.merge_entry(id, clamped, ts, quiet) {
                dirty = true;
            }
            if !was_done && clamped == 100 {
                tracing::info!(id, quiet, "achievements: unlocked");
                if !quiet {
                    if let Some(m) = lookup_meta(id) {
                        self.push_toast(UnlockToast { id: m.id, title: m.title, gamerscore: m.gamerscore, tier: m.tier });
                    }
                }
            }
        }
        if self.maybe_award_platinum(now_ts, quiet) {
            dirty = true;
        }
        if dirty {
            self.generation = self.generation.saturating_add(1);
        }
        dirty
    }

    fn serialize_json(&self) -> String {
        let mut out = String::from("{\n  \"schema\": 1,\n");
        out.push_str(&format!("  \"title_id\": \"{}\",\n", self.title_id));
        out.push_str(&format!("  \"seeded_quiet_import\": {},\n", self.seeded_quiet_import));
        out.push_str("  \"entries\": {\n");
        let len = self.entries.len();
        for (i, (id, e)) in self.entries.iter().enumerate() {
            let ts = e.unlocked_at.map_or_else(|| "null".to_owned(), |v| v.to_string());
            let comma = if i + 1 < len { "," } else { "" };
            out.push_str(&format!(
                "    \"{id}\": {{\"percent\": {}, \"unlocked_at\": {ts}, \"imported\": {}}}{comma}\n",
                e.percent, e.imported
            ));
        }
        out.push_str("  }\n}\n");
        out
    }

    fn serialize_txt(&self) -> String {
        let mut out = String::new();
        for (id, e) in &self.entries {
            out.push_str(&format!("{id}\t{}\n", e.percent));
        }
        out
    }
}

pub fn is_achievements_update_url(url: &str) -> bool {
    if url.len() < 50 || url.contains('?') || url.contains('#') {
        return false;
    }
    let Some(rest) = url.get(..8).filter(|h| h.eq_ignore_ascii_case("https://")).and_then(|_| url.get(8..)) else {
        return false;
    };
    let Some((authority, path)) = rest.split_once('/') else {
        return false;
    };
    if !(authority.eq_ignore_ascii_case("achievements.xboxlive.com")
        || authority.eq_ignore_ascii_case("achievements.xboxlive.com:443"))
    {
        return false;
    }
    let mut parts = path.split('/');
    let valid_seg = |s: &str| !s.is_empty() && s != "." && s != ".." && s.bytes().all(|b| b.is_ascii_graphic() && b != b'\\' && b != b'?');
    matches!(
        (parts.next(), parts.next(), parts.next(), parts.next(), parts.next(), parts.next()),
        (Some("users"), Some(u), Some("achievements"), Some(scid), Some("update"), None) if valid_seg(u) && valid_seg(scid)
    )
}

/// Parses XSAPI `progressUpdate` JSON bodies without external dependencies.
pub fn parse_progress_update(body: &[u8]) -> Option<Vec<(u32, u8)>> {
    if body.is_empty() || body.len() > MAX_PAYLOAD_BYTES {
        return None;
    }
    let text = std::str::from_utf8(body).ok()?;
    if !text.contains("\"progressUpdate\"") {
        return None;
    }
    let ach_key = text.find("\"achievements\"")?;
    let arr_start = text[ach_key..].find('[')? + ach_key + 1;
    let arr_end = find_matching_bracket(&text[arr_start..], b'[', b']')? + arr_start;
    let arr = &text[arr_start..arr_end];

    let mut out = Vec::new();
    let mut pos = 0usize;
    while let Some(rel_open) = arr[pos..].find('{') {
        let obj_start = pos + rel_open + 1;
        let Some(rel_close) = find_matching_bracket(&arr[obj_start..], b'{', b'}') else {
            break;
        };
        let obj = &arr[obj_start..obj_start + rel_close];
        if let (Some(id), Some(pct)) = (extract_id(obj, "id"), extract_percent(obj, "percentComplete")) {
            if id > 0 && id <= MAX_ACHIEVEMENT_ID {
                out.push((id, pct));
            }
        }
        pos = obj_start + rel_close + 1;
    }
    Some(out)
}

fn find_matching_bracket(s: &str, open: u8, close: u8) -> Option<usize> {
    let mut depth = 1usize;
    let mut in_str = false;
    let mut esc = false;
    for (i, b) in s.bytes().enumerate() {
        if in_str {
            if esc {
                esc = false;
            } else if b == b'\\' {
                esc = true;
            } else if b == b'"' {
                in_str = false;
            }
            continue;
        }
        if b == b'"' {
            in_str = true;
        } else if b == open {
            depth += 1;
        } else if b == close {
            depth -= 1;
            if depth == 0 {
                return Some(i);
            }
        }
    }
    None
}

fn find_json_field_value<'a>(obj: &'a str, key: &str) -> Option<&'a str> {
    let needle = format!("\"{key}\"");
    let key_pos = obj.find(&needle)?;
    let after_key = obj[key_pos + needle.len()..].trim_start();
    let after_colon = after_key.strip_prefix(':')?.trim_start();
    Some(after_colon)
}

fn extract_id(obj: &str, key: &str) -> Option<u32> {
    let val = find_json_field_value(obj, key)?;
    if let Some(rest) = val.strip_prefix('"') {
        let end = rest.find('"')?;
        let s = &rest[..end];
        return s.bytes().all(|b| b.is_ascii_digit()).then(|| s.parse().ok()).flatten();
    }
    let digits: String = val.chars().take_while(|c| c.is_ascii_digit()).collect();
    digits.parse().ok()
}

fn extract_percent(obj: &str, key: &str) -> Option<u8> {
    let val = find_json_field_value(obj, key)?;
    let num: String = val.chars().take_while(|c| c.is_ascii_digit() || *c == '.' || *c == '-').collect();
    let f: f64 = num.parse().ok()?;
    if !f.is_finite() || f <= 0.0 {
        Some(0)
    } else if f >= 100.0 {
        Some(100)
    } else {
        Some(f.floor() as u8)
    }
}

fn parse_achievements_txt(text: &str) -> BTreeMap<u32, u8> {
    let mut out = BTreeMap::new();
    for raw in text.lines() {
        let line = raw.trim_start_matches('\u{feff}').trim();
        if line.is_empty() || line.starts_with('#') {
            continue;
        }
        let mut parts = line.split_whitespace();
        let (Some(a), Some(b)) = (parts.next(), parts.next()) else { continue };
        let (Ok(id), Ok(pct)) = (a.parse::<u32>(), b.parse::<u32>()) else { continue };
        if id > 0 && id <= MAX_ACHIEVEMENT_ID {
            let clamped = pct.min(100) as u8;
            out.entry(id).and_modify(|e: &mut u8| *e = (*e).max(clamped)).or_insert(clamped);
        }
    }
    out
}

fn parse_store_entries(text: &str) -> Vec<(u32, Entry)> {
    let Some(ek) = text.find("\"entries\"") else { return Vec::new() };
    let Some(open_rel) = text[ek..].find('{') else { return Vec::new() };
    let start = ek + open_rel + 1;
    let Some(end_rel) = find_matching_bracket(&text[start..], b'{', b'}') else { return Vec::new() };
    let body = &text[start..start + end_rel];
    let mut out = Vec::new();
    let mut pos = 0;
    while let Some(q1_rel) = body[pos..].find('"') {
        let k_start = pos + q1_rel + 1;
        let Some(q2_rel) = body[k_start..].find('"') else { break };
        let key_str = &body[k_start..k_start + q2_rel];
        let after = k_start + q2_rel + 1;
        let Some(obj_open_rel) = body[after..].find('{') else { break };
        let obj_start = after + obj_open_rel + 1;
        let Some(obj_close_rel) = find_matching_bracket(&body[obj_start..], b'{', b'}') else { break };
        let obj = &body[obj_start..obj_start + obj_close_rel];
        if let Ok(id) = key_str.parse::<u32>() {
            let percent = extract_percent(obj, "percent").unwrap_or(0);
            let unlocked_at = find_json_field_value(obj, "unlocked_at").and_then(|v| {
                if v.starts_with("null") {
                    None
                } else {
                    let s: String = v.chars().take_while(|c| c.is_ascii_digit()).collect();
                    s.parse::<u64>().ok()
                }
            });
            let imported = find_json_field_value(obj, "imported").is_some_and(|v| v.starts_with("true"));
            out.push((id, Entry { percent, unlocked_at, imported }));
        }
        pos = obj_start + obj_close_rel + 1;
    }
    out
}

struct SaveSnapshot {
    generation: u64,
    json_path: PathBuf,
    txt_path: PathBuf,
    json: String,
    txt: String,
}

#[derive(Default)]
struct SaveQueue {
    pending: Option<SaveSnapshot>,
    queued_generation: u64,
    #[cfg(test)]
    in_flight: bool,
    #[cfg(test)]
    shutdown: bool,
}

struct SaveWorker {
    state: Arc<(Mutex<SaveQueue>, Condvar)>,
    #[cfg(test)]
    handle: Mutex<Option<std::thread::JoinHandle<()>>>,
}

impl SaveWorker {
    fn spawn() -> Option<Self> {
        let state = Arc::new((Mutex::new(SaveQueue::default()), Condvar::new()));
        let worker_state = Arc::clone(&state);
        match std::thread::Builder::new().name("ditto-ach-save".into()).spawn(move || {
            Self::worker_loop(worker_state);
        }) {
            Ok(_handle) => Some(Self {
                state,
                #[cfg(test)]
                handle: Mutex::new(Some(_handle)),
            }),
            Err(err) => {
                tracing::warn!(error = %err, "achievements: failed to spawn save worker thread");
                None
            }
        }
    }

    fn enqueue(&self, snapshot: SaveSnapshot) -> bool {
        let (lock, cvar) = &*self.state;
        let mut queue = lock.lock().unwrap_or_else(PoisonError::into_inner);
        if snapshot.generation <= queue.queued_generation {
            return false;
        }
        queue.queued_generation = snapshot.generation;
        queue.pending = Some(snapshot);
        cvar.notify_all();
        true
    }

    fn worker_loop(state: Arc<(Mutex<SaveQueue>, Condvar)>) {
        let (lock, cvar) = &*state;
        loop {
            let snapshot = {
                let mut queue = lock.lock().unwrap_or_else(PoisonError::into_inner);
                loop {
                    if let Some(snap) = queue.pending.take() {
                        #[cfg(test)]
                        {
                            queue.in_flight = true;
                        }
                        break snap;
                    }
                    #[cfg(test)]
                    if queue.shutdown {
                        return;
                    }
                    queue = cvar.wait(queue).unwrap_or_else(PoisonError::into_inner);
                }
            };

            persist_snapshot(&snapshot);

            #[cfg(test)]
            {
                let mut queue = lock.lock().unwrap_or_else(PoisonError::into_inner);
                queue.in_flight = false;
                if queue.pending.is_none() {
                    cvar.notify_all();
                }
            }
        }
    }

    #[cfg(test)]
    fn flush(&self) {
        let (lock, cvar) = &*self.state;
        let mut queue = lock.lock().unwrap_or_else(PoisonError::into_inner);
        while queue.pending.is_some() || queue.in_flight {
            queue = cvar.wait(queue).unwrap_or_else(PoisonError::into_inner);
        }
    }
}

#[cfg(test)]
impl Drop for SaveWorker {
    fn drop(&mut self) {
        let (lock, cvar) = &*self.state;
        {
            let mut queue = lock.lock().unwrap_or_else(PoisonError::into_inner);
            queue.shutdown = true;
            cvar.notify_all();
        }
        if let Some(handle) = self.handle.lock().unwrap_or_else(PoisonError::into_inner).take() {
            let _ = handle.join();
        }
    }
}

fn save_worker() -> Option<&'static SaveWorker> {
    SAVE_WORKER.get_or_init(SaveWorker::spawn).as_ref()
}

fn temp_path_for(path: &Path) -> PathBuf {
    let mut tmp: OsString = path.as_os_str().to_os_string();
    tmp.push(".tmp");
    PathBuf::from(tmp)
}

fn write_atomic(path: &Path, content: &str) -> std::io::Result<()> {
    if let Some(parent) = path.parent().filter(|p| !p.as_os_str().is_empty()) {
        std::fs::create_dir_all(parent)?;
    }
    let tmp = temp_path_for(path);
    if let Err(err) = std::fs::write(&tmp, content) {
        let _ = std::fs::remove_file(&tmp);
        return Err(err);
    }
    if let Err(err) = std::fs::rename(&tmp, path) {
        let _ = std::fs::remove_file(&tmp);
        return Err(err);
    }
    Ok(())
}

fn persist_snapshot(snapshot: &SaveSnapshot) {
    if let Err(err) = write_atomic(&snapshot.json_path, &snapshot.json) {
        tracing::warn!(
            path = %snapshot.json_path.display(),
            generation = snapshot.generation,
            error = %err,
            "achievements: failed to persist json store"
        );
    }
    if let Err(err) = write_atomic(&snapshot.txt_path, &snapshot.txt) {
        tracing::warn!(
            path = %snapshot.txt_path.display(),
            generation = snapshot.generation,
            error = %err,
            "achievements: failed to persist txt mirror"
        );
    }
}

/// Read-only hook invoked by `system/user.rs::token_async`. Never blocks the game thread on disk I/O.
pub(super) fn on_token_request(method: &str, url: &str, body: &[u8]) {
    if !ENABLED.load(Ordering::Acquire) || !method.eq_ignore_ascii_case("POST") || !is_achievements_update_url(url) {
        return;
    }
    let Some(updates) = parse_progress_update(body) else {
        return;
    };
    if updates.is_empty() {
        return;
    }
    let snapshot = {
        let mut guard = state().lock().unwrap_or_else(PoisonError::into_inner);
        let dirty = guard.apply_updates(&updates, Instant::now(), unix_now());
        if !dirty {
            return;
        }
        let Some(json_path) = guard.json_path.clone() else { return };
        let Some(txt_path) = guard.txt_path.clone() else { return };
        SaveSnapshot {
            generation: guard.generation,
            json_path,
            txt_path,
            json: guard.serialize_json(),
            txt: guard.serialize_txt(),
        }
    };
    if let Some(worker) = save_worker() {
        worker.enqueue(snapshot);
    }
}

/// Drains the next pending achievement unlock toast for the in-game overlay panel.
pub(crate) fn poll_toast() -> Option<UnlockToast> {
    if !HAS_TOAST.load(Ordering::Acquire) {
        return None;
    }
    let mut guard = state().lock().unwrap_or_else(PoisonError::into_inner);
    let next = guard.toasts.pop_front();
    if guard.toasts.is_empty() {
        HAS_TOAST.store(false, Ordering::Release);
    }
    next
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn url_gate_matches_only_xbox_achievements_update() {
        assert!(is_achievements_update_url("https://achievements.xboxlive.com/users/xuid(123)/achievements/00000000-0000-0000-0000-000000000000/update"));
        assert!(is_achievements_update_url("HTTPS://ACHIEVEMENTS.XBOXLIVE.COM:443/users/me/achievements/abcd-ef01/update"));
        assert!(!is_achievements_update_url("https://achievements.xboxlive.com/users/me/achievements/abcd/update?x=1"));
        assert!(!is_achievements_update_url("https://example.com/users/me/achievements/abcd/update"));
    }

    #[test]
    fn parser_reads_string_and_numeric_ids_and_floors_percent() {
        let body = br#"{"action":"progressUpdate","achievements":[{"id":"1","percentComplete":100},{"id":14,"percentComplete":99.8},{"id":"0","percentComplete":50}]}"#;
        let parsed = parse_progress_update(body).unwrap();
        assert_eq!(parsed, vec![(1, 100), (14, 99)]);
    }

    #[test]
    fn monotonic_merge_quiet_window_and_platinum_award() {
        let mut s = Store {
            title_id: "7952987A".into(),
            quiet_until: Some(Instant::now() + Duration::from_secs(60)),
            ..Store::default()
        };
        let all: Vec<(u32, u8)> = (1..=BASE_COUNT).map(|i| (i, 100)).collect();
        assert!(s.apply_updates(&all, Instant::now(), 1000));
        assert_eq!(s.entries.get(&PLATINUM_ID).unwrap().percent, 100);
        assert!(s.toasts.is_empty(), "quiet window suppresses retro-import toasts");

        // Regression never downgrades progress.
        assert!(!s.apply_updates(&[(1, 20)], Instant::now(), 1001));
        assert_eq!(s.entries.get(&1).unwrap().percent, 100);

        // Live unlock after quiet window emits toast.
        let mut live = Store { title_id: "7952987A".into(), seeded_quiet_import: true, ..Store::default() };
        assert!(live.apply_updates(&[(1, 100)], Instant::now(), 2000));
        assert_eq!(live.toasts.len(), 1);
        assert_eq!(live.toasts[0].id, 1);
    }

    struct TempTestDir(PathBuf);

    impl TempTestDir {
        fn new(label: &str) -> Self {
            static COUNTER: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
            let seq = COUNTER.fetch_add(1, Ordering::Relaxed);
            let dir = std::env::temp_dir().join(format!("ditto-ach-test-{label}-{}-{seq}", std::process::id()));
            let _ = std::fs::remove_dir_all(&dir);
            std::fs::create_dir_all(&dir).expect("create temp test dir");
            Self(dir)
        }

        fn path(&self) -> &Path {
            &self.0
        }
    }

    impl Drop for TempTestDir {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    fn snapshot_from_store(store: &Store, json_path: &Path, txt_path: &Path) -> SaveSnapshot {
        SaveSnapshot {
            generation: store.generation,
            json_path: json_path.to_path_buf(),
            txt_path: txt_path.to_path_buf(),
            json: store.serialize_json(),
            txt: store.serialize_txt(),
        }
    }

    #[test]
    fn temp_paths_are_distinct_for_json_and_txt() {
        let tmp_dir = TempTestDir::new("distinct-tmp");
        let json_path = tmp_dir.path().join("achievements.json");
        let txt_path = tmp_dir.path().join("achievements.txt");

        let json_tmp = temp_path_for(&json_path);
        let txt_tmp = temp_path_for(&txt_path);
        assert_ne!(json_tmp, txt_tmp);
        assert_eq!(json_tmp.file_name().and_then(|s| s.to_str()), Some("achievements.json.tmp"));
        assert_eq!(txt_tmp.file_name().and_then(|s| s.to_str()), Some("achievements.txt.tmp"));

        write_atomic(&json_path, "{\"schema\": 1}\n").expect("write json");
        write_atomic(&txt_path, "1\t100\n").expect("write txt");
        assert!(!json_tmp.exists());
        assert!(!txt_tmp.exists());
        assert_eq!(std::fs::read_to_string(&json_path).unwrap(), "{\"schema\": 1}\n");
        assert_eq!(std::fs::read_to_string(&txt_path).unwrap(), "1\t100\n");

        // Failed rename cleans up stale temp file.
        let blocked_target = tmp_dir.path().join("blocked-dir");
        std::fs::create_dir_all(blocked_target.join("nested")).expect("create blocking dir");
        assert!(write_atomic(&blocked_target, "data").is_err());
        assert!(!temp_path_for(&blocked_target).exists());
    }

    #[test]
    fn save_worker_coalesces_monotonic_burst() {
        let tmp_dir = TempTestDir::new("burst");
        let json_path = tmp_dir.path().join("achievements.json");
        let txt_path = tmp_dir.path().join("achievements.txt");
        let worker = SaveWorker::spawn().expect("spawn worker");

        let mut store = Store {
            title_id: "7952987A".into(),
            seeded_quiet_import: true,
            ..Store::default()
        };
        let now = Instant::now();
        for id in 1..=20 {
            assert!(store.apply_updates(&[(id, 100)], now, 1_700_000_000 + u64::from(id)));
            assert!(worker.enqueue(snapshot_from_store(&store, &json_path, &txt_path)));
        }
        worker.flush();

        let json = std::fs::read_to_string(&json_path).expect("read json");
        let txt = std::fs::read_to_string(&txt_path).expect("read txt");
        assert!(!temp_path_for(&json_path).exists());
        assert!(!temp_path_for(&txt_path).exists());

        let parsed_json: BTreeMap<u32, Entry> = parse_store_entries(&json).into_iter().collect();
        let parsed_txt = parse_achievements_txt(&txt);
        assert_eq!(parsed_json.len(), 20);
        assert_eq!(parsed_txt.len(), 20);
        for id in 1..=20 {
            let entry = parsed_json.get(&id).expect("entry present");
            assert_eq!(entry.percent, 100);
            assert_eq!(entry.unlocked_at, Some(1_700_000_000 + u64::from(id)));
            assert!(!entry.imported);
            assert_eq!(parsed_txt.get(&id), Some(&100));
        }
    }

    #[test]
    fn save_worker_rejects_out_of_order_generations() {
        let tmp_dir = TempTestDir::new("out-of-order");
        let json_path = tmp_dir.path().join("achievements.json");
        let txt_path = tmp_dir.path().join("achievements.txt");
        let worker = SaveWorker::spawn().expect("spawn worker");

        let mut store = Store {
            title_id: "7952987A".into(),
            seeded_quiet_import: true,
            ..Store::default()
        };
        let now = Instant::now();
        assert!(store.apply_updates(&[(1, 100)], now, 1001));
        let older = snapshot_from_store(&store, &json_path, &txt_path);
        assert!(store.apply_updates(&[(2, 100)], now, 1002));
        let newer = snapshot_from_store(&store, &json_path, &txt_path);
        let duplicate_newer = snapshot_from_store(&store, &json_path, &txt_path);

        assert!(worker.enqueue(newer));
        assert!(!worker.enqueue(older), "stale generation must be rejected");
        assert!(!worker.enqueue(duplicate_newer), "duplicate generation must be rejected");
        worker.flush();

        let json = std::fs::read_to_string(&json_path).expect("read json");
        let txt = std::fs::read_to_string(&txt_path).expect("read txt");
        let parsed_json: BTreeMap<u32, Entry> = parse_store_entries(&json).into_iter().collect();
        let parsed_txt = parse_achievements_txt(&txt);

        assert_eq!(parsed_json.len(), 2);
        assert_eq!(parsed_json.get(&1).and_then(|e| e.unlocked_at), Some(1001));
        assert_eq!(parsed_json.get(&2).and_then(|e| e.unlocked_at), Some(1002));
        assert_eq!(parsed_txt.get(&1), Some(&100));
        assert_eq!(parsed_txt.get(&2), Some(&100));
    }

    #[test]
    fn init_reloads_persisted_store_with_timestamps() {
        let tmp_dir = TempTestDir::new("init-reload");
        let title_id: u32 = 0x7952_987A;
        let title_dir = tmp_dir.path().join(format!("{title_id:08X}"));
        let json_path = title_dir.join("achievements.json");
        let txt_path = title_dir.join("achievements.txt");
        let worker = SaveWorker::spawn().expect("spawn worker");

        let mut store = Store {
            title_id: format!("{title_id:08X}"),
            seeded_quiet_import: true,
            ..Store::default()
        };
        let now = Instant::now();
        assert!(store.apply_updates(&[(1, 100), (2, 50)], now, 1_710_000_001));
        assert!(worker.enqueue(snapshot_from_store(&store, &json_path, &txt_path)));
        assert!(store.apply_updates(&[(2, 100), (3, 100)], now, 1_710_000_042));
        assert!(worker.enqueue(snapshot_from_store(&store, &json_path, &txt_path)));
        worker.flush();

        init(tmp_dir.path(), title_id);

        let guard = state().lock().unwrap_or_else(PoisonError::into_inner);
        assert!(guard.seeded_quiet_import);
        assert!(guard.quiet_until.is_none());
        assert_eq!(guard.entries.get(&1), Some(&Entry { percent: 100, unlocked_at: Some(1_710_000_001), imported: false }));
        assert_eq!(guard.entries.get(&2), Some(&Entry { percent: 100, unlocked_at: Some(1_710_000_042), imported: false }));
        assert_eq!(guard.entries.get(&3), Some(&Entry { percent: 100, unlocked_at: Some(1_710_000_042), imported: false }));
    }
}
