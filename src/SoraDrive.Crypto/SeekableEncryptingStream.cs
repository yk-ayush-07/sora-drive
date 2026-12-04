using System.Security.Cryptography;
using SoraDrive.Core.Interfaces;

namespace SoraDrive.Crypto;

/// <summary>
/// Read-only stream that encrypts a plaintext source stream into the SORAENC1 container format
/// one 4 MiB chunk at a time in memory, eliminating temporary staging files on disk.
/// </summary>
internal sealed class SeekableEncryptingStream : Stream
{
    private readonly Stream _plaintextInput;
    private readonly int _chunkPlaintextSize;
    private readonly long _plaintextLength;
    private readonly long _totalChunks;
    private readonly long _totalEncryptedLength;
    private readonly byte[] _fileSalt;
    private readonly byte[] _fileKey;
    private readonly bool _deterministicNonces;
    private readonly AesGcm _aes;
    private readonly byte[] _plainBuf;
    private readonly byte[] _outBuf;
    private readonly byte[] _aad = new byte[41];

    private long _nextChunkIdx;
    private long _position;
    private int _outPos;
    private int _outLen;
    private bool _disposed;

    public SeekableEncryptingStream(
        Stream plaintextInput,
        byte[] fileKey,
        byte[] fileSalt,
        int chunkPlaintextSize,
        long plaintextLength,
        bool deterministicNonces = false)
    {
        _plaintextInput = plaintextInput;
        _fileKey = fileKey;
        _fileSalt = fileSalt;
        _deterministicNonces = deterministicNonces;
        _chunkPlaintextSize = chunkPlaintextSize;
        _plaintextLength = plaintextLength;
        _totalChunks = SeekableContainerFormat.GetTotalChunkCount(plaintextLength, chunkPlaintextSize);
        _totalEncryptedLength = SeekableContainerFormat.ComputeEncryptedLength(plaintextLength, chunkPlaintextSize);
        _aes = new AesGcm(fileKey, SeekableContainerFormat.TagBytes);

        int maxChunkEncBytes = SeekableContainerFormat.NonceBytes + chunkPlaintextSize + SeekableContainerFormat.TagBytes;
        _plainBuf = plaintextLength > 0 ? new byte[chunkPlaintextSize] : [];
        _outBuf = new byte[Math.Max(SeekableContainerFormat.HeaderBytes, maxChunkEncBytes)];

        SeekableContainerFormat.WriteHeader(_outBuf, chunkPlaintextSize, plaintextLength, fileSalt);
        _outPos = 0;
        _outLen = SeekableContainerFormat.HeaderBytes;
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => !_disposed && _plaintextInput.CanSeek;
    public override bool CanWrite => false;
    public override long Length => _totalEncryptedLength;
    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int totalCopied = 0;

        while (totalCopied < buffer.Length)
        {
            if (_outPos == _outLen)
            {
                if (_nextChunkIdx >= _totalChunks)
                    break;

                int expectedPlainLen = SeekableContainerFormat.GetChunkPlaintextLength(
                    _nextChunkIdx, _plaintextLength, _chunkPlaintextSize);

                int readTotal = 0;
                while (readTotal < expectedPlainLen)
                {
                    int read = _plaintextInput.Read(_plainBuf, readTotal, expectedPlainLen - readTotal);
                    if (read == 0)
                        throw new EndOfStreamException("Plaintext stream ended earlier than declared length.");
                    readTotal += read;
                }

                EncryptBufferedChunk(expectedPlainLen);
            }

            totalCopied += CopyBufferedOutput(buffer[totalCopied..]);
        }

        return totalCopied;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int totalCopied = 0;

        while (totalCopied < buffer.Length)
        {
            if (_outPos == _outLen)
            {
                if (_nextChunkIdx >= _totalChunks)
                    break;

                int expectedPlainLen = SeekableContainerFormat.GetChunkPlaintextLength(
                    _nextChunkIdx, _plaintextLength, _chunkPlaintextSize);

                int readTotal = 0;
                while (readTotal < expectedPlainLen)
                {
                    int read = await _plaintextInput.ReadAsync(
                        _plainBuf.AsMemory(readTotal, expectedPlainLen - readTotal),
                        cancellationToken);
                    if (read == 0)
                        throw new EndOfStreamException("Plaintext stream ended earlier than declared length.");
                    readTotal += read;
                }

                EncryptBufferedChunk(expectedPlainLen);
            }

            totalCopied += CopyBufferedOutput(buffer.Span[totalCopied..]);
        }

        return totalCopied;
    }

    private void EncryptBufferedChunk(int plainLen)
    {
        Span<byte> nonce = _outBuf.AsSpan(0, SeekableContainerFormat.NonceBytes);
        Span<byte> cipher = _outBuf.AsSpan(SeekableContainerFormat.NonceBytes, plainLen);
        Span<byte> tag = _outBuf.AsSpan(SeekableContainerFormat.NonceBytes + plainLen, SeekableContainerFormat.TagBytes);

        if (_deterministicNonces)
            SeekableAesGcmCrypto.DeriveDeterministicNonce(_fileKey, _nextChunkIdx, nonce);
        else
            RandomNumberGenerator.Fill(nonce);

        bool isLast = _nextChunkIdx == _totalChunks - 1;
        SeekableAesGcmCrypto.BuildAad(_aad, _fileSalt, _nextChunkIdx, isLast);

        _aes.Encrypt(nonce, _plainBuf.AsSpan(0, plainLen), cipher, tag, _aad);

        _outPos = 0;
        _outLen = SeekableContainerFormat.NonceBytes + plainLen + SeekableContainerFormat.TagBytes;
        _nextChunkIdx++;
    }

    private int CopyBufferedOutput(Span<byte> destination)
    {
        int toCopy = Math.Min(destination.Length, _outLen - _outPos);
        _outBuf.AsSpan(_outPos, toCopy).CopyTo(destination);
        _outPos += toCopy;
        _position += toCopy;
        return toCopy;
    }

    public override void Flush() { }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_plaintextInput.CanSeek)
            throw new NotSupportedException("Underlying plaintext stream is not seekable.");

        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _totalEncryptedLength + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };

        if (target < 0 || target > _totalEncryptedLength)
            throw new ArgumentOutOfRangeException(nameof(offset));

        if (target == _totalEncryptedLength)
        {
            _position = _totalEncryptedLength;
            _nextChunkIdx = _totalChunks;
            _outPos = 0;
            _outLen = 0;
            return _position;
        }

        if (target < SeekableContainerFormat.HeaderBytes)
        {
            _plaintextInput.Position = 0;
            SeekableContainerFormat.WriteHeader(_outBuf, _chunkPlaintextSize, _plaintextLength, _fileSalt);
            _outPos = (int)target;
            _outLen = SeekableContainerFormat.HeaderBytes;
            _nextChunkIdx = 0;
            _position = target;
            return _position;
        }

        long bodyOffset = target - SeekableContainerFormat.HeaderBytes;
        long chunkEncStride = SeekableContainerFormat.ChunkOverheadBytes + (long)_chunkPlaintextSize;
        long chunkIdx = bodyOffset / chunkEncStride;
        int insideChunk = (int)(bodyOffset % chunkEncStride);

        _nextChunkIdx = chunkIdx;
        _plaintextInput.Position = chunkIdx * _chunkPlaintextSize;

        if (insideChunk == 0)
        {
            _outPos = 0;
            _outLen = 0;
            _position = target;
            return _position;
        }

        int expectedPlainLen = SeekableContainerFormat.GetChunkPlaintextLength(
            chunkIdx, _plaintextLength, _chunkPlaintextSize);

        int readTotal = 0;
        while (readTotal < expectedPlainLen)
        {
            int read = _plaintextInput.Read(_plainBuf, readTotal, expectedPlainLen - readTotal);
            if (read == 0)
                throw new EndOfStreamException("Plaintext stream ended earlier than declared length.");
            readTotal += read;
        }

        EncryptBufferedChunk(expectedPlainLen);
        _outPos = insideChunk;
        _position = target;
        return _position;
    }

    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing)
            {
                _aes.Dispose();
            }
            CryptographicOperations.ZeroMemory(_fileKey);
            CryptographicOperations.ZeroMemory(_plainBuf);
            CryptographicOperations.ZeroMemory(_outBuf);
            CryptographicOperations.ZeroMemory(_aad);
        }
        base.Dispose(disposing);
    }
}
