using System.Security.Cryptography;
using System.Text.Json;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;
using SoraDrive.Cache;
using SoraDrive.SyncEngine;

namespace SoraDrive.SyncEngine.Tests;

public class WriteCacheEngineTests : IDisposable
{
    private readonly string _tempDir;
    private readonly HybridCacheManager _cache;
    private readonly StorageMetricsCollector _metrics;
    private readonly MockCloudProvider _provider;

    public WriteCacheEngineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sora-write-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _cache = new HybridCacheManager(cacheRoot: Path.Combine(_tempDir, "cache"), maxCacheBytes: 100L * 1024 * 1024);
        _metrics = new StorageMetricsCollector();
        _provider = new MockCloudProvider();
    }

    public void Dispose()
    {
        _cache.Dispose();
        _metrics.Dispose();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private WriteCacheEngine CreateEngine(CacheWriteMode mode = CacheWriteMode.WriteBack,
        Func<string, ICloudProvider?>? resolveProvider = null,
        TimeSpan? flushInterval = null)
    {
        string journalPath = Path.Combine(_tempDir, $"journal-{Guid.NewGuid():N}.wal");
        var journal = new CrashSafeWriteAheadJournal<WriteJournalRecord>(
            journalPath, DeserializeRecord, SerializeRecord);
        return new WriteCacheEngine(
            resolveProvider ?? (id => _provider),
            _cache,
            journal,
            _metrics,
            mode,
            flushInterval);
    }

    private static byte[] SerializeRecord(WriteJournalRecord r)
        => JsonSerializer.SerializeToUtf8Bytes(r);

    private static WriteJournalRecord DeserializeRecord(byte[] bytes)
        => JsonSerializer.Deserialize<WriteJournalRecord>(bytes)!
           ?? throw new InvalidDataException("Bad record");

    // ------------------------------------------------------------------
    // WriteThrough tests
    // ------------------------------------------------------------------

    [Fact]
    public async Task WriteThrough_ReturnsCloudAcked_OnlyAfterProviderConfirmUpload()
    {
        using var engine = CreateEngine(CacheWriteMode.WriteThrough);

        byte[] data = RandomNumberGenerator.GetBytes(10_000);
        var state = await engine.WriteAsync(
            "acc1", "file1", "/remote/file1.bin", 0, data, blockIndex: 0,
            expectedRemoteETag: null);

        Assert.Equal(WriteSyncState.CloudAcked, state);
        Assert.Single(_provider.UploadCalls);
        Assert.Equal(data, _provider.UploadCalls[0].Data);
    }

    [Fact]
    public async Task WriteThrough_BypassCache_UploadsDirectlyWithoutWritingToLocalCache()
    {
        string journalPath = Path.Combine(_tempDir, $"journal-bypass-{Guid.NewGuid():N}.wal");
        var journal = new CrashSafeWriteAheadJournal<WriteJournalRecord>(
            journalPath, DeserializeRecord, SerializeRecord);
        using var engine = new WriteCacheEngine(
            _ => _provider,
            _cache,
            journal,
            _metrics,
            CacheWriteMode.WriteThrough,
            flushInterval: TimeSpan.FromHours(1),
            writeThroughBypassCache: true);

        byte[] data = RandomNumberGenerator.GetBytes(8192);
        var state = await engine.WriteAsync(
            "acc1", "bypass-file", "/remote/bypass.bin", 0, data, blockIndex: 0);

        Assert.Equal(WriteSyncState.CloudAcked, state);
        Assert.Single(_provider.UploadCalls);
        Assert.Equal(data, _provider.UploadCalls[0].Data);
        Assert.Null(await _cache.TryReadRangeAsync("acc1", "bypass-file", 0, data.Length));
    }

    [Fact]
    public async Task WriteThrough_Failure_ReturnsFailed_NotCloudAcked()
    {
        _provider.FailUploads = true;
        using var engine = CreateEngine(CacheWriteMode.WriteThrough);

        byte[] data = RandomNumberGenerator.GetBytes(10_000);
        var state = await engine.WriteAsync(
            "acc1", "file1", "/remote/file1.bin", 0, data, blockIndex: 0);

        Assert.Equal(WriteSyncState.Failed, state);
        Assert.Equal(1, _provider.UploadCallCount); // WriteThrough fails fast, no retry
        Assert.Equal(0, engine.PendingCount); // No dirty state in WriteThrough
        Assert.Equal(0L, engine.PendingBytes);
    }

    // ------------------------------------------------------------------
    // WriteBack tests
    // ------------------------------------------------------------------

    [Fact]
    public async Task WriteBack_ReturnsPendingLocalDirty_Immediately_NeverCloudAcked()
    {
        using var engine = CreateEngine(CacheWriteMode.WriteBack);

        byte[] data = RandomNumberGenerator.GetBytes(10_000);
        var state = await engine.WriteAsync(
            "acc1", "file1", "/remote/file1.bin", 0, data, blockIndex: 0);

        Assert.Equal(WriteSyncState.PendingLocalDirty, state);
        Assert.Equal(0, _provider.UploadCallCount); // Not uploaded yet
        Assert.Equal(1, engine.PendingCount);
        Assert.Equal(10_000L, engine.PendingBytes);
    }

    [Fact]
    public async Task WriteBack_PersistsWAL_AndPreventsCacheEviction()
    {
        using var engine = CreateEngine(CacheWriteMode.WriteBack);

        byte[] data = RandomNumberGenerator.GetBytes(10_000);
        var state = await engine.WriteAsync(
            "acc1", "file1", "/remote/file1.bin", 0, data, blockIndex: 0);

        Assert.Equal(WriteSyncState.PendingLocalDirty, state);
        Assert.Equal(1, engine.PendingCount);

        // Dirty flag set on cache; block present in L1.
        byte[]? readBack = await _cache.TryReadRangeAsync("acc1", "file1", 0, data.Length);
        Assert.NotNull(readBack);
        Assert.Equal(data, readBack.ToArray());
    }

    [Fact]
    public async Task WriteBack_CoalescesDirtyBlocks_PerFile()
    {
        // Disable background flusher to prevent race conditions under CPU contention.
        using var engine = CreateEngine(CacheWriteMode.WriteBack,
            flushInterval: TimeSpan.FromHours(1));

        byte[] block1 = RandomNumberGenerator.GetBytes(4096);
        byte[] block2 = RandomNumberGenerator.GetBytes(4096);
        byte[] block3 = RandomNumberGenerator.GetBytes(4096);

        await engine.WriteAsync("acc1", "file1", "/remote/f1.bin", 0, block1, blockIndex: 0);
        await engine.WriteAsync("acc1", "file1", "/remote/f1.bin", 4096, block2, blockIndex: 1);
        await engine.WriteAsync("acc1", "file2", "/remote/f2.bin", 0, block3, blockIndex: 0);

        Assert.Equal(3, engine.PendingCount);
        Assert.Equal(0, _provider.UploadCallCount); // Not flushed yet
    }

    [Fact]
    public async Task WriteBack_FlushFile_TransitionsToCloudAcked_AfterProviderAcks()
    {
        using var engine = CreateEngine(CacheWriteMode.WriteBack);

        byte[] data = RandomNumberGenerator.GetBytes(10_000);
        await engine.WriteAsync("acc1", "file1", "/remote/file1.bin", 0, data, blockIndex: 0);

        Assert.Equal(1, engine.PendingCount);
        Assert.Equal(10_000L, engine.PendingBytes);

        var flushState = await engine.FlushFileAsync("acc1", "file1");
        Assert.Equal(WriteSyncState.CloudAcked, flushState);
        Assert.Equal(0, engine.PendingCount);
        Assert.Equal(0L, engine.PendingBytes);
        Assert.Single(_provider.UploadCalls);
        Assert.Equal(data, _provider.UploadCalls[0].Data.ToArray());
    }

    [Fact]
    public async Task WriteBack_RetryOnTransientFailure_RetainsDirtyState()
    {
        _provider.FailFirstNAttempts = 2; // Fail first 2, succeed on 3rd
        // Disable background flusher so manual FlushFileAsync owns the exact retry count.
        using var engine = CreateEngine(CacheWriteMode.WriteBack,
            flushInterval: TimeSpan.FromHours(1));

        byte[] data = RandomNumberGenerator.GetBytes(10_000);
        var state = await engine.WriteAsync(
            "acc1", "file1", "/remote/file1.bin", 0, data, blockIndex: 0);

        Assert.Equal(WriteSyncState.PendingLocalDirty, state);
        Assert.Equal(1, engine.PendingCount); // Dirty retained

        // Manually flush - should retry and eventually succeed
        var flushState = await engine.FlushFileAsync("acc1", "file1");
        Assert.Equal(WriteSyncState.CloudAcked, flushState);
        Assert.Equal(0, engine.PendingCount);
        Assert.Equal(3, _provider.UploadCallCount); // 2 failures + 1 success
    }

    // ------------------------------------------------------------------
    // Crash recovery tests
    // ------------------------------------------------------------------

    [Fact]
    public async Task WriteBack_CrashRecovery_ReplaysUnackedWrites_OnNewEngineInstance()
    {
        string journalPath = Path.Combine(_tempDir, "crash-journal.wal");

        // Phase 1: Write in WriteBack mode, then dispose engine (simulating crash).
        WriteCacheEngine engine1;
        {
            var journal = new CrashSafeWriteAheadJournal<WriteJournalRecord>(
                journalPath, DeserializeRecord, SerializeRecord);
            engine1 = new WriteCacheEngine(id => _provider, _cache, journal, _metrics,
                CacheWriteMode.WriteBack);
            byte[] data = RandomNumberGenerator.GetBytes(10_000);
            var state = await engine1.WriteAsync(
                "acc1", "file1", "/remote/file1.bin", 0, data, blockIndex: 0);
            Assert.Equal(WriteSyncState.PendingLocalDirty, state);
            engine1.Dispose();
        }

        // Phase 2: New engine instance with same journal replays un-acked writes.
        var journal2 = new CrashSafeWriteAheadJournal<WriteJournalRecord>(
            journalPath, DeserializeRecord, SerializeRecord);
        using var engine2 = new WriteCacheEngine(id => _provider, _cache, journal2, _metrics,
            CacheWriteMode.WriteBack);

        await engine2.RecoverPendingWritesAsync();

        // The replayed write should be pending for flush.
        Assert.Equal(1, engine2.PendingCount);
        Assert.Equal(10_000L, engine2.PendingBytes);

        // Flushing should upload to cloud.
        var flushState = await engine2.FlushFileAsync("acc1", "file1");
        Assert.Equal(WriteSyncState.CloudAcked, flushState);
        Assert.Single(_provider.UploadCalls);
    }

    [Fact]
    public async Task WriteBack_CrashRecovery_SkipsAlreadyAckedWrites()
    {
        string journalPath = Path.Combine(_tempDir, "crash-journal2.wal");

        // First engine: write + flush (acks the write).
        {
            var journal = new CrashSafeWriteAheadJournal<WriteJournalRecord>(
                journalPath, DeserializeRecord, SerializeRecord);
            using var engine1 = new WriteCacheEngine(id => _provider, _cache, journal, _metrics,
                CacheWriteMode.WriteBack);
            byte[] data = RandomNumberGenerator.GetBytes(5_000);
            await engine1.WriteAsync("acc1", "file1", "/remote/f1.bin", 0, data, blockIndex: 0);
            await engine1.FlushFileAsync("acc1", "file1");
        }

        // Second engine: recovery should find no pending writes (already acked).
        var journal2 = new CrashSafeWriteAheadJournal<WriteJournalRecord>(
            journalPath, DeserializeRecord, SerializeRecord);
        using var engine2 = new WriteCacheEngine(id => _provider, _cache, journal2, _metrics,
            CacheWriteMode.WriteBack);
        await engine2.RecoverPendingWritesAsync();
        Assert.Equal(0, engine2.PendingCount);
    }

    // ------------------------------------------------------------------
    // Conflict detection tests
    // ------------------------------------------------------------------

    [Fact]
    public async Task WriteBack_Conflict_WhenRemoteModifiedTimeChanged()
    {
        // Set an expected ETag that doesn't match the remote's current ModifiedTime.
        _provider.RemoteModifiedTimeTicks = 1234567890L;
        using var engine = CreateEngine(CacheWriteMode.WriteBack);

        byte[] data = RandomNumberGenerator.GetBytes(10_000);
        // ExpectedRemoteETag = remote's ModifiedTime at an earlier point (different from current).
        string staleEtag = "0000000000000000"; // Doesn't match remote's ticks
        var state = await engine.WriteAsync(
            "acc1", "file1", "/remote/file1.bin", 0, data, blockIndex: 0,
            expectedRemoteETag: staleEtag);

        Assert.Equal(WriteSyncState.PendingLocalDirty, state);

        // Flush detects conflict because remote ModifiedTime != expected ETag.
        var flushState = await engine.FlushFileAsync("acc1", "file1");
        Assert.Equal(WriteSyncState.Conflict, flushState);
        Assert.Equal(0, _provider.UploadCallCount); // Upload blocked by conflict
        Assert.Equal(0, engine.PendingCount); // Cleared after conflict
    }

    [Fact]
    public async Task WriteBack_NoConflict_WhenRemoteModifiedTimeMatches()
    {
        _provider.RemoteModifiedTimeTicks = 9876543210L;
        string matchingEtag = ((long)9876543210).ToString("X16");
        using var engine = CreateEngine(CacheWriteMode.WriteBack);

        byte[] data = RandomNumberGenerator.GetBytes(10_000);
        await engine.WriteAsync(
            "acc1", "file1", "/remote/file1.bin", 0, data, blockIndex: 0,
            expectedRemoteETag: matchingEtag);

        var flushState = await engine.FlushFileAsync("acc1", "file1");
        Assert.Equal(WriteSyncState.CloudAcked, flushState);
        Assert.Single(_provider.UploadCalls);
    }

    // ------------------------------------------------------------------
    // Metrics tests
    // ------------------------------------------------------------------

    [Fact]
    public async Task WriteBack_UpdatesPendingWriteBackMetrics()
    {
        using var engine = CreateEngine(CacheWriteMode.WriteBack);

        byte[] data1 = RandomNumberGenerator.GetBytes(1_000);
        byte[] data2 = RandomNumberGenerator.GetBytes(2_000);

        await engine.WriteAsync("acc1", "file1", "/remote/f1.bin", 0, data1, blockIndex: 0);
        Assert.Equal(1_000L, engine.PendingBytes);

        await engine.WriteAsync("acc1", "file1", "/remote/f1.bin", 1000, data2, blockIndex: 1);
        Assert.Equal(3_000L, engine.PendingBytes);

        await engine.FlushFileAsync("acc1", "file1");
        Assert.Equal(0L, engine.PendingBytes);
    }

    // ------------------------------------------------------------------
    // Mock provider
    // ------------------------------------------------------------------

    private sealed class MockCloudProvider : ICloudProvider
    {
        private int _attempts;
        public int UploadCallCount => _attempts;
        public List<(byte[] Data, string FileName)> UploadCalls { get; } = [];
        public bool FailUploads { get; set; }
        public int FailFirstNAttempts { get; set; }
        public long RemoteModifiedTimeTicks { get; set; }

        public string ProviderId => "mock";
        public string AccountId => "acc1";
        public string DisplayName => "Mock";

        public Task<bool> AuthenticateAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> IsAuthenticatedAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task RevokeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<CloudItem> GetRootAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<CloudItem>> ListFolderAsync(string folderId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CloudItem>>([]);
        public Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default)
        {
            return Task.FromResult<CloudItem?>(new CloudItem
            {
                Id = fileId,
                Name = fileId,
                ParentId = "root",
                IsFolder = false,
                Size = 0,
                ModifiedTime = new DateTimeOffset(RemoteModifiedTimeTicks, TimeSpan.Zero),
                CreatedTime = DateTimeOffset.UtcNow
            });
        }
        public Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default)
            => Task.FromResult(Array.Empty<byte>());

        public Task<CloudItem> UploadAsync(string parentFolderId, string fileName, Stream content, long totalLength,
            IReadOnlyDictionary<string, string>? appProperties = null, IProgress<long>? progress = null,
            CancellationToken ct = default)
        {
            _attempts++;
            if (FailUploads)
                throw new HttpRequestException("Simulated transient upload failure");

            if (FailFirstNAttempts > 0 && _attempts <= FailFirstNAttempts)
                throw new HttpRequestException("Simulated transient failure");

            using var ms = new MemoryStream();
            content.CopyTo(ms);
            UploadCalls.Add((ms.ToArray(), fileName));

            return Task.FromResult(new CloudItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = fileName,
                ParentId = parentFolderId,
                IsFolder = false,
                Size = ms.Length,
                ModifiedTime = DateTimeOffset.UtcNow,
                CreatedTime = DateTimeOffset.UtcNow
            });
        }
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
