using SoraDrive.CloudProviders.GoogleDrive;
using SoraDrive.CloudProviders.OAuth;

namespace SoraDrive.CloudProviders.OneDrive;

/// <summary>
/// Microsoft Identity Platform OAuth 2.0 Authorization Code + PKCE helper for OneDrive (Microsoft Graph).
/// </summary>
public sealed class OneDriveOAuthPkceClient
{
    private const string AuthEndpoint = "https://login.microsoftonline.com/common/oauth2/v2.0/authorize";
    private const string TokenEndpoint = "https://login.microsoftonline.com/common/oauth2/v2.0/token";

    private readonly HttpClient _httpClient;
    private readonly ITokenStore _tokenStore;

    public OneDriveOAuthPkceClient(HttpClient httpClient, ITokenStore tokenStore)
    {
        _httpClient = httpClient;
        _tokenStore = tokenStore;
    }

    public Task<OAuthTokenSet> AuthorizeInteractiveAsync(
        string accountId,
        string clientId,
        string? clientSecret = null,
        CancellationToken ct = default)
        => OAuthPkceLoopback.ExecuteInteractivePkceAsync(
            _httpClient,
            _tokenStore,
            accountId,
            clientId,
            clientSecret,
            AuthEndpoint,
            TokenEndpoint,
            "OneDrive",
            new Dictionary<string, string>
            {
                ["scope"] = "Files.ReadWrite offline_access User.Read",
                ["prompt"] = "select_account"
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
