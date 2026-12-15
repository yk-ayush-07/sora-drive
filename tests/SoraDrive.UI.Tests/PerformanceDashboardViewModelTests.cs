using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using SoraDrive.Core.Models;
using SoraDrive.UI.ViewModels;
using Xunit;

namespace SoraDrive.UI.Tests;

public class PerformanceDashboardViewModelTests
{
    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static PerformanceSnapshot MakeSnapshot(
        double cacheReadBps = 0,
        double cloudDownloadBps = 0,
        double cloudUploadBps = 0,
        double hitRatio = 0,
        long cacheUsed = 0,
        long cacheCapacity = 0,
        long availableDisk = 0,
        int cachedFiles = 0,
        int pinnedFolders = 0,
        int activeTransfers = 0,
        int pendingSyncOps = 0,
        long pendingWriteBack = 0,
        double networkLatency = 0,
        double readP50 = 0,
        double readP95 = 0,
        double readP99 = 0,
        double writeP50 = 0,
        double writeP95 = 0,
        double writeP99 = 0,
        WorkloadProfile profile = WorkloadProfile.Balanced,
        WorkloadType workload = WorkloadType.General,
        string backgroundStatus = "Idle",
        bool gamingMode = false,
        string? activeGameProcess = null)
        => new()
        {
            CacheReadBytesPerSec = cacheReadBps,
            CloudDownloadBytesPerSec = cloudDownloadBps,
            CloudUploadBytesPerSec = cloudUploadBps,
            CacheHitRatio = hitRatio,
            CacheUsedBytes = cacheUsed,
            CacheCapacityBytes = cacheCapacity,
            AvailableLocalDiskBytes = availableDisk,
            CachedFileCount = cachedFiles,
            PinnedFolderCount = pinnedFolders,
            ActiveTransfers = activeTransfers,
            PendingSyncOps = pendingSyncOps,
            PendingWriteBackBytes = pendingWriteBack,
            NetworkLatencyMs = networkLatency,
            ReadLatencyP50Ms = readP50,
            ReadLatencyP95Ms = readP95,
            ReadLatencyP99Ms = readP99,
            WriteLatencyP50Ms = writeP50,
            WriteLatencyP95Ms = writeP95,
            WriteLatencyP99Ms = writeP99,
            ActiveProfile = profile,
            DetectedWorkload = workload,
            BackgroundSyncStatus = backgroundStatus,
            GamingModeActive = gamingMode,
            ActiveGameProcess = activeGameProcess
        };

    private static SyncStatusSnapshot MakeStatus(
        long spaceSaved = 0,
        long cacheMax = 0,
        int activeUploads = 0)
        => new(false, false, spaceSaved, 0, 0, cacheMax, activeUploads, [], null);

    // ------------------------------------------------------------------
    // Idle / default snapshot -> genuine zero values
    // ------------------------------------------------------------------

    [Fact]
    public void DefaultSnapshot_DisplaysGenuineZeros_NoFabricatedMetrics()
    {
        var vm = new PerformanceDashboardViewModel(
            new PerformanceSnapshot(),
            new SyncStatusSnapshot(false, false, 0, 0, 0, 0, 0, [], null),
            [],
            new Dictionary<string, GameReadinessReport>());

        // Throughput metrics start at zero (never fabricated).
        Assert.Equal("0 B/s", vm.CacheReadSpeed);
        Assert.Equal("0 B/s", vm.CacheWriteSpeed);
        Assert.Equal("0 B/s", vm.CloudDownloadSpeed);
        Assert.Equal("0 B/s", vm.CloudUploadSpeed);

        // Hit ratio 0%.
        Assert.Equal("0%", vm.CacheHitRatio);

        // Cache utilization 0% when capacity is zero.
        Assert.Equal("0%", vm.CacheUtilizationPercent);
        Assert.Equal("0 B / 0 B", vm.CacheUtilizationBytes);

        // Counters zero.
        Assert.Equal("0", vm.ActiveTransfers);
        Assert.Equal("0", vm.PendingSyncOps);

        // Profile / workload default.
        Assert.Equal("Balanced", vm.CurrentWorkloadProfile);
        Assert.Equal("General", vm.DetectedWorkload);

        // Network / latency n/a when no samples.
        Assert.Equal("n/a", vm.NetworkLatency);
        Assert.Equal("n/a", vm.ReadLatencyP50);
        Assert.Equal("n/a", vm.ReadLatencyP95);
        Assert.Equal("n/a", vm.ReadLatencyP99);

        // Gaming inactive, no process.
        Assert.Equal("Inactive", vm.GamingModeActive);
        Assert.Equal("—", vm.ActiveGameProcess);

        // Storage empty / unlimited.
        Assert.Equal("0 B", vm.CloudStorageUsed);
        Assert.Equal("Unlimited", vm.CloudStorageTotal);
        Assert.Equal("n/a", vm.CloudStoragePercent);
        Assert.Equal("0 B", vm.LocalCacheCapacity);
        Assert.Equal("0 B", vm.LocalCacheUsage);
        Assert.Equal("0 B", vm.AvailableLocalDiskSpace);
        Assert.Equal("0", vm.CachedFilesCount);
        Assert.Equal("0", vm.PinnedFoldersCount);
        Assert.Equal("0 B", vm.PendingWriteBackBytes);

        // No pinned games.
        Assert.Empty(vm.PinnedGames);
    }

    // ------------------------------------------------------------------
    // Populated snapshot formatting
    // ------------------------------------------------------------------

    [Fact]
    public void PopulatedSnapshot_FormatsAllMetricsAccurately()
    {
        var snapshot = MakeSnapshot(
            cacheReadBps: 1234567.5,          // ~1.18 MB/s
            cloudDownloadBps: 5242880.0,      // 5 MB/s
            cloudUploadBps: 2621440.0,        // 2.5 MB/s
            hitRatio: 0.725,                  // 72.5%
            cacheUsed: 1_073_741_824,         // 1 GiB
            cacheCapacity: 2_147_483_648,     // 2 GiB
            availableDisk: 53_687_091_200,    // 50 GiB
            cachedFiles: 1234,
            pinnedFolders: 5,
            activeTransfers: 3,
            pendingSyncOps: 7,
            pendingWriteBack: 10485760,       // 10 MiB
            networkLatency: 24.5,
            readP50: 2.5, readP95: 8.0, readP99: 15.0,
            writeP50: 3.0, writeP95: 10.0, writeP99: 20.0,
            profile: WorkloadProfile.Gaming,
            workload: WorkloadType.Gaming,
            backgroundStatus: "Paused",
            gamingMode: true,
            activeGameProcess: "game.exe");

        var status = MakeStatus(spaceSaved: 50L * 1024 * 1024 * 1024, cacheMax: 100L * 1024 * 1024 * 1024, activeUploads: 2);

        var pinned = new List<PinnedGameEntry>
        {
            new() { FolderPath = @"C:\Games\Cyberpunk", GameName = "Cyberpunk", AddedUtc = new System.DateTimeOffset(2026, 12, 1, 10, 0, 0, System.TimeSpan.Zero) }
        };
        var readiness = new Dictionary<string, GameReadinessReport>
        {
            [@"C:\Games\Cyberpunk"] = new GameReadinessReport
            {
                FolderPath = @"C:\Games\Cyberpunk",
                GameName = "Cyberpunk",
                TotalFiles = 100,
                TotalBytes = 50L * 1024 * 1024 * 1024,
                HydratedFiles = 90,
                HydratedBytes = 45L * 1024 * 1024 * 1024,
                MissingFiles = 5,
                CorruptFiles = 0,
                LastVerifiedUtc = new System.DateTimeOffset(2026, 12, 1, 11, 0, 0, System.TimeSpan.Zero)
            }
        };

        var vm = new PerformanceDashboardViewModel(snapshot, status, pinned, readiness);

        // Live metrics.
        Assert.Equal("1.18 MB/s", vm.CacheReadSpeed);
        Assert.Equal("5 MB/s", vm.CloudDownloadSpeed);
        Assert.Equal("2.5 MB/s", vm.CloudUploadSpeed);
        Assert.Equal("72.5%", vm.CacheHitRatio);
        Assert.Equal("50%", vm.CacheUtilizationPercent);
        Assert.Equal("1 GB / 2 GB", vm.CacheUtilizationBytes);
        Assert.Equal("3", vm.ActiveTransfers);
        Assert.Equal("7", vm.PendingSyncOps);
        Assert.Equal("Gaming", vm.CurrentWorkloadProfile);
        Assert.Equal("Gaming", vm.DetectedWorkload);
        Assert.Equal("24.5 ms", vm.NetworkLatency);
        Assert.Equal("2.5 ms", vm.ReadLatencyP50);
        Assert.Equal("8 ms", vm.ReadLatencyP95);
        Assert.Equal("15 ms", vm.ReadLatencyP99);
        Assert.Equal("3 ms", vm.WriteLatencyP50);
        Assert.Equal("10 ms", vm.WriteLatencyP95);
        Assert.Equal("20 ms", vm.WriteLatencyP99);
        Assert.Equal("Paused", vm.BackgroundSyncStatus);

        // Game mode.
        Assert.Equal("Active", vm.GamingModeActive);
        Assert.Equal("game.exe", vm.ActiveGameProcess);
        Assert.Single(vm.PinnedGames);
        Assert.Equal("Cyberpunk", vm.PinnedGames[0].GameName);
        Assert.Equal(@"C:\Games\Cyberpunk", vm.PinnedGames[0].FolderPath);
        Assert.Equal("90 / 100", vm.PinnedGames[0].HydrationProgress);
        Assert.Equal("45 GB / 50 GB", vm.PinnedGames[0].HydrationBytes);
        Assert.Equal("Not Ready", vm.PinnedGames[0].IsReadyText);
        Assert.Equal("Missing 5", vm.PinnedGames[0].ReadinessBadge);

        // Storage.
        Assert.Equal("50 GB", vm.CloudStorageUsed);
        Assert.Equal("100 GB", vm.CloudStorageTotal);
        Assert.Equal("50%", vm.CloudStoragePercent);
        Assert.Equal("2 GB", vm.LocalCacheCapacity);
        Assert.Equal("1 GB", vm.LocalCacheUsage);
        Assert.Equal("50 GB", vm.AvailableLocalDiskSpace);
        Assert.Equal("1234", vm.CachedFilesCount);
        Assert.Equal("5", vm.PinnedFoldersCount);
        Assert.Equal("10 MB", vm.PendingWriteBackBytes);
    }

    [Fact]
    public void ReadyGame_ShowsReadyBadge()
    {
        var snapshot = MakeSnapshot(gamingMode: true, activeGameProcess: "hl2.exe");
        var pinned = new List<PinnedGameEntry>
        {
            new() { FolderPath = @"C:\Games\HL2", GameName = "Half-Life 2" }
        };
        var readiness = new Dictionary<string, GameReadinessReport>
        {
            [@"C:\Games\HL2"] = new GameReadinessReport
            {
                FolderPath = @"C:\Games\HL2",
                GameName = "Half-Life 2",
                TotalFiles = 10,
                TotalBytes = 1_000_000_000,
                HydratedFiles = 10,
                HydratedBytes = 1_000_000_000,
                MissingFiles = 0,
                CorruptFiles = 0
            }
        };

        var vm = new PerformanceDashboardViewModel(snapshot, MakeStatus(), pinned, readiness);

        Assert.True(vm.PinnedGames[0].Report?.IsReady);
        Assert.Equal("Ready", vm.PinnedGames[0].IsReadyText);
        Assert.Equal("Ready", vm.PinnedGames[0].ReadinessBadge);
        Assert.Equal("10 / 10", vm.PinnedGames[0].HydrationProgress);
    }

    [Fact]
    public void NotScannedGame_ShowsUnknownWhenNoReport()
    {
        var vm = new PerformanceDashboardViewModel(
            new PerformanceSnapshot(),
            MakeStatus(),
            new List<PinnedGameEntry> { new() { FolderPath = @"C:\Games\X", GameName = "X" } },
            new Dictionary<string, GameReadinessReport>());

        Assert.Equal("Unknown", vm.PinnedGames[0].ReadinessBadge);
        Assert.Equal("—", vm.PinnedGames[0].HydrationProgress);
        Assert.Equal("Not Ready", vm.PinnedGames[0].IsReadyText);
    }

    // ------------------------------------------------------------------
    // Refresh replaces snapshots and notifies
    // ------------------------------------------------------------------

    [Fact]
    public void Refresh_ReplacesMetrics()
    {
        var vm = new PerformanceDashboardViewModel(
            MakeSnapshot(cacheReadBps: 0),
            MakeStatus(), [], new Dictionary<string, GameReadinessReport>());
        Assert.Equal("0 B/s", vm.CacheReadSpeed);

        vm.Refresh(
            MakeSnapshot(cacheReadBps: 1024 * 1024),   // 1 MB/s
            MakeStatus());

        Assert.Equal("1 MB/s", vm.CacheReadSpeed);
    }

    // ------------------------------------------------------------------
    // ExportMetricsCsv
    // ------------------------------------------------------------------

    [Fact]
    public void ExportMetricsCsv_ProducesParseableCsv_WithExactNumbers()
    {
        var snapshot = MakeSnapshot(
            cacheReadBps: 1000,
            cloudDownloadBps: 2000,
            hitRatio: 0.5,
            cacheUsed: 100,
            cacheCapacity: 200,
            activeTransfers: 1,
            pendingSyncOps: 2,
            networkLatency: 10,
            readP50: 1,
            readP95: 2,
            readP99: 3,
            profile: WorkloadProfile.Performance,
            workload: WorkloadType.VideoEditing,
            backgroundStatus: "Syncing",
            gamingMode: true,
            activeGameProcess: "proc.exe");

        var vm = new PerformanceDashboardViewModel(
            snapshot, MakeStatus(), [], new Dictionary<string, GameReadinessReport>());

        var csv = vm.ExportMetricsCsv(snapshot);

        // Valid parseable CSV: header + rows, each row has 3 comma fields.
        using var reader = new StringReader(csv);
        var header = reader.ReadLine();
        Assert.Equal("Metric,Value,Unit", header);
        int rowCount = 0;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var parts = line.Split(',');
            Assert.True(parts.Length >= 2, $"Row not valid CSV: {line}");
            rowCount++;
        }
        Assert.True(rowCount > 10, "Expected many metric rows");

        // Exact snapshot numbers present.
        Assert.Contains("CacheReadBytesPerSec,1000,bytes/sec", csv);
        Assert.Contains("CloudDownloadBytesPerSec,2000,bytes/sec", csv);
        Assert.Contains("CacheHitRatio,0.5,ratio", csv);
        Assert.Contains("ActiveTransfers,1,count", csv);
        Assert.Contains("NetworkLatencyMs,10,ms", csv);
        Assert.Contains("ReadLatencyP50Ms,1,ms", csv);
        Assert.Contains("ReadLatencyP95Ms,2,ms", csv);
        Assert.Contains("ReadLatencyP99Ms,3,ms", csv);
        Assert.Contains("ActiveProfile,Performance,enum", csv);
        Assert.Contains("DetectedWorkload,VideoEditing,enum", csv);
        Assert.Contains("BackgroundSyncStatus,Syncing,string", csv);
        Assert.Contains("GamingModeActive,True,bool", csv);
        Assert.Contains("ActiveGameProcess,proc.exe,string", csv);
    }

    // ------------------------------------------------------------------
    // ExportMetricsJson
    // ------------------------------------------------------------------

    [Fact]
    public void ExportMetricsJson_ProducesValidJson_WithExactNumbers()
    {
        var snapshot = MakeSnapshot(
            cacheReadBps: 1234.5,
            cloudDownloadBps: 6789.0,
            cacheUsed: 42,
            cacheCapacity: 100,
            profile: WorkloadProfile.Creator,
            gamingMode: true,
            activeGameProcess: "game.exe");

        var vm = new PerformanceDashboardViewModel(
            snapshot, MakeStatus(), [], new Dictionary<string, GameReadinessReport>());

        var json = vm.ExportMetricsJson(snapshot);

        // Parseable JSON.
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.True(root.ValueKind == JsonValueKind.Object);
        Assert.Equal(1234.5, root.GetProperty("CacheReadBytesPerSec").GetDouble());
        Assert.Equal(6789.0, root.GetProperty("CloudDownloadBytesPerSec").GetDouble());
        Assert.Equal(42, root.GetProperty("CacheUsedBytes").GetInt64());
        Assert.Equal(100, root.GetProperty("CacheCapacityBytes").GetInt64());
        Assert.Equal("Creator", root.GetProperty("ActiveProfile").GetString());
        Assert.True(root.GetProperty("GamingModeActive").GetBoolean());
        Assert.Equal("game.exe", root.GetProperty("ActiveGameProcess").GetString());
    }

    // ------------------------------------------------------------------
    // Workload profile & game readiness edge cases
    // ------------------------------------------------------------------

    [Fact]
    public void AllWorkloadProfiles_FormatByName()
    {
        foreach (WorkloadProfile p in Enum.GetValues<WorkloadProfile>())
        {
            var vm = new PerformanceDashboardViewModel(
                MakeSnapshot(profile: p),
                MakeStatus(), [], new Dictionary<string, GameReadinessReport>());
            Assert.Equal(p.ToString(), vm.CurrentWorkloadProfile);
        }
    }

    [Fact]
    public void ZeroCapacityCache_ShowsZeroPercent()
    {
        var snapshot = MakeSnapshot(cacheUsed: 500, cacheCapacity: 0);
        var vm = new PerformanceDashboardViewModel(
            snapshot, MakeStatus(), [], new Dictionary<string, GameReadinessReport>());
        Assert.Equal("0%", vm.CacheUtilizationPercent);
    }

    [Fact]
    public void MissingAndCorrupt_ReflectedInBadge()
    {
        var snapshot = new PerformanceSnapshot();
        var pinned = new List<PinnedGameEntry>
        {
            new() { FolderPath = @"C:\Games\Z", GameName = "Z" }
        };
        var readiness = new Dictionary<string, GameReadinessReport>
        {
            [@"C:\Games\Z"] = new GameReadinessReport
            {
                FolderPath = @"C:\Games\Z",
                GameName = "Z",
                TotalFiles = 4,
                TotalBytes = 400,
                HydratedFiles = 1,
                HydratedBytes = 100,
                MissingFiles = 2,
                CorruptFiles = 1
            }
        };

        var vm = new PerformanceDashboardViewModel(snapshot, MakeStatus(), pinned, readiness);

        Assert.Equal("1 / 4", vm.PinnedGames[0].HydrationProgress);
        Assert.Equal("Missing 2", vm.PinnedGames[0].ReadinessBadge);
        Assert.False(vm.PinnedGames[0].Report!.IsReady);
    }
}
