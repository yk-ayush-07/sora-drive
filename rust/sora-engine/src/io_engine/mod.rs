//! Tokio I/O engine configuration and bounded blocking pools.
//!
//! Latency-sensitive async I/O (CFAPI callbacks, cloud transport, IPC)
//! runs on a multi-thread Tokio runtime, while CPU-heavy work — AES-GCM
//! encryption, SHA-256 hashing, compression — runs on `spawn_blocking`
//! gated by a dedicated semaphore pool ([`IoEngine::run_cpu_bound`]). The
//! semaphore bounds concurrent CPU jobs to an explicit permit count, so a
//! crypto backlog can never starve the remaining blocking threads that
//! disk reads/writes use ([`IoEngine::run_blocking`]).

use std::future::Future;
use std::sync::Arc;

use tokio::runtime::{Handle, Runtime};
use tokio::sync::{OwnedSemaphorePermit, Semaphore};

use crate::error::{Result, SoraError};

/// Runtime sizing for the engine.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct IoEngineConfig {
    /// Async worker threads; 0 = Tokio default (number of cores).
    pub worker_threads: usize,
    /// Maximum blocking-pool threads (disk I/O + CPU jobs share the pool,
    /// CPU jobs are additionally semaphore-bounded).
    pub max_blocking_threads: usize,
    /// Concurrent CPU-bound (crypto/hashing) jobs. Defaults to
    /// `min(available_parallelism, 4)`, at least 1.
    pub cpu_permits: usize,
}

impl Default for IoEngineConfig {
    fn default() -> Self {
        let cpu_permits = std::thread::available_parallelism()
            .map(|n| n.get())
            .unwrap_or(2)
            .clamp(1, 4);
        IoEngineConfig {
            worker_threads: 0,
            max_blocking_threads: 64,
            cpu_permits,
        }
    }
}

impl IoEngineConfig {
    /// Validates the sizing invariants before building a runtime.
    pub fn validate(&self) -> Result<()> {
        if self.cpu_permits == 0 {
            return Err(SoraError::InvalidArgument(
                "cpu_permits must be at least 1".to_string(),
            ));
        }
        if self.max_blocking_threads == 0 {
            return Err(SoraError::InvalidArgument(
                "max_blocking_threads must be at least 1".to_string(),
            ));
        }
        if self.max_blocking_threads < self.cpu_permits {
            return Err(SoraError::InvalidArgument(format!(
                "max_blocking_threads ({}) must be >= cpu_permits ({})",
                self.max_blocking_threads, self.cpu_permits
            )));
        }
        Ok(())
    }
}

/// Builds (but does not start work on) the multi-thread runtime described
/// by `config`.
pub fn build_runtime(config: &IoEngineConfig) -> Result<Runtime> {
    config.validate()?;
    let mut builder = tokio::runtime::Builder::new_multi_thread();
    builder
        .enable_all()
        .max_blocking_threads(config.max_blocking_threads)
        .thread_name("sora-engine-io");
    if config.worker_threads > 0 {
        builder.worker_threads(config.worker_threads);
    }
    builder.build().map_err(SoraError::Io)
}

/// Owned multi-thread runtime plus the bounded CPU-job semaphore.
pub struct IoEngine {
    runtime: Runtime,
    cpu_semaphore: Arc<Semaphore>,
    cpu_permits: usize,
}

impl std::fmt::Debug for IoEngine {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("IoEngine")
            .field("cpu_permits", &self.cpu_permits)
            .field(
                "cpu_available_permits",
                &self.cpu_semaphore.available_permits(),
            )
            .finish_non_exhaustive()
    }
}

impl IoEngine {
    /// Builds the engine with its runtime and CPU semaphore.
    pub fn new(config: IoEngineConfig) -> Result<Self> {
        let runtime = build_runtime(&config)?;
        Ok(IoEngine {
            runtime,
            cpu_semaphore: Arc::new(Semaphore::new(config.cpu_permits)),
            cpu_permits: config.cpu_permits,
        })
    }

    pub fn cpu_permits(&self) -> usize {
        self.cpu_permits
    }

    pub fn handle(&self) -> &Handle {
        self.runtime.handle()
    }

    pub fn runtime(&self) -> &Runtime {
        &self.runtime
    }

    /// Drives a future to completion on the engine runtime.
    pub fn block_on<F>(&self, future: F) -> F::Output
    where
        F: Future,
    {
        self.runtime.block_on(future)
    }

    /// Spawns an async task on the engine runtime.
    pub fn spawn<F>(&self, future: F) -> tokio::task::JoinHandle<F::Output>
    where
        F: Future + Send + 'static,
        F::Output: Send + 'static,
    {
        self.runtime.spawn(future)
    }

    /// Runs CPU-heavy work (crypto/hashing) on the blocking pool, holding
    /// one CPU permit for the job's whole duration. Excess jobs queue on
    /// the semaphore instead of occupying blocking threads, keeping disk
    /// I/O latency isolated from crypto backlog.
    pub async fn run_cpu_bound<F, T>(&self, job: F) -> Result<T>
    where
        F: FnOnce() -> Result<T> + Send + 'static,
        T: Send + 'static,
    {
        let permit: OwnedSemaphorePermit = Arc::clone(&self.cpu_semaphore)
            .acquire_owned()
            .await
            .map_err(|_| SoraError::Cancelled)?;
        // Runtime::spawn_blocking (not the task-local one) so the job
        // always lands on *this* engine's bounded blocking pool, even when
        // the caller runs on a different runtime.
        let joined = self
            .runtime
            .spawn_blocking(move || {
                let _permit = permit;
                job()
            })
            .await;
        match joined {
            Ok(result) => result,
            Err(join_error) => Err(SoraError::Internal(format!(
                "blocking CPU job failed to complete: {join_error}"
            ))),
        }
    }

    /// Runs blocking disk I/O on the pool without consuming a CPU permit.
    pub async fn run_blocking<F, T>(&self, job: F) -> Result<T>
    where
        F: FnOnce() -> Result<T> + Send + 'static,
        T: Send + 'static,
    {
        let joined = self.runtime.spawn_blocking(job).await;
        match joined {
            Ok(result) => result,
            Err(join_error) => Err(SoraError::Internal(format!(
                "blocking I/O job failed to complete: {join_error}"
            ))),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicUsize, Ordering};

    fn test_config(cpu_permits: usize) -> IoEngineConfig {
        IoEngineConfig {
            worker_threads: 2,
            max_blocking_threads: 8,
            cpu_permits,
        }
    }

    #[test]
    fn config_validation_rejects_zero_permits() {
        let err = test_config(0)
            .validate()
            .expect_err("zero permits must fail");
        assert!(matches!(err, SoraError::InvalidArgument(_)), "got {err:?}");
        assert!(IoEngine::new(test_config(0)).is_err());
    }

    #[test]
    fn cpu_bound_job_returns_value_and_propagates_errors() {
        let engine = IoEngine::new(test_config(2)).expect("engine");
        let value = engine
            .block_on(engine.run_cpu_bound(|| Ok::<i32, SoraError>(42)))
            .expect("cpu job");
        assert_eq!(value, 42);

        let err = engine
            .block_on(engine.run_cpu_bound(|| Err::<(), SoraError>(SoraError::Cancelled)))
            .expect_err("job error must propagate");
        assert!(matches!(err, SoraError::Cancelled), "got {err:?}");

        // Plain blocking (disk-style) jobs work without a CPU permit too.
        let text = engine
            .block_on(engine.run_blocking(|| Ok::<String, SoraError>("disk".to_string())))
            .expect("blocking job");
        assert_eq!(text, "disk");
    }

    #[test]
    fn cpu_semaphore_bounds_concurrency() {
        let engine = Arc::new(IoEngine::new(test_config(2)).expect("engine"));
        let active = Arc::new(AtomicUsize::new(0));
        let max_active = Arc::new(AtomicUsize::new(0));
        let completed = Arc::new(AtomicUsize::new(0));

        let engine_for_block = Arc::clone(&engine);
        let active_for_block = Arc::clone(&active);
        let max_active_for_block = Arc::clone(&max_active);
        let completed_for_block = Arc::clone(&completed);
        engine.block_on(async move {
            let mut handles = Vec::new();
            for _ in 0..8 {
                let engine = Arc::clone(&engine_for_block);
                let active = Arc::clone(&active_for_block);
                let max_active = Arc::clone(&max_active_for_block);
                let completed = Arc::clone(&completed_for_block);
                handles.push(tokio::spawn(async move {
                    engine
                        .run_cpu_bound(move || {
                            let now_active = active.fetch_add(1, Ordering::SeqCst) + 1;
                            max_active.fetch_max(now_active, Ordering::SeqCst);
                            std::thread::sleep(std::time::Duration::from_millis(25));
                            active.fetch_sub(1, Ordering::SeqCst);
                            completed.fetch_add(1, Ordering::SeqCst);
                            Ok::<(), SoraError>(())
                        })
                        .await
                        .expect("cpu job");
                }));
            }
            for handle in handles {
                handle.await.expect("spawned task");
            }
        });

        assert_eq!(completed.load(Ordering::SeqCst), 8);
        let peak = max_active.load(Ordering::SeqCst);
        assert!(
            peak <= 2,
            "peak concurrency {peak} must respect cpu_permits=2"
        );
        assert!(peak >= 1, "jobs must actually run");
    }
}
