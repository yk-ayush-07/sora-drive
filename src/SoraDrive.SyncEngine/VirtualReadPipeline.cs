using System.Collections.Concurrent;
using System.Diagnostics;
using SoraDrive.Core;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;

namespace SoraDrive.SyncEngine;

/// <summary>
/// Coordinates cache lookup, cloud byte-range streaming, read-ahead alignment,
/// header caching, single-flight deduplication, and optional Seekable AES-256-GCM decryption.
///
/// Supports both <see cref="HybridCacheManager"/> (L1/L2 tiering, dirty tracking, pinning)
/// and any other <see cref="ICacheManager"/> implementation for backward compatibility.
/// Wires <see cref="StorageMetricsCollector"/> for genuine read latency, cloud download
/// throughput, and cache hit/miss tracking. Serves cached chunks directly from local L1/L2
/// cache with zero network requests. Optionally uses <see cref="AdaptiveChunkEngine"/> for
/// adaptive chunk tiering while remaining fully compatible with existing SORAENC1 encrypted
/// range reads (<see cref="ISeekableCrypto.DecryptMappedRange"/>).
/// </summary>
public sealed class VirtualReadPipeline
{
    private readonly ICacheManager _cache;
    private readonly ISeekableCrypto _crypto;
    private readonly int _alignedFetchSize;
    private readonly StorageMetricsCollector? _metrics;
    private readonly AdaptiveChunkEngine? _chunkEngine;
    private readonly ConcurrentDictionary<string, Task<EncryptedContainerHeader>> _headerCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<byte[]>> _inFlightBlocks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Optional prioritized prefetch scheduler. When set, <see cref="TriggerPrefetch"/>
    /// delegates to it instead of fire-and-forget <see cref="Task.Run"/>, giving priority
    /// separation, bounded concurrency, and cancellation of stale prefetches.
    /// </summary>
    public PrefetchScheduler? PrefetchScheduler { get; set; }

    public VirtualReadPipeline(
        ICacheManager cache,
        ISeekableCrypto crypto,
        int alignedFetchSize = 4 * 1024 * 1024,
        StorageMetricsCollector? metrics = null,
        AdaptiveChunkEngine? chunkEngine = null)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _crypto = crypto ?? throw new ArgumentNullException(nameof(crypto));
        _alignedFetchSize = alignedFetchSize > 0 ? alignedFetchSize : 4 * 1024 * 1024;
        _metrics = metrics;
        _chunkEngine = chunkEngine;
    }

    public void InvalidateFile(string accountId, string fileId)
    {
        string key = MakeFileKey(accountId, fileId);
        _headerCache.TryRemove(key, out _);
        foreach (string cachedKey in _headerCache.Keys.Where(k => k.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase)).ToList())
            _headerCache.TryRemove(cachedKey, out _);
    }

    /// <summary>
    /// Schedule a read-ahead prefetch. When a <see cref="PrefetchScheduler"/> is configured,
    /// the request is routed through it (priority-separated, concurrency-bounded,
    /// cancellable). Otherwise falls back to best-effort fire-and-forget.
    /// </summary>
    public void TriggerPrefetch(
        ICloudProvider provider,
        FileIdentity identity,
        long nextOffset,
        int length,
        byte[]? masterKey,
        CancellationToken ct = default)
    {
        if (nextOffset < 0 || nextOffset >= identity.PlaintextSize || length <= 0 || ct.IsCancellationRequested)
            return;
        if (identity.IsEncrypted && masterKey is null)
            return;

        string fileKey = MakeFileKey(identity.AccountId, identity.FileId);

        if (PrefetchScheduler is not null)
        {
            PrefetchScheduler.SchedulePrefetch(fileKey, identity, nextOffset, length, masterKey, PrefetchPriority.Background);
            return;
        }

        // Backward-compatible fallback: fire-and-forget (existing behavior).
        _ = Task.Run(async () =>
        {
            try
            {
                int clampedLen = (int)Math.Min(length, identity.PlaintextSize - nextOffset);
                await ReadPlaintextRangeAsync(provider, identity, nextOffset, clampedLen, masterKey, ct: ct).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort read-ahead prefetch
            }
        }, ct);
    }

    public async Task<byte[]> ReadPlaintextRangeAsync(
        ICloudProvider provider,
        FileIdentity identity,
        long offset,
        int length,
        byte[]? masterKey,
        string? expectedGeneration = null,
        CancellationToken ct = default)
    {
        if (length <= 0) return [];

        var stopwatch = Stopwatch.StartNew();

        // 1. Check local cache first (L1 RAM, then L2 disk) — zero network on hit.
        byte[]? cached = await _cache.TryReadRangeAsync(identity.AccountId, identity.FileId, offset, length, ct);
        if (cached is not null)
        {
            stopwatch.Stop();
            _metrics?.RecordCacheRead(cached.Length, stopwatch.Elapsed.TotalMilliseconds);
            return cached;
        }

        // Cache miss: record it.
        _metrics?.RecordCacheMiss(length);

        if (identity.IsEncrypted)
        {
            if (masterKey is null)
                throw new InvalidOperationException("Cannot read encrypted file while vault is locked.");

            return await ReadEncryptedRangeAsync(provider, identity, offset, length, masterKey, stopwatch, ct, expectedGeneration);
        }

        // 2. Unencrypted file: align fetch to block boundary & deduplicate concurrent downloads.
        return await ReadUnencryptedRangeAsync(provider, identity, offset, length, stopwatch, ct, expectedGeneration);
    }

    private async Task<byte[]> ReadUnencryptedRangeAsync(
        ICloudProvider provider,
        FileIdentity identity,
        long offset,
        int length,
        Stopwatch stopwatch,
        CancellationToken ct,
        string? expectedGeneration = null)
    {
        long blockStart = (offset / _alignedFetchSize) * _alignedFetchSize;
        long alignedEndExclusive = ((offset + length - 1) / _alignedFetchSize + 1) * _alignedFetchSize;
        int fetchLength = (int)Math.Min(int.MaxValue, alignedEndExclusive - blockStart);
        string? generation = ResolveGeneration(identity, expectedGeneration);

        string flightKey = $"{MakeFileKey(identity.AccountId, identity.FileId)}:P:{blockStart}:{fetchLength}:{(generation ?? string.Empty)}";
        byte[] remoteBytes = await RunSingleFlightAsync(flightKey, async () =>
        {
            byte[] downloaded = await ReadRangePinnedAsync(provider, identity.FileId, blockStart, fetchLength, generation, CancellationToken.None);
            if (downloaded.Length > 0)
            {
                _metrics?.RecordCloudDownload(downloaded.Length);
                await _cache.WriteRangeAsync(identity.AccountId, identity.FileId, blockStart, downloaded, CancellationToken.None);
            }
            return downloaded;
        }, ct);

        stopwatch.Stop();
        _metrics?.RecordCacheRead(remoteBytes.Length, stopwatch.Elapsed.TotalMilliseconds);

        if (remoteBytes.Length == 0) return [];

        int sliceStart = (int)Math.Max(0, offset - blockStart);
        if (sliceStart >= remoteBytes.Length) return [];

        int sliceLen = Math.Min(length, remoteBytes.Length - sliceStart);
        return remoteBytes.AsSpan(sliceStart, sliceLen).ToArray();
    }

    private async Task<byte[]> ReadEncryptedRangeAsync(
        ICloudProvider provider,
        FileIdentity identity,
        long offset,
        int length,
        byte[] masterKey,
        Stopwatch stopwatch,
        CancellationToken ct,
        string? expectedGeneration = null)
    {
        string? generation = ResolveGeneration(identity, expectedGeneration);
        var header = await GetOrFetchHeaderAsync(provider, identity, ct, generation);
        if (offset >= header.PlaintextLength)
        {
            stopwatch.Stop();
            _metrics?.RecordCacheRead(0, stopwatch.Elapsed.TotalMilliseconds);
            return [];
        }

        var plan = _crypto.MapPlaintextRangeToEncryptedRange(offset, length, header.PlaintextLength, header.ChunkPlaintextSize);
        long alignedPlainStart = plan.StartChunkIndex * header.ChunkPlaintextSize;
        long alignedPlainEndExclusive = Math.Min(
            header.PlaintextLength,
            (plan.EndChunkIndex + 1) * header.ChunkPlaintextSize);
        int alignedPlainLen = (int)(alignedPlainEndExclusive - alignedPlainStart);

        string flightKey = $"{MakeFileKey(identity.AccountId, identity.FileId)}:E:{plan.StartChunkIndex}:{plan.EndChunkIndex}:{(generation ?? string.Empty)}";
        byte[] alignedPlaintext = await RunSingleFlightAsync(flightKey, async () =>
        {
            byte[] encSpan = await ReadRangePinnedAsync(provider, identity.FileId, plan.EncryptedOffset, plan.EncryptedLength, generation, CancellationToken.None);
            if (encSpan.Length > 0)
            {
                _metrics?.RecordCloudDownload(encSpan.Length);
            }
            byte[] plain = _crypto.DecryptMappedRange(
                encSpan,
                header,
                plan,
                alignedPlainStart,
                alignedPlainLen,
                masterKey);

            await _cache.WriteRangeAsync(identity.AccountId, identity.FileId, alignedPlainStart, plain, CancellationToken.None);
            return plain;
        }, ct);

        stopwatch.Stop();
        _metrics?.RecordCacheRead(alignedPlaintext.Length, stopwatch.Elapsed.TotalMilliseconds);

        int sliceStart = (int)(offset - alignedPlainStart);
        if (sliceStart >= alignedPlaintext.Length) return [];

        int sliceLen = Math.Min(length, alignedPlaintext.Length - sliceStart);
        return alignedPlaintext.AsSpan(sliceStart, sliceLen).ToArray();
    }

    private Task<EncryptedContainerHeader> GetOrFetchHeaderAsync(
        ICloudProvider provider,
        FileIdentity identity,
        CancellationToken ct,
        string? generation = null)
    {
        string fileKey = MakeFileKey(identity.AccountId, identity.FileId);
        string cacheKey = $"{fileKey}:{(generation ?? string.Empty)}";
        var task = _headerCache.GetOrAdd(cacheKey, _ => FetchHeaderCoreAsync(provider, identity, cacheKey, generation));
        return task.WaitAsync(ct);
    }

    private async Task<EncryptedContainerHeader> FetchHeaderCoreAsync(
        ICloudProvider provider,
        FileIdentity identity,
        string fileKey,
        string? generation = null)
    {
        try
        {
            byte[] headerBytes = await ReadRangePinnedAsync(provider, identity.FileId, 0, _crypto.HeaderSize, generation, CancellationToken.None);
            return _crypto.ParseHeader(headerBytes);
        }
        catch
        {
            _headerCache.TryRemove(fileKey, out _);
            throw;
        }
    }

    private static string? ResolveGeneration(FileIdentity identity, string? expectedGeneration)
        => !string.IsNullOrEmpty(expectedGeneration) ? expectedGeneration : identity.Generation;

    /// <summary>
    /// Reads a range pinned to a specific object generation when the provider is
    /// generation-aware and a generation is present, so bytes from different
    /// object versions are never mixed. Falls back to a plain range read otherwise.
    /// </summary>
    private static Task<byte[]> ReadRangePinnedAsync(
        ICloudProvider provider,
        string fileId,
        long offset,
        int length,
        string? generation,
        CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(generation) && provider is IGenerationAwareCloudProvider generationAware)
            return generationAware.ReadRangeFromGenerationAsync(fileId, offset, length, generation, ct);
        return provider.ReadRangeAsync(fileId, offset, length, ct);
    }

    private Task<byte[]> RunSingleFlightAsync(string key, Func<Task<byte[]>> factory, CancellationToken ct)
    {
        var task = _inFlightBlocks.GetOrAdd(key, _ => ExecuteAndCleanupAsync(key, factory));
        return task.WaitAsync(ct);
    }

    private async Task<byte[]> ExecuteAndCleanupAsync(string key, Func<Task<byte[]>> factory)
    {
        try
        {
            return await factory().ConfigureAwait(false);
        }
        finally
        {
            _inFlightBlocks.TryRemove(key, out _);
        }
    }

    private static string MakeFileKey(string accountId, string fileId) => $"{accountId}:{fileId}";
}
