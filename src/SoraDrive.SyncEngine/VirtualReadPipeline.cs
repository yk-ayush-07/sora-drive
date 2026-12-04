using System.Collections.Concurrent;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;

namespace SoraDrive.SyncEngine;

/// <summary>
/// Coordinates cache lookup, cloud byte-range streaming, read-ahead alignment,
/// header caching, single-flight deduplication, and optional Seekable AES-256-GCM decryption.
/// </summary>
public sealed class VirtualReadPipeline
{
    private readonly ICacheManager _cache;
    private readonly ISeekableCrypto _crypto;
    private readonly int _alignedFetchSize;
    private readonly ConcurrentDictionary<string, Task<EncryptedContainerHeader>> _headerCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<byte[]>> _inFlightBlocks = new(StringComparer.OrdinalIgnoreCase);

    public VirtualReadPipeline(
        ICacheManager cache,
        ISeekableCrypto crypto,
        int alignedFetchSize = 4 * 1024 * 1024)
    {
        _cache = cache;
        _crypto = crypto;
        _alignedFetchSize = alignedFetchSize;
    }

    public void InvalidateFile(string accountId, string fileId)
    {
        string key = MakeFileKey(accountId, fileId);
        _headerCache.TryRemove(key, out _);
    }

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

        _ = Task.Run(async () =>
        {
            try
            {
                int clampedLen = (int)Math.Min(length, identity.PlaintextSize - nextOffset);
                await ReadPlaintextRangeAsync(provider, identity, nextOffset, clampedLen, masterKey, ct).ConfigureAwait(false);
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
        CancellationToken ct = default)
    {
        if (length <= 0) return [];

        // 1. Check disk LRU cache first (stored in plaintext blocks per account+file)
        byte[]? cached = await _cache.TryReadRangeAsync(identity.AccountId, identity.FileId, offset, length, ct);
        if (cached is not null)
            return cached;

        if (identity.IsEncrypted)
        {
            if (masterKey is null)
                throw new InvalidOperationException("Cannot read encrypted file while vault is locked.");

            return await ReadEncryptedRangeAsync(provider, identity, offset, length, masterKey, ct);
        }

        // 2. Unencrypted file: align fetch to block boundary & deduplicate concurrent downloads
        long blockStart = (offset / _alignedFetchSize) * _alignedFetchSize;
        long alignedEndExclusive = ((offset + length - 1) / _alignedFetchSize + 1) * _alignedFetchSize;
        int fetchLength = (int)Math.Min(int.MaxValue, alignedEndExclusive - blockStart);

        string flightKey = $"{MakeFileKey(identity.AccountId, identity.FileId)}:P:{blockStart}:{fetchLength}";
        byte[] remoteBytes = await RunSingleFlightAsync(flightKey, async () =>
        {
            byte[] downloaded = await provider.ReadRangeAsync(identity.FileId, blockStart, fetchLength, CancellationToken.None);
            if (downloaded.Length > 0)
                await _cache.WriteRangeAsync(identity.AccountId, identity.FileId, blockStart, downloaded, CancellationToken.None);
            return downloaded;
        }, ct);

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
        CancellationToken ct)
    {
        var header = await GetOrFetchHeaderAsync(provider, identity, ct);
        if (offset >= header.PlaintextLength)
            return [];

        var plan = _crypto.MapPlaintextRangeToEncryptedRange(offset, length, header.PlaintextLength, header.ChunkPlaintextSize);
        long alignedPlainStart = plan.StartChunkIndex * header.ChunkPlaintextSize;
        long alignedPlainEndExclusive = Math.Min(
            header.PlaintextLength,
            (plan.EndChunkIndex + 1) * header.ChunkPlaintextSize);
        int alignedPlainLen = (int)(alignedPlainEndExclusive - alignedPlainStart);

        string flightKey = $"{MakeFileKey(identity.AccountId, identity.FileId)}:E:{plan.StartChunkIndex}:{plan.EndChunkIndex}";
        byte[] alignedPlaintext = await RunSingleFlightAsync(flightKey, async () =>
        {
            byte[] encSpan = await provider.ReadRangeAsync(identity.FileId, plan.EncryptedOffset, plan.EncryptedLength, CancellationToken.None);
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

        int sliceStart = (int)(offset - alignedPlainStart);
        if (sliceStart >= alignedPlaintext.Length) return [];

        int sliceLen = Math.Min(length, alignedPlaintext.Length - sliceStart);
        return alignedPlaintext.AsSpan(sliceStart, sliceLen).ToArray();
    }

    private Task<EncryptedContainerHeader> GetOrFetchHeaderAsync(
        ICloudProvider provider,
        FileIdentity identity,
        CancellationToken ct)
    {
        string fileKey = MakeFileKey(identity.AccountId, identity.FileId);
        var task = _headerCache.GetOrAdd(fileKey, _ => FetchHeaderCoreAsync(provider, identity, fileKey));
        return task.WaitAsync(ct);
    }

    private async Task<EncryptedContainerHeader> FetchHeaderCoreAsync(
        ICloudProvider provider,
        FileIdentity identity,
        string fileKey)
    {
        try
        {
            byte[] headerBytes = await provider.ReadRangeAsync(identity.FileId, 0, _crypto.HeaderSize, CancellationToken.None);
            return _crypto.ParseHeader(headerBytes);
        }
        catch
        {
            _headerCache.TryRemove(fileKey, out _);
            throw;
        }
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
