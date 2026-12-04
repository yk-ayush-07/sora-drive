using System.Security.Cryptography;
using SoraDrive.Cache;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using SoraDrive.Crypto;
using SoraDrive.SyncEngine;

namespace SoraDrive.SyncEngine.Tests;

public class VirtualReadPipelineTests : IDisposable
{
    private readonly string _cacheDir = Path.Combine(Path.GetTempPath(), $"sora-pipe-{Guid.NewGuid():N}");

    [Fact]
    public async Task PlaintextRead_AlignsFetchToBlockAndServesSubsequentReadsFromCache()
    {
        byte[] remoteData = RandomNumberGenerator.GetBytes(100_000);
        var provider = new MockRangeCloudProvider("file1", remoteData);
        using var cache = new DiskLruCacheManager(_cacheDir, maxCacheBytes: 10 * 1024 * 1024, blockSize: 16 * 1024);
        var crypto = new SeekableAesGcmCrypto();
        var pipeline = new VirtualReadPipeline(cache, crypto, alignedFetchSize: 16 * 1024);

        var id = new FileIdentity
        {
            ProviderId = "mock",
            AccountId = "acc1",
            FileId = "file1",
            IsEncrypted = false,
            PlaintextSize = remoteData.Length
        };

        // First read triggers 1 aligned fetch [0..16384)
        byte[] first = await pipeline.ReadPlaintextRangeAsync(provider, id, 100, 500, null);
        Assert.Equal(remoteData.AsSpan(100, 500).ToArray(), first);
        Assert.Equal(1, provider.RangeCallCount);

        // Second read inside same 16 KiB block hits disk cache with 0 remote calls
        byte[] second = await pipeline.ReadPlaintextRangeAsync(provider, id, 4096, 1024, null);
        Assert.Equal(remoteData.AsSpan(4096, 1024).ToArray(), second);
        Assert.Equal(1, provider.RangeCallCount);
    }

    [Fact]
    public async Task EncryptedRead_FetchesOnlyRelevantChunksAndDecryptsByteRange()
    {
        var crypto = new SeekableAesGcmCrypto(chunkPlaintextSize: 16 * 1024);
        byte[] masterKey = RandomNumberGenerator.GetBytes(32);
        byte[] original = RandomNumberGenerator.GetBytes(50_000); // 4 encrypted chunks

        using var encStream = new MemoryStream();
        await crypto.EncryptStreamAsync(new MemoryStream(original), encStream, masterKey, original.Length);
        byte[] remoteEncrypted = encStream.ToArray();

        var provider = new MockRangeCloudProvider("enc1", remoteEncrypted);
        using var cache = new DiskLruCacheManager(_cacheDir, maxCacheBytes: 10 * 1024 * 1024, blockSize: 16 * 1024);
        var pipeline = new VirtualReadPipeline(cache, crypto, alignedFetchSize: 16 * 1024);

        var id = new FileIdentity
        {
            ProviderId = "mock",
            AccountId = "acc1",
            FileId = "enc1",
            IsEncrypted = true,
            PlaintextSize = original.Length
        };

        // Seek directly into chunk 2 (offset 35,000, length 2,000)
        byte[] slice = await pipeline.ReadPlaintextRangeAsync(provider, id, 35_000, 2_000, masterKey);
        Assert.Equal(original.AsSpan(35_000, 2_000).ToArray(), slice);

        // Verify we downloaded far less than the whole 50KB encrypted file (header 64B + 1 chunk ~16.4KB)
        Assert.True(provider.TotalBytesDownloaded < 20_000);

        // Subsequent read inside chunk 2 hits plaintext cache (no new remote calls)
        int callsBefore = provider.RangeCallCount;
        byte[] slice2 = await pipeline.ReadPlaintextRangeAsync(provider, id, 36_000, 512, masterKey);
        Assert.Equal(original.AsSpan(36_000, 512).ToArray(), slice2);
        Assert.Equal(callsBefore, provider.RangeCallCount);

        // Reading chunk 0 fetches only chunk 0 (header stays cached -> +1 remote call, not +2)
        byte[] chunk0Slice = await pipeline.ReadPlaintextRangeAsync(provider, id, 0, 512, masterKey);
        Assert.Equal(original.AsSpan(0, 512).ToArray(), chunk0Slice);
        Assert.Equal(callsBefore + 1, provider.RangeCallCount);
    }

    [Fact]
    public async Task PlaintextRead_SingleFlightCoalescesConcurrentSameBlockReads()
    {
        byte[] remoteData = RandomNumberGenerator.GetBytes(32_768);
        var provider = new MockRangeCloudProvider("sf1", remoteData, delayMs: 40);
        using var cache = new DiskLruCacheManager(_cacheDir, maxCacheBytes: 10 * 1024 * 1024, blockSize: 16 * 1024);
        var pipeline = new VirtualReadPipeline(cache, new SeekableAesGcmCrypto(), alignedFetchSize: 16 * 1024);

        var id = new FileIdentity
        {
            ProviderId = "mock",
            AccountId = "acc1",
            FileId = "sf1",
            IsEncrypted = false,
            PlaintextSize = remoteData.Length
        };

        var tasks = Enumerable.Range(0, 8)
            .Select(i => pipeline.ReadPlaintextRangeAsync(provider, id, i * 128, 256, null))
            .ToArray();
        byte[][] results = await Task.WhenAll(tasks);

        Assert.Equal(1, provider.RangeCallCount);
        for (int i = 0; i < 8; i++)
            Assert.Equal(remoteData.AsSpan(i * 128, 256).ToArray(), results[i]);
    }

    public void Dispose()
    {
        if (Directory.Exists(_cacheDir))
            Directory.Delete(_cacheDir, recursive: true);
    }

    private sealed class MockRangeCloudProvider(string fileId, byte[] backingBytes, int delayMs = 0) : ICloudProvider
    {
        private int _rangeCallCount;
        private long _totalBytesDownloaded;
        public int RangeCallCount => Volatile.Read(ref _rangeCallCount);
        public long TotalBytesDownloaded => Interlocked.Read(ref _totalBytesDownloaded);

        public string ProviderId => "mock";
        public string AccountId => "acc1";
        public string DisplayName => "Mock";

        public Task<bool> AuthenticateAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> IsAuthenticatedAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task RevokeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<CloudItem> GetRootAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<CloudItem>> ListFolderAsync(string folderId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudItem?> GetMetadataAsync(string id, CancellationToken ct = default) => throw new NotImplementedException();

        public async Task<byte[]> ReadRangeAsync(string id, long offset, int length, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _rangeCallCount);
            if (delayMs > 0) await Task.Delay(delayMs, ct);
            if (id != fileId || offset >= backingBytes.Length) return [];
            int len = (int)Math.Min(length, backingBytes.Length - offset);
            Interlocked.Add(ref _totalBytesDownloaded, len);
            return backingBytes.AsSpan((int)offset, len).ToArray();
        }

        public Task<CloudItem> UploadAsync(string parentFolderId, string fileName, Stream content, long totalLength, IReadOnlyDictionary<string, string>? appProperties = null, IProgress<long>? progress = null, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<CloudItem> CreateFolderAsync(string parentFolderId, string folderName, CancellationToken ct = default) => throw new NotImplementedException();
        public Task DeleteAsync(string id, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudItem> MoveOrRenameAsync(string id, string? newParentId, string? newName, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<string?> CreateShareLinkAsync(string id, CancellationToken ct = default) => throw new NotImplementedException();
    }
}
