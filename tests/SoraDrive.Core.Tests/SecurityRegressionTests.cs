using System.Net;
using System.Text.Json;
using SoraDrive.Core.Configuration;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;
using Xunit;

namespace SoraDrive.Core.Tests;

/// <summary>
/// Security regression tests: DPAPI protection of ClientSecret in ConfigStore and
/// HTTPS + mandatory SHA-256 enforcement in UpdateChecker.
/// </summary>
public sealed class SecurityRegressionTests : IDisposable
{
    private readonly string _tempDir;

    public SecurityRegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sora-security-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static SoraDriveConfig ConfigWithSecret(string secret)
        => new()
        {
            Accounts =
            [
                new CloudAccountConfig
                {
                    AccountId = "acc-secret-1",
                    ProviderId = "google-drive",
                    DisplayName = "Google",
                    ClientId = "client-id-123",
                    ClientSecret = secret
                }
            ]
        };

    [Fact]
    public async Task ConfigStore_SavesClientSecretDpapiProtected_AndLoadsTransparently()
    {
        var store = new ConfigStore(Path.Combine(_tempDir, "config.json"));
        const string secret = "super-secret-value-123";

        await store.SaveAsync(ConfigWithSecret(secret));

        string raw = await File.ReadAllTextAsync(store.ConfigFilePath);
        Assert.Contains("dpapi:", raw);
        Assert.DoesNotContain(secret, raw);

        var loaded = await store.LoadAsync();
        Assert.Single(loaded.Accounts);
        Assert.Equal(secret, loaded.Accounts[0].ClientSecret);

        // Synchronous load path (used by --register-explorer / CLI) unprotects too.
        Assert.Equal(secret, store.Load().Accounts[0].ClientSecret);
    }

    [Fact]
    public async Task ConfigStore_LoadsLegacyPlaintextClientSecret_AndReprotectsOnSave()
    {
        string configPath = Path.Combine(_tempDir, "config.json");
        const string secret = "legacy-plaintext-secret-456";

        // Simulate a pre-DPAPI config.json written as plain JSON.
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(ConfigWithSecret(secret)));

        var store = new ConfigStore(configPath);
        var loaded = store.Load();
        Assert.Equal(secret, loaded.Accounts[0].ClientSecret); // Backward compatible.

        await store.SaveAsync(loaded);
        string raw = await File.ReadAllTextAsync(configPath);
        Assert.Contains("dpapi:", raw);
        Assert.DoesNotContain(secret, raw);
        Assert.Equal(secret, store.Load().Accounts[0].ClientSecret);
    }

    [Fact]
    public async Task UpdateChecker_CheckForUpdate_RejectsHttpManifest_WithoutMakingRequest()
    {
        int calls = 0;
        var handler = new CountingHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"version":"9.9.9","downloadUrl":"https://example.com/setup.exe"}""")
            };
        });
        using var client = new HttpClient(handler);

        var info = await UpdateChecker.CheckForUpdateAsync("http://example.com/version.json", new Version(1, 0, 0), client);

        Assert.Null(info);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task UpdateChecker_DownloadInstaller_RequiresNonEmptySha256_BeforeDownload()
    {
        int calls = 0;
        var handler = new CountingHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent("payload"u8.ToArray())
            };
        });
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            UpdateChecker.DownloadInstallerAsync(
                "https://example.com/SoraDriveSetup.exe", "v1.0.0", expectedSha256: null, httpClient: client));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            UpdateChecker.DownloadInstallerAsync(
                "https://example.com/SoraDriveSetup.exe", "v1.0.0", expectedSha256: "   ", httpClient: client));

        Assert.Equal(0, calls); // Fail closed before any bytes are fetched.
    }

    [Fact]
    public async Task UpdateChecker_DownloadInstaller_RejectsHttp_EvenWithSha256()
    {
        int calls = 0;
        var handler = new CountingHandler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
        });
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UpdateChecker.DownloadInstallerAsync(
                "http://example.com/SoraDriveSetup.exe", "v1.0.0", new string('0', 64), httpClient: client));

        Assert.Equal(0, calls);
    }

    [Fact]
    public void UpdateChecker_ParseReleaseInfo_RejectsHttpDownloadUrl()
    {
        string json = """
        {
          "version": "2.0.0",
          "downloadUrl": "http://example.com/SoraDriveSetup-2.0.0.exe",
          "sha256": "abcdef"
        }
        """;

        Assert.Null(UpdateChecker.ParseReleaseInfo(json, new Version(1, 0, 0)));
    }

    private sealed class CountingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
