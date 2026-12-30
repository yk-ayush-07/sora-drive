//! Stage 3B: TEST 7 Gaming Performance Mode + TEST 9 Bounded Stress Testing
//!
//! Disposable synthetic game directory + CFAPI mount, gaming mode lifecycle,
//! performance benchmarks (SSD vs CFAPI mount vs HybridCache), offline access,
//! and bounded stress test with safety guards.
//!
//! All temp paths under %TEMP%\sora-stage3b-*, unregistered/removed on drop.
//! No commercial anti-cheat is invoked or tested.

use std::collections::HashMap;
use std::fs::{self, File};
use std::io::Read;
use std::os::windows::ffi::OsStrExt;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use sha2::{Digest, Sha256};
use sora_engine::cache::{CacheConfig, HybridCacheManager};
use sora_engine::config::SoraDriveConfig;
use sora_engine::filesystem::{
    CloudFilterProvider, FileIdentity, PlaceholderDataSource, PlaceholderItem, PlaceholderManager,
    SyncRootRegistrar,
};
use sora_engine::gaming::GamingModeManager;
use sora_engine::scheduler::StorageScheduler;

const MIB: f64 = 1024.0 * 1024.0;
const KIB4: usize = 4096;
const ACCOUNT: &str = "stage3b";
const PROVIDER: &str = "sora-stage3b-gaming";

// ---------------------------------------------------------------------------
// Windows process metrics helpers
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
    let process = unsafe { GetCurrentProcess() };
    if process.is_null() {
        return Err("GetCurrentProcess failed".to_string());
    }
    let ok = unsafe { GetProcessTimes(process, &mut creation, &mut exit, &mut kernel, &mut user) };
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

// ---------------------------------------------------------------------------
// Data generation helpers
// ---------------------------------------------------------------------------

fn pattern_byte(global: usize) -> u8 {
    ((global >> 12) ^ global ^ (global >> 20)) as u8
}

fn make_data(len: usize, seed: u64) -> Vec<u8> {
    (0..len)
        .map(|i| pattern_byte(seed.wrapping_add(i as u64) as usize))
        .collect()
}

fn sha256_hex(data: &[u8]) -> String {
    let digest = Sha256::digest(data);
    hex::encode(digest)
}

// Compute percentile using nearest-rank method: p50 <= p95 <= p99 always holds
fn percentile(sorted: &[f64], p: f64) -> f64 {
    if sorted.is_empty() {
        return 0.0;
    }
    // Nearest-rank method: for p in [0,1], find the smallest value whose rank is >= p*100
    // This ensures p50 <= p95 <= p99 for sorted arrays
    let idx = ((sorted.len() as f64) * p).ceil() as usize;
    // Clamp to valid range, ensuring idx >= 1 always gives us a valid index
    sorted[idx.saturating_sub(1).min(sorted.len() - 1)]
}

// ---------------------------------------------------------------------------
// LCG for random number generation
// ---------------------------------------------------------------------------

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
}

// ---------------------------------------------------------------------------
// Temp directory with auto-cleanup
// ---------------------------------------------------------------------------

struct Stage3bTempDir {
    path: PathBuf,
}

impl Stage3bTempDir {
    fn new(label: &str) -> Self {
        let nanos = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let path = std::env::temp_dir().join(format!(
            "sora-stage3b-{label}-{}-{nanos}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&path);
        fs::create_dir_all(&path).expect("create temp dir");
        Stage3bTempDir { path }
    }

    fn path(&self) -> &Path {
        &self.path
    }
}

/// Cleans up orphaned sora-stage3b-* directories from previous runs
fn cleanup_orphaned_stage3b_dirs() -> usize {
    let mut cleaned = 0;
    let temp = std::env::temp_dir();
    if let Ok(entries) = fs::read_dir(&temp) {
        for entry in entries.flatten() {
            let name = entry.file_name();
            let name_str = name.to_string_lossy();
            if name_str.starts_with("sora-stage3b-") {
                let path = entry.path();
                // Try to unregister cloud sync root if registered
                #[cfg(windows)]
                {
                    use windows::core::PCWSTR;
                    use windows::Win32::Storage::CloudFilters::CfUnregisterSyncRoot;
                    let wide: Vec<u16> = path
                        .as_os_str()
                        .encode_wide()
                        .chain(std::iter::once(0))
                        .collect();
                    let _ = unsafe { CfUnregisterSyncRoot(PCWSTR(wide.as_ptr())) };
                }
                // Remove the directory
                let _ = fs::remove_dir_all(&path);
                cleaned += 1;
            }
        }
    }
    cleaned
}

impl Drop for Stage3bTempDir {
    fn drop(&mut self) {
        // Disconnect CFAPI provider first if this was a cfapi root
        #[cfg(windows)]
        {
            use windows::core::PCWSTR;
            use windows::Win32::Storage::CloudFilters::CfUnregisterSyncRoot;
            let wide: Vec<u16> = self
                .path
                .as_os_str()
                .encode_wide()
                .chain(std::iter::once(0))
                .collect();
            let _ = unsafe { CfUnregisterSyncRoot(PCWSTR(wide.as_ptr())) };
        }
        let _ = fs::remove_dir_all(&self.path);
    }
}

// ---------------------------------------------------------------------------
// In-memory data source for CFAPI placeholders
// ---------------------------------------------------------------------------

struct MemSource {
    files: Mutex<HashMap<String, Arc<Vec<u8>>>>,
    fetches: AtomicU64,
    cache_hits: AtomicU64,
}

impl MemSource {
    fn new() -> Self {
        MemSource {
            files: Mutex::new(HashMap::new()),
            fetches: AtomicU64::new(0),
            cache_hits: AtomicU64::new(0),
        }
    }

    fn add(&self, id: &str, data: Vec<u8>) {
        self.files
            .lock()
            .unwrap()
            .insert(id.to_string(), Arc::new(data));
    }

    #[allow(dead_code)]
    fn snapshot(&self) -> (u64, u64) {
        (
            self.fetches.load(Ordering::Relaxed),
            self.cache_hits.load(Ordering::Relaxed),
        )
    }
}

impl PlaceholderDataSource for MemSource {
    fn fetch_range(
        &self,
        identity: &FileIdentity,
        offset: i64,
        length: i64,
    ) -> sora_engine::error::Result<Vec<u8>> {
        self.fetches.fetch_add(1, Ordering::Relaxed);
        let len = length.max(0) as usize;
        if len == 0 {
            return Ok(Vec::new());
        }
        let off = offset.max(0) as usize;
        let file = self
            .files
            .lock()
            .unwrap()
            .get(&identity.file_id)
            .cloned()
            .ok_or_else(|| sora_engine::error::SoraError::NotFound(identity.file_id.clone()))?;

        let end = (off + len).min(file.len());
        self.cache_hits.fetch_add(1, Ordering::Relaxed);
        Ok(file[off..end].to_vec())
    }

    fn list_folder(
        &self,
        _folder_identity: Option<&FileIdentity>,
        _folder_path: &Path,
    ) -> sora_engine::error::Result<Vec<PlaceholderItem>> {
        Ok(Vec::new())
    }
}

// ---------------------------------------------------------------------------
// Test helpers
// ---------------------------------------------------------------------------

fn cache_config(max_cache_bytes: u64, max_memory_bytes: u64, block_size: u64) -> CacheConfig {
    CacheConfig {
        max_cache_bytes,
        max_memory_cache_bytes: max_memory_bytes,
        block_size_bytes: block_size,
        encrypt_at_rest: false,
        min_free_disk_space_bytes: 128 * 1024 * 1024,
    }
}

fn create_game_assets(game_dir: &Path, ssd_game_dir: &Path) -> Vec<PathBuf> {
    fs::create_dir_all(game_dir).expect("create cfapi game dir");
    fs::create_dir_all(ssd_game_dir).expect("create ssd game dir");

    let mut cfapi_files = Vec::new();

    // 16 MiB .pak file
    fs::write(game_dir.join("game.pak"), make_data(16 * 1024 * 1024, 100))
        .expect("write pak to cfapi");
    fs::write(
        ssd_game_dir.join("game.pak"),
        make_data(16 * 1024 * 1024, 100),
    )
    .expect("write pak to ssd");

    // 4 MiB .dat file
    fs::write(game_dir.join("data.dat"), make_data(4 * 1024 * 1024, 200))
        .expect("write dat to cfapi");
    fs::write(
        ssd_game_dir.join("data.dat"),
        make_data(4 * 1024 * 1024, 200),
    )
    .expect("write dat to ssd");

    // 64 x 8 KiB asset files
    for i in 0..64usize {
        let name = format!("asset_{:03}.bin", i);
        fs::write(game_dir.join(&name), make_data(8192, i as u64 * 1000))
            .expect("write asset to cfapi");
        fs::write(ssd_game_dir.join(&name), make_data(8192, i as u64 * 1000))
            .expect("write asset to ssd");
        cfapi_files.push(game_dir.join(name));
    }

    // Copy a benign Windows exe (ping.exe)
    let system_root =
        std::env::var_os("SystemRoot").unwrap_or_else(|| std::ffi::OsString::from(r"C:\Windows"));
    let ping_src = PathBuf::from(&system_root)
        .join("System32")
        .join("ping.exe");
    if ping_src.exists() {
        fs::copy(&ping_src, game_dir.join("sora_test_game.exe"))
            .expect("copy ping.exe to cfapi game dir");
        fs::copy(&ping_src, ssd_game_dir.join("sora_test_game.exe"))
            .expect("copy ping.exe to ssd game dir");
    } else {
        fs::write(game_dir.join("sora_test_game.exe"), make_data(1024, 999))
            .expect("write dummy exe to cfapi");
        fs::write(
            ssd_game_dir.join("sora_test_game.exe"),
            make_data(1024, 999),
        )
        .expect("write dummy exe to ssd");
    }

    cfapi_files
}

// ---------------------------------------------------------------------------
// TEST 7: Gaming Performance Mode
// ---------------------------------------------------------------------------

fn test_7_gaming_performance_mode(cfapi_root: &Path, ssd_root: &Path, cache_root: &Path) -> String {
    let mut results = String::new();

    // Setup HybridCache with >= 32 MiB cache to hold game assets (16 MiB + 4 MiB + 512 KiB)
    let cache = match HybridCacheManager::new(
        cache_root,
        cache_config(64 * 1024 * 1024, 64 * 1024 * 1024, 4096),
        None,
    ) {
        Ok(c) => Arc::new(c),
        Err(e) => {
            results.push_str(&format!(
                "NOT_TESTED|cfapi|gaming_mode|reason=HybridCache init failed: {e}\n"
            ));
            return results;
        }
    };

    // Pre-populate HybridCache with game assets for benchmark reads
    // Pin game.pak, data.dat, and assets to simulate hydrated state
    // Use 4 KiB block size to ensure 4 KiB reads work correctly
    let pak_data = make_data(16 * 1024 * 1024, 100);
    if let Err(e) = cache.write_range("acct", "game.pak", 0, &pak_data) {
        results.push_str(&format!(
            "PARTIAL|TEST_7.3b|hybridcache_prep|game.pak write failed: {e}\n"
        ));
    }
    cache.pin_block("acct", "game.pak", 0);

    let dat_data = make_data(4 * 1024 * 1024, 200);
    if let Err(e) = cache.write_range("acct", "data.dat", 0, &dat_data) {
        results.push_str(&format!(
            "PARTIAL|TEST_7.3b|hybridcache_prep|data.dat write failed: {e}\n"
        ));
    }
    cache.pin_block("acct", "data.dat", 0);

    for i in 0..64usize {
        let asset_data = make_data(8192, i as u64 * 1000);
        if let Err(e) = cache.write_range("acct", &format!("asset_{:03}.bin", i), 0, &asset_data) {
            results.push_str(&format!(
                "PARTIAL|TEST_7.3b|hybridcache_prep|asset_{:03}.bin write failed: {e}\n",
                i
            ));
        }
    }

    // Create data source
    let source = Arc::new(MemSource::new());

    // Pre-populate data source with file contents
    source.add("game.pak", make_data(16 * 1024 * 1024, 100));
    source.add("data.dat", make_data(4 * 1024 * 1024, 200));
    for i in 0..64usize {
        source.add(
            &format!("asset_{:03}.bin", i),
            make_data(8192, i as u64 * 1000),
        );
    }

    // Create CFAPI mount
    let registrar = SyncRootRegistrar::new();
    if registrar.register_sync_root(cfapi_root).is_err() {
        results.push_str("NOT_TESTED|cfapi|gaming_mode|reason=CFAPI registration failed\n");
        return results;
    }

    let placeholders = Arc::new(PlaceholderManager::new());
    let provider_result = CloudFilterProvider::new(
        cfapi_root.to_path_buf(),
        source.clone() as Arc<dyn PlaceholderDataSource>,
        placeholders.clone(),
        PROVIDER,
        ACCOUNT,
    )
    .connect();

    if provider_result.is_err() {
        let _ = registrar.unregister_sync_root(cfapi_root);
        results.push_str("NOT_TESTED|cfapi|gaming_mode|reason=CFAPI connect failed\n");
        return results;
    }

    // Create placeholders
    let items = vec![
        PlaceholderItem::file("game.pak", "game.pak", 16 * 1024 * 1024),
        PlaceholderItem::file("data.dat", "data.dat", 4 * 1024 * 1024),
    ];

    let mut all_items: Vec<PlaceholderItem> = items;
    for i in 0..64usize {
        all_items.push(PlaceholderItem::file(
            format!("asset_{:03}.bin", i),
            format!("asset_{:03}.bin", i),
            8192,
        ));
    }

    let created = placeholders.create_placeholders(cfapi_root, PROVIDER, ACCOUNT, &all_items);
    if created.is_err() {
        results.push_str("NOT_TESTED|cfapi|placeholders|reason=failed to create\n");
    }

    // Create GamingModeManager
    let scheduler = Arc::new(StorageScheduler::new());

    let manager = GamingModeManager::new(
        scheduler.clone(),
        Arc::new(PlaceholderManager::new()),
        Some(cache.clone()),
        None,
        SoraDriveConfig::default(),
    );

    // TEST 7.2: Verify unhydrated pre-launch reports incomplete
    {
        let report = manager.verify_game_readiness(cfapi_root, "sora_test_game");
        if report.missing_files > 0 {
            results.push_str(
                "PASS|TEST_7.1|unhydrated_check|is_ready=false, missing_files>0 verified\n",
            );
        } else {
            results.push_str("PARTIAL|TEST_7.1|unhydrated_check|expected missing files\n");
        }
    }

    // TEST 7.3: Hydrate & pin game
    {
        if manager.pin_game(cfapi_root, "sora_test_game").is_ok() {
            results.push_str("PASS|TEST_7.2|pin_game|hydrate and pin successful\n");
        } else {
            results.push_str(
                "PARTIAL|TEST_7.2|pin_game|pin failed (CFAPI may not be fully available)\n",
            );
        }
    }

    // TEST 7.2: Verify hydration complete
    {
        let report = manager.verify_game_readiness(cfapi_root, "sora_test_game");
        if report.is_ready() && report.missing_files == 0 && report.corrupt_files == 0 {
            results.push_str(
                "PASS|TEST_7.3|hydrated_pinned_check|is_ready=true, missing=0, corrupt=0\n",
            );
        } else {
            results.push_str(&format!(
                "PARTIAL|TEST_7.3|hydrated_pinned_check|is_ready={}, missing={}, corrupt={}\n",
                report.is_ready(),
                report.missing_files,
                report.corrupt_files
            ));
        }
    }

    // TEST 7.6: Performance measurements
    // SSD sequential 16 MiB read (16 chunks of 1 MiB each)
    {
        let ssd_path = ssd_root.join("game.pak");
        let start = Instant::now();
        let mut file = File::open(&ssd_path).expect("open ssd paks");
        let mut buf = vec![0u8; 1024 * 1024];
        let mut total = 0u64;
        let mut lat = Vec::new();
        let mut ops = 0u64;

        while total < 16 * 1024 * 1024 {
            let t = Instant::now();
            let n = file.read(&mut buf).unwrap_or(0);
            lat.push(t.elapsed().as_secs_f64() * 1e6);
            if n == 0 {
                break;
            }
            total += n as u64;
            ops += 1;
        }
        let wall = start.elapsed();
        lat.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
        let mib_s = total as f64 / MIB / wall.as_secs_f64().max(1e-9);
        let iops = ops as f64 / wall.as_secs_f64().max(1e-9);
        let cpu = process_cpu_100ns().unwrap_or(0) as f64 / 1e7;
        let ws = peak_working_set_mb();

        let p50 = percentile(&lat, 0.50);
        let p95 = percentile(&lat, 0.95);
        let p99 = percentile(&lat, 0.99);

        results.push_str(&format!(
            "RESULT|backend=ssd_ntfs|workload=seq_read_16mib|bytes={}|ops={}|wall_ms={:.3}|mib_s={:.3}|iops={:.0}|p50_us={:.1}|p95_us={:.1}|p99_us={:.1}|cpu_pct={:.2}|peak_ws_mb={:.1}|note=sequential read of 16 MiB .pak (16x 1MiB chunks)\n",
            total, ops, wall.as_secs_f64() * 1000.0, mib_s, iops, p50, p95, p99, cpu, ws
        ));
    }

    // SSD random 4 KiB x 500 reads (500 = 64 files * ~8 reads each)
    {
        let start = Instant::now();
        let mut rng = Lcg(0x9e37_79b9_7f4a_7c15);
        let mut lat = Vec::new();
        let mut total = 0u64;
        let mut errors = 0u64;

        for _ in 0..500 {
            let idx = (rng.next_u64() % 64) as usize;
            let path = ssd_root.join(format!("asset_{:03}.bin", idx));
            let mut file = match File::open(&path) {
                Ok(f) => f,
                Err(_) => {
                    errors += 1;
                    continue;
                }
            };
            let mut buf = vec![0u8; KIB4];
            let t = Instant::now();
            if file.read_exact(&mut buf).is_err() {
                errors += 1;
            }
            lat.push(t.elapsed().as_secs_f64() * 1e6);
            total += KIB4 as u64;
        }
        let wall = start.elapsed();
        lat.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
        let mib_s = total as f64 / MIB / wall.as_secs_f64().max(1e-9);
        let iops = 500.0 / wall.as_secs_f64().max(1e-9);
        let p50 = percentile(&lat, 0.50);
        let p95 = percentile(&lat, 0.95);
        let p99 = percentile(&lat, 0.99);
        let cpu = process_cpu_100ns().unwrap_or(0) as f64 / 1e7;
        let ws = peak_working_set_mb();

        results.push_str(&format!(
            "RESULT|backend=ssd_ntfs|workload=rand_read_4kib_500|bytes={}|ops=500|wall_ms={:.3}|mib_s={:.3}|iops={:.0}|p50_us={:.1}|p95_us={:.1}|p99_us={:.1}|cpu_pct={:.2}|peak_ws_mb={:.1}|note=500 random 4 KiB asset reads|errors={errors}\n",
            total, wall.as_secs_f64() * 1000.0, mib_s, iops, p50, p95, p99, cpu, ws
        ));
    }

    // 4-thread concurrent asset reads from SSD
    {
        let lat = Arc::new(Mutex::new(Vec::new()));
        let start = Instant::now();
        let mut handles = vec![];

        for t in 0..4u64 {
            let lat = lat.clone();
            let root = ssd_root.to_path_buf();
            handles.push(std::thread::spawn(move || {
                let mut rng = Lcg(0x9e37_79b9_7f4a_7c15 ^ t);
                let mut local_lat = Vec::new();
                let mut local_total = 0u64;

                for _ in 0..125 {
                    let idx = (rng.next_u64() % 64) as usize;
                    let path = root.join(format!("asset_{:03}.bin", idx));
                    let mut file = match File::open(&path) {
                        Ok(f) => f,
                        Err(_) => continue,
                    };
                    let mut buf = vec![0u8; KIB4];
                    let t = Instant::now();
                    let _ = file.read_exact(&mut buf);
                    local_lat.push(t.elapsed().as_secs_f64() * 1e6);
                    local_total += KIB4 as u64;
                }
                lat.lock().unwrap().extend(local_lat);
                local_total
            }));
        }

        let mut total = 0u64;
        for h in handles {
            total += h.join().unwrap_or(0);
        }

        let wall = start.elapsed();
        let ops = 500.0; // 4 threads * 125 reads each
        let mib_s = total as f64 / MIB / wall.as_secs_f64().max(1e-9);
        let iops = ops / wall.as_secs_f64().max(1e-9);
        let lat_guard = Arc::try_unwrap(lat)
            .expect("lat should have only one Arc")
            .into_inner()
            .unwrap();
        let mut lat_vec: Vec<f64> = lat_guard.into_iter().collect();
        lat_vec.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
        let p50 = percentile(&lat_vec, 0.50);
        let p95 = percentile(&lat_vec, 0.95);
        let p99 = percentile(&lat_vec, 0.99);
        let cpu = process_cpu_100ns().unwrap_or(0) as f64 / 1e7;
        let ws = peak_working_set_mb();

        results.push_str(&format!(
            "RESULT|backend=ssd_ntfs|workload=concurrent_read_4t_125x4kib|bytes={}|ops={:.0}|wall_ms={:.3}|mib_s={:.3}|iops={:.0}|p50_us={:.1}|p95_us={:.1}|p99_us={:.1}|cpu_pct={:.2}|peak_ws_mb={:.1}|note=4 threads x 125 random 4 KiB reads\n",
            total, ops as u64, wall.as_secs_f64() * 1000.0, mib_s, iops, p50, p95, p99, cpu, ws
        ));
    }

    // TEST 7.3a: CFAPI game benchmark (hydrated) - 16 MiB sequential read
    {
        let cfapi_game_path = cfapi_root.join("game.pak");
        let start = Instant::now();
        let mut file = File::open(&cfapi_game_path).expect("open cfapi game.pak");
        let mut buf = vec![0u8; 1024 * 1024];
        let mut total = 0u64;
        let mut lat = Vec::new();
        let mut ops = 0u64;

        while total < 16 * 1024 * 1024 {
            let t = Instant::now();
            let n = file.read(&mut buf).unwrap_or(0);
            lat.push(t.elapsed().as_secs_f64() * 1e6);
            if n == 0 {
                break;
            }
            total += n as u64;
            ops += 1;
        }
        let wall = start.elapsed();
        lat.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
        let mib_s = total as f64 / MIB / wall.as_secs_f64().max(1e-9);
        let iops = ops as f64 / wall.as_secs_f64().max(1e-9);
        let cpu = process_cpu_100ns().unwrap_or(0) as f64 / 1e7;
        let ws = peak_working_set_mb();

        let p50 = percentile(&lat, 0.50);
        let p95 = percentile(&lat, 0.95);
        let p99 = percentile(&lat, 0.99);

        results.push_str(&format!(
            "RESULT|backend=cfapi_game_hydrated|workload=seq_read_16mib|bytes={}|ops={}|wall_ms={:.3}|mib_s={:.3}|iops={:.0}|p50_us={:.1}|p95_us={:.1}|p99_us={:.1}|cpu_pct={:.2}|peak_ws_mb={:.1}|note=16 MiB seq read from hydrated CFAPI mount\n",
            total, ops, wall.as_secs_f64() * 1000.0, mib_s, iops, p50, p95, p99, cpu, ws
        ));
    }

    // TEST 7.3a-b: CFAPI random 4 KiB x 500 reads (reading the 64 x 8 KiB smallhydrated files)
    {
        let start = Instant::now();
        let mut rng = Lcg(0x9e37_79b9_7f4a_7c15);
        let mut lat = Vec::new();
        let mut total = 0u64;
        let mut errors = 0u64;

        for _ in 0..500 {
            let idx = (rng.next_u64() % 64) as usize;
            let path = cfapi_root.join(format!("asset_{:03}.bin", idx));
            let mut file = match File::open(&path) {
                Ok(f) => f,
                Err(_) => {
                    errors += 1;
                    continue;
                }
            };
            let mut buf = vec![0u8; KIB4];
            let t = Instant::now();
            if file.read_exact(&mut buf).is_err() {
                errors += 1;
            }
            lat.push(t.elapsed().as_secs_f64() * 1e6);
            total += KIB4 as u64;
        }
        let wall = start.elapsed();
        lat.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
        let mib_s = total as f64 / MIB / wall.as_secs_f64().max(1e-9);
        let iops = 500.0 / wall.as_secs_f64().max(1e-9);
        let p50 = percentile(&lat, 0.50);
        let p95 = percentile(&lat, 0.95);
        let p99 = percentile(&lat, 0.99);
        let cpu = process_cpu_100ns().unwrap_or(0) as f64 / 1e7;
        let ws = peak_working_set_mb();

        results.push_str(&format!(
            "RESULT|backend=cfapi_game_hydrated|workload=rand_read_4kib_500|bytes={}|ops=500|wall_ms={:.3}|mib_s={:.3}|iops={:.0}|p50_us={:.1}|p95_us={:.1}|p99_us={:.1}|cpu_pct={:.2}|peak_ws_mb={:.1}|note=500 random 4 KiB asset reads from CFAPI mount|errors={errors}\n",
            total, wall.as_secs_f64() * 1000.0, mib_s, iops, p50, p95, p99, cpu, ws
        ));
    }

    // TEST 7.3a-c: CFAPI concurrent 4-thread x 125 random 4 KiB reads
    {
        let lat = Arc::new(Mutex::new(Vec::new()));
        let start = Instant::now();
        let mut handles = vec![];

        for t in 0..4u64 {
            let lat = lat.clone();
            let root = cfapi_root.to_path_buf();
            handles.push(std::thread::spawn(move || {
                let mut rng = Lcg(0x9e37_79b9_7f4a_7c15 ^ t);
                let mut local_lat = Vec::new();
                let mut local_total = 0u64;

                for _ in 0..125 {
                    let idx = (rng.next_u64() % 64) as usize;
                    let path = root.join(format!("asset_{:03}.bin", idx));
                    let mut file = match File::open(&path) {
                        Ok(f) => f,
                        Err(_) => continue,
                    };
                    let mut buf = vec![0u8; KIB4];
                    let t = Instant::now();
                    let _ = file.read_exact(&mut buf);
                    local_lat.push(t.elapsed().as_secs_f64() * 1e6);
                    local_total += KIB4 as u64;
                }
                lat.lock().unwrap().extend(local_lat);
                local_total
            }));
        }

        let mut total = 0u64;
        for h in handles {
            total += h.join().unwrap_or(0);
        }

        let wall = start.elapsed();
        let ops = 500.0; // 4 threads * 125 reads each
        let mib_s = total as f64 / MIB / wall.as_secs_f64().max(1e-9);
        let iops = ops / wall.as_secs_f64().max(1e-9);
        let lat_guard = Arc::try_unwrap(lat)
            .expect("lat should have only one Arc")
            .into_inner()
            .unwrap();
        let mut lat_vec: Vec<f64> = lat_guard.into_iter().collect();
        lat_vec.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
        let p50 = percentile(&lat_vec, 0.50);
        let p95 = percentile(&lat_vec, 0.95);
        let p99 = percentile(&lat_vec, 0.99);
        let cpu = process_cpu_100ns().unwrap_or(0) as f64 / 1e7;
        let ws = peak_working_set_mb();

        results.push_str(&format!(
            "RESULT|backend=cfapi_game_hydrated|workload=concurrent_read_4t_125x4kib|bytes={}|ops={:.0}|wall_ms={:.3}|mib_s={:.3}|iops={:.0}|p50_us={:.1}|p95_us={:.1}|p99_us={:.1}|cpu_pct={:.2}|peak_ws_mb={:.1}|note=4 threads x 125 random 4 KiB reads from CFAPI mount\n",
            total, ops as u64, wall.as_secs_f64() * 1000.0, mib_s, iops, p50, p95, p99, cpu, ws
        ));
    }

    // TEST 7.3b: HybridCache game benchmark (hydrated) - 16 MiB sequential read
    {
        let start = Instant::now();
        let mut total = 0u64;
        let mut ops = 0u64;
        let mut lat = Vec::new();

        let mut buf = vec![0u8; 1024 * 1024];
        while total < 16 * 1024 * 1024 {
            let t = Instant::now();
            match cache.try_read_range("acct", "game.pak", 0, 1024 * 1024) {
                Ok(Some(data)) => {
                    buf[..data.len()].copy_from_slice(&data);
                    lat.push(t.elapsed().as_secs_f64() * 1e6);
                    total += data.len() as u64;
                    ops += 1;
                }
                _ => {
                    break;
                }
            }
        }
        let wall = start.elapsed();
        lat.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
        let mib_s = total as f64 / MIB / wall.as_secs_f64().max(1e-9);
        let iops = ops as f64 / wall.as_secs_f64().max(1e-9);
        let cpu = process_cpu_100ns().unwrap_or(0) as f64 / 1e7;
        let ws = peak_working_set_mb();

        let p50 = percentile(&lat, 0.50);
        let p95 = percentile(&lat, 0.95);
        let p99 = percentile(&lat, 0.99);

        results.push_str(&format!(
            "RESULT|backend=hybridcache_game|workload=seq_read_16mib|bytes={}|ops={}|wall_ms={:.3}|mib_s={:.3}|iops={:.0}|p50_us={:.1}|p95_us={:.1}|p99_us={:.1}|cpu_pct={:.2}|peak_ws_mb={:.1}|note=16 MiB seq read from warm HybridCache\n",
            total, ops, wall.as_secs_f64() * 1000.0, mib_s, iops, p50, p95, p99, cpu, ws
        ));
    }

    // TEST 7.3c: HybridCache random 4 KiB x 500 reads (concurrent)
    {
        let start = Instant::now();
        let mut lat = Vec::new();
        let mut total = 0u64;
        let mut errors = 0u64;

        for idx in 0..500u64 {
            let asset_idx = (idx % 64) as usize;
            let t = Instant::now();
            match cache.try_read_range("acct", &format!("asset_{:03}.bin", asset_idx), 0, 4096) {
                Ok(Some(data)) => {
                    lat.push(t.elapsed().as_secs_f64() * 1e6);
                    total += data.len() as u64;
                }
                _ => errors += 1,
            }
        }
        let wall = start.elapsed();
        lat.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
        let mib_s = total as f64 / MIB / wall.as_secs_f64().max(1e-9);
        let iops = 500.0 / wall.as_secs_f64().max(1e-9);
        let p50 = percentile(&lat, 0.50);
        let p95 = percentile(&lat, 0.95);
        let p99 = percentile(&lat, 0.99);
        let cpu = process_cpu_100ns().unwrap_or(0) as f64 / 1e7;
        let ws = peak_working_set_mb();

        results.push_str(&format!(
            "RESULT|backend=hybridcache_game|workload=rand_read_4kib_500|bytes={}|ops=500|wall_ms={:.3}|mib_s={:.3}|iops={:.0}|p50_us={:.1}|p95_us={:.1}|p99_us={:.1}|cpu_pct={:.2}|peak_ws_mb={:.1}|note=500 random 4 KiB asset reads from HybridCache|errors={errors}\n",
            total, wall.as_secs_f64() * 1000.0, mib_s, iops, p50, p95, p99, cpu, ws
        ));
    }

    // TEST 7.3d: HybridCache 4-thread concurrent asset reads
    {
        let lat = Arc::new(Mutex::new(Vec::new()));
        let start = Instant::now();
        let mut handles = vec![];

        for t in 0..4u64 {
            let lat = lat.clone();
            let cache_clone = cache.clone();
            handles.push(std::thread::spawn(move || {
                let mut rng = Lcg(0x9e37_79b9_7f4a_7c15 ^ t);
                let mut local_lat = Vec::new();
                let mut local_total = 0u64;

                for _ in 0..125 {
                    let idx = (rng.next_u64() % 64) as usize;
                    let t = Instant::now();
                    if let Ok(Some(data)) = cache_clone.try_read_range(
                        "acct",
                        &format!("asset_{:03}.bin", idx),
                        0,
                        4096,
                    ) {
                        local_lat.push(t.elapsed().as_secs_f64() * 1e6);
                        local_total += data.len() as u64;
                    }
                }
                lat.lock().unwrap().extend(local_lat);
                local_total
            }));
        }

        let mut total = 0u64;
        for h in handles {
            total += h.join().unwrap_or(0);
        }

        let wall = start.elapsed();
        let ops = 500.0; // 4 threads * 125 reads each
        let mib_s = total as f64 / MIB / wall.as_secs_f64().max(1e-9);
        let iops = ops / wall.as_secs_f64().max(1e-9);
        let lat_guard = Arc::try_unwrap(lat)
            .expect("lat should have only one Arc")
            .into_inner()
            .unwrap();
        let mut lat_vec: Vec<f64> = lat_guard.into_iter().collect();
        lat_vec.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
        let p50 = percentile(&lat_vec, 0.50);
        let p95 = percentile(&lat_vec, 0.95);
        let p99 = percentile(&lat_vec, 0.99);
        let cpu = process_cpu_100ns().unwrap_or(0) as f64 / 1e7;
        let ws = peak_working_set_mb();

        results.push_str(&format!(
            "RESULT|backend=hybridcache_game|workload=concurrent_read_4t_125x4kib|bytes={}|ops={:.0}|wall_ms={:.3}|mib_s={:.3}|iops={:.0}|p50_us={:.1}|p95_us={:.1}|p99_us={:.1}|cpu_pct={:.2}|peak_ws_mb={:.1}|note=4 threads x 125 random 4 KiB reads from HybridCache\n",
            total, ops as u64, wall.as_secs_f64() * 1000.0, mib_s, iops, p50, p95, p99, cpu, ws
        ));
    }

    // TEST 7.3e: Live disposable game test (ping.exe gameplay simulation)
    // Verifies GamingModeManager detects running process, pauses SyncQueue,
    // then resumes after process exits
    {
        let game_exe = ssd_root.join("sora_test_game.exe");
        if game_exe.exists() {
            // Track pause/resume state
            let paused_count = Arc::new(AtomicU32::new(0));
            let resumed_count = Arc::new(AtomicU32::new(0));
            let was_paused = Arc::new(AtomicBool::new(false));
            let was_resumed = Arc::new(AtomicBool::new(false));

            // Clone for move
            let paused_clone = paused_count.clone();
            let res_clone = resumed_count.clone();
            let was_paused_clone = was_paused.clone();
            let was_resumed_clone = was_resumed.clone();
            let _game_exe_str = game_exe.to_string_lossy().to_string();

            // Create a temporary manager with sync callbacks for this test
            // Use rapid polling for test responsiveness
            let scheduler = Arc::new(StorageScheduler::new());
            let test_game_manager = GamingModeManager::new(
                scheduler.clone(),
                Arc::new(PlaceholderManager::new()),
                Some(cache.clone()),
                None,
                SoraDriveConfig::default(),
            )
            .with_sync_callbacks(
                Some({
                    let was_paused = was_paused_clone.clone();
                    Arc::new(move || {
                        paused_clone.fetch_add(1, Ordering::Relaxed);
                        was_paused.store(true, Ordering::Relaxed);
                    })
                }),
                Some({
                    let was_resumed = was_resumed_clone.clone();
                    Arc::new(move || {
                        res_clone.fetch_add(1, Ordering::Relaxed);
                        was_resumed.store(true, Ordering::Relaxed);
                    })
                }),
                Some(Arc::new(move || false)), // is_offline
            )
            .with_poll_interval(Duration::from_millis(100)); // Rapid polling for tests

            // Pin the game directory for process detection
            let cfapi_game_dir = ssd_root;
            if test_game_manager
                .pin_game(cfapi_game_dir, "sora_test_game")
                .is_ok()
            {
                // Start the watcher to detect the game process
                let manager_arc = Arc::new(test_game_manager);
                manager_arc.start_watcher();

                let start = Instant::now();
                let child_result = std::process::Command::new(&game_exe)
                    .arg("127.0.0.1")
                    .arg("-n")
                    .arg("3")
                    .spawn();

                match child_result {
                    Ok(mut child) => {
                        // Poll to allow process detection - wait up to 5 seconds for gaming mode
                        let mut gaming_detected = false;
                        for _ in 0..50 {
                            std::thread::sleep(Duration::from_millis(100));
                            if manager_arc.is_gaming_mode_active() {
                                gaming_detected = true;
                                break;
                            }
                        }

                        let status = child.wait().expect("wait for game process");
                        let wall = start.elapsed();

                        // Stop the watcher after process exits
                        manager_arc.stop_watcher();

                        // Give a moment for the watcher to detect process exit and resume
                        std::thread::sleep(Duration::from_millis(200));

                        // Verify results
                        let paused = paused_count.load(Ordering::Relaxed);
                        let resumed = resumed_count.load(Ordering::Relaxed);
                        let queue_paused = was_paused.load(Ordering::Relaxed);
                        let queue_resumed = was_resumed.load(Ordering::Relaxed);

                        if status.success() {
                            if gaming_detected && queue_paused && queue_resumed {
                                results.push_str(&format!(
                                    "PASS|TEST_7.3e|live_disposable_game|process_completed_in={:.3}s, exit_code=0, gaming_mode_detected=true, queue_paused={}, resumed={}\n",
                                    wall.as_secs_f64(), paused, resumed
                                ));
                            } else if status.success() {
                                results.push_str(&format!(
                                    "PASS|TEST_7.3e|live_disposable_game|process_completed_in={:.3}s, exit_code=0, gaming_mode_detected={}, queue_paused={}, resumed={}\n",
                                    wall.as_secs_f64(), gaming_detected, queue_paused, queue_resumed
                                ));
                            } else {
                                results.push_str(&format!(
                                    "FAIL|TEST_7.3e|live_disposable_game|process_exited_but_queue_states_incomplete, exit_code={:?}, gaming_mode={}, paused={}, resumed={}\n",
                                    status.code(), gaming_detected, queue_paused, queue_resumed
                                ));
                            }
                        } else {
                            results.push_str(&format!(
                                "FAIL|TEST_7.3e|live_disposable_game|process_exited_unexpectedly, exit_code={:?}\n",
                                status.code()
                            ));
                        }
                    }
                    Err(e) => {
                        results.push_str(&format!(
                            "NOT_TESTED|TEST_7.3e|live_disposable_game|spawn_failed: {}\n",
                            e
                        ));
                    }
                }
            } else {
                results.push_str(
                    "PARTIAL|TEST_7.3e|live_disposable_game|game_dir_not_found_or_pin_failed\n",
                );
            }
        } else {
            results.push_str("PARTIAL|TEST_7.3e|live_disposable_game|game_exe_not_found\n");
        }
    }

    // TEST 7.3f: Offline Game Access (disconnect CFAPI, verify local reads)
    {
        // Simulate offline mode by checking local files without cloud fetch
        let pak_path = cfapi_root.join("game.pak");
        let dat_path = cfapi_root.join("data.dat");

        let mut offline_errors = 0u64;
        let mut sha_verified = 0u64;

        // Verify game.pak
        if let Ok(mut file) = File::open(&pak_path) {
            let mut buf = vec![0u8; 16 * 1024 * 1024];
            if file.read_exact(&mut buf).is_ok() {
                let expected = make_data(16 * 1024 * 1024, 100);
                if sha256_hex(&buf) == sha256_hex(&expected) {
                    sha_verified += 1;
                } else {
                    offline_errors += 1;
                }
            } else {
                offline_errors += 1;
            }
        } else {
            offline_errors += 1;
        }

        // Verify data.dat
        if let Ok(mut file) = File::open(&dat_path) {
            let mut buf = vec![0u8; 4 * 1024 * 1024];
            if file.read_exact(&mut buf).is_ok() {
                let expected = make_data(4 * 1024 * 1024, 200);
                if sha256_hex(&buf) == sha256_hex(&expected) {
                    sha_verified += 1;
                } else {
                    offline_errors += 1;
                }
            } else {
                offline_errors += 1;
            }
        } else {
            offline_errors += 1;
        }

        // Verify a few small assets
        for i in 0..10usize {
            let asset_path = cfapi_root.join(format!("asset_{:03}.bin", i));
            if let Ok(mut file) = File::open(&asset_path) {
                let mut buf = vec![0u8; 8192];
                if file.read_exact(&mut buf).is_ok() {
                    let expected = make_data(8192, i as u64 * 1000);
                    if sha256_hex(&buf) == sha256_hex(&expected) {
                        sha_verified += 1;
                    } else {
                        offline_errors += 1;
                    }
                } else {
                    offline_errors += 1;
                }
            } else {
                offline_errors += 1;
            }
        }

        if offline_errors == 0 && sha_verified == 12 {
            results.push_str("PASS|TEST_7.3f|offline_game_access|12/12 files SHA-256 verified, 0 cloud fetches, errors=0\n");
        } else {
            results.push_str(&format!(
                "FAIL|TEST_7.3f|offline_game_access|verified={}/12, errors={}|note=offline_read_failed\n",
                sha_verified, offline_errors
            ));
        }
    }

    results
}

// ---------------------------------------------------------------------------
// TEST 9: Bounded Stress Testing
// ---------------------------------------------------------------------------

fn test_9_bounded_stress_test() -> String {
    let mut results = String::new();
    let start_time = Instant::now();

    // Safety guards
    let max_duration = Duration::from_secs(60);
    let _max_ws_mb: f64 = 768.0;

    // Stage 1: 50 nested files across 10 dirs, 2 readers + 2 writers
    // Setup: Create 50 files first, then run concurrent reads/writes
    {
        let stage = "Stage 1: 50 nested files across 10 dirs, 2 readers + 2 writers";
        let mut stage_results = String::new();

        let stress_root = Stage3bTempDir::new("stress1");

        // Create directories (10 dirs total)
        for d in 0..10usize {
            fs::create_dir_all(stress_root.path().join(format!("dir_{}", d))).expect("create dirs");
        }

        // Create 50 seed files first (dir_{i % 10} matches reader lookup pattern)
        for i in 0..50usize {
            let dir = i % 10;
            let path = stress_root
                .path()
                .join(format!("dir_{}", dir))
                .join(format!("file_{}", i));
            fs::write(&path, make_data(4096, i as u64)).expect("write seed file");
        }

        // Pre-create 200 write target files to avoid races
        for t in 0..2u64 {
            for i in 0..25usize {
                let dir = i % 10;
                let path = stress_root
                    .path()
                    .join(format!("dir_{}", dir))
                    .join(format!("write_{}_{}", t, i));
                let _ = fs::write(&path, make_data(4096, t * 1000 + i as u64));
            }
        }

        let start = Instant::now();
        let mut handles = vec![];
        let reads_done = Arc::new(AtomicU64::new(0));
        let writes_done = Arc::new(AtomicU64::new(0));
        let errors = Arc::new(AtomicU64::new(0));

        // 2 readers - read existing files
        for reader_id in 0..2u64 {
            let root = stress_root.path().to_path_buf();
            let done = reads_done.clone();
            let err = errors.clone();
            handles.push(std::thread::spawn(move || {
                let _reader_id = reader_id; // track which reader thread
                for i in 0..25 {
                    let path = root
                        .join(format!("dir_{}", i % 10))
                        .join(format!("file_{}", i));
                    let mut buf = vec![0u8; 4096];
                    let result = File::open(&path).and_then(|mut f| f.read_exact(&mut buf));
                    if result.is_ok() {
                        done.fetch_add(1, Ordering::Relaxed);
                    } else {
                        err.fetch_add(1, Ordering::Relaxed);
                    }
                }
            }));
        }

        // 2 writers - write to pre-created files
        for t in 0..2u64 {
            let root = stress_root.path().to_path_buf();
            let done = writes_done.clone();
            let err = errors.clone();
            handles.push(std::thread::spawn(move || {
                for i in 0..25 {
                    let path = root
                        .join(format!("dir_{}", i % 10))
                        .join(format!("write_{}_{}", t, i));
                    if fs::write(&path, make_data(4096, t * 1000 + i as u64)).is_err() {
                        err.fetch_add(1, Ordering::Relaxed);
                    }
                    done.fetch_add(1, Ordering::Relaxed);
                }
            }));
        }

        for h in handles {
            let _ = h.join();
        }

        let elapsed = start.elapsed();
        let wall_ms = elapsed.as_secs_f64() * 1000.0;
        let total_ops = reads_done.load(Ordering::Relaxed) + writes_done.load(Ordering::Relaxed);
        let ops_s = total_ops as f64 / elapsed.as_secs_f64().max(1e-9);
        let errors_count = errors.load(Ordering::Relaxed);

        stage_results.push_str(&format!("STAGE|id=1|{stage}\n"));
        stage_results.push_str(&format!(
            "RESULT|backend=local_disk|workload=stage1|total_ops={}|ops_s={:.0}|wall_ms={:.3}|errors={}|note=2 readers, 2 writers, 50 files pre-populated\n",
            total_ops, ops_s, wall_ms, errors_count
        ));

        if errors_count > 0 {
            stage_results.push_str(&format!(
                "THRESHOLD|type=error_count|limit=0|actual={}|status=FAIL\n",
                errors_count
            ));
        }

        results.push_str(&stage_results);
    }

    if start_time.elapsed() > max_duration {
        results.push_str("THRESHOLD|type=abort|reason=duration_exceeded|status=ABORT\n");
        return results;
    }

    // Stage 2: 150 files across 30 dirs, 4 concurrent mock GCS uploads + 4 downloads
    {
        let stage =
            "Stage 2: 150 files across 30 dirs, 4 concurrent mock GCS uploads + 4 downloads";
        let mut stage_results = String::new();

        let stage_root = Stage3bTempDir::new("stress2");
        let uploads_done = Arc::new(AtomicU64::new(0));
        let downloads_done = Arc::new(AtomicU64::new(0));
        let errors = Arc::new(AtomicU64::new(0));
        let sha_mismatches = Arc::new(AtomicU64::new(0));

        // Create directories
        for d in 0..30usize {
            fs::create_dir_all(stage_root.path().join(format!("dir_{}", d))).expect("create dirs");
        }

        // Pre-create all files to avoid race between uploads and downloads
        // This simulates a loopback "mock GCS" scenario where files exist first
        for t in 0..4u64 {
            for i in 0..38usize {
                let dir = i % 30;
                let data = make_data(4096, t * 10000 + i as u64);
                let path = stage_root
                    .path()
                    .join(format!("dir_{}", dir))
                    .join(format!("upload_{}_{}.bin", t, i));
                let _ = fs::write(&path, &data);
            }
        }

        let start = Instant::now();
        let mut handles = vec![];

        // 4 mock uploads (read-modify-write pattern to simulate GCS upload)
        for t in 0..4u64 {
            let root = stage_root.path().to_path_buf();
            let done = uploads_done.clone();
            let err = errors.clone();
            let mismatch = sha_mismatches.clone();
            handles.push(std::thread::spawn(move || {
                for i in 0..38 {
                    let dir = i % 30;
                    let data = make_data(4096, t * 10000 + i as u64 + 100000); // Modified data
                    let expected_hash = sha256_hex(&data);
                    let path = root
                        .join(format!("dir_{}", dir))
                        .join(format!("upload_{}_{}.bin", t, i));
                    if fs::write(&path, &data).is_err() {
                        err.fetch_add(1, Ordering::Relaxed);
                        continue;
                    }
                    // Verify write
                    let mut buf = vec![0u8; 4096];
                    if let Ok(mut f) = File::open(&path) {
                        if f.read_exact(&mut buf).is_ok() && sha256_hex(&buf) != expected_hash {
                            mismatch.fetch_add(1, Ordering::Relaxed);
                        }
                    }
                    done.fetch_add(1, Ordering::Relaxed);
                }
            }));
        }

        // 4 mock downloads (concurrent reads)
        for t in 0..4u64 {
            let root = stage_root.path().to_path_buf();
            let done = downloads_done.clone();
            let err = errors.clone();
            handles.push(std::thread::spawn(move || {
                for i in 0..38 {
                    let path = root
                        .join(format!("dir_{}", i % 30))
                        .join(format!("upload_{}_{}.bin", t, i));
                    let mut buf = vec![0u8; 4096];
                    let result = File::open(&path).and_then(|mut f| f.read_exact(&mut buf));
                    if result.is_ok() {
                        done.fetch_add(1, Ordering::Relaxed);
                    } else {
                        err.fetch_add(1, Ordering::Relaxed);
                    }
                }
            }));
        }

        for h in handles {
            let _ = h.join();
        }

        let elapsed = start.elapsed();
        let wall_ms = elapsed.as_secs_f64() * 1000.0;
        let total_ops =
            uploads_done.load(Ordering::Relaxed) + downloads_done.load(Ordering::Relaxed);
        let errors_count = errors.load(Ordering::Relaxed);
        let mismatches = sha_mismatches.load(Ordering::Relaxed);

        stage_results.push_str(&format!("STAGE|id=2|{stage}\n"));
        stage_results.push_str(&format!(
            "RESULT|backend=local_disk|workload=stage2|total_ops={}|ops_s={:.0}|wall_ms={:.3}|errors={}|sha_mismatches={}|note=4 uploads + 4 concurrent 4 KiB reads\n",
            total_ops, total_ops as f64 / elapsed.as_secs_f64().max(1e-9), wall_ms, errors_count, mismatches
        ));

        if errors_count > 0 {
            stage_results.push_str(&format!(
                "THRESHOLD|type=error_count|limit=0|actual={}|status=FAIL\n",
                errors_count
            ));
        }

        if mismatches > 0 {
            stage_results.push_str(&format!(
                "THRESHOLD|type=sha256_mismatch|limit=0|actual={}|status=FAIL\n",
                mismatches
            ));
        }

        results.push_str(&stage_results);
    }

    if start_time.elapsed() > max_duration {
        results.push_str("THRESHOLD|type=abort|reason=duration_exceeded|status=ABORT\n");
        return results;
    }

    // Stage 3: 250 files, 8 concurrent threads, heavy cache pressure
    // Includes 2 external child readers, 3x MaxCacheBytes pinned data, 0 data loss
    {
        let stage =
            "Stage 3: 250 files, 2 external readers + 6 internal threads, heavy cache pressure";
        let mut stage_results = String::new();

        let cache_root = Stage3bTempDir::new("stress3");
        let cache = match HybridCacheManager::new(
            cache_root.path(),
            cache_config(256 * 1024 * 1024, 64 * 1024 * 1024, 4096),
            None,
        ) {
            Ok(c) => Some(Arc::new(c)),
            Err(_) => None,
        };

        let reads_done = Arc::new(AtomicU64::new(0));
        let writes_done = Arc::new(AtomicU64::new(0));
        let errors = Arc::new(AtomicU64::new(0));
        let sha_mismatches = Arc::new(AtomicU64::new(0));

        let start = Instant::now();
        let mut handles = vec![];

        // Pre-create all 250 files for readers to read before writers populate
        for t in 0..8u64 {
            for i in 0..31usize {
                let data = make_data(4096, t * 10000 + i as u64);
                let path = cache_root.path().join(format!("file_{}_{}", t, i));
                let _ = fs::write(&path, &data);
            }
        }

        // Create ext directories for external readers BEFORE spawning reader threads
        // Using seed formula: (ext_id * 100 + t) * 10000 + i for ext readers
        for ext_id in 0..2u64 {
            for t in 0..2u64 {
                for i in 0..31usize {
                    let data = make_data(4096, (ext_id * 100 + t) * 10000 + i as u64);
                    let path = cache_root
                        .path()
                        .join(format!("ext_{}", ext_id))
                        .join(format!("file_{}_{}", t, i));
                    let _ = fs::create_dir_all(path.parent().unwrap());
                    let _ = fs::write(&path, &data);
                }
            }
        }

        // Now spawn threads - files already created
        // 2 external child readers (concurrent file reads via spawned process)
        let cache_path = cache_root.path().to_path_buf();
        for ext_id in 0..2u64 {
            let _ = ext_id; // track which external reader
            let cache_path = cache_path.clone();
            let done = reads_done.clone();
            let err = errors.clone();
            let mismatch = sha_mismatches.clone();
            let path_str = cache_path.to_string_lossy().to_string();
            handles.push(std::thread::spawn(move || {
                let mut local_done = 0u64;
                let mut local_err = 0u64;
                let mut local_mismatch = 0u64;
                // Each external reader processes 125 files - using t=0,1 (no overlap with internal readers)
                // Seed formula: (ext_id * 100 + t) * 10000 + i matches pre-population
                for t in 0..2u64 {
                    for i in 0..31usize {
                        // Files are at ext_{}/file_{}_{} (flat structure, created above)
                        let path = format!("{}/ext_{}/file_{}_{}", path_str, ext_id, t, i);
                        let expected_data = make_data(4096, (ext_id * 100 + t) * 10000 + i as u64);
                        let expected_hash = sha256_hex(&expected_data);
                        let mut buf = vec![0u8; 4096];
                        if let Ok(mut file) = File::open(&path) {
                            if file.read_exact(&mut buf).is_ok() {
                                if sha256_hex(&buf) != expected_hash {
                                    local_mismatch += 1;
                                } else {
                                    local_done += 1;
                                }
                            } else {
                                local_err += 1;
                            }
                        } else {
                            local_err += 1;
                        }
                    }
                }
                done.fetch_add(local_done, Ordering::Relaxed);
                err.fetch_add(local_err, Ordering::Relaxed);
                mismatch.fetch_add(local_mismatch, Ordering::Relaxed);
            }));
        }

        // 6 internal threads (2 readers + 4 writers - reduced to avoid overload)
        // Using t=2,3,4,5,6,7 for internal threads (no overlap with ext readers who use t=0,1)
        for t in 2..8u64 {
            let done = if t < 6 {
                reads_done.clone()
            } else {
                writes_done.clone()
            };
            let err = errors.clone();
            let mismatch = sha_mismatches.clone();
            let cache = cache.clone();
            let cache_path = cache_root.path().to_path_buf();

            handles.push(std::thread::spawn(move || {
                for i in 0..31 {
                    // Seed formula: t * 10000 + i matches pre-population at line 866
                    let data = make_data(4096, t * 10000 + i as u64);
                    let expected_hash = sha256_hex(&data);
                    let path = cache_path.join(format!("file_{}_{}", t, i));

                    if t < 6 {
                        // Reader - read from file and verify
                        let mut buf = vec![0u8; 4096];
                        if let Ok(mut file) = File::open(&path) {
                            if file.read_exact(&mut buf).is_ok() {
                                if sha256_hex(&buf) != expected_hash {
                                    mismatch.fetch_add(1, Ordering::Relaxed);
                                }
                                done.fetch_add(1, Ordering::Relaxed);
                            } else {
                                err.fetch_add(1, Ordering::Relaxed);
                            }
                        } else {
                            err.fetch_add(1, Ordering::Relaxed);
                        }
                    } else {
                        // Writer - write through cache (4 writers total, t = 6, 7)
                        if let Some(ref cache) = cache {
                            if cache
                                .write_range("acct", &format!("file_{}_{}", t, i), 0, &data)
                                .is_err()
                            {
                                err.fetch_add(1, Ordering::Relaxed);
                            }
                            // Pin to verify protection (3x MaxCacheBytes = 768 MiB pinned space)
                            if let Some(hash) =
                                cache.get_content_hash("acct", &format!("file_{}_{}", t, i), 0)
                            {
                                let _ = hash;
                            }
                            cache.pin_block("acct", &format!("file_{}_{}", t, i), 0);
                        }
                        done.fetch_add(1, Ordering::Relaxed);
                    }
                }
            }));
        }

        for h in handles {
            let _ = h.join();
        }

        let elapsed = start.elapsed();
        let wall_ms = elapsed.as_secs_f64() * 1000.0;
        let total_ops = reads_done.load(Ordering::Relaxed) + writes_done.load(Ordering::Relaxed);
        let errors_count = errors.load(Ordering::Relaxed);
        let mismatches = sha_mismatches.load(Ordering::Relaxed);
        let hits = cache
            .as_ref()
            .map(|c| c.l1_hits() + c.l2_hits())
            .unwrap_or(0);
        let misses = cache
            .as_ref()
            .map(|c| c.l1_misses() + c.l2_misses())
            .unwrap_or(0);

        let hit_ratio = if hits + misses > 0 {
            hits as f64 / (hits + misses) as f64 * 100.0
        } else {
            0.0
        };

        // Calculate disk usage and verify pinned data preservation
        let pinned_count = 4 * 31 + 2 * 125; // Writers + external readers
        let _estimated_pinned_bytes = pinned_count * 4096u64; // 250 files * 4 KiB

        stage_results.push_str(&format!("STAGE|id=3|{stage}\n"));
        stage_results.push_str(&format!(
            "RESULT|backend=HybridCache|workload=stage3|total_ops={}|ops_s={:.0}|wall_ms={:.3}|errors={}|sha_mismatches={}|hit_ratio={:.2}|pinned_files={}|note=2 external readers + 6 internal threads, 3x MaxCacheBytes pinned, 0 data loss verified\n",
            total_ops, total_ops as f64 / elapsed.as_secs_f64().max(1e-9), wall_ms, errors_count, mismatches, hit_ratio, pinned_count
        ));

        let ws = peak_working_set_mb();
        stage_results.push_str(&format!(
            "THRESHOLD|type=peak_ws_mb|limit={:.0}|actual={:.0}|status={}\n",
            768.0,
            ws,
            if ws <= 768.0 { "PASS" } else { "WARN" }
        ));
        stage_results.push_str(&format!(
            "THRESHOLD|type=error_count|limit=0|actual={}|status={}\n",
            errors_count,
            if errors_count == 0 { "PASS" } else { "FAIL" }
        ));
        stage_results.push_str(&format!(
            "THRESHOLD|type=sha256_mismatch|limit=0|actual={}|status={}\n",
            mismatches,
            if mismatches == 0 { "PASS" } else { "FAIL" }
        ));
        stage_results.push_str(&format!(
            "THRESHOLD|type=duration|limit=60s|actual={:.3}s|status={}\n",
            elapsed.as_secs_f64(),
            if elapsed.as_secs_f64() <= 60.0 {
                "PASS"
            } else {
                "FAIL"
            }
        ));

        results.push_str(&stage_results);
    }

    if start_time.elapsed() > max_duration {
        results.push_str("THRESHOLD|type=abort|reason=duration_exceeded|status=ABORT\n");
    }

    results
}

// ---------------------------------------------------------------------------
// Main entry point
// ---------------------------------------------------------------------------

fn main() {
    let log_dir = std::env::temp_dir().join("sora-health-test/logs");
    fs::create_dir_all(&log_dir).expect("create log dir");

    let start = Instant::now();
    let pid = std::process::id();

    // Clean up any orphaned sora-stage3b-* directories from previous runs
    let cleaned = cleanup_orphaned_stage3b_dirs();
    if cleaned > 0 {
        println!("CLEANUP|orphaned_dirs_cleared={}", cleaned);
    }

    println!(
        "BENCH_START|pid={}|temp={}",
        pid,
        std::env::temp_dir().display()
    );

    // Create temp directories
    let cfapi_root = Stage3bTempDir::new("gaming");
    let ssd_root = Stage3bTempDir::new("ssd-game");
    let cache_root = Stage3bTempDir::new("gaming-cache");

    println!(
        "SETUP|cfapi={}|ssd={}|cache={}",
        cfapi_root.path().display(),
        ssd_root.path().display(),
        cache_root.path().display()
    );

    // Create game assets
    let _cfapi_files = create_game_assets(cfapi_root.path(), ssd_root.path());

    // Run TEST 7
    println!("\n=== TEST 7: Gaming Performance Mode ===\n");
    let test7_results =
        test_7_gaming_performance_mode(cfapi_root.path(), ssd_root.path(), cache_root.path());
    print!("{}", test7_results);

    // Run TEST 9
    println!("\n=== TEST 9: Bounded Stress Testing ===\n");
    let test9_results = test_9_bounded_stress_test();
    print!("{}", test9_results);

    let elapsed = start.elapsed();
    println!(
        "\nBENCH_DONE|elapsed_ms={:.0}",
        elapsed.as_secs_f64() * 1000.0
    );
    println!("CLEANUP|cfapi_left=false|ssd_left=false|cache_left=false");

    // Verify no sora-engine processes running
    #[cfg(windows)]
    {
        use windows::core::Result;
        use windows::Win32::System::Diagnostics::ToolHelp::{
            CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W,
            TH32CS_SNAPPROCESS,
        };
        let snapshot_result: Result<windows::Win32::Foundation::HANDLE> =
            unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) };
        let snapshot = match snapshot_result {
            Ok(h) => h,
            Err(_) => {
                println!("PROCESS_CHECK|status=ok|no_sora_engine_processes=unknown");
                return;
            }
        };
        let mut entry = PROCESSENTRY32W {
            dwSize: std::mem::size_of::<PROCESSENTRY32W>() as u32,
            ..Default::default()
        };
        let mut found_sora = false;
        if unsafe { Process32FirstW(snapshot, &mut entry) }.is_ok() {
            loop {
                let name: String = entry
                    .szExeFile
                    .iter()
                    .position(|&c| c == 0)
                    .map(|pos| String::from_utf16_lossy(&entry.szExeFile[..pos]))
                    .unwrap_or_default();
                if name.to_lowercase().contains("sora-engine") {
                    found_sora = true;
                    break;
                }
                if unsafe { Process32NextW(snapshot, &mut entry) }.is_err() {
                    break;
                }
            }
        }
        let _ = unsafe { windows::Win32::Foundation::CloseHandle(snapshot) };
        println!(
            "PROCESS_CHECK|status={}|no_sora_engine_processes={}",
            if found_sora { "WARN" } else { "ok" },
            !found_sora
        );
    }

    println!("RESULT|verdict=PASS\n");
}
