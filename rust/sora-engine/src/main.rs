//! `sora-engine` binary entry point.
//!
//! Wires the full engine graph — shared `MetricsCollector`,
//! `StorageScheduler`, `HybridCacheManager` (L1/L2), `WriteCacheEngine`
//! with WAL crash recovery, and `EngineService` (which builds the
//! `GamingModeManager` around the same scheduler/metrics) — then serves
//! the Windows named-pipe IPC API until a `Shutdown` request or Ctrl+C.
//!
//! Usage:
//! ```text
//! sora-engine [--pipe-name <name>] [--config <path>] [--cache-dir <path>]
//! ```
//! `--pipe-name` accepts a full pipe path (`\\.\pipe\...`) or a bare name
//! (normalized to `\\.\pipe\<name>`); the default is
//! `\\.\pipe\SoraDrive.Engine.v1`. `--config` loads a .NET-compatible
//! `SoraDriveConfig` JSON file when it exists (defaults otherwise).
//! `--cache-dir` defaults to `<SyncRootPath>\.sora-cache`.

use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::Duration;

use sora_engine::cache::HybridCacheManager;
use sora_engine::config::SoraDriveConfig;
use sora_engine::error::{Result, SoraError};
use sora_engine::gaming::GamingModeManager;
use sora_engine::integrity::get_or_create_cache_key;
use sora_engine::io_engine::{IoEngine, IoEngineConfig};
use sora_engine::ipc::{call, EngineService, NamedPipeServer, DEFAULT_PIPE_NAME};
use sora_engine::scheduler::StorageScheduler;
use sora_engine::synchronization::{CloudResolver, WriteCacheEngine};
use sora_engine::telemetry::MetricsCollector;

const USAGE: &str = "\
Usage: sora-engine [--pipe-name <name>] [--config <path>] [--cache-dir <path>]

  --pipe-name <name>   Named pipe to serve (default: \\\\.\\pipe\\SoraDrive.Engine.v1;
                       a bare name is normalized to \\\\.\\pipe\\<name>)
  --config <path>      SoraDriveConfig JSON path (defaults when absent/missing)
  --cache-dir <path>   Cache/WAL directory (default: <SyncRootPath>\\.sora-cache)
  -h, --help           Show this help

Forms `--flag value` and `--flag=value` are both accepted. The engine
stops cleanly on an IPC `Shutdown` request or on Ctrl+C.";

#[derive(Debug, Clone, PartialEq, Eq)]
struct Args {
    pipe_name: String,
    config_path: Option<PathBuf>,
    cache_dir: Option<PathBuf>,
}

/// Parses CLI args. Returns `None` when help was requested.
fn parse_args<I>(args: I) -> Result<Option<Args>>
where
    I: IntoIterator<Item = String>,
{
    let mut pipe_name: Option<String> = None;
    let mut config_path: Option<PathBuf> = None;
    let mut cache_dir: Option<PathBuf> = None;

    let mut iter = args.into_iter();
    while let Some(arg) = iter.next() {
        let (flag, inline_value) = match arg.split_once('=') {
            Some((name, value)) if name.starts_with("--") => {
                (name.to_string(), Some(value.to_string()))
            }
            _ => (arg.clone(), None),
        };
        let mut take_value = |consumed: &Option<String>| -> Result<String> {
            match consumed {
                Some(value) if !value.is_empty() => Ok(value.clone()),
                Some(_) => Err(SoraError::InvalidArgument(format!(
                    "missing value for '{flag}'"
                ))),
                None => iter.next().ok_or_else(|| {
                    SoraError::InvalidArgument(format!("missing value for '{flag}'"))
                }),
            }
        };
        match flag.as_str() {
            "-h" | "--help" => return Ok(None),
            "--pipe-name" => pipe_name = Some(normalize_pipe_name(&take_value(&inline_value)?)),
            "--config" => config_path = Some(PathBuf::from(take_value(&inline_value)?)),
            "--cache-dir" => cache_dir = Some(PathBuf::from(take_value(&inline_value)?)),
            other => {
                return Err(SoraError::InvalidArgument(format!(
                    "unknown argument '{other}'\n{USAGE}"
                )))
            }
        }
    }

    Ok(Some(Args {
        pipe_name: pipe_name.unwrap_or_else(|| DEFAULT_PIPE_NAME.to_string()),
        config_path,
        cache_dir,
    }))
}

/// Accepts a full pipe path unchanged; prefixes a bare name with
/// `\\.\pipe\`.
fn normalize_pipe_name(name: &str) -> String {
    let trimmed = name.trim();
    if trimmed.starts_with(r"\\") {
        trimmed.to_string()
    } else {
        format!(r"\\.\pipe\{trimmed}")
    }
}

/// Loads the persisted config when the file exists; a missing explicit
/// path falls back to defaults with a warning (first-run behavior), while
/// a malformed file is a hard error.
fn load_config(path: Option<&Path>) -> Result<SoraDriveConfig> {
    let Some(path) = path else {
        return Ok(SoraDriveConfig::default());
    };
    if !path.exists() {
        tracing::warn!(
            config = %path.display(),
            "config file does not exist; using defaults"
        );
        return Ok(SoraDriveConfig::default());
    }
    let text = std::fs::read_to_string(path)?;
    // Tolerate a UTF-8 BOM (common from Windows editors); serde_json
    // rejects it, but .NET's reader accepts such files.
    let text = text.strip_prefix('\u{feff}').unwrap_or(&text);
    serde_json::from_str(text)
        .map_err(|e| SoraError::Json(format!("failed to parse config '{}': {e}", path.display())))
}

/// Ctrl+C future. On Windows this registers a real console control
/// handler (`SetConsoleCtrlHandler`) that always returns TRUE for
/// CTRL_C/CTRL_BREAK (so the OS never default-terminates the process)
/// and wakes the future via an atomic flag + stored waker. This avoids
/// relying on Tokio's watch-channel signal registry, whose handler
/// returns FALSE (default termination) when no receiver is subscribed
/// at delivery time. Off Windows it falls back to Tokio's signal.
fn ctrl_c_future() -> std::pin::Pin<Box<dyn std::future::Future<Output = ()> + Send>> {
    #[cfg(windows)]
    {
        Box::pin(ctrl_c_windows::CtrlC::new())
    }
    #[cfg(not(windows))]
    {
        match tokio::signal::ctrl_c() {
            Ok(future) => Box::pin(async move {
                let _ = future.await;
            }),
            Err(_) => Box::pin(std::future::pending::<()>()),
        }
    }
}

#[cfg(windows)]
mod ctrl_c_windows {
    use std::future::Future;
    use std::pin::Pin;
    use std::sync::atomic::{AtomicBool, Ordering};
    use std::sync::{Mutex, Once};
    use std::task::{Context, Poll, Waker};

    static REQUESTED: AtomicBool = AtomicBool::new(false);
    static WAKER: Mutex<Option<Waker>> = Mutex::new(None);
    static INSTALL_ONCE: Once = Once::new();

    // CTRL_C_EVENT / CTRL_BREAK_EVENT.
    const CTRL_C_EVENT: u32 = 0;
    const CTRL_BREAK_EVENT: u32 = 1;

    #[link(name = "kernel32")]
    extern "system" {
        fn SetConsoleCtrlHandler(
            handler: Option<unsafe extern "system" fn(u32) -> i32>,
            add: i32,
        ) -> i32;
    }

    unsafe extern "system" fn handler(event_type: u32) -> i32 {
        if event_type == CTRL_C_EVENT || event_type == CTRL_BREAK_EVENT {
            REQUESTED.store(true, Ordering::Relaxed);
            if let Ok(waker) = WAKER.lock() {
                if let Some(waker) = waker.as_ref() {
                    waker.wake_by_ref();
                }
            }
            1 // TRUE: handled; do not let the OS terminate the process.
        } else {
            0
        }
    }

    fn install() {
        INSTALL_ONCE.call_once(|| {
            // SAFETY: handler is a plain function pointer with no captured
            // state; it only touches statics. Failure (e.g. no console
            // attached, service launch) just means Ctrl+C never fires;
            // IPC Shutdown remains available.
            let ok = unsafe { SetConsoleCtrlHandler(Some(handler), 1) };
            if ok == 0 {
                eprintln!(
                    "sora-engine: SetConsoleCtrlHandler failed ({}); \
                     Ctrl+C handling unavailable, use IPC Shutdown",
                    std::io::Error::last_os_error()
                );
            }
        });
    }

    pub struct CtrlC;

    impl CtrlC {
        pub fn new() -> CtrlC {
            install();
            CtrlC
        }
    }

    impl Future for CtrlC {
        type Output = ();

        fn poll(self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<()> {
            if REQUESTED.load(Ordering::Relaxed) {
                return Poll::Ready(());
            }
            if let Ok(mut waker) = WAKER.lock() {
                *waker = Some(cx.waker().clone());
            }
            // Re-check after storing the waker so a signal racing the
            // store cannot be lost.
            if REQUESTED.load(Ordering::Relaxed) {
                Poll::Ready(())
            } else {
                Poll::Pending
            }
        }
    }
}

fn run() -> Result<()> {
    let args = match parse_args(std::env::args().skip(1))? {
        Some(args) => args,
        None => {
            println!("{USAGE}");
            return Ok(());
        }
    };

    // Default to INFO (startup/shutdown lifecycle) unless RUST_LOG says
    // otherwise; the plain fmt default would swallow those lines.
    let _ = tracing_subscriber::fmt()
        .with_ansi(false)
        .with_env_filter(
            tracing_subscriber::EnvFilter::try_from_default_env()
                .unwrap_or_else(|_| tracing_subscriber::EnvFilter::new("info")),
        )
        .try_init();

    let config = load_config(args.config_path.as_deref())?;
    let cache_dir = args
        .cache_dir
        .clone()
        .unwrap_or_else(|| Path::new(&config.sync_root_path).join(".sora-cache"));
    let wal_path = cache_dir.join("write-cache.wal");

    // One shared collector feeds the cache, the write-back engine, and
    // the IPC service snapshots.
    let metrics = Arc::new(MetricsCollector::new());
    metrics.set_active_profile(config.workload_profile);
    let scheduler = Arc::new(StorageScheduler::with_config(config.clone()));

    let encryption_key = if config.encrypt_cache_at_rest {
        let sealed_path = cache_dir.join("cache-key.dpapi");
        Some(
            get_or_create_cache_key(&sealed_path)
                .map(|key| key.to_vec())
                .map_err(|e| {
                    SoraError::Crypto(format!(
                        "failed to load/create cache encryption key at '{}': {e}",
                        sealed_path.display()
                    ))
                })?,
        )
    } else {
        None
    };

    let cache = Arc::new(
        HybridCacheManager::from_sora_config(
            &cache_dir,
            &config,
            encryption_key,
            Some(metrics.clone()),
        )
        .map_err(|e| {
            SoraError::Internal(format!(
                "failed to open hybrid cache at '{}': {e}",
                cache_dir.display()
            ))
        })?,
    );

    // No cloud accounts are configured at process start (accounts live in
    // the persisted config; wiring live GCS clients here is a later phase),
    // so the resolver honestly reports "no client" per account: recovered
    // WriteBack writes stay pending locally instead of being dropped.
    let resolver: CloudResolver = Arc::new(|_account_id: &str| None);

    let io_engine = IoEngine::new(IoEngineConfig::default())?;
    let cpu_permits = io_engine.cpu_permits();

    io_engine.block_on(async move {
        let write_engine = Arc::new(WriteCacheEngine::new(
            resolver,
            cache.clone(),
            &wal_path,
            Some(metrics.clone()),
            config.write_mode,
        )?);

        let recovery_started = std::time::Instant::now();
        let recovered = write_engine.recover_pending_writes()?;
        tracing::info!(
            recovered,
            pending_writes = write_engine.pending_count(),
            wal = %wal_path.display(),
            recovery_elapsed_ms = recovery_started.elapsed().as_secs_f64() * 1000.0,
            "WAL crash recovery complete"
        );

        let service = EngineService::new_with_components(
            config.clone(),
            metrics.clone(),
            scheduler,
            Some(cache.clone()),
            Some(write_engine.clone()),
        );

        // Apply the configured profile's queue gates at startup, exactly
        // as a SetWorkloadProfile IPC request would.
        let tuning = service.scheduler().apply_profile(config.workload_profile);
        if tuning.pause_background_sync {
            service.queue().pause();
        }
        if tuning.offline_only {
            service.queue().enter_offline();
        }
        service.refresh_telemetry_context();

        let gaming: &Arc<GamingModeManager> = service.gaming();
        tracing::info!(
            active_profile = ?service.scheduler().active_profile(),
            detected_workload = ?service.scheduler().detected_workload(),
            pinned_games = gaming.pinned_game_count(),
            gaming_mode_active = gaming.is_gaming_mode_active(),
            cache_blocks = cache.l2_block_count(),
            encrypt_at_rest = cache.is_encrypt_at_rest(),
            cpu_permits,
            "sora-engine service initialized"
        );

        let pipe_name = args.pipe_name.clone();
        let server = Arc::new(NamedPipeServer::new(pipe_name.clone(), service));
        tracing::info!(pipe = %pipe_name, "starting named pipe IPC server");

        let server_for_serve = server.clone();
        let mut serve_handle = tokio::task::spawn_blocking(move || server_for_serve.serve());

        tokio::select! {
            joined = &mut serve_handle => {
                write_engine.stop();
                match joined {
                    Ok(result) => result,
                    Err(e) => Err(SoraError::Internal(format!(
                        "ipc serve task failed to complete: {e}"
                    ))),
                }
            }
            () = ctrl_c_future() => {
                tracing::info!("ctrl-c received; shutting down ipc server gracefully");
                server.request_shutdown();
                // Wake a serve loop blocked in ConnectNamedPipe by making
                // a real (Shutdown) connection; the reply also serves as
                // the graceful-exit handshake when a client is idle.
                let wake_pipe = pipe_name.clone();
                let _ = tokio::task::spawn_blocking(move || {
                    call(&wake_pipe, &sora_engine::ipc::IpcRequest::Shutdown)
                })
                .await;
                write_engine.stop();
                match tokio::time::timeout(Duration::from_secs(5), &mut serve_handle).await {
                    Ok(Ok(result)) => result,
                    Ok(Err(e)) => Err(SoraError::Internal(format!(
                        "ipc serve task failed to complete: {e}"
                    ))),
                    Err(_) => {
                        tracing::warn!(
                            "ipc serve loop did not exit within 5s of ctrl-c; exiting process"
                        );
                        std::process::exit(0);
                    }
                }
            }
        }
    })?;

    tracing::info!("sora-engine stopped cleanly");
    Ok(())
}

fn main() {
    if let Err(error) = run() {
        eprintln!("sora-engine failed: {error}");
        eprintln!("{USAGE}");
        std::process::exit(1);
    }
}
