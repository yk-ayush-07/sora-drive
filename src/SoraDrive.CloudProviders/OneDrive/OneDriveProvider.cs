using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SoraDrive.CloudProviders.GoogleDrive;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;

namespace SoraDrive.CloudProviders.OneDrive;

/// <summary>
/// Microsoft OneDrive provider built on Microsoft Graph REST API v1.0 with
/// byte-range streaming, chunked upload sessions, in-place updates, and /delta sync.
/// </summary>
public sealed class OneDriveProvider : IResumableCloudProvider
{
    private const string GraphDriveBase = "https://graph.microsoft.com/v1.0/me/drive";
    private const long SimpleUploadLimitBytes = 4 * 1024 * 1024;
    private const int UploadChunkBytes = 8 * 1024 * 1024;

    private readonly string _clientId;
    private readonly string? _clientSecret;
    private readonly HttpClient _httpClient;
    private readonly ITokenStore _tokenStore;
    private readonly OneDriveOAuthPkceClient _oauth;

    public string ProviderId => "onedrive";
    public string AccountId { get; }
    public string DisplayName { get; }

    public OneDriveProvider(
        string accountId,
        string displayName,
        string clientId,
        string? clientSecret = null,
        HttpClient? httpClient = null,
        ITokenStore? tokenStore = null)
    {
        AccountId = accountId;
        DisplayName = displayName;
        _clientId = clientId;
        _clientSecret = clientSecret;
        _httpClient = httpClient ?? HttpRetryHelper.CreatePooledClient();
        _tokenStore = tokenStore ?? new FileTokenStore();
        _oauth = new OneDriveOAuthPkceClient(_httpClient, _tokenStore);
    }

    public async Task<bool> AuthenticateAsync(CancellationToken ct = default)
    {
        var existing = await _tokenStore.LoadAsync(AccountId, ct);
        if (existing is not null && !string.IsNullOrEmpty(existing.RefreshToken))
        {
            await _oauth.GetValidAccessTokenAsync(AccountId, _clientId, _clientSecret, ct);
            return true;
        }

        await _oauth.AuthorizeInteractiveAsync(AccountId, _clientId, _clientSecret, ct);
        return true;
    }

    public async Task<bool> IsAuthenticatedAsync(CancellationToken ct = default)
    {
        var existing = await _tokenStore.LoadAsync(AccountId, ct);
        return existing is not null && (!existing.IsExpired || !string.IsNullOrEmpty(existing.RefreshToken));
    }

    public Task RevokeAsync(CancellationToken ct = default)
        => _tokenStore.DeleteAsync(AccountId, ct);

    public async Task<CloudItem> GetRootAsync(CancellationToken ct = default)
    {
        using var resp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{GraphDriveBase}/root"), ct);
        resp.EnsureSuccessStatusCode();
        var item = await JsonSerializer.DeserializeAsync<GraphDriveItemDto>(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct)!;
        return MapItem(item!, string.Empty);
    }

    public async Task<IReadOnlyList<CloudItem>> ListFolderAsync(string folderId, CancellationToken ct = default)
    {
        string url = folderId == "root"
            ? $"{GraphDriveBase}/root/children?$top=200"
            : $"{GraphDriveBase}/items/{Uri.EscapeDataString(folderId)}/children?$top=200";

        var results = new List<CloudItem>();
        string? nextUrl = url;

        while (!string.IsNullOrEmpty(nextUrl))
        {
            string current = nextUrl;
            using var resp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Get, current), ct);
            resp.EnsureSuccessStatusCode();

            var page = await JsonSerializer.DeserializeAsync<GraphListResponse>(
                await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct)!;

            if (page?.Value is not null)
            {
                foreach (var entry in page.Value)
                    results.Add(MapItem(entry, folderId));
            }
            nextUrl = page?.NextLink;
        }

        return results;
    }

    public async Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default)
    {
        string url = fileId == "root"
            ? $"{GraphDriveBase}/root"
            : $"{GraphDriveBase}/items/{Uri.EscapeDataString(fileId)}";

        using var resp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Get, url), ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();

        var item = await JsonSerializer.DeserializeAsync<GraphDriveItemDto>(
            await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct)!;
        return item is null ? null : MapItem(item, item.ParentReference?.Id ?? "root");
    }

    public async Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default)
    {
        string url = $"{GraphDriveBase}/items/{Uri.EscapeDataString(fileId)}/content";
        using var resp = await SendAuthorizedAsync(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(offset, offset + length - 1);
            return req;
        }, ct);

        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsByteArrayAsync(ct);
    }

    public Task<CloudItem> UploadAsync(
        string parentFolderId,
        string fileName,
        Stream content,
        long totalLength,
        IReadOnlyDictionary<string, string>? appProperties = null,
        IProgress<long>? progress = null,
        CancellationToken ct = default)
        => UploadResumableAsync(parentFolderId, fileName, content, totalLength, null, null, null, appProperties, progress, ct);

    public Task<CloudItem> UpdateFileAsync(
        string fileId,
        string fileName,
        Stream content,
        long totalLength,
        IReadOnlyDictionary<string, string>? appProperties = null,
        IProgress<long>? progress = null,
        CancellationToken ct = default)
        => UploadResumableAsync("root", fileName, content, totalLength, fileId, null, null, appProperties, progress, ct);

    public Task<CloudItem> UploadResumableAsync(
        string parentFolderId,
        string fileName,
        Stream content,
        long totalLength,
        string? existingRemoteFileId,
        string? existingSessionUri,
        Action<ResumableUploadState>? onSessionUpdated,
        IReadOnlyDictionary<string, string>? appProperties = null,
        IProgress<long>? progress = null,
        CancellationToken ct = default)
    {
        bool isUpdate = !string.IsNullOrEmpty(existingRemoteFileId);
        string simpleUrl = isUpdate
            ? $"{GraphDriveBase}/items/{Uri.EscapeDataString(existingRemoteFileId!)}/content"
            : parentFolderId == "root"
                ? $"{GraphDriveBase}/root:/{Uri.EscapeDataString(fileName)}:/content"
                : $"{GraphDriveBase}/items/{Uri.EscapeDataString(parentFolderId)}:/{Uri.EscapeDataString(fileName)}:/content";

        string sessionUrl = isUpdate
            ? $"{GraphDriveBase}/items/{Uri.EscapeDataString(existingRemoteFileId!)}/createUploadSession"
            : parentFolderId == "root"
                ? $"{GraphDriveBase}/root:/{Uri.EscapeDataString(fileName)}:/createUploadSession"
                : $"{GraphDriveBase}/items/{Uri.EscapeDataString(parentFolderId)}:/{Uri.EscapeDataString(fileName)}:/createUploadSession";

        return UploadCoreAsync(simpleUrl, sessionUrl, isUpdate ? "root" : parentFolderId, content, totalLength, existingSessionUri, onSessionUpdated, progress, ct);
    }

    private async Task<CloudItem> UploadCoreAsync(
        string simpleUrl,
        string sessionUrl,
        string fallbackParentId,
        Stream content,
        long totalLength,
        string? existingSessionUri,
        Action<ResumableUploadState>? onSessionUpdated,
        IProgress<long>? progress,
        CancellationToken ct)
    {
        if (totalLength <= SimpleUploadLimitBytes && string.IsNullOrEmpty(existingSessionUri))
        {
            byte[] data = new byte[Math.Max(0, (int)totalLength)];
            int read = 0;
            while (read < data.Length)
            {
                int n = await content.ReadAsync(data.AsMemory(read, data.Length - read), ct);
                if (n == 0) break;
                read += n;
            }

            using var resp = await SendAuthorizedAsync(() =>
            {
                var req = new HttpRequestMessage(HttpMethod.Put, simpleUrl)
                {
                    Content = new ByteArrayContent(data, 0, read)
                };
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                return req;
            }, ct);
            resp.EnsureSuccessStatusCode();
            progress?.Report(read);

            var dto = await JsonSerializer.DeserializeAsync<GraphDriveItemDto>(
                await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct)!;
            return MapItem(dto!, dto!.ParentReference?.Id ?? fallbackParentId);
        }

        Uri? uploadUri = null;
        long uploaded = 0;

        if (!string.IsNullOrEmpty(existingSessionUri) && Uri.TryCreate(existingSessionUri, UriKind.Absolute, out var savedUri))
        {
            using var statusResp = await _httpClient.GetAsync(savedUri, ct);
            if (statusResp.IsSuccessStatusCode)
            {
                var statusDto = await JsonSerializer.DeserializeAsync<GraphUploadSessionDto>(
                    await statusResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
                uploadUri = savedUri;
                uploaded = ParseNextExpectedRange(statusDto?.NextExpectedRanges, totalLength);
            }
            else if (statusResp.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.Gone))
            {
                statusResp.EnsureSuccessStatusCode();
            }
        }

        if (uploadUri is null)
        {
            string sessionPayload = JsonSerializer.Serialize(new
            {
                item = new Dictionary<string, object> { ["@microsoft.graph.conflictBehavior"] = "replace" }
            });

            using var sessionResp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Post, sessionUrl)
            {
                Content = new StringContent(sessionPayload, Encoding.UTF8, "application/json")
            }, ct);
            sessionResp.EnsureSuccessStatusCode();

            var sessionDto = await JsonSerializer.DeserializeAsync<GraphUploadSessionDto>(
                await sessionResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct)!;
            uploadUri = new(sessionDto!.UploadUrl);
            uploaded = 0;
            onSessionUpdated?.Invoke(new ResumableUploadState(uploadUri.ToString(), 0));
        }
        else if (uploaded > 0)
        {
            await AdvanceStreamAsync(content, uploaded, ct);
            onSessionUpdated?.Invoke(new ResumableUploadState(uploadUri.ToString(), uploaded));
            progress?.Report(uploaded);
        }

        byte[] buffer = new byte[UploadChunkBytes];
        GraphDriveItemDto? finalDto = null;

        while (uploaded < totalLength)
        {
            int toRead = (int)Math.Min(buffer.Length, totalLength - uploaded);
            int read = 0;
            while (read < toRead)
            {
                int n = await content.ReadAsync(buffer.AsMemory(read, toRead - read), ct);
                if (n == 0) break;
                read += n;
            }
            if (read == 0) break;

            long rangeStart = uploaded;
            long rangeEnd = uploaded + read - 1;
            int chunkLen = read;

            using var putResp = await HttpRetryHelper.SendWithBackoffAsync(() =>
            {
                var putReq = new HttpRequestMessage(HttpMethod.Put, uploadUri)
                {
                    Content = new ByteArrayContent(buffer, 0, chunkLen)
                };
                putReq.Content.Headers.ContentLength = chunkLen;
                putReq.Content.Headers.ContentRange = new ContentRangeHeaderValue(rangeStart, rangeEnd, totalLength);
                return _httpClient.SendAsync(putReq, ct);
            }, ct: ct);

            putResp.EnsureSuccessStatusCode();
            uploaded += read;
            onSessionUpdated?.Invoke(new ResumableUploadState(uploadUri.ToString(), uploaded));
            progress?.Report(uploaded);

            if (putResp.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created)
            {
                finalDto = await JsonSerializer.DeserializeAsync<GraphDriveItemDto>(
                    await putResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            }
        }

        return finalDto is not null
            ? MapItem(finalDto, finalDto.ParentReference?.Id ?? fallbackParentId)
            : throw new InvalidOperationException("OneDrive upload completed without item metadata response.");
    }

    private static long ParseNextExpectedRange(IReadOnlyList<string>? ranges, long totalLength)
    {
        if (ranges is null || ranges.Count == 0)
            return 0;

        string first = ranges[0];
        int dash = first.IndexOf('-');
        string startPart = dash >= 0 ? first[..dash] : first;
        if (long.TryParse(startPart, out long start))
            return Math.Clamp(start, 0, totalLength);
        return 0;
    }

    private static async Task AdvanceStreamAsync(Stream stream, long offset, CancellationToken ct)
    {
        if (offset <= 0) return;
        if (stream.CanSeek)
        {
            stream.Position = offset;
            return;
        }

        byte[] discard = new byte[Math.Min(65536, (int)offset)];
        long remaining = offset;
        while (remaining > 0)
        {
            int read = await stream.ReadAsync(discard.AsMemory(0, (int)Math.Min(discard.Length, remaining)), ct);
            if (read == 0)
                throw new EndOfStreamException("Upload source stream ended before expected resume offset.");
            remaining -= read;
        }
    }

    public async Task<CloudItem> CreateFolderAsync(string parentFolderId, string folderName, CancellationToken ct = default)
    {
        string url = parentFolderId == "root"
            ? $"{GraphDriveBase}/root/children"
            : $"{GraphDriveBase}/items/{Uri.EscapeDataString(parentFolderId)}/children";

        string json = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["name"] = folderName,
            ["folder"] = new { },
            ["@microsoft.graph.conflictBehavior"] = "rename"
        });

        using var resp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        }, ct);
        resp.EnsureSuccessStatusCode();

        var dto = await JsonSerializer.DeserializeAsync<GraphDriveItemDto>(
            await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct)!;
        return MapItem(dto!, parentFolderId);
    }

    public async Task DeleteAsync(string fileId, CancellationToken ct = default)
    {
        using var resp = await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Delete, $"{GraphDriveBase}/items/{Uri.EscapeDataString(fileId)}"),
            ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<CloudItem> MoveOrRenameAsync(string fileId, string? newParentId, string? newName, CancellationToken ct = default)
    {
        var patchBody = new Dictionary<string, object>();
        if (!string.IsNullOrEmpty(newName))
            patchBody["name"] = newName;
        if (!string.IsNullOrEmpty(newParentId))
            patchBody["parentReference"] = new { id = newParentId == "root" ? "root" : newParentId };

        using var resp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Patch, $"{GraphDriveBase}/items/{Uri.EscapeDataString(fileId)}")
        {
            Content = new StringContent(JsonSerializer.Serialize(patchBody), Encoding.UTF8, "application/json")
        }, ct);
        resp.EnsureSuccessStatusCode();

        var dto = await JsonSerializer.DeserializeAsync<GraphDriveItemDto>(
            await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct)!;
        return MapItem(dto!, dto!.ParentReference?.Id ?? newParentId ?? "root");
    }

    public async Task<string?> CreateShareLinkAsync(string fileId, CancellationToken ct = default)
    {
        string body = JsonSerializer.Serialize(new { type = "view", scope = "anonymous" });
        using var resp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Post, $"{GraphDriveBase}/items/{Uri.EscapeDataString(fileId)}/createLink")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }, ct);
        if (!resp.IsSuccessStatusCode) return null;

        var dto = await JsonSerializer.DeserializeAsync<GraphCreateLinkResponse>(
            await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return dto?.Link?.WebUrl;
    }

    public async Task<CloudStorageQuota?> GetStorageQuotaAsync(CancellationToken ct = default)
    {
        using var resp = await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, $"{GraphDriveBase}?$select=quota"),
            ct);
        resp.EnsureSuccessStatusCode();

        var dto = await JsonSerializer.DeserializeAsync<GraphDriveQuotaResponse>(
            await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (dto?.Quota is null) return null;

        long used = Math.Max(0, dto.Quota.Used);
        long? total = dto.Quota.Total > 0 ? dto.Quota.Total : null;
        return new CloudStorageQuota(used, total);
    }

    public async Task<CloudDeltaBatch?> GetDeltaChangesAsync(string? cursor, CancellationToken ct = default)
    {
        string? url = string.IsNullOrEmpty(cursor) ? $"{GraphDriveBase}/root/delta" : cursor;
        var changes = new List<CloudDeltaChange>();
        string newCursor = cursor ?? string.Empty;

        while (!string.IsNullOrEmpty(url))
        {
            string current = url;
            using var resp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Get, current), ct);
            resp.EnsureSuccessStatusCode();

            var page = await JsonSerializer.DeserializeAsync<GraphDeltaResponse>(
                await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct)!;

            if (page?.Value is not null)
            {
                foreach (var entry in page.Value)
                {
                    if (string.IsNullOrEmpty(entry.Id) || entry.Root is not null)
                        continue;

                    if (entry.Deleted is not null)
                    {
                        changes.Add(new CloudDeltaChange(entry.Id, entry.ParentReference?.Id, true, null));
                    }
                    else
                    {
                        string parentId = entry.ParentReference?.Id ?? "root";
                        changes.Add(new CloudDeltaChange(entry.Id, parentId, false, MapItem(entry, parentId)));
                    }
                }
            }

            if (!string.IsNullOrEmpty(page?.DeltaLink))
                newCursor = page.DeltaLink;

            url = page?.NextLink;
        }

        return new CloudDeltaBatch(newCursor, changes);
    }

    private async Task<HttpResponseMessage> SendAuthorizedAsync(Func<HttpRequestMessage> buildRequest, CancellationToken ct)
    {
        return await HttpRetryHelper.SendWithBackoffAsync(async () =>
        {
            string token = await _oauth.GetValidAccessTokenAsync(AccountId, _clientId, _clientSecret, ct);
            var req = buildRequest();
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                resp.Dispose();
                var existing = await _tokenStore.LoadAsync(AccountId, ct);
                if (existing is not null)
                {
                    existing.ExpiresInSeconds = 0;
                    await _tokenStore.SaveAsync(AccountId, existing, ct);
                }
                token = await _oauth.GetValidAccessTokenAsync(AccountId, _clientId, _clientSecret, ct);
                var retryReq = buildRequest();
                retryReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                return await _httpClient.SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, ct);
            }

            return resp;
        }, ct: ct);
    }

    private static CloudItem MapItem(GraphDriveItemDto d, string parentId)
    {
        bool isFolder = d.Folder is not null;
        string name = d.Name ?? "untitled";
        bool isEncrypted = !isFolder && SoraEncryptedContainerMath.IsEncryptedFileName(name);
        long? plainSize = isEncrypted ? SoraEncryptedContainerMath.ComputePlaintextLength(d.Size) : null;

        return new CloudItem
        {
            Id = d.Id ?? string.Empty,
            Name = name,
            ParentId = parentId,
            IsFolder = isFolder,
            Size = d.Size,
            IsEncrypted = isEncrypted,
            PlaintextSize = plainSize,
            WebViewLink = d.WebUrl,
            CreatedTime = d.CreatedDateTime ?? DateTimeOffset.UtcNow,
            ModifiedTime = d.LastModifiedDateTime ?? DateTimeOffset.UtcNow
        };
    }

    private sealed class GraphListResponse
    {
        [JsonPropertyName("value")] public List<GraphDriveItemDto>? Value { get; set; }
        [JsonPropertyName("@odata.nextLink")] public string? NextLink { get; set; }
    }

    private sealed class GraphDeltaResponse
    {
        [JsonPropertyName("value")] public List<GraphDriveItemDto>? Value { get; set; }
        [JsonPropertyName("@odata.nextLink")] public string? NextLink { get; set; }
        [JsonPropertyName("@odata.deltaLink")] public string? DeltaLink { get; set; }
    }

    private sealed class GraphDriveItemDto
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("size")] public long Size { get; set; }
        [JsonPropertyName("webUrl")] public string? WebUrl { get; set; }
        [JsonPropertyName("createdDateTime")] public DateTimeOffset? CreatedDateTime { get; set; }
        [JsonPropertyName("lastModifiedDateTime")] public DateTimeOffset? LastModifiedDateTime { get; set; }
        [JsonPropertyName("folder")] public object? Folder { get; set; }
        [JsonPropertyName("deleted")] public object? Deleted { get; set; }
        [JsonPropertyName("root")] public object? Root { get; set; }
        [JsonPropertyName("parentReference")] public GraphParentRef? ParentReference { get; set; }
    }

    private sealed class GraphParentRef
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
    }

    private sealed class GraphUploadSessionDto
    {
        [JsonPropertyName("uploadUrl")] public string UploadUrl { get; set; } = string.Empty;
        [JsonPropertyName("nextExpectedRanges")] public List<string>? NextExpectedRanges { get; set; }
    }

    private sealed class GraphCreateLinkResponse
    {
        [JsonPropertyName("link")] public GraphShareLink? Link { get; set; }
    }

    private sealed class GraphShareLink
    {
        [JsonPropertyName("webUrl")] public string? WebUrl { get; set; }
    }

    private sealed class GraphDriveQuotaResponse
    {
        [JsonPropertyName("quota")] public GraphQuotaDto? Quota { get; set; }
    }

    private sealed class GraphQuotaDto
    {
        [JsonPropertyName("used")] public long Used { get; set; }
        [JsonPropertyName("total")] public long Total { get; set; }
    }
}
