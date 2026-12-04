using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;

namespace SoraDrive.CloudProviders.GoogleDrive;

/// <summary>
/// Google Drive API v3 provider supporting OAuth 2.0 PKCE, HTTP Range byte-streaming,
/// chunked resumable uploads, and encrypted metadata passthrough.
/// </summary>
public sealed class GoogleDriveProvider : IResumableCloudProvider
{
    private const string DriveApiBase = "https://www.googleapis.com/drive/v3";
    private const string DriveUploadBase = "https://www.googleapis.com/upload/drive/v3";
    private const string FolderMimeType = "application/vnd.google-apps.folder";
    private const int UploadChunkBytes = 8 * 1024 * 1024; // 8 MiB (multiple of 256 KiB required by Drive API)

    private readonly HttpClient _httpClient;
    private readonly GoogleOAuthPkceClient _oauth;
    private readonly ITokenStore _tokenStore;
    private readonly string _clientId;
    private readonly string? _clientSecret;

    public string ProviderId => "google-drive";
    public string AccountId { get; }
    public string DisplayName { get; }

    public GoogleDriveProvider(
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
        _oauth = new GoogleOAuthPkceClient(_httpClient, _tokenStore);
    }

    public async Task<bool> AuthenticateAsync(CancellationToken ct = default)
    {
        var existing = await _tokenStore.LoadAsync(AccountId, ct);
        if (existing is not null && !string.IsNullOrEmpty(existing.RefreshToken))
        {
            await _oauth.GetValidAccessTokenAsync(AccountId, _clientId, _clientSecret, ct);
            return true;
        }

        await _oauth.AuthorizeInteractiveAsync(AccountId, _clientId, _clientSecret, ct: ct);
        return true;
    }

    public async Task<bool> IsAuthenticatedAsync(CancellationToken ct = default)
    {
        var existing = await _tokenStore.LoadAsync(AccountId, ct);
        return existing is not null && (!existing.IsExpired || !string.IsNullOrEmpty(existing.RefreshToken));
    }

    public Task RevokeAsync(CancellationToken ct = default)
        => _tokenStore.DeleteAsync(AccountId, ct);

    public Task<CloudItem> GetRootAsync(CancellationToken ct = default)
        => Task.FromResult(new CloudItem
        {
            Id = "root",
            Name = DisplayName,
            ParentId = string.Empty,
            IsFolder = true,
            Size = 0,
            CreatedTime = DateTimeOffset.UtcNow,
            ModifiedTime = DateTimeOffset.UtcNow,
            MimeType = FolderMimeType
        });

    public async Task<IReadOnlyList<CloudItem>> ListFolderAsync(string folderId, CancellationToken ct = default)
    {
        var results = new List<CloudItem>();
        string? pageToken = null;

        do
        {
            string query = $"'{EscapeQuery(folderId)}' in parents and trashed = false";
            string url = $"{DriveApiBase}/files?q={Uri.EscapeDataString(query)}" +
                         $"&fields={Uri.EscapeDataString("nextPageToken,files(id,name,mimeType,size,createdTime,modifiedTime,webViewLink,appProperties)")}" +
                         $"&pageSize=1000";

            if (!string.IsNullOrEmpty(pageToken))
                url += $"&pageToken={Uri.EscapeDataString(pageToken)}";

            using var response = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Get, url), ct);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var list = await JsonSerializer.DeserializeAsync<DriveFileListResponse>(stream, cancellationToken: ct)
                       ?? new DriveFileListResponse();

            if (list.Files is not null)
            {
                foreach (var f in list.Files)
                {
                    // Skip virtual Google Docs/Sheets/Slides/Forms (no binary stream for ?alt=media)
                    if (IsNonBinaryGoogleWorkspaceItem(f.MimeType))
                        continue;

                    results.Add(MapToCloudItem(f, folderId));
                }
            }

            pageToken = list.NextPageToken;
        }
        while (!string.IsNullOrEmpty(pageToken));

        return results;
    }

    public async Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default)
    {
        string url = $"{DriveApiBase}/files/{Uri.EscapeDataString(fileId)}" +
                     $"?fields={Uri.EscapeDataString("id,name,mimeType,size,createdTime,modifiedTime,webViewLink,parents,appProperties")}";

        using var response = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Get, url), ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var dto = await JsonSerializer.DeserializeAsync<DriveFileDto>(stream, cancellationToken: ct);
        return dto is null ? null : MapToCloudItem(dto, dto.Parents?.FirstOrDefault() ?? "root");
    }

    public async Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default)
    {
        if (length <= 0) return [];

        string url = $"{DriveApiBase}/files/{Uri.EscapeDataString(fileId)}?alt=media";

        using var response = await SendAuthorizedAsync(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new RangeHeaderValue(offset, offset + length - 1);
            return req;
        }, ct);

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            return [];

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(ct);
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
        object metadata = isUpdate
            ? new { name = fileName, appProperties }
            : new { name = fileName, parents = new[] { parentFolderId }, appProperties };

        HttpMethod initMethod = isUpdate ? HttpMethod.Patch : HttpMethod.Post;
        string initUrl = isUpdate
            ? $"{DriveUploadBase}/files/{Uri.EscapeDataString(existingRemoteFileId!)}?uploadType=resumable&fields=id,name,mimeType,size,createdTime,modifiedTime,webViewLink,appProperties,parents"
            : $"{DriveUploadBase}/files?uploadType=resumable&fields=id,name,mimeType,size,createdTime,modifiedTime,webViewLink,appProperties";

        return UploadResumableCoreAsync(
            initMethod,
            initUrl,
            metadata,
            parentFolderId,
            content,
            totalLength,
            existingSessionUri,
            onSessionUpdated,
            progress,
            ct);
    }

    private async Task<CloudItem> UploadResumableCoreAsync(
        HttpMethod initMethod,
        string initUrl,
        object metadata,
        string fallbackParentId,
        Stream content,
        long totalLength,
        string? existingSessionUri,
        Action<ResumableUploadState>? onSessionUpdated,
        IProgress<long>? progress,
        CancellationToken ct)
    {
        Uri? sessionUri = null;
        long uploaded = 0;

        if (!string.IsNullOrEmpty(existingSessionUri) && Uri.TryCreate(existingSessionUri, UriKind.Absolute, out var savedUri))
        {
            var status = await QueryResumableSessionAsync(savedUri, totalLength, ct);
            if (status.CompletedDto is not null)
            {
                onSessionUpdated?.Invoke(new ResumableUploadState(savedUri.ToString(), totalLength));
                progress?.Report(totalLength);
                return MapToCloudItem(status.CompletedDto, status.CompletedDto.Parents?.FirstOrDefault() ?? fallbackParentId);
            }

            if (!status.SessionExpired)
            {
                sessionUri = savedUri;
                uploaded = Math.Clamp(status.CommittedOffset, 0, totalLength);
            }
        }

        if (sessionUri is null)
        {
            // Step 1: Initiate resumable upload session
            using var initResp = await SendAuthorizedAsync(() =>
            {
                var req = new HttpRequestMessage(initMethod, initUrl)
                {
                    Content = new StringContent(JsonSerializer.Serialize(metadata), Encoding.UTF8, "application/json")
                };
                req.Headers.Add("X-Upload-Content-Length", totalLength.ToString());
                return req;
            }, ct);
            initResp.EnsureSuccessStatusCode();

            sessionUri = initResp.Headers.Location
                         ?? throw new InvalidOperationException("Google Drive did not return resumable session URI.");
            uploaded = 0;
            onSessionUpdated?.Invoke(new ResumableUploadState(sessionUri.ToString(), 0));
        }
        else if (uploaded > 0)
        {
            await AdvanceStreamAsync(content, uploaded, ct);
            onSessionUpdated?.Invoke(new ResumableUploadState(sessionUri.ToString(), uploaded));
            progress?.Report(uploaded);
        }

        // Empty file fast path
        if (totalLength == 0)
        {
            using var emptyResp = await HttpRetryHelper.SendWithBackoffAsync(() =>
            {
                var emptyPut = new HttpRequestMessage(HttpMethod.Put, sessionUri)
                {
                    Content = new ByteArrayContent([])
                };
                emptyPut.Content.Headers.ContentLength = 0;
                return _httpClient.SendAsync(emptyPut, ct);
            }, ct: ct);
            emptyResp.EnsureSuccessStatusCode();
            var dto = await JsonSerializer.DeserializeAsync<DriveFileDto>(
                await emptyResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct)!;
            onSessionUpdated?.Invoke(new ResumableUploadState(sessionUri.ToString(), 0));
            return MapToCloudItem(dto!, dto!.Parents?.FirstOrDefault() ?? fallbackParentId);
        }

        // Step 2: Upload in 8 MiB chunks with Content-Range
        byte[] buffer = new byte[UploadChunkBytes];
        DriveFileDto? uploadedDto = null;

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
            byte[] chunkCopy = buffer;
            int chunkLen = read;

            using var putResp = await HttpRetryHelper.SendWithBackoffAsync(() =>
            {
                var putReq = new HttpRequestMessage(HttpMethod.Put, sessionUri)
                {
                    Content = new ByteArrayContent(chunkCopy, 0, chunkLen)
                };
                putReq.Content.Headers.ContentLength = chunkLen;
                putReq.Content.Headers.ContentRange = new ContentRangeHeaderValue(rangeStart, rangeEnd, totalLength);
                return _httpClient.SendAsync(putReq, ct);
            }, ct: ct);

            if ((int)putResp.StatusCode == 308) // Resume Incomplete -> continue next chunk
            {
                uploaded += read;
                onSessionUpdated?.Invoke(new ResumableUploadState(sessionUri.ToString(), uploaded));
                progress?.Report(uploaded);
                continue;
            }

            putResp.EnsureSuccessStatusCode();
            uploaded += read;
            onSessionUpdated?.Invoke(new ResumableUploadState(sessionUri.ToString(), uploaded));
            progress?.Report(uploaded);

            await using var respStream = await putResp.Content.ReadAsStreamAsync(ct);
            uploadedDto = await JsonSerializer.DeserializeAsync<DriveFileDto>(respStream, cancellationToken: ct);
        }

        return uploadedDto is not null
            ? MapToCloudItem(uploadedDto, uploadedDto.Parents?.FirstOrDefault() ?? fallbackParentId)
            : throw new InvalidOperationException("Upload completed without file metadata response.");
    }

    private async Task<(bool SessionExpired, long CommittedOffset, DriveFileDto? CompletedDto)> QueryResumableSessionAsync(
        Uri sessionUri,
        long totalLength,
        CancellationToken ct)
    {
        using var statusReq = new HttpRequestMessage(HttpMethod.Put, sessionUri)
        {
            Content = new ByteArrayContent([])
        };
        statusReq.Content.Headers.ContentLength = 0;
        statusReq.Content.Headers.ContentRange = new ContentRangeHeaderValue(totalLength);

        using var statusResp = await _httpClient.SendAsync(statusReq, ct);
        if ((int)statusResp.StatusCode == 308)
        {
            long committed = ParseCommittedOffsetFromRange(statusResp);
            return (false, committed, null);
        }

        if (statusResp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            return (true, 0, null);

        if (statusResp.IsSuccessStatusCode)
        {
            var dto = await JsonSerializer.DeserializeAsync<DriveFileDto>(
                await statusResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return (false, totalLength, dto);
        }

        statusResp.EnsureSuccessStatusCode();
        return (false, 0, null);
    }

    private static long ParseCommittedOffsetFromRange(HttpResponseMessage response)
    {
        IEnumerable<string>? values = null;
        if (!response.Headers.TryGetValues("Range", out values))
            response.Content.Headers.TryGetValues("Range", out values);

        if (values is null) return 0;
        foreach (string val in values)
        {
            int dash = val.IndexOf('-');
            if (dash > 0 && long.TryParse(val[(dash + 1)..].Trim(), out long endByte))
                return endByte + 1;
        }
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
        var metadata = new
        {
            name = folderName,
            mimeType = FolderMimeType,
            parents = new[] { parentFolderId }
        };

        string url = $"{DriveApiBase}/files?fields=id,name,mimeType,size,createdTime,modifiedTime,webViewLink";
        using var resp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(metadata), Encoding.UTF8, "application/json")
        }, ct);
        resp.EnsureSuccessStatusCode();

        var dto = await JsonSerializer.DeserializeAsync<DriveFileDto>(
            await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct)!;
        return MapToCloudItem(dto!, parentFolderId);
    }

    public async Task DeleteAsync(string fileId, CancellationToken ct = default)
    {
        // Move to 30-day trash instead of permanent delete
        string url = $"{DriveApiBase}/files/{Uri.EscapeDataString(fileId)}";
        using var resp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Patch, url)
        {
            Content = new StringContent("{\"trashed\":true}", Encoding.UTF8, "application/json")
        }, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<CloudItem> MoveOrRenameAsync(string fileId, string? newParentId, string? newName, CancellationToken ct = default)
    {
        string url = $"{DriveApiBase}/files/{Uri.EscapeDataString(fileId)}?fields=id,name,mimeType,size,createdTime,modifiedTime,webViewLink,parents,appProperties";
        if (!string.IsNullOrEmpty(newParentId))
        {
            var existing = await GetMetadataAsync(fileId, ct);
            if (existing is not null && !string.IsNullOrEmpty(existing.ParentId))
                url += $"&addParents={Uri.EscapeDataString(newParentId)}&removeParents={Uri.EscapeDataString(existing.ParentId)}";
        }

        var body = string.IsNullOrEmpty(newName) ? "{}" : JsonSerializer.Serialize(new { name = newName });
        using var resp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Patch, url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }, ct);
        resp.EnsureSuccessStatusCode();

        var dto = await JsonSerializer.DeserializeAsync<DriveFileDto>(
            await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct)!;
        return MapToCloudItem(dto!, newParentId ?? dto!.Parents?.FirstOrDefault() ?? "root");
    }

    public async Task<string?> CreateShareLinkAsync(string fileId, CancellationToken ct = default)
    {
        string permUrl = $"{DriveApiBase}/files/{Uri.EscapeDataString(fileId)}/permissions";
        using var permResp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Post, permUrl)
        {
            Content = new StringContent("{\"role\":\"reader\",\"type\":\"anyone\"}", Encoding.UTF8, "application/json")
        }, ct);
        permResp.EnsureSuccessStatusCode();

        var meta = await GetMetadataAsync(fileId, ct);
        return meta?.WebViewLink;
    }

    public async Task<CloudStorageQuota?> GetStorageQuotaAsync(CancellationToken ct = default)
    {
        string url = $"{DriveApiBase}/about?fields={Uri.EscapeDataString("storageQuota(limit,usage,usageInDrive)")}";
        using var resp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Get, url), ct);
        resp.EnsureSuccessStatusCode();

        var dto = await JsonSerializer.DeserializeAsync<DriveAboutResponse>(
            await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (dto?.StorageQuota is null) return null;

        long used = long.TryParse(dto.StorageQuota.Usage, out long u) ? Math.Max(0, u) : 0;
        long? total = long.TryParse(dto.StorageQuota.Limit, out long lim) && lim > 0 ? lim : null;
        long? driveOnly = long.TryParse(dto.StorageQuota.UsageInDrive, out long du) && du >= 0 ? du : null;
        return new CloudStorageQuota(used, total, driveOnly);
    }

    public async Task<CloudDeltaBatch?> GetDeltaChangesAsync(string? cursor, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(cursor))
        {
            string tokenUrl = $"{DriveApiBase}/changes/startPageToken";
            using var resp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Get, tokenUrl), ct);
            resp.EnsureSuccessStatusCode();
            var start = await JsonSerializer.DeserializeAsync<DriveStartPageTokenResponse>(
                await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return string.IsNullOrEmpty(start?.StartPageToken)
                ? null
                : new CloudDeltaBatch(start.StartPageToken, []);
        }

        var changes = new List<CloudDeltaChange>();
        string? pageToken = cursor;
        string? newStartToken = null;

        while (!string.IsNullOrEmpty(pageToken))
        {
            string url = $"{DriveApiBase}/changes?pageToken={Uri.EscapeDataString(pageToken)}" +
                         $"&fields={Uri.EscapeDataString("nextPageToken,newStartPageToken,changes(fileId,removed,file(id,name,mimeType,size,trashed,parents,createdTime,modifiedTime,webViewLink,appProperties))")}";

            using var resp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Get, url), ct);
            resp.EnsureSuccessStatusCode();

            var batch = await JsonSerializer.DeserializeAsync<DriveChangesListResponse>(
                await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct) ?? new DriveChangesListResponse();

            if (batch.Changes is not null)
            {
                foreach (var c in batch.Changes)
                {
                    if (string.IsNullOrEmpty(c.FileId)) continue;
                    bool isRemoved = c.Removed || c.File?.Trashed == true || c.File is null;
                    if (!isRemoved && IsNonBinaryGoogleWorkspaceItem(c.File!.MimeType))
                        continue;

                    string? parentId = c.File?.Parents?.FirstOrDefault();
                    CloudItem? mapped = isRemoved ? null : MapToCloudItem(c.File!, parentId ?? "root");
                    changes.Add(new CloudDeltaChange(c.FileId, parentId, isRemoved, mapped));
                }
            }

            pageToken = batch.NextPageToken;
            if (!string.IsNullOrEmpty(batch.NewStartPageToken))
                newStartToken = batch.NewStartPageToken;
        }

        return new CloudDeltaBatch(newStartToken ?? cursor, changes);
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

    private static CloudItem MapToCloudItem(DriveFileDto f, string parentId)
    {
        bool isFolder = string.Equals(f.MimeType, FolderMimeType, StringComparison.OrdinalIgnoreCase);
        long rawSize = long.TryParse(f.Size, out long s) ? s : 0;
        bool isEncrypted = f.AppProperties is not null &&
                           f.AppProperties.TryGetValue("sora_enc", out string? encFlag) &&
                           encFlag == "1";

        long? plainSize = null;
        if (isEncrypted && f.AppProperties!.TryGetValue("sora_plain_size", out string? psStr) && long.TryParse(psStr, out long ps))
            plainSize = ps;

        string? salt = null;
        if (isEncrypted && f.AppProperties!.TryGetValue("sora_salt", out string? sVal))
            salt = sVal;

        return new CloudItem
        {
            Id = f.Id ?? string.Empty,
            Name = f.Name ?? "untitled",
            ParentId = parentId,
            IsFolder = isFolder,
            Size = rawSize,
            CreatedTime = f.CreatedTime ?? DateTimeOffset.UtcNow,
            ModifiedTime = f.ModifiedTime ?? DateTimeOffset.UtcNow,
            MimeType = f.MimeType,
            WebViewLink = f.WebViewLink,
            IsEncrypted = isEncrypted,
            PlaintextSize = plainSize,
            EncryptionSaltBase64 = salt
        };
    }

    private static bool IsNonBinaryGoogleWorkspaceItem(string? mimeType)
        => !string.IsNullOrEmpty(mimeType)
           && mimeType.StartsWith("application/vnd.google-apps.", StringComparison.OrdinalIgnoreCase)
           && !string.Equals(mimeType, FolderMimeType, StringComparison.OrdinalIgnoreCase);

    private static string EscapeQuery(string input) => input.Replace("'", "\\'");

    private sealed class DriveFileListResponse
    {
        [JsonPropertyName("nextPageToken")]
        public string? NextPageToken { get; set; }

        [JsonPropertyName("files")]
        public List<DriveFileDto>? Files { get; set; }
    }

    private sealed class DriveFileDto
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("mimeType")]
        public string? MimeType { get; set; }

        [JsonPropertyName("size")]
        public string? Size { get; set; }

        [JsonPropertyName("createdTime")]
        public DateTimeOffset? CreatedTime { get; set; }

        [JsonPropertyName("modifiedTime")]
        public DateTimeOffset? ModifiedTime { get; set; }

        [JsonPropertyName("webViewLink")]
        public string? WebViewLink { get; set; }

        [JsonPropertyName("parents")]
        public List<string>? Parents { get; set; }

        [JsonPropertyName("trashed")]
        public bool Trashed { get; set; }

        [JsonPropertyName("appProperties")]
        public Dictionary<string, string>? AppProperties { get; set; }
    }

    private sealed class DriveStartPageTokenResponse
    {
        [JsonPropertyName("startPageToken")]
        public string? StartPageToken { get; set; }
    }

    private sealed class DriveChangesListResponse
    {
        [JsonPropertyName("nextPageToken")]
        public string? NextPageToken { get; set; }

        [JsonPropertyName("newStartPageToken")]
        public string? NewStartPageToken { get; set; }

        [JsonPropertyName("changes")]
        public List<DriveChangeDto>? Changes { get; set; }
    }

    private sealed class DriveChangeDto
    {
        [JsonPropertyName("fileId")]
        public string? FileId { get; set; }

        [JsonPropertyName("removed")]
        public bool Removed { get; set; }

        [JsonPropertyName("file")]
        public DriveFileDto? File { get; set; }
    }

    private sealed class DriveAboutResponse
    {
        [JsonPropertyName("storageQuota")]
        public DriveStorageQuotaDto? StorageQuota { get; set; }
    }

    private sealed class DriveStorageQuotaDto
    {
        [JsonPropertyName("limit")]
        public string? Limit { get; set; }

        [JsonPropertyName("usage")]
        public string? Usage { get; set; }

        [JsonPropertyName("usageInDrive")]
        public string? UsageInDrive { get; set; }
    }
}
