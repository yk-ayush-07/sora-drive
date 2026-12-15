using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using SoraDrive.Core.Interfaces;

namespace SoraDrive.Core.Services;

/// <summary>
/// Generic append-only binary/framed write-ahead log (WAL) with crash-safe replay.
///
/// Frame format (little-endian):
///   [Magic: 4 bytes "SORA"]       -- written once at file creation
///   [Version: 2 bytes]            -- 0x0001
///   Per-frame:
///     [FrameType: 1 byte]         -- 0x01 = data, 0x02 = checkpoint
///     [Sequence: 8 bytes]         -- monotonically increasing sequence number
///     [PayloadLength: 4 bytes]    -- length of payload
///     [Payload: N bytes]
///     [Checksum: 4 bytes]         -- CRC32 of (header bytes + payload)
///
/// Torn-write detection: on replay, if a frame is truncated or its checksum fails,
/// replay stops at the last good frame and the tail is truncated so partial frames
/// from an unexpected shutdown can never corrupt prior committed entries.
/// </summary>
public sealed class CrashSafeWriteAheadJournal<TEntry> : IAsyncDisposable, IDisposable
{
    private const uint Magic = 0x524F5341; // "SORA" little-endian
    private const ushort Version = 1;
    private const byte FrameTypeData = 0x01;
    private const byte FrameTypeCheckpoint = 0x02;

    private const int HeaderSize = 4;       // magic
    private const int VersionSize = 2;      // version
    private const int FrameHeaderSize = 1 + 8 + 4; // type + seq + length
    private const int ChecksumSize = 4;     // CRC32

    private readonly string _path;
    private readonly Func<byte[], TEntry> _deserialize;
    private readonly Func<TEntry, byte[]> _serialize;
    private readonly object _appendLock = new();
    private readonly SemaphoreSlim _replayLock = new(1, 1);
    private readonly IChecksumProvider _checksum;

    private long _nextSequence = 1;
    private long _lastGoodEndOffset = 0; // offset just after last committed frame

    public CrashSafeWriteAheadJournal(
        string path,
        Func<byte[], TEntry> deserialize,
        Func<TEntry, byte[]> serialize,
        IChecksumProvider? checksum = null)
    {
        _path = path;
        _deserialize = deserialize;
        _serialize = serialize;
        _checksum = checksum ?? new Sha256ChecksumProvider();

        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        InitializeIfNeeded();
        RecoverState();
    }

    private void InitializeIfNeeded()
    {
        if (!File.Exists(_path))
        {
            using var fs = new FileStream(_path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            // Write magic + version header
            byte[] magic = BitConverter.GetBytes(Magic);
            byte[] version = BitConverter.GetBytes(Version);
            fs.Write(magic, 0, magic.Length);
            fs.Write(version, 0, version.Length);
            fs.Flush(true);
        }
    }

    private void RecoverState()
    {
        // Scan existing frames to find next sequence and last good end offset.
        using var fs = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length < HeaderSize + VersionSize) return;

        // Verify magic
        byte[] header = new byte[HeaderSize + VersionSize];
        fs.Read(header, 0, header.Length);
        uint fileMagic = BitConverter.ToUInt32(header, 0);
        if (fileMagic != Magic) return;

        long offset = HeaderSize + VersionSize;
        _lastGoodEndOffset = offset;

        while (offset < fs.Length)
        {
            // Need at least frame header
            if (fs.Length - offset < FrameHeaderSize) break;

            byte[] frameHeader = new byte[FrameHeaderSize];
            fs.Read(frameHeader, 0, FrameHeaderSize);

            byte frameType = frameHeader[0];
            long sequence = BitConverter.ToInt64(frameHeader, 1);
            int payloadLength = BitConverter.ToInt32(frameHeader, 9);

            if (payloadLength < 0 || payloadLength > 100_000_000) break; // corrupt length

            if (fs.Length - offset - FrameHeaderSize < payloadLength + ChecksumSize) break; // torn tail

            byte[] payload = new byte[payloadLength];
            fs.Read(payload, 0, payloadLength);

            byte[] checksumBytes = new byte[ChecksumSize];
            fs.Read(checksumBytes, 0, ChecksumSize);

            uint storedChecksum = BitConverter.ToUInt32(checksumBytes, 0);
            uint computed = ComputeChecksum(frameHeader, payload);

            if (storedChecksum != computed) break; // torn/corrupt frame

            // Valid frame
            _lastGoodEndOffset = fs.Position;
            if (sequence >= _nextSequence) _nextSequence = sequence + 1;
        }

        // Truncate any torn tail beyond last good frame
        if (_lastGoodEndOffset < fs.Length)
        {
            fs.SetLength(_lastGoodEndOffset);
        }
    }

    /// <summary>Append a single entry. Returns the assigned sequence number.</summary>
    public long Append(TEntry entry, bool flushToDisk = false)
    {
        byte[] payload = _serialize(entry);
        long seq;
        int payloadLength = payload.Length;

        lock (_appendLock)
        {
            seq = _nextSequence++;

            // Build frame header
            byte[] frameHeader = new byte[FrameHeaderSize];
            frameHeader[0] = FrameTypeData;
            Buffer.BlockCopy(BitConverter.GetBytes(seq), 0, frameHeader, 1, 8);
            Buffer.BlockCopy(BitConverter.GetBytes(payloadLength), 0, frameHeader, 9, 4);

            uint checksum = ComputeChecksum(frameHeader, payload);
            byte[] checksumBytes = BitConverter.GetBytes(checksum);

            using var fs = new FileStream(_path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            fs.Position = _lastGoodEndOffset;

            fs.Write(frameHeader, 0, FrameHeaderSize);
            fs.Write(payload, 0, payloadLength);
            fs.Write(checksumBytes, 0, ChecksumSize);

            if (flushToDisk)
                fs.Flush(true);

            _lastGoodEndOffset = fs.Position;
        }

        return seq;
    }

    /// <summary>Append multiple entries in a single batch under one lock.</summary>
    public void AppendBatch(IReadOnlyList<TEntry> entries, bool flushToDisk = false)
    {
        if (entries.Count == 0) return;

        lock (_appendLock)
        {
            using var fs = new FileStream(_path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            fs.Position = _lastGoodEndOffset;

            foreach (var entry in entries)
            {
                byte[] payload = _serialize(entry);
                long seq = _nextSequence++;
                int payloadLength = payload.Length;

                byte[] frameHeader = new byte[FrameHeaderSize];
                frameHeader[0] = FrameTypeData;
                Buffer.BlockCopy(BitConverter.GetBytes(seq), 0, frameHeader, 1, 8);
                Buffer.BlockCopy(BitConverter.GetBytes(payloadLength), 0, frameHeader, 9, 4);

                uint checksum = ComputeChecksum(frameHeader, payload);
                byte[] checksumBytes = BitConverter.GetBytes(checksum);

                fs.Write(frameHeader, 0, FrameHeaderSize);
                fs.Write(payload, 0, payloadLength);
                fs.Write(checksumBytes, 0, ChecksumSize);
            }

            if (flushToDisk)
                fs.Flush(true);

            _lastGoodEndOffset = fs.Position;
        }
    }

    /// <summary>
    /// Replay all committed frames from the journal, invoking <paramref name="onEntry"/>
    /// for each valid entry in sequence order. Torn tail frames are ignored.
    /// </summary>
    public async Task ReplayAsync(Action<TEntry> onEntry, CancellationToken ct = default)
    {
        await _replayLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path)) return;

            using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
            if (fs.Length < HeaderSize + VersionSize) return;

            byte[] header = new byte[HeaderSize + VersionSize];
            int read = await fs.ReadAsync(header, ct).ConfigureAwait(false);
            if (read < HeaderSize + VersionSize) return;
            uint fileMagic = BitConverter.ToUInt32(header, 0);
            if (fileMagic != Magic) return;

            long offset = HeaderSize + VersionSize;

            while (offset < fs.Length)
            {
                ct.ThrowIfCancellationRequested();

                if (fs.Length - offset < FrameHeaderSize) break;

                byte[] frameHeader = new byte[FrameHeaderSize];
                read = await fs.ReadAsync(frameHeader, ct).ConfigureAwait(false);
                if (read < FrameHeaderSize) break; // torn tail

                byte frameType = frameHeader[0];
                long sequence = BitConverter.ToInt64(frameHeader, 1);
                int payloadLength = BitConverter.ToInt32(frameHeader, 9);

                if (payloadLength < 0 || payloadLength > 100_000_000) break;

                if (fs.Length - offset - FrameHeaderSize < payloadLength + ChecksumSize) break; // torn tail

                byte[] payload = new byte[payloadLength];
                read = await fs.ReadAsync(payload, ct).ConfigureAwait(false);
                if (read < payloadLength) break; // torn tail

                byte[] checksumBytes = new byte[ChecksumSize];
                read = await fs.ReadAsync(checksumBytes, ct).ConfigureAwait(false);
                if (read < ChecksumSize) break; // torn tail

                uint storedChecksum = BitConverter.ToUInt32(checksumBytes, 0);
                uint computed = ComputeChecksum(frameHeader, payload);

                if (storedChecksum != computed) break; // corrupt frame, stop replay

                var entry = _deserialize(payload);
                onEntry(entry);

                offset += FrameHeaderSize + payloadLength + ChecksumSize;
            }
        }
        finally
        {
            _replayLock.Release();
        }
    }

    /// <summary>
    /// Compact the journal: replay all valid entries, rewrite the journal from scratch
    /// containing only committed entries (torn tail discarded), and reset the sequence.
    /// </summary>
    public async Task CompactAsync(CancellationToken ct = default)
    {
        var entries = new List<TEntry>();
        await ReplayAsync(e => entries.Add(e), ct).ConfigureAwait(false);

        lock (_appendLock)
        {
            using var fs = new FileStream(_path, FileMode.Create, FileAccess.Write, FileShare.None);
            byte[] magic = BitConverter.GetBytes(Magic);
            byte[] version = BitConverter.GetBytes(Version);
            fs.Write(magic, 0, magic.Length);
            fs.Write(version, 0, version.Length);
            fs.Flush(true);

            _nextSequence = 1;
            _lastGoodEndOffset = HeaderSize + VersionSize;

            if (entries.Count == 0) return;

            // Re-append all entries under the same lock (already hold _appendLock)
            // We can't call Append (it takes the lock), so write directly.
            foreach (var entry in entries)
            {
                byte[] payload = _serialize(entry);
                long seq = _nextSequence++;
                int payloadLength = payload.Length;

                byte[] frameHeader = new byte[FrameHeaderSize];
                frameHeader[0] = FrameTypeData;
                Buffer.BlockCopy(BitConverter.GetBytes(seq), 0, frameHeader, 1, 8);
                Buffer.BlockCopy(BitConverter.GetBytes(payloadLength), 0, frameHeader, 9, 4);

                uint checksum = ComputeChecksum(frameHeader, payload);
                byte[] checksumBytes = BitConverter.GetBytes(checksum);

                fs.Write(frameHeader, 0, FrameHeaderSize);
                fs.Write(payload, 0, payloadLength);
                fs.Write(checksumBytes, 0, ChecksumSize);
            }

            fs.Flush(true);
            _lastGoodEndOffset = fs.Position;
        }
    }

    /// <summary>Flush any OS buffers to disk.</summary>
    public void Flush(bool flushToDisk = true)
    {
        lock (_appendLock)
        {
            using var fs = new FileStream(_path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            if (flushToDisk) fs.Flush(true);
            else fs.Flush();
        }
    }

    /// <summary>Number of committed entries (approximate, based on last sequence).</summary>
    public long NextSequence => _nextSequence;

    private static uint ComputeChecksum(byte[] frameHeader, byte[] payload)
    {
        // CRC32 over frame header (without checksum field) + payload
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in frameHeader)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
            {
                bool lsb = (crc & 1) != 0;
                crc >>= 1;
                if (lsb) crc ^= 0xEDB88320u;
            }
        }
        foreach (byte b in payload)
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

    public ValueTask DisposeAsync()
    {
        _replayLock.Dispose();
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        _replayLock.Dispose();
        GC.SuppressFinalize(this);
    }
}
