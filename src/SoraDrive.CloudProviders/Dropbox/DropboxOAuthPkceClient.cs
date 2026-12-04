using SoraDrive.CloudProviders.GoogleDrive;
using SoraDrive.CloudProviders.OAuth;

namespace SoraDrive.CloudProviders.Dropbox;

/// <summary>
/// Dropbox OAuth 2.0 Authorization Code flow with PKCE and offline refresh tokens.
/// </summary>
public sealed class DropboxOAuthPkceClient
{
    private const string AuthEndpoint = "https://www.dropbox.com/oauth2/authorize";
    private const string TokenEndpoint = "https://api.dropboxapi.com/oauth2/token";

    private readonly HttpClient _httpClient;
    private readonly ITokenStore _tokenStore;

    public DropboxOAuthPkceClient(HttpClient httpClient, ITokenStore tokenStore)
    {
        _httpClient = httpClient;
        _tokenStore = tokenStore;
    }

    public Task<OAuthTokenSet> AuthorizeInteractiveAsync(
        string accountId,
        string appKey,
        string? appSecret = null,
        CancellationToken ct = default)
        => OAuthPkceLoopback.ExecuteInteractivePkceAsync(
            _httpClient,
            _tokenStore,
            accountId,
            appKey,
            appSecret,
            AuthEndpoint,
            TokenEndpoint,
            "Dropbox",
            new Dictionary<string, string>
            {
                ["token_access_type"] = "offline"
            },
            ct);

    public Task<string> GetValidAccessTokenAsync(
        string accountId,
        string appKey,
        string? appSecret = null,
        CancellationToken ct = default)
        => OAuthPkceLoopback.GetValidAccessTokenAsync(
            _httpClient,
            _tokenStore,
            accountId,
            appKey,
            appSecret,
            TokenEndpoint,
            ct);
}
