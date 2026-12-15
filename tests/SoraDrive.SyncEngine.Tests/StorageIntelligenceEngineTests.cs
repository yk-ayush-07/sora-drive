using System.IO;
using SoraDrive.Core;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;
using SoraDrive.Crypto;
using Xunit;

namespace SoraDrive.SyncEngine.Tests;

public sealed class StorageIntelligenceEngineTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sora-intel-{Guid.NewGuid():N}");
    private readonly BandwidthLimiter _bandwidthLimiter = new();
    private readonly StorageMetricsCollector _metrics = new();
    private readonly AdaptiveChunkEngine _chunkEngine = new();
    private readonly SeekableAesGcmCrypto _crypto = new();
    private readonly UploadQueueManager _uploadQueue;

    public StorageIntelligenceEngineTests()
    {
        Directory.CreateDirectory(_tempDir);
        _uploadQueue = new UploadQueueManager(_crypto, Path.Combine(_tempDir, "uploads.json"), maxConcurrency: 4);
    }

    private StorageIntelligenceEngine NewEngine(SoraDriveConfig? config = null)
        => new(_bandwidthLimiter, _metrics, _chunkEngine, _uploadQueue, config ?? new SoraDriveConfig());

    // ------------------------------------------------------------------
    // Workload classification
    // ------------------------------------------------------------------

    [Fact]
    public void ClassifyWorkload_GamingExtensions_ReturnGaming()
    {
        var engine = NewEngine();
        Assert.Equal(WorkloadType.Gaming, engine.ClassifyWorkload(@"C:\Games\game.pak"));
        Assert.Equal(WorkloadType.Gaming, engine.ClassifyWorkload(@"C:\Games\game.exe"));
        Assert.Equal(WorkloadType.Gaming, engine.ClassifyWorkload(@"C:\Games\level.ucas"));
        Assert.Equal(WorkloadType.Gaming, engine.ClassifyWorkload(@"C:\Games\level.utoc"));
        Assert.Equal(WorkloadType.Gaming, engine.ClassifyWorkload(@"C:\Games\archive.vpk"));
        Assert.Equal(WorkloadType.Gaming, engine.ClassifyWorkload(@"C:\Games\archive.bsa"));
    }

    [Fact]
    public void ClassifyWorkload_VideoEditingExtensions_ReturnVideoEditing()
    {
        var engine = NewEngine();
        Assert.Equal(WorkloadType.VideoEditing, engine.ClassifyWorkload(@"C:\Edit\clip.mp4"));
        Assert.Equal(WorkloadType.VideoEditing, engine.ClassifyWorkload(@"C:\Edit\clip.mov"));
        Assert.Equal(WorkloadType.VideoEditing, engine.ClassifyWorkload(@"C:\Edit\clip.mkv"));
        Assert.Equal(WorkloadType.VideoEditing, engine.ClassifyWorkload(@"C:\Edit\clip.r3d"));
        Assert.Equal(WorkloadType.VideoEditing, engine.ClassifyWorkload(@"C:\Edit\clip.braw"));
        Assert.Equal(WorkloadType.VideoEditing, engine.ClassifyWorkload(@"C:\Edit\clip.prores"));
    }

    [Fact]
    public void ClassifyWorkload_SoftwareDevelopmentExtensions_ReturnSoftwareDevelopment()
    {
        var engine = NewEngine();
        Assert.Equal(WorkloadType.SoftwareDevelopment, engine.ClassifyWorkload(@"C:\src\Program.cs"));
        Assert.Equal(WorkloadType.SoftwareDevelopment, engine.ClassifyWorkload(@"C:\src\app.ts"));
        Assert.Equal(WorkloadType.SoftwareDevelopment, engine.ClassifyWorkload(@"C:\src\app.tsx"));
        Assert.Equal(WorkloadType.SoftwareDevelopment, engine.ClassifyWorkload(@"C:\src\script.py"));
        Assert.Equal(WorkloadType.SoftwareDevelopment, engine.ClassifyWorkload(@"C:\src\main.rs"));
        Assert.Equal(WorkloadType.SoftwareDevelopment, engine.ClassifyWorkload(@"C:\src\main.go"));
        Assert.Equal(WorkloadType.SoftwareDevelopment, engine.ClassifyWorkload(@"C:\src\main.cpp"));
        Assert.Equal(WorkloadType.SoftwareDevelopment, engine.ClassifyWorkload(@"C:\src\proj.sln"));
        Assert.Equal(WorkloadType.SoftwareDevelopment, engine.ClassifyWorkload(@"C:\src\proj.csproj"));
        Assert.Equal(WorkloadType.SoftwareDevelopment, engine.ClassifyWorkload(@"C:\src\obj.file.obj"));
        Assert.Equal(WorkloadType.SoftwareDevelopment, engine.ClassifyWorkload(@"C:\src\sym.pdb"));
    }

    [Fact]
    public void ClassifyWorkload_SequentialIoPattern_ReturnsSequential()
    {
        var engine = NewEngine();
        Assert.Equal(WorkloadType.Sequential,
            engine.ClassifyWorkload(@"C:\data\unknown.bin", new FileIoSample { SequentialRatio = 0.9, ReadOps = 100 }));
    }

    [Fact]
    public void ClassifyWorkload_RandomAccessIoPattern_ReturnsRandomAccess()
    {
        var engine = NewEngine();
        Assert.Equal(WorkloadType.RandomAccess,
            engine.ClassifyWorkload(@"C:\data\unknown.bin", new FileIoSample { SequentialRatio = 0.1, ReadOps = 100 }));
    }

    [Fact]
    public void ClassifyWorkload_UnknownExtension_ReturnsGeneral()
    {
        var engine = NewEngine();
        Assert.Equal(WorkloadType.General, engine.ClassifyWorkload(@"C:\data\unknown.bin"));
        Assert.Equal(WorkloadType.General, engine.ClassifyWorkload(@"C:\data\document.pdf"));
    }

    // ------------------------------------------------------------------
    // Profile tuning
    // ------------------------------------------------------------------

    [Fact]
    public void GetTuningForProfile_AllProfiles_ReturnExpectedValues()
    {
        var engine = NewEngine();

        var offline = engine.GetTuningForProfile(WorkloadProfile.Offline);
        Assert.True(offline.OfflineOnly);
        Assert.True(offline.PauseBackgroundSync);
        Assert.Equal(0, offline.DownloadConcurrency);
        Assert.Equal(0, offline.UploadConcurrency);
        Assert.Equal(0, offline.PrefetchMaxWindow);

        var gaming = engine.GetTuningForProfile(WorkloadProfile.Gaming);
        Assert.True(gaming.PauseBackgroundSync);
        Assert.False(gaming.OfflineOnly);
        Assert.True(gaming.ProtectPinnedEviction);
        Assert.True(gaming.PrioritizeForegroundReads);
        Assert.Equal(CacheWriteMode.WriteThrough, gaming.WriteMode);
        Assert.Equal(4L * 1024 * 1024, gaming.ChunkTierOverride);

        var balanced = engine.GetTuningForProfile(WorkloadProfile.Balanced);
        Assert.False(balanced.PauseBackgroundSync);
        Assert.False(balanced.OfflineOnly);
        Assert.True(balanced.ProtectPinnedEviction);

        var performance = engine.GetTuningForProfile(WorkloadProfile.Performance);
        Assert.False(performance.PauseBackgroundSync);
        Assert.Equal(6, performance.DownloadConcurrency);
        Assert.True(performance.PrioritizeForegroundReads);

        var creator = engine.GetTuningForProfile(WorkloadProfile.Creator);
        Assert.False(creator.PauseBackgroundSync);
        Assert.Equal(4L * 1024 * 1024, creator.ChunkTierOverride);

        var developer = engine.GetTuningForProfile(WorkloadProfile.Developer);
        Assert.False(developer.PauseBackgroundSync);
        Assert.Equal(64 * 1024, developer.ChunkTierOverride);
        Assert.False(developer.ProtectPinnedEviction);
    }

    // ------------------------------------------------------------------
    // Dynamic adaptation
    // ------------------------------------------------------------------

    [Fact]
    public async Task ApplyProfileAsync_Offline_EntersOfflineMode()
    {
        var engine = NewEngine();
        Assert.False(_uploadQueue.IsOfflineMode);
        Assert.False(_uploadQueue.IsBackgroundSyncPaused);

        await engine.ApplyProfileAsync(WorkloadProfile.Offline);

        Assert.True(_uploadQueue.IsOfflineMode);
        Assert.True(_uploadQueue.IsBackgroundSyncPaused);
        Assert.Equal(WorkloadProfile.Offline, engine.ActiveProfile);
    }

    [Fact]
    public async Task ApplyProfileAsync_Gaming_PausesBackgroundSync()
    {
        var engine = NewEngine();
        _uploadQueue.ResumeBackgroundSync();
        Assert.False(_uploadQueue.IsBackgroundSyncPaused);

        await engine.ApplyProfileAsync(WorkloadProfile.Gaming);

        Assert.True(_uploadQueue.IsBackgroundSyncPaused);
        Assert.False(_uploadQueue.IsOfflineMode);
        Assert.Equal(WorkloadProfile.Gaming, engine.ActiveProfile);
    }

    [Fact]
    public async Task ApplyProfileAsync_Balanced_ResumesBackgroundSync()
    {
        var engine = NewEngine();
        await engine.ApplyProfileAsync(WorkloadProfile.Gaming);
        Assert.True(_uploadQueue.IsBackgroundSyncPaused);

        await engine.ApplyProfileAsync(WorkloadProfile.Balanced);

        Assert.False(_uploadQueue.IsBackgroundSyncPaused);
        Assert.False(_uploadQueue.IsOfflineMode);
        Assert.Equal(WorkloadProfile.Balanced, engine.ActiveProfile);
    }

    // ------------------------------------------------------------------
    // File temperature & cold dehydration candidates
    // ------------------------------------------------------------------

    [Fact]
    public void Temperature_RecentlyAccessedFile_IsHot()
    {
        var engine = NewEngine();
        engine.RecordAccess(@"C:\data\hot.txt");
        Assert.Equal(FileTemperature.Hot, engine.GetTemperature(@"C:\data\hot.txt"));
    }

    [Fact]
    public void GetColdDehydrationCandidates_IncludesColdFiles()
    {
        var engine = NewEngine();
        string cold = @"C:\data\cold.txt";
        engine.RecordSampleForTesting(cold, DateTimeOffset.UtcNow.AddDays(-2), accessCount: 1);

        var candidates = engine.GetColdDehydrationCandidates();
        Assert.Single(candidates);
        Assert.Equal(cold, candidates[0].FilePath, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void GetColdDehydrationCandidates_ExcludesPinnedFiles()
    {
        var engine = NewEngine();
        string cold = @"C:\data\cold.txt";
        string pinned = @"C:\data\pinned.txt";
        engine.RecordSampleForTesting(cold, DateTimeOffset.UtcNow.AddDays(-2), accessCount: 1);
        engine.RecordSampleForTesting(pinned, DateTimeOffset.UtcNow.AddDays(-2), accessCount: 1);
        engine.AddPinRule(pinned);

        var candidates = engine.GetColdDehydrationCandidates();
        Assert.Single(candidates);
        Assert.Equal(cold, candidates[0].FilePath, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(candidates, c => string.Equals(c.FilePath, pinned, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void GetColdDehydrationCandidates_ExcludesDirtyFiles()
    {
        var engine = NewEngine();
        string cold = @"C:\data\cold.txt";
        string dirty = @"C:\data\dirty.txt";
        engine.RecordSampleForTesting(cold, DateTimeOffset.UtcNow.AddDays(-2), accessCount: 1);
        engine.RecordSampleForTesting(dirty, DateTimeOffset.UtcNow.AddDays(-2), accessCount: 1);
        engine.MarkDirty(dirty);

        var candidates = engine.GetColdDehydrationCandidates();
        Assert.Single(candidates);
        Assert.Equal(cold, candidates[0].FilePath, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(candidates, c => string.Equals(c.FilePath, dirty, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void GetColdDehydrationCandidates_ExcludesWarmFiles()
    {
        var engine = NewEngine();
        string cold = @"C:\data\cold.txt";
        string warm = @"C:\data\warm.txt";
        engine.RecordSampleForTesting(cold, DateTimeOffset.UtcNow.AddDays(-2), accessCount: 1);
        engine.RecordSampleForTesting(warm, DateTimeOffset.UtcNow.AddHours(-12), accessCount: 1);

        var candidates = engine.GetColdDehydrationCandidates();
        Assert.Single(candidates);
        Assert.Equal(cold, candidates[0].FilePath, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void GetColdDehydrationCandidates_ScopeLimitsToProvidedPaths()
    {
        var engine = NewEngine();
        string coldInScope = @"C:\scope\a.txt";
        string coldOutOfScope = @"C:\otherscope\b.txt";
        engine.RecordSampleForTesting(coldInScope, DateTimeOffset.UtcNow.AddDays(-2), accessCount: 1);
        engine.RecordSampleForTesting(coldOutOfScope, DateTimeOffset.UtcNow.AddDays(-2), accessCount: 1);

        var candidates = engine.GetColdDehydrationCandidates(new[] { @"C:\scope" });
        Assert.Single(candidates);
        Assert.Equal(coldInScope, candidates[0].FilePath, StringComparer.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
        _uploadQueue.Dispose();
        _metrics.Dispose();
    }
}
