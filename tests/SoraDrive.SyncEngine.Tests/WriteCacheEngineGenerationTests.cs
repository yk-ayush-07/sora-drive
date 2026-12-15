using System.Security.Cryptography;
using System.Text.Json;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;
using SoraDrive.Cache;
using SoraDrive.SyncEngine;
using Xunit;

namespace SoraDrive.SyncEngine.Tests;

/// <summary>
/// Generation-precondition (HTTP 412) handling in <see cref="WriteCacheEngine"/>:
/// a <see cref="CloudPreconditionFailedException"/> from a generation-aware provider
/// must surface as <see cref="WriteSyncState.Conflict"/> — never a silent overwrite,
/// never a transient retry.
/// </summary>
public class WriteCacheEngineGenerationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly HybridCacheManager _cache;
    private readonly StorageMetricsCollector _metrics;
    private readonly GenerationAware412Provider _provider;

    public WriteCacheEngineGenerationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sora-write-gen-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _cache = new HybridCacheManager(cacheRoot: Path.Combine(_tempDir, "cache"), maxCacheBytes: 100L * 1024 * 1024);
        _metrics = new StorageMetricsCollector();
        _provider = new GenerationAware412Provider();
    }

    public void Dispose()
    {
        _cache.Dispose();
        _metrics.Dispose();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private WriteCacheEngine CreateEngine(CacheWriteMode mode = CacheWriteMode.WriteBack)
    {
        string journalPath = Path.Combine(_tempDir, $"journal-{Guid.NewGuid():N}.wal");
        var journal = new CrashSafeWriteAheadJournal<WriteJournalRecord>(
            journalPath, DeserializeRecord, SerializeRecord);
        return new WriteCacheEngine(id => _provider, _cache, journal, _metrics, mode);
    }

    private static byte[] SerializeRecord(WriteJournalRecord r)
        => JsonSerializer.SerializeToUtf8Bytes(r);

    private static WriteJournalRecord DeserializeRecord(byte[] bytes)
        => JsonSerializer.Deserialize<WriteJournalRecord>(bytes)!
           ?? throw new InvalidDataException("Bad record");

    [Fact]
    public async Task WriteBack_Flush_412FromGenerationPrecondition_ReturnsConflict()
    {
        using var engine = CreateEngine(CacheWriteMode.WriteBack);

        byte[] data = RandomNumberGenerator.GetBytes(10_000);
        var state = await engine.WriteAsync(
            "acc1", "gcs-file-1", "/remote/file1.bin", 0, data, blockIndex: 0,
            expectedGeneration: "1710000000000001");

        Assert.Equal(WriteSyncState.PendingLocalDirty, state);
        Assert.Equal(1, engine.PendingCount);

        // The mock's metadata still reports the expected generation, so the fast-path
        // pre-check passes and the conflict must come from the server-side 412 itself.
        var flushState = await engine.FlushFileAsync("acc1", "gcs-file-1");

        Assert.Equal(WriteSyncState.Conflict, flushState);
        Assert.Equal(1, _provider.UpdateWithGenerationCallCount); // No transient retry of a 412.
        Assert.Equal("1710000000000001", _provider.LastExpectedGeneration);
        Assert.Equal("gcs-file-1", _provider.LastFileId);
        Assert.Equal(0, _provider.PlainUploadCallCount); // Never silently overwrote via UploadAsync.
        Assert.Equal(0, engine.PendingCount); // Conflicted write is dropped, not left dirty.
    }

    [Fact]
    public async Task WriteThrough_412FromGenerationPrecondition_ReturnsConflict_NotFailed()
    {
        using var engine = CreateEngine(CacheWriteMode.WriteThrough);

        byte[] data = RandomNumberGenerator.GetBytes(10_000);
        var state = await engine.WriteAsync(
            "acc1", "gcs-file-1", "/remote/file1.bin", 0, data, blockIndex: 0,
            expectedGeneration: "1710000000000001");

        Assert.Equal(WriteSyncState.Conflict, state);
        Assert.Equal(1, _provider.UpdateWithGenerationCallCount);
        Assert.Equal(0, engine.PendingCount);
    }

    private sealed class GenerationAware412Provider : IGenerationAwareCloudProvider
    {
        public int UpdateWithGenerationCallCount { get; private set; }
        public int PlainUploadCallCount { get; private set; }
        public string? LastExpectedGeneration { get; private set; }
        public string? LastFileId { get; private set; }

        public string ProviderId => "gcs";
        public string AccountId => "acc1";
        public string DisplayName => "Mock GCS";

        public Task<bool> AuthenticateAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> IsAuthenticatedAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task RevokeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<CloudItem> GetRootAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<CloudItem>> ListFolderAsync(string folderId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CloudItem>>([]);
        public Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default)
            => Task.FromResult<CloudItem?>(new CloudItem
            {
                Id = fileId,
                Name = fileId,
                ParentId = "root",
                IsFolder = false,
                Size = 0,
                Generation = "1710000000000001", // Matches the expected generation: fast-path must not pre-empt the 412.
                CreatedTime = DateTimeOffset.UtcNow,
                ModifiedTime = DateTimeOffset.UtcNow
            });

        public Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default)
            => Task.FromResult(Array.Empty<byte>());

        public Task<byte[]> ReadRangeFromGenerationAsync(string fileId, long offset, int length, string? expectedGeneration, CancellationToken ct = default)
            => Task.FromResult(Array.Empty<byte>());

        public Task<CloudItem> UploadAsync(string parentFolderId, string fileName, Stream content, long totalLength,
            IReadOnlyDictionary<string, string>? appProperties = null, IProgress<long>? progress = null,
            CancellationToken ct = default)
        {
            PlainUploadCallCount++;
            return Task.FromResult(new CloudItem
            {
                Id = fileName,
                Name = fileName,
                ParentId = parentFolderId,
                IsFolder = false,
                Size = totalLength,
                Generation = "1710000000000009",
                CreatedTime = DateTimeOffset.UtcNow,
                ModifiedTime = DateTimeOffset.UtcNow
            });
        }

        public Task<CloudItem> UpdateWithGenerationAsync(string fileId, string fileName, Stream content, long totalLength,
            string? expectedGeneration,
            IReadOnlyDictionary<string, string>? appProperties = null, IProgress<long>? progress = null,
            CancellationToken ct = default)
        {
            UpdateWithGenerationCallCount++;
            LastFileId = fileId;
            LastExpectedGeneration = expectedGeneration;
            throw new CloudPreconditionFailedException(fileId, expectedGeneration);
        }

        public Task DeleteWithGenerationAsync(string fileId, string? expectedGeneration, CancellationToken ct = default)
            => throw new CloudPreconditionFailedException(fileId, expectedGeneration);

        public Task<CloudItem> CreateFolderAsync(string parentFolderId, string folderName, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task DeleteAsync(string fileId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudItem> MoveOrRenameAsync(string id, string? newParentId, string? newName, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<string?> CreateShareLinkAsync(string id, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudDeltaBatch?> GetDeltaChangesAsync(string? cursor, CancellationToken ct = default)
            => Task.FromResult<CloudDeltaBatch?>(null);
        public Task<CloudStorageQuota?> GetStorageQuotaAsync(CancellationToken ct = default)
            => Task.FromResult<CloudStorageQuota?>(null);
    }
}
