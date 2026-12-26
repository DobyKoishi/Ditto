//! The card's side of the files' textures (`docs/PC_RENDER.md`, "The files' textures"): memory for them, the textures ([`Tex`]), room in which the
//! processor lays their rows out ([`Card::lay`]), and the queue that copies those ([`Worker`]).
//!
//! Nobody writes to such a texture once it can be seen. So it lies in the layout COMMON for good: the copying queue writes it there and every
//! program reads it there, without a barrier. Its memory is a stretch of a heap, in steps of 4 KiB for small textures and of 64 KiB for all
//! others. A stretch is looked for from the first heap on, so that the last ones run empty and can go. When much of the heaps is free and none is
//! empty, the textures of the emptiest move into the others ([`Card::choose`]): a texture is the same one wherever it lies ([`Tex`], [`Made`]).

use std::collections::{BTreeMap, HashMap, VecDeque};
use std::mem::ManuallyDrop;
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, AtomicUsize, Ordering::Relaxed};
use std::sync::{Arc, Condvar, Mutex, MutexGuard, Weak};
use std::time::{Duration, Instant};

use larp_formats::texture::Layout;
use windows::Win32::Foundation::HANDLE;
use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::*;
use windows::Win32::Graphics::Dxgi::{CreateDXGIFactory2, DXGI_CREATE_FACTORY_FLAGS, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, DXGI_QUERY_VIDEO_MEMORY_INFO, IDXGIAdapter3, IDXGIFactory4};
use windows::Win32::System::Threading::{CreateEventW, SetEvent, WaitForMultipleObjects};
use windows::core::Interface;

use super::decode::{self, family, members, pc_format, typeless};
use super::files_tiles::{self as tiles, Key, Read, Rows};
use super::slow::{self, On};
use super::space::buffer_desc;
use crate::d3d::err;

/// Steps in which memory is dealt out: to textures whose finest level is small, and to all others.
const STEP: [u64; 2] = [4 << 10, 64 << 10];
/// Bytes of a heap for either. (A larger texture gets one of its own size.)
const HEAP: [u64; 2] = [4 << 20, 32 << 20];
/// A heap with nothing in it stays so long.
const KEPT: Duration = Duration::from_secs(2);
/// Textures that move at a time, and their bytes; the same when the card is short of memory.
const MOVES: [(usize, u64); 2] = [(48, 8 << 20), (256, 48 << 20)];
/// A heap that is not empty after so long is used again, and left alone for a while.
const STUBBORN: Duration = Duration::from_secs(3);
const REST: Duration = Duration::from_secs(20);
/// The card is short of memory when Windows lets us have less than so much more.
const SHORT: u64 = 1536 << 20;
/// Rows are laid out in buffers of so many bytes, of which there are so many while the card is busy with some.
const CHUNK: u64 = 16 << 20;
const CHUNKS: usize = 8;
/// Buffers for rows that nobody has used for a while go, but for these.
const CHUNKS_KEPT: usize = 2;
/// Bytes of rows the card gets in one go.
const AT_ONCE: u64 = 64 << 20;
/// Cap in-flight upload lists so drivers slow with many tiny lists coalesce queued textures instead of stalling.
const FLYING: usize = 3;
/// Where the card wants a level's rows to begin.
const PLACEMENT: u64 = D3D12_TEXTURE_DATA_PLACEMENT_ALIGNMENT as u64;
const PITCH: u32 = D3D12_TEXTURE_DATA_PITCH_ALIGNMENT;
/// How long the worker sleeps when there is nothing to do, and how often it tidies up.
const NAP: Duration = Duration::from_millis(100);
const TIDY: Duration = Duration::from_millis(250);

/// Target number of pre-allocated spare heaps kept ready per heap kind.
const SPARE_TARGET: usize = 1;
/// Two-level segregated fit (TLSF) bin geometry for `Stretches`: 64 power-of-two first-level classes x 4 linear second-level bins.
const FL_COUNT: usize = 64;
const SL_BITS: u32 = 2;
const SL_COUNT: usize = 1 << SL_BITS;
const TOTAL_BINS: usize = FL_COUNT * SL_COUNT;
const NO_NODE: u32 = u32::MAX;

fn lock<T>(m: &Mutex<T>) -> MutexGuard<'_, T> {
    m.lock().unwrap_or_else(|e| e.into_inner())
}

#[derive(Clone, Copy)]
struct FreeNode {
    at: u64,
    len: u64,
    bin: u16,
    prev: u32,
    next: u32,
}

/// What nobody has of a heap, in stretches that do not touch.
///
/// Uses a two-level segregated fit (TLSF) binned free-list with bitmask lookup for O(1) allocation, splitting, and coalescing, while keeping
/// `free` (address-ordered map) for neighbor lookup and inspection.
struct Stretches {
    free: BTreeMap<u64, u64>,
    longest: u64,
    fl_bitmap: u64,
    sl_bitmap: [u8; FL_COUNT],
    heads: [u32; TOTAL_BINS],
    nodes: Vec<FreeNode>,
    free_slots: Vec<u32>,
    by_at: HashMap<u64, u32>,
}

impl Default for Stretches {
    fn default() -> Self {
        Self {
            free: BTreeMap::new(),
            longest: 0,
            fl_bitmap: 0,
            sl_bitmap: [0; FL_COUNT],
            heads: [NO_NODE; TOTAL_BINS],
            nodes: Vec::new(),
            free_slots: Vec::new(),
            by_at: HashMap::new(),
        }
    }
}

impl Stretches {
    fn of(bytes: u64) -> Stretches {
        let mut s = Stretches::default();
        if bytes > 0 {
            s.insert_span(0, bytes);
            s.longest = bytes;
        }
        s
    }

    #[inline]
    fn bin(len: u64) -> (usize, usize) {
        debug_assert!(len > 0);
        let fl = len.ilog2() as usize;
        let sl = if fl < SL_BITS as usize { (len - (1u64 << fl)) as usize } else { ((len >> (fl - SL_BITS as usize)) & (SL_COUNT as u64 - 1)) as usize };
        (fl, sl)
    }

    #[inline]
    fn bin_min(fl: usize, sl: usize) -> u64 {
        if fl < SL_BITS as usize { (1u64 << fl) + sl as u64 } else { ((SL_COUNT as u64) + sl as u64) << (fl - SL_BITS as usize) }
    }

    #[inline]
    fn bin_index(fl: usize, sl: usize) -> usize {
        fl * SL_COUNT + sl
    }

    fn insert_span(&mut self, at: u64, len: u64) {
        debug_assert!(len > 0);
        let (fl, sl) = Self::bin(len);
        let bin = Self::bin_index(fl, sl);
        let old_head = self.heads[bin];
        let node = FreeNode { at, len, bin: bin as u16, prev: NO_NODE, next: old_head };
        let idx = if let Some(slot) = self.free_slots.pop() {
            self.nodes[slot as usize] = node;
            slot
        } else {
            let slot = self.nodes.len() as u32;
            self.nodes.push(node);
            slot
        };
        if old_head != NO_NODE {
            self.nodes[old_head as usize].prev = idx;
        }
        self.heads[bin] = idx;
        self.sl_bitmap[fl] |= 1u8 << sl;
        self.fl_bitmap |= 1u64 << fl;
        self.free.insert(at, len);
        self.by_at.insert(at, idx);
    }

    fn unlink_idx(&mut self, idx: u32) -> (u64, u64) {
        let node = self.nodes[idx as usize];
        let bin = node.bin as usize;
        if node.prev != NO_NODE {
            self.nodes[node.prev as usize].next = node.next;
        } else {
            self.heads[bin] = node.next;
        }
        if node.next != NO_NODE {
            self.nodes[node.next as usize].prev = node.prev;
        }
        if self.heads[bin] == NO_NODE {
            let fl = bin / SL_COUNT;
            let sl = bin % SL_COUNT;
            self.sl_bitmap[fl] &= !(1u8 << sl);
            if self.sl_bitmap[fl] == 0 {
                self.fl_bitmap &= !(1u64 << fl);
            }
        }
        self.free_slots.push(idx);
        self.free.remove(&node.at);
        self.by_at.remove(&node.at);
        (node.at, node.len)
    }

    fn remove_at(&mut self, at: u64) {
        if let Some(idx) = self.by_at.get(&at).copied() {
            self.unlink_idx(idx);
        }
    }

    /// Recomputes `longest` from the single highest non-empty bin in O(1) bin lookup.
    fn recompute_longest(&mut self) {
        if self.fl_bitmap == 0 {
            self.longest = 0;
            return;
        }
        let max_fl = 63 - self.fl_bitmap.leading_zeros() as usize;
        let max_sl = 7 - self.sl_bitmap[max_fl].leading_zeros() as usize;
        let mut idx = self.heads[Self::bin_index(max_fl, max_sl)];
        let mut best = 0u64;
        while idx != NO_NODE {
            let node = self.nodes[idx as usize];
            best = best.max(node.len);
            idx = node.next;
        }
        self.longest = best;
    }

    /// Finds a node index whose span length is at least `bytes`, preferring the smallest fitting size class in O(1) bitmask lookup.
    fn find_fitting(&self, bytes: u64) -> Option<u32> {
        let (fl, sl) = Self::bin(bytes);
        if self.sl_bitmap[fl] & (1u8 << sl) != 0 {
            let bin = Self::bin_index(fl, sl);
            if bytes == Self::bin_min(fl, sl) {
                return Some(self.heads[bin]);
            }
            let mut idx = self.heads[bin];
            let mut best: Option<(u32, u64, u64)> = None;
            while idx != NO_NODE {
                let node = self.nodes[idx as usize];
                if node.len >= bytes && best.is_none_or(|(_, bl, ba)| (node.len, node.at) < (bl, ba)) {
                    best = Some((idx, node.len, node.at));
                    if node.len == bytes {
                        break;
                    }
                }
                idx = node.next;
            }
            if let Some((idx, ..)) = best {
                return Some(idx);
            }
        }
        // Check strictly higher second-level bins in the same first-level class.
        if sl + 1 < SL_COUNT {
            let higher_sl = self.sl_bitmap[fl] & !((1u8 << (sl + 1)) - 1);
            if higher_sl != 0 {
                let next_sl = higher_sl.trailing_zeros() as usize;
                return Some(self.heads[Self::bin_index(fl, next_sl)]);
            }
        }
        // Jump to the lowest non-empty higher first-level class.
        if fl + 1 < FL_COUNT {
            let higher_fl = self.fl_bitmap & (!0u64 << (fl + 1));
            if higher_fl != 0 {
                let next_fl = higher_fl.trailing_zeros() as usize;
                let next_sl = self.sl_bitmap[next_fl].trailing_zeros() as usize;
                return Some(self.heads[Self::bin_index(next_fl, next_sl)]);
            }
        }
        None
    }

    /// The shortest size-class stretch that is long enough, or its beginning.
    fn take(&mut self, bytes: u64) -> Option<u64> {
        if bytes == 0 {
            if self.fl_bitmap == 0 {
                return None;
            }
            let min_fl = self.fl_bitmap.trailing_zeros() as usize;
            let min_sl = self.sl_bitmap[min_fl].trailing_zeros() as usize;
            let idx = self.heads[Self::bin_index(min_fl, min_sl)];
            return Some(self.nodes[idx as usize].at);
        }
        if self.longest < bytes {
            return None;
        }
        let idx = self.find_fitting(bytes)?;
        let (at, len) = self.unlink_idx(idx);
        if len > bytes {
            self.insert_span(at + bytes, len - bytes);
        }
        if len == self.longest {
            self.recompute_longest();
        }
        Some(at)
    }

    fn give(&mut self, at: u64, bytes: u64) {
        if bytes == 0 {
            return;
        }
        let (mut at, mut len) = (at, bytes);
        if let Some((&before, &its)) = self.free.range(..at).next_back()
            && before + its == at
        {
            self.remove_at(before);
            (at, len) = (before, its + len);
        }
        let right = at + len;
        if let Some(&its) = self.free.get(&right) {
            self.remove_at(right);
            len += its;
        }
        self.insert_span(at, len);
        self.longest = self.longest.max(len);
    }
}

struct SpareState<H> {
    spares: [Vec<H>; 2],
    wanted: [bool; 2],
    stop: bool,
}

/// Background spare heap replenisher so `ID3D12Device::CreateHeap` stays off the texture-making hot path.
///
/// Generic over heap type `H` so replenishment coordination, fallback, and shutdown behavior can be verified in headless unit tests.
struct SpareHeaps<H: Send + 'static> {
    shared: Arc<(Mutex<SpareState<H>>, Condvar)>,
    available: Arc<[AtomicUsize; 2]>,
    worker: Option<std::thread::JoinHandle<()>>,
}

impl<H: Send + 'static> SpareHeaps<H> {
    fn new(prewarm: [bool; 2], make: impl Fn(usize) -> Result<H, String> + Send + 'static) -> Self {
        let shared = Arc::new((Mutex::new(SpareState { spares: [Vec::new(), Vec::new()], wanted: prewarm, stop: false }), Condvar::new()));
        let available = Arc::new([AtomicUsize::new(0), AtomicUsize::new(0)]);
        let shared_bg = shared.clone();
        let available_bg = available.clone();
        let worker = std::thread::Builder::new()
            .name("files-card-heaps".to_owned())
            .spawn(move || {
                loop {
                    let kind = {
                        let mut s = lock(&shared_bg.0);
                        loop {
                            if s.stop {
                                return;
                            }
                            if let Some(k) = (0..2).find(|&k| s.wanted[k] && s.spares[k].len() < SPARE_TARGET) {
                                break k;
                            }
                            s = shared_bg.1.wait(s).unwrap_or_else(|e| e.into_inner());
                        }
                    };
                    // Create heap strictly outside the mutex so hot-path take/drop never blocks on driver allocation.
                    let created = make(kind);
                    let discard = {
                        let mut s = lock(&shared_bg.0);
                        match created {
                            Ok(heap) => {
                                if !s.stop && s.wanted[kind] && s.spares[kind].len() < SPARE_TARGET {
                                    s.spares[kind].push(heap);
                                    available_bg[kind].store(s.spares[kind].len(), Relaxed);
                                    None
                                } else {
                                    Some(heap)
                                }
                            }
                            Err(_) => {
                                // Do not busy-loop on allocation failures; wait for the next explicit request.
                                s.wanted[kind] = false;
                                None
                            }
                        }
                    };
                    drop(discard);
                }
            })
            .ok();
        if worker.is_none() {
            lock(&shared.0).wanted = [false, false];
        }
        Self { shared, available, worker }
    }

    #[inline]
    fn has_spare(&self, kind: usize) -> bool {
        self.available[kind].load(Relaxed) > 0
    }

    /// Requests asynchronous replenishment for `kind` if no spare is currently ready.
    fn request(&self, kind: usize) {
        if self.available[kind].load(Relaxed) >= SPARE_TARGET || self.worker.is_none() {
            return;
        }
        let notify = {
            let mut s = lock(&self.shared.0);
            if !s.stop && !s.wanted[kind] && s.spares[kind].len() < SPARE_TARGET {
                s.wanted[kind] = true;
                true
            } else {
                false
            }
        };
        if notify {
            self.shared.1.notify_one();
        }
    }

    /// Pops a pre-allocated spare heap for `kind` if ready, without blocking. Triggers background replenishment when `replenish` is true.
    fn take(&self, kind: usize, replenish: bool) -> Option<H> {
        let (heap, notify) = {
            let mut s = lock(&self.shared.0);
            let heap = s.spares[kind].pop();
            self.available[kind].store(s.spares[kind].len(), Relaxed);
            let want = replenish && self.worker.is_some() && !s.stop;
            s.wanted[kind] = want;
            (heap, want && s.spares[kind].len() < SPARE_TARGET)
        };
        if notify {
            self.shared.1.notify_one();
        }
        heap
    }

    /// Releases cached spare heaps and pauses background replenishment (e.g. under VRAM pressure).
    fn clear(&self) {
        let drained = {
            let mut s = lock(&self.shared.0);
            s.wanted = [false, false];
            let a = std::mem::take(&mut s.spares[0]);
            let b = std::mem::take(&mut s.spares[1]);
            self.available[0].store(0, Relaxed);
            self.available[1].store(0, Relaxed);
            (a, b)
        };
        drop(drained);
    }
}

impl<H: Send + 'static> Drop for SpareHeaps<H> {
    fn drop(&mut self) {
        let drained = {
            let mut s = lock(&self.shared.0);
            s.stop = true;
            s.wanted = [false, false];
            let a = std::mem::take(&mut s.spares[0]);
            let b = std::mem::take(&mut s.spares[1]);
            self.available[0].store(0, Relaxed);
            self.available[1].store(0, Relaxed);
            (a, b)
        };
        self.shared.1.notify_all();
        drop(drained);
        if let Some(handle) = self.worker.take() {
            let _ = handle.join();
        }
    }
}

fn create_heap(device: &ID3D12Device10, size: u64) -> Result<ID3D12Heap, String> {
    let desc = D3D12_HEAP_DESC {
        SizeInBytes: size,
        Properties: D3D12_HEAP_PROPERTIES { Type: D3D12_HEAP_TYPE_DEFAULT, ..Default::default() },
        Flags: D3D12_HEAP_FLAG_ALLOW_ONLY_NON_RT_DS_TEXTURES | D3D12_HEAP_FLAG_CREATE_NOT_ZEROED,
        ..Default::default()
    };
    let mut heap: Option<ID3D12Heap> = None;
    // SAFETY: ID3D12Device::CreateHeap is free-threaded and `desc` lives for the call.
    unsafe { device.CreateHeap(&desc, &mut heap) }.map_err(err("a heap for textures"))?;
    heap.ok_or_else(|| "no heap for textures".to_owned())
}

struct Heap {
    heap: ID3D12Heap,
    bytes: u64,
    used: u64,
    stretches: Stretches,
    /// What lies in it, by where it begins.
    of: BTreeMap<u64, Weak<Tex>>,
    /// Nobody has anything of it since then.
    empty: Option<Instant>,
    /// It is to become empty, since then: nothing new goes into it.
    closing: Option<Instant>,
    /// That came to nothing, then.
    rests: Option<Instant>,
}

/// A stretch of a heap: of which kind and number, where, and how long.
#[derive(Clone, Copy, Debug, PartialEq)]
struct Place {
    kind: usize,
    heap: usize,
    at: u64,
    bytes: u64,
}

/// Where a texture lies. Its memory goes back when the last who holds this lets go: whoever shows the resource, or has it in a list, does.
pub(super) struct Made {
    card: Arc<Card>,
    pub(super) resource: ID3D12Resource,
    place: Place,
}

impl Drop for Made {
    fn drop(&mut self) {
        // (Letting go of many takes a while: the worker does, the resource first.)
        lock(&self.card.graves).push((self.resource.clone(), self.place));
    }
}

enum Stand {
    New,
    There(Arc<Made>),
    /// The card would not.
    Failed,
}

/// A texture of the files' on the card, with the levels from one on.
pub(super) struct Tex {
    me: Weak<Tex>,
    card: Arc<Card>,
    desc: D3D12_RESOURCE_DESC1,
    casts: Vec<DXGI_FORMAT>,
    /// Bytes of its finest level.
    finest: u64,
    /// The file's level that is its first one, the first of the file's that is filled, and how many it has.
    pub(super) base: u32,
    pub(super) held: u32,
    pub(super) levels: u32,
    made: Mutex<Stand>,
    /// Handles that have shown it. (Some do not any more.)
    pub(super) by: Mutex<Vec<u64>>,
}

impl Tex {
    /// For the levels of `key` from `first` on. The card is asked for it when somebody needs it.
    pub(super) fn new(card: &Arc<Card>, key: &Key, layout: &Layout, first: u32) -> Arc<Tex> {
        let l = &layout.desc;
        let held = first.min(l.mips - 1);
        let top = |n: u32| (n >> held).max(1);
        // (Some cards want whole blocks in the first level.)
        let broken = l.block > 1 && (!top(l.width).is_multiple_of(l.block) || !top(l.height).is_multiple_of(l.block));
        let base = if broken && !card.broken_blocks { 0 } else { held };
        let format = pc_format(key[8]);
        let casts = if typeless(format) { Vec::new() } else { members(format).filter(|&m| m != format).map(|m| DXGI_FORMAT(m as i32)).collect() };
        let depth = if tiles::volume(layout) { (l.depth >> base).max(1) } else { l.depth.max(1) };
        let desc = D3D12_RESOURCE_DESC1 {
            Dimension: D3D12_RESOURCE_DIMENSION(key[0] as i32),
            Width: u64::from((l.width >> base).max(1)),
            Height: (l.height >> base).max(1),
            DepthOrArraySize: depth as u16,
            MipLevels: (l.mips - base) as u16,
            Format: DXGI_FORMAT(format as i32),
            SampleDesc: DXGI_SAMPLE_DESC { Count: 1, Quality: 0 },
            Layout: D3D12_TEXTURE_LAYOUT_UNKNOWN,
            ..Default::default()
        };
        let finest = Rows::of(layout, base, 1).bytes();
        Arc::new_cyclic(|me| Tex {
            me: me.clone(),
            card: card.clone(),
            desc,
            casts,
            finest,
            base,
            held,
            levels: l.mips - base,
            made: Mutex::new(Stand::New),
            by: Mutex::default(),
        })
    }

    /// Where it lies now; it is made if it was not. `None`: the card would not.
    pub(super) fn there(&self) -> Option<Arc<Made>> {
        let mut made = lock(&self.made);
        if let Stand::New = *made {
            *made = self.make().map_or(Stand::Failed, Stand::There);
        }
        if let Stand::There(m) = &*made { Some(m.clone()) } else { None }
    }

    /// Bytes of its memory (0 while it has none).
    pub(super) fn bytes(&self) -> u64 {
        if let Stand::There(m) = &*lock(&self.made) { m.place.bytes } else { 0 }
    }

    /// The card would not have it, and it stays like that.
    pub(super) fn refused(&self) -> bool {
        matches!(*lock(&self.made), Stand::Failed)
    }

    fn make(&self) -> Option<Arc<Made>> {
        let began = Instant::now();
        let made = self.placed().map_err(|why| self.card.failed(&format!("a texture of a file's: {why}"))).ok();
        let c = &self.card.counts;
        c.making.fetch_add(began.elapsed().as_micros() as u64, Relaxed);
        slow::spent(On::Making, began.elapsed());
        if let Some(m) = &made {
            c.made.fetch_add(1, Relaxed);
            c.alive.fetch_add(1, Relaxed);
            c.alive_bytes.fetch_add(m.place.bytes, Relaxed);
        }
        made.map(Arc::new)
    }

    fn placed(&self) -> Result<Made, String> {
        let device = &self.card.device;
        let ask = |alignment: u64| {
            let desc = D3D12_RESOURCE_DESC1 { Alignment: alignment, ..self.desc };
            // SAFETY: a plain query.
            (unsafe { device.GetResourceAllocationInfo2(0, 1, &desc, None) }, desc)
        };
        let small = (self.finest <= STEP[1]).then(|| ask(STEP[0])).filter(|(i, _)| i.Alignment == STEP[0] && i.SizeInBytes < HEAP[0]);
        let kind = usize::from(small.is_none());
        let (info, desc) = small.unwrap_or_else(|| ask(0));
        if info.SizeInBytes == u64::MAX {
            return Err(format!("{:?}: no texture of a card's", self.desc));
        }
        let (heap, place) = self.card.take(kind, info.SizeInBytes, &self.me)?;
        let mut made: Option<ID3D12Resource> = None;
        let casts = (!self.casts.is_empty()).then_some(&self.casts[..]);
        // SAFETY: a stretch of a heap of ours that nobody else has; the description and the list live for the call.
        let created = unsafe { device.CreatePlacedResource2(&heap, place.at, &desc, D3D12_BARRIER_LAYOUT_COMMON, None, casts, &mut made) };
        match (created, made) {
            (Ok(()), Some(resource)) => Ok(Made { card: self.card.clone(), resource, place }),
            (created, _) => {
                self.card.give(place);
                Err(format!("{:?}: {created:?}", self.desc))
            }
        }
    }

    /// The number the card has for a level (the file's) of a slice.
    fn part(&self, level: u32, slice: u32) -> Option<u32> {
        let own = level.checked_sub(self.base).filter(|&l| l < self.levels)?;
        let slices = if self.desc.Dimension == D3D12_RESOURCE_DIMENSION_TEXTURE3D { 1 } else { u32::from(self.desc.DepthOrArraySize) };
        (slice < slices).then_some(own + slice * self.levels)
    }

    /// A view's words (`None`: of all there is) with the levels as this texture has them. `None`: the card has no such view of it.
    pub(super) fn view(&self, words: Option<&[u32; 10]>) -> Option<[u32; 10]> {
        let (dimension, depth) = (self.desc.Dimension, u32::from(self.desc.DepthOrArraySize));
        let volume = dimension == D3D12_RESOURCE_DIMENSION_TEXTURE3D;
        let own = self.desc.Format.0 as u32;
        let mut w = words.copied().unwrap_or_else(|| {
            let mut w = [0u32; 10];
            (w[2], w[5]) = (D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING, u32::MAX);
            w[1] = match dimension {
                D3D12_RESOURCE_DIMENSION_TEXTURE1D => 2,
                D3D12_RESOURCE_DIMENSION_TEXTURE3D => 8,
                _ => 4,
            };
            if depth > 1 && !volume {
                (w[1], w[7]) = (w[1] + 1, depth);
            }
            w
        });
        // (A view with other dimensions than the texture's takes the card down.)
        let clamp = match (dimension, w[1]) {
            (D3D12_RESOURCE_DIMENSION_TEXTURE1D, 2) | (D3D12_RESOURCE_DIMENSION_TEXTURE3D, 8) => 6,
            (D3D12_RESOURCE_DIMENSION_TEXTURE1D, 3) => 8,
            (D3D12_RESOURCE_DIMENSION_TEXTURE2D, 4) => 7,
            (D3D12_RESOURCE_DIMENSION_TEXTURE2D, 5) => 9,
            (D3D12_RESOURCE_DIMENSION_TEXTURE2D, 9) if depth >= 6 => 6,
            (D3D12_RESOURCE_DIMENSION_TEXTURE2D, 10) if depth >= 6 => 8,
            _ => return None,
        };
        let asked = match pc_format(w[0]) {
            0 => own,
            f => f,
        };
        w[0] = (!typeless(asked) && family(asked) == family(own)).then_some(asked)?;
        let (first, count) = (w[4], w[5]);
        let begin = first.max(self.held).saturating_sub(self.base).min(self.levels - 1);
        if count != u32::MAX {
            w[5] = first.saturating_add(count).saturating_sub(self.base).saturating_sub(begin).clamp(1, self.levels - begin);
        }
        w[4] = begin;
        w[clamp] = (f32::from_bits(w[clamp]) - self.base as f32).max(0.0).to_bits();
        decode::part(&w, false, self.levels, depth, volume)?;
        Some(w)
    }
}

/// A buffer rows are laid out in: ordinary memory the card can read.
struct Chunk {
    resource: ID3D12Resource,
    cpu: usize,
    bytes: u64,
}

#[derive(Default)]
struct Room {
    /// (Whoever has rows in one holds it: one only this list holds is free.)
    all: Vec<Arc<Chunk>>,
    /// The one rows are laid out in just now, and how much of it is taken.
    now: Option<(Arc<Chunk>, u64)>,
    used: Option<Instant>,
}

/// Rows for some levels and slices of a texture, kept until the card has copied them.
pub(super) struct Upload {
    chunk: Arc<Chunk>,
    parts: Vec<(u32, D3D12_PLACED_SUBRESOURCE_FOOTPRINT)>,
    bytes: u64,
}

/// A texture to be filled, for a handle that shows it when it is.
pub(super) struct Job {
    pub(super) handle: u64,
    pub(super) into: Arc<Tex>,
    pub(super) uploads: Vec<Upload>,
    /// Levels it has in common with an older one: that, and the parts (its, ours).
    pub(super) kept: Option<(Arc<Tex>, Vec<(u32, u32)>)>,
    /// When its first bytes were there.
    pub(super) since: Instant,
}

struct Event(HANDLE);
// SAFETY: an event's handle, which any thread may use.
unsafe impl Send for Event {}
// SAFETY: as above.
unsafe impl Sync for Event {}

impl Event {
    fn new() -> Result<Event, String> {
        // SAFETY: a plain creation.
        unsafe { CreateEventW(None, false, false, None) }.map(Event).map_err(err("an event"))
    }
}

#[derive(Default)]
pub(super) struct Counts {
    made: AtomicU64,
    /// Microseconds.
    making: AtomicU64,
    failed: AtomicU32,
    alive: AtomicU64,
    alive_bytes: AtomicU64,
    lists: AtomicU64,
    uploaded: AtomicU64,
    parts: AtomicU64,
    parts_kept: AtomicU64,
    /// Times somebody had to wait for room to lay rows out in.
    waits: AtomicU64,
    read_back: AtomicU64,
    /// Textures that moved, their bytes, and heaps that were to become empty: did, did not.
    moved: AtomicU64,
    moved_bytes: AtomicU64,
    emptied: AtomicU64,
    stubborn: AtomicU64,
}

/// See the module.
pub(super) struct Card {
    device: ID3D12Device10,
    queue: ID3D12CommandQueue,
    fence: ID3D12Fence,
    /// The fence's last value. (Held while a list is sent: the values go up in the lists' order.)
    sent: Mutex<u64>,
    /// Textures in blocks may begin with a level that ends within one.
    broken_blocks: bool,
    heaps: Mutex<[Vec<Option<Heap>>; 2]>,
    spares: SpareHeaps<ID3D12Heap>,
    graves: Mutex<Vec<(ID3D12Resource, Place)>>,
    /// Textures that are to lie elsewhere.
    moves: Mutex<VecDeque<Weak<Tex>>>,
    /// Windows lets us have little more than we have.
    short: AtomicBool,
    room: Mutex<Room>,
    jobs: Mutex<(VecDeque<Job>, usize)>,
    /// Set when there is something to do; set when the card has come so far.
    woken: [Event; 2],
    adapter: Option<IDXGIAdapter3>,
    failures: Mutex<Vec<String>>,
    pub(super) counts: Counts,
}

impl Drop for Card {
    fn drop(&mut self) {
        let sent = *lock(&self.sent);
        if sent > 0 {
            // SAFETY: our fence; without an event the call returns when it has come so far.
            let _ = unsafe { self.fence.SetEventOnCompletion(sent, HANDLE::default()) };
        }
    }
}

impl Card {
    pub(super) fn new(device: &ID3D12Device) -> Result<Arc<Card>, String> {
        // SAFETY: plain creations and queries.
        unsafe {
            let desc = D3D12_COMMAND_QUEUE_DESC { Type: D3D12_COMMAND_LIST_TYPE_COPY, ..Default::default() };
            let queue: ID3D12CommandQueue = device.CreateCommandQueue(&desc).map_err(err("the files' queue"))?;
            let mut o = D3D12_FEATURE_DATA_D3D12_OPTIONS8::default();
            let asked = device.CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS8, (&raw mut o).cast(), size_of_val(&o) as u32);
            let adapter = CreateDXGIFactory2::<IDXGIFactory4>(DXGI_CREATE_FACTORY_FLAGS(0)).and_then(|f| f.EnumAdapterByLuid(device.GetAdapterLuid())).ok();
            let device: ID3D12Device10 = device.cast().map_err(err("the device is no ID3D12Device10"))?;
            let bg_device = device.clone();
            let spares = SpareHeaps::new([true, true], move |kind| create_heap(&bg_device, HEAP[kind]));
            Ok(Arc::new(Card {
                queue,
                fence: device.CreateFence(0, D3D12_FENCE_FLAG_NONE).map_err(err("the files' fence"))?,
                sent: Mutex::new(0),
                broken_blocks: asked.is_ok() && o.UnalignedBlockTexturesSupported.as_bool(),
                heaps: Mutex::default(),
                spares,
                graves: Mutex::default(),
                moves: Mutex::default(),
                short: AtomicBool::new(false),
                room: Mutex::default(),
                jobs: Mutex::default(),
                woken: [Event::new()?, Event::new()?],
                adapter,
                failures: Mutex::default(),
                counts: Counts::default(),
                device,
            }))
        }
    }

    /// Counts what the card would not do, and says the first few.
    fn failed(&self, why: &str) {
        self.counts.failed.fetch_add(1, Relaxed);
        let mut all = lock(&self.failures);
        if all.len() < 12 && !all.iter().any(|w| w == why) {
            tracing::warn!(why, "PC renderer: a file's texture");
            all.push(why.to_owned());
        }
    }

    /// A stretch of a heap of this kind for a texture, and the heap.
    fn take(&self, kind: usize, bytes: u64, of: &Weak<Tex>) -> Result<(ID3D12Heap, Place), String> {
        let bytes = bytes.max(1).next_multiple_of(STEP[kind]);
        {
            let mut heaps = lock(&self.heaps);
            let mut free_total = 0u64;
            let mut found = None;
            for (n, h) in heaps[kind].iter_mut().enumerate() {
                if let Some(h) = h
                    && h.closing.is_none()
                {
                    if found.is_none()
                        && let Some(at) = h.stretches.take(bytes)
                    {
                        h.empty = None;
                        h.used += bytes;
                        h.of.insert(at, of.clone());
                        found = Some((h.heap.clone(), Place { kind, heap: n, at, bytes }));
                    }
                    free_total += h.bytes - h.used;
                }
            }
            if let Some(res) = found {
                drop(heaps);
                if free_total < HEAP[kind] / 2 && !self.short.load(Relaxed) && !self.spares.has_spare(kind) {
                    self.spares.request(kind);
                }
                return Ok(res);
            }
        }
        // Acquire a pre-allocated spare or fall back to synchronous creation strictly outside `self.heaps`.
        let size = HEAP[kind].max(bytes);
        let replenish = !self.short.load(Relaxed);
        let heap = if size == HEAP[kind] {
            match self.spares.take(kind, replenish) {
                Some(heap) => heap,
                None => create_heap(&self.device, size)?,
            }
        } else {
            create_heap(&self.device, size)?
        };
        let mut stretches = Stretches::of(size);
        let at = stretches.take(bytes).ok_or("a heap too short")?;
        let of = BTreeMap::from([(at, of.clone())]);
        let new = Some(Heap { heap: heap.clone(), bytes: size, used: bytes, stretches, of, empty: None, closing: None, rests: None });
        let mut heaps = lock(&self.heaps);
        let n = match heaps[kind].iter().position(Option::is_none) {
            Some(n) => {
                heaps[kind][n] = new;
                n
            }
            None => {
                heaps[kind].push(new);
                heaps[kind].len() - 1
            }
        };
        Ok((heap, Place { kind, heap: n, at, bytes }))
    }

    fn give(&self, p: Place) {
        let mut heaps = lock(&self.heaps);
        if let Some(Some(h)) = heaps[p.kind].get_mut(p.heap) {
            h.stretches.give(p.at, p.bytes);
            h.of.remove(&p.at);
            h.used -= p.bytes;
            if h.used == 0 {
                h.empty = Some(Instant::now());
            }
        }
    }

    /// Chooses the emptiest heap of either kind to become empty, if much of the heaps is free and the others have room for what is in it. Then all of
    /// its textures are to move.
    fn choose(&self) {
        let short = self.short.load(Relaxed);
        let mut moves = Vec::new();
        for (kind, heaps) in lock(&self.heaps).iter_mut().enumerate() {
            let (mut all, mut free, mut closing) = (0, 0, 0);
            for h in heaps.iter_mut().flatten() {
                if h.closing.is_some_and(|c| c.elapsed() >= STUBBORN) {
                    (h.closing, h.rests) = (None, Some(Instant::now()));
                    self.counts.stubborn.fetch_add(1, Relaxed);
                }
                all += h.bytes;
                free += h.bytes - h.used;
                closing += usize::from(h.closing.is_some());
            }
            if closing >= if short { 3 } else { 1 } || free < (2 * HEAP[kind]).max(all / if short { 16 } else { 8 }) {
                continue;
            }
            // (Some is lost where the others have it in short stretches.)
            let fits = |h: &Heap| h.used <= h.bytes / 4 * 3 && h.used + h.used / 4 <= free - (h.bytes - h.used);
            let rested = |h: &Heap| h.rests.is_none_or(|r| r.elapsed() >= REST);
            if let Some(h) = heaps.iter_mut().flatten().filter(|h| h.closing.is_none() && h.used > 0 && fits(h) && rested(h)).min_by_key(|h| h.used) {
                h.closing = Some(Instant::now());
                moves.extend(h.of.values().cloned());
            }
        }
        lock(&self.moves).extend(moves);
    }

    /// Some of the textures that are to move.
    fn next_moves(&self) -> Vec<Arc<Tex>> {
        let (most, mut bytes) = MOVES[usize::from(self.short.load(Relaxed))];
        let mut moves = lock(&self.moves);
        let mut some = Vec::new();
        while some.len() < most
            && bytes > 0
            && let Some(t) = moves.pop_front()
        {
            if let Some(t) = t.upgrade() {
                bytes = bytes.saturating_sub(t.bytes());
                some.push(t);
            }
        }
        some
    }

    /// Bytes of the heaps, and how many of them nobody has.
    pub(super) fn memory(&self) -> (u64, u64) {
        let heaps = lock(&self.heaps);
        heaps.iter().flatten().flatten().fold((0, 0), |(all, free), h| (all + h.bytes, free + h.bytes - h.used))
    }

    /// What Windows lets us have of the card's memory, and what we have.
    pub(super) fn budget(&self) -> Option<(u64, u64)> {
        let mut info = DXGI_QUERY_VIDEO_MEMORY_INFO::default();
        // SAFETY: a plain query into our own structure.
        unsafe { self.adapter.as_ref()?.QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &mut info) }.ok()?;
        self.short.store(info.CurrentUsage + SHORT > info.Budget, Relaxed);
        Some((info.Budget, info.CurrentUsage))
    }

    fn chunk(&self, bytes: u64) -> Result<Arc<Chunk>, String> {
        // (Ordinary memory in the processor's caches: rows are laid out in no order the other kinds would like.)
        let props = D3D12_HEAP_PROPERTIES {
            Type: D3D12_HEAP_TYPE_CUSTOM,
            CPUPageProperty: D3D12_CPU_PAGE_PROPERTY_WRITE_BACK,
            MemoryPoolPreference: D3D12_MEMORY_POOL_L0,
            ..Default::default()
        };
        let mut made: Option<ID3D12Resource> = None;
        let mut cpu = std::ptr::null_mut();
        // SAFETY: a plain creation, mapped for as long as it lives.
        unsafe {
            let desc = buffer_desc(bytes, D3D12_RESOURCE_FLAG_NONE);
            self.device.CreateCommittedResource(&props, D3D12_HEAP_FLAG_CREATE_NOT_ZEROED, &desc, D3D12_RESOURCE_STATE_COMMON, None, &mut made).map_err(err("room for rows"))?;
            let resource = made.ok_or("no room for rows")?;
            resource.Map(0, None, Some(&mut cpu)).map_err(err("its mapping"))?;
            Ok(Arc::new(Chunk { resource, cpu: cpu as usize, bytes }))
        }
    }

    /// Room for rows: a buffer and where in it. `patient`: if there is none, it is waited for until the card has done some of its work. (Not by
    /// whoever has something the worker needs for that.)
    fn room(&self, bytes: u64, patient: bool) -> Result<(Arc<Chunk>, u64), String> {
        if bytes > CHUNK / 2 {
            return Ok((self.chunk(bytes)?, 0));
        }
        let mut waited = false;
        loop {
            {
                let mut room = lock(&self.room);
                room.used = Some(Instant::now());
                if let Some((chunk, taken)) = &mut room.now {
                    let at = taken.next_multiple_of(PLACEMENT);
                    if at + bytes <= chunk.bytes {
                        *taken = at + bytes;
                        return Ok((chunk.clone(), at));
                    }
                }
                room.now = None;
                let free = room.all.iter().find(|c| Arc::strong_count(c) == 1).cloned();
                // (Only for the card, and only while it has something to do.)
                let next = match free {
                    Some(c) => Some(c),
                    None if room.all.len() < CHUNKS || !patient || !self.busy() => {
                        let c = self.chunk(CHUNK)?;
                        room.all.push(c.clone());
                        Some(c)
                    }
                    None => None,
                };
                if let Some(c) = next {
                    room.now = Some((c.clone(), bytes));
                    return Ok((c, 0));
                }
            }
            if !waited {
                self.counts.waits.fetch_add(1, Relaxed);
                waited = true;
            }
            std::thread::sleep(Duration::from_micros(300));
        }
    }

    /// Whether the card, or the worker, has something of ours to do.
    fn busy(&self) -> bool {
        // SAFETY: a plain query.
        !lock(&self.jobs).0.is_empty() || unsafe { self.fence.GetCompletedValue() } < *lock(&self.sent)
    }

    /// Lays pieces (level, slice) of a read out for `to`. Also which of them could be.
    pub(super) fn lay(&self, to: &Tex, read: &Read<'_>, pieces: &[(u32, u32)]) -> Option<(Upload, Vec<(u32, u32)>)> {
        let mut bytes = 0u64;
        let rows: Vec<(u64, Rows)> = pieces
            .iter()
            .map(|&(level, _)| {
                let r = Rows::of(read.image, level - read.shift, PITCH);
                let at = bytes.next_multiple_of(PLACEMENT);
                bytes = at + r.bytes();
                (at, r)
            })
            .collect();
        let (chunk, at) = self.room(bytes, true).map_err(|why| self.failed(&why)).ok()?;
        // SAFETY: a stretch of a mapped buffer that is this call's alone.
        let memory = unsafe { std::slice::from_raw_parts_mut((chunk.cpu + at as usize) as *mut u8, bytes as usize) };
        let laid = read.lay(pieces, &rows, memory);
        let (mut parts, mut done) = (Vec::with_capacity(pieces.len()), Vec::with_capacity(pieces.len()));
        for ((&(level, slice), (from, r)), ok) in pieces.iter().zip(&rows).zip(laid) {
            if ok && let Some(part) = to.part(level, slice) {
                parts.push((part, r.footprint(to.desc.Format, at + from)));
                done.push((level, slice));
            }
        }
        Some((Upload { chunk, parts, bytes }, done))
    }

    /// Rows of nothing, for pieces whose bytes never came.
    pub(super) fn blank(&self, to: &Tex, layout: &Layout, pieces: &[(u32, u32)]) -> Option<Upload> {
        let most = pieces.iter().map(|&(level, _)| Rows::of(layout, level, PITCH).bytes()).max()?;
        let (chunk, at) = self.room(most, false).map_err(|why| self.failed(&why)).ok()?;
        // SAFETY: as in `lay`.
        unsafe { std::ptr::write_bytes((chunk.cpu + at as usize) as *mut u8, 0, most as usize) };
        let part = |&(level, slice): &(u32, u32)| Some((to.part(level, slice)?, Rows::of(layout, level, PITCH).footprint(to.desc.Format, at)));
        Some(Upload { chunk, parts: pieces.iter().filter_map(part).collect(), bytes: most })
    }

    /// The parts of two textures of one file that hold the same level of the same slice.
    pub(super) fn common(old: &Tex, new: &Tex, level: u32, slice: u32) -> Option<(u32, u32)> {
        (level >= old.held).then(|| Some((old.part(level, slice)?, new.part(level, slice)?))).flatten()
    }

    /// Asks for a texture to be filled. Those of one handle are done in the order they were asked for.
    pub(super) fn send(&self, job: Job) {
        lock(&self.jobs).0.push_back(job);
        // SAFETY: our event.
        let _ = unsafe { SetEvent(self.woken[0].0) };
    }

    /// Somebody waits for those of these handles: they go before all others, and by themselves. What one of them shows or takes levels over from may
    /// have been sent for another handle and wait here, too: that goes along, with all that handle was to have before it.
    pub(super) fn first(&self, its: &mut dyn FnMut(u64) -> bool) {
        let promoted = {
            let mut jobs = lock(&self.jobs);
            let already = jobs.1;
            let (mut handles, mut textures) = (Vec::new(), Vec::new());
            let mut first = vec![false; jobs.0.len()];
            for (i, (j, urgent)) in jobs.0.iter().zip(&mut first).enumerate().rev() {
                *urgent = i < already || handles.contains(&j.handle) || textures.contains(&Arc::as_ptr(&j.into)) || its(j.handle);
                if *urgent {
                    handles.push(j.handle);
                    textures.push(Arc::as_ptr(&j.into));
                    textures.extend(j.kept.iter().map(|(old, _)| Arc::as_ptr(old)));
                }
            }
            let mut flags = first.into_iter();
            let count = to_the_front(&mut jobs.0, |_| flags.next().unwrap_or(false));
            jobs.1 = count;
            count
        };
        if promoted > 0 {
            // SAFETY: our event.
            let _ = unsafe { SetEvent(self.woken[0].0) };
        }
    }

    /// Jobs for one list.
    fn next(&self) -> Vec<Job> {
        let mut jobs = lock(&self.jobs);
        let first = std::mem::take(&mut jobs.1);
        let jobs = &mut jobs.0;
        if first > 0 {
            return jobs.drain(..first).collect();
        }
        let (mut n, mut bytes) = (0, 0);
        while n < jobs.len() && bytes < AT_ONCE {
            bytes += jobs[n].uploads.iter().map(|u| u.bytes).sum::<u64>();
            n += 1;
        }
        jobs.drain(..n).collect()
    }

    /// Sends a closed list, and says which value the fence has when it is done.
    fn execute(&self, list: &ID3D12GraphicsCommandList7) -> Result<u64, String> {
        let list: ID3D12CommandList = list.cast().map_err(err("a list"))?;
        let mut sent = lock(&self.sent);
        // SAFETY: a closed list of our own; whoever sends it keeps what it names until the fence has come so far.
        unsafe {
            self.queue.ExecuteCommandLists(&[Some(list)]);
            self.queue.Signal(&self.fence, *sent + 1).map_err(err("the files' signal"))?;
        }
        *sent += 1;
        self.counts.lists.fetch_add(1, Relaxed);
        Ok(*sent)
    }

    fn list(&self) -> Result<(ID3D12CommandAllocator, ID3D12GraphicsCommandList7), String> {
        // SAFETY: plain creations.
        unsafe {
            let a: ID3D12CommandAllocator = self.device.CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_COPY).map_err(err("the files' allocator"))?;
            let l: ID3D12GraphicsCommandList7 = self.device.CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_COPY, &a, None).map_err(err("the files' list"))?;
            Ok((a, l))
        }
    }

    /// The rows of a level (the file's) as the card has them, slice after slice without gaps. Waits for the card.
    pub(super) fn read(&self, from: &Tex, layout: &Layout, level: u32) -> Option<Vec<u8>> {
        let read = || -> Result<Vec<u8>, String> {
            let made = from.there().ok_or("no texture")?;
            let texture = &made.resource;
            let r = Rows::of(layout, level, PITCH);
            let step = r.bytes().next_multiple_of(PLACEMENT);
            let slices = tiles::slices(layout);
            let props = D3D12_HEAP_PROPERTIES { Type: D3D12_HEAP_TYPE_READBACK, ..Default::default() };
            let desc = buffer_desc(step * u64::from(slices), D3D12_RESOURCE_FLAG_NONE);
            let mut to: Option<ID3D12Resource> = None;
            // SAFETY: a buffer with room for every slice's rows, read when the list that fills it has run.
            unsafe {
                self.device.CreateCommittedResource(&props, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_COPY_DEST, None, &mut to).map_err(err("a buffer to read"))?;
                let to = to.ok_or("no buffer to read")?;
                let (_allocator, list) = self.list()?;
                for slice in 0..slices {
                    let part = from.part(level, slice).ok_or("a level it does not have")?;
                    let rows = r.footprint(from.desc.Format, step * u64::from(slice));
                    list.CopyTextureRegion(&of_rows(&to, rows), 0, 0, 0, &of_part(texture, part), None);
                }
                list.Close().map_err(err("a list that reads"))?;
                let value = self.execute(&list)?;
                self.fence.SetEventOnCompletion(value, HANDLE::default()).map_err(err("the wait for a read"))?;
                let mut p = std::ptr::null_mut();
                to.Map(0, None, Some(&mut p)).map_err(err("the mapping of a read"))?;
                let mut all = Vec::with_capacity((u64::from(r.row) * u64::from(r.rows * r.depth * slices)) as usize);
                for slice in 0..slices as usize {
                    for row in 0..(r.rows * r.depth) as usize {
                        all.extend_from_slice(std::slice::from_raw_parts(p.cast::<u8>().add(slice * step as usize + row * r.pitch as usize), r.row as usize));
                    }
                }
                self.counts.read_back.fetch_add(1, Relaxed);
                Ok(all)
            }
        };
        read().map_err(|why| self.failed(&format!("read back: {why}"))).ok()
    }

    pub(super) fn line(&self) -> String {
        let c = &self.counts;
        let n = |v: &AtomicU64| v.load(Relaxed);
        let (all, free) = self.memory();
        let (heaps, small) = {
            let h = lock(&self.heaps);
            (h[1].iter().flatten().count(), h[0].iter().flatten().count())
        };
        let room = lock(&self.room).all.len();
        format!(
            "{} textures there with {} MiB in {heaps} heaps and {small} small ones ({} MiB, {} free); {} made in {:.0} ms ({} failed); {} lists copied {} MiB in {} parts and {} \
             from older textures; {room} buffers for rows, {} waits for room; {} read back; {} moved with {} MiB, {} heaps emptied so, {} not",
            n(&c.alive),
            n(&c.alive_bytes) >> 20,
            all >> 20,
            free >> 20,
            n(&c.made),
            n(&c.making) as f64 / 1000.0,
            c.failed.load(Relaxed),
            n(&c.lists),
            n(&c.uploaded) >> 20,
            n(&c.parts),
            n(&c.parts_kept),
            n(&c.waits),
            n(&c.read_back),
            n(&c.moved),
            n(&c.moved_bytes) >> 20,
            n(&c.emptied),
            n(&c.stubborn),
        )
    }
}

/// Puts those that are `so` before all others, either in the order they were in. How many there are.
pub(super) fn to_the_front<T>(all: &mut VecDeque<T>, mut so: impl FnMut(&T) -> bool) -> usize {
    let (mut first, others): (VecDeque<T>, VecDeque<T>) = std::mem::take(all).into_iter().partition(|t| so(t));
    let n = first.len();
    first.extend(others);
    *all = first;
    n
}

fn of_part(texture: &ID3D12Resource, part: u32) -> D3D12_TEXTURE_COPY_LOCATION {
    location(texture, D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX, D3D12_TEXTURE_COPY_LOCATION_0 { SubresourceIndex: part })
}
fn of_rows(buffer: &ID3D12Resource, rows: D3D12_PLACED_SUBRESOURCE_FOOTPRINT) -> D3D12_TEXTURE_COPY_LOCATION {
    location(buffer, D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT, D3D12_TEXTURE_COPY_LOCATION_0 { PlacedFootprint: rows })
}
fn location(resource: &ID3D12Resource, kind: D3D12_TEXTURE_COPY_TYPE, what: D3D12_TEXTURE_COPY_LOCATION_0) -> D3D12_TEXTURE_COPY_LOCATION {
    // SAFETY: the interface's own pointer, borrowed for a call during which the caller's lives.
    let borrowed = unsafe { std::mem::transmute::<usize, ManuallyDrop<Option<ID3D12Resource>>>(resource.as_raw() as usize) };
    D3D12_TEXTURE_COPY_LOCATION { pResource: borrowed, Type: kind, Anonymous: what }
}

/// What the card is through with.
pub(super) enum Done {
    Filled(Job),
    /// The texture lies elsewhere now: whoever shows it shows that.
    Moved(Arc<Tex>),
}

/// A list on its way: the fence's value when it is done, what it does, what it was recorded with, and all it names.
struct Flight {
    value: u64,
    jobs: Vec<Job>,
    moves: Vec<(Arc<Tex>, Arc<Made>)>,
    recorded: Recorded,
    _held: Vec<Arc<Made>>,
}

type Recorded = (ID3D12CommandAllocator, ID3D12GraphicsCommandList7);

/// Records the copies of some jobs; `held`: what lists that name it need to live.
fn fill(card: &Card, list: &ID3D12GraphicsCommandList7, jobs: &[Job], held: &mut Vec<Arc<Made>>) {
    let c = &card.counts;
    for job in jobs {
        let Some(into) = job.into.there() else { continue };
        // SAFETY: the list names textures and buffers the jobs and `held` hold, which are kept until it has run.
        unsafe {
            if let Some((old, parts)) = &job.kept
                && let Some(old) = old.there()
            {
                // (The older one may have been filled a moment ago, in this list.)
                let b = [D3D12_GLOBAL_BARRIER {
                    SyncBefore: D3D12_BARRIER_SYNC_COPY,
                    SyncAfter: D3D12_BARRIER_SYNC_COPY,
                    AccessBefore: D3D12_BARRIER_ACCESS_COPY_DEST,
                    AccessAfter: D3D12_BARRIER_ACCESS_COPY_SOURCE,
                }];
                list.Barrier(&[D3D12_BARRIER_GROUP {
                    Type: D3D12_BARRIER_TYPE_GLOBAL,
                    NumBarriers: 1,
                    Anonymous: D3D12_BARRIER_GROUP_0 { pGlobalBarriers: b.as_ptr() },
                }]);
                for &(from, to) in parts {
                    list.CopyTextureRegion(&of_part(&into.resource, to), 0, 0, 0, &of_part(&old.resource, from), None);
                }
                c.parts_kept.fetch_add(parts.len() as u64, Relaxed);
                held.push(old);
            }
            for u in &job.uploads {
                for (part, rows) in &u.parts {
                    list.CopyTextureRegion(&of_part(&into.resource, *part), 0, 0, 0, &of_rows(&u.chunk.resource, *rows), None);
                }
                c.parts.fetch_add(u.parts.len() as u64, Relaxed);
                c.uploaded.fetch_add(u.bytes, Relaxed);
            }
        }
        held.push(into);
    }
}

/// The thread that sends textures to the card and says when they are there.
#[derive(Default)]
pub(super) struct Worker {
    flights: VecDeque<Flight>,
    idle: Vec<Recorded>,
    tidied: Option<Instant>,
}

impl Worker {
    /// Sends what is to be sent, and gives `done` every job the card is through with, in their order. Whether it tidied up.
    pub(super) fn turn(&mut self, card: &Card, done: &mut dyn FnMut(Done)) -> bool {
        // SAFETY: a plain query. (A card that is gone says it is through with everything.)
        self.land(card, unsafe { card.fence.GetCompletedValue() }, done);
        while self.flights.len() < FLYING {
            let jobs = card.next();
            if jobs.is_empty() {
                break;
            }
            // (What cannot be sent is over as well: its handle must not wait for it.)
            let mut held = Vec::new();
            match self.record(card, |list| fill(card, list, &jobs, &mut held)) {
                Ok((value, recorded)) => self.flights.push_back(Flight { value, jobs, moves: Vec::new(), recorded, _held: held }),
                Err(why) => {
                    card.failed(&why);
                    self.land(card, u64::MAX, done);
                    jobs.into_iter().for_each(|j| done(Done::Filled(j)));
                }
            }
        }
        if self.flights.len() < 2 {
            self.moves(card);
        }
        // SAFETY: a plain query. (A card that is gone says it is through with everything.)
        let reached = unsafe { card.fence.GetCompletedValue() };
        self.land(card, reached, done);
        let graves = std::mem::take(&mut *lock(&card.graves));
        for (resource, place) in graves {
            drop(resource);
            card.give(place);
            card.counts.alive.fetch_sub(1, Relaxed);
            card.counts.alive_bytes.fetch_sub(place.bytes, Relaxed);
        }
        let tidy = self.tidied.is_none_or(|t| t.elapsed() >= TIDY);
        if tidy {
            self.tidied = Some(Instant::now());
            Self::tidy(card);
        }
        tidy
    }

    /// Whether the card has nothing to do for us.
    #[cfg(test)]
    pub(super) fn idle(&self, card: &Card) -> bool {
        self.flights.is_empty() && lock(&card.jobs).0.is_empty() && lock(&card.moves).is_empty()
    }

    /// Sends some textures to other places.
    fn moves(&mut self, card: &Card) {
        let some = card.next_moves();
        if some.is_empty() {
            return;
        }
        // (Copies of whole textures nobody writes. What was in their places before is of no interest.)
        let (mut moves, mut held) = (Vec::with_capacity(some.len()), Vec::with_capacity(some.len()));
        for t in some {
            if let Some((old, new)) = t.there().zip(t.make()) {
                held.push(old);
                moves.push((t, new));
            }
        }
        // SAFETY: two textures of one description each; both are held until the list has run.
        let copies = |list: &ID3D12GraphicsCommandList7| held.iter().zip(&moves).for_each(|(old, (_, new))| unsafe { list.CopyResource(&new.resource, &old.resource) });
        match self.record(card, copies) {
            Ok((value, recorded)) => self.flights.push_back(Flight { value, jobs: Vec::new(), moves, recorded, _held: held }),
            Err(why) => card.failed(&why),
        }
    }

    /// Everything until the fence's value `reached` is done.
    fn land(&mut self, card: &Card, reached: u64, done: &mut dyn FnMut(Done)) {
        while let Some(f) = self.flights.front() {
            if f.value > reached {
                break;
            }
            if reached == u64::MAX {
                // SAFETY: our fence; without an event the call returns when it has come so far.
                let _ = unsafe { card.fence.SetEventOnCompletion(f.value, HANDLE::default()) };
            }
            let f = self.flights.pop_front().expect("just seen");
            f.jobs.into_iter().for_each(|j| done(Done::Filled(j)));
            for (t, new) in f.moves {
                card.counts.moved.fetch_add(1, Relaxed);
                card.counts.moved_bytes.fetch_add(new.place.bytes, Relaxed);
                *lock(&t.made) = Stand::There(new);
                done(Done::Moved(t));
            }
            self.idle.push(f.recorded);
        }
    }

    fn record(&mut self, card: &Card, what: impl FnOnce(&ID3D12GraphicsCommandList7)) -> Result<(u64, Recorded), String> {
        // SAFETY: a list of our own whose last run is over.
        unsafe {
            let (allocator, list) = match self.idle.pop() {
                Some((a, l)) => {
                    a.Reset().map_err(err("the files' allocator again"))?;
                    l.Reset(&a, None).map_err(err("the files' list again"))?;
                    (a, l)
                }
                None => card.list()?,
            };
            what(&list);
            list.Close().map_err(err("the files' list"))?;
            Ok((card.execute(&list)?, (allocator, list)))
        }
    }

    /// Gives back what nobody has used for a while.
    fn tidy(card: &Card) {
        let mut gone = Vec::new();
        let short = card.short.load(Relaxed);
        if short {
            card.spares.clear();
        }
        for h in lock(&card.heaps).iter_mut().flatten() {
            if h.as_ref().is_some_and(|h| h.empty.is_some_and(|e| short || h.closing.is_some() || e.elapsed() >= KEPT)) {
                card.counts.emptied.fetch_add(u64::from(h.as_ref().is_some_and(|h| h.closing.is_some())), Relaxed);
                gone.extend(h.take());
            }
        }
        card.choose();
        let chunks = {
            let mut room = lock(&card.room);
            if room.used.is_some_and(|u| u.elapsed() >= KEPT) && room.all.len() > CHUNKS_KEPT {
                room.now = None;
                let (free, held): (Vec<_>, Vec<_>) = room.all.drain(..).partition(|c| Arc::strong_count(c) == 1);
                let mut free = free.into_iter();
                room.all = held;
                room.all.extend(free.by_ref().take(CHUNKS_KEPT));
                free.collect()
            } else {
                Vec::new()
            }
        };
        // (Outside the locks: it takes a while.)
        drop((gone, chunks));
    }

    /// Sleeps until there is something to do.
    pub(super) fn wait(&self, card: &Card) {
        if let Some(f) = self.flights.front() {
            // SAFETY: our fence and event.
            let _ = unsafe { card.fence.SetEventOnCompletion(f.value, card.woken[1].0) };
        }
        // SAFETY: our events.
        unsafe { WaitForMultipleObjects(&[card.woken[0].0, card.woken[1].0], false, NAP.as_millis() as u32) };
    }
}

#[cfg(test)]
mod tests {
    use super::super::files_tiles::tests::{described, painted};
    use super::super::testgpu::Gpu;
    use super::*;

    #[test]
    fn stretches_are_dealt_out_the_shortest_first_and_join_again() {
        let mut s = Stretches::of(100);
        assert_eq!((s.take(30), s.take(10), s.take(40), s.take(30)), (Some(0), Some(30), Some(40), None));
        s.give(0, 30);
        s.give(40, 40);
        // 0..30, 40..100: the shortest that is long enough.
        assert_eq!((s.longest, s.take(25), s.take(5)), (60, Some(0), Some(25)));
        s.give(30, 10);
        assert_eq!((s.longest, s.free.clone()), (70, BTreeMap::from([(30, 70)])));
        s.give(25, 5);
        s.give(0, 25);
        assert_eq!((s.longest, s.free.clone()), (100, BTreeMap::from([(0, 100)])));
        assert_eq!(s.take(100), Some(0));
        assert_eq!((s.longest, s.take(1)), (0, None));
    }

    fn settle(card: &Card, worker: &mut Worker) -> Vec<u64> {
        let mut done = Vec::new();
        loop {
            worker.turn(card, &mut |d| {
                if let Done::Filled(j) = d {
                    done.push(j.handle);
                }
            });
            if worker.idle(card) {
                return done;
            }
            worker.wait(card);
        }
    }

    /// Textures of the kinds there are in the files: filled by the copying queue in the layout they stay in, with levels of an older one, read back
    /// byte for byte, and their memory dealt out again; and the debug layer has nothing to say.
    #[test]
    fn textures_are_filled_and_read_back_as_they_were_painted() {
        let Some(gpu) = Gpu::get() else { return };
        let card = Card::new(&gpu.device).expect("a card");
        let mut worker = Worker::default();
        for (n, k) in [
            described(3, 512, 256, 1, 10, 98),
            described(3, 256, 256, 3, 9, 71),
            described(3, 60, 36, 1, 1, 28),
            described(3, 128, 128, 6, 8, 95),
            described(4, 64, 64, 32, 7, 28),
            described(3, 2048, 2048, 1, 12, 98),
        ]
        .into_iter()
        .enumerate()
        {
            let l = tiles::layout(&k).expect("a layout");
            let (tiled, painted) = painted(&l, 77 + n as u32);
            let read = Read { bytes: &tiled, offset: 0, image: &l, shift: 0 };
            // The levels from 2 on by themselves (of what has as many), then all, for which those are taken over.
            let first = if l.desc.mips > 4 && !tiles::volume(&l) { 2 } else { 0 };
            let old = Tex::new(&card, &k, &l, first);
            let (upload, done) = card.lay(&old, &read, &read.pieces((first, l.desc.mips)).0).expect("room");
            assert_eq!(done.len() as u32, (l.desc.mips - first) * tiles::slices(&l));
            let now = Instant::now();
            card.send(Job { handle: 1, into: old.clone(), uploads: vec![upload], kept: None, since: now });
            let new = Tex::new(&card, &k, &l, 0);
            let kept: Vec<(u32, u32)> = (first..l.desc.mips).flat_map(|m| (0..tiles::slices(&l)).map(move |s| (m, s))).filter_map(|(m, s)| Card::common(&old, &new, m, s)).collect();
            let uploads = if first > 0 { vec![card.lay(&new, &read, &read.pieces((0, first)).0).expect("room").0] } else { Vec::new() };
            card.send(Job { handle: 2, into: new.clone(), uploads, kept: Some((old.clone(), kept)), since: now });
            assert_eq!(settle(&card, &mut worker), [1, 2]);
            for level in 0..l.desc.mips {
                let want: Vec<u8> = (0..tiles::slices(&l)).flat_map(|s| painted[&(level, s)].clone()).collect();
                assert_eq!(card.read(&new, &l, level).expect("read"), want, "level {level} of {k:?}");
                assert_eq!(card.read(&old, &l, level), (level >= first).then_some(want), "level {level} of the older one");
            }
            // Views, with the file's levels.
            let mut view = [0u32; 10];
            (view[1], view[2], view[4], view[5]) = (if tiles::volume(&l) { 8 } else { 4 }, 0x1688, 1, l.desc.mips - 1);
            if l.desc.mips > 1 {
                let w = old.view(Some(&view)).expect("a view");
                assert_eq!((w[0], w[4], w[5]), (k[8], 1u32.max(first) - first, l.desc.mips - first.max(1)));
            }
            assert!(new.view(None).is_some());
            view[1] = if tiles::volume(&l) { 4 } else { 8 };
            assert!(new.view(Some(&view)).is_none(), "other dimensions");
            view[1] = 9;
            assert_eq!(new.view(Some(&view)).is_some(), l.slices == 6 && !tiles::volume(&l), "a cube");
        }
        println!("{}", card.line());
        let (all, _) = card.memory();
        settle(&card, &mut worker);
        assert_eq!(card.memory(), (all, all), "all of it is free again");
        // (Four of the older ones were asked for the two levels they do not have.)
        assert_eq!((gpu.complaints(), card.counts.failed.load(Relaxed)), (Vec::new(), 4 * 2), "{:?}", lock(&card.failures));
        println!("{:?}", card.budget());
    }

    /// Many textures, most of which go again: those that are left move together, are the same as before, and the memory goes back.
    #[test]
    fn what_is_left_in_many_heaps_moves_into_few() {
        let Some(gpu) = Gpu::get() else { return };
        let card = Card::new(&gpu.device).expect("a card");
        let mut worker = Worker::default();
        let kinds = [described(3, 1024, 1024, 1, 11, 98), described(3, 128, 128, 1, 8, 28)];
        let mut all = Vec::new();
        for n in 0..960u32 {
            let k = kinds[usize::from(n >= 160)];
            let l = tiles::layout(&k).expect("a layout");
            let t = Tex::new(&card, &k, &l, 0);
            // (A few are looked into later.)
            let shown = n % 40 == 7;
            let mut painted_ = BTreeMap::new();
            let mut uploads = Vec::new();
            if shown {
                let (tiled, pieces) = painted(&l, n);
                let read = Read { bytes: &tiled, offset: 0, image: &l, shift: 0 };
                uploads.push(card.lay(&t, &read, &read.pieces((0, l.desc.mips)).0).expect("room").0);
                painted_ = pieces;
            }
            card.send(Job { handle: u64::from(n), into: t.clone(), uploads, kept: None, since: Instant::now() });
            all.push((t, l, painted_));
        }
        settle(&card, &mut worker);
        let (before, _) = card.memory();
        let was: Vec<Arc<Made>> = all.iter().filter(|(.., p)| !p.is_empty()).filter_map(|(t, ..)| t.there()).collect();
        // One of eight stays, among them those that are looked into.
        let mut n = 0;
        all.retain(|(.., p)| {
            n += 1;
            n % 8 == 0 || !p.is_empty()
        });
        let began = Instant::now();
        let mut moved = 0;
        while began.elapsed() < Duration::from_secs(8) {
            worker.turn(&card, &mut |d| moved += usize::from(matches!(d, Done::Moved(_))));
            worker.wait(&card);
            // (What was shown is held for some frames in the game.)
            let (all, free) = card.memory();
            if was.is_empty() && all < before / 3 && free < all / 2 {
                break;
            }
            if began.elapsed() > Duration::from_secs(1) && !was.is_empty() {
                break;
            }
        }
        drop(was);
        while began.elapsed() < Duration::from_secs(8) && card.memory().0 >= before / 3 {
            worker.turn(&card, &mut |d| moved += usize::from(matches!(d, Done::Moved(_))));
            worker.wait(&card);
        }
        println!("{} -> {} MiB, {moved} moved: {}", before >> 20, card.memory().0 >> 20, card.line());
        assert!(moved > 20 && card.memory().0 < before / 3, "{}", card.line());
        settle(&card, &mut worker);
        for (t, l, pieces) in all.iter().filter(|(.., p)| !p.is_empty()) {
            for level in 0..l.desc.mips {
                assert!(card.read(t, l, level).expect("read") == pieces[&(level, 0)], "level {level}");
            }
        }
        assert_eq!((gpu.complaints(), card.counts.failed.load(Relaxed)), (Vec::new(), 0));
    }

    /// Of an sRGB texture and one without a kind of numbers, views of every kind its bits are read as.
    #[test]
    fn a_texture_shows_as_any_of_its_family() {
        let Some(gpu) = Gpu::get() else { return };
        let card = Card::new(&gpu.device).expect("a card");
        for (format, views, not) in [(99, vec![98, 99, 0], 71), (70, vec![71, 72], 0), (29, vec![28, 29, 30], 24)] {
            let k = described(3, 64, 64, 1, 7, format);
            let t = Tex::new(&card, &k, &tiles::layout(&k).expect("a layout"), 1);
            let made = t.there().expect("a texture");
            let heap: ID3D12DescriptorHeap = {
                let desc = D3D12_DESCRIPTOR_HEAP_DESC { Type: D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV, NumDescriptors: 1, ..Default::default() };
                // SAFETY: a plain creation.
                unsafe { gpu.device.CreateDescriptorHeap(&desc) }.expect("a heap")
            };
            let view = |f: u32| t.view(Some(&[f, 4, 0x1688, 0, 0, 7, 0, 0, 0, 0]));
            for f in views {
                let w = view(f).unwrap_or_else(|| panic!("{format} as {f}"));
                assert_eq!((w[4], w[5]), (0, 6));
                let desc = super::super::textures::as_desc::<D3D12_SHADER_RESOURCE_VIEW_DESC, 10>(&w);
                // SAFETY: a view of a live texture in a heap of ours.
                unsafe { gpu.device.CreateShaderResourceView(&made.resource, Some(&desc), heap.GetCPUDescriptorHandleForHeapStart()) };
            }
            assert!(view(not).is_none(), "{format} as {not}");
        }
        assert_eq!(gpu.complaints(), Vec::<String>::new());
    }

    #[test]
    fn to_the_front_keeps_relative_order_for_both_groups() {
        let mut q = VecDeque::from([1, 2, 3, 4, 5, 6]);
        let moved = to_the_front(&mut q, |&x| x == 2 || x == 5);
        assert_eq!(moved, 2);
        assert_eq!(q.into_iter().collect::<Vec<_>>(), vec![2, 5, 1, 3, 4, 6]);

        let mut empty: VecDeque<i32> = VecDeque::new();
        assert_eq!(to_the_front(&mut empty, |_| true), 0);
        assert!(empty.is_empty());
    }

    #[test]
    fn urgent_jobs_drain_first_without_demoting_prior_urgent_ones() {
        fn promote(q: &mut VecDeque<u64>, urgent: &mut usize, target: u64) {
            let mut flags = vec![false; q.len()];
            for (i, (&h, u)) in q.iter().zip(&mut flags).enumerate() {
                *u = i < *urgent || h == target;
            }
            let mut it = flags.into_iter();
            *urgent = to_the_front(q, |_| it.next().unwrap_or(false));
        }
        let mut q = VecDeque::from([10u64, 20, 30, 40, 50]);
        let mut urgent = 0usize;
        promote(&mut q, &mut urgent, 40);
        assert_eq!(urgent, 1);
        assert_eq!(q.iter().copied().collect::<Vec<_>>(), vec![40, 10, 20, 30, 50]);
        promote(&mut q, &mut urgent, 20);
        assert_eq!(urgent, 2);
        assert_eq!(q.iter().copied().collect::<Vec<_>>(), vec![40, 20, 10, 30, 50]);
    }

    fn assert_stretches_invariants(s: &Stretches, total_bytes: u64, allocated: &[(u64, u64)]) {
        let mut expected_longest = 0u64;
        let mut free_total = 0u64;
        let mut prev_end: Option<u64> = None;
        for (&at, &len) in &s.free {
            assert!(len > 0, "zero-length free span at {at}");
            if let Some(pe) = prev_end {
                assert!(pe < at, "touching or overlapping free spans: prev_end={pe}, at={at}");
            }
            prev_end = Some(at + len);
            free_total += len;
            expected_longest = expected_longest.max(len);
            let idx = *s.by_at.get(&at).expect("free span missing from by_at");
            let node = s.nodes[idx as usize];
            assert_eq!((node.at, node.len), (at, len));
        }
        assert_eq!(s.longest, expected_longest, "longest mismatch");
        assert_eq!(s.by_at.len(), s.free.len(), "by_at len mismatch");
        let alloc_total: u64 = allocated.iter().map(|&(_, l)| l).sum();
        assert_eq!(free_total + alloc_total, total_bytes, "byte conservation violated");
        let mut counted_in_bins = 0usize;
        for fl in 0..FL_COUNT {
            let fl_set = (s.fl_bitmap & (1u64 << fl)) != 0;
            assert_eq!(fl_set, s.sl_bitmap[fl] != 0, "fl_bitmap mismatch at fl={fl}");
            for sl in 0..SL_COUNT {
                let sl_set = (s.sl_bitmap[fl] & (1u8 << sl)) != 0;
                let head = s.heads[Stretches::bin_index(fl, sl)];
                assert_eq!(sl_set, head != NO_NODE, "sl_bitmap mismatch at ({fl}, {sl})");
                let mut idx = head;
                let mut prev = NO_NODE;
                while idx != NO_NODE {
                    let node = s.nodes[idx as usize];
                    assert_eq!(node.prev, prev, "broken prev link");
                    assert_eq!(Stretches::bin(node.len), (fl, sl), "node in wrong bin");
                    counted_in_bins += 1;
                    prev = idx;
                    idx = node.next;
                }
            }
        }
        assert_eq!(counted_in_bins, s.free.len(), "bin node count mismatch");
    }

    #[test]
    fn stretches_bin_boundaries_and_edge_cases() {
        // Exact bins for 1..=7, powers of two, sub-bin boundaries, and u64::MAX.
        for len in 1..=64u64 {
            let (fl, sl) = Stretches::bin(len);
            let min = Stretches::bin_min(fl, sl);
            assert!(len >= min, "len={len} < bin_min({fl}, {sl})={min}");
        }
        for exp in 0..64u32 {
            let v = 1u64 << exp;
            let (fl, sl) = Stretches::bin(v);
            assert_eq!((fl, sl), (exp as usize, 0));
            assert_eq!(Stretches::bin_min(fl, sl), v);
        }
        let (fl_max, sl_max) = Stretches::bin(u64::MAX);
        assert_eq!((fl_max, sl_max), (63, SL_COUNT - 1));
        assert_eq!(Stretches::bin_min(fl_max, sl_max), 7u64 << 61);

        // Zero-byte heap and zero-byte operations.
        let mut empty = Stretches::of(0);
        assert_eq!(empty.longest, 0);
        assert_eq!(empty.take(0), None);
        assert_eq!(empty.take(1), None);
        empty.give(0, 0);
        assert_stretches_invariants(&empty, 0, &[]);

        // Non-empty zero-byte take and give.
        let mut s = Stretches::of(64);
        assert_eq!(s.take(0), Some(0));
        s.give(0, 0);
        assert_stretches_invariants(&s, 64, &[]);

        // Within-bin non-aligned request (e.g. len=24 and len=26 in [24..28), request 25).
        let mut s2 = Stretches::of(100);
        let a = s2.take(24).unwrap();
        let b = s2.take(10).unwrap();
        let c = s2.take(26).unwrap();
        let d = s2.take(40).unwrap();
        assert_eq!((a, b, c, d), (0, 24, 34, 60));
        s2.give(a, 24);
        s2.give(c, 26);
        assert_eq!(s2.longest, 26);
        // Must skip len=24 in the same sub-bin and return len=26 at offset 34.
        assert_eq!(s2.take(25), Some(34));
        assert_eq!(s2.longest, 24);
        assert_stretches_invariants(&s2, 100, &[(24, 10), (34, 25), (60, 40)]);
    }

    #[test]
    fn stretches_coalescing_left_right_both_and_realistic_heap_alignment() {
        let heap_bytes = HEAP[1]; // 32 MiB
        let step = STEP[1]; // 64 KiB
        let mut s = Stretches::of(heap_bytes);
        let mut live = Vec::new();

        // Allocate mixed realistic texture sizes (64 KiB, 128 KiB, 256 KiB, 512 KiB, 1 MiB, 4 MiB).
        let sizes = [step, step * 2, step * 3, step * 4, step * 8, step * 16, step * 64];
        let mut idx = 0usize;
        while let Some(at) = s.take(sizes[idx % sizes.len()]) {
            let len = sizes[idx % sizes.len()];
            assert_eq!(at % step, 0, "misaligned offset {at}");
            live.push((at, len));
            idx += 1;
        }
        assert_stretches_invariants(&s, heap_bytes, &live);

        // Free every other block to induce heavy fragmentation.
        let mut kept = Vec::new();
        for (i, (at, len)) in live.into_iter().enumerate() {
            if i % 2 == 0 {
                s.give(at, len);
            } else {
                kept.push((at, len));
            }
        }
        assert_stretches_invariants(&s, heap_bytes, &kept);

        // Re-allocate into fragmented holes across size classes.
        for &sz in &[step * 4, step * 2, step, step * 8, step * 3] {
            for _ in 0..8 {
                if let Some(at) = s.take(sz) {
                    assert_eq!(at % step, 0);
                    kept.push((at, sz));
                }
            }
        }
        assert_stretches_invariants(&s, heap_bytes, &kept);

        // Free remaining blocks in pseudo-random order to exercise left, right, and double-sided coalescing.
        let mut order: Vec<usize> = (0..kept.len()).collect();
        let mut seed = 0x9e37_79b9_7f4a_7c15u64;
        for i in (1..order.len()).rev() {
            seed = seed.wrapping_mul(6364136223846793005).wrapping_add(1442695040888963407);
            let j = (seed as usize) % (i + 1);
            order.swap(i, j);
        }
        for i in order {
            let (at, len) = kept[i];
            s.give(at, len);
        }
        assert_eq!(s.longest, heap_bytes);
        assert_eq!(s.free, BTreeMap::from([(0, heap_bytes)]));
        assert_stretches_invariants(&s, heap_bytes, &[]);
    }

    #[test]
    fn spare_heaps_prewarms_replenishes_and_clears() {
        let next_id = Arc::new(AtomicUsize::new(1));
        let next_id_bg = next_id.clone();
        let spares = SpareHeaps::new([true, true], move |kind| {
            let id = next_id_bg.fetch_add(1, Relaxed);
            Ok((kind, id))
        });

        let wait_ready = |sp: &SpareHeaps<(usize, usize)>, kind: usize| {
            let deadline = Instant::now() + Duration::from_secs(2);
            while !sp.has_spare(kind) {
                assert!(Instant::now() < deadline, "timed out waiting for spare kind={kind}");
                std::thread::sleep(Duration::from_millis(1));
            }
        };

        wait_ready(&spares, 0);
        wait_ready(&spares, 1);

        let h0 = spares.take(0, true).expect("prewarmed kind 0");
        assert_eq!(h0.0, 0);
        // Should automatically replenish kind 0 in the background.
        wait_ready(&spares, 0);
        let h0_next = spares.take(0, false).expect("replenished kind 0");
        assert_eq!(h0_next.0, 0);
        assert_ne!(h0_next.1, h0.1);

        // With replenish=false, kind 0 should stay empty until explicitly requested.
        std::thread::sleep(Duration::from_millis(15));
        assert!(!spares.has_spare(0));
        spares.request(0);
        wait_ready(&spares, 0);

        // clear() drops cached spares and pauses replenishment.
        spares.clear();
        assert!(!spares.has_spare(0));
        assert!(!spares.has_spare(1));
        assert_eq!(spares.take(0, false), None);
        assert_eq!(spares.take(1, false), None);
    }

    #[test]
    fn spare_heaps_fallback_when_busy_and_clean_drop_in_flight() {
        let entered = Arc::new((Mutex::new(false), Condvar::new()));
        let release = Arc::new((Mutex::new(false), Condvar::new()));
        let dropped_heaps = Arc::new(AtomicUsize::new(0));

        struct TrackedHeap(Arc<AtomicUsize>);
        impl Drop for TrackedHeap {
            fn drop(&mut self) {
                self.0.fetch_add(1, Relaxed);
            }
        }

        let entered_bg = entered.clone();
        let release_bg = release.clone();
        let dropped_bg = dropped_heaps.clone();
        let spares = SpareHeaps::new([true, false], move |_kind| {
            {
                let mut e = lock(&entered_bg.0);
                *e = true;
                entered_bg.1.notify_all();
            }
            let mut r = lock(&release_bg.0);
            while !*r {
                r = release_bg.1.wait(r).unwrap_or_else(|e| e.into_inner());
            }
            Ok(TrackedHeap(dropped_bg.clone()))
        });

        // Wait until background thread is blocked inside the factory.
        {
            let mut e = lock(&entered.0);
            while !*e {
                e = entered.1.wait(e).unwrap_or_else(|e| e.into_inner());
            }
        }

        // Hot-path take must return None immediately without blocking on the in-flight factory.
        let started = Instant::now();
        assert!(spares.take(0, true).is_none());
        assert!(started.elapsed() < Duration::from_millis(200), "take blocked on in-flight creation");

        // Release factory shortly after drop begins so Drop exercises joining an in-flight worker.
        let release_thread = std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(15));
            *lock(&release.0) = true;
            release.1.notify_all();
        });
        drop(spares);
        release_thread.join().unwrap();

        // The in-flight heap created during shutdown must have been dropped cleanly.
        assert_eq!(dropped_heaps.load(Relaxed), 1);
    }

    #[test]
    fn spare_heaps_error_does_not_spin_and_recovers_on_request() {
        let calls = Arc::new(AtomicUsize::new(0));
        let fail = Arc::new(AtomicBool::new(true));
        let calls_bg = calls.clone();
        let fail_bg = fail.clone();
        let spares = SpareHeaps::new([true, false], move |kind| {
            calls_bg.fetch_add(1, Relaxed);
            if fail_bg.load(Relaxed) { Err("simulated OOM".to_owned()) } else { Ok(kind) }
        });

        let deadline = Instant::now() + Duration::from_secs(2);
        while calls.load(Relaxed) == 0 {
            assert!(Instant::now() < deadline, "factory never called");
            std::thread::sleep(Duration::from_millis(1));
        }
        std::thread::sleep(Duration::from_millis(25));
        assert_eq!(calls.load(Relaxed), 1, "background thread spun after factory error");
        assert!(!spares.has_spare(0));

        // After error clears, an explicit request should succeed.
        fail.store(false, Relaxed);
        spares.request(0);
        let deadline = Instant::now() + Duration::from_secs(2);
        while !spares.has_spare(0) {
            assert!(Instant::now() < deadline, "did not recover after request");
            std::thread::sleep(Duration::from_millis(1));
        }
        assert_eq!(spares.take(0, false), Some(0));
    }
}
