using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using SoraDrive.Core;
using SoraDrive.Core.Configuration;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;
using SoraDrive.Crypto;
using Xunit;

namespace SoraDrive.SyncEngine.Tests;

[Collection("CloudFilter")]
public sealed class GamingModeManagerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _gameFolder;
    private readonly ConfigStore _configStore;
    private readonly StorageMetricsCollector _metrics;
    private readonly StorageIntelligenceEngine _intelligence;
    private readonly PlaceholderManager _placeholderManager;
    private readonly UploadQueueManager _uploadQueue;

    // Sync control callback flags.
    private bool _paused;
    private bool _resumed;

    // Injectible process enumeration for the passive watcher.
    private readonly List<string> _processNames = [];
    private readonly string _configPath;

    public GamingModeManagerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sora-game-{Guid.NewGuid():N}");
        _configPath = Path.Combine(_tempDir, "config.json");
        Directory.CreateDirectory(_tempDir);

        _gameFolder = Path.Combine(_tempDir, "MyGame");
        Directory.CreateDirectory(_gameFolder);

        _configStore = new ConfigStore(_configPath);
        _metrics = new StorageMetricsCollector();
        var bandwidth = new BandwidthLimiter();
        var chunkEngine = new AdaptiveChunkEngine();
        var crypto = new SeekableAesGcmCrypto();
        _placeholderManager = new PlaceholderManager(crypto);
        _uploadQueue = new UploadQueueManager(crypto, Path.Combine(_tempDir, "uploads.json"), maxConcurrency: 4);
        _intelligence = new StorageIntelligenceEngine(bandwidth, _metrics, chunkEngine, _uploadQueue,
            new SoraDriveConfig());
    }

    private GamingModeManager NewManager(TimeSpan? pollInterval = null,
        Func<IReadOnlyList<string>>? enumerateProcesses = null)
        => new(
            _intelligence,
            _placeholderManager,
            cache: null,
            _metrics,
            _configStore,
            pauseBackgroundSync: () => _paused = true,
            resumeBackgroundSync: () => _resumed = true,
            enterOfflineMode: null,
            exitOfflineMode: null,
            isBackgroundSyncPaused: () => _uploadQueue.IsBackgroundSyncPaused,
            isOfflineMode: () => _uploadQueue.IsOfflineMode,
            enumerateProcesses: enumerateProcesses ?? (() => _processNames),
            pollInterval: pollInterval ?? TimeSpan.FromMilliseconds(50));

    private static async Task WaitFor(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < timeoutMs)
            await Task.Delay(25);
    }

    // ------------------------------------------------------------------
    // VerifyGameReadinessAsync
    // ------------------------------------------------------------------

    [Fact]
    public async Task VerifyGameReadinessAsync_NonexistentFolder_IsNotReady()
    {
        var mgr = NewManager();
        var report = await mgr.VerifyGameReadinessAsync(Path.Combine(_tempDir, "DoesNotExist"), "MissingGame");
        Assert.False(report.IsReady);
        Assert.Equal(0, report.TotalFiles);
    }

    [Fact]
    public async Task VerifyGameReadinessAsync_AllHydratedFiles_IsReady()
    {
        var mgr = NewManager();
        File.WriteAllText(Path.Combine(_gameFolder, "config.ini"), "key=value");
        File.WriteAllBytes(Path.Combine(_gameFolder, "data.pak"), new byte[1000]);

        var report = await mgr.VerifyGameReadinessAsync(_gameFolder, "MyGame");
        Assert.True(report.IsReady);
        Assert.Equal(2, report.TotalFiles);
        Assert.Equal(2, report.HydratedFiles);
        Assert.Equal(0, report.MissingFiles);
        Assert.Equal(0, report.CorruptFiles);
    }

    [Fact]
    public async Task VerifyGameReadinessAsync_UnhydratedPlaceholder_IsNotReadyWithMissingFiles()
    {
        var registrar = new SyncRootRegistrar();
        await registrar.RegisterAsync(_gameFolder, "test-account", "GameReadinessTest");
        try
        {
            var mgr = NewManager();
            var now = DateTimeOffset.UtcNow;
            var items = new[]
            {
                new CloudItem
                {
                    Id = "pak1",
                    Name = "game.pak",
                    ParentId = "root",
                    IsFolder = false,
                    Size = 1024 * 1024,
                    CreatedTime = now,
                    ModifiedTime = now
                }
            };
            _placeholderManager.CreatePlaceholders(_gameFolder, "test-provider", "test-account", items, masterKey: null);

            var report = await mgr.VerifyGameReadinessAsync(_gameFolder, "MyGame");
            Assert.False(report.IsReady);
            Assert.Equal(1, report.TotalFiles);
            Assert.Equal(0, report.HydratedFiles);
            Assert.Equal(1, report.MissingFiles);
            Assert.Equal(0, report.CorruptFiles);
        }
        finally
        {
            registrar.Unregister(_gameFolder, "test-account");
        }
    }

    [Fact]
    public async Task VerifyGameReadinessAsync_CorruptEmptyFile_IsNotReadyWithCorruptFiles()
    {
        var mgr = NewManager();
        File.WriteAllBytes(Path.Combine(_gameFolder, "empty.bin"), Array.Empty<byte>());

        var report = await mgr.VerifyGameReadinessAsync(_gameFolder, "MyGame");
        Assert.False(report.IsReady);
        Assert.Equal(1, report.TotalFiles);
        Assert.Equal(0, report.HydratedFiles);
        Assert.Equal(0, report.MissingFiles);
        Assert.Equal(1, report.CorruptFiles);
    }

    [Fact]
    public async Task HydrateGameAsync_ReportsProgressAndCompletes()
    {
        var mgr = NewManager();
        File.WriteAllText(Path.Combine(_gameFolder, "config.ini"), "key=value");
        File.WriteAllBytes(Path.Combine(_gameFolder, "data.pak"), new byte[500]);

        var reports = new List<GameReadinessReport>();
        var progress = new Progress<GameReadinessReport>(r => reports.Add(r));

        await mgr.HydrateGameAsync(_gameFolder, progress);

        Assert.NotEmpty(reports);
        Assert.True(reports[^1].IsReady);
        Assert.Equal("MyGame", reports[^1].GameName);
    }

    // ------------------------------------------------------------------
    // Game pinning / unpinning
    // ------------------------------------------------------------------

    [Fact]
    public async Task PinGameAsync_PersistsPinnedGameAndRegistersProcess()
    {
        var mgr = NewManager();
        await mgr.PinGameAsync(_gameFolder, "MyGame");

        Assert.True(mgr.IsGamingModeActive == false); // pinning alone doesn't activate gaming mode
        Assert.Contains(mgr.PinnedGames, g => string.Equals(g.FolderPath, _gameFolder, StringComparison.OrdinalIgnoreCase)
                                              && string.Equals(g.GameName, "MyGame", StringComparison.OrdinalIgnoreCase));

        // Config persistence (fire-and-forget save; allow it to flush).
        await Task.Delay(300);
        var saved = _configStore.Load().PinnedGames;
        Assert.Contains(saved, g => string.Equals(g.FolderPath, _gameFolder, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task UnpinGameAsync_RemovesPinnedGame()
    {
        var mgr = NewManager();
        await mgr.PinGameAsync(_gameFolder, "MyGame");
        await mgr.UnpinGameAsync(_gameFolder);

        Assert.DoesNotContain(mgr.PinnedGames, g => string.Equals(g.FolderPath, _gameFolder, StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------
    // Passive active-game process watcher
    // ------------------------------------------------------------------

    [Fact]
    public async Task ProcessWatcher_GameStartActivatesGamingMode_PausesBackgroundSync()
    {
        var mgr = NewManager();
        await mgr.PinGameAsync(_gameFolder, "MyGame"); // registers "MyGame" process name

        _processNames.Clear();
        _processNames.Add("MyGame");

        await mgr.StartWatcherAsync();

        await WaitFor(() => mgr.IsGamingModeActive && _paused);
        Assert.True(mgr.IsGamingModeActive);
        Assert.Equal("MyGame", mgr.ActiveGameProcess);
        Assert.True(_paused, "background sync should be paused when game starts");

        await mgr.StopWatcherAsync();
    }

    [Fact]
    public async Task ProcessWatcher_GameExit_RestoresProfileAndResumesBackgroundSync()
    {
        var mgr = NewManager();
        await mgr.PinGameAsync(_gameFolder, "MyGame");

        _processNames.Clear();
        _processNames.Add("MyGame");
        await mgr.StartWatcherAsync();
        await WaitFor(() => mgr.IsGamingModeActive && _paused);

        // Game exits.
        _processNames.Clear();
        await WaitFor(() => !mgr.IsGamingModeActive && _resumed, timeoutMs: 5000);
        Assert.False(mgr.IsGamingModeActive);
        Assert.Null(mgr.ActiveGameProcess);
        Assert.True(_resumed, "background sync should resume when game exits");

        await mgr.StopWatcherAsync();
    }

    public void Dispose()
    {
        try { _uploadQueue.Dispose(); } catch { }
        try { _metrics.Dispose(); } catch { }
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
