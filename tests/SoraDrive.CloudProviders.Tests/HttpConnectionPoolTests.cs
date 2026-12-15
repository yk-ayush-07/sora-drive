using System.Net;
using System.Net.Http;
using SoraDrive.CloudProviders;
using Xunit;

namespace SoraDrive.CloudProviders.Tests;

public sealed class HttpConnectionPoolTests
{
    [Fact]
    public void GetClient_ReturnsSameClientForSameOrigin()
    {
        using var pool = new HttpConnectionPool();
        var origin = new Uri("https://example.com");

        var client1 = pool.GetClient(origin);
        var client2 = pool.GetClient(origin);

        Assert.Same(client1, client2);
    }

    [Fact]
    public void GetClient_ReturnsDifferentClientsForDifferentOrigins()
    {
        using var pool = new HttpConnectionPool();
        var clientA = pool.GetClient(new Uri("https://a.example.com"));
        var clientB = pool.GetClient(new Uri("https://b.example.com"));

        Assert.NotSame(clientA, clientB);
    }

    [Fact]
    public void GetClient_ProfileIsPartOfKey()
    {
        using var pool = new HttpConnectionPool();
        var origin = new Uri("https://example.com");

        var clientDefault = pool.GetClient(origin);
        var clientProfile = pool.GetClient(origin, "profile-1");

        Assert.NotSame(clientDefault, clientProfile);
        // Same profile re-uses.
        Assert.Same(pool.GetClient(origin, "profile-1"), clientProfile);
    }

    [Fact]
    public void GetClient_DefaultPortIsPartOfKey()
    {
        using var pool = new HttpConnectionPool();
        // https://example.com (default port 443) and https://example.com:443 should be same origin.
        var client1 = pool.GetClient(new Uri("https://example.com"));
        var client2 = pool.GetClient(new Uri("https://example.com:443"));
        Assert.Same(client1, client2);

        var client3 = pool.GetClient(new Uri("https://example.com:8443"));
        Assert.NotSame(client1, client3);
    }

    [Fact]
    public async Task PrewarmAsync_DoesNotThrow_OnUnreachableOrigin()
    {
        using var pool = new HttpConnectionPool();
        // Unreachable host — prewarm must swallow failures and complete.
        await pool.PrewarmAsync(new Uri("http://10.255.255.1"), connectionCount: 3, ct: CancellationToken.None);
        Assert.True(true);
    }

    [Fact]
    public void Client_HasExpectedDefaults()
    {
        using var pool = new HttpConnectionPool();
        var client = pool.GetClient(new Uri("https://example.com"));

        Assert.Equal(TimeSpan.FromMinutes(10), client.Timeout);
        // HTTP/2 is negotiated via SocketsHttpHandler; the client is usable.
        Assert.NotNull(client);
    }

    [Fact]
    public void Count_ReflectsPooledEntries()
    {
        using var pool = new HttpConnectionPool();
        Assert.Equal(0, pool.Count);
        _ = pool.GetClient(new Uri("https://a.example.com"));
        _ = pool.GetClient(new Uri("https://b.example.com"));
        Assert.Equal(2, pool.Count);
    }

    [Fact]
    public void Shared_IsSingleton()
    {
        Assert.Same(HttpConnectionPool.Shared, HttpConnectionPool.Shared);
    }
}
