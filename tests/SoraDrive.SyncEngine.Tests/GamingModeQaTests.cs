using System.Diagnostics;
using SoraDrive.Core;
using SoraDrive.Core.Configuration;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;
using SoraDrive.Crypto;
using SoraDrive.SyncEngine;
using Xunit;

namespace SoraDrive.SyncEngine.Tests;

/// <summary>
/// Production-readiness Phase 3: Gaming Mode against a REAL disposable Windows
/// executable, using the REAL production process enumerator
/// (<c>DefaultEnumerateProcesses</c> via <c>Process.GetProcesses()</c> — no
/// <c>enumerateProcesses</c> override is passed).
/// The disposable game executable is a copy of <c>%SystemRoot%\System32\ping.exe</c>
/// renamed to <c>SoraTestGame_&lt;shortguid&gt;.exe</c>, runnable on every
/// Windows 10/11 machine with no compiler required.
/// </summary>
public sealed class GamingModeQaTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _gameFolder;
    private readonly string _exeName;
    private readonly string _exeBaseName;
    private readonly string _exePath;

    private readonly byte[] _pakData;
    private readonly byte[] _datData;
    private readonly byte[] _iniData;

    private Process? _gameProcess;

    // Sync-control callback observations.
    private volatile bool _paused;
    private volatile bool _resumed;

    public GamingModeQaTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sora-gaming-qa-{Guid.NewGuid():N}");
        _gameFolder = Path.Combine(_tempDir, "MyGame");
        Directory.CreateDirectory(_gameFolder);

        string shortGuid = Guid.NewGuid().ToString("N")[..8];
        _exeName = $"SoraTestGame_{shortGuid}.exe";
        _exeBaseName = Path.GetFileNameWithoutExtension(_exeName);
        _exePath = Path.Combine(_gameFolder, _exeName);

        string pingSource = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System), "ping.exe");
        Assert.True(File.Exists(pingSource), $"expected ping.exe at {pingSource}");
        File.Copy(pingSource, _exePath);

        // Disposable game assets totaling ~16 MiB (deterministic bytes).
        _pakData = RandomBytes(8 * 1024 * 1024, seed: 41);
        _datData = RandomBytes(7 * 1024 * 1024, seed: 42);
        _iniData = System.Text.Encoding.UTF8.GetBytes(
            "[Video]\nResolution=1920x1080\nQuality=Ultra\n" + new string('x', 4096));

        File.WriteAllBytes(Path.Combine(_gameFolder, "game.pak"), _pakData);
        File.WriteAllBytes(Path.Combine(_gameFolder, "assets.dat"), _datData);
        File.WriteAllBytes(Path.Combine(_gameFolder, "config.ini"), _iniData);
    }

    [Fact]
    public async Task RealDisposableExe_StartsCleanlyAsExactProcessName()
    {
        Process process = StartGameProcess(pingCount: 1);
        _gameProcess = process;

        Assert.Equal(_exeBaseName, process.ProcessName, ignoreCase: true);

        bool exited = await Task.Run(() => process.WaitForExit(15000));
        Assert.True(exited, "disposable game exe did not exit within 15s");
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public async Task PinHydrateWatcher_RealExe_ActivatesGamingReadsAssetsAndRestores()
    {
        string configPath = Path.Combine(_tempDir, "config.json");
        var configStore = new ConfigStore(configPath);
        var metrics = new StorageMetricsCollector();
        var bandwidth = new BandwidthLimiter();
        var chunkEngine = new AdaptiveChunkEngine();
        var crypto = new SeekableAesGcmCrypto();
        var placeholderManager = new PlaceholderManager(crypto);
        var uploadQueue = new UploadQueueManager(
            crypto, Path.Combine(_tempDir, "uploads.json"), maxConcurrency: 2);

        var intelligence = new StorageIntelligenceEngine(
            bandwidth, metrics, chunkEngine, uploadQueue, new SoraDriveConfig());

        GamingModeManager? manager = null;
        try
        {
            // REAL production enumerator: enumerateProcesses is intentionally omitted.
            manager = new GamingModeManager(
                intelligence,
                placeholderManager,
                cache: null,
                metrics,
                configStore,
                pauseBackgroundSync: () =>
                {
                    _paused = true;
                    uploadQueue.PauseBackgroundSync();
                },
                resumeBackgroundSync: () =>
                {
                    _resumed = true;
                    uploadQueue.ResumeBackgroundSync();
                },
                enterOfflineMode: () => uploadQueue.EnterOfflineMode(),
                exitOfflineMode: () => uploadQueue.ExitOfflineMode(),
                isBackgroundSyncPaused: () => uploadQueue.IsBackgroundSyncPaused,
                isOfflineMode: () => uploadQueue.IsOfflineMode,
                pollInterval: TimeSpan.FromMilliseconds(250));

            await intelligence.ApplyProfileAsync(WorkloadProfile.Balanced);
            uploadQueue.ResumeBackgroundSync();

            // Pin + readiness + hydrate.
            await manager.PinGameAsync(_gameFolder, _exeBaseName);

            var ready = await manager.VerifyGameReadinessAsync(_gameFolder, _exeBaseName);
            Assert.True(ready.IsReady,
                $"game not ready after pin: total={ready.TotalFiles} hydrated={ready.HydratedFiles} " +
                $"missing={ready.MissingFiles} corrupt={ready.CorruptFiles}");
            Assert.Equal(0, ready.MissingFiles);
            Assert.Equal(0, ready.CorruptFiles);
            Assert.Equal(ready.TotalFiles, ready.HydratedFiles);

            await manager.HydrateGameAsync(_gameFolder);

            var readyAfterHydrate = await manager.VerifyGameReadinessAsync(_gameFolder, _exeBaseName);
            Assert.True(readyAfterHydrate.IsReady);

            // Watcher with the real enumerator; launch the real disposable exe.
            await manager.StartWatcherAsync();
            Assert.False(manager.IsGamingModeActive);
            Assert.False(uploadQueue.IsBackgroundSyncPaused);

            Process process = StartGameProcess(pingCount: 12);
            _gameProcess = process;

            bool detected = await WaitForAsync(
                () => manager.IsGamingModeActive && _paused && uploadQueue.IsBackgroundSyncPaused,
                timeoutMs: 10000);
            Assert.True(detected,
                "GamingModeManager did not detect the live disposable game process " +
                "via the real DefaultEnumerateProcesses enumerator");
            Assert.Equal(_exeBaseName, manager.ActiveGameProcess, ignoreCase: true);
            Assert.True(_paused, "pause-background-sync callback was not invoked");
            Assert.True(uploadQueue.IsBackgroundSyncPaused,
                "background sync must be paused while the game is running");
            Assert.Equal(WorkloadProfile.Gaming, intelligence.ActiveProfile);

            // While the game runs: sequential reads of every asset.
            Assert.False(process.HasExited, "game exe exited before asset reads could run");
            byte[] pakSequential = await File.ReadAllBytesAsync(Path.Combine(_gameFolder, "game.pak"));
            Assert.True(_pakData.AsSpan().SequenceEqual(pakSequential));
            byte[] datSequential = await File.ReadAllBytesAsync(Path.Combine(_gameFolder, "assets.dat"));
            Assert.True(_datData.AsSpan().SequenceEqual(datSequential));
            byte[] iniSequential = await File.ReadAllBytesAsync(Path.Combine(_gameFolder, "config.ini"));
            Assert.True(_iniData.AsSpan().SequenceEqual(iniSequential));

            // While the game runs: 4 KiB random reads at deterministic offsets.
            var rng = new Random(1234);
            await using (var fs = new FileStream(
                Path.Combine(_gameFolder, "game.pak"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                for (int i = 0; i < 50; i++)
                {
                    int offset = rng.Next(0, _pakData.Length - 4096);
                    fs.Seek(offset, SeekOrigin.Begin);
                    byte[] buffer = new byte[4096];
                    int total = 0;
                    while (total < buffer.Length)
                    {
                        int read = fs.Read(buffer, total, buffer.Length - total);
                        Assert.True(read > 0, "unexpected EOF during 4 KiB random read");
                        total += read;
                    }
                    Assert.True(_pakData.AsSpan(offset, 4096).SequenceEqual(buffer),
                        $"4 KiB random read mismatch at offset {offset}");
                }
            }

            // While the game runs: 4-way concurrent asset reads.
            var concurrentReads = new[]
            {
                Task.Run(() => File.ReadAllBytes(Path.Combine(_gameFolder, "game.pak"))),
                Task.Run(() => File.ReadAllBytes(Path.Combine(_gameFolder, "assets.dat"))),
                Task.Run(() => File.ReadAllBytes(Path.Combine(_gameFolder, "config.ini"))),
                Task.Run(() => File.ReadAllBytes(Path.Combine(_gameFolder, "game.pak")))
            };
            byte[][] concurrentResults = await Task.WhenAll(concurrentReads);
            Assert.True(_pakData.AsSpan().SequenceEqual(concurrentResults[0]));
            Assert.True(_datData.AsSpan().SequenceEqual(concurrentResults[1]));
            Assert.True(_iniData.AsSpan().SequenceEqual(concurrentResults[2]));
            Assert.True(_pakData.AsSpan().SequenceEqual(concurrentResults[3]));

            // Game exits -> previous profile restored, background sync resumed.
            bool exited = await Task.Run(() => process.WaitForExit(20000));
            Assert.True(exited, "disposable game exe did not exit within 20s");
            Assert.Equal(0, process.ExitCode);

            bool restored = await WaitForAsync(
                () => !manager.IsGamingModeActive && !uploadQueue.IsBackgroundSyncPaused,
                timeoutMs: 10000);
            Assert.True(restored,
                "GamingModeManager did not restore/resume after the game process exited");
            Assert.False(manager.IsGamingModeActive);
            Assert.Null(manager.ActiveGameProcess);
            Assert.True(_resumed, "resume-background-sync callback was not invoked");
            Assert.Equal(WorkloadProfile.Balanced, intelligence.ActiveProfile);

            await manager.StopWatcherAsync();

            // Offline access to the hydrated game assets succeeds.
            uploadQueue.EnterOfflineMode();
            try
            {
                Assert.True(uploadQueue.IsOfflineMode);
                byte[] pakOffline = await File.ReadAllBytesAsync(Path.Combine(_gameFolder, "game.pak"));
                Assert.True(_pakData.AsSpan().SequenceEqual(pakOffline));
                byte[] datOffline = await File.ReadAllBytesAsync(Path.Combine(_gameFolder, "assets.dat"));
                Assert.True(_datData.AsSpan().SequenceEqual(datOffline));
                byte[] iniOffline = await File.ReadAllBytesAsync(Path.Combine(_gameFolder, "config.ini"));
                Assert.True(_iniData.AsSpan().SequenceEqual(iniOffline));
            }
            finally
            {
                uploadQueue.ExitOfflineMode();
            }
            Assert.False(uploadQueue.IsOfflineMode);
        }
        finally
        {
            if (manager is not null)
            {
                try { await manager.StopWatcherAsync(); } catch { }
                manager.Dispose();
            }
            try { intelligence.Dispose(); } catch { }
            try { uploadQueue.Dispose(); } catch { }
            try { metrics.Dispose(); } catch { }
        }
    }

    private Process StartGameProcess(int pingCount)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _exePath,
            Arguments = $"127.0.0.1 -n {pingCount}",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        Process process = Process.Start(psi)
            ?? throw new InvalidOperationException($"failed to start {_exePath}");
        return process;
    }

    private static byte[] RandomBytes(int length, int seed)
    {
        byte[] data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static async Task<bool> WaitForAsync(Func<bool> condition, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return true;
            await Task.Delay(50);
        }
        return condition();
    }

    public void Dispose()
    {
        try
        {
            if (_gameProcess is { HasExited: false })
                _gameProcess.Kill(entireProcessTree: false);
        }
        catch { }
        try { _gameProcess?.Dispose(); } catch { }

        for (int attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, recursive: true);
                break;
            }
            catch
            {
                Thread.Sleep(100);
            }
        }
    }
}
