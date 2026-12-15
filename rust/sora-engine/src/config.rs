//! Configuration and telemetry data models.
//!
//! JSON compatibility contract with the .NET engine
//! (`src/SoraDrive.Core/Models/SoraDriveConfig.cs` + `DomainModels.cs`):
//! persisted property names are PascalCase exactly as System.Text.Json
//! emits them (see `config.example.json`), enums serialize as their string
//! names, and missing fields fall back to the same defaults the C#
//! initializers use. `AddedUtc`/`TimestampUtc` are RFC 3339 (`...Z`)
//! strings, matching the JSON form of .NET `DateTimeOffset` values.

use std::path::PathBuf;
use std::time::{SystemTime, UNIX_EPOCH};

use serde::{Deserialize, Serialize};

/// Returns the current UTC instant as an RFC 3339 `Z`-suffixed string
/// (for example `2026-12-14T12:00:00Z`), matching the JSON representation
/// of a .NET `DateTimeOffset` configured value.
pub(crate) fn now_rfc3339_utc() -> String {
    let secs = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0);
    let days = secs.div_euclid(86_400);
    let seconds_of_day = secs.rem_euclid(86_400);
    let (year, month, day) = civil_from_days(days);
    let hour = seconds_of_day / 3_600;
    let minute = (seconds_of_day % 3_600) / 60;
    let second = seconds_of_day % 60;
    format!("{year:04}-{month:02}-{day:02}T{hour:02}:{minute:02}:{second:02}Z")
}

/// Days since 1970-01-01 -> (year, month, day). Howard Hinnant's
/// `civil_from_days` algorithm; correct for the date ranges a config /
/// snapshot timestamp can contain.
fn civil_from_days(days_since_epoch: i64) -> (i64, u32, u32) {
    let z = days_since_epoch + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let doe = z - era * 146_097; // [0, 146096]
    let yoe = (doe - doe / 1_460 + doe / 36_524 - doe / 146_096) / 365; // [0, 399]
    let mut year = yoe + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100); // [0, 365]
    let mp = (5 * doy + 2) / 153; // [0, 11]
    let day = (doy - (153 * mp + 2) / 5 + 1) as u32; // [1, 31]
    let month = (if mp < 10 { mp + 3 } else { mp - 9 }) as u32; // [1, 12]
    if month <= 2 {
        year += 1;
    }
    (year, month, day)
}

fn default_sync_root_path() -> String {
    let home = std::env::var_os("USERPROFILE")
        .or_else(|| std::env::var_os("HOME"))
        .map(PathBuf::from)
        .unwrap_or_else(|| PathBuf::from("."));
    home.join("SoraDrive").to_string_lossy().into_owned()
}

fn default_provider_id() -> String {
    "google-drive".to_string()
}

const fn default_sftp_port() -> u16 {
    22
}

const fn default_true() -> bool {
    true
}

pub const DEFAULT_TIER_SMALL_BYTES: u64 = 64 * 1024;
pub const DEFAULT_TIER_MEDIUM_BYTES: u64 = 512 * 1024;
pub const DEFAULT_TIER_LARGE_BYTES: u64 = 4 * 1024 * 1024;
pub const DEFAULT_MIN_FREE_DISK_SPACE_BYTES: u64 = 2 * 1024 * 1024 * 1024;
pub const DEFAULT_MAX_CACHE_BYTES: u64 = 2 * 1024 * 1024 * 1024;
pub const DEFAULT_MAX_MEMORY_CACHE_BYTES: u64 = 256 * 1024 * 1024;

/// Workload profile (C# `WorkloadProfile`): tunes cache, chunking,
/// read-ahead and sync behavior. Serialized by name (`"Balanced"`, ...).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum WorkloadProfile {
    Balanced,
    Performance,
    Gaming,
    Creator,
    Developer,
    Offline,
}

impl Default for WorkloadProfile {
    fn default() -> Self {
        WorkloadProfile::Balanced
    }
}

/// Cache write mode (C# `CacheWriteMode`): WriteThrough persists to cloud
/// synchronously; WriteBack acknowledges locally and flushes in background.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum CacheWriteMode {
    WriteThrough,
    WriteBack,
}

impl Default for CacheWriteMode {
    fn default() -> Self {
        CacheWriteMode::WriteBack
    }
}

/// Detected workload type (C# `WorkloadType`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum WorkloadType {
    General,
    Gaming,
    VideoEditing,
    SoftwareDevelopment,
    LargeTransfer,
    DataProcessing,
    Sequential,
    RandomAccess,
}

impl Default for WorkloadType {
    fn default() -> Self {
        WorkloadType::General
    }
}

/// Per-account cloud configuration (C# `CloudAccountConfig`).
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct CloudAccountConfig {
    pub account_id: String,
    #[serde(default = "default_provider_id")]
    pub provider_id: String,
    pub display_name: String,
    pub email: Option<String>,
    pub client_id: Option<String>,
    pub client_secret: Option<String>,
    pub sftp_host: Option<String>,
    #[serde(default = "default_sftp_port")]
    pub sftp_port: u16,
    pub sftp_username: Option<String>,
    pub sftp_private_key_path: Option<String>,
    pub sftp_remote_base_path: Option<String>,
    pub s3_endpoint: Option<String>,
    pub s3_bucket: Option<String>,
    pub s3_region: Option<String>,
    pub s3_access_key_id: Option<String>,
    pub gcs_bucket: Option<String>,
    pub gcs_prefix: Option<String>,
    /// External service-account JSON key file path (never embedded).
    pub gcs_credentials_path: Option<String>,
    pub sync_root_subfolder: Option<String>,
    pub delta_cursor: Option<String>,
    #[serde(default = "default_true")]
    pub encrypt_uploads_by_default: bool,
    pub encrypt_folder_names: bool,
}

impl Default for CloudAccountConfig {
    fn default() -> Self {
        CloudAccountConfig {
            account_id: String::new(),
            provider_id: default_provider_id(),
            display_name: String::new(),
            email: None,
            client_id: None,
            client_secret: None,
            sftp_host: None,
            sftp_port: default_sftp_port(),
            sftp_username: None,
            sftp_private_key_path: None,
            sftp_remote_base_path: None,
            s3_endpoint: None,
            s3_bucket: None,
            s3_region: None,
            s3_access_key_id: None,
            gcs_bucket: None,
            gcs_prefix: None,
            gcs_credentials_path: None,
            sync_root_subfolder: None,
            delta_cursor: None,
            encrypt_uploads_by_default: true,
            encrypt_folder_names: false,
        }
    }
}

/// A pinned game folder entry (C# `PinnedGameEntry`).
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct PinnedGameEntry {
    pub folder_path: String,
    pub game_name: String,
    #[serde(default = "default_true")]
    pub enabled: bool,
    #[serde(default = "now_rfc3339_utc")]
    pub added_utc: String,
}

impl PinnedGameEntry {
    /// Creates an enabled entry stamped with the current UTC time.
    pub fn new(folder_path: impl Into<String>, game_name: impl Into<String>) -> Self {
        PinnedGameEntry {
            folder_path: folder_path.into(),
            game_name: game_name.into(),
            enabled: true,
            added_utc: now_rfc3339_utc(),
        }
    }
}

impl Default for PinnedGameEntry {
    fn default() -> Self {
        PinnedGameEntry {
            folder_path: String::new(),
            game_name: String::new(),
            enabled: true,
            added_utc: now_rfc3339_utc(),
        }
    }
}

/// Root persisted configuration (C# `SoraDriveConfig`).
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct SoraDriveConfig {
    #[serde(default = "default_sync_root_path")]
    pub sync_root_path: String,
    pub max_cache_bytes: u64,
    pub read_ahead_bytes: u32,
    #[serde(default = "default_true")]
    pub encryption_enabled: bool,
    pub is_sync_paused: bool,
    #[serde(default = "default_true")]
    pub enable_video_backdrop: bool,
    pub virtual_drive_letter: Option<String>,
    pub update_manifest_url: Option<String>,
    pub workload_profile: WorkloadProfile,
    pub write_mode: CacheWriteMode,
    #[serde(default = "default_true")]
    pub encrypt_cache_at_rest: bool,
    #[serde(default = "default_true")]
    pub enable_cache_compression: bool,
    pub max_memory_cache_bytes: u64,
    pub max_upload_bandwidth_kbps: u32,
    pub max_download_bandwidth_kbps: u32,
    pub pinned_paths: Vec<String>,
    pub pinned_games: Vec<PinnedGameEntry>,
    #[serde(default = "default_true")]
    pub enable_auto_game_detection: bool,
    pub chunk_size_tier_small_bytes: u64,
    pub chunk_size_tier_medium_bytes: u64,
    pub chunk_size_tier_large_bytes: u64,
    pub min_free_disk_space_bytes: u64,
    pub accounts: Vec<CloudAccountConfig>,
}

impl Default for SoraDriveConfig {
    fn default() -> Self {
        SoraDriveConfig {
            sync_root_path: default_sync_root_path(),
            max_cache_bytes: DEFAULT_MAX_CACHE_BYTES,
            read_ahead_bytes: 4 * 1024 * 1024,
            encryption_enabled: true,
            is_sync_paused: false,
            enable_video_backdrop: true,
            virtual_drive_letter: None,
            update_manifest_url: None,
            workload_profile: WorkloadProfile::Balanced,
            write_mode: CacheWriteMode::WriteBack,
            encrypt_cache_at_rest: true,
            enable_cache_compression: true,
            max_memory_cache_bytes: DEFAULT_MAX_MEMORY_CACHE_BYTES,
            max_upload_bandwidth_kbps: 0,
            max_download_bandwidth_kbps: 0,
            pinned_paths: Vec::new(),
            pinned_games: Vec::new(),
            enable_auto_game_detection: true,
            chunk_size_tier_small_bytes: DEFAULT_TIER_SMALL_BYTES,
            chunk_size_tier_medium_bytes: DEFAULT_TIER_MEDIUM_BYTES,
            chunk_size_tier_large_bytes: DEFAULT_TIER_LARGE_BYTES,
            min_free_disk_space_bytes: DEFAULT_MIN_FREE_DISK_SPACE_BYTES,
            accounts: Vec::new(),
        }
    }
}

/// Adaptive chunk sizing policy (C# `AdaptiveChunkPolicy`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct AdaptiveChunkPolicy {
    pub tier_small_bytes: u64,
    pub tier_medium_bytes: u64,
    pub tier_large_bytes: u64,
    pub min_free_disk_space_bytes: u64,
}

impl Default for AdaptiveChunkPolicy {
    fn default() -> Self {
        AdaptiveChunkPolicy {
            tier_small_bytes: DEFAULT_TIER_SMALL_BYTES,
            tier_medium_bytes: DEFAULT_TIER_MEDIUM_BYTES,
            tier_large_bytes: DEFAULT_TIER_LARGE_BYTES,
            min_free_disk_space_bytes: DEFAULT_MIN_FREE_DISK_SPACE_BYTES,
        }
    }
}

/// Cache statistics (C# `CacheStats` positional record).
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct CacheStats {
    pub total_cache_bytes: u64,
    pub max_cache_bytes: u64,
    pub cached_chunk_count: usize,
    pub tracked_file_count: usize,
    pub cache_hit_bytes: u64,
    pub cache_miss_bytes: u64,
}

/// Genuine measured telemetry snapshot (C# `PerformanceSnapshot`). No
/// fabricated values: every field reflects real counters/samples, and a
/// freshly constructed snapshot is all-zero apart from the state labels
/// and the timestamp.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct PerformanceSnapshot {
    pub cache_read_bytes_per_sec: f64,
    pub cache_write_bytes_per_sec: f64,
    pub cloud_download_bytes_per_sec: f64,
    pub cloud_upload_bytes_per_sec: f64,
    pub cache_hit_ratio: f64,
    pub cache_used_bytes: u64,
    pub cache_capacity_bytes: u64,
    pub available_local_disk_bytes: u64,
    pub cached_file_count: usize,
    pub pinned_folder_count: usize,
    pub active_transfers: usize,
    pub pending_sync_ops: usize,
    pub pending_write_back_bytes: u64,
    pub network_latency_ms: f64,
    pub read_latency_p50_ms: f64,
    pub read_latency_p95_ms: f64,
    pub read_latency_p99_ms: f64,
    pub write_latency_p50_ms: f64,
    pub write_latency_p95_ms: f64,
    pub write_latency_p99_ms: f64,
    pub active_profile: WorkloadProfile,
    pub detected_workload: WorkloadType,
    pub background_sync_status: String,
    pub gaming_mode_active: bool,
    pub active_game_process: Option<String>,
    #[serde(default = "now_rfc3339_utc")]
    pub timestamp_utc: String,
}

/// Zero-valued snapshot with the C# label defaults (`Balanced`/`General`/
/// `"Idle"`), stamped now. Telemetry overwrites the timestamp and every
/// measured field on each `snapshot()` call.
impl Default for PerformanceSnapshot {
    fn default() -> Self {
        PerformanceSnapshot {
            cache_read_bytes_per_sec: 0.0,
            cache_write_bytes_per_sec: 0.0,
            cloud_download_bytes_per_sec: 0.0,
            cloud_upload_bytes_per_sec: 0.0,
            cache_hit_ratio: 0.0,
            cache_used_bytes: 0,
            cache_capacity_bytes: 0,
            available_local_disk_bytes: 0,
            cached_file_count: 0,
            pinned_folder_count: 0,
            active_transfers: 0,
            pending_sync_ops: 0,
            pending_write_back_bytes: 0,
            network_latency_ms: 0.0,
            read_latency_p50_ms: 0.0,
            read_latency_p95_ms: 0.0,
            read_latency_p99_ms: 0.0,
            write_latency_p50_ms: 0.0,
            write_latency_p95_ms: 0.0,
            write_latency_p99_ms: 0.0,
            active_profile: WorkloadProfile::Balanced,
            detected_workload: WorkloadType::General,
            background_sync_status: "Idle".to_string(),
            gaming_mode_active: false,
            active_game_process: None,
            timestamp_utc: now_rfc3339_utc(),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn default_config_matches_csharp_defaults() {
        let config = SoraDriveConfig::default();
        assert_eq!(config.max_cache_bytes, 2 * 1024 * 1024 * 1024);
        assert_eq!(config.read_ahead_bytes, 4 * 1024 * 1024);
        assert!(config.encryption_enabled);
        assert!(!config.is_sync_paused);
        assert!(config.enable_video_backdrop);
        assert_eq!(config.workload_profile, WorkloadProfile::Balanced);
        assert_eq!(config.write_mode, CacheWriteMode::WriteBack);
        assert!(config.encrypt_cache_at_rest);
        assert!(config.enable_cache_compression);
        assert_eq!(config.max_memory_cache_bytes, 256 * 1024 * 1024);
        assert_eq!(config.max_upload_bandwidth_kbps, 0);
        assert_eq!(config.max_download_bandwidth_kbps, 0);
        assert!(config.enable_auto_game_detection);
        assert_eq!(config.chunk_size_tier_small_bytes, 64 * 1024);
        assert_eq!(config.chunk_size_tier_medium_bytes, 512 * 1024);
        assert_eq!(config.chunk_size_tier_large_bytes, 4 * 1024 * 1024);
        assert_eq!(config.min_free_disk_space_bytes, 2 * 1024 * 1024 * 1024);
        assert!(config.accounts.is_empty());
        assert!(config.pinned_games.is_empty());
    }

    #[test]
    fn parses_csharp_config_json_exactly() {
        // Shape of config.example.json (trimmed to one account).
        let json = r#"{
            "SyncRootPath": "C:\\Users\\alex\\SoraDrive",
            "MaxCacheBytes": 2147483648,
            "ReadAheadBytes": 4194304,
            "EncryptionEnabled": true,
            "IsSyncPaused": false,
            "EnableVideoBackdrop": true,
            "VirtualDriveLetter": null,
            "UpdateManifestUrl": null,
            "WorkloadProfile": "Gaming",
            "WriteMode": "WriteThrough",
            "EncryptCacheAtRest": false,
            "EnableCacheCompression": true,
            "MaxMemoryCacheBytes": 268435456,
            "MaxUploadBandwidthKbps": 0,
            "PinnedPaths": ["C:\\Games"],
            "PinnedGames": [
                {
                    "FolderPath": "C:\\Games\\Hill Climb",
                    "GameName": "Hill Climb Racing",
                    "Enabled": false,
                    "AddedUtc": "2026-01-01T00:00:00Z"
                }
            ],
            "ChunkSizeTierSmallBytes": 65536,
            "ChunkSizeTierMediumBytes": 524288,
            "ChunkSizeTierLargeBytes": 4194304,
            "MinFreeDiskSpaceBytes": 2147483648,
            "Accounts": [
                {
                    "AccountId": "example-gcs",
                    "ProviderId": "gcs",
                    "DisplayName": "Example GCS",
                    "GcsBucket": "my-bucket",
                    "SyncRootSubfolder": "GCS",
                    "EncryptUploadsByDefault": true,
                    "EncryptFolderNames": false
                }
            ]
        }"#;

        let config: SoraDriveConfig = serde_json::from_str(json).expect("parse C# config JSON");
        assert_eq!(config.workload_profile, WorkloadProfile::Gaming);
        assert_eq!(config.write_mode, CacheWriteMode::WriteThrough);
        assert!(!config.encrypt_cache_at_rest);
        assert_eq!(config.pinned_paths, vec!["C:\\Games".to_string()]);
        let game = &config.pinned_games[0];
        assert_eq!(game.game_name, "Hill Climb Racing");
        assert!(!game.enabled);
        assert_eq!(game.added_utc, "2026-01-01T00:00:00Z");
        let account = &config.accounts[0];
        assert_eq!(account.provider_id, "gcs");
        assert_eq!(account.gcs_bucket.as_deref(), Some("my-bucket"));
        assert_eq!(account.sftp_port, 22); // absent in JSON -> C# default
        assert!(account.encrypt_uploads_by_default);

        // Serializing must reproduce the PascalCase names and enum strings.
        let serialized = serde_json::to_string(&config).expect("serialize config");
        assert!(serialized.contains("\"SyncRootPath\""));
        assert!(serialized.contains("\"WorkloadProfile\":\"Gaming\""));
        assert!(serialized.contains("\"WriteMode\":\"WriteThrough\""));
        assert!(serialized.contains("\"PinnedGames\""));
        assert!(serialized.contains("\"AddedUtc\":\"2026-01-01T00:00:00Z\""));
        assert!(serialized.contains("\"AccountId\":\"example-gcs\""));
        assert!(serialized.contains("\"GcsBucket\":\"my-bucket\""));
        // Omitted optional fields serialize as null (System.Text.Json default).
        assert!(serialized.contains("\"VirtualDriveLetter\":null"));
    }

    #[test]
    fn empty_json_object_yields_defaults() {
        let config: SoraDriveConfig = serde_json::from_str("{}").expect("parse empty object");
        assert_eq!(config, SoraDriveConfig::default());
    }

    #[test]
    fn performance_snapshot_defaults_are_zero() {
        let snapshot = PerformanceSnapshot::default();
        assert_eq!(snapshot.cache_read_bytes_per_sec, 0.0);
        assert_eq!(snapshot.cache_hit_ratio, 0.0);
        assert_eq!(snapshot.read_latency_p99_ms, 0.0);
        assert_eq!(snapshot.active_profile, WorkloadProfile::Balanced);
        assert_eq!(snapshot.detected_workload, WorkloadType::General);
        assert_eq!(snapshot.background_sync_status, "Idle");
        assert!(!snapshot.gaming_mode_active);
        assert!(snapshot.active_game_process.is_none());
        let serialized = serde_json::to_string(&snapshot).expect("serialize snapshot");
        assert!(serialized.contains("\"ReadLatencyP50Ms\":0.0"));
        assert!(serialized.contains("\"ActiveProfile\":\"Balanced\""));
        assert!(serialized.contains("\"TimestampUtc\":"));
    }
}
