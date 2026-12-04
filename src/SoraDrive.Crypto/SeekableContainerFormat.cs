using System.Buffers.Binary;
using SoraDrive.Core.Interfaces;

namespace SoraDrive.Crypto;

/// <summary>
/// Binary layout for seekable encrypted files (.sdenc):
/// [0..8)   Magic: "SORAENC1"
/// [8..12)  Version: uint32 (1)
/// [12..16) ChunkPlaintextSize: int32 (default 4 MiB = 4,194,304)
/// [16..24) PlaintextLength: int64
/// [24..56) FileSalt: 32 bytes
/// [56..64) Reserved: 8 zero bytes
/// Followed by Chunk[0..N-1]:
///   [0..12) Nonce (12 bytes)
///   [12..12+CipherLen) Ciphertext (CipherLen <= ChunkPlaintextSize)
///   [12+CipherLen..28+CipherLen) GCM Auth Tag (16 bytes)
/// </summary>
public static class SeekableContainerFormat
{
    public const int HeaderBytes = 64;
    public const int NonceBytes = 12;
    public const int TagBytes = 16;
    public const int ChunkOverheadBytes = NonceBytes + TagBytes; // 28 bytes
    public const int DefaultChunkPlaintextBytes = 4 * 1024 * 1024; // 4 MiB
    public const uint FormatVersion = 1;

    private static ReadOnlySpan<byte> Magic => "SORAENC1"u8;

    public static void WriteHeader(Span<byte> destination, int chunkPlaintextSize, long plaintextLength, ReadOnlySpan<byte> fileSalt)
    {
        if (destination.Length < HeaderBytes)
            throw new ArgumentException($"Destination must be at least {HeaderBytes} bytes.", nameof(destination));
        if (fileSalt.Length != 32)
            throw new ArgumentException("File salt must be 32 bytes.", nameof(fileSalt));

        destination[..HeaderBytes].Clear();
        Magic.CopyTo(destination);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..12], FormatVersion);
        BinaryPrimitives.WriteInt32LittleEndian(destination[12..16], chunkPlaintextSize);
        BinaryPrimitives.WriteInt64LittleEndian(destination[16..24], plaintextLength);
        fileSalt.CopyTo(destination[24..56]);
    }

    public static EncryptedContainerHeader ParseHeader(ReadOnlySpan<byte> headerBytes)
    {
        if (headerBytes.Length < HeaderBytes)
            throw new InvalidDataException("Encrypted header is truncated.");
        if (!headerBytes[..8].SequenceEqual(Magic))
            throw new InvalidDataException("Invalid SoraDrive encrypted container magic bytes.");

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes[8..12]);
        if (version != FormatVersion)
            throw new NotSupportedException($"Unsupported encrypted container version {version}.");

        int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(headerBytes[12..16]);
        if (chunkSize <= 0 || chunkSize > 64 * 1024 * 1024)
            throw new InvalidDataException($"Invalid chunk size {chunkSize}.");

        long plaintextLength = BinaryPrimitives.ReadInt64LittleEndian(headerBytes[16..24]);
        if (plaintextLength < 0)
            throw new InvalidDataException("Negative plaintext length in header.");

        byte[] salt = headerBytes[24..56].ToArray();
        return new EncryptedContainerHeader(chunkSize, plaintextLength, salt);
    }

    public static long ComputeEncryptedLength(long plaintextLength, int chunkPlaintextSize = DefaultChunkPlaintextBytes)
    {
        if (plaintextLength < 0) throw new ArgumentOutOfRangeException(nameof(plaintextLength));
        if (plaintextLength == 0) return HeaderBytes;

        long fullChunks = plaintextLength / chunkPlaintextSize;
        long remainder = plaintextLength % chunkPlaintextSize;
        long totalChunks = fullChunks + (remainder > 0 ? 1 : 0);

        return HeaderBytes + plaintextLength + (totalChunks * ChunkOverheadBytes);
    }

    public static EncryptedByteRangePlan MapPlaintextRange(
        long plaintextOffset,
        int plaintextLength,
        long totalPlaintextLength,
        int chunkPlaintextSize = DefaultChunkPlaintextBytes)
    {
        if (plaintextOffset < 0) throw new ArgumentOutOfRangeException(nameof(plaintextOffset));
        if (plaintextLength <= 0) throw new ArgumentOutOfRangeException(nameof(plaintextLength));
        if (plaintextOffset >= totalPlaintextLength)
            throw new ArgumentOutOfRangeException(nameof(plaintextOffset), "Offset is beyond plaintext EOF.");

        long clampedEnd = Math.Min(totalPlaintextLength - 1, plaintextOffset + plaintextLength - 1);
        long startChunk = plaintextOffset / chunkPlaintextSize;
        long endChunk = clampedEnd / chunkPlaintextSize;

        long encryptedChunkStride = chunkPlaintextSize + ChunkOverheadBytes;
        long encryptedStart = HeaderBytes + (startChunk * encryptedChunkStride);

        long lastChunkPlaintextBytes = GetChunkPlaintextLength(endChunk, totalPlaintextLength, chunkPlaintextSize);
        long encryptedEndExclusive = HeaderBytes + (endChunk * encryptedChunkStride) + lastChunkPlaintextBytes + ChunkOverheadBytes;

        long totalEncryptedBytes = encryptedEndExclusive - encryptedStart;
        if (totalEncryptedBytes > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(plaintextLength), "Requested encrypted span exceeds 2 GB.");

        return new EncryptedByteRangePlan(startChunk, endChunk, encryptedStart, (int)totalEncryptedBytes);
    }

    public static int GetChunkPlaintextLength(long chunkIndex, long totalPlaintextLength, int chunkPlaintextSize)
    {
        long chunkStart = chunkIndex * chunkPlaintextSize;
        long remaining = totalPlaintextLength - chunkStart;
        return (int)Math.Min(chunkPlaintextSize, Math.Max(0, remaining));
    }

    public static long GetTotalChunkCount(long totalPlaintextLength, int chunkPlaintextSize)
    {
        if (totalPlaintextLength == 0) return 0;
        return (totalPlaintextLength + chunkPlaintextSize - 1) / chunkPlaintextSize;
    }
}
