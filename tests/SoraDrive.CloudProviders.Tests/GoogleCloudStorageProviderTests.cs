using System.Net;
using System.Security.Cryptography;
using System.Text;
using SoraDrive.CloudProviders.Gcs;
using SoraDrive.CloudProviders.GoogleDrive;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using Xunit;

namespace SoraDrive.CloudProviders.Tests;

public sealed class GoogleCloudStorageProviderTests
{
    [Fact]
    public async Task ListFolderAsync_SendsBearerAuth_AndParsesGenerationMetadata()
    {
        var captured = new List<CapturedRequest>();
        var handler = new FakeHandler(req =>
        {
            string json = """
            {
              "prefixes": ["docs/"],
              "items": [
                {
                  "name": "docs/report.txt",
                  "bucket": "my-bucket",
                  "generation": "1710000000000001",
                  "metageneration": "2",
                  "etag": "CK2exampleETag==",
                  "md5Hash": "XUFAKrxLkryzT1B6vC3RJA==",
                  "size": "1234",
                  "contentType": "text/plain",
                  "timeCreated": "2026-12-01T10:00:00.000Z",
                  "updated": "2026-12-02T11:00:00.000Z"
                },
                {
                  "name": "notes.txt",
                  "generation": "1710000000000002",
                  "metageneration": "1",
                  "etag": "CNrexampleETag==",
                  "size": "5",
                  "updated": "2026-12-02T12:00:00.000Z"
                }
              ]
            }
            """;
            return JsonResponse(json);
        }, captured);

        var provider = CreateProvider(handler);
        var items = await provider.ListFolderAsync("root");

        var req = Assert.Single(captured);
        Assert.Equal("Bearer gcs-test-token", req.Authorization);
        Assert.Contains("https://storage.googleapis.com/storage/v1/b/my-bucket/o", req.Uri);
        Assert.Contains("delimiter=%2F", req.Uri);

        Assert.Equal(3, items.Count);
        Assert.True(items[0].IsFolder);
        Assert.Equal("docs/", items[0].Id);
        Assert.Equal("docs", items[0].Name);

        var file = items[1];
        Assert.Equal("docs/report.txt", file.Id);
        Assert.Equal("report.txt", file.Name);
        Assert.Equal("root", file.ParentId);
        Assert.False(file.IsFolder);
        Assert.Equal(1234L, file.Size);
        Assert.Equal("1710000000000001", file.Generation);
        Assert.Equal("2", file.Metageneration);
        Assert.Equal("CK2exampleETag==", file.ETag);
        Assert.Equal("XUFAKrxLkryzT1B6vC3RJA==", file.Md5HashBase64);
        Assert.Equal("text/plain", file.MimeType);
        Assert.Equal(new DateTimeOffset(2026, 12, 2, 11, 0, 0, TimeSpan.Zero), file.ModifiedTime);

        Assert.Equal("1710000000000002", items[2].Generation);
    }

    [Fact]
    public async Task UploadAsync_SendsIfGenerationMatchZero()
    {
        byte[] payload = Encoding.UTF8.GetBytes("hello gcs");
        string md5 = Md5Base64(payload);
        var captured = new List<CapturedRequest>();
        var handler = new FakeHandler(_ => JsonResponse(ObjectJson("new.txt", payload.LongLength, "1710000000000099", md5)), captured);

        var provider = CreateProvider(handler);
        using var ms = new MemoryStream(payload);
        var item = await provider.UploadAsync("root", "new.txt", ms, payload.LongLength);

        var req = Assert.Single(captured);
        Assert.Equal("POST", req.Method);
        Assert.Contains("https://storage.googleapis.com/upload/storage/v1/b/my-bucket/o", req.Uri);
        Assert.Contains("uploadType=media", req.Uri);
        Assert.Contains("name=new.txt", req.Uri);
        Assert.Contains("ifGenerationMatch=0", req.Uri);
        Assert.Equal(payload, req.Body);
        // Streaming media upload computes MD5 incrementally on the fly and verifies
        // it post-response via VerifyMd5 instead of pre-buffering the whole payload.
        Assert.Null(req.ContentMd5);

        Assert.Equal("new.txt", item.Id);
        Assert.Equal("1710000000000099", item.Generation);
    }

    [Fact]
    public async Task UpdateWithGenerationAsync_SendsExpectedGeneration()
    {
        byte[] payload = Encoding.UTF8.GetBytes("updated content");
        string md5 = Md5Base64(payload);
        var captured = new List<CapturedRequest>();
        var handler = new FakeHandler(_ => JsonResponse(ObjectJson("docs/report.txt", payload.LongLength, "1710000000000022", md5)), captured);

        var provider = CreateProvider(handler);
        using var ms = new MemoryStream(payload);
        var item = await provider.UpdateWithGenerationAsync("docs/report.txt", "report.txt", ms, payload.LongLength, "1710000000000001");

        var req = Assert.Single(captured);
        Assert.Contains("name=docs%2Freport.txt", req.Uri);
        Assert.Contains("ifGenerationMatch=1710000000000001", req.Uri);
        Assert.Equal("1710000000000022", item.Generation);
    }

    [Fact]
    public async Task UpdateWithGenerationAsync_Http412_ThrowsCloudPreconditionFailedException()
    {
        byte[] payload = Encoding.UTF8.GetBytes("stale write");
        var captured = new List<CapturedRequest>();
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.PreconditionFailed)
        {
            Content = new StringContent("""{"error":{"code":412,"message":"Precondition Failed"}}""", Encoding.UTF8, "application/json")
        }, captured);

        var provider = CreateProvider(handler);
        using var ms = new MemoryStream(payload);

        var ex = await Assert.ThrowsAsync<CloudPreconditionFailedException>(() =>
            provider.UpdateWithGenerationAsync("docs/report.txt", "report.txt", ms, payload.LongLength, "1710000000000001"));

        Assert.Equal("docs/report.txt", ex.FileId);
        Assert.Equal("1710000000000001", ex.ExpectedGeneration);
    }

    [Fact]
    public async Task DeleteWithGenerationAsync_SendsPrecondition_AndMaps412()
    {
        var captured = new List<CapturedRequest>();
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.PreconditionFailed)
        {
            Content = new StringContent("precondition failed")
        }, captured);

        var provider = CreateProvider(handler);
        var ex = await Assert.ThrowsAsync<CloudPreconditionFailedException>(() =>
            provider.DeleteWithGenerationAsync("docs/report.txt", "1710000000000001"));

        Assert.Equal("docs/report.txt", ex.FileId);
        var req = Assert.Single(captured);
        Assert.Equal("DELETE", req.Method);
        Assert.Contains("ifGenerationMatch=1710000000000001", req.Uri);
    }

    [Fact]
    public async Task ReadRangeFromGenerationAsync_SendsGenerationAndRangeHeader_AndVerifiesBytes()
    {
        byte[] slice = Encoding.UTF8.GetBytes("0123456789");
        var captured = new List<CapturedRequest>();
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(slice)
        }, captured);

        var provider = CreateProvider(handler);
        byte[] got = await provider.ReadRangeFromGenerationAsync("docs/report.txt", 100, 10, "1710000000000001");

        Assert.Equal(slice, got);
        var req = Assert.Single(captured);
        Assert.Contains("generation=1710000000000001", req.Uri);
        Assert.Contains("alt=media", req.Uri);
        Assert.Equal("bytes=100-109", req.Range);
        Assert.Equal("Bearer gcs-test-token", req.Authorization);
    }

    [Fact]
    public async Task UploadResumableAsync_Handles308OffsetQuery_AndResumesInterruptedTransfer()
    {
        const int totalLength = 400_000;
        byte[] payload = new byte[totalLength];
        for (int i = 0; i < payload.Length; i++)
            payload[i] = (byte)(i % 251);
        string md5 = Md5Base64(payload);
        string sessionUri = "https://storage.googleapis.com/upload/storage/v1/b/my-bucket/o?uploadType=resumable&upload_id=xyz-123";

        var captured = new List<CapturedRequest>();
        int statusQueries = 0;
        long serverCommitted = 0;

        var handler = new FakeHandler(req =>
        {
            if (req.Method == "POST")
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(string.Empty) };
                resp.Headers.Location = new Uri(sessionUri);
                return resp;
            }

            // PUT to the session URI. Status queries are empty PUTs with "bytes */<total>".
            if (req.ContentRange == $"bytes */{totalLength}" || (req.Body.Length == 0 && req.ContentRange is not null && req.ContentRange.Contains('*')))
            {
                statusQueries++;
                return ResumeIncomplete($"bytes=0-{serverCommitted - 1}");
            }

            long start = ParseContentRangeStart(req.ContentRange!);
            if (start == 0)
            {
                serverCommitted = 100_000; // interrupted mid-chunk: only 100,000 committed
                return ResumeIncomplete("bytes=0-99999");
            }
            if (start == 100_000)
            {
                serverCommitted = 362_144; // full 256 KiB chunk accepted (100000 + 262144)
                return ResumeIncomplete("bytes=0-362143");
            }
            if (start == 362_144)
                return JsonResponse(ObjectJson("archive.bin", totalLength, "1710000000000777", md5));
            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        }, captured);

        var provider = CreateProvider(handler);
        var sessions = new List<ResumableUploadState>();
        using var ms = new MemoryStream(payload);

        var item = await provider.UploadResumableAsync(
            "root", "archive.bin", ms, totalLength,
            existingRemoteFileId: null,
            existingSessionUri: null,
            onSessionUpdated: s => sessions.Add(s));

        Assert.Equal("archive.bin", item.Id);
        Assert.Equal("1710000000000777", item.Generation);
        Assert.NotEmpty(sessions);
        Assert.Equal(sessionUri, sessions[0].SessionUri);

        var initiate = captured.First(r => r.Method == "POST");
        Assert.Contains("uploadType=resumable", initiate.Uri);
        Assert.Contains("ifGenerationMatch=0", initiate.Uri);
        Assert.Equal(totalLength.ToString(), initiate.UploadContentLength);

        Assert.Equal(1, statusQueries);
        var chunkPuts = captured
            .Where(r => r.Method == "PUT" && r.ContentRange != $"bytes */{totalLength}")
            .ToList();
        Assert.Equal([0L, 100000L, 362144L], chunkPuts.Select(r => ParseContentRangeStart(r.ContentRange!)).ToArray());
        Assert.Equal(payload.AsSpan(100000, 262144).ToArray(), chunkPuts[1].Body);
        Assert.Equal(payload.AsSpan(362144).ToArray(), chunkPuts[2].Body);
    }

    [Fact]
    public async Task UploadAsync_Md5Mismatch_ThrowsInvalidDataException()
    {
        byte[] payload = Encoding.UTF8.GetBytes("integrity matters");
        string wrongMd5 = Md5Base64(Encoding.UTF8.GetBytes("something else entirely"));
        var captured = new List<CapturedRequest>();
        var handler = new FakeHandler(_ => JsonResponse(ObjectJson("new.txt", payload.LongLength, "1710000000000099", wrongMd5)), captured);

        var provider = CreateProvider(handler);
        using var ms = new MemoryStream(payload);

        await Assert.ThrowsAsync<InvalidDataException>(() => provider.UploadAsync("root", "new.txt", ms, payload.LongLength));
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static GoogleCloudStorageProvider CreateProvider(FakeHandler handler)
        => new(
            "gcs-1",
            "My GCS",
            "my-bucket",
            prefix: null,
            credentialsPath: null,
            tokenStore: new InMemoryTokenStore(),
            httpClient: new HttpClient(handler));

    private static string Md5Base64(byte[] data) => Convert.ToBase64String(MD5.HashData(data));

    private static string ObjectJson(string name, long size, string generation, string md5Hash)
        => $$"""
        {
          "name": "{{name}}",
          "bucket": "my-bucket",
          "generation": "{{generation}}",
          "metageneration": "1",
          "etag": "etag-{{generation}}",
          "md5Hash": "{{md5Hash}}",
          "size": "{{size}}",
          "contentType": "application/octet-stream",
          "timeCreated": "2026-12-01T10:00:00.000Z",
          "updated": "2026-12-02T10:00:00.000Z"
        }
        """;

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage ResumeIncomplete(string range)
    {
        var resp = new HttpResponseMessage((HttpStatusCode)308) { Content = new StringContent(string.Empty) };
        resp.Headers.TryAddWithoutValidation("Range", range);
        resp.Content.Headers.TryAddWithoutValidation("Content-Range", range.Replace("bytes=", "bytes "));
        return resp;
    }

    private static long ParseContentRangeStart(string contentRange)
    {
        // "bytes 100000-361143/400000"
        string spec = contentRange["bytes ".Length..];
        int dash = spec.IndexOf('-');
        return long.Parse(spec[..dash]);
    }

    private sealed record CapturedRequest(
        string Method,
        string Uri,
        string? Authorization,
        string? Range,
        string? ContentRange,
        string? UploadContentLength,
        string? ContentMd5,
        byte[] Body);

    private sealed class FakeHandler(
        Func<CapturedRequest, HttpResponseMessage> respond,
        List<CapturedRequest> captured) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] body = request.Content is null
                ? []
                : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            var capturedReq = new CapturedRequest(
                request.Method.Method,
                request.RequestUri!.ToString(),
                Header(request, "Authorization"),
                request.Headers.Range?.ToString(),
                Header(request, "Content-Range"),
                Header(request, "X-Upload-Content-Length"),
                Header(request, "Content-MD5"),
                body);
            captured.Add(capturedReq);
            return respond(capturedReq);
        }

        private static string? Header(HttpRequestMessage req, string name)
        {
            if (req.Headers.TryGetValues(name, out var values))
                return values.FirstOrDefault();
            if (req.Content?.Headers.TryGetValues(name, out var contentValues) == true)
                return contentValues.FirstOrDefault();
            return null;
        }
    }

    [Fact]
    public async Task UploadResumableAsync_WithExistingRemoteFileAndGeneration_SendsIfGenerationMatchAndHandles412()
    {
        var captured = new List<CapturedRequest>();
        var handler = new FakeHandler(req =>
        {
            if (req.Method == "POST" && req.Uri.Contains("uploadType=resumable", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.PreconditionFailed) { Content = new StringContent("precondition failed") };
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        }, captured);
        var provider = CreateProvider(handler);

        byte[] payload = Encoding.UTF8.GetBytes("updated content");
        await using var ms = new MemoryStream(payload);

        await Assert.ThrowsAsync<CloudPreconditionFailedException>(() =>
            provider.UploadResumableAsync(
                "root",
                "existing.txt",
                ms,
                payload.Length,
                existingRemoteFileId: "my-bucket/existing.txt",
                existingSessionUri: null,
                onSessionUpdated: null,
                appProperties: null,
                progress: null,
                expectedGeneration: "42"));

        Assert.Single(captured);
        Assert.Contains("ifGenerationMatch=42", captured[0].Uri, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UploadMediaAsync_StreamsSeekableContentAndVerifiesMd5Mismatch()
    {
        var captured = new List<CapturedRequest>();
        byte[] payload = Encoding.UTF8.GetBytes("streamed-media-payload");
        string wrongMd5 = Md5Base64(Encoding.UTF8.GetBytes("different-payload"));

        var handler = new FakeHandler(req =>
        {
            Assert.Equal("POST", req.Method);
            Assert.Contains("uploadType=media", req.Uri, StringComparison.Ordinal);
            Assert.Equal(payload, req.Body);
            return JsonResponse(ObjectJson("media.txt", payload.LongLength, "77", wrongMd5));
        }, captured);
        var provider = CreateProvider(handler);

        await using var ms = new MemoryStream(payload);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            provider.UploadAsync("root", "media.txt", ms, payload.Length));

        Assert.Single(captured);
    }

    [Fact]
    public async Task UploadResumableAsync_RampsChunkSizesInExact256KiBMultiples()
    {
        const int quantum = 256 * 1024;
        // 2 MiB + 123 bytes: expects ramp 256 KiB -> 512 KiB -> 1 MiB -> remaining 256 KiB + 123 B.
        byte[] payload = new byte[(2 * 1024 * 1024) + 123];
        new Random(99).NextBytes(payload);
        string md5 = Md5Base64(payload);
        var chunkSizes = new List<int>();
        var captured = new List<CapturedRequest>();

        var handler = new FakeHandler(req =>
        {
            if (req.Method == "POST")
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK);
                resp.Headers.TryAddWithoutValidation("Location", "https://storage.googleapis.com/upload/session/ramp-1");
                return resp;
            }
            if (req.Method == "PUT")
            {
                long start = ParseContentRangeStart(req.ContentRange!);
                chunkSizes.Add(req.Body.Length);
                long committedEnd = start + req.Body.Length;
                if (committedEnd >= payload.LongLength)
                    return JsonResponse(ObjectJson("ramp.bin", payload.LongLength, "500", md5));
                return ResumeIncomplete($"bytes=0-{committedEnd - 1}");
            }
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        }, captured);

        var provider = CreateProvider(handler);
        await using var ms = new MemoryStream(payload);
        var item = await provider.UploadResumableAsync("root", "ramp.bin", ms, payload.LongLength, null, null, null);

        Assert.Equal("500", item.Generation);
        Assert.True(chunkSizes.Count < 8, $"Expected adaptive ramp fewer than 8 chunks, got {chunkSizes.Count}: [{string.Join(", ", chunkSizes)}]");
        Assert.Equal(quantum, chunkSizes[0]);
        Assert.Equal(quantum * 2, chunkSizes[1]);
        foreach (int size in chunkSizes[..^1])
            Assert.Equal(0, size % quantum);
    }

    [Fact]
    public async Task ListenForChangesAsync_PubSubPullSignalsBeforeAck_AndNoOpsWhenUnconfigured()
    {
        var unconfiguredCaptured = new List<CapturedRequest>();
        var unconfigured = CreateProvider(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError), unconfiguredCaptured));
        bool signaled = false;
        await unconfigured.ListenForChangesAsync(() => signaled = true);
        Assert.False(signaled);
        Assert.Empty(unconfiguredCaptured);

        var events = new List<string>();
        var captured = new List<CapturedRequest>();
        using var cts = new CancellationTokenSource();
        var handler = new FakeHandler(req =>
        {
            if (req.Uri.EndsWith(":pull", StringComparison.Ordinal))
            {
                events.Add("pull");
                return JsonResponse("""{"receivedMessages":[{"ackId":"ack-1","message":{"data":"e30="}},{"ackId":"ack-2","message":{"data":"e30="}}]}""");
            }
            if (req.Uri.EndsWith(":acknowledge", StringComparison.Ordinal))
            {
                events.Add("ack");
                string body = Encoding.UTF8.GetString(req.Body);
                Assert.Contains("ack-1", body, StringComparison.Ordinal);
                Assert.Contains("ack-2", body, StringComparison.Ordinal);
                cts.Cancel();
                return JsonResponse("{}");
            }
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        }, captured);

        var configured = new GoogleCloudStorageProvider(
            "gcs-1",
            "My GCS",
            "my-bucket",
            prefix: null,
            credentialsPath: null,
            tokenStore: new InMemoryTokenStore(),
            httpClient: new HttpClient(handler),
            pubSubSubscription: "projects/my-proj/subscriptions/my-sub",
            pubSubBaseUrl: "https://pubsub.googleapis.com/v1");

        await configured.ListenForChangesAsync(() => events.Add("signal"), cts.Token);

        Assert.Equal(["pull", "signal", "ack"], events);
    }

    [Fact]
    public async Task ListenForChangesAsync_RejectsInvalidSubscriptionPath()
    {
        var provider = new GoogleCloudStorageProvider(
            "gcs-1",
            "My GCS",
            "my-bucket",
            prefix: null,
            credentialsPath: null,
            tokenStore: new InMemoryTokenStore(),
            httpClient: new HttpClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError), [])),
            pubSubSubscription: "projects/my-proj/../subscriptions/evil");

        await Assert.ThrowsAsync<ArgumentException>(() => provider.ListenForChangesAsync(() => { }));
    }

    private sealed class InMemoryTokenStore : ITokenStore
    {
        private OAuthTokenSet? _token = new()
        {
            AccessToken = "gcs-test-token",
            RefreshToken = "gcs-refresh",
            ExpiresInSeconds = 3600,
            ObtainedAtUtc = DateTimeOffset.UtcNow
        };

        public Task<OAuthTokenSet?> LoadAsync(string accountId, CancellationToken ct = default) => Task.FromResult(_token);
        public Task SaveAsync(string accountId, OAuthTokenSet tokens, CancellationToken ct = default) { _token = tokens; return Task.CompletedTask; }
        public Task DeleteAsync(string accountId, CancellationToken ct = default) { _token = null; return Task.CompletedTask; }
    }
}
