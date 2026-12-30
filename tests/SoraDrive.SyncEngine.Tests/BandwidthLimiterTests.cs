using System.Diagnostics;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;
using Xunit;

namespace SoraDrive.SyncEngine.Tests;

public sealed class BandwidthLimiterTests
{
    [Fact]
    public async Task Zero_Kbps_IsUnlimited_ZeroArtificialDelay()
    {
        var limiter = new BandwidthLimiter(0, 0);
        var sw = Stopwatch.StartNew();
        await limiter.ThrottleUploadAsync(10_000_000, BandwidthPriority.Normal);
        sw.Stop();
        // Unlimited: no artificial throttling delay (well under 1 ms).
        Assert.True(sw.ElapsedMilliseconds < 5);
        Assert.Equal(0, limiter.MaxUploadBandwidthKbps);
        Assert.Equal(0, limiter.MaxDownloadBandwidthKbps);
    }

    [Fact]
    public async Task Upload_Enforces_KbpsCeiling()
    {
        // 1000 Kbps = 125,000 bytes/sec. Sending 250,000 bytes should take ~2 seconds.
        var limiter = new BandwidthLimiter(1000, 0);
        var sw = Stopwatch.StartNew();
        await limiter.ThrottleUploadAsync(250_000, BandwidthPriority.Normal);
        sw.Stop();

        // Allow tolerance for scheduling/refill granularity.
        Assert.True(sw.ElapsedMilliseconds >= 1500, $"Expected >= 1500 ms, got {sw.ElapsedMilliseconds} ms");
        Assert.True(sw.ElapsedMilliseconds <= 4000, $"Expected <= 4000 ms, got {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Download_Enforces_KbpsCeiling()
    {
        var limiter = new BandwidthLimiter(0, 1000);
        var sw = Stopwatch.StartNew();
        await limiter.ThrottleDownloadAsync(250_000, BandwidthPriority.Normal);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds >= 1500, $"Expected >= 1500 ms, got {sw.ElapsedMilliseconds} ms");
        Assert.True(sw.ElapsedMilliseconds <= 4000, $"Expected <= 4000 ms, got {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Foreground_Priority_Bypasses_Throttle()
    {
        var limiter = new BandwidthLimiter(1000, 0);
        var sw = Stopwatch.StartNew();
        await limiter.ThrottleUploadAsync(1_000_000, BandwidthPriority.Foreground);
        sw.Stop();

        // Foreground bypasses entirely: zero delay even for a large payload.
        Assert.True(sw.ElapsedMilliseconds < 100, $"Expected < 100 ms, got {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Small_Payload_AvailableImmediately_NoDelay()
    {
        var limiter = new BandwidthLimiter(1000, 0);
        var sw = Stopwatch.StartNew();
        await limiter.ThrottleUploadAsync(100, BandwidthPriority.Normal);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 100, $"Expected < 100 ms, got {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void UpdateRates_ChangesLimit_Dynamically()
    {
        var limiter = new BandwidthLimiter(1000, 0);
        Assert.Equal(1000, limiter.MaxUploadBandwidthKbps);

        limiter.UpdateRates(500, 0);
        Assert.Equal(500, limiter.MaxUploadBandwidthKbps);

        limiter.UpdateRates(0, 2000);
        Assert.Equal(0, limiter.MaxUploadBandwidthKbps);
        Assert.Equal(2000, limiter.MaxDownloadBandwidthKbps);
    }

    [Fact]
    public async Task CancellationToken_StopsThrottling()
    {
        var limiter = new BandwidthLimiter(1000, 0);
        using var cts = new CancellationTokenSource();

        // Start a large upload that would take multiple seconds, then cancel.
        var task = limiter.ThrottleUploadAsync(5_000_000, BandwidthPriority.Normal, cts.Token);
        cts.Cancel();

        var sw = Stopwatch.StartNew();
        await task;
        sw.Stop();

        // Should return quickly after cancellation, not wait ~38 s for the full throttle.
        Assert.True(sw.ElapsedMilliseconds < 5000, $"Expected < 5000 ms after cancellation, got {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Multiple_Throttles_Accumulate_Correctly()
    {
        var limiter = new BandwidthLimiter(1000, 0); // 125,000 B/s
        var sw = Stopwatch.StartNew();
        await limiter.ThrottleUploadAsync(125_000, BandwidthPriority.Normal);
        await limiter.ThrottleUploadAsync(125_000, BandwidthPriority.Normal);
        sw.Stop();

        // 250,000 bytes at 125,000 B/s = ~2 seconds.
        Assert.True(sw.ElapsedMilliseconds >= 1500, $"Expected >= 1500 ms, got {sw.ElapsedMilliseconds} ms");
    }
}
