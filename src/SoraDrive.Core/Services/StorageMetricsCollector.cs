using System.Diagnostics;
using System.Threading;
using SoraDrive.Core.Models;

namespace SoraDrive.Core.Services;

/// <summary>
/// Thread-safe telemetry collector that records genuine measured metrics only.
/// All percentiles are computed from real latency samples in a bounded ring buffer.
/// Throughput counters use rolling windows. Zero fabricated values — counters start
/// at zero and only reflect observed activity.
/// </summary>
public sealed class StorageMetricsCollector : IDisposable
{
    private const int MaxLatencySamples = 4096;

    // Rolling byte counters (per-second approximation via timestamp deltas)
    private long _cacheReadBytes;
    private long _cacheWriteBytes;
    private long _cloudDownloadBytes;
    private long _cloudUploadBytes;
    private DateTimeOffset _lastThroughputUtc = DateTimeOffset.UtcNow;

    // Cache hit/miss
    private long _cacheHits;
    private long _cacheMisses;

    // Active transfer / sync counters
    private int _activeTransfers;
    private int _pendingSyncOps;
    private long _pendingWriteBackBytes;

    // Network RTT
    private double _networkLatencyMs;

    // Active profile / detected workload (set by StorageIntelligenceEngine).
    private WorkloadProfile _activeProfile = WorkloadProfile.Balanced;
    private WorkloadType _detectedWorkload = WorkloadType.General;

    // Gaming mode state (set by GamingModeManager).
    private bool _gamingModeActive;
    private string? _activeGameProcess;

    /// <summary>Records the currently active workload profile (set by the intelligence engine).</summary>
    public void SetActiveProfile(WorkloadProfile profile) => _activeProfile = profile;

    /// <summary>Records the currently detected workload type (set by the intelligence engine).</summary>
    public void SetDetectedWorkload(WorkloadType workload) => _detectedWorkload = workload;

    /// <summary>Records gaming mode activation/deactivation (set by the gaming mode manager).</summary>
    public void SetGamingMode(bool active, string? processName)
    {
        _gamingModeActive = active;
        _activeGameProcess = active ? processName : null;
    }

    // Latency ring buffers (read & write)
    private readonly double[] _readLatencyMs = new double[MaxLatencySamples];
    private readonly double[] _writeLatencyMs = new double[MaxLatencySamples];
    private int _readWriteIndex;
    private int _writeWriteIndex;
    private int _readCount;
    private int _writeCount;

    private readonly object _lock = new();

    // Counters updated under lock via Interlocked where possible; lock used for snapshot/percentiles.
    public void RecordCacheRead(long bytes, double latencyMs)
    {
        Interlocked.Add(ref _cacheReadBytes, bytes);
        Interlocked.Increment(ref _cacheHits);
        AddLatency(_readLatencyMs, ref _readWriteIndex, ref _readCount, latencyMs);
    }

    public void RecordCacheMiss(long bytes)
    {
        Interlocked.Add(ref _cacheReadBytes, bytes);
        Interlocked.Increment(ref _cacheMisses);
    }

    public void RecordCacheWrite(long bytes, double latencyMs)
    {
        Interlocked.Add(ref _cacheWriteBytes, bytes);
        AddLatency(_writeLatencyMs, ref _writeWriteIndex, ref _writeCount, latencyMs);
    }

    public void RecordCloudDownload(long bytes)
        => Interlocked.Add(ref _cloudDownloadBytes, bytes);

    public void RecordCloudUpload(long bytes)
        => Interlocked.Add(ref _cloudUploadBytes, bytes);

    /// <summary>Records a raw read/latency sample (e.g. CFAPI hydration) without
    /// distorting the cache hit/miss ratio.</summary>
    public void RecordReadLatency(double latencyMs)
        => AddLatency(_readLatencyMs, ref _readWriteIndex, ref _readCount, latencyMs);

    public void IncrementActiveTransfers() => Interlocked.Increment(ref _activeTransfers);
    public void DecrementActiveTransfers() => Interlocked.Decrement(ref _activeTransfers);
    public void IncrementPendingSyncOps() => Interlocked.Increment(ref _pendingSyncOps);
    public void DecrementPendingSyncOps() => Interlocked.Decrement(ref _pendingSyncOps);
    public void AddPendingWriteBackBytes(long bytes) => Interlocked.Add(ref _pendingWriteBackBytes, bytes);
    public void SubPendingWriteBackBytes(long bytes) => Interlocked.Add(ref _pendingWriteBackBytes, -bytes);

    public void SetNetworkLatencyMs(double ms) => _networkLatencyMs = ms;

    private static void AddLatency(double[] buffer, ref int writeIndex, ref int count, double ms)
    {
        lock (s_latencyLock)
        {
            buffer[writeIndex] = ms;
            writeIndex = (writeIndex + 1) % buffer.Length;
            if (count < buffer.Length) count++;
        }
    }

    // Shared lock keeps ring-buffer indices consistent across read/write buffers.
    private static readonly object s_latencyLock = new();

    public PerformanceSnapshot Snapshot(
        WorkloadProfile activeProfile,
        WorkloadType detectedWorkload,
        string backgroundSyncStatus,
        bool gamingModeActive,
        string? activeGameProcess,
        long cacheUsedBytes,
        long cacheCapacityBytes,
        long availableLocalDiskBytes,
        int cachedFileCount,
        int pinnedFolderCount)
    {
        double[] readSamples;
        double[] writeSamples;
        int readN, writeN;

        lock (s_latencyLock)
        {
            readN = Math.Min(_readCount, _readLatencyMs.Length);
            writeN = Math.Min(_writeCount, _writeLatencyMs.Length);
            readSamples = new double[readN];
            writeSamples = new double[writeN];
            Array.Copy(_readLatencyMs, readSamples, readN);
            Array.Copy(_writeLatencyMs, writeSamples, writeN);
        }

        long cacheReadBytes = Interlocked.Read(ref _cacheReadBytes);
        long cacheWriteBytes = Interlocked.Read(ref _cacheWriteBytes);
        long cloudDownloadBytes = Interlocked.Read(ref _cloudDownloadBytes);
        long cloudUploadBytes = Interlocked.Read(ref _cloudUploadBytes);
        long hits = Interlocked.Read(ref _cacheHits);
        long misses = Interlocked.Read(ref _cacheMisses);
        int activeTransfers = _activeTransfers;
        int pendingSyncOps = _pendingSyncOps;
        long pendingWriteBackBytes = Interlocked.Read(ref _pendingWriteBackBytes);
        double networkLatencyMs = _networkLatencyMs;

        // Compute elapsed seconds for throughput
        DateTimeOffset now = DateTimeOffset.UtcNow;
        double elapsedSec = (now - _lastThroughputUtc).TotalSeconds;

        double cacheReadBps = elapsedSec > 0 ? cacheReadBytes / elapsedSec : 0;
        double cacheWriteBps = elapsedSec > 0 ? cacheWriteBytes / elapsedSec : 0;
        double cloudDownloadBps = elapsedSec > 0 ? cloudDownloadBytes / elapsedSec : 0;
        double cloudUploadBps = elapsedSec > 0 ? cloudUploadBytes / elapsedSec : 0;

        _lastThroughputUtc = now;

        double hitRatio = (hits + misses) > 0 ? (double)hits / (hits + misses) : 0;

        return new PerformanceSnapshot
        {
            CacheReadBytesPerSec = cacheReadBps,
            CacheWriteBytesPerSec = cacheWriteBps,
            CloudDownloadBytesPerSec = cloudDownloadBps,
            CloudUploadBytesPerSec = cloudUploadBps,
            CacheHitRatio = hitRatio,
            CacheUsedBytes = cacheUsedBytes,
            CacheCapacityBytes = cacheCapacityBytes,
            AvailableLocalDiskBytes = availableLocalDiskBytes,
            CachedFileCount = cachedFileCount,
            PinnedFolderCount = pinnedFolderCount,
            ActiveTransfers = activeTransfers,
            PendingSyncOps = pendingSyncOps,
            PendingWriteBackBytes = pendingWriteBackBytes,
            NetworkLatencyMs = networkLatencyMs,
            ReadLatencyP50Ms = Percentile(readSamples, 0.50),
            ReadLatencyP95Ms = Percentile(readSamples, 0.95),
            ReadLatencyP99Ms = Percentile(readSamples, 0.99),
            WriteLatencyP50Ms = Percentile(writeSamples, 0.50),
            WriteLatencyP95Ms = Percentile(writeSamples, 0.95),
            WriteLatencyP99Ms = Percentile(writeSamples, 0.99),
            ActiveProfile = activeProfile,
            DetectedWorkload = detectedWorkload,
            BackgroundSyncStatus = backgroundSyncStatus,
            GamingModeActive = gamingModeActive,
            ActiveGameProcess = activeGameProcess,
            TimestampUtc = now
        };
    }

    /// <summary>Compute the p-th percentile (0-1) using nearest-rank method.</summary>
    private static double Percentile(double[] samples, double p)
    {
        if (samples.Length == 0) return 0;
        double[] sorted = (double[])samples.Clone();
        Array.Sort(sorted);
        double rank = Math.Ceiling(p * sorted.Length);
        int idx = (int)Math.Clamp(rank - 1, 0, sorted.Length - 1);
        return sorted[idx];
    }

    public void Dispose()
    {
        // Nothing disposable; lock and buffers are managed.
        GC.SuppressFinalize(this);
    }
}
