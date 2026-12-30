using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SoraDrive.Core.Configuration;
using SoraDrive.Core.Models;
using SoraDrive.Crypto;
using SoraDrive.SyncEngine;
using Xunit;

namespace SoraDrive.SyncEngine.Tests;

public class GcsAccountTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sora-gcs-{Guid.NewGuid():N}");

    public GcsAccountTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public async Task AddGcsAccountAsync_EmptyBucketName_ThrowsArgumentException()
    {
        var configStore = new ConfigStore(Path.Combine(_tempDir, "config.json"));
        var keyManager = new KeyManager(Path.Combine(_tempDir, "keystore.json"));
        using var orch = new SoraSyncOrchestrator(configStore, keyManager);

        // Validation must fire before any mount / config write is attempted.
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            orch.AddGcsAccountAsync("My GCS", string.Empty, null, null, null, true));

        Assert.Contains("GCS bucket name is required", ex.Message);
        Assert.Empty(orch.CurrentConfig.Accounts);
    }

    [Fact]
    public async Task AddGcsAccountAsync_WhitespaceBucketName_ThrowsArgumentException()
    {
        var configStore = new ConfigStore(Path.Combine(_tempDir, "config.json"));
        var keyManager = new KeyManager(Path.Combine(_tempDir, "keystore.json"));
        using var orch = new SoraSyncOrchestrator(configStore, keyManager);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            orch.AddGcsAccountAsync("My GCS", "   ", null, null, null, true));

        Assert.Contains("GCS bucket name is required", ex.Message);
    }

    [Fact]
    public async Task GcsAccountConfig_PersistsAllGcsFieldsThroughConfigStore()
    {
        string configPath = Path.Combine(_tempDir, "config.json");
        var configStore = new ConfigStore(configPath);

        var account = new CloudAccountConfig
        {
            AccountId = "gcs-acc-1",
            ProviderId = "gcs",
            DisplayName = "My GCS Bucket",
            GcsBucket = "my-bucket",
            GcsPrefix = "videos/2024",
            GcsProjectId = "my-project",
            GcsCredentialsPath = @"C:\Keys\service-account.json",
            SyncRootSubfolder = "GCS",
            EncryptUploadsByDefault = true,
            EncryptFolderNames = false
        };

        await configStore.SaveAsync(new SoraDriveConfig { Accounts = { account } });

        var reloaded = await configStore.LoadAsync();
        var saved = Assert.Single(reloaded.Accounts);
        Assert.Equal("gcs", saved.ProviderId);
        Assert.Equal("My GCS Bucket", saved.DisplayName);
        Assert.Equal("my-bucket", saved.GcsBucket);
        Assert.Equal("videos/2024", saved.GcsPrefix);
        Assert.Equal("my-project", saved.GcsProjectId);
        Assert.Equal(@"C:\Keys\service-account.json", saved.GcsCredentialsPath);
        Assert.Equal("GCS", saved.SyncRootSubfolder);
        Assert.True(saved.EncryptUploadsByDefault);
        Assert.False(saved.EncryptFolderNames);
    }
}
