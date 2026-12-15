using System.Security.Cryptography;
using SoraDrive.Core.Interfaces;

namespace SoraDrive.Core.Services;

/// <summary>
/// SHA-256 checksum provider using <see cref="SHA256.HashData"/> for one-shot hashes
/// and incremental <see cref="SHA256"/> for streaming sessions, avoiding extra heap
/// allocations where possible.
/// </summary>
public sealed class Sha256ChecksumProvider : IChecksumProvider
{
    public string ComputeHashHex(ReadOnlySpan<byte> data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public string ComputeHashHex(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public IChecksumSession BeginSession() => new Sha256Session();

    private sealed class Sha256Session : IChecksumSession
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public void Append(ReadOnlySpan<byte> data)
        {
            // IncrementalHash.AppendData accepts ReadOnlySpan<byte> with no extra allocation.
            _hash.AppendData(data);
        }

        public string GetHashAndReset()
        {
            byte[] hash = _hash.GetHashAndReset();
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        public void Dispose()
        {
            _hash.Dispose();
        }
    }
}

/// <summary>
/// Fast 64-bit FNV-1a hash used for WAL frame integrity checks where cryptographic
/// strength is not required but speed and low collision rate matter.
/// </summary>
public static class FrameIntegrity
{
    private const ulong FnvOffsetBasis = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;

    /// <summary>Compute FNV-1a 64-bit hash over a span.</summary>
    public static ulong Fnv1a(ReadOnlySpan<byte> data)
    {
        ulong hash = FnvOffsetBasis;
        foreach (byte b in data)
        {
            hash ^= b;
            hash *= FnvPrime;
        }
        return hash;
    }

    /// <summary>Compute a CRC-style checksum over a span (simple additive + rotate).</summary>
    public static uint Crc32Style(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
            {
                bool lsb = (crc & 1) != 0;
                crc >>= 1;
                if (lsb) crc ^= 0xEDB88320u;
            }
        }
        return ~crc;
    }
}
