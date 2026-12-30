//! Hybrid cache (port of `HybridCacheManager` + `L1MemoryCache` +
//! `ContentAddressedBlockStore`).
//!
//! * **L1** — bounded sharded RAM cache (`DashMap` of per-entry locked
//!   records) with LRU/frequency eviction scoring and direct sub-range
//!   reads from memory.
//! * **L2** — NVMe content-addressed store at the existing on-disk layout
//!   `cas/<2-hex-prefix>/<sha256>.chk`, so identical blocks are stored once
//!   (cross-file dedup) and existing caches stay readable. Optional
//!   AES-256-GCM encryption at rest uses the byte-compatible SENC framing
//!   (see [`crate::integrity`]); encrypted blocks are decrypted whole
//!   (GCM has no sub-range decryption), then sliced — plaintext blocks are
//!   read with a direct offset read. The `cas-index.json` mapping/pin/dirty
//!   sidecar keeps the .NET filename and shape for restart compatibility.
//!
//! Eviction (both tiers) strictly protects entries that are pinned, dirty,
//! or under an active lease, then evicts coldest/highest-score first until
//! the capacity cap and the free-disk safety floor are both satisfied.
//! Compression is not ported in this phase (the .NET store's zlib tier is a
//! documented Phase 2B+ decision); blocks are stored raw or SENC-encrypted.

use std::collections::HashMap;
use std::io::{Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::Arc;
use std::time::Instant;

use dashmap::DashMap;
use parking_lot::Mutex;
use serde::{Deserialize, Serialize};

use crate::config::{CacheStats, SoraDriveConfig};
use crate::error::{Result, SoraError};
use crate::integrity;
use crate::telemetry::MetricsCollector;

/// Eviction priority (C# `CacheEntryPriority`); `Pinned` is never evicted.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum CacheEntryPriority {
    Low,
    #[default]
    Normal,
    High,
    Pinned,
}

impl CacheEntryPriority {
    fn eviction_factor(self) -> f64 {
        match self {
            CacheEntryPriority::Low => 1.0,
            CacheEntryPriority::Normal => 0.5,
            CacheEntryPriority::High => 0.2,
            CacheEntryPriority::Pinned => 0.0,
        }
    }
}

/// Hybrid cache configuration. Defaults mirror `SoraDriveConfig`
/// (2 GiB disk cap, 256 MiB RAM cap, 4 MiB blocks, 2 GiB free-disk floor).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct CacheConfig {
    pub max_cache_bytes: u64,
    pub max_memory_cache_bytes: u64,
    pub block_size_bytes: u64,
    pub encrypt_at_rest: bool,
    pub min_free_disk_space_bytes: u64,
}

impl Default for CacheConfig {
    fn default() -> Self {
        CacheConfig {
            max_cache_bytes: 2 * 1024 * 1024 * 1024,
            max_memory_cache_bytes: 256 * 1024 * 1024,
            block_size_bytes: 4 * 1024 * 1024,
            encrypt_at_rest: false,
            min_free_disk_space_bytes: 2 * 1024 * 1024 * 1024,
        }
    }
}

impl CacheConfig {
    /// Builds a cache config from persisted `SoraDriveConfig` values
    /// (block size stays at the 4 MiB engine default, as in .NET).
    pub fn from_sora_config(config: &SoraDriveConfig) -> Self {
        CacheConfig {
            max_cache_bytes: config.max_cache_bytes,
            max_memory_cache_bytes: config.max_memory_cache_bytes,
            block_size_bytes: 4 * 1024 * 1024,
            encrypt_at_rest: config.encrypt_cache_at_rest,
            min_free_disk_space_bytes: config.min_free_disk_space_bytes,
        }
    }
}

/// Report of a [`HybridCacheManager::verify_all_blocks`] pass.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct CacheIntegrityReport {
    pub total_blocks: usize,
    pub verified: usize,
    pub corrupted_purged: usize,
    pub purged_hashes: Vec<String>,
}

// ---------------------------------------------------------------------------
// L1: bounded sharded RAM cache
// ---------------------------------------------------------------------------

#[derive(Debug)]
struct L1Inner {
    data: Vec<u8>,
    access_count: u64,
    last_access: Instant,
    priority: CacheEntryPriority,
    is_pinned: bool,
    is_dirty: bool,
    active_leases: u32,
}

#[derive(Debug)]
struct L1Entry {
    inner: Mutex<L1Inner>,
}

/// Bounded in-RAM hot cache with LRU+frequency eviction. Pinned, dirty,
/// and leased entries are strictly protected from eviction.
#[derive(Debug)]
pub struct L1MemoryCache {
    max_bytes: u64,
    entries: DashMap<String, Arc<L1Entry>>,
    total_bytes: AtomicU64,
}

impl L1MemoryCache {
    pub fn new(max_bytes: u64) -> Self {
        L1MemoryCache {
            max_bytes,
            entries: DashMap::new(),
            total_bytes: AtomicU64::new(0),
        }
    }

    pub fn max_bytes(&self) -> u64 {
        self.max_bytes
    }

    pub fn total_bytes(&self) -> u64 {
        self.total_bytes.load(Ordering::Relaxed)
    }

    pub fn count(&self) -> usize {
        self.entries.len()
    }

    pub fn keys(&self) -> Vec<String> {
        self.entries.iter().map(|r| r.key().clone()).collect()
    }

    fn get_entry(&self, key: &str) -> Option<Arc<L1Entry>> {
        self.entries.get(key).map(|r| r.clone())
    }

    fn subtract_bytes(&self, bytes: u64) {
        self.total_bytes
            .try_update(Ordering::Relaxed, Ordering::Relaxed, |v| {
                Some(v.saturating_sub(bytes))
            })
            .ok();
    }

    /// Copies the sub-range `[offset, offset+buffer.len())` from RAM.
    /// Returns false when the entry is absent or the offset is past its end;
    /// a short copy at the end of the entry still counts as a hit (parity
    /// with the .NET L1), leaving the remainder of `buffer` untouched.
    pub fn try_read_range(&self, key: &str, offset: u64, buffer: &mut [u8]) -> bool {
        if buffer.is_empty() {
            return false;
        }
        let Some(entry) = self.get_entry(key) else {
            return false;
        };
        let mut inner = entry.inner.lock();
        if offset >= inner.data.len() as u64 {
            return false;
        }
        let start = offset as usize;
        let copy_len = buffer.len().min(inner.data.len() - start);
        if copy_len == 0 {
            return false;
        }
        buffer[..copy_len].copy_from_slice(&inner.data[start..start + copy_len]);
        inner.access_count += 1;
        inner.last_access = Instant::now();
        true
    }

    /// Like [`Self::try_read_range`] but requires the *entire* requested
    /// range to be present in the entry (strict segment contract used by
    /// the hybrid layer: a short copy is a miss, never zero-filled hits).
    pub fn try_read_exact_range(&self, key: &str, offset: u64, buffer: &mut [u8]) -> bool {
        if buffer.is_empty() {
            return false;
        }
        let Some(entry) = self.get_entry(key) else {
            return false;
        };
        let mut inner = entry.inner.lock();
        let start = match usize::try_from(offset) {
            Ok(v) => v,
            Err(_) => return false,
        };
        let end = match start.checked_add(buffer.len()) {
            Some(v) => v,
            None => return false,
        };
        if end > inner.data.len() {
            return false;
        }
        buffer.copy_from_slice(&inner.data[start..end]);
        inner.access_count += 1;
        inner.last_access = Instant::now();
        true
    }

    pub fn try_get(&self, key: &str) -> Option<Vec<u8>> {
        let entry = self.get_entry(key)?;
        let mut inner = entry.inner.lock();
        inner.access_count += 1;
        inner.last_access = Instant::now();
        Some(inner.data.clone())
    }

    /// Stores a full block in RAM (replacing any existing entry). Blocks
    /// larger than the whole L1 budget are not retained in RAM.
    pub fn write_range(&self, key: &str, data: &[u8]) {
        if data.is_empty() || data.len() as u64 > self.max_bytes {
            return;
        }
        let entry = Arc::new(L1Entry {
            inner: Mutex::new(L1Inner {
                data: data.to_vec(),
                access_count: 0,
                last_access: Instant::now(),
                priority: CacheEntryPriority::Normal,
                is_pinned: false,
                is_dirty: false,
                active_leases: 0,
            }),
        });
        if let Some(old) = self.entries.insert(key.to_string(), entry) {
            let old_len = old.inner.lock().data.len() as u64;
            self.subtract_bytes(old_len);
        }
        self.total_bytes
            .fetch_add(data.len() as u64, Ordering::Relaxed);
        self.evict_if_needed();
    }

    pub fn remove(&self, key: &str) {
        if let Some((_, removed)) = self.entries.remove(key) {
            let len = removed.inner.lock().data.len() as u64;
            self.subtract_bytes(len);
        }
    }

    pub fn clear(&self) {
        self.entries.clear();
        self.total_bytes.store(0, Ordering::Relaxed);
    }

    pub fn acquire_lease(&self, key: &str) {
        if let Some(entry) = self.get_entry(key) {
            entry.inner.lock().active_leases += 1;
        }
    }

    pub fn release_lease(&self, key: &str) {
        if let Some(entry) = self.get_entry(key) {
            let mut inner = entry.inner.lock();
            inner.active_leases = inner.active_leases.saturating_sub(1);
        }
    }

    pub fn pin(&self, key: &str) {
        if let Some(entry) = self.get_entry(key) {
            let mut inner = entry.inner.lock();
            inner.is_pinned = true;
            inner.priority = CacheEntryPriority::Pinned;
        }
    }

    pub fn unpin(&self, key: &str) {
        if let Some(entry) = self.get_entry(key) {
            let mut inner = entry.inner.lock();
            inner.is_pinned = false;
            if inner.priority == CacheEntryPriority::Pinned {
                inner.priority = CacheEntryPriority::Normal;
            }
        }
    }

    pub fn set_priority(&self, key: &str, priority: CacheEntryPriority) {
        if let Some(entry) = self.get_entry(key) {
            entry.inner.lock().priority = priority;
        }
    }

    pub fn mark_dirty(&self, key: &str) {
        if let Some(entry) = self.get_entry(key) {
            entry.inner.lock().is_dirty = true;
        }
    }

    pub fn clear_dirty(&self, key: &str) {
        if let Some(entry) = self.get_entry(key) {
            entry.inner.lock().is_dirty = false;
        }
    }

    pub fn list_dirty(&self) -> Vec<String> {
        self.entries
            .iter()
            .filter(|r| r.value().inner.lock().is_dirty)
            .map(|r| r.key().clone())
            .collect()
    }

    fn eviction_score(inner: &L1Inner) -> f64 {
        let recency_minutes = inner.last_access.elapsed().as_secs_f64() / 60.0;
        let frequency = 1.0 / (inner.access_count as f64 + 1.0);
        (recency_minutes.max(0.0) + 1.0) * frequency * inner.priority.eviction_factor()
    }

    /// Evicts coldest-first until within budget. Pinned, dirty, and leased
    /// entries are never evicted (re-checked under the entry lock after a
    /// tentative removal, so a lease taken mid-eviction still wins).
    pub fn evict_if_needed(&self) -> usize {
        if self.total_bytes() <= self.max_bytes {
            return 0;
        }
        let mut candidates: Vec<(String, Arc<L1Entry>, f64)> = self
            .entries
            .iter()
            .map(|r| {
                let score = Self::eviction_score(&r.value().inner.lock());
                (r.key().clone(), r.value().clone(), score)
            })
            .collect();
        candidates.sort_by(|a, b| b.2.partial_cmp(&a.2).unwrap_or(std::cmp::Ordering::Equal));

        let mut evicted = 0usize;
        for (key, _snapshot, _score) in candidates {
            if self.total_bytes() <= self.max_bytes {
                break;
            }
            let Some((_, removed)) = self.entries.remove(&key) else {
                continue;
            };
            let (protected, len) = {
                let inner = removed.inner.lock();
                (
                    inner.is_pinned || inner.is_dirty || inner.active_leases > 0,
                    inner.data.len() as u64,
                )
            };
            if protected {
                self.entries.insert(key, removed);
                continue;
            }
            self.subtract_bytes(len);
            evicted += 1;
        }
        evicted
    }
}

// ---------------------------------------------------------------------------
// L2 metadata + index sidecar
// ---------------------------------------------------------------------------

#[derive(Debug)]
struct CasInner {
    size_bytes: u64,   // plaintext bytes
    stored_bytes: u64, // on-disk bytes (includes SENC overhead when encrypted)
    is_encrypted: bool,
    access_count: u64,
    last_access: Instant,
    priority: CacheEntryPriority,
    is_pinned: bool,
    is_dirty: bool,
    active_leases: u32,
    ref_count: u32,
}

#[derive(Debug)]
struct CasEntry {
    inner: Mutex<CasInner>,
}

#[derive(Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
struct CasIndex {
    mappings: HashMap<String, String>,
    pinned: Vec<String>,
    dirty: Vec<String>,
}

// ---------------------------------------------------------------------------
// Hybrid cache manager
// ---------------------------------------------------------------------------

/// L1 (RAM) + L2 (NVMe CAS) hybrid cache. Thread-safe; all operations are
/// synchronous OS calls suitable for the isolated blocking pool (see
/// `crate::io_engine`).
pub struct HybridCacheManager {
    cache_root: PathBuf,
    cas_root: PathBuf,
    config: CacheConfig,
    block_size: usize,
    encryption_key: Option<Vec<u8>>,
    encrypt_at_rest: bool,
    metrics: Option<Arc<MetricsCollector>>,

    l1: L1MemoryCache,
    l2_metadata: DashMap<String, Arc<CasEntry>>,
    mappings: DashMap<String, String>,
    total_l2_bytes: AtomicU64,
    index_lock: Mutex<()>,

    hit_bytes: AtomicU64,
    miss_bytes: AtomicU64,
    read_bytes: AtomicU64,
    write_bytes: AtomicU64,
    l1_hits: AtomicU64,
    l1_misses: AtomicU64,
    l2_hits: AtomicU64,
    l2_misses: AtomicU64,
}

impl std::fmt::Debug for HybridCacheManager {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("HybridCacheManager")
            .field("cache_root", &self.cache_root)
            .field("config", &self.config)
            .field("encrypt_at_rest", &self.encrypt_at_rest)
            .field("l2_blocks", &self.l2_metadata.len())
            .finish_non_exhaustive()
    }
}

impl HybridCacheManager {
    /// Opens (creating if needed) the cache under `cache_root`. Encryption
    /// at rest is active only when `config.encrypt_at_rest` is set *and* a
    /// valid 32-byte key is supplied (parity with .NET).
    pub fn new(
        cache_root: impl AsRef<Path>,
        config: CacheConfig,
        encryption_key: Option<Vec<u8>>,
    ) -> Result<Self> {
        Self::new_inner(cache_root, config, encryption_key, None)
    }

    pub fn new_with_metrics(
        cache_root: impl AsRef<Path>,
        config: CacheConfig,
        encryption_key: Option<Vec<u8>>,
        metrics: Option<Arc<MetricsCollector>>,
    ) -> Result<Self> {
        Self::new_inner(cache_root, config, encryption_key, metrics)
    }

    /// Constructs from a persisted `SoraDriveConfig`.
    pub fn from_sora_config(
        cache_root: impl AsRef<Path>,
        config: &SoraDriveConfig,
        encryption_key: Option<Vec<u8>>,
        metrics: Option<Arc<MetricsCollector>>,
    ) -> Result<Self> {
        Self::new_inner(
            cache_root,
            CacheConfig::from_sora_config(config),
            encryption_key,
            metrics,
        )
    }

    fn new_inner(
        cache_root: impl AsRef<Path>,
        config: CacheConfig,
        encryption_key: Option<Vec<u8>>,
        metrics: Option<Arc<MetricsCollector>>,
    ) -> Result<Self> {
        let block_size = usize::try_from(config.block_size_bytes)
            .ok()
            .filter(|v| *v > 0)
            .ok_or_else(|| {
                SoraError::InvalidArgument(format!(
                    "block size must be greater than zero, got {}",
                    config.block_size_bytes
                ))
            })?;
        if let Some(key) = &encryption_key {
            if key.len() != integrity::KEY_LEN {
                return Err(SoraError::InvalidArgument(format!(
                    "encryption key must be {} bytes, got {}",
                    integrity::KEY_LEN,
                    key.len()
                )));
            }
        }
        let encrypt_at_rest = config.encrypt_at_rest && encryption_key.is_some();

        let cache_root = cache_root.as_ref().to_path_buf();
        let cas_root = cache_root.join("cas");
        std::fs::create_dir_all(&cas_root)?;

        let manager = HybridCacheManager {
            cache_root,
            cas_root,
            config,
            block_size,
            encryption_key,
            encrypt_at_rest,
            metrics,
            l1: L1MemoryCache::new(config.max_memory_cache_bytes),
            l2_metadata: DashMap::new(),
            mappings: DashMap::new(),
            total_l2_bytes: AtomicU64::new(0),
            index_lock: Mutex::new(()),
            hit_bytes: AtomicU64::new(0),
            miss_bytes: AtomicU64::new(0),
            read_bytes: AtomicU64::new(0),
            write_bytes: AtomicU64::new(0),
            l1_hits: AtomicU64::new(0),
            l1_misses: AtomicU64::new(0),
            l2_hits: AtomicU64::new(0),
            l2_misses: AtomicU64::new(0),
        };
        manager.rebuild_index_from_disk()?;
        manager.load_cas_index();
        Ok(manager)
    }

    pub fn config(&self) -> CacheConfig {
        self.config
    }

    pub fn cache_root(&self) -> &Path {
        &self.cache_root
    }

    pub fn cas_root(&self) -> &Path {
        &self.cas_root
    }

    pub fn block_size_bytes(&self) -> u64 {
        self.block_size as u64
    }

    pub fn is_encrypt_at_rest(&self) -> bool {
        self.encrypt_at_rest
    }

    pub fn l2_block_count(&self) -> usize {
        self.l2_metadata.len()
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

    pub fn read_bytes(&self) -> u64 {
        self.read_bytes.load(Ordering::Relaxed)
    }

    pub fn write_bytes(&self) -> u64 {
        self.write_bytes.load(Ordering::Relaxed)
    }

    /// Total on-disk bytes of unique L2 CAS blobs.
    pub fn l2_total_bytes(&self) -> u64 {
        self.total_l2_bytes.load(Ordering::Relaxed)
    }

    /// Free disk space on the cache volume (u64::MAX when unknown).
    pub fn free_disk_space_bytes(&self) -> u64 {
        free_disk_space_bytes_for_path(&self.cas_root)
    }

    // -- range reads / writes (ICacheManager parity) --

    /// Attempts to read the exact range `[offset, offset+length)` from
    /// L1/L2. Returns `None` on any partial miss (the caller re-fetches
    /// from cloud). A zero-length read is an empty hit.
    pub fn try_read_range(
        &self,
        account_id: &str,
        file_id: &str,
        offset: u64,
        length: usize,
    ) -> Result<Option<Vec<u8>>> {
        if length == 0 {
            return Ok(Some(Vec::new()));
        }
        let end_offset = offset
            .checked_add(length as u64)
            .ok_or_else(|| SoraError::InvalidArgument("read range overflows u64".to_string()))?;
        let block_size = self.block_size as u64;
        let start_block = offset / block_size;
        let end_block = (end_offset - 1) / block_size;

        let started = Instant::now();
        let mut output = vec![0u8; length];
        let mut written: usize = 0;

        let mut block_idx = start_block;
        loop {
            let block_start = block_idx * block_size;
            let block_end = block_start + block_size;
            let seg_start = block_start.max(offset);
            let seg_end = block_end.min(end_offset);
            if seg_end > seg_start {
                let local_offset = seg_start - block_start;
                let seg_len = (seg_end - seg_start) as usize;
                let dest = &mut output[written..written + seg_len];
                if !self.read_segment(account_id, file_id, block_idx, local_offset, dest)? {
                    self.miss_bytes.fetch_add(length as u64, Ordering::Relaxed);
                    if let Some(metrics) = &self.metrics {
                        metrics.record_cache_miss(length as u64);
                    }
                    return Ok(None);
                }
                written += seg_len;
            }
            if block_idx == end_block {
                break;
            }
            block_idx += 1;
        }

        self.hit_bytes.fetch_add(length as u64, Ordering::Relaxed);
        self.read_bytes.fetch_add(length as u64, Ordering::Relaxed);
        if let Some(metrics) = &self.metrics {
            metrics.record_cache_read(length as u64, started.elapsed().as_secs_f64() * 1000.0);
        }
        Ok(Some(output))
    }

    /// Reads one block segment into `dest`; updates L1/L2 hit counters and
    /// promotes small L2 blocks into L1 (parity with .NET).
    fn read_segment(
        &self,
        account_id: &str,
        file_id: &str,
        block_idx: u64,
        local_offset: u64,
        dest: &mut [u8],
    ) -> Result<bool> {
        let key = Self::make_key(account_id, file_id, block_idx);
        if self.l1.try_read_exact_range(&key, local_offset, dest) {
            self.l1_hits.fetch_add(1, Ordering::Relaxed);
            return Ok(true);
        }
        self.l1_misses.fetch_add(1, Ordering::Relaxed);

        let Some(hash) = self.get_content_hash(account_id, file_id, block_idx) else {
            self.l2_misses.fetch_add(1, Ordering::Relaxed);
            return Ok(false);
        };
        if self.read_block_range_by_hash(&hash, local_offset, dest)? {
            self.l2_hits.fetch_add(1, Ordering::Relaxed);
            // Promote the complete block to L1 only when it fits comfortably.
            let full_size = self.get_block_size(&hash);
            if full_size > 0 && full_size <= self.l1.max_bytes() / 4 {
                if let Some(full) = self.read_block_full_by_hash(&hash)? {
                    if full.len() as u64 == full_size {
                        self.l1.write_range(&key, &full);
                    }
                }
            }
            Ok(true)
        } else {
            self.l2_misses.fetch_add(1, Ordering::Relaxed);
            Ok(false)
        }
    }

    /// Stores a contiguous range starting at `offset`, splitting across
    /// blocks with read-modify-write for partial edge blocks, then evicts.
    pub fn write_range(
        &self,
        account_id: &str,
        file_id: &str,
        offset: u64,
        data: &[u8],
    ) -> Result<()> {
        if data.is_empty() {
            return Ok(());
        }
        let started = Instant::now();
        let block_size = self.block_size as u64;
        let mut pos: usize = 0;
        while pos < data.len() {
            let current = offset.checked_add(pos as u64).ok_or_else(|| {
                SoraError::InvalidArgument("write range overflows u64".to_string())
            })?;
            let block_idx = current / block_size;
            let within = (current % block_size) as usize;
            let seg_len = (block_size as usize - within).min(data.len() - pos);

            let block_data: Vec<u8> = if within == 0 && seg_len as u64 == block_size {
                data[pos..pos + seg_len].to_vec()
            } else {
                let mut block_data = self
                    .read_block_internal(account_id, file_id, block_idx)?
                    .unwrap_or_default();
                let needed = within + seg_len;
                if block_data.len() < needed {
                    block_data.resize(needed, 0);
                }
                block_data[within..within + seg_len].copy_from_slice(&data[pos..pos + seg_len]);
                block_data
            };

            let key = Self::make_key(account_id, file_id, block_idx);
            self.l1.write_range(&key, &block_data);
            self.write_block_cas(account_id, file_id, block_idx, &block_data)?;
            self.write_bytes
                .fetch_add(block_data.len() as u64, Ordering::Relaxed);
            pos += seg_len;
        }

        if let Some(metrics) = &self.metrics {
            metrics.record_cache_write(data.len() as u64, started.elapsed().as_secs_f64() * 1000.0);
        }
        self.evict_if_needed()?;
        Ok(())
    }

    /// Fast direct sub-block read: L1 first, then the L2 blob (offset read
    /// for plaintext, decrypt-then-slice for SENC). Returns false on miss;
    /// a buffer extending past the block's stored bytes is a miss.
    pub fn read_block_range(
        &self,
        account_id: &str,
        file_id: &str,
        block_index: u64,
        offset_in_block: u64,
        buffer: &mut [u8],
    ) -> Result<bool> {
        if buffer.is_empty() {
            return Ok(false);
        }
        let key = Self::make_key(account_id, file_id, block_index);
        if self.l1.try_read_exact_range(&key, offset_in_block, buffer) {
            self.l1_hits.fetch_add(1, Ordering::Relaxed);
            return Ok(true);
        }
        self.l1_misses.fetch_add(1, Ordering::Relaxed);
        let Some(hash) = self.get_content_hash(account_id, file_id, block_index) else {
            self.l2_misses.fetch_add(1, Ordering::Relaxed);
            return Ok(false);
        };
        let found = self.read_block_range_by_hash(&hash, offset_in_block, buffer)?;
        if found {
            self.l2_hits.fetch_add(1, Ordering::Relaxed);
        } else {
            self.l2_misses.fetch_add(1, Ordering::Relaxed);
        }
        Ok(found)
    }

    fn read_block_internal(
        &self,
        account_id: &str,
        file_id: &str,
        block_idx: u64,
    ) -> Result<Option<Vec<u8>>> {
        let key = Self::make_key(account_id, file_id, block_idx);
        if let Some(data) = self.l1.try_get(&key) {
            return Ok(Some(data));
        }
        let Some(hash) = self.get_content_hash(account_id, file_id, block_idx) else {
            return Ok(None);
        };
        self.read_block_full_by_hash(&hash)
    }

    /// Removes every cached block of one file from both tiers.
    pub fn invalidate_file(&self, account_id: &str, file_id: &str) {
        let prefix = format!(
            "{}:{}:",
            Self::sanitize_segment(account_id),
            Self::sanitize_segment(file_id)
        );
        for key in self.l1.keys() {
            if key.starts_with(&prefix) {
                self.l1.remove(&key);
            }
        }
        let mapping_keys: Vec<(String, String)> = self
            .mappings
            .iter()
            .filter(|r| r.key().starts_with(&prefix))
            .map(|r| (r.key().clone(), r.value().clone()))
            .collect();
        for (key, hash) in mapping_keys {
            if self.mappings.remove(&key).is_some() {
                self.release_hash_ref(&hash);
            }
        }
        self.save_cas_index();
    }

    /// Drops all cached data and resets statistics.
    pub fn clear(&self) {
        self.l1.clear();
        let hashes: Vec<String> = self.l2_metadata.iter().map(|r| r.key().clone()).collect();
        for hash in &hashes {
            let path = self.block_path(hash);
            if path.exists() {
                let _ = std::fs::remove_file(&path);
            }
        }
        self.l2_metadata.clear();
        self.mappings.clear();
        self.total_l2_bytes.store(0, Ordering::Relaxed);
        let index_path = self.cas_index_path();
        if index_path.exists() {
            let _ = std::fs::remove_file(&index_path);
        }
        for counter in [
            &self.hit_bytes,
            &self.miss_bytes,
            &self.read_bytes,
            &self.write_bytes,
            &self.l1_hits,
            &self.l1_misses,
            &self.l2_hits,
            &self.l2_misses,
        ] {
            counter.store(0, Ordering::Relaxed);
        }
    }

    // -- eviction --

    /// Evicts until the L2 capacity cap *and* the free-disk safety floor
    /// are satisfied, strictly protecting pinned/dirty/leased blocks.
    /// Returns the number of L2 blocks evicted.
    pub fn evict_if_needed(&self) -> Result<usize> {
        self.l1.evict_if_needed();
        let free = self.free_disk_space_bytes();
        Ok(self.evict_l2_with_free_space(
            self.config.max_cache_bytes,
            self.config.min_free_disk_space_bytes,
            free,
        ))
    }

    fn evict_l2_with_free_space(
        &self,
        max_bytes: u64,
        min_free: u64,
        mut free_bytes: u64,
    ) -> usize {
        #[derive(Debug)]
        struct Candidate {
            hash: String,
            score: f64,
        }

        let mut candidates: Vec<Candidate> = Vec::new();
        for r in self.l2_metadata.iter() {
            let inner = r.value().inner.lock();
            if inner.is_pinned || inner.is_dirty || inner.active_leases > 0 {
                continue;
            }
            candidates.push(Candidate {
                hash: r.key().clone(),
                score: Self::cas_eviction_score(&inner),
            });
        }
        candidates.sort_by(|a, b| {
            b.score
                .partial_cmp(&a.score)
                .unwrap_or(std::cmp::Ordering::Equal)
        });

        let mut evicted = 0usize;
        for candidate in candidates {
            let under_cap = self.l2_total_bytes() <= max_bytes;
            let disk_ok = free_bytes >= min_free;
            if under_cap && disk_ok {
                break;
            }
            // Re-check protection under the entry lock after removal.
            let Some((_, removed)) = self.l2_metadata.remove(&candidate.hash) else {
                continue;
            };
            let (protected, stored) = {
                let inner = removed.inner.lock();
                (
                    inner.is_pinned || inner.is_dirty || inner.active_leases > 0,
                    inner.stored_bytes,
                )
            };
            if protected {
                self.l2_metadata.insert(candidate.hash, removed);
                continue;
            }
            self.remove_mappings_for_hash(&candidate.hash);
            let path = self.block_path(&candidate.hash);
            if path.exists() {
                let _ = std::fs::remove_file(&path);
            }
            self.subtract_l2_bytes(stored);
            free_bytes = free_bytes.saturating_add(stored);
            evicted += 1;
        }
        evicted
    }

    fn cas_eviction_score(inner: &CasInner) -> f64 {
        let recency_minutes = inner.last_access.elapsed().as_secs_f64() / 60.0;
        let frequency = 1.0 / (inner.access_count as f64 + 1.0);
        (recency_minutes.max(0.0) + 1.0) * frequency * inner.priority.eviction_factor()
    }

    pub fn get_stats(&self) -> CacheStats {
        CacheStats {
            total_cache_bytes: self.l1.total_bytes() + self.l2_total_bytes(),
            max_cache_bytes: self.config.max_cache_bytes,
            cached_chunk_count: self.l1.count() + self.l2_block_count(),
            tracked_file_count: self.mappings.len(),
            cache_hit_bytes: self.hit_bytes.load(Ordering::Relaxed),
            cache_miss_bytes: self.miss_bytes.load(Ordering::Relaxed),
        }
    }

    // -- integrity --

    /// Verifies every L2 block, purging any that fail hash/authentication.
    pub fn verify_all_blocks(&self) -> CacheIntegrityReport {
        let hashes: Vec<String> = self.l2_metadata.iter().map(|r| r.key().clone()).collect();
        let mut report = CacheIntegrityReport::default();
        for hash in hashes {
            report.total_blocks += 1;
            if self.verify_block_integrity(&hash) {
                report.verified += 1;
            } else {
                report.corrupted_purged += 1;
                report.purged_hashes.push(hash);
            }
        }
        report
    }

    /// Verifies one block by content hash, purging it on failure.
    pub fn verify_block_integrity(&self, content_hash: &str) -> bool {
        if !is_valid_hash(content_hash) {
            return false;
        }
        let Some(entry) = self.get_cas_entry(content_hash) else {
            return false;
        };
        let is_encrypted = entry.inner.lock().is_encrypted;
        let path = self.block_path(content_hash);
        if !path.exists() {
            self.purge_block(content_hash);
            return false;
        }
        if is_encrypted {
            match self.decrypt_block_file(content_hash, &path) {
                Some(plain) => {
                    let ok = integrity::sha256_hex(&plain).eq_ignore_ascii_case(content_hash);
                    if !ok {
                        self.purge_block(content_hash);
                    }
                    ok
                }
                None => false, // decrypt helper already purged the block
            }
        } else {
            match std::fs::read(&path) {
                Ok(data) => {
                    // Stronger than the .NET size-only plaintext check: the
                    // blob name is the content hash, so verify it directly.
                    let ok = integrity::sha256_hex(&data).eq_ignore_ascii_case(content_hash);
                    if !ok {
                        self.purge_block(content_hash);
                    }
                    ok
                }
                Err(_) => {
                    self.purge_block(content_hash);
                    false
                }
            }
        }
    }

    /// Securely overwrites and deletes one block by content hash.
    pub fn secure_delete_block(&self, content_hash: &str) -> Result<()> {
        if !is_valid_hash(content_hash) {
            return Err(SoraError::InvalidArgument(format!(
                "content hash must be 64 hex characters, got '{content_hash}'"
            )));
        }
        let path = self.block_path(content_hash);
        if path.exists() {
            integrity::secure_delete_file(&path)?;
        }
        if let Some((_, removed)) = self.l2_metadata.remove(content_hash) {
            let stored = removed.inner.lock().stored_bytes;
            self.subtract_l2_bytes(stored);
        }
        self.remove_mappings_for_hash(content_hash);
        self.save_cas_index();
        Ok(())
    }

    // -- pinning / priority / dirty / leases (both tiers) --

    pub fn pin_block(&self, account_id: &str, file_id: &str, block_index: u64) {
        self.l1
            .pin(&Self::make_key(account_id, file_id, block_index));
        if let Some(hash) = self.get_content_hash(account_id, file_id, block_index) {
            self.pin_by_hash(&hash);
        }
    }

    pub fn unpin_block(&self, account_id: &str, file_id: &str, block_index: u64) {
        self.l1
            .unpin(&Self::make_key(account_id, file_id, block_index));
        if let Some(hash) = self.get_content_hash(account_id, file_id, block_index) {
            self.unpin_by_hash(&hash);
        }
    }

    pub fn pin_by_hash(&self, content_hash: &str) {
        if let Some(entry) = self.get_cas_entry(content_hash) {
            let mut inner = entry.inner.lock();
            inner.is_pinned = true;
            inner.priority = CacheEntryPriority::Pinned;
        }
        self.save_cas_index();
    }

    pub fn unpin_by_hash(&self, content_hash: &str) {
        if let Some(entry) = self.get_cas_entry(content_hash) {
            let mut inner = entry.inner.lock();
            inner.is_pinned = false;
            if inner.priority == CacheEntryPriority::Pinned {
                inner.priority = CacheEntryPriority::Normal;
            }
        }
        self.save_cas_index();
    }

    pub fn set_priority(
        &self,
        account_id: &str,
        file_id: &str,
        block_index: u64,
        priority: CacheEntryPriority,
    ) {
        self.l1
            .set_priority(&Self::make_key(account_id, file_id, block_index), priority);
        if let Some(hash) = self.get_content_hash(account_id, file_id, block_index) {
            self.set_priority_by_hash(&hash, priority);
        }
    }

    pub fn set_priority_by_hash(&self, content_hash: &str, priority: CacheEntryPriority) {
        if let Some(entry) = self.get_cas_entry(content_hash) {
            entry.inner.lock().priority = priority;
        }
    }

    pub fn mark_dirty(&self, account_id: &str, file_id: &str, block_index: u64) {
        self.l1
            .mark_dirty(&Self::make_key(account_id, file_id, block_index));
        if let Some(hash) = self.get_content_hash(account_id, file_id, block_index) {
            self.mark_dirty_by_hash(&hash);
        }
    }

    pub fn clear_dirty(&self, account_id: &str, file_id: &str, block_index: u64) {
        self.l1
            .clear_dirty(&Self::make_key(account_id, file_id, block_index));
        if let Some(hash) = self.get_content_hash(account_id, file_id, block_index) {
            self.clear_dirty_by_hash(&hash);
        }
    }

    pub fn mark_dirty_by_hash(&self, content_hash: &str) {
        if let Some(entry) = self.get_cas_entry(content_hash) {
            entry.inner.lock().is_dirty = true;
        }
        self.save_cas_index();
    }

    pub fn clear_dirty_by_hash(&self, content_hash: &str) {
        if let Some(entry) = self.get_cas_entry(content_hash) {
            entry.inner.lock().is_dirty = false;
        }
        self.save_cas_index();
    }

    pub fn acquire_lease(&self, account_id: &str, file_id: &str, block_index: u64) {
        self.l1
            .acquire_lease(&Self::make_key(account_id, file_id, block_index));
        if let Some(hash) = self.get_content_hash(account_id, file_id, block_index) {
            self.acquire_lease_by_hash(&hash);
        }
    }

    pub fn release_lease(&self, account_id: &str, file_id: &str, block_index: u64) {
        self.l1
            .release_lease(&Self::make_key(account_id, file_id, block_index));
        if let Some(hash) = self.get_content_hash(account_id, file_id, block_index) {
            self.release_lease_by_hash(&hash);
        }
    }

    pub fn acquire_lease_by_hash(&self, content_hash: &str) {
        if let Some(entry) = self.get_cas_entry(content_hash) {
            entry.inner.lock().active_leases += 1;
        }
    }

    pub fn release_lease_by_hash(&self, content_hash: &str) {
        if let Some(entry) = self.get_cas_entry(content_hash) {
            let mut inner = entry.inner.lock();
            inner.active_leases = inner.active_leases.saturating_sub(1);
        }
    }

    /// Cache keys (L1) plus file-block keys (L2) currently marked dirty.
    pub fn list_dirty_entries(&self) -> Vec<String> {
        let mut dirty = self.l1.list_dirty();
        let dirty_hashes: Vec<String> = self
            .l2_metadata
            .iter()
            .filter(|r| r.value().inner.lock().is_dirty)
            .map(|r| r.key().clone())
            .collect();
        if !dirty_hashes.is_empty() {
            for r in self.mappings.iter() {
                if dirty_hashes
                    .iter()
                    .any(|h| h.eq_ignore_ascii_case(r.value()))
                {
                    dirty.push(r.key().clone());
                }
            }
        }
        dirty
    }

    /// Content hash mapped to a file block, if cached.
    pub fn get_content_hash(
        &self,
        account_id: &str,
        file_id: &str,
        block_index: u64,
    ) -> Option<String> {
        self.mappings
            .get(&Self::make_key(account_id, file_id, block_index))
            .map(|r| r.clone())
    }

    /// Plaintext size of a cached block by hash (0 when unknown).
    pub fn get_block_size(&self, content_hash: &str) -> u64 {
        self.get_cas_entry(content_hash)
            .map(|e| e.inner.lock().size_bytes)
            .unwrap_or(0)
    }

    // -- L2 internals --

    fn get_cas_entry(&self, content_hash: &str) -> Option<Arc<CasEntry>> {
        self.l2_metadata.get(content_hash).map(|r| r.clone())
    }

    fn cas_index_path(&self) -> PathBuf {
        self.cas_root.join("cas-index.json")
    }

    fn block_path(&self, content_hash: &str) -> PathBuf {
        let prefix = content_hash.get(..2).unwrap_or("");
        self.cas_root
            .join(prefix)
            .join(format!("{content_hash}.chk"))
    }

    fn subtract_l2_bytes(&self, bytes: u64) {
        self.total_l2_bytes
            .try_update(Ordering::Relaxed, Ordering::Relaxed, |v| {
                Some(v.saturating_sub(bytes))
            })
            .ok();
    }

    fn touch_cas(&self, content_hash: &str) {
        if let Some(entry) = self.get_cas_entry(content_hash) {
            let mut inner = entry.inner.lock();
            inner.access_count += 1;
            inner.last_access = Instant::now();
        }
    }

    fn prepare_store(&self, content_hash: &str, data: &[u8]) -> Result<(Vec<u8>, bool)> {
        if self.encrypt_at_rest {
            let key = self.encryption_key.as_deref().ok_or_else(|| {
                SoraError::Internal(
                    "encryption at rest enabled without a key (constructor invariant broken)"
                        .to_string(),
                )
            })?;
            Ok((integrity::encrypt_senc(key, content_hash, data)?, true))
        } else {
            Ok((data.to_vec(), false))
        }
    }

    /// Writes prepared bytes for `content_hash` via same-directory
    /// temp + rename. Returns (stored_len, is_encrypted) from preparation.
    fn write_blob_file(&self, content_hash: &str, data: &[u8]) -> Result<(u64, bool)> {
        let (stored, is_encrypted) = self.prepare_store(content_hash, data)?;
        let path = self.block_path(content_hash);
        if let Some(parent) = path.parent() {
            std::fs::create_dir_all(parent)?;
        }
        let tmp_path = {
            let mut tmp = path.as_os_str().to_os_string();
            tmp.push(format!(".{}.tmp", random_suffix()));
            PathBuf::from(tmp)
        };
        let result = (|| -> Result<()> {
            {
                let mut tmp_file = std::fs::File::create(&tmp_path)?;
                tmp_file.write_all(&stored)?;
                tmp_file.sync_all()?;
            }
            std::fs::rename(&tmp_path, &path)?;
            Ok(())
        })();
        if result.is_err() {
            let _ = std::fs::remove_file(&tmp_path);
        }
        result?;
        Ok((stored.len() as u64, is_encrypted))
    }

    /// Writes (or dedups) one CAS block and updates the file-block mapping.
    /// Returns the content hash.
    fn write_block_cas(
        &self,
        account_id: &str,
        file_id: &str,
        block_index: u64,
        data: &[u8],
    ) -> Result<String> {
        if data.is_empty() {
            return Err(SoraError::InvalidArgument(
                "CAS block data must not be empty".to_string(),
            ));
        }
        let hash = integrity::sha256_hex(data);
        let mapping_key = Self::make_key(account_id, file_id, block_index);
        let existing_mapping = self.mappings.get(&mapping_key).map(|r| r.clone());

        if existing_mapping.as_deref() == Some(hash.as_str()) {
            if self.get_cas_entry(&hash).is_some() {
                if self.block_path(&hash).exists() {
                    self.touch_cas(&hash);
                    return Ok(hash);
                }
                // Blob vanished externally; rewrite it without disturbing
                // totals or the refcount for this mapping.
                self.write_blob_file(&hash, data)?;
                return Ok(hash);
            }
            // Mapping without metadata: fall through and recreate metadata
            // with a refcount of 1 (no release of the same hash below).
        } else if let Some(entry) = self.get_cas_entry(&hash) {
            // Dedup: identical content already stored exactly once.
            if !self.block_path(&hash).exists() {
                self.write_blob_file(&hash, data)?;
            }
            {
                let mut inner = entry.inner.lock();
                inner.ref_count = inner.ref_count.saturating_add(1);
                inner.access_count += 1;
                inner.last_access = Instant::now();
            }
        } else {
            let (stored_len, is_encrypted) = self.write_blob_file(&hash, data)?;
            let entry = Arc::new(CasEntry {
                inner: Mutex::new(CasInner {
                    size_bytes: data.len() as u64,
                    stored_bytes: stored_len,
                    is_encrypted,
                    access_count: 0,
                    last_access: Instant::now(),
                    priority: CacheEntryPriority::Normal,
                    is_pinned: false,
                    is_dirty: false,
                    active_leases: 0,
                    ref_count: 1,
                }),
            });
            self.l2_metadata.insert(hash.clone(), entry);
            self.total_l2_bytes.fetch_add(stored_len, Ordering::Relaxed);
        }

        if let Some(old) = existing_mapping {
            if old != hash {
                self.release_hash_ref(&old);
            }
        }
        self.mappings.insert(mapping_key, hash.clone());
        self.save_cas_index();
        Ok(hash)
    }

    /// Drops one reference to a blob; deletes it when the count reaches 0.
    fn release_hash_ref(&self, content_hash: &str) {
        let Some(entry) = self.get_cas_entry(content_hash) else {
            return;
        };
        let reached_zero = {
            let mut inner = entry.inner.lock();
            if inner.ref_count > 0 {
                inner.ref_count -= 1;
            }
            inner.ref_count == 0
        };
        if !reached_zero {
            return;
        }
        if let Some((_, removed)) = self.l2_metadata.remove(content_hash) {
            let stored = removed.inner.lock().stored_bytes;
            self.subtract_l2_bytes(stored);
            self.remove_mappings_for_hash(content_hash);
            let path = self.block_path(content_hash);
            if path.exists() {
                let _ = std::fs::remove_file(&path);
            }
            self.save_cas_index();
        }
    }

    fn remove_mappings_for_hash(&self, content_hash: &str) -> usize {
        let keys: Vec<String> = self
            .mappings
            .iter()
            .filter(|r| r.value().eq_ignore_ascii_case(content_hash))
            .map(|r| r.key().clone())
            .collect();
        let mut removed = 0;
        for key in keys {
            if self.mappings.remove(&key).is_some() {
                removed += 1;
            }
        }
        removed
    }

    /// Purges a corrupted/tampered block (file, metadata, mappings).
    fn purge_block(&self, content_hash: &str) {
        let path = self.block_path(content_hash);
        if path.exists() {
            let _ = std::fs::remove_file(&path);
        }
        if let Some((_, removed)) = self.l2_metadata.remove(content_hash) {
            let stored = removed.inner.lock().stored_bytes;
            self.subtract_l2_bytes(stored);
        }
        self.remove_mappings_for_hash(content_hash);
        self.save_cas_index();
    }

    /// Reads and decrypts a SENC blob; purges and returns None on any
    /// authentication/framing failure.
    fn decrypt_block_file(&self, content_hash: &str, path: &Path) -> Option<Vec<u8>> {
        let key = self.encryption_key.as_deref()?;
        let package = match std::fs::read(path) {
            Ok(bytes) => bytes,
            Err(_) => {
                self.purge_block(content_hash);
                return None;
            }
        };
        match integrity::decrypt_senc(key, content_hash, &package) {
            Ok(plain) => {
                self.touch_cas(content_hash);
                Some(plain)
            }
            Err(SoraError::Corruption { .. }) => {
                self.purge_block(content_hash);
                None
            }
            Err(_) => None,
        }
    }

    fn read_block_full_by_hash(&self, content_hash: &str) -> Result<Option<Vec<u8>>> {
        let Some(entry) = self.get_cas_entry(content_hash) else {
            return Ok(None);
        };
        let is_encrypted = entry.inner.lock().is_encrypted;
        let path = self.block_path(content_hash);
        if !path.exists() {
            return Ok(None);
        }
        if is_encrypted {
            return Ok(self.decrypt_block_file(content_hash, &path));
        }
        let data = std::fs::read(&path)?;
        self.touch_cas(content_hash);
        Ok(Some(data))
    }

    /// Fills `buffer` completely from the blob at `offset`, or returns
    /// false (miss/purged). Plaintext uses a direct offset read.
    fn read_block_range_by_hash(
        &self,
        content_hash: &str,
        offset_in_block: u64,
        buffer: &mut [u8],
    ) -> Result<bool> {
        if buffer.is_empty() {
            return Ok(false);
        }
        let Some(entry) = self.get_cas_entry(content_hash) else {
            return Ok(false);
        };
        let is_encrypted = entry.inner.lock().is_encrypted;
        let path = self.block_path(content_hash);
        if !path.exists() {
            return Ok(false);
        }

        if is_encrypted {
            // GCM authenticates the whole blob: decrypt, then slice.
            let Some(plain) = self.decrypt_block_file(content_hash, &path) else {
                return Ok(false);
            };
            let start = match usize::try_from(offset_in_block) {
                Ok(v) => v,
                Err(_) => return Ok(false),
            };
            let end = match start.checked_add(buffer.len()) {
                Some(v) => v,
                None => return Ok(false),
            };
            if end > plain.len() {
                return Ok(false);
            }
            buffer.copy_from_slice(&plain[start..end]);
            return Ok(true);
        }

        // Direct sub-range read: seek + read into the caller's buffer.
        let mut file = std::fs::File::open(&path)?;
        file.seek(SeekFrom::Start(offset_in_block))?;
        match file.read_exact(buffer) {
            Ok(()) => {
                self.touch_cas(content_hash);
                Ok(true)
            }
            Err(e) if e.kind() == std::io::ErrorKind::UnexpectedEof => Ok(false),
            Err(e) => Err(SoraError::Io(e)),
        }
    }

    // -- index persistence / rebuild --

    fn rebuild_index_from_disk(&self) -> Result<()> {
        if !self.cas_root.exists() {
            return Ok(());
        }
        let mut total: u64 = 0;
        for sub in std::fs::read_dir(&self.cas_root)? {
            let sub = sub?;
            if !sub.path().is_dir() {
                continue;
            }
            for entry in std::fs::read_dir(sub.path())? {
                let entry = entry?;
                let path = entry.path();
                if path.extension().and_then(|e| e.to_str()) != Some("chk") {
                    continue;
                }
                let Some(stem) = path.file_stem().and_then(|s| s.to_str()) else {
                    continue;
                };
                if !is_valid_hash(stem) {
                    continue;
                }
                let hash = stem.to_ascii_lowercase();
                let stored = entry.metadata()?.len();
                let is_encrypted = detect_senc(&path);
                let size = if is_encrypted {
                    stored.saturating_sub(32)
                } else {
                    stored
                };
                self.l2_metadata.insert(
                    hash,
                    Arc::new(CasEntry {
                        inner: Mutex::new(CasInner {
                            size_bytes: size,
                            stored_bytes: stored,
                            is_encrypted,
                            access_count: 0,
                            last_access: Instant::now(),
                            priority: CacheEntryPriority::Normal,
                            is_pinned: false,
                            is_dirty: false,
                            active_leases: 0,
                            ref_count: 1,
                        }),
                    }),
                );
                total = total.saturating_add(stored);
            }
        }
        self.total_l2_bytes.store(total, Ordering::Relaxed);
        Ok(())
    }

    fn load_cas_index(&self) {
        let index_path = self.cas_index_path();
        let Ok(bytes) = std::fs::read(&index_path) else {
            return;
        };
        let Ok(index) = serde_json::from_slice::<CasIndex>(&bytes) else {
            return; // corrupt sidecar must never prevent startup
        };
        for (key, hash) in &index.mappings {
            if self.get_cas_entry(hash).is_some() {
                self.mappings.insert(key.clone(), hash.clone());
            }
        }
        // Recompute refcounts from restored mappings (orphans keep 1).
        for r in self.l2_metadata.iter() {
            r.value().inner.lock().ref_count = 1;
        }
        let mut counts: HashMap<String, u32> = HashMap::new();
        for r in self.mappings.iter() {
            *counts.entry(r.value().clone()).or_insert(0) += 1;
        }
        for (hash, count) in counts {
            if let Some(entry) = self.get_cas_entry(&hash) {
                entry.inner.lock().ref_count = count.max(1);
            }
        }
        for hash in &index.pinned {
            if let Some(entry) = self.get_cas_entry(hash) {
                let mut inner = entry.inner.lock();
                inner.is_pinned = true;
                inner.priority = CacheEntryPriority::Pinned;
            }
        }
        for hash in &index.dirty {
            if let Some(entry) = self.get_cas_entry(hash) {
                entry.inner.lock().is_dirty = true;
            }
        }
    }

    /// Persists mappings + pinned/dirty flags to `cas-index.json`
    /// (atomic temp + rename). Best-effort, parity with .NET.
    fn save_cas_index(&self) {
        let _guard = self.index_lock.lock();
        let mut pinned: Vec<String> = Vec::new();
        let mut dirty: Vec<String> = Vec::new();
        for r in self.l2_metadata.iter() {
            let inner = r.value().inner.lock();
            if inner.is_pinned {
                pinned.push(r.key().clone());
            }
            if inner.is_dirty {
                dirty.push(r.key().clone());
            }
        }
        pinned.sort();
        dirty.sort();
        let index = CasIndex {
            mappings: self
                .mappings
                .iter()
                .map(|r| (r.key().clone(), r.value().clone()))
                .collect(),
            pinned,
            dirty,
        };
        let Ok(bytes) = serde_json::to_vec(&index) else {
            return;
        };
        let index_path = self.cas_index_path();
        let tmp_path = {
            let mut tmp = index_path.as_os_str().to_os_string();
            tmp.push(format!(".{}.tmp", random_suffix()));
            PathBuf::from(tmp)
        };
        if std::fs::write(&tmp_path, &bytes).is_ok()
            && std::fs::rename(&tmp_path, &index_path).is_err()
        {
            let _ = std::fs::remove_file(&tmp_path);
        }
    }

    fn make_key(account_id: &str, file_id: &str, block_idx: u64) -> String {
        format!(
            "{}:{}:{}",
            Self::sanitize_segment(account_id),
            Self::sanitize_segment(file_id),
            block_idx
        )
    }

    fn sanitize_segment(segment: &str) -> String {
        let digest = integrity::sha256_hex(segment.as_bytes());
        digest[..16].to_string()
    }
}

/// Free bytes available to the caller on the volume containing `path`
/// (`u64::MAX` when the query fails or is unsupported off Windows).
pub fn free_disk_space_bytes_for_path(path: &Path) -> u64 {
    #[cfg(windows)]
    {
        use std::os::windows::ffi::OsStrExt;
        use windows_sys::Win32::Storage::FileSystem::GetDiskFreeSpaceExW;

        let wide: Vec<u16> = path
            .as_os_str()
            .encode_wide()
            .chain(std::iter::once(0))
            .collect();
        let mut free_available: u64 = 0;
        let mut total_bytes: u64 = 0;
        let mut total_free: u64 = 0;
        // SAFETY: wide is NUL-terminated and outlives the call; all three
        // out-pointers reference valid u64 locals.
        let ok = unsafe {
            GetDiskFreeSpaceExW(
                wide.as_ptr(),
                &mut free_available,
                &mut total_bytes,
                &mut total_free,
            )
        };
        if ok != 0 {
            return free_available;
        }
        u64::MAX
    }
    #[cfg(not(windows))]
    {
        let _ = path;
        u64::MAX
    }
}

fn is_valid_hash(hash: &str) -> bool {
    hash.len() == 64 && hash.bytes().all(|b| b.is_ascii_hexdigit())
}

fn detect_senc(path: &Path) -> bool {
    let Ok(mut file) = std::fs::File::open(path) else {
        return false;
    };
    let mut magic = [0u8; 4];
    file.read_exact(&mut magic).is_ok() && &magic == integrity::SENC_MAGIC
}

fn random_suffix() -> String {
    use rand::RngCore;
    let mut bytes = [0u8; 8];
    rand::thread_rng().fill_bytes(&mut bytes);
    hex::encode(bytes)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn unique_temp_dir(test_name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "sora-engine-cache-{test_name}-{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).expect("create temp dir");
        dir
    }

    fn small_config(l1_bytes: u64, l2_bytes: u64) -> CacheConfig {
        CacheConfig {
            max_cache_bytes: l2_bytes,
            max_memory_cache_bytes: l1_bytes,
            block_size_bytes: 16,
            encrypt_at_rest: false,
            min_free_disk_space_bytes: 0,
        }
    }

    fn pattern(len: usize, seed: u8) -> Vec<u8> {
        (0..len).map(|i| seed.wrapping_add(i as u8)).collect()
    }

    fn count_chk_files(manager: &HybridCacheManager) -> usize {
        let mut count = 0;
        if let Ok(subs) = std::fs::read_dir(manager.cas_root()) {
            for sub in subs.flatten() {
                if let Ok(files) = std::fs::read_dir(sub.path()) {
                    for file in files.flatten() {
                        if file.path().extension().and_then(|e| e.to_str()) == Some("chk") {
                            count += 1;
                        }
                    }
                }
            }
        }
        count
    }

    #[test]
    fn l1_hit_l2_hit_and_miss_and_subrange() {
        let root = unique_temp_dir("hit-miss");
        let manager =
            HybridCacheManager::new(&root, small_config(4096, 4096), None).expect("manager");
        let data = pattern(64, 10);
        manager
            .write_range("acct", "file-a", 0, &data)
            .expect("write");

        // Warm range spanning blocks 0..1 is served (L1 hit path).
        let hit = manager
            .try_read_range("acct", "file-a", 5, 10)
            .expect("read range")
            .expect("range must hit");
        assert_eq!(hit, data[5..15]);
        assert!(manager.l1_hits() >= 1, "expected an L1 hit");

        // Cold L1 for this manager: clear RAM only, L2 must serve.
        let l1_before = manager.l1_hits();
        let l2_before = manager.l2_hits();
        manager.l1.clear();
        let hit2 = manager
            .try_read_range("acct", "file-a", 17, 12)
            .expect("read range 2")
            .expect("range must hit L2");
        assert_eq!(hit2, data[17..29]);
        assert!(manager.l2_hits() > l2_before, "expected an L2 hit");
        assert_eq!(manager.l1_hits(), l1_before);

        // Direct sub-block read at an unaligned offset.
        let mut buf = [0u8; 6];
        assert!(manager
            .read_block_range("acct", "file-a", 1, 3, &mut buf)
            .expect("direct read"));
        assert_eq!(buf, data[19..25]);

        // Unwritten file: clean miss, miss bytes recorded.
        let miss_before = manager.get_stats().cache_miss_bytes;
        assert!(manager
            .try_read_range("acct", "missing", 0, 32)
            .expect("read miss")
            .is_none());
        assert_eq!(manager.get_stats().cache_miss_bytes, miss_before + 32);

        // Partial range past the written data is a miss, not a short read.
        assert!(manager
            .try_read_range("acct", "file-a", 60, 16)
            .expect("read past end")
            .is_none());

        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn cas_dedup_stores_identical_blocks_once() {
        let root = unique_temp_dir("dedup");
        let manager =
            HybridCacheManager::new(&root, small_config(4096, 4096), None).expect("manager");
        let block = pattern(16, 77);
        manager
            .write_range("acct", "file-a", 0, &block)
            .expect("write a");
        manager
            .write_range("acct", "file-b", 0, &block)
            .expect("write b");

        let hash_a = manager
            .get_content_hash("acct", "file-a", 0)
            .expect("hash a");
        let hash_b = manager
            .get_content_hash("acct", "file-b", 0)
            .expect("hash b");
        assert_eq!(hash_a, hash_b);
        assert_eq!(hash_a, integrity::sha256_hex(&block));
        assert_eq!(manager.l2_block_count(), 1, "identical content stored once");
        assert_eq!(
            count_chk_files(&manager),
            1,
            "exactly one .chk blob on disk"
        );
        // Layout: cas/<first-2-hex>/<sha256>.chk
        let blob = manager
            .cas_root()
            .join(&hash_a[..2])
            .join(format!("{hash_a}.chk"));
        assert!(blob.exists(), "expected blob at {blob:?}");

        // Invalidating one file must not delete the shared blob.
        manager.invalidate_file("acct", "file-a");
        assert!(blob.exists());
        assert!(manager
            .try_read_range("acct", "file-b", 0, 16)
            .expect("read b after invalidate a")
            .is_some());

        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn eviction_protects_pinned_dirty_and_leased() {
        let root = unique_temp_dir("eviction");
        // L1 and L2 each hold four 16-byte blocks.
        let manager = HybridCacheManager::new(&root, small_config(64, 64), None).expect("manager");
        // f0 pinned, f1 dirty, f2 leased, f3 unprotected.
        for i in 0..4u8 {
            manager
                .write_range("acct", &format!("f{i}"), 0, &pattern(16, 100 + i))
                .expect("seed write");
        }
        manager.pin_block("acct", "f0", 0);
        manager.mark_dirty("acct", "f1", 0);
        manager.acquire_lease("acct", "f2", 0);

        // Push well past both caps with fresh unprotected blocks.
        for i in 4..10u8 {
            manager
                .write_range("acct", &format!("f{i}"), 0, &pattern(16, 100 + i))
                .expect("overflow write");
        }
        manager.evict_if_needed().expect("evict");

        // Strict invariants: protected blocks survive in L2 (and read back).
        for (file, seed) in [("f0", 100u8), ("f1", 101), ("f2", 102)] {
            let got = manager
                .try_read_range("acct", file, 0, 16)
                .expect("read protected")
                .unwrap_or_else(|| panic!("protected block {file} must survive eviction"));
            assert_eq!(got, pattern(16, seed));
            assert!(manager.get_content_hash("acct", file, 0).is_some());
        }
        // The unprotected blocks were evicted to make room.
        assert!(
            manager.get_content_hash("acct", "f3", 0).is_none(),
            "unprotected f3 should have been evicted"
        );

        // Releasing the lease + clearing dirty makes blocks evictable again,
        // while the pinned one still survives a forced sweep under disk
        // pressure (free=0 < floor) with an effectively unbounded cap.
        manager.release_lease("acct", "f2", 0);
        manager.clear_dirty("acct", "f1", 0);
        let evicted = manager.evict_l2_with_free_space(u64::MAX, 1_000_000, 0);
        assert!(evicted >= 2, "disk-pressure sweep evicted {evicted}");
        assert!(
            manager.get_content_hash("acct", "f0", 0).is_some(),
            "pinned block must survive even the disk-pressure sweep"
        );

        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn encrypted_at_rest_roundtrip_and_tamper_purge() {
        let root = unique_temp_dir("encrypted");
        let key = vec![9u8; 32];
        let mut config = small_config(4096, 4096);
        config.encrypt_at_rest = true;
        let manager = HybridCacheManager::new(&root, config, Some(key.clone())).expect("manager");
        assert!(manager.is_encrypt_at_rest());

        let data = pattern(16, 55);
        manager
            .write_range("acct", "secret", 0, &data)
            .expect("write");
        let hash = manager.get_content_hash("acct", "secret", 0).expect("hash");
        let blob_path = manager
            .cas_root()
            .join(&hash[..2])
            .join(format!("{hash}.chk"));
        let on_disk = std::fs::read(&blob_path).expect("read blob");
        assert_eq!(&on_disk[0..4], b"SENC", "blob must use SENC framing");
        // One 16-byte block (block size) + 32-byte SENC header.
        assert_eq!(on_disk.len(), 32 + 16);

        // Integrity passes, and a cold-L1 read decrypts correctly.
        let report = manager.verify_all_blocks();
        assert_eq!(report.total_blocks, 1);
        assert_eq!(report.verified, 1);
        assert_eq!(report.corrupted_purged, 0);
        manager.l1.clear();
        let got = manager
            .try_read_range("acct", "secret", 4, 10)
            .expect("read encrypted")
            .expect("encrypted hit");
        assert_eq!(got, data[4..14]);

        // Flip one ciphertext bit on disk: cold read must miss + purge,
        // never return corrupted bytes.
        let mut tampered = on_disk.clone();
        let last = tampered.len() - 1;
        tampered[last] ^= 0x01;
        std::fs::write(&blob_path, &tampered).expect("rewrite tampered blob");
        manager.l1.clear();
        assert!(manager
            .try_read_range("acct", "secret", 0, 16)
            .expect("read tampered")
            .is_none());
        assert!(!blob_path.exists(), "tampered blob must be purged");
        assert_eq!(manager.l2_block_count(), 0);

        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn verify_all_blocks_purges_corrupt_plaintext() {
        let root = unique_temp_dir("verify-plain");
        let manager =
            HybridCacheManager::new(&root, small_config(4096, 4096), None).expect("manager");
        manager
            .write_range("acct", "file", 0, &pattern(16, 3))
            .expect("write");
        let report = manager.verify_all_blocks();
        assert_eq!(report.verified, 1);
        assert_eq!(report.corrupted_purged, 0);

        // Corrupt the plaintext blob (SHA-256 no longer matches its name).
        let hash = manager.get_content_hash("acct", "file", 0).expect("hash");
        let blob_path = manager
            .cas_root()
            .join(&hash[..2])
            .join(format!("{hash}.chk"));
        let mut bytes = std::fs::read(&blob_path).expect("read blob");
        bytes[0] ^= 0xFF;
        std::fs::write(&blob_path, &bytes).expect("corrupt blob");

        let report = manager.verify_all_blocks();
        assert_eq!(report.total_blocks, 1);
        assert_eq!(report.verified, 0);
        assert_eq!(report.corrupted_purged, 1);
        assert_eq!(report.purged_hashes, vec![hash.clone()]);
        assert!(!blob_path.exists(), "corrupt blob must be purged by verify");
        assert_eq!(manager.l2_block_count(), 0);
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn reopen_restores_mappings_pins_and_dirty() {
        let root = unique_temp_dir("reopen");
        let config = small_config(4096, 4096);
        {
            let manager = HybridCacheManager::new(&root, config, None).expect("manager");
            manager
                .write_range("acct", "pinned-file", 0, &pattern(16, 21))
                .expect("write pinned");
            manager
                .write_range("acct", "dirty-file", 0, &pattern(16, 22))
                .expect("write dirty");
            manager.pin_block("acct", "pinned-file", 0);
            manager.mark_dirty("acct", "dirty-file", 0);
        }
        let manager = HybridCacheManager::new(&root, config, None).expect("reopened");
        assert_eq!(manager.l2_block_count(), 2);
        let pinned_hash = manager
            .get_content_hash("acct", "pinned-file", 0)
            .expect("pinned mapping restored");
        let dirty_hash = manager
            .get_content_hash("acct", "dirty-file", 0)
            .expect("dirty mapping restored");
        // Pins/dirty survive the restart via cas-index.json, so a forced
        // sweep (zero cap, zero free disk) evicts nothing at all.
        let evicted = manager.evict_l2_with_free_space(0, 1_000_000, 0);
        assert_eq!(evicted, 0, "pinned and dirty blocks must both be protected");
        assert!(manager.get_cas_entry(&pinned_hash).is_some());
        assert!(manager.get_cas_entry(&dirty_hash).is_some());
        assert_eq!(manager.list_dirty_entries().len(), 1);

        // Clearing the restored dirty flag makes that block evictable,
        // while the restored pin still protects its block.
        manager.clear_dirty_by_hash(&dirty_hash);
        let evicted = manager.evict_l2_with_free_space(0, 1_000_000, 0);
        assert_eq!(evicted, 1);
        assert!(manager.get_cas_entry(&pinned_hash).is_some());
        assert!(manager.get_cas_entry(&dirty_hash).is_none());

        let _ = std::fs::remove_dir_all(&root);
    }
}
