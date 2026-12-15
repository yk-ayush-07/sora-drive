using System.Threading;
using SoraDrive.Core.Models;

namespace SoraDrive.Core.Services;

/// <summary>
/// Async token-bucket rate limiter for cloud upload/download bandwidth.
///
/// Each direction (upload/download) maintains an independent token bucket.
/// Tokens accrue at the configured rate (bytes per second). Sending N bytes
/// consumes N tokens; when tokens are exhausted the caller awaits until enough
/// tokens have refilled. A bandwidth of 0 means unlimited (zero artificial delay).
///
/// Priority semantics:
///   <see cref="BandwidthPriority.Foreground"/> operations bypass the token bucket
///   entirely (user-initiated actions are never artificially delayed).
///   <see cref="BandwidthPriority.Normal"/> and <see cref="BandwidthPriority.Background"/>
///   operations are throttled by the token bucket.
///
/// All rate updates and throttle decisions are thread-safe and respect
/// <see cref="CancellationToken"/>.
/// </summary>
public sealed class BandwidthLimiter : IDisposable
{
    private sealed class TokenBucket
    {
        private double _tokens;
        private double _tokensPerSecond;
        private double _capacity;
        private DateTimeOffset _lastRefillUtc = DateTimeOffset.UtcNow;

        public TokenBucket(double maxBytesPerSecond)
        {
            // Allow a 2-second burst above the sustained rate.
            _capacity = Math.Max(maxBytesPerSecond, 1.0) * 2.0;
            _tokens = _capacity;
            _tokensPerSecond = maxBytesPerSecond;
        }

        public void SetRate(double maxBytesPerSecond)
        {
            _tokensPerSecond = maxBytesPerSecond;
            _capacity = Math.Max(maxBytesPerSecond, 1.0) * 2.0;
            if (_tokens > _capacity) _tokens = _capacity;
        }

        private void Refill()
        {
            var now = DateTimeOffset.UtcNow;
            double elapsedSec = (now - _lastRefillUtc).TotalSeconds;
            if (elapsedSec <= 0) return;
            _lastRefillUtc = now;
            _tokens = Math.Min(_capacity, _tokens + elapsedSec * _tokensPerSecond);
        }

        /// <summary>Returns the number of whole bytes that can be sent immediately.</summary>
        public long AvailableBytes()
        {
            Refill();
            return (long)Math.Clamp(_tokens, 0, _capacity);
        }

        /// <summary>
        /// Attempts to consume <paramref name="bytes"/> tokens synchronously.
        /// Returns true if consumed; false if insufficient tokens (caller should wait).
        /// </summary>
        public bool TryConsume(long bytes)
        {
            if (bytes <= 0) return true;
            Refill();
            if (_tokens >= bytes)
            {
                _tokens -= bytes;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Returns how long to wait (approximately) until <paramref name="bytes"/>
        /// tokens are available. Zero if available now.
        /// </summary>
        public TimeSpan WaitTimeFor(long bytes)
        {
            if (bytes <= 0) return TimeSpan.Zero;
            Refill();
            double deficit = bytes - _tokens;
            if (deficit <= 0) return TimeSpan.Zero;
            double seconds = deficit / Math.Max(_tokensPerSecond, 1e-6);
            return TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 300));
        }
    }

    private readonly TokenBucket _uploadBucket = new(0);
    private readonly TokenBucket _downloadBucket = new(0);
    private readonly object _rateLock = new();

    /// <summary>Upload rate limit in Kbps (0 = unlimited).</summary>
    public long MaxUploadBandwidthKbps { get; private set; }

    /// <summary>Download rate limit in Kbps (0 = unlimited).</summary>
    public long MaxDownloadBandwidthKbps { get; private set; }

    public BandwidthLimiter(long maxUploadBandwidthKbps = 0, long maxDownloadBandwidthKbps = 0)
    {
        UpdateRates(maxUploadBandwidthKbps, maxDownloadBandwidthKbps);
    }

    /// <summary>
    /// Dynamically update both rate limits. Safe to call from config change handlers.
    /// Zero means unlimited for that direction.
    /// </summary>
    public void UpdateRates(long maxUploadBandwidthKbps, long maxDownloadBandwidthKbps)
    {
        lock (_rateLock)
        {
            MaxUploadBandwidthKbps = maxUploadBandwidthKbps;
            MaxDownloadBandwidthKbps = maxDownloadBandwidthKbps;
            double uploadBps = maxUploadBandwidthKbps > 0
                ? maxUploadBandwidthKbps * 1000.0 / 8.0
                : 0;
            double downloadBps = maxDownloadBandwidthKbps > 0
                ? maxDownloadBandwidthKbps * 1000.0 / 8.0
                : 0;
            _uploadBucket.SetRate(uploadBps);
            _downloadBucket.SetRate(downloadBps);
        }
    }

    /// <summary>
    /// Throttle an upload of <paramref name="bytes"/> bytes. Foreground priority
    /// bypasses the bucket entirely. Returns a completed task when unlimited or
    /// when enough tokens are available; otherwise awaits until tokens refill.
    /// </summary>
    public async Task ThrottleUploadAsync(
        long bytes,
        BandwidthPriority priority = BandwidthPriority.Normal,
        CancellationToken ct = default)
    {
        if (bytes <= 0) return;

        // Foreground (user-initiated) operations bypass the token bucket.
        if (priority == BandwidthPriority.Foreground) return;

        double uploadBps;
        lock (_rateLock) { uploadBps = MaxUploadBandwidthKbps > 0 ? MaxUploadBandwidthKbps * 1000.0 / 8.0 : 0; }
        if (uploadBps <= 0) return; // unlimited

        while (!ct.IsCancellationRequested)
        {
            if (_uploadBucket.TryConsume(bytes)) return;
            TimeSpan wait = _uploadBucket.WaitTimeFor(bytes);
            if (wait == TimeSpan.Zero) continue;
            try
            {
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Throttle a download of <paramref name="bytes"/> bytes. Foreground priority
    /// bypasses the bucket entirely.
    /// </summary>
    public async Task ThrottleDownloadAsync(
        long bytes,
        BandwidthPriority priority = BandwidthPriority.Normal,
        CancellationToken ct = default)
    {
        if (bytes <= 0) return;

        if (priority == BandwidthPriority.Foreground) return;

        double downloadBps;
        lock (_rateLock) { downloadBps = MaxDownloadBandwidthKbps > 0 ? MaxDownloadBandwidthKbps * 1000.0 / 8.0 : 0; }
        if (downloadBps <= 0) return; // unlimited

        while (!ct.IsCancellationRequested)
        {
            if (_downloadBucket.TryConsume(bytes)) return;
            TimeSpan wait = _downloadBucket.WaitTimeFor(bytes);
            if (wait == TimeSpan.Zero) continue;
            try
            {
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }
}
