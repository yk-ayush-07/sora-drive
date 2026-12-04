using System.Net;
using System.Security.Cryptography;
using SoraDrive.Core.Services;
using Xunit;

namespace SoraDrive.SyncEngine.Tests;

public sealed class UpdateCheckerTests
{
    [Fact]
    public void ParseReleaseInfo_GitHubReleaseJson_DetectsNewerVersionAndSelectsExeAsset()
    {
        string json = """
        {
          "tag_name": "v1.2.0",
          "html_url": "https://github.com/example/sora-drive/releases/tag/v1.2.0",
          "sha256": "ABCDEF123456",
          "assets": [
            {
              "name": "SoraDrive-win-x64.zip",
              "browser_download_url": "https://github.com/example/sora-drive/releases/download/v1.2.0/SoraDrive-win-x64.zip"
            },
            {
              "name": "SoraDriveSetup-1.2.0.exe",
              "browser_download_url": "https://github.com/example/sora-drive/releases/download/v1.2.0/SoraDriveSetup-1.2.0.exe"
            }
          ]
        }
        """;

        var info = UpdateChecker.ParseReleaseInfo(json, new Version(1, 0, 0));

        Assert.NotNull(info);
        Assert.True(info.IsUpdateAvailable);
        Assert.Equal("v1.2.0", info.VersionTag);
        Assert.EndsWith("SoraDriveSetup-1.2.0.exe", info.DownloadUrl);
        Assert.Equal("ABCDEF123456", info.Sha256);
        Assert.True(UpdateChecker.IsDirectInstallerUrl(info.DownloadUrl));
    }

    [Fact]
    public async Task DownloadInstallerAsync_VerifiesSha256AndRejectsTamperedPayload()
    {
        byte[] payload = "mock-inno-installer-bytes"u8.ToArray();
        string expectedSha = Convert.ToHexString(SHA256.HashData(payload));

        var handler = new FakeDownloadHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(payload)
        });
        using var client = new HttpClient(handler);

        string downloaded = await UpdateChecker.DownloadInstallerAsync(
            "https://example.com/SoraDriveSetup-1.2.0.exe",
            "v1.2.0",
            expectedSha,
            httpClient: client);

        try
        {
            Assert.True(File.Exists(downloaded));
            Assert.Equal(payload, await File.ReadAllBytesAsync(downloaded));
        }
        finally
        {
            if (File.Exists(downloaded)) File.Delete(downloaded);
        }

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            UpdateChecker.DownloadInstallerAsync(
                "https://example.com/SoraDriveSetup-1.2.0.exe",
                "v1.2.0",
                "0000000000000000",
                httpClient: client));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UpdateChecker.DownloadInstallerAsync(
                "http://insecure.example.com/SoraDriveSetup.exe",
                "v1.2.0",
                httpClient: client));
    }

    [Fact]
    public void ParseReleaseInfo_CustomVersionManifest_DetectsUpToDateVersion()
    {
        string json = """
        {
          "version": "1.0.0",
          "downloadUrl": "https://example.com/SoraDriveSetup-1.0.0.exe"
        }
        """;

        var info = UpdateChecker.ParseReleaseInfo(json, new Version(1, 0, 0, 0));

        Assert.NotNull(info);
        Assert.False(info.IsUpdateAvailable);
        Assert.Equal("https://example.com/SoraDriveSetup-1.0.0.exe", info.DownloadUrl);
    }

    [Fact]
    public void ParseReleaseInfo_MalformedJson_ReturnsNull()
    {
        Assert.Null(UpdateChecker.ParseReleaseInfo("{not-json", new Version(1, 0, 0)));
    }

    private sealed class FakeDownloadHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
