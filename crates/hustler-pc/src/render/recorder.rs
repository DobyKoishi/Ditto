//! What a context of the engine draws and dispatches, recorded into lists of ours (`docs/PC_RENDER.md`, "The recorder").
//!
//! One recorder for each context of the engine, used by the thread that has the context. At a draw it reads the state passes stored in the
//! context ([`super::engine`]), compares it with what its list has, and sets what differs. The engine's bits say only which of its tables
//! changed; everything else is read again each time, so nothing can be forgotten because a bit was missed.
//!
//! **Lists.** A list of ours is one of the things a list of the engine's has its queue do (its *token*: the engine goes on taking, closing and
//! publishing those; [`super::submit`]). Before the engine puts a wait or a write into its list, ours is ended ([`Recorder::end`]): what is
//! drawn then comes behind it, in the next one.
//!
//! **Tables.** A program's word for a table says where the words of its entries lie ([`super::views`]). A ready table of the engine's is a
//! run of persistent records, whose words are always there. One the engine would put together for the draw becomes a run of words of ours:
//! the slot of each persistent view, the short address of constants and raw bytes in the engine's arena, and a slot of the ring for the few
//! other views made for one draw.
use std::collections::HashMap;
use std::hash::{DefaultHasher, Hash, Hasher};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering::Acquire, Ordering::Relaxed, Ordering::Release};
use std::sync::{Arc, Mutex, OnceLock};
use std::time::Instant;

use windows::Win32::Foundation::RECT;
use windows::Win32::Graphics::Direct3D::*;
use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::*;
use windows::core::Interface;

use super::ends::Ends;
use super::engine::{self, Engine, Pipe, Roots, at, block};
use super::fast::{Map, Sum};
use super::kept::Kept;
use super::clock;
use super::crash;
use super::indirect;
use super::layouts::{Bound, ComputeLegality, Range, Tracker};
use super::listing;
use super::pipelines::{Made, Rectangles};
use super::plan::{Plan, Run, Source, StagePlan, WordsAt};
use super::programs::{Program, Programs};
use super::rays::Rays;
use super::records::Says;
use super::resources::{self, Name, What};
use super::slow;
use super::space::{Space, Wants};
use super::targets::Targets;
use super::textures::{Shape, Tex, Textures};
use super::decode::BufferView;
use super::views::{BLOCK, Blocks, Mapped, NULL, RawView, SYSTEM, TITLE, Views, WORDS, short_word};
use crate::d3d::err;
use crate::title::get;

/// A piece of the tables' buffer a recorder writes words and constants to.
const PIECE: u64 = 64 << 10;
/// Zeros that stand for constants and raw bytes nobody bound.
const NOTHING: u64 = 1 << 20;
/// No slot, no place, no value.
const NONE: u32 = u32::MAX;
/// Bytes that are written down of what a program that is looked at reads.
const LOOKED: u64 = 4096;
/// Entries of a table whose layout does not say how many it has.
const UNSAID: u32 = 64;

/// A list of ours that is being recorded.
pub(crate) struct Open {
    pub(crate) list: ID3D12GraphicsCommandList7,
    /// Whatever the lists' keeper wants to know it by.
    pub(crate) number: usize,
    /// Its number in a frame that is written down ([`listing`]).
    pub(crate) name: u64,
    /// The kinds of its work, while the card's time is taken ([`clock`]).
    pub(crate) marks: Vec<u64>,
    /// What its markers stand for, while the runtime keeps its commands ([`crash`]).
    pub(crate) crumbs: Vec<String>,
}

/// What the engine says of textures' states and of memory.
#[derive(Clone, Copy, Debug, PartialEq)]
pub(crate) enum Said {
    /// It wants a texture in a state for the first time in its segment (`written`: shaders write it).
    First { object: usize, range: [u16; 3], written: bool },
    /// A barrier: the layouts before and after, the texture, the part.
    Texture { layouts: [u32; 2], object: usize, sub: [u32; 6] },
    /// Buffers, or all memory: what was written must be seen.
    Memory,
}

/// What the engine says outside a draw or dispatch of ours, from inside functions of its own that a recorder calls or that call one: it is
/// written down here, and the recorder reads it before the next thing it records.
#[derive(Default)]
pub(crate) struct Inbox(Mutex<Vec<Said>>, AtomicBool);

impl Inbox {
    pub(crate) fn put(&self, said: impl IntoIterator<Item = Said>) {
        self.0.lock().unwrap_or_else(|e| e.into_inner()).extend(said);
        self.1.store(true, Release);
    }
    #[inline(always)]
    fn is_empty(&self) -> bool {
        !self.1.load(Acquire)
    }
    fn take(&self, said: &mut Vec<Said>) {
        // Avoid a locked atomic RMW (`xchg`) on the common empty-inbox fast path.
        if self.1.load(Acquire) && self.1.swap(false, Acquire) {
            said.extend(self.0.lock().unwrap_or_else(|e| e.into_inner()).drain(..));
        }
    }
}

/// Returns whether a texture barrier's `before` layout requires a global memory barrier
/// because prior shader or copy writes must become visible.
#[inline(always)]
const fn barrier_needs_memory(before: u32) -> bool {
    matches!(before, 3 | 8 | 10)
}

/// Whether eligible compute dispatches and raytracing builds on graphics contexts may be routed onto
/// D3D12 compute queues. Enabled by default; set `LARP_PC_RENDER_ASYNC_COMPUTE=0` to disable.
fn async_compute_enabled() -> bool {
    static ENABLED: OnceLock<bool> = OnceLock::new();
    *ENABLED.get_or_init(|| !std::env::var("LARP_PC_RENDER_ASYNC_COMPUTE").is_ok_and(|v| v.trim() == "0"))
}

/// Kind of compute work requesting a command list on a graphics context.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum ComputeWork {
    Dispatch,
    Structures,
    Compact,
}

impl ComputeWork {
    /// Whether this work is substantial enough to justify splitting an already-open, worked `DIRECT` list.
    ///
    /// Routine compute `Dispatch` calls stay on the open worked `DIRECT` list to prevent `DIRECT <-> COMPUTE`
    /// ping-ponging and per-frame submit/fence fragmentation. Only heavy raytracing BVH builds (`Structures`)
    /// and compactions (`Compact`) split an open worked `DIRECT` list; routine dispatches still route to
    /// compute queues whenever a fresh list begins (`Fresh`) or an existing compute list is open (`Continued`).
    #[inline]
    pub(crate) const fn worth_splitting_direct(self) -> bool {
        matches!(self, ComputeWork::Structures | ComputeWork::Compact)
    }
}

/// How an eligible compute command transitioned onto a `D3D12_COMMAND_LIST_TYPE_COMPUTE` list.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum ComputeRoute {
    Fresh,
    Continued,
    SplitDirect,
}

/// Why a compute command on a graphics context fell back to a `D3D12_COMMAND_LIST_TYPE_DIRECT` list.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum ComputeFallback {
    Disabled,
    DirectOpen,
    QueriesActive,
    TrackerBound,
    DepthTwin,
    LayoutIllegal,
    CaptureActive,
}

/// Routing decision for a compute command on a graphics context.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum ComputeDecision {
    Route(ComputeRoute),
    Fallback(ComputeFallback),
}

impl ComputeDecision {
    #[inline]
    pub(crate) const fn is_compute(self) -> bool {
        matches!(self, ComputeDecision::Route(_))
    }
}

/// Whether `hash` is one of the DLSS Ray Reconstruction hit-distance / camera capture compute shaders.
#[inline]
pub(crate) fn is_rrhit_capture_hash(hash: u64) -> bool {
    matches!(
        hash,
        crate::dlss::rrhit::RESOLVE_HASH | crate::dlss::rrhit::RESOLVE_ALT_HASH | crate::dlss::rrhit::SPATIAL_HASH
    ) || crate::dlss::rrhit::is_hit_pass_hash(hash)
        || crate::dlss::rrhit::is_trace_camera_hash(hash)
}

/// Pure decision inputs for whether a compute command on a recorder may use a `D3D12_COMMAND_LIST_TYPE_COMPUTE` list.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) struct ComputeEligibility {
    pub(crate) is_compute_context: bool,
    pub(crate) async_compute_enabled: bool,
    pub(crate) open_list_is_direct: bool,
    pub(crate) open_list_is_compute: bool,
    pub(crate) open_direct_worked: bool,
    pub(crate) work: ComputeWork,
    pub(crate) has_open_queries: bool,
    pub(crate) tracker_legality: ComputeLegality,
    pub(crate) needs_graphics_capture: bool,
}

impl ComputeEligibility {
    #[inline]
    pub(crate) const fn decide(self) -> ComputeDecision {
        if self.is_compute_context {
            return ComputeDecision::Route(if self.open_list_is_compute { ComputeRoute::Continued } else { ComputeRoute::Fresh });
        }
        if !self.async_compute_enabled {
            return ComputeDecision::Fallback(ComputeFallback::Disabled);
        }
        if self.has_open_queries {
            return ComputeDecision::Fallback(ComputeFallback::QueriesActive);
        }
        if self.needs_graphics_capture {
            return ComputeDecision::Fallback(ComputeFallback::CaptureActive);
        }
        match self.tracker_legality {
            ComputeLegality::Legal => {}
            ComputeLegality::BoundTargets => return ComputeDecision::Fallback(ComputeFallback::TrackerBound),
            ComputeLegality::DepthTwin => return ComputeDecision::Fallback(ComputeFallback::DepthTwin),
            ComputeLegality::LayoutIllegal => return ComputeDecision::Fallback(ComputeFallback::LayoutIllegal),
        }
        if self.open_list_is_compute {
            return ComputeDecision::Route(ComputeRoute::Continued);
        }
        if !self.open_list_is_direct {
            return ComputeDecision::Route(ComputeRoute::Fresh);
        }
        if !self.open_direct_worked || self.work.worth_splitting_direct() {
            ComputeDecision::Route(ComputeRoute::SplitDirect)
        } else {
            ComputeDecision::Fallback(ComputeFallback::DirectOpen)
        }
    }

    #[cfg(test)]
    #[inline]
    pub(crate) const fn can_use_compute_list(self) -> bool {
        self.decide().is_compute()
    }
}

/// Per-recorder local counters for async compute routing diagnostics (flushed into [`AsyncComputeCounts`] on list end).
#[derive(Default)]
struct AsyncComputeTally {
    routed_dispatch: u64,
    routed_structures: u64,
    routed_compact: u64,
    route_fresh: u64,
    route_continued: u64,
    route_split_direct: u64,
    fallback_disabled: u64,
    fallback_direct_open: u64,
    fallback_queries_active: u64,
    fallback_tracker_bound: u64,
    fallback_depth_twin: u64,
    fallback_layout_illegal: u64,
    fallback_capture_active: u64,
    mid_barrier_split: u64,
}

impl AsyncComputeTally {
    #[inline]
    fn record(&mut self, work: ComputeWork, decision: ComputeDecision) {
        match decision {
            ComputeDecision::Route(route) => {
                match work {
                    ComputeWork::Dispatch => self.routed_dispatch += 1,
                    ComputeWork::Structures => self.routed_structures += 1,
                    ComputeWork::Compact => self.routed_compact += 1,
                }
                match route {
                    ComputeRoute::Fresh => self.route_fresh += 1,
                    ComputeRoute::Continued => self.route_continued += 1,
                    ComputeRoute::SplitDirect => self.route_split_direct += 1,
                }
            }
            ComputeDecision::Fallback(reason) => match reason {
                ComputeFallback::Disabled => self.fallback_disabled += 1,
                ComputeFallback::DirectOpen => self.fallback_direct_open += 1,
                ComputeFallback::QueriesActive => self.fallback_queries_active += 1,
                ComputeFallback::TrackerBound => self.fallback_tracker_bound += 1,
                ComputeFallback::DepthTwin => self.fallback_depth_twin += 1,
                ComputeFallback::LayoutIllegal => self.fallback_layout_illegal += 1,
                ComputeFallback::CaptureActive => self.fallback_capture_active += 1,
            },
        }
    }
}

/// Lightweight atomic diagnostic counters (`Relaxed` ordering) for async compute routing vs. fallback reasons.
#[derive(Default)]
pub(crate) struct AsyncComputeCounts {
    pub(crate) routed_dispatch: AtomicU64,
    pub(crate) routed_structures: AtomicU64,
    pub(crate) routed_compact: AtomicU64,
    pub(crate) route_fresh: AtomicU64,
    pub(crate) route_continued: AtomicU64,
    pub(crate) route_split_direct: AtomicU64,
    pub(crate) fallback_disabled: AtomicU64,
    pub(crate) fallback_direct_open: AtomicU64,
    pub(crate) fallback_queries_active: AtomicU64,
    pub(crate) fallback_tracker_bound: AtomicU64,
    pub(crate) fallback_depth_twin: AtomicU64,
    pub(crate) fallback_layout_illegal: AtomicU64,
    pub(crate) fallback_capture_active: AtomicU64,
    pub(crate) mid_barrier_split: AtomicU64,
}

impl AsyncComputeCounts {
    fn take(&self, tally: &mut AsyncComputeTally) {
        let t = std::mem::take(tally);
        let add = |dst: &AtomicU64, v: u64| {
            if v != 0 {
                dst.fetch_add(v, Relaxed);
            }
        };
        add(&self.routed_dispatch, t.routed_dispatch);
        add(&self.routed_structures, t.routed_structures);
        add(&self.routed_compact, t.routed_compact);
        add(&self.route_fresh, t.route_fresh);
        add(&self.route_continued, t.route_continued);
        add(&self.route_split_direct, t.route_split_direct);
        add(&self.fallback_disabled, t.fallback_disabled);
        add(&self.fallback_direct_open, t.fallback_direct_open);
        add(&self.fallback_queries_active, t.fallback_queries_active);
        add(&self.fallback_tracker_bound, t.fallback_tracker_bound);
        add(&self.fallback_depth_twin, t.fallback_depth_twin);
        add(&self.fallback_layout_illegal, t.fallback_layout_illegal);
        add(&self.fallback_capture_active, t.fallback_capture_active);
        add(&self.mid_barrier_split, t.mid_barrier_split);
    }

    #[cfg(test)]
    pub(crate) fn record(&self, work: ComputeWork, decision: ComputeDecision) {
        let mut tally = AsyncComputeTally::default();
        tally.record(work, decision);
        self.take(&mut tally);
    }

    pub(crate) fn line(&self) -> String {
        let n = |v: &AtomicU64| v.load(Relaxed);
        let (rd, rs, rc) = (n(&self.routed_dispatch), n(&self.routed_structures), n(&self.routed_compact));
        let routed = rd + rs + rc;
        let (rf, rcont, rsplit) = (n(&self.route_fresh), n(&self.route_continued), n(&self.route_split_direct));
        let (fdis, fopen, fq, fbound, ftwin, flay, fcap) = (
            n(&self.fallback_disabled),
            n(&self.fallback_direct_open),
            n(&self.fallback_queries_active),
            n(&self.fallback_tracker_bound),
            n(&self.fallback_depth_twin),
            n(&self.fallback_layout_illegal),
            n(&self.fallback_capture_active),
        );
        let fallback = fdis + fopen + fq + fbound + ftwin + flay + fcap;
        let mid = n(&self.mid_barrier_split);
        format!(
            "async compute: routed {routed} (dispatch {rd}, structures {rs}, compact {rc}; fresh {rf}, continued {rcont}, split_direct {rsplit}); \
             fallback {fallback} (disabled {fdis}, direct_open {fopen}, queries_active {fq}, tracker_bound {fbound}, depth_twin {ftwin}, \
             layout_illegal {flay}, capture_active {fcap}; mid_barrier_split {mid})"
        )
    }
}

/// Compacts genuinely redundant entries within a single barrier batch (with zero GPU commands between
/// them): multiple `Said::Memory` entries collapse to one, and consecutive identical texture/first-use
/// entries collapse to one. Distinct layouts, subresources, objects, and all memory barriers are kept.
fn compact_said(said: &mut Vec<Said>) {
    if said.len() <= 1 {
        return;
    }
    let mut write = 0usize;
    let mut seen_memory = false;
    let mut prev_non_mem: Option<Said> = None;
    for read in 0..said.len() {
        let item = said[read];
        match item {
            Said::Memory => {
                if seen_memory {
                    continue;
                }
                seen_memory = true;
            }
            Said::Texture { .. } | Said::First { .. } => {
                if prev_non_mem == Some(item) {
                    continue;
                }
                prev_non_mem = Some(item);
            }
        }
        said[write] = item;
        write += 1;
    }
    said.truncate(write);
}

/// The barriers that wait in the engine's block at `b`; they are taken out of it.
///
/// # Safety
/// `b` is a block of a context of the engine's, on the thread that records into it.
pub(crate) unsafe fn waiting(b: usize, said: &mut Vec<Said>) {
    // SAFETY: the caller's; groups and records as the engine wrote them ([`block`]).
    unsafe {
        let groups = get::<u32>(b + block::GROUP_COUNT);
        if groups == 0 {
            return;
        }
        let mut pushed_memory = false;
        for g in 0..groups as usize {
            let group = b + block::GROUPS + 16 * g;
            let (kind, count, records) = (get::<u32>(group), get::<u32>(group + 4), get::<usize>(group + 8));
            if kind != 1 {
                if !pushed_memory {
                    said.push(Said::Memory);
                    pushed_memory = true;
                }
                continue;
            }
            said.extend((0..count as usize).map(|i| {
                let record = records + 64 * i;
                Said::Texture { layouts: get(record + 16), object: get(record + 24), sub: get(record + 32) }
            }));
        }
        ((b + block::GROUP_COUNT) as *mut [u64; 2]).write([0; 2]);
        ((b + block::GROUP_ROOM) as *mut u64).write(0);
    }
}

/// Who keeps our lists and runs them in the engine's order ([`super::submit`]).
pub(crate) trait Lists: Send + Sync {
    /// `compute`: for the context of a compute queue.
    fn open(&self, compute: bool) -> Result<Open, String>;
    /// The list is closed and runs in front of the engine's list `token`.
    fn send(&self, open: Open, token: usize);
    /// Nothing in it is worth running.
    fn waste(&self, open: Open);
    /// Runs `f` when there is no list that was begun and that the card is not through with; none is begun meanwhile. An error: it did not come to
    /// that soon; so many were not sent yet, and so many the card had.
    fn still(&self, f: &mut dyn FnMut()) -> Result<(), [usize; 2]>;
    /// Whether the card is through with every list that was begun before `when`, and none of those is still being recorded.
    fn through(&self, when: Instant) -> bool;
}

/// Everything recorders share.
pub(crate) struct Renderer {
    pub(crate) device: ID3D12Device,
    pub(crate) engine: Engine,
    pub(crate) space: Arc<Space>,
    pub(crate) textures: Arc<Textures>,
    pub(crate) views: Arc<Views>,
    /// Pieces of the tables' buffer behind the persistent words.
    pieces: Blocks,
    pub(crate) programs: Programs,
    pub(crate) lists: Arc<dyn Lists>,
    pub(crate) ends: Ends,
    uploads: Uploads,
    queries: Queries,
    /// Indirect arguments: draws, indexed draws, dispatches, mesh draws.
    signatures: [ID3D12CommandSignature; 4],
    /// Lazily compiled GPU compute clamp for indirect arguments.
    indirect_clamp: OnceLock<Option<indirect::Clamp>>,
    nothing: Mapped,
    pub(crate) kept: Kept,
    pub(crate) rays: Rays,
    pub(crate) counts: Counts,
    pub(crate) async_compute: AsyncComputeCounts,
    whys: Mutex<HashMap<String, u64>>,
}

/// Makes the numbers since the start ([`Counts`], for all recorders) and those a recorder has counted since it gave its own in ([`Tally`]). A line
/// of the processor's cache that several threads write costs each of them more than the work that is counted there.
macro_rules! counts {
    ($($(#[$doc:meta])* $name:ident,)*) => {
        /// Since the start.
        #[derive(Default)]
        pub(crate) struct Counts {
            $($(#[$doc])* pub(crate) $name: AtomicU64,)*
        }

        #[derive(Default)]
        pub(crate) struct Tally {
            $($name: u64,)*
        }

        impl Counts {
            fn take(&self, tally: &mut Tally) {
                let t = std::mem::take(tally);
                $(if t.$name != 0 {
                    self.$name.fetch_add(t.$name, Relaxed);
                })*
            }
        }
    };
}

counts! {
    /// Calls with barriers, the layouts they change, and of those what a list began with and what copies did.
    barriers,
    changes,
    entered,
    handed,
    draws,
    dispatches,
    indirect,
    clears,
    /// Those of a depth or stencil through a view that only tests it: nothing is cleared.
    kept,
    copies,
    lists,
    wasted,
    /// Left out: no target or no program (those the engine has not made a pipeline for yet: it leaves them out too), a quad mask that
    /// leaves nothing.
    left_out,
    not_made,
    masked,
    /// Tables put together for a draw, their words, and ready ones that needed words of their own.
    tables,
    table_words,
    ready_copied,
    /// Tables the engine has made itself, bound anew.
    ready,
    runs,
    runs_kept,
    /// Those that lie in a row already, and those another draw of the frame had copied.
    runs_in_place,
    runs_again,
    /// Entries of ready tables the engine has written.
    ready_written,
    /// Constants copied for a list, and their bytes.
    beside,
    beside_bytes,
}

impl Renderer {
    #[expect(clippy::too_many_arguments, reason = "the parts it is made of")]
    pub(crate) fn new(
        device: &ID3D12Device,
        engine: Engine,
        space: Arc<Space>,
        textures: Arc<Textures>,
        views: Arc<Views>,
        programs: Programs,
        lists: Arc<dyn Lists>,
    ) -> Result<Renderer, String> {
        let signature = |kind, stride| {
            let argument = D3D12_INDIRECT_ARGUMENT_DESC { Type: kind, ..Default::default() };
            let desc = D3D12_COMMAND_SIGNATURE_DESC { ByteStride: stride, NumArgumentDescs: 1, pArgumentDescs: &argument, NodeMask: 0 };
            let mut s: Option<ID3D12CommandSignature> = None;
            // SAFETY: the description lives for the call.
            unsafe { device.CreateCommandSignature(&desc, None, &mut s) }.map_err(err("an indirect signature"))?;
            s.ok_or_else(|| "no indirect signature".to_owned())
        };
        let of = Arc::downgrade(&views);
        textures.on_birth(Box::new(move |object| {
            if let Some(views) = of.upgrade() {
                views.born(object);
            }
        }));
        let of = Arc::downgrade(&space);
        textures.on_leaving(Box::new(move |address, len| {
            if let Some(space) = of.upgrade() {
                space.no_longer(address, len);
            }
        }));
        let (of, all) = (Arc::downgrade(&views), lists.clone());
        textures.on_want_of_room(Box::new(move |these| {
            all.still(&mut || {
                if let Some(views) = of.upgrade() {
                    views.let_go_of(these);
                }
            })
        }));
        Ok(Renderer {
            signatures: [
                signature(D3D12_INDIRECT_ARGUMENT_TYPE_DRAW, 16)?,
                signature(D3D12_INDIRECT_ARGUMENT_TYPE_DRAW_INDEXED, 20)?,
                signature(D3D12_INDIRECT_ARGUMENT_TYPE_DISPATCH, 12)?,
                signature(D3D12_INDIRECT_ARGUMENT_TYPE_DISPATCH_MESH, 12)?,
            ],
            indirect_clamp: OnceLock::new(),
            pieces: Blocks::new((views.tables.bytes - WORDS) / PIECE),
            nothing: Mapped::new(device, NOTHING)?,
            kept: Kept::new(space.clone()),
            rays: Rays::new(device, space.mapper())?,
            uploads: Uploads::new(device),
            queries: Queries::default(),
            device: device.clone(),
            engine,
            space,
            textures,
            views,
            programs,
            lists,
            ends: Ends::default(),
            counts: Counts::default(),
            async_compute: AsyncComputeCounts::default(),
            whys: Mutex::default(),
        })
    }

    /// The texture of an object, if something was done with it so far or is now (`written`: shaders are to write it).
    pub(crate) fn texture(&self, object: usize, written: bool) -> Option<Arc<Tex>> {
        let there = self.textures.get(object);
        if there.is_some() || !written {
            return there;
        }
        match resources::what(object) {
            Some(What::Texture { desc, .. }) if Shape::of(&desc).drawn() => self.textures.of(object, &desc),
            _ => None,
        }
    }

    /// The texture of the API object `object` is one the card writes: what is in it is in ours, and not in the title's memory.
    pub(crate) fn draws(&self, object: usize) -> bool {
        let drawn = || matches!(resources::what(object), Some(What::Texture { desc, .. }) if Shape::of(&desc).drawn());
        match self.textures.get(object) {
            Some(t) => !t.depth() && t.title.samples == 1,
            None => drawn(),
        }
    }

    /// Counts why something was not drawn, or not as the engine wants it.
    pub(crate) fn why(&self, why: &str) {
        let mut n = self.whys.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(c) = n.get_mut(why) {
            *c += 1;
        } else if n.len() < 200 {
            tracing::warn!(why, "PC renderer: something is not drawn as the engine wants it (counted from here on)");
            n.insert(why.to_owned(), 1);
        }
    }

    /// The same, and says the first few whole.
    pub(crate) fn why_of(&self, why: &str, what: impl FnOnce() -> String) {
        let first = self.whys.lock().unwrap_or_else(|e| e.into_inner()).get(why).is_none_or(|n| *n < 6);
        if first {
            tracing::info!(what = what(), why, "PC renderer: for example");
        }
        self.why(why);
    }

    /// The bytes at a title address as the card has them now, for people: 16 a line, as words and as numbers.
    fn bytes_at(&self, address: u64, len: u64) -> String {
        let len = len.min(LOOKED) & !3;
        let mut words = vec![0u32; (len / 4) as usize];
        // SAFETY: the room is that large. (Somebody may write the bytes meanwhile: they are for people to look at.)
        if !unsafe { self.space.read(address, words.as_mut_ptr().cast(), len) } {
            return "  no memory\n".into();
        }
        let mut text = String::new();
        for (i, row) in words.chunks(4).enumerate() {
            let hex: Vec<String> = row.iter().map(|w| format!("{w:08x}")).collect();
            let numbers: Vec<String> = row.iter().map(|&w| format!("{:.6e}", f32::from_bits(w))).collect();
            text.push_str(&format!("  {:4x}: {} | {}\n", 16 * i, hex.join(" "), numbers.join(" ")));
        }
        text
    }

    /// What a view's record says, for people.
    ///
    /// # Safety
    /// A record of the engine's, or 0.
    pub(crate) unsafe fn of_record(&self, record: u64) -> String {
        if record == 0 {
            return "-".into();
        }
        let of = |resource: Name| match resource.what() {
            Some(What::Buffer { address, bytes }) => format!("buffer {:#x}+{bytes:#x}", self.space.title_address(address)),
            Some(What::Texture { desc, .. }) => match self.textures.get(resource.object) {
                Some(t) => format!("tex{}", t.id),
                None => format!("file({}x{} format {})", desc[4], desc[6], desc[8]),
            },
            None => format!("nobody's {:#x}", resource.object),
        };
        // SAFETY: the caller's.
        unsafe {
            match self.views.read(record) {
                Some(Says::Constant { address, size }) => format!("{:#x}+{size:#x}", self.space.title_address(address)),
                Some(Says::Shader { resource, desc } | Says::Unordered { resource, desc }) => {
                    let words = desc.filter(|d| d[1] == 1 || self.textures.get(resource.object).is_none());
                    of(resource) + &words.map_or(String::new(), |d| format!("{d:x?}").replace(", ", ","))
                }
                Some(Says::Placed { resource, desc, .. }) => {
                    let address = u64::from(desc[10]) | u64::from(desc[11]) << 32;
                    let ours = || {
                        let object = self.textures.target_at(address).or_else(|| self.textures.copied_at(address))?;
                        self.textures.get(object).map(|t| format!("tex{}", t.id))
                    };
                    match ours().filter(|_| resource[0] != D3D12_RESOURCE_DIMENSION_BUFFER.0 as u32) {
                        Some(tex) => format!("{tex}@{address:#x}[{:x},{:x}]", desc[0], desc[1]),
                        None => format!("placed({}x{},f{},{address:#x})", resource[4], resource[6], desc[0]),
                    }
                }
                None => format!("nothing{:x?}", get::<[u32; 8]>(record as usize)).replace(", ", ","),
            }
        }
    }

    /// The engine ended a frame. What is given back by the number of frames goes on if it counts ([`super::ends`]).
    pub(crate) fn frame(&self) {
        super::card::look();
        if !self.ends.frame(Instant::now(), |when| self.lists.through(when)) {
            return;
        }
        self.pieces.frame();
        self.kept.frame();
        self.uploads.frame();
        self.space.frame();
        self.textures.frame();
        self.views.frame();
        self.rays.frame();
    }

    pub(crate) fn line(&self) -> String {
        let c = &self.counts;
        let n = |v: &AtomicU64| v.load(Relaxed);
        let mut whys: Vec<(String, u64)> = self.whys.lock().unwrap_or_else(|e| e.into_inner()).iter().map(|(k, v)| (k.clone(), *v)).collect();
        whys.sort_by_key(|(_, c)| std::cmp::Reverse(*c));
        whys.truncate(16);
        format!(
            "recorded: {} draws, {} dispatches ({} of both with arguments of the card's), {} clears ({} of a depth that is only tested: kept), {} copies in {} lists ({} with nothing in them); left out {} ({} of them because the engine has no pipeline for them yet) and {} by \
             their quad mask; {} tables of {} words, {} ready ones ({} copied); {} runs of views copied, {} kept, {} in place, {} copied before in the frame; {} entries of ready tables written; {} constants copied for a list ({} KiB); pieces: at most {} a frame, {} too \
             many; {whys:?}",
            n(&c.draws),
            n(&c.dispatches),
            n(&c.indirect),
            n(&c.clears),
            n(&c.kept),
            n(&c.copies),
            n(&c.lists),
            n(&c.wasted),
            n(&c.left_out),
            n(&c.not_made),
            n(&c.masked),
            n(&c.tables),
            n(&c.table_words),
            n(&c.ready),
            n(&c.ready_copied),
            n(&c.runs),
            n(&c.runs_kept),
            n(&c.runs_in_place),
            n(&c.runs_again),
            n(&c.ready_written),
            n(&c.beside),
            n(&c.beside_bytes) >> 10,
            n(&self.pieces.most),
            n(&self.pieces.over),
        ) + &format!(
            "; {} barriers with {} changes of layouts ({} at the beginning of a list, {} by a copy)",
            n(&c.barriers),
            n(&c.changes),
            n(&c.entered),
            n(&c.handed)
        )
    }
}

/// What a draw draws.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Work {
    Vertices { count: u32, instances: u32, first: u32 },
    Indices { count: u32, instances: u32, first: u32, base: i32 },
    Groups { count: u32 },
    /// Arguments the card reads at a title address: of [`Work::Vertices`], [`Work::Indices`] or [`Work::Groups`] (0, 1, 3).
    Indirect { kind: usize, address: u64 },
}

/// Where a table's entry leads.
#[derive(Clone, Copy, Debug)]
struct Cell {
    /// The engine's record (0: nobody bound anything and the layout does not say what stands for it).
    record: u64,
    /// Its slot in our heap, or [`NONE`]: a view made for one draw that none was made for yet.
    slot: u32,
    /// The word with its short address, 0 where it has none (persistent records: ask their slot).
    short: u32,
    /// The card's address of its bytes (0: no bytes).
    va: u64,
    /// Whether `slot`, `short` and `va` are found out.
    known: bool,
}

const EMPTY: Cell = Cell { record: 0, slot: NULL, short: 0, va: 0, known: true };

/// Pixel program drawing distant lit building windows (reads dispatch-written visibility & args without an engine barrier).
const FAR_WINDOWS: u64 = 0xa09d_cf11_2c93_45a7;

fn waits_for_windows(pixel: Option<u64>, work: Work) -> bool {
    pixel == Some(FAR_WINDOWS) && matches!(work, Work::Indirect { .. })
}

/// Which table words a cached entry of a table holds: the plan and stage whose special entries it was built for, the
/// title's slot and whether raw views carry their shift.
#[derive(Clone, Copy, PartialEq, Eq)]
struct WordsKey {
    packed: bool,
    plan: usize,
    stage: u32,
    slot: u8,
}

/// One of the engine's tables as it is bound now.
#[derive(Default)]
struct Table {
    /// What it was made from: the layout and the ready table's address.
    layout: usize,
    ready: u64,
    dirty: bool,
    /// The slot of the first record of a ready table; [`NONE`]: the cells say what is in it.
    run: u32,
    cells: Vec<Cell>,
    /// A number no other content has (0: there is no table).
    stamp: u64,
    /// Words written for it: for whose special entries, and where.
    words: Vec<(WordsKey, u64)>,
}

impl Table {
    /// Clears logical state while retaining backing heap allocations.
    fn none(&mut self) {
        self.cells.clear();
        self.words.clear();
        *self = Table { dirty: true, run: NONE, cells: std::mem::take(&mut self.cells), words: std::mem::take(&mut self.words), ..Default::default() };
    }
}

/// What one kind of root arguments is set to in the list.
struct Set {
    signature: usize,
    system: bool,
    values: [u64; 64],
    /// Bitmask of parameters in `values` already set for the current signature.
    valid: u64,
    /// The root constants: at which parameter and how many ([`NONE`]: none yet), and the words. (A stage has one block of them, and there are two at most.)
    blocks: [(u32, u32); 2],
    words: [[u32; 64]; 2],
}

impl Default for Set {
    fn default() -> Self {
        Set { signature: 0, system: false, values: [0; 64], valid: 0, blocks: [(NONE, 0); 2], words: [[0; 64]; 2] }
    }
}

impl Set {
    /// Another root signature is set: nothing of its arguments is.
    fn anew(&mut self, signature: usize) {
        (self.signature, self.system, self.valid, self.blocks) = (signature, false, 0, [(NONE, 0); 2]);
    }

    /// The constants at a parameter are to be these. Whether they are already.
    #[inline]
    fn has(&mut self, param: u32, words: &[u32]) -> bool {
        let n = if self.blocks[0].0 == param {
            0
        } else if self.blocks[1].0 == param {
            1
        } else if self.blocks[0].0 == NONE {
            0
        } else if self.blocks[1].0 == NONE {
            1
        } else {
            return false;
        };
        let kept = &mut self.words[n][..words.len()];
        if self.blocks[n] == (param, words.len() as u32) && *kept == *words {
            return true;
        }
        self.blocks[n] = (param, words.len() as u32);
        kept.copy_from_slice(words);
        false
    }
}

/// Combined dirty-bit mask for all four engine descriptor tables (`0xf0ff`).
const ALL_TABLE_BITS: u64 = engine::table_bits(0) | engine::table_bits(1) | engine::table_bits(2) | engine::table_bits(3);

/// Hoisted bitmask of title slots referenced by a stage's `halves` list (`u64::MAX` if any slot >= 64).
#[inline]
fn halves_slot_mask(halves: &[(u8, u32)]) -> u64 {
    let mut mask = 0u64;
    for &(slot, _) in halves {
        if slot < 64 {
            mask |= 1u64 << slot;
        } else {
            return u64::MAX;
        }
    }
    mask
}

/// Direct slot-indexed lookup and hoisted bitmasks for a pipe's active root tables.
#[derive(Clone, Copy)]
struct RootTableCache {
    tables: [(usize, u8); 4],
    slot_to_table: [u8; 64],
    table_slot_bits: [u64; 4],
    active_mask: u8,
    has_high_slot: bool,
}

impl Default for RootTableCache {
    fn default() -> Self {
        Self {
            tables: [(0, 0); 4],
            slot_to_table: [u8::MAX; 64],
            table_slot_bits: [0; 4],
            active_mask: 0,
            has_high_slot: false,
        }
    }
}

impl RootTableCache {
    #[inline]
    fn sync(&mut self, tables: &[(usize, u8); 4]) {
        if self.tables == *tables {
            return;
        }
        self.tables = *tables;
        self.slot_to_table = [u8::MAX; 64];
        self.table_slot_bits = [0; 4];
        self.active_mask = 0;
        self.has_high_slot = false;
        for (i, &(layout, slot)) in tables.iter().enumerate() {
            if layout == 0 {
                continue;
            }
            self.active_mask |= 1u8 << i;
            if slot < 64 {
                if self.slot_to_table[slot as usize] == u8::MAX {
                    self.slot_to_table[slot as usize] = i as u8;
                }
                self.table_slot_bits[i] = 1u64 << slot;
            } else {
                self.has_high_slot = true;
                self.table_slot_bits[i] = u64::MAX;
            }
        }
    }

    #[inline(always)]
    fn table_at(&self, slot: u8, roots: &Roots) -> Option<usize> {
        if slot < 64 {
            let idx = self.slot_to_table[slot as usize];
            (idx != u8::MAX).then_some(idx as usize)
        } else if self.has_high_slot {
            roots.table_at(slot)
        } else {
            None
        }
    }

    #[inline(always)]
    fn run_stamps(&self, slot_mask: u64, tables: &[Table; 4]) -> [u64; 4] {
        [
            if slot_mask & self.table_slot_bits[0] != 0 { tables[0].stamp } else { 0 },
            if slot_mask & self.table_slot_bits[1] != 0 { tables[1].stamp } else { 0 },
            if slot_mask & self.table_slot_bits[2] != 0 { tables[2].stamp } else { 0 },
            if slot_mask & self.table_slot_bits[3] != 0 { tables[3].stamp } else { 0 },
        ]
    }
}

#[derive(Clone, Copy)]
enum Kind {
    Constants,
    Shader,
    Unordered,
    Views,
}

/// The fixed state the list has.
#[derive(Default, PartialEq, Clone, Copy)]
struct Fixed {
    viewport: Option<[u32; 6]>,
    raw_scissor: Option<[i32; 4]>,
    scissor: Option<[i32; 4]>,
    blend: Option<[u32; 4]>,
    stencil: Option<u32>,
    bounds: Option<[u32; 2]>,
    topology: Option<i32>,
    index: Option<(u64, u32, bool)>,
}

/// See the module.
pub(crate) struct Recorder {
    r: Arc<Renderer>,
    ctx: usize,
    /// The engine's block of the context's queue.
    block: usize,
    compute_queue: bool,
    /// Engine closed its list for another inside the same segment; our list stays open for the next one.
    loose: bool,
    open: Option<Open>,
    /// Whether `self.open` is a `D3D12_COMMAND_LIST_TYPE_COMPUTE` list.
    open_compute: bool,
    /// The engine's list that has ours run.
    token: usize,
    /// Our list's number and the calls written down of it ([`listing`]).
    number: u64,
    calls: u32,
    inbox: Arc<Inbox>,
    /// Reusable scratch buffer for [`Self::barriers`].
    said: Vec<Said>,
    /// Something was recorded that is worth running.
    worked: bool,
    pub(crate) tracker: Tracker,
    tally: Tally,
    async_compute_tally: AsyncComputeTally,
    /// Graphics, compute.
    sets: [Set; 2],
    tables: [[Table; 4]; 2],
    root_cache: [RootTableCache; 2],
    stamps: u64,
    fixed: Fixed,
    vertices: Vec<D3D12_VERTEX_BUFFER_VIEW>,
    state: usize,
    targets: Targets,
    /// The targets bound in the list are the context's (views and depth's sampled byte).
    targets_of: Option<([usize; 9], u32)>,
    /// Last G-buffer target set seen for `targets_of`, kept so cache hits refresh its frame number.
    gbuffer_cached: Option<crate::dlss::gbuffer::Captured>,
    bound: Vec<Bound>,
    /// The engine's pipeline record of the last draw, and the program of the API object in use.
    object: usize,
    program: Option<(usize, Arc<Program>)>,
    /// Runs of views put together in this list, with their raw views' shifts: by run and the tables' stamps.
    runs: Map<(usize, [u64; 4]), (u32, u32)>,
    /// Runs of views copied in a frame, keyed by 64-bit hash into `copies_buf` to avoid per-run heap allocations.
    copies: Map<u64, (u32, u16, u32)>,
    copies_buf: Vec<u32>,
    /// How often textures went from under the views so far ([`Views::let_go_of`]): copies from before that may show one.
    went: u64,
    /// The frame in which the piece and the block of the ring were taken.
    frame: u64,
    /// Constants copied for this list, by the title's address and size: their places in the tables' buffer.
    beside: Map<(u64, u32), (u64, u64)>,
    /// Queries that have begun in this list.
    asking: Vec<Asking>,
    /// Our piece of the tables' buffer and our block of the ring, and what is used of them.
    piece: (u64, u64),
    ring: (u64, u32),
    /// What builds of structures work in.
    bench: Option<structures::Bench>,
    /// Transient buffer view decoded in [`Self::look_up`] for [`Self::slot_of`] to reuse without decoding twice.
    last_view: Option<(u64, BufferView)>,
    /// Reusable scratch for tables larger than the 64-entry stack fast path.
    word_scratch: Vec<u32>,
    /// Per-list scratch and budget buffers for on-GPU indirect argument clamping.
    indirect_scratch: indirect::ScratchPool,
}

/// Reads a `T` of the context.
macro_rules! ctx {
    ($s:expr, $at:expr) => {
        peek($s.ctx + $at)
    };
    ($s:expr, $at:expr, $t:ty) => {
        peek::<$t>($s.ctx + $at)
    };
}

/// See [`ctx`].
#[inline(always)]
fn peek<T: Copy>(place: usize) -> T {
    // SAFETY: a place in the context, whose thread we are on (every caller's promise).
    unsafe { get(place) }
}

#[path = "transfer.rs"]
mod transfer;
use transfer::{Asking, Queries, Uploads};
#[path = "structures.rs"]
mod structures;

impl Recorder {
    /// `compute_queue`: the context records for a compute queue.
    pub(crate) fn new(r: Arc<Renderer>, ctx: usize, compute_queue: bool, inbox: Arc<Inbox>) -> Result<Recorder, String> {
        Ok(Recorder {
            targets: Targets::new(&r.device)?,
            r,
            ctx,
            block: ctx + if compute_queue { engine::COMPUTE_BLOCK } else { engine::GRAPHICS_BLOCK },
            compute_queue,
            loose: false,
            open: None,
            open_compute: false,
            token: 0,
            number: 0,
            calls: 0,
            inbox,
            said: Vec::new(),
            worked: false,
            tracker: Tracker::default(),
            tally: Tally::default(),
            async_compute_tally: AsyncComputeTally::default(),
            sets: Default::default(),
            tables: Default::default(),
            root_cache: Default::default(),
            stamps: 0,
            fixed: Fixed::default(),
            vertices: Vec::new(),
            state: 0,
            targets_of: None,
            gbuffer_cached: None,
            bound: Vec::new(),
            object: 0,
            program: None,
            runs: Map::default(),
            copies: Map::default(),
            copies_buf: Vec::new(),
            went: 0,
            frame: 0,
            beside: Map::default(),
            asking: Vec::new(),
            piece: (0, PIECE),
            ring: (0, BLOCK),
            bench: None,
            last_view: None,
            word_scratch: Vec::new(),
            indirect_scratch: indirect::ScratchPool::default(),
        })
    }

    pub(crate) fn renderer(&self) -> Arc<Renderer> {
        self.r.clone()
    }

    /// The same for the time of a call, without another count of it: all threads that record would change that count, in one line of the
    /// processor's cache, dozens of times a draw.
    #[inline(always)]
    pub(super) fn shared<'a>(&self) -> &'a Renderer {
        // SAFETY: `self.r` is there until the recorder is gone and never becomes another; nobody keeps this longer than the call it is asked in.
        unsafe { &*Arc::as_ptr(&self.r) }
    }

    /// The work recorded from here on is of this kind ([`clock`], [`crash`]).
    #[inline]
    pub(super) fn mark(&mut self, kind: u64, name: impl Fn() -> String) {
        self.crumb(&name);
        if let Some(clock) = clock::running()
            && let Some(open) = &mut self.open
        {
            clock.mark(open, kind, name);
        }
    }

    /// Says of what comes next what it is, for when the card stops at it ([`crash`]).
    #[inline]
    pub(super) fn crumb(&mut self, name: impl Fn() -> String) {
        if crash::on()
            && let Some(open) = &mut self.open
        {
            crash::mark(open, name());
        }
    }

    /// Gives in what was counted here.
    pub(super) fn tell(&mut self) {
        let c = std::mem::take(&mut self.tracker.counts);
        self.tally.barriers += c.emitted;
        self.tally.changes += c.textures;
        self.tally.entered += c.entered;
        self.tally.handed += c.handed;
        self.r.counts.take(&mut self.tally);
        self.r.async_compute.take(&mut self.async_compute_tally);
    }

    fn put<T>(&self, at: usize, value: T) {
        // SAFETY: a place in the context, whose thread we are on (every caller's promise).
        unsafe { ((self.ctx + at) as *mut T).write(value) }
    }

    /// Where the arguments of an indirect draw or dispatch lie: `offset` bytes into a buffer of the engine's.
    ///
    /// # Safety
    /// `buffer` is a buffer object of the engine's, alive for the call.
    pub(crate) unsafe fn arguments_in(&self, buffer: usize, offset: u32) -> u64 {
        // SAFETY: the caller's.
        unsafe { (self.r.engine.address_of)(buffer) + transfer::within(buffer) + u64::from(offset) }
    }

    /// The list, as long as one is open.
    fn list(&self) -> ID3D12GraphicsCommandList7 {
        self.open.as_ref().expect("a list is open").list.clone()
    }

    /// Whether the currently open command list is a `D3D12_COMMAND_LIST_TYPE_COMPUTE` list.
    #[inline(always)]
    pub(super) fn list_is_compute(&self) -> bool {
        self.open.as_ref().map_or(self.compute_queue, |_| self.open_compute)
    }

    /// Emits pending barriers using sync/layout flags legal for the currently open command list type.
    #[inline]
    pub(super) fn emit_barriers(&mut self, list: &ID3D12GraphicsCommandList7) {
        self.tracker.emit_for(list, self.list_is_compute());
    }

    /// Read-only peek of whether the current context's compute program is one of the DLSS RR capture hashes.
    ///
    /// # Safety
    /// See [`Self::begin`].
    unsafe fn peek_dispatch_needs_rrhit_capture(&self) -> bool {
        // SAFETY: the caller's.
        let program: usize = ctx!(self, at::PROGRAM);
        let object = if program == 0 || unsafe { get::<u64>(program + 0x50) } & 0x300_0000_0000_0000 == 0x200_0000_0000_0000 {
            0
        } else {
            // SAFETY: live engine program descriptor.
            unsafe { get::<usize>(program + 0x120) }
        };
        if object == 0 {
            return false;
        }
        if let Some((o, p)) = &self.program
            && *o == object
        {
            return p.compute_hash().is_some_and(is_rrhit_capture_hash);
        }
        self.r.programs.of(object).and_then(|p| p.compute_hash()).is_some_and(is_rrhit_capture_hash)
    }

    /// Drains pending engine barriers and determines whether an upcoming compute command may open or
    /// continue a `D3D12_COMMAND_LIST_TYPE_COMPUTE` list without violating D3D12 queue legality.
    ///
    /// # Safety
    /// See [`Self::begin`].
    pub(super) unsafe fn prepare_compute_list(&mut self, work: ComputeWork, needs_graphics_capture: bool) -> bool {
        if self.compute_queue {
            return true;
        }
        // SAFETY: the caller's.
        unsafe { self.barriers() };
        let open_list_is_compute = self.open.is_some() && self.open_compute;
        let open_list_is_direct = self.open.is_some() && !self.open_compute;
        // When no list is open or a DIRECT list is open, `begin_as(true)` will close the DIRECT list
        // (`leave()` + `emit_for(false)`) before `enter()` opens a fresh COMPUTE list.
        let will_close_direct = !open_list_is_compute;
        let decision = ComputeEligibility {
            is_compute_context: self.compute_queue,
            async_compute_enabled: async_compute_enabled(),
            open_list_is_direct,
            open_list_is_compute,
            open_direct_worked: self.worked,
            work,
            has_open_queries: !self.asking.is_empty(),
            tracker_legality: self.tracker.compute_legality(will_close_direct),
            needs_graphics_capture,
        }
        .decide();
        self.async_compute_tally.record(work, decision);
        decision.is_compute()
    }

    /// Opens a list of ours: the next thing the engine's list has its queue do ([`super::submit::Order`]). `false`: there is none to be had.
    ///
    /// # Safety
    /// This and every other `unsafe` function here: the recorder's context is one of the engine's, and this is the thread that records
    /// into it.
    pub(crate) unsafe fn begin(&mut self) -> bool {
        // SAFETY: the caller's.
        unsafe { self.begin_as(self.compute_queue) }
    }

    /// Opens a list of ours of the requested queue kind (`want_compute`: `D3D12_COMMAND_LIST_TYPE_COMPUTE`).
    /// If a list of the opposite kind is currently open, it is cleanly closed and submitted first.
    ///
    /// # Safety
    /// See [`Self::begin`].
    pub(super) unsafe fn begin_as(&mut self, want_compute: bool) -> bool {
        if self.open.is_some() && self.open_compute != want_compute {
            self.end();
        }
        let r = self.shared();
        let list = self.block + block::LIST;
        let take = if self.compute_queue { r.engine.take_async } else { r.engine.take };
        // SAFETY: the caller's; the engine's own functions for a block of a context of its.
        unsafe {
            let token = get::<usize>(list);
            if self.open.is_some() {
                if self.loose && token != 0 {
                    (self.loose, self.token) = (false, token);
                }
                if token == self.token || self.loose {
                    return true;
                }
                // (The engine closed its list without telling us: a way out we do not know.)
                r.why("a list of the engine's went before ours was ended");
                self.end();
            }
            if get::<usize>(list) == 0 {
                take(self.block);
            }
            self.token = get::<usize>(list);
        }
        if self.token == 0 {
            r.why("no list of the engine's to run ours in front of");
            return false;
        }
        match r.lists.open(want_compute) {
            Ok(mut open) => {
                self.number = listing::number();
                open.name = self.number;
                // SAFETY: a fresh list of ours; heaps that live as long as we do.
                unsafe { open.list.SetDescriptorHeaps(&r.views.heaps()) };
                self.open = Some(open);
                self.open_compute = want_compute;
            }
            Err(why) => {
                r.why(&why);
                return false;
            }
        }
        self.worked = false;
        self.calls = 0;
        self.sets = Default::default();
        self.fixed = Fixed::default();
        self.vertices.clear();
        self.state = 0;
        self.targets_of = None;
        self.gbuffer_cached = None;
        self.runs.clear();
        self.beside.clear();
        // What is left of a piece or a block goes with its frame: some frames on it is another recorder's. (Each of the engine's: a copy shows what a
        // view was then.)
        let frame = r.ends.all();
        if self.frame != frame {
            (self.frame, self.piece.1, self.ring.1) = (frame, PIECE, BLOCK);
            self.copies.clear();
            self.copies_buf.clear();
        }
        if std::mem::replace(&mut self.went, r.views.went()) != self.went {
            self.copies.clear();
            self.copies_buf.clear();
        }
        self.tables.iter_mut().flatten().for_each(|t| t.dirty = true);
        self.tracker.enter();
        true
    }

    /// The engine does something with its own list that ours need not end for; `closes`: it begins another one in the same segment.
    pub(super) fn goes_on(&mut self, closes: bool) {
        self.loose |= closes && self.open.is_some();
    }

    /// Our list ends here, if one is open: it runs in front of the engine's list it was begun for.
    pub(crate) fn end(&mut self) {
        self.loose = false;
        let compute_list = self.open_compute;
        self.open_compute = false;
        let Some(mut open) = self.open.take() else { return };
        let r = self.shared();
        self.end_queries(&open.list);
        let read = self.tracker.leave();
        r.views.settle();
        if self.worked {
            if let Some(clock) = clock::running() {
                clock.mark(&mut open, clock::HOME, || "back to the layouts between lists".into());
            }
            self.tracker.emit_for(&open.list, compute_list);
            if self.compute_queue {
                // (The frame's end is on the other queue, which this one need not have come to by then.)
                read.iter().for_each(|t| self.put_in_place(&open.list, t));
            } else {
                r.textures.wrote(read);
            }
            if listing::on() {
                // SAFETY: the list's end; everything went home.
                unsafe { listing::left(self.number, &open.list, &r.device, self.tracker.seen()) };
            }
            if let Some(clock) = clock::running() {
                clock.close(&mut open);
            }
            // SAFETY: a list of ours, recorded on this thread.
            if let Err(e) = unsafe { open.list.Close() } {
                r.why(&format!("a list that does not close: {e}"));
                self.indirect_scratch.finish_list(false);
                r.lists.waste(open);
                return;
            }
            self.indirect_scratch.finish_list(true);
            self.tally.lists += 1;
            crash::sent(&mut open);
            r.lists.send(open, self.token);
        } else {
            self.indirect_scratch.finish_list(false);
            self.tracker.forget();
            self.tally.wasted += 1;
            // SAFETY: as above.
            let _ = unsafe { open.list.Close() };
            r.lists.waste(open);
        }
        self.tell();
    }

    /// Records something of our own in a list by itself, with textures of ours at home for it. `false`: there is no list to be had.
    ///
    /// # Safety
    /// See [`Self::begin`].
    pub(crate) unsafe fn aside(&mut self, textures: &[Arc<Tex>], f: impl FnOnce(&ID3D12GraphicsCommandList7)) -> bool {
        self.end();
        // SAFETY: the caller's.
        if !unsafe { self.begin() } {
            return false;
        }
        textures.iter().for_each(|t| self.tracker.visit(t, Range::whole(t)));
        self.mark(clock::ASIDE, || "lists of our own".into());
        let list = self.list();
        self.emit_barriers(&list);
        f(&list);
        textures.iter().for_each(|t| self.tracker.after_visit(t, Range::whole(t)));
        self.tracker.memory();
        self.worked = true;
        self.end();
        true
    }

    /// The engine's segment ended: what it said of textures is said anew.
    pub(crate) fn segment(&mut self) {
        self.end();
        self.tracker.segment();
        // (Between two segments a recorder keeps no texture alive.)
        self.bound.clear();
        self.program = None;
        self.object = 0;
    }

    /// The bits raised for a draw or dispatch, after the passes that want to be called were; and those before that.
    ///
    /// The graphics context keeps two sets, one for its draws and one for its dispatches: what is raised counts for both, and each takes its
    /// own away. A compute queue's context has the raised bits alone.
    unsafe fn raised(&mut self, pipe: Pipe) -> (u64, u64) {
        const SETS: [(usize, u64); 2] = [(at::DRAW_BITS, engine::DRAW_MASK), (at::DISPATCH_BITS, engine::DISPATCH_MASK)];
        let pending: u64 = ctx!(self, at::PENDING);
        let own = usize::from(pipe == Pipe::Compute);
        let before = if pipe == Pipe::Async {
            pending
        } else {
            SETS.iter().for_each(|&(place, mask)| self.put(place, ctx!(self, place, u64) | pending & mask));
            self.put(at::PENDING, 0u64);
            ctx!(self, SETS[own].0)
        };
        let callback: usize = ctx!(self, at::CALLBACK);
        if before & engine::CALL_BACK != 0 && callback != 0 {
            let status: usize = ctx!(self, at::STATUS);
            // SAFETY: the context's status word, which the engine changes with locked instructions too; its callback, as it calls it.
            unsafe {
                let status = &*(status as *const std::sync::atomic::AtomicU32);
                status.fetch_add(0x400_0000, Relaxed);
                std::mem::transmute::<usize, extern "system" fn(usize, u64, usize)>(callback)(self.ctx, before, ctx!(self, at::CALLBACK_DATA));
                status.fetch_sub(0x400_0000, Relaxed);
            }
        }
        // With what the callback raised.
        let more: u64 = ctx!(self, at::PENDING);
        self.put(at::PENDING, 0u64);
        if pipe == Pipe::Async {
            return (before | more, before);
        }
        let ((mine, _), (others, mask)) = (SETS[own], SETS[1 - own]);
        let bits = ctx!(self, mine, u64) | more;
        self.put(mine, 0u64);
        self.put(others, ctx!(self, others, u64) | more & mask);
        (bits, before)
    }

    /// Notes which tables a pipe's bits say are others now.
    #[inline]
    fn note_tables(&mut self, pipe: usize, bits: u64) {
        if bits & ALL_TABLE_BITS == 0 {
            return;
        }
        for (i, t) in self.tables[pipe].iter_mut().enumerate() {
            t.dirty |= bits & engine::table_bits(i) != 0;
        }
    }

    /// The engine's barriers that wait in the context: what they say of our textures.
    ///
    /// # Safety
    /// See [`Self::begin`].
    pub(crate) unsafe fn barriers(&mut self) {
        // Fast skip when both inbox and engine barrier block are empty (no atomic RMW or Vec churn).
        // SAFETY: the caller's; `self.block` is a live queue block on this thread.
        if self.inbox.is_empty() && unsafe { get::<u32>(self.block + block::GROUP_COUNT) } == 0 {
            return;
        }
        // (What was written down came before any barrier that waits now.)
        let mut said = std::mem::take(&mut self.said);
        said.clear();
        self.inbox.take(&mut said);
        // SAFETY: the caller's.
        unsafe { waiting(self.block, &mut said) };
        compact_said(&mut said);
        let mut open = self.open.is_some();
        // Reuse the last resolved texture within this batch for multi-subresource barriers on the same object.
        let mut cached_tex: (usize, Option<Arc<Tex>>, bool) = (0, None, false);
        for s in said.drain(..) {
            match s {
                Said::First { object, range, written } => {
                    if object == 0 {
                        continue;
                    }
                    if cached_tex.0 != object || (cached_tex.1.is_none() && written && !cached_tex.2) {
                        cached_tex = (object, self.r.texture(object, written), written);
                    }
                    if let Some(tex) = &cached_tex.1 {
                        if open && !self.compute_queue && self.open_compute && written && (tex.twins[0].is_some() || tex.twins[1].is_some()) {
                            self.end();
                            open = false;
                            self.async_compute_tally.mid_barrier_split += 1;
                        }
                        self.tracker.state(tex, Range::of_engine(range, tex), written, open);
                    }
                }
                Said::Texture { layouts, object, sub } => {
                    const WRITTEN: u32 = 3;
                    let [before, after] = layouts;
                    if barrier_needs_memory(before) {
                        self.tracker.memory();
                    }
                    if object == 0 {
                        continue;
                    }
                    let want_written = after == WRITTEN;
                    if cached_tex.0 != object || (cached_tex.1.is_none() && want_written && !cached_tex.2) {
                        cached_tex = (object, self.r.texture(object, want_written), want_written);
                    }
                    if let Some(tex) = &cached_tex.1 {
                        if open && !self.compute_queue && self.open_compute && want_written && (tex.twins[0].is_some() || tex.twins[1].is_some()) {
                            self.end();
                            open = false;
                            self.async_compute_tally.mid_barrier_split += 1;
                        }
                        let target = matches!(after, 2 | 4);
                        self.tracker.state(tex, Range::of_barrier(sub, tex), want_written, open && !target);
                    }
                }
                Said::Memory => self.tracker.memory(),
            }
        }
        self.said = said;
    }

    /// The engine wants a texture in a state for the first time in its segment (`written`: shaders write it).
    #[cfg(test)]
    pub(crate) fn first_use(&mut self, object: usize, range: [u16; 3], written: bool) {
        if let Some(tex) = self.r.texture(object, written) {
            self.tracker.state(&tex, Range::of_engine(range, &tex), written, self.open.is_some());
        }
    }

    /// Records a draw with the state in the context.
    ///
    /// # Safety
    /// See [`Self::begin`].
    pub(crate) unsafe fn draw(&mut self, work: Work) {
        // SAFETY: the caller's, all the way down.
        unsafe {
            if !self.begin() {
                return;
            }
            let (bits, before) = self.raised(Pipe::Graphics);
            if before & engine::SHARED != 0 {
                self.put(at::DISPATCH_BITS, ctx!(self, at::DISPATCH_BITS, u64) | engine::SHARED);
            }
            self.note_tables(0, bits);
            if bits & engine::TARGETS != 0 {
                self.targets_of = None;
                self.gbuffer_cached = None;
            }
            self.put(at::WORKED, 1u8);
            self.barriers();
            let r = self.shared();
            let list = self.list();
            let Some(made) = self.graphics_program(bits) else {
                r.counts.left_out.fetch_add(1, Relaxed);
                self.write_down(Pipe::Graphics, "LEFT OUT (no pipeline)", None, None, None);
                return;
            };
            if let Err(why) = self.bind_targets(&list) {
                r.why(&why);
                r.counts.left_out.fetch_add(1, Relaxed);
                self.write_down(Pipe::Graphics, "LEFT OUT (targets)", None, None, None);
                return;
            }
            let (made, quad) = made;
            self.mark_draw();
            let Some(work) = self.fixed_state(&list, made, work) else {
                r.counts.left_out.fetch_add(1, Relaxed);
                self.write_down(Pipe::Graphics, "LEFT OUT (state)", None, None, None);
                return;
            };
            let clamped_indirect = if let Work::Indirect { kind, address } = work {
                self.emit_barriers(&list);
                self.prepare_indirect(&list, kind, address)
            } else {
                None
            };
            if !self.arguments(&list, Pipe::Graphics, made, quad) {
                r.counts.left_out.fetch_add(1, Relaxed);
                self.write_down(Pipe::Graphics, "LEFT OUT (arguments)", None, None, None);
                return;
            }
            if waits_for_windows(self.program.as_ref().and_then(|(_, p)| p.pixel_hash()), work) {
                self.tracker.memory();
            }
            self.emit_barriers(&list);
            let counted = if listing::on() { listing::count(&list) } else { None };
            let mut drawn = true;
            let began = slow::begins();
            match work {
                Work::Vertices { count, instances, first } => list.DrawInstanced(count, instances, first, 0),
                Work::Indices { count, instances, first, base } => list.DrawIndexedInstanced(count, instances, first, base, 0),
                Work::Groups { count } => list.DispatchMesh(count, 1, 1),
                Work::Indirect { kind, address } => drawn = self.indirect(&list, kind, address, clamped_indirect.as_ref()),
            }
            slow::is_over(began, || format!("to draw with {} ({work:?})", made.past()));
            if let Some(n) = counted {
                listing::counted(&list, n);
            }
            if !drawn {
                return;
            }
            if listing::on() {
                let (what, from) = match work {
                    Work::Vertices { count, instances, first } => (format!("draw {count} x {instances} from {first}"), None),
                    Work::Indices { count, instances, first, base } => (format!("indexed {count} x {instances} from {first} base {base}"), None),
                    Work::Groups { count } => (format!("mesh {count}"), None),
                    Work::Indirect { kind, address } => (format!("{} at {address:#x}", ["draw", "indexed", "", "mesh"][kind]), Some((kind, address))),
                };
                self.write_down(Pipe::Graphics, &what, from, Some((made, quad)), counted);
            }
            if listing::watches() {
                self.tell_of_writes(Pipe::Graphics, made, &format!("{work:?}"));
            }
            self.worked = true;
            self.tally.draws += 1;
        }
    }

    /// Records a dispatch with the state in the context; `indirect`: the card reads the numbers of groups at a title address.
    ///
    /// # Safety
    /// See [`Self::begin`].
    pub(crate) unsafe fn dispatch(&mut self, groups: [u32; 3], indirect: Option<u64>) {
        // SAFETY: the caller's, all the way down.
        unsafe {
            let needs_graphics_capture = !self.compute_queue && crate::dlss::rrhit::watching() && self.peek_dispatch_needs_rrhit_capture();
            let want_compute = self.prepare_compute_list(ComputeWork::Dispatch, needs_graphics_capture);
            if !self.begin_as(want_compute) {
                return;
            }
            let pipe = if self.compute_queue { Pipe::Async } else { Pipe::Compute };
            let (bits, before) = self.raised(pipe);
            if pipe == Pipe::Compute && before & engine::SHARED != 0 {
                self.put(at::DRAW_BITS, ctx!(self, at::DRAW_BITS, u64) | engine::SHARED);
            }
            self.note_tables(1, bits);
            self.put(at::WORKED, 1u8);
            self.barriers();
            if self.open.is_none() && !self.begin_as(false) {
                return;
            }
            let r = self.shared();
            let program: usize = ctx!(self, at::PROGRAM);
            // (A program whose pipeline the engine has not made yet has another number there.)
            let object = if program == 0 || get::<u64>(program + 0x50) & 0x300_0000_0000_0000 == 0x200_0000_0000_0000 { 0 } else { get::<usize>(program + 0x120) };
            let made = self.program_of(object).and_then(|p| r.programs.ready(p, false));
            let Some(made) = made else {
                r.counts.left_out.fetch_add(1, Relaxed);
                self.write_down(pipe, "LEFT OUT (no pipeline)", None, None, None);
                return;
            };
            if !self.compute_queue
                && self.list_is_compute()
                && crate::dlss::rrhit::watching()
                && self.program.as_ref().and_then(|(_, p)| p.compute_hash()).is_some_and(is_rrhit_capture_hash)
            {
                self.async_compute_tally.mid_barrier_split += 1;
                if !self.begin_as(false) {
                    return;
                }
            }
            let list = self.list();
            if clock::running().is_some() || crash::on() {
                let names = self.program.as_ref().map(|(_, p)| p.names()).unwrap_or_default();
                self.mark(object as u64, || names.clone());
            }
            let clamped_indirect = if let Some(address) = indirect {
                self.emit_barriers(&list);
                self.prepare_indirect(&list, 2, address)
            } else {
                None
            };
            if !self.arguments(&list, pipe, made, 0) {
                r.counts.left_out.fetch_add(1, Relaxed);
                self.write_down(pipe, "LEFT OUT (arguments)", None, None, None);
                return;
            }
            self.emit_barriers(&list);
            let began = slow::begins();
            match indirect {
                None => list.Dispatch(groups[0], groups[1], groups[2]),
                Some(address) => {
                    if !self.indirect(&list, 2, address, clamped_indirect.as_ref()) {
                        return;
                    }
                }
            }
            slow::is_over(began, || format!("to dispatch {} ({pipe:?}, {indirect:x?})", made.past()));
            if !self.compute_queue && crate::dlss::rrhit::watching() {
                if let Some(hash) = self.program.as_ref().and_then(|(_, p)| p.compute_hash())
                    && is_rrhit_capture_hash(hash)
                {
                    self.capture_rr_hit(pipe, &list, hash);
                }
            }
            if listing::on() {
                let what = indirect.map_or_else(|| format!("dispatch {} {} {}", groups[0], groups[1], groups[2]), |a| format!("dispatch at {a:#x}"));
                self.write_down(pipe, &what, indirect.map(|a| (2, a)), Some((made, 0)), None);
            }
            if listing::watches() {
                self.tell_of_writes(pipe, made, &format!("{groups:?} {indirect:x?}"));
            }
            self.worked = true;
            self.tally.dispatches += 1;
        }
    }

    /// The work of a draw begins: into these targets, and by these programs if that is asked for.
    fn mark_draw(&mut self) {
        if crash::on() {
            let names = self.program.as_ref().map(|(_, p)| p.names()).unwrap_or_default();
            self.crumb(|| format!("draw {names}"));
        }
        if let Some(clock) = clock::running()
            && let Some(open) = &mut self.open
        {
            let mut kind = DefaultHasher::new();
            let by_program = clock::wanted() > 1;
            (self.targets_of, by_program.then_some(self.object)).hash(&mut kind);
            let (bound, program) = (&self.bound, &self.program);
            clock.mark(open, kind.finish() | 1 << 63, || {
                let to: Vec<String> = bound.iter().map(|b| b.says()).collect();
                let names = program.as_ref().filter(|_| by_program).map(|(_, p)| p.names()).unwrap_or_default();
                format!("draws {names} to [{}]", to.join(" "))
            });
        }
    }

    fn prepare_indirect(&mut self, list: &ID3D12GraphicsCommandList7, kind: usize, address: u64) -> Option<(ID3D12Resource, u64)> {
        if !indirect::enabled() {
            return None;
        }
        let stride = indirect::min_stride(kind as u32)?;
        let r = self.shared();
        let clamp = r.indirect_clamp.get_or_init(|| indirect::Clamp::new(&r.device)).as_ref()?;
        let address = r.space.title_address(address);
        self.reach("arguments of the card's", address, u64::from(stride));
        let (buffer, at) = r.space.place(address)?;
        let clamped = self.indirect_scratch.clamp_record(
            &r.device,
            clamp,
            list,
            |when| r.lists.through(when),
            kind as u32,
            stride,
            1,
            (buffer, at),
            None,
        )?;
        // The clamp compute dispatch modified the list's PSO and compute root signature.
        self.state = 0;
        self.sets[1].anew(0);
        Some(clamped)
    }

    unsafe fn indirect(
        &mut self,
        list: &ID3D12GraphicsCommandList7,
        kind: usize,
        address: u64,
        clamped: Option<&(ID3D12Resource, u64)>,
    ) -> bool {
        let r = self.shared();
        if let Some((buffer, at)) = clamped {
            // SAFETY: a live clamped scratch buffer, a signature of ours; the caller's list.
            unsafe { list.ExecuteIndirect(&r.signatures[kind], 1, buffer, *at, None, 0) };
            self.tally.indirect += 1;
            return true;
        }
        let address = r.space.title_address(address);
        self.reach("arguments of the card's", address, 20);
        let Some((buffer, at)) = r.space.place(address) else {
            r.why("arguments of the card's outside the space");
            return false;
        };
        // SAFETY: a live buffer, a signature of ours; the caller's list.
        unsafe { list.ExecuteIndirect(&r.signatures[kind], 1, buffer, at, None, 0) };
        self.tally.indirect += 1;
        true
    }

    /// Sees to it that memory stands behind bytes named by an address alone.
    fn reach(&self, who: &'static str, address: u64, len: u64) {
        if address != 0 && !self.r.space.backed(address, len) {
            if let Err(why) = self.r.space.show(address, len, Wants::Always(who)) {
                self.r.why_of(&format!("an address without memory: {}", why.split(" at ").next().unwrap_or(&why)), || why.clone());
            }
        }
    }

    /// The program of an API object.
    /// Writes a call down, if the frame is ([`listing`]): just behind the call.
    ///
    /// # Safety
    /// As [`Self::draw`].
    unsafe fn write_down(&mut self, pipe: Pipe, call: &str, from: Option<(usize, u64)>, made: Option<(&Made, u32)>, counted: Option<u32>) {
        if !listing::on() {
            return;
        }
        let r = self.shared();
        let list = self.list();
        let mut what = format!(
            "{} {:x} {} {call}",
            match pipe {
                Pipe::Graphics => "G",
                Pipe::Compute => "C",
                Pipe::Async => "A",
            },
            self.ctx,
            self.program.as_ref().map_or_else(|| "?".to_owned(), |(_, p)| p.names()),
        );
        if pipe == Pipe::Graphics {
            let to: Vec<String> = self.bound.iter().map(|b| b.says()).collect();
            what.push_str(&format!(" TO [{}]", to.join(" ")));
        }
        // SAFETY: the caller's.
        unsafe {
            if let (Some((made, quad)), Some(roots)) = (made, pipe.roots(self.ctx)) {
                if pipe == Pipe::Graphics && quad != 0xf {
                    what.push_str(&format!(" QUAD {quad:x}"));
                }
                let n = usize::from(pipe != Pipe::Graphics);
                let (_, _, shader, unordered) = pipe.values();
                let plan = made.plan.clone();
                let looked = self.program.as_ref().is_some_and(|(_, p)| listing::wanted(&p.names()));
                let mut bytes = String::new();
                if looked {
                    for stage in &plan.stages {
                        let views = [("t", &stage.srvs), ("u", &stage.uavs)];
                        let views = views.iter().flat_map(|(l, runs)| runs.iter().flat_map(|run| &run.views).map(move |(_, v)| (*l, v.slot, v.entry)));
                        let plain = stage.cbvs.iter().map(|v| ("b", v.slot, v.entry)).chain(stage.raw_srvs.iter().map(|v| ("r", v.slot, v.entry)));
                        for (letter, slot, entry) in plain.chain(views) {
                            let Some(i) = roots.table_at(slot) else { continue };
                            let record = self.cell(n, i, entry).record;
                            if let Some((address, len)) = r.views.bytes_shown(record) {
                                bytes.push_str(&format!("{letter}{slot}.{entry} at {address:#x}, {len:#x} bytes\n"));
                                bytes.push_str(&r.bytes_at(address, len));
                            }
                        }
                        for (letter, all, (first, count), values) in [("T", &stage.root_srvs, roots.shader, shader), ("U", &stage.root_uavs, roots.unordered, unordered)] {
                            for v in all {
                                let i = v.slot.wrapping_sub(first);
                                let address = if i < count { r.space.title_address(ctx!(self, values + 8 * usize::from(i))) } else { 0 };
                                bytes.push_str(&format!("{letter}{} at {address:#x}\n", v.slot));
                                bytes.push_str(&r.bytes_at(address, LOOKED));
                            }
                        }
                    }
                }
                for stage in &plan.stages {
                    for v in &stage.cbvs {
                        what.push_str(&format!(" b{}.{}={}", v.slot, v.entry, self.of_entry(n, &roots, v.slot, v.entry)));
                    }
                    for v in &stage.raw_srvs {
                        what.push_str(&format!(" r{}.{}={}", v.slot, v.entry, self.of_entry(n, &roots, v.slot, v.entry)));
                    }
                    for (letter, runs) in [("t", &stage.srvs), ("u", &stage.uavs)] {
                        for (_, v) in runs.iter().flat_map(|run| &run.views) {
                            what.push_str(&format!(" {letter}{}.{}={}", v.slot, v.entry, self.of_entry(n, &roots, v.slot, v.entry)));
                        }
                    }
                    for (letter, all, (first, count), values) in [("T", &stage.root_srvs, roots.shader, shader), ("U", &stage.root_uavs, roots.unordered, unordered)] {
                        for v in all {
                            let i = v.slot.wrapping_sub(first);
                            let address = if i < count { r.space.title_address(ctx!(self, values + 8 * usize::from(i))) } else { 0 };
                            what.push_str(&format!(" {letter}{}={address:#x}", v.slot));
                        }
                    }
                    for s in &stage.structures {
                        let at = roots.table_at(s.slot).and_then(|i| self.structure_named(n, i, s.entry)).unwrap_or(0);
                        what.push_str(&format!(" S{}.{}={at:#x}", s.slot, s.entry));
                    }
                }
                // (What a program takes by its number alone, which hand-written ones do: whether it reads or writes there only it knows.)
                for &(slot, entry) in &plan.slot_entries {
                    what.push_str(&format!(" n{slot}.{entry}={}", self.of_entry(n, &roots, slot, entry)));
                }
                if looked {
                    let from: Vec<String> = super::hooks::base().map(engine::callers).unwrap_or_default().iter().map(|at| format!("+{at:x}")).collect();
                    listing::look(&format!("{}.{} {what}\ncalled from {}", self.number, self.calls, from.join(" < ")), &bytes);
                    // Its buffers whole, as they are behind it.
                    let names: String = self.program.as_ref().map(|(_, p)| p.names()).unwrap_or_default().split_whitespace().collect::<Vec<_>>().join("+");
                    for stage in &plan.stages {
                        for (letter, runs) in [("t", &stage.srvs), ("u", &stage.uavs)] {
                            for (_, v) in runs.iter().flat_map(|run| &run.views) {
                                let Some(i) = roots.table_at(v.slot) else { continue };
                                let record = self.cell(n, i, v.entry).record;
                                if let Some((address, len)) = r.views.bytes_shown(record)
                                    && let Some((buffer, at)) = r.space.place(address)
                                {
                                    listing::keep(&list, &r.device, format!("-{names}-{letter}{}.{}.buf", v.slot, v.entry), buffer, at, len);
                                }
                            }
                        }
                    }
                }
            }
            let place = from.and_then(|(kind, address)| r.space.place(r.space.title_address(address)).map(|(b, at)| (kind, b, at)));
            listing::say(self.number, self.calls, what, &list, place, counted);
        }
        self.calls += 1;
    }

    /// Writes down what is neither a draw nor a dispatch.
    fn note(&mut self, what: impl FnOnce() -> String) {
        if listing::on() {
            let list = self.list();
            // SAFETY: the list that is open.
            unsafe { listing::say(self.number, self.calls, format!("- {:x} {}", self.ctx, what()), &list, None, None) };
            self.calls += 1;
        }
    }

    /// Has it logged when the call just recorded writes a texture somebody watches ([`listing::watches`]), or names one by its number alone.
    ///
    /// # Safety
    /// As [`Self::draw`].
    unsafe fn tell_of_writes(&mut self, pipe: Pipe, made: &Made, call: &str) {
        let mut all: Vec<(u32, String)> = Vec::new();
        if pipe == Pipe::Graphics {
            all.extend(self.bound.iter().map(|b| (b.tex.id, "drawn into".to_owned())));
        }
        // SAFETY: the caller's.
        unsafe {
            let Some(roots) = pipe.roots(self.ctx) else { return };
            let n = usize::from(pipe != Pipe::Graphics);
            let plan = made.plan.clone();
            let views = plan.stages.iter().flat_map(|s| &s.uavs).flat_map(|run| &run.views).map(|(_, v)| (v.slot, v.entry, "u"));
            for (slot, entry, how) in views.chain(plan.slot_entries.iter().map(|&(slot, entry)| (slot, entry, "n"))) {
                let says = self.of_entry(n, &roots, slot, entry);
                let number = says.strip_prefix("tex").and_then(|t| t.split(|c: char| !c.is_ascii_digit()).next()?.parse().ok());
                all.extend(number.map(|id| (id, format!("{how}{slot}.{entry}"))));
            }
        }
        let names = || self.program.as_ref().map_or_else(|| "?".to_owned(), |(_, p)| p.names());
        for (id, how) in all.iter().filter(|(id, _)| listing::watched(*id)) {
            tracing::info!("PC renderer: watched: tex{id} {how} in frame {} by {} {call} (list {})", self.r.space.frames(), names(), self.number);
        }
    }

    /// What an entry of a table shows, for people.
    unsafe fn of_entry(&mut self, n: usize, roots: &Roots, slot: u8, entry: u32) -> String {
        let Some(i) = roots.table_at(slot) else { return "no table".into() };
        // SAFETY: the caller's: the record is the engine's, bound now.
        unsafe {
            let c = self.cell(n, i, entry);
            let mut says = self.r.of_record(c.record);
            // (What our slot really shows, where that is not what the record says.)
            if let Some(shown) = self.r.views.shown(c.slot)
                && !says.starts_with(&shown)
            {
                says.push_str(&format!("~{shown}"));
            }
            says
        }
    }

    /// The program of an object of the engine's API. The recorder holds it until the next one is asked for or the segment ends; nobody keeps what
    /// this gives longer than that (another count of it would be another line the threads fight over, see [`Self::shared`]).
    fn program_of<'a>(&mut self, object: usize) -> Option<&'a Program> {
        // SAFETY: as said: `self.program` holds it meanwhile.
        let of = |p: &Arc<Program>| unsafe { &*Arc::as_ptr(p) };
        if object == 0 {
            self.r.counts.not_made.fetch_add(1, Relaxed);
            return None;
        }
        if let Some((o, p)) = &self.program
            && *o == object
        {
            return Some(of(p));
        }
        match self.r.programs.of(object) {
            Some(p) => {
                let (_, p) = self.program.insert((object, p));
                Some(of(p))
            }
            None => {
                self.r.why("a pipeline object nobody described");
                None
            }
        }
    }

    /// The pipeline of the next draw, and its quad mask. (For how long: see [`Self::program_of`].)
    unsafe fn graphics_program<'a>(&mut self, bits: u64) -> Option<(&'a Made, u32)> {
        // SAFETY: the caller's.
        unsafe {
            let r = self.shared();
            let object = r.engine.graphics_pipeline(self.ctx, bits, self.object);
            self.object = object;
            if object == 0 {
                self.program_of(0)?;
            }
            if ctx!(self, at::PIPELINE_WAIT, u8) == 1 {
                // The engine waits here for its own thread that makes the object.
                while get::<i8>(object + 0x1d) >= 0 && ctx!(self, at::PIPELINE_WAIT, u8) != 0 {
                    std::thread::yield_now();
                }
            }
            let p = self.program_of(get::<usize>(object + 0x38))?;
            let quad = engine::quad_pixels(ctx!(self, at::QUAD_MASK), p.samples, p.sample_mask);
            if quad == Some(0) {
                r.counts.masked.fetch_add(1, Relaxed);
                return None;
            }
            let made = r.programs.ready(p, quad.is_some())?;
            Some((made, quad.unwrap_or(0xf)))
        }
    }

    /// Binds the context's targets, in their layouts.
    pub(crate) unsafe fn bind_targets(&mut self, list: &ID3D12GraphicsCommandList7) -> Result<(), String> {
        let r = self.shared();
        let count = ctx!(self, at::TARGET_COUNT, u32).min(8);
        let mut views = [0usize; 9];
        let mut colours = 0;
        for (i, v) in views.iter_mut().enumerate().take(count as usize) {
            *v = ctx!(self, at::TARGETS + 8 * i);
            if *v == 0 {
                break;
            }
            colours += 1;
        }
        views[8] = ctx!(self, at::DEPTH);
        if self.targets_of != Some((views, colours)) {
            self.targets_of = None;
            self.gbuffer_cached = None;
            self.targets.room();
            self.bound.clear();
            let watch_gb = crate::dlss::gbuffer::watching() && colours == 6 && views[8] != 0;
            let mut gb_colours: Vec<Arc<Tex>> = if watch_gb { Vec::with_capacity(6) } else { Vec::new() };
            let mut gb_depth: Option<Arc<Tex>> = None;
            let mut handles = [D3D12_CPU_DESCRIPTOR_HANDLE::default(); 8];
            for (i, h) in handles.iter_mut().enumerate().take(colours as usize) {
                // SAFETY: a target view the engine has bound.
                let (tex, t) = unsafe { self.targets.get(&r.textures, views[i], false) }?;
                *h = t.at;
                if watch_gb {
                    gb_colours.push(tex.clone());
                }
                self.bound.extend(t.with(&tex));
            }
            let depth = match views[8] {
                0 => None,
                v => {
                    // SAFETY: as above.
                    let (tex, t) = unsafe { self.targets.get(&r.textures, v, true) }?;
                    if watch_gb {
                        gb_depth = Some(tex.clone());
                    }
                    self.bound.extend(t.with(&tex));
                    Some(t.at)
                }
            };
            // SAFETY: descriptors of our own heaps, read during the call.
            unsafe {
                list.OMSetRenderTargets(colours, (colours != 0).then_some(handles.as_ptr()), false, depth.as_ref().map(std::ptr::from_ref));
            }
            self.targets_of = Some((views, colours));
            if watch_gb {
                self.gbuffer_cached = crate::dlss::gbuffer::check_and_note(&gb_colours, gb_depth.as_ref(), self.frame);
            }
        } else if crate::dlss::gbuffer::watching()
            && let Some(mut cap) = self.gbuffer_cached.clone()
        {
            cap.frame = self.frame;
            crate::dlss::gbuffer::note_captured(cap);
        }
        self.tracker.bind(&self.bound);
        Ok(())
    }

    /// The viewport, scissor, factors, vertex and index buffers and the topology of a draw; the draw as the card has to make it.
    unsafe fn fixed_state(&mut self, list: &ID3D12GraphicsCommandList7, made: &Made, work: Work) -> Option<Work> {
        let r = self.shared();
        // SAFETY: the caller's; plain settings on a list of ours, with values on our stack.
        unsafe {
            let viewport: [u32; 6] = ctx!(self, at::VIEWPORT);
            let viewport_changed = self.fixed.viewport != Some(viewport);
            if viewport_changed {
                self.fixed.viewport = Some(viewport);
                let [x, y, w, h, from, to] = viewport.map(f32::from_bits);
                list.RSSetViewports(&[D3D12_VIEWPORT { TopLeftX: x, TopLeftY: y, Width: w, Height: h, MinDepth: from, MaxDepth: to }]);
            }
            let raw_scissor: [i32; 4] = ctx!(self, at::SCISSOR);
            if viewport_changed || self.fixed.raw_scissor != Some(raw_scissor) {
                self.fixed.raw_scissor = Some(raw_scissor);
                let [x, y, w, h, ..] = viewport.map(f32::from_bits);
                let scissor = engine::scissor(raw_scissor, [x, y, w, h]);
                if self.fixed.scissor != Some(scissor) {
                    self.fixed.scissor = Some(scissor);
                    let [left, top, right, bottom] = scissor;
                    list.RSSetScissorRects(&[RECT { left, top, right, bottom }]);
                }
            }
            let blend: [u32; 4] = ctx!(self, at::BLEND_FACTOR);
            if self.fixed.blend != Some(blend) {
                self.fixed.blend = Some(blend);
                list.OMSetBlendFactor(Some(&blend.map(f32::from_bits)));
            }
            let stencil: u32 = ctx!(self, at::STENCIL);
            if self.fixed.stencil != Some(stencil) {
                self.fixed.stencil = Some(stencil);
                list.OMSetStencilRef(stencil & 0xff);
            }
            let bounds = r.engine.depth_bounds(self.ctx).map(f32::to_bits);
            if self.fixed.bounds != Some(bounds) {
                self.fixed.bounds = Some(bounds);
                list.OMSetDepthBounds(f32::from_bits(bounds[0]), f32::from_bits(bounds[1]));
            }
            if let Work::Groups { .. } | Work::Indirect { kind: 3, .. } = work {
                return Some(work);
            }
            self.vertex_buffers(list);
            let topology: u8 = ctx!(self, at::TOPOLOGY);
            let (card, work) = match (topology, work) {
                (engine::RECTANGLES, w) => (4, rectangles(made.rectangles, w).or_else(|| why(&r, "rectangles drawn in a way we cannot"))?),
                (engine::FAN | engine::QUADS, Work::Vertices { count, instances, first }) => {
                    let (object, count) =
                        if topology == engine::FAN { (r.engine.fan_indices, (count * 3).saturating_sub(6)) } else { (r.engine.quad_indices, count * 6 / 4) };
                    self.index_buffer(list, get::<usize>(object));
                    (4, Work::Indices { count, instances, first: 0, base: first as i32 })
                }
                (engine::FAN | engine::QUADS, _) => why(&r, "fans or quads with indices of their own")?,
                (1..=5, w) => (i32::from(topology), w),
                _ => why(&r, &format!("topology {topology}"))?,
            };
            if self.fixed.topology != Some(card) {
                self.fixed.topology = Some(card);
                list.IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY(card));
            }
            if matches!(work, Work::Indices { .. } | Work::Indirect { kind: 1, .. }) && !matches!(topology, engine::FAN | engine::QUADS) {
                self.index_buffer(list, ctx!(self, at::INDEX));
            }
            Some(work)
        }
    }

    unsafe fn index_buffer(&mut self, list: &ID3D12GraphicsCommandList7, object: usize) {
        // SAFETY: the caller's: an index buffer object of the engine's, or none.
        unsafe {
            let set = if object == 0 {
                (0, 0, false)
            } else {
                let (address, count, stride) = (get::<u64>(object + 0x38), get::<u32>(object + 8), u32::from(get::<u16>(object + 0xc)) & 0xfff);
                let address = self.r.space.title_address(address);
                self.reach("indices", address, u64::from(count) * u64::from(stride));
                (self.r.space.va(address), count * stride, stride == 4)
            };
            if self.fixed.index != Some(set) {
                self.fixed.index = Some(set);
                let view = D3D12_INDEX_BUFFER_VIEW {
                    BufferLocation: set.0,
                    SizeInBytes: set.1,
                    Format: if set.2 { DXGI_FORMAT_R32_UINT } else { DXGI_FORMAT_R16_UINT },
                };
                list.IASetIndexBuffer((set.0 != 0).then_some(&raw const view));
            }
        }
    }

    unsafe fn vertex_buffers(&mut self, list: &ID3D12GraphicsCommandList7) {
        let count = ctx!(self, at::VERTEX_COUNT, u32).min(16) as usize;
        let mut views = [D3D12_VERTEX_BUFFER_VIEW::default(); 16];
        let mut n = 0;
        for i in 0..count {
            let object: usize = ctx!(self, at::VERTEX + 8 * i);
            // (Places with nothing in them are left out and the rest moves up, as the engine does it.)
            if object == 0 {
                continue;
            }
            let place: u64 = ctx!(self, at::VERTEX_PLACE + 8 * i);
            let (offset, step) = (place >> 32, place as u32);
            // SAFETY: the caller's: a vertex buffer object of the engine's.
            let (address, elements, stride) =
                unsafe { (get::<u64>(object + 0x38), get::<u32>(object + 8), u32::from(get::<u16>(object + 0xc)) & 0xfff) };
            let bytes = u64::from(stride) * u64::from(elements);
            let address = self.r.space.title_address(address) + offset;
            self.reach("vertices", address, bytes.saturating_sub(offset).max(1));
            views[n] = D3D12_VERTEX_BUFFER_VIEW {
                BufferLocation: self.r.space.va(address),
                SizeInBytes: bytes.saturating_sub(offset) as u32,
                StrideInBytes: step,
            };
            n += 1;
        }
        if self.vertices != views[..n] {
            self.vertices.clear();
            self.vertices.extend_from_slice(&views[..n]);
            // (What lies in places behind them is not read.)
            if n != 0 {
                // SAFETY: views on our stack.
                unsafe { list.IASetVertexBuffers(0, Some(&views[..n])) };
            }
        }
    }

    /// Sets a pipeline, its root signature and everything its plan names. `false`: it cannot run.
    unsafe fn arguments(&mut self, list: &ID3D12GraphicsCommandList7, pipe: Pipe, made: &Made, quad: u32) -> bool {
        let (Some(state), Some(signature)) = (made.state(), made.signature.as_ref()) else { return false };
        let n = usize::from(pipe != Pipe::Graphics);
        // SAFETY: the caller's.
        let Some(roots) = (unsafe { pipe.roots(self.ctx) }) else {
            self.r.why("a draw or dispatch without the engine's layout");
            return false;
        };
        self.root_cache[n].sync(&roots.tables);
        let active_mask = self.root_cache[n].active_mask;
        for i in 0..4 {
            if active_mask & (1u8 << i) != 0 {
                // SAFETY: the caller's.
                unsafe { self.table(pipe, n, i, &roots) };
            } else if self.tables[n][i].stamp != 0 || self.tables[n][i].layout != 0 {
                self.tables[n][i].none();
            }
        }
        // SAFETY: objects that live as long as the pipelines do; a list of ours.
        unsafe {
            if self.state != state.as_raw() as usize {
                self.state = state.as_raw() as usize;
                made.set(&list);
            }
            if self.sets[n].signature != signature.as_raw() as usize {
                self.sets[n].anew(signature.as_raw() as usize);
                if n == 0 { list.SetGraphicsRootSignature(signature) } else { list.SetComputeRootSignature(signature) }
            }
        }
        let plan = &made.plan;
        if let Some(param) = plan.system
            && !self.sets[n].system
        {
            self.sets[n].system = true;
            let value = self.r.views.card(SYSTEM).ptr;
            self.set(list, n, param, Kind::Views, value);
        }
        let mut has_uavs = false;
        for (stage_no, stage) in plan.stages.iter().enumerate() {
            has_uavs |= !stage.uavs.is_empty() || !stage.root_uavs.is_empty();
            // SAFETY: the caller's.
            unsafe { self.stage(list, pipe, n, &roots, plan, stage_no as u32, stage, quad) };
        }
        if has_uavs {
            self.tracker.uav_written();
        }
        true
    }

    #[inline]
    fn set(&mut self, list: &ID3D12GraphicsCommandList7, n: usize, param: u32, kind: Kind, value: u64) {
        let bit = 1u64 << param;
        let set = &mut self.sets[n];
        if set.valid & bit != 0 && set.values[param as usize] == value {
            return;
        }
        set.valid |= bit;
        set.values[param as usize] = value;
        let handle = D3D12_GPU_DESCRIPTOR_HANDLE { ptr: value };
        // SAFETY: a parameter of the root signature in place, of this kind (the plan is made with it), and a value for it.
        unsafe {
            match (n, kind) {
                (0, Kind::Constants) => list.SetGraphicsRootConstantBufferView(param, value),
                (0, Kind::Shader) => list.SetGraphicsRootShaderResourceView(param, value),
                (0, Kind::Unordered) => list.SetGraphicsRootUnorderedAccessView(param, value),
                (0, Kind::Views) => list.SetGraphicsRootDescriptorTable(param, handle),
                (_, Kind::Constants) => list.SetComputeRootConstantBufferView(param, value),
                (_, Kind::Shader) => list.SetComputeRootShaderResourceView(param, value),
                (_, Kind::Unordered) => list.SetComputeRootUnorderedAccessView(param, value),
                (_, Kind::Views) => list.SetComputeRootDescriptorTable(param, handle),
            }
        }
    }

    /// Brings table `i` of a pipe up to date: a ready one of the engine's, or the entries of what is bound to the engine's slots now.
    unsafe fn table(&mut self, pipe: Pipe, n: usize, i: usize, roots: &Roots) {
        let Some(layout) = roots.layout(i) else {
            self.tables[n][i].none();
            return;
        };
        let ready: u64 = ctx!(self, pipe.values().0 + 8 * i);
        let r = self.shared();
        let t = &mut self.tables[n][i];
        if !t.dirty && t.stamp != 0 && t.layout == layout.address() && t.ready == ready {
            return;
        }
        (t.dirty, t.layout, t.ready) = (false, layout.address(), ready);
        t.words.clear();
        t.cells.clear();
        if ready != 0 {
            // SAFETY: variables of the engine's.
            let (first, delta) = unsafe { (get::<u64>(r.engine.views), get::<u64>(r.engine.views_delta)) };
            let slot = ready.wrapping_sub(delta).wrapping_sub(first) / 32;
            if slot < u64::from(TITLE) {
                (t.run, t.stamp) = (slot as u32, 1 << 40 | slot);
                self.tally.ready += 1;
                return;
            }
            r.why("a ready table outside the engine's heap");
        }
        self.stamps += 1;
        (t.run, t.stamp) = (NONE, 2 << 40 | self.stamps);
        // SAFETY: the caller's; a layout of the engine's.
        unsafe {
            let size = layout.size();
            t.cells.resize(size as usize, EMPTY);
            if ready != 0 {
                return;
            }
            let (counts, mut lines) = layout.lines();
            for (kind, count) in counts.into_iter().enumerate() {
                for line in lines.by_ref().take(count) {
                    let record = r.engine.record(self.ctx, pipe, kind, line);
                    if let Some(c) = t.cells.get_mut(line.entry as usize) {
                        *c = Cell { record, known: false, ..EMPTY };
                    }
                }
            }
        }
        self.tally.tables += 1;
    }

    /// The persistent place of a record of the engine's, if it has one.
    fn persistent(&self, record: u64) -> Option<u32> {
        // SAFETY: a variable of the engine's.
        let first = unsafe { get::<u64>(self.r.engine.views) };
        let place = record.wrapping_sub(first) / 32;
        (place < u64::from(TITLE)).then_some(place as u32)
    }

    /// Captures GPU-synchronous camera matrices and specular hit-distance texture for DLSS-RR.
    unsafe fn capture_rr_hit(&mut self, pipe: Pipe, list: &ID3D12GraphicsCommandList7, hash: u64) {
        use crate::dlss::rrhit;
        static RESOLVE_SEEN: AtomicBool = AtomicBool::new(false);
        static HIT_PASS_SEEN: AtomicBool = AtomicBool::new(false);
        static TRACE_SEEN: AtomicBool = AtomicBool::new(false);
        static RESOLVE_MISS_SAID: AtomicBool = AtomicBool::new(false);
        let note_miss = |step: &str| {
            if !RESOLVE_MISS_SAID.swap(true, Relaxed) {
                tracing::info!("DLSS Ray Reconstruction: resolve {hash:#x} capture skipped at {step}");
            }
        };
        // SAFETY: caller ensures valid context on its owning thread.
        let Some(roots) = (unsafe { pipe.roots(self.ctx) }) else {
            note_miss("roots");
            return;
        };
        let r = self.shared();
        let read_cbv = |s: &mut Recorder, (slot, entry): (u8, u32), out: &mut [u8]| -> bool {
            let Some(i) = roots.table_at(slot) else { return false };
            // SAFETY: valid table entry inside this dispatch's root state.
            let c = unsafe { s.cell(1, i, entry) };
            if c.record == 0 {
                return false;
            }
            let Some((addr, size)) = (unsafe { Views::constants_at(c.record) }) else { return false };
            if (size as usize) < out.len() {
                return false;
            }
            let addr = r.space.title_address(addr);
            // SAFETY: valid destination slice; fallback reads process memory via OS check.
            unsafe {
                if r.space.read(addr, out.as_mut_ptr(), out.len() as u64) {
                    return true;
                }
                windows::Win32::System::Diagnostics::Debug::ReadProcessMemory(
                    windows::Win32::System::Threading::GetCurrentProcess(),
                    addr as *const _,
                    out.as_mut_ptr().cast(),
                    out.len(),
                    None,
                )
                .is_ok()
            }
        };
        let mut cbv_dims: Option<[f32; 2]> = None;
        let view_entry = if hash == rrhit::RESOLVE_HASH || hash == rrhit::RESOLVE_ALT_HASH {
            if !RESOLVE_SEEN.swap(true, Relaxed) {
                tracing::info!("DLSS Ray Reconstruction: saw resolve dispatch {hash:#x}");
            }
            let mut cam_bytes = [0u8; rrhit::CAMERA_CBV_WORDS * 4];
            if read_cbv(self, rrhit::CAMERA_CBV_ENTRY, &mut cam_bytes) {
                let words: [u32; rrhit::CAMERA_CBV_WORDS] =
                    std::array::from_fn(|k| u32::from_le_bytes([cam_bytes[k * 4], cam_bytes[k * 4 + 1], cam_bytes[k * 4 + 2], cam_bytes[k * 4 + 3]]));
                rrhit::note_camera(&words, self.frame);
            } else {
                note_miss("camera_cbv");
            }
            let mut dim_bytes = [0u8; 8];
            if read_cbv(self, rrhit::REFL_CBV_ENTRY, &mut dim_bytes) {
                cbv_dims = Some([
                    f32::from_le_bytes([dim_bytes[0], dim_bytes[1], dim_bytes[2], dim_bytes[3]]),
                    f32::from_le_bytes([dim_bytes[4], dim_bytes[5], dim_bytes[6], dim_bytes[7]]),
                ]);
            }
            if rrhit::hit_source() == rrhit::HitSource::PostSpatial { Some(rrhit::HIT_VIEW_ENTRY) } else { None }
        } else if rrhit::is_hit_pass_hash(hash) {
            if !HIT_PASS_SEEN.swap(true, Relaxed) {
                tracing::info!("DLSS Ray Reconstruction: saw hit-distance pass dispatch {hash:#x}");
            }
            let mut dim_bytes = [0u8; 8];
            if read_cbv(self, rrhit::REFL_CBV_ENTRY, &mut dim_bytes) {
                cbv_dims = Some([
                    f32::from_le_bytes([dim_bytes[0], dim_bytes[1], dim_bytes[2], dim_bytes[3]]),
                    f32::from_le_bytes([dim_bytes[4], dim_bytes[5], dim_bytes[6], dim_bytes[7]]),
                ]);
            }
            if rrhit::hit_source() == rrhit::HitSource::PostSpatial { Some(rrhit::HIT_VIEW_ENTRY) } else { None }
        } else if rrhit::is_trace_camera_hash(hash) {
            if !TRACE_SEEN.swap(true, Relaxed) {
                tracing::info!("DLSS Ray Reconstruction: saw trace dispatch {hash:#x}");
            }
            let mut cam_bytes = [0u8; rrhit::CAMERA_CBV_WORDS * 4];
            if read_cbv(self, rrhit::TRACE_CAMERA_CBV_ENTRY, &mut cam_bytes) {
                let words: [u32; rrhit::CAMERA_CBV_WORDS] =
                    std::array::from_fn(|k| u32::from_le_bytes([cam_bytes[k * 4], cam_bytes[k * 4 + 1], cam_bytes[k * 4 + 2], cam_bytes[k * 4 + 3]]));
                rrhit::note_trace_camera(&words, self.frame);
            }
            None
        } else if hash == rrhit::SPATIAL_HASH && rrhit::hit_source() == rrhit::HitSource::PreSpatial {
            Some(rrhit::PRESPATIAL_VIEW_ENTRY)
        } else {
            None
        };
        let Some((slot, entry)) = view_entry else { return };
        let priority = rrhit::hit_priority_for_hash(hash);
        if !rrhit::wants_capture(self.frame, priority) {
            return;
        }
        let Some(i) = roots.table_at(slot) else {
            note_miss("hit_table");
            return;
        };
        // SAFETY: valid table entry inside this dispatch's root state.
        let c = unsafe { self.cell(1, i, entry) };
        if c.record == 0 {
            note_miss("hit_record");
            return;
        }
        let Some(says) = (unsafe { r.views.read(c.record) }) else {
            note_miss("hit_view_read");
            return;
        };
        let object = match says {
            Says::Shader { resource, .. } | Says::Unordered { resource, .. } => resource.object,
            _ => {
                note_miss("hit_view_kind");
                return;
            }
        };
        let Some(hit_tex) = r.textures.get(object) else {
            note_miss("hit_texture");
            return;
        };
        let src_size = [hit_tex.title.width as u32, hit_tex.title.height];
        let src_format = DXGI_FORMAT(hit_tex.format as i32);
        // Raw full-res trace and resolve passes (`0x71883e40620a567a`, `0x9a33a94e28209a2f`, `0x441c0b3940ddfa2d`, etc.)
        // can bind `R16G16_FLOAT` signed hit distance at `(1, 2)` paired with `R32_UINT` owner flags at `(1, 4)`.
        // Capture both when present, or skip cleanly without falling through to PostSpatial format rejection warnings.
        if rrhit::accepts_r16g16_raw_hit(hash) && rrhit::is_r16g16_format(src_format) {
            let oc = unsafe { self.cell(1, i, rrhit::RAW_OWNER_VIEW_ENTRY.1) };
            if oc.record != 0
                && let Some(owner_says) = (unsafe { r.views.read(oc.record) })
                && let Says::Shader { resource, .. } | Says::Unordered { resource, .. } = owner_says
                && let Some(owner_tex) = r.textures.get(resource.object)
            {
                let owner_size = [owner_tex.title.width as u32, owner_tex.title.height];
                let owner_format = DXGI_FORMAT(owner_tex.format as i32);
                if owner_size == src_size && rrhit::raw_trace_formats(src_format, owner_format).is_some() {
                    self.tracker.memory();
                    self.tracker.visit(&hit_tex, Range::whole(&hit_tex));
                    self.tracker.visit(&owner_tex, Range::whole(&owner_tex));
                    self.emit_barriers(list);
                    rrhit::record_raw_trace_snapshot(
                        &r.device,
                        list,
                        &hit_tex.resource,
                        &owner_tex.resource,
                        src_size,
                        src_format,
                        owner_format,
                        cbv_dims,
                        self.frame,
                        priority,
                    );
                    self.tracker.memory();
                    self.tracker.after_visit(&hit_tex, Range::whole(&hit_tex));
                    self.tracker.after_visit(&owner_tex, Range::whole(&owner_tex));
                }
            }
            return;
        }
        self.tracker.memory();
        self.tracker.visit(&hit_tex, Range::whole(&hit_tex));
        self.emit_barriers(list);
        rrhit::record_snapshot(&r.device, list, &hit_tex.resource, src_size, src_format, cbv_dims, self.frame, priority);
        self.tracker.memory();
        self.tracker.after_visit(&hit_tex, Range::whole(&hit_tex));
    }

    /// The entry of a table, looked up.
    unsafe fn cell(&mut self, n: usize, i: usize, entry: u32) -> Cell {
        let t = &self.tables[n][i];
        if t.run != NONE {
            let place = t.run + entry;
            if place >= TITLE {
                return EMPTY;
            }
            // SAFETY: a variable of the engine's.
            let record = unsafe { get::<u64>(self.r.engine.views) } + 32 * u64::from(place);
            let slot = self.r.views.of(place);
            return Cell { record, slot, short: 0, va: self.r.views.va(slot), known: true };
        }
        let Some(&c) = t.cells.get(entry as usize) else { return EMPTY };
        if c.known {
            return c;
        }
        // SAFETY: the caller's: a record the engine wrote.
        let c = unsafe { self.look_up(c.record) };
        self.tables[n][i].cells[entry as usize] = c;
        c
    }

    unsafe fn look_up(&mut self, record: u64) -> Cell {
        if record == 0 {
            return EMPTY;
        }
        let r = self.shared();
        if let Some(place) = self.persistent(record) {
            let slot = r.views.of(place);
            return Cell { record, slot, short: 0, va: r.views.va(slot), known: true };
        }
        // Made for this draw. Constants stand whole in their record.
        // SAFETY: the caller's: 32 bytes the engine wrote.
        let constants = unsafe { Views::constants_at(record) };
        let bytes = match constants {
            Some((address, size)) => Some((address, u64::from(size))),
            // SAFETY: as above.
            None => match unsafe { r.views.raw_view(record) } {
                RawView::Buffer(v) => {
                    let raw = (v.form == super::decode::Form::Raw && !v.unordered)
                        .then(|| (v.address + u64::from(v.shift), v.bytes() - u64::from(v.shift)));
                    self.last_view = Some((record, v));
                    raw
                }
                RawView::Other => unsafe { r.views.raw_bytes(record) },
            },
        };
        match bytes {
            Some((address, len)) => {
                let address = r.space.title_address(address);
                self.reach("a view of bytes", address, len);
                let short = if address % 16 == 0 { r.space.short(address, len).map_or(0, short_word) } else { 0 };
                if short == 0 && constants.is_some() {
                    // SAFETY: bytes the card would read.
                    if let Some((va, short)) = unsafe { self.copy_constants(address, len as u32) } {
                        return Cell { record, slot: NONE, short: short_word(short), va, known: true };
                    }
                    r.why_of("constants of a draw the programs cannot name", || format!("{len} bytes at {address:#x}"));
                }
                Cell { record, slot: NONE, short, va: r.space.va(address), known: true }
            }
            None => Cell { record, slot: NONE, short: 0, va: 0, known: true },
        }
    }

    /// The view in the slot is about to be read, by work that may be done only once: a texture that is on its way is waited for ([`Views::bring`]).
    /// (Entries a program names itself, nearly all of them the engine's own. What it looks up by numbers of its material comes when it comes.)
    #[inline]
    fn bring(&self, slot: u32) {
        if self.r.views.is_coming(slot) {
            self.r.views.bring(slot);
        }
    }

    /// The slot with the view of an entry, made now if it is a draw's own.
    #[inline]
    unsafe fn slot_of(&mut self, n: usize, i: usize, entry: u32) -> u32 {
        // Ready tables are a run of persistent records: resolve slot directly without constructing a Cell.
        let t = &self.tables[n][i];
        let run = t.run;
        if run != NONE {
            return self.r.views.ready_slot(run, entry).unwrap_or(NULL);
        }
        if let Some(&c) = t.cells.get(entry as usize)
            && c.known
            && c.slot != NONE
        {
            return c.slot;
        }
        self.last_view = None;
        // SAFETY: the caller's.
        let c = unsafe { self.cell(n, i, entry) };
        if c.slot != NONE {
            return c.slot;
        }
        let slot = self.ring_slots(1);
        // SAFETY: the engine's record of this draw.
        unsafe {
            match if c.record != 0 && c.va != 0 { Views::constants_at(c.record) } else { None } {
                Some((_, size)) => {
                    let va = if c.va % 256 == 0 { c.va } else { self.beside(n, i, entry).map_or(0, |(va, _)| va) };
                    self.r.views.copied(slot, va, size);
                }
                None => {
                    if let Some((record, v)) = self.last_view.take()
                        && record == c.record
                    {
                        self.r.views.buffer_ring(slot, &v);
                    } else {
                        self.r.views.transient(slot, c.record);
                    }
                }
            }
        }
        if let Some(cell) = self.tables[n][i].cells.get_mut(entry as usize) {
            cell.slot = slot;
            if cell.va == 0 {
                cell.va = self.r.views.va(slot);
            }
        }
        slot
    }

    /// The card's address of an entry's bytes (0: it has none).
    #[inline]
    unsafe fn bytes_of(&mut self, n: usize, i: usize, entry: u32) -> u64 {
        // Ready tables: read slot card address directly without building a Cell.
        let t = &self.tables[n][i];
        let run = t.run;
        if run != NONE {
            return self.r.views.ready_va(run, entry);
        }
        if let Some(&c) = t.cells.get(entry as usize)
            && c.known
            && (c.va != 0 || c.slot != NONE)
        {
            return c.va;
        }
        // SAFETY: the caller's.
        unsafe {
            let c = self.cell(n, i, entry);
            if c.va == 0 && c.slot == NONE {
                let slot = self.slot_of(n, i, entry);
                return self.r.views.va(slot);
            }
            c.va
        }
    }

    /// The card's address of a copy of an entry's constants that begins on 256 bytes, made once a list, and their size. (Blocks of constants in
    /// the game's files begin on 16 bytes, which a card of a PC does not take as constants.) `None`: they are no constants, or have no memory.
    unsafe fn beside(&mut self, n: usize, i: usize, entry: u32) -> Option<(u64, u32)> {
        // SAFETY: the caller's: a record the engine wrote, and bytes the card would read.
        unsafe {
            let record = self.cell(n, i, entry).record;
            if record == 0 {
                return None;
            }
            let (address, size) = Views::constants_at(record)?;
            let (va, _) = self.copy_constants(self.r.space.title_address(address), size)?;
            Some((va, size.min(65536)))
        }
    }

    /// A copy of constants of the title's on a multiple of 256 bytes: its address on the card, and the short one. It serves until their memory
    /// is written again ([`Kept`]); where nobody sees that it is one of this list's, in the tables' buffer. `None`: they have no memory.
    unsafe fn copy_constants(&mut self, address: u64, size: u32) -> Option<(u64, u64)> {
        let size = size.min(65536);
        if let Some(&found) = self.beside.get(&(address, size)) {
            return Some(found);
        }
        // SAFETY: the caller's: bytes the card would read.
        if let Some(found) = unsafe { self.r.kept.get(address, size) } {
            self.beside.insert((address, size), found);
            return Some(found);
        }
        let (at, to) = self.room(u64::from(size), 256);
        // SAFETY: the caller's: bytes the card would read; the room is this long.
        if !unsafe { self.r.space.read(address, to.cast(), u64::from(size)) } {
            return None;
        }
        self.tally.beside += 1;
        self.tally.beside_bytes += u64::from(size);
        let t = &self.r.views.tables;
        let found = (t.va + at, t.short + at);
        self.beside.insert((address, size), found);
        Some(found)
    }

    /// `count` slots of the ring in a row.
    fn ring_slots(&mut self, count: u32) -> u32 {
        debug_assert!(count <= BLOCK);
        if self.ring.1 + count > BLOCK {
            self.ring = (self.r.views.blocks.take(), 0);
        }
        let slot = Views::ring_slot(self.ring.0, self.ring.1);
        self.ring.1 += count;
        slot
    }

    /// Room in the tables' buffer: its place there and where to write.
    fn room(&mut self, bytes: u64, align: u64) -> (u64, *mut u32) {
        debug_assert!(bytes <= PIECE);
        let mut at = self.piece.1.next_multiple_of(align);
        if at + bytes > PIECE {
            self.piece.0 = WORDS + self.r.pieces.take() * PIECE;
            at = 0;
        }
        self.piece.1 = at + bytes;
        let place = self.piece.0 + at;
        (place, (self.r.views.tables.cpu + place as usize) as *mut u32)
    }

    /// Where the words of table `i` lie in the tables' buffer, for a program that wants them so.
    ///
    /// Most programs take a word with a short address as well as a slot's number. `plan` names the entries it takes as a number only, and
    /// `halves` those it wants shown another way: a table with such an entry gets words of its own.
    #[expect(clippy::too_many_arguments, reason = "all of it is the call's")]
    unsafe fn words(&mut self, n: usize, i: usize, title_slot: u8, packed: bool, plan: &Plan, stage_no: u32, halves: &[(u8, u32)]) -> u64 {
        let run = self.tables[n][i].run;
        if run != NONE && plan.slot_entries.is_empty() && halves.is_empty() {
            return Views::table(run, packed);
        }
        let r = self.shared();
        let of_table = |all: &[(u8, u32)]| -> (usize, usize) {
            if all.is_empty() {
                return (0, 0);
            }
            let from = all.partition_point(|&(s, _)| s < title_slot);
            (from, all[from..].partition_point(|&(s, _)| s == title_slot) + from)
        };
        let ((s0, s1), (h0, h1)) = (of_table(&plan.slot_entries), of_table(halves));
        let (numbers, halves) = (&plan.slot_entries[s0..s1], &halves[h0..h1]);
        if n == 1 && !numbers.is_empty() && r.views.any_coming() {
            for &(_, e) in numbers {
                // SAFETY: the caller's.
                let slot = unsafe { self.slot_of(n, i, e) };
                self.bring(slot);
            }
        }
        let special = if run != NONE {
            !halves.is_empty() || numbers.iter().any(|&(_, e)| r.views.ready_slot(run, e).is_some_and(|slot| r.views.is_short(slot)))
        } else {
            !halves.is_empty() || !numbers.is_empty()
        };
        if run != NONE && !special {
            return Views::table(run, packed);
        }
        let key = WordsKey { packed, plan: std::ptr::from_ref(plan) as usize, stage: stage_no, slot: title_slot };
        if let Some(&(_, at)) = self.tables[n][i].words.iter().find(|w| w.0 == key) {
            return at;
        }
        // SAFETY: the caller's.
        unsafe {
            let last = numbers.last().into_iter().chain(halves.last()).map(|e| e.1 + 1).max().unwrap_or(0);
            let count = if run != NONE {
                self.tally.ready_copied += 1;
                let said = u32::from(get::<u16>(self.tables[n][i].layout + 8));
                if said == 0 { UNSAID.max(last) } else { said.max(last) }
            } else {
                self.tables[n][i].cells.len() as u32
            };
            // (Looked up first: a view made on the way takes room of the ring, not of the words.)
            let mut stack = [0u32; 64];
            let mut scratch = std::mem::take(&mut self.word_scratch);
            let words: &mut [u32] = if count as usize <= stack.len() {
                &mut stack[..count as usize]
            } else {
                scratch.clear();
                scratch.resize(count as usize, 0);
                &mut scratch
            };
            if halves.is_empty() && numbers.is_empty() {
                for (e, slot_out) in words.iter_mut().enumerate() {
                    let e = e as u32;
                    let c = self.cell(n, i, e);
                    *slot_out = if c.short != 0 {
                        c.short
                    } else {
                        let slot = if c.slot != NONE { c.slot } else { self.slot_of(n, i, e) };
                        r.views.word(slot, packed)
                    };
                }
            } else {
                // Both lists are sorted: one cursor each replaces a binary search per entry.
                let (mut ni, mut hi) = (0usize, 0usize);
                for (e, slot_out) in words.iter_mut().enumerate() {
                    let e = e as u32;
                    while ni < numbers.len() && numbers[ni].1 < e {
                        ni += 1;
                    }
                    while hi < halves.len() && halves[hi].1 < e {
                        hi += 1;
                    }
                    let c = self.cell(n, i, e);
                    let half = hi < halves.len() && halves[hi].1 == e;
                    let number = ni < numbers.len() && numbers[ni].1 == e;
                    *slot_out = if half {
                        let twin = self.ring_slots(1);
                        if c.record != 0 && r.views.twin(twin, c.record) {
                            r.views.slot_word(twin, packed)
                        } else {
                            let slot = if c.slot != NONE { c.slot } else { self.slot_of(n, i, e) };
                            r.views.slot_word(slot, packed)
                        }
                    } else if number {
                        let copy = if c.va % 256 != 0 { self.beside(n, i, e) } else { None };
                        if let Some((va, size)) = copy {
                            let slot = self.ring_slots(1);
                            r.views.copied(slot, va, size);
                            slot
                        } else {
                            let slot = if c.slot != NONE { c.slot } else { self.slot_of(n, i, e) };
                            r.views.slot_word(slot, packed)
                        }
                    } else if c.short != 0 {
                        c.short
                    } else {
                        let slot = if c.slot != NONE { c.slot } else { self.slot_of(n, i, e) };
                        r.views.word(slot, packed)
                    };
                }
            }
            let (at, to) = self.room(u64::from(count.max(1)) * 4, 16);
            std::ptr::copy_nonoverlapping(words.as_ptr(), to, words.len());
            self.word_scratch = scratch;
            self.tally.table_words += u64::from(count);
            self.tables[n][i].words.push((key, at));
            at
        }
    }

    /// Sets what one program of a pipeline wants.
    #[expect(clippy::too_many_arguments, reason = "all of it is the draw's")]
    unsafe fn stage(&mut self, list: &ID3D12GraphicsCommandList7, pipe: Pipe, n: usize, roots: &Roots, plan: &Plan, stage_no: u32, stage: &StagePlan, quad: u32) {
        let r = self.shared();
        let nothing = r.nothing.va;
        let (_, constants, shader, unordered) = pipe.values();
        let halves_mask = halves_slot_mask(&stage.halves);
        // SAFETY: the caller's, all the way down.
        unsafe {
            let mut shifts = 0u32;
            for v in &stage.raw_srvs {
                let va = match self.root_cache[n].table_at(v.slot, roots) {
                    Some(i) => self.bytes_of(n, i, v.entry),
                    None => 0,
                };
                shifts |= ((va % 16 / 4) as u32) << (2 * v.shift_index);
                self.set(list, n, v.param, Kind::Shader, if va == 0 { nothing } else { va & !15 });
            }
            for v in &stage.structures {
                let named = self.root_cache[n].table_at(v.slot, roots).and_then(|i| self.structure_named(n, i, v.entry));
                let (at, place) = match named.and_then(|addr| r.rays.bound(addr).map(|b| (addr, b))) {
                    Some((addr, (true, place))) => (addr, place),
                    other => {
                        if let Some(addr) = named
                            && r.rays.on()
                            && other.is_none_or(|(_, (built, _))| !built)
                        {
                            r.why_of("a structure for rays that was not built", || format!("{addr:#x}"));
                        }
                        (r.rays.nothing, None)
                    }
                };
                self.set(list, n, v.param, Kind::Shader, at);
                if let Some(param) = v.places {
                    let places = place.map_or(nothing, |place| r.rays.pool() + place);
                    self.set(list, n, param, Kind::Unordered, places);
                }
            }
            if let Some(param) = stage.pool {
                self.set(list, n, param, Kind::Unordered, r.rays.pool());
            }
            for v in &stage.cbvs {
                let table_idx = self.root_cache[n].table_at(v.slot, roots);
                let va = match table_idx {
                    Some(i) => match self.bytes_of(n, i, v.entry) {
                        va if va % 256 == 0 => va,
                        _ => self.beside(n, i, v.entry).map_or(0, |(va, _)| va),
                    },
                    None => 0,
                };
                if va == 0 {
                    let c = table_idx.map(|i| self.cell(n, i, v.entry)).filter(|c| c.record != 0);
                    let says = c.and_then(|c| Views::constants_at(c.record));
                    // (The engine has records that say there are none.)
                    if !matches!(says, Some((0, _) | (_, 0))) && !c.is_some_and(|c| r.engine.no_constants(c.record as usize)) {
                        r.why_of("a program's constants that are nowhere", || format!("entry {} of table {}: {:?} says {}", v.entry, v.slot, c.map(|c| (c.slot, c.short)), r.of_record(c.map_or(0, |c| c.record))));
                    }
                }
                self.set(list, n, v.param, Kind::Constants, if va == 0 { nothing } else { va });
            }
            for (all, (first, count), values, kind) in
                [(&stage.root_srvs, roots.shader, shader, Kind::Shader), (&stage.root_uavs, roots.unordered, unordered, Kind::Unordered)]
            {
                for v in all {
                    let i = v.slot.wrapping_sub(first);
                    let mut va = 0;
                    if i < count {
                        let address = r.space.title_address(ctx!(self, values + 8 * usize::from(i)));
                        self.reach("a root address", address, 4);
                        va = r.space.va(address);
                    }
                    self.set(list, n, v.param, kind, if va == 0 { nothing } else { va });
                }
            }
            if !stage.root_cbvs.is_empty() {
                r.why("a root constant view of the title's");
                stage.root_cbvs.iter().for_each(|v| self.set(list, n, v.param, Kind::Constants, nothing));
            }
            for run in stage.srvs.iter().chain(&stage.uavs) {
                let (slot, of_run) = self.run(n, roots, run, &stage.halves, halves_mask);
                shifts |= of_run;
                self.set(list, n, run.param, Kind::Views, r.views.card(slot).ptr);
            }
            for s in &stage.samplers {
                // (All of them name the engine's sampler heap itself, by number.)
                if s.slot != 0xff {
                    r.why("samplers out of a table");
                }
                self.set(list, n, s.param, Kind::Views, r.views.sampler_card(s.first).ptr);
            }
            let Some(w) = &stage.words else { return };
            let mut words = [0u32; 64];
            for &(i, from) in &w.from {
                let word = match from {
                    Source::Constant { dword, .. } => ctx!(self, constants + 4 * dword as usize),
                    Source::Table { slot, packed } => match self.root_cache[n].table_at(slot, roots) {
                        Some(i) => (self.words(n, i, slot, packed, plan, stage_no, &stage.halves) * 8) as u32,
                        None => {
                            r.why("a program wants a table the engine's layout does not have");
                            0
                        }
                    },
                    Source::Zero | Source::FirstGroupX => 0,
                    Source::Address { slot, entry, high } => {
                        let at = self.root_cache[n].table_at(slot, roots).and_then(|i| self.structure_named(n, i, entry)).unwrap_or(0);
                        if high { (at >> 32) as u32 } else { at as u32 }
                    }
                    Source::QuadMask => quad,
                    Source::RawShifts => shifts,
                    Source::Other(what) => {
                        r.why(&format!("a program wants a word of kind {what:#x}"));
                        0
                    }
                };
                if let Some(to) = words.get_mut(i as usize) {
                    *to = word;
                }
            }
            let words = &words[..(w.count as usize).min(64)];
            match w.at {
                WordsAt::Constants { param } => {
                    if self.sets[n].has(param, words) {
                        return;
                    }
                    if n == 0 {
                        list.SetGraphicsRoot32BitConstants(param, words.len() as u32, words.as_ptr().cast(), 0);
                    } else {
                        list.SetComputeRoot32BitConstants(param, words.len() as u32, words.as_ptr().cast(), 0);
                    }
                }
                WordsAt::View { param } => {
                    if self.sets[n].has(param, words) {
                        return;
                    }
                    let (at, to) = self.room(256, 256);
                    std::ptr::copy_nonoverlapping(words.as_ptr(), to, words.len());
                    self.set(list, n, param, Kind::Constants, r.views.tables.va + at);
                }
            }
        }
    }

    /// The first of the slots with a run of views: the view's own where it is one, else copies in the ring. And the bits of
    /// [`Source::RawShifts`] that belong to the raw views among them: their descriptors begin on 16 bytes, the program adds the rest.
    unsafe fn run(&mut self, n: usize, roots: &Roots, run: &Run, halves: &[(u8, u32)], halves_mask: u64) -> (u32, u32) {
        let r = self.shared();
        let shift = |v: &super::plan::TableView, slot: u32| if v.shift_index < 16 { r.views.shift(slot) << (2 * v.shift_index) } else { 0 };
        let check_halves = halves_mask != 0 && (run.slot_mask & halves_mask) != 0;
        // SAFETY: the caller's.
        unsafe {
            if let (1, [(0, v)]) = (run.count, &run.views[..])
                && (!check_halves || halves.binary_search(&(v.slot, v.entry)).is_err())
            {
                return match self.root_cache[n].table_at(v.slot, roots) {
                    Some(i) => {
                        let slot = self.slot_of(n, i, v.entry);
                        self.bring(slot);
                        (slot, shift(v, slot))
                    }
                    None => (NULL, 0),
                };
            }
            let stamps = self.root_cache[n].run_stamps(run.slot_mask, &self.tables[n]);
            let key = (std::ptr::from_ref(run) as usize, stamps);
            if let Some(&known) = self.runs.get(&key) {
                self.tally.runs_kept += 1;
                return known;
            }
            /// Nearly all runs are shorter: those take no memory of the heap's.
            const SHORT: usize = 64;
            let (mut few, mut many);
            let from: &mut [u32] = if run.count as usize <= SHORT {
                few = [NULL; SHORT];
                &mut few[..run.count as usize]
            } else {
                many = vec![NULL; run.count as usize];
                &mut many
            };
            let any_coming = r.views.any_coming();
            let mut shifts = 0;
            for (place, v) in &run.views {
                let Some(i) = self.root_cache[n].table_at(v.slot, roots) else { continue };
                let mut slot = self.slot_of(n, i, v.entry);
                if any_coming {
                    self.bring(slot);
                }
                if check_halves && halves.binary_search(&(v.slot, v.entry)).is_ok() {
                    let (twin, record) = (self.ring_slots(1), self.cell(n, i, v.entry).record);
                    if record != 0 && r.views.twin(twin, record) {
                        slot = twin;
                    }
                }
                if let Some(f) = from.get_mut(*place as usize) {
                    *f = slot;
                }
                shifts |= shift(v, slot);
            }
            if from.windows(2).all(|w| w[1] == w[0] + 1) {
                self.tally.runs_in_place += 1;
                self.runs.insert(key, (from[0], shifts));
                return (from[0], shifts);
            }
            let mut hash = Sum::default();
            hash.write_usize(from.len());
            for &s in &*from {
                hash.write_u32(s);
            }
            let key_hash = hash.finish();
            if let Some(&(off, len, first)) = self.copies.get(&key_hash)
                && self.copies_buf.get(off as usize..off as usize + len as usize) == Some(&*from)
            {
                self.tally.runs_again += 1;
                self.runs.insert(key, (first, shifts));
                return (first, shifts);
            }
            let first = self.ring_slots(run.count);
            // Views that follow each other there too are copied in one go (batched when >=2 runs).
            let mut segs = [(0u32, 0u32); 64];
            let mut seg_count = 0usize;
            let mut flushed = 0u32;
            let mut at = 0;
            while at < from.len() {
                let start = from[at];
                let mut same = 1usize;
                while at + same < from.len() && from[at + same] == start + same as u32 {
                    same += 1;
                }
                segs[seg_count] = (start, same as u32);
                seg_count += 1;
                at += same;
                if seg_count == segs.len() {
                    r.views.copy_many(first + flushed, &segs[..seg_count]);
                    flushed = at as u32;
                    seg_count = 0;
                }
            }
            if seg_count != 0 {
                r.views.copy_many(first + flushed, &segs[..seg_count]);
            }
            self.tally.runs += 1;
            if from.len() <= u16::MAX as usize && self.copies_buf.len() + from.len() <= u32::MAX as usize {
                let off = self.copies_buf.len() as u32;
                self.copies_buf.extend_from_slice(from);
                self.copies.insert(key_hash, (off, from.len() as u16, first));
            }
            self.runs.insert(key, (first, shifts));
            (first, shifts)
        }
    }
}

/// Counts why and gives nothing.
fn why<T>(r: &Renderer, why: &str) -> Option<T> {
    r.why(why);
    None
}

/// A list of rectangles as the pipeline draws them.
fn rectangles(how: Rectangles, work: Work) -> Option<Work> {
    match (how, work) {
        (Rectangles::GeometryStage, w) => Some(w),
        (Rectangles::Itself, Work::Vertices { count, instances, first }) => Some(Work::Vertices { count: 2 * count, instances, first: 2 * first }),
        _ => None,
    }
}

#[cfg(test)]
#[path = "recorder_tests.rs"]
mod tests;

#[cfg(test)]
mod hot_path_tests {
    use super::*;

    #[test]
    fn root_table_cache_matches_roots_table_at_and_hoists_masks() {
        let roots = Roots {
            tables: [(0x1000, 3), (0, 7), (0x2000, 3), (0x3000, 70)],
            ..Default::default()
        };
        let mut cache = RootTableCache::default();
        cache.sync(&roots.tables);

        assert_eq!(cache.active_mask, 0b1101);
        assert!(cache.has_high_slot);
        // First active table wins for duplicate slot 3; inactive slot 7 returns None; high slot 70 falls back.
        for slot in [0u8, 3, 7, 15, 63, 64, 70, 255] {
            assert_eq!(cache.table_at(slot, &roots), roots.table_at(slot), "slot {slot}");
        }

        let mut tables: [Table; 4] = Default::default();
        for (i, t) in tables.iter_mut().enumerate() {
            t.stamp = (i as u64 + 1) * 100;
        }
        // Only slot 3 set: table 0 and table 2 match slot 3, table 3 matches because slot 70 >= 64.
        assert_eq!(cache.run_stamps(1u64 << 3, &tables), [100, 0, 300, 400]);
        // Slot 5 set: only high-slot table 3 matches.
        assert_eq!(cache.run_stamps(1u64 << 5, &tables), [0, 0, 0, 400]);
        // Empty slot_mask: no tables match.
        assert_eq!(cache.run_stamps(0, &tables), [0, 0, 0, 0]);
    }

    #[test]
    fn halves_slot_mask_and_all_table_bits_cover_expected_bits() {
        assert_eq!(halves_slot_mask(&[]), 0);
        assert_eq!(halves_slot_mask(&[(0, 1), (5, 2), (63, 0)]), (1u64 << 0) | (1u64 << 5) | (1u64 << 63));
        assert_eq!(halves_slot_mask(&[(2, 0), (64, 1)]), u64::MAX);
        assert_eq!(ALL_TABLE_BITS, 0xf0ff);
        for i in 0..4 {
            assert_ne!(ALL_TABLE_BITS & engine::table_bits(i), 0);
        }
    }

    #[test]
    fn set_has_caches_up_to_two_constant_blocks() {
        let mut set = Set::default();
        assert!(!set.has(1, &[10, 20]));
        assert!(set.has(1, &[10, 20]));
        assert!(!set.has(1, &[10, 21]));
        assert!(set.has(1, &[10, 21]));
        assert!(!set.has(4, &[7, 8, 9]));
        assert!(set.has(4, &[7, 8, 9]));
        // Third distinct param cannot be cached and must report false.
        assert!(!set.has(9, &[1]));
        assert!(!set.has(9, &[1]));
        set.anew(0xdeadbeef);
        assert!(!set.has(1, &[10, 21]));
    }

    #[test]
    fn inbox_empty_fast_skip_and_drain_semantics() {
        let inbox = Inbox::default();
        let mut out = Vec::new();
        assert!(inbox.is_empty());
        inbox.take(&mut out);
        assert!(out.is_empty());

        inbox.put([Said::Memory, Said::First { object: 0x100, range: [0, 1, 0], written: true }]);
        assert!(!inbox.is_empty());
        inbox.take(&mut out);
        assert!(inbox.is_empty());
        assert_eq!(out.len(), 2);

        // Subsequent empty take does not mutate output.
        inbox.take(&mut out);
        assert_eq!(out.len(), 2);
    }

    #[test]
    fn compact_said_skips_redundant_barriers_and_preserves_required_transitions() {
        let sub0 = [0, 1, 0, 1, 0, 1];
        let sub1 = [1, 1, 0, 1, 0, 1];
        let t_uav = Said::Texture { layouts: [0, 3], object: 0x1000, sub: sub0 };
        let t_uav_to_srv = Said::Texture { layouts: [3, 5], object: 0x1000, sub: sub0 };
        let t_sub1 = Said::Texture { layouts: [0, 3], object: 0x1000, sub: sub1 };
        let t_other = Said::Texture { layouts: [0, 3], object: 0x2000, sub: sub0 };

        // Duplicate Memory and consecutive duplicate Texture barriers collapse.
        let mut batch = vec![Said::Memory, Said::Memory, t_uav, t_uav, Said::Memory, t_uav, t_uav_to_srv, t_sub1, t_other];
        compact_said(&mut batch);
        assert_eq!(batch, vec![Said::Memory, t_uav, t_uav_to_srv, t_sub1, t_other]);

        // Non-consecutive toggle (0->3, 3->0, 0->3) MUST preserve every transition in order.
        let t_back = Said::Texture { layouts: [3, 0], object: 0x1000, sub: sub0 };
        let mut toggle = vec![t_uav, t_back, t_uav];
        compact_said(&mut toggle);
        assert_eq!(toggle, vec![t_uav, t_back, t_uav]);

        // Write layouts (3 = UAV, 8 = copy dst, 10 = resolve/copy write) MUST require memory sync.
        assert!(barrier_needs_memory(3));
        assert!(barrier_needs_memory(8));
        assert!(barrier_needs_memory(10));
        assert!(!barrier_needs_memory(0));
        assert!(!barrier_needs_memory(2));
        assert!(!barrier_needs_memory(5));
    }
}

#[cfg(test)]
mod async_compute_tests {
    use super::super::layouts::Layout;
    use super::*;

    fn base_eligibility() -> ComputeEligibility {
        ComputeEligibility {
            is_compute_context: false,
            async_compute_enabled: true,
            open_list_is_direct: false,
            open_list_is_compute: false,
            open_direct_worked: false,
            work: ComputeWork::Dispatch,
            has_open_queries: false,
            tracker_legality: ComputeLegality::Legal,
            needs_graphics_capture: false,
        }
    }

    #[test]
    fn compute_eligibility_avoids_direct_fragmentation_and_routes_fresh_continued_and_bvh() {
        let base = base_eligibility();
        assert_eq!(base.decide(), ComputeDecision::Route(ComputeRoute::Fresh));
        assert!(base.can_use_compute_list());

        // Continuing an already-open COMPUTE list always routes with zero split cost.
        let cont = ComputeEligibility { open_list_is_compute: true, work: ComputeWork::Dispatch, ..base };
        assert_eq!(cont.decide(), ComputeDecision::Route(ComputeRoute::Continued));
        assert_eq!(
            ComputeEligibility { open_list_is_compute: true, work: ComputeWork::Structures, ..base }.decide(),
            ComputeDecision::Route(ComputeRoute::Continued)
        );
        assert_eq!(
            ComputeEligibility { open_list_is_compute: true, work: ComputeWork::Compact, ..base }.decide(),
            ComputeDecision::Route(ComputeRoute::Continued)
        );

        // Routine dispatch() calls MUST NOT split an already-open worked DIRECT list (prevents DIRECT <-> COMPUTE ping-pong).
        let direct_worked = ComputeEligibility { open_list_is_direct: true, open_direct_worked: true, ..base };
        assert_eq!(direct_worked.decide(), ComputeDecision::Fallback(ComputeFallback::DirectOpen));
        assert!(!direct_worked.can_use_compute_list());

        // Heavy BVH structures() and make_small() calls still split an open worked DIRECT list.
        assert_eq!(
            ComputeEligibility { work: ComputeWork::Structures, ..direct_worked }.decide(),
            ComputeDecision::Route(ComputeRoute::SplitDirect)
        );
        assert_eq!(
            ComputeEligibility { work: ComputeWork::Compact, ..direct_worked }.decide(),
            ComputeDecision::Route(ComputeRoute::SplitDirect)
        );

        // An unworked (empty) DIRECT list can transition to COMPUTE with zero GPU/submit fragmentation.
        assert_eq!(
            ComputeEligibility { open_list_is_direct: true, open_direct_worked: false, work: ComputeWork::Dispatch, ..base }.decide(),
            ComputeDecision::Route(ComputeRoute::SplitDirect)
        );

        // Every safety guard and kill-switch produces its exact fallback reason.
        assert_eq!(
            ComputeEligibility { async_compute_enabled: false, ..base }.decide(),
            ComputeDecision::Fallback(ComputeFallback::Disabled)
        );
        assert_eq!(
            ComputeEligibility { has_open_queries: true, ..base }.decide(),
            ComputeDecision::Fallback(ComputeFallback::QueriesActive)
        );
        assert_eq!(
            ComputeEligibility { needs_graphics_capture: true, ..base }.decide(),
            ComputeDecision::Fallback(ComputeFallback::CaptureActive)
        );
        assert_eq!(
            ComputeEligibility { tracker_legality: ComputeLegality::BoundTargets, ..base }.decide(),
            ComputeDecision::Fallback(ComputeFallback::TrackerBound)
        );
        assert_eq!(
            ComputeEligibility { tracker_legality: ComputeLegality::DepthTwin, ..base }.decide(),
            ComputeDecision::Fallback(ComputeFallback::DepthTwin)
        );
        assert_eq!(
            ComputeEligibility { tracker_legality: ComputeLegality::LayoutIllegal, ..base }.decide(),
            ComputeDecision::Fallback(ComputeFallback::LayoutIllegal)
        );

        // Native async compute contexts always use compute lists regardless of graphics flags.
        assert!(
            ComputeEligibility {
                is_compute_context: true,
                async_compute_enabled: false,
                open_list_is_direct: true,
                open_list_is_compute: false,
                open_direct_worked: true,
                work: ComputeWork::Dispatch,
                has_open_queries: true,
                tracker_legality: ComputeLegality::LayoutIllegal,
                needs_graphics_capture: true,
            }
            .can_use_compute_list()
        );
    }

    #[test]
    fn compute_barriers_never_emit_graphics_only_sync_access_or_layout() {
        assert!(Layout::Home.is_compute_legal());
        assert!(Layout::Written.is_compute_legal());
        assert!(!Layout::Target.is_compute_legal());
        assert!(!Layout::Depth.is_compute_legal());
        assert!(!Layout::DepthRead.is_compute_legal());

        let graphics_only_sync = D3D12_BARRIER_SYNC_ALL_SHADING.0
            | D3D12_BARRIER_SYNC_VERTEX_SHADING.0
            | D3D12_BARRIER_SYNC_PIXEL_SHADING.0
            | D3D12_BARRIER_SYNC_RENDER_TARGET.0
            | D3D12_BARRIER_SYNC_DEPTH_STENCIL.0;
        let graphics_only_access = D3D12_BARRIER_ACCESS_RENDER_TARGET.0
            | D3D12_BARRIER_ACCESS_DEPTH_STENCIL_WRITE.0
            | D3D12_BARRIER_ACCESS_DEPTH_STENCIL_READ.0;

        for layout in [Layout::Home, Layout::Written] {
            let (sync, access) = layout.uses_for(true);
            assert_eq!(sync.0 & graphics_only_sync, 0, "{layout:?} emitted graphics-only sync {:#x}", sync.0);
            assert_eq!(access.0 & graphics_only_access, 0, "{layout:?} emitted graphics-only access {:#x}", access.0);
            assert!(matches!(layout.api(), D3D12_BARRIER_LAYOUT_COMMON | D3D12_BARRIER_LAYOUT_UNORDERED_ACCESS));
        }

        // Direct lists keep ALL_SHADING on Written; compute lists narrow it to COMPUTE_SHADING.
        let (direct_sync, _) = Layout::Written.uses_for(false);
        let (compute_sync, _) = Layout::Written.uses_for(true);
        assert_ne!(direct_sync.0 & D3D12_BARRIER_SYNC_ALL_SHADING.0, 0);
        assert_eq!(compute_sync.0 & D3D12_BARRIER_SYNC_ALL_SHADING.0, 0);
        assert_ne!(compute_sync.0 & D3D12_BARRIER_SYNC_COMPUTE_SHADING.0, 0);
        assert_ne!(compute_sync.0 & D3D12_BARRIER_SYNC_CLEAR_UNORDERED_ACCESS_VIEW.0, 0);

        // Fresh default tracker is compute-legal in both fresh and continued modes.
        let tracker = Tracker::default();
        assert_eq!(tracker.compute_legality(false), ComputeLegality::Legal);
        assert_eq!(tracker.compute_legality(true), ComputeLegality::Legal);
        assert!(tracker.is_compute_legal());
    }

    #[test]
    fn async_compute_diagnostic_counters_track_routes_and_fallbacks() {
        let counts = AsyncComputeCounts::default();
        counts.record(ComputeWork::Dispatch, ComputeDecision::Route(ComputeRoute::Fresh));
        counts.record(ComputeWork::Dispatch, ComputeDecision::Route(ComputeRoute::Continued));
        counts.record(ComputeWork::Structures, ComputeDecision::Route(ComputeRoute::SplitDirect));
        counts.record(ComputeWork::Compact, ComputeDecision::Route(ComputeRoute::SplitDirect));
        counts.record(ComputeWork::Dispatch, ComputeDecision::Fallback(ComputeFallback::DirectOpen));
        counts.record(ComputeWork::Dispatch, ComputeDecision::Fallback(ComputeFallback::CaptureActive));
        counts.record(ComputeWork::Structures, ComputeDecision::Fallback(ComputeFallback::QueriesActive));
        counts.record(ComputeWork::Structures, ComputeDecision::Fallback(ComputeFallback::DepthTwin));
        counts.mid_barrier_split.fetch_add(1, Relaxed);

        let line = counts.line();
        assert!(line.contains("routed 4 (dispatch 2, structures 1, compact 1; fresh 1, continued 1, split_direct 2)"), "{line}");
        assert!(
            line.contains(
                "fallback 4 (disabled 0, direct_open 1, queries_active 1, tracker_bound 0, depth_twin 1, layout_illegal 0, capture_active 1; mid_barrier_split 1)"
            ),
            "{line}"
        );
    }

    #[test]
    fn rrhit_capture_hash_filter_only_matches_capture_shaders() {
        assert!(is_rrhit_capture_hash(crate::dlss::rrhit::RESOLVE_HASH));
        assert!(is_rrhit_capture_hash(crate::dlss::rrhit::RESOLVE_ALT_HASH));
        assert!(is_rrhit_capture_hash(crate::dlss::rrhit::SPATIAL_HASH));
        assert!(!is_rrhit_capture_hash(0));
        assert!(!is_rrhit_capture_hash(0x1234_5678_9abc_def0));
    }
}
