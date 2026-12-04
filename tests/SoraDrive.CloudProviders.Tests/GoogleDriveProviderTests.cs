using System.Net;
using System.Text;
using System.Text.Json;
using SoraDrive.CloudProviders.GoogleDrive;

namespace SoraDrive.CloudProviders.Tests;

public class GoogleDriveProviderTests
{
    [Fact]
    public async Task ReadRangeAsync_SendsHttpRangeHeaderAndReturnsExactSlice()
    {
        byte[] remoteFile = Enumerable.Range(0, 1024).Select(i => (byte)(i % 251)).ToArray();
        string? capturedRangeHeader = null;
        string? capturedAuthHeader = null;

        var handler = new FakeHttpMessageHandler(req =>
        {
            capturedRangeHeader = req.Headers.Range?.ToString();
            capturedAuthHeader = req.Headers.Authorization?.ToString();
            var slice = remoteFile.AsSpan(100, 256).ToArray();
            return new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(slice)
            };
        });

        var tokenStore = new InMemoryTokenStore(new OAuthTokenSet
        {
            AccessToken = "test-token",
            RefreshToken = "refresh-token",
            ExpiresInSeconds = 3600,
            ObtainedAtUtc = DateTimeOffset.UtcNow
        });

        var provider = new GoogleDriveProvider(
            "acc1",
            "My Drive",
            "client-id",
            httpClient: new HttpClient(handler),
            tokenStore: tokenStore);

        byte[] actual = await provider.ReadRangeAsync("file-123", 100, 256);

        Assert.Equal("Bearer test-token", capturedAuthHeader);
        Assert.Equal("bytes=100-355", capturedRangeHeader);
        Assert.Equal(remoteFile.AsSpan(100, 256).ToArray(), actual);
    }

    [Fact]
    public async Task ListFolderAsync_ParsesEncryptedAppProperties()
    {
        string json = JsonSerializer.Serialize(new
        {
            files = new[]
            {
                new
                {
                    id = "abc",
                    name = "sd1_opaque_name",
                    mimeType = "video/mp4",
                    size = "999999",
                    appProperties = new Dictionary<string, string>
                    {
                        ["sora_enc"] = "1",
                        ["sora_plain_size"] = "920000",
                        ["sora_salt"] = "AAAA"
                    }
                }
            }
        });

        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });

        var tokenStore = new InMemoryTokenStore(new OAuthTokenSet
        {
            AccessToken = "test-token",
            RefreshToken = "refresh-token",
            ExpiresInSeconds = 3600,
            ObtainedAtUtc = DateTimeOffset.UtcNow
        });

        var provider = new GoogleDriveProvider(
            "acc1",
            "My Drive",
            "client-id",
            httpClient: new HttpClient(handler),
            tokenStore: tokenStore);

        var items = await provider.ListFolderAsync("root");

        Assert.Single(items);
        Assert.True(items[0].IsEncrypted);
        Assert.Equal(920000, items[0].PlaintextSize);
        Assert.Equal("AAAA", items[0].EncryptionSaltBase64);
    }

    [Fact]
    public async Task ListFolderAsync_SkipsNonBinaryGoogleWorkspaceDocsButKeepsFolders()
    {
        string json = JsonSerializer.Serialize(new
        {
            files = new object[]
            {
                new { id = "doc-1", name = "Meeting Notes", mimeType = "application/vnd.google-apps.document", size = (string?)null },
                new { id = "sheet-1", name = "Budget", mimeType = "application/vnd.google-apps.spreadsheet", size = (string?)null },
                new { id = "dir-1", name = "Movies", mimeType = "application/vnd.google-apps.folder", size = (string?)null },
                new { id = "vid-1", name = "clip.mkv", mimeType = "video/x-matroska", size = "1048576" }
            }
        });

        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });

        var tokenStore = new InMemoryTokenStore(new OAuthTokenSet
        {
            AccessToken = "test-token",
            RefreshToken = "refresh-token",
            ExpiresInSeconds = 3600,
            ObtainedAtUtc = DateTimeOffset.UtcNow
        });

        var provider = new GoogleDriveProvider("acc1", "My Drive", "client-id", httpClient: new HttpClient(handler), tokenStore: tokenStore);
        var items = await provider.ListFolderAsync("root");

        Assert.Equal(2, items.Count);
        Assert.Contains(items, i => i.Id == "dir-1" && i.IsFolder);
        Assert.Contains(items, i => i.Id == "vid-1" && !i.IsFolder && i.Size == 1048576);
    }

    [Fact]
    public async Task GetDeltaChangesAsync_ReturnsBaselineAndIncrementalChanges()
    {
        var handler = new FakeHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/changes/startPageToken"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"startPageToken\":\"page-100\"}", Encoding.UTF8, "application/json")
                };
            }

            string deltaJson = JsonSerializer.Serialize(new
            {
                newStartPageToken = "page-105",
                changes = new object[]
                {
                    new
                    {
                        fileId = "new-file-1",
                        removed = false,
                        file = new { id = "new-file-1", name = "phone-photo.jpg", mimeType = "image/jpeg", size = "2048", trashed = false, parents = new[] { "root" } }
                    },
                    new
                    {
                        fileId = "old-file-2",
                        removed = true,
                        file = (object?)null
                    }
                }
            });

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(deltaJson, Encoding.UTF8, "application/json")
            };
        });

        var tokenStore = new InMemoryTokenStore(new OAuthTokenSet
        {
            AccessToken = "test-token",
            RefreshToken = "refresh-token",
            ExpiresInSeconds = 3600,
            ObtainedAtUtc = DateTimeOffset.UtcNow
        });

        var provider = new GoogleDriveProvider("acc1", "My Drive", "client-id", httpClient: new HttpClient(handler), tokenStore: tokenStore);

        var baseline = await provider.GetDeltaChangesAsync(null);
        Assert.NotNull(baseline);
        Assert.Equal("page-100", baseline!.NewCursor);
        Assert.Empty(baseline.Changes);

        var delta = await provider.GetDeltaChangesAsync(baseline.NewCursor);
        Assert.NotNull(delta);
        Assert.Equal("page-105", delta!.NewCursor);
        Assert.Equal(2, delta.Changes.Count);
        Assert.False(delta.Changes[0].Removed);
        Assert.Equal("phone-photo.jpg", delta.Changes[0].Item?.Name);
        Assert.True(delta.Changes[1].Removed);
    }

    [Fact]
    public async Task GetStorageQuotaAsync_ParsesLimitUsageAndUnlimitedWorkspace()
    {
        int call = 0;
        var handler = new FakeHttpMessageHandler(req =>
        {
            call++;
            Assert.Contains("/about?fields=", req.RequestUri!.ToString());
            string json = call == 1
                ? """{"storageQuota":{"limit":"16106127360","usage":"1234567890","usageInDrive":"1000000000"}}"""
                : """{"storageQuota":{"usage":"500000000","usageInDrive":"500000000"}}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        });

        var tokenStore = new InMemoryTokenStore(new OAuthTokenSet
        {
            AccessToken = "test-token",
            RefreshToken = "refresh-token",
            ExpiresInSeconds = 3600,
            ObtainedAtUtc = DateTimeOffset.UtcNow
        });

        var provider = new GoogleDriveProvider("acc1", "My Drive", "client-id", httpClient: new HttpClient(handler), tokenStore: tokenStore);

        var capped = await provider.GetStorageQuotaAsync();
        Assert.NotNull(capped);
        Assert.Equal(1_234_567_890L, capped!.UsedBytes);
        Assert.Equal(16_106_127_360L, capped.TotalBytes);
        Assert.Equal(1_000_000_000L, capped.DriveOnlyUsedBytes);
        Assert.False(capped.IsEstimate);

        var unlimited = await provider.GetStorageQuotaAsync();
        Assert.NotNull(unlimited);
        Assert.Equal(500_000_000L, unlimited!.UsedBytes);
        Assert.Null(unlimited.TotalBytes);
    }

    private sealed class InMemoryTokenStore(OAuthTokenSet seed) : ITokenStore
    {
        private OAuthTokenSet? _tokens = seed;
        public Task<OAuthTokenSet?> LoadAsync(string accountId, CancellationToken ct = default) => Task.FromResult(_tokens);
        public Task SaveAsync(string accountId, OAuthTokenSet tokens, CancellationToken ct = default)
        {
            _tokens = tokens;
            return Task.CompletedTask;
        }
        public Task DeleteAsync(string accountId, CancellationToken ct = default)
        {
            _tokens = null;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
