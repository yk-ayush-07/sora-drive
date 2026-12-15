namespace SoraDrive.Core.Models;

/// <summary>
/// Workload profile used by the storage intelligence engine to tune cache, chunking,
/// read-ahead, and sync behavior. Stored in SoraDriveConfig for persistence.
/// </summary>
public enum WorkloadProfile
{
    Balanced,
    Performance,
    Gaming,
    Creator,
    Developer,
    Offline
}

/// <summary>
/// Cache write mode. WriteThrough persists to cloud synchronously; WriteBack
/// acknowledges locally and flushes dirty data in the background.
/// </summary>
public enum CacheWriteMode
{
    WriteThrough,
    WriteBack
}

/// <summary>
/// Cache priority for a file/folder. Pinned items are never evicted.
/// </summary>
public enum CachePriority
{
    Low,
    Normal,
    High,
    Pinned
}

/// <summary>
/// Classified workload type detected from access patterns (sequential vs random,
/// gaming assets vs video editing vs large transfers, etc.).
/// </summary>
public enum WorkloadType
{
    General,
    Gaming,
    VideoEditing,
    SoftwareDevelopment,
    LargeTransfer,
    DataProcessing,
    Sequential,
    RandomAccess
}

/// <summary>
/// Adaptive chunk sizing policy. Small tier for metadata/random reads, medium for
/// general I/O, large for sequential streaming workloads.
/// </summary>
public sealed record AdaptiveChunkPolicy
{
    public long TierSmallBytes { get; init; } = 64 * 1024;           // 64 KiB
    public long TierMediumBytes { get; init; } = 512 * 1024;         // 512 KiB
    public long TierLargeBytes { get; init; } = 4 * 1024 * 1024;     // 4 MiB
    public long MinFreeDiskSpaceBytes { get; init; } = 2L * 1024 * 1024 * 1024; // 2 GiB
}

/// <summary>
/// Describes a single content-addressed chunk within a file. Tracks dirty/synced
/// state so write-back and crash recovery know what needs flushing.
/// </summary>
public sealed record ChunkDescriptor
{
    public required int ChunkIndex { get; init; }
    public required long Offset { get; init; }
    public required long Length { get; init; }
    public required string Sha256 { get; init; }      // lowercase hex content hash
    public bool IsDirty { get; init; }
    public bool IsSynced { get; init; }
    public long TierSizeBytes { get; init; }
}

/// <summary>
/// Manifest of all chunks for a single file. Persisted alongside metadata to support
/// crash-safe resume, incremental sync, and integrity verification.
/// </summary>
public sealed record FileChunkManifest
{
    public required string FileId { get; init; }
    public required string AccountId { get; init; }
    public required long PlaintextLength { get; init; }
    public required IReadOnlyList<ChunkDescriptor> Chunks { get; init; }
    public long TotalBytes { get; init; }
    public long ChunkedBytes { get; init; }
    public DateTimeOffset LastVerifiedUtc { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// A pinned game folder entry. Used by Gaming Mode to pin assets and pause background sync.
/// </summary>
public sealed record PinnedGameEntry
{
    public required string FolderPath { get; init; }
    public required string GameName { get; init; }
    public bool Enabled { get; init; } = true;
    public DateTimeOffset AddedUtc { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Readiness report for a pinned game: which assets are hydrated locally vs missing/corrupt.
/// </summary>
public sealed record GameReadinessReport
{
    public required string FolderPath { get; init; }
    public required string GameName { get; init; }
    public long TotalFiles { get; init; }
    public long TotalBytes { get; init; }
    public long HydratedFiles { get; init; }
    public long HydratedBytes { get; init; }
    public long MissingFiles { get; init; }
    public long CorruptFiles { get; init; }
    public bool IsReady => TotalFiles > 0 && HydratedFiles == TotalFiles && MissingFiles == 0 && CorruptFiles == 0;
    public DateTimeOffset LastVerifiedUtc { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Sync priority for upload/sync tasks. Foreground (user-initiated) tasks preempt
/// background sync; Background tasks yield when bandwidth or concurrency is constrained.
/// </summary>
public enum SyncPriority
{
    Foreground,
    Normal,
    Background
}

/// <summary>
/// Bandwidth throttling priority. Foreground operations bypass the token bucket
/// entirely; Normal and Background operations are throttled.
/// </summary>
public enum BandwidthPriority
{
    Foreground,
    Normal,
    Background
}

/// <summary>
/// Genuine measured telemetry snapshot. No fabricated values — every field reflects
/// real counters/latency samples collected at runtime.
/// </summary>
/// <summary>
/// Structured tuning settings returned by <see cref="StorageIntelligenceEngine.GetTuningForProfile"/>
/// for a user-selectable <see cref="WorkloadProfile"/>. Every field maps directly onto a
/// runtime behavior (chunk tier, prefetch window, concurrency, write mode, pause/protect flags).
/// </summary>
public sealed record ProfileTuningSettings
{
    /// <summary>Optional forced chunk tier size (bytes). null = use default tier selection.</summary>
    public long? ChunkTierOverride { get; init; }
    /// <summary>Maximum adaptive prefetch lookahead window in chunks.</summary>
    public int PrefetchMaxWindow { get; init; } = 4;
    /// <summary>Download concurrency cap.</summary>
    public int DownloadConcurrency { get; init; } = 4;
    /// <summary>Upload concurrency cap.</summary>
    public int UploadConcurrency { get; init; } = 4;
    /// <summary>Cache write mode for this profile.</summary>
    public CacheWriteMode WriteMode { get; init; } = CacheWriteMode.WriteBack;
    /// <summary>Pause background delta/upload sync while this profile is active.</summary>
    public bool PauseBackgroundSync { get; init; }
    /// <summary>Prioritize foreground reads over background prefetches.</summary>
    public bool PrioritizeForegroundReads { get; init; }
    /// <summary>Never evict pinned game/asset blocks under cache pressure.</summary>
    public bool ProtectPinnedEviction { get; init; }
    /// <summary>Offline-only mode: no network sync, queue everything locally.</summary>
    public bool OfflineOnly { get; init; }
}

/// <summary>
/// File temperature classification used by the storage intelligence engine for
/// pin/dehydration candidate selection.
/// </summary>
public enum FileTemperature
{
    Hot,
    Warm,
    Cold
}

/// <summary>
/// A file temperature sample: last access time, access count, and inferred temperature.
/// </summary>
public sealed record FileTemperatureSample
{
    public required string FilePath { get; init; }
    public DateTimeOffset LastAccessUtc { get; init; }
    public int AccessCount { get; init; }
    public FileTemperature Temperature { get; init; }
    public long SizeBytes { get; init; }
    public bool IsPinned { get; init; }
    public bool IsDirty { get; init; }
}

public sealed record PerformanceSnapshot
{
    public double CacheReadBytesPerSec { get; init; }
    public double CacheWriteBytesPerSec { get; init; }
    public double CloudDownloadBytesPerSec { get; init; }
    public double CloudUploadBytesPerSec { get; init; }
    public double CacheHitRatio { get; init; }
    public long CacheUsedBytes { get; init; }
    public long CacheCapacityBytes { get; init; }
    public long AvailableLocalDiskBytes { get; init; }
    public int CachedFileCount { get; init; }
    public int PinnedFolderCount { get; init; }
    public int ActiveTransfers { get; init; }
    public int PendingSyncOps { get; init; }
    public long PendingWriteBackBytes { get; init; }
    public double NetworkLatencyMs { get; init; }
    public double ReadLatencyP50Ms { get; init; }
    public double ReadLatencyP95Ms { get; init; }
    public double ReadLatencyP99Ms { get; init; }
    public double WriteLatencyP50Ms { get; init; }
    public double WriteLatencyP95Ms { get; init; }
    public double WriteLatencyP99Ms { get; init; }
    public WorkloadProfile ActiveProfile { get; init; } = WorkloadProfile.Balanced;
    public WorkloadType DetectedWorkload { get; init; } = WorkloadType.General;
    public string BackgroundSyncStatus { get; init; } = "Idle";
    public bool GamingModeActive { get; init; }
    public string? ActiveGameProcess { get; init; }
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;
}
