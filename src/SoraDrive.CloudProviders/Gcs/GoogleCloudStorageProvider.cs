using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SoraDrive.CloudProviders.GoogleDrive;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;

namespace SoraDrive.CloudProviders.Gcs;

/// <summary>
/// Native Google Cloud Storage provider using the GCS JSON API v1.
/// Supports server-side object generation preconditions
/// (<c>ifGenerationMatch</c>): create-only uploads use <c>0</c>, generation-pinned
/// updates/deletes throw <see cref="CloudPreconditionFailedException"/> on HTTP 412,
/// and range reads can be pinned to a single generation so concurrent overwrites
/// never mix bytes from different object versions. Resumable uploads follow the
/// GCS resumable protocol including 308 status queries and resume.
/// Authentication is either an OAuth2 Bearer token from <see cref="ITokenStore"/>
/// or a service-account JSON key file loaded from an external path
/// (never embedded), exchanged via a signed JWT bearer grant.
/// </summary>
public sealed class GoogleCloudStorageProvider : IGenerationAwareCloudProvider, IResumableCloudProvider, ICloudChangeNotifier
{
    public const string DefaultApiBaseUrl = "https://storage.googleapis.com/storage/v1";
    public const string DefaultUploadBaseUrl = "https://storage.googleapis.com/upload/storage/v1";
    public const string DefaultPubSubBaseUrl = "https://pubsub.googleapis.com/v1";

    public const int GcsChunkQuantumBytes = 256 * 1024; // GCS requires exact multiples of 256 KiB (except final chunk).
    public const int DefaultMaxResumableChunkBytes = 8 * 1024 * 1024;

    private readonly string _bucket;
    private readonly string _prefix; // "" or "a/b/" (trailing slash)
    private readonly string? _credentialsPath;
    private readonly ITokenStore? _tokenStore;
    private readonly HttpClient _httpClient;
    private readonly string _apiBaseUrl;
    private readonly string _uploadBaseUrl;
    private readonly string _pubSubBaseUrl;
    private readonly string? _pubSubSubscription;
    private readonly string? _explicitAccessToken;
    private readonly int _maxResumableChunkBytes;

    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _cachedOAuthToken;
    private DateTimeOffset _cachedOAuthTokenExpiry = DateTimeOffset.MinValue;
    private string? _serviceAccountToken;
    private DateTimeOffset _serviceAccountTokenExpiry = DateTimeOffset.MinValue;

    public string ProviderId => "gcs";
    public string AccountId { get; }
    public string DisplayName { get; }

    public GoogleCloudStorageProvider(
        string accountId,
        string displayName,
        string bucket,
        string? prefix = null,
        string? credentialsPath = null,
        ITokenStore? tokenStore = null,
        HttpClient? httpClient = null,
        string? apiBaseUrl = null,
        string? uploadBaseUrl = null,
        string? accessToken = null,
        int maxResumableChunkBytes = DefaultMaxResumableChunkBytes,
        string? pubSubSubscription = null,
        string? pubSubBaseUrl = null)
    {
        AccountId = accountId ?? throw new ArgumentNullException(nameof(accountId));
        DisplayName = displayName ?? string.Empty;
        _bucket = (bucket ?? string.Empty).Trim();
        _maxResumableChunkBytes = maxResumableChunkBytes >= GcsChunkQuantumBytes
            ? (maxResumableChunkBytes / GcsChunkQuantumBytes) * GcsChunkQuantumBytes
            : GcsChunkQuantumBytes;
        if (_bucket.Length == 0)
            throw new ArgumentException("GCS bucket name is required.", nameof(bucket));

        _prefix = NormalizePrefix(prefix);
        _credentialsPath = string.IsNullOrWhiteSpace(credentialsPath) ? null : credentialsPath.Trim();
        _tokenStore = tokenStore;
        _httpClient = httpClient ?? HttpRetryHelper.CreatePooledClient();
        _apiBaseUrl = (string.IsNullOrWhiteSpace(apiBaseUrl) ? DefaultApiBaseUrl : apiBaseUrl.Trim()).TrimEnd('/');
        _uploadBaseUrl = (string.IsNullOrWhiteSpace(uploadBaseUrl) ? DefaultUploadBaseUrl : uploadBaseUrl.Trim()).TrimEnd('/');
        _pubSubBaseUrl = (string.IsNullOrWhiteSpace(pubSubBaseUrl) ? DefaultPubSubBaseUrl : pubSubBaseUrl.Trim()).TrimEnd('/');
        _pubSubSubscription = string.IsNullOrWhiteSpace(pubSubSubscription) ? null : pubSubSubscription.Trim().TrimStart('/');
        _explicitAccessToken = string.IsNullOrWhiteSpace(accessToken) ? null : accessToken.Trim();
    }

    /// <summary>Convenience constructor injecting an <see cref="HttpMessageHandler"/> (e.g. a fake in tests).</summary>
    public GoogleCloudStorageProvider(
        string accountId,
        string displayName,
        string bucket,
        string? prefix,
        string? credentialsPath,
        ITokenStore? tokenStore,
        HttpMessageHandler handler,
        string? apiBaseUrl = null,
        string? uploadBaseUrl = null,
        string? accessToken = null)
        : this(accountId, displayName, bucket, prefix, credentialsPath, tokenStore,
            new HttpClient(handler ?? throw new ArgumentNullException(nameof(handler)), disposeHandler: false),
            apiBaseUrl, uploadBaseUrl, accessToken)
    {
    }

    // ------------------------------------------------------------------
    // Auth plumbing
    // ------------------------------------------------------------------

    public async Task<bool> AuthenticateAsync(CancellationToken ct = default)
    {
        using var resp = await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, BucketUrl()), ct).ConfigureAwait(false);
        EnsureSuccess(resp, null, null);
        return true;
    }

    public async Task<bool> IsAuthenticatedAsync(CancellationToken ct = default)
    {
        try
        {
            string? token = await GetAccessTokenAsync(ct).ConfigureAwait(false);
            return !string.IsNullOrEmpty(token);
        }
        catch
        {
            return false;
        }
    }

    public async Task RevokeAsync(CancellationToken ct = default)
    {
        lock (this)
        {
            _cachedOAuthToken = null;
            _serviceAccountToken = null;
        }
        if (_tokenStore is not null && _credentialsPath is null)
            await _tokenStore.DeleteAsync(AccountId, ct).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAuthorizedAsync(Func<HttpRequestMessage> requestFactory, CancellationToken ct)
    {
        var req = requestFactory();
        string? token = await GetAccessTokenAsync(ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(token))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    private async Task<string?> GetAccessTokenAsync(CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(_explicitAccessToken))
            return _explicitAccessToken;

        if (!string.IsNullOrEmpty(_credentialsPath))
            return await GetServiceAccountAccessTokenAsync(ct).ConfigureAwait(false);

        if (_tokenStore is not null)
        {
            lock (this)
            {
                if (_cachedOAuthToken is not null && _cachedOAuthTokenExpiry > DateTimeOffset.UtcNow)
                    return _cachedOAuthToken;
            }

            var stored = await _tokenStore.LoadAsync(AccountId, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(stored?.AccessToken))
            {
                lock (this)
                {
                    _cachedOAuthToken = stored.AccessToken;
                    _cachedOAuthTokenExpiry = stored.ObtainedAtUtc.AddSeconds(Math.Max(0, stored.ExpiresInSeconds - 60));
                }
                return stored.AccessToken;
            }
        }

        return null;
    }

    private async Task<string> GetServiceAccountAccessTokenAsync(CancellationToken ct)
    {
        lock (this)
        {
            if (_serviceAccountToken is not null && _serviceAccountTokenExpiry > DateTimeOffset.UtcNow.AddMinutes(1))
                return _serviceAccountToken;
        }

        await _tokenLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (this)
            {
                if (_serviceAccountToken is not null && _serviceAccountTokenExpiry > DateTimeOffset.UtcNow.AddMinutes(1))
                    return _serviceAccountToken;
            }

            string path = _credentialsPath!;
            if (!File.Exists(path))
                throw new FileNotFoundException("GCS service-account credentials file not found.", path);

            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));
            var root = doc.RootElement;
            string clientEmail = GetStringProperty(root, "client_email")
                ?? throw new InvalidDataException("Service-account key is missing 'client_email'.");
            string privateKeyPem = GetStringProperty(root, "private_key")
                ?? throw new InvalidDataException("Service-account key is missing 'private_key'.");
            string? privateKeyId = GetStringProperty(root, "private_key_id");
            string tokenUri = GetStringProperty(root, "token_uri") ?? "https://oauth2.googleapis.com/token";

            var now = DateTimeOffset.UtcNow;
            long iat = now.ToUnixTimeSeconds();
            long exp = now.AddHours(1).ToUnixTimeSeconds();

            string headerJson = privateKeyId is null
                ? """{"alg":"RS256","typ":"JWT"}"""
                : JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["alg"] = "RS256",
                    ["typ"] = "JWT",
                    ["kid"] = privateKeyId
                });
            string payloadJson = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["iss"] = clientEmail,
                ["scope"] = "https://www.googleapis.com/auth/devstorage.read_write",
                ["aud"] = tokenUri,
                ["exp"] = exp,
                ["iat"] = iat
            });

            string unsigned = $"{Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson))}.{Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson))}";
            using var rsa = RSA.Create();
            rsa.ImportFromPem(privateKeyPem);
            byte[] signature = rsa.SignData(
                Encoding.ASCII.GetBytes(unsigned), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            string assertion = $"{unsigned}.{Base64UrlEncode(signature)}";

            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                ["assertion"] = assertion
            });
            using var tokenResp = await _httpClient.PostAsync(tokenUri, form, ct).ConfigureAwait(false);
            tokenResp.EnsureSuccessStatusCode();
            using var tokenDoc = JsonDocument.Parse(await tokenResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            string accessToken = tokenDoc.RootElement.TryGetProperty("access_token", out var at) && at.ValueKind == JsonValueKind.String
                ? at.GetString()!
                : throw new InvalidDataException("Service-account token response did not contain an access token.");
            int expiresIn = tokenDoc.RootElement.TryGetProperty("expires_in", out var ei) && ei.TryGetInt32(out int v) ? v : 3600;

            lock (this)
            {
                _serviceAccountToken = accessToken;
                _serviceAccountTokenExpiry = DateTimeOffset.UtcNow.AddSeconds(expiresIn);
            }
            return accessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // ------------------------------------------------------------------
    // ICloudProvider
    // ------------------------------------------------------------------

    public Task<CloudItem> GetRootAsync(CancellationToken ct = default) => Task.FromResult(new CloudItem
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
        string prefix = ResolvePrefix(folderId);
        var items = new List<CloudItem>();
        string? pageToken = null;

        do
        {
            var query = new List<string>
            {
                $"prefix={Uri.EscapeDataString(prefix)}",
                "delimiter=%2F"
            };
            if (!string.IsNullOrEmpty(pageToken))
                query.Add($"pageToken={Uri.EscapeDataString(pageToken)}");

            string url = $"{BucketUrl()}/o?{string.Join("&", query)}";
            using var resp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Get, url), ct).ConfigureAwait(false);
            EnsureSuccess(resp, null, null);

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var root = doc.RootElement;

            if (root.TryGetProperty("prefixes", out var prefixes) && prefixes.ValueKind == JsonValueKind.Array)
            {
                foreach (var prefixEl in prefixes.EnumerateArray())
                {
                    string? dirPrefix = prefixEl.ValueKind == JsonValueKind.String ? prefixEl.GetString() : null;
                    if (string.IsNullOrEmpty(dirPrefix))
                        continue;
                    string name = dirPrefix.TrimEnd('/').Split('/').LastOrDefault() ?? dirPrefix;
                    items.Add(new CloudItem
                    {
                        Id = dirPrefix,
                        Name = name,
                        ParentId = folderId,
                        IsFolder = true,
                        Size = 0,
                        CreatedTime = DateTimeOffset.UtcNow,
                        ModifiedTime = DateTimeOffset.UtcNow
                    });
                }
            }

            if (root.TryGetProperty("items", out var objects) && objects.ValueKind == JsonValueKind.Array)
            {
                foreach (var obj in objects.EnumerateArray())
                    items.Add(ParseObject(obj, folderId));
            }

            pageToken = GetStringProperty(root, "nextPageToken");
        }
        while (!string.IsNullOrEmpty(pageToken));

        return items;
    }

    public async Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default)
    {
        if (fileId == "root")
            return await GetRootAsync(ct).ConfigureAwait(false);

        string objectName = ObjectNameFromFileId(fileId);
        using var resp = await SendAuthorizedAsync(
            () => new HttpRequestMessage(HttpMethod.Get, ObjectUrl(objectName)), ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return null;
        EnsureSuccess(resp, fileId, null);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return ParseObject(doc.RootElement, GetParentHint(objectName));
    }

    public Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default)
        => ReadRangeFromGenerationAsync(fileId, offset, length, null, ct);

    public async Task<byte[]> ReadRangeFromGenerationAsync(string fileId, long offset, int length, string? expectedGeneration, CancellationToken ct = default)
    {
        if (length < 0)
            throw new ArgumentOutOfRangeException(nameof(length));
        if (length == 0)
            return [];

        string objectName = ObjectNameFromFileId(fileId);
        string url = $"{ObjectUrl(objectName)}?alt=media";
        if (!string.IsNullOrEmpty(expectedGeneration))
            url += $"&generation={Uri.EscapeDataString(expectedGeneration)}";

        long end = offset + length - 1;
        using var resp = await SendAuthorizedAsync(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new RangeHeaderValue(offset, end);
            return req;
        }, ct).ConfigureAwait(false);

        if (resp.StatusCode == HttpStatusCode.PreconditionFailed)
            throw new CloudPreconditionFailedException(fileId, expectedGeneration);
        resp.EnsureSuccessStatusCode();

        byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);

        // Integrity: only a full-object 200 response can be checked against
        // Content-MD5 (a 206 range slice is not the whole-object checksum).
        if (resp.StatusCode == HttpStatusCode.OK && offset == 0 &&
            resp.Content.Headers.TryGetValues("Content-MD5", out var md5Values))
        {
            string? reported = md5Values.FirstOrDefault();
            VerifyMd5(Convert.ToBase64String(MD5.HashData(bytes)), reported, null);
        }

        return bytes;
    }

    public Task<CloudItem> UploadAsync(
        string parentFolderId,
        string fileName,
        Stream content,
        long totalLength,
        IReadOnlyDictionary<string, string>? appProperties = null,
        IProgress<long>? progress = null,
        CancellationToken ct = default)
    {
        string objectName = CombineObjectName(parentFolderId, fileName);
        // Create-only: fail with 412 rather than silently overwriting an existing object.
        return UploadMediaAsync(objectName, parentFolderId, content, totalLength, "0", progress, ct);
    }

    public Task<CloudItem> UpdateFileAsync(
        string fileId,
        string fileName,
        Stream content,
        long totalLength,
        IReadOnlyDictionary<string, string>? appProperties = null,
        IProgress<long>? progress = null,
        CancellationToken ct = default)
    {
        string objectName = ObjectNameFromFileId(fileId);
        // Legacy unconditional update path; generation-aware callers use UpdateWithGenerationAsync.
        return UploadMediaAsync(objectName, GetParentHint(objectName), content, totalLength, null, progress, ct);
    }

    public async Task<CloudItem> UpdateWithGenerationAsync(
        string fileId,
        string fileName,
        Stream content,
        long totalLength,
        string? expectedGeneration,
        IReadOnlyDictionary<string, string>? appProperties = null,
        IProgress<long>? progress = null,
        CancellationToken ct = default)
    {
        string objectName = ObjectNameFromFileId(fileId);
        return await UploadMediaAsync(objectName, GetParentHint(objectName), content, totalLength, expectedGeneration, progress, ct)
            .ConfigureAwait(false);
    }

    public async Task<CloudItem> CreateFolderAsync(string parentFolderId, string folderName, CancellationToken ct = default)
    {
        string objectName = CombineObjectName(parentFolderId, folderName.Trim('/')) + "/";
        var item = await UploadMediaAsync(objectName, parentFolderId, new MemoryStream([]), 0, "0", null, ct).ConfigureAwait(false);
        return item with { IsFolder = true, Name = folderName.Trim('/'), Size = 0 };
    }

    public Task DeleteAsync(string fileId, CancellationToken ct = default)
        => DeleteWithGenerationAsync(fileId, null, ct);

    public async Task DeleteWithGenerationAsync(string fileId, string? expectedGeneration, CancellationToken ct = default)
    {
        string objectName = ObjectNameFromFileId(fileId);
        string url = ObjectUrl(objectName);
        if (!string.IsNullOrEmpty(expectedGeneration))
            url += $"?ifGenerationMatch={Uri.EscapeDataString(expectedGeneration)}";

        using var resp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Delete, url), ct).ConfigureAwait(false);
        EnsureSuccess(resp, fileId, expectedGeneration);
    }

    public async Task<CloudItem> MoveOrRenameAsync(string fileId, string? newParentId, string? newName, CancellationToken ct = default)
    {
        string source = ObjectNameFromFileId(fileId);
        bool isFolder = source.EndsWith('/');
        string currentName = source.TrimEnd('/').Split('/').LastOrDefault() ?? source;
        string targetPrefix = newParentId is not null ? ResolvePrefix(newParentId) : ParentPrefixOf(source);
        string target = targetPrefix + (newName ?? currentName).TrimStart('/') + (isFolder ? "/" : string.Empty);

        if (!string.Equals(source, target, StringComparison.Ordinal))
        {
            string? rewriteToken = null;
            bool done = false;
            for (int attempt = 0; attempt < 100 && !done; attempt++)
            {
                string url = $"{ApiBase()}/b/{EscapeBucket()}/o/{Uri.EscapeDataString(source)}/rewriteTo/b/{EscapeBucket()}/o/{Uri.EscapeDataString(target)}";
                if (!string.IsNullOrEmpty(rewriteToken))
                    url += $"?rewriteToken={Uri.EscapeDataString(rewriteToken)}";

                using var resp = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Post, url), ct).ConfigureAwait(false);
                EnsureSuccess(resp, fileId, null);
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                done = doc.RootElement.TryGetProperty("done", out var doneEl) && doneEl.ValueKind == JsonValueKind.True;
                rewriteToken = GetStringProperty(doc.RootElement, "rewriteToken");
                if (string.IsNullOrEmpty(rewriteToken))
                    done = true;
            }

            await DeleteAsync(source, ct).ConfigureAwait(false);
        }

        return (await GetMetadataAsync(target, ct).ConfigureAwait(false))
               ?? new CloudItem
               {
                   Id = target,
                   Name = target.TrimEnd('/').Split('/').LastOrDefault() ?? target,
                   ParentId = GetParentHint(target),
                   IsFolder = isFolder,
                   Size = 0,
                   CreatedTime = DateTimeOffset.UtcNow,
                   ModifiedTime = DateTimeOffset.UtcNow
               };
    }

    public Task<string?> CreateShareLinkAsync(string fileId, CancellationToken ct = default)
    {
        // GCS signed URLs require service-account signing-key operations; return
        // null (unsupported) rather than a public URL that would 403 for private objects.
        return Task.FromResult<string?>(null);
    }

    public Task<CloudStorageQuota?> GetStorageQuotaAsync(CancellationToken ct = default)
        => Task.FromResult<CloudStorageQuota?>(null);

    // ------------------------------------------------------------------
    // Simple (media) upload with optional generation precondition
    // ------------------------------------------------------------------

    private async Task<CloudItem> UploadMediaAsync(
        string objectName,
        string parentFolderId,
        Stream content,
        long totalLength,
        string? ifGenerationMatch,
        IProgress<long>? progress,
        CancellationToken ct)
    {
        // Non-seekable streams cannot be replayed on auth refresh; route through
        // resumable upload rather than buffering the entire payload in memory.
        if (!content.CanSeek)
        {
            return await UploadResumableCoreAsync(
                parentFolderId,
                objectName,
                content,
                totalLength,
                existingRemoteFileId: null,
                existingSessionUri: null,
                onSessionUpdated: null,
                appProperties: null,
                progress,
                ifGenerationMatch,
                ct).ConfigureAwait(false);
        }

        string url = $"{UploadBase()}/b/{EscapeBucket()}/o?uploadType=media&name={Uri.EscapeDataString(objectName)}";
        if (!string.IsNullOrEmpty(ifGenerationMatch))
            url += $"&ifGenerationMatch={Uri.EscapeDataString(ifGenerationMatch)}";

        Md5HashingReadStream? attemptHash = null;
        using var resp = await SendAuthorizedAsync(() =>
        {
            attemptHash?.Dispose();
            content.Position = 0;
            attemptHash = new Md5HashingReadStream(content, progress);
            var req = new HttpRequestMessage(HttpMethod.Post, url);
            var body = new StreamContent(attemptHash);
            body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            body.Headers.ContentLength = totalLength;
            req.Content = body;
            return req;
        }, ct).ConfigureAwait(false);

        string md5Base64;
        try
        {
            md5Base64 = attemptHash is not null
                ? attemptHash.GetHashBase64()
                : Convert.ToBase64String(MD5.HashData([]));
        }
        finally
        {
            attemptHash?.Dispose();
        }

        EnsureSuccess(resp, objectName, ifGenerationMatch);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var item = ParseObject(doc.RootElement, string.IsNullOrEmpty(parentFolderId) ? "root" : parentFolderId);
        string? contentMd5Header = resp.Content.Headers.TryGetValues("Content-MD5", out var vals) ? vals.FirstOrDefault() : null;
        VerifyMd5(md5Base64, item.Md5HashBase64, contentMd5Header);
        progress?.Report(totalLength);
        return item;
    }

    // ------------------------------------------------------------------
    // Resumable upload (GCS JSON API, 308 status query + resume)
    // ------------------------------------------------------------------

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
        => UploadResumableAsync(
            parentFolderId,
            fileName,
            content,
            totalLength,
            existingRemoteFileId,
            existingSessionUri,
            onSessionUpdated,
            appProperties,
            progress,
            expectedGeneration: null,
            ct);

    public Task<CloudItem> UploadResumableAsync(
        string parentFolderId,
        string fileName,
        Stream content,
        long totalLength,
        string? existingRemoteFileId,
        string? existingSessionUri,
        Action<ResumableUploadState>? onSessionUpdated,
        IReadOnlyDictionary<string, string>? appProperties,
        IProgress<long>? progress,
        string? expectedGeneration,
        CancellationToken ct = default)
    {
        string objectName = existingRemoteFileId is not null
            ? ObjectNameFromFileId(existingRemoteFileId)
            : CombineObjectName(parentFolderId, fileName);
        string? ifGenerationMatch = existingRemoteFileId is null ? "0" : expectedGeneration;
        return UploadResumableCoreAsync(
            parentFolderId,
            objectName,
            content,
            totalLength,
            existingRemoteFileId,
            existingSessionUri,
            onSessionUpdated,
            appProperties,
            progress,
            ifGenerationMatch,
            ct);
    }

    private async Task<CloudItem> UploadResumableCoreAsync(
        string parentFolderId,
        string objectName,
        Stream content,
        long totalLength,
        string? existingRemoteFileId,
        string? existingSessionUri,
        Action<ResumableUploadState>? onSessionUpdated,
        IReadOnlyDictionary<string, string>? appProperties,
        IProgress<long>? progress,
        string? ifGenerationMatch,
        CancellationToken ct)
    {

        string sessionUri;
        long offset = 0;

        if (string.IsNullOrWhiteSpace(existingSessionUri))
        {
            sessionUri = await InitiateResumableSessionAsync(objectName, totalLength, ifGenerationMatch, appProperties, ct).ConfigureAwait(false);
            onSessionUpdated?.Invoke(new ResumableUploadState(sessionUri, 0));
        }
        else
        {
            sessionUri = existingSessionUri;
            // Authoritative committed offset from the server before sending anything.
            var status = await QueryResumableStatusAsync(sessionUri, totalLength, objectName, ifGenerationMatch, ct).ConfigureAwait(false);
            if (status.Completed)
                return status.Item!;
            offset = status.CommittedBytes;
            onSessionUpdated?.Invoke(new ResumableUploadState(sessionUri, offset));
        }

        // MD5 tracking for non-seekable streams (sequential case). Seekable
        // streams are re-hashed from scratch at the end, which also covers
        // rewind/resume overlaps.
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        long hashedUpTo = offset > 0 ? -1 : 0; // -1 = prefix unknown (resumed session), handled by seekable recompute / invalidation.
        bool hashValid = offset == 0;

        void TrackChunk(long chunkOffset, ReadOnlySpan<byte> chunk)
        {
            if (!hashValid)
                return;
            if (chunkOffset != hashedUpTo)
            {
                hashValid = false;
                return;
            }
            md5.AppendData(chunk);
            hashedUpTo += chunk.Length;
        }

        if (totalLength == 0)
        {
            using var emptyResp = await SendChunkAsync(sessionUri, [], "bytes */0", ct).ConfigureAwait(false);
            EnsureSuccess(emptyResp, objectName, ifGenerationMatch);
            using var emptyDoc = JsonDocument.Parse(await emptyResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var emptyItem = ParseObject(emptyDoc.RootElement, string.IsNullOrEmpty(parentFolderId) ? "root" : parentFolderId);
            VerifyMd5(Convert.ToBase64String(MD5.HashData([])), emptyItem.Md5HashBase64, null);
            progress?.Report(0);
            return emptyItem;
        }

        int consecutiveNoProgress = 0;
        int currentChunkBytes = GcsChunkQuantumBytes;
        while (offset < totalLength)
        {
            ct.ThrowIfCancellationRequested();
            long before = offset;
            long remaining = totalLength - offset;
            int chunkLength = (int)Math.Min(currentChunkBytes, remaining);
            byte[] pooled = System.Buffers.ArrayPool<byte>.Shared.Rent(chunkLength);
            try
            {
                int readBytes = await ReadChunkIntoAsync(content, offset, pooled, chunkLength, ct).ConfigureAwait(false);
                if (readBytes == 0)
                    throw new InvalidOperationException("Content stream ended before the declared total length was uploaded.");
                byte[] chunk = pooled.AsSpan(0, readBytes).ToArray();
                TrackChunk(offset, chunk);

                string contentRange = $"bytes {offset}-{offset + readBytes - 1}/{totalLength}";
                HttpResponseMessage resp;
                try
                {
                    resp = await SendChunkAsync(sessionUri, chunk, contentRange, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException)
                {
                    // Step down one tier on transient network failure to preserve fast recovery.
                    currentChunkBytes = Math.Max(GcsChunkQuantumBytes, currentChunkBytes / 2);
                    // Interrupted transfer: ask the server how much it committed, then resume there.
                    var resumed = await QueryResumableStatusAsync(sessionUri, totalLength, objectName, ifGenerationMatch, ct).ConfigureAwait(false);
                    if (resumed.Completed)
                    {
                        await VerifyResumableMd5Async(content, totalLength, md5, hashValid, resumed.Item!, null, ct).ConfigureAwait(false);
                        progress?.Report(totalLength);
                        return resumed.Item!;
                    }
                    offset = resumed.CommittedBytes;
                    continue;
                }

                using (resp)
                {
                    if (resp.StatusCode == HttpStatusCode.PreconditionFailed)
                        throw new CloudPreconditionFailedException(objectName, ifGenerationMatch);

                    if (resp.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created)
                    {
                        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                        var item = ParseObject(doc.RootElement, string.IsNullOrEmpty(parentFolderId) ? "root" : parentFolderId);
                        string? contentMd5Header = resp.Content.Headers.TryGetValues("Content-MD5", out var vals) ? vals.FirstOrDefault() : null;
                        await VerifyResumableMd5Async(content, totalLength, md5, hashValid, item, contentMd5Header, ct).ConfigureAwait(false);
                        progress?.Report(totalLength);
                        return item;
                    }

                    if ((int)resp.StatusCode == 308)
                    {
                        long? committed = ParseCommittedFromRangeHeader(resp);
                        if (committed is null || committed.Value == offset + readBytes)
                        {
                            // No Range header: assume the whole chunk was accepted.
                            offset = committed ?? (offset + readBytes);
                            // Adaptive ramp: double chunk size (exact 256 KiB multiple) up to configured cap.
                            currentChunkBytes = Math.Min(_maxResumableChunkBytes, currentChunkBytes * 2);
                            currentChunkBytes = (currentChunkBytes / GcsChunkQuantumBytes) * GcsChunkQuantumBytes;
                        }
                        else if (committed.Value > offset + readBytes)
                        {
                            offset = committed.Value;
                            currentChunkBytes = Math.Min(_maxResumableChunkBytes, currentChunkBytes * 2);
                            currentChunkBytes = (currentChunkBytes / GcsChunkQuantumBytes) * GcsChunkQuantumBytes;
                        }
                        else
                        {
                            currentChunkBytes = Math.Max(GcsChunkQuantumBytes, currentChunkBytes / 2);
                            // Server committed less than we sent: authoritative status query, then resume.
                            var resumed = await QueryResumableStatusAsync(sessionUri, totalLength, objectName, ifGenerationMatch, ct).ConfigureAwait(false);
                            if (resumed.Completed)
                            {
                                await VerifyResumableMd5Async(content, totalLength, md5, hashValid, resumed.Item!, null, ct).ConfigureAwait(false);
                                progress?.Report(totalLength);
                                return resumed.Item!;
                            }
                            offset = resumed.CommittedBytes;
                        }
                    }
                    else if (HttpRetryHelper.IsTransientStatus(resp.StatusCode) && consecutiveNoProgress < 10)
                    {
                        currentChunkBytes = Math.Max(GcsChunkQuantumBytes, currentChunkBytes / 2);
                        var resumed = await QueryResumableStatusAsync(sessionUri, totalLength, objectName, ifGenerationMatch, ct).ConfigureAwait(false);
                        if (resumed.Completed)
                        {
                            await VerifyResumableMd5Async(content, totalLength, md5, hashValid, resumed.Item!, null, ct).ConfigureAwait(false);
                            progress?.Report(totalLength);
                            return resumed.Item!;
                        }
                        offset = resumed.CommittedBytes;
                    }
                    else
                    {
                        EnsureSuccess(resp, objectName, ifGenerationMatch);
                    }
                }

                if (offset <= before)
                {
                    if (++consecutiveNoProgress > 10)
                        throw new InvalidOperationException("GCS resumable upload made no progress after repeated 308 status queries.");
                }
                else
                {
                    consecutiveNoProgress = 0;
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(pooled);
            }
            progress?.Report(offset);
        }

        // All bytes acknowledged via 308: fetch the completed object via a status query.
        var finalStatus = await QueryResumableStatusAsync(sessionUri, totalLength, objectName, ifGenerationMatch, ct).ConfigureAwait(false);
        if (!finalStatus.Completed || finalStatus.Item is null)
            throw new InvalidOperationException("GCS resumable upload finished sending but the server did not report a completed object.");
        await VerifyResumableMd5Async(content, totalLength, md5, hashValid, finalStatus.Item, null, ct).ConfigureAwait(false);
        progress?.Report(totalLength);
        return finalStatus.Item;
    }

    private async Task<string> InitiateResumableSessionAsync(
        string objectName,
        long totalLength,
        string? ifGenerationMatch,
        IReadOnlyDictionary<string, string>? appProperties,
        CancellationToken ct)
    {
        string url = $"{UploadBase()}/b/{EscapeBucket()}/o?uploadType=resumable";
        if (!string.IsNullOrEmpty(ifGenerationMatch))
            url += $"&ifGenerationMatch={Uri.EscapeDataString(ifGenerationMatch)}";

        var metadataPayload = new Dictionary<string, object>
        {
            ["name"] = objectName,
            ["bucket"] = _bucket,
            ["contentType"] = "application/octet-stream"
        };
        if (appProperties is { Count: > 0 })
            metadataPayload["metadata"] = appProperties;
        byte[] body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(metadataPayload));

        using var resp = await SendAuthorizedAsync(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, url);
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            req.Content = content;
            req.Headers.TryAddWithoutValidation("X-Upload-Content-Length", totalLength.ToString(CultureInfo.InvariantCulture));
            req.Headers.TryAddWithoutValidation("X-Upload-Content-Type", "application/octet-stream");
            return req;
        }, ct).ConfigureAwait(false);

        EnsureSuccess(resp, objectName, ifGenerationMatch);

        string? location = resp.Headers.Location?.ToString();
        if (string.IsNullOrEmpty(location) && resp.Headers.TryGetValues("Location", out var locs))
            location = locs.FirstOrDefault();
        if (string.IsNullOrEmpty(location))
            throw new InvalidOperationException("GCS resumable initiation did not return a Location session URI.");
        return location;
    }

    private async Task<HttpResponseMessage> SendChunkAsync(string sessionUri, byte[] chunk, string contentRange, CancellationToken ct)
    {
        return await SendAuthorizedAsync(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Put, sessionUri);
            var body = new ByteArrayContent(chunk);
            body.Headers.ContentLength = chunk.LongLength;
            // Content-Range is a content header in .NET's HttpClient model.
            body.Headers.TryAddWithoutValidation("Content-Range", contentRange);
            req.Content = body;
            return req;
        }, ct).ConfigureAwait(false);
    }

    private async Task<(bool Completed, CloudItem? Item, long CommittedBytes)> QueryResumableStatusAsync(
        string sessionUri,
        long totalLength,
        string objectName,
        string? ifGenerationMatch,
        CancellationToken ct)
    {
        using var resp = await SendChunkAsync(sessionUri, [], $"bytes */{totalLength}", ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.PreconditionFailed)
            throw new CloudPreconditionFailedException(objectName, ifGenerationMatch);

        if (resp.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created)
        {
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            string parentHint = GetParentHint(objectName);
            return (true, ParseObject(doc.RootElement, parentHint), totalLength);
        }

        if ((int)resp.StatusCode == 308)
        {
            long committed = ParseCommittedFromRangeHeader(resp) ?? 0;
            return (false, null, Math.Min(committed, totalLength));
        }

        EnsureSuccess(resp, objectName, ifGenerationMatch);
        return (false, null, 0);
    }

    private async Task VerifyResumableMd5Async(
        Stream content,
        long totalLength,
        IncrementalHash md5,
        bool hashValid,
        CloudItem item,
        string? contentMd5Header,
        CancellationToken ct)
    {
        string? computed = null;
        if (content.CanSeek)
        {
            computed = await ComputeMd5Base64Async(content, totalLength, ct).ConfigureAwait(false);
        }
        else if (hashValid)
        {
            // Copy hash bytes without disturbing the incremental hasher's future (upload is done).
            computed = Convert.ToBase64String(md5.GetCurrentHash());
        }
        VerifyMd5(computed, item.Md5HashBase64, contentMd5Header);
    }

    private static async Task<string> ComputeMd5Base64Async(Stream stream, long length, CancellationToken ct)
    {
        long originalPosition = stream.Position;
        try
        {
            stream.Position = 0;
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
            byte[] buffer = new byte[81920];
            long remaining = length;
            while (remaining > 0)
            {
                int toRead = (int)Math.Min(buffer.Length, remaining);
                int read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                if (read == 0)
                    break;
                hasher.AppendData(buffer, 0, read);
                remaining -= read;
            }
            return Convert.ToBase64String(hasher.GetHashAndReset());
        }
        finally
        {
            try { stream.Position = originalPosition; }
            catch { /* best effort */ }
        }
    }

    private static long? ParseCommittedFromRangeHeader(HttpResponseMessage resp)
    {
        // GCS 308 responses carry "Range: bytes=0-<last committed byte>".
        // Accept that form as well as Content-Range style "bytes 0-<last>/total".
        string? range = null;
        if (resp.Headers.TryGetValues("Range", out var values))
            range = values.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(range) && resp.Content.Headers.TryGetValues("Content-Range", out var contentValues))
            range = contentValues.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(range) && resp.Headers.TryGetValues("Content-Range", out var responseContentValues))
            range = responseContentValues.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(range))
            return null;

        int dash = range.IndexOf('-');
        if (dash < 0)
            return range.Contains('*') ? 0 : null;
        string tail = range[(dash + 1)..].Split('/')[0].Trim();
        return long.TryParse(tail, NumberStyles.Integer, CultureInfo.InvariantCulture, out long lastCommitted)
            ? lastCommitted + 1
            : null;
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private string ApiBase() => _apiBaseUrl;
    private string UploadBase() => _uploadBaseUrl;
    private string BucketUrl() => $"{_apiBaseUrl}/b/{EscapeBucket()}";
    private string ObjectUrl(string objectName) => $"{BucketUrl()}/o/{Uri.EscapeDataString(objectName)}";
    private string EscapeBucket() => Uri.EscapeDataString(_bucket);

    private static string NormalizePrefix(string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix))
            return string.Empty;
        string trimmed = prefix.Trim().TrimStart('/');
        return trimmed.EndsWith('/') ? trimmed : trimmed + "/";
    }

    private string ResolvePrefix(string? folderId)
    {
        if (string.IsNullOrWhiteSpace(folderId) || folderId == "root")
            return _prefix;

        string f = folderId.TrimStart('/');
        if (_prefix.Length > 0 && (f.StartsWith(_prefix, StringComparison.Ordinal) ||
            string.Equals(f.TrimEnd('/'), _prefix.TrimEnd('/'), StringComparison.Ordinal)))
        {
            return f.EndsWith('/') ? f : f + "/";
        }
        return _prefix + (f.EndsWith('/') ? f : f + "/");
    }

    private string CombineObjectName(string? parentFolderId, string fileName)
    {
        string prefix = ResolvePrefix(parentFolderId);
        string name = (fileName ?? string.Empty).TrimStart('/');
        if (prefix.Length > 0 && name.StartsWith(prefix, StringComparison.Ordinal))
            return name;
        return prefix + name;
    }

    private static string ObjectNameFromFileId(string fileId)
        => (fileId ?? string.Empty).TrimStart('/');

    private static string ParentPrefixOf(string objectName)
    {
        string trimmed = objectName.TrimEnd('/');
        int idx = trimmed.LastIndexOf('/');
        return idx >= 0 ? trimmed[..(idx + 1)] : string.Empty;
    }

    private static string GetParentHint(string objectName)
    {
        string parent = ParentPrefixOf(objectName);
        return parent.Length == 0 ? "root" : parent;
    }

    private static string? GetStringProperty(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static long GetLongProperty(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
            return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long n))
            return n;
        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long s))
            return s;
        return 0;
    }

    private static DateTimeOffset GetTimeProperty(JsonElement element, string name, DateTimeOffset fallback)
    {
        string? raw = GetStringProperty(element, name);
        if (!string.IsNullOrEmpty(raw) &&
            DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            return parsed;
        return fallback;
    }

    private static CloudItem ParseObject(JsonElement element, string parentId)
    {
        string objectName = GetStringProperty(element, "name") ?? string.Empty;
        long size = GetLongProperty(element, "size");
        bool isFolder = objectName.EndsWith('/');
        string displayName = objectName.TrimEnd('/').Split('/').LastOrDefault() ?? objectName;
        bool isEncrypted = !isFolder && SoraEncryptedContainerMath.IsEncryptedFileName(displayName);

        string? salt = null;
        if (element.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object &&
            metadata.TryGetProperty("sora_salt", out var saltEl) && saltEl.ValueKind == JsonValueKind.String)
        {
            salt = saltEl.GetString();
        }

        var fallbackTime = DateTimeOffset.UtcNow;
        var created = GetTimeProperty(element, "timeCreated", fallbackTime);
        var modified = GetTimeProperty(element, "updated", created);

        return new CloudItem
        {
            Id = objectName,
            Name = displayName,
            ParentId = parentId,
            IsFolder = isFolder,
            Size = size,
            Generation = GetStringProperty(element, "generation"),
            Metageneration = GetStringProperty(element, "metageneration"),
            ETag = GetStringProperty(element, "etag"),
            Md5HashBase64 = GetStringProperty(element, "md5Hash"),
            MimeType = GetStringProperty(element, "contentType"),
            CreatedTime = created,
            ModifiedTime = modified,
            IsEncrypted = isEncrypted,
            PlaintextSize = isEncrypted ? SoraEncryptedContainerMath.ComputePlaintextLength(size) : null,
            EncryptionSaltBase64 = salt
        };
    }

    private static void EnsureSuccess(HttpResponseMessage resp, string? fileId, string? expectedGeneration)
    {
        if (resp.StatusCode == HttpStatusCode.PreconditionFailed)
            throw new CloudPreconditionFailedException(fileId, expectedGeneration);
        resp.EnsureSuccessStatusCode();
    }

    private static void VerifyMd5(string? computedBase64, string? reportedMd5Hash, string? contentMd5Header)
    {
        string? reported = !string.IsNullOrWhiteSpace(reportedMd5Hash) ? reportedMd5Hash.Trim() : contentMd5Header?.Trim();
        if (string.IsNullOrEmpty(computedBase64) || string.IsNullOrEmpty(reported))
            return;
        if (!string.Equals(computedBase64, reported, StringComparison.Ordinal))
            throw new InvalidDataException("Object integrity check failed: MD5 mismatch between local content and server-reported hash.");
    }

    // ------------------------------------------------------------------
    // Push change notification listener (GCS Pub/Sub pull subscription)
    // ------------------------------------------------------------------

    public async Task ListenForChangesAsync(Action onRemoteChange, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(_pubSubSubscription))
            return;

        if (!IsValidPubSubSubscription(_pubSubSubscription))
            throw new ArgumentException($"Invalid Pub/Sub subscription path '{_pubSubSubscription}'. Expected 'projects/<project>/subscriptions/<name>'.");

        string pullUrl = $"{_pubSubBaseUrl}/{_pubSubSubscription}:pull";
        string ackUrl = $"{_pubSubBaseUrl}/{_pubSubSubscription}:acknowledge";
        int consecutiveFailures = 0;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var pullResp = await SendAuthorizedAsync(() =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, pullUrl);
                    req.Content = new StringContent("{\"maxMessages\":20}", Encoding.UTF8, "application/json");
                    return req;
                }, ct).ConfigureAwait(false);

                // Stop cleanly on deterministic auth/config failures instead of hammering Pub/Sub.
                if (pullResp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
                    return;

                if (!pullResp.IsSuccessStatusCode)
                {
                    consecutiveFailures++;
                    double delaySec = Math.Min(60, Math.Pow(2, Math.Min(consecutiveFailures, 6)));
                    await Task.Delay(TimeSpan.FromSeconds(delaySec) + TimeSpan.FromMilliseconds(Random.Shared.Next(100, 500)), ct).ConfigureAwait(false);
                    continue;
                }

                consecutiveFailures = 0;
                string body = await pullResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var ackIds = ParsePubSubAckIds(body);
                if (ackIds.Count == 0)
                    continue;

                // Signal delta sync FIRST, then acknowledge so a crash cannot silently lose notifications.
                onRemoteChange();

                string ackPayload = JsonSerializer.Serialize(new { ackIds });
                using var ackResp = await SendAuthorizedAsync(() =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, ackUrl);
                    req.Content = new StringContent(ackPayload, Encoding.UTF8, "application/json");
                    return req;
                }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                consecutiveFailures++;
                double delaySec = Math.Min(60, Math.Pow(2, Math.Min(consecutiveFailures, 6)));
                try { await Task.Delay(TimeSpan.FromSeconds(delaySec) + TimeSpan.FromMilliseconds(Random.Shared.Next(100, 500)), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private static bool IsValidPubSubSubscription(string subscription)
    {
        if (subscription.Contains("..", StringComparison.Ordinal) ||
            subscription.Contains('?', StringComparison.Ordinal) ||
            subscription.Contains('#', StringComparison.Ordinal) ||
            subscription.Any(char.IsWhiteSpace))
            return false;

        string[] parts = subscription.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 4 &&
               string.Equals(parts[0], "projects", StringComparison.Ordinal) &&
               string.Equals(parts[2], "subscriptions", StringComparison.Ordinal);
    }

    private static List<string> ParsePubSubAckIds(string json)
    {
        var ids = new List<string>();
        if (string.IsNullOrWhiteSpace(json))
            return ids;

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("receivedMessages", out var messages) ||
            messages.ValueKind != JsonValueKind.Array)
            return ids;

        foreach (var msg in messages.EnumerateArray())
        {
            if (msg.TryGetProperty("ackId", out var ackProp) &&
                ackProp.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(ackProp.GetString()))
            {
                ids.Add(ackProp.GetString()!);
            }
        }
        return ids;
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private sealed class Md5HashingReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly IProgress<long>? _progress;
        private readonly IncrementalHash _md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        private string? _finalHashBase64;
        private long _bytesRead;
        private bool _disposed;

        public Md5HashingReadStream(Stream inner, IProgress<long>? progress)
        {
            _inner = inner;
            _progress = progress;
        }

        public string GetHashBase64()
            => _finalHashBase64 ??= Convert.ToBase64String(_md5.GetHashAndReset());

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = _inner.Read(buffer, offset, count);
            if (n > 0)
            {
                _md5.AppendData(buffer, offset, n);
                _bytesRead += n;
                _progress?.Report(_bytesRead);
            }
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int n = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (n > 0)
            {
                _md5.AppendData(buffer.Span[..n]);
                _bytesRead += n;
                _progress?.Report(_bytesRead);
            }
            return n;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            int n = await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            if (n > 0)
            {
                _md5.AppendData(buffer, offset, n);
                _bytesRead += n;
                _progress?.Report(_bytesRead);
            }
            return n;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (!_disposed && disposing)
            {
                _disposed = true;
                _finalHashBase64 ??= Convert.ToBase64String(_md5.GetHashAndReset());
                _md5.Dispose();
                // Do not dispose _inner; caller owns the source stream for retries.
            }
            base.Dispose(disposing);
        }
    }

    private static async Task<int> ReadChunkIntoAsync(Stream content, long offset, byte[] buffer, int length, CancellationToken ct)
    {
        int readTotal = 0;
        if (content.CanSeek)
            content.Position = offset;

        while (readTotal < length)
        {
            int read = await content.ReadAsync(buffer.AsMemory(readTotal, length - readTotal), ct).ConfigureAwait(false);
            if (read == 0)
                break;
            readTotal += read;
        }
        return readTotal;
    }
}
