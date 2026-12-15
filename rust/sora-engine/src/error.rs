//! Typed engine errors.
//!
//! The variants intentionally mirror the failure classes the .NET engine
//! distinguishes today: HTTP 412 generation preconditions
//! (`CloudPreconditionFailedException`), re-authentication requirements,
//! corruption detected by hash/AES-GCM authentication, cancellation, and
//! insufficient local disk space. Callers must be able to match on these
//! without parsing message strings.

use std::path::PathBuf;
use thiserror::Error;

/// Result alias used throughout the engine.
pub type Result<T> = std::result::Result<T, SoraError>;

/// Every recoverable engine failure.
#[derive(Debug, Error)]
pub enum SoraError {
    /// A generation/ETag precondition no longer matches the server object
    /// (HTTP 412). This is a conflict, never a transient error to retry blindly
    /// and never a reason to silently overwrite the remote object.
    #[error(
        "precondition failed{file_id_part}: expected generation {expected_generation:?} is no longer current ({message})",
        file_id_part = file_id.as_deref().map(|id| format!(" for '{id}'")).unwrap_or_default()
    )]
    PreconditionFailed {
        /// Object/file identifier whose precondition failed, when known.
        file_id: Option<String>,
        /// Generation the caller expected to still be current, when known.
        expected_generation: Option<String>,
        /// Human-readable detail.
        message: String,
    },

    /// The stored credential is missing/expired and interactive
    /// re-authentication is required before the provider can be used.
    #[error("authentication required{provider_part}: {message}", provider_part = provider.as_deref().map(|p| format!(" for provider '{p}'")).unwrap_or_default())]
    AuthRequired {
        /// Provider identifier (for example `gcs`), when known.
        provider: Option<String>,
        /// Human-readable detail.
        message: String,
    },

    /// Stored bytes failed integrity/authentication checks (hash mismatch,
    /// bad SENC framing, bad WAL CRC, tampering). Corrupt cache blocks are
    /// purged and re-fetched; corrupt journal tails are truncated.
    #[error("corruption detected{path_part}: {message}", path_part = path.as_deref().map(|p| format!(" at '{}'", p.display())).unwrap_or_default())]
    Corruption {
        /// File involved, when known.
        path: Option<PathBuf>,
        /// Human-readable detail.
        message: String,
    },

    /// Cryptographic operation failure that is *not* data corruption, for
    /// example an invalid AES key length or unavailable DPAPI.
    #[error("cryptographic failure: {0}")]
    Crypto(String),

    /// Underlying operating-system I/O failure.
    #[error(transparent)]
    Io(#[from] std::io::Error),

    /// The operation was cancelled by the caller.
    #[error("operation cancelled")]
    Cancelled,

    /// Not enough local disk space for an operation, accounting for the
    /// configured free-disk safety floor.
    #[error("insufficient disk space: required at least {required_bytes} bytes, available {available_bytes} bytes ({message})")]
    InsufficientSpace {
        /// Bytes the operation needed to be able to proceed.
        required_bytes: u64,
        /// Bytes actually available (after the safety floor, where relevant).
        available_bytes: u64,
        /// Human-readable detail.
        message: String,
    },

    /// A referenced file/block/account does not exist.
    #[error("not found: {0}")]
    NotFound(String),

    /// An argument violates an engine invariant (empty identifiers, zero
    /// chunk size, oversized WAL payload, wrong key length, ...).
    #[error("invalid argument: {0}")]
    InvalidArgument(String),

    /// Malformed JSON in a persisted document (config, manifest, CAS index).
    #[error("invalid JSON: {0}")]
    Json(String),

    /// Internal invariant violation or a panicked background task.
    #[error("internal error: {0}")]
    Internal(String),
}

impl From<serde_json::Error> for SoraError {
    fn from(error: serde_json::Error) -> Self {
        SoraError::Json(error.to_string())
    }
}

impl SoraError {
    /// Builds a [`SoraError::PreconditionFailed`] mirroring the .NET
    /// `CloudPreconditionFailedException(fileId, expectedGeneration)` shape.
    pub fn precondition_failed(
        file_id: Option<String>,
        expected_generation: Option<String>,
    ) -> Self {
        let message = match (&file_id, &expected_generation) {
            (Some(file), Some(generation)) => format!(
                "precondition failed for '{file}': expected generation '{generation}' is no longer current"
            ),
            (Some(file), None) => format!("precondition failed for '{file}'"),
            (None, Some(generation)) => {
                format!("expected generation '{generation}' is no longer current")
            }
            (None, None) => "precondition failed".to_string(),
        };
        SoraError::PreconditionFailed {
            file_id,
            expected_generation,
            message,
        }
    }

    /// Builds an [`SoraError::AuthRequired`] for a provider.
    pub fn auth_required(provider: Option<String>, message: impl Into<String>) -> Self {
        SoraError::AuthRequired {
            provider,
            message: message.into(),
        }
    }

    /// Builds a [`SoraError::Corruption`] for an optional path.
    pub fn corruption(path: Option<PathBuf>, message: impl Into<String>) -> Self {
        SoraError::Corruption {
            path,
            message: message.into(),
        }
    }

    /// `true` when this is a caller cancellation.
    pub fn is_cancelled(&self) -> bool {
        matches!(self, SoraError::Cancelled)
    }

    /// `true` when this is a generation-precondition (HTTP 412) conflict.
    pub fn is_precondition_failed(&self) -> bool {
        matches!(self, SoraError::PreconditionFailed { .. })
    }
}
