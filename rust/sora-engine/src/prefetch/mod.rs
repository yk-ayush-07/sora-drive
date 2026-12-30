//! Sequential/strided access detection and the prioritized
//! foreground/background prefetch scheduler.
//!
//! Parity with the .NET `SequentialAccessDetector` + `PrefetchScheduler`:
//! per-file access history feeds a lookahead window that scales
//! 1 -> 2 -> 4 -> 8 chunks on sequential/strided reads and resets on random
//! jumps. Foreground prefetches bypass the background channel entirely;
//! background prefetches are drained from a channel by a single loop, and a
//! bounded semaphore caps total in-flight fetches across both lanes.

use std::collections::HashMap;
use std::future::Future;
use std::pin::Pin;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;

use parking_lot::Mutex;
use tokio::sync::{mpsc, Semaphore};

use crate::error::Result;

const MAX_HISTORY: usize = 8;
const INITIAL_LOOKAHEAD_CHUNKS: usize = 1;
const MAX_LOOKAHEAD_CHUNKS: usize = 8;

#[derive(Debug, Default)]
struct AccessHistory {
    entries: Vec<(i64, i64)>,
    lookahead_chunks: usize,
}

/// Per-file sequential / strided access pattern tracker (C#
/// `SequentialAccessDetector`).
#[derive(Debug, Default)]
pub struct SequentialAccessDetector {
    histories: Mutex<HashMap<String, AccessHistory>>,
}

impl SequentialAccessDetector {
    pub fn new() -> Self {
        SequentialAccessDetector {
            histories: Mutex::new(HashMap::new()),
        }
    }

    /// Records a read access for `file_key` at `offset`/`length`.
    pub fn record_access(&self, file_key: &str, offset: i64, length: i64) {
        if file_key.is_empty() {
            return;
        }
        let mut histories = self.histories.lock();
        let history = histories
            .entry(file_key.to_string())
            .or_insert_with(|| AccessHistory {
                entries: Vec::new(),
                lookahead_chunks: INITIAL_LOOKAHEAD_CHUNKS,
            });
        history.entries.push((offset, length));
        if history.entries.len() > MAX_HISTORY {
            history.entries.remove(0);
        }
    }

    /// Returns `(true, lookahead)` when the pattern ending at the current
    /// access is sequential/strided; each qualifying call doubles the window
    /// (capped at 8). A non-sequential pattern resets the window to 1 and
    /// returns `(false, 1)`.
    pub fn try_get_lookahead(
        &self,
        file_key: &str,
        _current_offset: i64,
        _current_length: i64,
    ) -> (bool, usize) {
        if file_key.is_empty() {
            return (false, INITIAL_LOOKAHEAD_CHUNKS);
        }
        let mut histories = self.histories.lock();
        let Some(history) = histories.get_mut(file_key) else {
            return (false, INITIAL_LOOKAHEAD_CHUNKS);
        };
        if history.entries.len() < 2 {
            return (false, INITIAL_LOOKAHEAD_CHUNKS);
        }
        if !is_sequential_or_strided(&history.entries) {
            history.lookahead_chunks = INITIAL_LOOKAHEAD_CHUNKS;
            return (false, INITIAL_LOOKAHEAD_CHUNKS);
        }
        let next =
            (history.lookahead_chunks * 2).clamp(INITIAL_LOOKAHEAD_CHUNKS, MAX_LOOKAHEAD_CHUNKS);
        history.lookahead_chunks = next;
        (true, next)
    }

    /// Resets the tracker for one file (pattern shifted / file closed).
    pub fn reset(&self, file_key: &str) {
        if file_key.is_empty() {
            return;
        }
        self.histories.lock().remove(file_key);
    }

    /// Resets all trackers (shutdown).
    pub fn reset_all(&self) {
        self.histories.lock().clear();
    }

    /// Current lookahead window for a file, or 1 when untracked.
    pub fn get_lookahead(&self, file_key: &str) -> usize {
        if file_key.is_empty() {
            return INITIAL_LOOKAHEAD_CHUNKS;
        }
        self.histories
            .lock()
            .get(file_key)
            .map(|h| h.lookahead_chunks)
            .unwrap_or(INITIAL_LOOKAHEAD_CHUNKS)
    }
}

fn is_sequential_or_strided(entries: &[(i64, i64)]) -> bool {
    if entries.len() < 2 {
        return false;
    }
    // Only the most recent transitions matter: after a random jump, older
    // non-sequential deltas should not prevent re-establishing a pattern.
    let start = entries.len().saturating_sub(3);
    let mut contiguous = true;
    let mut strided = true;
    let mut stride: Option<i64> = None;
    let mut delta_count = 0usize;
    for i in (start + 1)..entries.len() {
        let delta = entries[i].0 - entries[i - 1].0;
        let prev_length = entries[i - 1].1;
        if delta != prev_length {
            contiguous = false;
        }
        match stride {
            None => stride = Some(delta),
            Some(s) if delta != s => strided = false,
            _ => {}
        }
        delta_count += 1;
    }
    // A stride pattern needs at least two equal deltas to be established.
    let strided = strided && delta_count > 1;
    contiguous || strided
}

/// Priority of a prefetch request (C# `PrefetchPriority`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum PrefetchPriority {
    /// Direct user hydration: bypasses the background channel.
    Foreground,
    /// Opportunistic read-ahead: drained from the background channel.
    Background,
}

/// Cancellation flag shared between the scheduler and one in-flight fetch.
#[derive(Debug, Clone)]
pub struct PrefetchCancellation {
    flag: Arc<AtomicBool>,
}

impl PrefetchCancellation {
    pub fn new() -> Self {
        PrefetchCancellation {
            flag: Arc::new(AtomicBool::new(false)),
        }
    }

    pub fn cancel(&self) {
        self.flag.store(true, Ordering::Relaxed);
    }

    pub fn is_cancelled(&self) -> bool {
        self.flag.load(Ordering::Relaxed)
    }
}

impl Default for PrefetchCancellation {
    fn default() -> Self {
        PrefetchCancellation::new()
    }
}

/// One prefetch work item.
#[derive(Debug, Clone)]
pub struct PrefetchRequest {
    pub file_key: String,
    pub offset: i64,
    pub length: i64,
    pub priority: PrefetchPriority,
    pub cancellation: PrefetchCancellation,
}

impl PrefetchRequest {
    pub fn new(
        file_key: impl Into<String>,
        offset: i64,
        length: i64,
        priority: PrefetchPriority,
    ) -> Self {
        PrefetchRequest {
            file_key: file_key.into(),
            offset,
            length,
            priority,
            cancellation: PrefetchCancellation::new(),
        }
    }

    pub fn is_cancelled(&self) -> bool {
        self.cancellation.is_cancelled()
    }
}

/// Fetcher executed for every (non-cancelled) prefetch: given the request it
/// must produce the bytes into cache (real engines) or observe/inspect them
/// (tests). It should poll [`PrefetchRequest::is_cancelled`] while blocked.
pub type PrefetchFetcher =
    Arc<dyn Fn(PrefetchRequest) -> Pin<Box<dyn Future<Output = Result<()>> + Send>> + Send + Sync>;

/// Prioritized prefetch scheduler with bounded concurrency and per-file
/// cancellation (C# `PrefetchScheduler`).
///
/// Background requests are drained sequentially from a channel by one loop
/// task; foreground requests spawn immediately, bypassing that channel.
/// Both lanes acquire the same bounded semaphore before fetching, and every
/// processed request first records its access with the shared
/// [`SequentialAccessDetector`].
pub struct PrefetchScheduler {
    detector: Arc<SequentialAccessDetector>,
    fetcher: PrefetchFetcher,
    concurrency: Arc<Semaphore>,
    max_concurrency: usize,
    background_tx: mpsc::UnboundedSender<PrefetchRequest>,
    shutdown_tx: Option<mpsc::UnboundedSender<()>>,
    in_flight: Arc<Mutex<HashMap<String, Vec<PrefetchCancellation>>>>,
    active: Arc<std::sync::atomic::AtomicUsize>,
}

impl std::fmt::Debug for PrefetchScheduler {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("PrefetchScheduler")
            .field("max_concurrency", &self.max_concurrency)
            .field("detector", &self.detector)
            .finish_non_exhaustive()
    }
}

impl PrefetchScheduler {
    /// Creates a scheduler whose fetcher is a no-op (still performs detector
    /// bookkeeping). Must be called from within a Tokio runtime, because the
    /// background drain loop is spawned on the current handle.
    pub fn new(max_concurrency: usize) -> Self {
        PrefetchScheduler::with_fetcher(
            max_concurrency,
            Arc::new(|_req| Box::pin(async { Ok(()) })),
        )
    }

    pub fn with_fetcher(max_concurrency: usize, fetcher: PrefetchFetcher) -> Self {
        let max_concurrency = max_concurrency.clamp(1, 8);
        let concurrency = Arc::new(Semaphore::new(max_concurrency));
        let detector = Arc::new(SequentialAccessDetector::new());
        let in_flight: Arc<Mutex<HashMap<String, Vec<PrefetchCancellation>>>> =
            Arc::new(Mutex::new(HashMap::new()));
        let active = Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let (background_tx, mut background_rx) = mpsc::unbounded_channel::<PrefetchRequest>();
        let (shutdown_tx, mut shutdown_rx) = mpsc::unbounded_channel::<()>();

        let loop_concurrency = concurrency.clone();
        let loop_detector = detector.clone();
        let loop_fetcher = fetcher.clone();
        let loop_in_flight = in_flight.clone();
        let loop_active = active.clone();
        tokio::spawn(async move {
            loop {
                tokio::select! {
                    biased;
                    _ = shutdown_rx.recv() => break,
                    maybe_req = background_rx.recv() => {
                        let Some(req) = maybe_req else { break };
                        if req.is_cancelled() {
                            untrack(&loop_in_flight, &req);
                            continue;
                        }
                        process(
                            req,
                            loop_concurrency.clone(),
                            loop_detector.clone(),
                            loop_fetcher.clone(),
                            loop_in_flight.clone(),
                            loop_active.clone(),
                        )
                        .await;
                    }
                }
            }
        });

        PrefetchScheduler {
            detector,
            fetcher,
            concurrency,
            max_concurrency,
            background_tx,
            shutdown_tx: Some(shutdown_tx),
            in_flight,
            active,
        }
    }

    pub fn detector(&self) -> &Arc<SequentialAccessDetector> {
        &self.detector
    }

    pub fn max_concurrency(&self) -> usize {
        self.max_concurrency
    }

    /// Number of fetches currently executing (holding a semaphore permit).
    pub fn active_count(&self) -> usize {
        self.active.load(Ordering::Relaxed)
    }

    /// Schedules a prefetch. Foreground requests bypass the background
    /// channel; background requests are queued. Invalid requests are dropped.
    /// Returns `false` when the request was rejected.
    pub fn schedule(&self, request: PrefetchRequest) -> bool {
        if request.file_key.is_empty() || request.offset < 0 || request.length <= 0 {
            return false;
        }
        track(&self.in_flight, &request);
        match request.priority {
            PrefetchPriority::Foreground => {
                let concurrency = self.concurrency.clone();
                let detector = self.detector.clone();
                let fetcher = self.fetcher.clone();
                let in_flight = self.in_flight.clone();
                let active = self.active.clone();
                tokio::spawn(async move {
                    process(request, concurrency, detector, fetcher, in_flight, active).await;
                });
                true
            }
            PrefetchPriority::Background => self.background_tx.send(request).is_ok(),
        }
    }

    /// Cancels all in-flight/queued prefetches for a file and resets its
    /// sequential detector (parity with C# `CancelFilePrefetches`).
    pub fn cancel_file_prefetches(&self, file_key: &str) {
        if file_key.is_empty() {
            return;
        }
        let cancellations: Vec<PrefetchCancellation> = {
            let mut in_flight = self.in_flight.lock();
            in_flight.remove(file_key).unwrap_or_default()
        };
        for cancellation in &cancellations {
            cancellation.cancel();
        }
        self.detector.reset(file_key);
    }

    /// Cancels every in-flight prefetch and resets all detectors.
    pub fn cancel_all_prefetches(&self) {
        let mut in_flight = self.in_flight.lock();
        for cancellations in in_flight.values() {
            for cancellation in cancellations {
                cancellation.cancel();
            }
        }
        in_flight.clear();
        drop(in_flight);
        self.detector.reset_all();
    }

    /// Stops the background drain loop. In-flight foreground fetches are not
    /// awaited; callers should `cancel_all_prefetches` first when needed.
    pub fn shutdown(&self) {
        if let Some(tx) = &self.shutdown_tx {
            let _ = tx.send(());
        }
        self.cancel_all_prefetches();
    }
}

fn track(in_flight: &Mutex<HashMap<String, Vec<PrefetchCancellation>>>, request: &PrefetchRequest) {
    in_flight
        .lock()
        .entry(request.file_key.clone())
        .or_default()
        .push(request.cancellation.clone());
}

fn untrack(
    in_flight: &Mutex<HashMap<String, Vec<PrefetchCancellation>>>,
    request: &PrefetchRequest,
) {
    let mut map = in_flight.lock();
    if let Some(list) = map.get_mut(&request.file_key) {
        list.retain(|c| !Arc::ptr_eq(&c.flag, &request.cancellation.flag));
        if list.is_empty() {
            map.remove(&request.file_key);
        }
    }
}

async fn process(
    request: PrefetchRequest,
    concurrency: Arc<Semaphore>,
    detector: Arc<SequentialAccessDetector>,
    fetcher: PrefetchFetcher,
    in_flight: Arc<Mutex<HashMap<String, Vec<PrefetchCancellation>>>>,
    active: Arc<std::sync::atomic::AtomicUsize>,
) {
    let permit = match acquire(&concurrency, &request).await {
        Some(permit) => permit,
        None => {
            untrack(&in_flight, &request);
            return;
        }
    };
    active.fetch_add(1, Ordering::Relaxed);
    // Record the access so the lookahead window scales on repeated reads.
    detector.record_access(&request.file_key, request.offset, request.length);
    if !request.is_cancelled() {
        // Best-effort prefetch: failures (including cancellation observed by
        // the fetcher) never propagate to the scheduler.
        let _ = fetcher(request.clone()).await;
    }
    active.fetch_sub(1, Ordering::Relaxed);
    drop(permit);
    untrack(&in_flight, &request);
}

async fn acquire(
    concurrency: &Arc<Semaphore>,
    request: &PrefetchRequest,
) -> Option<tokio::sync::OwnedSemaphorePermit> {
    // Poll in short slices so cancellation is observed while queued on the
    // semaphore instead of waiting for a permit that may never free up.
    loop {
        if request.is_cancelled() {
            return None;
        }
        match tokio::time::timeout(
            std::time::Duration::from_millis(5),
            concurrency.clone().acquire_owned(),
        )
        .await
        {
            Ok(Ok(permit)) => return Some(permit),
            Ok(Err(_)) => return None,
            Err(_) => continue,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::Duration;

    #[test]
    fn sequential_scaling_one_two_four_eight() {
        let detector = SequentialAccessDetector::new();
        // Three contiguous 100-byte reads.
        detector.record_access("f", 0, 100);
        detector.record_access("f", 100, 100);
        assert_eq!(detector.try_get_lookahead("f", 100, 100), (true, 2));
        detector.record_access("f", 200, 100);
        assert_eq!(detector.try_get_lookahead("f", 200, 100), (true, 4));
        detector.record_access("f", 300, 100);
        assert_eq!(detector.try_get_lookahead("f", 300, 100), (true, 8));
        // Capped at 8.
        detector.record_access("f", 400, 100);
        assert_eq!(detector.try_get_lookahead("f", 400, 100), (true, 8));
        assert_eq!(detector.get_lookahead("f"), 8);
    }

    #[test]
    fn strided_access_also_scales() {
        let detector = SequentialAccessDetector::new();
        // Fixed 500-byte stride with 100-byte reads (not contiguous).
        detector.record_access("f", 0, 100);
        detector.record_access("f", 500, 100);
        detector.record_access("f", 1000, 100);
        assert_eq!(detector.try_get_lookahead("f", 1000, 100), (true, 2));
        detector.record_access("f", 1500, 100);
        assert_eq!(detector.try_get_lookahead("f", 1500, 100), (true, 4));
    }

    #[test]
    fn random_jump_resets_lookahead() {
        let detector = SequentialAccessDetector::new();
        detector.record_access("f", 0, 100);
        detector.record_access("f", 100, 100);
        detector.record_access("f", 200, 100);
        assert_eq!(detector.try_get_lookahead("f", 200, 100), (true, 2));
        // Random jump: neither contiguous nor a repeated stride.
        detector.record_access("f", 90_000, 100);
        detector.record_access("f", 12_345, 100);
        assert_eq!(detector.try_get_lookahead("f", 12_345, 100), (false, 1));
        assert_eq!(detector.get_lookahead("f"), 1);
        // And a fresh sequential run re-establishes scaling from 1.
        detector.record_access("f", 12_445, 100);
        detector.record_access("f", 12_545, 100);
        assert_eq!(detector.try_get_lookahead("f", 12_545, 100), (true, 2));
    }

    #[test]
    fn single_access_is_not_sequential_yet() {
        let detector = SequentialAccessDetector::new();
        detector.record_access("f", 0, 100);
        assert_eq!(detector.try_get_lookahead("f", 0, 100), (false, 1));
        assert_eq!(detector.try_get_lookahead("untracked", 0, 100), (false, 1));
    }

    #[tokio::test]
    async fn foreground_bypasses_background_channel() {
        let executed: Arc<Mutex<Vec<String>>> = Arc::new(Mutex::new(Vec::new()));
        let started_blocker = Arc::new(tokio::sync::Notify::new());
        let fetcher: PrefetchFetcher = {
            let executed = executed.clone();
            let started_blocker = started_blocker.clone();
            Arc::new(move |req: PrefetchRequest| {
                let executed = executed.clone();
                let started_blocker = started_blocker.clone();
                Box::pin(async move {
                    executed.lock().push(req.file_key.clone());
                    if req.file_key == "blocker" {
                        started_blocker.notify_one();
                        // Block until cancelled.
                        while !req.is_cancelled() {
                            tokio::time::sleep(Duration::from_millis(2)).await;
                        }
                        return Err(crate::SoraError::Cancelled);
                    }
                    Ok(())
                })
            })
        };
        let scheduler = PrefetchScheduler::with_fetcher(2, fetcher);
        // Background blocker occupies the sequential drain loop.
        assert!(scheduler.schedule(PrefetchRequest::new(
            "blocker",
            0,
            100,
            PrefetchPriority::Background
        )));
        tokio::time::timeout(Duration::from_secs(2), started_blocker.notified())
            .await
            .expect("blocker started");
        // A queued background item sits behind the blocker in the channel...
        assert!(scheduler.schedule(PrefetchRequest::new(
            "queued-bg",
            0,
            100,
            PrefetchPriority::Background
        )));
        // ...but a foreground request bypasses the channel and runs now.
        assert!(scheduler.schedule(PrefetchRequest::new(
            "urgent",
            0,
            100,
            PrefetchPriority::Foreground
        )));
        for _ in 0..100 {
            if executed.lock().contains(&"urgent".to_string()) {
                break;
            }
            tokio::time::sleep(Duration::from_millis(5)).await;
        }
        let seen = executed.lock().clone();
        assert!(
            seen.contains(&"urgent".to_string()),
            "foreground executed: {seen:?}"
        );
        assert!(
            !seen.contains(&"queued-bg".to_string()),
            "queued background must still be behind the blocker: {seen:?}"
        );
        scheduler.shutdown();
    }

    #[tokio::test]
    async fn bounded_concurrency_is_respected() {
        let current = Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let peak = Arc::new(std::sync::atomic::AtomicUsize::new(0));
        let release = Arc::new(tokio::sync::Notify::new());
        let fetcher: PrefetchFetcher = {
            let current = current.clone();
            let peak = peak.clone();
            let release = release.clone();
            Arc::new(move |req: PrefetchRequest| {
                let current = current.clone();
                let peak = peak.clone();
                let release = release.clone();
                Box::pin(async move {
                    let now = current.fetch_add(1, Ordering::Relaxed) + 1;
                    peak.fetch_max(now, Ordering::Relaxed);
                    while !req.is_cancelled() {
                        tokio::select! {
                            _ = release.notified() => break,
                            _ = tokio::time::sleep(Duration::from_millis(2)) => {}
                        }
                    }
                    current.fetch_sub(1, Ordering::Relaxed);
                    Ok(())
                })
            })
        };
        let scheduler = PrefetchScheduler::with_fetcher(2, fetcher);
        for i in 0..5 {
            assert!(scheduler.schedule(PrefetchRequest::new(
                format!("fg-{i}"),
                0,
                100,
                PrefetchPriority::Foreground
            )));
        }
        // Let the first two acquire permits and park inside the fetcher.
        for _ in 0..100 {
            if current.load(Ordering::Relaxed) >= 2 {
                break;
            }
            tokio::time::sleep(Duration::from_millis(5)).await;
        }
        tokio::time::sleep(Duration::from_millis(50)).await;
        assert_eq!(
            peak.load(Ordering::Relaxed),
            2,
            "semaphore must cap concurrent fetches at 2"
        );
        release.notify_waiters();
        scheduler.shutdown();
    }

    #[tokio::test]
    async fn cancel_file_prefetches_cancels_fetch_and_resets_detector() {
        let cancelled_seen = Arc::new(AtomicBool::new(false));
        let started = Arc::new(tokio::sync::Notify::new());
        let fetcher: PrefetchFetcher = {
            let cancelled_seen = cancelled_seen.clone();
            let started = started.clone();
            Arc::new(move |req: PrefetchRequest| {
                let cancelled_seen = cancelled_seen.clone();
                let started = started.clone();
                Box::pin(async move {
                    started.notify_one();
                    while !req.is_cancelled() {
                        tokio::time::sleep(Duration::from_millis(2)).await;
                    }
                    cancelled_seen.store(true, Ordering::Relaxed);
                    Err(crate::SoraError::Cancelled)
                })
            })
        };
        let scheduler = PrefetchScheduler::with_fetcher(1, fetcher);
        scheduler.detector().record_access("victim", 0, 100);
        scheduler.detector().record_access("victim", 100, 100);
        assert!(scheduler.schedule(PrefetchRequest::new(
            "victim",
            0,
            100,
            PrefetchPriority::Foreground
        )));
        tokio::time::timeout(Duration::from_secs(2), started.notified())
            .await
            .expect("fetch started");

        scheduler.cancel_file_prefetches("victim");
        // Detector history cleared by cancellation.
        assert_eq!(scheduler.detector().get_lookahead("victim"), 1);
        assert_eq!(
            scheduler.detector().try_get_lookahead("victim", 100, 100),
            (false, 1)
        );

        for _ in 0..100 {
            if cancelled_seen.load(Ordering::Relaxed) {
                break;
            }
            tokio::time::sleep(Duration::from_millis(5)).await;
        }
        assert!(
            cancelled_seen.load(Ordering::Relaxed),
            "fetcher observed cancellation"
        );
        scheduler.shutdown();
    }

    #[tokio::test]
    async fn invalid_requests_are_rejected() {
        let scheduler = PrefetchScheduler::new(2);
        assert!(!scheduler.schedule(PrefetchRequest::new(
            "",
            0,
            100,
            PrefetchPriority::Background
        )));
        assert!(!scheduler.schedule(PrefetchRequest::new(
            "f",
            -1,
            100,
            PrefetchPriority::Background
        )));
        assert!(!scheduler.schedule(PrefetchRequest::new(
            "f",
            0,
            0,
            PrefetchPriority::Foreground
        )));
        scheduler.shutdown();
    }
}
