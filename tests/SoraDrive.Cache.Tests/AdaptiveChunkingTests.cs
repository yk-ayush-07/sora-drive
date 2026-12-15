using System.Security.Cryptography;
using SoraDrive.Core;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;

namespace SoraDrive.Cache.Tests;

public class AdaptiveChunkingTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sora-chunks-{Guid.NewGuid():N}");

    [Fact]
    public void TierSelection_RandomAccessAndDev_PreferSmall()
    {
        var engine = new AdaptiveChunkEngine();
        long small = engine.TierSmallBytes; // 64 KiB

        Assert.Equal(small, engine.SelectTierSize(1024, WorkloadType.RandomAccess, WorkloadProfile.Balanced));
        Assert.Equal(small, engine.SelectTierSize(1024, WorkloadType.SoftwareDevelopment, WorkloadProfile.Balanced));
        Assert.Equal(small, engine.SelectTierSize(small, WorkloadType.General, WorkloadProfile.Balanced));
    }

    [Fact]
    public void TierSelection_SequentialLargeTransferVideo_PreferLarge()
    {
        var engine = new AdaptiveChunkEngine();
        long large = engine.TierLargeBytes; // 4 MiB
        long bigFile = 100L * 1024 * 1024;

        Assert.Equal(large, engine.SelectTierSize(bigFile, WorkloadType.Sequential, WorkloadProfile.Balanced));
        Assert.Equal(large, engine.SelectTierSize(bigFile, WorkloadType.LargeTransfer, WorkloadProfile.Balanced));
        Assert.Equal(large, engine.SelectTierSize(bigFile, WorkloadType.VideoEditing, WorkloadProfile.Balanced));
    }

    [Fact]
    public void TierSelection_Gaming_DependsOnAssetSize()
    {
        var engine = new AdaptiveChunkEngine();
        long medium = engine.TierMediumBytes; // 512 KiB
        long large = engine.TierLargeBytes;   // 4 MiB

        Assert.Equal(large, engine.SelectTierSize(100L * 1024 * 1024, WorkloadType.Gaming, WorkloadProfile.Balanced)); // big pak
        Assert.Equal(medium, engine.SelectTierSize(100L * 1024, WorkloadType.Gaming, WorkloadProfile.Balanced));        // small asset
    }

    [Fact]
    public void TierSelection_DeveloperProfile_PrefersSmaller()
    {
        var engine = new AdaptiveChunkEngine();
        long small = engine.TierSmallBytes;
        long medium = engine.TierMediumBytes;
        long large = engine.TierLargeBytes;

        // A 1 MiB file: Balanced -> medium, Developer -> small (smaller chunks for dev).
        Assert.Equal(medium, engine.SelectTierSize(1L * 1024 * 1024, WorkloadType.General, WorkloadProfile.Balanced));
        Assert.Equal(small, engine.SelectTierSize(1L * 1024 * 1024, WorkloadType.General, WorkloadProfile.Developer));
    }

    [Fact]
    public void PlanChunks_SplitsCorrectly_WithRemainder()
    {
        var engine = new AdaptiveChunkEngine();
        long tier = 4L * 1024 * 1024; // 4 MiB
        long length = 10L * 1024 * 1024; // 10 MiB

        var (count, offsets, lengths) = engine.PlanChunks(length, tier);

        Assert.Equal(3, count);
        Assert.Equal(new long[] { 0, tier, tier * 2 }, offsets);
        Assert.Equal(new long[] { tier, tier, length - tier * 2 }, lengths);
    }

    [Fact]
    public void PlanChunks_Empty_ReturnsZero()
    {
        var engine = new AdaptiveChunkEngine();
        var (count, offsets, lengths) = engine.PlanChunks(0, 4096);
        Assert.Equal(0, count);
        Assert.Empty(offsets);
        Assert.Empty(lengths);
    }

    [Fact]
    public async Task ChunkManifestStore_SaveAndLoad_RoundTrips()
    {
        using var store = new ChunkManifestStore(Path.Combine(_tempDir, "manifests"));
        var manifest = new FileChunkManifest
        {
            FileId = "file1",
            AccountId = "acc1",
            PlaintextLength = 12_000,
            Chunks =
            [
                new ChunkDescriptor { ChunkIndex = 0, Offset = 0, Length = 4096, Sha256 = "aaa", TierSizeBytes = 4096 },
                new ChunkDescriptor { ChunkIndex = 1, Offset = 4096, Length = 4096, Sha256 = "bbb", TierSizeBytes = 4096 },
                new ChunkDescriptor { ChunkIndex = 2, Offset = 8192, Length = 3808, Sha256 = "ccc", TierSizeBytes = 4096 },
            ],
            TotalBytes = 12_000,
        };

        await store.SaveAsync(manifest);
        var loaded = await store.LoadAsync("acc1", "file1");

        Assert.NotNull(loaded);
        Assert.Equal("file1", loaded!.FileId);
        Assert.Equal(12_000, loaded.PlaintextLength);
        Assert.Equal(3, loaded.Chunks.Count);
        Assert.Equal("aaa", loaded.Chunks[0].Sha256);
        Assert.Equal(3808, loaded.Chunks[2].Length);
    }

    [Fact]
    public async Task ChunkManifestStore_Load_Missing_ReturnsNull()
    {
        using var store = new ChunkManifestStore(Path.Combine(_tempDir, "manifests2"));
        Assert.Null(await store.LoadAsync("acc1", "nonexistent"));
    }

    [Fact]
    public void ChunkManifestStore_GetMissingChunks_DetectsMissingAndCorrupt()
    {
        using var store = new ChunkManifestStore(Path.Combine(_tempDir, "manifests3"));
        var checksum = new Sha256ChecksumProvider();

        byte[] content = new byte[8192];
        RandomNumberGenerator.Fill(content);

        string hash0 = checksum.ComputeHashHex(content.AsSpan(0, 4096));
        string hash1 = checksum.ComputeHashHex(content.AsSpan(4096, 4096));

        var manifest = new FileChunkManifest
        {
            FileId = "file1",
            AccountId = "acc1",
            PlaintextLength = 8192,
            Chunks =
            [
                new ChunkDescriptor { ChunkIndex = 0, Offset = 0, Length = 4096, Sha256 = hash0 },           // valid
                new ChunkDescriptor { ChunkIndex = 1, Offset = 4096, Length = 4096, Sha256 = "corrupt" },   // corrupt
                new ChunkDescriptor { ChunkIndex = 2, Offset = 12_000, Length = 4096, Sha256 = "zzz" },     // beyond content -> missing
            ],
            TotalBytes = 8192,
        };

        var missing = store.GetMissingChunks(manifest, content, checksum);

        // Chunk 0 is valid; chunks 1 (corrupt hash) and 2 (offset beyond content) are missing.
        Assert.Equal(2, missing.Count);
        Assert.Equal(1, missing[0].ChunkIndex);
        Assert.Equal(2, missing[1].ChunkIndex);
    }

    [Fact]
    public void ChunkManifestStore_VerifyChunk_Accurate()
    {
        using var store = new ChunkManifestStore(Path.Combine(_tempDir, "manifests4"));
        var checksum = new Sha256ChecksumProvider();

        byte[] content = new byte[4096];
        RandomNumberGenerator.Fill(content);
        string hash = checksum.ComputeHashHex(content);

        var valid = new ChunkDescriptor { ChunkIndex = 0, Offset = 0, Length = 4096, Sha256 = hash };
        var corrupt = new ChunkDescriptor { ChunkIndex = 0, Offset = 0, Length = 4096, Sha256 = "deadbeef" };
        var oob = new ChunkDescriptor { ChunkIndex = 0, Offset = 5000, Length = 4096, Sha256 = hash };

        Assert.True(store.VerifyChunk(valid, content, checksum));
        Assert.False(store.VerifyChunk(corrupt, content, checksum));
        Assert.False(store.VerifyChunk(oob, content, checksum));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
