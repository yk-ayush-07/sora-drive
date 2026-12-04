using System.Net;

namespace SoraDrive.CloudProviders;

/// <summary>
/// Shared HTTP retry helper honoring Retry-After headers on 429 TooManyRequests
/// and applying jittered exponential backoff for transient 5xx responses.
/// </summary>
public static class HttpRetryHelper
{
    /// <summary>
    /// Creates a pooled HTTP/2-capable HttpClient for persistent cloud connections.
    /// </summary>
    public static HttpClient CreatePooledClient(TimeSpan? timeout = null)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 16,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            EnableMultipleHttp2Connections = true
        };
        return new HttpClient(handler)
        {
            Timeout = timeout ?? TimeSpan.FromMinutes(10)
        };
    }

    public static async Task<HttpResponseMessage> SendWithBackoffAsync(
        Func<Task<HttpResponseMessage>> sendOnce,
        int maxRetries = 3,
        CancellationToken ct = default)
    {
        for (int attempt = 0; ; attempt++)
        {
            HttpResponseMessage resp = await sendOnce();
            if (!IsTransientStatus(resp.StatusCode) || attempt >= maxRetries)
                return resp;

            TimeSpan delay = ComputeRetryDelay(resp, attempt);
            resp.Dispose();
            await Task.Delay(delay, ct);
        }
    }

    public static bool IsTransientStatus(HttpStatusCode statusCode)
        => statusCode == HttpStatusCode.TooManyRequests
           || statusCode == HttpStatusCode.InternalServerError
           || statusCode == HttpStatusCode.BadGateway
           || statusCode == HttpStatusCode.ServiceUnavailable
           || statusCode == HttpStatusCode.GatewayTimeout;

    public static TimeSpan ComputeRetryDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter is not null)
        {
            if (retryAfter.Delta is { } delta && delta > TimeSpan.Zero)
                return delta > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : delta;

            if (retryAfter.Date is { } date)
            {
                TimeSpan until = date - DateTimeOffset.UtcNow;
                if (until > TimeSpan.Zero)
                    return until > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : until;
            }
        }

        double baseSeconds = Math.Pow(2, attempt);
        int jitterMs = Random.Shared.Next(100, 450);
        return TimeSpan.FromSeconds(baseSeconds) + TimeSpan.FromMilliseconds(jitterMs);
    }
}
