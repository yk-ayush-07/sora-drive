//! Windows Named Pipe IPC server (port of the engine's pipe surface).
//!
//! Transport: `\\.\pipe\SoraDrive.Engine.v1` (configurable), byte-mode pipe
//! restricted by a current-user-SID DACL (`D:P(A;;GA;;;<user SID>)`, so only
//! the owning interactive user — not other local users or services — can
//! talk to the engine). Framing is length-prefixed JSON-RPC:
//!
//! ```text
//! [u32 LE payload length][JSON payload]
//! request:  {"id": 1, "method": "Ping", "params": {...}}
//! response: {"id": 1, "result": {...}} | {"id": 1, "error": "..."}
//! ```
//!
//! Request frames are capped at 64 KiB ([`MAX_FRAME_BYTES`]); oversized
//! frames are rejected with an error response and the connection is closed.
//! Clients are served sequentially (one UI client at a time); a `Shutdown`
//! request replies first, then stops the accept loop for graceful exit.

use std::path::Path;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::Arc;
use std::time::Instant;

use parking_lot::Mutex;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};

use crate::cache::HybridCacheManager;
use crate::config::{SoraDriveConfig, WorkloadProfile};
use crate::error::{Result, SoraError};
use crate::filesystem::PlaceholderManager;
use crate::gaming::GamingModeManager;
use crate::scheduler::StorageScheduler;
use crate::synchronization::{SyncQueue, WriteCacheEngine};
use crate::telemetry::MetricsCollector;

/// Default engine pipe name.
pub const DEFAULT_PIPE_NAME: &str = r"\\.\pipe\SoraDrive.Engine.v1";
/// Maximum request frame payload (64 KiB).
pub const MAX_FRAME_BYTES: usize = 64 * 1024;
/// Maximum response frame payload accepted by the client helper (4 MiB;
/// responses are small, this is just a sanity bound).
const MAX_RESPONSE_BYTES: usize = 4 * 1024 * 1024;
const FRAME_HEADER_BYTES: usize = 4;

/// One JSON-RPC request against the engine service.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum IpcRequest {
    Ping,
    GetStatus,
    GetPerformanceSnapshot,
    SetWorkloadProfile {
        profile: String,
    },
    PinGame {
        folder_path: String,
        game_name: String,
    },
    UnpinGame {
        folder_path: String,
    },
    VerifyGameReadiness {
        folder_path: String,
        game_name: String,
    },
    HydrateGame {
        folder_path: String,
    },
    PauseBackgroundSync,
    ResumeBackgroundSync,
    EnterOfflineMode,
    ExitOfflineMode,
    VerifyCacheIntegrity,
    Shutdown,
}

impl IpcRequest {
    pub fn method_name(&self) -> &'static str {
        match self {
            IpcRequest::Ping => "Ping",
            IpcRequest::GetStatus => "GetStatus",
            IpcRequest::GetPerformanceSnapshot => "GetPerformanceSnapshot",
            IpcRequest::SetWorkloadProfile { .. } => "SetWorkloadProfile",
            IpcRequest::PinGame { .. } => "PinGame",
            IpcRequest::UnpinGame { .. } => "UnpinGame",
            IpcRequest::VerifyGameReadiness { .. } => "VerifyGameReadiness",
            IpcRequest::HydrateGame { .. } => "HydrateGame",
            IpcRequest::PauseBackgroundSync => "PauseBackgroundSync",
            IpcRequest::ResumeBackgroundSync => "ResumeBackgroundSync",
            IpcRequest::EnterOfflineMode => "EnterOfflineMode",
            IpcRequest::ExitOfflineMode => "ExitOfflineMode",
            IpcRequest::VerifyCacheIntegrity => "VerifyCacheIntegrity",
            IpcRequest::Shutdown => "Shutdown",
        }
    }

    fn to_params(&self) -> Value {
        match self {
            IpcRequest::SetWorkloadProfile { profile } => {
                json!({ "profile": profile })
            }
            IpcRequest::PinGame {
                folder_path,
                game_name,
            } => json!({ "folder_path": folder_path, "game_name": game_name }),
            IpcRequest::UnpinGame { folder_path } => {
                json!({ "folder_path": folder_path })
            }
            IpcRequest::VerifyGameReadiness {
                folder_path,
                game_name,
            } => json!({ "folder_path": folder_path, "game_name": game_name }),
            IpcRequest::HydrateGame { folder_path } => {
                json!({ "folder_path": folder_path })
            }
            _ => json!({}),
        }
    }
}

/// Parsed client response.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct IpcResponse {
    pub id: u64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub result: Option<Value>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
}

impl IpcResponse {
    pub fn is_ok(&self) -> bool {
        self.error.is_none()
    }
}

fn param_string(params: &Value, snake: &str, pascal: &str) -> Option<String> {
    params
        .get(snake)
        .or_else(|| params.get(pascal))
        .and_then(|v| v.as_str())
        .map(str::to_string)
}

/// Parses a wire request object into `(id, IpcRequest)`.
pub fn parse_request(value: &Value) -> std::result::Result<(u64, IpcRequest), String> {
    let id = value.get("id").and_then(Value::as_u64).unwrap_or(0);
    let method = value
        .get("method")
        .and_then(Value::as_str)
        .ok_or_else(|| "missing 'method'".to_string())?;
    let params = value.get("params").cloned().unwrap_or_else(|| json!({}));
    let required = |snake: &str, pascal: &str| -> std::result::Result<String, String> {
        param_string(&params, snake, pascal)
            .ok_or_else(|| format!("missing param '{snake}' for method '{method}'"))
    };
    let request = match method {
        "Ping" => IpcRequest::Ping,
        "GetStatus" => IpcRequest::GetStatus,
        "GetPerformanceSnapshot" => IpcRequest::GetPerformanceSnapshot,
        "SetWorkloadProfile" => IpcRequest::SetWorkloadProfile {
            profile: required("profile", "Profile")?,
        },
        "PinGame" => IpcRequest::PinGame {
            folder_path: required("folder_path", "FolderPath")?,
            game_name: required("game_name", "GameName")?,
        },
        "UnpinGame" => IpcRequest::UnpinGame {
            folder_path: required("folder_path", "FolderPath")?,
        },
        "VerifyGameReadiness" => IpcRequest::VerifyGameReadiness {
            folder_path: required("folder_path", "FolderPath")?,
            game_name: required("game_name", "GameName")?,
        },
        "HydrateGame" => IpcRequest::HydrateGame {
            folder_path: required("folder_path", "FolderPath")?,
        },
        "PauseBackgroundSync" => IpcRequest::PauseBackgroundSync,
        "ResumeBackgroundSync" => IpcRequest::ResumeBackgroundSync,
        "EnterOfflineMode" => IpcRequest::EnterOfflineMode,
        "ExitOfflineMode" => IpcRequest::ExitOfflineMode,
        "VerifyCacheIntegrity" => IpcRequest::VerifyCacheIntegrity,
        "Shutdown" => IpcRequest::Shutdown,
        other => return Err(format!("unknown method '{other}'")),
    };
    Ok((id, request))
}

fn request_to_value(id: u64, request: &IpcRequest) -> Value {
    json!({
        "id": id,
        "method": request.method_name(),
        "params": request.to_params(),
    })
}

// ---------------------------------------------------------------------------
// EngineService: request dispatch over the wired subsystems
// ---------------------------------------------------------------------------

/// Outcome of dispatching one request (the server stops accepting after a
/// `Shutdown` request has been answered).
pub struct DispatchOutcome {
    pub result: std::result::Result<Value, String>,
    pub shutdown_requested: bool,
}

/// The engine service the IPC server fronts: metrics, scheduler, gaming
/// manager, sync queue, optional cache + write-back engine, and config.
pub struct EngineService {
    metrics: Arc<MetricsCollector>,
    scheduler: Arc<StorageScheduler>,
    gaming: Arc<GamingModeManager>,
    placeholders: Arc<PlaceholderManager>,
    cache: Option<Arc<HybridCacheManager>>,
    sync_engine: Option<Arc<WriteCacheEngine>>,
    queue: Arc<SyncQueue>,
    config: Mutex<SoraDriveConfig>,
    started_at: Instant,
}

impl EngineService {
    /// Builds the full service graph (gaming callbacks wired to the sync
    /// queue's pause/resume/offline gates).
    pub fn new(
        config: SoraDriveConfig,
        cache: Option<Arc<HybridCacheManager>>,
        sync_engine: Option<Arc<WriteCacheEngine>>,
    ) -> Arc<EngineService> {
        let metrics = Arc::new(MetricsCollector::new());
        let scheduler = Arc::new(StorageScheduler::with_config(config.clone()));
        EngineService::new_with_components(config, metrics, scheduler, cache, sync_engine)
    }

    /// Builds the service graph around caller-owned metrics/scheduler so
    /// the binary entry point can share one `MetricsCollector` with the
    /// cache and write-back engine (otherwise cache-recorded latencies
    /// would never reach IPC performance snapshots).
    pub fn new_with_components(
        config: SoraDriveConfig,
        metrics: Arc<MetricsCollector>,
        scheduler: Arc<StorageScheduler>,
        cache: Option<Arc<HybridCacheManager>>,
        sync_engine: Option<Arc<WriteCacheEngine>>,
    ) -> Arc<EngineService> {
        metrics.set_active_profile(config.workload_profile);
        let placeholders = Arc::new(PlaceholderManager::new());
        let queue = Arc::new(SyncQueue::new());
        let gaming = Arc::new(
            GamingModeManager::new(
                scheduler.clone(),
                placeholders.clone(),
                cache.clone(),
                Some(metrics.clone()),
                config.clone(),
            )
            .with_sync_callbacks(
                Some({
                    let queue = queue.clone();
                    Arc::new(move || queue.pause())
                }),
                Some({
                    let queue = queue.clone();
                    Arc::new(move || queue.resume())
                }),
                Some({
                    let queue = queue.clone();
                    Arc::new(move || queue.is_offline())
                }),
            ),
        );
        let service = Arc::new(EngineService {
            metrics,
            scheduler,
            gaming,
            placeholders,
            cache,
            sync_engine,
            queue,
            config: Mutex::new(config),
            started_at: Instant::now(),
        });
        service.refresh_telemetry_context();
        service
    }

    pub fn metrics(&self) -> &Arc<MetricsCollector> {
        &self.metrics
    }

    pub fn scheduler(&self) -> &Arc<StorageScheduler> {
        &self.scheduler
    }

    pub fn gaming(&self) -> &Arc<GamingModeManager> {
        &self.gaming
    }

    pub fn placeholders(&self) -> &Arc<PlaceholderManager> {
        &self.placeholders
    }

    pub fn queue(&self) -> &Arc<SyncQueue> {
        &self.queue
    }

    pub fn cache(&self) -> Option<&Arc<HybridCacheManager>> {
        self.cache.as_ref()
    }

    pub fn config(&self) -> SoraDriveConfig {
        self.config.lock().clone()
    }

    /// Pushes cache/scheduler/queue state into the telemetry snapshot context.
    pub fn refresh_telemetry_context(&self) {
        let config = self.config.lock().clone();
        let (used, cached_files, available) = match &self.cache {
            Some(cache) => {
                let stats = cache.get_stats();
                (
                    stats.total_cache_bytes,
                    stats.cached_chunk_count,
                    cache.free_disk_space_bytes(),
                )
            }
            None => (
                0u64,
                0usize,
                crate::cache::free_disk_space_bytes_for_path(Path::new(&config.sync_root_path)),
            ),
        };
        self.metrics.set_cache_context(
            used,
            config.max_cache_bytes,
            available,
            cached_files,
            self.gaming.pinned_game_count(),
        );
        self.metrics
            .set_active_profile(self.scheduler.active_profile());
        self.metrics
            .set_detected_workload(self.scheduler.detected_workload());
        self.metrics.set_background_sync_status(self.queue.status());
    }

    /// Dispatches one request. Errors are message strings (the wire error
    /// field); `Shutdown` additionally flags server termination.
    pub fn dispatch(&self, request: &IpcRequest) -> DispatchOutcome {
        let shutdown_requested = matches!(request, IpcRequest::Shutdown);
        DispatchOutcome {
            result: self.handle(request),
            shutdown_requested,
        }
    }

    fn handle(&self, request: &IpcRequest) -> std::result::Result<Value, String> {
        match request {
            IpcRequest::Ping => Ok(json!({
                "pong": true,
                "version": env!("CARGO_PKG_VERSION"),
                "uptime_secs": self.started_at.elapsed().as_secs(),
            })),
            IpcRequest::GetStatus => {
                self.refresh_telemetry_context();
                let cache_json = self.cache.as_ref().map(|cache| {
                    let stats = cache.get_stats();
                    json!({
                        "total_cache_bytes": stats.total_cache_bytes,
                        "max_cache_bytes": stats.max_cache_bytes,
                        "cached_chunk_count": stats.cached_chunk_count,
                        "tracked_file_count": stats.tracked_file_count,
                        "cache_hit_bytes": stats.cache_hit_bytes,
                        "cache_miss_bytes": stats.cache_miss_bytes,
                        "free_disk_space_bytes": cache.free_disk_space_bytes(),
                    })
                });
                Ok(json!({
                    "status": "ok",
                    "active_profile": format!("{:?}", self.scheduler.active_profile()),
                    "detected_workload": format!("{:?}", self.scheduler.detected_workload()),
                    "gaming_mode_active": self.gaming.is_gaming_mode_active(),
                    "active_game_process": self.gaming.active_game_process(),
                    "pinned_games": self.gaming.pinned_game_count(),
                    "background_sync_paused": self.queue.is_paused(),
                    "offline_mode": self.queue.is_offline(),
                    "background_sync_status": self.queue.status(),
                    "pending_sync_ops": self.queue.len(),
                    "cache": cache_json,
                    "uptime_secs": self.started_at.elapsed().as_secs(),
                }))
            }
            IpcRequest::GetPerformanceSnapshot => {
                self.refresh_telemetry_context();
                let mut snapshot = self.metrics.snapshot();
                // Live queue/engine counters the collector cannot poll itself.
                snapshot.pending_sync_ops = self.queue.len();
                if let Some(engine) = &self.sync_engine {
                    snapshot.pending_write_back_bytes = engine.pending_bytes().max(0) as u64;
                }
                serde_json::to_value(&snapshot)
                    .map_err(|e| format!("snapshot serialization failed: {e}"))
            }
            IpcRequest::SetWorkloadProfile { profile } => {
                let parsed = parse_workload_profile(profile)
                    .ok_or_else(|| format!("unknown workload profile '{profile}'"))?;
                let tuning = self.scheduler.apply_profile(parsed);
                // Drive the sync queues from the tuning table (C# parity).
                if tuning.pause_background_sync {
                    self.queue.pause();
                } else {
                    self.queue.resume();
                }
                if tuning.offline_only {
                    self.queue.enter_offline();
                } else {
                    self.queue.exit_offline();
                }
                self.metrics.set_active_profile(parsed);
                self.config.lock().workload_profile = parsed;
                self.refresh_telemetry_context();
                Ok(json!({
                    "active_profile": format!("{parsed:?}"),
                    "pause_background_sync": tuning.pause_background_sync,
                    "offline_only": tuning.offline_only,
                    "background_sync_paused": self.queue.is_paused(),
                    "offline_mode": self.queue.is_offline(),
                }))
            }
            IpcRequest::PinGame {
                folder_path,
                game_name,
            } => {
                self.gaming
                    .pin_game(Path::new(folder_path), game_name)
                    .map_err(|e| e.to_string())?;
                self.refresh_telemetry_context();
                Ok(json!({
                    "pinned": true,
                    "folder_path": folder_path,
                    "game_name": game_name,
                    "pinned_games": self.gaming.pinned_game_count(),
                }))
            }
            IpcRequest::UnpinGame { folder_path } => {
                self.gaming
                    .unpin_game(Path::new(folder_path))
                    .map_err(|e| e.to_string())?;
                self.refresh_telemetry_context();
                Ok(json!({
                    "pinned": false,
                    "folder_path": folder_path,
                    "pinned_games": self.gaming.pinned_game_count(),
                }))
            }
            IpcRequest::VerifyGameReadiness {
                folder_path,
                game_name,
            } => {
                let report = self
                    .gaming
                    .verify_game_readiness(Path::new(folder_path), game_name);
                serde_json::to_value(&report)
                    .map_err(|e| format!("readiness serialization failed: {e}"))
            }
            IpcRequest::HydrateGame { folder_path } => {
                let report = self.gaming.hydrate_game(Path::new(folder_path));
                serde_json::to_value(&report)
                    .map_err(|e| format!("readiness serialization failed: {e}"))
            }
            IpcRequest::PauseBackgroundSync => {
                self.queue.pause();
                self.refresh_telemetry_context();
                Ok(
                    json!({ "background_sync_paused": true, "offline_mode": self.queue.is_offline() }),
                )
            }
            IpcRequest::ResumeBackgroundSync => {
                self.queue.resume();
                self.refresh_telemetry_context();
                Ok(
                    json!({ "background_sync_paused": false, "offline_mode": self.queue.is_offline() }),
                )
            }
            IpcRequest::EnterOfflineMode => {
                self.queue.enter_offline();
                self.refresh_telemetry_context();
                Ok(
                    json!({ "offline_mode": true, "background_sync_paused": self.queue.is_paused() }),
                )
            }
            IpcRequest::ExitOfflineMode => {
                self.queue.exit_offline();
                self.refresh_telemetry_context();
                Ok(
                    json!({ "offline_mode": false, "background_sync_paused": self.queue.is_paused() }),
                )
            }
            IpcRequest::VerifyCacheIntegrity => match &self.cache {
                Some(cache) => {
                    let report = cache.verify_all_blocks();
                    Ok(json!({
                        "cache_available": true,
                        "total_blocks": report.total_blocks,
                        "verified": report.verified,
                        "corrupted_purged": report.corrupted_purged,
                        "purged_hashes": report.purged_hashes,
                    }))
                }
                None => Ok(json!({
                    "cache_available": false,
                    "total_blocks": 0,
                    "verified": 0,
                    "corrupted_purged": 0,
                    "purged_hashes": [],
                })),
            },
            IpcRequest::Shutdown => Ok(json!({ "shutting_down": true })),
        }
    }
}

fn parse_workload_profile(text: &str) -> Option<WorkloadProfile> {
    // Accept the canonical enum names (case-insensitive for CLI ergonomics).
    match text.to_lowercase().as_str() {
        "balanced" => Some(WorkloadProfile::Balanced),
        "performance" => Some(WorkloadProfile::Performance),
        "gaming" => Some(WorkloadProfile::Gaming),
        "creator" => Some(WorkloadProfile::Creator),
        "developer" => Some(WorkloadProfile::Developer),
        "offline" => Some(WorkloadProfile::Offline),
        _ => None,
    }
}

// ---------------------------------------------------------------------------
// NamedPipeServer
// ---------------------------------------------------------------------------

/// Named-pipe IPC server fronting an [`EngineService`]. `serve()` blocks
/// until a `Shutdown` request is answered (graceful exit for `main.rs`).
pub struct NamedPipeServer {
    pipe_name: String,
    service: Arc<EngineService>,
    shutdown: Arc<AtomicBool>,
}

impl NamedPipeServer {
    pub fn new(pipe_name: impl Into<String>, service: Arc<EngineService>) -> NamedPipeServer {
        NamedPipeServer {
            pipe_name: pipe_name.into(),
            service,
            shutdown: Arc::new(AtomicBool::new(false)),
        }
    }

    pub fn with_default_pipe(service: Arc<EngineService>) -> NamedPipeServer {
        NamedPipeServer::new(DEFAULT_PIPE_NAME, service)
    }

    pub fn pipe_name(&self) -> &str {
        &self.pipe_name
    }

    pub fn is_shutting_down(&self) -> bool {
        self.shutdown.load(Ordering::Relaxed)
    }

    /// Requests graceful exit: the accept loop stops after the current
    /// connection drains. Note the loop may be blocked in
    /// `ConnectNamedPipe`; callers stopping the server from another thread
    /// (e.g. Ctrl+C) must also wake it by connecting a client (which is
    /// what `main.rs` does via a `Shutdown` request).
    pub fn request_shutdown(&self) {
        self.shutdown.store(true, Ordering::Relaxed);
    }

    /// Runs the accept loop until `Shutdown` (Windows) — sequential client
    /// handling: one connection's frames are answered in order until EOF.
    pub fn serve(&self) -> Result<()> {
        #[cfg(windows)]
        {
            self.serve_windows()
        }
        #[cfg(not(windows))]
        {
            Err(SoraError::Internal(
                "named pipe IPC requires Windows".to_string(),
            ))
        }
    }

    #[cfg(windows)]
    fn serve_windows(&self) -> Result<()> {
        use windows::Win32::Foundation::CloseHandle;
        use windows::Win32::Storage::FileSystem::FlushFileBuffers;
        use windows::Win32::System::Pipes::DisconnectNamedPipe;

        let security = CurrentUserSecurity::new()?;
        while !self.shutdown.load(Ordering::Relaxed) {
            let pipe = create_pipe(&self.pipe_name, &security)?;
            connect_pipe(pipe)?;
            let outcome = handle_client(pipe, &self.service, &self.shutdown);
            // Flush before disconnecting so a just-written response (in
            // particular the Shutdown reply, after which this loop exits
            // and the pipe is torn down immediately) is delivered to the
            // client instead of being discarded with the pipe buffer.
            let _ = unsafe { FlushFileBuffers(pipe) };
            let _ = unsafe { DisconnectNamedPipe(pipe) };
            let _ = unsafe { CloseHandle(pipe) };
            if let Err(error) = outcome {
                tracing::warn!(error = %error, "ipc client handling ended with error");
            }
        }
        Ok(())
    }
}

/// Client helper: sends one request on a fresh connection and returns the
/// parsed response. Retries connection briefly (server may still be starting).
pub fn call(pipe_name: &str, request: &IpcRequest) -> Result<IpcResponse> {
    #[cfg(windows)]
    {
        call_windows(pipe_name, request)
    }
    #[cfg(not(windows))]
    {
        let _ = (pipe_name, request);
        Err(SoraError::Internal(
            "named pipe IPC requires Windows".to_string(),
        ))
    }
}

static NEXT_REQUEST_ID: AtomicU64 = AtomicU64::new(1);

#[cfg(windows)]
fn call_windows(pipe_name: &str, request: &IpcRequest) -> Result<IpcResponse> {
    use std::time::Duration as StdDuration;

    let id = NEXT_REQUEST_ID.fetch_add(1, Ordering::Relaxed);
    let payload = serde_json::to_vec(&request_to_value(id, request))
        .map_err(|e| SoraError::Json(e.to_string()))?;
    if payload.len() > MAX_FRAME_BYTES {
        return Err(SoraError::InvalidArgument(format!(
            "request frame of {} bytes exceeds {} byte cap",
            payload.len(),
            MAX_FRAME_BYTES
        )));
    }

    // Retry while the server creates its first pipe instance (or while a
    // previous instance is still draining): pipe-busy / not-found are
    // transient here.
    let mut last_error: Option<SoraError> = None;
    let mut pipe: Option<PipeHandle> = None;
    for _attempt in 0..60 {
        match open_client_pipe(pipe_name) {
            Ok(handle) => {
                pipe = Some(handle);
                break;
            }
            Err(e) => {
                last_error = Some(e);
                std::thread::sleep(StdDuration::from_millis(50));
            }
        }
    }
    let pipe = pipe.ok_or_else(|| {
        last_error.unwrap_or_else(|| SoraError::Internal("pipe connect failed".to_string()))
    })?;

    let mut framed = Vec::with_capacity(FRAME_HEADER_BYTES + payload.len());
    framed.extend_from_slice(&(payload.len() as u32).to_le_bytes());
    framed.extend_from_slice(&payload);
    write_all(pipe.0, &framed)?;

    let mut header = [0u8; FRAME_HEADER_BYTES];
    read_exact(pipe.0, &mut header)?;
    let len = u32::from_le_bytes(header) as usize;
    if len > MAX_RESPONSE_BYTES {
        return Err(SoraError::Internal(format!(
            "response frame of {len} bytes exceeds sanity cap"
        )));
    }
    let mut body = vec![0u8; len];
    read_exact(pipe.0, &mut body)?;
    let value: Value = serde_json::from_slice(&body).map_err(|e| SoraError::Json(e.to_string()))?;
    Ok(IpcResponse {
        id: value.get("id").and_then(Value::as_u64).unwrap_or(id),
        result: value.get("result").cloned(),
        error: value
            .get("error")
            .and_then(Value::as_str)
            .map(str::to_string),
    })
}

/// RAII pipe handle (client side).
#[cfg(windows)]
struct PipeHandle(windows::Win32::Foundation::HANDLE);

#[cfg(windows)]
impl Drop for PipeHandle {
    fn drop(&mut self) {
        let _ = unsafe { windows::Win32::Foundation::CloseHandle(self.0) };
    }
}

#[cfg(windows)]
fn open_client_pipe(pipe_name: &str) -> Result<PipeHandle> {
    use windows::core::PCWSTR;
    use windows::Win32::Foundation::HANDLE;
    use windows::Win32::Storage::FileSystem::{
        CreateFileW, FILE_CREATION_DISPOSITION, FILE_FLAGS_AND_ATTRIBUTES, FILE_SHARE_MODE,
        OPEN_EXISTING,
    };

    let wide: Vec<u16> = pipe_name.encode_utf16().chain(std::iter::once(0)).collect();
    let handle = unsafe {
        CreateFileW(
            PCWSTR(wide.as_ptr()),
            GENERIC_READ_CONST | GENERIC_WRITE_CONST,
            FILE_SHARE_MODE(0),
            None,
            FILE_CREATION_DISPOSITION(OPEN_EXISTING.0),
            FILE_FLAGS_AND_ATTRIBUTES(0),
            HANDLE::default(),
        )
    }
    .map_err(io_error_from_windows)?;
    Ok(PipeHandle(handle))
}

#[cfg(windows)]
const GENERIC_READ_CONST: u32 = 0x8000_0000;
#[cfg(windows)]
const GENERIC_WRITE_CONST: u32 = 0x4000_0000;

#[cfg(windows)]
fn io_error_from_windows(error: windows::core::Error) -> SoraError {
    // HRESULT_FROM_WIN32 packs the Win32 code in the low 16 bits.
    let code = error.code().0 & 0xFFFF;
    SoraError::Io(std::io::Error::from_raw_os_error(code))
}

/// Current-user-only security descriptor for the pipe (`D:P(A;;GA;;;<SID>)`).
#[cfg(windows)]
struct CurrentUserSecurity {
    descriptor: windows::Win32::Security::PSECURITY_DESCRIPTOR,
    attributes: windows::Win32::Security::SECURITY_ATTRIBUTES,
}

#[cfg(windows)]
impl CurrentUserSecurity {
    fn new() -> Result<CurrentUserSecurity> {
        use windows::core::PCWSTR;
        use windows::Win32::Foundation::{CloseHandle, LocalFree, BOOL, HLOCAL};
        use windows::Win32::Security::Authorization::{
            ConvertSidToStringSidW, ConvertStringSecurityDescriptorToSecurityDescriptorW,
            SDDL_REVISION_1,
        };
        use windows::Win32::Security::{
            GetTokenInformation, TokenUser, PSECURITY_DESCRIPTOR, SECURITY_ATTRIBUTES, TOKEN_QUERY,
            TOKEN_USER,
        };
        use windows::Win32::System::Threading::{GetCurrentProcess, OpenProcessToken};

        // Current user SID string.
        let mut token = windows::Win32::Foundation::HANDLE::default();
        unsafe { OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) }
            .map_err(io_error_from_windows)?;
        let sid_string = (|| -> Result<String> {
            let mut needed: u32 = 0;
            let _ = unsafe { GetTokenInformation(token, TokenUser, None, 0, &mut needed) };
            if needed == 0 {
                return Err(SoraError::Internal(
                    "GetTokenInformation(TokenUser) size query failed".to_string(),
                ));
            }
            let mut buffer = vec![0u8; needed as usize];
            unsafe {
                GetTokenInformation(
                    token,
                    TokenUser,
                    Some(buffer.as_mut_ptr() as *mut std::ffi::c_void),
                    needed,
                    &mut needed,
                )
            }
            .map_err(io_error_from_windows)?;
            let token_user = unsafe { &*(buffer.as_ptr() as *const TOKEN_USER) };
            let sid = token_user.User.Sid;
            let mut sid_ptr = windows::core::PWSTR::null();
            unsafe { ConvertSidToStringSidW(sid, &mut sid_ptr) }.map_err(io_error_from_windows)?;
            let text = unsafe { sid_ptr.to_string() }.unwrap_or_default();
            let _ = unsafe { LocalFree(HLOCAL(sid_ptr.0 as *mut std::ffi::c_void)) };
            if text.is_empty() {
                return Err(SoraError::Internal(
                    "ConvertSidToStringSidW returned empty SID".to_string(),
                ));
            }
            Ok(text)
        })();
        let _ = unsafe { CloseHandle(token) };
        let sid_string = sid_string?;

        let sddl = format!("D:P(A;;GA;;;{sid_string})");
        let sddl_wide: Vec<u16> = sddl.encode_utf16().chain(std::iter::once(0)).collect();
        let mut descriptor = PSECURITY_DESCRIPTOR(std::ptr::null_mut());
        unsafe {
            ConvertStringSecurityDescriptorToSecurityDescriptorW(
                PCWSTR(sddl_wide.as_ptr()),
                SDDL_REVISION_1,
                &mut descriptor,
                None,
            )
        }
        .map_err(io_error_from_windows)?;
        if descriptor.0.is_null() {
            return Err(SoraError::Internal(
                "ConvertStringSecurityDescriptorToSecurityDescriptorW returned null".to_string(),
            ));
        }
        Ok(CurrentUserSecurity {
            descriptor,
            attributes: SECURITY_ATTRIBUTES {
                nLength: std::mem::size_of::<SECURITY_ATTRIBUTES>() as u32,
                lpSecurityDescriptor: descriptor.0,
                bInheritHandle: BOOL(0),
            },
        })
    }
}

#[cfg(windows)]
impl Drop for CurrentUserSecurity {
    fn drop(&mut self) {
        use windows::Win32::Foundation::{LocalFree, HLOCAL};
        let _ = unsafe { LocalFree(HLOCAL(self.descriptor.0)) };
    }
}

#[cfg(windows)]
fn create_pipe(
    pipe_name: &str,
    security: &CurrentUserSecurity,
) -> Result<windows::Win32::Foundation::HANDLE> {
    use windows::core::PCWSTR;
    use windows::Win32::Storage::FileSystem::PIPE_ACCESS_DUPLEX;
    use windows::Win32::System::Pipes::{
        CreateNamedPipeW, PIPE_READMODE_BYTE, PIPE_TYPE_BYTE, PIPE_WAIT,
    };

    let wide: Vec<u16> = pipe_name.encode_utf16().chain(std::iter::once(0)).collect();
    let handle = unsafe {
        CreateNamedPipeW(
            PCWSTR(wide.as_ptr()),
            PIPE_ACCESS_DUPLEX,
            PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
            1, // single instance: sequential server
            MAX_FRAME_BYTES as u32,
            MAX_RESPONSE_BYTES as u32,
            0,
            Some(&security.attributes),
        )
    };
    if handle.is_invalid() {
        return Err(io_error_from_windows(windows::core::Error::from_win32()));
    }
    Ok(handle)
}

#[cfg(windows)]
fn connect_pipe(handle: windows::Win32::Foundation::HANDLE) -> Result<()> {
    use windows::Win32::System::Pipes::ConnectNamedPipe;

    match unsafe { ConnectNamedPipe(handle, None) } {
        Ok(()) => Ok(()),
        Err(e) => {
            // ERROR_PIPE_CONNECTED (0x800700E8): client connected between
            // CreateNamedPipeW and ConnectNamedPipe — already connected.
            if (e.code().0 as u32) == 0x8007_00E8 {
                Ok(())
            } else {
                Err(io_error_from_windows(e))
            }
        }
    }
}

/// Serves one connected client until EOF or a Shutdown request.
#[cfg(windows)]
fn handle_client(
    pipe: windows::Win32::Foundation::HANDLE,
    service: &EngineService,
    shutdown: &Arc<AtomicBool>,
) -> Result<()> {
    loop {
        // Header (EOF at a frame boundary ends the connection cleanly).
        let mut header = [0u8; FRAME_HEADER_BYTES];
        match read_exact_eof_ok(pipe, &mut header)? {
            FrameRead::Eof => return Ok(()),
            FrameRead::Full => {}
        }
        let len = u32::from_le_bytes(header) as usize;
        if len > MAX_FRAME_BYTES {
            let response = json!({
                "id": 0,
                "error": format!("frame of {len} bytes exceeds {MAX_FRAME_BYTES} byte cap"),
            });
            let _ = write_frame(pipe, &response);
            return Ok(());
        }
        let mut body = vec![0u8; len];
        read_exact(pipe, &mut body)?;

        let response_value = match serde_json::from_slice::<Value>(&body) {
            Ok(value) => match parse_request(&value) {
                Ok((id, request)) => {
                    let outcome = service.dispatch(&request);
                    let response = match outcome.result {
                        Ok(result) => json!({ "id": id, "result": result }),
                        Err(message) => json!({ "id": id, "error": message }),
                    };
                    if outcome.shutdown_requested {
                        shutdown.store(true, Ordering::Relaxed);
                    }
                    response
                }
                Err(message) => {
                    let id = value.get("id").and_then(Value::as_u64).unwrap_or(0);
                    json!({ "id": id, "error": message })
                }
            },
            Err(e) => json!({ "id": 0, "error": format!("invalid JSON: {e}") }),
        };

        write_frame(pipe, &response_value)?;

        if shutdown.load(Ordering::Relaxed) {
            return Ok(());
        }
    }
}

#[cfg(windows)]
enum FrameRead {
    Eof,
    Full,
}

#[cfg(windows)]
fn read_exact_eof_ok(
    pipe: windows::Win32::Foundation::HANDLE,
    buffer: &mut [u8],
) -> Result<FrameRead> {
    use windows::Win32::Storage::FileSystem::ReadFile;

    let mut total_read: u32 = 0;
    while (total_read as usize) < buffer.len() {
        let mut read_now: u32 = 0;
        let slice = &mut buffer[total_read as usize..];
        match unsafe { ReadFile(pipe, Some(slice), Some(&mut read_now), None) } {
            Ok(()) => {
                if read_now == 0 {
                    // EOF: clean only at a frame boundary.
                    if total_read == 0 {
                        return Ok(FrameRead::Eof);
                    }
                    return Err(SoraError::Io(std::io::Error::new(
                        std::io::ErrorKind::UnexpectedEof,
                        "eof mid-frame-header",
                    )));
                }
                total_read += read_now;
            }
            Err(e) => {
                // ERROR_BROKEN_PIPE (109) / ERROR_NO_DATA (232) == client gone.
                let code = e.code().0 & 0xFFFF;
                if code == 109 || code == 232 {
                    if total_read == 0 {
                        return Ok(FrameRead::Eof);
                    }
                    return Err(SoraError::Io(std::io::Error::new(
                        std::io::ErrorKind::UnexpectedEof,
                        "broken pipe mid-frame-header",
                    )));
                }
                return Err(io_error_from_windows(e));
            }
        }
    }
    Ok(FrameRead::Full)
}

#[cfg(windows)]
fn read_exact(pipe: windows::Win32::Foundation::HANDLE, buffer: &mut [u8]) -> Result<()> {
    use windows::Win32::Storage::FileSystem::ReadFile;

    let mut total_read: u32 = 0;
    while (total_read as usize) < buffer.len() {
        let mut read_now: u32 = 0;
        let slice = &mut buffer[total_read as usize..];
        unsafe { ReadFile(pipe, Some(slice), Some(&mut read_now), None) }
            .map_err(io_error_from_windows)?;
        if read_now == 0 {
            return Err(SoraError::Io(std::io::Error::new(
                std::io::ErrorKind::UnexpectedEof,
                "eof mid-frame",
            )));
        }
        total_read += read_now;
    }
    Ok(())
}

#[cfg(windows)]
fn write_all(pipe: windows::Win32::Foundation::HANDLE, buffer: &[u8]) -> Result<()> {
    use windows::Win32::Storage::FileSystem::WriteFile;

    let mut total_written: u32 = 0;
    while (total_written as usize) < buffer.len() {
        let mut written_now: u32 = 0;
        let slice = &buffer[total_written as usize..];
        unsafe { WriteFile(pipe, Some(slice), Some(&mut written_now), None) }
            .map_err(io_error_from_windows)?;
        if written_now == 0 {
            return Err(SoraError::Io(std::io::Error::new(
                std::io::ErrorKind::WriteZero,
                "pipe write returned 0 bytes",
            )));
        }
        total_written += written_now;
    }
    Ok(())
}

#[cfg(windows)]
fn write_frame(pipe: windows::Win32::Foundation::HANDLE, value: &Value) -> Result<()> {
    let payload = serde_json::to_vec(value).map_err(|e| SoraError::Json(e.to_string()))?;
    let mut framed = Vec::with_capacity(FRAME_HEADER_BYTES + payload.len());
    framed.extend_from_slice(&(payload.len() as u32).to_le_bytes());
    framed.extend_from_slice(&payload);
    write_all(pipe, &framed)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn test_service() -> Arc<EngineService> {
        EngineService::new(SoraDriveConfig::default(), None, None)
    }

    #[test]
    fn dispatch_ping_profile_and_queue_gates() {
        let service = test_service();

        let ping = service.dispatch(&IpcRequest::Ping);
        assert!(ping.result.is_ok());
        let ping_value = ping.result.expect("ping result");
        assert_eq!(ping_value["pong"], true);

        let snapshot = service
            .dispatch(&IpcRequest::GetPerformanceSnapshot)
            .result
            .expect("snapshot");
        assert_eq!(snapshot["ActiveProfile"], "Balanced");

        // Gaming tuning pauses background sync.
        let profile = service
            .dispatch(&IpcRequest::SetWorkloadProfile {
                profile: "Gaming".to_string(),
            })
            .result
            .expect("set profile");
        assert_eq!(profile["active_profile"], "Gaming");
        assert_eq!(profile["background_sync_paused"], true);
        assert!(service.queue().is_paused());
        assert_eq!(
            service.scheduler().active_profile(),
            WorkloadProfile::Gaming
        );

        // Balanced resumes.
        let balanced = service
            .dispatch(&IpcRequest::SetWorkloadProfile {
                profile: "balanced".to_string(),
            })
            .result
            .expect("set balanced (case-insensitive)");
        assert_eq!(balanced["background_sync_paused"], false);

        // Unknown profile errors, does not apply.
        let bad = service.dispatch(&IpcRequest::SetWorkloadProfile {
            profile: "Turbo".to_string(),
        });
        assert!(bad.result.is_err());
        assert_eq!(
            service.scheduler().active_profile(),
            WorkloadProfile::Balanced
        );

        // Pause / offline gates.
        service.dispatch(&IpcRequest::PauseBackgroundSync);
        assert!(service.queue().is_paused());
        service.dispatch(&IpcRequest::ResumeBackgroundSync);
        assert!(!service.queue().is_paused());
        let offline = service
            .dispatch(&IpcRequest::EnterOfflineMode)
            .result
            .expect("offline");
        assert_eq!(offline["offline_mode"], true);
        assert_eq!(service.queue().status(), "Offline (queueing)");
        service.dispatch(&IpcRequest::ExitOfflineMode);
        assert!(!service.queue().is_offline());

        // Offline profile engages offline mode + pause.
        let offline_profile = service
            .dispatch(&IpcRequest::SetWorkloadProfile {
                profile: "Offline".to_string(),
            })
            .result
            .expect("offline profile");
        assert_eq!(offline_profile["offline_mode"], true);
        assert!(service.queue().is_offline());

        // Cache integrity without a cache reports unavailable zeros.
        let integrity = service
            .dispatch(&IpcRequest::VerifyCacheIntegrity)
            .result
            .expect("integrity");
        assert_eq!(integrity["cache_available"], false);
        assert_eq!(integrity["total_blocks"], 0);

        let shutdown = service.dispatch(&IpcRequest::Shutdown);
        assert!(shutdown.shutdown_requested);
        assert!(shutdown.result.is_ok());
    }

    #[test]
    fn parse_request_wire_shapes() {
        let (id, req) = parse_request(&json!({
            "id": 7, "method": "PinGame",
            "params": {"FolderPath": "C:\\Games\\X", "GameName": "X"}
        }))
        .expect("parse pin (PascalCase params)");
        assert_eq!(id, 7);
        assert_eq!(
            req,
            IpcRequest::PinGame {
                folder_path: "C:\\Games\\X".to_string(),
                game_name: "X".to_string(),
            }
        );

        let (_id, req) =
            parse_request(&json!({"id": 1, "method": "Ping"})).expect("parse ping without params");
        assert_eq!(req, IpcRequest::Ping);

        assert!(parse_request(&json!({"method": "Explode"})).is_err());
        assert!(parse_request(&json!({"method": "PinGame", "params": {}})).is_err());
        assert!(parse_request(&json!({"nope": 1})).is_err());

        // Round-trip through the serializer used by the client helper.
        let wire = request_to_value(
            3,
            &IpcRequest::SetWorkloadProfile {
                profile: "Developer".to_string(),
            },
        );
        let (_id, req) = parse_request(&wire).expect("round-trip");
        assert_eq!(
            req,
            IpcRequest::SetWorkloadProfile {
                profile: "Developer".to_string()
            }
        );
    }

    #[test]
    fn request_frame_respects_cap() {
        let huge = "x".repeat(MAX_FRAME_BYTES + 1);
        let value = request_to_value(
            1,
            &IpcRequest::PinGame {
                folder_path: huge,
                game_name: "G".to_string(),
            },
        );
        assert!(
            serde_json::to_vec(&value).expect("serialize").len() > MAX_FRAME_BYTES,
            "test fixture must exceed the cap"
        );
        assert_eq!(MAX_FRAME_BYTES, 64 * 1024);
    }

    /// Named-pipe round-trip: Ping, GetPerformanceSnapshot,
    /// SetWorkloadProfile, then Shutdown over a real pipe instance secured
    /// with a current-user DACL.
    #[cfg(windows)]
    #[test]
    fn named_pipe_round_trip_ping_snapshot_profile_shutdown() {
        let pipe_name = format!(
            r"\\.\pipe\SoraDrive.Engine.Test.{}.{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0)
        );
        let service = test_service();
        let server = Arc::new(NamedPipeServer::new(pipe_name.clone(), service));
        let server_thread = {
            let server = server.clone();
            std::thread::Builder::new()
                .name("sora-ipc-test-server".to_string())
                .spawn(move || server.serve())
                .expect("spawn ipc server thread")
        };

        let ping = call(&pipe_name, &IpcRequest::Ping).expect("Ping over pipe");
        assert!(ping.is_ok(), "ping error: {:?}", ping.error);
        assert_eq!(ping.result.expect("ping result")["pong"], true);

        let snapshot = call(&pipe_name, &IpcRequest::GetPerformanceSnapshot)
            .expect("GetPerformanceSnapshot over pipe");
        assert!(snapshot.is_ok(), "snapshot error: {:?}", snapshot.error);
        let snapshot = snapshot.result.expect("snapshot result");
        assert_eq!(snapshot["ActiveProfile"], "Balanced");

        let profile = call(
            &pipe_name,
            &IpcRequest::SetWorkloadProfile {
                profile: "Gaming".to_string(),
            },
        )
        .expect("SetWorkloadProfile over pipe");
        assert!(profile.is_ok(), "profile error: {:?}", profile.error);
        assert_eq!(
            profile.result.expect("profile result")["active_profile"],
            "Gaming"
        );

        let snapshot2 = call(&pipe_name, &IpcRequest::GetPerformanceSnapshot)
            .expect("snapshot after profile change");
        assert_eq!(
            snapshot2.result.expect("snapshot2")["ActiveProfile"],
            "Gaming",
            "profile change must be visible in the next snapshot"
        );

        let status = call(&pipe_name, &IpcRequest::GetStatus).expect("GetStatus over pipe");
        assert!(status.is_ok());
        assert_eq!(
            status.result.expect("status")["background_sync_paused"],
            true
        );

        let shutdown = call(&pipe_name, &IpcRequest::Shutdown).expect("Shutdown over pipe");
        assert!(shutdown.is_ok());
        assert_eq!(shutdown.result.expect("shutdown")["shutting_down"], true);

        // Server must exit its accept loop after answering Shutdown.
        let serve_result = server_thread.join().expect("server thread panicked");
        serve_result.expect("serve() returns Ok after Shutdown");
        assert!(server.is_shutting_down());
    }
}
