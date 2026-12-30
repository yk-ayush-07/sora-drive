//! Adaptive chunking (port of `AdaptiveChunkEngine` +
//! `ChunkManifestStore`).
//!
//! Tier selection is a direct port of the .NET `SelectTierSize` table:
//! 64 KiB / 512 KiB / 4 MiB tiers chosen by file size, detected
//! [`WorkloadType`], and [`WorkloadProfile`]. Manifests keep the .NET
//! store's camelCase JSON shape (`fileId`, `chunks[].sha256`, ...) and the
//! same sanitized on-disk layout (`<sha256-prefix16(account)>/<...>.json`),
//! so manifests remain interchangeable with the existing engine.

use std::path::{Path, PathBuf};

use serde::{Deserialize, Serialize};

use crate::config::{
    now_rfc3339_utc, AdaptiveChunkPolicy, SoraDriveConfig, WorkloadProfile, WorkloadType,
};
use crate::error::{Result, SoraError};
use crate::integrity;

pub use crate::config::AdaptiveChunkPolicy as ChunkPolicy;

/// One content-addressed chunk within a file (C# `ChunkDescriptor`).
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ChunkDescriptor {
    pub chunk_index: u32,
    pub offset: u64,
    pub length: u64,
    /// Lowercase hex SHA-256 of the plaintext chunk.
    pub sha256: String,
    pub is_dirty: bool,
    pub is_synced: bool,
    pub tier_size_bytes: u64,
}

/// Manifest of all chunks for one file (C# `FileChunkManifest`). The Rust
/// name drops the redundant `File` prefix; the JSON shape is unchanged.
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct ChunkManifest {
    pub file_id: String,
    pub account_id: String,
    pub plaintext_length: u64,
    pub chunks: Vec<ChunkDescriptor>,
    pub total_bytes: u64,
    pub chunked_bytes: u64,
    #[serde(default = "now_rfc3339_utc")]
    pub last_verified_utc: String,
}

impl ChunkManifest {
    /// Builds a manifest for `content` by hashing each planned chunk.
    /// Panics never on sizing: chunk ranges come from a plan over the
    /// same length, sliced with checked conversions.
    pub fn from_content(
        account_id: impl Into<String>,
        file_id: impl Into<String>,
        content: &[u8],
        plan: &ChunkPlan,
    ) -> Self {
        let mut chunks = Vec::with_capacity(plan.chunks.len());
        let mut chunked_bytes: u64 = 0;
        for range in &plan.chunks {
            let start = usize::try_from(range.offset).unwrap_or(usize::MAX);
            let len = usize::try_from(range.length).unwrap_or(0);
            let slice: &[u8] = if start < content.len() {
                let end = start.saturating_add(len).min(content.len());
                &content[start..end]
            } else {
                &[]
            };
            chunked_bytes += range.length;
            chunks.push(ChunkDescriptor {
                chunk_index: range.index,
                offset: range.offset,
                length: range.length,
                sha256: integrity::sha256_hex(slice),
                is_dirty: false,
                is_synced: false,
                tier_size_bytes: plan.tier_size_bytes,
            });
        }
        let plaintext_length = content.len() as u64;
        ChunkManifest {
            file_id: file_id.into(),
            account_id: account_id.into(),
            plaintext_length,
            chunks,
            total_bytes: plaintext_length,
            chunked_bytes,
            last_verified_utc: now_rfc3339_utc(),
        }
    }

    /// Chunks whose bytes are unavailable or whose hash does not match
    /// `content`. See [`get_missing_chunks`] for the exact rules.
    pub fn missing_chunks(&self, content: &[u8]) -> Vec<ChunkDescriptor> {
        get_missing_chunks(self, content)
    }
}

/// One planned chunk range inside a plaintext.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct ChunkRange {
    pub index: u32,
    pub offset: u64,
    pub length: u64,
}

/// Result of planning chunk boundaries for a plaintext length.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ChunkPlan {
    pub tier_size_bytes: u64,
    pub total_length: u64,
    pub chunks: Vec<ChunkRange>,
}

impl ChunkPlan {
    pub fn chunk_count(&self) -> usize {
        self.chunks.len()
    }

    pub fn is_empty(&self) -> bool {
        self.chunks.is_empty()
    }
}

/// Selects chunk tiers and plans chunk boundaries.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct AdaptiveChunkEngine {
    policy: AdaptiveChunkPolicy,
}

impl AdaptiveChunkEngine {
    pub fn new(policy: AdaptiveChunkPolicy) -> Self {
        AdaptiveChunkEngine { policy }
    }

    /// Builds an engine from persisted config tier sizes.
    pub fn from_config(config: &SoraDriveConfig) -> Self {
        AdaptiveChunkEngine {
            policy: AdaptiveChunkPolicy {
                tier_small_bytes: config.chunk_size_tier_small_bytes,
                tier_medium_bytes: config.chunk_size_tier_medium_bytes,
                tier_large_bytes: config.chunk_size_tier_large_bytes,
                min_free_disk_space_bytes: config.min_free_disk_space_bytes,
            },
        }
    }

    pub fn policy(&self) -> AdaptiveChunkPolicy {
        self.policy
    }

    pub fn tier_small_bytes(&self) -> u64 {
        self.policy.tier_small_bytes
    }

    pub fn tier_medium_bytes(&self) -> u64 {
        self.policy.tier_medium_bytes
    }

    pub fn tier_large_bytes(&self) -> u64 {
        self.policy.tier_large_bytes
    }

    /// Selects the optimal chunk size for a file. Direct port of the .NET
    /// `SelectTierSize` decision table, including its profile nudges for
    /// the `General` workload.
    pub fn select_tier_size(
        &self,
        file_size: u64,
        workload_type: WorkloadType,
        profile: WorkloadProfile,
    ) -> u64 {
        let small = self.policy.tier_small_bytes;
        let medium = self.policy.tier_medium_bytes;
        let large = self.policy.tier_large_bytes;

        // Empty / tiny files always use the small tier.
        if file_size <= small {
            return small;
        }

        match workload_type {
            WorkloadType::RandomAccess | WorkloadType::SoftwareDevelopment => {
                // Metadata-heavy / random access: small chunks.
                small
            }
            WorkloadType::Sequential | WorkloadType::LargeTransfer | WorkloadType::VideoEditing => {
                // Large sequential streaming: large chunks.
                large
            }
            WorkloadType::Gaming => {
                // Large assets (textures, paks) -> large; smaller -> medium.
                if file_size > medium {
                    large
                } else {
                    medium
                }
            }
            WorkloadType::DataProcessing => {
                if file_size > large {
                    large
                } else {
                    medium
                }
            }
            WorkloadType::General => self.select_by_size_and_profile(file_size, profile),
        }
    }

    fn select_by_size_and_profile(&self, file_size: u64, profile: WorkloadProfile) -> u64 {
        let small = self.policy.tier_small_bytes;
        let medium = self.policy.tier_medium_bytes;
        let large = self.policy.tier_large_bytes;

        match profile {
            WorkloadProfile::Gaming | WorkloadProfile::Creator => {
                // Prefer larger chunks for media/gaming workloads.
                if file_size > medium {
                    large
                } else if file_size > small {
                    medium
                } else {
                    small
                }
            }
            WorkloadProfile::Developer | WorkloadProfile::Offline => {
                // Prefer smaller chunks (lots of small files, random access).
                if file_size > large.saturating_mul(2) {
                    large
                } else if file_size > medium.saturating_mul(2) {
                    medium
                } else {
                    small
                }
            }
            WorkloadProfile::Balanced | WorkloadProfile::Performance => {
                // <= small -> small, <= large -> medium, > large -> large.
                if file_size > large {
                    large
                } else if file_size > small {
                    medium
                } else {
                    small
                }
            }
        }
    }

    /// Plans chunk boundaries for a plaintext of `plaintext_length` using
    /// an explicit tier size. A zero-length plaintext plans zero chunks.
    pub fn plan_chunks(&self, plaintext_length: u64, tier_size_bytes: u64) -> Result<ChunkPlan> {
        if tier_size_bytes == 0 {
            return Err(SoraError::InvalidArgument(
                "tier size must be greater than zero".to_string(),
            ));
        }
        if plaintext_length == 0 {
            return Ok(ChunkPlan {
                tier_size_bytes,
                total_length: 0,
                chunks: Vec::new(),
            });
        }

        let chunk_count_u128 = (plaintext_length as u128).div_ceil(tier_size_bytes as u128);
        let chunk_count = usize::try_from(chunk_count_u128).map_err(|_| {
            SoraError::InvalidArgument(format!(
                "plaintext of {plaintext_length} bytes at tier {tier_size_bytes} needs \
                 {chunk_count_u128} chunks, which does not fit in memory to plan"
            ))
        })?;

        let mut chunks = Vec::with_capacity(chunk_count);
        let mut offset: u64 = 0;
        let mut remaining: u64 = plaintext_length;
        for i in 0..chunk_count {
            let index = u32::try_from(i).map_err(|_| {
                SoraError::InvalidArgument(format!(
                    "chunk index {i} exceeds the u32 manifest index range"
                ))
            })?;
            let length = remaining.min(tier_size_bytes);
            chunks.push(ChunkRange {
                index,
                offset,
                length,
            });
            offset += length;
            remaining -= length;
        }

        Ok(ChunkPlan {
            tier_size_bytes,
            total_length: plaintext_length,
            chunks,
        })
    }

    /// Selects a tier for the file, then plans its chunks in one call.
    pub fn plan_for_file(
        &self,
        file_size: u64,
        workload_type: WorkloadType,
        profile: WorkloadProfile,
    ) -> Result<ChunkPlan> {
        let tier = self.select_tier_size(file_size, workload_type, profile);
        self.plan_chunks(file_size, tier)
    }
}

// ---------------------------------------------------------------------------
// Missing-chunk detection (parity with ChunkManifestStore.GetMissingChunks)
// ---------------------------------------------------------------------------

/// Returns the chunks that are missing from `content`: zero/negative
/// length ranges, ranges extending past the available content, and ranges
/// whose SHA-256 does not match the manifest (compared case-insensitively).
pub fn get_missing_chunks(manifest: &ChunkManifest, content: &[u8]) -> Vec<ChunkDescriptor> {
    manifest
        .chunks
        .iter()
        .filter(|chunk| !verify_chunk(chunk, content))
        .cloned()
        .collect()
}

/// Verifies one chunk's bytes in `content` against its stored hash.
pub fn verify_chunk(chunk: &ChunkDescriptor, content: &[u8]) -> bool {
    if chunk.length == 0 {
        return false;
    }
    let start = match usize::try_from(chunk.offset) {
        Ok(v) => v,
        Err(_) => return false,
    };
    let len = match usize::try_from(chunk.length) {
        Ok(v) => v,
        Err(_) => return false,
    };
    let end = match start.checked_add(len) {
        Some(v) => v,
        None => return false,
    };
    if end > content.len() {
        return false;
    }
    let actual = integrity::sha256_hex(&content[start..end]);
    actual.eq_ignore_ascii_case(&chunk.sha256)
}

// ---------------------------------------------------------------------------
// Manifest persistence
// ---------------------------------------------------------------------------

/// Persists chunk manifests to disk (per-account sanitized directories,
/// atomic temp+rename writes), mirroring `ChunkManifestStore`.
#[derive(Debug, Clone)]
pub struct ChunkManifestStore {
    manifests_root: PathBuf,
}

impl ChunkManifestStore {
    /// Opens a store rooted at `manifests_root`, creating it if needed.
    pub fn new(manifests_root: impl AsRef<Path>) -> Result<Self> {
        let root = manifests_root.as_ref().to_path_buf();
        std::fs::create_dir_all(&root)?;
        Ok(ChunkManifestStore {
            manifests_root: root,
        })
    }

    /// Default root: `%LOCALAPPDATA%\SoraDrive\ChunkManifests` on Windows,
    /// `$HOME/.local/share/SoraDrive/ChunkManifests` elsewhere.
    pub fn with_default_root() -> Result<Self> {
        Self::new(Self::default_root())
    }

    pub fn default_root() -> PathBuf {
        if cfg!(windows) {
            if let Some(local_app_data) = std::env::var_os("LOCALAPPDATA") {
                return PathBuf::from(local_app_data)
                    .join("SoraDrive")
                    .join("ChunkManifests");
            }
        }
        let home = std::env::var_os("HOME")
            .map(PathBuf::from)
            .unwrap_or_else(|| PathBuf::from("."));
        home.join(".local")
            .join("share")
            .join("SoraDrive")
            .join("ChunkManifests")
    }

    pub fn manifests_root(&self) -> &Path {
        &self.manifests_root
    }

    fn manifest_path(&self, account_id: &str, file_id: &str) -> PathBuf {
        self.manifests_root
            .join(sanitize_segment(account_id))
            .join(format!("{}.json", sanitize_segment(file_id)))
    }

    /// Persists a manifest atomically (same-directory temp + rename).
    pub fn save(&self, manifest: &ChunkManifest) -> Result<()> {
        if manifest.file_id.is_empty() {
            return Err(SoraError::InvalidArgument(
                "manifest FileId is required".to_string(),
            ));
        }
        if manifest.account_id.is_empty() {
            return Err(SoraError::InvalidArgument(
                "manifest AccountId is required".to_string(),
            ));
        }
        let file_path = self.manifest_path(&manifest.account_id, &manifest.file_id);
        if let Some(parent) = file_path.parent() {
            std::fs::create_dir_all(parent)?;
        }
        let bytes = serde_json::to_vec(manifest)?;
        let tmp_path = {
            let mut tmp = file_path.as_os_str().to_os_string();
            let nanos = std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_nanos())
                .unwrap_or(0);
            tmp.push(format!(".{}-{nanos}.tmp", std::process::id()));
            PathBuf::from(tmp)
        };
        let result = (|| -> Result<()> {
            std::fs::write(&tmp_path, &bytes)?;
            std::fs::rename(&tmp_path, &file_path)?;
            Ok(())
        })();
        if result.is_err() {
            let _ = std::fs::remove_file(&tmp_path);
        }
        result
    }

    /// Loads a manifest, or `None` when no manifest file exists.
    pub fn load(&self, account_id: &str, file_id: &str) -> Result<Option<ChunkManifest>> {
        let file_path = self.manifest_path(account_id, file_id);
        if !file_path.exists() {
            return Ok(None);
        }
        let bytes = std::fs::read(&file_path)?;
        let manifest: ChunkManifest =
            serde_json::from_slice(&bytes).map_err(|e| SoraError::Corruption {
                path: Some(file_path.clone()),
                message: format!("chunk manifest is not valid JSON: {e}"),
            })?;
        Ok(Some(manifest))
    }

    /// Deletes a manifest; a missing manifest is a no-op.
    pub fn delete(&self, account_id: &str, file_id: &str) -> Result<()> {
        let file_path = self.manifest_path(account_id, file_id);
        if file_path.exists() {
            std::fs::remove_file(&file_path)?;
        }
        Ok(())
    }

    /// Instance form of [`get_missing_chunks`] (parity with the .NET store).
    pub fn get_missing_chunks(
        &self,
        manifest: &ChunkManifest,
        content: &[u8],
    ) -> Vec<ChunkDescriptor> {
        get_missing_chunks(manifest, content)
    }

    /// Instance form of [`verify_chunk`].
    pub fn verify_chunk(&self, chunk: &ChunkDescriptor, content: &[u8]) -> bool {
        verify_chunk(chunk, content)
    }
}

/// First 16 lowercase hex characters of the SHA-256 of `segment`
/// (parity with the .NET store's `SanitizeSegment`, which uppercases;
/// Windows paths are case-insensitive so existing stores still resolve).
fn sanitize_segment(segment: &str) -> String {
    let digest = integrity::sha256_hex(segment.as_bytes());
    digest[..16].to_string()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn unique_temp_dir(test_name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "sora-engine-chunks-{test_name}-{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).expect("create temp dir");
        dir
    }

    #[test]
    fn tier_selection_matches_csharp_table() {
        let engine = AdaptiveChunkEngine::default();
        let small = 64 * 1024;
        let medium = 512 * 1024;
        let large = 4 * 1024 * 1024;

        // Empty/tiny always small, regardless of workload.
        assert_eq!(
            engine.select_tier_size(0, WorkloadType::Sequential, WorkloadProfile::Balanced),
            small
        );
        assert_eq!(
            engine.select_tier_size(1024, WorkloadType::Sequential, WorkloadProfile::Gaming),
            small
        );
        assert_eq!(
            engine.select_tier_size(small, WorkloadType::VideoEditing, WorkloadProfile::Creator),
            small
        );

        // Random/dev always small.
        assert_eq!(
            engine.select_tier_size(
                10 * 1024 * 1024,
                WorkloadType::RandomAccess,
                WorkloadProfile::Balanced
            ),
            small
        );
        assert_eq!(
            engine.select_tier_size(
                10 * 1024 * 1024,
                WorkloadType::SoftwareDevelopment,
                WorkloadProfile::Performance
            ),
            small
        );

        // Sequential / transfer / video always large (once past small).
        assert_eq!(
            engine.select_tier_size(
                small + 1,
                WorkloadType::Sequential,
                WorkloadProfile::Balanced
            ),
            large
        );
        assert_eq!(
            engine.select_tier_size(
                small + 1,
                WorkloadType::LargeTransfer,
                WorkloadProfile::Balanced
            ),
            large
        );
        assert_eq!(
            engine.select_tier_size(
                small + 1,
                WorkloadType::VideoEditing,
                WorkloadProfile::Balanced
            ),
            large
        );

        // Gaming workload: > medium -> large, otherwise medium.
        assert_eq!(
            engine.select_tier_size(
                100 * 1024 * 1024,
                WorkloadType::Gaming,
                WorkloadProfile::Balanced
            ),
            large
        );
        assert_eq!(
            engine.select_tier_size(medium, WorkloadType::Gaming, WorkloadProfile::Balanced),
            medium
        );
        assert_eq!(
            engine.select_tier_size(small + 1, WorkloadType::Gaming, WorkloadProfile::Balanced),
            medium
        );

        // DataProcessing: > large -> large, otherwise medium.
        assert_eq!(
            engine.select_tier_size(
                large + 1,
                WorkloadType::DataProcessing,
                WorkloadProfile::Balanced
            ),
            large
        );
        assert_eq!(
            engine.select_tier_size(
                large,
                WorkloadType::DataProcessing,
                WorkloadProfile::Balanced
            ),
            medium
        );

        // General + Balanced/Performance: size-tiered at small/large.
        assert_eq!(
            engine.select_tier_size(small + 1, WorkloadType::General, WorkloadProfile::Balanced),
            medium
        );
        assert_eq!(
            engine.select_tier_size(large, WorkloadType::General, WorkloadProfile::Performance),
            medium
        );
        assert_eq!(
            engine.select_tier_size(large + 1, WorkloadType::General, WorkloadProfile::Balanced),
            large
        );

        // General + Gaming/Creator profiles: boundaries move down.
        assert_eq!(
            engine.select_tier_size(small + 1, WorkloadType::General, WorkloadProfile::Creator),
            medium
        );
        assert_eq!(
            engine.select_tier_size(medium + 1, WorkloadType::General, WorkloadProfile::Gaming),
            large
        );
        assert_eq!(
            engine.select_tier_size(medium, WorkloadType::General, WorkloadProfile::Gaming),
            medium
        );

        // General + Developer/Offline profiles: boundaries double.
        assert_eq!(
            engine.select_tier_size(
                1024 * 1024,
                WorkloadType::General,
                WorkloadProfile::Developer
            ),
            small
        );
        assert_eq!(
            engine.select_tier_size(
                2 * medium,
                WorkloadType::General,
                WorkloadProfile::Developer
            ),
            small
        );
        assert_eq!(
            engine.select_tier_size(
                2 * medium + 1,
                WorkloadType::General,
                WorkloadProfile::Offline
            ),
            medium
        );
        assert_eq!(
            engine.select_tier_size(
                2 * large + 1,
                WorkloadType::General,
                WorkloadProfile::Developer
            ),
            large
        );
    }

    #[test]
    fn tier_selection_uses_custom_policy() {
        let policy = AdaptiveChunkPolicy {
            tier_small_bytes: 1024,
            tier_medium_bytes: 4096,
            tier_large_bytes: 16384,
            min_free_disk_space_bytes: 0,
        };
        let engine = AdaptiveChunkEngine::new(policy);
        assert_eq!(
            engine.select_tier_size(2048, WorkloadType::General, WorkloadProfile::Balanced),
            4096
        );
        assert_eq!(
            engine.select_tier_size(2048, WorkloadType::Sequential, WorkloadProfile::Balanced),
            16384
        );
    }

    #[test]
    fn chunk_planning_boundaries() {
        let engine = AdaptiveChunkEngine::default();

        let empty = engine.plan_chunks(0, 4096).expect("plan empty");
        assert_eq!(empty.chunk_count(), 0);
        assert!(empty.is_empty());

        let exact = engine.plan_chunks(4096, 4096).expect("plan exact");
        assert_eq!(exact.chunk_count(), 1);
        assert_eq!(
            exact.chunks[0],
            ChunkRange {
                index: 0,
                offset: 0,
                length: 4096
            }
        );

        let spill = engine.plan_chunks(4097, 4096).expect("plan spill");
        assert_eq!(spill.chunk_count(), 2);
        assert_eq!(
            spill.chunks[1],
            ChunkRange {
                index: 1,
                offset: 4096,
                length: 1
            }
        );

        let three = engine.plan_chunks(10, 4).expect("plan ten by four");
        assert_eq!(three.chunk_count(), 3);
        assert_eq!(three.chunks[2].offset, 8);
        assert_eq!(three.chunks[2].length, 2);

        let err = engine.plan_chunks(100, 0).expect_err("zero tier must fail");
        assert!(matches!(err, SoraError::InvalidArgument(_)), "got {err:?}");

        // plan_for_file composes tier selection + planning.
        let plan = engine
            .plan_for_file(2048, WorkloadType::RandomAccess, WorkloadProfile::Balanced)
            .expect("plan for tiny random-access file");
        assert_eq!(plan.tier_size_bytes, 64 * 1024);
        assert_eq!(plan.chunk_count(), 1);
    }

    #[test]
    fn manifest_build_and_missing_detection() {
        let engine = AdaptiveChunkEngine::default();
        let content: Vec<u8> = (0..100u8).collect();
        let plan = engine.plan_chunks(content.len() as u64, 16).expect("plan");
        let manifest = ChunkManifest::from_content("acct-1", "file-1", &content, &plan);
        assert_eq!(manifest.plaintext_length, 100);
        assert_eq!(manifest.total_bytes, 100);
        assert_eq!(manifest.chunked_bytes, 100);
        assert_eq!(manifest.chunks.len(), 7); // ceil(100/16)
        assert_eq!(
            manifest.chunks[0].sha256,
            integrity::sha256_hex(&content[0..16])
        );
        assert!(manifest.missing_chunks(&content).is_empty());
        assert!(verify_chunk(&manifest.chunks[3], &content));

        // Tamper with one byte in chunk 2 (offsets 32..48): only it is missing.
        let mut tampered = content.clone();
        tampered[40] ^= 0xFF;
        let missing = manifest.missing_chunks(&tampered);
        assert_eq!(missing.len(), 1);
        assert_eq!(missing[0].chunk_index, 2);

        // Truncated content: every chunk past the end is missing.
        let truncated = &content[..20];
        let missing = manifest.missing_chunks(truncated);
        // chunk0 (0..16) ok; chunk1 (16..32) extends past 20 -> missing; rest missing.
        assert_eq!(missing.len(), 6);
        assert_eq!(missing[0].chunk_index, 1);
    }

    #[test]
    fn manifest_store_roundtrip_and_camel_case_json() {
        let dir = unique_temp_dir("store");
        let store = ChunkManifestStore::new(dir.join("manifests")).expect("store");
        let engine = AdaptiveChunkEngine::default();
        let content = b"hello chunked world, hello manifest store";
        let plan = engine.plan_chunks(content.len() as u64, 8).expect("plan");
        let manifest = ChunkManifest::from_content("account-9", "file-9", content, &plan);

        assert!(store
            .load("account-9", "file-9")
            .expect("load missing")
            .is_none());
        store.save(&manifest).expect("save");

        let loaded = store
            .load("account-9", "file-9")
            .expect("load saved")
            .expect("manifest present");
        assert_eq!(loaded, manifest);
        assert!(store.get_missing_chunks(&loaded, content).is_empty());

        // JSON shape matches the .NET store (camelCase property policy).
        let json = serde_json::to_string(&manifest).expect("serialize manifest");
        assert!(json.contains("\"fileId\":\"file-9\""), "json: {json}");
        assert!(json.contains("\"accountId\":\"account-9\""), "json: {json}");
        assert!(json.contains("\"plaintextLength\""), "json: {json}");
        assert!(json.contains("\"chunkIndex\":0"), "json: {json}");
        assert!(json.contains("\"sha256\":\""), "json: {json}");
        assert!(json.contains("\"tierSizeBytes\":8"), "json: {json}");

        store.delete("account-9", "file-9").expect("delete");
        assert!(store
            .load("account-9", "file-9")
            .expect("load deleted")
            .is_none());
        // Deleting again is a no-op.
        store.delete("account-9", "file-9").expect("delete again");

        let _ = std::fs::remove_dir_all(&dir);
    }
}
