//! Stage 3A benchmark: physical local SSD (NTFS) vs mounted Rust CFAPI
//! placeholders backed by a deterministic in-process `PlaceholderDataSource`
//! that hydrates through `HybridCacheManager`.
//!
//! Every number is measured at run time (Instant, GetProcessTimes,
//! GetProcessMemoryInfo). Nothing is fabricated. All temp state lives under
//! `%TEMP%\sora-bench-stage3a-*` and is unregistered/deleted on drop.
//!
//! Backing used for the CFAPI sections (stated explicitly in output):
//!   * real `CfRegisterSyncRoot` / `CfConnectSyncRoot` / `CfCreatePlaceholders`
//!     through `SyncRootRegistrar` + `CloudFilterProvider` (kernel hydration),
//!   * `PlaceholderDataSource` serves bytes from an in-memory deterministic
//!     buffer (no HTTP, no GCS, no network sockets),
//!   * every miss populates `HybridCacheManager` (4 MiB blocks, 256 MiB L1,
//!     2 GiB L2 CAS on the same physical SSD), then reads are served from cache.
//!
//! `api_requests` = number of `fetch_range` calls into the data source
//! (logical cloud requests); `net_bytes` = 0 because the backing is in-process.

use std::alloc::{alloc, dealloc, Layout};
use std::collections::HashMap;
use std::fs::{File, OpenOptions};
use std::io::{Read, Seek, SeekFrom, Write};
use std::os::windows::fs::OpenOptionsExt;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use sora_engine::cache::{CacheConfig, HybridCacheManager};
use sora_engine::error::{Result as SoraResult, SoraError};
use sora_engine::filesystem::{
    CloudFilterProvider, FileIdentity, PlaceholderDataSource, PlaceholderItem, PlaceholderManager,
    SyncRootRegistrar,
};

const MIB: f64 = 1024.0 * 1024.0;
const KIB4: usize = 4096;
const KIB64: usize = 64 * 1024;
const ACCOUNT: &str = "bench-account";
const PROVIDER: &str = "sora-bench-stage3a";
const CACHE_BLOCK: u64 = 4 * 1024 * 1024;

// ---------------------------------------------------------------------------
// Windows process metrics (GetProcessTimes / GetProcessMemoryInfo)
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

fn process_cpu_100ns() -> Result<u64, String> {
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
            "GetProcessTimes: {}",
            std::io::Error::last_os_error()
        ));
    }
    Ok(filetime_100ns(&kernel) + filetime_100ns(&user))
}

fn peak_working_set_mb() -> f64 {
    let mut counters = ProcessMemoryCountersEx {
        cb: std::mem::size_of::<ProcessMemoryCountersEx>() as u32,
        ..Default::default()
    };
    let ok = unsafe { GetProcessMemoryInfo(GetCurrentProcess(), &mut counters, counters.cb) };
    if ok == 0 {
        0.0
    } else {
        counters.peak_working_set_size as f64 / MIB
    }
}

struct Window {
    cpu0: u64,
    wall0: Instant,
    cores: usize,
}

impl Window {
    fn start() -> Window {
        Window {
            cpu0: process_cpu_100ns().unwrap_or(0),
            wall0: Instant::now(),
            cores: std::thread::available_parallelism()
                .map(|n| n.get())
                .unwrap_or(1),
        }
    }

    fn finish(self) -> (Duration, f64) {
        let cpu1 = process_cpu_100ns().unwrap_or(self.cpu0);
        let wall = self.wall0.elapsed();
        let wall_ticks = wall.as_secs_f64() * 10_000_000.0;
        let pct = if wall_ticks <= 0.0 {
            0.0
        } else {
            cpu1.saturating_sub(self.cpu0) as f64 / (wall_ticks * self.cores as f64) * 100.0
        };
        (wall, pct)
    }
}

// ---------------------------------------------------------------------------
// Data + helpers
// ---------------------------------------------------------------------------

fn pattern_byte(global: usize) -> u8 {
    ((global >> 12) ^ global ^ (global >> 20)) as u8
}

fn make_data(len: usize, seed: usize) -> Vec<u8> {
    (0..len).map(|i| pattern_byte(seed + i)).collect()
}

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

fn percentile(sorted: &[f64], p: f64) -> f64 {
    if sorted.is_empty() {
        return 0.0;
    }
    let idx = ((sorted.len() - 1) as f64 * p).round() as usize;
    sorted[idx.min(sorted.len() - 1)]
}

#[allow(clippy::too_many_arguments)]
fn emit(
    backend: &str,
    workload: &str,
    bytes: u64,
    ops: u64,
    lat_us: &mut [f64],
    window: Window,
    api_requests: u64,
    net_bytes: u64,
    cache_hit_ratio: Option<f64>,
    note: &str,
) {
    let (wall, cpu) = window.finish();
    lat_us.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
    let secs = wall.as_secs_f64().max(1e-9);
    let hit = match cache_hit_ratio {
        Some(v) => format!("{v:.4}"),
        None => "n/a".to_string(),
    };
    println!(
        "RESULT|backend={backend}|workload={workload}|bytes={bytes}|ops={ops}|wall_ms={:.3}|mib_s={:.3}|iops={:.1}|p50_us={:.1}|p95_us={:.1}|p99_us={:.1}|cpu_pct={:.2}|peak_ws_mb={:.1}|net_bytes={net_bytes}|api_requests={api_requests}|cache_hit_ratio={hit}|note={note}",
        wall.as_secs_f64() * 1000.0,
        bytes as f64 / MIB / secs,
        ops as f64 / secs,
        percentile(lat_us, 0.50),
        percentile(lat_us, 0.95),
        percentile(lat_us, 0.99),
        cpu,
        peak_working_set_mb(),
    );
}

fn not_tested(backend: &str, workload: &str, reason: &str) {
    println!("NOT_TESTED|backend={backend}|workload={workload}|reason={reason}");
}

fn ratio(hits: u64, misses: u64) -> Option<f64> {
    let total = hits + misses;
    if total == 0 {
        None
    } else {
        Some(hits as f64 / total as f64)
    }
}

// ---------------------------------------------------------------------------
// (A) Physical local SSD
// ---------------------------------------------------------------------------

fn read_chunks(path: &Path, chunk: usize, expected_total: u64) -> Result<(Vec<f64>, u64), String> {
    let mut file = File::open(path).map_err(|e| e.to_string())?;
    let mut buf = vec![0u8; chunk];
    let mut lat = Vec::new();
    let mut total = 0u64;
    loop {
        let t = Instant::now();
        match file.read_exact(&mut buf) {
            Ok(()) => {
                lat.push(t.elapsed().as_secs_f64() * 1e6);
                total += chunk as u64;
            }
            Err(e) if e.kind() == std::io::ErrorKind::UnexpectedEof => break,
            Err(e) => return Err(e.to_string()),
        }
    }
    if expected_total != 0 && total != expected_total {
        return Err(format!("read {total} of {expected_total} bytes"));
    }
    Ok((lat, total))
}

fn run_ssd(root: &Path) -> Result<(), String> {
    let seq_path = root.join("seq32.bin");
    let seq_data = make_data(32 * 1024 * 1024, 0);
    let chunk = 1024 * 1024;

    // Sequential write (32 MiB, buffered).
    {
        let mut lat = Vec::new();
        let w = Window::start();
        let mut file = File::create(&seq_path).map_err(|e| e.to_string())?;
        for c in seq_data.chunks(chunk) {
            let t = Instant::now();
            file.write_all(c).map_err(|e| e.to_string())?;
            lat.push(t.elapsed().as_secs_f64() * 1e6);
        }
        emit(
            "ssd_ntfs",
            "seq_write_32mib",
            seq_data.len() as u64,
            (seq_data.len() / chunk) as u64,
            &mut lat,
            w,
            0,
            0,
            None,
            "buffered NTFS write, no per-op fsync",
        );
        let w = Window::start();
        let t = Instant::now();
        file.sync_all().map_err(|e| e.to_string())?;
        let flush_us = t.elapsed().as_secs_f64() * 1e6;
        emit(
            "ssd_ntfs",
            "seq_write_32mib_flush",
            0,
            1,
            &mut [flush_us],
            w,
            0,
            0,
            None,
            "FlushFileBuffers only for the 32 MiB file",
        );
    }

    // Sequential read (32 MiB).
    {
        let w = Window::start();
        let (mut lat, total) = read_chunks(&seq_path, chunk, seq_data.len() as u64)?;
        emit(
            "ssd_ntfs",
            "seq_read_32mib",
            total,
            total / chunk as u64,
            &mut lat,
            w,
            0,
            0,
            None,
            "1 MiB read_exact chunks from the OS page cache/NTFS",
        );
    }

    // Uncached read (FILE_FLAG_NO_BUFFERING), 4096-aligned buffers.
    {
        let mut lat = Vec::new();
        let w = Window::start();
        let res: Result<(), String> = (|| {
            let mut file = OpenOptions::new()
                .read(true)
                .custom_flags(0x2000_0000) // FILE_FLAG_NO_BUFFERING
                .open(&seq_path)
                .map_err(|e| e.to_string())?;
            let layout = Layout::from_size_align(chunk, 4096).map_err(|e| e.to_string())?;
            let ptr = unsafe { alloc(layout) };
            if ptr.is_null() {
                return Err("aligned alloc failed".to_string());
            }
            let mut total = 0usize;
            while total < seq_data.len() {
                let buf = unsafe { std::slice::from_raw_parts_mut(ptr, chunk) };
                let t = Instant::now();
                if let Err(e) = file.read_exact(buf) {
                    unsafe { dealloc(ptr, layout) };
                    return Err(e.to_string());
                }
                lat.push(t.elapsed().as_secs_f64() * 1e6);
                total += chunk;
            }
            unsafe { dealloc(ptr, layout) };
            Ok(())
        })();
        match res {
            Ok(()) => emit(
                "ssd_ntfs",
                "seq_read_32mib_nobuffering",
                seq_data.len() as u64,
                (seq_data.len() / chunk) as u64,
                &mut lat,
                w,
                0,
                0,
                None,
                "FILE_FLAG_NO_BUFFERING with 4096-aligned 1 MiB buffers",
            ),
            Err(e) => not_tested("ssd_ntfs", "seq_read_32mib_nobuffering", &e),
        }
    }

    // 4 KiB random read x1000 over 8 MiB.
    {
        let path = root.join("rand8.bin");
        let data = make_data(8 * 1024 * 1024, 11);
        std::fs::write(&path, &data).map_err(|e| e.to_string())?;
        let mut file = File::open(&path).map_err(|e| e.to_string())?;
        let mut buf = vec![0u8; KIB4];
        let mut rng = Lcg(0x853c_49e6_748f_ea9b);
        let mut lat = Vec::new();
        let mut bad = 0usize;
        let w = Window::start();
        for _ in 0..1000 {
            let off = rng.below((data.len() / KIB4) as u64) * KIB4 as u64;
            let t = Instant::now();
            let r = file
                .seek(SeekFrom::Start(off))
                .and_then(|_| file.read_exact(&mut buf));
            lat.push(t.elapsed().as_secs_f64() * 1e6);
            match r {
                Ok(()) if buf[..] == data[off as usize..off as usize + KIB4] => {}
                _ => bad += 1,
            }
        }
        emit(
            "ssd_ntfs",
            "rand_read_4kib_1000",
            1000 * KIB4 as u64,
            1000,
            &mut lat,
            w,
            0,
            0,
            None,
            &format!("8 MiB file, mismatches={bad}"),
        );
    }

    // 4 KiB random write x1000 over 8 MiB (buffered, no fsync).
    {
        let path = root.join("randw8.bin");
        std::fs::write(&path, make_data(8 * 1024 * 1024, 23)).map_err(|e| e.to_string())?;
        let mut file = OpenOptions::new()
            .read(true)
            .write(true)
            .open(&path)
            .map_err(|e| e.to_string())?;
        let mut rng = Lcg(0x1234_5678_9abc_def0);
        let mut lat = Vec::new();
        let w = Window::start();
        for i in 0..1000u64 {
            let off = rng.below(2048) * KIB4 as u64;
            let data = vec![(i % 251) as u8; KIB4];
            let t = Instant::now();
            file.seek(SeekFrom::Start(off))
                .and_then(|_| file.write_all(&data))
                .map_err(|e| e.to_string())?;
            lat.push(t.elapsed().as_secs_f64() * 1e6);
        }
        emit(
            "ssd_ntfs",
            "rand_write_4kib_1000",
            1000 * KIB4 as u64,
            1000,
            &mut lat,
            w,
            0,
            0,
            None,
            "buffered NTFS write, no per-op fsync",
        );
    }

    // 64 KiB random read x500 over 16 MiB.
    {
        let path = root.join("rand16.bin");
        let data = make_data(16 * 1024 * 1024, 37);
        std::fs::write(&path, &data).map_err(|e| e.to_string())?;
        let mut file = File::open(&path).map_err(|e| e.to_string())?;
        let mut buf = vec![0u8; KIB64];
        let mut rng = Lcg(0xda3e_39cb_94b9_5bdb);
        let mut lat = Vec::new();
        let mut bad = 0usize;
        let w = Window::start();
        for _ in 0..500 {
            let off = rng.below((data.len() / KIB64) as u64) * KIB64 as u64;
            let t = Instant::now();
            let r = file
                .seek(SeekFrom::Start(off))
                .and_then(|_| file.read_exact(&mut buf));
            lat.push(t.elapsed().as_secs_f64() * 1e6);
            match r {
                Ok(()) if buf[..] == data[off as usize..off as usize + KIB64] => {}
                _ => bad += 1,
            }
        }
        emit(
            "ssd_ntfs",
            "rand_read_64kib_500",
            500 * KIB64 as u64,
            500,
            &mut lat,
            w,
            0,
            0,
            None,
            &format!("16 MiB file, mismatches={bad}"),
        );
    }

    // Large file transfer: 32 MiB write + fsync then 32 MiB read.
    {
        let path = root.join("large32.bin");
        let data = make_data(32 * 1024 * 1024, 53);
        let mut lat = Vec::new();
        let w = Window::start();
        let mut file = File::create(&path).map_err(|e| e.to_string())?;
        for c in data.chunks(chunk) {
            let t = Instant::now();
            file.write_all(c).map_err(|e| e.to_string())?;
            lat.push(t.elapsed().as_secs_f64() * 1e6);
        }
        file.sync_all().map_err(|e| e.to_string())?;
        drop(file);
        let (mut rlat, _) = read_chunks(&path, chunk, data.len() as u64)?;
        lat.append(&mut rlat);
        emit(
            "ssd_ntfs",
            "large_transfer_32mib_wr_rd",
            (data.len() * 2) as u64,
            64,
            &mut lat,
            w,
            0,
            0,
            None,
            "32 MiB write+fsync followed by 32 MiB read; latencies are 1 MiB ops",
        );
    }

    // Small files: 200 x 8 KiB create + read.
    {
        let dir = root.join("small");
        std::fs::create_dir_all(&dir).map_err(|e| e.to_string())?;
        let mut lat = Vec::new();
        let w = Window::start();
        for i in 0..200usize {
            let path = dir.join(format!("f{i}.bin"));
            let data = make_data(8192, i * 8192);
            let t = Instant::now();
            std::fs::write(&path, &data).map_err(|e| e.to_string())?;
            lat.push(t.elapsed().as_secs_f64() * 1e6);
        }
        let mut buf = vec![0u8; 8192];
        for i in 0..200usize {
            let path = dir.join(format!("f{i}.bin"));
            let t = Instant::now();
            let mut f = File::open(&path).map_err(|e| e.to_string())?;
            f.read_exact(&mut buf).map_err(|e| e.to_string())?;
            lat.push(t.elapsed().as_secs_f64() * 1e6);
        }
        emit(
            "ssd_ntfs",
            "small_files_200x8kib_create_read",
            200 * 8192,
            400,
            &mut lat,
            w,
            0,
            0,
            None,
            "200 files, one 8 KiB write then one 8 KiB read each",
        );
    }

    // Concurrent reads: 4 threads x 500 x 4 KiB over 8 MiB.
    {
        let path = root.join("rand8.bin");
        let lat = Arc::new(Mutex::new(Vec::<f64>::new()));
        let errors = Arc::new(AtomicU64::new(0));
        let w = Window::start();
        let mut handles = Vec::new();
        for t in 0..4u64 {
            let path = path.clone();
            let lat = lat.clone();
            let errors = errors.clone();
            handles.push(std::thread::spawn(move || {
                let mut file = match File::open(&path) {
                    Ok(f) => f,
                    Err(_) => {
                        errors.fetch_add(500, Ordering::Relaxed);
                        return;
                    }
                };
                let mut buf = vec![0u8; KIB4];
                let mut rng = Lcg(0x9e37_79b9_7f4a_7c15 ^ t.wrapping_mul(0x2545_f491));
                for _ in 0..500 {
                    let off = rng.below(2048) * KIB4 as u64;
                    let start = Instant::now();
                    let r = file
                        .seek(SeekFrom::Start(off))
                        .and_then(|_| file.read_exact(&mut buf));
                    lat.lock()
                        .unwrap()
                        .push(start.elapsed().as_secs_f64() * 1e6);
                    if r.is_err() {
                        errors.fetch_add(1, Ordering::Relaxed);
                    }
                }
            }));
        }
        for h in handles {
            let _ = h.join();
        }
        let mut lat = Arc::try_unwrap(lat).unwrap().into_inner().unwrap();
        emit(
            "ssd_ntfs",
            "concurrent_reads_4x500x4kib",
            2000 * KIB4 as u64,
            2000,
            &mut lat,
            w,
            0,
            0,
            None,
            &format!(
                "4 threads, 8 MiB shared file, errors={}",
                errors.load(Ordering::Relaxed)
            ),
        );
    }

    // Concurrent writes: 4 threads x 8 MiB distinct files (+ fsync each).
    {
        let lat = Arc::new(Mutex::new(Vec::<f64>::new()));
        let errors = Arc::new(AtomicU64::new(0));
        let w = Window::start();
        let mut handles = Vec::new();
        for t in 0..4usize {
            let path = root.join(format!("conc_w{t}.bin"));
            let lat = lat.clone();
            let errors = errors.clone();
            handles.push(std::thread::spawn(move || {
                let data = make_data(8 * 1024 * 1024, t * 8 * 1024 * 1024);
                let mut file = match File::create(&path) {
                    Ok(f) => f,
                    Err(_) => {
                        errors.fetch_add(8, Ordering::Relaxed);
                        return;
                    }
                };
                for c in data.chunks(chunk) {
                    let start = Instant::now();
                    if let Err(e) = file.write_all(c) {
                        let _ = e;
                        errors.fetch_add(1, Ordering::Relaxed);
                        continue;
                    }
                    lat.lock()
                        .unwrap()
                        .push(start.elapsed().as_secs_f64() * 1e6);
                }
                if file.sync_all().is_err() {
                    errors.fetch_add(1, Ordering::Relaxed);
                }
            }));
        }
        for h in handles {
            let _ = h.join();
        }
        let mut lat = Arc::try_unwrap(lat).unwrap().into_inner().unwrap();
        emit(
            "ssd_ntfs",
            "concurrent_writes_4x8mib",
            32 * 1024 * 1024,
            32,
            &mut lat,
            w,
            0,
            0,
            None,
            &format!(
                "4 threads x 8 MiB distinct files, each fsynced, errors={}",
                errors.load(Ordering::Relaxed)
            ),
        );
    }

    Ok(())
}

// ---------------------------------------------------------------------------
// (B/C) Mounted CFAPI + HybridCache
// ---------------------------------------------------------------------------

struct MemSource {
    files: Mutex<HashMap<String, Arc<Vec<u8>>>>,
    cache: Arc<HybridCacheManager>,
    fetch_calls: AtomicU64,
    fetch_bytes: AtomicU64,
    cache_hits: AtomicU64,
    cache_misses: AtomicU64,
}

impl MemSource {
    fn new(cache: Arc<HybridCacheManager>) -> MemSource {
        MemSource {
            files: Mutex::new(HashMap::new()),
            cache,
            fetch_calls: AtomicU64::new(0),
            fetch_bytes: AtomicU64::new(0),
            cache_hits: AtomicU64::new(0),
            cache_misses: AtomicU64::new(0),
        }
    }

    fn add(&self, id: &str, data: Vec<u8>) {
        self.files
            .lock()
            .unwrap()
            .insert(id.to_string(), Arc::new(data));
    }

    fn snapshot(&self) -> (u64, u64, u64, u64) {
        (
            self.fetch_calls.load(Ordering::Relaxed),
            self.fetch_bytes.load(Ordering::Relaxed),
            self.cache_hits.load(Ordering::Relaxed),
            self.cache_misses.load(Ordering::Relaxed),
        )
    }
}

impl PlaceholderDataSource for MemSource {
    fn fetch_range(
        &self,
        identity: &FileIdentity,
        offset: i64,
        length: i64,
    ) -> SoraResult<Vec<u8>> {
        self.fetch_calls.fetch_add(1, Ordering::Relaxed);
        let len = length.max(0) as usize;
        if len == 0 {
            return Ok(Vec::new());
        }
        let off = offset.max(0) as u64;
        let file = self
            .files
            .lock()
            .unwrap()
            .get(&identity.file_id)
            .cloned()
            .ok_or_else(|| SoraError::NotFound(identity.file_id.clone()))?;

        if let Some(bytes) = self
            .cache
            .try_read_range(ACCOUNT, &identity.file_id, off, len)
            .map_err(|e| SoraError::Internal(e.to_string()))?
        {
            self.cache_hits.fetch_add(1, Ordering::Relaxed);
            self.fetch_bytes
                .fetch_add(bytes.len() as u64, Ordering::Relaxed);
            return Ok(bytes);
        }

        self.cache_misses.fetch_add(1, Ordering::Relaxed);
        // Populate the whole 4 MiB cache block (models block-granular cloud
        // fetch) then serve the requested sub-range from the cache.
        let block_start = (off / CACHE_BLOCK) * CACHE_BLOCK;
        let block_end = (block_start + CACHE_BLOCK).min(file.len() as u64);
        if block_start >= block_end {
            return Ok(Vec::new());
        }
        let full = file[block_start as usize..block_end as usize].to_vec();
        self.cache
            .write_range(ACCOUNT, &identity.file_id, block_start, &full)
            .map_err(|e| SoraError::Internal(e.to_string()))?;
        self.fetch_bytes
            .fetch_add(full.len() as u64, Ordering::Relaxed);
        let out = self
            .cache
            .try_read_range(ACCOUNT, &identity.file_id, off, len)
            .map_err(|e| SoraError::Internal(e.to_string()))?
            .unwrap_or_default();
        Ok(out)
    }

    fn list_folder(
        &self,
        _folder_identity: Option<&FileIdentity>,
        _folder_path: &Path,
    ) -> SoraResult<Vec<PlaceholderItem>> {
        Ok(Vec::new())
    }
}

struct CfapiEnv {
    root: PathBuf,
    cache_root: PathBuf,
    registrar: SyncRootRegistrar,
    provider: Option<CloudFilterProvider>,
    registered: bool,
    source: Arc<MemSource>,
    placeholders: Arc<PlaceholderManager>,
    cache: Arc<HybridCacheManager>,
}

impl Drop for CfapiEnv {
    fn drop(&mut self) {
        if let Some(p) = self.provider.take() {
            p.disconnect();
            drop(p);
        }
        if self.registered {
            let _ = self.registrar.unregister_sync_root(&self.root);
        }
        drop(self.placeholders.clone());
        let _ = std::fs::remove_dir_all(&self.root);
        let _ = std::fs::remove_dir_all(&self.cache_root);
    }
}

fn cache_config(l1_bytes: u64) -> CacheConfig {
    CacheConfig {
        max_cache_bytes: 2 * 1024 * 1024 * 1024,
        max_memory_cache_bytes: l1_bytes,
        block_size_bytes: CACHE_BLOCK,
        encrypt_at_rest: false,
        min_free_disk_space_bytes: 0,
    }
}

fn setup_cfapi(root: &Path, cache_root: &Path) -> Result<CfapiEnv, String> {
    std::fs::create_dir_all(root).map_err(|e| e.to_string())?;
    let cache = Arc::new(
        HybridCacheManager::new(cache_root, cache_config(256 * 1024 * 1024), None)
            .map_err(|e| format!("HybridCacheManager: {e}"))?,
    );
    let source = Arc::new(MemSource::new(cache.clone()));
    source.add("seq32", make_data(32 * 1024 * 1024, 0));
    source.add("rand8", make_data(8 * 1024 * 1024, 11));
    source.add("rand16", make_data(16 * 1024 * 1024, 37));
    source.add("conc8", make_data(8 * 1024 * 1024, 71));
    for i in 0..200usize {
        source.add(&format!("small{i}"), make_data(8192, i * 8192));
    }

    let registrar = SyncRootRegistrar::new();
    registrar
        .register_sync_root(root)
        .map_err(|e| format!("CfRegisterSyncRoot: {e}"))?;

    let placeholders = Arc::new(PlaceholderManager::new());
    let provider = CloudFilterProvider::new(
        root.to_path_buf(),
        source.clone() as Arc<dyn PlaceholderDataSource>,
        placeholders.clone(),
        PROVIDER,
        ACCOUNT,
    );
    if let Err(e) = provider.connect() {
        let _ = registrar.unregister_sync_root(root);
        let _ = std::fs::remove_dir_all(root);
        return Err(format!("CfConnectSyncRoot: {e}"));
    }

    let env = CfapiEnv {
        root: root.to_path_buf(),
        cache_root: cache_root.to_path_buf(),
        registrar,
        provider: Some(provider),
        registered: true,
        source,
        placeholders,
        cache,
    };

    let mut items = vec![
        PlaceholderItem::file("seq32", "seq32.bin", 32 * 1024 * 1024),
        PlaceholderItem::file("rand8", "rand8.bin", 8 * 1024 * 1024),
        PlaceholderItem::file("rand16", "rand16.bin", 16 * 1024 * 1024),
        PlaceholderItem::file("conc8", "conc8.bin", 8 * 1024 * 1024),
    ];
    for i in 0..200usize {
        items.push(PlaceholderItem::file(
            format!("small{i}"),
            format!("small{i}.bin"),
            8192,
        ));
    }
    let t = Instant::now();
    let created = env
        .placeholders
        .create_placeholders(root, PROVIDER, ACCOUNT, &items)
        .map_err(|e| format!("CfCreatePlaceholders: {e}"))?;
    println!(
        "SETUP|cfapi|placeholder_create|count={created}|files={}|ms={:.3}",
        items.len(),
        t.elapsed().as_secs_f64() * 1000.0
    );
    Ok(env)
}

fn read_file_all(path: &Path, chunk: usize) -> Result<(Vec<f64>, u64, u64), String> {
    let mut file = File::open(path).map_err(|e| e.to_string())?;
    let mut buf = vec![0u8; chunk];
    let mut lat = Vec::new();
    let mut total = 0u64;
    loop {
        let t = Instant::now();
        match file.read_exact(&mut buf) {
            Ok(()) => {
                lat.push(t.elapsed().as_secs_f64() * 1e6);
                total += chunk as u64;
            }
            Err(e) if e.kind() == std::io::ErrorKind::UnexpectedEof => break,
            Err(e) => return Err(e.to_string()),
        }
    }
    Ok((lat, total, 0))
}

fn run_cfapi(root: &Path, cache_root: &Path) -> Result<(), String> {
    let env = match setup_cfapi(root, cache_root) {
        Ok(e) => e,
        Err(e) => {
            for w in [
                "seq_read_32mib",
                "rand_read_4kib_1000",
                "rand_read_64kib_500",
                "small_files_200x8kib_create_read",
                "concurrent_reads_4x500x4kib",
                "seq_write_32mib",
                "rand_write_4kib_1000",
                "large_transfer_32mib_wr_rd",
                "concurrent_writes_4x8mib",
            ] {
                not_tested("cfapi", w, &format!("CFAPI setup failed: {e}"));
            }
            return Err(e);
        }
    };
    let src = env.source.clone();
    let chunk = 1024 * 1024;

    // ---- Cold sequential read 32 MiB: first-touch hydration of a fresh
    // 0-byte placeholder through kernel FETCH_DATA -> source -> cache.
    {
        let (calls0, bytes0, hits0, miss0) = src.snapshot();
        let w = Window::start();
        let (mut lat, total, _) = read_file_all(&env.root.join("seq32.bin"), chunk)?;
        let (calls1, bytes1, hits1, miss1) = src.snapshot();
        emit(
            "cfapi_cold",
            "seq_read_32mib",
            total,
            total / chunk as u64,
            &mut lat,
            w,
            calls1 - calls0,
            bytes1 - bytes0,
            ratio(hits1 - hits0, miss1 - miss0),
            "fresh 0-byte placeholder, first-touch kernel hydration, backing=in-process deterministic source + HybridCache 4MiB blocks, net_bytes=0",
        );
    }

    // ---- Cold 4 KiB random read x1000 over 8 MiB fresh placeholder.
    {
        let path = env.root.join("rand8.bin");
        let mut file = File::open(&path).map_err(|e| e.to_string())?;
        let mut buf = vec![0u8; KIB4];
        let mut rng = Lcg(0x853c_49e6_748f_ea9b);
        let mut lat = Vec::new();
        let mut bad = 0usize;
        let (calls0, bytes0, hits0, miss0) = src.snapshot();
        let w = Window::start();
        for _ in 0..1000 {
            let off = rng.below(2048) * KIB4 as u64;
            let t = Instant::now();
            let r = file
                .seek(SeekFrom::Start(off))
                .and_then(|_| file.read_exact(&mut buf));
            lat.push(t.elapsed().as_secs_f64() * 1e6);
            if r.is_err() {
                bad += 1;
            }
        }
        let (calls1, bytes1, hits1, miss1) = src.snapshot();
        emit(
            "cfapi_cold",
            "rand_read_4kib_1000",
            1000 * KIB4 as u64,
            1000,
            &mut lat,
            w,
            calls1 - calls0,
            bytes1 - bytes0,
            ratio(hits1 - hits0, miss1 - miss0),
            &format!(
                "8 MiB fresh placeholder, errors={bad}, first touch hydrates 4 MiB cache blocks"
            ),
        );
    }

    // ---- Cold 64 KiB random read x500 over 16 MiB fresh placeholder.
    {
        let path = env.root.join("rand16.bin");
        let mut file = File::open(&path).map_err(|e| e.to_string())?;
        let mut buf = vec![0u8; KIB64];
        let mut rng = Lcg(0xda3e_39cb_94b9_5bdb);
        let mut lat = Vec::new();
        let mut bad = 0usize;
        let (calls0, bytes0, hits0, miss0) = src.snapshot();
        let w = Window::start();
        for _ in 0..500 {
            let off = rng.below((16 * 1024 * 1024 / KIB64) as u64) * KIB64 as u64;
            let t = Instant::now();
            let r = file
                .seek(SeekFrom::Start(off))
                .and_then(|_| file.read_exact(&mut buf));
            lat.push(t.elapsed().as_secs_f64() * 1e6);
            if r.is_err() {
                bad += 1;
            }
        }
        let (calls1, bytes1, hits1, miss1) = src.snapshot();
        emit(
            "cfapi_cold",
            "rand_read_64kib_500",
            500 * KIB64 as u64,
            500,
            &mut lat,
            w,
            calls1 - calls0,
            bytes1 - bytes0,
            ratio(hits1 - hits0, miss1 - miss0),
            &format!("16 MiB fresh placeholder, errors={bad}"),
        );
    }

    // ---- Cold small files: 200 x 8 KiB placeholder first reads.
    {
        let mut lat = Vec::new();
        let mut buf = vec![0u8; 8192];
        let (calls0, bytes0, hits0, miss0) = src.snapshot();
        let w = Window::start();
        for i in 0..200usize {
            let path = env.root.join(format!("small{i}.bin"));
            let t = Instant::now();
            let mut f = File::open(&path).map_err(|e| e.to_string())?;
            f.read_exact(&mut buf).map_err(|e| e.to_string())?;
            lat.push(t.elapsed().as_secs_f64() * 1e6);
        }
        let (calls1, bytes1, hits1, miss1) = src.snapshot();
        emit(
            "cfapi_cold",
            "small_files_200x8kib_create_read",
            200 * 8192,
            200,
            &mut lat,
            w,
            calls1 - calls0,
            bytes1 - bytes0,
            ratio(hits1 - hits0, miss1 - miss0),
            "placeholder creation measured separately in SETUP line; 200 first-touch 8 KiB reads",
        );
    }

    // ---- Warm sequential read (fully hydrated 32 MiB placeholder).
    {
        let (calls0, bytes0, hits0, miss0) = src.snapshot();
        let w = Window::start();
        let (mut lat, total, _) = read_file_all(&env.root.join("seq32.bin"), chunk)?;
        let (calls1, bytes1, hits1, miss1) = src.snapshot();
        emit(
            "cfapi_warm",
            "seq_read_32mib",
            total,
            total / chunk as u64,
            &mut lat,
            w,
            calls1 - calls0,
            bytes1 - bytes0,
            ratio(hits1 - hits0, miss1 - miss0),
            "fully hydrated placeholder re-read; expect 0 fetch_range callbacks",
        );
    }

    // Pre-hydrate rand8 fully, then warm 4 KiB random reads (0 fetches).
    {
        let (_, _, _) = read_file_all(&env.root.join("rand8.bin"), chunk)?;
        let mut file = File::open(env.root.join("rand8.bin")).map_err(|e| e.to_string())?;
        let mut buf = vec![0u8; KIB4];
        let mut rng = Lcg(0x853c_49e6_748f_ea9b);
        let mut lat = Vec::new();
        let mut bad = 0usize;
        let (calls0, bytes0, hits0, miss0) = src.snapshot();
        let w = Window::start();
        for _ in 0..1000 {
            let off = rng.below(2048) * KIB4 as u64;
            let t = Instant::now();
            let r = file
                .seek(SeekFrom::Start(off))
                .and_then(|_| file.read_exact(&mut buf));
            lat.push(t.elapsed().as_secs_f64() * 1e6);
            if r.is_err() {
                bad += 1;
            }
        }
        let (calls1, bytes1, hits1, miss1) = src.snapshot();
        emit(
            "cfapi_warm",
            "rand_read_4kib_1000",
            1000 * KIB4 as u64,
            1000,
            &mut lat,
            w,
            calls1 - calls0,
            bytes1 - bytes0,
            ratio(hits1 - hits0, miss1 - miss0),
            &format!("hydrated 8 MiB placeholder, errors={bad}, fetch callbacks must be 0"),
        );
    }

    // Pre-hydrate rand16 fully, then warm 64 KiB random reads.
    {
        let (_, _, _) = read_file_all(&env.root.join("rand16.bin"), chunk)?;
        let mut file = File::open(env.root.join("rand16.bin")).map_err(|e| e.to_string())?;
        let mut buf = vec![0u8; KIB64];
        let mut rng = Lcg(0xda3e_39cb_94b9_5bdb);
        let mut lat = Vec::new();
        let mut bad = 0usize;
        let (calls0, bytes0, hits0, miss0) = src.snapshot();
        let w = Window::start();
        for _ in 0..500 {
            let off = rng.below((16 * 1024 * 1024 / KIB64) as u64) * KIB64 as u64;
            let t = Instant::now();
            let r = file
                .seek(SeekFrom::Start(off))
                .and_then(|_| file.read_exact(&mut buf));
            lat.push(t.elapsed().as_secs_f64() * 1e6);
            if r.is_err() {
                bad += 1;
            }
        }
        let (calls1, bytes1, hits1, miss1) = src.snapshot();
        emit(
            "cfapi_warm",
            "rand_read_64kib_500",
            500 * KIB64 as u64,
            500,
            &mut lat,
            w,
            calls1 - calls0,
            bytes1 - bytes0,
            ratio(hits1 - hits0, miss1 - miss0),
            &format!("hydrated 16 MiB placeholder, errors={bad}"),
        );
    }

    // Warm small files (already hydrated by the cold pass).
    {
        let mut lat = Vec::new();
        let mut buf = vec![0u8; 8192];
        let (calls0, bytes0, hits0, miss0) = src.snapshot();
        let w = Window::start();
        for i in 0..200usize {
            let path = env.root.join(format!("small{i}.bin"));
            let t = Instant::now();
            let mut f = File::open(&path).map_err(|e| e.to_string())?;
            f.read_exact(&mut buf).map_err(|e| e.to_string())?;
            lat.push(t.elapsed().as_secs_f64() * 1e6);
        }
        let (calls1, bytes1, hits1, miss1) = src.snapshot();
        emit(
            "cfapi_warm",
            "small_files_200x8kib_create_read",
            200 * 8192,
            200,
            &mut lat,
            w,
            calls1 - calls0,
            bytes1 - bytes0,
            ratio(hits1 - hits0, miss1 - miss0),
            "200 hydrated 8 KiB placeholder re-reads",
        );
    }

    // Warm concurrent reads: 4 x 500 x 4 KiB over a hydrated 8 MiB placeholder.
    {
        let (_, _, _) = read_file_all(&env.root.join("conc8.bin"), chunk)?;
        let (calls0, bytes0, hits0, miss0) = src.snapshot();
        let lat = Arc::new(Mutex::new(Vec::<f64>::new()));
        let errors = Arc::new(AtomicU64::new(0));
        let w = Window::start();
        let mut handles = Vec::new();
        for t in 0..4u64 {
            let path = env.root.join("conc8.bin");
            let lat = lat.clone();
            let errors = errors.clone();
            handles.push(std::thread::spawn(move || {
                let mut file = match File::open(&path) {
                    Ok(f) => f,
                    Err(_) => {
                        errors.fetch_add(500, Ordering::Relaxed);
                        return;
                    }
                };
                let mut buf = vec![0u8; KIB4];
                let mut rng = Lcg(0x9e37_79b9_7f4a_7c15 ^ t.wrapping_mul(0x2545_f491));
                for _ in 0..500 {
                    let off = rng.below(2048) * KIB4 as u64;
                    let start = Instant::now();
                    let r = file
                        .seek(SeekFrom::Start(off))
                        .and_then(|_| file.read_exact(&mut buf));
                    lat.lock()
                        .unwrap()
                        .push(start.elapsed().as_secs_f64() * 1e6);
                    if r.is_err() {
                        errors.fetch_add(1, Ordering::Relaxed);
                    }
                }
            }));
        }
        for h in handles {
            let _ = h.join();
        }
        let (calls1, bytes1, hits1, miss1) = src.snapshot();
        let mut lat = Arc::try_unwrap(lat).unwrap().into_inner().unwrap();
        emit(
            "cfapi_warm",
            "concurrent_reads_4x500x4kib",
            2000 * KIB4 as u64,
            2000,
            &mut lat,
            w,
            calls1 - calls0,
            bytes1 - bytes0,
            ratio(hits1 - hits0, miss1 - miss0),
            &format!(
                "hydrated 8 MiB placeholder, 4 threads, errors={}",
                errors.load(Ordering::Relaxed)
            ),
        );
    }

    // Writes through CFAPI are not a cloud path here: the provider registers
    // FETCH/notify callbacks only, so writes land on the hydrated NTFS file.
    for w in [
        "seq_write_32mib",
        "rand_write_4kib_1000",
        "large_transfer_32mib_wr_rd",
        "concurrent_writes_4x8mib",
    ] {
        not_tested(
            "cfapi",
            w,
            "provider registers no modify/upload callback; writes would measure plain NTFS, not a cloud path",
        );
    }
    not_tested(
        "cfapi_cold",
        "concurrent_reads_4x500x4kib",
        "cold concurrent hydration not measured to avoid kernel serialization stalls; warm concurrent reads measured instead",
    );

    // HybridCache warm L1 (32 MiB fits in the 256 MiB L1) via the same source path.
    {
        let (calls0, bytes0, hits0, miss0) = src.snapshot();
        let w = Window::start();
        let mut lat = Vec::new();
        let mut total = 0u64;
        let mut off = 0u64;
        while off < 32 * 1024 * 1024 {
            let t = Instant::now();
            let got = env
                .cache
                .try_read_range(ACCOUNT, "seq32", off, chunk)
                .map_err(|e| e.to_string())?
                .ok_or_else(|| "cache miss during warm L1 read".to_string())?;
            lat.push(t.elapsed().as_secs_f64() * 1e6);
            total += got.len() as u64;
            off += chunk as u64;
        }
        let (calls1, bytes1, hits1, miss1) = src.snapshot();
        emit(
            "cfapi_hybridcache_warm",
            "seq_read_32mib_l1",
            total,
            32,
            &mut lat,
            w,
            calls1 - calls0,
            bytes1 - bytes0,
            ratio(hits1 - hits0, miss1 - miss0),
            "direct HybridCache L1 reads (32 MiB < 256 MiB L1), 0 source fetches",
        );
    }

    // HybridCache warm L2: reopen the same CAS root with a 64 KiB L1 so the
    // 4 MiB blocks cannot be promoted and every read must hit the L2 CAS.
    {
        let cache_l2 = HybridCacheManager::new(cache_root, cache_config(64 * 1024), None)
            .map_err(|e| e.to_string())?;
        let mut rng = Lcg(0x243f_6a88_85a3_08d3);
        let mut lat = Vec::new();
        let mut hits = 0u64;
        let mut misses = 0u64;
        let w = Window::start();
        for _ in 0..1000 {
            let off = rng.below((32 * 1024 * 1024 / KIB4) as u64) * KIB4 as u64;
            let t = Instant::now();
            let got = cache_l2
                .try_read_range(ACCOUNT, "seq32", off, KIB4)
                .map_err(|e| e.to_string())?;
            lat.push(t.elapsed().as_secs_f64() * 1e6);
            match got {
                Some(b) if b.len() == KIB4 => {}
                _ => misses += 1,
            }
        }
        hits += cache_l2.l2_hits();
        misses += cache_l2.l2_misses();
        emit(
            "cfapi_hybridcache_warm",
            "rand_read_4kib_1000_l2",
            1000 * KIB4 as u64,
            1000,
            &mut lat,
            w,
            0,
            0,
            ratio(hits, misses),
            "reopened cache with 64 KiB L1 (no promotion): L2 CAS reads, 0 source fetches",
        );
    }

    drop(env);
    Ok(())
}

// ---------------------------------------------------------------------------
// Entry point
// ---------------------------------------------------------------------------

fn run() -> Result<(), String> {
    let cores = std::thread::available_parallelism()
        .map(|n| n.get())
        .unwrap_or(1);
    let pid = std::process::id();
    println!(
        "BENCH_START|cores={cores}|pid={pid}|temp={}",
        std::env::temp_dir().display()
    );

    let ssd_root = std::env::temp_dir().join(format!("sora-bench-stage3a-ssd-{pid}"));
    let cfapi_root = std::env::temp_dir().join(format!("sora-bench-stage3a-cfapi-{pid}"));
    let cache_root = std::env::temp_dir().join(format!("sora-bench-stage3a-cache-{pid}"));
    for p in [&ssd_root, &cfapi_root, &cache_root] {
        let _ = std::fs::remove_dir_all(p);
        std::fs::create_dir_all(p).map_err(|e| e.to_string())?;
    }
    println!(
        "BENCH_ROOT|ssd={}|cfapi={}|cache={}",
        ssd_root.display(),
        cfapi_root.display(),
        cache_root.display()
    );

    run_ssd(&ssd_root)?;

    if let Err(e) = run_cfapi(&cfapi_root, &cache_root) {
        println!("CFAPI_SECTION_ERROR|{e}");
    }

    let _ = std::fs::remove_dir_all(&ssd_root);
    let _ = std::fs::remove_dir_all(&cfapi_root);
    let _ = std::fs::remove_dir_all(&cache_root);
    let leftovers: Vec<String> = [&ssd_root, &cfapi_root, &cache_root]
        .iter()
        .filter(|p| p.exists())
        .map(|p| p.display().to_string())
        .collect();
    println!(
        "CLEANUP|ssd_left={}|cfapi_left={}|cache_left={}|remaining={}",
        ssd_root.exists(),
        cfapi_root.exists(),
        cache_root.exists(),
        leftovers.len()
    );
    println!("BENCH_DONE");
    Ok(())
}

fn main() {
    if let Err(e) = run() {
        eprintln!("BENCH ERROR: {e}");
        std::process::exit(1);
    }
}
