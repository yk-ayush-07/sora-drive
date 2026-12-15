using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using SoraDrive.CloudProviders.GoogleDrive;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;

namespace SoraDrive.CloudProviders.S3;

/// <summary>
/// S3-compatible object storage adapter (AWS S3, Cloudflare R2, Backblaze B2, MinIO)
/// implementing SigV4 signing, byte-range GET reads, and single/multipart uploads.
/// </summary>
public sealed class S3CompatibleProvider : ICloudProvider
{
    private const long MultipartThresholdBytes = 8 * 1024 * 1024;
    private const int UploadPartBytes = 8 * 1024 * 1024;
    private static readonly XNamespace S3Ns = "http://s3.amazonaws.com/doc/2006-03-01/";

    private readonly string _endpointBase;
    private readonly string _bucket;
    private readonly string _region;
    private readonly string _accessKeyId;
    private string _secretAccessKey;
    private readonly HttpClient _httpClient;
    private readonly ITokenStore? _tokenStore;
    private readonly string _accountId;
    private readonly Lazy<Task<string?>> _lazySecret;

    public string ProviderId => "s3";
    public string AccountId { get; }
    public string DisplayName { get; }

    public S3CompatibleProvider(
        string accountId,
        string displayName,
        string endpointUrl,
        string bucket,
        string region,
        string accessKeyId,
        string? secretAccessKey = null,
        HttpClient? httpClient = null,
        ITokenStore? tokenStore = null)
    {
        AccountId = accountId;
        _accountId = accountId;
        DisplayName = displayName;
        _endpointBase = endpointUrl.Trim().TrimEnd('/');
        _bucket = bucket.Trim();
        _region = string.IsNullOrWhiteSpace(region) ? "auto" : region.Trim();
        _accessKeyId = accessKeyId.Trim();
        _httpClient = httpClient ?? new HttpClient();
        _tokenStore = tokenStore;

        if (!string.IsNullOrEmpty(secretAccessKey))
        {
            // Explicit secret provided — no async load needed.
            _secretAccessKey = secretAccessKey;
            _lazySecret = new Lazy<Task<string?>>(() => Task.FromResult<string?>(secretAccessKey));
        }
        else if (tokenStore is not null)
        {
            // Lazy async load — avoids blocking the constructor (no sync-over-async).
            // Secret is resolved on first authenticated request via EnsureSecretLoadedAsync.
            _lazySecret = new Lazy<Task<string?>>(async () =>
            {
                var token = await tokenStore.LoadAsync(_accountId);
                return token?.AccessToken;
            });
            _secretAccessKey = string.Empty;
        }
        else
        {
            _secretAccessKey = string.Empty;
            _lazySecret = new Lazy<Task<string?>>(() => Task.FromResult<string?>(string.Empty));
        }
    }

    /// <summary>
    /// Ensures the secret access key is loaded from the token store (if not provided
    /// explicitly in the constructor). Safe to call multiple times; only loads once.
    /// </summary>
    private async Task EnsureSecretLoadedAsync()
    {
        if (!string.IsNullOrEmpty(_secretAccessKey)) return;
        var loaded = await _lazySecret.Value;
        if (!string.IsNullOrEmpty(loaded))
            _secretAccessKey = loaded;
    }

    public async Task<bool> AuthenticateAsync(CancellationToken ct = default)
    {
        await ListFolderAsync("root", ct);
        return true;
    }

    public async Task<bool> IsAuthenticatedAsync(CancellationToken ct = default)
    {
        await EnsureSecretLoadedAsync();
        if (string.IsNullOrWhiteSpace(_accessKeyId) || string.IsNullOrWhiteSpace(_secretAccessKey))
            return false;

        try
        {
            using var resp = await SendSignedAsync(HttpMethod.Get, string.Empty, "list-type=2&max-keys=1", ct: ct);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public Task RevokeAsync(CancellationToken ct = default) => Task.CompletedTask;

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
        string prefix = NormalizePrefix(folderId);
        var items = new List<CloudItem>();
        string? continuationToken = null;

        do
        {
            var queryParts = new List<string>
            {
                "delimiter=%2F",
                "list-type=2"
            };
            if (!string.IsNullOrEmpty(prefix))
                queryParts.Add($"prefix={Uri.EscapeDataString(prefix)}");
            if (!string.IsNullOrEmpty(continuationToken))
                queryParts.Add($"continuation-token={Uri.EscapeDataString(continuationToken)}");

            using var resp = await SendSignedAsync(HttpMethod.Get, string.Empty, string.Join("&", queryParts), ct: ct);
            resp.EnsureSuccessStatusCode();

            string xml = await resp.Content.ReadAsStringAsync(ct);
            var doc = XDocument.Parse(xml);
            var root = doc.Root!;
            var ns = root.Name.Namespace == XNamespace.None ? XNamespace.None : S3Ns;

            foreach (var cp in root.Elements(ns + "CommonPrefixes"))
            {
                string? dirKey = cp.Element(ns + "Prefix")?.Value;
                if (string.IsNullOrEmpty(dirKey)) continue;
                string name = dirKey.TrimEnd('/').Split('/').LastOrDefault() ?? dirKey;
                items.Add(new CloudItem
                {
                    Id = dirKey,
                    Name = name,
                    ParentId = folderId,
                    IsFolder = true,
                    Size = 0,
                    CreatedTime = DateTimeOffset.UtcNow,
                    ModifiedTime = DateTimeOffset.UtcNow
                });
            }

            foreach (var obj in root.Elements(ns + "Contents"))
            {
                string? key = obj.Element(ns + "Key")?.Value;
                if (string.IsNullOrEmpty(key) || string.Equals(key, prefix, StringComparison.Ordinal))
                    continue;
                if (key.EndsWith('/'))
                    continue;

                long size = long.TryParse(obj.Element(ns + "Size")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long s) ? s : 0;
                DateTimeOffset modified = DateTimeOffset.TryParse(obj.Element(ns + "LastModified")?.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
                    ? dt
                    : DateTimeOffset.UtcNow;

                string fileName = key.Split('/').Last();
                bool isEncrypted = SoraEncryptedContainerMath.IsEncryptedFileName(fileName);
                long? plainSize = isEncrypted ? SoraEncryptedContainerMath.ComputePlaintextLength(size) : null;

                items.Add(new CloudItem
                {
                    Id = key,
                    Name = fileName,
                    ParentId = folderId,
                    IsFolder = false,
                    Size = size,
                    IsEncrypted = isEncrypted,
                    PlaintextSize = plainSize,
                    CreatedTime = modified,
                    ModifiedTime = modified
                });
            }

            bool truncated = string.Equals(root.Element(ns + "IsTruncated")?.Value, "true", StringComparison.OrdinalIgnoreCase);
            continuationToken = truncated ? root.Element(ns + "NextContinuationToken")?.Value : null;
        }
        while (!string.IsNullOrEmpty(continuationToken));

        return items;
    }

    public async Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default)
    {
        if (fileId == "root")
            return await GetRootAsync(ct);

        string key = fileId.TrimStart('/');
        using var resp = await SendSignedAsync(HttpMethod.Head, key, ct: ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return null;

        resp.EnsureSuccessStatusCode();
        long size = resp.Content.Headers.ContentLength ?? 0;
        DateTimeOffset modified = resp.Content.Headers.LastModified ?? DateTimeOffset.UtcNow;
        string name = key.TrimEnd('/').Split('/').LastOrDefault() ?? "untitled";
        bool isFolder = key.EndsWith('/');
        bool isEncrypted = !isFolder && SoraEncryptedContainerMath.IsEncryptedFileName(name);

        return new CloudItem
        {
            Id = key,
            Name = name,
            ParentId = GetParentPrefix(key),
            IsFolder = isFolder,
            Size = size,
            IsEncrypted = isEncrypted,
            PlaintextSize = isEncrypted ? SoraEncryptedContainerMath.ComputePlaintextLength(size) : null,
            CreatedTime = modified,
            ModifiedTime = modified
        };
    }

    public async Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default)
    {
        string key = fileId.TrimStart('/');
        long end = offset + length - 1;
        using var resp = await SendSignedAsync(
            HttpMethod.Get,
            key,
            configureHeaders: req => req.Headers.Range = new RangeHeaderValue(offset, end),
            ct: ct);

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
    {
        string prefix = NormalizePrefix(parentFolderId);
        string key = $"{prefix}{fileName}";
        return UploadObjectAsync(key, parentFolderId, content, totalLength, progress, ct);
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
        string key = fileId.TrimStart('/');
        return UploadObjectAsync(key, GetParentPrefix(key), content, totalLength, progress, ct);
    }

    private async Task<CloudItem> UploadObjectAsync(
        string key,
        string parentFolderId,
        Stream content,
        long totalLength,
        IProgress<long>? progress,
        CancellationToken ct)
    {
        if (totalLength <= MultipartThresholdBytes)
        {
            byte[] data = await ReadExactOrLessAsync(content, (int)totalLength, ct);
            using var resp = await SendSignedAsync(HttpMethod.Put, key, payload: data, ct: ct);
            resp.EnsureSuccessStatusCode();
            progress?.Report(data.Length);

            return MapUploadedItem(key, parentFolderId, data.Length);
        }

        // Initiate multipart upload
        using var initResp = await SendSignedAsync(HttpMethod.Post, key, "uploads=", ct: ct);
        initResp.EnsureSuccessStatusCode();
        var initDoc = XDocument.Parse(await initResp.Content.ReadAsStringAsync(ct));
        string uploadId = initDoc.Root!.Descendants().First(e => e.Name.LocalName == "UploadId").Value;

        var etags = new List<(int PartNumber, string ETag)>();
        byte[] buffer = new byte[UploadPartBytes];
        long uploaded = 0;
        int partNumber = 1;

        try
        {
            while (uploaded < totalLength)
            {
                int toRead = (int)Math.Min(buffer.Length, totalLength - uploaded);
                int read = await FillBufferAsync(content, buffer, toRead, ct);
                if (read == 0) break;

                byte[] partBytes = read == buffer.Length ? buffer : buffer[..read];
                string query = $"partNumber={partNumber}&uploadId={Uri.EscapeDataString(uploadId)}";
                using var partResp = await SendSignedAsync(HttpMethod.Put, key, query, partBytes, ct: ct);
                partResp.EnsureSuccessStatusCode();

                string etag = partResp.Headers.ETag?.Tag ?? "\"part\"";
                etags.Add((partNumber, etag));
                uploaded += read;
                partNumber++;
                progress?.Report(uploaded);
            }

            var completeXml = new XElement("CompleteMultipartUpload",
                etags.Select(p => new XElement("Part",
                    new XElement("PartNumber", p.PartNumber),
                    new XElement("ETag", p.ETag))));
            byte[] completeBytes = Encoding.UTF8.GetBytes(completeXml.ToString(SaveOptions.DisableFormatting));

            using var completeResp = await SendSignedAsync(
                HttpMethod.Post,
                key,
                $"uploadId={Uri.EscapeDataString(uploadId)}",
                completeBytes,
                ct: ct);
            completeResp.EnsureSuccessStatusCode();
        }
        catch
        {
            try
            {
                using var abortResp = await SendSignedAsync(
                    HttpMethod.Delete,
                    key,
                    $"uploadId={Uri.EscapeDataString(uploadId)}",
                    ct: CancellationToken.None);
            }
            catch
            {
                // Best-effort abort cleanup for orphaned multipart parts
            }
            throw;
        }

        return MapUploadedItem(key, parentFolderId, uploaded);
    }

    public async Task<CloudItem> CreateFolderAsync(string parentFolderId, string folderName, CancellationToken ct = default)
    {
        string prefix = NormalizePrefix(parentFolderId);
        string key = $"{prefix}{folderName.Trim('/')}/";

        using var resp = await SendSignedAsync(HttpMethod.Put, key, payload: [], ct: ct);
        resp.EnsureSuccessStatusCode();

        return new CloudItem
        {
            Id = key,
            Name = folderName.Trim('/'),
            ParentId = parentFolderId,
            IsFolder = true,
            Size = 0,
            CreatedTime = DateTimeOffset.UtcNow,
            ModifiedTime = DateTimeOffset.UtcNow
        };
    }

    public async Task DeleteAsync(string fileId, CancellationToken ct = default)
    {
        string key = fileId.TrimStart('/');
        using var resp = await SendSignedAsync(HttpMethod.Delete, key, ct: ct);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<CloudItem> MoveOrRenameAsync(string fileId, string? newParentId, string? newName, CancellationToken ct = default)
    {
        string sourceKey = fileId.TrimStart('/');
        bool isFolder = sourceKey.EndsWith('/');
        string currentParent = GetParentPrefix(sourceKey);
        string currentName = sourceKey.TrimEnd('/').Split('/').Last();

        string targetParent = newParentId is not null ? NormalizePrefix(newParentId) : NormalizePrefix(currentParent);
        string targetName = newName ?? currentName;
        string targetKey = isFolder ? $"{targetParent}{targetName.Trim('/')}/" : $"{targetParent}{targetName}";

        if (!string.Equals(sourceKey, targetKey, StringComparison.Ordinal))
        {
            string copySource = $"/{_bucket}/{EncodeKeyPath(sourceKey)}";
            using var copyResp = await SendSignedAsync(
                HttpMethod.Put,
                targetKey,
                configureHeaders: req => req.Headers.TryAddWithoutValidation("x-amz-copy-source", copySource),
                ct: ct);
            copyResp.EnsureSuccessStatusCode();

            await DeleteAsync(sourceKey, ct);
        }

        return (await GetMetadataAsync(targetKey, ct)) ?? MapUploadedItem(targetKey, targetParent, 0);
    }

    public Task<string?> CreateShareLinkAsync(string fileId, CancellationToken ct = default)
    {
        string key = fileId.TrimStart('/');
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string dateStamp = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        string amzDate = now.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);
        string credentialScope = $"{dateStamp}/{_region}/s3/aws4_request";

        var endpointUri = new Uri($"{_endpointBase}/{_bucket}/{EncodeKeyPath(key)}");
        string hostHeader = endpointUri.IsDefaultPort ? endpointUri.Host : $"{endpointUri.Host}:{endpointUri.Port}";

        var query = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["X-Amz-Algorithm"] = "AWS4-HMAC-SHA256",
            ["X-Amz-Credential"] = $"{_accessKeyId}/{credentialScope}",
            ["X-Amz-Date"] = amzDate,
            ["X-Amz-Expires"] = "604800",
            ["X-Amz-SignedHeaders"] = "host"
        };
        string canonicalQuery = string.Join("&", query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        string canonicalRequest = $"GET\n{endpointUri.AbsolutePath}\n{canonicalQuery}\nhost:{hostHeader}\n\nhost\nUNSIGNED-PAYLOAD";
        string stringToSign = $"AWS4-HMAC-SHA256\n{amzDate}\n{credentialScope}\n{Sha256Hex(Encoding.UTF8.GetBytes(canonicalRequest))}";
        string signature = ComputeSigV4Signature(dateStamp, stringToSign);

        string presignedUrl = $"{endpointUri}?{canonicalQuery}&X-Amz-Signature={signature}";
        return Task.FromResult<string?>(presignedUrl);
    }

    private async Task<HttpResponseMessage> SendSignedAsync(
        HttpMethod method,
        string objectKey,
        string? queryString = null,
        byte[]? payload = null,
        Action<HttpRequestMessage>? configureHeaders = null,
        CancellationToken ct = default)
    {
        await EnsureSecretLoadedAsync();
        return await HttpRetryHelper.SendWithBackoffAsync(() =>
        {
            byte[] body = payload ?? [];
            string path = string.IsNullOrEmpty(objectKey)
                ? $"/{_bucket}"
                : $"/{_bucket}/{EncodeKeyPath(objectKey)}";

            var baseUri = new Uri($"{_endpointBase}{path}{(string.IsNullOrEmpty(queryString) ? "" : "?" + queryString)}");
            string hostHeader = baseUri.IsDefaultPort ? baseUri.Host : $"{baseUri.Host}:{baseUri.Port}";

            DateTimeOffset now = DateTimeOffset.UtcNow;
            string dateStamp = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            string amzDate = now.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);
            string payloadHash = Sha256Hex(body);
            string credentialScope = $"{dateStamp}/{_region}/s3/aws4_request";

            var req = new HttpRequestMessage(method, baseUri);
            if (payload is not null)
                req.Content = new ByteArrayContent(body);

            req.Headers.Host = hostHeader;
            req.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
            req.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);
            configureHeaders?.Invoke(req);

            string canonicalQuery = BuildCanonicalQueryString(queryString);
            var headersToSign = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["host"] = hostHeader
            };
            foreach (var h in req.Headers)
            {
                if (h.Key.StartsWith("x-amz-", StringComparison.OrdinalIgnoreCase))
                    headersToSign[h.Key.ToLowerInvariant()] = string.Join(",", h.Value).Trim();
            }

            string canonicalHeaders = string.Concat(headersToSign.Select(kv => $"{kv.Key}:{kv.Value}\n"));
            string signedHeaders = string.Join(";", headersToSign.Keys);

            string canonicalRequest = $"{method.Method}\n{baseUri.AbsolutePath}\n{canonicalQuery}\n{canonicalHeaders}\n{signedHeaders}\n{payloadHash}";
            string stringToSign = $"AWS4-HMAC-SHA256\n{amzDate}\n{credentialScope}\n{Sha256Hex(Encoding.UTF8.GetBytes(canonicalRequest))}";
            string signature = ComputeSigV4Signature(dateStamp, stringToSign);

            req.Headers.TryAddWithoutValidation(
                "Authorization",
                $"AWS4-HMAC-SHA256 Credential={_accessKeyId}/{credentialScope}, SignedHeaders={signedHeaders}, Signature={signature}");

            return _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        }, ct: ct);
    }

    private string ComputeSigV4Signature(string dateStamp, string stringToSign)
    {
        byte[] kSecret = Encoding.UTF8.GetBytes("AWS4" + _secretAccessKey);
        byte[] kDate = HmacSha256(kSecret, dateStamp);
        byte[] kRegion = HmacSha256(kDate, _region);
        byte[] kService = HmacSha256(kRegion, "s3");
        byte[] kSigning = HmacSha256(kService, "aws4_request");
        return Convert.ToHexString(HmacSha256(kSigning, stringToSign)).ToLowerInvariant();
    }

    private static byte[] HmacSha256(byte[] key, string data)
        => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));

    private static string Sha256Hex(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static string BuildCanonicalQueryString(string? query)
    {
        if (string.IsNullOrEmpty(query)) return string.Empty;
        var pairs = query.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p =>
            {
                int eq = p.IndexOf('=');
                string k = eq >= 0 ? Uri.UnescapeDataString(p[..eq]) : Uri.UnescapeDataString(p);
                string v = eq >= 0 ? Uri.UnescapeDataString(p[(eq + 1)..]) : string.Empty;
                return (Key: Uri.EscapeDataString(k), Val: Uri.EscapeDataString(v));
            })
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .ThenBy(p => p.Val, StringComparer.Ordinal);
        return string.Join("&", pairs.Select(p => $"{p.Key}={p.Val}"));
    }

    private static string EncodeKeyPath(string key)
        => string.Join("/", key.Split('/').Select(Uri.EscapeDataString));

    private static string NormalizePrefix(string folderId)
    {
        if (string.IsNullOrEmpty(folderId) || folderId == "root")
            return string.Empty;
        return folderId.TrimStart('/').TrimEnd('/') + "/";
    }

    private static string GetParentPrefix(string key)
    {
        string trimmed = key.TrimEnd('/');
        int idx = trimmed.LastIndexOf('/');
        return idx > 0 ? trimmed[..(idx + 1)] : "root";
    }

    private static CloudItem MapUploadedItem(string key, string parentId, long size)
    {
        string name = key.TrimEnd('/').Split('/').LastOrDefault() ?? "untitled";
        bool isEncrypted = SoraEncryptedContainerMath.IsEncryptedFileName(name);
        return new CloudItem
        {
            Id = key,
            Name = name,
            ParentId = string.IsNullOrEmpty(parentId) ? "root" : parentId,
            IsFolder = false,
            Size = size,
            IsEncrypted = isEncrypted,
            PlaintextSize = isEncrypted ? SoraEncryptedContainerMath.ComputePlaintextLength(size) : null,
            CreatedTime = DateTimeOffset.UtcNow,
            ModifiedTime = DateTimeOffset.UtcNow
        };
    }

    private static async Task<int> FillBufferAsync(Stream stream, byte[] buffer, int toRead, CancellationToken ct)
    {
        int read = 0;
        while (read < toRead)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(read, toRead - read), ct);
            if (n == 0) break;
            read += n;
        }
        return read;
    }

    private static async Task<byte[]> ReadExactOrLessAsync(Stream stream, int expectedLength, CancellationToken ct)
    {
        byte[] buf = new byte[Math.Max(0, expectedLength)];
        int read = await FillBufferAsync(stream, buf, buf.Length, ct);
        return read == buf.Length ? buf : buf[..read];
    }
}
