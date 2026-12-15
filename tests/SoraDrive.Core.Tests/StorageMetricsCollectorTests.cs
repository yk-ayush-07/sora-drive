using SoraDrive.Core.Models;
using SoraDrive.Core.Services;
using Xunit;

namespace SoraDrive.Core.Tests;

public class StorageMetricsCollectorTests : IDisposable
{
    private readonly StorageMetricsCollector _collector = new();

    public void Dispose()
    {
        _collector.Dispose();
    }

    [Fact]
    public void DefaultSnapshot_AllZeros_NoFabricatedValues()
    {
        var snap = _collector.Snapshot(
            WorkloadProfile.Balanced,
            WorkloadType.General,
            "Idle",
            gamingModeActive: false,
            activeGameProcess: null,
            cacheUsedBytes: 0,
            cacheCapacityBytes: 0,
            availableLocalDiskBytes: 0,
            cachedFileCount: 0,
            pinnedFolderCount: 0);

        Assert.Equal(0, snap.CacheReadBytesPerSec);
        Assert.Equal(0, snap.CacheWriteBytesPerSec);
        Assert.Equal(0, snap.CloudDownloadBytesPerSec);
        Assert.Equal(0, snap.CloudUploadBytesPerSec);
        Assert.Equal(0, snap.CacheHitRatio);
        Assert.Equal(0, snap.CacheUsedBytes);
        Assert.Equal(0, snap.CacheCapacityBytes);
        Assert.Equal(0, snap.AvailableLocalDiskBytes);
        Assert.Equal(0, snap.CachedFileCount);
        Assert.Equal(0, snap.PinnedFolderCount);
        Assert.Equal(0, snap.ActiveTransfers);
        Assert.Equal(0, snap.PendingSyncOps);
        Assert.Equal(0, snap.PendingWriteBackBytes);
        Assert.Equal(0, snap.NetworkLatencyMs);
        Assert.Equal(0, snap.ReadLatencyP50Ms);
        Assert.Equal(0, snap.ReadLatencyP95Ms);
        Assert.Equal(0, snap.ReadLatencyP99Ms);
        Assert.Equal(0, snap.WriteLatencyP50Ms);
        Assert.Equal(0, snap.WriteLatencyP95Ms);
        Assert.Equal(0, snap.WriteLatencyP99Ms);
        Assert.Equal(WorkloadProfile.Balanced, snap.ActiveProfile);
        Assert.Equal(WorkloadType.General, snap.DetectedWorkload);
        Assert.Equal("Idle", snap.BackgroundSyncStatus);
        Assert.False(snap.GamingModeActive);
        Assert.Null(snap.ActiveGameProcess);
    }

    [Fact]
    public void Percentile_EmptySamples_ReturnsZero()
    {
        // Verified through default snapshot — no samples = 0 percentiles
        var snap = _collector.Snapshot(
            WorkloadProfile.Balanced, WorkloadType.General, "Idle",
            false, null, 0, 0, 0, 0, 0);
        Assert.Equal(0, snap.ReadLatencyP50Ms);
        Assert.Equal(0, snap.WriteLatencyP99Ms);
    }

    [Fact]
    public void Percentile_SingleSample_ReturnsThatSample()
    {
        _collector.RecordCacheRead(1000, 5.5);
        _collector.RecordCacheWrite(2000, 10.0);

        var snap = _collector.Snapshot(
            WorkloadProfile.Performance, WorkloadType.Gaming, "Active",
            true, "game.exe", 1000, 2000, 50000, 5, 1);

        Assert.Equal(5.5, snap.ReadLatencyP50Ms);
        Assert.Equal(5.5, snap.ReadLatencyP95Ms);
        Assert.Equal(5.5, snap.ReadLatencyP99Ms);
        Assert.Equal(10.0, snap.WriteLatencyP50Ms);
        Assert.Equal(10.0, snap.WriteLatencyP95Ms);
        Assert.Equal(10.0, snap.WriteLatencyP99Ms);
        Assert.True(snap.GamingModeActive);
        Assert.Equal("game.exe", snap.ActiveGameProcess);
    }

    [Fact]
    public void Percentile_MultipleSamples_ComputesCorrectNearestRank()
    {
        // Record 10 read latencies: 1..10 ms
        for (int i = 1; i <= 10; i++)
            _collector.RecordCacheRead(100, i);

        var snap = _collector.Snapshot(
            WorkloadProfile.Balanced, WorkloadType.General, "Idle",
            false, null, 0, 0, 0, 0, 0);

        // Nearest-rank: P50 = ceil(0.5 * 10) = 5th value = 5
        // P95 = ceil(0.95 * 10) = 10th value = 10
        // P99 = ceil(0.99 * 10) = 10th value = 10
        Assert.Equal(5, snap.ReadLatencyP50Ms);
        Assert.Equal(10, snap.ReadLatencyP95Ms);
        Assert.Equal(10, snap.ReadLatencyP99Ms);
    }

    [Fact]
    public void CacheHitRatio_ComputesFromHitsAndMisses()
    {
        _collector.RecordCacheRead(1000, 1.0);   // hit
        _collector.RecordCacheRead(1000, 1.0);   // hit
        _collector.RecordCacheRead(1000, 1.0);   // hit
        _collector.RecordCacheMiss(500);         // miss
        _collector.RecordCacheMiss(500);         // miss

        var snap = _collector.Snapshot(
            WorkloadProfile.Balanced, WorkloadType.General, "Idle",
            false, null, 0, 0, 0, 0, 0);

        Assert.Equal(0.6, snap.CacheHitRatio); // 3 hits / 5 total
    }

    [Fact]
    public void CacheHitRatio_NoRequests_ReturnsZero()
    {
        var snap = _collector.Snapshot(
            WorkloadProfile.Balanced, WorkloadType.General, "Idle",
            false, null, 0, 0, 0, 0, 0);
        Assert.Equal(0, snap.CacheHitRatio);
    }

    [Fact]
    public async Task ThroughputCounters_AccumulateBytes()
    {
        _collector.RecordCloudDownload(1000);
        _collector.RecordCloudDownload(2000);
        _collector.RecordCloudUpload(500);
        _collector.RecordCloudUpload(500);

        // Allow a small time delta so elapsedSec > 0 for BPS computation
        await Task.Delay(50);

        var snap = _collector.Snapshot(
            WorkloadProfile.Balanced, WorkloadType.General, "Idle",
            false, null, 0, 0, 0, 0, 0);

        Assert.True(snap.CloudDownloadBytesPerSec > 0);
        Assert.True(snap.CloudUploadBytesPerSec > 0);
    }

    [Fact]
    public void ActiveTransferAndSyncOps_CountersTrackCorrectly()
    {
        _collector.IncrementActiveTransfers();
        _collector.IncrementActiveTransfers();
        _collector.IncrementPendingSyncOps();

        var snap = _collector.Snapshot(
            WorkloadProfile.Balanced, WorkloadType.General, "Idle",
            false, null, 0, 0, 0, 0, 0);

        Assert.Equal(2, snap.ActiveTransfers);
        Assert.Equal(1, snap.PendingSyncOps);

        _collector.DecrementActiveTransfers();
        _collector.DecrementPendingSyncOps();

        snap = _collector.Snapshot(
            WorkloadProfile.Balanced, WorkloadType.General, "Idle",
            false, null, 0, 0, 0, 0, 0);

        Assert.Equal(1, snap.ActiveTransfers);
        Assert.Equal(0, snap.PendingSyncOps);
    }

    [Fact]
    public void PendingWriteBackBytes_TracksAccumulatedDirtyBytes()
    {
        _collector.AddPendingWriteBackBytes(1024);
        _collector.AddPendingWriteBackBytes(2048);
        _collector.SubPendingWriteBackBytes(512);

        var snap = _collector.Snapshot(
            WorkloadProfile.Balanced, WorkloadType.General, "Idle",
            false, null, 0, 0, 0, 0, 0);

        Assert.Equal(2560, snap.PendingWriteBackBytes);
    }

    [Fact]
    public void NetworkLatency_TracksLastSetValue()
    {
        _collector.SetNetworkLatencyMs(42.5);

        var snap = _collector.Snapshot(
            WorkloadProfile.Balanced, WorkloadType.General, "Idle",
            false, null, 0, 0, 0, 0, 0);

        Assert.Equal(42.5, snap.NetworkLatencyMs);
    }

    [Fact]
    public void AllWorkloadProfilesAndTypes_SerializeCorrectly()
    {
        foreach (WorkloadProfile profile in Enum.GetValues<WorkloadProfile>())
        foreach (WorkloadType type in Enum.GetValues<WorkloadType>())
        {
            var snap = _collector.Snapshot(
                profile, type, "Syncing", true, "proc.exe",
                100, 200, 300, 1, 2);

            Assert.Equal(profile, snap.ActiveProfile);
            Assert.Equal(type, snap.DetectedWorkload);
            Assert.Equal("Syncing", snap.BackgroundSyncStatus);
            Assert.True(snap.GamingModeActive);
            Assert.Equal("proc.exe", snap.ActiveGameProcess);
        }
    }
}
