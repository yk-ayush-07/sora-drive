using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SoraDrive.CloudProviders.OAuth;

namespace SoraDrive.CloudProviders.GoogleDrive;

public sealed record OAuthTokenSet
{
    [JsonPropertyName("access_token")]
    public required string AccessToken { get; set; }

    [JsonPropertyName("refresh_token")]
    public string? RefreshToken { get; set; }

    [JsonPropertyName("expires_in")]
    public int ExpiresInSeconds { get; set; }

    [JsonPropertyName("token_type")]
    public string? TokenType { get; set; }

    public DateTimeOffset ObtainedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public bool IsExpired => DateTimeOffset.UtcNow >= ObtainedAtUtc.AddSeconds(Math.Max(0, ExpiresInSeconds - 60));
}

public interface ITokenStore
{
    Task<OAuthTokenSet?> LoadAsync(string accountId, CancellationToken ct = default);
    Task SaveAsync(string accountId, OAuthTokenSet tokens, CancellationToken ct = default);
    Task DeleteAsync(string accountId, CancellationToken ct = default);
}

public sealed class FileTokenStore : ITokenStore
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> PathLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly string _rootDir;

    public FileTokenStore(string? rootDir = null)
    {
        _rootDir = rootDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SoraDrive",
            "Tokens");
    }

    public async Task<OAuthTokenSet?> LoadAsync(string accountId, CancellationToken ct = default)
    {
        string path = GetPath(accountId);
        var gate = GetLock(path);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path)) return null;
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
            byte[] raw = new byte[(int)fs.Length];
            await fs.ReadExactlyAsync(raw, ct).ConfigureAwait(false);
            byte[] jsonBytes = TryUnprotect(raw) ?? raw;
            return await JsonSerializer.DeserializeAsync<OAuthTokenSet>(
                new MemoryStream(jsonBytes), cancellationToken: ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task SaveAsync(string accountId, OAuthTokenSet tokens, CancellationToken ct = default)
    {
        string path = GetPath(accountId);
        var gate = GetLock(path);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_rootDir);
            using var ms = new MemoryStream();
            await JsonSerializer.SerializeAsync(ms, tokens, cancellationToken: ct).ConfigureAwait(false);
            byte[] jsonBytes = ms.ToArray();

            // Protect at rest with Windows DPAPI (CurrentUser) when available, with
            // transparent legacy plaintext migration on load.
            byte[] toWrite = OperatingSystem.IsWindows()
                ? ProtectedData.Protect(jsonBytes, null, DataProtectionScope.CurrentUser)
                : jsonBytes;

            string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                await using (var fs = File.Create(tmp))
                {
                    await fs.WriteAsync(toWrite, ct).ConfigureAwait(false);
                }
                File.Move(tmp, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmp))
                {
                    try { File.Delete(tmp); }
                    catch { }
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task DeleteAsync(string accountId, CancellationToken ct = default)
    {
        string path = GetPath(accountId);
        var gate = GetLock(path);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        finally
        {
            gate.Release();
        }
    }

    private string GetPath(string accountId)
    {
        string safe = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(accountId)))[..16];
        return Path.Combine(_rootDir, $"{safe}.json");
    }

    /// <summary>
    /// Attempts to DPAPI-unprotect a token payload. Returns null when the payload is
    /// legacy plaintext (not DPAPI-protected) so callers can deserialize it directly.
    /// </summary>
    private static byte[]? TryUnprotect(byte[] payload)
    {
        if (!OperatingSystem.IsWindows() || payload.Length == 0) return null;
        try
        {
            return ProtectedData.Unprotect(payload, null, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException)
        {
            // Not a DPAPI blob (legacy plaintext token). Return null so the caller
            // deserializes the raw bytes directly — transparent legacy migration.
            return null;
        }
    }

    private static SemaphoreSlim GetLock(string path)
        => PathLocks.GetOrAdd(Path.GetFullPath(path), _ => new SemaphoreSlim(1, 1));
}

/// <summary>
/// Google OAuth 2.0 Authorization Code flow with PKCE and local loopback redirect.
/// </summary>
public sealed class GoogleOAuthPkceClient
{
    private const string AuthEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    private const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    private const string DefaultScopes = "https://www.googleapis.com/auth/drive openid email";

    private readonly HttpClient _httpClient;
    private readonly ITokenStore _tokenStore;

    public GoogleOAuthPkceClient(HttpClient httpClient, ITokenStore tokenStore)
    {
        _httpClient = httpClient;
        _tokenStore = tokenStore;
    }

    public Task<OAuthTokenSet> AuthorizeInteractiveAsync(
        string accountId,
        string clientId,
        string? clientSecret = null,
        string scopes = DefaultScopes,
        CancellationToken ct = default)
        => OAuthPkceLoopback.ExecuteInteractivePkceAsync(
            _httpClient,
            _tokenStore,
            accountId,
            clientId,
            clientSecret,
            AuthEndpoint,
            TokenEndpoint,
            "Google Drive",
            new Dictionary<string, string>
            {
                ["scope"] = scopes,
                ["access_type"] = "offline",
                ["prompt"] = "consent"
            },
            ct);

    public Task<string> GetValidAccessTokenAsync(
        string accountId,
        string clientId,
        string? clientSecret = null,
        CancellationToken ct = default)
        => OAuthPkceLoopback.GetValidAccessTokenAsync(
            _httpClient,
            _tokenStore,
            accountId,
            clientId,
            clientSecret,
            TokenEndpoint,
            ct);
}
