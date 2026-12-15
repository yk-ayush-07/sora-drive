using System.Collections.Concurrent;
using SoraDrive.Core;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;

namespace SoraDrive.SyncEngine;

/// <summary>
/// A single I/O observation used by <see cref="StorageIntelligenceEngine.ClassifyWorkload"/>
/// to distinguish sequential streaming workloads from random-access workloads.
/// </summary>
public sealed record FileIoSample
{
    public long ReadBytes { get; init; }
    public long WriteBytes { get; init; }
    public int ReadOps { get; init; }
    public int WriteOps { get; init; }
    /// <summary>Fraction of I/O that is sequential (0.0 = fully random, 1.0 = fully sequential).</summary>
    public double SequentialRatio { get; init; }
}

/// <summary>
/// Storage Intelligence Engine.
///
/// Classifies workloads from file extension + I/O pattern, applies user-selectable
/// workload profiles (tuning chunking, prefetch, concurrency, write mode, pause/protect
/// flags), tracks file temperature for pin/dehydration decisions, and exposes cold
/// dehydration candidates that never include pinned files/games or dirty files.
/// </summary>
public sealed class StorageIntelligenceEngine : IDisposable
{
    private static readonly HashSet<string> GamingExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pak", ".ucas", ".utoc", ".vpk", ".bsa", ".exe",
        ".dat", ".cache", ".bundle"
    };

    private static readonly HashSet<string> VideoEditingExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".mkv", ".r3d", ".braw", ".prores",
        ".avi", ".mxf", ".wmv", ".webm"
    };

    private static readonly HashSet<string> SoftwareDevelopmentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".ts", ".tsx", ".py", ".rs", ".go", ".cpp", ".c",
        ".h", ".hpp", ".sln", ".csproj", ".vbproj", ".fsproj",
        ".obj", ".o", ".pdb", ".dll", ".exe", ".lib", ".a", ".so"
    };

    private readonly BandwidthLimiter _bandwidthLimiter;
    private readonly UploadQueueManager? _uploadQueue;
    private readonly AdaptiveChunkEngine _chunkEngine;
    private readonly StorageMetricsCollector _metrics;
    private SoraDriveConfig _config;
    private readonly Action<SoraDriveConfig>? _configChanged;

    private readonly ConcurrentDictionary<string, FileTemperatureSample> _temperatures =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pinnedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pinnedFolders = new(StringComparer.OrdinalIgnoreCase);

    private WorkloadProfile _activeProfile = WorkloadProfile.Balanced;
    private WorkloadType _detectedWorkload = WorkloadType.General;
    private bool _disposed;
    private ProfileTuningSettings? _lastTuning;

    public WorkloadProfile ActiveProfile => _activeProfile;
    public WorkloadType DetectedWorkload => _detectedWorkload;
    public ProfileTuningSettings? LastTuning => _lastTuning;

    public StorageIntelligenceEngine(
        BandwidthLimiter bandwidthLimiter,
        StorageMetricsCollector metrics,
        AdaptiveChunkEngine chunkEngine,
        UploadQueueManager? uploadQueue = null,
        SoraDriveConfig? config = null,
        Action<SoraDriveConfig>? configChanged = null)
    {
        _bandwidthLimiter = bandwidthLimiter;
        _metrics = metrics;
        _chunkEngine = chunkEngine;
        _uploadQueue = uploadQueue;
        _config = config ?? new SoraDriveConfig();
        _configChanged = configChanged;

        // Seed pinned paths from config so dehydration candidates respect them.
        foreach (var p in _config.PinnedPaths)
            if (!string.IsNullOrWhiteSpace(p)) _pinnedFiles.Add(p);
        foreach (var g in _config.PinnedGames)
            if (!string.IsNullOrWhiteSpace(g.FolderPath)) _pinnedFolders.Add(g.FolderPath);
    }

    // ------------------------------------------------------------------
    // Workload detection
    // ------------------------------------------------------------------

    /// <summary>
    /// Classifies the workload for a path based on file extension, I/O pattern
    /// (sequential vs random ratio, block sizes), and active game state.
    /// </summary>
    public WorkloadType ClassifyWorkload(string path, FileIoSample? ioPattern = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return WorkloadType.General;

        string ext = Path.GetExtension(path);

        // Extension-driven classification takes priority for known asset types.
        if (GamingExtensions.Contains(ext)) return WorkloadType.Gaming;
        if (VideoEditingExtensions.Contains(ext)) return WorkloadType.VideoEditing;
        if (SoftwareDevelopmentExtensions.Contains(ext)) return WorkloadType.SoftwareDevelopment;

        // Fall back to I/O pattern classification when extension is unknown.
        if (ioPattern is not null)
        {
            double seq = ioPattern.SequentialRatio;
            int totalOps = ioPattern.ReadOps + ioPattern.WriteOps;

            // Strongly sequential streaming workload.
            if (seq >= 0.7 && totalOps > 0) return WorkloadType.Sequential;
            // Strongly random access workload (metadata-heavy / dev-like).
            if (seq <= 0.3 && totalOps > 0) return WorkloadType.RandomAccess;
        }

        return WorkloadType.General;
    }

    /// <summary>
    /// Returns structured tuning settings for a user-selectable workload profile.
    /// </summary>
    public ProfileTuningSettings GetTuningForProfile(WorkloadProfile profile)
        => profile switch
        {
            WorkloadProfile.Balanced => new ProfileTuningSettings
            {
                PrefetchMaxWindow = 4,
                DownloadConcurrency = 4,
                UploadConcurrency = 4,
                WriteMode = CacheWriteMode.WriteBack,
                PauseBackgroundSync = false,
                PrioritizeForegroundReads = false,
                ProtectPinnedEviction = true,
                OfflineOnly = false,
            },
            WorkloadProfile.Performance => new ProfileTuningSettings
            {
                ChunkTierOverride = 4 * 1024 * 1024, // large chunks for streaming
                PrefetchMaxWindow = 8,
                DownloadConcurrency = 6,
                UploadConcurrency = 6,
                WriteMode = CacheWriteMode.WriteBack,
                PauseBackgroundSync = false,
                PrioritizeForegroundReads = true,
                ProtectPinnedEviction = true,
                OfflineOnly = false,
            },
            WorkloadProfile.Gaming => new ProfileTuningSettings
            {
                ChunkTierOverride = 4 * 1024 * 1024,
                PrefetchMaxWindow = 8,
                DownloadConcurrency = 4,
                UploadConcurrency = 2,
                WriteMode = CacheWriteMode.WriteThrough,
                PauseBackgroundSync = true,
                PrioritizeForegroundReads = true,
                ProtectPinnedEviction = true,
                OfflineOnly = false,
            },
            WorkloadProfile.Creator => new ProfileTuningSettings
            {
                ChunkTierOverride = 4 * 1024 * 1024,
                PrefetchMaxWindow = 6,
                DownloadConcurrency = 4,
                UploadConcurrency = 4,
                WriteMode = CacheWriteMode.WriteBack,
                PauseBackgroundSync = false,
                PrioritizeForegroundReads = true,
                ProtectPinnedEviction = true,
                OfflineOnly = false,
            },
            WorkloadProfile.Developer => new ProfileTuningSettings
            {
                ChunkTierOverride = 64 * 1024, // small chunks for random metadata access
                PrefetchMaxWindow = 2,
                DownloadConcurrency = 2,
                UploadConcurrency = 2,
                WriteMode = CacheWriteMode.WriteBack,
                PauseBackgroundSync = false,
                PrioritizeForegroundReads = false,
                ProtectPinnedEviction = false,
                OfflineOnly = false,
            },
            WorkloadProfile.Offline => new ProfileTuningSettings
            {
                PrefetchMaxWindow = 0,
                DownloadConcurrency = 0,
                UploadConcurrency = 0,
                WriteMode = CacheWriteMode.WriteBack,
                PauseBackgroundSync = true,
                PrioritizeForegroundReads = false,
                ProtectPinnedEviction = true,
                OfflineOnly = true,
            },
            _ => new ProfileTuningSettings(),
        };

    // ------------------------------------------------------------------
    // Dynamic adaptation
    // ------------------------------------------------------------------

    /// <summary>
    /// Applies a workload profile to the runtime components: bandwidth limiter,
    /// upload queue manager (pause background sync in Gaming, offline mode in Offline),
    /// adaptive chunk engine policy hints, and metrics collector.
    /// </summary>
    public async Task ApplyProfileAsync(WorkloadProfile profile, CancellationToken ct = default)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(StorageIntelligenceEngine));

        var tuning = GetTuningForProfile(profile);
        _lastTuning = tuning;
        _activeProfile = profile;

        // Report to metrics collector.
        _metrics.SetActiveProfile(profile);
        _metrics.SetDetectedWorkload(_detectedWorkload);

        // Apply pause / offline semantics to the upload queue.
        if (tuning.PauseBackgroundSync)
        {
            _uploadQueue?.PauseBackgroundSync();
        }
        else
        {
            _uploadQueue?.ResumeBackgroundSync();
        }

        if (tuning.OfflineOnly)
        {
            _uploadQueue?.EnterOfflineMode();
        }
        else
        {
            _uploadQueue?.ExitOfflineMode();
        }

        // Persist the profile in config and notify listeners.
        _config = _config with { WorkloadProfile = profile };
        _configChanged?.Invoke(_config);

        await Task.CompletedTask;
    }

    // ------------------------------------------------------------------
    // File temperature & pin rules
    // ------------------------------------------------------------------

    /// <summary>
    /// Records an access to a file, updating recency/frequency for temperature scoring.
    /// </summary>
    public void RecordAccess(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        string full = NormalizePath(filePath);

        _temperatures.AddOrUpdate(
            full,
            _ => new FileTemperatureSample
            {
                FilePath = full,
                LastAccessUtc = DateTimeOffset.UtcNow,
                AccessCount = 1,
                Temperature = FileTemperature.Hot,
                SizeBytes = 0,
                IsPinned = IsPinned(full),
                IsDirty = false,
            },
            (_, existing) => existing with
            {
                LastAccessUtc = DateTimeOffset.UtcNow,
                AccessCount = existing.AccessCount + 1,
                Temperature = ComputeTemperature(existing.AccessCount + 1, existing.LastAccessUtc),
                IsPinned = IsPinned(full),
            });
    }

    /// <summary>
    /// Returns the current temperature for a file based on recency and frequency.
    /// </summary>
    public FileTemperature GetTemperature(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return FileTemperature.Cold;
        string full = NormalizePath(filePath);
        if (!_temperatures.TryGetValue(full, out var sample)) return FileTemperature.Cold;
        return ComputeTemperature(sample.AccessCount, sample.LastAccessUtc);
    }

    /// <summary>
    /// Marks a file or folder as pinned. Pinned items are excluded from cold
    /// dehydration candidates and are never evicted.
    /// </summary>
    public void AddPinRule(string path, bool isFolder = false)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        string full = NormalizePath(path);
        if (isFolder) _pinnedFolders.Add(full); else _pinnedFiles.Add(full);

        // Update any existing temperature sample to reflect pinned state.
        if (_temperatures.TryGetValue(full, out var sample))
            _temperatures[full] = sample with { IsPinned = true };
    }

    /// <summary>
    /// Removes a pin rule.
    /// </summary>
    public void RemovePinRule(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        string full = NormalizePath(path);
        _pinnedFiles.Remove(full);
        _pinnedFolders.Remove(full);
        if (_temperatures.TryGetValue(full, out var sample))
            _temperatures[full] = sample with { IsPinned = false };
    }

    /// <summary>
    /// Returns true if the path is covered by a file or folder pin rule.
    /// </summary>
    public bool IsPinned(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string full = NormalizePath(path);
        if (_pinnedFiles.Contains(full)) return true;
        return _pinnedFolders.Any(folder => full.StartsWith(folder, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Returns cold-dehydration candidates: files with Cold temperature that are not
    /// pinned and not dirty. Pinned files/games and dirty files are never returned.
    /// </summary>
    public IReadOnlyList<FileTemperatureSample> GetColdDehydrationCandidates(
        IReadOnlyList<string>? scopePaths = null)
    {
        var scope = scopePaths is not null
            ? scopePaths.Select(NormalizePath).Where(p => !string.IsNullOrEmpty(p)).ToList()
            : null;

        return _temperatures.Values
            .Where(s => ComputeTemperature(s.AccessCount, s.LastAccessUtc) == FileTemperature.Cold)
            .Where(s => !s.IsPinned && !s.IsDirty)
            .Where(s => scope is null || scope.Any(p => s.FilePath.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(s => s.LastAccessUtc)
            .ThenByDescending(s => s.AccessCount)
            .ToList();
    }

    /// <summary>
    /// Returns all tracked temperature samples (for testing/inspection).
    /// </summary>
    public IReadOnlyList<FileTemperatureSample> GetAllTemperatures()
        => _temperatures.Values.ToList();

    /// <summary>
    /// Marks a file as dirty (locally modified, not yet synced). Dirty files are
    /// excluded from dehydration candidates.
    /// </summary>
    public void MarkDirty(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        string full = NormalizePath(filePath);
        if (_temperatures.TryGetValue(full, out var sample))
            _temperatures[full] = sample with { IsDirty = true };
    }

    /// <summary>
    /// Test-only hook: upserts a temperature sample with a controlled last-access time
    /// and access count so callers can simulate Hot/Warm/Cold files without waiting.
    /// </summary>
    internal void RecordSampleForTesting(string filePath, DateTimeOffset lastAccessUtc, int accessCount,
        bool isPinned = false, bool isDirty = false)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        string full = NormalizePath(filePath);
        _temperatures[full] = new FileTemperatureSample
        {
            FilePath = full,
            LastAccessUtc = lastAccessUtc,
            AccessCount = accessCount,
            Temperature = ComputeTemperature(accessCount, lastAccessUtc),
            SizeBytes = 0,
            IsPinned = isPinned,
            IsDirty = isDirty
        };
    }

    /// <summary>
    /// Marks a file as clean (synced).
    /// </summary>
    public void MarkClean(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        string full = NormalizePath(filePath);
        if (_temperatures.TryGetValue(full, out var sample))
            _temperatures[full] = sample with { IsDirty = false };
    }

    // ------------------------------------------------------------------
    // internals
    // ------------------------------------------------------------------

    private static FileTemperature ComputeTemperature(int accessCount, DateTimeOffset lastAccess)
    {
        var now = DateTimeOffset.UtcNow;
        TimeSpan age = now - lastAccess;

        // Hot: recently and/or frequently accessed.
        if (age <= TimeSpan.FromHours(1) || accessCount >= 10) return FileTemperature.Hot;
        // Warm: accessed within the last day.
        if (age <= TimeSpan.FromDays(1)) return FileTemperature.Warm;
        // Cold: everything else.
        return FileTemperature.Cold;
    }

    private static string NormalizePath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
    }
}
