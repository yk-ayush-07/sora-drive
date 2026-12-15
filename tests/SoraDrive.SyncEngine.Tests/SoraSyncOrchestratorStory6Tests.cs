using System.IO;
using SoraDrive.Core.Configuration;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;
using SoraDrive.Crypto;
using Xunit;

namespace SoraDrive.SyncEngine.Tests;

public sealed class SoraSyncOrchestratorStory6Tests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sora-orch-story6-{Guid.NewGuid():N}");

    public SoraSyncOrchestratorStory6Tests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task SetWorkloadProfileAsync_ChangesActiveProfileAndPausesResumeSync()
    {
        var configStore = new ConfigStore(Path.Combine(_tempDir, "config6.json"));
        var keyManager = new KeyManager(Path.Combine(_tempDir, "keystore6.json"));
        using var orch = new SoraSyncOrchestrator(configStore, keyManager);
        await orch.InitializeAsync();

        Assert.Equal(WorkloadProfile.Balanced, orch.Intelligence.ActiveProfile);
        Assert.False(orch.IsBackgroundSyncPaused);

        await orch.SetWorkloadProfileAsync(WorkloadProfile.Gaming);
        Assert.Equal(WorkloadProfile.Gaming, orch.Intelligence.ActiveProfile);
        Assert.True(orch.IsBackgroundSyncPaused);

        await orch.SetWorkloadProfileAsync(WorkloadProfile.Offline);
        Assert.Equal(WorkloadProfile.Offline, orch.Intelligence.ActiveProfile);
        Assert.True(orch.IsOfflineMode);

        await orch.SetWorkloadProfileAsync(WorkloadProfile.Balanced);
        Assert.Equal(WorkloadProfile.Balanced, orch.Intelligence.ActiveProfile);
        Assert.False(orch.IsBackgroundSyncPaused);
        Assert.False(orch.IsOfflineMode);
    }

    [Fact]
    public async Task GetPerformanceSnapshot_ReflectsProfileAndGamingState()
    {
        var configStore = new ConfigStore(Path.Combine(_tempDir, "config6snap.json"));
        var keyManager = new KeyManager(Path.Combine(_tempDir, "keystore6snap.json"));
        using var orch = new SoraSyncOrchestrator(configStore, keyManager);
        await orch.InitializeAsync();

        var snap = orch.GetPerformanceSnapshot();
        Assert.Equal(WorkloadProfile.Balanced, snap.ActiveProfile);
        Assert.Equal(WorkloadType.General, snap.DetectedWorkload);
        Assert.False(snap.GamingModeActive);
        Assert.Null(snap.ActiveGameProcess);
        Assert.NotNull(snap.BackgroundSyncStatus);
    }

    [Fact]
    public async Task IntelligenceAndGamingMode_PropertiesAreExposed()
    {
        var configStore = new ConfigStore(Path.Combine(_tempDir, "config6prop.json"));
        var keyManager = new KeyManager(Path.Combine(_tempDir, "keystore6prop.json"));
        using var orch = new SoraSyncOrchestrator(configStore, keyManager);
        await orch.InitializeAsync();

        Assert.NotNull(orch.Intelligence);
        Assert.NotNull(orch.GamingMode);
        Assert.False(orch.GamingMode.IsGamingModeActive);
    }

    [Fact]
    public async Task PinGameAsync_PersistsPinnedGameInConfig()
    {
        var configStore = new ConfigStore(Path.Combine(_tempDir, "config6pin.json"));
        var keyManager = new KeyManager(Path.Combine(_tempDir, "keystore6pin.json"));
        using var orch = new SoraSyncOrchestrator(configStore, keyManager);
        await orch.InitializeAsync();

        string gameFolder = Path.Combine(_tempDir, "Game");
        Directory.CreateDirectory(gameFolder);

        await orch.PinGameAsync(gameFolder, "TestGame");

        Assert.Contains(orch.GamingMode.PinnedGames,
            g => string.Equals(g.FolderPath, gameFolder, StringComparison.OrdinalIgnoreCase)
                 && string.Equals(g.GameName, "TestGame", StringComparison.OrdinalIgnoreCase));

        // Persisted via ConfigStore.
        await Task.Delay(300);
        var saved = configStore.Load().PinnedGames;
        Assert.Contains(saved, g => string.Equals(g.FolderPath, gameFolder, StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
