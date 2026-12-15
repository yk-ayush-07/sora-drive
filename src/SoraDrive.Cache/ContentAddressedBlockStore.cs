using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SoraDrive.Core.Models;

namespace SoraDrive.Cache;

/// <summary>
/// Content-addressed block store (L2 disk layer). Blocks are stored under
/// <c>cas/&lt;2-hex-prefix&gt;/&lt;sha256&gt;.chk</c> so identical blocks shared by
/// multiple files are stored exactly once (automatic cross-file deduplication).
///
/// Optional fast compression (<see cref="CompressionLevel.Fastest"/>) is applied with an
/// automatic compressibility check: if the compressed sample is &gt;= 85% of the input
/// size the block is stored raw (typical for encrypted/media/game-pak data).
/// </summary>
public sealed class ContentAddressedBlockStore : IDisposable
{
    private const double CompressibilitySkipRatio = 0.85;
    private const string EncryptedMagic = "SENC"; // on-disk magic for AES-256-GCM encrypted blocks
    private const int NonceSize = 12; // AES-GCM nonce
    private const int TagSize = 16; // AES-GCM authentication tag

    private readonly string _root;
    private readonly bool _enableCompression;
    private readonly byte[]? _encryptionKey; // 32-byte AES-256-GCM key (null = plaintext storage)
    private readonly bool _encryptAtRest;
    private readonly ConcurrentDictionary<string, CacheEntryMetadata> _metadata = new();
    private readonly ConcurrentDictionary<string, int> _refCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _fileBlockToHash = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();
    private readonly object _indexSaveLock = new();

    private string IndexFilePath => Path.Combine(_root, "cas-index.json");

    private sealed class CasIndex
    {
        public Dictionary<string, string> Mappings { get; set; } = new();
        public List<string> Pinned { get; set; } = [];
        public List<string> Dirty { get; set; } = [];
    }
    private readonly object _statsLock = new();

    private long _totalBytes; // on-disk bytes of unique CAS blobs

    /// <summary>
    /// Creates a content-addressed block store. When <paramref name="encryptAtRest"/> is true and
    /// <paramref name="encryptionKey"/> is provided, every L2 block is encrypted at rest with
    /// AES-256-GCM ([SENC][nonce][tag][ciphertext]) authenticating the content hash as AAD.
    /// </summary>
    public ContentAddressedBlockStore(
        string? cacheRoot = null,
        bool enableCompression = true,
        byte[]? encryptionKey = null,
        bool encryptAtRest = false)
    {
        _root = cacheRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SoraDrive",
            "Cache",
            "cas");
        _enableCompression = enableCompression;
        _encryptionKey = encryptionKey;
        _encryptAtRest = encryptAtRest && encryptionKey is not null;
        Directory.CreateDirectory(_root);
        RebuildIndexFromDisk();
    }

    /// <summary>Total on-disk bytes consumed by unique CAS blobs.</summary>
    public long TotalBytes => Interlocked.Read(ref _totalBytes);

    /// <summary>Number of unique CAS blocks tracked.</summary>
    public int BlockCount => _metadata.Count;

    /// <summary>Free disk space on the cache volume.</summary>
    public long GetFreeDiskSpaceBytes()
    {
        try
        {
            string fullRoot = Path.GetFullPath(_root);
            var drive = new DriveInfo(Path.GetPathRoot(fullRoot) ?? "C:\\");
            return drive.AvailableFreeSpace;
        }
        catch { return long.MaxValue; }
    }

    /// <summary>Maps a file block (accountId:fileId:blockIdx) to its content hash.</summary>
    public string? GetContentHash(string accountId, string fileId, long blockIndex)
    {
        string key = MakeFileBlockKey(accountId, fileId, blockIndex);
        return _fileBlockToHash.TryGetValue(key, out var hash) ? hash : null;
    }

    /// <summary>
    /// Reads a sub-range of a CAS block directly into <paramref name="buffer"/> without
    /// reading or copying the whole block. Returns true if the block was found.
    /// </summary>
    public bool ReadBlockRange(
        string accountId,
        string fileId,
        long blockIndex,
        long offsetInBlock,
        Span<byte> buffer)
    {
        if (buffer.IsEmpty) return false;
        string? hash = GetContentHash(accountId, fileId, blockIndex);
        if (hash is null) return false;

        return ReadBlockRangeByHash(hash, offsetInBlock, buffer);
    }

    /// <summary>Reads a sub-range of a CAS block identified by content hash.</summary>
    public bool ReadBlockRangeByHash(string contentHash, long offsetInBlock, Span<byte> buffer)
    {
        if (buffer.IsEmpty) return false;
        string path = BlockPath(contentHash);
        if (!File.Exists(path)) return false;

        CacheEntryMetadata meta = GetMetadata(contentHash);
        UpdateAccess(meta);

        try
        {
            if (meta.IsEncrypted)
            {
                return ReadEncryptedBlockRange(contentHash, path, meta, offsetInBlock, buffer);
            }

            if (meta.IsCompressed)
            {
                // Compressed blocks must be fully decompressed before slicing a sub-range.
                byte[] stored = File.ReadAllBytes(path);
                byte[] decompressed = Decompress(stored);
                long available = Math.Max(0, decompressed.Length - offsetInBlock);
                int copyLen = (int)Math.Min(buffer.Length, available);
                if (copyLen <= 0) return false;
                decompressed.AsSpan((int)offsetInBlock, copyLen).CopyTo(buffer);
                return true;
            }

            using var fs = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                useAsync: false);

            long sourceLength = meta.SizeBytes;
            if (offsetInBlock >= sourceLength) return false;

            int toRead = (int)Math.Min(buffer.Length, sourceLength - offsetInBlock);
            int totalRead = 0;
            while (totalRead < toRead)
            {
                int n = RandomAccess.Read(fs.SafeFileHandle, buffer.Slice(totalRead, toRead - totalRead), offsetInBlock + totalRead);
                if (n == 0) break;
                totalRead += n;
            }
            return totalRead > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Reads a sub-range from an AES-256-GCM encrypted block. On authentication failure
    /// (tamper/bitrot/key mismatch) the corrupted block is purged and the method returns
    /// false so callers treat it as a cache miss and re-fetch verified bytes.
    /// </summary>
    private bool ReadEncryptedBlockRange(
        string contentHash,
        string path,
        CacheEntryMetadata meta,
        long offsetInBlock,
        Span<byte> buffer)
    {
        byte[] package;
        try
        {
            package = File.ReadAllBytes(path);
        }
        catch
        {
            return false;
        }

        // Validate package framing: [SENC 4B][nonce 12B][tag 16B][ciphertext...]
        if (package.Length < 4 + NonceSize + TagSize)
        {
            PurgeBlock(contentHash);
            return false;
        }

        if (package[0] != (byte)'S' || package[1] != (byte)'E' ||
            package[2] != (byte)'N' || package[3] != (byte)'C')
        {
            // Not a valid encrypted package - treat as corrupted.
            PurgeBlock(contentHash);
            return false;
        }

        byte[] nonce = package.AsSpan(4, NonceSize).ToArray();
        byte[] tag = package.AsSpan(4 + NonceSize, TagSize).ToArray();
        byte[] ciphertext = package.AsSpan(4 + NonceSize + TagSize).ToArray();

        byte[] plaintext = new byte[ciphertext.Length];
        byte[] aad = ComputeHashBytes(contentHash);

        try
        {
            using var aes = new AesGcm(_encryptionKey!, TagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
        }
        catch (CryptographicException)
        {
            // Authentication failed: block was swapped, truncated, or bitrotted.
            // NEVER return corrupted bytes. Purge and report a cache miss.
            PurgeBlock(contentHash);
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(tag);
            CryptographicOperations.ZeroMemory(ciphertext);
            CryptographicOperations.ZeroMemory(aad);
        }

        long available = Math.Max(0, plaintext.Length - offsetInBlock);
        int copyLen = (int)Math.Min(buffer.Length, available);
        if (copyLen <= 0) return false;
        plaintext.AsSpan((int)offsetInBlock, copyLen).CopyTo(buffer);
        CryptographicOperations.ZeroMemory(plaintext);
        return true;
    }

    /// <summary>
    /// Purges a corrupted/tampered block: deletes the .chk file, drops its metadata,
    /// releases its refcount, and removes all file-block mappings that referenced it.
    /// </summary>
    private void PurgeBlock(string contentHash)
    {
        try
        {
            string path = BlockPath(contentHash);
            if (File.Exists(path))
            {
                try { File.Delete(path); } catch { }
            }
        }
        catch { }

        if (_metadata.TryRemove(contentHash, out var meta))
        {
            Interlocked.Add(ref _totalBytes, -(meta.IsCompressed ? meta.CompressedSizeBytes : meta.SizeBytes));
        }
        _refCounts.TryRemove(contentHash, out _);
        RemoveFileBlockMappingsForHash(contentHash);
    }

    /// <summary>
    /// Writes a block content-addressed by its SHA-256. If the same content already
    /// exists, the refcount is incremented and no new blob is written (dedup).
    /// Returns the content hash used as the storage key.
    /// </summary>
    public string WriteBlock(string accountId, string fileId, long blockIndex, ReadOnlyMemory<byte> data)
    {
        if (data.IsEmpty) throw new ArgumentException("Data must not be empty.", nameof(data));

        string hash = ComputeHash(data.Span);
        string path = BlockPath(hash);

        bool alreadyExists;
        lock (_statsLock)
        {
            alreadyExists = _refCounts.ContainsKey(hash);
        }

        if (!alreadyExists)
        {
            string dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);

            byte[] toStore;
            bool isCompressed;
            long compressedSize;

            if (_encryptAtRest)
            {
                // Encrypt the plaintext block with AES-256-GCM, authenticating the content
                // hash as AAD so block swaps, truncation, or bitrot fail decryption immediately.
                byte[] plaintext = data.ToArray();
                byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
                byte[] ciphertext = new byte[plaintext.Length];
                byte[] tag = new byte[TagSize];
                byte[] aad = ComputeHashBytes(hash);

                using var aes = new AesGcm(_encryptionKey!, TagSize);
                aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);

                // Capture base64 metadata + plaintext hash before zeroing sensitive material.
                string nonceB64 = Convert.ToBase64String(nonce);
                string tagB64 = Convert.ToBase64String(tag);
                string plaintextHashB64 = Convert.ToBase64String(SHA256.HashData(data.Span));

                // On-disk package: [SENC][nonce 12B][tag 16B][ciphertext...]
                byte[] magic = Encoding.ASCII.GetBytes(EncryptedMagic);
                toStore = new byte[magic.Length + NonceSize + TagSize + ciphertext.Length];
                Buffer.BlockCopy(magic, 0, toStore, 0, magic.Length);
                Buffer.BlockCopy(nonce, 0, toStore, magic.Length, NonceSize);
                Buffer.BlockCopy(tag, 0, toStore, magic.Length + NonceSize, TagSize);
                Buffer.BlockCopy(ciphertext, 0, toStore, magic.Length + NonceSize + TagSize, ciphertext.Length);

                CryptographicOperations.ZeroMemory(plaintext);
                CryptographicOperations.ZeroMemory(aad);
                CryptographicOperations.ZeroMemory(nonce);
                CryptographicOperations.ZeroMemory(tag);
                CryptographicOperations.ZeroMemory(ciphertext);

                isCompressed = false;
                compressedSize = 0;

                string tmpPath = $"{path}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllBytes(tmpPath, toStore);
                    File.Move(tmpPath, path, overwrite: true);
                }
                finally
                {
                    if (File.Exists(tmpPath))
                    {
                        try { File.Delete(tmpPath); } catch { }
                    }
                }

                lock (_statsLock)
                {
                    long added = toStore.Length;
                    _totalBytes += added;
                    _metadata[hash] = new CacheEntryMetadata
                    {
                        Key = hash,
                        ContentHash = hash,
                        SizeBytes = data.Length,
                        IsCompressed = false,
                        CompressedSizeBytes = 0,
                        IsEncrypted = true,
                        NonceBase64 = nonceB64,
                        TagBase64 = tagB64,
                        PlaintextHashBase64 = plaintextHashB64,
                        FirstInsertedUtc = DateTime.UtcNow,
                        LastAccessUtc = DateTime.UtcNow,
                    };
                    _refCounts[hash] = 1;
                }
            }
            else
            {
                toStore = PrepareStorage(data.Span, out isCompressed, out compressedSize);
                string tmpPath = $"{path}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllBytes(tmpPath, toStore);
                    File.Move(tmpPath, path, overwrite: true);
                }
                finally
                {
                    if (File.Exists(tmpPath))
                    {
                        try { File.Delete(tmpPath); } catch { }
                    }
                }

                lock (_statsLock)
                {
                    long added = toStore.Length;
                    _totalBytes += added;
                    _metadata[hash] = new CacheEntryMetadata
                    {
                        Key = hash,
                        ContentHash = hash,
                        SizeBytes = data.Length,
                        IsCompressed = isCompressed,
                        CompressedSizeBytes = compressedSize,
                        FirstInsertedUtc = DateTime.UtcNow,
                        LastAccessUtc = DateTime.UtcNow,
                    };
                    _refCounts[hash] = 1;
                }
            }
        }
        else
        {
            lock (_statsLock)
            {
                _refCounts[hash] = _refCounts.GetValueOrDefault(hash, 0) + 1;
                if (_metadata.TryGetValue(hash, out var meta))
                {
                    meta.AccessCount++;
                    meta.LastAccessUtc = DateTime.UtcNow;
                }
            }
        }

        string fileBlockKey = MakeFileBlockKey(accountId, fileId, blockIndex);
        bool mappingExisted = _fileBlockToHash.TryGetValue(fileBlockKey, out string? existingBefore);
        string? previousHash = _fileBlockToHash.GetOrAdd(fileBlockKey, hash);
        if (!string.Equals(previousHash, hash, StringComparison.OrdinalIgnoreCase))
        {
            // Block remapped to different content: release the old hash refcount.
            if (previousHash is not null)
                ReleaseHashRef(previousHash);
            _fileBlockToHash[fileBlockKey] = hash;
        }

        // Persist the file-block -> hash mapping so a fresh store instance over
        // this directory (app restart / crash recovery) can still resolve blocks.
        if (!mappingExisted || !string.Equals(existingBefore, hash, StringComparison.OrdinalIgnoreCase))
            SaveCasIndex();

        return hash;
    }

    /// <summary>Increment the active lease count for a block (reference-counted lease).</summary>
    public void AcquireLease(string accountId, string fileId, long blockIndex)
    {
        string? hash = GetContentHash(accountId, fileId, blockIndex);
        if (hash is null) return;
        AcquireLeaseByHash(hash);
    }

    public void AcquireLeaseByHash(string contentHash)
    {
        if (_metadata.TryGetValue(contentHash, out var meta))
            meta.ActiveLeaseCount++;
    }

    /// <summary>Release an active lease for a block.</summary>
    public void ReleaseLease(string accountId, string fileId, long blockIndex)
    {
        string? hash = GetContentHash(accountId, fileId, blockIndex);
        if (hash is null) return;
        if (_metadata.TryGetValue(hash, out var meta) && meta.ActiveLeaseCount > 0)
            meta.ActiveLeaseCount--;
    }

    /// <summary>Pin a block so it is never evicted.</summary>
    public void Pin(string contentHash)
    {
        if (_metadata.TryGetValue(contentHash, out var meta))
        {
            meta.IsPinned = true;
            meta.Priority = CacheEntryPriority.Pinned;
            SaveCasIndex();
        }
    }

    /// <summary>Unpin a block.</summary>
    public void Unpin(string contentHash)
    {
        if (_metadata.TryGetValue(contentHash, out var meta))
        {
            meta.IsPinned = false;
            SaveCasIndex();
        }
    }

    /// <summary>Set the eviction priority of a block.</summary>
    public void SetPriority(string contentHash, CacheEntryPriority priority)
    {
        if (_metadata.TryGetValue(contentHash, out var meta))
            meta.Priority = priority;
    }

    /// <summary>Mark a block dirty (dirty blocks are never evicted).</summary>
    public void MarkDirty(string contentHash)
    {
        if (_metadata.TryGetValue(contentHash, out var meta))
        {
            meta.IsDirty = true;
            SaveCasIndex();
        }
    }

    /// <summary>Clear the dirty flag on a block.</summary>
    public void ClearDirty(string contentHash)
    {
        if (_metadata.TryGetValue(contentHash, out var meta))
        {
            meta.IsDirty = false;
            SaveCasIndex();
        }
    }

    /// <summary>Returns hashes of all dirty blocks.</summary>
    public IReadOnlyList<string> ListDirty()
        => _metadata.Where(kvp => kvp.Value.IsDirty).Select(kvp => kvp.Key).ToList();

    /// <summary>Returns all file-block -> content-hash mappings.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> ListFileBlockMappings()
        => _fileBlockToHash.ToList();

    /// <summary>Removes a file-block mapping (releases its content-hash refcount).</summary>
    public void RemoveFileBlockMapping(string fileBlockKey)
    {
        if (_fileBlockToHash.TryRemove(fileBlockKey, out var hash))
        {
            ReleaseHashRef(hash);
            SaveCasIndex();
        }
    }

    /// <summary>Returns the on-disk size of a CAS block.</summary>
    public long GetBlockSize(string contentHash)
    {
        if (_metadata.TryGetValue(contentHash, out var meta))
            return meta.SizeBytes;
        return 0;
    }

    /// <summary>Clears all CAS blocks and metadata from disk.</summary>
    public void Clear()
    {
        foreach (var kvp in _metadata.ToList())
        {
            string path = BlockPath(kvp.Key);
            if (File.Exists(path))
            {
                try { File.Delete(path); } catch { }
            }
        }
        _metadata.Clear();
        _refCounts.Clear();
        _fileBlockToHash.Clear();
        try { if (File.Exists(IndexFilePath)) File.Delete(IndexFilePath); } catch { }
        Interlocked.Exchange(ref _totalBytes, 0);
        if (Directory.Exists(_root))
        {
            foreach (var dir in Directory.GetDirectories(_root))
                Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// Evicts cold, clean, unpinned blocks with no active leases until the max byte cap
    /// and the disk-space safety floor are satisfied. File-block mappings referencing
    /// evicted blocks are dropped (those blocks are re-fetched from cloud on next read).
    /// Returns the number of blocks evicted.
    /// </summary>
    public int EvictColdCleanUnpinned(long maxBytes, long minFreeDiskSpaceBytes)
    {
        bool diskPressure = GetFreeDiskSpaceBytes() < minFreeDiskSpaceBytes;

        int evicted = 0;
        var candidates = _metadata
            .Where(kvp =>
                !kvp.Value.IsPinned &&
                !kvp.Value.IsDirty &&
                kvp.Value.ActiveLeaseCount == 0)
            .Select(kvp => kvp.Value)
            .OrderByDescending(m => EvictionScore(m))
            .ToList();

        foreach (var meta in candidates)
        {
            bool underCap = Interlocked.Read(ref _totalBytes) <= maxBytes;
            bool diskOk = !diskPressure || GetFreeDiskSpaceBytes() >= minFreeDiskSpaceBytes;
            if (underCap && diskOk) break;

            string hash = meta.ContentHash;
            if (_metadata.TryRemove(hash, out var removed))
            {
                // Drop all file-block mappings that referenced this blob.
                RemoveFileBlockMappingsForHash(hash);
                _refCounts.TryRemove(hash, out _);

                string path = BlockPath(hash);
                if (File.Exists(path))
                {
                    try { File.Delete(path); } catch { }
                }
                Interlocked.Add(ref _totalBytes, -(removed.IsCompressed ? removed.CompressedSizeBytes : removed.SizeBytes));
                evicted++;
            }
        }

        return evicted;
    }

    private void RemoveFileBlockMappingsForHash(string hash)
    {
        bool removedAny = false;
        foreach (var kvp in _fileBlockToHash.Where(kvp => string.Equals(kvp.Value, hash, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            removedAny |= _fileBlockToHash.TryRemove(kvp.Key, out _);
        }
        if (removedAny)
            SaveCasIndex();
    }

    public CacheStats GetStats()
    {
        lock (_statsLock)
        {
            long hits = _metadata.Values.Sum(m => m.AccessCount);
            return new CacheStats(
                TotalCacheBytes: Interlocked.Read(ref _totalBytes),
                MaxCacheBytes: 0, // managed by HybridCacheManager
                CachedChunkCount: _metadata.Count,
                TrackedFileCount: _fileBlockToHash.Count,
                CacheHitBytes: 0,
                CacheMissBytes: 0);
        }
    }

    /// <summary>Verifies the integrity of a single cached block.</summary>
    /// <returns>true if the block authenticates correctly; false if it is missing, corrupt,
    /// or was purged due to tamper detection.</returns>
    public bool VerifyBlockIntegrity(string contentHash)
    {
        string path = BlockPath(contentHash);
        if (!File.Exists(path)) return false;

        if (!_metadata.TryGetValue(contentHash, out var meta)) return false;

        if (!meta.IsEncrypted)
        {
            // Plaintext block: verify it exists and size matches metadata.
            try { return new FileInfo(path).Length == meta.SizeBytes; }
            catch { return false; }
        }

        // Encrypted block: attempt a full decrypt with AAD = content hash.
        byte[] package;
        try { package = File.ReadAllBytes(path); }
        catch { return false; }

        if (package.Length < 4 + NonceSize + TagSize) return false;
        if (package[0] != (byte)'S' || package[1] != (byte)'E' ||
            package[2] != (byte)'N' || package[3] != (byte)'C') return false;

        byte[] nonce = package.AsSpan(4, NonceSize).ToArray();
        byte[] tag = package.AsSpan(4 + NonceSize, TagSize).ToArray();
        byte[] ciphertext = package.AsSpan(4 + NonceSize + TagSize).ToArray();
        byte[] plaintext = new byte[ciphertext.Length];
        byte[] aad = ComputeHashBytes(contentHash);

        try
        {
            using var aes = new AesGcm(_encryptionKey!, TagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
            return true;
        }
        catch (CryptographicException)
        {
            // Tamper detected: purge and report failure.
            PurgeBlock(contentHash);
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(tag);
            CryptographicOperations.ZeroMemory(ciphertext);
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(aad);
        }
    }

    /// <summary>Report of an integrity verification pass over all cached blocks.</summary>
    public sealed class CacheIntegrityReport
    {
        public int TotalBlocks { get; set; }
        public int Verified { get; set; }
        public int CorruptedPurged { get; set; }
        public List<string> PurgedHashes { get; set; } = new();
    }

    /// <summary>Verifies integrity of every cached block, purging any that fail authentication.</summary>
    public CacheIntegrityReport VerifyAllBlocks()
    {
        var report = new CacheIntegrityReport();
        var hashes = _metadata.Keys.ToList();

        foreach (string hash in hashes)
        {
            report.TotalBlocks++;
            if (VerifyBlockIntegrity(hash))
                report.Verified++;
            else
            {
                report.CorruptedPurged++;
                report.PurgedHashes.Add(hash);
            }
        }

        return report;
    }

    /// <summary>
    /// Securely deletes a block by overwriting its on-disk bytes with random data (or zeros)
    /// before <see cref="File.Delete"/> so sensitive plaintext/ciphertext is not recoverable
    /// from free space. Only meaningful when encryption-at-rest is enabled.
    /// </summary>
    public void SecureDeleteBlock(string contentHash, bool overwriteWithRandom = true)
    {
        if (!_metadata.TryGetValue(contentHash, out var meta)) return;

        string path = BlockPath(contentHash);
        if (File.Exists(path))
        {
            try
            {
                long length = new FileInfo(path).Length;
                byte[] scrub = RandomNumberGenerator.GetBytes((int)Math.Min(length, 4 * 1024 * 1024));
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
                long remaining = length;
                while (remaining > 0)
                {
                    int chunk = (int)Math.Min(scrub.Length, remaining);
                    if (!overwriteWithRandom) Array.Clear(scrub, 0, chunk);
                    fs.Write(scrub, 0, chunk);
                    remaining -= chunk;
                }
                fs.SetLength(0);
                fs.Flush(true);
            }
            catch { /* best-effort scrub */ }
            try { File.Delete(path); } catch { }
        }

        if (_metadata.TryRemove(contentHash, out var removed))
        {
            Interlocked.Add(ref _totalBytes, -(removed.IsCompressed ? removed.CompressedSizeBytes : removed.SizeBytes));
        }
        _refCounts.TryRemove(contentHash, out _);
        RemoveFileBlockMappingsForHash(contentHash);
    }

    public void Dispose()
    {
        foreach (var l in _locks.Values) l.Dispose();
    }

    // ---- internals ----

    private string BlockPath(string contentHash)
    {
        string prefix = contentHash.AsSpan(0, 2).ToString();
        return Path.Combine(_root, prefix, $"{contentHash}.chk");
    }

    private static string MakeFileBlockKey(string accountId, string fileId, long blockIndex)
        => $"{SanitizeSegment(accountId)}:{SanitizeSegment(fileId)}:{blockIndex}";

    private static string SanitizeSegment(string s)
        => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s)))[..16];

    private static string ComputeHash(ReadOnlySpan<byte> data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static byte[] ComputeHashBytes(string hexHash)
    {
        byte[] bytes = new byte[32];
        for (int i = 0; i < 32; i++)
            bytes[i] = byte.Parse(hexHash.AsSpan(i * 2, 2), System.Globalization.NumberStyles.HexNumber);
        return bytes;
    }

    private byte[] PrepareStorage(
        ReadOnlySpan<byte> data,
        out bool isCompressed,
        out long compressedSize)
    {
        isCompressed = false;
        compressedSize = 0;

        if (!_enableCompression || data.Length < 64) return data.ToArray(); // disabled or too small to benefit

        // Try compress a sample first to check compressibility.
        int sampleLen = Math.Min(data.Length, 4096);
        byte[] sample = data[..sampleLen].ToArray();
        byte[] compressedSample = Compress(sample);
        if (compressedSample.Length >= sampleLen * CompressibilitySkipRatio)
        {
            // Not compressible (encrypted/media/pak). Store raw.
            return data.ToArray();
        }

        // Compressible: compress the full block.
        byte[] full = Compress(data.ToArray());
        isCompressed = true;
        compressedSize = full.Length;
        return full;
    }

    private static byte[] Compress(byte[] input)
    {
        using var ms = new MemoryStream();
        using (var zst = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            zst.Write(input, 0, input.Length);
        }
        return ms.ToArray();
    }

    private static byte[] Decompress(byte[] input)
    {
        using var msIn = new MemoryStream(input);
        using var zst = new ZLibStream(msIn, CompressionMode.Decompress);
        using var msOut = new MemoryStream();
        zst.CopyTo(msOut);
        return msOut.ToArray();
    }

    private void UpdateAccess(CacheEntryMetadata meta)
    {
        meta.AccessCount++;
        meta.LastAccessUtc = DateTime.UtcNow;
    }

    private CacheEntryMetadata GetMetadata(string contentHash)
    {
        return _metadata.GetOrAdd(contentHash, _ => new CacheEntryMetadata
        {
            Key = contentHash,
            ContentHash = contentHash,
            FirstInsertedUtc = DateTime.UtcNow,
            LastAccessUtc = DateTime.UtcNow,
        });
    }

    private void ReleaseHashRef(string hash)
    {
        if (_refCounts.TryGetValue(hash, out int count) && count > 0)
        {
            if (count == 1)
            {
                _refCounts.TryRemove(hash, out _);
                string path = BlockPath(hash);
                if (File.Exists(path))
                {
                    try { File.Delete(path); } catch { }
                }
                if (_metadata.TryRemove(hash, out var meta))
                    Interlocked.Add(ref _totalBytes, -(meta.IsCompressed ? meta.CompressedSizeBytes : meta.SizeBytes));
            }
            else
            {
                _refCounts[hash] = count - 1;
            }
        }
    }

    private double EvictionScore(CacheEntryMetadata m)
    {
        // Higher score = colder / more evictable.
        double recency = Math.Max(0, DateTime.UtcNow.Subtract(m.LastAccessUtc).TotalMinutes);
        double frequency = m.DecayedFrequency <= 0 ? 1.0 : 1.0 / (m.DecayedFrequency + 1);
        double priority = m.Priority switch
        {
            CacheEntryPriority.Low => 1.0,
            CacheEntryPriority.Normal => 0.5,
            CacheEntryPriority.High => 0.2,
            CacheEntryPriority.Pinned => 0.0,
            _ => 0.5
        };
        return (recency + 1) * frequency * priority;
    }

    private void RebuildIndexFromDisk()
    {
        if (!Directory.Exists(_root)) return;
        foreach (string path in Directory.EnumerateFiles(_root, "*.chk", SearchOption.AllDirectories))
        {
            var info = new FileInfo(path);
            string fileName = Path.GetFileNameWithoutExtension(path);
            if (fileName.Length != 64) continue;

            string hash = fileName;
            bool isCompressed = path.EndsWith(".chk.gz", StringComparison.OrdinalIgnoreCase) ||
                                IsLikelyCompressed(path);
            bool isEncrypted = false;
            string? nonceB64 = null;
            string? tagB64 = null;

            // Detect AES-256-GCM encrypted packages ([SENC][nonce][tag][ciphertext]).
            if (!isCompressed && info.Length >= 4 + NonceSize + TagSize)
            {
                try
                {
                    using var fs = File.OpenRead(path);
                    byte[] header = new byte[4];
                    if (fs.Read(header, 0, 4) == 4 &&
                        header[0] == (byte)'S' && header[1] == (byte)'E' &&
                        header[2] == (byte)'N' && header[3] == (byte)'C')
                    {
                        isEncrypted = true;
                        byte[] nonce = new byte[NonceSize];
                        byte[] tag = new byte[TagSize];
                        fs.Read(nonce, 0, NonceSize);
                        fs.Read(tag, 0, TagSize);
                        nonceB64 = Convert.ToBase64String(nonce);
                        tagB64 = Convert.ToBase64String(tag);
                    }
                }
                catch { /* treat as plaintext if unreadable */ }
            }

            _metadata[hash] = new CacheEntryMetadata
            {
                Key = hash,
                ContentHash = hash,
                SizeBytes = info.Length,
                IsCompressed = isCompressed,
                CompressedSizeBytes = isCompressed ? info.Length : 0,
                IsEncrypted = isEncrypted,
                NonceBase64 = nonceB64,
                TagBase64 = tagB64,
                FirstInsertedUtc = info.CreationTimeUtc,
                LastAccessUtc = info.LastAccessTimeUtc,
            };
            _refCounts[hash] = 1;
            Interlocked.Add(ref _totalBytes, info.Length);
        }

        LoadCasIndex();
    }

    /// <summary>
    /// Persists file-block mappings plus pinned/dirty flags to <c>cas-index.json</c>
    /// (atomic tmp + move) so a fresh store instance over the same directory can
    /// resolve blocks after an app restart or crash. Without this, rebuilt L2
    /// blocks are orphaned on disk and write-back crash recovery reads null.
    /// </summary>
    private void SaveCasIndex()
    {
        lock (_indexSaveLock)
        {
            try
            {
                Directory.CreateDirectory(_root);
                var index = new CasIndex
                {
                    Mappings = _fileBlockToHash.ToDictionary(kvp => kvp.Key, kvp => kvp.Value),
                    Pinned = _metadata.Where(kvp => kvp.Value.IsPinned).Select(kvp => kvp.Key).ToList(),
                    Dirty = _metadata.Where(kvp => kvp.Value.IsDirty).Select(kvp => kvp.Key).ToList()
                };
                string tmp = $"{IndexFilePath}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(index));
                File.Move(tmp, IndexFilePath, overwrite: true);
            }
            catch
            {
                // Index persistence is best-effort; in-memory state stays authoritative.
            }
        }
    }

    private void LoadCasIndex()
    {
        try
        {
            if (!File.Exists(IndexFilePath)) return;
            var index = JsonSerializer.Deserialize<CasIndex>(File.ReadAllText(IndexFilePath));
            if (index?.Mappings is null) return;

            foreach (var kvp in index.Mappings)
            {
                // Keep only mappings whose CAS blob survived on disk.
                if (_metadata.ContainsKey(kvp.Value))
                    _fileBlockToHash[kvp.Key] = kvp.Value;
            }

            // Recompute refcounts from the restored mappings (at least 1 per known blob).
            foreach (string hash in _metadata.Keys.ToList())
                _refCounts[hash] = 1;
            foreach (var group in _fileBlockToHash.Values.GroupBy(h => h, StringComparer.OrdinalIgnoreCase))
            {
                if (_refCounts.ContainsKey(group.Key))
                    _refCounts[group.Key] = group.Count();
            }

            if (index.Pinned is not null)
            {
                foreach (string hash in index.Pinned)
                {
                    if (_metadata.TryGetValue(hash, out var meta))
                    {
                        meta.IsPinned = true;
                        meta.Priority = CacheEntryPriority.Pinned;
                    }
                }
            }

            if (index.Dirty is not null)
            {
                foreach (string hash in index.Dirty)
                {
                    if (_metadata.TryGetValue(hash, out var meta))
                        meta.IsDirty = true;
                }
            }
        }
        catch
        {
            // A corrupt/absent index must never prevent startup; blocks simply
            // remain unmapped (cold) until re-fetched.
        }
    }

    private static bool IsLikelyCompressed(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            if (fs.Length < 2) return false;
            byte[] header = new byte[2];
            fs.Read(header, 0, 2);
            // zlib header: 0x78 0x9C (default), 0x78 0x01 (fastest), 0x78 0xDA (best)
            return header[0] == 0x78 && (header[1] == 0x01 || header[1] == 0x9C || header[1] == 0xDA);
        }
        catch { return false; }
    }
}
