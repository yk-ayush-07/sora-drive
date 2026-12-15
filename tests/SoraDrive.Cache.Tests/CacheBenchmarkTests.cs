using System.Security.Cryptography;
using Xunit.Abstractions;
using SoraDrive.Cache;
using SoraDrive.Core;
using SoraDrive.Core.Models;

namespace SoraDrive.Cache.Tests;

public class CacheBenchmarkTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sora-bench-{Guid.NewGuid():N}");

    public CacheBenchmarkTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task Benchmark_ChunkingTiers_And_L1L2_Random4KiBReads()
    {
        // ---- Adaptive chunking tier selection overhead (should be negligible) ----
        var engine = new AdaptiveChunkEngine();
        long[] sizes = { 64 * 1024, 512 * 1024, 4L * 1024 * 1024, 100L * 1024 * 1024 };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 100_000; i++)
        {
            _ = engine.SelectTierSize(sizes[i % 4], WorkloadType.General, WorkloadProfile.Balanced);
        }
        sw.Stop();
        _output.WriteLine($"[CHUNK] 100k tier selections: {sw.ElapsedMilliseconds} ms");

        // ---- L1/L2 4 KiB random reads x1000 across 64 MiB (using 4 MiB cache blocks, same as Phase 1 baseline) ----
        const int blockSize = 4 * 1024 * 1024; // 4 MiB cache blocks (16 blocks for 64 MiB)
        const int readSize = 4 * 1024;         // 4 KiB random reads
        const int fileSize = 64 * 1024 * 1024; // 64 MiB
        const int iterations = 1000;
        byte[] fileData = RandomNumberGenerator.GetBytes(fileSize);

        using var cache = new HybridCacheManager(
            _tempDir,
            maxCacheBytes: 256L * 1024 * 1024,
            maxMemoryCacheBytes: 128L * 1024 * 1024,
            blockSize: blockSize,
            enableCompression: false);

        // Write whole file (populates L1 + L2).
        await cache.WriteRangeAsync("acc1", "bigfile", 0, fileData);

        var rng = new Random(42);
        long[] offsets = Enumerable.Range(0, iterations).Select(_ => (long)rng.Next(0, fileSize - readSize)).ToArray();

        // Warm L1: read all offsets once so L1 is hot.
        foreach (long o in offsets)
        {
            await cache.TryReadRangeAsync("acc1", "bigfile", o, readSize);
        }

        // L1 warm random 4 KiB reads x1000.
        sw.Restart();
        byte[][] l1Results = new byte[iterations][];
        for (int i = 0; i < iterations; i++)
        {
            l1Results[i] = await cache.TryReadRangeAsync("acc1", "bigfile", offsets[i], readSize) ?? Array.Empty<byte>();
        }
        sw.Stop();
        double l1Ms = sw.ElapsedMilliseconds;
        long l1TotalBytes = l1Results.Sum(r => r.Length);
        double l1MbpsReal = (l1TotalBytes / 1024.0 / 1024.0) / Math.Max(0.0001, sw.Elapsed.TotalSeconds);
        _output.WriteLine($"[L1] {iterations} x 4 KiB random reads (warm): {l1Ms:F1} ms ({l1Ms / iterations:F3} ms/read, {l1MbpsReal:F1} MB/s)");
        for (int i = 0; i < iterations; i++)
            Assert.Equal(fileData.AsSpan((int)offsets[i], readSize).ToArray(), l1Results[i]);

        // L2 disk cold: use a fresh cache with tiny L1 (< blockSize) so reads miss L1 and hit L2 disk via RandomAccess sub-range read.
        string coldDir = Path.Combine(_tempDir, "cold");
        using var coldCache = new HybridCacheManager(
            coldDir,
            maxCacheBytes: 256L * 1024 * 1024,
            maxMemoryCacheBytes: 1024 * 1024, // < 4 MiB block -> reads hit L2 disk directly
            blockSize: blockSize,
            enableCompression: false);
        await coldCache.WriteRangeAsync("acc1", "bigfile", 0, fileData);

        // Cold L2 random 4 KiB reads x1000.
        sw.Restart();
        byte[][] l2Results = new byte[iterations][];
        for (int i = 0; i < iterations; i++)
        {
            l2Results[i] = await coldCache.TryReadRangeAsync("acc1", "bigfile", offsets[i], readSize) ?? Array.Empty<byte>();
        }
        sw.Stop();
        double l2Ms = sw.ElapsedMilliseconds;
        long l2TotalBytes = l2Results.Sum(r => r.Length);
        double l2MbpsReal = (l2TotalBytes / 1024.0 / 1024.0) / Math.Max(0.0001, sw.Elapsed.TotalSeconds);
        _output.WriteLine($"[L2] {iterations} x 4 KiB random reads (cold L1, disk L2): {l2Ms:F1} ms ({l2Ms / iterations:F3} ms/read, {l2MbpsReal:F1} MB/s)");
        for (int i = 0; i < iterations; i++)
            Assert.Equal(fileData.AsSpan((int)offsets[i], readSize).ToArray(), l2Results[i]);

        // Phase 1 baseline (from docs/PHASE1_AUDIT_AND_PLAN.md): DiskLruCache random 4 KiB x1000 = 2534 ms (~2.5 ms/read).
        _output.WriteLine("[BASELINE] Phase 1 DiskLruCache random 4 KiB x1000: 2534 ms (~2.5 ms/read)");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
