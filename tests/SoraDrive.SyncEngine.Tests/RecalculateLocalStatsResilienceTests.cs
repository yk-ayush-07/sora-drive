using System.IO;
using System.Threading.Tasks;
using SoraDrive.Core.Configuration;
using SoraDrive.Core.Models;
using SoraDrive.Crypto;
using SoraDrive.SyncEngine;
using Xunit;

namespace SoraDrive.SyncEngine.Tests;

/// <summary>
/// RecalculateLocalStats walks the sync root and reads FileInfo length/attributes for
/// every file. It must never crash on offline CFAPI placeholders or inaccessible
/// entries (e.g. unhydrated items like ayush-agency_edits) during startup.
/// </summary>
public class RecalculateLocalStatsResilienceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sora-stats-{Guid.NewGuid():N}");
    private readonly string _syncRoot;

    public RecalculateLocalStatsResilienceTests()
    {
        Directory.CreateDirectory(_tempDir);
        _syncRoot = Path.Combine(_tempDir, "syncroot");
        Directory.CreateDirectory(_syncRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public async Task RecalculateLocalStats_CountsFilesAndDoesNotThrow()
    {
        var configStore = new ConfigStore(Path.Combine(_tempDir, "config.json"));
        await configStore.SaveAsync(new SoraDriveConfig { SyncRootPath = _syncRoot });
        var keyManager = new KeyManager(Path.Combine(_tempDir, "keystore.json"));
        using var orch = new SoraSyncOrchestrator(configStore, keyManager);
        await orch.InitializeAsync();

        File.WriteAllText(Path.Combine(_syncRoot, "a.txt"), "hello");
        File.WriteAllBytes(Path.Combine(_syncRoot, "b.bin"), new byte[100]);
        Directory.CreateDirectory(Path.Combine(_syncRoot, "sub"));

        // Must not throw while enumerating a live directory tree.
        orch.RecalculateLocalStats();

        Assert.Equal(2, orch.GetStatus().TotalFiles);
    }

    [Fact]
    public async Task RecalculateLocalStats_MissingSyncRoot_DoesNotThrow()
    {
        var nonexistent = Path.Combine(_tempDir, "does-not-exist");
        var configStore = new ConfigStore(Path.Combine(_tempDir, "config.json"));
        await configStore.SaveAsync(new SoraDriveConfig { SyncRootPath = nonexistent });
        var keyManager = new KeyManager(Path.Combine(_tempDir, "keystore.json"));
        using var orch = new SoraSyncOrchestrator(configStore, keyManager);
        await orch.InitializeAsync();

        orch.RecalculateLocalStats();

        Assert.Equal(0, orch.GetStatus().TotalFiles);
    }

    [Fact]
    public async Task RecalculateLocalStats_EmptySyncRoot_DoesNotThrow()
    {
        var configStore = new ConfigStore(Path.Combine(_tempDir, "config.json"));
        await configStore.SaveAsync(new SoraDriveConfig { SyncRootPath = _syncRoot });
        var keyManager = new KeyManager(Path.Combine(_tempDir, "keystore.json"));
        using var orch = new SoraSyncOrchestrator(configStore, keyManager);
        await orch.InitializeAsync();

        orch.RecalculateLocalStats();

        Assert.Equal(0, orch.GetStatus().TotalFiles);
    }
}
