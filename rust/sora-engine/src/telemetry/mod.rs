//! Thread-safe metrics collection (port of `StorageMetricsCollector`).
//!
//! Latency is kept in bounded ring buffers (4,096 samples per direction,
//! as in .NET); P50/P95/P99 use the nearest-rank method, identical to the
//! C# `Percentile`. Byte counters are cumulative atomics; throughput is
//! computed over the window since the previous [`MetricsCollector::snapshot`]
//! call (rolling counters). Every value starts at zero and only reflects
//! observed activity — nothing is fabricated.

use std::sync::atomic::{AtomicI64, AtomicU64, Ordering};
use std::time::Instant;

use parking_lot::Mutex;

use crate::config::{now_rfc3339_utc, PerformanceSnapshot, WorkloadProfile, WorkloadType};

/// Maximum retained latency samples per direction (C# `MaxLatencySamples`).
pub const MAX_LATENCY_SAMPLES: usize = 4096;

/// Computes the p-th percentile (0.0..=1.0) with the nearest-rank method,
/// exactly as the C# collector does: sort a copy, `rank = ceil(p * n)`,
/// take the element at `rank - 1` clamped into range. Empty input is 0.
pub fn percentile(samples: &[f64], p: f64) -> f64 {
    if samples.is_empty() {
        return 0.0;
    }
    let p = if p.is_finite() {
        p.clamp(0.0, 1.0)
    } else {
        0.0
    };
    let mut sorted = samples.to_vec();
    sorted.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
    let n = sorted.len() as f64;
    let rank = (p * n).ceil();
    let idx = (rank as i64 - 1).clamp(0, sorted.len() as i64 - 1) as usize;
    sorted[idx]
}

/// Bounded ring buffer of latency samples (milliseconds).
#[derive(Debug)]
struct LatencyRing {
    buffer: Vec<f64>,
    write_index: usize,
    count: usize,
}

impl LatencyRing {
    fn new() -> Self {
        LatencyRing {
            buffer: vec![0.0; MAX_LATENCY_SAMPLES],
            write_index: 0,
            count: 0,
        }
    }

    fn push(&mut self, ms: f64) {
        if !ms.is_finite() || ms < 0.0 {
            return;
        }
        self.buffer[self.write_index] = ms;
        self.write_index = (self.write_index + 1) % self.buffer.len();
        if self.count < self.buffer.len() {
            self.count += 1;
        }
    }

    /// Copies the live samples (oldest-first is irrelevant: percentiles
    /// sort, and a snapshot must not race concurrent pushes).
    fn samples(&self) -> Vec<f64> {
        self.buffer[..self.count].to_vec()
    }
}

/// Context values supplied by the orchestrator/scheduler/gaming manager
/// rather than measured here. Setters mirror the .NET collector's fields.
#[derive(Debug, Clone)]
struct TelemetryContext {
    cache_used_bytes: u64,
    cache_capacity_bytes: u64,
    available_local_disk_bytes: u64,
    cached_file_count: usize,
    pinned_folder_count: usize,
    background_sync_status: String,
    active_profile: WorkloadProfile,
    detected_workload: WorkloadType,
    gaming_mode_active: bool,
    active_game_process: Option<String>,
    network_latency_ms: f64,
}

impl Default for TelemetryContext {
    fn default() -> Self {
        TelemetryContext {
            cache_used_bytes: 0,
            cache_capacity_bytes: 0,
            available_local_disk_bytes: 0,
            cached_file_count: 0,
            pinned_folder_count: 0,
            background_sync_status: "Idle".to_string(),
            active_profile: WorkloadProfile::Balanced,
            detected_workload: WorkloadType::General,
            gaming_mode_active: false,
            active_game_process: None,
            network_latency_ms: 0.0,
        }
    }
}

/// Previous-snapshot counter readings for rolling throughput computation.
#[derive(Debug, Clone, Copy)]
struct ThroughputWindow {
    last_read_bytes: u64,
    last_write_bytes: u64,
    last_download_bytes: u64,
    last_upload_bytes: u64,
    last_at: Instant,
}

/// Thread-safe metrics collector. All recording methods are lock-free
/// (atomics) except latency pushes, which take a short-lived mutex.
#[derive(Debug)]
pub struct MetricsCollector {
    cache_read_bytes: AtomicU64,
    cache_write_bytes: AtomicU64,
    cloud_download_bytes: AtomicU64,
    cloud_upload_bytes: AtomicU64,

    cache_hits: AtomicU64,
    cache_misses: AtomicU64,
    l1_hits: AtomicU64,
    l1_misses: AtomicU64,
    l2_hits: AtomicU64,
    l2_misses: AtomicU64,

    active_transfers: AtomicI64,
    pending_sync_ops: AtomicI64,
    pending_write_back_bytes: AtomicU64,

    read_latency: Mutex<LatencyRing>,
    write_latency: Mutex<LatencyRing>,
    context: Mutex<TelemetryContext>,
    throughput: Mutex<ThroughputWindow>,
}

impl Default for MetricsCollector {
    fn default() -> Self {
        MetricsCollector::new()
    }
}

impl MetricsCollector {
    pub fn new() -> Self {
        MetricsCollector {
            cache_read_bytes: AtomicU64::new(0),
            cache_write_bytes: AtomicU64::new(0),
            cloud_download_bytes: AtomicU64::new(0),
            cloud_upload_bytes: AtomicU64::new(0),
            cache_hits: AtomicU64::new(0),
            cache_misses: AtomicU64::new(0),
            l1_hits: AtomicU64::new(0),
            l1_misses: AtomicU64::new(0),
            l2_hits: AtomicU64::new(0),
            l2_misses: AtomicU64::new(0),
            active_transfers: AtomicI64::new(0),
            pending_sync_ops: AtomicI64::new(0),
            pending_write_back_bytes: AtomicU64::new(0),
            read_latency: Mutex::new(LatencyRing::new()),
            write_latency: Mutex::new(LatencyRing::new()),
            context: Mutex::new(TelemetryContext::default()),
            throughput: Mutex::new(ThroughputWindow {
                last_read_bytes: 0,
                last_write_bytes: 0,
                last_download_bytes: 0,
                last_upload_bytes: 0,
                last_at: Instant::now(),
            }),
        }
    }

    // -- setters (scheduler / gaming / orchestrator-supplied state) --

    pub fn set_active_profile(&self, profile: WorkloadProfile) {
        self.context.lock().active_profile = profile;
    }

    pub fn set_detected_workload(&self, workload: WorkloadType) {
        self.context.lock().detected_workload = workload;
    }

    /// Records gaming mode activation; the process name is cleared on
    /// deactivation (mirrors `SetGamingMode` in .NET).
    pub fn set_gaming_mode(&self, active: bool, process_name: Option<String>) {
        let mut ctx = self.context.lock();
        ctx.gaming_mode_active = active;
        ctx.active_game_process = if active { process_name } else { None };
    }

    pub fn set_network_latency_ms(&self, ms: f64) {
        self.context.lock().network_latency_ms = if ms.is_finite() && ms >= 0.0 { ms } else { 0.0 };
    }

    pub fn set_background_sync_status(&self, status: impl Into<String>) {
        self.context.lock().background_sync_status = status.into();
    }

    /// Supplies the cache/disk context a snapshot cannot measure itself.
    #[allow(clippy::too_many_arguments)]
    pub fn set_cache_context(
        &self,
        cache_used_bytes: u64,
        cache_capacity_bytes: u64,
        available_local_disk_bytes: u64,
        cached_file_count: usize,
        pinned_folder_count: usize,
    ) {
        let mut ctx = self.context.lock();
        ctx.cache_used_bytes = cache_used_bytes;
        ctx.cache_capacity_bytes = cache_capacity_bytes;
        ctx.available_local_disk_bytes = available_local_disk_bytes;
        ctx.cached_file_count = cached_file_count;
        ctx.pinned_folder_count = pinned_folder_count;
    }

    // -- recording --

    /// Cache read hit: adds read bytes, one hit, and a read-latency sample.
    pub fn record_cache_read(&self, bytes: u64, latency_ms: f64) {
        self.cache_read_bytes.fetch_add(bytes, Ordering::Relaxed);
        self.cache_hits.fetch_add(1, Ordering::Relaxed);
        self.push_read_latency(latency_ms);
    }

    /// Cache miss: parity with .NET `RecordCacheMiss`, which also adds the
    /// requested bytes to the read counter while counting one miss.
    pub fn record_cache_miss(&self, bytes: u64) {
        self.cache_read_bytes.fetch_add(bytes, Ordering::Relaxed);
        self.cache_misses.fetch_add(1, Ordering::Relaxed);
    }

    /// Cache write: adds write bytes and a write-latency sample.
    pub fn record_cache_write(&self, bytes: u64, latency_ms: f64) {
        self.cache_write_bytes.fetch_add(bytes, Ordering::Relaxed);
        self.push_write_latency(latency_ms);
    }

    pub fn record_cloud_download(&self, bytes: u64) {
        self.cloud_download_bytes
            .fetch_add(bytes, Ordering::Relaxed);
    }

    pub fn record_cloud_upload(&self, bytes: u64) {
        self.cloud_upload_bytes.fetch_add(bytes, Ordering::Relaxed);
    }

    /// Raw read-latency sample (for example CFAPI hydration) without
    /// distorting the cache hit/miss ratio.
    pub fn record_read_latency(&self, latency_ms: f64) {
        self.push_read_latency(latency_ms);
    }

    /// Raw write-latency sample without affecting byte counters.
    pub fn record_write_latency(&self, latency_ms: f64) {
        self.push_write_latency(latency_ms);
    }

    /// L1 hit (also counted in the aggregate hit counter).
    pub fn record_l1_hit(&self) {
        self.l1_hits.fetch_add(1, Ordering::Relaxed);
        self.cache_hits.fetch_add(1, Ordering::Relaxed);
    }

    /// L1 miss (also counted in the aggregate miss counter).
    pub fn record_l1_miss(&self) {
        self.l1_misses.fetch_add(1, Ordering::Relaxed);
        self.cache_misses.fetch_add(1, Ordering::Relaxed);
    }

    /// L2 hit (also counted in the aggregate hit counter).
    pub fn record_l2_hit(&self) {
        self.l2_hits.fetch_add(1, Ordering::Relaxed);
        self.cache_hits.fetch_add(1, Ordering::Relaxed);
    }

    /// L2 miss (also counted in the aggregate miss counter).
    pub fn record_l2_miss(&self) {
        self.l2_misses.fetch_add(1, Ordering::Relaxed);
        self.cache_misses.fetch_add(1, Ordering::Relaxed);
    }

    pub fn increment_active_transfers(&self) {
        self.active_transfers.fetch_add(1, Ordering::Relaxed);
    }

    pub fn decrement_active_transfers(&self) {
        // Saturate at zero: an unbalanced decrement must never wrap or go
        // negative in a snapshot.
        self.active_transfers
            .try_update(Ordering::Relaxed, Ordering::Relaxed, |v| {
                Some((v - 1).max(0))
            })
            .ok();
    }

    pub fn increment_pending_sync_ops(&self) {
        self.pending_sync_ops.fetch_add(1, Ordering::Relaxed);
    }

    pub fn decrement_pending_sync_ops(&self) {
        self.pending_sync_ops
            .try_update(Ordering::Relaxed, Ordering::Relaxed, |v| {
                Some((v - 1).max(0))
            })
            .ok();
    }

    pub fn add_pending_write_back_bytes(&self, bytes: u64) {
        self.pending_write_back_bytes
            .fetch_add(bytes, Ordering::Relaxed);
    }

    pub fn sub_pending_write_back_bytes(&self, bytes: u64) {
        self.pending_write_back_bytes
            .try_update(Ordering::Relaxed, Ordering::Relaxed, |v| {
                Some(v.saturating_sub(bytes))
            })
            .ok();
    }

    fn push_read_latency(&self, latency_ms: f64) {
        self.read_latency.lock().push(latency_ms);
    }

    fn push_write_latency(&self, latency_ms: f64) {
        self.write_latency.lock().push(latency_ms);
    }

    // -- counter accessors --

    pub fn cache_hits(&self) -> u64 {
        self.cache_hits.load(Ordering::Relaxed)
    }

    pub fn cache_misses(&self) -> u64 {
        self.cache_misses.load(Ordering::Relaxed)
    }

    pub fn l1_hits(&self) -> u64 {
        self.l1_hits.load(Ordering::Relaxed)
    }

    pub fn l1_misses(&self) -> u64 {
        self.l1_misses.load(Ordering::Relaxed)
    }

    pub fn l2_hits(&self) -> u64 {
        self.l2_hits.load(Ordering::Relaxed)
    }

    pub fn l2_misses(&self) -> u64 {
        self.l2_misses.load(Ordering::Relaxed)
    }

    /// hits / (hits + misses) over both tiers; 0 when nothing was recorded.
    pub fn cache_hit_ratio(&self) -> f64 {
        let hits = self.cache_hits();
        let misses = self.cache_misses();
        match hits.checked_add(misses) {
            Some(total) if total > 0 => hits as f64 / total as f64,
            _ => 0.0,
        }
    }

    // -- snapshot --

    /// Assembles a [`PerformanceSnapshot`] from the current counters,
    /// rolling throughput since the previous snapshot, and percentile
    /// latencies from the ring buffers. Consumes the throughput window:
    /// calling twice in a row reports the second interval's rates.
    pub fn snapshot(&self) -> PerformanceSnapshot {
        let read_samples = self.read_latency.lock().samples();
        let write_samples = self.write_latency.lock().samples();

        let read_bytes = self.cache_read_bytes.load(Ordering::Relaxed);
        let write_bytes = self.cache_write_bytes.load(Ordering::Relaxed);
        let download_bytes = self.cloud_download_bytes.load(Ordering::Relaxed);
        let upload_bytes = self.cloud_upload_bytes.load(Ordering::Relaxed);

        let now = Instant::now();
        let (read_bps, write_bps, download_bps, upload_bps) = {
            let mut window = self.throughput.lock();
            let elapsed = now.duration_since(window.last_at).as_secs_f64();
            let rate = |current: u64, previous: u64| -> f64 {
                if elapsed > 0.0 {
                    current.saturating_sub(previous) as f64 / elapsed
                } else {
                    0.0
                }
            };
            let rates = (
                rate(read_bytes, window.last_read_bytes),
                rate(write_bytes, window.last_write_bytes),
                rate(download_bytes, window.last_download_bytes),
                rate(upload_bytes, window.last_upload_bytes),
            );
            window.last_read_bytes = read_bytes;
            window.last_write_bytes = write_bytes;
            window.last_download_bytes = download_bytes;
            window.last_upload_bytes = upload_bytes;
            window.last_at = now;
            rates
        };

        let ctx = self.context.lock();
        PerformanceSnapshot {
            cache_read_bytes_per_sec: read_bps,
            cache_write_bytes_per_sec: write_bps,
            cloud_download_bytes_per_sec: download_bps,
            cloud_upload_bytes_per_sec: upload_bps,
            cache_hit_ratio: self.cache_hit_ratio(),
            cache_used_bytes: ctx.cache_used_bytes,
            cache_capacity_bytes: ctx.cache_capacity_bytes,
            available_local_disk_bytes: ctx.available_local_disk_bytes,
            cached_file_count: ctx.cached_file_count,
            pinned_folder_count: ctx.pinned_folder_count,
            active_transfers: self.active_transfers.load(Ordering::Relaxed).max(0) as usize,
            pending_sync_ops: self.pending_sync_ops.load(Ordering::Relaxed).max(0) as usize,
            pending_write_back_bytes: self.pending_write_back_bytes.load(Ordering::Relaxed),
            network_latency_ms: ctx.network_latency_ms,
            read_latency_p50_ms: percentile(&read_samples, 0.50),
            read_latency_p95_ms: percentile(&read_samples, 0.95),
            read_latency_p99_ms: percentile(&read_samples, 0.99),
            write_latency_p50_ms: percentile(&write_samples, 0.50),
            write_latency_p95_ms: percentile(&write_samples, 0.95),
            write_latency_p99_ms: percentile(&write_samples, 0.99),
            active_profile: ctx.active_profile,
            detected_workload: ctx.detected_workload,
            background_sync_status: ctx.background_sync_status.clone(),
            gaming_mode_active: ctx.gaming_mode_active,
            active_game_process: ctx.active_game_process.clone(),
            timestamp_utc: now_rfc3339_utc(),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn zero_default_snapshot_is_all_zero() {
        let collector = MetricsCollector::new();
        let snapshot = collector.snapshot();
        assert_eq!(snapshot.cache_read_bytes_per_sec, 0.0);
        assert_eq!(snapshot.cache_write_bytes_per_sec, 0.0);
        assert_eq!(snapshot.cloud_download_bytes_per_sec, 0.0);
        assert_eq!(snapshot.cloud_upload_bytes_per_sec, 0.0);
        assert_eq!(snapshot.cache_hit_ratio, 0.0);
        assert_eq!(snapshot.cache_used_bytes, 0);
        assert_eq!(snapshot.cache_capacity_bytes, 0);
        assert_eq!(snapshot.available_local_disk_bytes, 0);
        assert_eq!(snapshot.cached_file_count, 0);
        assert_eq!(snapshot.pinned_folder_count, 0);
        assert_eq!(snapshot.active_transfers, 0);
        assert_eq!(snapshot.pending_sync_ops, 0);
        assert_eq!(snapshot.pending_write_back_bytes, 0);
        assert_eq!(snapshot.network_latency_ms, 0.0);
        assert_eq!(snapshot.read_latency_p50_ms, 0.0);
        assert_eq!(snapshot.read_latency_p95_ms, 0.0);
        assert_eq!(snapshot.read_latency_p99_ms, 0.0);
        assert_eq!(snapshot.write_latency_p50_ms, 0.0);
        assert_eq!(snapshot.write_latency_p95_ms, 0.0);
        assert_eq!(snapshot.write_latency_p99_ms, 0.0);
        assert_eq!(snapshot.active_profile, WorkloadProfile::Balanced);
        assert_eq!(snapshot.detected_workload, WorkloadType::General);
        assert_eq!(snapshot.background_sync_status, "Idle");
        assert!(!snapshot.gaming_mode_active);
        assert!(snapshot.active_game_process.is_none());
    }

    #[test]
    fn percentile_nearest_rank_exact() {
        // Small hand-checked cases (nearest-rank: ceil(p*n)-th smallest).
        assert_eq!(percentile(&[], 0.50), 0.0);
        assert_eq!(percentile(&[7.5], 0.99), 7.5);
        let samples = [10.0, 20.0, 30.0, 40.0];
        assert_eq!(percentile(&samples, 0.50), 20.0); // ceil(2.0) -> 2nd
        assert_eq!(percentile(&samples, 0.95), 40.0); // ceil(3.8) -> 4th
        assert_eq!(percentile(&samples, 0.25), 10.0); // ceil(1.0) -> 1st
        assert_eq!(percentile(&samples, 0.26), 20.0); // ceil(1.04) -> 2nd

        // 1.0..=100.0: P50/P95/P99 must be exactly 50/95/99.
        let hundred: Vec<f64> = (1..=100).map(f64::from).collect();
        assert_eq!(percentile(&hundred, 0.50), 50.0);
        assert_eq!(percentile(&hundred, 0.95), 95.0);
        assert_eq!(percentile(&hundred, 0.99), 99.0);
    }

    #[test]
    fn snapshot_percentiles_match_recorded_samples() {
        let collector = MetricsCollector::new();
        for i in 1..=100 {
            collector.record_read_latency(f64::from(i));
        }
        for i in 1..=10 {
            collector.record_write_latency(f64::from(i) * 10.0);
        }
        let snapshot = collector.snapshot();
        assert_eq!(snapshot.read_latency_p50_ms, 50.0);
        assert_eq!(snapshot.read_latency_p95_ms, 95.0);
        assert_eq!(snapshot.read_latency_p99_ms, 99.0);
        // Write samples 10,20,...,100: P50 = ceil(5)=5th = 50, P95/P99 = 100.
        assert_eq!(snapshot.write_latency_p50_ms, 50.0);
        assert_eq!(snapshot.write_latency_p95_ms, 100.0);
        assert_eq!(snapshot.write_latency_p99_ms, 100.0);
        // Latency-only recording must not distort the hit ratio.
        assert_eq!(snapshot.cache_hit_ratio, 0.0);
    }

    #[test]
    fn hit_ratio_and_counters() {
        let collector = MetricsCollector::new();
        collector.record_cache_read(100, 1.0);
        collector.record_cache_miss(100);
        collector.record_l2_hit();
        collector.record_l2_miss();
        // Aggregate: 2 hits (1 cache-read + 1 L2), 2 misses.
        assert_eq!(collector.cache_hits(), 2);
        assert_eq!(collector.cache_misses(), 2);
        assert_eq!(collector.l2_hits(), 1);
        assert_eq!(collector.l2_misses(), 1);
        assert_eq!(collector.cache_hit_ratio(), 0.5);

        collector.increment_active_transfers();
        collector.increment_active_transfers();
        collector.decrement_active_transfers();
        collector.decrement_active_transfers();
        collector.decrement_active_transfers(); // saturates at 0
        collector.increment_pending_sync_ops();
        collector.add_pending_write_back_bytes(4096);
        collector.sub_pending_write_back_bytes(1024);
        collector.sub_pending_write_back_bytes(99_999); // saturates at 0

        let snapshot = collector.snapshot();
        assert_eq!(snapshot.active_transfers, 0);
        assert_eq!(snapshot.pending_sync_ops, 1);
        assert_eq!(snapshot.pending_write_back_bytes, 0);
        assert_eq!(snapshot.cache_hit_ratio, 0.5);
    }

    #[test]
    fn context_setters_flow_into_snapshot() {
        let collector = MetricsCollector::new();
        collector.set_active_profile(WorkloadProfile::Gaming);
        collector.set_detected_workload(WorkloadType::Gaming);
        collector.set_network_latency_ms(42.5);
        collector.set_background_sync_status("Paused");
        collector.set_cache_context(1_000, 2_000, 3_000, 7, 2);
        collector.set_gaming_mode(true, Some("game.exe".to_string()));

        let snapshot = collector.snapshot();
        assert_eq!(snapshot.active_profile, WorkloadProfile::Gaming);
        assert_eq!(snapshot.detected_workload, WorkloadType::Gaming);
        assert_eq!(snapshot.network_latency_ms, 42.5);
        assert_eq!(snapshot.background_sync_status, "Paused");
        assert_eq!(snapshot.cache_used_bytes, 1_000);
        assert_eq!(snapshot.cache_capacity_bytes, 2_000);
        assert_eq!(snapshot.available_local_disk_bytes, 3_000);
        assert_eq!(snapshot.cached_file_count, 7);
        assert_eq!(snapshot.pinned_folder_count, 2);
        assert!(snapshot.gaming_mode_active);
        assert_eq!(snapshot.active_game_process.as_deref(), Some("game.exe"));

        collector.set_gaming_mode(false, Some("game.exe".to_string()));
        let snapshot = collector.snapshot();
        assert!(!snapshot.gaming_mode_active);
        assert!(snapshot.active_game_process.is_none());
    }

    #[test]
    fn ring_buffer_is_bounded() {
        let collector = MetricsCollector::new();
        for _ in 0..(MAX_LATENCY_SAMPLES + 10) {
            collector.record_read_latency(3.0);
        }
        let snapshot = collector.snapshot();
        assert_eq!(snapshot.read_latency_p50_ms, 3.0);
        assert_eq!(snapshot.read_latency_p99_ms, 3.0);
    }
}
