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
    string? LastError);

public sealed record UploadTaskItem
{
    public required string TaskId { get; init; }
    public required string LocalFilePath { get; init; }
    public required string AccountId { get; init; }
    public required string TargetParentFolderId { get; init; }
    public string? TargetMountRelativeDir { get; init; }
    public string? ExistingRemoteFileId { get; init; }
    public required string FileName { get; init; }
    public bool Encrypt { get; init; }
    public bool DeleteSourceOnSuccess { get; init; }
    public long TotalBytes { get; set; }
    public long UploadedBytes { get; set; }
    public long ResumableCommittedBytes { get; set; }
    public string? ResumableSessionUri { get; set; }
    public string? ResumableFileSaltBase64 { get; set; }
    public string? SourceFingerprintSha256 { get; set; }
    public UploadState State { get; set; } = UploadState.Queued;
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
