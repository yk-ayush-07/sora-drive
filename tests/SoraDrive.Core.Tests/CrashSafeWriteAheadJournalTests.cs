using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using SoraDrive.Core.Services;
using Xunit;

namespace SoraDrive.Core.Tests;

public sealed class CrashSafeWriteAheadJournalTests : IAsyncLifetime
{
    private readonly string _tempDir;
    private readonly string _walPath;

    public CrashSafeWriteAheadJournalTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sora-wal-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _walPath = Path.Combine(_tempDir, "test.wal");
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
        return Task.CompletedTask;
    }

    private CrashSafeWriteAheadJournal<string> NewJournal(string? path = null)
        => new(path ?? _walPath,
            bytes => JsonSerializer.Deserialize<string>(bytes) ?? string.Empty,
            s => JsonSerializer.SerializeToUtf8Bytes(s),
            new Sha256ChecksumProvider());

    [Fact]
    public async Task Append_And_Replay_ReturnsEntriesInSequenceOrder()
    {
        using var journal = NewJournal();

        long seq1 = journal.Append("entry-a");
        long seq2 = journal.Append("entry-b");
        long seq3 = journal.Append("entry-c");

        Assert.Equal(1, seq1);
        Assert.Equal(2, seq2);
        Assert.Equal(3, seq3);

        var replayed = new List<string>();
        await journal.ReplayAsync(e => replayed.Add(e));

        Assert.Equal(["entry-a", "entry-b", "entry-c"], replayed);
    }

    [Fact]
    public async Task ConcurrentAppends_AreAllReplayed()
    {
        using var journal = NewJournal();

        var tasks = new List<Task>();
        for (int i = 0; i < 50; i++)
        {
            int index = i;
            tasks.Add(Task.Run(() => journal.Append($"concurrent-{index}")));
        }
        await Task.WhenAll(tasks);

        var replayed = new List<string>();
        await journal.ReplayAsync(e => replayed.Add(e));

        Assert.Equal(50, replayed.Count);
        Assert.Equal(50, replayed.Distinct().Count());
    }

    [Fact]
    public async Task TornTail_TruncatedFrame_IsIgnoredOnReplay()
    {
        // Write two valid entries
        {
            using var journal = NewJournal();
            journal.Append("good-1");
            journal.Append("good-2");
        }

        // Append a torn tail: frame header claiming a payload that doesn't exist
        using (var fs = new FileStream(_walPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            byte[] fakeHeader = new byte[13];
            fakeHeader[0] = 0x01;
            BitConverter.GetBytes(999L).CopyTo(fakeHeader, 1);
            BitConverter.GetBytes(1000000).CopyTo(fakeHeader, 9);
            fs.Write(fakeHeader, 0, fakeHeader.Length);
        }

        var replayed = new List<string>();
        using (var journal = NewJournal())
        {
            await journal.ReplayAsync(e => replayed.Add(e));
        }

        Assert.Equal(["good-1", "good-2"], replayed);
    }

    [Fact]
    public async Task TornTail_ChecksumMismatch_IsIgnoredOnReplay()
    {
        // Write two valid entries
        {
            using var journal = NewJournal();
            journal.Append("good-1");
            journal.Append("good-2");
        }

        // Append a frame with bad checksum
        using (var fs = new FileStream(_walPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes("bad-checksum-entry");
            byte[] frameHeader = new byte[13];
            frameHeader[0] = 0x01;
            BitConverter.GetBytes(999L).CopyTo(frameHeader, 1);
            BitConverter.GetBytes(payload.Length).CopyTo(frameHeader, 9);
            fs.Write(frameHeader, 0, frameHeader.Length);
            fs.Write(payload, 0, payload.Length);
            fs.Write(new byte[4], 0, 4); // wrong checksum
        }

        var replayed = new List<string>();
        using (var journal = NewJournal())
        {
            await journal.ReplayAsync(e => replayed.Add(e));
        }

        Assert.Equal(["good-1", "good-2"], replayed);
    }

    [Fact]
    public async Task CompactAsync_RewritesJournal_WithOnlyCommittedEntries()
    {
        // Write entries + torn tail
        {
            using var journal = NewJournal();
            journal.Append("entry-1");
            journal.Append("entry-2");
            journal.Append("entry-3");

            using var fs = new FileStream(_walPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            byte[] torn = new byte[5];
            fs.Write(torn, 0, 5);
        }

        using (var journal = NewJournal())
        {
            await journal.CompactAsync();

            var replayed = new List<string>();
            await journal.ReplayAsync(e => replayed.Add(e));

            Assert.Equal(["entry-1", "entry-2", "entry-3"], replayed);
        }
    }

    [Fact]
    public void Flush_WithFlushToDisk_WritesToDisk()
    {
        using var journal = NewJournal();
        journal.Append("flush-me", flushToDisk: true);

        Assert.True(File.Exists(_walPath));
        Assert.True(new FileInfo(_walPath).Length > 0);
    }
}
