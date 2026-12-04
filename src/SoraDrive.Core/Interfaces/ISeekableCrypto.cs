namespace SoraDrive.Core.Interfaces;

public sealed record EncryptedContainerHeader(
    int ChunkPlaintextSize,
    long PlaintextLength,
    byte[] FileSalt);

public sealed record EncryptedByteRangePlan(
    long StartChunkIndex,
    long EndChunkIndex,
    long EncryptedOffset,
    int EncryptedLength);

public interface ISeekableCrypto
{
    int DefaultChunkPlaintextSize { get; }
    int HeaderSize { get; }

    long ComputeEncryptedLength(long plaintextLength, int? chunkPlaintextSize = null);

    EncryptedByteRangePlan MapPlaintextRangeToEncryptedRange(
        long plaintextOffset,
        int plaintextLength,
        long totalPlaintextLength,
        int? chunkPlaintextSize = null);

    Task<EncryptedContainerHeader> EncryptStreamAsync(
        Stream plaintextInput,
        Stream encryptedOutput,
        byte[] masterKey,
        long plaintextLength,
        CancellationToken ct = default);

    Stream CreateEncryptingReadStream(
        Stream plaintextInput,
        byte[] masterKey,
        long plaintextLength,
        out EncryptedContainerHeader header);

    Stream CreateDeterministicEncryptingReadStream(
        Stream plaintextInput,
        byte[] masterKey,
        long plaintextLength,
        byte[]? existingFileSalt,
        out EncryptedContainerHeader header);

    EncryptedContainerHeader ParseHeader(ReadOnlySpan<byte> headerBytes);

    byte[] DecryptMappedRange(
        ReadOnlySpan<byte> encryptedBytes,
        EncryptedContainerHeader header,
        EncryptedByteRangePlan plan,
        long requestedPlaintextOffset,
        int requestedPlaintextLength,
        byte[] masterKey);

    string EncryptName(string plaintextName, byte[] masterKey);
    string DecryptName(string encryptedName, byte[] masterKey);
    bool IsEncryptedName(string name);
}
