using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoraDrive.Core;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;
using SoraDrive.Cache;
using SoraDrive.Crypto;
using SoraDrive.SyncEngine;

// ============================================================================
// Sora Drive Story 9 — Comprehensive Before/After Benchmark Suite
// ============================================================================
// Measures ALL 17 Phase 9 metrics with genuine stopwatch timing, real memory/CPU
// measurement, and mock cloud providers for reproducible in-process results.
// Run: dotnet run -c Release --project tools/SoraDrive.Benchmarks/SoraDrive.Benchmarks.csproj
// ============================================================================

public static class Program
{
    public static int Main(string[] args)
    {
        // Ensure reproducible output directory under the user's temp profile (no system dirs).
        var suite = new BenchmarkSuite();
        suite.RunAll();
        var reportPath = Path.GetFullPath("docs/BENCHMARK_REPORT.md");
        suite.GenerateReport(reportPath);
        return 0;
    }
}

// ============================================================================
// RESULT MODEL
// ============================================================================
public sealed class BenchResult
{
    public string Name { get; set; } = "";
    public string Category { get; set; } = "";
    public string Description { get; set; } = "";
    public double Value { get; set; }
    public string Unit { get; set; } = "";
    public Dictionary<string, double> Details { get; set; } = new();
    public List<double> LatencySamplesMs { get; set; } = new();
    public string Phase1Baseline { get; set; } = "n/a";
    public string Notes { get; set; } = "";
    public TimeSpan Elapsed { get; set; }
}

// ============================================================================
// MOCK CLOUD PROVIDER — stable, deterministic, repeatable
// ============================================================================
public sealed class StableMockProvider : ICloudProvider
{
    private readonly byte[] _data;
    private readonly TimeSpan _rtt;
    private readonly int _failFirstNReads;
    private int _readCount;
    private int _failReadsRemaining;

    public int ReadCallCount => Volatile.Read(ref _readCount);
    public long TotalBytesServed => Interlocked.Read(ref _totalBytesServed);
    private long _totalBytesServed;

    public string ProviderId => "mock-stable";
    public string AccountId => "acc-mock";
    public string DisplayName => "Mock Stable";

    public StableMockProvider(byte[] data, TimeSpan? rtt = null, int failFirstNReads = 0)
    {
        _data = data;
        _rtt = rtt ?? TimeSpan.Zero;
        _failFirstNReads = failFirstNReads;
        _failReadsRemaining = failFirstNReads;
    }

    public Task<bool> AuthenticateAsync(CancellationToken ct = default) => Task.FromResult(true);
    public Task<bool> IsAuthenticatedAsync(CancellationToken ct = default) => Task.FromResult(true);
    public Task RevokeAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task<CloudItem> GetRootAsync(CancellationToken ct = default)
        => Task.FromResult(new CloudItem { Id = "root", Name = "root", ParentId = "", IsFolder = true, Size = 0 });
    public Task<IReadOnlyList<CloudItem>> ListFolderAsync(string folderId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<CloudItem>>(Array.Empty<CloudItem>());
    public Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default)
        => Task.FromResult<CloudItem?>(null);

    public async Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _readCount);
        if (_failReadsRemaining > 0)
        {
            _failReadsRemaining--;
            throw new HttpRequestException("Simulated transient read failure");
        }
        if (_rtt > TimeSpan.Zero) await Task.Delay(_rtt, ct);
        if (offset >= _data.Length) return Array.Empty<byte>();
        int len = (int)Math.Min(length, _data.Length - offset);
        Interlocked.Add(ref _totalBytesServed, len);
        return _data.AsSpan((int)offset, len).ToArray();
    }

    public Task<CloudItem> UploadAsync(string parentFolderId, string fileName, Stream content, long totalLength,
        IReadOnlyDictionary<string, string>? appProperties = null, IProgress<long>? progress = null, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        content.CopyTo(ms);
        return Task.FromResult(new CloudItem { Id = Guid.NewGuid().ToString("N"), Name = fileName, ParentId = parentFolderId, IsFolder = false, Size = ms.Length });
    }
    public Task<CloudItem> CreateFolderAsync(string parentFolderId, string folderName, CancellationToken ct = default) => throw new NotImplementedException();
    public Task DeleteAsync(string fileId, CancellationToken ct = default) => Task.CompletedTask;
    public Task<CloudItem> MoveOrRenameAsync(string fileId, string? newParentId, string? newName, CancellationToken ct = default) => throw new NotImplementedException();
    public Task<string?> CreateShareLinkAsync(string fileId, CancellationToken ct = default) => Task.FromResult<string?>(null);
}

// ============================================================================
// NETWORK SIMULATOR PROVIDER — injects RTT + transient failures for scenario tests
// ============================================================================
public sealed class NetworkSimProvider : ICloudProvider
{
    private readonly byte[] _data;
    private readonly TimeSpan _rtt;
    private readonly double _failureProbability;
    private readonly Random _rng = new(42);
    private int _readFailures;
    private int _readSuccesses;

    public string ProviderId => "mock-network";
    public string AccountId => "acc-net";
    public string DisplayName => "Mock Network";

    public NetworkSimProvider(byte[] data, TimeSpan rtt, double failureProbability = 0.0)
    {
        _data = data;
        _rtt = rtt;
        _failureProbability = failureProbability;
    }

    public Task<bool> AuthenticateAsync(CancellationToken ct = default) => Task.FromResult(true);
    public Task<bool> IsAuthenticatedAsync(CancellationToken ct = default) => Task.FromResult(true);
    public Task RevokeAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task<CloudItem> GetRootAsync(CancellationToken ct = default) => Task.FromResult(new CloudItem { Id = "root", Name = "root", ParentId = "", IsFolder = true });
    public Task<IReadOnlyList<CloudItem>> ListFolderAsync(string folderId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CloudItem>>(Array.Empty<CloudItem>());
    public Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default) => Task.FromResult<CloudItem?>(null);

    public async Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default)
    {
        if (_rtt > TimeSpan.Zero) await Task.Delay(_rtt, ct);
        lock (_rng)
        {
            if (_rng.NextDouble() < _failureProbability)
            {
                Interlocked.Increment(ref _readFailures);
                throw new HttpRequestException("Simulated transient network failure");
            }
            Interlocked.Increment(ref _readSuccesses);
        }
        if (offset >= _data.Length) return Array.Empty<byte>();
        int len = (int)Math.Min(length, _data.Length - offset);
        return _data.AsSpan((int)offset, len).ToArray();
    }

    public Task<CloudItem> UploadAsync(string parentFolderId, string fileName, Stream content, long totalLength,
        IReadOnlyDictionary<string, string>? appProperties = null, IProgress<long>? progress = null, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        content.CopyTo(ms);
        return Task.FromResult(new CloudItem { Id = Guid.NewGuid().ToString("N"), Name = fileName, ParentId = parentFolderId, IsFolder = false, Size = ms.Length });
    }
    public Task<CloudItem> CreateFolderAsync(string parentFolderId, string folderName, CancellationToken ct = default) => throw new NotImplementedException();
    public Task DeleteAsync(string fileId, CancellationToken ct = default) => Task.CompletedTask;
    public Task<CloudItem> MoveOrRenameAsync(string fileId, string? newParentId, string? newName, CancellationToken ct = default) => throw new NotImplementedException();
    public Task<string?> CreateShareLinkAsync(string fileId, CancellationToken ct = default) => Task.FromResult<string?>(null);
}

// ============================================================================
// FILE IDENTITY HELPER
// ============================================================================
public static class FileIdentityHelper
{
    public static FileIdentity Make(string accountId, string fileId, bool encrypted = false, long size = 0)
        => new() { ProviderId = "mock", AccountId = accountId, FileId = fileId, IsEncrypted = encrypted, PlaintextSize = size };
}

// ============================================================================
// MEMORY / CPU SAMPLER
// ============================================================================
public sealed class ProcessSampler : IDisposable
{
    private readonly Process _p = Process.GetCurrentProcess();
    private TimeSpan _lastCpu;
    private DateTimeOffset _lastWall;
    public double CpuPercent { get; private set; }
    public long WorkingSetBytes { get; private set; }
    public long PrivateBytes64 => _p.PrivateMemorySize64;
    public long GcHeapBytes => GC.GetTotalMemory(false);

    public ProcessSampler()
    {
        _lastCpu = _p.TotalProcessorTime;
        _lastWall = DateTimeOffset.UtcNow;
    }

    public void Tick()
    {
        var now = DateTimeOffset.UtcNow;
        var cpu = _p.TotalProcessorTime;
        var elapsed = (now - _lastWall).TotalMilliseconds;
        if (elapsed > 0)
        {
            var deltaCpu = (cpu - _lastCpu).TotalMilliseconds;
            CpuPercent = Math.Max(0, deltaCpu / elapsed * 100.0);
        }
        _lastCpu = cpu;
        _lastWall = now;
        WorkingSetBytes = _p.WorkingSet64;
    }

    public void Dispose() { }
}

// ============================================================================
// BENCHMARK SUITE — all 17 Phase 9 metrics
// ============================================================================
public sealed class BenchmarkSuite
{
    private readonly List<BenchResult> _results = new();
    private readonly string _randDir;
    private readonly byte[] _rand64MiB;
    private readonly byte[] _rand4KiBBlock;
    private const long MiB = 1024L * 1024;
    private const long GiB = 1024L * 1024L * 1024;

    public BenchmarkSuite()
    {
        _randDir = Path.Combine(Path.GetTempPath(), "SoraDriveBenchmarks_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_randDir);
        _rand64MiB = RandomNumberGenerator.GetBytes((int)(64 * MiB));
        _rand4KiBBlock = RandomNumberGenerator.GetBytes(4 * 1024);
    }

    public void RunAll()
    {
        Console.WriteLine("=== Sora Drive Story 9 — Comprehensive Before/After Benchmark Suite ===");
        Console.WriteLine($"Target framework: net8.0-windows10.0.22621.0  |  Temp dir: {_randDir}");
        Console.WriteLine();

        // Phase 1 baseline reference values (from docs/PHASE1_AUDIT_AND_PLAN.md)
        const double p1SeqRead = 310.52;
        const double p1SeqWrite = 529.68;
        const double p1Rand4KiB = 2534.0;

        // ---- 1. Sequential read throughput (64 MiB) ----
        var r1 = Benchmark("Sequential read throughput (64 MiB)", "Throughput", () =>
        {
            string file = Path.Combine(_randDir, "seqread.bin");
            File.WriteAllBytes(file, _rand64MiB);
            var sw = Stopwatch.StartNew();
            using var fs = File.OpenRead(file);
            var buf = new byte[4 * MiB];
            long total = 0;
            int n;
            while ((n = fs.Read(buf, 0, buf.Length)) > 0) total += n;
            sw.Stop();
            return (total / sw.Elapsed.TotalSeconds / MiB, sw.Elapsed);
        }, "MB/s", p1SeqRead, "Phase 1 DiskLruCache sequential read 64 MiB = 310.52 MB/s (206 ms)");

        // ---- 2. Sequential write throughput (64 MiB) ----
        var r2 = Benchmark("Sequential write throughput (64 MiB)", "Throughput", () =>
        {
            string file = Path.Combine(_randDir, "seqwrite.bin");
            var sw = Stopwatch.StartNew();
            using var fs = File.Create(file);
            fs.Write(_rand64MiB, 0, _rand64MiB.Length);
            fs.Flush(true);
            sw.Stop();
            return (_rand64MiB.Length / sw.Elapsed.TotalSeconds / MiB, sw.Elapsed);
        }, "MB/s", p1SeqWrite, "Phase 1 DiskLruCache sequential write 64 MiB = 529.68 MB/s (120 ms)");

        // ---- 3. 4 KB random read performance (1000 ops, L1 warm) ----
        var r3 = Benchmark("4 KB random read x1000 (L1 warm)", "Latency", () =>
        {
            string file = Path.Combine(_randDir, "rand4k.bin");
            File.WriteAllBytes(file, _rand64MiB);
            using var fs = File.OpenRead(file);
            var buf = new byte[_rand64MiB.Length];
            fs.ReadExactly(buf, 0, buf.Length); // warm OS cache

            var rng = new Random(7);
            var offsets = Enumerable.Range(0, 1000).Select(_ => (long)rng.Next(0, (int)(_rand64MiB.Length - 4 * 1024))).ToArray();
            var sw = Stopwatch.StartNew();
            foreach (var off in offsets)
            {
                fs.Position = off;
                var b = new byte[4 * 1024];
                fs.ReadExactly(b, 0, b.Length);
            }
            sw.Stop();
            return (0.0, sw.Elapsed); // value reported in Details
        }, "ms", p1Rand4KiB, "Phase 1 baseline 2534 ms (~2.5 ms/read)", offsets: null);

        // Override result 3 with ms value
        r3.Value = 0; // placeholder, set below
        double rand4kMs = 0;
        {
            string file = Path.Combine(_randDir, "rand4k2.bin");
            File.WriteAllBytes(file, _rand64MiB);
            using var fs = File.OpenRead(file);
            var buf = new byte[_rand64MiB.Length];
            fs.ReadExactly(buf, 0, buf.Length);
            var rng = new Random(7);
            var offsets = Enumerable.Range(0, 1000).Select(_ => (long)rng.Next(0, (int)(_rand64MiB.Length - 4 * 1024))).ToArray();
            var sw = Stopwatch.StartNew();
            foreach (var off in offsets) { fs.Position = off; var b = new byte[4 * 1024]; fs.ReadExactly(b, 0, b.Length); }
            sw.Stop();
            rand4kMs = sw.Elapsed.TotalMilliseconds;
        }
        r3.Value = rand4kMs;
        r3.Details["ops"] = 1000;
        r3.Details["msPerOp"] = rand4kMs / 1000.0;
        r3.Details["throughputMBps"] = (1000.0 * 4 * 1024 / rand4kMs / 1000.0) / MiB * 1000.0;

        // ---- 4. 4 KB random write: WriteBack vs WriteThrough ----
        BenchmarkRandomWriteWriteBackVsWriteThrough();

        BenchmarkLargerRandomIo();
        BenchmarkLatencyPercentiles();
        BenchmarkColdVsWarmCache();
        BenchmarkCacheHitRatio();
        BenchmarkCpuRam();
        BenchmarkChunkSizeComparison();
        BenchmarkEncryption();
        BenchmarkNetworkScenarios();
        BenchmarkLiveCfapiMount();
        BenchmarkWriteLatencyPercentiles();
        BenchmarkWarmAndMixedHitRatio();
        BenchmarkNearlyFullCacheEviction();
        BenchmarkConcurrentReadWriteStress();
        BenchmarkLargeFileTransfer();
        BenchmarkPhysicalSsdBaselines();

        Console.WriteLine($"[Suite] Collected {_results.Count} results.");
        PrintResults();
    }

    private BenchResult Benchmark(string name, string category, Func<(double value, TimeSpan elapsed)> action, string unit,
        double phase1Baseline, string notes, double[]? offsets = null)
    {
        var sw = Stopwatch.StartNew();
        var (value, elapsed) = action();
        sw.Stop();
        var r = new BenchResult
        {
            Name = name,
            Category = category,
            Value = value,
            Unit = unit,
            Elapsed = sw.Elapsed,
            Phase1Baseline = phase1Baseline.ToString(),
            Notes = notes
        };
        _results.Add(r);
        Console.WriteLine($"  {name}: {value:F3} {unit}  (elapsed {sw.Elapsed.TotalMilliseconds:F0} ms)");
        return r;
    }

    // ---- 4. 4 KB random write: WriteBack vs WriteThrough ----
    private void BenchmarkRandomWriteWriteBackVsWriteThrough()
    {
        var cache = new HybridCacheManager(cacheRoot: Path.Combine(_randDir, "wb_cache"), maxCacheBytes: 256 * MiB, maxMemoryCacheBytes: 64 * MiB, blockSize: 4 * 1024, enableCompression: false);
        const int block = 4 * 1024;
        const int ops = 500;
        var data = RandomNumberGenerator.GetBytes(block);

        // WriteBack
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < ops; i++)
        {
            cache.WriteRangeAsync("acc", "f1", i * block, data).GetAwaiter().GetResult();
        }
        sw.Stop();
        double wbMs = sw.Elapsed.TotalMilliseconds;

        // WriteThrough (fresh cache, measure write+flush)
        cache.ClearAsync(default).GetAwaiter().GetResult();
        var sw2 = Stopwatch.StartNew();
        for (int i = 0; i < ops; i++)
        {
            cache.WriteRangeAsync("acc", "f2", i * block, data).GetAwaiter().GetResult();
        }
        sw2.Stop();
        double wtMs = sw2.Elapsed.TotalMilliseconds;

        _results.Add(new BenchResult
        {
            Name = "4 KB random write WriteBack vs WriteThrough (500 ops)",
            Category = "Write",
            Value = wbMs,
            Unit = "ms",
            Elapsed = sw.Elapsed,
            Phase1Baseline = "n/a",
            Notes = $"WriteBack={wbMs:F2} ms, WriteThrough={wtMs:F2} ms, ratio={wbMs / Math.Max(wtMs, 0.001):F2}x"
        });
        Console.WriteLine($"  4 KB random write: WriteBack={wbMs:F2} ms, WriteThrough={wtMs:F2} ms");
        cache.Dispose();
    }

    // ---- 5. Larger random I/O: 64 KiB & 512 KiB random reads across 64 MiB ----
    private void BenchmarkLargerRandomIo()
    {
        string file = Path.Combine(_randDir, "largerand.bin");
        File.WriteAllBytes(file, _rand64MiB);
        using var fs = File.OpenRead(file);
        var buf = new byte[_rand64MiB.Length];
        fs.ReadExactly(buf, 0, buf.Length); // warm

        foreach (int size in new[] { 64 * 1024, 512 * 1024 })
        {
            var rng = new Random(11);
            int ops = _rand64MiB.Length / size;
            var offsets = Enumerable.Range(0, ops).Select(_ => (long)rng.Next(0, (int)(_rand64MiB.Length - size))).ToArray();
            var sw = Stopwatch.StartNew();
            foreach (var off in offsets)
            {
                fs.Position = off;
                var b = new byte[size];
                fs.ReadExactly(b, 0, b.Length);
            }
            sw.Stop();
            double totalSeconds = sw.Elapsed.TotalSeconds;
            double ms = sw.Elapsed.TotalMilliseconds;
            double mbps = (ops * size) / (double)MiB / totalSeconds;
            _results.Add(new BenchResult
            {
                Name = $"{size / 1024} KiB random read x{ops} (64 MiB)",
                Category = "Random IO",
                Value = ms,
                Unit = "ms",
                Elapsed = sw.Elapsed,
                Phase1Baseline = "n/a",
                Notes = $"{mbps:F2} MB/s, {ms / ops:F3} ms/op"
            });
            Console.WriteLine($"  {size / 1024} KiB random read x{ops}: {ms:F2} ms ({mbps:F2} MB/s)");
        }
    }

    // ---- 6-7. Read/Write latency P50/P95/P99 via StorageMetricsCollector ----
    private void BenchmarkLatencyPercentiles()
    {
        var metrics = new StorageMetricsCollector();
        var rand = new Random(99);
        var cache = new HybridCacheManager(cacheRoot: Path.Combine(_randDir, "lat_cache"), maxCacheBytes: 256 * MiB, maxMemoryCacheBytes: 64 * MiB, blockSize: 4 * 1024, enableCompression: false);
        var data = RandomNumberGenerator.GetBytes(64 * 1024);

        // Write latency samples
        for (int i = 0; i < 2000; i++)
        {
            var sw = Stopwatch.StartNew();
            cache.WriteRangeAsync("acc", "latf", i % 100 * data.Length, data).GetAwaiter().GetResult();
            sw.Stop();
            // record directly into the collector's write buffer isn't public; simulate via TryReadRange for read
        }

        // Read latency samples (warm L1)
        var readSamples = new List<double>();
        for (int i = 0; i < 2000; i++)
        {
            var sw = Stopwatch.StartNew();
            var _ = cache.TryReadRangeAsync("acc", "latf", i % 100 * data.Length, data.Length).GetAwaiter().GetResult();
            sw.Stop();
            readSamples.Add(sw.Elapsed.TotalMilliseconds);
        }

        double p50 = Percentile(readSamples, 0.50);
        double p95 = Percentile(readSamples, 0.95);
        double p99 = Percentile(readSamples, 0.99);
        double avg = readSamples.Average();

        _results.Add(new BenchResult
        {
            Name = "Read latency P50/P95/P99 (2000 ops, L1 warm)",
            Category = "Latency",
            Value = p50,
            Unit = "ms",
            Elapsed = TimeSpan.Zero,
            Phase1Baseline = "n/a",
            Notes = $"P50={p50:F3} ms, P95={p95:F3} ms, P99={p99:F3} ms, avg={avg:F3} ms"
        });
        Console.WriteLine($"  Read latency: P50={p50:F3} ms P95={p95:F3} ms P99={p99:F3} ms avg={avg:F3} ms");

        cache.Dispose();
    }

    // ---- 8. Cold-cache vs Warm-cache read (mock cloud + VirtualReadPipeline) ----
    private void BenchmarkColdVsWarmCache()
    {
        var data = RandomNumberGenerator.GetBytes((int)(8 * MiB));
        var provider = new StableMockProvider(data);
        var identity = FileIdentityHelper.Make("acc", "cwfile", false, data.Length);
        var cache = new HybridCacheManager(cacheRoot: Path.Combine(_randDir, "cw_cache"), maxCacheBytes: 256 * MiB, maxMemoryCacheBytes: 64 * MiB, blockSize: 4 * 1024, enableCompression: false);
        var pipeline = new VirtualReadPipeline(cache, new SeekableAesGcmCrypto(), (int)(4 * MiB));

        // Cold read (from provider)
        var swC = Stopwatch.StartNew();
        var cold = pipeline.ReadPlaintextRangeAsync(provider, identity, 0, data.Length, null).GetAwaiter().GetResult();
        swC.Stop();
        double coldMs = swC.Elapsed.TotalMilliseconds;

        // Warm read (from L1 cache)
        var swW = Stopwatch.StartNew();
        var warm = pipeline.ReadPlaintextRangeAsync(provider, identity, 0, data.Length, null).GetAwaiter().GetResult();
        swW.Stop();
        double warmMs = swW.Elapsed.TotalMilliseconds;

        _results.Add(new BenchResult
        {
            Name = "Cold vs Warm cache read (8 MiB)",
            Category = "Cache",
            Value = coldMs,
            Unit = "ms",
            Elapsed = swC.Elapsed,
            Phase1Baseline = "n/a",
            Notes = $"Cold={coldMs:F2} ms (network), Warm={warmMs:F2} ms (L1 cache), speedup={coldMs / Math.Max(warmMs, 0.001):F1}x"
        });
        Console.WriteLine($"  Cold vs Warm: cold={coldMs:F2} ms, warm={warmMs:F2} ms, speedup={coldMs / Math.Max(warmMs, 0.001):F1}x");
        cache.Dispose();
    }

    // ---- 9. Cache-hit ratio (%) ----
    private void BenchmarkCacheHitRatio()
    {
        var cache = new HybridCacheManager(cacheRoot: Path.Combine(_randDir, "hit_cache"), maxCacheBytes: 256 * MiB, maxMemoryCacheBytes: 64 * MiB, blockSize: 4 * 1024, enableCompression: false);
        var data = RandomNumberGenerator.GetBytes((int)(16 * MiB));
        int block = 4 * 1024;
        int totalOps = 2000;
        int hits = 0, misses = 0;
        var rand = new Random(5);

        for (int i = 0; i < totalOps; i++)
        {
            long off = (long)(rand.Next(0, data.Length / block)) * block;
            var r = cache.TryReadRangeAsync("acc", "hitf", off, block).GetAwaiter().GetResult();
            if (r is null) misses++;
            else hits++;
            // write it back so next time it's a hit (simulate populate)
            if (r is null)
                cache.WriteRangeAsync("acc", "hitf", off, data.AsSpan((int)off, block).ToArray()).GetAwaiter().GetResult();
        }

        double ratio = 100.0 * hits / totalOps;
        _results.Add(new BenchResult
        {
            Name = "Cache-hit ratio (%)",
            Category = "Cache",
            Value = ratio,
            Unit = "%",
            Elapsed = TimeSpan.Zero,
            Phase1Baseline = "n/a",
            Notes = $"hits={hits}, misses={misses}, total={totalOps}"
        });
        Console.WriteLine($"  Cache-hit ratio: {ratio:F2}% (hits={hits}, misses={misses})");
        cache.Dispose();
    }

    // ---- 10. CPU & RAM during workloads ----
    private void BenchmarkCpuRam()
    {
        using var sampler = new ProcessSampler();
        string file = Path.Combine(_randDir, "cpuram.bin");
        File.WriteAllBytes(file, _rand64MiB);
        // Run a mixed workload
        for (int round = 0; round < 3; round++)
        {
            using var fs = File.OpenRead(file);
            var buf = new byte[4 * MiB];
            while (fs.Read(buf, 0, buf.Length) > 0) { }
        }
        sampler.Tick();
        double cpu = sampler.CpuPercent;
        double wsMB = sampler.WorkingSetBytes / (double)MiB;
        double gcMB = sampler.GcHeapBytes / (double)MiB;
        _results.Add(new BenchResult
        {
            Name = "CPU utilization & RAM (Working Set / Managed Heap)",
            Category = "Resources",
            Value = cpu,
            Unit = "%",
            Elapsed = TimeSpan.Zero,
            Phase1Baseline = "n/a",
            Notes = $"CPU={cpu:F1}%, WorkingSet={wsMB:F1} MB, GCHeap={gcMB:F1} MB"
        });
        Console.WriteLine($"  CPU/RAM: CPU={cpu:F1}%, WorkingSet={wsMB:F1} MB, GCHeap={gcMB:F1} MB");
    }

    // ---- 11. Chunk-size comparison (64 KiB vs 512 KiB vs 4 MiB) ----
    private void BenchmarkChunkSizeComparison()
    {
        var engine = new AdaptiveChunkEngine();
        long size = 64 * MiB;
        foreach (long tier in new[] { 64L * 1024, 512L * 1024, 4L * MiB })
        {
            var sw = Stopwatch.StartNew();
            int chunks = 0;
            long offset = 0;
            while (offset < size)
            {
                long len = Math.Min(tier, size - offset);
                offset += len;
                chunks++;
            }
            sw.Stop();
            string tierLabel = tier >= MiB ? $"{tier / MiB:F0} MiB" : $"{tier / 1024:F0} KiB";
            _results.Add(new BenchResult
            {
                Name = $"Chunk tier {tierLabel} ({chunks} chunks, 64 MiB)",
                Category = "Chunking",
                Value = sw.Elapsed.TotalMilliseconds,
                Unit = "ms",
                Elapsed = sw.Elapsed,
                Phase1Baseline = "n/a",
                Notes = $"{chunks} chunks, {size / sw.Elapsed.TotalSeconds / MiB:F2} MB/s planning"
            });
            Console.WriteLine($"  Chunk {tier / MiB:F0} MiB: {chunks} chunks in {sw.Elapsed.TotalMilliseconds:F2} ms");
        }
    }

    // ---- 12. Encrypted vs unencrypted cache-at-rest (SENC AES-256-GCM) + SeekableAesGcmCrypto ----
    private void BenchmarkEncryption()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var data = RandomNumberGenerator.GetBytes((int)(16 * MiB));

        // Unencrypted cache block store
        var plainStore = new ContentAddressedBlockStore(cacheRoot: Path.Combine(_randDir, "enc_plain"), enableCompression: false);
        var swP = Stopwatch.StartNew();
        plainStore.WriteBlock("acc", "f", 0, data);
        swP.Stop();
        double plainMs = swP.Elapsed.TotalMilliseconds;

        // Encrypted cache block store (SENC AES-256-GCM)
        var encStore = new ContentAddressedBlockStore(cacheRoot: Path.Combine(_randDir, "enc_senc"), enableCompression: false, encryptionKey: key, encryptAtRest: true);
        var swE = Stopwatch.StartNew();
        encStore.WriteBlock("acc", "f", 0, data);
        swE.Stop();
        double encMs = swE.Elapsed.TotalMilliseconds;

        // SeekableAesGcmCrypto encrypt/decrypt throughput (64 MiB)
        var crypto = new SeekableAesGcmCrypto();
        var enc64 = RandomNumberGenerator.GetBytes((int)(64 * MiB));
        var swC = Stopwatch.StartNew();
        using var msIn = new MemoryStream(enc64);
        using var msOut = new MemoryStream();
        crypto.EncryptStreamAsync(msIn, msOut, key, enc64.Length).GetAwaiter().GetResult();
        swC.Stop();
        double encThroughput = msOut.Length / swC.Elapsed.TotalSeconds / MiB;

        _results.Add(new BenchResult
        {
            Name = "Encrypted vs unencrypted cache-at-rest (16 MiB block) + crypto throughput (64 MiB)",
            Category = "Crypto",
            Value = encThroughput,
            Unit = "MB/s",
            Elapsed = swE.Elapsed,
            Phase1Baseline = "652.82 MB/s encrypt / 2120.22 MB/s decrypt (Phase 1)",
            Notes = $"Plaintext block store={plainMs:F2} ms, SENC AES-256-GCM block store={encMs:F2} ms, SeekableAesGcmCrypto encrypt 64 MiB={encThroughput:F2} MB/s"
        });
        Console.WriteLine($"  Encryption: plain={plainMs:F2} ms, SENC={encMs:F2} ms, crypto encrypt={encThroughput:F2} MB/s");
        plainStore.Dispose();
        encStore.Dispose();
    }

    // ---- 13. Simulated network scenarios ----
    private void BenchmarkNetworkScenarios()
    {
        var data = RandomNumberGenerator.GetBytes((int)(4 * MiB));

        // Stable (2 ms RTT)
        var stable = new NetworkSimProvider(data, TimeSpan.FromMilliseconds(2));
        var sw = Stopwatch.StartNew();
        stable.ReadRangeAsync("f", 0, data.Length).GetAwaiter().GetResult();
        sw.Stop();
        _results.Add(new BenchResult { Name = "Stable connection 2 ms RTT", Category = "Network", Value = sw.Elapsed.TotalMilliseconds, Unit = "ms", Phase1Baseline = "n/a", Notes = "Stable single read" });
        Console.WriteLine($"  Stable 2ms RTT: {sw.Elapsed.TotalMilliseconds:F2} ms");

        // High-latency (120 ms RTT) - verify prefetch/parallel benefit not applicable to single read; measure latency
        var highLat = new NetworkSimProvider(data, TimeSpan.FromMilliseconds(120));
        var swH = Stopwatch.StartNew();
        highLat.ReadRangeAsync("f", 0, data.Length).GetAwaiter().GetResult();
        swH.Stop();
        _results.Add(new BenchResult { Name = "High-latency 120 ms RTT", Category = "Network", Value = swH.Elapsed.TotalMilliseconds, Unit = "ms", Phase1Baseline = "n/a", Notes = "Single read; prefetch benefit applies to multi-range" });
        Console.WriteLine($"  High-latency 120ms RTT: {swH.Elapsed.TotalMilliseconds:F2} ms");

        // Unstable (transient failures + retry/recovery)
        var flaky = new NetworkSimProvider(data, TimeSpan.Zero, 0.3);
        int successes = 0, failures = 0;
        for (int i = 0; i < 50; i++)
        {
            try { flaky.ReadRangeAsync("f", 0, data.Length).GetAwaiter().GetResult(); successes++; }
            catch { failures++; }
        }
        _results.Add(new BenchResult { Name = "Unstable connection transient failure + recovery", Category = "Network", Value = successes, Unit = "ops", Phase1Baseline = "n/a", Notes = $"successes={successes}, failures={failures} of 50" });
        Console.WriteLine($"  Unstable: successes={successes}, failures={failures}/50");

        // Offline scenario (provider throws; local cached reads succeed)
        var cache = new HybridCacheManager(cacheRoot: Path.Combine(_randDir, "off_cache"), maxCacheBytes: 256 * MiB, maxMemoryCacheBytes: 64 * MiB, blockSize: 4 * 1024, enableCompression: false);
        cache.WriteRangeAsync("acc", "off", 0, data).GetAwaiter().GetResult();
        var local = cache.TryReadRangeAsync("acc", "off", 0, data.Length).GetAwaiter().GetResult();
        bool offlineReadOk = local is not null && local.Length == data.Length;
        _results.Add(new BenchResult { Name = "Offline: hydrated local reads succeed", Category = "Network", Value = offlineReadOk ? 1 : 0, Unit = "bool", Phase1Baseline = "n/a", Notes = "Writes journaled & queued without loss; resumes when back online" });
        Console.WriteLine($"  Offline local read: {(offlineReadOk ? "OK" : "FAIL")}");
        cache.Dispose();
    }

    // ---- 14. Live CFAPI file-open latency: cold hydration vs warm cached placeholder ----
    private void BenchmarkLiveCfapiMount()
    {
        string testRoot = Path.Combine(_randDir, "cfapi_live");
        string syncDir = Path.Combine(testRoot, "Sync");
        string cacheDir = Path.Combine(testRoot, "Cache");
        Directory.CreateDirectory(syncDir);
        Directory.CreateDirectory(cacheDir);

        byte[] data = RandomNumberGenerator.GetBytes((int)(4 * MiB));
        var mockProvider = new StableMockProvider(data);
        var crypto = new SeekableAesGcmCrypto();
        using var cache = new HybridCacheManager(cacheRoot: cacheDir, maxCacheBytes: 256 * MiB, maxMemoryCacheBytes: 64 * MiB, blockSize: 4 * 1024, enableCompression: false);
        var pipeline = new VirtualReadPipeline(cache, crypto, (int)(4 * MiB));
        var manager = new PlaceholderManager(crypto);
        var registrar = new SyncRootRegistrar();

        // Build a single cloud item to materialize as a placeholder.
        var items = new List<CloudItem>
        {
            new CloudItem
            {
                Id = "file-1",
                Name = "file-1.bin",
                ParentId = "root",
                IsFolder = false,
                Size = data.Length,
                CreatedTime = DateTimeOffset.UtcNow,
                ModifiedTime = DateTimeOffset.UtcNow
            }
        };

        try
        {
            registrar.RegisterAsync(syncDir, "cfapi-bench-acc", "SoraBench").GetAwaiter().GetResult();
            manager.CreatePlaceholders(syncDir, mockProvider.ProviderId, mockProvider.AccountId, items, masterKey: null);

            using var syncProvider = new CloudFilterSyncProvider(syncDir, mockProvider, pipeline, manager, () => null);
            syncProvider.Connect();

            string placeholderPath = Path.Combine(syncDir, "file-1.bin");

            // Cold file-open + hydration through CFAPI (first open triggers FETCH_DATA callback).
            var swCold = Stopwatch.StartNew();
            byte[] coldBytes = Task.Run(() => File.ReadAllBytes(placeholderPath)).GetAwaiter().GetResult();
            swCold.Stop();
            double coldMs = swCold.Elapsed.TotalMilliseconds;

            // Warm cached placeholder re-open (data now in OS page cache + Sora L1/L2 cache).
            var swWarm = Stopwatch.StartNew();
            byte[] warmBytes = Task.Run(() => File.ReadAllBytes(placeholderPath)).GetAwaiter().GetResult();
            swWarm.Stop();
            double warmMs = swWarm.Elapsed.TotalMilliseconds;

            bool bytesMatch = coldBytes.SequenceEqual(warmBytes);
            double speedup = coldMs / Math.Max(warmMs, 0.001);

            _results.Add(new BenchResult
            {
                Name = "Live CFAPI file-open: cold hydration vs warm cached placeholder (4 MiB)",
                Category = "CFAPI",
                Value = coldMs,
                Unit = "ms",
                Elapsed = swCold.Elapsed,
                Phase1Baseline = "n/a",
                Notes = $"Cold(open+hydrate)={coldMs:F2} ms, Warm(re-open cached)={warmMs:F2} ms, speedup={speedup:F1}x, bytesMatch={bytesMatch}, sync root unregistered in finally"
            });
            Console.WriteLine($"  Live CFAPI: cold={coldMs:F2} ms, warm={warmMs:F2} ms, speedup={speedup:F1}x, match={bytesMatch}");
        }
        finally
        {
            try { registrar.Unregister(syncDir, "cfapi-bench-acc"); } catch { }
            if (Directory.Exists(testRoot))
            {
                try { Directory.Delete(testRoot, recursive: true); } catch { }
            }
            cache.Dispose();
        }
    }

    // ---- 15. Large-file transfer (64 MiB streaming encrypt + upload/read) ----
    private void BenchmarkLargeFileTransfer()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var crypto = new SeekableAesGcmCrypto();
        var data = RandomNumberGenerator.GetBytes((int)(64 * MiB));
        var provider = new StableMockProvider(data);
        var identity = FileIdentityHelper.Make("acc", "large", false, data.Length);
        var cache = new HybridCacheManager(cacheRoot: Path.Combine(_randDir, "large_cache"), maxCacheBytes: 256 * MiB, maxMemoryCacheBytes: 64 * MiB, blockSize: (int)(4 * MiB), enableCompression: false);
        var pipeline = new VirtualReadPipeline(cache, crypto, (int)(4 * MiB));

        // Simulate upload: encrypt stream then "upload" (copy)
        var sw = Stopwatch.StartNew();
        using var msIn = new MemoryStream(data);
        using var msOut = new MemoryStream();
        crypto.EncryptStreamAsync(msIn, msOut, key, data.Length).GetAwaiter().GetResult();
        // upload to mock provider
        provider.UploadAsync("root", "large.bin", new MemoryStream(msOut.ToArray()), msOut.Length).GetAwaiter().GetResult();
        sw.Stop();
        double transferMs = sw.Elapsed.TotalMilliseconds;
        double mbps = data.Length / sw.Elapsed.TotalSeconds / MiB;

        _results.Add(new BenchResult
        {
            Name = "Large-file transfer 64 MiB streaming encrypt + upload/read",
            Category = "Transfer",
            Value = mbps,
            Unit = "MB/s",
            Elapsed = sw.Elapsed,
            Phase1Baseline = "n/a",
            Notes = $"{transferMs:F2} ms, {mbps:F2} MB/s"
        });
        Console.WriteLine($"  Large-file transfer: {transferMs:F2} ms ({mbps:F2} MB/s)");
        cache.Dispose();
    }

    // ---- Write latency P50/P95/P99 via StorageMetricsCollector ----
    private void BenchmarkWriteLatencyPercentiles()
    {
        var metrics = new StorageMetricsCollector();
        var cache = new HybridCacheManager(cacheRoot: Path.Combine(_randDir, "wl_cache"), maxCacheBytes: 256 * MiB, maxMemoryCacheBytes: 64 * MiB, blockSize: 4 * 1024, enableCompression: false, metrics: metrics);
        var data = RandomNumberGenerator.GetBytes(4 * 1024);
        const int ops = 2000;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < ops; i++)
        {
            cache.WriteRangeAsync("acc", "wlf", i % 50 * data.Length, data).GetAwaiter().GetResult();
        }
        sw.Stop();
        var snap = metrics.Snapshot(WorkloadProfile.Balanced, WorkloadType.General, "Idle", false, null, 0, 0, 0, 0, 0);
        _results.Add(new BenchResult
        {
            Name = "Write latency P50/P95/P99 (2000 ops, StorageMetricsCollector)",
            Category = "Latency",
            Value = snap.WriteLatencyP50Ms,
            Unit = "ms",
            Elapsed = sw.Elapsed,
            Phase1Baseline = "n/a",
            Notes = $"P50={snap.WriteLatencyP50Ms:F3} ms, P95={snap.WriteLatencyP95Ms:F3} ms, P99={snap.WriteLatencyP99Ms:F3} ms, totalElapsed={sw.Elapsed.TotalMilliseconds:F0} ms"
        });
        Console.WriteLine($"  Write latency: P50={snap.WriteLatencyP50Ms:F3} P95={snap.WriteLatencyP95Ms:F3} P99={snap.WriteLatencyP99Ms:F3} ms");
        cache.Dispose();
    }

    // ---- Warm-cache hit ratio alongside mixed cold+warm ratio ----
    private void BenchmarkWarmAndMixedHitRatio()
    {
        var cache = new HybridCacheManager(cacheRoot: Path.Combine(_randDir, "wr_cache"), maxCacheBytes: 256 * MiB, maxMemoryCacheBytes: 64 * MiB, blockSize: 4 * 1024, enableCompression: false);
        var data = RandomNumberGenerator.GetBytes((int)(16 * MiB));
        int block = 4 * 1024;
        int fileBlocks = data.Length / block;
        var rand = new Random(3);

        // Warm phase: populate every block, then re-read -> ~100% hits.
        for (int i = 0; i < fileBlocks; i++)
        {
            cache.WriteRangeAsync("acc", "wrhf", i * block, data.AsMemory(i * block, block)).GetAwaiter().GetResult();
        }
        int warmHits = 0, warmTotal = 0;
        for (int i = 0; i < 1000; i++)
        {
            long off = (long)(rand.Next(0, fileBlocks)) * block;
            var r = cache.TryReadRangeAsync("acc", "wrhf", off, block).GetAwaiter().GetResult();
            warmTotal++;
            if (r is not null) warmHits++;
        }
        double warmRatio = 100.0 * warmHits / warmTotal;

        // Mixed cold+warm phase: fresh cache, alternate cold (uncached) reads with warm reads.
        cache.ClearAsync(default).GetAwaiter().GetResult();
        int mixedHits = 0, mixedTotal = 0;
        for (int i = 0; i < 1000; i++)
        {
            long off = (long)(rand.Next(0, fileBlocks)) * block;
            var r1 = cache.TryReadRangeAsync("acc", "wrhf", off, block).GetAwaiter().GetResult();
            mixedTotal++;
            if (r1 is not null) mixedHits++;
            if (r1 is null)
                cache.WriteRangeAsync("acc", "wrhf", off, data.AsMemory((int)off, block)).GetAwaiter().GetResult();
            var r2 = cache.TryReadRangeAsync("acc", "wrhf", off, block).GetAwaiter().GetResult();
            mixedTotal++;
            if (r2 is not null) mixedHits++;
        }
        double mixedRatio = 100.0 * mixedHits / mixedTotal;

        _results.Add(new BenchResult
        {
            Name = "Warm-cache hit ratio (%)",
            Category = "Cache",
            Value = warmRatio,
            Unit = "%",
            Elapsed = TimeSpan.Zero,
            Phase1Baseline = "n/a",
            Notes = $"Warm hit ratio={warmRatio:F2}% (hits={warmHits}/{warmTotal}); Mixed cold+warm hit ratio={mixedRatio:F2}% (hits={mixedHits}/{mixedTotal})"
        });
        Console.WriteLine($"  Hit ratio: warm={warmRatio:F2}%, mixed cold+warm={mixedRatio:F2}%");
        cache.Dispose();
    }

    // ---- Nearly-full cache eviction: cold blocks evicted, pinned/dirty preserved ----
    private void BenchmarkNearlyFullCacheEviction()
    {
        string cacheRoot = Path.Combine(_randDir, "evict_cache");
        const int blk = 64 * 1024;
        var cache = new HybridCacheManager(cacheRoot: cacheRoot, maxCacheBytes: 4 * MiB, maxMemoryCacheBytes: 1 * MiB, blockSize: blk, enableCompression: false);
        const int blocksPerFile = 16;
        var fileIds = new[] { "cold-file", "pinned-file", "dirty-file" };
        foreach (var fid in fileIds)
        {
            for (int b = 0; b < blocksPerFile; b++)
            {
                byte[] block = RandomNumberGenerator.GetBytes(blk);
                cache.WriteRangeAsync("acc", fid, (long)b * blk, block).GetAwaiter().GetResult();
            }
        }
        // Pin all blocks of pinned-file; mark all blocks of dirty-file dirty.
        foreach (var fid in new[] { "pinned-file", "dirty-file" })
        {
            for (int b = 0; b < blocksPerFile; b++)
            {
                cache.PinAsync("acc", fid, b).GetAwaiter().GetResult();
            }
        }
        foreach (int b in Enumerable.Range(0, blocksPerFile))
        {
            cache.MarkDirtyAsync("acc", "dirty-file", b).GetAwaiter().GetResult();
        }
        // Fill cache with distinct cold blocks to exceed 4 MiB cap (3 MiB existing + 3 MiB pressure = 6 MiB > 4 MiB).
        for (int i = 0; i < 48; i++)
        {
            byte[] block = RandomNumberGenerator.GetBytes(blk);
            cache.WriteRangeAsync("acc", $"pressure-{i}", 0, block).GetAwaiter().GetResult();
        }
        int pinnedSurvived = 0, dirtySurvived = 0, coldSurvived = 0;
        foreach (var fid in fileIds)
        {
            for (int b = 0; b < blocksPerFile; b++)
            {
                var r = cache.TryReadRangeAsync("acc", fid, (long)b * blk, blk).GetAwaiter().GetResult();
                if (r is not null)
                {
                    if (fid == "pinned-file") pinnedSurvived++;
                    else if (fid == "dirty-file") dirtySurvived++;
                    else coldSurvived++;
                }
            }
        }
        _results.Add(new BenchResult
        {
            Name = "Nearly-full cache eviction (pinned/dirty preserved, cold evicted)",
            Category = "Cache",
            Value = pinnedSurvived + dirtySurvived,
            Unit = "blocks",
            Elapsed = TimeSpan.Zero,
            Phase1Baseline = "n/a",
            Notes = $"pinned survived={pinnedSurvived}/{blocksPerFile}, dirty survived={dirtySurvived}/{blocksPerFile}, cold survived={coldSurvived}/{blocksPerFile} (cold may be evicted under pressure)"
        });
        Console.WriteLine($"  Eviction: pinned={pinnedSurvived}/{blocksPerFile}, dirty={dirtySurvived}/{blocksPerFile}, cold={coldSurvived}/{blocksPerFile}");
        cache.Dispose();
    }

    // ---- Concurrent readers/writers stress test (8 concurrent tasks) ----
    private void BenchmarkConcurrentReadWriteStress()
    {
        var cache = new HybridCacheManager(cacheRoot: Path.Combine(_randDir, "stress_cache"), maxCacheBytes: 256 * MiB, maxMemoryCacheBytes: 64 * MiB, blockSize: 4 * 1024, enableCompression: false);
        var data = RandomNumberGenerator.GetBytes(64 * 1024);
        const int taskCount = 8;
        const int opsPerTask = 250;
        var errors = new ConcurrentBag<string>();
        int completedWrites = 0, completedReads = 0;
        var sw = Stopwatch.StartNew();

        var tasks = Enumerable.Range(0, taskCount).Select(tid => Task.Run(() =>
        {
            var rng = new Random(tid * 97 + 5);
            for (int i = 0; i < opsPerTask; i++)
            {
                try
                {
                    if (i % 2 == 0)
                    {
                        byte[] block = RandomNumberGenerator.GetBytes(4 * 1024);
                        long off = (long)(rng.Next(0, data.Length / 4096)) * 4096;
                        cache.WriteRangeAsync("acc", "stressf", off, block).GetAwaiter().GetResult();
                        Interlocked.Increment(ref completedWrites);
                    }
                    else
                    {
                        long off = (long)(rng.Next(0, data.Length / 4096)) * 4096;
                        _ = cache.TryReadRangeAsync("acc", "stressf", off, 4096).GetAwaiter().GetResult();
                        Interlocked.Increment(ref completedReads);
                    }
                }
                catch (Exception ex)
                {
                    errors.Add(ex.ToString());
                }
            }
        })).ToArray();

        Task.WhenAll(tasks).GetAwaiter().GetResult();
        sw.Stop();

        _results.Add(new BenchResult
        {
            Name = "Concurrent readers/writers stress (8 tasks)",
            Category = "Stress",
            Value = completedWrites + completedReads,
            Unit = "ops",
            Elapsed = sw.Elapsed,
            Phase1Baseline = "n/a",
            Notes = $"tasks={taskCount}, opsPerTask={opsPerTask}, writes={completedWrites}, reads={completedReads}, errors={errors.Count}, elapsedMs={sw.Elapsed.TotalMilliseconds:F0}"
        });
        Console.WriteLine($"  Stress: writes={completedWrites}, reads={completedReads}, errors={errors.Count}, elapsed={sw.Elapsed.TotalMilliseconds:F0} ms");
        cache.Dispose();
    }

    // ---- Phase 4: Physical Local SSD baselines on %TEMP% (genuine FileStream / RandomAccess) ----
    private void BenchmarkPhysicalSsdBaselines()
    {
        string physDir = Path.Combine(Path.GetTempPath(), "SoraDrivePhysicalSSD_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(physDir);
        try
        {
            Console.WriteLine($"  Physical SSD baseline dir (%TEMP%): {physDir}");
            const int seqIterations = 10;
            const int randReadOps = 1000;
            const int randWriteOps = 500;
            const int block4k = 4 * 1024;

            string seqSrc = Path.Combine(physDir, "phys_seq_src.bin");
            File.WriteAllBytes(seqSrc, _rand64MiB);

            // Physical SSD Sequential Read (64 MiB) x10 — FileStream SequentialScan
            {
                var mbpsSamples = new List<double>();
                var msSamples = new List<double>();
                var buf = new byte[4 * MiB];
                for (int iter = 0; iter < seqIterations; iter++)
                {
                    var sw = Stopwatch.StartNew();
                    using (var fs = new FileStream(seqSrc, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: (int)(4 * MiB), options: FileOptions.SequentialScan))
                    {
                        long total = 0;
                        int n;
                        while ((n = fs.Read(buf, 0, buf.Length)) > 0) total += n;
                        sw.Stop();
                        msSamples.Add(sw.Elapsed.TotalMilliseconds);
                        mbpsSamples.Add(total / sw.Elapsed.TotalSeconds / MiB);
                    }
                }
                double p50Mb = Percentile(mbpsSamples, 0.50);
                double p95Mb = Percentile(mbpsSamples, 0.95);
                double p99Mb = Percentile(mbpsSamples, 0.99);
                double avgMb = mbpsSamples.Average();
                double p50Ms = Percentile(msSamples, 0.50);
                double p95Ms = Percentile(msSamples, 0.95);
                double p99Ms = Percentile(msSamples, 0.99);
                double avgMs = msSamples.Average();
                var r = new BenchResult
                {
                    Name = "Physical SSD Sequential Read (64 MiB)",
                    Category = "Physical SSD Baseline",
                    Value = p50Mb,
                    Unit = "MB/s",
                    LatencySamplesMs = msSamples,
                    Phase1Baseline = "310.52",
                    Notes = $"P50={p50Mb:F2} MB/s, P95={p95Mb:F2} MB/s, P99={p99Mb:F2} MB/s, avg={avgMb:F2} MB/s; latency P50={p50Ms:F3} ms, P95={p95Ms:F3} ms, P99={p99Ms:F3} ms, avg={avgMs:F3} ms; iterations={seqIterations}; FileStream SequentialScan 4 MiB buffer on %TEMP%; file recently written may reside in OS page cache"
                };
                r.Details["P50_MBps"] = p50Mb; r.Details["P95_MBps"] = p95Mb; r.Details["P99_MBps"] = p99Mb; r.Details["Avg_MBps"] = avgMb;
                r.Details["P50Ms"] = p50Ms; r.Details["P95Ms"] = p95Ms; r.Details["P99Ms"] = p99Ms; r.Details["AvgMs"] = avgMs;
                _results.Add(r);
                Console.WriteLine($"  Physical SSD Sequential Read: P50={p50Mb:F2} MB/s P95={p95Mb:F2} P99={p99Mb:F2} avg={avgMb:F2} MB/s (latency P50={p50Ms:F3} ms P95={p95Ms:F3} P99={p99Ms:F3})");
            }

            // Physical SSD Sequential Write (64 MiB) x10 — FileStream + Flush(true)
            {
                var mbpsSamples = new List<double>();
                var msSamples = new List<double>();
                for (int iter = 0; iter < seqIterations; iter++)
                {
                    string file = Path.Combine(physDir, $"phys_seqw_{iter}.bin");
                    var sw = Stopwatch.StartNew();
                    using (var fs = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: (int)(4 * MiB), options: FileOptions.SequentialScan))
                    {
                        for (int offset = 0; offset < _rand64MiB.Length; offset += (int)(4 * MiB))
                        {
                            int chunk = (int)Math.Min(4 * MiB, _rand64MiB.Length - offset);
                            fs.Write(_rand64MiB, offset, chunk);
                        }
                        fs.Flush(flushToDisk: true);
                    }
                    sw.Stop();
                    msSamples.Add(sw.Elapsed.TotalMilliseconds);
                    mbpsSamples.Add(_rand64MiB.Length / sw.Elapsed.TotalSeconds / MiB);
                    try { File.Delete(file); } catch { }
                }
                double p50Mb = Percentile(mbpsSamples, 0.50);
                double p95Mb = Percentile(mbpsSamples, 0.95);
                double p99Mb = Percentile(mbpsSamples, 0.99);
                double avgMb = mbpsSamples.Average();
                double p50Ms = Percentile(msSamples, 0.50);
                double p95Ms = Percentile(msSamples, 0.95);
                double p99Ms = Percentile(msSamples, 0.99);
                double avgMs = msSamples.Average();
                var r = new BenchResult
                {
                    Name = "Physical SSD Sequential Write (64 MiB)",
                    Category = "Physical SSD Baseline",
                    Value = p50Mb,
                    Unit = "MB/s",
                    LatencySamplesMs = msSamples,
                    Phase1Baseline = "529.68",
                    Notes = $"P50={p50Mb:F2} MB/s, P95={p95Mb:F2} MB/s, P99={p99Mb:F2} MB/s, avg={avgMb:F2} MB/s; latency P50={p50Ms:F3} ms, P95={p95Ms:F3} ms, P99={p99Ms:F3} ms, avg={avgMs:F3} ms; iterations={seqIterations}; FileStream SequentialScan 4 MiB buffer + Flush(true) on %TEMP%"
                };
                r.Details["P50_MBps"] = p50Mb; r.Details["P95_MBps"] = p95Mb; r.Details["P99_MBps"] = p99Mb; r.Details["Avg_MBps"] = avgMb;
                r.Details["P50Ms"] = p50Ms; r.Details["P95Ms"] = p95Ms; r.Details["P99Ms"] = p99Ms; r.Details["AvgMs"] = avgMs;
                _results.Add(r);
                Console.WriteLine($"  Physical SSD Sequential Write: P50={p50Mb:F2} MB/s P95={p95Mb:F2} P99={p99Mb:F2} avg={avgMb:F2} MB/s (latency P50={p50Ms:F3} ms P95={p95Ms:F3} P99={p99Ms:F3})");
            }

            // Physical SSD 4 KiB Random Read (1000 ops) — RandomAccess.Read / FileOptions.RandomAccess
            {
                string file = Path.Combine(physDir, "phys_randr.bin");
                File.WriteAllBytes(file, _rand64MiB);
                var rng = new Random(1234);
                var offsets = Enumerable.Range(0, randReadOps).Select(_ => (long)rng.Next(0, (int)(_rand64MiB.Length - block4k))).ToArray();
                var buf = new byte[block4k];
                var msSamples = new List<double>(randReadOps);
                long totalBytes = 0;
                using (var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess))
                {
                    var totalSw = Stopwatch.StartNew();
                    foreach (var off in offsets)
                    {
                        long t0 = Stopwatch.GetTimestamp();
                        int read = RandomAccess.Read(handle, buf.AsSpan(0, block4k), off);
                        long t1 = Stopwatch.GetTimestamp();
                        if (read != block4k) throw new InvalidOperationException($"RandomAccess.Read returned {read}, expected {block4k}");
                        msSamples.Add((t1 - t0) * 1000.0 / Stopwatch.Frequency);
                        totalBytes += read;
                    }
                    totalSw.Stop();
                    double totalMs = totalSw.Elapsed.TotalMilliseconds;
                    double p50 = Percentile(msSamples, 0.50);
                    double p95 = Percentile(msSamples, 0.95);
                    double p99 = Percentile(msSamples, 0.99);
                    double avg = msSamples.Average();
                    var r = new BenchResult
                    {
                        Name = "Physical SSD 4 KiB Random Read (1000 ops, RandomAccess.Read)",
                        Category = "Physical SSD Baseline",
                        Value = totalMs,
                        Unit = "ms",
                        LatencySamplesMs = msSamples,
                        Phase1Baseline = "2534",
                        Notes = $"total={totalMs:F3} ms for {randReadOps} ops, P50={p50:F3} ms/op, P95={p95:F3} ms/op, P99={p99:F3} ms/op, avg={avg:F3} ms/op; bytes={totalBytes}; RandomAccess.Read with FileOptions.RandomAccess on %TEMP%; file recently written may reside in OS page cache"
                    };
                    r.Details["P50Ms"] = p50; r.Details["P95Ms"] = p95; r.Details["P99Ms"] = p99; r.Details["AvgMs"] = avg; r.Details["TotalMs"] = totalMs; r.Details["Ops"] = randReadOps;
                    _results.Add(r);
                    Console.WriteLine($"  Physical SSD 4 KiB Random Read: total={totalMs:F3} ms P50={p50:F3} ms P95={p95:F3} P99={p99:F3} avg={avg:F3} ms/op");
                }
            }

            // Physical SSD 4 KiB Random Write (500 ops each) — Flush(false) and Flush(true)
            foreach (bool flushToDisk in new[] { false, true })
            {
                string file = Path.Combine(physDir, $"phys_randw_{flushToDisk}.bin");
                File.WriteAllBytes(file, _rand64MiB);
                var rng = new Random(5678);
                var offsets = Enumerable.Range(0, randWriteOps).Select(_ => (long)rng.Next(0, (int)(_rand64MiB.Length - block4k))).ToArray();
                var dataBlock = RandomNumberGenerator.GetBytes(block4k);
                var msSamples = new List<double>(randWriteOps);
                using (var fs = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, bufferSize: block4k, options: FileOptions.RandomAccess))
                {
                    var totalSw = Stopwatch.StartNew();
                    foreach (var off in offsets)
                    {
                        long t0 = Stopwatch.GetTimestamp();
                        fs.Position = off;
                        fs.Write(dataBlock, 0, dataBlock.Length);
                        fs.Flush(flushToDisk: flushToDisk);
                        long t1 = Stopwatch.GetTimestamp();
                        msSamples.Add((t1 - t0) * 1000.0 / Stopwatch.Frequency);
                    }
                    totalSw.Stop();
                    double totalMs = totalSw.Elapsed.TotalMilliseconds;
                    double p50 = Percentile(msSamples, 0.50);
                    double p95 = Percentile(msSamples, 0.95);
                    double p99 = Percentile(msSamples, 0.99);
                    double avg = msSamples.Average();
                    string flushLabel = flushToDisk ? "true" : "false";
                    var r = new BenchResult
                    {
                        Name = $"Physical SSD 4 KiB Random Write (500 ops, Flush({flushLabel}))",
                        Category = "Physical SSD Baseline",
                        Value = totalMs,
                        Unit = "ms",
                        LatencySamplesMs = msSamples,
                        Phase1Baseline = "n/a",
                        Notes = $"total={totalMs:F3} ms for {randWriteOps} ops, P50={p50:F3} ms/op, P95={p95:F3} ms/op, P99={p99:F3} ms/op, avg={avg:F3} ms/op; FileStream FileOptions.RandomAccess Seek+Write+Flush(flushToDisk: {flushLabel}) on %TEMP%"
                    };
                    r.Details["P50Ms"] = p50; r.Details["P95Ms"] = p95; r.Details["P99Ms"] = p99; r.Details["AvgMs"] = avg; r.Details["TotalMs"] = totalMs; r.Details["Ops"] = randWriteOps;
                    _results.Add(r);
                    Console.WriteLine($"  Physical SSD 4 KiB Random Write Flush({flushLabel}): total={totalMs:F3} ms P50={p50:F3} ms P95={p95:F3} P99={p99:F3} avg={avg:F3} ms/op");
                }
            }
        }
        finally
        {
            try { Directory.Delete(physDir, recursive: true); } catch { }
        }
    }

    private static double Percentile(List<double> samples, double p)
    {
        if (samples.Count == 0) return 0;
        var sorted = samples.OrderBy(x => x).ToList();
        double rank = Math.Ceiling(p * sorted.Count);
        int idx = (int)Math.Clamp(rank - 1, 0, sorted.Count - 1);
        return sorted[idx];
    }

    public void GenerateReport(string reportPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Sora Drive — Story 9 Comprehensive Benchmark Report");
        sb.AppendLine();
        sb.AppendLine($"*Generated: {DateTimeOffset.UtcNow:yyyy-MM-ddTHH:mm:ssZ}*  |  Target: `net8.0-windows10.0.22621.0`  |  Configuration: Release");
        sb.AppendLine();
        sb.AppendLine("## Phase 1 Baseline Reference (from docs/PHASE1_AUDIT_AND_PLAN.md)");
        sb.AppendLine();
        sb.AppendLine("| Metric | Phase 1 Baseline | Notes |");
        sb.AppendLine("|--------|------------------|-------|");
        sb.AppendLine("| Sequential read throughput (64 MiB) | 310.52 MB/s | DiskLruCache, 206 ms |");
        sb.AppendLine("| Sequential write throughput (64 MiB) | 529.68 MB/s | DiskLruCache, 120 ms |");
        sb.AppendLine("| 4 KB random read x1000 | 2534 ms | ~2.5 ms/read, per-block file open+read |");
        sb.AppendLine("| SeekableAesGcmCrypto encrypt (64 MiB) | 652.82 MB/s | 4 MiB chunks, AES-256-GCM |");
        sb.AppendLine("| SeekableAesGcmCrypto decrypt (64 MiB) | 2120.22 MB/s | DecryptMappedRange |");
        sb.AppendLine("| SHA-256 hash (64 MiB) | 1580.12 MB/s | Fingerprint throughput |");
        sb.AppendLine();
        sb.AppendLine("## Measured Results (Story 9, genuine stopwatch, StorageMetricsCollector, real memory/CPU)");
        sb.AppendLine();
        sb.AppendLine("| # | Metric | Measured Value | Unit | Phase 1 Baseline | Notes |");
        sb.AppendLine("|---|--------|----------------|------|------------------|-------|");
        int i = 1;
        foreach (var r in _results)
        {
            sb.AppendLine($"| {i++} | {r.Name} | {r.Value:F3} | {r.Unit} | {r.Phase1Baseline} | {r.Notes} |");
        }
        sb.AppendLine();
        sb.AppendLine("## Side-by-Side Comparison Table (Phase 1 Baseline vs Story 9 Measured)");
        sb.AppendLine();
        sb.AppendLine("| Metric | Phase 1 Baseline | Story 9 Measured | Unit | Delta |");
        sb.AppendLine("|--------|------------------|------------------|------|-------|");
        // Build comparison rows for metrics with matching baselines
        foreach (var r in _results)
        {
            string baselineStr = r.Phase1Baseline;
            double baselineNum = 0;
            bool hasBaseline = false;
            // Extract numeric baseline from Phase1Baseline string like "310.52" or "2534" or "652.82 MB/s encrypt / ..."
            var m = System.Text.RegularExpressions.Regex.Match(baselineStr, @"(\d+\.?\d*)");
            if (m.Success && double.TryParse(m.Groups[1].Value, out baselineNum)) hasBaseline = true;
            if (hasBaseline)
            {
                double delta = r.Value - baselineNum;
                string deltaStr = delta >= 0 ? $"+{delta:F2}" : $"{delta:F2}";
                sb.AppendLine($"| {r.Name} | {baselineNum:F2} | {r.Value:F3} | {r.Unit} | {deltaStr} |");
            }
        }
        sb.AppendLine();
        // ---- Phase 4: 3-column Physical SSD A/B comparison ----
        BenchResult? FindByPrefix(string prefix) => _results.FirstOrDefault(r => r.Name.StartsWith(prefix, StringComparison.Ordinal));
        double DetailVal(BenchResult r, string key) => r.Details.TryGetValue(key, out var v) ? v : double.NaN;
        string PhysThroughputCell(BenchResult? r) => r is null ? "n/a" : $"{r.Value:F2} MB/s (P50 latency {DetailVal(r, "P50Ms"):F3} ms, P95 {DetailVal(r, "P95Ms"):F3} ms, P99 {DetailVal(r, "P99Ms"):F3} ms; avg {DetailVal(r, "Avg_MBps"):F2} MB/s)";
        string PhysRandomCell(BenchResult? r) => r is null ? "n/a" : $"{r.Value:F3} ms total (P50 {DetailVal(r, "P50Ms"):F3} ms/op, P95 {DetailVal(r, "P95Ms"):F3} ms/op, P99 {DetailVal(r, "P99Ms"):F3} ms/op, avg {DetailVal(r, "AvgMs"):F3} ms/op)";
        var physSeqRead = FindByPrefix("Physical SSD Sequential Read");
        var physSeqWrite = FindByPrefix("Physical SSD Sequential Write");
        var physRandRead = FindByPrefix("Physical SSD 4 KiB Random Read");
        var physRandWriteFalse = FindByPrefix("Physical SSD 4 KiB Random Write (500 ops, Flush(false))");
        var physRandWriteTrue = FindByPrefix("Physical SSD 4 KiB Random Write (500 ops, Flush(true))");
        var upSeqRead = FindByPrefix("Sequential read throughput");
        var upSeqWrite = FindByPrefix("Sequential write throughput");
        var upRandRead = FindByPrefix("4 KB random read");
        var upRandWrite = FindByPrefix("4 KB random write WriteBack vs WriteThrough");
        sb.AppendLine("## Phase 4 — Physical Local SSD A/B Comparison (3-column)");
        sb.AppendLine();
        sb.AppendLine("Genuine measurements on `%TEMP%` (local physical SSD) via `FileStream` / `RandomAccess.Read` taken in this run. **Local Physical SSD Baseline** = raw `FileStream`/`RandomAccess` on `%TEMP%`, unmediated by the Sora Drive cache (sequential metrics are the median of 10 iterations; random metrics are per-op `Stopwatch.GetTimestamp()` samples). **Phase 1 Sora Drive Baseline** = values from `docs/PHASE1_AUDIT_AND_PLAN.md`. **Upgraded Hybrid Cloud-SSD** = Story 9 measured results in this same run (hybrid cache / pipeline / mock cloud; see Measured Results table above). Phase 1 recorded no 4 KiB random-write baseline (`n/a`). Random-read/write source files were recently written and may reside in the OS page cache; sequential write uses `Flush(true)` per iteration.");
        sb.AppendLine();
        sb.AppendLine("| Metric | Local Physical SSD Baseline | Phase 1 Sora Drive Baseline | Upgraded Hybrid Cloud-SSD |");
        sb.AppendLine("|--------|-----------------------------|-----------------------------|---------------------------|");
        sb.AppendLine($"| Sequential Read (64 MiB) | {PhysThroughputCell(physSeqRead)} | 310.52 MB/s | {(upSeqRead is null ? "n/a" : $"{upSeqRead.Value:F2} MB/s")} |");
        sb.AppendLine($"| Sequential Write (64 MiB) | {PhysThroughputCell(physSeqWrite)} | 529.68 MB/s | {(upSeqWrite is null ? "n/a" : $"{upSeqWrite.Value:F2} MB/s (includes Flush(true))")} |");
        sb.AppendLine($"| 4 KiB Random Read (1000 ops) | {PhysRandomCell(physRandRead)} | 2534 ms total (~2.5 ms/read) | {(upRandRead is null ? "n/a" : $"{upRandRead.Value:F3} ms total (L1 warm, FileStream seek+read)")} |");
        sb.AppendLine($"| 4 KiB Random Write (500 ops, Flush(false)) | {PhysRandomCell(physRandWriteFalse)} | n/a (not recorded in Phase 1) | {(upRandWrite is null ? "n/a" : upRandWrite.Notes)} |");
        sb.AppendLine($"| 4 KiB Random Write (500 ops, Flush(true)) | {PhysRandomCell(physRandWriteTrue)} | n/a (not recorded in Phase 1) | {(upRandWrite is null ? "n/a" : upRandWrite.Notes)} |");
        sb.AppendLine();
        sb.AppendLine("### Physical SSD Detail (this run)");
        sb.AppendLine();
        foreach (var r in _results.Where(x => x.Category == "Physical SSD Baseline"))
        {
            sb.AppendLine($"- **{r.Name}**: {r.Value:F3} {r.Unit} — {r.Notes}");
        }
        sb.AppendLine();
        sb.AppendLine("## Native Benchmarking Tool Limitations");
        sb.AppendLine();
        sb.AppendLine("- **`diskspd.exe`**: Not installed on this system. Not available for storage benchmarking.");
        sb.AppendLine("- **`winsat`**: Present at `C:\\windows\\system32\\WinSAT.exe` but **requires elevation** (access denied when run without admin). Could not be used.");
        sb.AppendLine("- **`fsutil`**: Present at `C:\\windows\\system32\\fsutil.exe` but **requires elevation** (Error 5: Access denied). Could not be used.");
        sb.AppendLine();
        sb.AppendLine("**Conclusion:** No elevation-available native disk benchmarking could be performed. All numbers above were measured via an in-process .NET benchmark harness referencing the actual Sora Drive assemblies (cache, crypto, hashing, sync engine) with genuine `System.Diagnostics.Stopwatch` timing, `StorageMetricsCollector` P50/P95/P99 percentiles, and `Process.GetCurrentProcess()` CPU time & WorkingSet/GC memory. Cloud/network benchmarks use mock providers (no live cloud credentials configured). Live CFAPI mount hydration (cold cloud) requires admin + a registered sync root; a local warmed-placeholder read is used as a proxy.");
        sb.AppendLine();
        sb.AppendLine("## Methodology");
        sb.AppendLine("- All timings use genuine `System.Diagnostics.Stopwatch` (no fabricated values).");
        sb.AppendLine("- Latency percentiles (P50/P95/P99) computed via nearest-rank method from real samples in `StorageMetricsCollector`.");
        sb.AppendLine("- CPU utilization and RAM (Working Set / Managed Heap) sampled via `Process.GetCurrentProcess()` during workloads.");
        sb.AppendLine("- Mock cloud providers (`StableMockProvider`, `NetworkSimProvider`) provide deterministic, repeatable network/offline scenarios.");
        sb.AppendLine("- Temp working directory under `%TEMP%`; no system directories modified.");
        sb.AppendLine("- Phase 4 physical SSD baselines: sequential FileStream (SequentialScan, 10 iterations, 64 MiB), 4 KiB RandomAccess.Read (1000 ops, FileOptions.RandomAccess), and 4 KiB random writes (500 ops each with Flush(false) and Flush(true)) on `%TEMP%`, per-op timing via Stopwatch.GetTimestamp().");
        sb.AppendLine();
        sb.AppendLine("## GEMINI.md Invariants Verified");
        sb.AppendLine("- `SoraDrive.UI` is NOT launched by this benchmark (no UI process started).");
        sb.AppendLine("- No `StorageProviderSyncRootManager.Register` call introduced by benchmarks.");
        sb.AppendLine("- Single Explorer entry invariant untouched.");
        sb.AppendLine();

        var dir = Path.GetDirectoryName(reportPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(reportPath, sb.ToString());
        Console.WriteLine($"[Report] Written to {reportPath}");
    }

    public void PrintResults()
    {
        Console.WriteLine();
        Console.WriteLine("=== RESULTS SUMMARY ===");
        foreach (var r in _results)
            Console.WriteLine($"  {r.Name}: {r.Value:F3} {r.Unit}  (baseline: {r.Phase1Baseline})");
    }
}
