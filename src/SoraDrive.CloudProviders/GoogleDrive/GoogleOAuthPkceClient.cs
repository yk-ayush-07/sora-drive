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
            return await JsonSerializer.DeserializeAsync<OAuthTokenSet>(fs, cancellationToken: ct).ConfigureAwait(false);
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
            string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                await using (var fs = File.Create(tmp))
                {
                    await JsonSerializer.SerializeAsync(fs, tokens, cancellationToken: ct).ConfigureAwait(false);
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
