//! Shared fence-deferred retirement queue for upscaler GPU resources and SDK handles.
//!
//! Retired resources are tagged with the `Instant` of retirement and only dropped once
//! `render::through` confirms all command lists begun before that instant have completed
//! on the GPU. Extracted entries are always dropped outside the retirement mutex so
//! `ffxDestroyContext`, `ngx.release_raw`, and COM `Release` never run while holding the lock.

use std::any::Any;
use std::sync::{Mutex, PoisonError};
use std::time::Instant;

use crate::render;

struct Queue {
    entries: Mutex<Vec<(Instant, Box<dyn Any + Send>)>>,
}

impl Queue {
    const fn new() -> Self {
        Self { entries: Mutex::new(Vec::new()) }
    }

    fn defer_with<T: Send + 'static>(&self, resource: Option<T>, now: Instant, through: impl Fn(Instant) -> bool) {
        let gone: Vec<_> = {
            let mut entries = self.entries.lock().unwrap_or_else(PoisonError::into_inner);
            if let Some(resource) = resource {
                entries.push((now, Box::new(resource)));
            }
            if entries.is_empty() {
                Vec::new()
            } else {
                entries.extract_if(.., |(when, _)| through(*when)).collect()
            }
        };
        drop(gone);
    }

    fn drain_with(&self, through: impl Fn(Instant) -> bool) {
        let gone: Vec<_> = {
            let mut entries = self.entries.lock().unwrap_or_else(PoisonError::into_inner);
            if entries.is_empty() {
                Vec::new()
            } else {
                entries.extract_if(.., |(when, _)| through(*when)).collect()
            }
        };
        drop(gone);
    }

    #[cfg(test)]
    fn len(&self) -> usize {
        self.entries.lock().unwrap_or_else(PoisonError::into_inner).len()
    }
}

static QUEUE: Queue = Queue::new();

/// Queues an optional GPU resource or SDK handle for deferred drop and drains any
/// previously retired entries whose GPU work has completed.
pub(crate) fn defer<T: Send + 'static>(resource: Option<T>) {
    QUEUE.defer_with(resource, Instant::now(), render::through);
}

/// Non-blockingly drops all retired entries whose GPU work has completed according to `render::through`.
pub(crate) fn drain() {
    QUEUE.drain_with(render::through);
}

#[cfg(test)]
mod tests {
    use std::sync::Arc;
    use std::sync::atomic::{AtomicBool, Ordering};
    use std::time::Duration;

    use super::*;

    struct DropRecorder {
        id: u32,
        log: Arc<Mutex<Vec<u32>>>,
    }

    impl Drop for DropRecorder {
        fn drop(&mut self) {
            self.log.lock().unwrap().push(self.id);
        }
    }

    #[test]
    fn defers_until_fence_completes() {
        let queue = Queue::new();
        let dropped = Arc::new(Mutex::new(Vec::new()));
        let t0 = Instant::now();

        queue.defer_with(Some(DropRecorder { id: 1, log: dropped.clone() }), t0, |_| false);
        assert_eq!(queue.len(), 1);
        assert!(dropped.lock().unwrap().is_empty());

        queue.drain_with(|_| false);
        assert_eq!(queue.len(), 1);
        assert!(dropped.lock().unwrap().is_empty());

        queue.drain_with(|_| true);
        assert_eq!(queue.len(), 0);
        assert_eq!(*dropped.lock().unwrap(), vec![1]);
    }

    #[test]
    fn drains_selectively_by_timestamp() {
        let queue = Queue::new();
        let dropped = Arc::new(Mutex::new(Vec::new()));
        let t0 = Instant::now();
        let t1 = t0 + Duration::from_secs(1);
        let t2 = t0 + Duration::from_secs(2);

        queue.defer_with(Some(DropRecorder { id: 1, log: dropped.clone() }), t0, |_| false);
        queue.defer_with(Some(DropRecorder { id: 2, log: dropped.clone() }), t1, |_| false);
        queue.defer_with(Some(DropRecorder { id: 3, log: dropped.clone() }), t2, |_| false);
        assert_eq!(queue.len(), 3);
        assert!(dropped.lock().unwrap().is_empty());

        queue.drain_with(|when| when <= t1);
        assert_eq!(queue.len(), 1);
        assert_eq!(*dropped.lock().unwrap(), vec![1, 2]);

        queue.drain_with(|when| when <= t2);
        assert_eq!(queue.len(), 0);
        assert_eq!(*dropped.lock().unwrap(), vec![1, 2, 3]);
    }

    #[test]
    fn drops_extracted_entries_outside_mutex() {
        struct LockCheckDrop {
            id: u32,
            queue: Arc<Queue>,
            lock_was_free: Arc<AtomicBool>,
            log: Arc<Mutex<Vec<u32>>>,
            reenter_at: Option<Instant>,
        }

        impl Drop for LockCheckDrop {
            fn drop(&mut self) {
                let free = self.queue.entries.try_lock().is_ok();
                self.lock_was_free.fetch_and(free, Ordering::SeqCst);
                self.log.lock().unwrap().push(self.id);
                if let Some(when) = self.reenter_at {
                    // Re-entering `defer_with` from inside `Drop` would deadlock if the mutex were held.
                    self.queue.defer_with(Some(DropRecorder { id: 99, log: self.log.clone() }), when, |_| false);
                }
            }
        }

        let queue = Arc::new(Queue::new());
        let lock_was_free = Arc::new(AtomicBool::new(true));
        let log = Arc::new(Mutex::new(Vec::new()));
        let t0 = Instant::now();
        let t1 = t0 + Duration::from_secs(1);
        let t2 = t0 + Duration::from_secs(2);

        queue.defer_with(
            Some(LockCheckDrop {
                id: 1,
                queue: queue.clone(),
                lock_was_free: lock_was_free.clone(),
                log: log.clone(),
                reenter_at: Some(t2),
            }),
            t0,
            |_| false,
        );
        queue.defer_with(
            Some(LockCheckDrop {
                id: 2,
                queue: queue.clone(),
                lock_was_free: lock_was_free.clone(),
                log: log.clone(),
                reenter_at: None,
            }),
            t1,
            |_| false,
        );

        // Defer a newer entry while draining older ready entries (t0, t1).
        queue.defer_with(Some(DropRecorder { id: 3, log: log.clone() }), t2, |when| when <= t1);

        assert!(lock_was_free.load(Ordering::SeqCst), "Drop ran while retirement mutex was still held");
        assert_eq!(*log.lock().unwrap(), vec![1, 2]);
        // Entry 3 (pushed before drain) and entry 99 (pushed re-entrantly during Drop of 1) remain queued.
        assert_eq!(queue.len(), 2);

        queue.drain_with(|_| true);
        assert_eq!(queue.len(), 0);
        assert_eq!(*log.lock().unwrap(), vec![1, 2, 3, 99]);
    }

    #[test]
    fn defer_none_drains_without_pushing() {
        let queue = Queue::new();
        let dropped = Arc::new(Mutex::new(Vec::new()));
        let t0 = Instant::now();
        let t1 = t0 + Duration::from_secs(1);

        queue.defer_with(Some(DropRecorder { id: 7, log: dropped.clone() }), t0, |_| false);
        assert_eq!(queue.len(), 1);

        queue.defer_with::<u32>(None, t1, |when| when <= t0);
        assert_eq!(queue.len(), 0);
        assert_eq!(*dropped.lock().unwrap(), vec![7]);
    }
}
