namespace SoraDrive.Core.Models;

public sealed record CloudAccountConfig
{
    public required string AccountId { get; init; }
    public required string ProviderId { get; init; } = "google-drive";
    public required string DisplayName { get; init; }
    public string? Email { get; init; }
    public string? ClientId { get; init; }
    public string? ClientSecret { get; init; }
    public string? SftpHost { get; init; }
    public int SftpPort { get; init; } = 22;
    public string? SftpUsername { get; init; }
    public string? SftpPrivateKeyPath { get; init; }
    public string? SftpRemoteBasePath { get; init; }
    public string? S3Endpoint { get; init; }
    public string? S3Bucket { get; init; }
    public string? S3Region { get; init; }
    public string? S3AccessKeyId { get; init; }
    public string? GcsBucket { get; init; }
    public string? GcsPrefix { get; init; }
    /// <summary>Google Cloud Project ID (informational, stored for UI display). </summary>
    public string? GcsProjectId { get; init; }
    /// <summary>External service-account JSON key file path (never embedded in the repo/installer).</summary>
    public string? GcsCredentialsPath { get; init; }
    /// <summary>Optional GCS Pub/Sub pull subscription (<c>projects/&lt;project&gt;/subscriptions/&lt;sub&gt;</c>) for push-triggered delta sync.</summary>
    public string? GcsPubSubSubscription { get; init; }
    public string? SyncRootSubfolder { get; init; }
    public string? DeltaCursor { get; set; }
    public bool EncryptUploadsByDefault { get; init; } = true;
    public bool EncryptFolderNames { get; init; } = false;
}

public sealed record SoraDriveConfig
{
    public string SyncRootPath { get; init; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "SoraDrive");

    public long MaxCacheBytes { get; init; } = 2L * 1024 * 1024 * 1024; // 2 GB default
    public int ReadAheadBytes { get; init; } = 4 * 1024 * 1024; // 4 MiB aligned read-ahead
    public bool EncryptionEnabled { get; init; } = true;
    public bool IsSyncPaused { get; init; }
    public bool EnableVideoBackdrop { get; init; } = true;
    public string? VirtualDriveLetter { get; init; }
    public string? UpdateManifestUrl { get; init; }
    public List<CloudAccountConfig> Accounts { get; init; } = [];

    // --- Story 1 extensions (all backward-compatible with sensible defaults) ---

    public WorkloadProfile WorkloadProfile { get; init; } = WorkloadProfile.Balanced;
    public CacheWriteMode WriteMode { get; init; } = CacheWriteMode.WriteBack;
    public bool EncryptCacheAtRest { get; init; } = true;
    public bool EnableCacheCompression { get; init; } = true;
    public long MaxMemoryCacheBytes { get; init; } = 256L * 1024 * 1024; // 256 MiB
    public int MaxUploadBandwidthKbps { get; init; } = 0; // 0 = unlimited
    public int MaxDownloadBandwidthKbps { get; init; } = 0; // 0 = unlimited
    public List<string> PinnedPaths { get; init; } = [];
    public List<PinnedGameEntry> PinnedGames { get; init; } = [];
    public bool EnableAutoGameDetection { get; init; } = true;
    public long ChunkSizeTierSmallBytes { get; init; } = 64 * 1024;           // 64 KiB
    public long ChunkSizeTierMediumBytes { get; init; } = 512 * 1024;         // 512 KiB
    public long ChunkSizeTierLargeBytes { get; init; } = 4L * 1024 * 1024;    // 4 MiB
    public long MinFreeDiskSpaceBytes { get; init; } = 2L * 1024 * 1024 * 1024; // 2 GiB safety floor
    public int GcsResumableMaxChunkBytes { get; init; } = 8 * 1024 * 1024;      // 8 MiB (must be a multiple of 256 KiB)
    public int DeltaPollIntervalSeconds { get; init; } = 45;                    // Idle delta poll ceiling (seconds)

    // --- Rust engine migration (Phase 4, opt-in, backward-compatible) ---

    /// <summary>
    /// When <see langword="true"/> and a <c>sora-engine.exe</c> sidecar is found next to the
    /// app (or under <c>rust/target/release</c> in a dev tree), the orchestrator starts it and
    /// mirrors workload-profile / game-pin / sync-gate calls to it over the named-pipe IPC.
    /// When <see langword="false"/> (default) or the sidecar is absent/unhealthy, the
    /// in-process .NET engine is used exactly as before. Absent in older config files.
    /// </summary>
    public bool UseRustEngine { get; init; } = false;
}

public sealed record CacheStats(
    long TotalCacheBytes,
    long MaxCacheBytes,
    int CachedChunkCount,
    int TrackedFileCount,
    long CacheHitBytes,
    long CacheMissBytes);

public sealed record SyncStatusSnapshot(
    bool IsConnected,
    bool IsPaused,
    long SpaceSavedBytes,
    int TotalFiles,
    long CacheUsedBytes,
    long CacheMaxBytes,
    int ActiveUploads,
    IReadOnlyList<string> RecentFiles,
    string? LastError)
{
    // Story 4: network/bandwidth/background-sync telemetry.
    public string BackgroundSyncStatus { get; init; } = "Idle";
    public int ActiveTransfers { get; init; }
    public int PendingSyncOps { get; init; }
    public double NetworkLatencyMs { get; init; }
}

public sealed record UploadTaskItem
{
    public required string TaskId { get; init; }
    public required string LocalFilePath { get; init; }
    public required string AccountId { get; init; }
    public required string TargetParentFolderId { get; init; }
    public string? TargetMountRelativeDir { get; init; }
    public string? ExistingRemoteFileId { get; init; }
    public string? ExpectedGeneration { get; set; }
    public required string FileName { get; init; }
    public bool Encrypt { get; init; }
    public bool DeleteSourceOnSuccess { get; init; }
    public long TotalBytes { get; set; }
    public long UploadedBytes { get; set; }
    public long ResumableCommittedBytes { get; set; }
    public string? ResumableSessionUri { get; set; }
    public string? ResumableFileSaltBase64 { get; set; }
    public string? SourceFingerprintSha256 { get; set; }
    public DateTimeOffset? SourceLastWriteUtc { get; set; }
    public UploadState State { get; set; } = UploadState.Queued;
    public SyncPriority SyncPriority { get; init; } = SyncPriority.Normal;
    public string? ErrorMessage { get; set; }
}

public enum UploadState
{
    Queued,
    Uploading,
    Paused,
    Completed,
    Failed,
    Cancelled
}
