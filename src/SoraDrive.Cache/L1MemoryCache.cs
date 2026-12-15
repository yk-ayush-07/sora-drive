using System.Buffers;
using System.Collections.Concurrent;

namespace SoraDrive.Cache;

/// <summary>
/// L1 in-memory hot cache: bounded by <see cref="MaxMemoryCacheBytes"/>, thread-safe,
/// LRU + frequency eviction, serves sub-range reads directly from RAM without disk
/// syscalls using <see cref="ArrayPool{T}"/> buffers to avoid GC pressure.
/// </summary>
public sealed class L1MemoryCache : IDisposable
{
    private readonly long _maxBytes;
    private readonly ConcurrentDictionary<string, L1Entry> _entries = new(StringComparer.Ordinal);
    private readonly object _evictionLock = new();

    private long _totalBytes;

    public L1MemoryCache(long maxMemoryCacheBytes = 256L * 1024 * 1024)
    {
        _maxBytes = maxMemoryCacheBytes;
    }

    public long MaxBytes => _maxBytes;
    public long TotalBytes => Interlocked.Read(ref _totalBytes);
    public int Count => _entries.Count;

    public IEnumerable<string> GetKeys() => _entries.Keys;

    /// <summary>Tries to read a sub-range [offset, offset+length) from RAM into <paramref name="buffer"/>.</summary>
    public bool TryReadRange(string key, long offset, int length, Span<byte> buffer)
    {
        if (buffer.IsEmpty || length <= 0) return false;
        if (!_entries.TryGetValue(key, out var entry)) return false;

        lock (entry.Lock)
        {
            if (offset >= entry.Length) return false;
            int copyLen = (int)Math.Min(length, entry.Length - offset);
            entry.Data.AsSpan((int)offset, copyLen).CopyTo(buffer);
            entry.AccessCount++;
            entry.LastAccessUtc = DateTime.UtcNow;
            return copyLen > 0;
        }
    }

    /// <summary>Stores a byte range in RAM (replaces any existing entry for <paramref name="key"/>).</summary>
    public void WriteRange(string key, ReadOnlyMemory<byte> data)
    {
        if (data.IsEmpty) return;

        byte[] buffer = ArrayPool<byte>.Shared.Rent(data.Length);
        data.Span.CopyTo(buffer.AsSpan(0, data.Length));
        var entry = new L1Entry(key, buffer, data.Length);

        lock (_evictionLock)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                lock (existing.Lock)
                {
                    existing.Dispose();
                    Interlocked.Add(ref _totalBytes, -existing.Length);
                }
            }

            _entries[key] = entry;
            Interlocked.Add(ref _totalBytes, data.Length);
        }

        EvictIfNeeded();
    }

    public void Remove(string key)
    {
        if (_entries.TryRemove(key, out var entry))
        {
            entry.Dispose();
            Interlocked.Add(ref _totalBytes, -entry.Length);
        }
    }

    public void Clear()
    {
        foreach (var kvp in _entries)
            kvp.Value.Dispose();
        _entries.Clear();
        Interlocked.Exchange(ref _totalBytes, 0);
    }

    public bool TryGet(string key, out byte[]? data)
    {
        data = null;
        if (_entries.TryGetValue(key, out var entry))
        {
            lock (entry.Lock)
            {
                data = entry.Data.AsSpan(0, entry.Length).ToArray();
                entry.AccessCount++;
                entry.LastAccessUtc = DateTime.UtcNow;
                return true;
            }
        }
        return false;
    }

    public void Touch(string key)
    {
        if (_entries.TryGetValue(key, out var entry))
        {
            lock (entry.Lock)
            {
                entry.AccessCount++;
                entry.LastAccessUtc = DateTime.UtcNow;
            }
        }
    }

    public void AcquireLease(string key)
    {
        if (_entries.TryGetValue(key, out var entry))
        {
            lock (entry.Lock) entry.ActiveLeaseCount++;
        }
    }

    public void ReleaseLease(string key)
    {
        if (_entries.TryGetValue(key, out var entry))
        {
            lock (entry.Lock)
            {
                if (entry.ActiveLeaseCount > 0) entry.ActiveLeaseCount--;
            }
        }
    }

    public void Pin(string key)
    {
        if (_entries.TryGetValue(key, out var entry))
        {
            lock (entry.Lock)
            {
                entry.IsPinned = true;
                entry.Priority = CacheEntryPriority.Pinned;
            }
        }
    }

    public void Unpin(string key)
    {
        if (_entries.TryGetValue(key, out var entry))
        {
            lock (entry.Lock) entry.IsPinned = false;
        }
    }

    public void SetPriority(string key, CacheEntryPriority priority)
    {
        if (_entries.TryGetValue(key, out var entry))
        {
            lock (entry.Lock) entry.Priority = priority;
        }
    }

    public void MarkDirty(string key)
    {
        if (_entries.TryGetValue(key, out var entry))
        {
            lock (entry.Lock) entry.IsDirty = true;
        }
    }

    public void ClearDirty(string key)
    {
        if (_entries.TryGetValue(key, out var entry))
        {
            lock (entry.Lock) entry.IsDirty = false;
        }
    }

    public IReadOnlyList<string> ListDirty()
        => _entries.Where(kvp => kvp.Value.IsDirty).Select(kvp => kvp.Key).ToList();

    public void EvictIfNeeded()
    {
        if (Interlocked.Read(ref _totalBytes) <= _maxBytes) return;

        lock (_evictionLock)
        {
            if (Interlocked.Read(ref _totalBytes) <= _maxBytes) return;

            var ordered = _entries.Values
                .OrderByDescending(EvictionScore)
                .ToList();

            foreach (var entry in ordered)
            {
                if (Interlocked.Read(ref _totalBytes) <= _maxBytes) break;
                lock (entry.Lock)
                {
                    // Strict invariants: never evict pinned, dirty, or leased entries.
                    if (entry.IsPinned || entry.IsDirty || entry.ActiveLeaseCount > 0)
                        continue;
                }

                if (_entries.TryRemove(entry.Key, out var removed))
                {
                    removed.Dispose();
                    Interlocked.Add(ref _totalBytes, -removed.Length);
                }
            }
        }
    }

    private static double EvictionScore(L1Entry e)
    {
        lock (e.Lock)
        {
            double recency = Math.Max(0, DateTime.UtcNow.Subtract(e.LastAccessUtc).TotalMinutes);
            double frequency = e.DecayedFrequency <= 0 ? 1.0 : 1.0 / (e.DecayedFrequency + 1);
            double priority = e.Priority switch
            {
                CacheEntryPriority.Low => 1.0,
                CacheEntryPriority.Normal => 0.5,
                CacheEntryPriority.High => 0.2,
                CacheEntryPriority.Pinned => 0.0,
                _ => 0.5
            };
            return (recency + 1) * frequency * priority;
        }
    }

    public void Dispose()
    {
        Clear();
    }

    private sealed class L1Entry : IDisposable
    {
        public L1Entry(string key, byte[] data, int length)
        {
            Key = key;
            Data = data;
            Length = length;
        }

        public string Key { get; }
        public byte[] Data { get; }
        public int Length { get; }
        public int AccessCount { get; set; }
        public DateTime LastAccessUtc { get; set; } = DateTime.UtcNow;
        public DateTime FirstInsertedUtc { get; } = DateTime.UtcNow;
        public CacheEntryPriority Priority { get; set; } = CacheEntryPriority.Normal;
        public bool IsPinned { get; set; }
        public bool IsDirty { get; set; }
        public int ActiveLeaseCount { get; set; }
        public double DecayedFrequency { get; set; }
        public readonly object Lock = new();

        public void Dispose()
        {
            if (Data != null)
                ArrayPool<byte>.Shared.Return(Data);
        }
    }
}
