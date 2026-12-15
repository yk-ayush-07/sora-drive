using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using SoraDrive.Core.Models;
using Xunit;

namespace SoraDrive.Core.Tests;

public class SoraDriveConfigTests
{
    [Fact]
    public void Defaults_AreSensibleAndBackwardCompatible()
    {
        var config = new SoraDriveConfig();

        Assert.Equal(WorkloadProfile.Balanced, config.WorkloadProfile);
        Assert.Equal(CacheWriteMode.WriteBack, config.WriteMode);
        Assert.True(config.EncryptCacheAtRest);
        Assert.True(config.EnableCacheCompression);
        Assert.Equal(256L * 1024 * 1024, config.MaxMemoryCacheBytes);
        Assert.Equal(0, config.MaxUploadBandwidthKbps);
        Assert.Equal(0, config.MaxDownloadBandwidthKbps);
        Assert.Empty(config.PinnedPaths);
        Assert.Empty(config.PinnedGames);
        Assert.True(config.EnableAutoGameDetection);
        Assert.Equal(64 * 1024, config.ChunkSizeTierSmallBytes);
        Assert.Equal(512 * 1024, config.ChunkSizeTierMediumBytes);
        Assert.Equal(4L * 1024 * 1024, config.ChunkSizeTierLargeBytes);
        Assert.Equal(2L * 1024 * 1024 * 1024, config.MinFreeDiskSpaceBytes);

        // Original properties still have their defaults
        Assert.True(config.EncryptionEnabled);
        Assert.Equal(2L * 1024 * 1024 * 1024, config.MaxCacheBytes);
        Assert.Equal(4 * 1024 * 1024, config.ReadAheadBytes);
    }

    [Fact]
    public void JsonDeserialization_PreservesExistingConfig_WithNewDefaults()
    {
        // Simulate an old config.json without any Story 1 properties
        string oldJson = """
        {
          "SyncRootPath": "C:\\Old\\SoraDrive",
          "MaxCacheBytes": 4294967296,
          "ReadAheadBytes": 4194304,
          "EncryptionEnabled": true,
          "IsSyncPaused": false,
          "EnableVideoBackdrop": true,
          "VirtualDriveLetter": null,
          "UpdateManifestUrl": null,
          "Accounts": []
        }
        """;

        var config = JsonSerializer.Deserialize<SoraDriveConfig>(oldJson);

        Assert.NotNull(config);
        Assert.Equal(@"C:\Old\SoraDrive", config!.SyncRootPath);
        Assert.Equal(4L * 1024 * 1024 * 1024, config.MaxCacheBytes);

        // New Story 1 properties should fall back to defaults
        Assert.Equal(WorkloadProfile.Balanced, config.WorkloadProfile);
        Assert.Equal(CacheWriteMode.WriteBack, config.WriteMode);
        Assert.True(config.EncryptCacheAtRest);
        Assert.True(config.EnableCacheCompression);
        Assert.Equal(256L * 1024 * 1024, config.MaxMemoryCacheBytes);
    }

    [Fact]
    public void JsonSerialization_RoundTrip_IncludesNewProperties()
    {
        var config = new SoraDriveConfig
        {
            WorkloadProfile = WorkloadProfile.Gaming,
            WriteMode = CacheWriteMode.WriteThrough,
            EncryptCacheAtRest = false,
            EnableCacheCompression = false,
            MaxMemoryCacheBytes = 512L * 1024 * 1024,
            MaxUploadBandwidthKbps = 10000,
            MaxDownloadBandwidthKbps = 50000,
            PinnedPaths = ["C:\\Games", "D:\\Media"],
            PinnedGames =
            [
                new PinnedGameEntry { FolderPath = "C:\\Games\\Cyberpunk", GameName = "Cyberpunk 2077", Enabled = true },
                new PinnedGameEntry { FolderPath = "D:\\Games\\EldenRing", GameName = "Elden Ring", Enabled = false }
            ],
            EnableAutoGameDetection = false,
            ChunkSizeTierSmallBytes = 32 * 1024,
            ChunkSizeTierMediumBytes = 256 * 1024,
            ChunkSizeTierLargeBytes = 2L * 1024 * 1024,
            MinFreeDiskSpaceBytes = 512L * 1024 * 1024 * 1024
        };

        string json = JsonSerializer.Serialize(config);
        var roundTripped = JsonSerializer.Deserialize<SoraDriveConfig>(json);

        Assert.NotNull(roundTripped);
        Assert.Equal(WorkloadProfile.Gaming, roundTripped!.WorkloadProfile);
        Assert.Equal(CacheWriteMode.WriteThrough, roundTripped.WriteMode);
        Assert.False(roundTripped.EncryptCacheAtRest);
        Assert.False(roundTripped.EnableCacheCompression);
        Assert.Equal(512L * 1024 * 1024, roundTripped.MaxMemoryCacheBytes);
        Assert.Equal(10000, roundTripped.MaxUploadBandwidthKbps);
        Assert.Equal(50000, roundTripped.MaxDownloadBandwidthKbps);
        Assert.Equal(2, roundTripped.PinnedPaths.Count);
        Assert.Contains("C:\\Games", roundTripped.PinnedPaths);
        Assert.Equal(2, roundTripped.PinnedGames.Count);
        Assert.Equal("Cyberpunk 2077", roundTripped.PinnedGames[0].GameName);
        Assert.False(roundTripped.EnableAutoGameDetection);
        Assert.Equal(32 * 1024, roundTripped.ChunkSizeTierSmallBytes);
        Assert.Equal(512L * 1024 * 1024 * 1024, roundTripped.MinFreeDiskSpaceBytes);
    }

    [Fact]
    public void CaseInsensitiveDeserialization_WorksWithVaryingCasing()
    {
        string json = """
        {
          "workloadprofile": "Creator",
          "writemode": "WriteThrough",
          "encryptcacheatrest": false,
          "maxmemorycachebytes": 134217728
        }
        """;

        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() }
        };
        var config = JsonSerializer.Deserialize<SoraDriveConfig>(json, options);

        Assert.Equal(WorkloadProfile.Creator, config!.WorkloadProfile);
        Assert.Equal(CacheWriteMode.WriteThrough, config.WriteMode);
        Assert.False(config.EncryptCacheAtRest);
        Assert.Equal(128L * 1024 * 1024, config.MaxMemoryCacheBytes);
    }

    [Fact]
    public void PinnedGameEntry_Serialization_RoundTrips()
    {
        var entry = new PinnedGameEntry
        {
            FolderPath = @"C:\Games\TestGame",
            GameName = "Test Game",
            Enabled = true
        };

        string json = JsonSerializer.Serialize(entry);
        var roundTripped = JsonSerializer.Deserialize<PinnedGameEntry>(json);

        Assert.NotNull(roundTripped);
        Assert.Equal(@"C:\Games\TestGame", roundTripped!.FolderPath);
        Assert.Equal("Test Game", roundTripped.GameName);
        Assert.True(roundTripped.Enabled);
    }

    [Fact]
    public void PerformanceSnapshot_DefaultValues_AreZeroFabricated()
    {
        var snapshot = new PerformanceSnapshot();

        // All throughput counters start at zero — no fabricated values
        Assert.Equal(0, snapshot.CacheReadBytesPerSec);
        Assert.Equal(0, snapshot.CacheWriteBytesPerSec);
        Assert.Equal(0, snapshot.CloudDownloadBytesPerSec);
        Assert.Equal(0, snapshot.CloudUploadBytesPerSec);

        // Latency percentiles start at zero until real samples are recorded
        Assert.Equal(0, snapshot.ReadLatencyP50Ms);
        Assert.Equal(0, snapshot.ReadLatencyP95Ms);
        Assert.Equal(0, snapshot.ReadLatencyP99Ms);
        Assert.Equal(0, snapshot.WriteLatencyP50Ms);
        Assert.Equal(0, snapshot.WriteLatencyP95Ms);
        Assert.Equal(0, snapshot.WriteLatencyP99Ms);

        // Counters start at zero
        Assert.Equal(0, snapshot.CacheHitRatio);
        Assert.Equal(0, snapshot.CacheUsedBytes);
        Assert.Equal(0, snapshot.ActiveTransfers);
        Assert.Equal(0, snapshot.PendingSyncOps);
        Assert.Equal(0, snapshot.PendingWriteBackBytes);
        Assert.Equal(0, snapshot.NetworkLatencyMs);
        Assert.False(snapshot.GamingModeActive);
        Assert.Null(snapshot.ActiveGameProcess);
    }
}
