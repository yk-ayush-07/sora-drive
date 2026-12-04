using System.Net;
using System.Text;
using System.Text.Json;
using SoraDrive.CloudProviders.Dropbox;
using SoraDrive.CloudProviders.GoogleDrive;
using SoraDrive.Core.Models;

namespace SoraDrive.CloudProviders.Tests;

public class DropboxProviderTests
{
    [Fact]
    public async Task ReadRangeAsync_SendsDropboxApiArgAndRangeHeader()
    {
        byte[] remote = Enumerable.Range(0, 1024).Select(i => (byte)(i % 199)).ToArray();
        string? capturedRange = null;
        string? capturedArg = null;
        string? capturedUri = null;

        var handler = new FakeHandler(req =>
        {
            capturedUri = req.RequestUri?.ToString();
            capturedRange = req.Headers.Range?.ToString();
            capturedArg = req.Headers.TryGetValues("Dropbox-API-Arg", out var vals) ? vals.FirstOrDefault() : null;
            return new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(remote.AsSpan(200, 256).ToArray())
            };
        });

        var provider = new DropboxProvider(
            "dbx1",
            "My Dropbox",
            "app-key",
            httpClient: new HttpClient(handler),
            tokenStore: new InMemoryTokenStore());

        byte[] actual = await provider.ReadRangeAsync("/videos/demo.mp4", 200, 256);

        Assert.Equal("https://content.dropboxapi.com/2/files/download", capturedUri);
        Assert.Equal("bytes=200-455", capturedRange);
        Assert.Contains("/videos/demo.mp4", capturedArg);
        Assert.Equal(remote.AsSpan(200, 256).ToArray(), actual);
    }

    [Fact]
    public async Task ListFolderAsync_HandlesPaginationAndEncryptedSizeMath()
    {
        long plainLen = 5_000_000;
        long encryptedLen = SoraEncryptedContainerMath.HeaderBytes + plainLen + (2 * SoraEncryptedContainerMath.ChunkOverheadBytes);

        int callCount = 0;
        var handler = new FakeHandler(req =>
        {
            callCount++;
            if (req.RequestUri!.AbsolutePath.EndsWith("/list_folder"))
            {
                string page1 = JsonSerializer.Serialize(new
                {
                    entries = new object[]
                    {
                        new { __tag = "folder", name = "Archive", path_lower = "/archive", path_display = "/Archive", size = 0L }
                    },
                    cursor = "cur-1",
                    has_more = true
                }).Replace("\"__tag\"", "\".tag\"");

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(page1, Encoding.UTF8, "application/json") };
            }

            string page2 = JsonSerializer.Serialize(new
            {
                entries = new object[]
                {
                    new { __tag = "file", name = "sd1_abc123", path_lower = "/sd1_abc123", path_display = "/sd1_abc123", size = encryptedLen }
                },
                cursor = "cur-2",
                has_more = false
            }).Replace("\"__tag\"", "\".tag\"");

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(page2, Encoding.UTF8, "application/json") };
        });

        var provider = new DropboxProvider("dbx1", "My Dropbox", "app-key", httpClient: new HttpClient(handler), tokenStore: new InMemoryTokenStore());
        var items = await provider.ListFolderAsync("root");

        Assert.Equal(2, callCount);
        Assert.Equal(2, items.Count);
        Assert.True(items[0].IsFolder);
        Assert.True(items[1].IsEncrypted);
        Assert.Equal(plainLen, items[1].PlaintextSize);
    }

    [Fact]
    public async Task SendAuthorized_RetriesOn429WithRetryAfterHeader()
    {
        int calls = 0;
        var handler = new FakeHandler(_ =>
        {
            calls++;
            if (calls == 1)
            {
                var tooMany = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                tooMany.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMilliseconds(50));
                return tooMany;
            }

            string okJson = JsonSerializer.Serialize(new
            {
                entries = Array.Empty<object>(),
                cursor = "cur-ok",
                has_more = false
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(okJson, Encoding.UTF8, "application/json") };
        });

        var provider = new DropboxProvider("dbx1", "My Dropbox", "app-key", httpClient: new HttpClient(handler), tokenStore: new InMemoryTokenStore());
        var items = await provider.ListFolderAsync("root");

        Assert.Equal(2, calls);
        Assert.Empty(items);
    }

    [Fact]
    public async Task UpdateFileAsync_UsesOverwriteModeOnExistingPath()
    {
        string? capturedArg = null;
        var handler = new FakeHandler(req =>
        {
            capturedArg = req.Headers.GetValues("Dropbox-API-Arg").FirstOrDefault();
            string metaJson = JsonSerializer.Serialize(new
            {
                __tag = "file",
                name = "notes.txt",
                path_lower = "/docs/notes.txt",
                path_display = "/docs/notes.txt",
                size = 11
            }).Replace("\"__tag\"", "\".tag\"");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(metaJson, Encoding.UTF8, "application/json") };
        });

        var provider = new DropboxProvider("dbx1", "My Dropbox", "app-key", httpClient: new HttpClient(handler), tokenStore: new InMemoryTokenStore());
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes("hello world"));
        var updated = await provider.UpdateFileAsync("/docs/notes.txt", "notes.txt", ms, ms.Length);

        Assert.NotNull(capturedArg);
        Assert.Contains("\"mode\":\"overwrite\"", capturedArg);
        Assert.Contains("\"autorename\":false", capturedArg);
        Assert.Equal("/docs/notes.txt", updated.Id);
    }

    [Fact]
    public async Task GetStorageQuotaAsync_ParsesPersonalSpaceUsage()
    {
        var handler = new FakeHandler(req =>
        {
            Assert.EndsWith("/users/get_space_usage", req.RequestUri!.AbsolutePath);
            string json = """{"used":4294967296,"allocation":{".tag":"individual","allocated":10737418240}}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        });

        var provider = new DropboxProvider("dbx1", "My Dropbox", "app-key", httpClient: new HttpClient(handler), tokenStore: new InMemoryTokenStore());
        var quota = await provider.GetStorageQuotaAsync();

        Assert.NotNull(quota);
        Assert.Equal(4_294_967_296L, quota!.UsedBytes);
        Assert.Equal(10_737_418_240L, quota.TotalBytes);
    }

    private sealed class InMemoryTokenStore : ITokenStore
    {
        private OAuthTokenSet? _token = new()
        {
            AccessToken = "dbx-token",
            RefreshToken = "dbx-refresh",
            ExpiresInSeconds = 3600,
            ObtainedAtUtc = DateTimeOffset.UtcNow
        };

        public Task<OAuthTokenSet?> LoadAsync(string accountId, CancellationToken ct = default) => Task.FromResult(_token);
        public Task SaveAsync(string accountId, OAuthTokenSet tokens, CancellationToken ct = default)
        {
            _token = tokens;
            return Task.CompletedTask;
        }
        public Task DeleteAsync(string accountId, CancellationToken ct = default)
        {
            _token = null;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
