using System.Diagnostics;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;

namespace SoraDrive.CloudProviders;

/// <summary>
/// Classification of the current cloud network connection state.
/// </summary>
public enum ConnectionState
{
    Healthy,
    HighLatency,
    Degraded,
    Offline
}

/// <summary>
/// Monitors cloud network health by recording per-request RTT and success/failure
/// outcomes (including 429 and timeout classification), updates
/// <see cref="StorageMetricsCollector.SetNetworkLatencyMs"/>, classifies connection
/// state, computes adaptive transfer concurrency for a workload profile, and
/// supports automatic recovery detection.
///
/// All methods are thread-safe. Use <see cref="Shared"/> for the process-wide
/// monitor unless a test requires an isolated instance.
/// </summary>
public sealed class NetworkHealthMonitor : IDisposable
{
    private const int MaxSamples = 1024;
    private const double HealthyMaxLatencyMs = 200.0;
    private const double HighLatencyMaxMs = 1000.0;

    private sealed class Sample
    {
        public double RttMs;
        public bool Success;
        public bool Is429;
        public bool IsTimeout;
        public DateTimeOffset Utc;
    }

    private readonly object _lock = new();
    private readonly Sample[] _ring = new Sample[MaxSamples];
    private int _ringIndex;
    private int _ringCount;

    // Rolling outcome counters (windowed by sample count)
    private long _successCount;
    private long _failureCount;
    private long _http429Count;
    private long _timeoutCount;

    private double _latestRttMs;
    private DateTimeOffset _lastSuccessUtc = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastFailureUtc = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastStateChangeUtc = DateTimeOffset.UtcNow;

    private ConnectionState _state = ConnectionState.Healthy;
    private DateTimeOffset _offlineSinceUtc;

    private StorageMetricsCollector? _metrics;

    /// <summary>Shared process-wide monitor.</summary>
    public static readonly NetworkHealthMonitor Shared = new();

    /// <summary>Current classified connection state.</summary>
    public ConnectionState State
    {
        get
        {
            lock (_lock) { return _state; }
        }
    }

    /// <summary>Most recent measured RTT in milliseconds.</summary>
    public double LatestRttMs
    {
        get
        {
            lock (_lock) { return _latestRttMs; }
        }
    }

    /// <summary>True if currently classified as Offline.</summary>
    public bool IsOffline
    {
        get
        {
            lock (_lock) { return _state == ConnectionState.Offline; }
        }
    }

    /// <summary>
    /// Bind a <see cref="StorageMetricsCollector"/> so latency is published via
    /// <see cref="StorageMetricsCollector.SetNetworkLatencyMs"/> on each sample.
    /// </summary>
    public void BindMetrics(StorageMetricsCollector metrics)
    {
        lock (_lock) { _metrics = metrics; }
    }

    /// <summary>
    /// Record an HTTP request outcome. RTT is in milliseconds. A 429 or timeout
    /// is recorded as a failure with the corresponding flag set.
    /// </summary>
    public void RecordRequest(
        double rttMs,
        bool success,
        bool is429 = false,
        bool isTimeout = false)
    {
        lock (_lock)
        {
            AddSampleUnlocked(rttMs, success, is429, isTimeout);
            PublishLatencyUnlocked(rttMs);
            ReclassifyUnlocked(is429, isTimeout);
        }
    }

    /// <summary>
    /// Record an outcome from an <see cref="HttpResponseMessage"/> and measured RTT.
    /// </summary>
    public void RecordResponse(HttpResponseMessage response, double rttMs)
    {
        bool success = response.IsSuccessStatusCode;
        bool is429 = response.StatusCode == System.Net.HttpStatusCode.TooManyRequests;
        RecordRequest(rttMs, success, is429, isTimeout: false);
    }

    /// <summary>
    /// Record a timeout outcome.
    /// </summary>
    public void RecordTimeout(double rttMs)
    {
        RecordRequest(rttMs, success: false, is429: false, isTimeout: true);
    }

    /// <summary>
    /// Compute the recommended transfer concurrency for the given workload profile,
    /// scaled by current connection state. Degraded/Offline states reduce concurrency;
    /// Healthy/HighLatency keep closer to the profile baseline.
    /// </summary>
    public int GetRecommendedConcurrency(WorkloadProfile profile)
    {
        int baseline = profile switch
        {
            WorkloadProfile.Performance => 6,
            WorkloadProfile.Gaming => 4,
            WorkloadProfile.Creator => 4,
            WorkloadProfile.Developer => 2,
            WorkloadProfile.Offline => 1,
            _ => 4 // Balanced
        };

        int recommended;
        lock (_lock)
        {
            recommended = _state switch
            {
                ConnectionState.Healthy => baseline,
                ConnectionState.HighLatency => Math.Max(1, baseline / 2),
                ConnectionState.Degraded => Math.Max(1, baseline / 4),
                ConnectionState.Offline => 1,
                _ => baseline
            };
        }
        return recommended;
    }

    /// <summary>
    /// Forcibly mark the connection as Offline (e.g. when no network interface is
    /// available). Recovery is detected automatically on the next successful
    /// <see cref="RecordRequest"/> call.
    /// </summary>
    public void MarkOffline()
    {
        lock (_lock)
        {
            if (_state == ConnectionState.Offline) return;
            _state = ConnectionState.Offline;
            _offlineSinceUtc = DateTimeOffset.UtcNow;
            _lastStateChangeUtc = _offlineSinceUtc;
        }
    }

    /// <summary>
    /// Elapsed time since the connection last transitioned to Offline. Zero if not
    /// currently offline.
    /// </summary>
    public TimeSpan OfflineDuration
    {
        get
        {
            lock (_lock)
            {
                return _state == ConnectionState.Offline
                    ? DateTimeOffset.UtcNow - _offlineSinceUtc
                    : TimeSpan.Zero;
            }
        }
    }

    private void AddSampleUnlocked(double rttMs, bool success, bool is429, bool isTimeout)
    {
        _ring[_ringIndex] = new Sample
        {
            RttMs = rttMs,
            Success = success,
            Is429 = is429,
            IsTimeout = isTimeout,
            Utc = DateTimeOffset.UtcNow
        };
        _ringIndex = (_ringIndex + 1) % MaxSamples;
        if (_ringCount < MaxSamples) _ringCount++;

        _latestRttMs = rttMs;
        if (success)
        {
            _successCount++;
            _lastSuccessUtc = DateTimeOffset.UtcNow;
        }
        else
        {
            _failureCount++;
            _lastFailureUtc = DateTimeOffset.UtcNow;
            if (is429) _http429Count++;
            if (isTimeout) _timeoutCount++;
        }
    }

    private void PublishLatencyUnlocked(double rttMs)
    {
        _metrics?.SetNetworkLatencyMs(rttMs);
    }

    private void ReclassifyUnlocked(bool is429, bool isTimeout)
    {
        // Gather recent window stats
        int n = _ringCount;
        if (n == 0) return;

        int failures = 0;
        double rttSum = 0;
        int rttCount = 0;

        for (int i = 0; i < n; i++)
        {
            var s = _ring[i];
            rttSum += s.RttMs;
            rttCount++;
            if (!s.Success) failures++;
        }

        double avgRttMs = rttSum / rttCount;
        double failureRate = (double)failures / n;

        ConnectionState newState;
        if (failureRate >= 0.5 || is429 || isTimeout || avgRttMs > 5000)
        {
            newState = ConnectionState.Offline;
        }
        else if (failureRate >= 0.2 || avgRttMs > HighLatencyMaxMs)
        {
            newState = ConnectionState.Degraded;
        }
        else if (avgRttMs > HealthyMaxLatencyMs)
        {
            newState = ConnectionState.HighLatency;
        }
        else
        {
            newState = ConnectionState.Healthy;
        }

        if (newState != _state)
        {
            _state = newState;
            _lastStateChangeUtc = DateTimeOffset.UtcNow;
            if (newState == ConnectionState.Offline) _offlineSinceUtc = DateTimeOffset.UtcNow;
        }
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }
}
