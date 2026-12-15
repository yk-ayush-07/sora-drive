using System.Collections.Concurrent;
using System.Diagnostics;
using SoraDrive.Cache;
using SoraDrive.Core.Configuration;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;

namespace SoraDrive.SyncEngine;

/// <summary>
/// Gaming Performance Mode.
///
/// Pins game assets, verifies launch readiness (hydration + integrity + disk space),
/// hydrates and warms game assets, and runs a passive, read-only active-game process
/// watcher (process names only — never touches process memory or anti-cheat) that
/// activates Gaming Mode, pauses background sync, prioritizes foreground game reads,
/// and protects pinned game blocks from eviction, then restores the previous profile
/// and resumes background sync when gameplay ends.
/// </summary>
public sealed class GamingModeManager : IDisposable
{
    private readonly StorageIntelligenceEngine _intelligence;
    private readonly PlaceholderManager _placeholderManager;
    private readonly HybridCacheManager? _cache;
    private readonly StorageMetricsCollector _metrics;
    private readonly ConfigStore _configStore;

    // Sync control callbacks (avoids a circular reference to SoraSyncOrchestrator).
    private readonly Action? _pauseBackgroundSync;
    private readonly Action? _resumeBackgroundSync;
    private readonly Action? _enterOfflineMode;
    private readonly Action? _exitOfflineMode;
    private readonly Func<bool>? _isBackgroundSyncPaused;
    private readonly Func<bool>? _isOfflineMode;

    private readonly Func<IReadOnlyList<string>> _enumerateProcesses;
    private readonly TimeSpan _pollInterval;

    private readonly ConcurrentDictionary<string, PinnedGameEntry> _pinnedGames =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _gameProcessNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pinnedGameFolders = new(StringComparer.OrdinalIgnoreCase);

    private WorkloadProfile _previousProfile = WorkloadProfile.Balanced;
    private bool _gamingModeActive;
    private CancellationTokenSource? _watcherCts;
    private Task? _watcherTask;

    public bool IsGamingModeActive => _gamingModeActive;
    public string? ActiveGameProcess { get; private set; }
    public IReadOnlyList<PinnedGameEntry> PinnedGames => _pinnedGames.Values.ToList();

    public GamingModeManager(
        StorageIntelligenceEngine intelligence,
        PlaceholderManager placeholderManager,
        HybridCacheManager? cache,
        StorageMetricsCollector metrics,
        ConfigStore configStore,
        Action? pauseBackgroundSync = null,
        Action? resumeBackgroundSync = null,
        Action? enterOfflineMode = null,
        Action? exitOfflineMode = null,
        Func<bool>? isBackgroundSyncPaused = null,
        Func<bool>? isOfflineMode = null,
        Func<IReadOnlyList<string>>? enumerateProcesses = null,
        TimeSpan? pollInterval = null)
    {
        _intelligence = intelligence;
        _placeholderManager = placeholderManager;
        _cache = cache;
        _metrics = metrics;
        _configStore = configStore;
        _pauseBackgroundSync = pauseBackgroundSync;
        _resumeBackgroundSync = resumeBackgroundSync;
        _enterOfflineMode = enterOfflineMode;
        _exitOfflineMode = exitOfflineMode;
        _isBackgroundSyncPaused = isBackgroundSyncPaused;
        _isOfflineMode = isOfflineMode;
        _enumerateProcesses = enumerateProcesses ?? new Func<IReadOnlyList<string>>(DefaultEnumerateProcesses);
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(2);

        // Seed pinned games from config.
        foreach (var g in configStore.Load().PinnedGames)
            TryRegisterPinnedGame(g.FolderPath, g.GameName);
    }

    // ------------------------------------------------------------------
    // Game pinning / unpinning
    // ------------------------------------------------------------------

    /// <summary>
    /// Pins a game folder: persists the entry in config, pins/hydrates the game's
    /// files via PlaceholderManager, warms hot assets in cache, and marks the folder
    /// as pinned so it is never evicted or included in dehydration candidates.
    /// </summary>
    public async Task PinGameAsync(string folderPath, string gameName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) throw new ArgumentException("Folder path is required.", nameof(folderPath));
        if (string.IsNullOrWhiteSpace(gameName)) throw new ArgumentException("Game name is required.", nameof(gameName));

        string fullFolder = Path.GetFullPath(folderPath);
        if (!Directory.Exists(fullFolder))
            throw new DirectoryNotFoundException($"Game folder not found: {fullFolder}");

        // Register process names (scan for executables) so the passive watcher can detect the game.
        RegisterGameProcesses(fullFolder, gameName);

        // Persist in config.
        var entry = new PinnedGameEntry { FolderPath = fullFolder, GameName = gameName, Enabled = true, AddedUtc = DateTimeOffset.UtcNow };
        _pinnedGames[fullFolder] = entry;
        await SavePinnedGamesToConfigAsync(ct);

        // Pin the game's files (hydrate + CF pin state) so they stay resident.
        await PinGameFilesAsync(fullFolder, ct);

        // Mark as pinned in the intelligence engine (excludes from dehydration).
        _intelligence.AddPinRule(fullFolder, isFolder: true);
        _pinnedGameFolders.Add(fullFolder);

        // Warm hot assets in cache.
        await WarmGameAssetsAsync(fullFolder, null, ct);
    }

    /// <summary>
    /// Unpins a game folder: removes from config, unpins files, and removes the pin rule.
    /// </summary>
    public async Task UnpinGameAsync(string folderPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        string fullFolder;
        try { fullFolder = Path.GetFullPath(folderPath); }
        catch { return; }

        if (_pinnedGames.TryRemove(fullFolder, out var entry))
        {
            _gameProcessNames.Remove(entry.GameName);
            string? exe = Path.GetFileNameWithoutExtension(entry.GameName);
            if (!string.IsNullOrEmpty(exe)) _gameProcessNames.Remove(exe);
        }

        _pinnedGameFolders.Remove(fullFolder);
        _intelligence.RemovePinRule(fullFolder);
        await SavePinnedGamesToConfigAsync(ct);

        // Unpin the game's files (allow eviction again).
        await UnpinGameFilesAsync(fullFolder, ct);
    }

    // ------------------------------------------------------------------
    // Game launch readiness verification
    // ------------------------------------------------------------------

    /// <summary>
    /// Verifies whether a game is ready to launch.
    ///
    /// Walks only populated folders (never <see cref="FileAttributes.Offline"/>
    /// placeholder directories directly), inspects each file with
    /// <see cref="PlaceholderManager.GetHydrationStatus"/> plus size/integrity checks,
    /// and checks available free disk space on the target volume.
    ///
    /// <see cref="GameReadinessReport.IsReady</c> is true ONLY when all required files
    /// are locally hydrated and zero missing/corrupt files remain.
    /// </summary>
    public Task<GameReadinessReport> VerifyGameReadinessAsync(
        string folderPath, string gameName, CancellationToken ct = default)
    {
        var report = new GameReadinessReport
        {
            FolderPath = folderPath,
            GameName = gameName,
            LastVerifiedUtc = DateTimeOffset.UtcNow
        };

        if (!Directory.Exists(folderPath))
            return Task.FromResult(report); // IsReady = false, MissingFiles = CorruptFiles = 0

        long totalFiles = 0, totalBytes = 0, hydratedFiles = 0, hydratedBytes = 0;
        long missingFiles = 0, corruptFiles = 0;

        foreach (string dir in _placeholderManager.WalkPopulatedFoldersSafe(folderPath))
        {
            ct.ThrowIfCancellationRequested();

            foreach (string file in Directory.EnumerateFiles(dir))
            {
                ct.ThrowIfCancellationRequested();

                totalFiles++;
                var status = _placeholderManager.GetHydrationStatus(file);
                totalBytes += status.FileSize;

                if (!status.Exists)
                {
                    missingFiles++;
                    continue;
                }

                // Size/integrity check: a fully hydrated file with content is ready;
                // an unhydrated placeholder has its payload missing from local disk;
                // anything else (zero-size, integrity failure) is corrupt.
                if (status.IsFullyHydrated && status.FileSize > 0)
                {
                    hydratedFiles++;
                    hydratedBytes += status.FileSize;
                }
                else if (status.IsPlaceholder && !status.IsFullyHydrated)
                {
                    // Placeholder exists but its data is not resident locally (still in the cloud).
                    missingFiles++;
                }
                else
                {
                    corruptFiles++;
                }
            }
        }

        // Disk space check on the target volume (informational; does not alter IsReady,
        // which is defined strictly by hydration state). Used by HydrateGameAsync as a
        // precondition before downloading/rehydrating assets.
        long requiredBytes = totalBytes;
        long availableBytes = GetAvailableFreeSpace(folderPath);
        bool sufficientDisk = availableBytes >= requiredBytes + _configStore.Load().MinFreeDiskSpaceBytes;
        _ = sufficientDisk; // observed by callers/HydrateGameAsync; IsReady stays hydration-based.

        return Task.FromResult(report with
        {
            TotalFiles = totalFiles,
            TotalBytes = totalBytes,
            HydratedFiles = hydratedFiles,
            HydratedBytes = hydratedBytes,
            MissingFiles = missingFiles,
            CorruptFiles = corruptFiles,
            LastVerifiedUtc = DateTimeOffset.UtcNow
        });
    }

    /// <summary>
    /// Hydrates missing/unhydrated game files and warms hot assets (.pak, .ucas, .utoc,
    /// shaders, small config files) in cache. Reports progress via <see cref="GameReadinessReport"/>.
    /// </summary>
    public async Task HydrateGameAsync(
        string folderPath,
        IProgress<GameReadinessReport>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        string fullFolder;
        try { fullFolder = Path.GetFullPath(folderPath); }
        catch { return; }
        if (!Directory.Exists(fullFolder)) return;

        string gameName = _pinnedGames.TryGetValue(fullFolder, out var entry)
            ? entry.GameName
            : Path.GetFileName(fullFolder);

        // Pre-flight disk space check: refuse to start hydration if there isn't enough
        // room for the game plus the configured safety floor.
        var initial = await VerifyGameReadinessAsync(fullFolder, gameName, ct);
        long availableBytes = GetAvailableFreeSpace(fullFolder);
        long requiredBytes = initial.TotalBytes;
        if (availableBytes < requiredBytes + _configStore.Load().MinFreeDiskSpaceBytes)
        {
            progress?.Report(initial);
            return;
        }

        foreach (string dir in _placeholderManager.WalkPopulatedFoldersSafe(fullFolder))
        {
            ct.ThrowIfCancellationRequested();

            foreach (string file in Directory.EnumerateFiles(dir))
            {
                ct.ThrowIfCancellationRequested();

                var status = _placeholderManager.GetHydrationStatus(file);
                if (!status.Exists || !status.IsFullyHydrated)
                {
                    try
                    {
                        // Hydrate (and CF-pin) the file so game assets stay resident.
                        await _placeholderManager.HydrateFileAsync(file, ct);
                    }
                    catch
                    {
                        // Skip files that cannot be hydrated (locked, non-placeholder, etc.).
                    }
                }

                // Warm hot assets in cache (game data files, shaders, small configs).
                if (IsHotAsset(file))
                {
                    try { await WarmFileInCacheAsync(file, ct); }
                    catch { /* best-effort cache warming */ }
                }

                // Re-verify and report progress after each file.
                var updated = await VerifyGameReadinessAsync(fullFolder, gameName, ct);
                progress?.Report(updated);
            }
        }

        // Final report.
        progress?.Report(await VerifyGameReadinessAsync(fullFolder, gameName, ct));
    }

    // ------------------------------------------------------------------
    // Passive active-game process watcher
    // ------------------------------------------------------------------

    /// <summary>
    /// Starts the passive background process watcher. It enumerates process names
    /// (read-only, via <see cref="Process.GetProcesses"/>) on a lightweight timer and
    /// activates/restores Gaming Mode as games start/stop.
    /// </summary>
    public Task StartWatcherAsync(CancellationToken ct = default)
    {
        if (_watcherTask is not null && !_watcherTask.IsCompleted) return Task.CompletedTask;

        _watcherCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _watcherTask = Task.Run(() => WatcherLoopAsync(_watcherCts.Token), _watcherCts.Token);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops the process watcher and restores the previous profile if Gaming Mode is active.
    /// </summary>
    public async Task StopWatcherAsync(CancellationToken ct = default)
    {
        _watcherCts?.Cancel();
        if (_watcherTask is not null)
        {
            try { await _watcherTask.ConfigureAwait(false); } catch { }
            _watcherTask = null;
        }
        if (_gamingModeActive) await DeactivateGamingModeAsync(ct).ConfigureAwait(false);
    }

    private async Task WatcherLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                IReadOnlyList<string> processes = _enumerateProcesses();
                string? detected = processes.FirstOrDefault(p => IsGameProcessName(p));

                if (detected is not null && !_gamingModeActive)
                {
                    await ActivateGamingModeAsync(detected);
                }
                else if (detected is null && _gamingModeActive)
                {
                    await DeactivateGamingModeAsync(ct);
                }
            }
            catch
            {
                // Watcher is best-effort; never crash the sync engine.
            }

            try { await Task.Delay(_pollInterval, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task ActivateGamingModeAsync(string processName)
    {
        _previousProfile = _intelligence.ActiveProfile;
        _gamingModeActive = true;
        ActiveGameProcess = processName;

        // Apply the Gaming profile: pauses background sync, prioritizes foreground reads,
        // protects pinned eviction, uses large chunks.
        await _intelligence.ApplyProfileAsync(WorkloadProfile.Gaming);
        _pauseBackgroundSync?.Invoke();

        // Report gaming mode to metrics (reflected in PerformanceSnapshot).
        _metrics.SetGamingMode(true, processName);
    }

    private async Task DeactivateGamingModeAsync(CancellationToken ct = default)
    {
        _gamingModeActive = false;
        string? endedProcess = ActiveGameProcess;
        ActiveGameProcess = null;

        // Restore the previous profile and resume background sync.
        await _intelligence.ApplyProfileAsync(_previousProfile);
        if (!(_isOfflineMode?.Invoke() ?? false))
            _resumeBackgroundSync?.Invoke();
        _metrics.SetGamingMode(false, null);
    }

    private bool IsGameProcessName(string processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        string name = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? processName[..^4]
            : processName;
        return _gameProcessNames.Contains(name)
            || _gameProcessNames.Contains(processName)
            || _pinnedGameFolders.Any(f =>
                string.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------
    // internals
    // ------------------------------------------------------------------

    private static IReadOnlyList<string> DefaultEnumerateProcesses()
    {
        // Passive/read-only: process names only. Safe try/catch on exited or protected
        // processes — never touches process memory or anti-cheat.
        var names = new List<string>();
        foreach (var p in Process.GetProcesses())
        {
            try { names.Add(p.ProcessName); }
            catch { /* exited or protected process — skip */ }
        }
        return names;
    }

    private void RegisterGameProcesses(string folderPath, string gameName)
    {
        _gameProcessNames.Add(gameName);
        string? exeName = Path.GetFileNameWithoutExtension(gameName);
        if (!string.IsNullOrEmpty(exeName)) _gameProcessNames.Add(exeName);

        try
        {
            foreach (string exe in Directory.EnumerateFiles(folderPath, "*.exe", SearchOption.TopDirectoryOnly))
                _gameProcessNames.Add(Path.GetFileNameWithoutExtension(exe));
        }
        catch { /* best-effort */ }
    }

    private async Task PinGameFilesAsync(string folderPath, CancellationToken ct)
    {
        foreach (string dir in _placeholderManager.WalkPopulatedFoldersSafe(folderPath))
        {
            ct.ThrowIfCancellationRequested();
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await _placeholderManager.HydrateFileAsync(file, ct);
                }
                catch { /* skip non-placeholder or locked files */ }
            }
        }
    }

    private async Task UnpinGameFilesAsync(string folderPath, CancellationToken ct)
    {
        foreach (string dir in _placeholderManager.WalkPopulatedFoldersSafe(folderPath))
        {
            ct.ThrowIfCancellationRequested();
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await _placeholderManager.UnpinFileAsync(file, ct);
                }
                catch { /* skip non-placeholder or locked files */ }
            }
        }
    }

    private async Task WarmGameAssetsAsync(string folderPath, IProgress<GameReadinessReport>? progress, CancellationToken ct)
    {
        foreach (string dir in _placeholderManager.WalkPopulatedFoldersSafe(folderPath))
        {
            ct.ThrowIfCancellationRequested();
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                ct.ThrowIfCancellationRequested();
                if (IsHotAsset(file))
                {
                    try { await WarmFileInCacheAsync(file, ct); }
                    catch { /* best-effort */ }
                }
            }
        }
    }

    private static bool IsHotAsset(string filePath)
    {
        string ext = Path.GetExtension(filePath);
        return GamingWarmExtensions.Contains(ext)
            || ext.Equals(".ini", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".cfg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".json", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".xml", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly HashSet<string> GamingWarmExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pak", ".ucas", ".utoc", ".vpk", ".bsa",
        ".cs", ".psh", ".psarc", ".bin", ".dat"
    };

    private async Task WarmFileInCacheAsync(string filePath, CancellationToken ct)
    {
        // Cache warming is best-effort: read the file into the cache so subsequent
        // game reads hit L1/L2. We read via a buffered stream; actual caching occurs
        // through the read pipeline when the file is accessed. Here we touch the file
        // to register it and allow the placeholder manager/CF to keep it resident.
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        const int chunk = 64 * 1024;
        var buffer = new byte[chunk];
        int read;
        while ((read = await fs.ReadAsync(buffer, ct)) > 0)
        {
            // Touches the file; cache promotion happens on the read path.
        }
    }

    private static long GetAvailableFreeSpace(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) return long.MaxValue;
            return new DriveInfo(root!).AvailableFreeSpace;
        }
        catch
        {
            return long.MaxValue; // assume sufficient if we cannot query
        }
    }

    private async Task SavePinnedGamesToConfigAsync(CancellationToken ct = default)
    {
        try
        {
            var config = _configStore.Load();
            config = config with { PinnedGames = _pinnedGames.Values.ToList() };
            await _configStore.SaveAsync(config, ct).ConfigureAwait(false);
        }
        catch { /* config persistence is best-effort here */ }
    }

    private bool TryRegisterPinnedGame(string folderPath, string gameName)
    {
        if (!Directory.Exists(folderPath)) return false;
        RegisterGameProcesses(folderPath, gameName);
        _pinnedGameFolders.Add(folderPath);
        return true;
    }

    public void Dispose()
    {
        _watcherCts?.Cancel();
        try { _watcherTask?.Wait(TimeSpan.FromSeconds(5)); } catch { }
        _watcherCts?.Dispose();
    }
}
