//! Sora Drive native engine (`sora-engine`).
//!
//! Phase 2A landed the core engine modules — configuration (`.NET`-JSON
//! compatible), telemetry, integrity/crypto, the crash-safe journal, the
//! adaptive chunk manager, the hybrid L1/L2 cache, and the Tokio I/O
//! engine. Phase 2B fills in the remaining modules from the migration map
//! (`docs/RUST_MIGRATION_AUDIT.md` §2.2): prefetch scheduling, storage
//! intelligence, GCS cloud storage (JSON API + generation preconditions),
//! write-back synchronization with WAL recovery, the Windows Cloud Files
//! (`cldflt.sys`) provider, gaming mode, and the named-pipe IPC server the
//! binary entry point wires together.

pub mod cache;
pub mod chunk_manager;
pub mod cloud_storage;
pub mod config;
pub mod error;
pub mod filesystem;
pub mod gaming;
pub mod integrity;
pub mod io_engine;
pub mod ipc;
pub mod journal;
pub mod prefetch;
pub mod scheduler;
pub mod synchronization;
pub mod telemetry;

pub use config::{
    CacheStats, CacheWriteMode, PerformanceSnapshot, PinnedGameEntry, SoraDriveConfig,
    WorkloadProfile, WorkloadType,
};
pub use error::{Result, SoraError};
