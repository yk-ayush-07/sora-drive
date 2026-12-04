using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SoraDrive.CloudProviders.GoogleDrive;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;

namespace SoraDrive.CloudProviders.Dropbox;

/// <summary>
/// Dropbox API v2 provider supporting OAuth 2.0 PKCE, HTTP Range byte-streaming,
/// chunked upload sessions, and encrypted container detection via sd1_ prefix.
/// </summary>
public sealed class DropboxProvider : ICloudProvider
{
    private const string ApiBase = "https://api.dropboxapi.com/2";
    private const string ContentBase = "https://content.dropboxapi.com/2";
    private const int UploadChunkBytes = 8 * 1024 * 1024;

    private readonly HttpClient _httpClient;
    private readonly DropboxOAuthPkceClient _oauth;
    private readonly ITokenStore _tokenStore;
    private readonly string _appKey;
    private readonly string? _appSecret;

    public string ProviderId => "dropbox";
    public string AccountId { get; }
    public string DisplayName { get; }

    public DropboxProvider(
        string accountId,
        string displayName,
        string appKey,
        string? appSecret = null,
        HttpClient? httpClient = null,
        ITokenStore? tokenStore = null)
    {
        AccountId = accountId;
        DisplayName = displayName;
        _appKey = appKey;
        _appSecret = appSecret;
        _httpClient = httpClient ?? HttpRetryHelper.CreatePooledClient();
        _tokenStore = tokenStore ?? new FileTokenStore();
        _oauth = new DropboxOAuthPkceClient(_httpClient, _tokenStore);
    }

    public async Task<bool> AuthenticateAsync(CancellationToken ct = default)
    {
        var existing = await _tokenStore.LoadAsync(AccountId, ct);
        if (existing is not null && !string.IsNullOrEmpty(existing.RefreshToken))
        {
            await _oauth.GetValidAccessTokenAsync(AccountId, _appKey, _appSecret, ct);
            return true;
        }

        await _oauth.AuthorizeInteractiveAsync(AccountId, _appKey, _appSecret, ct);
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
            ModifiedTime = DateTimeOffset.UtcNow
        });

    public async Task<IReadOnlyList<CloudItem>> ListFolderAsync(string folderId, CancellationToken ct = default)
    {
        string dbxPath = NormalizeFolderPath(folderId);
        var results = new List<CloudItem>();

        string firstBody = JsonSerializer.Serialize(new { path = dbxPath, recursive = false });
        using var resp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Post, $"{ApiBase}/files/list_folder")
        {
            Content = new StringContent(firstBody, Encoding.UTF8, "application/json")
        }, ct);
        resp.EnsureSuccessStatusCode();

        var page = await JsonSerializer.DeserializeAsync<DropboxListFolderResponse>(
            await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct) ?? new DropboxListFolderResponse();

        AddEntries(results, page.Entries, folderId);

        while (page.HasMore && !string.IsNullOrEmpty(page.Cursor))
        {
            string contBody = JsonSerializer.Serialize(new { cursor = page.Cursor });
            using var contResp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Post, $"{ApiBase}/files/list_folder/continue")
            {
                Content = new StringContent(contBody, Encoding.UTF8, "application/json")
            }, ct);
            contResp.EnsureSuccessStatusCode();

            page = await JsonSerializer.DeserializeAsync<DropboxListFolderResponse>(
                await contResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct) ?? new DropboxListFolderResponse();
            AddEntries(results, page.Entries, folderId);
        }

        return results;
    }

    public async Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default)
    {
        string body = JsonSerializer.Serialize(new { path = NormalizeItemPath(fileId) });
        using var resp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Post, $"{ApiBase}/files/get_metadata")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }, ct);

        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict)
            return null;
        resp.EnsureSuccessStatusCode();

        var entry = await JsonSerializer.DeserializeAsync<DropboxMetadataEntry>(
            await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return entry is null ? null : MapEntry(entry, GetParentFolderId(entry.PathDisplay ?? entry.PathLower));
    }

    public async Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default)
    {
        if (length <= 0) return [];

        string apiArg = EncodeDropboxApiArg(new { path = NormalizeItemPath(fileId) });
        using var resp = await SendAuthorizedAsync(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, $"{ContentBase}/files/download");
            req.Headers.Add("Dropbox-API-Arg", apiArg);
            req.Headers.Range = new RangeHeaderValue(offset, offset + length - 1);
            return req;
        }, ct);

        if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            return [];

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
        => UploadCoreAsync(BuildChildPath(parentFolderId, fileName), parentFolderId, "add", autorename: true, content, totalLength, progress, ct);

    public Task<CloudItem> UpdateFileAsync(
        string fileId,
        string fileName,
        Stream content,
        long totalLength,
        IReadOnlyDictionary<string, string>? appProperties = null,
        IProgress<long>? progress = null,
        CancellationToken ct = default)
    {
        string targetPath = fileId.StartsWith('/') || fileId.StartsWith("id:", StringComparison.OrdinalIgnoreCase)
            ? fileId
            : $"/{fileName}";
        string parentFolderId = targetPath.StartsWith('/')
            ? (Path.GetDirectoryName(targetPath)?.Replace('\\', '/') ?? "root")
            : "root";
        return UploadCoreAsync(targetPath, string.IsNullOrEmpty(parentFolderId) ? "root" : parentFolderId, "overwrite", autorename: false, content, totalLength, progress, ct);
    }

    private async Task<CloudItem> UploadCoreAsync(
        string targetPath,
        string parentFolderId,
        string mode,
        bool autorename,
        Stream content,
        long totalLength,
        IProgress<long>? progress,
        CancellationToken ct)
    {
        if (totalLength <= UploadChunkBytes)
        {
            byte[] data = new byte[totalLength];
            int totalRead = 0;
            while (totalRead < data.Length)
            {
                int n = await content.ReadAsync(data.AsMemory(totalRead, data.Length - totalRead), ct);
                if (n == 0) break;
                totalRead += n;
            }

            string apiArg = EncodeDropboxApiArg(new { path = targetPath, mode, autorename });
            using var resp = await SendAuthorizedAsync(() =>
            {
                var req = new HttpRequestMessage(HttpMethod.Post, $"{ContentBase}/files/upload");
                req.Headers.Add("Dropbox-API-Arg", apiArg);
                req.Content = new ByteArrayContent(data, 0, totalRead);
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                return req;
            }, ct);
            resp.EnsureSuccessStatusCode();
            progress?.Report(totalRead);

            var meta = await JsonSerializer.DeserializeAsync<DropboxMetadataEntry>(
                await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct)!;
            return MapEntry(meta!, parentFolderId);
        }

        // Chunked upload session for files > 8 MiB
        byte[] buffer = new byte[UploadChunkBytes];
        string? sessionId = null;
        long uploaded = 0;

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

            bool isFirst = sessionId is null;
            bool isLast = uploaded + read >= totalLength;

            if (isFirst)
            {
                string startArg = EncodeDropboxApiArg(new { close = false });
                using var startResp = await SendAuthorizedAsync(() =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, $"{ContentBase}/files/upload_session/start");
                    req.Headers.Add("Dropbox-API-Arg", startArg);
                    req.Content = new ByteArrayContent(buffer, 0, read);
                    req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                    return req;
                }, ct);
                startResp.EnsureSuccessStatusCode();
                var sessionObj = await JsonSerializer.DeserializeAsync<DropboxSessionStartResponse>(
                    await startResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct)!;
                sessionId = sessionObj!.SessionId;
            }
            else if (!isLast)
            {
                long cursorOffset = uploaded;
                string appendArg = EncodeDropboxApiArg(new { cursor = new { session_id = sessionId, offset = cursorOffset }, close = false });
                using var appendResp = await SendAuthorizedAsync(() =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, $"{ContentBase}/files/upload_session/append_v2");
                    req.Headers.Add("Dropbox-API-Arg", appendArg);
                    req.Content = new ByteArrayContent(buffer, 0, read);
                    req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                    return req;
                }, ct);
                appendResp.EnsureSuccessStatusCode();
            }
            else
            {
                long cursorOffset = uploaded;
                string finishArg = EncodeDropboxApiArg(new
                {
                    cursor = new { session_id = sessionId, offset = cursorOffset },
                    commit = new { path = targetPath, mode, autorename }
                });
                using var finishResp = await SendAuthorizedAsync(() =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, $"{ContentBase}/files/upload_session/finish");
                    req.Headers.Add("Dropbox-API-Arg", finishArg);
                    req.Content = new ByteArrayContent(buffer, 0, read);
                    req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                    return req;
                }, ct);
                finishResp.EnsureSuccessStatusCode();
                uploaded += read;
                progress?.Report(uploaded);

                var meta = await JsonSerializer.DeserializeAsync<DropboxMetadataEntry>(
                    await finishResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct)!;
                return MapEntry(meta!, parentFolderId);
            }

            uploaded += read;
            progress?.Report(uploaded);
        }

        throw new InvalidOperationException("Dropbox upload session ended unexpectedly.");
    }

    public async Task<CloudItem> CreateFolderAsync(string parentFolderId, string folderName, CancellationToken ct = default)
    {
        string targetPath = BuildChildPath(parentFolderId, folderName);
        string body = JsonSerializer.Serialize(new { path = targetPath, autorename = false });

        using var resp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Post, $"{ApiBase}/files/create_folder_v2")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }, ct);
        resp.EnsureSuccessStatusCode();

        var wrapper = await JsonSerializer.DeserializeAsync<DropboxCreateFolderResponse>(
            await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct)!;
        return MapEntry(wrapper!.Metadata!, parentFolderId);
    }

    public async Task DeleteAsync(string fileId, CancellationToken ct = default)
    {
        string body = JsonSerializer.Serialize(new { path = NormalizeItemPath(fileId) });
        using var resp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Post, $"{ApiBase}/files/delete_v2")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }, ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<CloudItem> MoveOrRenameAsync(string fileId, string? newParentId, string? newName, CancellationToken ct = default)
    {
        string fromPath = NormalizeItemPath(fileId);
        string parent = !string.IsNullOrEmpty(newParentId) ? newParentId : GetParentFolderId(fromPath);
        string name = !string.IsNullOrEmpty(newName) ? newName : Path.GetFileName(fromPath.TrimEnd('/'));
        string toPath = BuildChildPath(parent, name);

        string body = JsonSerializer.Serialize(new { from_path = fromPath, to_path = toPath, autorename = false });
        using var resp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Post, $"{ApiBase}/files/move_v2")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }, ct);
        resp.EnsureSuccessStatusCode();

        var wrapper = await JsonSerializer.DeserializeAsync<DropboxCreateFolderResponse>(
            await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct)!;
        return MapEntry(wrapper!.Metadata!, parent);
    }

    public async Task<string?> CreateShareLinkAsync(string fileId, CancellationToken ct = default)
    {
        string path = NormalizeItemPath(fileId);
        string body = JsonSerializer.Serialize(new { path });
        using var resp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Post, $"{ApiBase}/sharing/create_shared_link_with_settings")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }, ct);

        if (resp.StatusCode == HttpStatusCode.Conflict)
        {
            string listBody = JsonSerializer.Serialize(new { path, direct_only = true });
            using var listResp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Post, $"{ApiBase}/sharing/list_shared_links")
            {
                Content = new StringContent(listBody, Encoding.UTF8, "application/json")
            }, ct);
            listResp.EnsureSuccessStatusCode();
            var links = await JsonSerializer.DeserializeAsync<DropboxListLinksResponse>(
                await listResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return links?.Links?.FirstOrDefault()?.Url;
        }

        resp.EnsureSuccessStatusCode();
        var link = await JsonSerializer.DeserializeAsync<DropboxSharedLinkResponse>(
            await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return link?.Url;
    }

    public async Task<CloudStorageQuota?> GetStorageQuotaAsync(CancellationToken ct = default)
    {
        using var resp = await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Post, $"{ApiBase}/users/get_space_usage"),
            ct);
        resp.EnsureSuccessStatusCode();

        var dto = await JsonSerializer.DeserializeAsync<DropboxSpaceUsageResponse>(
            await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (dto is null) return null;

        long used = Math.Max(0, dto.Allocation?.Used ?? dto.Used);
        long? total = dto.Allocation?.Allocated > 0 ? dto.Allocation.Allocated : null;
        return new CloudStorageQuota(used, total, dto.Used);
    }

    public async Task<CloudDeltaBatch?> GetDeltaChangesAsync(string? cursor, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(cursor))
        {
            string initBody = JsonSerializer.Serialize(new { path = "", recursive = true });
            using var initResp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Post, $"{ApiBase}/files/list_folder/get_latest_cursor")
            {
                Content = new StringContent(initBody, Encoding.UTF8, "application/json")
            }, ct);
            initResp.EnsureSuccessStatusCode();
            var cur = await JsonSerializer.DeserializeAsync<DropboxListFolderResponse>(
                await initResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return string.IsNullOrEmpty(cur?.Cursor) ? null : new CloudDeltaBatch(cur.Cursor, []);
        }

        var changes = new List<CloudDeltaChange>();
        string currentCursor = cursor;
        bool hasMore;

        do
        {
            string contBody = JsonSerializer.Serialize(new { cursor = currentCursor });
            using var contResp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Post, $"{ApiBase}/files/list_folder/continue")
            {
                Content = new StringContent(contBody, Encoding.UTF8, "application/json")
            }, ct);
            contResp.EnsureSuccessStatusCode();

            var page = await JsonSerializer.DeserializeAsync<DropboxListFolderResponse>(
                await contResp.Content.ReadAsStreamAsync(ct), cancellationToken: ct) ?? new DropboxListFolderResponse();

            if (page.Entries is not null)
            {
                foreach (var e in page.Entries)
                {
                    string itemId = e.PathLower ?? e.PathDisplay ?? $"/{e.Name}";
                    string parentId = GetParentFolderId(itemId);
                    if (string.Equals(e.Tag, "deleted", StringComparison.OrdinalIgnoreCase))
                    {
                        changes.Add(new CloudDeltaChange(itemId, parentId, Removed: true, Item: null));
                    }
                    else if (e.Tag is "file" or "folder")
                    {
                        changes.Add(new CloudDeltaChange(itemId, parentId, Removed: false, Item: MapEntry(e, parentId)));
                    }
                }
            }

            if (!string.IsNullOrEmpty(page.Cursor))
                currentCursor = page.Cursor;
            hasMore = page.HasMore;
        }
        while (hasMore);

        return new CloudDeltaBatch(currentCursor, changes);
    }

    private async Task<HttpResponseMessage> SendAuthorizedAsync(Func<HttpRequestMessage> buildRequest, CancellationToken ct)
    {
        return await HttpRetryHelper.SendWithBackoffAsync(async () =>
        {
            string token = await _oauth.GetValidAccessTokenAsync(AccountId, _appKey, _appSecret, ct);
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
                token = await _oauth.GetValidAccessTokenAsync(AccountId, _appKey, _appSecret, ct);
                var retryReq = buildRequest();
                retryReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                return await _httpClient.SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, ct);
            }

            return resp;
        }, ct: ct);
    }

    private static void AddEntries(List<CloudItem> results, List<DropboxMetadataEntry>? entries, string parentFolderId)
    {
        if (entries is null) return;
        foreach (var e in entries)
        {
            if (e.Tag is not ("file" or "folder")) continue;
            results.Add(MapEntry(e, parentFolderId));
        }
    }

    private static CloudItem MapEntry(DropboxMetadataEntry e, string parentId)
    {
        bool isFolder = string.Equals(e.Tag, "folder", StringComparison.OrdinalIgnoreCase);
        string name = e.Name ?? "untitled";
        bool isEncrypted = !isFolder && SoraEncryptedContainerMath.IsEncryptedFileName(name);
        long? plainSize = isEncrypted ? SoraEncryptedContainerMath.ComputePlaintextLength(e.Size) : null;
        string itemPath = e.PathLower ?? e.PathDisplay ?? $"/{name}";

        return new CloudItem
        {
            Id = itemPath,
            Name = name,
            ParentId = parentId,
            IsFolder = isFolder,
            Size = e.Size,
            CreatedTime = e.ClientModified ?? e.ServerModified ?? DateTimeOffset.UtcNow,
            ModifiedTime = e.ServerModified ?? e.ClientModified ?? DateTimeOffset.UtcNow,
            WebViewLink = $"https://www.dropbox.com/home{itemPath}",
            IsEncrypted = isEncrypted,
            PlaintextSize = plainSize
        };
    }

    private static string NormalizeFolderPath(string folderId)
        => string.IsNullOrEmpty(folderId) || folderId == "root" ? string.Empty : NormalizeItemPath(folderId);

    private static string NormalizeItemPath(string path)
        => path.StartsWith('/') ? path : "/" + path;

    private static string BuildChildPath(string parentFolderId, string name)
    {
        string normParent = NormalizeFolderPath(parentFolderId).TrimEnd('/');
        return $"{normParent}/{name}";
    }

    private static string GetParentFolderId(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "root";
        int idx = path.TrimEnd('/').LastIndexOf('/');
        return idx <= 0 ? "root" : path[..idx];
    }

    private static string EncodeDropboxApiArg(object arg)
    {
        string raw = JsonSerializer.Serialize(arg);
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (c < 0x7F)
                sb.Append(c);
            else
                sb.Append($"\\u{(int)c:x4}");
        }
        return sb.ToString();
    }

    private sealed class DropboxListFolderResponse
    {
        [JsonPropertyName("entries")]
        public List<DropboxMetadataEntry>? Entries { get; set; }

        [JsonPropertyName("cursor")]
        public string? Cursor { get; set; }

        [JsonPropertyName("has_more")]
        public bool HasMore { get; set; }
    }

    private sealed class DropboxCreateFolderResponse
    {
        [JsonPropertyName("metadata")]
        public DropboxMetadataEntry? Metadata { get; set; }
    }

    private sealed class DropboxSessionStartResponse
    {
        [JsonPropertyName("session_id")]
        public string? SessionId { get; set; }
    }

    private sealed class DropboxSharedLinkResponse
    {
        [JsonPropertyName("url")]
        public string? Url { get; set; }
    }

    private sealed class DropboxListLinksResponse
    {
        [JsonPropertyName("links")]
        public List<DropboxSharedLinkResponse>? Links { get; set; }
    }

    private sealed class DropboxMetadataEntry
    {
        [JsonPropertyName(".tag")]
        public string? Tag { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("path_lower")]
        public string? PathLower { get; set; }

        [JsonPropertyName("path_display")]
        public string? PathDisplay { get; set; }

        [JsonPropertyName("size")]
        public long Size { get; set; }

        [JsonPropertyName("client_modified")]
        public DateTimeOffset? ClientModified { get; set; }

        [JsonPropertyName("server_modified")]
        public DateTimeOffset? ServerModified { get; set; }
    }

    private sealed class DropboxSpaceUsageResponse
    {
        [JsonPropertyName("used")]
        public long Used { get; set; }

        [JsonPropertyName("allocation")]
        public DropboxSpaceAllocationDto? Allocation { get; set; }
    }

    private sealed class DropboxSpaceAllocationDto
    {
        [JsonPropertyName("allocated")]
        public long Allocated { get; set; }

        [JsonPropertyName("used")]
        public long? Used { get; set; }
    }
}
