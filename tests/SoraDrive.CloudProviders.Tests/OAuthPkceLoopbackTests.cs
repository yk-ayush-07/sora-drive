using System.Net;
using System.Text;
using System.Text.Json;
using SoraDrive.CloudProviders.GoogleDrive;
using SoraDrive.CloudProviders.OAuth;
using SoraDrive.Core.Models;

namespace SoraDrive.CloudProviders.Tests;

public sealed class OAuthPkceLoopbackTests
{
    [Fact]
    public async Task GetValidAccessTokenAsync_ConcurrentExpiredCalls_RefreshesSingleFlight()
    {
        int refreshCount = 0;
        var handler = new DelayedHandler(async _ =>
        {
            Interlocked.Increment(ref refreshCount);
            await Task.Delay(60);
            string json = JsonSerializer.Serialize(new
            {
                access_token = "fresh-access-token",
                expires_in = 3600,
                token_type = "Bearer"
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        var tokenStore = new ThreadSafeMemoryTokenStore(new OAuthTokenSet
        {
            AccessToken = "stale-token",
            RefreshToken = "refresh-xyz",
            ExpiresInSeconds = 10,
            ObtainedAtUtc = DateTimeOffset.UtcNow.AddHours(-2)
        });

        using var client = new HttpClient(handler);
        string accountId = $"single-flight-{Guid.NewGuid():N}";

        Task<string>[] callers = Enumerable.Range(0, 10)
            .Select(_ => OAuthPkceLoopback.GetValidAccessTokenAsync(
                client,
                tokenStore,
                accountId,
                "client-id",
                "client-secret",
                "https://oauth2.example.com/token",
                CancellationToken.None))
            .ToArray();

        string[] tokens = await Task.WhenAll(callers);

        Assert.Equal(1, refreshCount);
        Assert.All(tokens, t => Assert.Equal("fresh-access-token", t));
    }

    [Fact]
    public async Task GetValidAccessTokenAsync_InvalidGrant_ThrowsCloudReauthRequiredException()
    {
        var handler = new DelayedHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"error":"invalid_grant","error_description":"Token has been expired or revoked."}""", Encoding.UTF8, "application/json")
        }));

        var tokenStore = new ThreadSafeMemoryTokenStore(new OAuthTokenSet
        {
            AccessToken = "expired-token",
            RefreshToken = "revoked-refresh",
            ExpiresInSeconds = 10,
            ObtainedAtUtc = DateTimeOffset.UtcNow.AddDays(-10)
        });

        using var client = new HttpClient(handler);
        string accountId = $"revoked-{Guid.NewGuid():N}";

        var ex = await Assert.ThrowsAsync<CloudReauthRequiredException>(() =>
            OAuthPkceLoopback.GetValidAccessTokenAsync(
                client,
                tokenStore,
                accountId,
                "client-id",
                null,
                "https://oauth2.example.com/token",
                CancellationToken.None));

        Assert.Equal(accountId, ex.AccountId);
    }

    private sealed class ThreadSafeMemoryTokenStore(OAuthTokenSet seed) : ITokenStore
    {
        private readonly object _sync = new();
        private OAuthTokenSet? _token = seed;

        public Task<OAuthTokenSet?> LoadAsync(string accountId, CancellationToken ct = default)
        {
            lock (_sync)
                return Task.FromResult(_token);
        }

        public Task SaveAsync(string accountId, OAuthTokenSet tokens, CancellationToken ct = default)
        {
            lock (_sync)
                _token = tokens;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string accountId, CancellationToken ct = default)
        {
            lock (_sync)
                _token = null;
            return Task.CompletedTask;
        }
    }

    private sealed class DelayedHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request);
    }
}
