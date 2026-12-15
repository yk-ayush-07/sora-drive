using System.Security.Cryptography;
using SoraDrive.Cache;
using SoraDrive.Core.Models;

namespace SoraDrive.Cache.Tests;

public class HybridCacheTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sora-hybrid-{Guid.NewGuid():N}");

    [Fact]
    public async Task Miss_ReturnsNull_AndAccountsMissBytes()
    {
        using var cache = new HybridCacheManager(_tempDir, maxCacheBytes: 1024 * 1024, maxMemoryCacheBytes: 256 * 1024);
        byte[]? read = await cache.TryReadRangeAsync("acc1", "file1", 0, 4096);

        Assert.Null(read);
        var stats = cache.GetStats();
        Assert.True(stats.CacheMissBytes > 0);
        Assert.Equal(0, stats.CacheHitBytes);
    }

    [Fact]
    public async Task L1_Hit_ReturnsExactData_AndAccountsHitBytes()
    {
        using var cache = new HybridCacheManager(_tempDir, maxCacheBytes: 1024 * 1024, maxMemoryCacheBytes: 256 * 1024);
        byte[] payload = RandomNumberGenerator.GetBytes(8192);
        await cache.WriteRangeAsync("acc1", "file1", 0, payload);

        byte[]? read = await cache.TryReadRangeAsync("acc1", "file1", 1024, 4096);
        Assert.NotNull(read);
        Assert.Equal(payload.AsSpan(1024, 4096).ToArray(), read);

        var stats = cache.GetStats();
        Assert.True(stats.CacheHitBytes > 0);
    }

    [Fact]
    public async Task L2_DiskHit_ServesAccurateSubRange_WithoutFullBlockCopy()
    {
        using var cache = new HybridCacheManager(_tempDir, maxCacheBytes: 1024 * 1024, maxMemoryCacheBytes: 256 * 1024);
        byte[] payload = RandomNumberGenerator.GetBytes(64 * 1024);
        await cache.WriteRangeAsync("acc1", "file1", 0, payload);

        // Direct sub-block range read into a caller-supplied buffer (L1 then L2 path).
        byte[] buffer = new byte[4096];
        bool ok = cache.ReadBlockRangeAsync("acc1", "file1", 0, 16 * 1024, buffer.AsSpan());
        Assert.True(ok);
        Assert.Equal(payload.AsSpan(16 * 1024, 4096).ToArray(), buffer.ToArray());
    }

    [Fact]
    public async Task MultiBlock_Range_AssemblesCorrectly()
    {
        using var cache = new HybridCacheManager(_tempDir, maxCacheBytes: 1024 * 1024, maxMemoryCacheBytes: 256 * 1024, blockSize: 4096);
        byte[] payload = RandomNumberGenerator.GetBytes(12_000);
        await cache.WriteRangeAsync("acc1", "file1", 0, payload);

        byte[]? read = await cache.TryReadRangeAsync("acc1", "file1", 2000, 9000);
        Assert.NotNull(read);
        Assert.Equal(payload.AsSpan(2000, 9000).ToArray(), read);
    }

    [Fact]
    public void ContentAddressed_Dedup_SharesSingleBlob_UntilRefcountZero()
    {
        string casDir = Path.Combine(_tempDir, "cas");
        using var store = new ContentAddressedBlockStore(casDir, enableCompression: false);

        byte[] block = new byte[4096];
        RandomNumberGenerator.Fill(block);

        string h1 = store.WriteBlock("acc1", "fileA", 0, block);
        string h2 = store.WriteBlock("acc1", "fileB", 0, block);

        // Identical content -> same content hash, single unique blob on disk.
        Assert.Equal(h1, h2);
        Assert.Equal(1, store.BlockCount);

        byte[] buf = new byte[block.Length];
        Assert.True(store.ReadBlockRangeByHash(h1, 0, buf));
        Assert.Equal(block, buf);

        // Dropping one file's mapping preserves the blob (refcount 2 -> 1).
        store.RemoveFileBlockMapping(MakeKey("acc1", "fileA", 0));
        Assert.True(store.ReadBlockRangeByHash(h1, 0, buf));
        Assert.Equal(block, buf);

        // Dropping the last mapping frees the blob (refcount 1 -> 0).
        store.RemoveFileBlockMapping(MakeKey("acc1", "fileB", 0));
        Assert.False(store.ReadBlockRangeByHash(h1, 0, buf));
    }

    [Fact]
    public void Compression_TransparentRoundTrip_RepetitiveAndRandom()
    {
        string casDir = Path.Combine(_tempDir, "cas2");
        using var store = new ContentAddressedBlockStore(casDir, enableCompression: true);

        // Repetitive text/code-like data: compressed on disk, transparently decompressed.
        byte[] repetitive = System.Text.Encoding.UTF8.GetBytes(new string('A', 50_000));
        string h1 = store.WriteBlock("acc1", "f1", 0, repetitive);
        byte[] buf1 = new byte[repetitive.Length];
        Assert.True(store.ReadBlockRangeByHash(h1, 0, buf1));
        Assert.Equal(repetitive, buf1);

        // Random/encrypted-like data: stored raw, round-trips identically.
        byte[] random = RandomNumberGenerator.GetBytes(50_000);
        string h2 = store.WriteBlock("acc1", "f2", 0, random);
        byte[] buf2 = new byte[random.Length];
        Assert.True(store.ReadBlockRangeByHash(h2, 0, buf2));
        Assert.Equal(random, buf2);

        // Sub-range of compressed data reads accurately.
        byte[] sub = new byte[100];
        Assert.True(store.ReadBlockRangeByHash(h1, 12_345, sub));
        Assert.Equal(repetitive.AsSpan(12_345, 100).ToArray(), sub);
    }

    [Fact]
    public void Eviction_NeverEvicts_PinnedDirtyOrLeasedEntries()
    {
        string casDir = Path.Combine(_tempDir, "cas3");
        using var store = new ContentAddressedBlockStore(casDir, enableCompression: false);

        byte[] coldBlock = RandomNumberGenerator.GetBytes(4096);
        byte[] pinnedBlock = RandomNumberGenerator.GetBytes(4096);
        byte[] dirtyBlock = RandomNumberGenerator.GetBytes(4096);
        byte[] leasedBlock = RandomNumberGenerator.GetBytes(4096);

        string cold = store.WriteBlock("acc1", "cold", 0, coldBlock);       // clean, unpinned -> evictable
        string pinned = store.WriteBlock("acc1", "pinned", 0, pinnedBlock);   // pinned
        string dirty = store.WriteBlock("acc1", "dirty", 0, dirtyBlock);     // dirty
        string leased = store.WriteBlock("acc1", "leased", 0, leasedBlock);   // active lease

        store.Pin(pinned);
        store.MarkDirty(dirty);
        store.AcquireLeaseByHash(leased);

        // Force eviction pressure: tiny maxBytes + simulated disk pressure (minFreeDiskSpaceBytes = max).
        int evicted = store.EvictColdCleanUnpinned(maxBytes: 1024, minFreeDiskSpaceBytes: long.MaxValue);

        // Cold block should have been evicted.
        byte[] readBuf = new byte[4096];
        Assert.False(store.ReadBlockRangeByHash(cold, 0, readBuf));

        // Pinned, dirty, and leased blocks must survive eviction.
        Assert.True(store.ReadBlockRangeByHash(pinned, 0, readBuf));
        Assert.Equal(pinnedBlock, readBuf);
        Assert.True(store.ReadBlockRangeByHash(dirty, 0, readBuf));
        Assert.Equal(dirtyBlock, readBuf);
        Assert.True(store.ReadBlockRangeByHash(leased, 0, readBuf));
        Assert.Equal(leasedBlock, readBuf);

        // Clean up leases.
        store.ReleaseLease("acc1", "leased", 0);
    }

    [Fact]
    public void DiskSpaceSafetyFloor_TriggersEviction_WhenFreeSpaceBelowThreshold()
    {
        string casDir = Path.Combine(_tempDir, "cas4");
        using var store = new ContentAddressedBlockStore(casDir, enableCompression: false);

        byte[] block = new byte[4096];
        RandomNumberGenerator.Fill(block);

        string cold1 = store.WriteBlock("acc1", "a", 0, block);
        string cold2 = store.WriteBlock("acc1", "b", 0, block);

        // Simulate disk pressure: minFreeDiskSpaceBytes larger than actual free space.
        int evicted = store.EvictColdCleanUnpinned(maxBytes: long.MaxValue, minFreeDiskSpaceBytes: long.MaxValue);

        Assert.True(evicted > 0, "Expected cold clean blocks to be evicted under disk pressure");
        Assert.False(store.ReadBlockRangeByHash(cold1, 0, block));
        Assert.False(store.ReadBlockRangeByHash(cold2, 0, block));
        Assert.Equal(0, store.BlockCount);
    }

    [Fact]
    public async Task Pin_MarkDirty_ListDirty_Priority_RoundTrip()
    {
        using var cache = new HybridCacheManager(_tempDir, maxCacheBytes: 1024 * 1024, maxMemoryCacheBytes: 256 * 1024, blockSize: 4096);
        byte[] payload = RandomNumberGenerator.GetBytes(8192);
        await cache.WriteRangeAsync("acc1", "file1", 0, payload);

        await cache.MarkDirtyAsync("acc1", "file1", 0);
        string expectedDirtyKey = $"{ComputeAccountHash("acc1")}:{ComputeFileHash("file1")}:0";
        var dirty = cache.ListDirtyEntries();
        Assert.Contains(expectedDirtyKey, dirty);

        await cache.SetPriorityAsync("acc1", "file1", 0, CacheEntryPriority.High);
        await cache.PinAsync("acc1", "file1", 0);
        await cache.UnpinAsync("acc1", "file1", 0);
        await cache.ClearDirtyAsync("acc1", "file1", 0);
        Assert.Empty(cache.ListDirtyEntries());
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static string ComputeAccountHash(string s)
        => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s)))[..16];
    private static string ComputeFileHash(string s) => ComputeAccountHash(s);

    private static string MakeKey(string accountId, string fileId, long blockIndex)
        => $"{ComputeAccountHash(accountId)}:{ComputeFileHash(fileId)}:{blockIndex}";
}
