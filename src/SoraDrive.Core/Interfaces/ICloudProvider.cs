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

/// <summary>
/// Optional extension for providers that support server-side object-generation
/// preconditions (currently Google Cloud Storage). Kept as a separate interface
/// extending <see cref="ICloudProvider"/> so existing providers and mocks need
/// zero changes: callers feature-test with <c>is IGenerationAwareCloudProvider</c>.
/// </summary>
public interface IGenerationAwareCloudProvider : ICloudProvider
{
    /// <summary>
    /// Reads a byte range pinned to <paramref name="expectedGeneration"/> so a
    /// concurrent overwrite can never mix bytes from different object generations.
    /// A null <paramref name="expectedGeneration"/> reads the current generation.
    /// </summary>
    Task<byte[]> ReadRangeFromGenerationAsync(string fileId, long offset, int length, string? expectedGeneration, CancellationToken ct = default);

    /// <summary>
    /// Updates an existing object only if its current generation still equals
    /// <paramref name="expectedGeneration"/>, throwing
    /// <see cref="CloudPreconditionFailedException"/> (HTTP 412) otherwise.
    /// </summary>
    Task<CloudItem> UpdateWithGenerationAsync(string fileId, string fileName, Stream content, long totalLength, string? expectedGeneration, IReadOnlyDictionary<string, string>? appProperties = null, IProgress<long>? progress = null, CancellationToken ct = default);

    /// <summary>
    /// Deletes an object only if its current generation still equals
    /// <paramref name="expectedGeneration"/>, throwing
    /// <see cref="CloudPreconditionFailedException"/> (HTTP 412) otherwise.
    /// </summary>
    Task DeleteWithGenerationAsync(string fileId, string? expectedGeneration, CancellationToken ct = default);
}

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

    /// <summary>
    /// Backward-compatible default interface method overload supporting object-generation
    /// preconditions (<c>ifGenerationMatch</c> on GCS). Providers that do not track
    /// generations inherit the default forwarding implementation with zero breaking changes.
    /// </summary>
    Task<CloudItem> UploadResumableAsync(
        string parentFolderId,
        string fileName,
        Stream content,
        long totalLength,
        string? existingRemoteFileId,
        string? existingSessionUri,
        Action<ResumableUploadState>? onSessionUpdated,
        IReadOnlyDictionary<string, string>? appProperties,
        IProgress<long>? progress,
        string? expectedGeneration,
        CancellationToken ct = default)
        => UploadResumableAsync(
            parentFolderId,
            fileName,
            content,
            totalLength,
            existingRemoteFileId,
            existingSessionUri,
            onSessionUpdated,
            appProperties,
            progress,
            ct);
}

/// <summary>
/// Optional extension for providers that can listen for near-real-time remote
/// change notifications (e.g. GCS Pub/Sub pull subscription, Drive webhooks,
/// S3 SQS). Invoking <paramref name="onRemoteChange"/> wakes the orchestrator's
/// delta sync loop immediately via <c>RequestImmediateDeltaSync()</c>.
/// </summary>
public interface ICloudChangeNotifier : ICloudProvider
{
    Task ListenForChangesAsync(Action onRemoteChange, CancellationToken ct = default);
}
