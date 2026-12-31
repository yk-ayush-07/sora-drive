using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;
using SoraDrive.Cache;

namespace SoraDrive.SyncEngine;

/// <summary>
/// Result of a write-through / write-back operation.
/// </summary>
public enum WriteSyncState
{
    /// <summary>Written locally only; dirty and pending cloud upload (WriteBack mode).</summary>
    PendingLocalDirty,
    /// <summary>Durably uploaded and server acknowledged.</summary>
    CloudAcked,
    /// <summary>Remote ETag/ModifiedUtc diverged; write-back blocked by conflict.</summary>
    Conflict,
    /// <summary>Upload failed after exhausting retries.</summary>
    Failed
}

/// <summary>Journal operation type.</summary>
public enum WriteOpType
{
    Write,
    Ack,
    Conflict
}

/// <summary>
/// A single write-ahead log record for a block write. Captures enough information to
/// replay a write after a crash: where the block goes, its content hash, and the
/// remote state expected at journal time (for conflict detection on flush).
/// </summary>
public sealed record WriteJournalRecord(
    long Sequence,
    string AccountId,
    string FileId,
    string RemotePath,
    long Offset,
    int Length,
    long BlockIndex,
    string ContentHash,
    string? ExpectedRemoteETag,
    WriteOpType OpType,
    DateTimeOffset TimestampUtc,
    string? ExpectedGeneration = null);

/// <summary>
/// Internal tracking of a pending (dirty) block write awaiting background flush.
/// </summary>
internal sealed class PendingBlockWrite
{
    public required string AccountId { get; init; }
    public required string FileId { get; init; }
    public required string RemotePath { get; init; }
    public required long Offset { get; init; }
    public required int Length { get; init; }
    public required long BlockIndex { get; init; }
    public required string ContentHash { get; init; }
    public required string? ExpectedRemoteETag { get; init; }
    /// <summary>Server object generation expected at journal time (GCS precondition); null = no generation precondition.</summary>
    public string? ExpectedGeneration { get; init; }
    public required byte[] Data { get; init; }
    public required long JournalSequence { get; init; }
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;

    public string Key => $"{AccountId}:{FileId}:{BlockIndex}";
}

/// <summary>
/// Write-back / write-through storage engine.
///
/// WriteThrough: writes to cache, journals intent, durably uploads and awaits server
/// acknowledgement before returning <see cref="WriteSyncState.CloudAcked"/>.
///
/// WriteBack: writes to cache, marks dirty (preventing eviction), durably flushes WAL,
/// updates pending-write-back metrics, and returns immediately with
/// <see cref="WriteSyncState.PendingLocalDirty"/> (never CloudAcked before server acks).
/// A background coalescing flusher batches consecutive dirty blocks per file, checks for
/// remote ETag/ModifiedUtc conflict before overwriting, uploads atomically/safely,
/// clears dirty flags and writes Ack journal records only after server confirms durable
/// storage, and updates metrics. Transient cloud failures are retried with exponential
/// backoff without losing dirty state.
/// </summary>
public sealed class WriteCacheEngine : IDisposable
{
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly Func<string, ICloudProvider?> _resolveProvider;
    private readonly ICacheManager _cache;
    private readonly CrashSafeWriteAheadJournal<WriteJournalRecord> _journal;
    private readonly StorageMetricsCollector _metrics;
    private readonly CacheWriteMode _mode;
    private readonly bool _writeThroughBypassCache;

    // Pending (dirty) block writes keyed by account:file:blockIndex.
    private readonly ConcurrentDictionary<string, PendingBlockWrite> _pendingWrites =
        new(StringComparer.OrdinalIgnoreCase);

    // Background flusher.
    private readonly CancellationTokenSource _flusherCts = new();
    private readonly Task _flusherTask;
    private readonly TimeSpan _flushInterval;

    private bool _disposed;

    public WriteCacheEngine(
        Func<string, ICloudProvider?> resolveProvider,
        ICacheManager cache,
        CrashSafeWriteAheadJournal<WriteJournalRecord> journal,
        StorageMetricsCollector metrics,
        CacheWriteMode mode = CacheWriteMode.WriteBack,
        TimeSpan? flushInterval = null,
        bool writeThroughBypassCache = false)
    {
        _resolveProvider = resolveProvider ?? throw new ArgumentNullException(nameof(resolveProvider));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        _mode = mode;
        _writeThroughBypassCache = writeThroughBypassCache;
        _flushInterval = flushInterval ?? TimeSpan.FromMilliseconds(250);

        _flusherTask = Task.Run(() => FlusherLoopAsync(_flusherCts.Token));
    }

    /// <summary>
    /// Write a block of data.
    ///
    /// WriteThrough: uploads to cloud and awaits server ack before returning CloudAcked.
    /// WriteBack: writes to cache, marks dirty, flushes WAL to disk, returns PendingLocalDirty
    /// immediately (background flusher uploads later).
    /// </summary>
    public async Task<WriteSyncState> WriteAsync(
        string accountId,
        string fileId,
        string remotePath,
        long offset,
        ReadOnlyMemory<byte> data,
        long blockIndex,
        string? expectedRemoteETag = null,
        string? expectedGeneration = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(accountId))
            throw new ArgumentException("Account ID is required.", nameof(accountId));
        if (string.IsNullOrEmpty(fileId))
            throw new ArgumentException("File ID is required.", nameof(fileId));
        if (data.IsEmpty)
            return WriteSyncState.Failed;
        ct.ThrowIfCancellationRequested();

        string contentHash = ComputeContentHash(data.Span);

        var writeRecord = new WriteJournalRecord(
            Sequence: _journal.NextSequence,
            AccountId: accountId,
            FileId: fileId,
            RemotePath: remotePath,
            Offset: offset,
            Length: data.Length,
            BlockIndex: blockIndex,
            ContentHash: contentHash,
            ExpectedRemoteETag: expectedRemoteETag,
            OpType: WriteOpType.Write,
            TimestampUtc: DateTimeOffset.UtcNow,
            ExpectedGeneration: expectedGeneration);

        // 1. Write to cache (local first) unless unbuffered WriteThrough bypass is enabled.
        if (!(_mode == CacheWriteMode.WriteThrough && _writeThroughBypassCache))
            await _cache.WriteRangeAsync(accountId, fileId, offset, data, ct).ConfigureAwait(false);

        // 2. Journal the write intent (durably for WriteBack).
        long seq = _journal.Append(writeRecord, flushToDisk: _mode == CacheWriteMode.WriteBack);

        if (_mode == CacheWriteMode.WriteThrough)
        {
            // Durably upload directly from caller's ReadOnlyMemory<byte> without copying
            // via data.ToArray() + MemoryStream; report CloudAcked only after server ack.
            try
            {
                await UploadBlockAsyncCore(writeRecord.AccountId, writeRecord.FileId, writeRecord.RemotePath, data, writeRecord.ExpectedGeneration, ct)
                    .ConfigureAwait(false);

                var ackRecord = writeRecord with
                {
                    Sequence = seq + 1,
                    OpType = WriteOpType.Ack,
                    TimestampUtc = DateTimeOffset.UtcNow
                };
                _journal.Append(ackRecord, flushToDisk: true);

                return WriteSyncState.CloudAcked;
            }
            catch (CloudPreconditionFailedException)
            {
                // Server rejected the generation precondition (HTTP 412): the remote
                // object changed underneath us. Surface a conflict — never silently
                // overwrite — and journal the conflict decision.
                var conflictRecord = writeRecord with
                {
                    Sequence = seq + 1,
                    OpType = WriteOpType.Conflict,
                    TimestampUtc = DateTimeOffset.UtcNow
                };
                _journal.Append(conflictRecord, flushToDisk: true);
                return WriteSyncState.Conflict;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Upload failed: state is NOT CloudAcked. Dirty state is NOT set in WriteThrough
                // mode (no MarkDirty), so nothing to preserve. Caller can retry.
                return WriteSyncState.Failed;
            }
        }

        // WriteBack: mark dirty (prevents cache eviction), track pending, update metrics.
        if (_cache is HybridCacheManager hybrid)
            await hybrid.MarkDirtyAsync(accountId, fileId, blockIndex, ct).ConfigureAwait(false);

        var pending = new PendingBlockWrite
        {
            AccountId = accountId,
            FileId = fileId,
            RemotePath = remotePath,
            Offset = offset,
            Length = data.Length,
            BlockIndex = blockIndex,
            ContentHash = contentHash,
            ExpectedRemoteETag = expectedRemoteETag,
            ExpectedGeneration = expectedGeneration,
            Data = data.ToArray(),
            JournalSequence = seq,
            TimestampUtc = DateTimeOffset.UtcNow
        };
        _pendingWrites[pending.Key] = pending;

        _metrics.AddPendingWriteBackBytes(data.Length);

        return WriteSyncState.PendingLocalDirty;
    }

    /// <summary>
    /// Flush all pending (dirty) writes for a specific file. Waits until they are uploaded
    /// and acknowledged by the server, or a conflict is detected.
    /// </summary>
    public async Task<WriteSyncState> FlushFileAsync(string accountId, string fileId, CancellationToken ct = default)
    {
        string prefix = $"{accountId}:{fileId}:";
        var pending = _pendingWrites
            .Where(kvp => kvp.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(kvp => kvp.Value)
            .OrderBy(p => p.BlockIndex)
            .ToList();

        if (pending.Count == 0) return WriteSyncState.CloudAcked;

        // Conflict check: compare remote ModifiedUtc against expected ETag and,
        // for generation-aware providers, the remote object generation against the
        // generation recorded in the WAL. (The server-side precondition on upload
        // is the authoritative check; this is a fast-path only.)
        var first = pending.First();
        var provider = _resolveProvider(accountId);
        bool generationAware = provider is IGenerationAwareCloudProvider;
        if (provider is not null && (first.ExpectedRemoteETag is not null ||
            (generationAware && first.ExpectedGeneration is not null)))
        {
            try
            {
                var remote = await provider.GetMetadataAsync(first.FileId, ct).ConfigureAwait(false);
                if (remote is not null)
                {
                    bool diverged = false;
                    if (generationAware && first.ExpectedGeneration is not null && remote.Generation is not null &&
                        !string.Equals(remote.Generation, first.ExpectedGeneration, StringComparison.Ordinal))
                    {
                        diverged = true;
                    }
                    else if (first.ExpectedRemoteETag is not null)
                    {
                        string remoteTag = remote.ModifiedTime.Ticks.ToString("X16");
                        diverged = !string.Equals(remoteTag, first.ExpectedRemoteETag, StringComparison.OrdinalIgnoreCase);
                    }

                    if (diverged)
                    {
                        // Remote diverged: surface conflict for all pending blocks of this file.
                        foreach (var p in pending)
                        {
                            var conflict = new WriteJournalRecord(
                                p.JournalSequence, p.AccountId, p.FileId, p.RemotePath, p.Offset, p.Length,
                                p.BlockIndex, p.ContentHash, p.ExpectedRemoteETag, WriteOpType.Conflict,
                                DateTimeOffset.UtcNow, p.ExpectedGeneration);
                            _journal.Append(conflict, flushToDisk: true);
                            _pendingWrites.TryRemove(p.Key, out _);
                            if (_cache is HybridCacheManager h2)
                                await h2.ClearDirtyAsync(p.AccountId, p.FileId, p.BlockIndex, ct).ConfigureAwait(false);
                            _metrics.SubPendingWriteBackBytes(p.Length);
                        }
                        return WriteSyncState.Conflict;
                    }
                }
            }
            catch
            {
                // If we can't check remote metadata, proceed conservatively (upload anyway);
                // a generation-aware server will still enforce the precondition atomically (412).
            }
        }

        // Upload each pending block (with retry).
        WriteSyncState overall = WriteSyncState.CloudAcked;
        foreach (var p in pending)
        {
            try
            {
                await UploadBlockWithRetryAsync(p, ct).ConfigureAwait(false);

                var ack = new WriteJournalRecord(
                    p.JournalSequence + 1, p.AccountId, p.FileId, p.RemotePath, p.Offset, p.Length,
                    p.BlockIndex, p.ContentHash, p.ExpectedRemoteETag, WriteOpType.Ack,
                    DateTimeOffset.UtcNow, p.ExpectedGeneration);
                _journal.Append(ack, flushToDisk: true);

                _pendingWrites.TryRemove(p.Key, out _);
                if (_cache is HybridCacheManager h3)
                    await h3.ClearDirtyAsync(p.AccountId, p.FileId, p.BlockIndex, ct).ConfigureAwait(false);
                _metrics.SubPendingWriteBackBytes(p.Length);
            }
            catch (CloudPreconditionFailedException)
            {
                // HTTP 412: remote generation changed underneath us. Never silently
                // overwrite — journal a conflict, drop the pending write, report Conflict.
                var conflict = new WriteJournalRecord(
                    p.JournalSequence + 1, p.AccountId, p.FileId, p.RemotePath, p.Offset, p.Length,
                    p.BlockIndex, p.ContentHash, p.ExpectedRemoteETag, WriteOpType.Conflict,
                    DateTimeOffset.UtcNow, p.ExpectedGeneration);
                _journal.Append(conflict, flushToDisk: true);
                if (_pendingWrites.TryRemove(p.Key, out _))
                {
                    if (_cache is HybridCacheManager hConflict)
                        await hConflict.ClearDirtyAsync(p.AccountId, p.FileId, p.BlockIndex, ct).ConfigureAwait(false);
                    _metrics.SubPendingWriteBackBytes(p.Length);
                }
                overall = WriteSyncState.Conflict;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Keep dirty state so the background flusher retries later.
                overall = WriteSyncState.Failed;
            }
        }

        return overall;
    }

    /// <summary>
    /// Crash recovery: replay uncommitted WAL records on startup. For every Write record
    /// that lacks a matching Ack record, verify the cached dirty block still exists and
    /// re-enqueue it for background upload.
    /// </summary>
    public async Task RecoverPendingWritesAsync(CancellationToken ct = default)
    {
        var writes = new List<WriteJournalRecord>();
        var ackedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await _journal.ReplayAsync(record =>
        {
            ct.ThrowIfCancellationRequested();
            if (record.OpType == WriteOpType.Write)
                writes.Add(record);
            else if (record.OpType == WriteOpType.Ack)
                ackedKeys.Add($"{record.AccountId}:{record.FileId}:{record.BlockIndex}:{record.Offset}");
        }, ct).ConfigureAwait(false);

        foreach (var write in writes)
        {
            ct.ThrowIfCancellationRequested();

            string ackKey = $"{write.AccountId}:{write.FileId}:{write.BlockIndex}:{write.Offset}";
            if (ackedKeys.Contains(ackKey)) continue; // Already acknowledged, skip.

            // Read the block data back from cache to verify it still exists.
            var data = await _cache.TryReadRangeAsync(write.AccountId, write.FileId, write.Offset, write.Length, ct)
                .ConfigureAwait(false);
            if (data is null || data.Length == 0) continue; // Block was evicted or invalidated; nothing to replay.

            var pending = new PendingBlockWrite
            {
                AccountId = write.AccountId,
                FileId = write.FileId,
                RemotePath = write.RemotePath,
                Offset = write.Offset,
                Length = write.Length,
                BlockIndex = write.BlockIndex,
                ContentHash = write.ContentHash,
                ExpectedRemoteETag = write.ExpectedRemoteETag,
                ExpectedGeneration = write.ExpectedGeneration,
                Data = data,
                JournalSequence = write.Sequence,
                TimestampUtc = DateTimeOffset.UtcNow
            };

            _pendingWrites[pending.Key] = pending;
            _metrics.AddPendingWriteBackBytes(pending.Data.Length);
        }
    }

    /// <summary>Return the number of pending (un-acked) dirty blocks.</summary>
    public int PendingCount => _pendingWrites.Count;

    /// <summary>Return total bytes of pending write-back writes.</summary>
    public long PendingBytes => _pendingWrites.Values.Sum(p => (long)p.Length);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _flusherCts.Cancel(); } catch { }
        try { _flusherTask.GetAwaiter().GetResult(); } catch { }
        _flusherCts.Dispose();
    }

    // ========================================================================
    // Background flusher
    // ========================================================================

    private async Task FlusherLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_flushInterval, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) break;

                await FlushPendingWritesAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch
            {
                // Keep the flusher alive across transient errors.
            }
        }
    }

    private async Task FlushPendingWritesAsync(CancellationToken ct)
    {
        if (_pendingWrites.IsEmpty) return;

        // Group by file (account:file).
        var byFile = _pendingWrites.Values
            .GroupBy(p => $"{p.AccountId}:{p.FileId}", StringComparer.OrdinalIgnoreCase);

        foreach (var fileGroup in byFile)
        {
            if (ct.IsCancellationRequested) break;

            string accountId = fileGroup.First().AccountId;
            string fileId = fileGroup.First().FileId;

            // Coalesce: sort by block index.
            var ordered = fileGroup.OrderBy(p => p.BlockIndex).ToList();

            // Conflict check once per file.
            var first = ordered.First();
            var provider = _resolveProvider(accountId);
            bool conflict = false;
            if (provider is not null && (first.ExpectedRemoteETag is not null ||
                (provider is IGenerationAwareCloudProvider && first.ExpectedGeneration is not null)))
            {
                try
                {
                    var remote = await provider.GetMetadataAsync(first.FileId, ct).ConfigureAwait(false);
                    if (remote is not null)
                    {
                        if (provider is IGenerationAwareCloudProvider && first.ExpectedGeneration is not null &&
                            remote.Generation is not null &&
                            !string.Equals(remote.Generation, first.ExpectedGeneration, StringComparison.Ordinal))
                        {
                            conflict = true;
                        }
                        else if (first.ExpectedRemoteETag is not null)
                        {
                            string remoteTag = remote.ModifiedTime.Ticks.ToString("X16");
                            if (!string.Equals(remoteTag, first.ExpectedRemoteETag, StringComparison.OrdinalIgnoreCase))
                                conflict = true;
                        }
                    }
                }
                catch
                {
                    // Proceed conservatively (upload anyway) if metadata check fails;
                    // the server-side generation precondition (412) is authoritative.
                }
            }

            if (conflict)
            {
                foreach (var p in ordered)
                {
                    var conflictRecord = new WriteJournalRecord(
                        p.JournalSequence, p.AccountId, p.FileId, p.RemotePath, p.Offset, p.Length,
                        p.BlockIndex, p.ContentHash, p.ExpectedRemoteETag, WriteOpType.Conflict,
                        DateTimeOffset.UtcNow, p.ExpectedGeneration);
                    _journal.Append(conflictRecord, flushToDisk: true);
                    _pendingWrites.TryRemove(p.Key, out _);
                    if (_cache is HybridCacheManager hc)
                        await hc.ClearDirtyAsync(p.AccountId, p.FileId, p.BlockIndex, ct).ConfigureAwait(false);
                    _metrics.SubPendingWriteBackBytes(p.Length);
                }
                continue;
            }

            // Upload each pending block (with retry).
            foreach (var p in ordered)
            {
                if (ct.IsCancellationRequested) break;

                try
                {
                    await UploadBlockWithRetryAsync(p, ct).ConfigureAwait(false);

                    var ack = new WriteJournalRecord(
                        p.JournalSequence + 1, p.AccountId, p.FileId, p.RemotePath, p.Offset, p.Length,
                        p.BlockIndex, p.ContentHash, p.ExpectedRemoteETag, WriteOpType.Ack,
                        DateTimeOffset.UtcNow, p.ExpectedGeneration);
                    _journal.Append(ack, flushToDisk: true);

                    _pendingWrites.TryRemove(p.Key, out _);
                    if (_cache is HybridCacheManager hc2)
                        await hc2.ClearDirtyAsync(p.AccountId, p.FileId, p.BlockIndex, ct).ConfigureAwait(false);
                    _metrics.SubPendingWriteBackBytes(p.Length);
                }
                catch (CloudPreconditionFailedException)
                {
                    // HTTP 412: surface as conflict, never silently overwrite.
                    var conflictRecord = new WriteJournalRecord(
                        p.JournalSequence + 1, p.AccountId, p.FileId, p.RemotePath, p.Offset, p.Length,
                        p.BlockIndex, p.ContentHash, p.ExpectedRemoteETag, WriteOpType.Conflict,
                        DateTimeOffset.UtcNow, p.ExpectedGeneration);
                    _journal.Append(conflictRecord, flushToDisk: true);
                    if (_pendingWrites.TryRemove(p.Key, out _))
                    {
                        if (_cache is HybridCacheManager hcConflict)
                            await hcConflict.ClearDirtyAsync(p.AccountId, p.FileId, p.BlockIndex, ct).ConfigureAwait(false);
                        _metrics.SubPendingWriteBackBytes(p.Length);
                    }
                }
                catch (OperationCanceledException) { break; }
                catch
                {
                    // Keep dirty state; background flusher retries on next interval.
                }
            }
        }
    }

    // ========================================================================
    // Upload with exponential backoff retry
    // ========================================================================

    private async Task UploadBlockWithRetryAsync(PendingBlockWrite pending, CancellationToken ct)
    {
        const int maxAttempts = 5;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                await UploadBlockAsyncCore(pending.AccountId, pending.FileId, pending.RemotePath, pending.Data, pending.ExpectedGeneration, ct)
                    .ConfigureAwait(false);
                return; // Success.
            }
            catch (CloudPreconditionFailedException)
            {
                // HTTP 412 is deterministic, not transient: never retry, surface as conflict.
                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException) when (attempt < maxAttempts)
            {
                // Transient cloud failure: jittered exponential backoff, retain dirty state.
                await Task.Delay(ComputeJitteredBackoff(attempt), ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException) when (attempt < maxAttempts)
            {
                await Task.Delay(ComputeJitteredBackoff(attempt), ct).ConfigureAwait(false);
            }
        }

        // Final attempt: let any exception propagate so caller knows dirty state is preserved.
        await UploadBlockAsyncCore(pending.AccountId, pending.FileId, pending.RemotePath, pending.Data, pending.ExpectedGeneration, ct)
            .ConfigureAwait(false);
    }

    private static TimeSpan ComputeJitteredBackoff(int attempt)
    {
        double baseMs = Math.Pow(2, attempt) * 1000.0;
        double jitter = 0.75 + (Random.Shared.NextDouble() * 0.5);
        return TimeSpan.FromMilliseconds(baseMs * jitter);
    }

    private async Task UploadBlockAsyncCore(string accountId, string fileId, string remotePath, ReadOnlyMemory<byte> data, string? expectedGeneration, CancellationToken ct)
    {
        var provider = _resolveProvider(accountId);
        if (provider is null)
            throw new InvalidOperationException($"No provider for account '{accountId}'.");

        string fileName = Path.GetFileName(remotePath);
        using var stream = new ReadOnlyMemoryStream(data);
        if (provider is IGenerationAwareCloudProvider generationAware)
        {
            // Server-side generation precondition: throws CloudPreconditionFailedException
            // (HTTP 412) instead of overwriting a diverged remote object.
            await generationAware.UpdateWithGenerationAsync(fileId, fileName, stream, data.Length, expectedGeneration, ct: ct).ConfigureAwait(false);
        }
        else
        {
            await provider.UploadAsync("root", fileName, stream, data.Length, ct: ct).ConfigureAwait(false);
        }
    }

    private sealed class ReadOnlyMemoryStream : Stream
    {
        private readonly ReadOnlyMemory<byte> _memory;
        private int _position;

        public ReadOnlyMemoryStream(ReadOnlyMemory<byte> memory) => _memory = memory;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _memory.Length;
        public override long Position
        {
            get => _position;
            set
            {
                if (value < 0 || value > _memory.Length)
                    throw new ArgumentOutOfRangeException(nameof(value));
                _position = (int)value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int available = _memory.Length - _position;
            int toCopy = Math.Min(available, count);
            if (toCopy <= 0) return 0;
            _memory.Span.Slice(_position, toCopy).CopyTo(buffer.AsSpan(offset, toCopy));
            _position += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int available = _memory.Length - _position;
            int toCopy = Math.Min(available, buffer.Length);
            if (toCopy <= 0) return ValueTask.FromResult(0);
            _memory.Span.Slice(_position, toCopy).CopyTo(buffer.Span);
            _position += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromResult(Read(buffer, offset, count));

        public override long Seek(long offset, SeekOrigin origin)
        {
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _memory.Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            Position = target;
            return _position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static string ComputeContentHash(ReadOnlySpan<byte> data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
}
