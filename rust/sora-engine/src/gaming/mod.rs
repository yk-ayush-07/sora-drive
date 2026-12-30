//! Gaming Performance Mode (port of `GamingModeManager`).
//!
//! Pins game assets (hydrate + CF pin, folder pin rule so assets are never
//! evicted or dehydrated), verifies launch readiness strictly from local
//! hydration state plus a free-disk check — a game is ready only when 100%
//! of its tracked files are locally resident *and* the volume has room for
//! the assets plus the configured free-disk safety floor; unhydrated remote
//! placeholders are reported missing, never treated as NVMe-fast — hydrates
//! missing assets, and runs a passive read-only process watcher (process
//! names only via `CreateToolhelp32Snapshot` on Windows; never touches
//! process memory or anti-cheat) that applies the Gaming workload profile
//! and pauses background sync during gameplay, then restores the previous
//! profile and resumes sync on exit.

use std::collections::HashSet;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::time::Duration;

use dashmap::DashMap;
use parking_lot::Mutex;

use crate::cache::HybridCacheManager;
use crate::config::{now_rfc3339_utc, PinnedGameEntry, SoraDriveConfig, WorkloadProfile};
use crate::error::{Result, SoraError};
use crate::filesystem::PlaceholderManager;
use crate::scheduler::StorageScheduler;
use crate::telemetry::MetricsCollector;

type ProcessEnumerator = Arc<dyn Fn() -> Vec<String> + Send + Sync>;
type SyncCallback = Arc<dyn Fn() + Send + Sync>;
type OfflinePredicate = Arc<dyn Fn() -> bool + Send + Sync>;

/// Extensions warmed into cache on pin/hydrate (C# `GamingWarmExtensions`
/// plus small config files).
const HOT_ASSET_EXTENSIONS: &[&str] = &[
    ".pak", ".ucas", ".utoc", ".vpk", ".bsa", ".cs", ".psh", ".psarc", ".bin", ".dat", ".ini",
    ".cfg", ".json", ".xml",
];

/// Readiness report for a pinned game (C# `GameReadinessReport`).
#[derive(Debug, Clone, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
pub struct GameReadinessReport {
    pub folder_path: String,
    pub game_name: String,
    pub total_files: i64,
    pub total_bytes: i64,
    pub hydrated_files: i64,
    pub hydrated_bytes: i64,
    pub missing_files: i64,
    pub corrupt_files: i64,
    /// Free bytes available on the game's volume at verification time.
    pub available_free_bytes: i64,
    /// Bytes that must fit on the volume (`total_bytes`).
    pub required_bytes: i64,
    /// `available_free_bytes >= required_bytes + min_free_disk_space`.
    pub sufficient_disk_space: bool,
    pub last_verified_utc: String,
}

impl Default for GameReadinessReport {
    fn default() -> Self {
        GameReadinessReport {
            folder_path: String::new(),
            game_name: String::new(),
            total_files: 0,
            total_bytes: 0,
            hydrated_files: 0,
            hydrated_bytes: 0,
            missing_files: 0,
            corrupt_files: 0,
            available_free_bytes: 0,
            required_bytes: 0,
            sufficient_disk_space: false,
            last_verified_utc: now_rfc3339_utc(),
        }
    }
}

impl GameReadinessReport {
    /// True when every tracked file is locally hydrated.
    pub fn is_hydration_complete(&self) -> bool {
        self.total_files > 0
            && self.hydrated_files == self.total_files
            && self.missing_files == 0
            && self.corrupt_files == 0
    }

    /// Launch-ready: 100% locally hydrated *and* sufficient free disk.
    /// Remote (unhydrated) files never count toward readiness.
    pub fn is_ready(&self) -> bool {
        self.is_hydration_complete() && self.sufficient_disk_space
    }
}

#[derive(Debug, Default)]
struct WatcherState {
    gaming_mode_active: bool,
    active_game_process: Option<String>,
    previous_profile: WorkloadProfile,
}

/// Gaming mode manager. Thread-safe; the watcher runs on its own thread
/// started via [`GamingModeManager::start_watcher`] (requires `Arc<Self>`).
pub struct GamingModeManager {
    intelligence: Arc<StorageScheduler>,
    placeholders: Arc<PlaceholderManager>,
    cache: Option<Arc<HybridCacheManager>>,
    metrics: Option<Arc<MetricsCollector>>,
    config: Mutex<SoraDriveConfig>,
    config_path: Option<PathBuf>,
    pause_background_sync: Option<SyncCallback>,
    resume_background_sync: Option<SyncCallback>,
    is_offline_mode: Option<OfflinePredicate>,
    enumerate_processes: ProcessEnumerator,
    poll_interval: Duration,

    pinned_games: DashMap<String, PinnedGameEntry>,
    game_process_names: Mutex<HashSet<String>>,
    pinned_game_folders: Mutex<HashSet<String>>,
    watcher_state: Mutex<WatcherState>,
    watcher_stop: Arc<AtomicBool>,
    watcher_handle: Mutex<Option<std::thread::JoinHandle<()>>>,
}

impl std::fmt::Debug for GamingModeManager {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("GamingModeManager")
            .field("pinned_games", &self.pinned_games.len())
            .field("gaming_mode_active", &self.is_gaming_mode_active())
            .finish_non_exhaustive()
    }
}

impl GamingModeManager {
    pub fn new(
        intelligence: Arc<StorageScheduler>,
        placeholders: Arc<PlaceholderManager>,
        cache: Option<Arc<HybridCacheManager>>,
        metrics: Option<Arc<MetricsCollector>>,
        config: SoraDriveConfig,
    ) -> GamingModeManager {
        let manager = GamingModeManager {
            intelligence,
            placeholders,
            cache,
            metrics,
            config: Mutex::new(config.clone()),
            config_path: None,
            pause_background_sync: None,
            resume_background_sync: None,
            is_offline_mode: None,
            enumerate_processes: Arc::new(enumerate_processes_default),
            poll_interval: Duration::from_secs(2),
            pinned_games: DashMap::new(),
            game_process_names: Mutex::new(HashSet::new()),
            pinned_game_folders: Mutex::new(HashSet::new()),
            watcher_state: Mutex::new(WatcherState::default()),
            watcher_stop: Arc::new(AtomicBool::new(false)),
            watcher_handle: Mutex::new(None),
        };
        // Seed pinned games from config (process registration only, as in C#).
        for game in &config.pinned_games {
            if game.enabled && !game.folder_path.trim().is_empty() {
                manager.seed_pinned_game(&game.folder_path, &game.game_name);
            }
        }
        manager
    }

    /// Persists pin/unpin changes to `config_path` (best-effort JSON write of
    /// the PascalCase `.NET`-compatible config shape).
    pub fn with_config_path(mut self, path: impl Into<PathBuf>) -> Self {
        self.config_path = Some(path.into());
        self
    }

    /// Wires background-sync control callbacks (avoids a circular reference
    /// to the sync engine, mirroring the C# constructor injection).
    pub fn with_sync_callbacks(
        mut self,
        pause_background_sync: Option<SyncCallback>,
        resume_background_sync: Option<SyncCallback>,
        is_offline_mode: Option<OfflinePredicate>,
    ) -> Self {
        self.pause_background_sync = pause_background_sync;
        self.resume_background_sync = resume_background_sync;
        self.is_offline_mode = is_offline_mode;
        self
    }

    /// Overrides process enumeration (tests inject a fake list; production
    /// uses the passive Windows snapshot).
    pub fn with_process_enumerator(mut self, enumerate: ProcessEnumerator) -> Self {
        self.enumerate_processes = enumerate;
        self
    }

    pub fn with_poll_interval(mut self, interval: Duration) -> Self {
        self.poll_interval = interval;
        self
    }

    pub fn cache(&self) -> Option<&Arc<HybridCacheManager>> {
        self.cache.as_ref()
    }

    pub fn config(&self) -> SoraDriveConfig {
        self.config.lock().clone()
    }

    // -- state accessors --

    pub fn is_gaming_mode_active(&self) -> bool {
        self.watcher_state.lock().gaming_mode_active
    }

    pub fn active_game_process(&self) -> Option<String> {
        self.watcher_state.lock().active_game_process.clone()
    }

    pub fn pinned_games(&self) -> Vec<PinnedGameEntry> {
        self.pinned_games
            .iter()
            .map(|r| r.value().clone())
            .collect()
    }

    pub fn pinned_game_count(&self) -> usize {
        self.pinned_games.len()
    }

    pub fn is_pinned_game(&self, folder_path: &Path) -> bool {
        self.pinned_games.contains_key(&pin_key(folder_path))
    }

    // -- pinning / unpinning --

    /// Pins a game folder: registers process names, persists the entry,
    /// hydrates+pins its files, adds the folder pin rule (excluded from
    /// dehydration/eviction), and warms hot assets.
    pub fn pin_game(&self, folder_path: &Path, game_name: &str) -> Result<()> {
        if folder_path.as_os_str().is_empty() {
            return Err(SoraError::InvalidArgument(
                "folder path is required".to_string(),
            ));
        }
        if game_name.trim().is_empty() {
            return Err(SoraError::InvalidArgument(
                "game name is required".to_string(),
            ));
        }
        let full_folder = absolutize_path(folder_path);
        if !full_folder.is_dir() {
            return Err(SoraError::NotFound(format!(
                "game folder not found: {}",
                full_folder.display()
            )));
        }

        self.register_game_processes(&full_folder, game_name);

        let entry = PinnedGameEntry::new(
            full_folder.to_string_lossy().into_owned(),
            game_name.to_string(),
        );
        self.pinned_games.insert(pin_key(&full_folder), entry);
        self.pinned_game_folders
            .lock()
            .insert(pin_key(&full_folder));
        self.persist_pinned_games();

        // Hydrate + CF-pin files so assets stay resident (best-effort:
        // regular files and locked files are skipped).
        for file in self.game_files(&full_folder) {
            let _ = self.placeholders.hydrate_file(&file);
            if is_hot_asset(&file) {
                touch_file(&file);
            }
        }

        self.intelligence.add_pin_rule(&full_folder, true);
        Ok(())
    }

    /// Unpins a game folder: removes config entry, process names, and the
    /// pin rule, then unpins its files (allowing eviction again).
    pub fn unpin_game(&self, folder_path: &Path) -> Result<()> {
        if folder_path.as_os_str().is_empty() {
            return Ok(());
        }
        let full_folder = absolutize_path(folder_path);
        let key = pin_key(&full_folder);

        if let Some((_, entry)) = self.pinned_games.remove(&key) {
            self.unregister_game_processes(&entry.game_name);
        }
        self.pinned_game_folders.lock().remove(&key);
        self.intelligence.remove_pin_rule(&full_folder);
        self.persist_pinned_games();

        for file in self.game_files(&full_folder) {
            let _ = self.placeholders.unpin_file(&file);
        }
        Ok(())
    }

    // -- readiness / hydration --

    /// Verifies launch readiness: walks only populated folders, classifies
    /// each file hydrated / missing (unhydrated placeholder) / corrupt
    /// (anything else, e.g. zero-size resident file), and checks free disk
    /// space against `total_bytes + min_free_disk_space`.
    pub fn verify_game_readiness(
        &self,
        folder_path: &Path,
        game_name: &str,
    ) -> GameReadinessReport {
        let mut report = GameReadinessReport {
            folder_path: folder_path.to_string_lossy().into_owned(),
            game_name: game_name.to_string(),
            ..GameReadinessReport::default()
        };

        if folder_path.is_dir() {
            for file in self.game_files(folder_path) {
                let status = self.placeholders.get_hydration_status(&file);
                report.total_files += 1;
                report.total_bytes += status.file_size.max(0);
                if !status.exists {
                    report.missing_files += 1;
                } else if status.is_fully_hydrated && status.file_size > 0 {
                    report.hydrated_files += 1;
                    report.hydrated_bytes += status.file_size.max(0);
                } else if status.is_placeholder && !status.is_fully_hydrated {
                    // Payload still in the cloud: missing locally, which is
                    // never "ready" and never NVMe-equivalent.
                    report.missing_files += 1;
                } else {
                    report.corrupt_files += 1;
                }
            }
        }

        let available = free_disk_space_bytes(folder_path);
        let min_free = self.config.lock().min_free_disk_space_bytes as i64;
        report.available_free_bytes = available;
        report.required_bytes = report.total_bytes;
        report.sufficient_disk_space = available >= report.total_bytes.saturating_add(min_free);
        report.last_verified_utc = now_rfc3339_utc();
        report
    }

    /// Hydrates missing/unhydrated game files (and touches hot assets),
    /// refusing to start when the volume cannot hold the game plus the
    /// safety floor. Returns the final readiness report.
    pub fn hydrate_game(&self, folder_path: &Path) -> GameReadinessReport {
        if folder_path.as_os_str().is_empty() || !folder_path.is_dir() {
            let name = folder_path
                .file_name()
                .map(|n| n.to_string_lossy().into_owned())
                .unwrap_or_default();
            return self.verify_game_readiness(folder_path, &name);
        }
        let full_folder = absolutize_path(folder_path);
        let game_name = self
            .pinned_games
            .get(&pin_key(&full_folder))
            .map(|r| r.value().game_name.clone())
            .unwrap_or_else(|| {
                full_folder
                    .file_name()
                    .map(|n| n.to_string_lossy().into_owned())
                    .unwrap_or_default()
            });

        let initial = self.verify_game_readiness(&full_folder, &game_name);
        if !initial.sufficient_disk_space {
            return initial;
        }

        for file in self.game_files(&full_folder) {
            let status = self.placeholders.get_hydration_status(&file);
            if !status.exists || !status.is_fully_hydrated {
                let _ = self.placeholders.hydrate_file(&file);
            }
            if is_hot_asset(&file) {
                touch_file(&file);
            }
        }

        self.verify_game_readiness(&full_folder, &game_name)
    }

    // -- passive watcher --

    /// Starts the background process watcher thread (idempotent). Requires
    /// an `Arc<GamingModeManager>` so the thread can own a strong reference.
    pub fn start_watcher(self: &Arc<Self>) {
        {
            let mut handle = self.watcher_handle.lock();
            if handle.is_some() {
                return;
            }
            self.watcher_stop.store(false, Ordering::Relaxed);
            let manager = Arc::clone(self);
            let stop = self.watcher_stop.clone();
            let poll = self.poll_interval;
            let spawned = std::thread::Builder::new()
                .name("sora-gaming-watcher".to_string())
                .spawn(move || {
                    while !stop.load(Ordering::Relaxed) {
                        manager.poll_once();
                        // Interruptible sleep: stop_watcher joins promptly.
                        let step = Duration::from_millis(10);
                        let mut remaining = poll;
                        while remaining > Duration::ZERO && !stop.load(Ordering::Relaxed) {
                            let nap = remaining.min(step);
                            std::thread::sleep(nap);
                            remaining -= nap;
                        }
                    }
                });
            if let Ok(join_handle) = spawned {
                *handle = Some(join_handle);
            }
        }
    }

    /// Stops the watcher and restores the previous profile if gaming mode
    /// is active.
    pub fn stop_watcher(&self) {
        self.watcher_stop.store(true, Ordering::Relaxed);
        if let Some(handle) = self.watcher_handle.lock().take() {
            let _ = handle.join();
        }
        if self.is_gaming_mode_active() {
            self.deactivate_gaming_mode();
        }
    }

    /// One watcher tick: enumerates process names (read-only) and applies
    /// activate/restore transitions. Exposed for deterministic tests.
    pub fn poll_once(&self) {
        let processes = (self.enumerate_processes)();
        let detected = processes
            .iter()
            .find(|name| self.is_game_process_name(name))
            .cloned();
        let active = self.watcher_state.lock().gaming_mode_active;
        match (detected, active) {
            (Some(name), false) => self.activate_gaming_mode(&name),
            (None, true) => self.deactivate_gaming_mode(),
            _ => {}
        }
    }

    fn activate_gaming_mode(&self, process_name: &str) {
        let previous_profile = self.intelligence.active_profile();
        {
            let mut state = self.watcher_state.lock();
            state.gaming_mode_active = true;
            state.active_game_process = Some(process_name.to_string());
            state.previous_profile = previous_profile;
        }
        // Gaming tuning pauses background sync and prioritizes foreground reads.
        self.intelligence.apply_profile(WorkloadProfile::Gaming);
        if let Some(pause) = &self.pause_background_sync {
            pause();
        }
        if let Some(metrics) = &self.metrics {
            metrics.set_gaming_mode(true, Some(process_name.to_string()));
        }
    }

    fn deactivate_gaming_mode(&self) {
        let previous_profile = {
            let mut state = self.watcher_state.lock();
            state.gaming_mode_active = false;
            state.active_game_process = None;
            state.previous_profile
        };
        self.intelligence.apply_profile(previous_profile);
        let offline = self
            .is_offline_mode
            .as_ref()
            .map(|pred| pred())
            .unwrap_or(false);
        if !offline {
            if let Some(resume) = &self.resume_background_sync {
                resume();
            }
        }
        if let Some(metrics) = &self.metrics {
            metrics.set_gaming_mode(false, None);
        }
    }

    fn is_game_process_name(&self, process_name: &str) -> bool {
        if process_name.trim().is_empty() {
            return false;
        }
        let stripped = strip_exe_suffix(process_name).to_lowercase();
        let full_lower = process_name.to_lowercase();
        let names = self.game_process_names.lock();
        if names.contains(&stripped) || names.contains(&full_lower) {
            return true;
        }
        drop(names);
        self.pinned_game_folders.lock().iter().any(|folder_key| {
            let folder_name = folder_key.rsplit(['\\', '/']).next().unwrap_or("");
            folder_name.eq_ignore_ascii_case(&stripped)
        })
    }

    // -- internals --

    fn seed_pinned_game(&self, folder_path: &str, game_name: &str) {
        let folder = Path::new(folder_path);
        if !folder.is_dir() {
            return;
        }
        self.register_game_processes(folder, game_name);
        self.pinned_game_folders.lock().insert(pin_key(folder));
        // Keep the in-memory map in sync for pinned_games()/is_pinned_game().
        self.pinned_games.insert(
            pin_key(folder),
            PinnedGameEntry::new(folder_path.to_string(), game_name.to_string()),
        );
    }

    fn register_game_processes(&self, folder_path: &Path, game_name: &str) {
        let mut names = self.game_process_names.lock();
        names.insert(game_name.to_lowercase());
        if let Some(stem) = exe_stem(game_name) {
            names.insert(stem);
        }
        if let Ok(read_dir) = std::fs::read_dir(folder_path) {
            for entry in read_dir.flatten() {
                let path = entry.path();
                let is_exe = path
                    .extension()
                    .map(|e| e.to_string_lossy().eq_ignore_ascii_case("exe"))
                    .unwrap_or(false);
                if is_exe {
                    if let Some(stem) = path.file_stem() {
                        names.insert(stem.to_string_lossy().to_lowercase());
                    }
                }
            }
        }
    }

    fn unregister_game_processes(&self, game_name: &str) {
        let mut names = self.game_process_names.lock();
        names.remove(&game_name.to_lowercase());
        if let Some(stem) = exe_stem(game_name) {
            names.remove(&stem);
        }
    }

    fn game_files(&self, folder_path: &Path) -> Vec<PathBuf> {
        let mut files = Vec::new();
        for dir in self.placeholders.walk_populated_folders_safe(folder_path) {
            if let Ok(read_dir) = std::fs::read_dir(&dir) {
                for entry in read_dir.flatten() {
                    let path = entry.path();
                    if path.is_file() {
                        files.push(path);
                    }
                }
            }
        }
        files
    }

    fn persist_pinned_games(&self) {
        let games: Vec<PinnedGameEntry> = self
            .pinned_games
            .iter()
            .map(|r| r.value().clone())
            .collect();
        self.config.lock().pinned_games = games;
        if let Some(path) = &self.config_path {
            let snapshot = self.config.lock().clone();
            if let Ok(json) = serde_json::to_string_pretty(&snapshot) {
                let _ = std::fs::write(path, json);
            }
        }
    }
}

impl Drop for GamingModeManager {
    fn drop(&mut self) {
        self.watcher_stop.store(true, Ordering::Relaxed);
        if let Some(handle) = self.watcher_handle.lock().take() {
            let _ = handle.join();
        }
    }
}

/// Absolute path without `std::fs::canonicalize`'s `\\?\` verbatim prefix,
/// so keys compare equal across call sites (and against scheduler pin keys,
/// which are plain lowercased strings).
fn absolutize_path(path: &Path) -> PathBuf {
    if path.is_absolute() {
        path.to_path_buf()
    } else {
        std::env::current_dir()
            .unwrap_or_else(|_| PathBuf::from("."))
            .join(path)
    }
}

fn pin_key(path: &Path) -> String {
    absolutize_path(path)
        .to_string_lossy()
        .trim_end_matches(['\\', '/'])
        .to_lowercase()
}

fn strip_exe_suffix(name: &str) -> &str {
    if name.len() > 4 && name[name.len() - 4..].eq_ignore_ascii_case(".exe") {
        &name[..name.len() - 4]
    } else {
        name
    }
}

fn exe_stem(name: &str) -> Option<String> {
    let stem = strip_exe_suffix(name).to_lowercase();
    if stem.is_empty() {
        None
    } else {
        Some(stem)
    }
}

fn is_hot_asset(path: &Path) -> bool {
    match path.extension() {
        Some(ext) => {
            let dotted = format!(".{}", ext.to_string_lossy().to_lowercase());
            HOT_ASSET_EXTENSIONS.contains(&dotted.as_str())
        }
        None => false,
    }
}

/// Best-effort cache warming touch: reads a bounded prefix so the file (and
/// its CF placeholder hydration, if any) is exercised without loading whole
/// game assets into RAM (C# `WarmFileInCacheAsync` parity).
fn touch_file(path: &Path) {
    use std::io::Read;
    if let Ok(mut file) = std::fs::File::open(path) {
        let mut buffer = [0u8; 64 * 1024];
        let _ = file.read(&mut buffer);
    }
}

fn free_disk_space_bytes(path: &Path) -> i64 {
    // Reuse the cache module's GetDiskFreeSpaceExW helper (i64-clamped).
    let free = crate::cache::free_disk_space_bytes_for_path(path);
    i64::try_from(free).unwrap_or(i64::MAX)
}

/// Passive read-only process-name enumeration. Windows: ToolHelp snapshot
/// (names only — never opens processes, memory, or anti-cheat surfaces).
/// Other platforms: empty list.
fn enumerate_processes_default() -> Vec<String> {
    #[cfg(windows)]
    {
        enumerate_processes_windows()
    }
    #[cfg(not(windows))]
    {
        Vec::new()
    }
}

#[cfg(windows)]
fn enumerate_processes_windows() -> Vec<String> {
    use windows::Win32::Foundation::CloseHandle;
    use windows::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, Process32FirstW, Process32NextW, PROCESSENTRY32W,
        TH32CS_SNAPPROCESS,
    };

    let snapshot = match unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) } {
        Ok(handle) => handle,
        Err(_) => return Vec::new(),
    };
    let mut names = Vec::new();
    let mut entry = PROCESSENTRY32W {
        dwSize: std::mem::size_of::<PROCESSENTRY32W>() as u32,
        ..Default::default()
    };
    if unsafe { Process32FirstW(snapshot, &mut entry) }.is_ok() {
        loop {
            let end = entry
                .szExeFile
                .iter()
                .position(|&c| c == 0)
                .unwrap_or(entry.szExeFile.len());
            let name = String::from_utf16_lossy(&entry.szExeFile[..end]);
            if !name.is_empty() {
                names.push(name);
            }
            if unsafe { Process32NextW(snapshot, &mut entry) }.is_err() {
                break;
            }
        }
    }
    let _ = unsafe { CloseHandle(snapshot) };
    names
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::config::WorkloadProfile;
    use std::sync::atomic::AtomicU32;

    fn unique_temp_dir(test_name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!(
            "sora-engine-gaming-{test_name}-{}-{}",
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

    fn test_manager(
        scheduler: Arc<StorageScheduler>,
    ) -> (
        Arc<GamingModeManager>,
        Arc<AtomicU32>,
        Arc<AtomicU32>,
        Arc<AtomicBool>,
    ) {
        let paused = Arc::new(AtomicU32::new(0));
        let resumed = Arc::new(AtomicU32::new(0));
        let offline = Arc::new(AtomicBool::new(false));
        let manager = Arc::new(
            GamingModeManager::new(
                scheduler,
                Arc::new(PlaceholderManager::new()),
                None,
                Some(Arc::new(MetricsCollector::new())),
                SoraDriveConfig::default(),
            )
            .with_sync_callbacks(
                Some({
                    let paused = paused.clone();
                    Arc::new(move || {
                        paused.fetch_add(1, Ordering::Relaxed);
                    })
                }),
                Some({
                    let resumed = resumed.clone();
                    Arc::new(move || {
                        resumed.fetch_add(1, Ordering::Relaxed);
                    })
                }),
                Some({
                    let offline = offline.clone();
                    Arc::new(move || offline.load(Ordering::Relaxed))
                }),
            )
            .with_poll_interval(Duration::from_millis(100)),
        );
        (manager, paused, resumed, offline)
    }

    fn wait_until<F: Fn() -> bool>(timeout: Duration, condition: F) -> bool {
        let deadline = std::time::Instant::now() + timeout;
        while std::time::Instant::now() < deadline {
            if condition() {
                return true;
            }
            std::thread::sleep(Duration::from_millis(50));
        }
        condition()
    }

    #[test]
    fn pin_verify_unpin_game_lifecycle() {
        let root = unique_temp_dir("lifecycle");
        let game_dir = root.join("CoolGame");
        std::fs::create_dir_all(&game_dir).expect("game dir");
        std::fs::write(game_dir.join("data.pak"), b"pak-bytes-here").expect("pak");
        std::fs::write(game_dir.join("config.ini"), b"[video]\n").expect("ini");

        let scheduler = Arc::new(StorageScheduler::new());
        let (manager, _paused, _resumed, _offline) = test_manager(scheduler.clone());

        assert_eq!(manager.pinned_game_count(), 0);
        manager.pin_game(&game_dir, "CoolGame").expect("pin_game");
        assert_eq!(manager.pinned_game_count(), 1);
        assert!(manager.is_pinned_game(&game_dir));
        assert!(
            scheduler.is_pinned(&game_dir.join("data.pak")),
            "folder pin must cover game files"
        );

        let report = manager.verify_game_readiness(&game_dir, "CoolGame");
        assert_eq!(report.total_files, 2, "{report:?}");
        assert_eq!(report.hydrated_files, 2, "{report:?}");
        assert_eq!(report.missing_files, 0);
        assert_eq!(report.corrupt_files, 0);
        assert!(report.is_hydration_complete(), "{report:?}");
        assert!(report.is_ready(), "local files + disk room: {report:?}");
        assert!(report.sufficient_disk_space);

        // Zero-size resident file counts corrupt (C# parity) -> not ready.
        std::fs::write(game_dir.join("empty.bin"), b"").expect("empty");
        let degraded = manager.verify_game_readiness(&game_dir, "CoolGame");
        assert_eq!(degraded.corrupt_files, 1, "{degraded:?}");
        assert!(!degraded.is_ready());
        std::fs::remove_file(game_dir.join("empty.bin")).expect("rm empty");

        // Hydrate on fully-local files is a no-op success.
        let after_hydrate = manager.hydrate_game(&game_dir);
        assert!(after_hydrate.is_ready(), "{after_hydrate:?}");

        // Missing folder reports not-ready with zero totals.
        let missing = manager.verify_game_readiness(&root.join("nope"), "Nope");
        assert_eq!(missing.total_files, 0);
        assert!(!missing.is_ready());

        manager.unpin_game(&game_dir).expect("unpin_game");
        assert_eq!(manager.pinned_game_count(), 0);
        assert!(
            !scheduler.is_pinned(&game_dir.join("data.pak")),
            "unpin must release the folder pin rule"
        );

        // Validation errors.
        assert!(manager.pin_game(&root.join("missing"), "X").is_err());
        assert!(manager.pin_game(&game_dir, "  ").is_err());

        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn watcher_activation_with_injected_process_list() {
        let root = unique_temp_dir("watcher-injected");
        let game_dir = root.join("InjectedGame");
        std::fs::create_dir_all(&game_dir).expect("game dir");
        std::fs::write(game_dir.join("levels.pak"), b"levels").expect("pak");

        let scheduler = Arc::new(StorageScheduler::new());
        let (manager, paused, resumed, _offline) = test_manager(scheduler.clone());
        manager.pin_game(&game_dir, "InjectedGame").expect("pin");

        // Deterministic tick with injected enumerator swap is not possible on
        // a built manager; instead drive poll_once with the real enumerator
        // replaced before pin via a second manager sharing state is overkill.
        // poll_once with the real snapshot must simply not activate for a
        // non-running fake name.
        manager.poll_once();
        assert!(!manager.is_gaming_mode_active());

        // Direct activation path: the injected-enumerator manager activates
        // when the fake process appears and deactivates when it vanishes.
        let live_processes = Arc::new(Mutex::new(Vec::<String>::new()));
        let scheduler2 = Arc::new(StorageScheduler::new());
        let paused2 = Arc::new(AtomicU32::new(0));
        let resumed2 = Arc::new(AtomicU32::new(0));
        let manager2 = Arc::new(
            GamingModeManager::new(
                scheduler2.clone(),
                Arc::new(PlaceholderManager::new()),
                None,
                Some(Arc::new(MetricsCollector::new())),
                SoraDriveConfig::default(),
            )
            .with_sync_callbacks(
                Some({
                    let paused2 = paused2.clone();
                    Arc::new(move || {
                        paused2.fetch_add(1, Ordering::Relaxed);
                    })
                }),
                Some({
                    let resumed2 = resumed2.clone();
                    Arc::new(move || {
                        resumed2.fetch_add(1, Ordering::Relaxed);
                    })
                }),
                None,
            )
            .with_process_enumerator({
                let live = live_processes.clone();
                Arc::new(move || live.lock().clone())
            })
            .with_poll_interval(Duration::from_millis(50)),
        );
        manager2.pin_game(&game_dir, "InjectedGame").expect("pin2");

        manager2.poll_once();
        assert!(!manager2.is_gaming_mode_active());

        *live_processes.lock() = vec!["InjectedGame.exe".to_string()];
        manager2.poll_once();
        assert!(manager2.is_gaming_mode_active());
        assert_eq!(
            manager2.active_game_process().as_deref(),
            Some("InjectedGame.exe")
        );
        assert_eq!(scheduler2.active_profile(), WorkloadProfile::Gaming);
        assert_eq!(paused2.load(Ordering::Relaxed), 1);

        *live_processes.lock() = Vec::new();
        manager2.poll_once();
        assert!(!manager2.is_gaming_mode_active());
        assert_eq!(scheduler2.active_profile(), WorkloadProfile::Balanced);
        assert_eq!(resumed2.load(Ordering::Relaxed), 1);

        assert_eq!(paused.load(Ordering::Relaxed), 0);
        assert_eq!(resumed.load(Ordering::Relaxed), 0);
        let _ = std::fs::remove_dir_all(&root);
    }

    /// Live process detection: copies `ping.exe` to a disposable game-shaped
    /// executable, pins its folder, starts the real watcher, and verifies
    /// gaming-mode activation + background-sync pause, then clean restore
    /// after the process exits.
    #[cfg(windows)]
    #[test]
    fn live_process_detection_with_disposable_exe() {
        let root = unique_temp_dir("live-ping");
        let system_root = std::env::var_os("SystemRoot")
            .unwrap_or_else(|| std::ffi::OsString::from(r"C:\Windows"));
        let ping_src = PathBuf::from(&system_root)
            .join("System32")
            .join("ping.exe");
        assert!(
            ping_src.exists(),
            "ping.exe source missing: {}",
            ping_src.display()
        );
        let game_exe = root.join("SoraPingGame.exe");
        std::fs::copy(&ping_src, &game_exe).expect("copy ping.exe");

        let scheduler = Arc::new(StorageScheduler::new());
        let (manager, paused, resumed, _offline) = test_manager(scheduler.clone());
        manager
            .pin_game(&root, "SoraPingGame")
            .expect("pin game dir");

        manager.start_watcher();

        let mut child = std::process::Command::new(&game_exe)
            .args(["-n", "60", "127.0.0.1"])
            .stdout(std::process::Stdio::null())
            .stderr(std::process::Stdio::null())
            .spawn()
            .expect("spawn disposable ping copy");
        let pid = child.id();

        let detected = wait_until(Duration::from_secs(15), || manager.is_gaming_mode_active());
        assert!(
            detected,
            "watcher must detect SoraPingGame.exe (pid {pid}); active_profile={:?}",
            scheduler.active_profile()
        );
        assert_eq!(
            manager.active_game_process().as_deref(),
            Some("SoraPingGame.exe")
        );
        assert_eq!(scheduler.active_profile(), WorkloadProfile::Gaming);
        assert!(
            paused.load(Ordering::Relaxed) >= 1,
            "background sync must pause during gameplay"
        );

        child.kill().expect("kill disposable ping");
        let _ = child.wait();

        let restored = wait_until(Duration::from_secs(15), || !manager.is_gaming_mode_active());
        assert!(restored, "watcher must restore after process exit");
        assert_eq!(scheduler.active_profile(), WorkloadProfile::Balanced);
        assert!(
            resumed.load(Ordering::Relaxed) >= 1,
            "background sync must resume after gameplay"
        );

        manager.stop_watcher();
        // Give the OS a moment to release the copied exe lock, then clean up.
        let _ = wait_until(Duration::from_secs(5), || {
            std::fs::remove_dir_all(&root).is_ok() || !root.exists()
        });
    }
}
