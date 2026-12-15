using System.Buffers;
using System.Security.Cryptography;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;

namespace SoraDrive.Cache;

/// <summary>
/// Hybrid L1 (RAM) + L2 (NVMe disk) intelligent cache.
///
/// L1 is a bounded in-memory hot cache serving sub-range reads directly from RAM.
/// L2 is a content-addressed block store (<c>cas/&lt;prefix&gt;/&lt;sha256&gt;.chk</c>)
/// providing automatic cross-file deduplication and fast direct block/range access.
///
/// Implements <see cref="ICacheManager"/> so existing callers
/// (<see cref="SoraDrive.SyncEngine.VirtualReadPipeline"/>,
/// <see cref="SoraDrive.SyncEngine.SoraSyncOrchestrator"/>,
/// <see cref="SoraDrive.Cache.Tests.DiskLruCacheTests"/>) continue to work through the
/// same interface while gaining L1/L2 tiering, dedup, compression, pinning, priorities,
/// dirty tracking, and adaptive LRU/LFU eviction.
/// </summary>
public sealed class HybridCacheManager : ICacheManager, IDisposable
{
    private readonly string _cacheRoot;
    private readonly int _blockSize;
    private readonly long _maxCacheBytes;
    private readonly bool _encryptAtRest;
    private readonly byte[]? _encryptionKey;
    private readonly L1MemoryCache _l1;
    private readonly ContentAddressedBlockStore _l2;
    private readonly StorageMetricsCollector? _metrics;

    private long _hitBytes;
    private long _missBytes;
    private long _readBytes;
    private long _writeBytes;

    public HybridCacheManager(
        string? cacheRoot = null,
        long maxCacheBytes = 2L * 1024 * 1024 * 1024,
        long maxMemoryCacheBytes = 256L * 1024 * 1024,
        int blockSize = 4 * 1024 * 1024,
        bool enableCompression = true,
        StorageMetricsCollector? metrics = null,
        byte[]? encryptionKey = null,
        bool encryptAtRest = false)
    {
        _cacheRoot = cacheRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SoraDrive",
            "Cache");
        _maxCacheBytes = maxCacheBytes;
        _blockSize = blockSize > 0 ? blockSize : 4 * 1024 * 1024;
        _encryptionKey = encryptionKey;
        _encryptAtRest = encryptAtRest && encryptionKey is not null;
        _metrics = metrics;

        _l1 = new L1MemoryCache(maxMemoryCacheBytes);
        _l2 = new ContentAddressedBlockStore(Path.Combine(_cacheRoot, "cas"), enableCompression, encryptionKey, _encryptAtRest);
    }

    /// <summary>Construct from a <see cref="SoraDriveConfig"/> (default block size 4 MiB).</summary>
    public HybridCacheManager(SoraDriveConfig config, StorageMetricsCollector? metrics = null,
        byte[]? encryptionKey = null, bool encryptAtRest = false)
        : this(
              cacheRoot: null,
              maxCacheBytes: config.MaxCacheBytes,
              maxMemoryCacheBytes: config.MaxMemoryCacheBytes,
              blockSize: 4 * 1024 * 1024,
              enableCompression: config.EnableCacheCompression,
              metrics: metrics,
              encryptionKey: encryptionKey,
              encryptAtRest: encryptAtRest && config.EncryptCacheAtRest)
    {
    }

    // ---- ICacheManager ----

    public Task<byte[]?> TryReadRangeAsync(
        string accountId,
        string fileId,
        long offset,
        int length,
        CancellationToken ct = default)
    {
        if (length <= 0) return Task.FromResult<byte[]?>([]);
        ct.ThrowIfCancellationRequested();

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        byte[] output = new byte[length];
        int outOffset = 0;

        long startBlock = offset / _blockSize;
        long endBlock = (offset + length - 1) / _blockSize;

        for (long blockIdx = startBlock; blockIdx <= endBlock; blockIdx++)
        {
            ct.ThrowIfCancellationRequested();
            long blockStart = blockIdx * _blockSize;
            long blockEndExclusive = blockStart + _blockSize;
            long copyGlobalStart = Math.Max(blockStart, offset);
            long copyGlobalEnd = Math.Min(blockEndExclusive, offset + length);
            if (copyGlobalEnd <= copyGlobalStart) continue;

            int localOffset = (int)(copyGlobalStart - blockStart);
            int copyLen = (int)(copyGlobalEnd - copyGlobalStart);
            string key = MakeKey(accountId, fileId, blockIdx);

            Span<byte> dest = output.AsSpan(outOffset, copyLen);
            bool found = false;

            // L1: RAM hot cache.
            if (_l1.TryReadRange(key, localOffset, copyLen, dest))
            {
                found = true;
            }
            else
            {
                // L2: content-addressed disk store, direct sub-range read (no full-block copy).
                string? hash = _l2.GetContentHash(accountId, fileId, blockIdx);
                if (hash is not null && _l2.ReadBlockRangeByHash(hash, localOffset, dest))
                {
                    found = true;
                    // Promote the full block to L1 only if it fits comfortably in L1 without trashing,
                    // ensuring L1 always stores complete block-aligned entries starting at offset 0.
                    long fullSize = _l2.GetBlockSize(hash);
                    if (fullSize > 0 && fullSize <= _l1.MaxBytes / 4)
                    {
                        byte[] fullBlock = ArrayPool<byte>.Shared.Rent((int)fullSize);
                        try
                        {
                            if (_l2.ReadBlockRangeByHash(hash, 0, fullBlock.AsSpan(0, (int)fullSize)))
                            {
                                _l1.WriteRange(key, fullBlock.AsMemory(0, (int)fullSize));
                            }
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(fullBlock);
                        }
                    }
                }
            }

            if (!found)
            {
                stopwatch.Stop();
                Interlocked.Add(ref _missBytes, length);
                RecordMiss(length, stopwatch.Elapsed.TotalMilliseconds);
                return Task.FromResult<byte[]?>(null);
            }

            outOffset += copyLen;
        }

        stopwatch.Stop();
        Interlocked.Add(ref _hitBytes, output.Length);
        Interlocked.Add(ref _readBytes, output.Length);
        RecordHit(output.Length, stopwatch.Elapsed.TotalMilliseconds);
        return Task.FromResult<byte[]?>(output);
    }

    public async Task WriteRangeAsync(
        string accountId,
        string fileId,
        long offset,
        ReadOnlyMemory<byte> data,
        CancellationToken ct = default)
    {
        if (data.IsEmpty) return;
        ct.ThrowIfCancellationRequested();

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        int pos = 0;
        while (pos < data.Length)
        {
            ct.ThrowIfCancellationRequested();
            long currentOffset = offset + pos;
            long blockIdx = currentOffset / _blockSize;
            int offsetWithinBlock = (int)(currentOffset % _blockSize);
            int bytesToWrite = Math.Min(_blockSize - offsetWithinBlock, data.Length - pos);

            string key = MakeKey(accountId, fileId, blockIdx);
            byte[] blockData;

            if (offsetWithinBlock == 0 && bytesToWrite == _blockSize)
            {
                blockData = data.Slice(pos, bytesToWrite).ToArray();
            }
            else
            {
                // Read-modify-write: assemble full block from L1/L2 then overlay.
                byte[] existing = await ReadBlockAsync(accountId, fileId, blockIdx, ct);
                int newLen = Math.Max(existing.Length, offsetWithinBlock + bytesToWrite);
                blockData = new byte[newLen];
                if (existing.Length > 0)
                    existing.AsSpan(0, existing.Length).CopyTo(blockData);
                data.Slice(pos, bytesToWrite).Span.CopyTo(blockData.AsSpan(offsetWithinBlock, bytesToWrite));
            }

            // L1
            _l1.WriteRange(key, blockData);

            // L2 content-addressed (dedup by SHA-256)
            _l2.WriteBlock(accountId, fileId, blockIdx, blockData);

            Interlocked.Add(ref _writeBytes, blockData.Length);
            pos += bytesToWrite;
        }

        stopwatch.Stop();
        RecordWrite(data.Length, stopwatch.Elapsed.TotalMilliseconds);

        await EvictIfNeededAsync(ct);
    }

    public Task InvalidateFileAsync(string accountId, string fileId, CancellationToken ct = default)
    {
        string prefix = $"{accountId}:{fileId}:";
        foreach (var key in _l1.GetKeys().Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
        {
            _l1.Remove(key);
        }

        foreach (var kvp in _l2.ListFileBlockMappings().Where(kvp => kvp.Key.StartsWith(prefix, StringComparison.Ordinal)).ToList())
        {
            _l2.RemoveFileBlockMapping(kvp.Key);
        }

        return Task.CompletedTask;
    }

    public Task EvictIfNeededAsync(CancellationToken ct = default)
    {
        // L1 eviction (memory bound).
        _l1.EvictIfNeeded();

        // L2 eviction: cold clean unpinned blocks, respecting disk-space safety floor.
        _l2.EvictColdCleanUnpinned(_maxCacheBytes, 2L * 1024 * 1024 * 1024);

        return Task.CompletedTask;
    }

    public Task ClearAsync(CancellationToken ct = default)
    {
        _l1.Clear();
        _l2.Clear();
        Interlocked.Exchange(ref _hitBytes, 0);
        Interlocked.Exchange(ref _missBytes, 0);
        Interlocked.Exchange(ref _readBytes, 0);
        Interlocked.Exchange(ref _writeBytes, 0);
        return Task.CompletedTask;
    }

    public CacheStats GetStats()
    {
        return new CacheStats(
            TotalCacheBytes: _l1.TotalBytes + _l2.TotalBytes,
            MaxCacheBytes: _maxCacheBytes,
            CachedChunkCount: _l1.Count + _l2.BlockCount,
            TrackedFileCount: _l2.ListFileBlockMappings().Count,
            CacheHitBytes: Interlocked.Read(ref _hitBytes),
            CacheMissBytes: Interlocked.Read(ref _missBytes));
    }

    /// <summary>Verifies integrity of every cached block, purging any that fail authentication.</summary>
    public ContentAddressedBlockStore.CacheIntegrityReport VerifyAllBlocks()
        => _l2.VerifyAllBlocks();

    /// <summary>Verifies the integrity of a single cached block.</summary>
    public bool VerifyBlockIntegrity(string contentHash)
        => _l2.VerifyBlockIntegrity(contentHash);

    /// <summary>Securely deletes a block by overwriting on-disk bytes before removal.</summary>
    public void SecureDeleteBlock(string contentHash, bool overwriteWithRandom = true)
        => _l2.SecureDeleteBlock(contentHash, overwriteWithRandom);

    // ---- Pinning / cache-warming API ----

    public Task PinAsync(string accountId, string fileId, long blockIndex, CancellationToken ct = default)
    {
        string key = MakeKey(accountId, fileId, blockIndex);
        _l1.Pin(key);
        string? hash = _l2.GetContentHash(accountId, fileId, blockIndex);
        if (hash is not null) _l2.Pin(hash);
        return Task.CompletedTask;
    }

    public Task UnpinAsync(string accountId, string fileId, long blockIndex, CancellationToken ct = default)
    {
        string key = MakeKey(accountId, fileId, blockIndex);
        _l1.Unpin(key);
        string? hash = _l2.GetContentHash(accountId, fileId, blockIndex);
        if (hash is not null) _l2.Unpin(hash);
        return Task.CompletedTask;
    }

    public Task SetPriorityAsync(string accountId, string fileId, long blockIndex, CacheEntryPriority priority, CancellationToken ct = default)
    {
        string key = MakeKey(accountId, fileId, blockIndex);
        _l1.SetPriority(key, priority);
        string? hash = _l2.GetContentHash(accountId, fileId, blockIndex);
        if (hash is not null) _l2.SetPriority(hash, priority);
        return Task.CompletedTask;
    }

    public Task MarkDirtyAsync(string accountId, string fileId, long blockIndex, CancellationToken ct = default)
    {
        string key = MakeKey(accountId, fileId, blockIndex);
        _l1.MarkDirty(key);
        string? hash = _l2.GetContentHash(accountId, fileId, blockIndex);
        if (hash is not null) _l2.MarkDirty(hash);
        return Task.CompletedTask;
    }

    public Task ClearDirtyAsync(string accountId, string fileId, long blockIndex, CancellationToken ct = default)
    {
        string key = MakeKey(accountId, fileId, blockIndex);
        _l1.ClearDirty(key);
        string? hash = _l2.GetContentHash(accountId, fileId, blockIndex);
        if (hash is not null) _l2.ClearDirty(hash);
        return Task.CompletedTask;
    }

    public IReadOnlyList<string> ListDirtyEntries()
    {
        var dirty = new List<string>(_l1.ListDirty());
        foreach (var hash in _l2.ListDirty())
        {
            foreach (var kvp in _l2.ListFileBlockMappings())
            {
                if (string.Equals(kvp.Value, hash, StringComparison.OrdinalIgnoreCase))
                    dirty.Add(kvp.Key);
            }
        }
        return dirty;
    }

    /// <summary>Fast direct sub-block read: L1 first, then L2 disk (no full-block copy).</summary>
    public bool ReadBlockRangeAsync(string accountId, string fileId, long blockIndex, long offsetInBlock, Span<byte> buffer)
    {
        string key = MakeKey(accountId, fileId, blockIndex);
        if (_l1.TryReadRange(key, (int)offsetInBlock, buffer.Length, buffer))
            return true;

        string? hash = _l2.GetContentHash(accountId, fileId, blockIndex);
        if (hash is not null)
            return _l2.ReadBlockRangeByHash(hash, offsetInBlock, buffer);

        return false;
    }

    // ---- internals ----

    private Task<byte[]> ReadBlockAsync(string accountId, string fileId, long blockIdx, CancellationToken ct)
    {
        string key = MakeKey(accountId, fileId, blockIdx);
        if (_l1.TryGet(key, out var cached))
            return Task.FromResult(cached ?? []);

        string? hash = _l2.GetContentHash(accountId, fileId, blockIdx);
        if (hash is not null)
        {
            long size = _l2.GetBlockSize(hash);
            if (size > 0)
            {
                byte[] buf = new byte[size];
                if (_l2.ReadBlockRangeByHash(hash, 0, buf))
                    return Task.FromResult(buf);
            }
        }

        return Task.FromResult(Array.Empty<byte>());
    }

    private static string MakeKey(string accountId, string fileId, long blockIdx)
        => $"{SanitizeSegment(accountId)}:{SanitizeSegment(fileId)}:{blockIdx}";

    private static string SanitizeSegment(string s)
        => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s)))[..16];

    private void RecordHit(long bytes, double latencyMs)
    {
        _metrics?.RecordCacheRead(bytes, latencyMs);
    }

    private void RecordMiss(long bytes, double latencyMs)
    {
        _metrics?.RecordCacheMiss(bytes);
    }

    private void RecordWrite(long bytes, double latencyMs)
    {
        _metrics?.RecordCacheWrite(bytes, latencyMs);
    }

    public void Dispose()
    {
        _l1.Dispose();
        _l2.Dispose();
    }
}
