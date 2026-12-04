using System.Collections.Concurrent;
using System.Text.Json;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;

namespace SoraDrive.Cache;

/// <summary>
/// Thread-safe LRU disk cache backed by aligned 4 MiB block files on local disk.
/// </summary>
public sealed class DiskLruCacheManager : ICacheManager, IDisposable
{
    private sealed record BlockEntry(string Key, string FilePath, long SizeBytes, DateTime LastAccessUtc);

    private readonly string _cacheRoot;
    private readonly int _blockSize;
    private readonly long _maxCacheBytes;
    private readonly SemaphoreSlim _evictionLock = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _blockLocks = new();
    private readonly ConcurrentDictionary<string, BlockEntry> _entries = new();

    private long _totalBytes;
    private long _hitBytes;
    private long _missBytes;

    public DiskLruCacheManager(
        string? cacheRoot = null,
        long maxCacheBytes = 2L * 1024 * 1024 * 1024,
        int blockSize = 4 * 1024 * 1024)
    {
        _cacheRoot = cacheRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SoraDrive",
            "Cache");
        _maxCacheBytes = maxCacheBytes;
        _blockSize = blockSize;

        Directory.CreateDirectory(_cacheRoot);
        RebuildIndexFromDisk();
    }

    public async Task<byte[]?> TryReadRangeAsync(
        string accountId,
        string fileId,
        long offset,
        int length,
        CancellationToken ct = default)
    {
        if (length <= 0) return [];

        long startBlock = offset / _blockSize;
        long endBlock = (offset + length - 1) / _blockSize;

        byte[] output = new byte[length];
        int outOffset = 0;

        for (long blockIdx = startBlock; blockIdx <= endBlock; blockIdx++)
        {
            string key = MakeKey(accountId, fileId, blockIdx);
            if (!_entries.TryGetValue(key, out var entry) || !File.Exists(entry.FilePath))
            {
                Interlocked.Add(ref _missBytes, length);
                return null;
            }

            byte[] blockData = await ReadBlockBytesSharedAsync(entry.FilePath, ct);
            _entries[key] = entry with { LastAccessUtc = DateTime.UtcNow };

            long blockStart = blockIdx * _blockSize;
            long copyGlobalStart = Math.Max(blockStart, offset);
            long copyGlobalEnd = Math.Min(blockStart + blockData.Length, offset + length);

            if (copyGlobalEnd <= copyGlobalStart)
            {
                Interlocked.Add(ref _missBytes, length);
                return null;
            }

            int localOffset = (int)(copyGlobalStart - blockStart);
            int copyLen = (int)(copyGlobalEnd - copyGlobalStart);
            blockData.AsSpan(localOffset, copyLen).CopyTo(output.AsSpan(outOffset, copyLen));
            outOffset += copyLen;
        }

        if (outOffset < length)
        {
            // Partial block at EOF: shrink output to actual available cached bytes
            return output[..outOffset];
        }

        Interlocked.Add(ref _hitBytes, output.Length);
        return output;
    }

    public async Task WriteRangeAsync(
        string accountId,
        string fileId,
        long offset,
        ReadOnlyMemory<byte> data,
        CancellationToken ct = default)
    {
        if (data.IsEmpty) return;

        int pos = 0;
        while (pos < data.Length)
        {
            long currentOffset = offset + pos;
            long blockIdx = currentOffset / _blockSize;
            int offsetWithinBlock = (int)(currentOffset % _blockSize);
            int bytesToWrite = Math.Min(_blockSize - offsetWithinBlock, data.Length - pos);

            string blockPath = GetBlockPath(accountId, fileId, blockIdx);
            Directory.CreateDirectory(Path.GetDirectoryName(blockPath)!);

            string key = MakeKey(accountId, fileId, blockIdx);
            var blockLock = _blockLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            await blockLock.WaitAsync(ct);
            try
            {
                byte[] blockBuffer;
                long oldSize = 0;

                if (offsetWithinBlock == 0 && bytesToWrite == _blockSize)
                {
                    blockBuffer = data.Slice(pos, bytesToWrite).ToArray();
                }
                else if (File.Exists(blockPath))
                {
                    byte[] existing = await ReadBlockBytesSharedAsync(blockPath, ct);
                    oldSize = existing.Length;
                    int newLen = Math.Max(existing.Length, offsetWithinBlock + bytesToWrite);
                    blockBuffer = new byte[newLen];
                    existing.CopyTo(blockBuffer, 0);
                    data.Slice(pos, bytesToWrite).Span.CopyTo(blockBuffer.AsSpan(offsetWithinBlock, bytesToWrite));
                }
                else if (offsetWithinBlock == 0)
                {
                    blockBuffer = data.Slice(pos, bytesToWrite).ToArray();
                }
                else
                {
                    // Do not fabricate sparse zero gaps inside a block without preceding bytes
                    pos += bytesToWrite;
                    continue;
                }

                string tmpPath = $"{blockPath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    await File.WriteAllBytesAsync(tmpPath, blockBuffer, ct);
                    File.Move(tmpPath, blockPath, overwrite: true);
                }
                finally
                {
                    if (File.Exists(tmpPath))
                    {
                        try { File.Delete(tmpPath); }
                        catch { }
                    }
                }

                if (_entries.TryGetValue(key, out var prev))
                    oldSize = prev.SizeBytes;

                _entries[key] = new BlockEntry(key, blockPath, blockBuffer.Length, DateTime.UtcNow);
                Interlocked.Add(ref _totalBytes, blockBuffer.Length - oldSize);
            }
            finally
            {
                blockLock.Release();
            }

            pos += bytesToWrite;
        }

        await EvictIfNeededAsync(ct);
    }

    public Task InvalidateFileAsync(string accountId, string fileId, CancellationToken ct = default)
    {
        string fileDir = GetFileDirectory(accountId, fileId);
        foreach (var kvp in _entries.Where(e => e.Key.StartsWith($"{accountId}:{fileId}:", StringComparison.Ordinal)).ToList())
        {
            if (_entries.TryRemove(kvp.Key, out var removed))
            {
                Interlocked.Add(ref _totalBytes, -removed.SizeBytes);
            }
        }

        if (Directory.Exists(fileDir))
            Directory.Delete(fileDir, recursive: true);

        return Task.CompletedTask;
    }

    public async Task EvictIfNeededAsync(CancellationToken ct = default)
    {
        if (Interlocked.Read(ref _totalBytes) <= _maxCacheBytes)
            return;

        await _evictionLock.WaitAsync(ct);
        try
        {
            if (Interlocked.Read(ref _totalBytes) <= _maxCacheBytes)
                return;

            var ordered = _entries.Values.OrderBy(e => e.LastAccessUtc).ToList();
            foreach (var entry in ordered)
            {
                if (Interlocked.Read(ref _totalBytes) <= _maxCacheBytes)
                    break;

                if (_entries.TryRemove(entry.Key, out var removed))
                {
                    if (File.Exists(removed.FilePath))
                        File.Delete(removed.FilePath);
                    Interlocked.Add(ref _totalBytes, -removed.SizeBytes);
                }
            }
        }
        finally
        {
            _evictionLock.Release();
        }
    }

    public Task ClearAsync(CancellationToken ct = default)
    {
        _entries.Clear();
        Interlocked.Exchange(ref _totalBytes, 0);
        if (Directory.Exists(_cacheRoot))
        {
            foreach (var dir in Directory.GetDirectories(_cacheRoot))
                Directory.Delete(dir, recursive: true);
        }
        return Task.CompletedTask;
    }

    public CacheStats GetStats()
    {
        int trackedFiles = _entries.Keys
            .Select(k =>
            {
                int lastColon = k.LastIndexOf(':');
                return lastColon > 0 ? k[..lastColon] : k;
            })
            .Distinct()
            .Count();

        return new CacheStats(
            TotalCacheBytes: Math.Max(0, Interlocked.Read(ref _totalBytes)),
            MaxCacheBytes: _maxCacheBytes,
            CachedChunkCount: _entries.Count,
            TrackedFileCount: trackedFiles,
            CacheHitBytes: Interlocked.Read(ref _hitBytes),
            CacheMissBytes: Interlocked.Read(ref _missBytes));
    }

    private void RebuildIndexFromDisk()
    {
        if (!Directory.Exists(_cacheRoot)) return;
        foreach (string path in Directory.EnumerateFiles(_cacheRoot, "*.blk", SearchOption.AllDirectories))
        {
            var info = new FileInfo(path);
            string rel = Path.GetRelativePath(_cacheRoot, path);
            string[] parts = rel.Split(Path.DirectorySeparatorChar);
            if (parts.Length == 3 && long.TryParse(Path.GetFileNameWithoutExtension(parts[2]), out long blkIdx))
            {
                string key = MakeKey(parts[0], parts[1], blkIdx);
                _entries[key] = new BlockEntry(key, path, info.Length, info.LastAccessTimeUtc);
                Interlocked.Add(ref _totalBytes, info.Length);
            }
        }
    }

    private string GetFileDirectory(string accountId, string fileId)
        => Path.Combine(_cacheRoot, SanitizeSegment(accountId), SanitizeSegment(fileId));

    private string GetBlockPath(string accountId, string fileId, long blockIdx)
        => Path.Combine(GetFileDirectory(accountId, fileId), $"{blockIdx}.blk");

    private static string MakeKey(string accountId, string fileId, long blockIdx)
        => $"{SanitizeSegment(accountId)}:{SanitizeSegment(fileId)}:{blockIdx}";

    private static string SanitizeSegment(string s)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s)))[..16];

    private static async Task<byte[]> ReadBlockBytesSharedAsync(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 65536,
            useAsync: true);
        var bytes = new byte[fs.Length];
        int totalRead = 0;
        while (totalRead < bytes.Length)
        {
            int n = await fs.ReadAsync(bytes.AsMemory(totalRead, bytes.Length - totalRead), ct);
            if (n == 0) break;
            totalRead += n;
        }
        return totalRead == bytes.Length ? bytes : bytes[..totalRead];
    }

    public void Dispose() => _evictionLock.Dispose();
}
