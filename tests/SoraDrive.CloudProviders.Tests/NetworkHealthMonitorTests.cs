using System.Net;
using System.Net.Http;
using SoraDrive.CloudProviders;
using SoraDrive.Core.Models;
using Xunit;

namespace SoraDrive.CloudProviders.Tests;

public sealed class NetworkHealthMonitorTests
{
    private sealed class IsolatedMonitor : IDisposable
    {
        public readonly NetworkHealthMonitor Monitor = new();
        public void Dispose() => Monitor.Dispose();
    }

    [Fact]
    public void Default_State_IsHealthy()
    {
        using var m = new IsolatedMonitor();
        Assert.Equal(ConnectionState.Healthy, m.Monitor.State);
        Assert.False(m.Monitor.IsOffline);
    }

    [Fact]
    public void Healthy_To_HighLatency_OnSlowRtt()
    {
        using var m = new IsolatedMonitor();
        // Record many slow-but-successful samples to move avg RTT above 200 ms.
        for (int i = 0; i < 50; i++)
            m.Monitor.RecordRequest(500, success: true);

        Assert.Equal(ConnectionState.HighLatency, m.Monitor.State);
    }

    [Fact]
    public void HighLatency_To_Degraded_OnFailureRate()
    {
        using var m = new IsolatedMonitor();
        // First push into HighLatency via slow RTT (40 samples).
        for (int i = 0; i < 40; i++)
            m.Monitor.RecordRequest(500, success: true);

        // Then introduce failures so total failure rate is between 0.2 and 0.5
        // (20 failures / 60 samples = 33%) → Degraded, not Offline.
        for (int i = 0; i < 20; i++)
            m.Monitor.RecordRequest(100, success: false);

        Assert.Equal(ConnectionState.Degraded, m.Monitor.State);
    }

    [Fact]
    public void Degraded_To_Offline_On429()
    {
        using var m = new IsolatedMonitor();
        // Any 429 pushes straight to Offline.
        m.Monitor.RecordRequest(100, success: false, is429: true);

        Assert.Equal(ConnectionState.Offline, m.Monitor.State);
        Assert.True(m.Monitor.IsOffline);
    }

    [Fact]
    public void Degraded_To_Offline_OnTimeout()
    {
        using var m = new IsolatedMonitor();
        m.Monitor.RecordTimeout(5000);

        Assert.Equal(ConnectionState.Offline, m.Monitor.State);
    }

    [Fact]
    public void Offline_Recovers_To_Healthy_OnSuccessfulSamples()
    {
        using var m = new IsolatedMonitor();
        // Force offline via 429.
        m.Monitor.RecordRequest(100, success: false, is429: true);
        Assert.Equal(ConnectionState.Offline, m.Monitor.State);

        // Recovery: enough successful low-latency samples clears the offline state.
        for (int i = 0; i < 100; i++)
            m.Monitor.RecordRequest(50, success: true);

        Assert.Equal(ConnectionState.Healthy, m.Monitor.State);
        Assert.False(m.Monitor.IsOffline);
    }

    [Fact]
    public void RecordResponse_RecordsSuccessAnd429()
    {
        using var m = new IsolatedMonitor();
        var successResp = new HttpResponseMessage(HttpStatusCode.OK);
        m.Monitor.RecordResponse(successResp, 40);
        Assert.Equal(ConnectionState.Healthy, m.Monitor.State);
        successResp.Dispose();

        var rateLimited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        m.Monitor.RecordResponse(rateLimited, 30);
        Assert.Equal(ConnectionState.Offline, m.Monitor.State);
        rateLimited.Dispose();
    }

    [Fact]
    public void LatestRttMs_RecordsMostRecentRtt()
    {
        using var m = new IsolatedMonitor();
        m.Monitor.RecordRequest(123.5, success: true);
        Assert.Equal(123.5, m.Monitor.LatestRttMs);
    }

    [Fact]
    public void MarkOffline_SetsOfflineState()
    {
        using var m = new IsolatedMonitor();
        m.Monitor.MarkOffline();
        Assert.Equal(ConnectionState.Offline, m.Monitor.State);
        Assert.True(m.Monitor.IsOffline);
        Assert.True(m.Monitor.OfflineDuration >= TimeSpan.Zero);
    }

    [Fact]
    public void GetRecommendedConcurrency_ScalesByState()
    {
        using var m = new IsolatedMonitor();
        int baseline = m.Monitor.GetRecommendedConcurrency(WorkloadProfile.Performance); // 6

        // Healthy -> full baseline.
        Assert.Equal(6, baseline);

        // Force HighLatency (slow RTT) -> halved.
        for (int i = 0; i < 50; i++)
            m.Monitor.RecordRequest(500, success: true);
        Assert.Equal(3, m.Monitor.GetRecommendedConcurrency(WorkloadProfile.Performance));

        // Force Offline -> 1.
        m.Monitor.RecordRequest(100, success: false, is429: true);
        Assert.Equal(1, m.Monitor.GetRecommendedConcurrency(WorkloadProfile.Performance));

        // Offline profile stays at 1 regardless.
        Assert.Equal(1, m.Monitor.GetRecommendedConcurrency(WorkloadProfile.Offline));
    }

    [Fact]
    public void GetRecommendedConcurrency_NeverBelowOne()
    {
        using var m = new IsolatedMonitor();
        // Gaming baseline 4 -> degraded /4 = 1.
        for (int i = 0; i < 50; i++)
            m.Monitor.RecordRequest(500, success: true);
        for (int i = 0; i < 50; i++)
            m.Monitor.RecordRequest(100, success: false);
        Assert.Equal(1, m.Monitor.GetRecommendedConcurrency(WorkloadProfile.Gaming));
    }

    [Fact]
    public void IsOffline_MatchesState()
    {
        using var m = new IsolatedMonitor();
        Assert.False(m.Monitor.IsOffline);
        m.Monitor.RecordRequest(100, success: false, is429: true);
        Assert.True(m.Monitor.IsOffline);
    }
}
