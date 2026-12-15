using System.Text.Json;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;

namespace SoraDrive.Core;

/// <summary>
/// Persists and loads <see cref="FileChunkManifest"/> instances to disk, and detects
/// missing or corrupt chunks by comparing stored SHA-256 hashes against actual file
/// content via an <see cref="IChecksumProvider"/>.
/// </summary>
public sealed class ChunkManifestStore : IDisposable
{
    private readonly string _manifestsRoot;
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    public ChunkManifestStore(string? manifestsRoot = null)
    {
        _manifestsRoot = manifestsRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SoraDrive",
            "ChunkManifests");
        Directory.CreateDirectory(_manifestsRoot);
    }

    /// <summary>Persists a chunk manifest to disk (atomic write via temp + move).</summary>
    public async Task SaveAsync(FileChunkManifest manifest, CancellationToken ct = default)
    {
        if (manifest is null) throw new ArgumentNullException(nameof(manifest));
        if (string.IsNullOrEmpty(manifest.FileId)) throw new ArgumentException("FileId is required.", nameof(manifest));
        if (string.IsNullOrEmpty(manifest.AccountId)) throw new ArgumentException("AccountId is required.", nameof(manifest));

        string fileDir = Path.Combine(_manifestsRoot, SanitizeSegment(manifest.AccountId));
        Directory.CreateDirectory(fileDir);
        string filePath = Path.Combine(fileDir, $"{SanitizeSegment(manifest.FileId)}.json");

        string json = JsonSerializer.Serialize(manifest, s_jsonOptions);
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(json);

        string tmpPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllBytesAsync(tmpPath, bytes, ct).ConfigureAwait(false);
            File.Move(tmpPath, filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { }
            }
        }
    }

    /// <summary>Loads a chunk manifest from disk, or null if not found.</summary>
    public async Task<FileChunkManifest?> LoadAsync(string accountId, string fileId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(accountId)) throw new ArgumentNullException(nameof(accountId));
        if (string.IsNullOrEmpty(fileId)) throw new ArgumentNullException(nameof(fileId));

        string filePath = Path.Combine(_manifestsRoot, SanitizeSegment(accountId), $"{SanitizeSegment(fileId)}.json");
        if (!File.Exists(filePath)) return null;

        byte[] bytes = await File.ReadAllBytesAsync(filePath, ct).ConfigureAwait(false);
        var manifest = JsonSerializer.Deserialize<FileChunkManifest>(bytes, s_jsonOptions);
        return manifest;
    }

    /// <summary>
    /// Returns the chunks in <paramref name="manifest"/> whose SHA-256 content hash does
    /// not match the actual content at the corresponding byte range of <paramref name="fileContent"/>,
    /// or whose range is outside the available content (missing).
    /// </summary>
    public IReadOnlyList<ChunkDescriptor> GetMissingChunks(
        FileChunkManifest manifest,
        ReadOnlyMemory<byte> fileContent,
        IChecksumProvider checksum)
    {
        if (manifest is null) throw new ArgumentNullException(nameof(manifest));
        if (checksum is null) throw new ArgumentNullException(nameof(checksum));

        var missing = new List<ChunkDescriptor>();
        foreach (var chunk in manifest.Chunks)
        {
            if (chunk.Offset < 0 || chunk.Length <= 0)
            {
                missing.Add(chunk);
                continue;
            }

            long endExclusive = chunk.Offset + chunk.Length;
            if (endExclusive > fileContent.Length)
            {
                // Chunk extends beyond available content -> missing.
                missing.Add(chunk);
                continue;
            }

            ReadOnlySpan<byte> span = fileContent.Slice((int)chunk.Offset, (int)chunk.Length).Span;
            string actual = checksum.ComputeHashHex(span);
            if (!string.Equals(actual, chunk.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                missing.Add(chunk);
            }
        }

        return missing;
    }

    /// <summary>Verifies a single chunk's integrity against actual file content.</summary>
    public bool VerifyChunk(
        ChunkDescriptor chunk,
        ReadOnlyMemory<byte> fileContent,
        IChecksumProvider checksum)
    {
        if (chunk is null) throw new ArgumentNullException(nameof(chunk));
        if (checksum is null) throw new ArgumentNullException(nameof(checksum));

        long endExclusive = chunk.Offset + chunk.Length;
        if (endExclusive > fileContent.Length) return false;

        ReadOnlySpan<byte> span = fileContent.Slice((int)chunk.Offset, (int)chunk.Length).Span;
        string actual = checksum.ComputeHashHex(span);
        return string.Equals(actual, chunk.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Deletes the manifest for a file.</summary>
    public Task DeleteAsync(string accountId, string fileId, CancellationToken ct = default)
    {
        string filePath = Path.Combine(_manifestsRoot, SanitizeSegment(accountId), $"{SanitizeSegment(fileId)}.json");
        if (File.Exists(filePath))
        {
            try { File.Delete(filePath); } catch { }
        }
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        // Nothing disposable.
    }

    private static string SanitizeSegment(string s)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s)))[..16];
}
