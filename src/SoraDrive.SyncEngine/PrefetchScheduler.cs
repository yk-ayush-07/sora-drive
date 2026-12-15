using System.Collections.Concurrent;
using System.Threading.Channels;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;

namespace SoraDrive.SyncEngine;

/// <summary>
/// Priority of a read/prefetch request. Foreground reads (direct user hydration)
/// bypass the prefetch queue and preempt background prefetches for network slots.
/// </summary>
public enum PrefetchPriority
{
    Foreground,
    Background
}

/// <summary>
/// A single prefetch work item.
/// </summary>
public sealed class PrefetchRequest
{
    public string FileKey { get; }
    public FileIdentity Identity { get; }
    public long Offset { get; }
    public int Length { get; }
    public byte[]? MasterKey { get; }
    public PrefetchPriority Priority { get; }
    public CancellationTokenSource Cts { get; }

    public PrefetchRequest(string fileKey, FileIdentity identity, long offset, int length,
        byte[]? masterKey, PrefetchPriority priority, CancellationToken parentToken)
    {
        FileKey = fileKey;
        Identity = identity;
        Offset = offset;
        Length = length;
        MasterKey = masterKey;
        Priority = priority;
        Cts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
    }
}

/// <summary>
/// Prioritized prefetch scheduler with bounded parallel downloads, per-file sequential
/// access detection, and cancellation of stale/unnecessary prefetches.
///
/// Foreground reads bypass the prefetch queue and acquire network slots ahead of
/// Background prefetches. Background prefetches are processed from a channel with
/// configurable concurrency (default 2-6 depending on workload profile).
/// </summary>
public sealed class PrefetchScheduler : IDisposable
{
    private readonly Func<string, ICloudProvider?> _resolveProvider;
    private readonly VirtualReadPipeline _pipeline;
    private readonly SequentialAccessDetector _detector = new();
    private readonly Channel<PrefetchRequest> _backgroundChannel = Channel.CreateUnbounded<PrefetchRequest>();
    private readonly SemaphoreSlim _concurrency;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _readerTask;

    // In-flight cancellation tokens per file key, so CancelFilePrefetches can abort
    // stale prefetches when the access pattern shifts or the file is closed.
    private readonly ConcurrentDictionary<string, List<CancellationTokenSource>> _inFlight =
        new(StringComparer.OrdinalIgnoreCase);

    public PrefetchScheduler(
        Func<string, ICloudProvider?> resolveProvider,
        VirtualReadPipeline pipeline,
        int maxConcurrency = 4)
    {
        _resolveProvider = resolveProvider;
        _pipeline = pipeline;
        int concurrency = Math.Clamp(maxConcurrency, 1, 8);
        _concurrency = new SemaphoreSlim(concurrency, concurrency);
        _readerTask = Task.Run(() => BackgroundLoopAsync(_cts.Token));
    }

    /// <summary>Schedule a prefetch. Foreground bypasses the queue; Background is channel-queued.</summary>
    public void SchedulePrefetch(
        string fileKey,
        FileIdentity identity,
        long nextOffset,
        int length,
        byte[]? masterKey,
        PrefetchPriority priority = PrefetchPriority.Background)
    {
        if (string.IsNullOrEmpty(fileKey)) return;
        if (nextOffset < 0 || length <= 0) return;
        if (identity.IsEncrypted && masterKey is null) return;
        if (_cts.Token.IsCancellationRequested) return;

        var req = new PrefetchRequest(fileKey, identity, nextOffset, length, masterKey, priority, _cts.Token);

        TrackInFlight(fileKey, req.Cts);

        if (priority == PrefetchPriority.Foreground)
        {
            // Execute immediately, bypassing the queue (still concurrency-bounded).
            _ = ProcessPrefetchAsync(req, req.Cts.Token);
        }
        else
        {
            // Best-effort enqueue; channel is unbounded so this won't block.
            _ = _backgroundChannel.Writer.TryWrite(req);
        }
    }

    /// <summary>Cancel all in-flight prefetches for a file and reset its sequential detector.</summary>
    public void CancelFilePrefetches(string fileKey)
    {
        if (string.IsNullOrEmpty(fileKey)) return;
        if (_inFlight.TryRemove(fileKey, out var ctsList))
        {
            List<CancellationTokenSource> snapshot;
            lock (ctsList) snapshot = ctsList.ToList();
            foreach (var cts in snapshot)
                try { cts.Cancel(); } catch { }
        }
        _detector.Reset(fileKey);
    }

    /// <summary>Cancel all in-flight prefetches across all files.</summary>
    public void CancelAllPrefetches()
    {
        foreach (var kvp in _inFlight)
        {
            foreach (var cts in kvp.Value)
                try { cts.Cancel(); } catch { }
        }
        _inFlight.Clear();
        _detector.ResetAll();
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        CancelAllPrefetches();
        try { _backgroundChannel.Writer.TryComplete(); } catch { }
        _concurrency.Dispose();
        _cts.Dispose();
    }

    private async Task BackgroundLoopAsync(CancellationToken ct)
    {
        await foreach (var req in _backgroundChannel.Reader.ReadAllAsync(ct))
        {
            if (req.Cts.IsCancellationRequested)
            {
                UntrackInFlight(req.FileKey, req.Cts);
                req.Cts.Dispose();
                continue;
            }
            await ProcessPrefetchAsync(req, req.Cts.Token);
        }
    }

    private async Task ProcessPrefetchAsync(PrefetchRequest req, CancellationToken ct)
    {
        try
        {
            await _concurrency.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            UntrackInFlight(req.FileKey, req.Cts);
            req.Cts.Dispose();
            return;
        }
        try
        {
            ct.ThrowIfCancellationRequested();

            // Record access for sequential detection so lookahead scales on repeated sequential reads.
            _detector.RecordAccess(req.FileKey, req.Offset, req.Length);

            var provider = _resolveProvider(req.Identity.AccountId);
            if (provider is null) return;

            await _pipeline.ReadPlaintextRangeAsync(
                provider, req.Identity, req.Offset, req.Length, req.MasterKey, ct: ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stale / cancelled prefetch — expected when pattern shifts or file closes.
        }
        catch
        {
            // Best-effort prefetch: swallow transient errors so a failed prefetch
            // never blocks a subsequent foreground read.
        }
        finally
        {
            _concurrency.Release();
            UntrackInFlight(req.FileKey, req.Cts);
            req.Cts.Dispose();
        }
    }

    private void TrackInFlight(string fileKey, CancellationTokenSource cts)
    {
        var list = _inFlight.GetOrAdd(fileKey, _ => new List<CancellationTokenSource>());
        lock (list) list.Add(cts);
    }

    private void UntrackInFlight(string fileKey, CancellationTokenSource cts)
    {
        if (!_inFlight.TryGetValue(fileKey, out var list)) return;
        bool empty;
        lock (list)
        {
            list.Remove(cts);
            empty = list.Count == 0;
        }
        if (empty) _inFlight.TryRemove(fileKey, out _);
    }
}
