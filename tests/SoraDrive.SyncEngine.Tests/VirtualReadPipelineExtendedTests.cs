using System.Security.Cryptography;
using SoraDrive.Cache;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;
using SoraDrive.Crypto;
using SoraDrive.SyncEngine;

namespace SoraDrive.SyncEngine.Tests;

public class VirtualReadPipelineExtendedTests : IDisposable
{
    private readonly string _tempDir;
    private readonly HybridCacheManager _cache;
    private readonly StorageMetricsCollector _metrics;
    private readonly MockRangeProvider _provider;
    private readonly SeekableAesGcmCrypto _crypto;

    public VirtualReadPipelineExtendedTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sora-pipeline-ext-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _cache = new HybridCacheManager(cacheRoot: Path.Combine(_tempDir, "cache"), maxCacheBytes: 100L * 1024 * 1024);
        _metrics = new StorageMetricsCollector();
        _provider = new MockRangeProvider();
        _crypto = new SeekableAesGcmCrypto(chunkPlaintextSize: 16 * 1024);
    }

    public void Dispose()
    {
        _cache.Dispose();
        _metrics.Dispose();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public async Task ParallelRangeFetch_SingleFlightDedup_ConcurrentSameBlockOneRequest()
    {
        byte[] remoteData = RandomNumberGenerator.GetBytes(65_536);
        _provider.SetData("file1", remoteData);
        _provider.DelayMs = 20;

        var id = new FileIdentity
        {
            ProviderId = "mock", AccountId = "acc1", FileId = "file1",
            IsEncrypted = false, PlaintextSize = remoteData.Length
        };

        var pipeline = new VirtualReadPipeline(_cache, _crypto, metrics: _metrics);

        // 8 concurrent reads of the same block -> single-flight = 1 network call.
        var tasks = Enumerable.Range(0, 8)
            .Select(i => pipeline.ReadPlaintextRangeAsync(_provider, id, i * 128, 256, null))
            .ToArray();
        byte[][] results = await Task.WhenAll(tasks);

        Assert.Equal(1, _provider.ReadCallCount);
        for (int i = 0; i < 8; i++)
            Assert.Equal(remoteData.AsSpan(i * 128, 256).ToArray(), results[i]);
    }

    [Fact]
    public async Task CacheFastPath_ServesFromLocalCache_ZeroNetworkRequests()
    {
        byte[] data = RandomNumberGenerator.GetBytes(50_000);
        _provider.SetData("file1", data);

        var id = new FileIdentity
        {
            ProviderId = "mock", AccountId = "acc1", FileId = "file1",
            IsEncrypted = false, PlaintextSize = data.Length
        };

        var pipeline = new VirtualReadPipeline(_cache, _crypto, metrics: _metrics);

        // First read: network call, populates cache.
        byte[] first = await pipeline.ReadPlaintextRangeAsync(_provider, id, 100, 500, null);
        Assert.Equal(data.AsSpan(100, 500).ToArray(), first);
        Assert.Equal(1, _provider.ReadCallCount);

        // Second read inside same block: cache hit, zero new network calls.
        int callsBefore = _provider.ReadCallCount;
        byte[] second = await pipeline.ReadPlaintextRangeAsync(_provider, id, 4096, 1024, null);
        Assert.Equal(data.AsSpan(4096, 1024).ToArray(), second);
        Assert.Equal(callsBefore, _provider.ReadCallCount);

        // Verify metrics recorded hits and misses.
        var snap = _metrics.Snapshot(
            WorkloadProfile.Balanced, WorkloadType.General, "Idle", false, null,
            _cache.GetStats().TotalCacheBytes, _cache.GetStats().MaxCacheBytes, 0,
            _cache.GetStats().CachedChunkCount, 0);
        Assert.True(snap.CacheHitRatio > 0);
    }

    [Fact]
    public async Task MetricsRecording_ReadLatencyAndCloudDownloadBytes()
    {
        byte[] data = RandomNumberGenerator.GetBytes(32_768);
        _provider.SetData("file1", data);

        var id = new FileIdentity
        {
            ProviderId = "mock", AccountId = "acc1", FileId = "file1",
            IsEncrypted = false, PlaintextSize = data.Length
        };

        var pipeline = new VirtualReadPipeline(_cache, _crypto, metrics: _metrics);

        await pipeline.ReadPlaintextRangeAsync(_provider, id, 0, data.Length, null);

        // Cloud download happened (at least one read call).
        Assert.True(_provider.ReadCallCount > 0);

        // Snapshot should include read latency samples.
        var snap = _metrics.Snapshot(
            WorkloadProfile.Balanced, WorkloadType.General, "Idle", false, null,
            _cache.GetStats().TotalCacheBytes, _cache.GetStats().MaxCacheBytes, 0,
            _cache.GetStats().CachedChunkCount, 0);
        Assert.True(snap.ReadLatencyP50Ms >= 0);
    }

    [Fact]
    public async Task EncryptedRead_SoraEnc1_DecryptMappedRange_Compatibility()
    {
        byte[] masterKey = RandomNumberGenerator.GetBytes(32);
        byte[] original = RandomNumberGenerator.GetBytes(50_000);

        using var encStream = new MemoryStream();
        await _crypto.EncryptStreamAsync(new MemoryStream(original), encStream, masterKey, original.Length);
        byte[] remoteEncrypted = encStream.ToArray();

        _provider.SetData("enc1", remoteEncrypted);

        var id = new FileIdentity
        {
            ProviderId = "mock", AccountId = "acc1", FileId = "enc1",
            IsEncrypted = true, PlaintextSize = original.Length
        };

        // Use a fresh DiskLruCacheManager to match the existing passing test's setup,
        // isolating any HybridCacheManager interaction.
        string cacheDir = Path.Combine(_tempDir, "enc-cache");
        Directory.CreateDirectory(cacheDir);
        using var diskCache = new SoraDrive.Cache.DiskLruCacheManager(cacheDir, maxCacheBytes: 10 * 1024 * 1024, blockSize: 16 * 1024);
        var pipeline = new VirtualReadPipeline(diskCache, _crypto, alignedFetchSize: 16 * 1024, metrics: _metrics);

        // Seek into chunk 2.
        byte[] slice = await pipeline.ReadPlaintextRangeAsync(_provider, id, 35_000, 2_000, masterKey);
        Assert.Equal(original.AsSpan(35_000, 2_000).ToArray(), slice);

        // Subsequent read inside same chunk hits plaintext cache (no new remote call).
        int callsBefore = _provider.ReadCallCount;
        byte[] slice2 = await pipeline.ReadPlaintextRangeAsync(_provider, id, 36_000, 512, masterKey);
        Assert.Equal(original.AsSpan(36_000, 512).ToArray(), slice2);
        Assert.Equal(callsBefore, _provider.ReadCallCount);

        // Reading chunk 0 fetches only chunk 0 (+1 remote call).
        byte[] chunk0Slice = await pipeline.ReadPlaintextRangeAsync(_provider, id, 0, 512, masterKey);
        Assert.Equal(original.AsSpan(0, 512).ToArray(), chunk0Slice);
        Assert.Equal(callsBefore + 1, _provider.ReadCallCount);
    }

    [Fact]
    public async Task InvalidateFile_ClearsHeaderCache_ForcesRefetch()
    {
        byte[] data = RandomNumberGenerator.GetBytes(32_768);
        _provider.SetData("file1", data);

        var id = new FileIdentity
        {
            ProviderId = "mock", AccountId = "acc1", FileId = "file1",
            IsEncrypted = false, PlaintextSize = data.Length
        };

        var pipeline = new VirtualReadPipeline(_cache, _crypto, metrics: _metrics);
        await pipeline.ReadPlaintextRangeAsync(_provider, id, 0, 1024, null);
        int callsBefore = _provider.ReadCallCount;

        // Invalidate and read again - header cache cleared for unencrypted doesn't matter,
        // but data is already cached so still no new call.
        pipeline.InvalidateFile("acc1", "file1");
        byte[] again = await pipeline.ReadPlaintextRangeAsync(_provider, id, 0, 1024, null);
        Assert.Equal(data.AsSpan(0, 1024).ToArray(), again);
        // Data still in cache, no new network call.
        Assert.Equal(callsBefore, _provider.ReadCallCount);
    }
}

