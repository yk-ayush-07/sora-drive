//! Write-through/write-back synchronization with WAL durability and the
//! priority sync queue.
//!
//! Parity with the .NET `WriteCacheEngine` + `UploadQueueManager`:
//!
//! * `WriteThrough` uploads and awaits the server acknowledgement before
//!   returning `CloudAcked`.
//! * `WriteBack` journals the write intent durably (binary WAL frames via
//!   [`crate::journal`]), marks the cache block dirty, and returns
//!   `PendingLocalDirty`; a coalescing background flusher uploads later,
//!   clearing dirty state only after the server acks.
//! * HTTP 412 generation conflicts are journaled as `Conflict` records and
//!   returned as [`WriteSyncState::Conflict`] — a diverged remote object is
//!   never silently overwritten, and the conflict stays visible via
//!   [`WriteCacheEngine::conflicts`] instead of being discarded.
//! * [`WriteCacheEngine::recover_pending_writes`] replays un-acked journal
//!   writes after a crash and re-enqueues them as dirty pending writes.

use std::collections::{HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::time::Duration;

use base64::{engine::general_purpose::STANDARD, Engine as _};
use parking_lot::Mutex;
use serde::{Deserialize, Serialize};

use crate::cache::HybridCacheManager;
use crate::cloud_storage::{CloudStorageClient, ObjectMetadata};
use crate::config::CacheWriteMode;
use crate::error::{Result, SoraError};
use crate::integrity;
use crate::journal::WriteAheadJournal;
use crate::telemetry::MetricsCollector;

/// Result of a write-through / write-back operation (C# `WriteSyncState`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum WriteSyncState {
    /// Written locally only; dirty and pending cloud upload (WriteBack).
    PendingLocalDirty,
    /// Durably uploaded and server acknowledged.
    CloudAcked,
    /// Remote generation diverged (HTTP 412); write blocked by conflict.
    Conflict,
    /// Upload failed after retries; local dirty state is preserved.
    Failed,
}

/// Journal operation type (C# `WriteOpType`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum WriteOpType {
    Write,
    Ack,
    Conflict,
}

fn default_op_write() -> WriteOpType {
    WriteOpType::Write
}

/// One WAL record for a block write (C# `WriteJournalRecord`). Serialized as
/// the payload of a binary journal frame; the data itself is carried
/// (base64) so crash recovery does not depend on the cache still holding
/// the block.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct WriteJournalRecord {
    pub account_id: String,
    pub file_id: String,
    pub remote_path: String,
    pub offset: i64,
    pub length: i64,
    pub block_index: i64,
    pub content_hash: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub expected_remote_etag: Option<String>,
    #[serde(default = "default_op_write")]
    pub op_type: WriteOpType,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub expected_generation: Option<String>,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub data_base64: String,
}

impl WriteJournalRecord {
    fn key(&self) -> String {
        format!(
            "{}:{}:{}:{}",
            self.account_id, self.file_id, self.block_index, self.offset
        )
    }

    fn pending_key(&self) -> String {
        format!("{}:{}:{}", self.account_id, self.file_id, self.block_index)
    }
}

#[derive(Debug, Clone)]
struct PendingWrite {
    record: WriteJournalRecord,
    data: Vec<u8>,
}

/// Resolves an account id to its cloud client.
pub type CloudResolver = Arc<dyn Fn(&str) -> Option<Arc<dyn CloudStorageClient>> + Send + Sync>;

/// Write-back / write-through engine (C# `WriteCacheEngine`).
pub struct WriteCacheEngine {
    resolver: CloudResolver,
    cache: Arc<HybridCacheManager>,
    journal: Arc<Mutex<WriteAheadJournal>>,
    metrics: Option<Arc<MetricsCollector>>,
    mode: CacheWriteMode,
    pending: Arc<Mutex<HashMap<String, PendingWrite>>>,
    conflicts: Arc<Mutex<Vec<WriteJournalRecord>>>,
    flush_interval: Duration,
    upload_attempts: usize,
    flusher: Mutex<Option<tokio::task::AbortHandle>>,
    stopped: Arc<AtomicBool>,
}

impl std::fmt::Debug for WriteCacheEngine {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("WriteCacheEngine")
            .field("mode", &self.mode)
            .field("pending", &self.pending.lock().len())
            .finish_non_exhaustive()
    }
}

impl WriteCacheEngine {
    /// Opens (or creates) the WAL at `journal_path` and builds the engine.
    /// The background flusher starts only when called inside a Tokio runtime
    /// (see [`WriteCacheEngine::start_flusher`]); deterministic callers use
    /// [`WriteCacheEngine::flush_file`] / [`WriteCacheEngine::flush_all`].
    pub fn new(
        resolver: CloudResolver,
        cache: Arc<HybridCacheManager>,
        journal_path: impl AsRef<Path>,
        metrics: Option<Arc<MetricsCollector>>,
        mode: CacheWriteMode,
    ) -> Result<Self> {
        let journal = WriteAheadJournal::open(journal_path)?;
        let engine = WriteCacheEngine {
            resolver,
            cache,
            journal: Arc::new(Mutex::new(journal)),
            metrics,
            mode,
            pending: Arc::new(Mutex::new(HashMap::new())),
            conflicts: Arc::new(Mutex::new(Vec::new())),
            flush_interval: Duration::from_millis(250),
            upload_attempts: 3,
            flusher: Mutex::new(None),
            stopped: Arc::new(AtomicBool::new(false)),
        };
        engine.start_flusher_if_runtime();
        Ok(engine)
    }

    pub fn with_flush_interval(mut self, interval: Duration) -> Self {
        self.flush_interval = interval;
        self
    }

    pub fn with_upload_attempts(mut self, attempts: usize) -> Self {
        self.upload_attempts = attempts.max(1);
        self
    }

    pub fn mode(&self) -> CacheWriteMode {
        self.mode
    }

    pub fn journal_path(&self) -> PathBuf {
        self.journal.lock().path().to_path_buf()
    }

    fn start_flusher_if_runtime(&self) {
        if tokio::runtime::Handle::try_current().is_err() {
            return;
        }
        self.start_flusher();
    }

    /// Starts the coalescing background flusher (idempotent).
    pub fn start_flusher(&self) {
        if self.flusher.lock().is_some() {
            return;
        }
        let pending = self.pending.clone();
        let stopped = self.stopped.clone();
        let interval = self.flush_interval;
        // The flusher drives the same code path as flush_all but through a
        // weak self-reference injected below; to avoid a reference cycle we
        // run it via a spawned task holding a clone of the shared state.
        let shared = self.shared_state();
        let handle = tokio::spawn(async move {
            let mut ticker = tokio::time::interval(interval);
            ticker.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);
            loop {
                ticker.tick().await;
                if stopped.load(Ordering::Relaxed) {
                    break;
                }
                let _ = flush_shared(&shared, &pending).await;
            }
        });
        *self.flusher.lock() = Some(handle.abort_handle());
    }

    /// Stops the background flusher.
    pub fn stop(&self) {
        self.stopped.store(true, Ordering::Relaxed);
        if let Some(handle) = self.flusher.lock().take() {
            handle.abort();
        }
    }

    fn shared_state(&self) -> SharedState {
        SharedState {
            resolver: self.resolver.clone(),
            cache: self.cache.clone(),
            journal: self.journal.clone(),
            metrics: self.metrics.clone(),
            conflicts: self.conflicts.clone(),
            upload_attempts: self.upload_attempts,
        }
    }

    fn append_record(&self, record: &WriteJournalRecord) -> Result<u64> {
        let payload = serde_json::to_vec(record).map_err(|e| SoraError::Json(e.to_string()))?;
        self.journal.lock().append(&payload)
    }

    /// Writes one block (C# `WriteAsync`).
    ///
    /// WriteThrough uploads and awaits the ack before returning
    /// `CloudAcked`; WriteBack journals durably, marks dirty, and returns
    /// `PendingLocalDirty`. A 412 in either mode returns `Conflict` (and is
    /// journaled as such), never an overwrite.
    #[allow(clippy::too_many_arguments)]
    pub async fn write(
        &self,
        account_id: &str,
        file_id: &str,
        remote_path: &str,
        offset: i64,
        data: &[u8],
        block_index: i64,
        expected_remote_etag: Option<&str>,
        expected_generation: Option<&str>,
    ) -> Result<WriteSyncState> {
        if account_id.is_empty() || file_id.is_empty() {
            return Err(SoraError::InvalidArgument(
                "account_id and file_id are required".to_string(),
            ));
        }
        if data.is_empty() {
            return Ok(WriteSyncState::Failed);
        }
        if offset < 0 {
            return Err(SoraError::InvalidArgument(
                "offset must be >= 0".to_string(),
            ));
        }

        let record = WriteJournalRecord {
            account_id: account_id.to_string(),
            file_id: file_id.to_string(),
            remote_path: remote_path.to_string(),
            offset,
            length: data.len() as i64,
            block_index,
            content_hash: integrity::sha256_hex(data),
            expected_remote_etag: expected_remote_etag.map(str::to_string),
            op_type: WriteOpType::Write,
            expected_generation: expected_generation.map(str::to_string),
            data_base64: STANDARD.encode(data),
        };

        // 1. Local cache first.
        self.cache
            .write_range(account_id, file_id, offset as u64, data)?;

        // 2. Durable journal intent (the WAL append syncs to disk).
        let sequence = self.append_record(&record)?;
        let _ = sequence;

        if self.mode == CacheWriteMode::WriteThrough {
            let shared = self.shared_state();
            return match upload_with_retry(
                &shared,
                account_id,
                remote_path,
                data,
                expected_generation,
            )
            .await
            {
                Ok(_) => {
                    let mut ack = record.clone();
                    ack.op_type = WriteOpType::Ack;
                    self.append_record(&ack)?;
                    Ok(WriteSyncState::CloudAcked)
                }
                Err(error) if error.is_precondition_failed() => {
                    let mut conflict = record.clone();
                    conflict.op_type = WriteOpType::Conflict;
                    self.append_record(&conflict)?;
                    self.conflicts.lock().push(conflict);
                    Ok(WriteSyncState::Conflict)
                }
                Err(error) if error.is_cancelled() => Err(error),
                Err(_) => Ok(WriteSyncState::Failed),
            };
        }

        // WriteBack: mark dirty (prevents eviction), track pending, report.
        self.cache
            .mark_dirty(account_id, file_id, block_index as u64);
        self.pending.lock().insert(
            record.pending_key(),
            PendingWrite {
                record,
                data: data.to_vec(),
            },
        );
        if let Some(metrics) = &self.metrics {
            metrics.add_pending_write_back_bytes(data.len() as u64);
        }
        Ok(WriteSyncState::PendingLocalDirty)
    }

    /// Flushes all pending writes for one file (C# `FlushFileAsync`).
    pub async fn flush_file(&self, account_id: &str, file_id: &str) -> Result<WriteSyncState> {
        let prefix = format!("{account_id}:{file_id}:");
        let pendings: Vec<PendingWrite> = {
            let pending = self.pending.lock();
            let mut selected: Vec<PendingWrite> = pending
                .iter()
                .filter(|(key, _)| key.starts_with(&prefix))
                .map(|(_, p)| p.clone())
                .collect();
            selected.sort_by_key(|p| p.record.block_index);
            selected
        };
        if pendings.is_empty() {
            return Ok(WriteSyncState::CloudAcked);
        }
        // Coalesce consecutive blocks of this file into one upload basis:
        // blocks are uploaded in order and each ack is journaled only after
        // the server confirms durable storage.
        let shared = self.shared_state();
        let mut overall = WriteSyncState::CloudAcked;
        for pending in pendings {
            match flush_one(&shared, &self.pending, &self.conflicts, &pending).await {
                FlushOutcome::Acked => {}
                FlushOutcome::Conflict => overall = WriteSyncState::Conflict,
                FlushOutcome::Failed => {
                    if overall != WriteSyncState::Conflict {
                        overall = WriteSyncState::Failed;
                    }
                }
            }
        }
        Ok(overall)
    }

    /// Flushes every pending file (coalesced per file, blocks in order).
    pub async fn flush_all(&self) -> WriteSyncState {
        let files: Vec<(String, String)> = {
            let pending = self.pending.lock();
            pending
                .values()
                .map(|p| (p.record.account_id.clone(), p.record.file_id.clone()))
                .collect::<HashSet<_>>()
                .into_iter()
                .collect()
        };
        let mut overall = WriteSyncState::CloudAcked;
        for (account_id, file_id) in files {
            match self.flush_file(&account_id, &file_id).await {
                Ok(WriteSyncState::Conflict) => overall = WriteSyncState::Conflict,
                Ok(state)
                    if state == WriteSyncState::Failed && overall != WriteSyncState::Conflict =>
                {
                    overall = WriteSyncState::Failed
                }
                Ok(_) => {}
                Err(_) => overall = WriteSyncState::Failed,
            }
        }
        overall
    }

    /// Crash recovery (C# `RecoverPendingWritesAsync`): replay the WAL and
    /// re-enqueue every `Write` record that lacks a matching `Ack` and was
    /// not already journaled as a `Conflict`. Returns the recovered count.
    pub fn recover_pending_writes(&self) -> Result<usize> {
        let entries = self.journal.lock().replay()?;
        let mut writes: Vec<WriteJournalRecord> = Vec::new();
        let mut acked: HashSet<String> = HashSet::new();
        let mut conflicted: HashSet<String> = HashSet::new();
        // Records sharing a key supersede by sequence order: an Ack/Conflict
        // later in the WAL settles the earlier Write.
        for entry in &entries {
            let Ok(record) = serde_json::from_slice::<WriteJournalRecord>(&entry.payload) else {
                continue;
            };
            match record.op_type {
                WriteOpType::Write => writes.push(record),
                WriteOpType::Ack => {
                    acked.insert(record.key());
                }
                WriteOpType::Conflict => {
                    conflicted.insert(record.key());
                }
            }
        }

        let mut recovered = 0usize;
        let latest_conflicts: Vec<WriteJournalRecord> = Vec::new();
        let _ = latest_conflicts;
        for write in &writes {
            if acked.contains(&write.key()) || conflicted.contains(&write.key()) {
                continue;
            }
            // Prefer the journaled bytes; fall back to the cache block.
            let data = if !write.data_base64.is_empty() {
                STANDARD.decode(&write.data_base64).unwrap_or_default()
            } else {
                let mut buffer = vec![0u8; write.length.max(0) as usize];
                match self.cache.read_block_range(
                    &write.account_id,
                    &write.file_id,
                    write.block_index as u64,
                    0,
                    &mut buffer,
                ) {
                    Ok(true) => buffer,
                    _ => Vec::new(),
                }
            };
            if data.is_empty() {
                continue;
            }
            self.cache
                .mark_dirty(&write.account_id, &write.file_id, write.block_index as u64);
            self.pending.lock().insert(
                write.pending_key(),
                PendingWrite {
                    record: write.clone(),
                    data: data.clone(),
                },
            );
            if let Some(metrics) = &self.metrics {
                metrics.add_pending_write_back_bytes(data.len() as u64);
            }
            recovered += 1;
        }
        Ok(recovered)
    }

    /// Number of pending (un-acked) dirty blocks.
    pub fn pending_count(&self) -> usize {
        self.pending.lock().len()
    }

    /// Total bytes of pending write-back writes.
    pub fn pending_bytes(&self) -> i64 {
        self.pending
            .lock()
            .values()
            .map(|p| p.data.len() as i64)
            .sum()
    }

    /// Journaled conflict records preserved for caller reconciliation.
    pub fn conflicts(&self) -> Vec<WriteJournalRecord> {
        self.conflicts.lock().clone()
    }
}

impl Drop for WriteCacheEngine {
    fn drop(&mut self) {
        self.stopped.store(true, Ordering::Relaxed);
        if let Some(handle) = self.flusher.lock().take() {
            handle.abort();
        }
    }
}

#[derive(Clone)]
struct SharedState {
    resolver: CloudResolver,
    cache: Arc<HybridCacheManager>,
    journal: Arc<Mutex<WriteAheadJournal>>,
    metrics: Option<Arc<MetricsCollector>>,
    conflicts: Arc<Mutex<Vec<WriteJournalRecord>>>,
    upload_attempts: usize,
}

enum FlushOutcome {
    Acked,
    Conflict,
    Failed,
}

async fn flush_shared(
    shared: &SharedState,
    pending: &Arc<Mutex<HashMap<String, PendingWrite>>>,
) -> Result<WriteSyncState> {
    let files: Vec<(String, String)> = {
        let lock = pending.lock();
        lock.values()
            .map(|p| (p.record.account_id.clone(), p.record.file_id.clone()))
            .collect::<HashSet<_>>()
            .into_iter()
            .collect()
    };
    let mut overall = WriteSyncState::CloudAcked;
    for (account_id, file_id) in files {
        let prefix = format!("{account_id}:{file_id}:");
        let mut pendings: Vec<PendingWrite> = {
            let lock = pending.lock();
            lock.iter()
                .filter(|(key, _)| key.starts_with(&prefix))
                .map(|(_, p)| p.clone())
                .collect()
        };
        pendings.sort_by_key(|p| p.record.block_index);
        for p in pendings {
            match flush_one(shared, pending, &shared.conflicts, &p).await {
                FlushOutcome::Acked => {}
                FlushOutcome::Conflict => overall = WriteSyncState::Conflict,
                FlushOutcome::Failed => {
                    if overall != WriteSyncState::Conflict {
                        overall = WriteSyncState::Failed;
                    }
                }
            }
        }
    }
    Ok(overall)
}

async fn flush_one(
    shared: &SharedState,
    pending: &Arc<Mutex<HashMap<String, PendingWrite>>>,
    conflicts: &Arc<Mutex<Vec<WriteJournalRecord>>>,
    pending_write: &PendingWrite,
) -> FlushOutcome {
    let record = &pending_write.record;
    match upload_with_retry(
        shared,
        &record.account_id,
        &record.remote_path,
        &pending_write.data,
        record.expected_generation.as_deref(),
    )
    .await
    {
        Ok(_) => {
            let mut ack = record.clone();
            ack.op_type = WriteOpType::Ack;
            append_shared(shared, &ack);
            pending.lock().remove(&record.pending_key());
            shared.cache.clear_dirty(
                &record.account_id,
                &record.file_id,
                record.block_index as u64,
            );
            if let Some(metrics) = &shared.metrics {
                metrics.sub_pending_write_back_bytes(pending_write.data.len() as u64);
            }
            FlushOutcome::Acked
        }
        Err(error) if error.is_precondition_failed() => {
            // HTTP 412: journal the conflict, drop the pending write (the
            // conflict record + preserved record keep it reconcilable), and
            // never overwrite the diverged remote object.
            let mut conflict = record.clone();
            conflict.op_type = WriteOpType::Conflict;
            append_shared(shared, &conflict);
            conflicts.lock().push(conflict);
            if pending.lock().remove(&record.pending_key()).is_some() {
                shared.cache.clear_dirty(
                    &record.account_id,
                    &record.file_id,
                    record.block_index as u64,
                );
                if let Some(metrics) = &shared.metrics {
                    metrics.sub_pending_write_back_bytes(pending_write.data.len() as u64);
                }
            }
            FlushOutcome::Conflict
        }
        Err(_) => FlushOutcome::Failed,
    }
}

fn append_shared(shared: &SharedState, record: &WriteJournalRecord) {
    if let Ok(payload) = serde_json::to_vec(record) {
        let _ = shared.journal.lock().append(&payload);
    }
}

async fn upload_with_retry(
    shared: &SharedState,
    account_id: &str,
    remote_path: &str,
    data: &[u8],
    expected_generation: Option<&str>,
) -> Result<ObjectMetadata> {
    let client = shared.resolver.as_ref()(account_id).ok_or_else(|| {
        SoraError::Internal(format!("no cloud provider for account '{account_id}'"))
    })?;
    let object = remote_path
        .rsplit(['\\', '/'])
        .next()
        .unwrap_or(remote_path);
    let object = if object.is_empty() {
        remote_path
    } else {
        object
    };
    let mut attempt = 0usize;
    loop {
        match client
            .update_with_generation(object, data.to_vec(), expected_generation)
            .await
        {
            Ok(metadata) => return Ok(metadata),
            Err(error) if error.is_precondition_failed() || error.is_cancelled() => {
                return Err(error)
            }
            Err(error) => {
                attempt += 1;
                if attempt >= shared.upload_attempts {
                    return Err(error);
                }
                tokio::time::sleep(Duration::from_millis(10 * (1u64 << attempt.min(4)))).await;
            }
        }
    }
}

// ---------------------------------------------------------------------------
// SyncQueue
// ---------------------------------------------------------------------------

/// Sync priority (C# `SyncPriority`).
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
pub enum SyncPriority {
    Foreground,
    #[default]
    Normal,
    Background,
}

impl SyncPriority {
    pub fn rank(&self) -> i32 {
        match self {
            SyncPriority::Foreground => 0,
            SyncPriority::Normal => 1,
            SyncPriority::Background => 2,
        }
    }
}

/// Kind of a queued sync operation.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum SyncOpKind {
    Upsert,
    Delete,
}

/// One queued sync operation.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct SyncOp {
    #[serde(default)]
    pub id: String,
    pub account_id: String,
    pub file_id: String,
    #[serde(default)]
    pub remote_path: String,
    #[serde(default = "default_op_kind")]
    pub kind: SyncOpKind,
    #[serde(default)]
    pub priority: SyncPriority,
    #[serde(default)]
    pub data_base64: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub expected_generation: Option<String>,
    /// Monotonic enqueue sequence (FIFO within a priority).
    #[serde(default)]
    pub sequence: u64,
}

fn default_op_kind() -> SyncOpKind {
    SyncOpKind::Upsert
}

impl SyncOp {
    pub fn upsert(
        account_id: impl Into<String>,
        file_id: impl Into<String>,
        remote_path: impl Into<String>,
        data: Vec<u8>,
        priority: SyncPriority,
    ) -> Self {
        SyncOp {
            id: String::new(),
            account_id: account_id.into(),
            file_id: file_id.into(),
            remote_path: remote_path.into(),
            kind: SyncOpKind::Upsert,
            priority,
            data_base64: STANDARD.encode(data),
            expected_generation: None,
            sequence: 0,
        }
    }

    pub fn delete(
        account_id: impl Into<String>,
        file_id: impl Into<String>,
        remote_path: impl Into<String>,
        priority: SyncPriority,
    ) -> Self {
        SyncOp {
            id: String::new(),
            account_id: account_id.into(),
            file_id: file_id.into(),
            remote_path: remote_path.into(),
            kind: SyncOpKind::Delete,
            priority,
            data_base64: String::new(),
            expected_generation: None,
            sequence: 0,
        }
    }

    pub fn data(&self) -> Vec<u8> {
        STANDARD.decode(&self.data_base64).unwrap_or_default()
    }
}

#[derive(Debug)]
struct SyncQueueInner {
    ops: Vec<SyncOp>,
    next_sequence: u64,
}

/// Priority queue with pause/resume and offline queueing (C#
/// `UploadQueueManager` control surface). Pausing holds only `Background`
/// operations; offline mode holds everything — operations are retained,
/// never discarded, and drain in priority/FIFO order once resumed.
#[derive(Debug)]
pub struct SyncQueue {
    inner: Mutex<SyncQueueInner>,
    paused: AtomicBool,
    offline: AtomicBool,
}

impl SyncQueue {
    pub fn new() -> Self {
        SyncQueue {
            inner: Mutex::new(SyncQueueInner {
                ops: Vec::new(),
                next_sequence: 1,
            }),
            paused: AtomicBool::new(false),
            offline: AtomicBool::new(false),
        }
    }

    /// Enqueues an operation and returns its id (generated when empty).
    /// Duplicate (account, file, kind) ops coalesce by replacing the queued
    /// payload in place, keeping FIFO position.
    pub fn enqueue(&self, mut op: SyncOp) -> String {
        let mut inner = self.inner.lock();
        if let Some(existing) = inner.ops.iter_mut().find(|existing| {
            existing.account_id == op.account_id
                && existing.file_id == op.file_id
                && existing.kind == op.kind
        }) {
            let id = existing.id.clone();
            op.id = id.clone();
            op.sequence = existing.sequence;
            *existing = op;
            return id;
        }
        let sequence = inner.next_sequence;
        inner.next_sequence += 1;
        op.sequence = sequence;
        if op.id.is_empty() {
            op.id = format!("op-{sequence}");
        }
        let id = op.id.clone();
        inner.ops.push(op);
        id
    }

    fn is_allowed(&self, op: &SyncOp) -> bool {
        if self.offline.load(Ordering::Relaxed) {
            return false;
        }
        if self.paused.load(Ordering::Relaxed) && op.priority == SyncPriority::Background {
            return false;
        }
        true
    }

    /// Removes and returns the next runnable operation: highest priority
    /// first, FIFO within a priority, honoring pause/offline gates. Returns
    /// `None` (retaining the queue) when nothing may run yet.
    pub fn pop_next(&self) -> Option<SyncOp> {
        let mut inner = self.inner.lock();
        let best = inner
            .ops
            .iter()
            .enumerate()
            .filter(|(_, op)| self.is_allowed(op))
            .min_by_key(|(_, op)| (op.priority.rank(), op.sequence))
            .map(|(index, _)| index)?;
        Some(inner.ops.remove(best))
    }

    /// Snapshot of queued ops in would-run order (ignoring pause/offline),
    /// for inspection/UAT.
    pub fn peek_ordered(&self) -> Vec<SyncOp> {
        let inner = self.inner.lock();
        let mut ops = inner.ops.clone();
        ops.sort_by_key(|op| (op.priority.rank(), op.sequence));
        ops
    }

    pub fn len(&self) -> usize {
        self.inner.lock().ops.len()
    }

    pub fn is_empty(&self) -> bool {
        self.len() == 0
    }

    pub fn contains(&self, id: &str) -> bool {
        self.inner.lock().ops.iter().any(|op| op.id == id)
    }

    /// Cancels (removes) one queued operation; returns whether it existed.
    pub fn cancel(&self, id: &str) -> bool {
        let mut inner = self.inner.lock();
        if let Some(pos) = inner.ops.iter().position(|op| op.id == id) {
            inner.ops.remove(pos);
            true
        } else {
            false
        }
    }

    /// Removes all finished/queued ops (explicit discard; never implicit).
    pub fn clear(&self) {
        self.inner.lock().ops.clear();
    }

    pub fn pause(&self) {
        self.paused.store(true, Ordering::Relaxed);
    }

    pub fn resume(&self) {
        self.paused.store(false, Ordering::Relaxed);
    }

    pub fn is_paused(&self) -> bool {
        self.paused.load(Ordering::Relaxed)
    }

    /// Enters offline mode: ops keep queueing locally, none are discarded.
    pub fn enter_offline(&self) {
        self.offline.store(true, Ordering::Relaxed);
    }

    pub fn exit_offline(&self) {
        self.offline.store(false, Ordering::Relaxed);
    }

    pub fn is_offline(&self) -> bool {
        self.offline.load(Ordering::Relaxed)
    }

    /// Background-sync status label (C# `ComputeBackgroundStatus`).
    pub fn status(&self) -> String {
        if self.is_offline() {
            return "Offline (queueing)".to_string();
        }
        if self.is_paused() {
            return "Paused".to_string();
        }
        let pending = self.len();
        if pending == 0 {
            "Idle".to_string()
        } else {
            format!("Syncing (0 active, {pending} pending)")
        }
    }
}

impl Default for SyncQueue {
    fn default() -> Self {
        Self::new()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::cache::CacheConfig;
    use std::sync::atomic::AtomicUsize;

    fn unique_temp_dir(test_name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "sora-engine-sync-{test_name}-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0)
        ));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).expect("create temp dir");
        dir
    }

    fn test_cache(root: &Path) -> Arc<HybridCacheManager> {
        Arc::new(
            HybridCacheManager::new(
                root,
                CacheConfig {
                    max_cache_bytes: 1 << 20,
                    max_memory_cache_bytes: 1 << 20,
                    block_size_bytes: 16,
                    encrypt_at_rest: false,
                    min_free_disk_space_bytes: 0,
                },
                None,
            )
            .expect("cache"),
        )
    }

    /// In-memory cloud fake honoring generation preconditions.
    #[derive(Default)]
    struct FakeCloud {
        objects: Mutex<HashMap<String, (Vec<u8>, String)>>,
        uploads: AtomicUsize,
    }

    impl FakeCloud {
        fn seeded(object: &str, data: &[u8], generation: &str) -> Arc<FakeCloud> {
            let fake = Arc::new(FakeCloud::default());
            fake.objects
                .lock()
                .insert(object.to_string(), (data.to_vec(), generation.to_string()));
            fake
        }

        fn object(&self, object: &str) -> Option<(Vec<u8>, String)> {
            self.objects.lock().get(object).cloned()
        }
    }

    #[async_trait::async_trait]
    impl CloudStorageClient for FakeCloud {
        async fn upload_new(&self, object: &str, data: Vec<u8>) -> Result<ObjectMetadata> {
            self.uploads.fetch_add(1, Ordering::Relaxed);
            let mut objects = self.objects.lock();
            if objects.contains_key(object) {
                return Err(SoraError::precondition_failed(
                    Some(object.to_string()),
                    Some("0".to_string()),
                ));
            }
            objects.insert(object.to_string(), (data.clone(), "1".to_string()));
            Ok(ObjectMetadata {
                name: object.to_string(),
                generation: Some("1".to_string()),
                ..ObjectMetadata::default()
            })
        }

        async fn update_with_generation(
            &self,
            object: &str,
            data: Vec<u8>,
            expected_generation: Option<&str>,
        ) -> Result<ObjectMetadata> {
            self.uploads.fetch_add(1, Ordering::Relaxed);
            let mut objects = self.objects.lock();
            if let Some(expected) = expected_generation {
                match objects.get(object) {
                    Some((_, generation)) if generation == expected => {}
                    _ => {
                        return Err(SoraError::precondition_failed(
                            Some(object.to_string()),
                            Some(expected.to_string()),
                        ))
                    }
                }
            }
            let next_generation = objects
                .get(object)
                .map(|(_, g)| {
                    g.parse::<u64>()
                        .map(|n| (n + 1).to_string())
                        .unwrap_or_else(|_| "2".to_string())
                })
                .unwrap_or_else(|| "1".to_string());
            objects.insert(object.to_string(), (data, next_generation.clone()));
            Ok(ObjectMetadata {
                name: object.to_string(),
                generation: Some(next_generation),
                ..ObjectMetadata::default()
            })
        }

        async fn read_range_from_generation(
            &self,
            object: &str,
            generation: &str,
            start: u64,
            end_inclusive: u64,
        ) -> Result<Vec<u8>> {
            let objects = self.objects.lock();
            let (data, gen) = objects
                .get(object)
                .ok_or_else(|| SoraError::NotFound(object.to_string()))?;
            if gen != generation {
                return Err(SoraError::precondition_failed(
                    Some(object.to_string()),
                    Some(generation.to_string()),
                ));
            }
            Ok(data[start as usize..=(end_inclusive as usize).min(data.len() - 1)].to_vec())
        }

        async fn resumable_upload(
            &self,
            object: &str,
            data: Vec<u8>,
            _chunk_size: usize,
            expected_generation: Option<&str>,
        ) -> Result<ObjectMetadata> {
            self.update_with_generation(object, data, expected_generation)
                .await
        }
    }

    fn resolver_for(fake: Arc<FakeCloud>) -> CloudResolver {
        Arc::new(move |_account: &str| Some(fake.clone() as Arc<dyn CloudStorageClient>))
    }

    #[tokio::test(flavor = "current_thread")]
    async fn write_through_uploads_and_acks_before_returning() {
        let root = unique_temp_dir("writethrough");
        let cache = test_cache(&root);
        let fake = Arc::new(FakeCloud::default());
        let engine = WriteCacheEngine::new(
            resolver_for(fake.clone()),
            cache.clone(),
            root.join("wal.srwl"),
            None,
            CacheWriteMode::WriteThrough,
        )
        .expect("engine")
        .with_upload_attempts(2);
        engine.stop(); // deterministic: no background interference

        let state = engine
            .write(
                "acct",
                "file-1",
                "folder/file-1.bin",
                0,
                b"through-data-1234",
                0,
                None,
                None,
            )
            .await
            .expect("write");
        assert_eq!(state, WriteSyncState::CloudAcked);
        assert_eq!(
            fake.object("file-1.bin").map(|(d, _)| d),
            Some(b"through-data-1234".to_vec())
        );
        assert_eq!(engine.pending_count(), 0);

        // Journal holds Write + Ack.
        let records: Vec<WriteJournalRecord> = engine
            .journal
            .lock()
            .replay()
            .expect("replay")
            .iter()
            .filter_map(|e| serde_json::from_slice(&e.payload).ok())
            .collect();
        assert_eq!(records.len(), 2);
        assert_eq!(records[0].op_type, WriteOpType::Write);
        assert_eq!(records[1].op_type, WriteOpType::Ack);
        let _ = std::fs::remove_dir_all(&root);
    }

    #[tokio::test(flavor = "current_thread")]
    async fn write_back_wal_crash_recovery_reenqueues_and_flushes() {
        let root = unique_temp_dir("writeback");
        let cache = test_cache(&root);
        let fake = Arc::new(FakeCloud::default());
        let journal_path = root.join("wal.srwl");

        // First engine "crashes" after a WriteBack write (no flush).
        {
            let engine = WriteCacheEngine::new(
                resolver_for(fake.clone()),
                cache.clone(),
                &journal_path,
                None,
                CacheWriteMode::WriteBack,
            )
            .expect("engine1")
            .with_upload_attempts(2);
            engine.stop();
            let state = engine
                .write(
                    "acct",
                    "file-2",
                    "file-2.bin",
                    0,
                    b"backed-up-bytes!",
                    0,
                    None,
                    None,
                )
                .await
                .expect("writeback write");
            assert_eq!(state, WriteSyncState::PendingLocalDirty);
            assert_eq!(engine.pending_count(), 1);
            assert!(
                !cache.list_dirty_entries().is_empty(),
                "write-back block must be dirty"
            );
            // Simulated crash: engine dropped without flushing, flusher stopped.
        }
        assert!(
            fake.object("file-2.bin").is_none(),
            "nothing uploaded before crash"
        );

        // Restarted engine over the same WAL + cache recovers the dirty write.
        let engine2 = WriteCacheEngine::new(
            resolver_for(fake.clone()),
            cache.clone(),
            &journal_path,
            None,
            CacheWriteMode::WriteBack,
        )
        .expect("engine2")
        .with_upload_attempts(2);
        engine2.stop();
        let recovered = engine2.recover_pending_writes().expect("recover");
        assert_eq!(recovered, 1);
        assert_eq!(engine2.pending_count(), 1);

        let state = engine2.flush_file("acct", "file-2").await.expect("flush");
        assert_eq!(state, WriteSyncState::CloudAcked);
        assert_eq!(
            fake.object("file-2.bin").map(|(d, _)| d),
            Some(b"backed-up-bytes!".to_vec())
        );
        assert_eq!(engine2.pending_count(), 0);
        assert!(
            cache.list_dirty_entries().is_empty(),
            "dirty cleared after ack"
        );

        // A third recovery sees the Ack and re-enqueues nothing.
        let engine3 = WriteCacheEngine::new(
            resolver_for(fake.clone()),
            cache.clone(),
            &journal_path,
            None,
            CacheWriteMode::WriteBack,
        )
        .expect("engine3");
        engine3.stop();
        assert_eq!(engine3.recover_pending_writes().expect("recover3"), 0);
        let _ = std::fs::remove_dir_all(&root);
    }

    #[tokio::test(flavor = "current_thread")]
    async fn http_412_conflict_is_preserved_and_never_overwrites() {
        let root = unique_temp_dir("conflict");
        let cache = test_cache(&root);
        // Remote object is at generation 9; our write expects generation 3.
        let fake = FakeCloud::seeded("file-3.bin", b"remote-truth", "9");
        let engine = WriteCacheEngine::new(
            resolver_for(fake.clone()),
            cache.clone(),
            root.join("wal.srwl"),
            None,
            CacheWriteMode::WriteThrough,
        )
        .expect("engine")
        .with_upload_attempts(3);
        engine.stop();

        let state = engine
            .write(
                "acct",
                "file-3",
                "file-3.bin",
                0,
                b"stale-local-write",
                0,
                None,
                Some("3"),
            )
            .await
            .expect("write returns conflict state, not error");
        assert_eq!(state, WriteSyncState::Conflict);
        // Remote object untouched.
        assert_eq!(
            fake.object("file-3.bin"),
            Some((b"remote-truth".to_vec(), "9".to_string()))
        );
        // Conflict preserved for reconciliation, journaled, not pending.
        assert_eq!(engine.conflicts().len(), 1);
        assert_eq!(
            engine.conflicts()[0].expected_generation.as_deref(),
            Some("3")
        );
        assert_eq!(engine.pending_count(), 0);

        // WriteBack mode surfaces the same conflict on flush.
        let engine_wb = WriteCacheEngine::new(
            resolver_for(fake.clone()),
            cache.clone(),
            root.join("wal2.srwl"),
            None,
            CacheWriteMode::WriteBack,
        )
        .expect("engine wb");
        engine_wb.stop();
        let state = engine_wb
            .write(
                "acct",
                "file-3",
                "file-3.bin",
                0,
                b"stale-wb-write!!",
                0,
                None,
                Some("3"),
            )
            .await
            .expect("wb write");
        assert_eq!(state, WriteSyncState::PendingLocalDirty);
        let flushed = engine_wb.flush_all().await;
        assert_eq!(flushed, WriteSyncState::Conflict);
        assert_eq!(engine_wb.conflicts().len(), 1);
        assert_eq!(
            fake.object("file-3.bin"),
            Some((b"remote-truth".to_vec(), "9".to_string()))
        );
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn sync_queue_priority_pause_and_offline() {
        let queue = SyncQueue::new();
        queue.enqueue(SyncOp::upsert(
            "a",
            "bg-1",
            "bg-1",
            vec![1],
            SyncPriority::Background,
        ));
        queue.enqueue(SyncOp::upsert(
            "a",
            "fg-1",
            "fg-1",
            vec![2],
            SyncPriority::Foreground,
        ));
        queue.enqueue(SyncOp::upsert(
            "a",
            "n-1",
            "n-1",
            vec![3],
            SyncPriority::Normal,
        ));
        queue.enqueue(SyncOp::upsert(
            "a",
            "bg-2",
            "bg-2",
            vec![4],
            SyncPriority::Background,
        ));
        assert_eq!(queue.len(), 4);

        // Priority first, FIFO within priority.
        assert_eq!(queue.pop_next().expect("fg").file_id, "fg-1");
        assert_eq!(queue.pop_next().expect("n").file_id, "n-1");

        // Pause holds Background only.
        queue.pause();
        assert!(queue.is_paused());
        assert_eq!(queue.status(), "Paused");
        assert!(queue.pop_next().is_none(), "background held while paused");
        assert_eq!(queue.len(), 2, "held ops are retained, not discarded");
        queue.enqueue(SyncOp::upsert(
            "a",
            "fg-2",
            "fg-2",
            vec![5],
            SyncPriority::Foreground,
        ));
        assert_eq!(queue.pop_next().expect("fg still runs").file_id, "fg-2");
        queue.resume();

        // Offline holds everything without discarding.
        queue.enter_offline();
        assert!(queue.is_offline());
        assert_eq!(queue.status(), "Offline (queueing)");
        assert!(queue.pop_next().is_none());
        queue.enqueue(SyncOp::upsert(
            "a",
            "off-1",
            "off-1",
            vec![6],
            SyncPriority::Normal,
        ));
        assert_eq!(queue.len(), 3);
        queue.exit_offline();
        assert_eq!(queue.status(), "Syncing (0 active, 3 pending)");
        let drained: Vec<String> = std::iter::from_fn(|| queue.pop_next())
            .map(|op| op.file_id)
            .collect();
        assert_eq!(drained, vec!["off-1", "bg-1", "bg-2"]);
        assert!(queue.is_empty());
        assert_eq!(queue.status(), "Idle");
    }

    #[test]
    fn sync_queue_coalesces_and_cancels() {
        let queue = SyncQueue::new();
        let first = queue.enqueue(SyncOp::upsert(
            "a",
            "f",
            "f",
            vec![1, 2, 3],
            SyncPriority::Normal,
        ));
        let second = queue.enqueue(SyncOp::upsert(
            "a",
            "f",
            "f",
            vec![9, 9],
            SyncPriority::Normal,
        ));
        assert_eq!(first, second, "same file+kind coalesces to the queued id");
        assert_eq!(queue.len(), 1);
        let op = queue.pop_next().expect("op");
        assert_eq!(op.data(), vec![9, 9]);

        let id = queue.enqueue(SyncOp::delete(
            "a",
            "gone",
            "gone",
            SyncPriority::Background,
        ));
        assert!(queue.contains(&id));
        assert!(queue.cancel(&id));
        assert!(!queue.cancel(&id));
        assert!(queue.is_empty());
    }
}
