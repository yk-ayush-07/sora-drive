//! Storage intelligence: workload classification, the six workload-profile
//! tunings, file-temperature scoring, and cold-dehydration candidate
//! selection (parity with the .NET `StorageIntelligenceEngine`).

use std::collections::{HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime};

use parking_lot::Mutex;

use crate::config::{CacheWriteMode, SoraDriveConfig, WorkloadProfile, WorkloadType};

/// One I/O observation used for workload classification (C# `FileIoSample`).
#[derive(Debug, Clone, Copy, Default, PartialEq)]
pub struct FileIoSample {
    pub read_bytes: i64,
    pub write_bytes: i64,
    pub read_ops: i32,
    pub write_ops: i32,
    /// Fraction of I/O that is sequential (0 = random, 1 = sequential).
    pub sequential_ratio: f64,
}

/// File temperature classification (C# `FileTemperature`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub enum FileTemperature {
    Hot,
    Warm,
    Cold,
}

/// A tracked file temperature sample (C# `FileTemperatureSample`).
#[derive(Debug, Clone, PartialEq)]
pub struct FileTemperatureSample {
    pub file_path: PathBuf,
    pub last_access: SystemTime,
    pub access_count: u64,
    pub temperature: FileTemperature,
    pub size_bytes: i64,
    pub is_pinned: bool,
    pub is_dirty: bool,
}

/// Structured tuning for a user-selectable workload profile (C#
/// `ProfileTuningSettings`).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct ProfileTuningSettings {
    pub chunk_tier_override: Option<u64>,
    pub prefetch_max_window: usize,
    pub download_concurrency: usize,
    pub upload_concurrency: usize,
    pub write_mode: CacheWriteMode,
    pub pause_background_sync: bool,
    pub prioritize_foreground_reads: bool,
    pub protect_pinned_eviction: bool,
    pub offline_only: bool,
}

impl Default for ProfileTuningSettings {
    fn default() -> Self {
        ProfileTuningSettings {
            chunk_tier_override: None,
            prefetch_max_window: 4,
            download_concurrency: 4,
            upload_concurrency: 4,
            write_mode: CacheWriteMode::WriteBack,
            pause_background_sync: false,
            prioritize_foreground_reads: false,
            protect_pinned_eviction: true,
            offline_only: false,
        }
    }
}

const GAMING_EXTENSIONS: &[&str] = &[
    ".pak", ".ucas", ".utoc", ".vpk", ".bsa", ".exe", ".dat", ".cache", ".bundle",
];
const VIDEO_EXTENSIONS: &[&str] = &[
    ".mp4", ".mov", ".mkv", ".r3d", ".braw", ".prores", ".avi", ".mxf", ".wmv", ".webm",
];
const DEV_EXTENSIONS: &[&str] = &[
    ".cs", ".ts", ".tsx", ".py", ".rs", ".go", ".cpp", ".c", ".h", ".hpp", ".sln", ".csproj",
    ".vbproj", ".fsproj", ".obj", ".o", ".pdb", ".dll", ".lib", ".a", ".so",
];

/// Storage scheduler / intelligence engine.
///
/// Tracks file temperatures and pin rules, classifies workloads, and applies
/// workload profiles. Cold-dehydration candidates never include pinned or
/// dirty files.
#[derive(Debug)]
pub struct StorageScheduler {
    config: Mutex<SoraDriveConfig>,
    temperatures: Mutex<HashMap<String, FileTemperatureSample>>,
    pinned_files: Mutex<HashSet<String>>,
    pinned_folders: Mutex<HashSet<String>>,
    active_profile: Mutex<WorkloadProfile>,
    detected_workload: Mutex<WorkloadType>,
    last_tuning: Mutex<Option<ProfileTuningSettings>>,
}

impl Default for StorageScheduler {
    fn default() -> Self {
        StorageScheduler::new()
    }
}

impl StorageScheduler {
    pub fn new() -> Self {
        StorageScheduler::with_config(SoraDriveConfig::default())
    }

    pub fn with_config(config: SoraDriveConfig) -> Self {
        let mut pinned_files = HashSet::new();
        for p in &config.pinned_paths {
            if !p.trim().is_empty() {
                pinned_files.insert(normalize_key(Path::new(p)));
            }
        }
        let mut pinned_folders = HashSet::new();
        for g in &config.pinned_games {
            if !g.folder_path.trim().is_empty() {
                pinned_folders.insert(normalize_key(Path::new(&g.folder_path)));
            }
        }
        let active_profile = config.workload_profile;
        StorageScheduler {
            config: Mutex::new(config),
            temperatures: Mutex::new(HashMap::new()),
            pinned_files: Mutex::new(pinned_files),
            pinned_folders: Mutex::new(pinned_folders),
            active_profile: Mutex::new(active_profile),
            detected_workload: Mutex::new(WorkloadType::General),
            last_tuning: Mutex::new(None),
        }
    }

    pub fn config(&self) -> SoraDriveConfig {
        self.config.lock().clone()
    }

    pub fn active_profile(&self) -> WorkloadProfile {
        *self.active_profile.lock()
    }

    pub fn detected_workload(&self) -> WorkloadType {
        *self.detected_workload.lock()
    }

    pub fn last_tuning(&self) -> Option<ProfileTuningSettings> {
        *self.last_tuning.lock()
    }

    /// Classifies a workload (C# `ClassifyWorkload`): known asset extensions
    /// win first (gaming, then video, then software development), otherwise
    /// the I/O sample's sequential ratio decides.
    pub fn classify_workload(&self, path: &Path, io_sample: Option<&FileIoSample>) -> WorkloadType {
        let classified = classify(path, io_sample);
        *self.detected_workload.lock() = classified;
        classified
    }

    /// Tuning table for all six profiles (C# `GetTuningForProfile`).
    pub fn tuning_for_profile(profile: WorkloadProfile) -> ProfileTuningSettings {
        match profile {
            WorkloadProfile::Balanced => ProfileTuningSettings {
                chunk_tier_override: None,
                prefetch_max_window: 4,
                download_concurrency: 4,
                upload_concurrency: 4,
                write_mode: CacheWriteMode::WriteBack,
                pause_background_sync: false,
                prioritize_foreground_reads: false,
                protect_pinned_eviction: true,
                offline_only: false,
            },
            WorkloadProfile::Performance => ProfileTuningSettings {
                chunk_tier_override: Some(4 * 1024 * 1024),
                prefetch_max_window: 8,
                download_concurrency: 6,
                upload_concurrency: 6,
                write_mode: CacheWriteMode::WriteBack,
                pause_background_sync: false,
                prioritize_foreground_reads: true,
                protect_pinned_eviction: true,
                offline_only: false,
            },
            WorkloadProfile::Gaming => ProfileTuningSettings {
                chunk_tier_override: Some(4 * 1024 * 1024),
                prefetch_max_window: 8,
                download_concurrency: 4,
                upload_concurrency: 2,
                write_mode: CacheWriteMode::WriteThrough,
                pause_background_sync: true,
                prioritize_foreground_reads: true,
                protect_pinned_eviction: true,
                offline_only: false,
            },
            WorkloadProfile::Creator => ProfileTuningSettings {
                chunk_tier_override: Some(4 * 1024 * 1024),
                prefetch_max_window: 6,
                download_concurrency: 4,
                upload_concurrency: 4,
                write_mode: CacheWriteMode::WriteBack,
                pause_background_sync: false,
                prioritize_foreground_reads: true,
                protect_pinned_eviction: true,
                offline_only: false,
            },
            WorkloadProfile::Developer => ProfileTuningSettings {
                chunk_tier_override: Some(64 * 1024),
                prefetch_max_window: 2,
                download_concurrency: 2,
                upload_concurrency: 2,
                write_mode: CacheWriteMode::WriteBack,
                pause_background_sync: false,
                prioritize_foreground_reads: false,
                protect_pinned_eviction: false,
                offline_only: false,
            },
            WorkloadProfile::Offline => ProfileTuningSettings {
                chunk_tier_override: None,
                prefetch_max_window: 0,
                download_concurrency: 0,
                upload_concurrency: 0,
                write_mode: CacheWriteMode::WriteBack,
                pause_background_sync: true,
                prioritize_foreground_reads: false,
                protect_pinned_eviction: true,
                offline_only: true,
            },
        }
    }

    pub fn tuning(&self, profile: WorkloadProfile) -> ProfileTuningSettings {
        StorageScheduler::tuning_for_profile(profile)
    }

    /// Applies a profile: records it as active (and in config) and returns
    /// its tuning. Callers act on `pause_background_sync` / `offline_only`
    /// (parity with C# `ApplyProfileAsync` driving the upload queue).
    pub fn apply_profile(&self, profile: WorkloadProfile) -> ProfileTuningSettings {
        let tuning = StorageScheduler::tuning_for_profile(profile);
        *self.active_profile.lock() = profile;
        *self.last_tuning.lock() = Some(tuning);
        self.config.lock().workload_profile = profile;
        tuning
    }

    /// Records an access to a file, updating its temperature sample.
    pub fn record_access(&self, path: &Path) {
        if path.as_os_str().is_empty() {
            return;
        }
        let key = normalize_key(path);
        let pinned = self.is_pinned(path);
        let now = SystemTime::now();
        let mut temperatures = self.temperatures.lock();
        match temperatures.get_mut(&key) {
            Some(sample) => {
                sample.access_count += 1;
                sample.temperature =
                    compute_temperature(sample.access_count, sample.last_access, now);
                sample.last_access = now;
                sample.is_pinned = pinned;
            }
            None => {
                temperatures.insert(
                    key,
                    FileTemperatureSample {
                        file_path: path.to_path_buf(),
                        last_access: now,
                        access_count: 1,
                        temperature: FileTemperature::Hot,
                        size_bytes: 0,
                        is_pinned: pinned,
                        is_dirty: false,
                    },
                );
            }
        }
    }

    /// Temperature for a path at `now` (unknown paths are Cold).
    pub fn get_temperature(&self, path: &Path) -> FileTemperature {
        self.get_temperature_at(path, SystemTime::now())
    }

    pub fn get_temperature_at(&self, path: &Path, now: SystemTime) -> FileTemperature {
        let key = normalize_key(path);
        let temperatures = self.temperatures.lock();
        match temperatures.get(&key) {
            Some(sample) => compute_temperature(sample.access_count, sample.last_access, now),
            None => FileTemperature::Cold,
        }
    }

    /// Temperature rule: Hot within an hour or at 10+ accesses, Warm within
    /// a day, otherwise Cold (C# `ComputeTemperature`).
    pub fn compute_temperature(
        access_count: u64,
        last_access: SystemTime,
        now: SystemTime,
    ) -> FileTemperature {
        compute_temperature(access_count, last_access, now)
    }

    /// Pins a file or folder (excluded from dehydration candidates).
    /// A folder pin also marks every already-tracked sample beneath it as
    /// pinned, so cold-dehydration candidates stay consistent with
    /// [`Self::is_pinned`] (which is folder-aware).
    pub fn add_pin_rule(&self, path: &Path, is_folder: bool) {
        if path.as_os_str().is_empty() {
            return;
        }
        let key = normalize_key(path);
        if is_folder {
            self.pinned_folders.lock().insert(key.clone());
        } else {
            self.pinned_files.lock().insert(key.clone());
        }
        let mut temperatures = self.temperatures.lock();
        for (sample_key, sample) in temperatures.iter_mut() {
            let covered = sample_key == &key
                || (is_folder
                    && (sample_key
                        .strip_prefix(key.as_str())
                        .map(|rest| rest.starts_with('\\') || rest.starts_with('/'))
                        .unwrap_or(false)));
            if covered {
                sample.is_pinned = true;
            }
        }
    }

    pub fn remove_pin_rule(&self, path: &Path) {
        if path.as_os_str().is_empty() {
            return;
        }
        let key = normalize_key(path);
        self.pinned_files.lock().remove(&key);
        self.pinned_folders.lock().remove(&key);
        // Recompute pin state for tracked samples (a sample may still be
        // covered by another file/folder pin rule).
        let paths: Vec<PathBuf> = self
            .temperatures
            .lock()
            .values()
            .map(|s| s.file_path.clone())
            .collect();
        let mut temperatures = self.temperatures.lock();
        for tracked in paths {
            let pinned = self.is_pinned(&tracked);
            if let Some(sample) = temperatures.get_mut(&normalize_key(&tracked)) {
                sample.is_pinned = pinned;
            }
        }
    }

    /// True when a file pin or a covering folder pin applies.
    pub fn is_pinned(&self, path: &Path) -> bool {
        if path.as_os_str().is_empty() {
            return false;
        }
        let key = normalize_key(path);
        if self.pinned_files.lock().contains(&key) {
            return true;
        }
        let folders = self.pinned_folders.lock();
        folders.iter().any(|folder| {
            key == *folder
                || key
                    .strip_prefix(folder.as_str())
                    .map(|rest| rest.starts_with('\\') || rest.starts_with('/'))
                    .unwrap_or(false)
        })
    }

    /// Marks a tracked file dirty (excluded from dehydration candidates).
    pub fn mark_dirty(&self, path: &Path) {
        let key = normalize_key(path);
        if let Some(sample) = self.temperatures.lock().get_mut(&key) {
            sample.is_dirty = true;
        }
    }

    /// Marks a tracked file clean/synced.
    pub fn mark_clean(&self, path: &Path) {
        let key = normalize_key(path);
        if let Some(sample) = self.temperatures.lock().get_mut(&key) {
            sample.is_dirty = false;
        }
    }

    /// Cold files that are neither pinned nor dirty, optionally restricted
    /// to `scope` prefixes (C# `GetColdDehydrationCandidates`); oldest first.
    pub fn cold_dehydration_candidates(
        &self,
        scope: Option<&[PathBuf]>,
    ) -> Vec<FileTemperatureSample> {
        let now = SystemTime::now();
        let scope_keys: Option<Vec<String>> =
            scope.map(|paths| paths.iter().map(|p| normalize_key(p)).collect());
        let temperatures = self.temperatures.lock();
        let mut candidates: Vec<FileTemperatureSample> = temperatures
            .values()
            .filter(|s| {
                compute_temperature(s.access_count, s.last_access, now) == FileTemperature::Cold
            })
            .filter(|s| !s.is_pinned && !s.is_dirty)
            .filter(|s| match &scope_keys {
                None => true,
                Some(keys) => {
                    let key = normalize_key(&s.file_path);
                    keys.iter().any(|prefix| key.starts_with(prefix.as_str()))
                }
            })
            .cloned()
            .collect();
        candidates.sort_by(|a, b| {
            a.last_access
                .cmp(&b.last_access)
                .then_with(|| b.access_count.cmp(&a.access_count))
        });
        candidates
    }

    pub fn all_temperatures(&self) -> Vec<FileTemperatureSample> {
        self.temperatures.lock().values().cloned().collect()
    }

    /// Upserts a sample with controlled age/count (test hook mirroring C#
    /// `RecordSampleForTesting`), so Hot/Warm/Cold can be simulated without
    /// waiting for real time to pass.
    pub fn record_sample_at(
        &self,
        path: PathBuf,
        last_access: SystemTime,
        access_count: u64,
        is_pinned: bool,
        is_dirty: bool,
    ) {
        if path.as_os_str().is_empty() {
            return;
        }
        let temperature = compute_temperature(access_count, last_access, SystemTime::now());
        let key = normalize_key(&path);
        self.temperatures.lock().insert(
            key,
            FileTemperatureSample {
                file_path: path,
                last_access,
                access_count,
                temperature,
                size_bytes: 0,
                is_pinned,
                is_dirty,
            },
        );
    }
}

fn classify(path: &Path, io_sample: Option<&FileIoSample>) -> WorkloadType {
    if path.as_os_str().is_empty() {
        return WorkloadType::General;
    }
    let ext = path
        .extension()
        .map(|e| format!(".{}", e.to_string_lossy().to_lowercase()))
        .unwrap_or_default();
    if GAMING_EXTENSIONS.contains(&ext.as_str()) {
        return WorkloadType::Gaming;
    }
    if VIDEO_EXTENSIONS.contains(&ext.as_str()) {
        return WorkloadType::VideoEditing;
    }
    if DEV_EXTENSIONS.contains(&ext.as_str()) {
        return WorkloadType::SoftwareDevelopment;
    }
    if let Some(sample) = io_sample {
        let total_ops = sample.read_ops.saturating_add(sample.write_ops);
        if sample.sequential_ratio >= 0.7 && total_ops > 0 {
            return WorkloadType::Sequential;
        }
        if sample.sequential_ratio <= 0.3 && total_ops > 0 {
            return WorkloadType::RandomAccess;
        }
    }
    WorkloadType::General
}

fn compute_temperature(
    access_count: u64,
    last_access: SystemTime,
    now: SystemTime,
) -> FileTemperature {
    let age = now.duration_since(last_access).unwrap_or(Duration::ZERO);
    if age <= Duration::from_secs(3600) || access_count >= 10 {
        FileTemperature::Hot
    } else if age <= Duration::from_secs(86_400) {
        FileTemperature::Warm
    } else {
        FileTemperature::Cold
    }
}

/// Case-insensitive (Windows) normalized key for a path.
fn normalize_key(path: &Path) -> String {
    let text = path
        .to_string_lossy()
        .trim_end_matches(['\\', '/'])
        .to_string();
    text.to_lowercase()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample(seq: f64, reads: i32, writes: i32) -> FileIoSample {
        FileIoSample {
            read_bytes: 0,
            write_bytes: 0,
            read_ops: reads,
            write_ops: writes,
            sequential_ratio: seq,
        }
    }

    #[test]
    fn classify_by_extension_priority() {
        let scheduler = StorageScheduler::new();
        assert_eq!(
            scheduler.classify_workload(Path::new("C:\\Games\\level.pak"), None),
            WorkloadType::Gaming
        );
        // .exe is in both the gaming and dev tables; gaming is checked first.
        assert_eq!(
            scheduler.classify_workload(Path::new("C:\\Games\\game.exe"), None),
            WorkloadType::Gaming
        );
        assert_eq!(
            scheduler.classify_workload(Path::new("C:\\Movies\\film.mkv"), None),
            WorkloadType::VideoEditing
        );
        assert_eq!(
            scheduler.classify_workload(Path::new("C:\\src\\main.rs"), None),
            WorkloadType::SoftwareDevelopment
        );
        assert_eq!(
            scheduler.classify_workload(Path::new("C:\\src\\lib.dll"), None),
            WorkloadType::SoftwareDevelopment
        );
        // Extension wins over a contradicting I/O sample.
        assert_eq!(
            scheduler
                .classify_workload(Path::new("C:\\Games\\level.pak"), Some(&sample(0.0, 10, 0))),
            WorkloadType::Gaming
        );
    }

    #[test]
    fn classify_by_io_sample_for_unknown_extensions() {
        let scheduler = StorageScheduler::new();
        let path = Path::new("C:\\data\\blob.bin.backup");
        assert_eq!(
            scheduler.classify_workload(path, Some(&sample(0.9, 10, 0))),
            WorkloadType::Sequential
        );
        assert_eq!(
            scheduler.classify_workload(path, Some(&sample(0.1, 0, 10))),
            WorkloadType::RandomAccess
        );
        assert_eq!(
            scheduler.classify_workload(path, Some(&sample(0.5, 10, 10))),
            WorkloadType::General
        );
        // No ops observed with a sequential ratio is no evidence at all.
        assert_eq!(
            scheduler.classify_workload(path, Some(&sample(0.9, 0, 0))),
            WorkloadType::General
        );
        assert_eq!(
            scheduler.classify_workload(path, None),
            WorkloadType::General
        );
        assert_eq!(
            scheduler.classify_workload(Path::new(""), None),
            WorkloadType::General
        );
    }

    #[test]
    fn all_six_profile_tunings_match_table() {
        let balanced = StorageScheduler::tuning_for_profile(WorkloadProfile::Balanced);
        assert_eq!(balanced.chunk_tier_override, None);
        assert_eq!(
            (
                balanced.prefetch_max_window,
                balanced.download_concurrency,
                balanced.upload_concurrency
            ),
            (4, 4, 4)
        );
        assert_eq!(balanced.write_mode, CacheWriteMode::WriteBack);
        assert!(!balanced.pause_background_sync && !balanced.prioritize_foreground_reads);
        assert!(balanced.protect_pinned_eviction && !balanced.offline_only);

        let perf = StorageScheduler::tuning_for_profile(WorkloadProfile::Performance);
        assert_eq!(perf.chunk_tier_override, Some(4 * 1024 * 1024));
        assert_eq!(
            (
                perf.prefetch_max_window,
                perf.download_concurrency,
                perf.upload_concurrency
            ),
            (8, 6, 6)
        );
        assert_eq!(perf.write_mode, CacheWriteMode::WriteBack);
        assert!(
            perf.prioritize_foreground_reads && !perf.pause_background_sync && !perf.offline_only
        );

        let gaming = StorageScheduler::tuning_for_profile(WorkloadProfile::Gaming);
        assert_eq!(gaming.chunk_tier_override, Some(4 * 1024 * 1024));
        assert_eq!(
            (
                gaming.prefetch_max_window,
                gaming.download_concurrency,
                gaming.upload_concurrency
            ),
            (8, 4, 2)
        );
        assert_eq!(gaming.write_mode, CacheWriteMode::WriteThrough);
        assert!(
            gaming.pause_background_sync
                && gaming.prioritize_foreground_reads
                && !gaming.offline_only
        );

        let creator = StorageScheduler::tuning_for_profile(WorkloadProfile::Creator);
        assert_eq!(creator.chunk_tier_override, Some(4 * 1024 * 1024));
        assert_eq!(
            (
                creator.prefetch_max_window,
                creator.download_concurrency,
                creator.upload_concurrency
            ),
            (6, 4, 4)
        );
        assert_eq!(creator.write_mode, CacheWriteMode::WriteBack);
        assert!(creator.prioritize_foreground_reads && !creator.pause_background_sync);

        let dev = StorageScheduler::tuning_for_profile(WorkloadProfile::Developer);
        assert_eq!(dev.chunk_tier_override, Some(64 * 1024));
        assert_eq!(
            (
                dev.prefetch_max_window,
                dev.download_concurrency,
                dev.upload_concurrency
            ),
            (2, 2, 2)
        );
        assert_eq!(dev.write_mode, CacheWriteMode::WriteBack);
        assert!(!dev.protect_pinned_eviction && !dev.pause_background_sync && !dev.offline_only);

        let offline = StorageScheduler::tuning_for_profile(WorkloadProfile::Offline);
        assert_eq!(offline.chunk_tier_override, None);
        assert_eq!(
            (
                offline.prefetch_max_window,
                offline.download_concurrency,
                offline.upload_concurrency
            ),
            (0, 0, 0)
        );
        assert_eq!(offline.write_mode, CacheWriteMode::WriteBack);
        assert!(
            offline.pause_background_sync
                && offline.offline_only
                && offline.protect_pinned_eviction
        );
    }

    #[test]
    fn apply_profile_updates_active_and_config() {
        let scheduler = StorageScheduler::new();
        assert_eq!(scheduler.active_profile(), WorkloadProfile::Balanced);
        let tuning = scheduler.apply_profile(WorkloadProfile::Gaming);
        assert_eq!(tuning.write_mode, CacheWriteMode::WriteThrough);
        assert_eq!(scheduler.active_profile(), WorkloadProfile::Gaming);
        assert_eq!(scheduler.config().workload_profile, WorkloadProfile::Gaming);
        assert_eq!(scheduler.last_tuning(), Some(tuning));
    }

    #[test]
    fn temperature_scoring_hot_warm_cold() {
        let scheduler = StorageScheduler::new();
        let now = SystemTime::now();
        // Recent access -> Hot.
        scheduler.record_sample_at(PathBuf::from("C:\\s\\hot.txt"), now, 1, false, false);
        assert_eq!(
            scheduler.get_temperature(Path::new("C:\\s\\hot.txt")),
            FileTemperature::Hot
        );
        // Frequent access long ago -> Hot (access count dominates age).
        scheduler.record_sample_at(
            PathBuf::from("C:\\s\\frequent.txt"),
            now - Duration::from_secs(30 * 86_400),
            25,
            false,
            false,
        );
        assert_eq!(
            scheduler.get_temperature(Path::new("C:\\s\\frequent.txt")),
            FileTemperature::Hot
        );
        // 2 hours ago, few accesses -> Warm.
        scheduler.record_sample_at(
            PathBuf::from("C:\\s\\warm.txt"),
            now - Duration::from_secs(2 * 3600),
            2,
            false,
            false,
        );
        assert_eq!(
            scheduler.get_temperature(Path::new("C:\\s\\warm.txt")),
            FileTemperature::Warm
        );
        // 3 days ago, few accesses -> Cold; untracked -> Cold.
        scheduler.record_sample_at(
            PathBuf::from("C:\\s\\cold.txt"),
            now - Duration::from_secs(3 * 86_400),
            1,
            false,
            false,
        );
        assert_eq!(
            scheduler.get_temperature(Path::new("C:\\s\\cold.txt")),
            FileTemperature::Cold
        );
        assert_eq!(
            scheduler.get_temperature(Path::new("C:\\s\\never.txt")),
            FileTemperature::Cold
        );
    }

    #[test]
    fn record_access_creates_hot_sample() {
        let scheduler = StorageScheduler::new();
        scheduler.record_access(Path::new("C:\\s\\a.txt"));
        scheduler.record_access(Path::new("C:\\s\\a.txt"));
        let samples = scheduler.all_temperatures();
        assert_eq!(samples.len(), 1);
        assert_eq!(samples[0].access_count, 2);
        assert_eq!(samples[0].temperature, FileTemperature::Hot);
    }

    #[test]
    fn cold_candidates_exclude_pinned_and_dirty() {
        let scheduler = StorageScheduler::new();
        let now = SystemTime::now();
        let old = now - Duration::from_secs(10 * 86_400);
        scheduler.record_sample_at(PathBuf::from("C:\\root\\free.txt"), old, 1, false, false);
        scheduler.record_sample_at(
            PathBuf::from("C:\\root\\pinned-file.txt"),
            old,
            1,
            true,
            false,
        );
        scheduler.record_sample_at(PathBuf::from("C:\\root\\dirty.txt"), old, 1, false, true);
        scheduler.record_sample_at(PathBuf::from("C:\\root\\hot.txt"), now, 1, false, false);
        scheduler.record_sample_at(
            PathBuf::from("C:\\root\\folder\\inside.txt"),
            old,
            1,
            false,
            false,
        );

        // Folder pin covers everything beneath it.
        scheduler.add_pin_rule(Path::new("C:\\root\\folder"), true);
        scheduler.add_pin_rule(Path::new("C:\\root\\pinned-file.txt"), false);
        assert!(scheduler.is_pinned(Path::new("C:\\root\\folder\\inside.txt")));
        assert!(scheduler.is_pinned(Path::new("C:\\root\\pinned-file.txt")));
        assert!(!scheduler.is_pinned(Path::new("C:\\root\\free.txt")));

        let candidates = scheduler.cold_dehydration_candidates(None);
        let paths: Vec<String> = candidates
            .iter()
            .map(|c| c.file_path.to_string_lossy().into_owned())
            .collect();
        assert_eq!(
            paths,
            vec!["C:\\root\\free.txt".to_string()],
            "only the unpinned clean cold file: {paths:?}"
        );

        // Marking dirty removes it; marking clean brings it back.
        scheduler.mark_dirty(Path::new("C:\\root\\free.txt"));
        assert!(scheduler.cold_dehydration_candidates(None).is_empty());
        scheduler.mark_clean(Path::new("C:\\root\\free.txt"));
        assert_eq!(scheduler.cold_dehydration_candidates(None).len(), 1);

        // Scope restriction.
        assert_eq!(
            scheduler
                .cold_dehydration_candidates(Some(&[PathBuf::from("C:\\elsewhere")]))
                .len(),
            0
        );
        assert_eq!(
            scheduler
                .cold_dehydration_candidates(Some(&[PathBuf::from("C:\\root")]))
                .len(),
            1
        );

        // Removing the folder pin re-exposes the nested cold file.
        scheduler.remove_pin_rule(Path::new("C:\\root\\folder"));
        assert!(!scheduler.is_pinned(Path::new("C:\\root\\folder\\inside.txt")));
        assert_eq!(scheduler.cold_dehydration_candidates(None).len(), 2);
    }

    #[test]
    fn config_seeds_pinned_paths_and_games() {
        let mut config = SoraDriveConfig::default();
        config.pinned_paths = vec!["C:\\keep.txt".to_string()];
        config.pinned_games = vec![crate::config::PinnedGameEntry::new(
            "C:\\Games\\Cool",
            "Cool Game",
        )];
        let scheduler = StorageScheduler::with_config(config);
        assert!(scheduler.is_pinned(Path::new("C:\\keep.txt")));
        assert!(scheduler.is_pinned(Path::new("C:\\Games\\Cool\\data.pak")));
    }
}
