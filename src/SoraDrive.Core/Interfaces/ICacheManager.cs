using SoraDrive.Core.Models;

namespace SoraDrive.Core.Interfaces;

public interface ICacheManager
{
    /// <summary>
    /// Attempts to read an exact byte range [offset, offset + length) from local cache.
    /// Returns null on cache miss (or partial miss).
    /// </summary>
    Task<byte[]?> TryReadRangeAsync(string accountId, string fileId, long offset, int length, CancellationToken ct = default);

    /// <summary>
    /// Stores a contiguous byte range starting at offset into the local cache.
    /// </summary>
    Task WriteRangeAsync(string accountId, string fileId, long offset, ReadOnlyMemory<byte> data, CancellationToken ct = default);

    Task InvalidateFileAsync(string accountId, string fileId, CancellationToken ct = default);
    Task EvictIfNeededAsync(CancellationToken ct = default);
    Task ClearAsync(CancellationToken ct = default);
    CacheStats GetStats();
}
