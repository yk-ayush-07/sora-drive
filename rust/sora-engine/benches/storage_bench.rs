//! Genuine Rust storage benchmarks for `sora-engine` (Release / `cargo bench`).
//!
//! Every number printed by this binary is measured here at run time with
//! `std::time::Instant`, `MetricsCollector` latency percentiles, and the
//! Windows process APIs `GetProcessMemoryInfo` / `GetProcessTimes`.
//! Nothing is fabricated: if an operation fails, the binary reports it.
//!
//! Workloads (mirroring `docs/BENCHMARK_REPORT.md` Story 9):
//! sequential read/write (64 MiB), 4 KiB random read (L1 warm / L2 cold-L1),
//! 4 KiB random write WriteBack-WAL vs WriteThrough (local mock cloud),
//! cold vs warm cache read (8 MiB, local mock provider), concurrent
//! readers/writers (8 Tokio tasks, 2000 ops), SENC AES-256-GCM
//! encrypt/decrypt (64 MiB in 4 MiB chunks), WAL crash recovery, and a
//! gaming workload over hydrated `.pak` assets.

use std::collections::HashMap;
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::Arc;
use std::time::{Duration, Instant};

use async_trait::async_trait;
use sora_engine::cache::{CacheConfig, HybridCacheManager};
use sora_engine::cloud_storage::{CloudStorageClient, ObjectMetadata};
use sora_engine::config::{CacheWriteMode, SoraDriveConfig};
use sora_engine::error::SoraError;
use sora_engine::filesystem::PlaceholderManager;
use sora_engine::gaming::GamingModeManager;
use sora_engine::integrity;
use sora_engine::journal::WriteAheadJournal;
use sora_engine::scheduler::StorageScheduler;
use sora_engine::synchronization::{CloudResolver, WriteCacheEngine, WriteSyncState};
use sora_engine::telemetry::MetricsCollector;

type BenchResult<T> = Result<T, String>;

const MIB: f64 = 1024.0 * 1024.0;

fn pattern_byte(global: usize) -> u8 {
    ((global >> 12) ^ global ^ (global >> 20)) as u8
}

fn fill_pattern(buf: &mut [u8], base: usize) {
    for (i, b) in buf.iter_mut().enumerate() {
        *b = pattern_byte(base + i);
    }
}

/// Small deterministic xorshift64* PRNG (fixed seeds => reproducible offsets).
struct Lcg(u64);

impl Lcg {
    fn next_u64(&mut self) -> u64 {
        let mut x = self.0;
        x ^= x >> 12;
        x ^= x << 25;
        x ^= x >> 27;
        self.0 = x;
        x.wrapping_mul(0x2545_F491_4F6C_DD1D)
    }
    fn below(&mut self, n: u64) -> u64 {
        self.next_u64() % n
    }
}

fn mib_per_s(bytes: u64, elapsed: Duration) -> f64 {
    let secs = elapsed.as_secs_f64();
    if secs <= 0.0 {
        0.0
    } else {
        bytes as f64 / MIB / secs
    }
}

// ---------------------------------------------------------------------------
// Windows process CPU / RAM (GetProcessTimes / GetProcessMemoryInfo)
// ---------------------------------------------------------------------------

#[repr(C)]
#[derive(Clone, Copy, Default)]
struct FileTime {
    low: u32,
    high: u32,
}

#[repr(C)]
#[derive(Clone, Copy, Default)]
struct ProcessMemoryCountersEx {
    cb: u32,
    page_fault_count: u32,
    peak_working_set_size: usize,
    working_set_size: usize,
    quota_peak_paged_pool_usage: usize,
    quota_paged_pool_usage: usize,
    quota_peak_non_paged_pool_usage: usize,
    quota_non_paged_pool_usage: usize,
    pagefile_usage: usize,
    peak_pagefile_usage: usize,
    private_page_count: usize,
}

#[link(name = "kernel32")]
extern "system" {
    fn GetCurrentProcess() -> *mut std::ffi::c_void;
    fn GetProcessTimes(
        process: *mut std::ffi::c_void,
        creation: *mut FileTime,
        exit: *mut FileTime,
        kernel: *mut FileTime,
        user: *mut FileTime,
    ) -> i32;
}

#[link(name = "psapi")]
extern "system" {
    fn GetProcessMemoryInfo(
        process: *mut std::ffi::c_void,
        counters: *mut ProcessMemoryCountersEx,
        cb: u32,
    ) -> i32;
}

fn filetime_100ns(t: &FileTime) -> u64 {
    ((t.high as u64) << 32) | t.low as u64
}

/// Total processor time (user + kernel) of this process, in 100 ns ticks.
fn process_cpu_100ns() -> BenchResult<u64> {
    let mut creation = FileTime::default();
    let mut exit = FileTime::default();
    let mut kernel = FileTime::default();
    let mut user = FileTime::default();
    let ok = unsafe {
        GetProcessTimes(
            GetCurrentProcess(),
            &mut creation,
            &mut exit,
            &mut kernel,
            &mut user,
        )
    };
    if ok == 0 {
        return Err(format!(
            "GetProcessTimes failed: {}",
            std::io::Error::last_os_error()
        ));
    }
    Ok(filetime_100ns(&kernel) + filetime_100ns(&user))
}

struct RamSample {
    working_set_mb: f64,
    private_bytes_mb: f64,
    peak_working_set_mb: f64,
}

fn ram_sample() -> BenchResult<RamSample> {
    let mut counters = ProcessMemoryCountersEx {
        cb: std::mem::size_of::<ProcessMemoryCountersEx>() as u32,
        ..Default::default()
    };
    let ok = unsafe { GetProcessMemoryInfo(GetCurrentProcess(), &mut counters, counters.cb) };
    if ok == 0 {
        return Err(format!(
            "GetProcessMemoryInfo failed: {}",
            std::io::Error::last_os_error()
        ));
    }
    let to_mb = |v: usize| v as f64 / MIB;
    Ok(RamSample {
        working_set_mb: to_mb(counters.working_set_size),
        private_bytes_mb: to_mb(counters.private_page_count),
        peak_working_set_mb: to_mb(counters.peak_working_set_size),
    })
}

fn cpu_percent(start_ticks: u64, end_ticks: u64, wall: Duration, cores: usize) -> f64 {
    let wall_ticks = wall.as_secs_f64() * 10_000_000.0;
    if wall_ticks <= 0.0 || cores == 0 {
        return 0.0;
    }
    end_ticks.saturating_sub(start_ticks) as f64 / (wall_ticks * cores as f64) * 100.0
}

// ---------------------------------------------------------------------------
// Local mock cloud provider (in-memory; generation-aware like GCS)
// ---------------------------------------------------------------------------

#[derive(Default)]
struct MockCloud {
    objects: std::sync::Mutex<HashMap<String, (Vec<u8>, u64)>>,
}

impl MockCloud {
    fn metadata(name: &str, generation: u64, size: usize) -> ObjectMetadata {
        ObjectMetadata {
            name: name.to_string(),
            bucket: "bench-bucket".to_string(),
            generation: Some(generation.to_string()),
            metageneration: Some("1".to_string()),
            md5_hash: None,
            crc32c: None,
            size: Some(size as u64),
            etag: Some(generation.to_string()),
        }
    }
}

#[async_trait]
impl CloudStorageClient for MockCloud {
    async fn upload_new(
        &self,
        object: &str,
        data: Vec<u8>,
    ) -> sora_engine::error::Result<ObjectMetadata> {
        let mut map = self.objects.lock().unwrap();
        if map.contains_key(object) {
            return Err(SoraError::precondition_failed(
                Some(object.to_string()),
                Some("0".to_string()),
            ));
        }
        let size = data.len();
        map.insert(object.to_string(), (data, 1));
        Ok(Self::metadata(object, 1, size))
    }

    async fn update_with_generation(
        &self,
        object: &str,
        data: Vec<u8>,
        expected_generation: Option<&str>,
    ) -> sora_engine::error::Result<ObjectMetadata> {
        let mut map = self.objects.lock().unwrap();
        let generation = match map.get(object) {
            Some((_, current)) => {
                if let Some(expected) = expected_generation {
                    if expected != current.to_string() {
                        return Err(SoraError::precondition_failed(
                            Some(object.to_string()),
                            Some(expected.to_string()),
                        ));
                    }
                }
                current + 1
            }
            None => 1,
        };
        let size = data.len();
        map.insert(object.to_string(), (data, generation));
        Ok(Self::metadata(object, generation, size))
    }

    async fn read_range_from_generation(
        &self,
        object: &str,
        generation: &str,
        start: u64,
        end_inclusive: u64,
    ) -> sora_engine::error::Result<Vec<u8>> {
        let map = self.objects.lock().unwrap();
        let (data, current) = map
            .get(object)
            .ok_or_else(|| SoraError::NotFound(format!("mock object '{object}'")))?;
        if generation != current.to_string() {
            return Err(SoraError::precondition_failed(
                Some(object.to_string()),
                Some(generation.to_string()),
            ));
        }
        let start = start as usize;
        if start >= data.len() {
            return Ok(Vec::new());
        }
        let end = (end_inclusive as usize + 1).min(data.len());
        Ok(data[start..end].to_vec())
    }

    async fn resumable_upload(
        &self,
        object: &str,
        data: Vec<u8>,
        _chunk_size: usize,
        expected_generation: Option<&str>,
    ) -> sora_engine::error::Result<ObjectMetadata> {
        self.update_with_generation(object, data, expected_generation)
            .await
    }
}

fn mock_resolver(cloud: Arc<MockCloud>) -> CloudResolver {
    let client: Arc<dyn CloudStorageClient> = cloud;
    Arc::new(move |_account: &str| Some(client.clone()))
}

fn bench_cache_config(block_size: u64, max_memory: u64) -> CacheConfig {
    CacheConfig {
        max_cache_bytes: 2 * 1024 * 1024 * 1024,
        max_memory_cache_bytes: max_memory,
        block_size_bytes: block_size,
        encrypt_at_rest: false,
        min_free_disk_space_bytes: 0,
    }
}

// ---------------------------------------------------------------------------
// Benchmark sections
// ---------------------------------------------------------------------------

/// Sequential write/read (64 MiB) + 4 KiB random read L1-warm through the
/// hybrid cache (1 MiB blocks), then 4 KiB random read L2-cold-L1 by
/// reopening the same cache root with a tiny L1 (promotion disabled by the
/// `full_size <= max/4` rule, so every read hits the NVMe CAS blob).
fn bench_sequential_and_random_read(root: &Path) -> BenchResult<()> {
    let total: usize = 64 * 1024 * 1024;
    let chunk: usize = 1024 * 1024;
    let mut source = vec![0u8; total];
    fill_pattern(&mut source, 0);

    let cache_dir = root.join("seq-cache");
    let metrics = Arc::new(MetricsCollector::new());
    let halted;
    {
        let cache = HybridCacheManager::new_with_metrics(
            &cache_dir,
            bench_cache_config(chunk as u64, 128 * 1024 * 1024),
            None,
            Some(metrics.clone()),
        )
        .map_err(|e| e.to_string())?;

        // Sequential write: 64 aligned 1 MiB writes (one per cache block).
        let write_start = Instant::now();
        for (i, c) in source.chunks(chunk).enumerate() {
            cache
                .write_range("bench-acct", "seqfile", (i * chunk) as u64, c)
                .map_err(|e| e.to_string())?;
        }
        let write_elapsed = write_start.elapsed();
        let snap_w = metrics.snapshot();
        println!(
            "SEQ_WRITE|bytes={total}|total_ms={:.3}|mib_per_s={:.3}|p50_ms={:.3}|p95_ms={:.3}|p99_ms={:.3}|samples={}|chunks={}",
            write_elapsed.as_secs_f64() * 1000.0,
            mib_per_s(total as u64, write_elapsed),
            snap_w.write_latency_p50_ms,
            snap_w.write_latency_p95_ms,
            snap_w.write_latency_p99_ms,
            total / chunk,
            total / chunk
        );

        // Sequential read back (L1 warm for most blocks).
        let read_start = Instant::now();
        let mut mismatches = 0usize;
        for (i, c) in source.chunks(chunk).enumerate() {
            let got = cache
                .try_read_range("bench-acct", "seqfile", (i * chunk) as u64, chunk)
                .map_err(|e| e.to_string())?;
            match got {
                Some(bytes) if bytes == c => {}
                _ => mismatches += 1,
            }
        }
        let read_elapsed = read_start.elapsed();
        halted = mismatches;
        let snap_r = metrics.snapshot();
        println!(
            "SEQ_READ|bytes={total}|total_ms={:.3}|mib_per_s={:.3}|p50_ms={:.3}|p95_ms={:.3}|p99_ms={:.3}|samples={}|mismatches={mismatches}|l1_hits={}|l2_hits={}",
            read_elapsed.as_secs_f64() * 1000.0,
            mib_per_s(total as u64, read_elapsed),
            snap_r.read_latency_p50_ms,
            snap_r.read_latency_p95_ms,
            snap_r.read_latency_p99_ms,
            total / chunk,
            cache.l1_hits(),
            cache.l2_hits()
        );

        // 4 KiB random read x1000, L1 warm. The cache-attached collector
        // also records these reads, but its ring still holds the 64 large
        // sequential samples; a dedicated collector fed with the same
        // per-op Instant measurements gives clean warm percentiles.
        let metrics_warm = Arc::new(MetricsCollector::new());
        let mut rng = Lcg(0x853c_49e6_748f_ea9b);
        let mut warm_mismatches = 0usize;
        let mut warm_total = Duration::ZERO;
        let warm_start = Instant::now();
        for _ in 0..1000 {
            let offset = rng.below((total / 4096) as u64) * 4096;
            let t = Instant::now();
            let got = cache
                .try_read_range("bench-acct", "seqfile", offset, 4096)
                .map_err(|e| e.to_string())?;
            let elapsed = t.elapsed();
            warm_total += elapsed;
            metrics_warm.record_read_latency(elapsed.as_secs_f64() * 1000.0);
            match got {
                Some(bytes) if bytes[..] == source[offset as usize..offset as usize + 4096] => {}
                _ => warm_mismatches += 1,
            }
        }
        let warm_wall = warm_start.elapsed();
        let snap_warm = metrics_warm.snapshot();
        println!(
            "RAND_READ_L1_WARM|ops=1000|bytes={}|sum_op_ms={:.3}|wall_ms={:.3}|p50_ms={:.3}|p95_ms={:.3}|p99_ms={:.3}|mismatches={warm_mismatches}",
            1000u64 * 4096,
            warm_total.as_secs_f64() * 1000.0,
            warm_wall.as_secs_f64() * 1000.0,
            snap_warm.read_latency_p50_ms,
            snap_warm.read_latency_p95_ms,
            snap_warm.read_latency_p99_ms,
        );
    }
    if halted != 0 {
        return Err(format!("sequential read mismatches: {halted}"));
    }

    // L2 NVMe cold-L1: reopen same root, 64 KiB L1 (1 MiB blocks cannot be
    // promoted: full_size > max_bytes/4), fresh collector.
    let metrics_cold = Arc::new(MetricsCollector::new());
    let cache = HybridCacheManager::new_with_metrics(
        &cache_dir,
        bench_cache_config(chunk as u64, 64 * 1024),
        None,
        Some(metrics_cold.clone()),
    )
    .map_err(|e| e.to_string())?;
    let mut rng = Lcg(0xda3e_39cb_94b9_5bdb);
    let mut mismatches = 0usize;
    let mut total_op = Duration::ZERO;
    let wall_start = Instant::now();
    for _ in 0..1000 {
        let offset = rng.below((total / 4096) as u64) * 4096;
        let t = Instant::now();
        let got = cache
            .try_read_range("bench-acct", "seqfile", offset, 4096)
            .map_err(|e| e.to_string())?;
        total_op += t.elapsed();
        match got {
            Some(bytes) if bytes[..] == source[offset as usize..offset as usize + 4096] => {}
            _ => mismatches += 1,
        }
    }
    let wall = wall_start.elapsed();
    let snap = metrics_cold.snapshot();
    println!(
        "RAND_READ_L2_COLDL1|ops=1000|bytes={}|sum_op_ms={:.3}|wall_ms={:.3}|p50_ms={:.3}|p95_ms={:.3}|p99_ms={:.3}|mismatches={mismatches}|l1_hits={}|l2_hits={}|l2_misses={}",
        1000u64 * 4096,
        total_op.as_secs_f64() * 1000.0,
        wall.as_secs_f64() * 1000.0,
        snap.read_latency_p50_ms,
        snap.read_latency_p95_ms,
        snap.read_latency_p99_ms,
        cache.l1_hits(),
        cache.l2_hits(),
        cache.l2_misses()
    );
    if mismatches != 0 {
        return Err(format!("L2 cold-L1 read mismatches: {mismatches}"));
    }
    Ok(())
}

/// 4 KiB random write x500 in each mode through `WriteCacheEngine`
/// (64 KiB cache blocks, 16 MiB span). WriteBack = cache write + durable
/// WAL append (`sync_all`) only; WriteThrough additionally uploads to the
/// local mock cloud and journals the ack. Engines are created OUTSIDE the
/// Tokio runtime so the background flusher is not started (deterministic
/// per-op measurement of the write call itself).
fn bench_random_write_modes(root: &Path) -> BenchResult<()> {
    let runtime = tokio::runtime::Builder::new_multi_thread()
        .worker_threads(4)
        .enable_all()
        .build()
        .map_err(|e| e.to_string())?;

    for (label, mode, expected) in [
        (
            "WRITEBACK",
            CacheWriteMode::WriteBack,
            WriteSyncState::PendingLocalDirty,
        ),
        (
            "WRITETHROUGH",
            CacheWriteMode::WriteThrough,
            WriteSyncState::CloudAcked,
        ),
    ] {
        let cache = Arc::new(
            HybridCacheManager::new(
                root.join(format!("rw-{}", label.to_lowercase())),
                bench_cache_config(64 * 1024, 16 * 1024 * 1024),
                None,
            )
            .map_err(|e| e.to_string())?,
        );
        let cloud = Arc::new(MockCloud::default());
        let journal_path = root.join(format!("rw-{}.wal", label.to_lowercase()));
        let engine = WriteCacheEngine::new(
            mock_resolver(cloud),
            cache.clone(),
            &journal_path,
            None,
            mode,
        )
        .map_err(|e| e.to_string())?;
        let metrics = Arc::new(MetricsCollector::new());
        let mut rng = Lcg(match mode {
            CacheWriteMode::WriteBack => 0x1234_5678_9abc_def0,
            CacheWriteMode::WriteThrough => 0x0fed_cba9_8765_4321,
        });
        let mut bad_states = 0usize;
        let mut total_op = Duration::ZERO;
        let wall_start = Instant::now();
        runtime.block_on(async {
            for _ in 0..500 {
                let slot = rng.below(4096);
                let offset = (slot * 4096) as i64;
                let block_index = (slot / 16) as i64; // 64 KiB block = 16 slots
                let data = vec![(slot % 251) as u8; 4096];
                let t = Instant::now();
                let state = engine
                    .write(
                        "bench-acct",
                        "rwfile",
                        "rwfile.bin",
                        offset,
                        &data,
                        block_index,
                        None,
                        None,
                    )
                    .await;
                let elapsed = t.elapsed();
                total_op += elapsed;
                metrics.record_write_latency(elapsed.as_secs_f64() * 1000.0);
                match state {
                    Ok(s) if s == expected => {}
                    _ => bad_states += 1,
                }
            }
        });
        let wall = wall_start.elapsed();
        let snap = metrics.snapshot();
        println!(
            "RAND_WRITE_{label}|ops=500|span_bytes={}|sum_op_ms={:.3}|wall_ms={:.3}|p50_ms={:.3}|p95_ms={:.3}|p99_ms={:.3}|bad_states={bad_states}",
            16 * 1024 * 1024,
            total_op.as_secs_f64() * 1000.0,
            wall.as_secs_f64() * 1000.0,
            snap.write_latency_p50_ms,
            snap.write_latency_p95_ms,
            snap.write_latency_p99_ms,
        );
        engine.stop();
        drop(engine);
        drop(cache);
    }
    Ok(())
}

/// Cold-cache vs warm-cache read (8 MiB). Cold = cache miss, fetch 8 MiB
/// from the local in-memory mock provider in 1 MiB chunks and populate the
/// cache; Warm = single `try_read_range` hit afterwards. No artificial
/// network delay is injected (local mock), so the delta is cache vs mock
/// memory copy + cache write.
fn bench_cold_vs_warm(root: &Path) -> BenchResult<()> {
    let total: usize = 8 * 1024 * 1024;
    let chunk: usize = 1024 * 1024;
    let mut source = vec![0u8; total];
    fill_pattern(&mut source, 7);

    let runtime = tokio::runtime::Builder::new_current_thread()
        .enable_all()
        .build()
        .map_err(|e| e.to_string())?;
    let cloud = Arc::new(MockCloud::default());
    let meta = runtime
        .block_on(cloud.upload_new("cold.bin", source.clone()))
        .map_err(|e| e.to_string())?;
    let generation = meta.generation.unwrap_or_else(|| "1".to_string());

    let cache = HybridCacheManager::new(
        root.join("cold-cache"),
        bench_cache_config(chunk as u64, 64 * 1024 * 1024),
        None,
    )
    .map_err(|e| e.to_string())?;

    // Cold path: explicit miss check, then mock fetch + cache populate.
    let miss = cache
        .try_read_range("bench-acct", "coldfile", 0, total)
        .map_err(|e| e.to_string())?;
    let cold_start = Instant::now();
    runtime.block_on(async {
        for (i, _) in source.chunks(chunk).enumerate() {
            let start = (i * chunk) as u64;
            let end_inclusive = start + chunk as u64 - 1;
            let bytes = cloud
                .read_range_from_generation("cold.bin", &generation, start, end_inclusive)
                .await
                .map_err(|e| e.to_string())?;
            cache
                .write_range("bench-acct", "coldfile", start, &bytes)
                .map_err(|e| e.to_string())?;
        }
        Ok::<(), String>(())
    })?;
    let cold_elapsed = cold_start.elapsed();

    let warm_start = Instant::now();
    let warm = cache
        .try_read_range("bench-acct", "coldfile", 0, total)
        .map_err(|e| e.to_string())?;
    let warm_elapsed = warm_start.elapsed();
    let warm_ok = matches!(&warm, Some(bytes) if *bytes == source);
    let cold_miss_confirmed = miss.is_none();
    println!(
        "COLD_VS_WARM|bytes={total}|cold_ms={:.3}|warm_ms={:.3}|speedup={:.2}|cold_was_miss={cold_miss_confirmed}|warm_matches={warm_ok}|cold_mib_per_s={:.3}|warm_mib_per_s={:.3}",
        cold_elapsed.as_secs_f64() * 1000.0,
        warm_elapsed.as_secs_f64() * 1000.0,
        if warm_elapsed.as_secs_f64() > 0.0 {
            cold_elapsed.as_secs_f64() / warm_elapsed.as_secs_f64()
        } else {
            0.0
        },
        mib_per_s(total as u64, cold_elapsed),
        mib_per_s(total as u64, warm_elapsed),
    );
    Ok(())
}

/// Concurrent readers/writers: 8 Tokio tasks x 125 write+verify-read pairs
/// = 2000 ops (1000 writes + 1000 reads), each task on its own file_id.
fn bench_concurrent(root: &Path) -> BenchResult<()> {
    let cache = Arc::new(
        HybridCacheManager::new(
            root.join("concurrent-cache"),
            bench_cache_config(64 * 1024, 64 * 1024 * 1024),
            None,
        )
        .map_err(|e| e.to_string())?,
    );
    let metrics = Arc::new(MetricsCollector::new());
    let errors = Arc::new(AtomicUsize::new(0));
    let completed = Arc::new(AtomicUsize::new(0));

    let runtime = tokio::runtime::Builder::new_multi_thread()
        .worker_threads(8)
        .enable_all()
        .build()
        .map_err(|e| e.to_string())?;

    let wall_start = Instant::now();
    runtime.block_on(async {
        let mut handles = Vec::new();
        for task in 0..8usize {
            let cache = cache.clone();
            let metrics = metrics.clone();
            let errors = errors.clone();
            let completed = completed.clone();
            handles.push(tokio::spawn(async move {
                let file_id = format!("conc-{task}");
                for pair in 0..125usize {
                    let offset = ((pair % 128) * 4096) as u64;
                    let byte = ((task * 31 + pair) % 251) as u8;
                    let data = vec![byte; 4096];
                    let cache_w = cache.clone();
                    let file_w = file_id.clone();
                    let data_w = data.clone();
                    let t = Instant::now();
                    let write_res = tokio::task::spawn_blocking(move || {
                        cache_w
                            .write_range("bench-acct", &file_w, offset, &data_w)
                            .map_err(|e| e.to_string())
                    })
                    .await;
                    metrics.record_write_latency(t.elapsed().as_secs_f64() * 1000.0);
                    match write_res {
                        Ok(Ok(())) => {
                            completed.fetch_add(1, Ordering::Relaxed);
                        }
                        _ => {
                            errors.fetch_add(1, Ordering::Relaxed);
                        }
                    }
                    let cache_r = cache.clone();
                    let file_r = file_id.clone();
                    let t = Instant::now();
                    let read_res = tokio::task::spawn_blocking(move || {
                        cache_r
                            .try_read_range("bench-acct", &file_r, offset, 4096)
                            .map_err(|e| e.to_string())
                            .and_then(|o| o.ok_or_else(|| "cache miss".to_string()))
                    })
                    .await;
                    metrics.record_read_latency(t.elapsed().as_secs_f64() * 1000.0);
                    match read_res {
                        Ok(Ok(bytes)) if bytes == data => {
                            completed.fetch_add(1, Ordering::Relaxed);
                        }
                        _ => {
                            errors.fetch_add(1, Ordering::Relaxed);
                        }
                    }
                }
            }));
        }
        for handle in handles {
            let _ = handle.await;
        }
    });
    let wall = wall_start.elapsed();
    let snap = metrics.snapshot();
    println!(
        "CONCURRENT|tasks=8|ops_completed={}|errors={}|wall_ms={:.3}|read_p50_ms={:.3}|read_p95_ms={:.3}|read_p99_ms={:.3}|write_p50_ms={:.3}|write_p95_ms={:.3}|write_p99_ms={:.3}",
        completed.load(Ordering::Relaxed),
        errors.load(Ordering::Relaxed),
        wall.as_secs_f64() * 1000.0,
        snap.read_latency_p50_ms,
        snap.read_latency_p95_ms,
        snap.read_latency_p99_ms,
        snap.write_latency_p50_ms,
        snap.write_latency_p95_ms,
        snap.write_latency_p99_ms,
    );
    Ok(())
}

/// Large-file SENC AES-256-GCM encrypt/decrypt of 64 MiB, processed as
/// 16 x 4 MiB blocks (each `encrypt_senc` call authenticates the chunk's
/// SHA-256 as AAD, matching cache-at-rest block usage). Timing includes
/// the per-chunk SHA-256 AAD computation on encrypt; decrypt timing is
/// `decrypt_senc` only. Every decrypted chunk is verified byte-exact.
fn bench_senc_64mib() -> BenchResult<()> {
    let total: usize = 64 * 1024 * 1024;
    let chunk: usize = 4 * 1024 * 1024;
    let mut source = vec![0u8; total];
    fill_pattern(&mut source, 0);
    let key = [7u8; 32];
    let cores = std::thread::available_parallelism()
        .map(|n| n.get())
        .unwrap_or(1);
    let cpu_before = process_cpu_100ns()?;
    let cpu_wall = Instant::now();

    let enc_start = Instant::now();
    let mut packages: Vec<Vec<u8>> = Vec::with_capacity(total / chunk);
    let mut hashes: Vec<String> = Vec::with_capacity(total / chunk);
    for c in source.chunks(chunk) {
        let hash = integrity::sha256_hex(c);
        let package = integrity::encrypt_senc(&key, &hash, c).map_err(|e| e.to_string())?;
        hashes.push(hash);
        packages.push(package);
    }
    let enc_elapsed = enc_start.elapsed();

    let mut mismatches = 0usize;
    let dec_start = Instant::now();
    for (i, (package, hash)) in packages.iter().zip(hashes.iter()).enumerate() {
        let plain = integrity::decrypt_senc(&key, hash, package).map_err(|e| e.to_string())?;
        if plain[..] != source[i * chunk..(i + 1) * chunk] {
            mismatches += 1;
        }
    }
    let dec_elapsed = dec_start.elapsed();
    let cpu_after = process_cpu_100ns()?;
    let crypto_cpu = cpu_percent(cpu_before, cpu_after, cpu_wall.elapsed(), cores);
    drop(packages);
    println!(
        "SENC_64MIB|bytes={total}|encrypt_ms={:.3}|encrypt_mib_per_s={:.3}|decrypt_ms={:.3}|decrypt_mib_per_s={:.3}|chunks={}|mismatches={mismatches}|crypto_window_cpu_percent={:.3}",
        enc_elapsed.as_secs_f64() * 1000.0,
        mib_per_s(total as u64, enc_elapsed),
        dec_elapsed.as_secs_f64() * 1000.0,
        mib_per_s(total as u64, dec_elapsed),
        total / chunk,
        crypto_cpu
    );
    Ok(())
}

/// WAL crash recovery: 100 dirty WriteBack writes (4 KiB each), engine
/// dropped ("crash"), torn garbage appended to the WAL tail, then timed
/// recovery = `WriteAheadJournal::open` (scan + truncate torn tail) +
/// `replay` + fresh `WriteCacheEngine` + `recover_pending_writes`.
fn bench_wal_recovery(root: &Path) -> BenchResult<()> {
    let runtime = tokio::runtime::Builder::new_multi_thread()
        .worker_threads(2)
        .enable_all()
        .build()
        .map_err(|e| e.to_string())?;
    let cache = Arc::new(
        HybridCacheManager::new(
            root.join("wal-cache"),
            bench_cache_config(64 * 1024, 16 * 1024 * 1024),
            None,
        )
        .map_err(|e| e.to_string())?,
    );
    let cloud = Arc::new(MockCloud::default());
    let journal_path = root.join("wal-recovery.wal");
    let dirty: usize = 100;
    {
        let engine = WriteCacheEngine::new(
            mock_resolver(cloud.clone()),
            cache.clone(),
            &journal_path,
            None,
            CacheWriteMode::WriteBack,
        )
        .map_err(|e| e.to_string())?;
        runtime.block_on(async {
            for i in 0..dirty {
                let data = vec![(i % 251) as u8; 4096];
                let state = engine
                    .write(
                        "bench-acct",
                        "walfile",
                        "walfile.bin",
                        (i * 4096) as i64,
                        &data,
                        i as i64,
                        None,
                        None,
                    )
                    .await
                    .map_err(|e| e.to_string())?;
                if state != WriteSyncState::PendingLocalDirty {
                    return Err(format!("unexpected WAL write state: {state:?}"));
                }
            }
            Ok::<(), String>(())
        })?;
        engine.stop();
        drop(engine);
    }
    let committed_len = std::fs::metadata(&journal_path)
        .map_err(|e| e.to_string())?
        .len();
    // Simulate a crash mid-append: torn partial frame after committed tail.
    {
        let mut raw = std::fs::OpenOptions::new()
            .append(true)
            .open(&journal_path)
            .map_err(|e| e.to_string())?;
        raw.write_all(&[0x01, 0x64, 0x00, 0x00])
            .map_err(|e| e.to_string())?;
        raw.write_all(b"torn-partial-payload")
            .map_err(|e| e.to_string())?;
        raw.sync_all().map_err(|e| e.to_string())?;
    }
    let torn_len = std::fs::metadata(&journal_path)
        .map_err(|e| e.to_string())?
        .len();

    let start = Instant::now();
    let mut journal = WriteAheadJournal::open(&journal_path).map_err(|e| e.to_string())?;
    let entries = journal.replay().map_err(|e| e.to_string())?;
    let entry_count = entries.len();
    drop(journal);
    let engine2 = WriteCacheEngine::new(
        mock_resolver(cloud),
        cache.clone(),
        &journal_path,
        None,
        CacheWriteMode::WriteBack,
    )
    .map_err(|e| e.to_string())?;
    let recovered = engine2
        .recover_pending_writes()
        .map_err(|e| e.to_string())?;
    let elapsed = start.elapsed();
    let recovered_len = std::fs::metadata(&journal_path)
        .map_err(|e| e.to_string())?
        .len();
    engine2.stop();
    println!(
        "WAL_RECOVERY|dirty_blocks={dirty}|journal_entries={entry_count}|recovered_pending={recovered}|recovery_ms={:.3}|committed_bytes={committed_len}|torn_bytes={}|after_recovery_bytes={recovered_len}|torn_truncated={}",
        elapsed.as_secs_f64() * 1000.0,
        torn_len,
        recovered_len == committed_len
    );
    Ok(())
}

/// Gaming workload on hydrated `.pak` assets: a local game folder with
/// 4 x 16 MiB `.pak` files is pinned/hydrated/verified through
/// `GamingModeManager`, then measured with sequential reads (1 MiB
/// chunks), 4 KiB random reads (x1000), and 4-way concurrent random
/// reads (4 tasks x 250 = 1000 reads) directly on the hydrated files.
fn bench_gaming(root: &Path) -> BenchResult<()> {
    let game_dir = root.join("BenchGame");
    std::fs::create_dir_all(&game_dir).map_err(|e| e.to_string())?;
    let file_len: usize = 16 * 1024 * 1024;
    let mut pak_paths: Vec<PathBuf> = Vec::new();
    for f in 0..4usize {
        let path = game_dir.join(format!("asset{f}.pak"));
        let mut data = vec![0u8; file_len];
        fill_pattern(&mut data, f * file_len);
        std::fs::write(&path, &data).map_err(|e| e.to_string())?;
        pak_paths.push(path);
    }

    let config = SoraDriveConfig {
        min_free_disk_space_bytes: 0,
        ..Default::default()
    };
    let metrics = Arc::new(MetricsCollector::new());
    let manager = GamingModeManager::new(
        Arc::new(StorageScheduler::new()),
        Arc::new(PlaceholderManager::new()),
        None,
        Some(metrics.clone()),
        config,
    );
    manager
        .pin_game(&game_dir, "BenchGame")
        .map_err(|e| e.to_string())?;
    let report = manager.hydrate_game(&game_dir);
    println!(
        "GAMING_READINESS|total_files={}|hydrated_files={}|missing={}|corrupt={}|total_bytes={}|hydrated_bytes={}|is_ready={}",
        report.total_files,
        report.hydrated_files,
        report.missing_files,
        report.corrupt_files,
        report.total_bytes,
        report.hydrated_bytes,
        report.is_ready()
    );

    // Sequential read: 64 x 1 MiB across the four .pak files.
    let seq_metrics = Arc::new(MetricsCollector::new());
    let mut mismatches = 0usize;
    let seq_start = Instant::now();
    let mut chunk_buf = vec![0u8; 1024 * 1024];
    for (f, path) in pak_paths.iter().enumerate() {
        let mut file = std::fs::File::open(path).map_err(|e| e.to_string())?;
        for c in 0..(file_len / chunk_buf.len()) {
            let t = Instant::now();
            file.read_exact(&mut chunk_buf).map_err(|e| e.to_string())?;
            seq_metrics.record_read_latency(t.elapsed().as_secs_f64() * 1000.0);
            let base = f * file_len + c * chunk_buf.len();
            if chunk_buf[0] != pattern_byte(base)
                || chunk_buf[chunk_buf.len() - 1] != pattern_byte(base + chunk_buf.len() - 1)
            {
                mismatches += 1;
            }
        }
    }
    let seq_elapsed = seq_start.elapsed();
    let snap = seq_metrics.snapshot();
    println!(
        "GAMING_SEQ|bytes={}|total_ms={:.3}|mib_per_s={:.3}|p50_ms={:.3}|p95_ms={:.3}|p99_ms={:.3}|mismatches={mismatches}",
        4 * file_len as u64,
        seq_elapsed.as_secs_f64() * 1000.0,
        mib_per_s((4 * file_len) as u64, seq_elapsed),
        snap.read_latency_p50_ms,
        snap.read_latency_p95_ms,
        snap.read_latency_p99_ms,
    );

    // 4 KiB random read x1000 (single thread, one handle per file).
    let mut handles: Vec<std::fs::File> = Vec::new();
    for path in &pak_paths {
        handles.push(std::fs::File::open(path).map_err(|e| e.to_string())?);
    }
    let rand_metrics = Arc::new(MetricsCollector::new());
    let mut rng = Lcg(0x9e37_79b9_7f4a_7c15);
    let mut buf = vec![0u8; 4096];
    let mut rand_mismatches = 0usize;
    let mut rand_total = Duration::ZERO;
    let rand_wall = Instant::now();
    for _ in 0..1000 {
        let f = rng.below(4) as usize;
        let offset = (rng.below((file_len / 4096) as u64) * 4096) as usize;
        let t = Instant::now();
        let res = handles[f]
            .seek(SeekFrom::Start(offset as u64))
            .and_then(|_| handles[f].read_exact(&mut buf));
        let elapsed = t.elapsed();
        rand_total += elapsed;
        rand_metrics.record_read_latency(elapsed.as_secs_f64() * 1000.0);
        if res.is_err() {
            rand_mismatches += 1;
            continue;
        }
        let base = f * file_len + offset;
        if buf
            .iter()
            .enumerate()
            .any(|(i, b)| *b != pattern_byte(base + i))
        {
            rand_mismatches += 1;
        }
    }
    let rand_wall_elapsed = rand_wall.elapsed();
    let snap = rand_metrics.snapshot();
    println!(
        "GAMING_RAND4K|ops=1000|sum_op_ms={:.3}|wall_ms={:.3}|p50_ms={:.3}|p95_ms={:.3}|p99_ms={:.3}|mismatches={rand_mismatches}",
        rand_total.as_secs_f64() * 1000.0,
        rand_wall_elapsed.as_secs_f64() * 1000.0,
        snap.read_latency_p50_ms,
        snap.read_latency_p95_ms,
        snap.read_latency_p99_ms,
    );

    // 4-way concurrent random reads: 4 tasks x 250 reads, own handle each.
    let conc_metrics = Arc::new(MetricsCollector::new());
    let conc_errors = Arc::new(AtomicUsize::new(0));
    let conc_done = Arc::new(AtomicUsize::new(0));
    let runtime = tokio::runtime::Builder::new_multi_thread()
        .worker_threads(4)
        .enable_all()
        .build()
        .map_err(|e| e.to_string())?;
    let conc_start = Instant::now();
    runtime.block_on(async {
        let mut handles = Vec::new();
        for (task, pak_path) in pak_paths.iter().enumerate().take(4usize) {
            let path = pak_path.clone();
            let conc_metrics = conc_metrics.clone();
            let conc_errors = conc_errors.clone();
            let conc_done = conc_done.clone();
            handles.push(tokio::task::spawn_blocking(move || {
                let mut file = match std::fs::File::open(&path) {
                    Ok(f) => f,
                    Err(_) => {
                        conc_errors.fetch_add(250, Ordering::Relaxed);
                        return;
                    }
                };
                let mut rng =
                    Lcg(0x243f_6a88_85a3_08d3u64 ^ (task as u64).wrapping_mul(0x9e37_79b9));
                let mut buf = vec![0u8; 4096];
                for _ in 0..250 {
                    let offset = (rng.below((file_len / 4096) as u64) * 4096) as usize;
                    let t = Instant::now();
                    let res = file
                        .seek(SeekFrom::Start(offset as u64))
                        .and_then(|_| file.read_exact(&mut buf));
                    conc_metrics.record_read_latency(t.elapsed().as_secs_f64() * 1000.0);
                    if res.is_err() {
                        conc_errors.fetch_add(1, Ordering::Relaxed);
                        continue;
                    }
                    let base = task * file_len + offset;
                    if buf
                        .iter()
                        .enumerate()
                        .any(|(i, b)| *b != pattern_byte(base + i))
                    {
                        conc_errors.fetch_add(1, Ordering::Relaxed);
                    } else {
                        conc_done.fetch_add(1, Ordering::Relaxed);
                    }
                }
            }));
        }
        for handle in handles {
            let _ = handle.await;
        }
    });
    let conc_elapsed = conc_start.elapsed();
    let snap = conc_metrics.snapshot();
    println!(
        "GAMING_CONCURRENT4|tasks=4|ops_completed={}|errors={}|wall_ms={:.3}|p50_ms={:.3}|p95_ms={:.3}|p99_ms={:.3}",
        conc_done.load(Ordering::Relaxed),
        conc_errors.load(Ordering::Relaxed),
        conc_elapsed.as_secs_f64() * 1000.0,
        snap.read_latency_p50_ms,
        snap.read_latency_p95_ms,
        snap.read_latency_p99_ms,
    );
    drop(metrics);
    Ok(())
}

fn run() -> BenchResult<()> {
    let cores = std::thread::available_parallelism()
        .map(|n| n.get())
        .unwrap_or(1);
    let cpu_start_ticks = process_cpu_100ns()?;
    let wall_start = Instant::now();
    let ram0 = ram_sample()?;
    println!(
        "BENCH_START|cores={cores}|ram_start_ws_mb={:.3}|ram_start_private_mb={:.3}",
        ram0.working_set_mb, ram0.private_bytes_mb
    );

    let root = std::env::temp_dir().join(format!("sora-storage-bench-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&root);
    std::fs::create_dir_all(&root).map_err(|e| e.to_string())?;
    println!("BENCH_ROOT|path={}", root.display());

    bench_sequential_and_random_read(&root)?;
    bench_random_write_modes(&root)?;
    bench_cold_vs_warm(&root)?;
    bench_concurrent(&root)?;
    bench_senc_64mib()?;
    bench_wal_recovery(&root)?;
    bench_gaming(&root)?;

    let cpu_end_ticks = process_cpu_100ns()?;
    let wall = wall_start.elapsed();
    let overall_cpu = cpu_percent(cpu_start_ticks, cpu_end_ticks, wall, cores);
    let ram = ram_sample()?;
    println!(
        "PROCESS|wall_ms={:.3}|cpu_percent_overall={:.3}|cores={cores}|working_set_mb={:.3}|private_bytes_mb={:.3}|peak_working_set_mb={:.3}",
        wall.as_secs_f64() * 1000.0,
        overall_cpu,
        ram.working_set_mb,
        ram.private_bytes_mb,
        ram.peak_working_set_mb
    );

    let _ = std::fs::remove_dir_all(&root);
    println!("BENCH_DONE");
    Ok(())
}

fn main() {
    if let Err(e) = run() {
        eprintln!("BENCH ERROR: {e}");
        std::process::exit(1);
    }
}
