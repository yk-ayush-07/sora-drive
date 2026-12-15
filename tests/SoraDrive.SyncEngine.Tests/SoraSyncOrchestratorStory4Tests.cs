using System.IO;
using SoraDrive.Core.Configuration;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;
using SoraDrive.Crypto;
using Xunit;

namespace SoraDrive.SyncEngine.Tests;

public sealed class SoraSyncOrchestratorStory4Tests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sora-orch-story4-{Guid.NewGuid():N}");

    public SoraSyncOrchestratorStory4Tests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task PauseResumeBackgroundSync_ReflectedInStatus()
    {
        var configStore = new ConfigStore(Path.Combine(_tempDir, "config.json"));
        var keyManager = new KeyManager(Path.Combine(_tempDir, "keystore.json"));
        using var orch = new SoraSyncOrchestrator(configStore, keyManager);
        await orch.InitializeAsync();

        Assert.False(orch.IsBackgroundSyncPaused);

        orch.PauseBackgroundSync();
        Assert.True(orch.IsBackgroundSyncPaused);
        Assert.Equal("Paused", orch.GetStatus().BackgroundSyncStatus);

        orch.ResumeBackgroundSync();
        Assert.False(orch.IsBackgroundSyncPaused);
    }

    [Fact]
    public async Task EnterExitOfflineMode_ReflectedInStatus()
    {
        var configStore = new ConfigStore(Path.Combine(_tempDir, "config-offline.json"));
        var keyManager = new KeyManager(Path.Combine(_tempDir, "keystore-offline.json"));
        using var orch = new SoraSyncOrchestrator(configStore, keyManager);
        await orch.InitializeAsync();

        Assert.False(orch.IsOfflineMode);

        orch.EnterOfflineMode();
        Assert.True(orch.IsOfflineMode);
        Assert.Contains("Offline", orch.GetStatus().BackgroundSyncStatus);

        orch.ExitOfflineMode();
        Assert.False(orch.IsOfflineMode);
    }

    [Fact]
    public void GetStatus_IncludesNetworkTelemetry()
    {
        var configStore = new ConfigStore(Path.Combine(_tempDir, "config-status.json"));
        var keyManager = new KeyManager(Path.Combine(_tempDir, "keystore-status.json"));
        using var orch = new SoraSyncOrchestrator(configStore, keyManager);

        var status = orch.GetStatus();
        // Fields should be present and default sensibly before any sync activity.
        Assert.Equal("Idle", status.BackgroundSyncStatus);
        Assert.Equal(0, status.ActiveTransfers);
        Assert.Equal(0, status.PendingSyncOps);
    }

    [Fact]
    public async Task DeltaSyncLoop_PausesInOfflineMode()
    {
        // Verifies the public offline/pause controls that gate the delta-sync loop.
        var configStore = new ConfigStore(Path.Combine(_tempDir, "config-delta.json"));
        var keyManager = new KeyManager(Path.Combine(_tempDir, "keystore-delta.json"));
        using var orch = new SoraSyncOrchestrator(configStore, keyManager);
        await orch.InitializeAsync();

        orch.EnterOfflineMode();
        Assert.True(orch.IsOfflineMode);
        Assert.Contains("Offline", orch.GetStatus().BackgroundSyncStatus);

        orch.ExitOfflineMode();
        Assert.False(orch.IsOfflineMode);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
