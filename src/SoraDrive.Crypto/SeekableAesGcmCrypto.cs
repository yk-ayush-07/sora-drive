using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using SoraDrive.Core.Interfaces;

namespace SoraDrive.Crypto;

/// <summary>
/// Implements Seekable Chunked AES-256-GCM encryption/decryption and filename privacy.
/// </summary>
public sealed class SeekableAesGcmCrypto : ISeekableCrypto
{
    private const string EncryptedNamePrefix = "sd1_";
    private static readonly byte[] FileKeyInfo = "SoraDrive-FileKey-v1"u8.ToArray();
    private static readonly byte[] NameKeyInfo = "SoraDrive-FileNameKey-v1"u8.ToArray();

    public int DefaultChunkPlaintextSize { get; }
    public int HeaderSize => SeekableContainerFormat.HeaderBytes;

    public SeekableAesGcmCrypto(int chunkPlaintextSize = SeekableContainerFormat.DefaultChunkPlaintextBytes)
    {
        if (chunkPlaintextSize <= 0) throw new ArgumentOutOfRangeException(nameof(chunkPlaintextSize));
        DefaultChunkPlaintextSize = chunkPlaintextSize;
    }

    public long ComputeEncryptedLength(long plaintextLength, int? chunkPlaintextSize = null)
        => SeekableContainerFormat.ComputeEncryptedLength(plaintextLength, chunkPlaintextSize ?? DefaultChunkPlaintextSize);

    public EncryptedByteRangePlan MapPlaintextRangeToEncryptedRange(
        long plaintextOffset,
        int plaintextLength,
        long totalPlaintextLength,
        int? chunkPlaintextSize = null)
        => SeekableContainerFormat.MapPlaintextRange(
            plaintextOffset,
            plaintextLength,
            totalPlaintextLength,
            chunkPlaintextSize ?? DefaultChunkPlaintextSize);

    public EncryptedContainerHeader ParseHeader(ReadOnlySpan<byte> headerBytes)
        => SeekableContainerFormat.ParseHeader(headerBytes);

    public Stream CreateEncryptingReadStream(
        Stream plaintextInput,
        byte[] masterKey,
        long plaintextLength,
        out EncryptedContainerHeader header)
    {
        ValidateMasterKey(masterKey);

        byte[] fileSalt = RandomNumberGenerator.GetBytes(32);
        byte[] fileKey = DeriveKey(masterKey, fileSalt, FileKeyInfo);
        header = new EncryptedContainerHeader(DefaultChunkPlaintextSize, plaintextLength, fileSalt);

        return new SeekableEncryptingStream(
            plaintextInput,
            fileKey,
            fileSalt,
            DefaultChunkPlaintextSize,
            plaintextLength);
    }

    public Stream CreateDeterministicEncryptingReadStream(
        Stream plaintextInput,
        byte[] masterKey,
        long plaintextLength,
        byte[]? existingFileSalt,
        out EncryptedContainerHeader header)
    {
        ValidateMasterKey(masterKey);

        byte[] fileSalt;
        if (existingFileSalt is { Length: > 0 })
        {
            if (existingFileSalt.Length != 32)
                throw new ArgumentException("File salt must be 32 bytes.", nameof(existingFileSalt));
            fileSalt = existingFileSalt.ToArray();
        }
        else
        {
            fileSalt = RandomNumberGenerator.GetBytes(32);
        }

        byte[] fileKey = DeriveKey(masterKey, fileSalt, FileKeyInfo);
        header = new EncryptedContainerHeader(DefaultChunkPlaintextSize, plaintextLength, fileSalt);

        return new SeekableEncryptingStream(
            plaintextInput,
            fileKey,
            fileSalt,
            DefaultChunkPlaintextSize,
            plaintextLength,
            deterministicNonces: true);
    }

    public async Task<EncryptedContainerHeader> EncryptStreamAsync(
        Stream plaintextInput,
        Stream encryptedOutput,
        byte[] masterKey,
        long plaintextLength,
        CancellationToken ct = default)
    {
        await using var encStream = CreateEncryptingReadStream(plaintextInput, masterKey, plaintextLength, out var header);
        await encStream.CopyToAsync(encryptedOutput, ct);
        return header;
    }

    public byte[] DecryptMappedRange(
        ReadOnlySpan<byte> encryptedBytes,
        EncryptedContainerHeader header,
        EncryptedByteRangePlan plan,
        long requestedPlaintextOffset,
        int requestedPlaintextLength,
        byte[] masterKey)
    {
        ValidateMasterKey(masterKey);

        if (header.PlaintextLength == 0 || requestedPlaintextOffset >= header.PlaintextLength)
            return [];

        int availablePlaintext = (int)Math.Min(requestedPlaintextLength, header.PlaintextLength - requestedPlaintextOffset);
        byte[] result = new byte[availablePlaintext];

        byte[] fileKey = DeriveKey(masterKey, header.FileSalt, FileKeyInfo);
        byte[] aad = new byte[41];
        byte[] decryptedChunk = new byte[header.ChunkPlaintextSize];
        long totalChunks = SeekableContainerFormat.GetTotalChunkCount(header.PlaintextLength, header.ChunkPlaintextSize);

        try
        {
            using var aes = new AesGcm(fileKey, SeekableContainerFormat.TagBytes);

            int encPos = 0;
            int outPos = 0;

            for (long chunkIdx = plan.StartChunkIndex; chunkIdx <= plan.EndChunkIndex; chunkIdx++)
            {
                int chunkPlainLen = SeekableContainerFormat.GetChunkPlaintextLength(
                    chunkIdx, header.PlaintextLength, header.ChunkPlaintextSize);

                int chunkTotalEncLen = SeekableContainerFormat.NonceBytes + chunkPlainLen + SeekableContainerFormat.TagBytes;
                if (encPos + chunkTotalEncLen > encryptedBytes.Length)
                    throw new InvalidDataException($"Encrypted buffer truncated at chunk {chunkIdx}.");

                ReadOnlySpan<byte> nonce = encryptedBytes.Slice(encPos, SeekableContainerFormat.NonceBytes);
                ReadOnlySpan<byte> cipher = encryptedBytes.Slice(encPos + SeekableContainerFormat.NonceBytes, chunkPlainLen);
                ReadOnlySpan<byte> tag = encryptedBytes.Slice(encPos + SeekableContainerFormat.NonceBytes + chunkPlainLen, SeekableContainerFormat.TagBytes);

                bool isLast = chunkIdx == totalChunks - 1;
                BuildAad(aad, header.FileSalt, chunkIdx, isLast);

                aes.Decrypt(nonce, cipher, tag, decryptedChunk.AsSpan(0, chunkPlainLen), aad);

                long chunkGlobalStart = chunkIdx * header.ChunkPlaintextSize;
                long copyGlobalStart = Math.Max(chunkGlobalStart, requestedPlaintextOffset);
                long copyGlobalEnd = Math.Min(chunkGlobalStart + chunkPlainLen, requestedPlaintextOffset + availablePlaintext);

                if (copyGlobalEnd > copyGlobalStart)
                {
                    int localStart = (int)(copyGlobalStart - chunkGlobalStart);
                    int copyLen = (int)(copyGlobalEnd - copyGlobalStart);
                    decryptedChunk.AsSpan(localStart, copyLen).CopyTo(result.AsSpan(outPos, copyLen));
                    outPos += copyLen;
                }

                encPos += chunkTotalEncLen;
            }

            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(fileKey);
            CryptographicOperations.ZeroMemory(decryptedChunk);
        }
    }

    public string EncryptName(string plaintextName, byte[] masterKey)
    {
        ValidateMasterKey(masterKey);
        byte[] nameKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, 32, Array.Empty<byte>(), NameKeyInfo);
        try
        {
            byte[] plainBytes = Encoding.UTF8.GetBytes(plaintextName);
            byte[] nonce = RandomNumberGenerator.GetBytes(SeekableContainerFormat.NonceBytes);
            byte[] cipher = new byte[plainBytes.Length];
            byte[] tag = new byte[SeekableContainerFormat.TagBytes];

            using var aes = new AesGcm(nameKey, SeekableContainerFormat.TagBytes);
            aes.Encrypt(nonce, plainBytes, cipher, tag);

            byte[] packed = new byte[nonce.Length + cipher.Length + tag.Length];
            nonce.CopyTo(packed, 0);
            cipher.CopyTo(packed, nonce.Length);
            tag.CopyTo(packed, nonce.Length + cipher.Length);

            return EncryptedNamePrefix + Base64UrlEncode(packed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(nameKey);
        }
    }

    public string DecryptName(string encryptedName, byte[] masterKey)
    {
        ValidateMasterKey(masterKey);
        if (!IsEncryptedName(encryptedName))
            return encryptedName;

        byte[] packed = Base64UrlDecode(encryptedName[EncryptedNamePrefix.Length..]);
        if (packed.Length < SeekableContainerFormat.ChunkOverheadBytes)
            throw new InvalidDataException("Encrypted filename payload is too short.");

        byte[] nameKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, 32, Array.Empty<byte>(), NameKeyInfo);
        try
        {
            int cipherLen = packed.Length - SeekableContainerFormat.ChunkOverheadBytes;
            ReadOnlySpan<byte> nonce = packed.AsSpan(0, SeekableContainerFormat.NonceBytes);
            ReadOnlySpan<byte> cipher = packed.AsSpan(SeekableContainerFormat.NonceBytes, cipherLen);
            ReadOnlySpan<byte> tag = packed.AsSpan(SeekableContainerFormat.NonceBytes + cipherLen, SeekableContainerFormat.TagBytes);

            byte[] plain = new byte[cipherLen];
            using var aes = new AesGcm(nameKey, SeekableContainerFormat.TagBytes);
            aes.Decrypt(nonce, cipher, tag, plain);

            return Encoding.UTF8.GetString(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(nameKey);
        }
    }

    public bool IsEncryptedName(string name)
        => !string.IsNullOrEmpty(name) && name.StartsWith(EncryptedNamePrefix, StringComparison.Ordinal);

    private static byte[] DeriveKey(byte[] masterKey, byte[] fileSalt, byte[] info)
        => HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, 32, fileSalt, info);

    internal static void DeriveDeterministicNonce(ReadOnlySpan<byte> fileKey, long chunkIndex, Span<byte> destinationNonce)
    {
        Span<byte> msg = stackalloc byte[16];
        "SORAENC1"u8.CopyTo(msg);
        BinaryPrimitives.WriteInt64LittleEndian(msg[8..16], chunkIndex);

        Span<byte> hmac = stackalloc byte[32];
        HMACSHA256.HashData(fileKey, msg, hmac);
        hmac[..SeekableContainerFormat.NonceBytes].CopyTo(destinationNonce);
    }

    internal static void BuildAad(Span<byte> aad, ReadOnlySpan<byte> fileSalt, long chunkIndex, bool isLast)
    {
        fileSalt.CopyTo(aad[..32]);
        BinaryPrimitives.WriteInt64LittleEndian(aad[32..40], chunkIndex);
        aad[40] = isLast ? (byte)1 : (byte)0;
    }

    private static void ValidateMasterKey(byte[] masterKey)
    {
        if (masterKey is null || masterKey.Length != 32)
            throw new ArgumentException("Master key must be 32 bytes (256-bit).", nameof(masterKey));
    }

    private static string Base64UrlEncode(byte[] data)
        => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Base64UrlDecode(string str)
    {
        string padded = str.Replace('-', '+').Replace('_', '/');
        int mod = padded.Length % 4;
        if (mod > 0) padded += new string('=', 4 - mod);
        return Convert.FromBase64String(padded);
    }
}
