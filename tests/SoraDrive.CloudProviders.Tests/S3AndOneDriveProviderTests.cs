using System.Net;
using System.Text;
using System.Text.Json;
using SoraDrive.CloudProviders.GoogleDrive;
using SoraDrive.CloudProviders.OneDrive;
using SoraDrive.CloudProviders.S3;
using SoraDrive.Core.Models;
using Xunit;

namespace SoraDrive.CloudProviders.Tests;

public sealed class S3AndOneDriveProviderTests
{
    [Fact]
    public async Task S3_ListFolderAsync_ParsesXmlFoldersAndEncryptedFiles()
    {
        long plainLen = 2048;
        long encLen = SoraEncryptedContainerMath.HeaderBytes + SoraEncryptedContainerMath.ChunkOverheadBytes + plainLen;
        Uri? requestedUri = null;
        string? authHeader = null;

        var handler = new FakeHandler(req =>
        {
            requestedUri = req.RequestUri;
            authHeader = req.Headers.TryGetValues("Authorization", out var vals) ? vals.FirstOrDefault() : null;
            string xml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <ListBucketResult xmlns="http://s3.amazonaws.com/doc/2006-03-01/">
              <Name>my-bucket</Name>
              <IsTruncated>false</IsTruncated>
              <CommonPrefixes><Prefix>Videos/</Prefix></CommonPrefixes>
              <Contents>
                <Key>sd1_encname</Key>
                <LastModified>2026-12-01T10:00:00.000Z</LastModified>
                <Size>{encLen}</Size>
              </Contents>
            </ListBucketResult>
            """;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(xml, Encoding.UTF8, "application/xml") };
        });

        var s3 = new S3CompatibleProvider(
            "s3-1",
            "My R2",
            "https://r2.example.com",
            "my-bucket",
            "auto",
            "AKIAEXAMPLE",
            "secret-key",
            new HttpClient(handler));

        var items = await s3.ListFolderAsync("root");

        Assert.NotNull(authHeader);
        Assert.StartsWith("AWS4-HMAC-SHA256 ", authHeader);
        Assert.Contains("list-type=2", requestedUri!.Query);
        Assert.Equal(2, items.Count);
        Assert.True(items[0].IsFolder);
        Assert.Equal("Videos", items[0].Name);
        Assert.True(items[1].IsEncrypted);
        Assert.Equal(plainLen, items[1].PlaintextSize);
    }

    [Fact]
    public async Task S3_ReadRangeAsync_And_CreateShareLink_UseSigV4()
    {
        string? rangeHeader = null;
        var payload = Encoding.UTF8.GetBytes("chunk-data");

        var handler = new FakeHandler(req =>
        {
            rangeHeader = req.Headers.Range?.ToString();
            return new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(payload)
            };
        });

        var s3 = new S3CompatibleProvider(
            "s3-1",
            "My S3",
            "https://s3.us-east-1.amazonaws.com",
            "bucket-a",
            "us-east-1",
            "AKIA123",
            "secret123",
            new HttpClient(handler));

        byte[] got = await s3.ReadRangeAsync("docs/report.pdf", 100, 10);
        string? presigned = await s3.CreateShareLinkAsync("docs/report.pdf");

        Assert.Equal("bytes=100-109", rangeHeader);
        Assert.Equal(payload, got);
        Assert.NotNull(presigned);
        Assert.Contains("X-Amz-Algorithm=AWS4-HMAC-SHA256", presigned);
        Assert.Contains("X-Amz-Signature=", presigned);
    }

    [Fact]
    public async Task OneDrive_ReadRangeAsync_And_DeltaChanges_ParseGraphResponses()
    {
        var handler = new FakeHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("/content"))
            {
                Assert.Equal("bytes=0-3", req.Headers.Range?.ToString());
                return new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent([1, 2, 3, 4])
                };
            }

            string deltaJson = JsonSerializer.Serialize(new
            {
                value = new object[]
                {
                    new { id = "od-root", name = "root", root = new { } },
                    new { id = "od-file-1", name = "hello.txt", size = 512, parentReference = new { id = "od-root" } },
                    new { id = "od-file-2", deleted = new { state = "deleted" }, parentReference = new { id = "od-root" } }
                },
                __deltaLink = "https://graph.microsoft.com/v1.0/me/drive/root/delta?token=abc"
            }).Replace("__deltaLink", "@odata.deltaLink");

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(deltaJson, Encoding.UTF8, "application/json") };
        });

        var onedrive = new OneDriveProvider("od1", "My OneDrive", "client-id", null, new HttpClient(handler), new InMemoryTokenStore());

        byte[] slice = await onedrive.ReadRangeAsync("od-file-1", 0, 4);
        var delta = await onedrive.GetDeltaChangesAsync(null);

        Assert.Equal(new byte[] { 1, 2, 3, 4 }, slice);
        Assert.NotNull(delta);
        Assert.EndsWith("token=abc", delta.NewCursor);
        Assert.Equal(2, delta.Changes.Count);
        Assert.False(delta.Changes[0].Removed);
        Assert.Equal("hello.txt", delta.Changes[0].Item!.Name);
        Assert.True(delta.Changes[1].Removed);
    }

    [Fact]
    public async Task OneDrive_UploadAsync_SmallFile_UsesPutContentEndpoint()
    {
        string? method = null;
        string? uri = null;

        var handler = new FakeHandler(req =>
        {
            method = req.Method.Method;
            uri = req.RequestUri!.ToString();
            string itemJson = JsonSerializer.Serialize(new
            {
                id = "od-new-1",
                name = "note.txt",
                size = 5,
                parentReference = new { id = "root" }
            });
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent(itemJson, Encoding.UTF8, "application/json") };
        });

        var onedrive = new OneDriveProvider("od1", "My OneDrive", "client-id", null, new HttpClient(handler), new InMemoryTokenStore());
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes("hello"));
        var item = await onedrive.UploadAsync("root", "note.txt", ms, ms.Length);

        Assert.Equal("PUT", method);
        Assert.EndsWith("/root:/note.txt:/content", uri);
        Assert.Equal("od-new-1", item.Id);
    }

    [Fact]
    public async Task OneDrive_GetStorageQuotaAsync_ParsesUsedAndTotalBytes()
    {
        var handler = new FakeHandler(req =>
        {
            Assert.Contains("/me/drive?$select=quota", req.RequestUri!.ToString());
            string json = """{"quota":{"used":2147483648,"total":5368709120}}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        });

        var onedrive = new OneDriveProvider("od1", "My OneDrive", "client-id", null, new HttpClient(handler), new InMemoryTokenStore());
        var quota = await onedrive.GetStorageQuotaAsync();

        Assert.NotNull(quota);
        Assert.Equal(2_147_483_648L, quota!.UsedBytes);
        Assert.Equal(5_368_709_120L, quota.TotalBytes);
    }

    [Fact]
    public async Task OneDrive_UploadResumableAsync_WithExistingSession_ResumesFromNextExpectedRange()
    {
        const int totalLength = 9 * 1024 * 1024;
        byte[] payload = Enumerable.Range(0, totalLength).Select(i => (byte)(i % 241)).ToArray();
        string uploadUri = "https://graph.microsoft.com/uploadSession/abc-123";
        byte[]? tailBytes = null;
        var seenMethods = new List<string>();

        var handler = new FakeHandler(req =>
        {
            seenMethods.Add(req.Method.Method);
            if (req.Method == HttpMethod.Get)
            {
                string statusJson = $$"""{"uploadUrl":"{{uploadUri}}","nextExpectedRanges":["{{8 * 1024 * 1024}}-"]}""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(statusJson, Encoding.UTF8, "application/json")
                };
            }

            tailBytes = req.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            string doneJson = JsonSerializer.Serialize(new
            {
                id = "od-resumed-1",
                name = "archive.zip",
                size = totalLength,
                parentReference = new { id = "root" }
            });
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent(doneJson, Encoding.UTF8, "application/json")
            };
        });

        var onedrive = new OneDriveProvider("od1", "My OneDrive", "client-id", null, new HttpClient(handler), new InMemoryTokenStore());
        using var ms = new MemoryStream(payload);

        var item = await onedrive.UploadResumableAsync(
            "root",
            "archive.zip",
            ms,
            totalLength,
            null,
            uploadUri,
            onSessionUpdated: null);

        Assert.Equal("od-resumed-1", item.Id);
        Assert.Equal(["GET", "PUT"], seenMethods);
        Assert.Equal(payload.AsSpan(8 * 1024 * 1024).ToArray(), tailBytes);
    }

    [Fact]
    public async Task S3_MoveOrRenameAsync_SignsCopySourceHeader()
    {
        string? copyAuth = null;
        string? copySource = null;

        var handler = new FakeHandler(req =>
        {
            if (req.Method == HttpMethod.Put)
            {
                copyAuth = req.Headers.TryGetValues("Authorization", out var a) ? a.FirstOrDefault() : null;
                copySource = req.Headers.TryGetValues("x-amz-copy-source", out var c) ? c.FirstOrDefault() : null;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<CopyObjectResult/>") };
            }
            if (req.Method == HttpMethod.Delete)
                return new HttpResponseMessage(HttpStatusCode.NoContent);

            var headResp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
            headResp.Content.Headers.ContentLength = 123;
            return headResp;
        });

        var s3 = new S3CompatibleProvider("s3-1", "My S3", "https://s3.us-east-1.amazonaws.com", "bucket-a", "us-east-1", "AKIA123", "secret123", new HttpClient(handler));
        var moved = await s3.MoveOrRenameAsync("old/file.txt", "new", "renamed.txt");

        Assert.Equal("new/renamed.txt", moved.Id);
        Assert.Equal("/bucket-a/old/file.txt", copySource);
        Assert.NotNull(copyAuth);
        Assert.Contains("SignedHeaders=host;x-amz-content-sha256;x-amz-copy-source;x-amz-date", copyAuth);
    }

    [Fact]
    public async Task S3_UploadAsync_MultipartFailure_AbortsUpload()
    {
        bool aborted = false;
        var handler = new FakeHandler(req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.Query.Contains("uploads="))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""<InitiateMultipartUploadResult><UploadId>up-123</UploadId></InitiateMultipartUploadResult>""")
                };
            }
            if (req.Method == HttpMethod.Put)
                return new HttpResponseMessage(HttpStatusCode.Forbidden);

            if (req.Method == HttpMethod.Delete && req.RequestUri!.Query.Contains("uploadId=up-123"))
            {
                aborted = true;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        });

        var s3 = new S3CompatibleProvider("s3-1", "My S3", "https://s3.us-east-1.amazonaws.com", "bucket-a", "us-east-1", "AKIA123", "secret123", new HttpClient(handler));
        byte[] big = new byte[9 * 1024 * 1024];
        using var ms = new MemoryStream(big);

        await Assert.ThrowsAsync<HttpRequestException>(() => s3.UploadAsync("root", "big.bin", ms, big.Length));
        Assert.True(aborted);
    }

    private sealed class InMemoryTokenStore : ITokenStore
    {
        private OAuthTokenSet? _token = new()
        {
            AccessToken = "od-token",
            RefreshToken = "od-refresh",
            ExpiresInSeconds = 3600,
            ObtainedAtUtc = DateTimeOffset.UtcNow
        };

        public Task<OAuthTokenSet?> LoadAsync(string accountId, CancellationToken ct = default) => Task.FromResult(_token);
        public Task SaveAsync(string accountId, OAuthTokenSet tokens, CancellationToken ct = default) { _token = tokens; return Task.CompletedTask; }
        public Task DeleteAsync(string accountId, CancellationToken ct = default) { _token = null; return Task.CompletedTask; }
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
