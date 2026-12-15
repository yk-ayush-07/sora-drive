using System.Text.Json;

namespace SoraDrive.Core.Models;

/// <summary>
/// Represents a file or folder returned by a cloud provider.
/// </summary>
public sealed record CloudItem
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string ParentId { get; init; }
    public bool IsFolder { get; init; }
    public long Size { get; init; }
    public DateTimeOffset CreatedTime { get; init; }
    public DateTimeOffset ModifiedTime { get; init; }
    public string? MimeType { get; init; }
    public string? WebViewLink { get; init; }
    public bool IsEncrypted { get; init; }
    public long? PlaintextSize { get; init; }
    public string? EncryptionSaltBase64 { get; init; }

    // --- Object-generation integrity (GCS; null for providers without generations) ---
    /// <summary>Server-assigned object generation (e.g. GCS <c>generation</c>), as an opaque string.</summary>
    public string? Generation { get; init; }
    /// <summary>Server-assigned metageneration (changes when object metadata changes).</summary>
    public string? Metageneration { get; init; }
    /// <summary>Server-supplied entity tag, when available.</summary>
    public string? ETag { get; init; }
    /// <summary>Base64 MD5 checksum reported by the server (GCS <c>md5Hash</c>), when available.</summary>
    public string? Md5HashBase64 { get; init; }
}

/// <summary>
/// Compact identity stored inside Windows Cloud Filter placeholder metadata.
/// </summary>
public sealed record FileIdentity
{
    public required string ProviderId { get; init; }
    public required string AccountId { get; init; }
    public required string FileId { get; init; }
    public bool IsEncrypted { get; init; }
    public long PlaintextSize { get; init; }
    public string? FileSaltBase64 { get; init; }
    /// <summary>
    /// Optional object generation pinned when this placeholder was created, so
    /// generation-aware providers can pin range reads to a single object version.
    /// Null for providers/placeholders without generation tracking (backward compatible).
    /// </summary>
    public string? Generation { get; init; }

    public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this);

    public static FileIdentity? FromBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return null;
        return JsonSerializer.Deserialize<FileIdentity>(bytes);
    }
}

/// <summary>
/// Shared size math for SoraDrive's SORAENC1 seekable encrypted container format.
/// </summary>
public static class SoraEncryptedContainerMath
{
    public const int HeaderBytes = 64;
    public const int ChunkOverheadBytes = 28; // 12B nonce + 16B GCM tag
    public const int DefaultChunkPlaintextBytes = 4 * 1024 * 1024;
    public const string EncryptedNamePrefix = "sd1_";

    public static bool IsEncryptedFileName(string? name)
        => !string.IsNullOrEmpty(name) && name.StartsWith(EncryptedNamePrefix, StringComparison.Ordinal);

    public static long ComputePlaintextLength(long encryptedLength, int chunkPlaintextSize = DefaultChunkPlaintextBytes)
    {
        if (encryptedLength <= HeaderBytes) return 0;
        long body = encryptedLength - HeaderBytes;
        long encChunkStride = chunkPlaintextSize + ChunkOverheadBytes;
        long numChunks = (body + encChunkStride - 1) / encChunkStride;
        return Math.Max(0, body - (numChunks * ChunkOverheadBytes));
    }
}

public sealed record CloudDeltaChange(
    string ItemId,
    string? ParentId,
    bool Removed,
    CloudItem? Item);

public sealed record CloudDeltaBatch(
    string NewCursor,
    IReadOnlyList<CloudDeltaChange> Changes);

public sealed record CloudStorageQuota(
    long UsedBytes,
    long? TotalBytes,
    long? DriveOnlyUsedBytes = null,
    bool IsEstimate = false);
