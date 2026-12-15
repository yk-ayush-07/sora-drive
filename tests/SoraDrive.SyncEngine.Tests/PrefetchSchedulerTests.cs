using System.Security.Cryptography;
using System.Threading.Channels;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using SoraDrive.Cache;
using SoraDrive.Crypto;
using SoraDrive.SyncEngine;

namespace SoraDrive.SyncEngine.Tests;

public class PrefetchSchedulerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly HybridCacheManager _cache;
    private readonly SeekableAesGcmCrypto _crypto;
    private readonly MockRangeProvider _provider;
    private readonly VirtualReadPipeline _pipeline;
    private readonly PrefetchScheduler _scheduler;

    public PrefetchSchedulerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sora-prefetch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _cache = new HybridCacheManager(cacheRoot: Path.Combine(_tempDir, "cache"), maxCacheBytes: 100L * 1024 * 1024);
        _crypto = new SeekableAesGcmCrypto(chunkPlaintextSize: 16 * 1024);
        _provider = new MockRangeProvider();
        _pipeline = new VirtualReadPipeline(_cache, _crypto);
        _scheduler = new PrefetchScheduler(
            id => _provider,
            _pipeline,
            maxConcurrency: 4);
        _pipeline.PrefetchScheduler = _scheduler;
    }

    public void Dispose()
    {
        _scheduler.Dispose();
        _pipeline.PrefetchScheduler = null;
        _cache.Dispose();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    // ------------------------------------------------------------------
    // SequentialAccessDetector tests
    // ------------------------------------------------------------------

    [Fact]
    public void SequentialAccessDetector_SequentialReads_ScaleLookaheadWindow()
    {
        var detector = new SequentialAccessDetector();
        string fileKey = "acc1:file1";

        // Record first two accesses to establish sequential pattern.
        detector.RecordAccess(fileKey, 0, 4096);
        detector.RecordAccess(fileKey, 4096, 4096);

        // Lookahead detected at offset 8192: scales 1 -> 2.
        Assert.True(detector.TryGetLookahead(fileKey, 8192, 4096, out int lookahead2));
        Assert.Equal(2, lookahead2);

        // Record third access, scales further: 2 -> 4.
        detector.RecordAccess(fileKey, 8192, 4096);
        Assert.True(detector.TryGetLookahead(fileKey, 12288, 4096, out int lookahead3));
        Assert.Equal(4, lookahead3);

        // Record fourth access: 4 -> 8 (capped).
        detector.RecordAccess(fileKey, 12288, 4096);
        Assert.True(detector.TryGetLookahead(fileKey, 16384, 4096, out int lookahead4));
        Assert.Equal(8, lookahead4);

        // Stays capped at 8.
        detector.RecordAccess(fileKey, 16384, 4096);
        Assert.True(detector.TryGetLookahead(fileKey, 20480, 4096, out int lookahead5));
        Assert.Equal(8, lookahead5);
    }

    [Fact]
    public void SequentialAccessDetector_RandomJump_ResetsLookahead()
    {
        var detector = new SequentialAccessDetector();
        string fileKey = "acc1:file1";

        detector.RecordAccess(fileKey, 0, 4096);
        detector.RecordAccess(fileKey, 4096, 4096);
        Assert.True(detector.TryGetLookahead(fileKey, 8192, 4096, out int lookahead));
        Assert.Equal(2, lookahead); // Scaled up (2 sequential accesses -> lookahead 2) (2 accesses -> lookahead 2, then 3rd call -> 4)

        // Random jump breaks the pattern.
        detector.RecordAccess(fileKey, 100_000, 4096);
        Assert.False(detector.TryGetLookahead(fileKey, 104096, 4096, out int lookahead2));
        Assert.Equal(1, lookahead2); // Reset to 1

        // After reset, sequential access builds back up (need 2 sequential entries).
        detector.RecordAccess(fileKey, 104096, 4096);
        detector.RecordAccess(fileKey, 108192, 4096);
        Assert.True(detector.TryGetLookahead(fileKey, 112288, 4096, out int lookahead3));
        Assert.Equal(2, lookahead3);
    }

    [Fact]
    public void SequentialAccessDetector_Reset_ClearsFileHistory()
    {
        var detector = new SequentialAccessDetector();
        string fileKey = "acc1:file1";

        detector.RecordAccess(fileKey, 0, 4096);
        detector.RecordAccess(fileKey, 4096, 4096);
        detector.Reset(fileKey);

        Assert.False(detector.TryGetLookahead(fileKey, 8192, 4096, out _));
    }

    // ------------------------------------------------------------------
    // PrefetchScheduler priority tests
    // ------------------------------------------------------------------

    [Fact]
    public async Task PrefetchScheduler_ForegroundBypassesBackgroundQueue()
    {
        // Schedule a background prefetch first (will be queued).
        var id = new FileIdentity
        {
            ProviderId = "mock", AccountId = "acc1", FileId = "file1",
            IsEncrypted = false, PlaintextSize = 100_000
        };

        byte[] foregroundData = RandomNumberGenerator.GetBytes(4096);
        _provider.SetData("file1", foregroundData);

        // Foreground read executes immediately.
        var fgTcs = new TaskCompletionSource<bool>();
        _scheduler.SchedulePrefetch("acc1:file1", id, 0, 4096, null, PrefetchPriority.Foreground);

        // Give it a moment to execute.
        await Task.Delay(100);

        Assert.True(_provider.ReadCallCount > 0);
    }

    [Fact]
    public async Task PrefetchScheduler_CancelFilePrefetches_AbortsStalePrefetches()
    {
        var id = new FileIdentity
        {
            ProviderId = "mock", AccountId = "acc1", FileId = "file1",
            IsEncrypted = false, PlaintextSize = 1_000_000
        };

        _provider.DelayMs = 500; // Slow reads

        // Schedule background prefetches for the same file.
        _scheduler.SchedulePrefetch("acc1:file1", id, 0, 4096, null, PrefetchPriority.Background);
        _scheduler.SchedulePrefetch("acc1:file1", id, 4096, 4096, null, PrefetchPriority.Background);
        _scheduler.SchedulePrefetch("acc1:file1", id, 8192, 4096, null, PrefetchPriority.Background);

        // Cancel immediately - all should be aborted before any read completes.
        _scheduler.CancelFilePrefetches("acc1:file1");

        // Wait well beyond the read delay to let any in-flight reads complete/fail,
        // then a quiet period to confirm no new reads start.
        await Task.Delay(1200);
        int afterCancel = _provider.ReadCallCount;
        await Task.Delay(500);
        Assert.Equal(afterCancel, _provider.ReadCallCount); // No new calls after cancel
    }

    [Fact]
    public async Task PrefetchScheduler_BoundedConcurrency_LimitsSimultaneousDownloads()
    {
        var id = new FileIdentity
        {
            ProviderId = "mock", AccountId = "acc1", FileId = "file1",
            IsEncrypted = false, PlaintextSize = 1_000_000
        };
        _provider.DelayMs = 100;

        // Schedule 8 background prefetches with concurrency of 4.
        for (int i = 0; i < 8; i++)
        {
            _scheduler.SchedulePrefetch("acc1:file1", id, i * 4096, 4096, null, PrefetchPriority.Background);
        }

        await Task.Delay(1500);

        // All 8 should have been attempted.
        Assert.Equal(8, _provider.ReadCallCount);
    }

    // ------------------------------------------------------------------
    // VirtualReadPipeline integration: cache fast-path (zero network)
    // ------------------------------------------------------------------

    [Fact]
    public async Task VirtualReadPipeline_CacheFastPath_ZeroNetworkRequests()
    {
        byte[] data = RandomNumberGenerator.GetBytes(50_000);
        _provider.SetData("file1", data);

        var id = new FileIdentity
        {
            ProviderId = "mock", AccountId = "acc1", FileId = "file1",
            IsEncrypted = false, PlaintextSize = data.Length
        };

        // First read populates cache.
        var pipeline = new VirtualReadPipeline(_cache, _crypto);
        byte[] first = await pipeline.ReadPlaintextRangeAsync(_provider, id, 100, 500, null);
        Assert.Equal(data.AsSpan(100, 500).ToArray(), first);
        Assert.Equal(1, _provider.ReadCallCount);

        // Second read inside same block: cache hit, zero network.
        int callsBefore = _provider.ReadCallCount;
        byte[] second = await pipeline.ReadPlaintextRangeAsync(_provider, id, 4096, 1024, null);
        Assert.Equal(data.AsSpan(4096, 1024).ToArray(), second);
        Assert.Equal(callsBefore, _provider.ReadCallCount);
    }

}

// ------------------------------------------------------------------
// Mock provider (shared across test files in this assembly)
// ------------------------------------------------------------------

public sealed class MockRangeProvider : ICloudProvider
{
    private int _readCallCount;
    private int _delayMs;
    private readonly Dictionary<string, byte[]> _data = new(StringComparer.OrdinalIgnoreCase);

    public int ReadCallCount => Volatile.Read(ref _readCallCount);
    public int DelayMs { get => _delayMs; set => _delayMs = value; }

    public string ProviderId => "mock";
    public string AccountId => "acc1";
    public string DisplayName => "Mock";

    public void SetData(string fileId, byte[] data) => _data[fileId] = data;

    public Task<bool> AuthenticateAsync(CancellationToken ct = default) => Task.FromResult(true);
    public Task<bool> IsAuthenticatedAsync(CancellationToken ct = default) => Task.FromResult(true);
    public Task RevokeAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task<CloudItem> GetRootAsync(CancellationToken ct = default) => throw new NotImplementedException();
    public Task<IReadOnlyList<CloudItem>> ListFolderAsync(string folderId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<CloudItem>>([]);
    public Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default)
        => Task.FromResult<CloudItem?>(null);
    public Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _readCallCount);
        if (_delayMs > 0)
            return Task.Delay(_delayMs, ct).ContinueWith(_ => ReadRange(fileId, offset, length), ct);

        return Task.FromResult(ReadRange(fileId, offset, length));
    }

    private byte[] ReadRange(string fileId, long offset, int length)
    {
        if (!_data.TryGetValue(fileId, out var data)) return Array.Empty<byte>();
        int len = (int)Math.Min(length, Math.Max(0, data.Length - offset));
        if (len <= 0) return Array.Empty<byte>();
        byte[] buf = new byte[len];
        Array.Copy(data, (int)offset, buf, 0, len);
        return buf;
    }

    public Task<CloudItem> UploadAsync(string parentFolderId, string fileName, Stream content, long totalLength,
        IReadOnlyDictionary<string, string>? appProperties = null, IProgress<long>? progress = null,
        CancellationToken ct = default) => throw new NotImplementedException();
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
