using SoraDrive.Core.Models;

namespace SoraDrive.Core.Interfaces;

public interface ICloudProvider
{
    string ProviderId { get; }
    string AccountId { get; }
    string DisplayName { get; }

    Task<bool> AuthenticateAsync(CancellationToken ct = default);
    Task<bool> IsAuthenticatedAsync(CancellationToken ct = default);
    Task RevokeAsync(CancellationToken ct = default);

    Task<CloudItem> GetRootAsync(CancellationToken ct = default);
    Task<IReadOnlyList<CloudItem>> ListFolderAsync(string folderId, CancellationToken ct = default);
    Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default);

    /// <summary>
    /// Reads an exact byte range [offset, offset + length - 1] from the remote file.
    /// </summary>
    Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default);

    Task<CloudItem> UploadAsync(
        string parentFolderId,
        string fileName,
        Stream content,
        long totalLength,
        IReadOnlyDictionary<string, string>? appProperties = null,
        IProgress<long>? progress = null,
        CancellationToken ct = default);

    Task<CloudItem> UpdateFileAsync(
        string fileId,
        string fileName,
        Stream content,
        long totalLength,
        IReadOnlyDictionary<string, string>? appProperties = null,
        IProgress<long>? progress = null,
        CancellationToken ct = default)
        => UploadAsync("root", fileName, content, totalLength, appProperties, progress, ct);

    Task<CloudItem> CreateFolderAsync(string parentFolderId, string folderName, CancellationToken ct = default);
    Task DeleteAsync(string fileId, CancellationToken ct = default);
    Task<CloudItem> MoveOrRenameAsync(string fileId, string? newParentId, string? newName, CancellationToken ct = default);
    Task<string?> CreateShareLinkAsync(string fileId, CancellationToken ct = default);

    Task<CloudDeltaBatch?> GetDeltaChangesAsync(string? cursor, CancellationToken ct = default)
        => Task.FromResult<CloudDeltaBatch?>(null);

    Task<CloudStorageQuota?> GetStorageQuotaAsync(CancellationToken ct = default)
        => Task.FromResult<CloudStorageQuota?>(null);
}

public sealed record ResumableUploadState(
    string SessionUri,
    long CommittedBytes);

public interface IResumableCloudProvider : ICloudProvider
{
    Task<CloudItem> UploadResumableAsync(
        string parentFolderId,
        string fileName,
        Stream content,
        long totalLength,
        string? existingRemoteFileId,
        string? existingSessionUri,
        Action<ResumableUploadState>? onSessionUpdated,
        IReadOnlyDictionary<string, string>? appProperties = null,
        IProgress<long>? progress = null,
        CancellationToken ct = default);
}
