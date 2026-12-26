//! The pipelines of the engine's pipeline objects ([`super::pipelines`] has them by description).
//!
//! The engine draws with an object of its device's; what it described when it created the object was written down then
//! ([`super::device::described`]). An object's address is used again when it is gone, so the description decides: another one at the same address
//! is another pipeline.
use std::path::Path;
use std::sync::atomic::{AtomicU64, Ordering::Relaxed};
use std::sync::{Arc, Mutex, OnceLock, RwLock};
use std::time::{Duration, Instant};

use super::ahead::{Drawn, Wanted};
use super::created;
use super::desc::Pipeline;
use super::fast::Map;
use super::pipelines::{Made, Pipelines};
use super::slow::{self, On};

/// After so many turns what was drawn with in them is written down ([`Drawn::lately`]).
const LATELY: u32 = 120;

/// What the engine's object stands for.
pub(crate) struct Program {
    of: Pipeline,
    /// The engine's words for it.
    words: Arc<[u8]>,
    /// As drawn as a rule, and the form that leaves out pixels of each four ([`super::engine::quad_pixels`]).
    whole: Arc<Made>,
    quad: OnceLock<Arc<Made>>,
    pub(crate) samples: u32,
    pub(crate) sample_mask: u32,
}

/// The words the engine described an object with.
pub(crate) type Describe = Box<dyn Fn(usize) -> Option<Arc<[u8]>> + Send + Sync>;

type Known = (Arc<[u8]>, Option<Arc<Program>>);

pub(crate) struct Programs {
    pub(crate) pipelines: Pipelines,
    describe: Describe,
    by_object: RwLock<Map<usize, Known>>,
    /// Draws wait this long for a pipeline that is not made yet; then they are left out.
    wait: Duration,
    /// The list of what is drawn with, for the next start.
    drawn: Option<Drawn>,
    pub(crate) counts: Counts,
    failed: Mutex<Vec<String>>,
}

#[derive(Default)]
pub(crate) struct Counts {
    objects: AtomicU64,
    /// Objects nobody described, or whose description says something new.
    unknown: AtomicU64,
    /// Draws and dispatches left out because their pipeline was not there yet, and because there never will be one.
    pub(crate) late: AtomicU64,
    pub(crate) without: AtomicU64,
    waited_us: AtomicU64,
}

impl Program {
    /// Its programs' hashes, for people.
    pub(crate) fn names(&self) -> String {
        let of = &self.of;
        let mut names: Vec<String> = Vec::new();
        for (stage, hash) in [("cs", of.compute), ("ms", of.mesh), ("vs", of.vertex), ("ps", of.pixel)] {
            names.extend(hash.map(|h| format!("{stage}={h:016x}")));
        }
        names.join(" ")
    }

    /// Compute shader hash, if this is a compute pipeline.
    #[inline]
    pub(crate) fn compute_hash(&self) -> Option<u64> {
        self.of.compute
    }

    /// Pixel shader hash, if this is a graphics pipeline with a pixel stage.
    #[inline]
    pub(crate) fn pixel_hash(&self) -> Option<u64> {
        self.of.pixel
    }
}

/// How many previously drawn pipelines to pre-warm at startup for a retention cap of `most`.
/// Pre-warms 100% of `most` (bounded by the number of previously drawn pipelines).
pub(crate) fn ahead_count(before_len: usize, most: usize) -> usize {
    before_len.min(most)
}

impl Programs {
    pub(crate) fn new(pipelines: Pipelines, describe: Describe, wait: Duration) -> Programs {
        Programs { pipelines, describe, by_object: RwLock::default(), wait, drawn: None, counts: Counts::default(), failed: Mutex::default() }
    }

    /// Writes down from now on what is drawn with.
    pub(crate) fn noted_in(self, drawn: Option<Drawn>) -> Programs {
        Programs { drawn, ..self }
    }

    /// Makes what was drawn with in earlier runs, the first of `before` first, up to 100% of `most`. (Behind what a draw waits for.)
    pub(crate) fn ahead(&self, before: &[Wanted]) -> usize {
        let count = ahead_count(before.len(), self.pipelines.most());
        before.iter().take(count).for_each(|(of, quad)| drop(self.pipelines.prepare(of, *quad)));
        count
    }

    /// Has the driver compile what is in this PC's own list ([`super::met`]) and not kept yet: some pipelines more after each run. How many that were.
    pub(crate) fn keep(&self, list: &Path) -> usize {
        let all = created::pipelines(list).unwrap_or_default();
        all.iter().filter(|of| self.pipelines.keep(of, false) == Ok(true)).count()
    }

    /// A turn of the pipelines is over ([`Pipelines::turn`]). Now and then it is written down what was drawn with lately.
    ///
    /// # Safety
    /// As there.
    pub(crate) unsafe fn turn(&self, through: &dyn Fn(Instant) -> bool) {
        // SAFETY: the caller's.
        let now = unsafe { self.pipelines.turn(through) };
        if now.is_multiple_of(LATELY)
            && let Some(d) = &self.drawn
        {
            d.lately(&self.pipelines.wanted_since(now - LATELY));
        }
    }

    fn note(&self, of: &Pipeline, quad: bool, words: &[u8]) {
        if let Some(d) = &self.drawn {
            d.note(of, quad, words);
        }
    }

    /// What an API object of the engine's draws with. `None`: nobody knows it.
    pub(crate) fn of(&self, object: usize) -> Option<Arc<Program>> {
        let words = (self.describe)(object)?;
        if let Some((w, p)) = self.by_object.read().unwrap_or_else(|e| e.into_inner()).get(&object)
            && Arc::ptr_eq(w, &words)
        {
            return p.clone();
        }
        let program = match created::pipeline(&words) {
            Ok(of) => {
                let whole = self.pipelines.get(&of, false);
                self.note(&of, false, &words);
                let (samples, sample_mask) = of.graphics.as_ref().map_or((1, 1), |g| (g.samples.Count.max(1), g.sample_mask));
                self.counts.objects.fetch_add(1, Relaxed);
                Some(Arc::new(Program { of, words: words.clone(), whole, quad: OnceLock::new(), samples, sample_mask }))
            }
            Err(why) => {
                self.counts.unknown.fetch_add(1, Relaxed);
                self.say(&format!("a pipeline's description: {why}"));
                None
            }
        };
        self.by_object.write().unwrap_or_else(|e| e.into_inner()).insert(object, (words, program.clone()));
        program
    }

    /// The pipeline to draw with now. `None`: not yet, or never (counted).
    pub(crate) fn ready<'a>(&self, p: &'a Program, quad: bool) -> Option<&'a Arc<Made>> {
        let with_mask = || {
            self.note(&p.of, true, &p.words);
            self.pipelines.get(&p.of, true)
        };
        let made = if quad { p.quad.get_or_init(with_mask) } else { &p.whole };
        if self.pipelines.want(made) {
            return Some(made);
        }
        if let Some(why) = made.failed() {
            self.counts.without.fetch_add(1, Relaxed);
            self.say(why);
            return None;
        }
        // (It may only have been asked for ahead of its time, or its state went because nobody wanted it for long: now it is wanted.)
        let _ = self.pipelines.get(&p.of, quad);
        let began = Instant::now();
        let there = !self.wait.is_zero() && made.wait(self.wait).is_some();
        self.counts.waited_us.fetch_add(began.elapsed().as_micros() as u64, Relaxed);
        slow::spent(On::Programs, began.elapsed());
        if !there {
            self.counts.late.fetch_add(1, Relaxed);
        }
        there.then_some(made)
    }

    fn say(&self, why: &str) {
        let mut f = self.failed.lock().unwrap_or_else(|e| e.into_inner());
        if f.len() < 40 && !f.iter().any(|w| w == why) {
            tracing::warn!(why, "PC renderer: a pipeline that will not draw");
            f.push(why.to_owned());
        }
    }

    pub(crate) fn waiting(&self) -> u64 {
        self.pipelines.stats().waiting
    }

    pub(crate) fn line(&self) -> String {
        let (c, s) = (&self.counts, self.pipelines.stats());
        let n = |v: &AtomicU64| v.load(Relaxed);
        format!(
            "pipelines: {} objects of the engine's ({} not understood), {} made in {:.0} ms of threads (longest {:.0} ms), {} of them from disk in {:.0} ms, {} gone again ({} \
             may stay), {} waiting, {} failed; \
             {} draws left out until theirs is there, {} for good; waited {} ms; {} root signatures; {}; {} drawn with so far, in all runs",
            n(&c.objects),
            n(&c.unknown),
            s.made,
            s.milliseconds,
            s.longest_milliseconds,
            s.from_disk,
            s.from_disk_milliseconds,
            s.gone,
            self.pipelines.most(),
            s.waiting,
            s.failed,
            n(&c.late),
            n(&c.without),
            n(&c.waited_us) / 1000,
            s.signatures,
            self.pipelines.kept(),
            self.drawn.as_ref().map_or(0, Drawn::len)
        )
    }
}

#[cfg(test)]
mod tests {
    use super::ahead_count;
    use crate::render::pipelines::{KEPT, STAYS, kept_with, stays_with};

    #[test]
    fn startup_prewarm_schedules_full_most_budget() {
        // When fewer pipelines were drawn previously than `most`, pre-warm all of them.
        assert_eq!(ahead_count(0, 16_384), 0);
        assert_eq!(ahead_count(4_500, 16_384), 4_500);
        // When previously drawn pipelines equal or exceed `most`, pre-warm 100% of `most` (not 75%).
        assert_eq!(ahead_count(8_192, 8_192), 8_192);
        assert_eq!(ahead_count(20_000, 16_384), 16_384);
        assert_eq!(ahead_count(5_000, 0), 0);
    }

    #[test]
    fn retention_limits_scale_safely_with_system_ram() {
        // Windows `ullTotalPhys` reports slightly below nominal installed RAM (~900 MiB reserved).
        let reported = |gb: u64| (gb << 30) - (900 << 20);

        // Lower-RAM systems remain conservative.
        assert_eq!(kept_with(0), 2560);
        assert_eq!(kept_with(reported(8)), 2560);
        assert_eq!(kept_with(12 << 30), 2560);
        assert_eq!(kept_with(reported(16)), 5120);
        assert_eq!(kept_with(18 << 30), 5120);

        // High-RAM systems (>= 24-32 GiB) receive raised retention caps to prevent mid-game eviction stalls.
        assert_eq!(kept_with(reported(24)), 3 * KEPT);
        assert_eq!(kept_with(reported(32)), 4 * KEPT);
        assert_eq!(kept_with(reported(48)), 6 * KEPT);
        assert_eq!(kept_with(reported(64)), 8 * KEPT);
        assert_eq!(kept_with(reported(128)), 8 * KEPT);

        // Retention turn counts (`stays_with`) stay conservative on <= 16 GiB and increase on >= 24 GiB.
        assert_eq!(stays_with(0), STAYS);
        assert_eq!(stays_with(reported(8)), STAYS);
        assert_eq!(stays_with(reported(16)), STAYS);
        assert_eq!(stays_with(reported(24)), STAYS * 2);
        assert_eq!(stays_with(reported(32)), 600);
        assert_eq!(stays_with(reported(48)), 900);
        assert_eq!(stays_with(reported(64)), 900);

        // Verify monotonicity and safety lower bound across all RAM tiers.
        let samples = [0, reported(8), 12 << 30, reported(16), 18 << 30, reported(24), reported(32), reported(48), reported(64), u64::MAX];
        for pair in samples.windows(2) {
            assert!(kept_with(pair[0]) <= kept_with(pair[1]), "kept_with must be monotonic");
            assert!(stays_with(pair[0]) <= stays_with(pair[1]), "stays_with must be monotonic");
            assert!(stays_with(pair[0]) >= STAYS, "stays_with must never drop below STAYS");
        }
        assert!(stays_with(u64::MAX) >= STAYS);
    }
}
