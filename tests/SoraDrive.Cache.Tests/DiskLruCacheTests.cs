using System.Security.Cryptography;
using SoraDrive.Cache;

namespace SoraDrive.Cache.Tests;

public class DiskLruCacheTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sora-cache-{Guid.NewGuid():N}");

    [Fact]
    public async Task WriteAndReadRange_AcrossMultipleBlocks_HitsCache()
    {
        using var cache = new DiskLruCacheManager(_tempDir, maxCacheBytes: 1024 * 1024, blockSize: 4096);
        byte[] payload = RandomNumberGenerator.GetBytes(10_000);

        await cache.WriteRangeAsync("acc1", "file1", 0, payload);
        byte[]? read = await cache.TryReadRangeAsync("acc1", "file1", 3000, 4500);

        Assert.NotNull(read);
        Assert.Equal(payload.AsSpan(3000, 4500).ToArray(), read);
    }

    [Fact]
    public async Task EvictIfNeeded_RespectsMaxCacheBytes()
    {
        // Cap at 8 KB with 4 KB blocks => at most 2 blocks retained
        using var cache = new DiskLruCacheManager(_tempDir, maxCacheBytes: 8192, blockSize: 4096);

        await cache.WriteRangeAsync("acc1", "fileA", 0, new byte[4096]);
        await Task.Delay(15);
        await cache.WriteRangeAsync("acc1", "fileB", 0, new byte[4096]);
        await Task.Delay(15);
        await cache.WriteRangeAsync("acc1", "fileC", 0, new byte[4096]);

        var stats = cache.GetStats();
        Assert.True(stats.TotalCacheBytes <= 8192);
        Assert.Equal(2, stats.CachedChunkCount);

        // Oldest block (fileA) should have been evicted
        Assert.Null(await cache.TryReadRangeAsync("acc1", "fileA", 0, 100));
        Assert.NotNull(await cache.TryReadRangeAsync("acc1", "fileC", 0, 100));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
