using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SoraDrive.CloudProviders.GoogleDrive;

namespace SoraDrive.CloudProviders.OAuth;

/// <summary>
/// Shared OAuth 2.0 Authorization Code + PKCE loopback listener and token-refresh helper
/// used by both Google Drive and Dropbox providers.
/// </summary>
internal static class OAuthPkceLoopback
{
    public static async Task<OAuthTokenSet> ExecuteInteractivePkceAsync(
        HttpClient httpClient,
        ITokenStore tokenStore,
        string accountId,
        string clientId,
        string? clientSecret,
        string authEndpoint,
        string tokenEndpoint,
        string providerDisplayName,
        IReadOnlyDictionary<string, string> extraAuthParams,
        CancellationToken ct)
    {
        int port = GetAvailableLoopbackPort();
        string redirectUri = $"http://127.0.0.1:{port}/callback/";

        string codeVerifier = Base64UrlEncode(RandomNumberGenerator.GetBytes(48));
        string codeChallenge = Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));
        string state = Base64UrlEncode(RandomNumberGenerator.GetBytes(16));

        var queryPairs = new List<string>
        {
            $"client_id={Uri.EscapeDataString(clientId)}",
            $"redirect_uri={Uri.EscapeDataString(redirectUri)}",
            "response_type=code",
            $"code_challenge={Uri.EscapeDataString(codeChallenge)}",
            "code_challenge_method=S256",
            $"state={Uri.EscapeDataString(state)}"
        };
        foreach (var (k, v) in extraAuthParams)
            queryPairs.Add($"{Uri.EscapeDataString(k)}={Uri.EscapeDataString(v)}");

        string authUrl = $"{authEndpoint}?{string.Join("&", queryPairs)}";

        using var listener = new HttpListener();
        listener.Prefixes.Add(redirectUri);
        listener.Start();

        Process.Start(new ProcessStartInfo(authUrl) { UseShellExecute = true });

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(3));

        var contextTask = listener.GetContextAsync();
        using var reg = timeoutCts.Token.Register(() => listener.Stop());
        HttpListenerContext context;
        try
        {
            context = await contextTask;
        }
        catch (Exception) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out waiting for {providerDisplayName} authorization in your browser.");
        }

        string? code = context.Request.QueryString["code"];
        string? returnedState = context.Request.QueryString["state"];
        string? error = context.Request.QueryString["error"];

        string html = string.IsNullOrEmpty(error)
            ? $"<html><body style='font-family:sans-serif;text-align:center;padding:48px'><h2>{WebUtility.HtmlEncode(providerDisplayName)} connected!</h2><p>You can close this tab and return to Sora Drive.</p></body></html>"
            : $"<html><body style='font-family:sans-serif;text-align:center;padding:48px'><h2>Authorization failed</h2><p>{WebUtility.HtmlEncode(error)}</p></body></html>";

        byte[] htmlBytes = Encoding.UTF8.GetBytes(html);
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.ContentLength64 = htmlBytes.Length;
        await context.Response.OutputStream.WriteAsync(htmlBytes, ct);
        context.Response.OutputStream.Close();

        if (!string.IsNullOrEmpty(error))
            throw new InvalidOperationException($"{providerDisplayName} OAuth error: {error}");
        if (returnedState != state || string.IsNullOrEmpty(code))
            throw new InvalidOperationException("OAuth state mismatch or missing authorization code.");

        var form = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["code"] = code,
            ["code_verifier"] = codeVerifier,
            ["grant_type"] = "authorization_code",
            ["redirect_uri"] = redirectUri
        };
        if (!string.IsNullOrWhiteSpace(clientSecret))
            form["client_secret"] = clientSecret;

        using var response = await httpClient.PostAsync(tokenEndpoint, new FormUrlEncodedContent(form), ct);
        string body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Token exchange failed ({response.StatusCode}): {body}");

        var tokenSet = JsonSerializer.Deserialize<OAuthTokenSet>(body)
                       ?? throw new InvalidDataException("Empty OAuth token response.");
        tokenSet.ObtainedAtUtc = DateTimeOffset.UtcNow;

        await tokenStore.SaveAsync(accountId, tokenSet, ct);
        return tokenSet;
    }

    public static async Task<string> GetValidAccessTokenAsync(
        HttpClient httpClient,
        ITokenStore tokenStore,
        string accountId,
        string clientId,
        string? clientSecret,
        string tokenEndpoint,
        CancellationToken ct)
    {
        var existing = await tokenStore.LoadAsync(accountId, ct)
                       ?? throw new InvalidOperationException($"Account '{accountId}' is not authenticated.");

        if (!existing.IsExpired)
            return existing.AccessToken;

        if (string.IsNullOrEmpty(existing.RefreshToken))
            throw new InvalidOperationException("Access token expired and no refresh token is available. Re-authenticate.");

        var form = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = existing.RefreshToken
        };
        if (!string.IsNullOrWhiteSpace(clientSecret))
            form["client_secret"] = clientSecret;

        using var response = await httpClient.PostAsync(tokenEndpoint, new FormUrlEncodedContent(form), ct);
        string body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Token refresh failed ({response.StatusCode}): {body}");

        var refreshed = JsonSerializer.Deserialize<OAuthTokenSet>(body)
                        ?? throw new InvalidDataException("Empty OAuth refresh response.");
        refreshed.RefreshToken ??= existing.RefreshToken;
        refreshed.ObtainedAtUtc = DateTimeOffset.UtcNow;

        await tokenStore.SaveAsync(accountId, refreshed, ct);
        return refreshed.AccessToken;
    }

    private static int GetAvailableLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
