using System.Net;
using System.Net.Http;

namespace SoraDrive.CloudProviders;

/// <summary>
/// Central pool of pooled <see cref="SocketsHttpHandler"/> / <see cref="HttpClient"/>
/// instances keyed by origin (scheme + host + port) and optional profile.
///
/// Reusing handlers across all providers avoids socket exhaustion, enables HTTP/2
/// connection coalescing, and amortizes TLS handshake cost. Each pool entry owns
/// its handler's lifetime; <see cref="Dispose"/> releases all handlers and clients.
///
/// Default handler settings (per entry):
///   - HTTP/2 enabled
///   - PooledConnectionLifetime = 5 minutes
///   - PooledConnectionIdleTimeout = 2 minutes
///   - MaxConnectionsPerServer = 16
///   - EnableMultipleHttp2Connections = true
///   - Automatic GZip/Deflate decompression
///   - 10 minute request timeout
/// </summary>
public sealed class HttpConnectionPool : IDisposable
{
    private sealed class PooledEntry
    {
        public readonly SocketsHttpHandler Handler;
        public readonly HttpClient Client;
        public readonly Uri Origin;
        public DateTimeOffset LastAccessedUtc;

        public PooledEntry(Uri origin)
        {
            Origin = origin;
            Handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
                MaxConnectionsPerServer = 16,
                EnableMultipleHttp2Connections = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            Client = new HttpClient(Handler)
            {
                Timeout = TimeSpan.FromMinutes(10)
            };
            LastAccessedUtc = DateTimeOffset.UtcNow;
        }
    }

    /// <summary>Shared process-wide pool. Use <see cref="Shared"/> unless a test
    /// requires an isolated pool instance.</summary>
    public static readonly HttpConnectionPool Shared = new();

    private readonly object _lock = new();
    private readonly Dictionary<string, PooledEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    private static string KeyFor(Uri origin, string? profile)
    {
        string host = origin.DnsSafeHost.ToLowerInvariant();
        int port = origin.Port;
        string scheme = origin.Scheme.ToLowerInvariant();
        string suffix = string.IsNullOrWhiteSpace(profile) ? string.Empty : "|" + profile;
        return $"{scheme}://{host}:{port}{suffix}";
    }

    /// <summary>
    /// Get or create a pooled <see cref="HttpClient"/> for the given origin.
    /// The origin URI's scheme, host, and port are used as the pool key.
    /// </summary>
    public HttpClient GetClient(Uri origin, string? profile = null)
    {
        if (origin is null) throw new ArgumentNullException(nameof(origin));
        lock (_lock)
        {
            ThrowIfDisposed();
            string key = KeyFor(origin, profile);
            if (!_entries.TryGetValue(key, out var entry))
            {
                entry = new PooledEntry(origin);
                _entries[key] = entry;
            }
            entry.LastAccessedUtc = DateTimeOffset.UtcNow;
            return entry.Client;
        }
    }

    /// <summary>
    /// Prewarm <paramref name="connectionCount"/> HTTP/2 connections to the given
    /// origin by issuing lightweight GET requests. Returns when all prewarm
    /// requests complete (success or failure — failures are swallowed).
    /// </summary>
    public async Task PrewarmAsync(
        Uri origin,
        int connectionCount = 4,
        string? profile = null,
        CancellationToken ct = default)
    {
        if (origin is null) throw new ArgumentNullException(nameof(origin));
        if (connectionCount < 1) connectionCount = 1;

        var client = GetClient(origin, profile);
        var tasks = new Task[connectionCount];
        for (int i = 0; i < connectionCount; i++)
        {
            tasks[i] = PrewarmOneAsync(client, origin, ct);
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static async Task PrewarmOneAsync(HttpClient client, Uri origin, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, origin);
            req.Headers.ConnectionClose = false;
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            resp.Dispose();
        }
        catch
        {
            // Prewarm is best-effort; swallow all failures.
        }
    }

    /// <summary>Returns the number of pooled entries currently tracked.</summary>
    public int Count
    {
        get
        {
            lock (_lock) { return _entries.Count; }
        }
    }

    /// <summary>Dispose all pooled handlers and clients.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var entry in _entries.Values)
            {
                try { entry.Client.Dispose(); } catch { /* best effort */ }
                try { entry.Handler.Dispose(); } catch { /* best effort */ }
            }
            _entries.Clear();
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(HttpConnectionPool));
    }
}
