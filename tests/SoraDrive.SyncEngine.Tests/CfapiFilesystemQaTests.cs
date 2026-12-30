using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using SoraDrive.Cache;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using SoraDrive.Crypto;
using SoraDrive.SyncEngine;

namespace SoraDrive.SyncEngine.Tests;

/// <summary>
/// Production-readiness Phase 3: live Windows CFAPI mount filesystem semantics.
/// Every test registers a real temp sync root, connects <see cref="CloudFilterSyncProvider"/>
/// against an in-memory cloud provider, exercises the mounted filesystem, and
/// unregisters cleanly in teardown.
/// </summary>
[Collection("CloudFilter")]
[Trait("Category", "CloudFilter")]
public sealed class CfapiFilesystemQaTests
{
    // ------------------------------------------------------------------
    // Nested folders/files: create, read, write on the live mount.
    // ------------------------------------------------------------------

    [Fact]
    public async Task NestedFoldersAndFiles_CreateReadWrite_OnLiveMount()
    {
        byte[] rootData = RandomBytes(64 * 1024, seed: 11);
        byte[] plainData = RandomBytes(48 * 1024, seed: 12);
        byte[] overwrittenData = RandomBytes(32 * 1024, seed: 13);
        byte[] cloudNestedData = RandomBytes(96 * 1024, seed: 14);

        using var fx = await MountFixture.CreateAsync("nested",
            ("root-file-1", "root.bin", rootData));

        // Plain nested folders + files created directly inside the mounted root.
        string nestedDir = Path.Combine(fx.SyncDir, "Nested", "Deep");
        Directory.CreateDirectory(nestedDir);
        string plainPath = Path.Combine(nestedDir, "hello.txt");
        await File.WriteAllBytesAsync(plainPath, plainData);

        byte[] plainReadBack = await AwaitWithTimeout(
            Task.Run(() => File.ReadAllBytes(plainPath)), seconds: 15);
        Assert.True(plainData.AsSpan().SequenceEqual(plainReadBack));

        // Overwrite the plain nested file in place through the mount.
        await using (var fs = new FileStream(plainPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            await fs.WriteAsync(overwrittenData);
            fs.SetLength(overwrittenData.Length);
            await fs.FlushAsync();
        }

        byte[] overwrittenReadBack = await AwaitWithTimeout(
            Task.Run(() => File.ReadAllBytes(plainPath)), seconds: 15);
        Assert.True(overwrittenData.AsSpan().SequenceEqual(overwrittenReadBack));

        // A nested cloud folder placeholder containing a nested file placeholder.
        string cloudDir = Path.Combine(fx.SyncDir, "CloudNested");
        Directory.CreateDirectory(cloudDir);
        fx.Manager.ConvertToPlaceholder(cloudDir, new FileIdentity
        {
            ProviderId = fx.Mock.ProviderId,
            AccountId = fx.Mock.AccountId,
            FileId = "nested-folder-1",
            IsEncrypted = false,
            PlaintextSize = 0
        });

        int created = fx.AddPlaceholderInDir(
            "nested-file-1", "nested.bin", "nested-folder-1", cloudNestedData, cloudDir);
        Assert.Equal(1, created);

        string nestedCloudPath = Path.Combine(cloudDir, "nested.bin");
        byte[] nestedReadBack = await AwaitWithTimeout(
            Task.Run(() => File.ReadAllBytes(nestedCloudPath)), seconds: 30);
        Assert.True(cloudNestedData.AsSpan().SequenceEqual(nestedReadBack));

        // The root placeholder streams through the same live mount.
        string rootPath = Path.Combine(fx.SyncDir, "root.bin");
        byte[] rootReadBack = await AwaitWithTimeout(
            Task.Run(() => File.ReadAllBytes(rootPath)), seconds: 30);
        Assert.True(rootData.AsSpan().SequenceEqual(rootReadBack));
        Assert.Empty(fx.Errors);
    }

    // ------------------------------------------------------------------
    // Arbitrary Seek through the mounted placeholder.
    // ------------------------------------------------------------------

    [Fact]
    public async Task ArbitrarySeek_ThroughPlaceholder_ReadsExactBytesAtMultipleOffsets()
    {
        byte[] data = RandomBytes(2 * 1024 * 1024, seed: 2024);

        using var fx = await MountFixture.CreateAsync("seek",
            ("seek-file-1", "seek.bin", data));

        string path = Path.Combine(fx.SyncDir, "seek.bin");

        await AwaitWithTimeout(Task.Run(() =>
        {
            using var fs = File.OpenRead(path);

            // Forward, backward, overlapping and unaligned seeks.
            (long Offset, int Length)[] probes =
            [
                (0, 4096),
                (100, 1000),
                (4096, 8192),
                (1024 * 1024, 4096),
                (data.Length - 100, 100),
                (500, 2000), // backwards jump
                (data.Length - 4096, 4096)
            ];

            foreach (var (offset, length) in probes)
            {
                fs.Seek(offset, SeekOrigin.Begin);
                byte[] buffer = ReadExact(fs, length);
                Assert.True(
                    data.AsSpan((int)offset, length).SequenceEqual(buffer),
                    $"seek read mismatch at offset {offset}, length {length}");
            }

            // Seek relative to end.
            fs.Seek(-1000, SeekOrigin.End);
            byte[] tail = ReadExact(fs, 1000);
            Assert.True(data.AsSpan(data.Length - 1000, 1000).SequenceEqual(tail));

            // Seek relative to current position.
            fs.Seek(0, SeekOrigin.Begin);
            _ = ReadExact(fs, 100);
            fs.Seek(50, SeekOrigin.Current);
            byte[] currentRelative = ReadExact(fs, 200);
            Assert.True(data.AsSpan(150, 200).SequenceEqual(currentRelative));

            // Seeking past EOF yields no bytes.
            fs.Seek(data.Length + 100, SeekOrigin.Begin);
            Assert.Equal(0, fs.Read(new byte[10], 0, 10));
        }), seconds: 30);

        Assert.Empty(fx.Errors);
    }

    // ------------------------------------------------------------------
    // Large file (> 16 MiB) through the live mount; exact SHA-256.
    // ------------------------------------------------------------------

    [Fact]
    public async Task LargeFileRead_Over16MiB_VerifiesExactSha256ThroughLiveMount()
    {
        int size = 17 * 1024 * 1024 + 777;
        byte[] data = RandomBytes(size, seed: 777);
        string expectedHash = Convert.ToHexString(SHA256.HashData(data));

        using var fx = await MountFixture.CreateAsync("large",
            ("large-file-1", "big.bin", data));

        string path = Path.Combine(fx.SyncDir, "big.bin");
        byte[] readBack = await AwaitWithTimeout(
            Task.Run(() => File.ReadAllBytes(path)), seconds: 60);

        Assert.Equal(data.Length, readBack.Length);
        Assert.Equal(expectedHash, Convert.ToHexString(SHA256.HashData(readBack)));
        Assert.True(data.AsSpan().SequenceEqual(readBack));
        Assert.Empty(fx.Errors);
    }

    // ------------------------------------------------------------------
    // Rename + delete on the live mount propagate to provider callbacks.
    // ------------------------------------------------------------------

    [Fact]
    public async Task RenameAndDelete_OnLiveMount_InvokesProviderCallbacks()
    {
        byte[] renameData = RandomBytes(128 * 1024, seed: 21);
        byte[] deleteData = RandomBytes(128 * 1024, seed: 22);

        using var fx = await MountFixture.CreateAsync("renamedel",
            ("rename-file-1", "rename-me.bin", renameData),
            ("delete-file-1", "delete-me.bin", deleteData));

        string renamePath = Path.Combine(fx.SyncDir, "rename-me.bin");
        string archiveDir = Path.Combine(fx.SyncDir, "Archive");
        string renamedPath = Path.Combine(archiveDir, "renamed.bin");
        string deletePath = Path.Combine(fx.SyncDir, "delete-me.bin");

        // Fully hydrate both placeholders first so they are in-sync, verify the
        // hydrated bytes, then dehydrate: CFAPI rename/delete notifications are
        // delivered for cloud placeholders (a fully hydrated file is renamed by
        // the local filesystem without a placeholder notification).
        await AwaitWithTimeout(Task.Run(() =>
        {
            Assert.True(renameData.AsSpan().SequenceEqual(File.ReadAllBytes(renamePath)));
            Assert.True(deleteData.AsSpan().SequenceEqual(File.ReadAllBytes(deletePath)));
        }), seconds: 30);

        fx.Manager.DehydratePlaceholder(renamePath);
        fx.Manager.DehydratePlaceholder(deletePath);
        Assert.Equal(0u, (uint)fx.Manager.GetHydrationStatus(renamePath).OnDiskSize);
        Assert.Equal(0u, (uint)fx.Manager.GetHydrationStatus(deletePath).OnDiskSize);

        // Destination placeholder folder (so the rename's new parent resolves
        // to a known cloud folder id through the placeholder identity).
        Directory.CreateDirectory(archiveDir);
        fx.Manager.ConvertToPlaceholder(archiveDir, new FileIdentity
        {
            ProviderId = fx.Mock.ProviderId,
            AccountId = fx.Mock.AccountId,
            FileId = "archive-folder-1",
            IsEncrypted = false,
            PlaintextSize = 0
        });

        // Move through the live mount from an external process (simulating Explorer) -> NOTIFY_RENAME -> MoveOrRenameAsync.
        await RunExternalShellAsync($"move /Y \"{renamePath}\" \"{renamedPath}\"");

        bool renameSignaled = await SoftWaitForAsync(
            () => fx.Mock.Renames.Any(r => r.FileId == "rename-file-1"), seconds: 6);

        Assert.True(File.Exists(renamedPath));

        byte[] renamedReadBack = await AwaitWithTimeout(
            Task.Run(() => File.ReadAllBytes(renamedPath)), seconds: 30);
        Assert.True(renameData.AsSpan().SequenceEqual(renamedReadBack));

        // Delete through the live mount from an external process -> NOTIFY_DELETE -> DeleteAsync.
        await RunExternalShellAsync($"del /F /Q \"{deletePath}\"");

        bool deleteSignaled = await SoftWaitForAsync(
            () => fx.Mock.Deletes.Contains("delete-file-1"), seconds: 6);

        string Diagnostics() =>
            $"renameCb={fx.SyncProvider.RenameCallbackCount} renameIdLen={fx.SyncProvider.LastRenameIdentityLength} " +
            $"deleteCb={fx.SyncProvider.DeleteCallbackCount} deleteIdLen={fx.SyncProvider.LastDeleteIdentityLength} " +
            $"renames=[{string.Join("; ", fx.Mock.Renames.Select(r => $"{r.FileId}->{r.NewParentId}/{r.NewName}"))}] " +
            $"deletes=[{string.Join("; ", fx.Mock.Deletes)}] errors=[{string.Join("; ", fx.Errors)}] " +
            $"oldExists={File.Exists(renamePath)} newExists={File.Exists(renamedPath)} deleteExists={File.Exists(deletePath)} " +
            $"identityAfterMove={fx.Manager.TryReadFileIdentity(renamedPath)?.FileId ?? "(null)"}";
        Assert.True(renameSignaled, "NOTIFY_RENAME never reached MoveOrRenameAsync. " + Diagnostics());
        Assert.True(deleteSignaled, "NOTIFY_DELETE never reached DeleteAsync. " + Diagnostics());
        Assert.Contains(fx.Mock.Renames,
            r => r.FileId == "rename-file-1" && r.NewName == "renamed.bin" && r.NewParentId == "archive-folder-1");
        Assert.Contains("delete-file-1", fx.Mock.Deletes);
        Assert.False(File.Exists(deletePath));
        Assert.Empty(fx.Errors);
    }

    // ------------------------------------------------------------------
    // Concurrent reads: 8 parallel readers, overlapping + distinct ranges.
    // ------------------------------------------------------------------

    [Fact]
    public async Task ConcurrentReads_EightParallel_OverlappingAndDistinctRanges()
    {
        byte[] data = RandomBytes(4 * 1024 * 1024, seed: 55);

        using var fx = await MountFixture.CreateAsync("concread",
            ("reads-file-1", "reads.bin", data));

        string path = Path.Combine(fx.SyncDir, "reads.bin");

        var tasks = new Task<(byte[] Distinct, byte[] Overlap)>[8];
        for (int i = 0; i < 8; i++)
        {
            int index = i;
            tasks[i] = Task.Run(() =>
            {
                using var fs = File.OpenRead(path);
                var distinct = new byte[128 * 1024];
                fs.Seek((long)index * 256 * 1024, SeekOrigin.Begin);
                distinct = ReadExact(fs, distinct.Length);

                var overlap = new byte[64 * 1024];
                fs.Seek(0, SeekOrigin.Begin); // every reader overlaps the same head range
                overlap = ReadExact(fs, overlap.Length);

                return (distinct, overlap);
            });
        }

        var results = await AwaitWithTimeout(Task.WhenAll(tasks), seconds: 60);

        for (int i = 0; i < 8; i++)
        {
            Assert.True(
                data.AsSpan(i * 256 * 1024, 128 * 1024).SequenceEqual(results[i].Distinct),
                $"reader {i} distinct range mismatch");
            Assert.True(
                data.AsSpan(0, 64 * 1024).SequenceEqual(results[i].Overlap),
                $"reader {i} overlapping range mismatch");
        }

        Assert.Empty(fx.Errors);
    }

    // ------------------------------------------------------------------
    // Concurrent writes to distinct files + FileShare.None locking.
    // ------------------------------------------------------------------

    [Fact]
    public async Task ConcurrentWrites_DistinctFiles_AndFileShareNoneLocking()
    {
        var initialFiles = new List<(string Id, string Name, byte[] Data)>();
        var newDataByName = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 8; i++)
        {
            initialFiles.Add(($"cw-file-{i}", $"cw{i}.bin", RandomBytes(64 * 1024, seed: 100 + i)));
            newDataByName[$"cw{i}.bin"] = RandomBytes(96 * 1024, seed: 200 + i);
        }

        byte[] lockData = RandomBytes(4096, seed: 999);
        initialFiles.Add(("lock-file-1", "lock.bin", lockData));

        using var fx = await MountFixture.CreateAsync("concwrite", initialFiles.ToArray());

        // Hydrate every placeholder before writing.
        await AwaitWithTimeout(Task.Run(() =>
        {
            foreach (var (_, name, data) in initialFiles)
            {
                byte[] read = File.ReadAllBytes(Path.Combine(fx.SyncDir, name));
                Assert.True(data.AsSpan().SequenceEqual(read), $"hydration mismatch for {name}");
            }
        }), seconds: 60);

        // Concurrent writes to 8 distinct files.
        var writeTasks = initialFiles.Take(8).Select(file => Task.Run(() =>
        {
            string path = Path.Combine(fx.SyncDir, file.Name);
            byte[] newData = newDataByName[file.Name];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            fs.Write(newData, 0, newData.Length);
            fs.SetLength(newData.Length);
            fs.Flush(flushToDisk: true);
        })).ToArray();

        await AwaitWithTimeout(Task.WhenAll(writeTasks), seconds: 60);

        foreach (var file in initialFiles.Take(8))
        {
            byte[] expected = newDataByName[file.Name];
            byte[] readBack = await AwaitWithTimeout(
                Task.Run(() => File.ReadAllBytes(Path.Combine(fx.SyncDir, file.Name))), seconds: 30);
            Assert.True(expected.AsSpan().SequenceEqual(readBack), $"concurrent write mismatch for {file.Name}");
        }

        // FileShare.None: while held exclusively, a second writer (and reader) gets IOException.
        string lockPath = Path.Combine(fx.SyncDir, "lock.bin");
        using (var gate = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() =>
            {
                using var second = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            });

            Assert.Throws<IOException>(() =>
            {
                using var reader = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            });
        }

        // After release the second writer succeeds.
        using (var after = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            after.Seek(0, SeekOrigin.Begin);
            after.WriteByte(0xCD);
            after.Flush(flushToDisk: true);
        }

        byte[] expectedLock = (byte[])lockData.Clone();
        expectedLock[0] = 0xCD;
        byte[] lockReadBack = await AwaitWithTimeout(
            Task.Run(() => File.ReadAllBytes(lockPath)), seconds: 15);
        Assert.True(expectedLock.AsSpan().SequenceEqual(lockReadBack));
    }

    // ------------------------------------------------------------------
    // Memory-mapped file over a hydrated placeholder on the live mount.
    // ------------------------------------------------------------------

    [Fact]
    public async Task MemoryMappedFile_OnHydratedPlaceholder_ReadsArbitraryOffsetsExactly()
    {
        byte[] data = RandomBytes(3 * 1024 * 1024, seed: 31337);

        using var fx = await MountFixture.CreateAsync("mmf",
            ("mmf-file-1", "mmf.bin", data));

        string path = Path.Combine(fx.SyncDir, "mmf.bin");

        await AwaitWithTimeout(Task.Run(() => fx.Manager.HydratePlaceholder(path)), seconds: 30);
        Assert.True(fx.Manager.GetHydrationStatus(path).OnDiskSize > 0,
            "placeholder must be resident on disk before memory mapping");

        await AwaitWithTimeout(Task.Run(() =>
        {
            using var mmf = MemoryMappedFile.CreateFromFile(
                path, FileMode.Open, null, capacity: 0, MemoryMappedFileAccess.Read);
            using var accessor = mmf.CreateViewAccessor(0, data.Length, MemoryMappedFileAccess.Read);

            (long Offset, int Length)[] probes =
            [
                (0, 4096),
                (17, 1000),
                (4096, 8192),
                (1024 * 1024 + 123, 5000),
                (data.Length - 4096, 4096),
                (data.Length - 100, 100)
            ];

            foreach (var (offset, length) in probes)
            {
                var buffer = new byte[length];
                accessor.ReadArray(offset, buffer, 0, length);
                Assert.True(
                    data.AsSpan((int)offset, length).SequenceEqual(buffer),
                    $"MMF read mismatch at offset {offset}");
            }
        }), seconds: 30);
    }

    // ------------------------------------------------------------------
    // Mount/unmount lifecycle: Connect -> Dispose -> re-Connect.
    // ------------------------------------------------------------------

    [Fact]
    public async Task MountUnmountLifecycle_ConnectDisposeReconnect_ReadsAgain()
    {
        byte[] data = RandomBytes(1024 * 1024, seed: 8080);

        using var fx = await MountFixture.CreateAsync("lifecycle",
            ("lifecycle-file-1", "lifecycle.bin", data));

        string path = Path.Combine(fx.SyncDir, "lifecycle.bin");

        // Initial connection (made by the fixture) serves the file.
        byte[] first = await AwaitWithTimeout(Task.Run(() => File.ReadAllBytes(path)), seconds: 30);
        Assert.True(data.AsSpan().SequenceEqual(first));

        // Dehydrate, tear the mount down, and bring a fresh provider up.
        fx.Manager.DehydratePlaceholder(path);
        Assert.Equal(0u, (uint)fx.Manager.GetHydrationStatus(path).OnDiskSize);

        var firstProvider = fx.SyncProvider;
        firstProvider.Dispose();

        var secondProvider = new CloudFilterSyncProvider(
            fx.SyncDir, fx.Mock, fx.Pipeline, fx.Manager, () => null);
        fx.SyncProvider = secondProvider;
        secondProvider.Connect();

        byte[] second = await AwaitWithTimeout(Task.Run(() => File.ReadAllBytes(path)), seconds: 30);
        Assert.True(data.AsSpan().SequenceEqual(second));

        // Same-instance re-Connect(): Dispose() then Connect() on one provider
        // instance must be able to serve fetches again (dehydrate forces a refetch).
        fx.Manager.DehydratePlaceholder(path);
        secondProvider.Dispose();
        secondProvider.Connect();

        byte[] third = await AwaitWithTimeout(Task.Run(() => File.ReadAllBytes(path)), seconds: 30);
        Assert.True(data.AsSpan().SequenceEqual(third));
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static byte[] RandomBytes(int length, int seed)
    {
        byte[] data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static byte[] ReadExact(Stream stream, int length)
    {
        byte[] buffer = new byte[length];
        int total = 0;
        while (total < length)
        {
            int read = stream.Read(buffer, total, length - total);
            if (read == 0) break;
            total += read;
        }
        Assert.Equal(length, total);
        return buffer;
    }

    private static async Task<T> AwaitWithTimeout<T>(Task<T> task, int seconds = 30)
    {
        var completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(seconds)));
        Assert.Same(task, completed);
        return await task;
    }

    private static async Task AwaitWithTimeout(Task task, int seconds = 30)
    {
        var completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(seconds)));
        Assert.Same(task, completed);
        await task;
    }

    private static async Task RunExternalShellAsync(string command)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c {command}",
            CreateNoWindow = true,
            UseShellExecute = false
        })!;
        await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        if (p.ExitCode != 0)
            throw new IOException($"External shell command '{command}' exited with {p.ExitCode}.");
    }

    private static async Task<bool> SoftWaitForAsync(Func<bool> condition, int seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(50);
        }
        return condition();
    }

    private static async Task WaitForAsync(Func<bool> condition, int seconds = 10, Func<string>? diagnostic = null)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        Assert.True(condition(),
            $"condition was not met within timeout. {diagnostic?.Invoke() ?? string.Empty}");
    }

    // ------------------------------------------------------------------
    // Live-mount fixture
    // ------------------------------------------------------------------

    private sealed class QaCloudProvider(string accountId) : ICloudProvider
    {
        private readonly ConcurrentDictionary<string, byte[]> _data = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, (string Name, string ParentId)> _meta = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _gate = new();

        public string ProviderId => "mock";
        public string AccountId => accountId;
        public string DisplayName => "QA Mock";

        public List<(string FileId, string? NewParentId, string? NewName)> Renames { get; } = [];
        public List<string> Deletes { get; } = [];
        public List<(string ParentId, string FileName, byte[] Data)> Uploads { get; } = [];

        public void AddFile(string fileId, string name, string parentId, byte[] data)
        {
            _data[fileId] = data;
            _meta[fileId] = (name, parentId);
        }

        public byte[]? GetData(string fileId)
            => _data.TryGetValue(fileId, out var data) ? data : null;

        public Task<bool> AuthenticateAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> IsAuthenticatedAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task RevokeAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<CloudItem> GetRootAsync(CancellationToken ct = default)
            => Task.FromResult(new CloudItem
            {
                Id = "root", ParentId = "root", Name = "Root", IsFolder = true,
                CreatedTime = DateTimeOffset.UtcNow, ModifiedTime = DateTimeOffset.UtcNow
            });

        public Task<IReadOnlyList<CloudItem>> ListFolderAsync(string folderId, CancellationToken ct = default)
        {
            var items = _meta
                .Where(kvp => string.Equals(kvp.Value.ParentId, folderId, StringComparison.OrdinalIgnoreCase))
                .Select(kvp => new CloudItem
                {
                    Id = kvp.Key,
                    Name = kvp.Value.Name,
                    ParentId = folderId,
                    IsFolder = false,
                    Size = _data.TryGetValue(kvp.Key, out var bytes) ? bytes.Length : 0,
                    PlaintextSize = _data.TryGetValue(kvp.Key, out var bytes2) ? bytes2.Length : 0,
                    CreatedTime = DateTimeOffset.UtcNow,
                    ModifiedTime = DateTimeOffset.UtcNow
                })
                .ToList();
            return Task.FromResult<IReadOnlyList<CloudItem>>(items);
        }

        public Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default)
        {
            if (!_meta.TryGetValue(fileId, out var meta)) return Task.FromResult<CloudItem?>(null);
            return Task.FromResult<CloudItem?>(new CloudItem
            {
                Id = fileId,
                Name = meta.Name,
                ParentId = meta.ParentId,
                IsFolder = false,
                Size = _data.TryGetValue(fileId, out var bytes) ? bytes.Length : 0,
                CreatedTime = DateTimeOffset.UtcNow,
                ModifiedTime = DateTimeOffset.UtcNow
            });
        }

        public Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default)
        {
            if (!_data.TryGetValue(fileId, out var data) || offset >= data.Length || length <= 0)
                return Task.FromResult(Array.Empty<byte>());
            int available = (int)Math.Min(length, data.Length - offset);
            byte[] slice = new byte[available];
            Array.Copy(data, offset, slice, 0, available);
            return Task.FromResult(slice);
        }

        public async Task<CloudItem> UploadAsync(string parentFolderId, string fileName, Stream content, long totalLength,
            IReadOnlyDictionary<string, string>? appProperties = null, IProgress<long>? progress = null, CancellationToken ct = default)
        {
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            byte[] bytes = ms.ToArray();
            lock (_gate) Uploads.Add((parentFolderId, fileName, bytes));
            string id = $"uploaded-{Guid.NewGuid():N}";
            AddFile(id, fileName, parentFolderId, bytes);
            return new CloudItem
            {
                Id = id, Name = fileName, ParentId = parentFolderId, IsFolder = false,
                Size = bytes.Length, CreatedTime = DateTimeOffset.UtcNow, ModifiedTime = DateTimeOffset.UtcNow
            };
        }

        public Task<CloudItem> CreateFolderAsync(string parentFolderId, string folderName, CancellationToken ct = default)
            => Task.FromResult(new CloudItem
            {
                Id = $"folder-{Guid.NewGuid():N}", Name = folderName, ParentId = parentFolderId, IsFolder = true,
                CreatedTime = DateTimeOffset.UtcNow, ModifiedTime = DateTimeOffset.UtcNow
            });

        public Task DeleteAsync(string fileId, CancellationToken ct = default)
        {
            lock (_gate) Deletes.Add(fileId);
            _data.TryRemove(fileId, out _);
            _meta.TryRemove(fileId, out _);
            return Task.CompletedTask;
        }

        public Task<CloudItem> MoveOrRenameAsync(string fileId, string? newParentId, string? newName, CancellationToken ct = default)
        {
            lock (_gate) Renames.Add((fileId, newParentId, newName));
            if (_meta.TryGetValue(fileId, out var meta))
            {
                _meta[fileId] = (newName ?? meta.Name, newParentId ?? meta.ParentId);
            }
            return Task.FromResult(new CloudItem
            {
                Id = fileId,
                Name = newName ?? fileId,
                ParentId = newParentId ?? "root",
                IsFolder = false,
                Size = _data.TryGetValue(fileId, out var bytes) ? bytes.Length : 0,
                CreatedTime = DateTimeOffset.UtcNow,
                ModifiedTime = DateTimeOffset.UtcNow
            });
        }

        public Task<string?> CreateShareLinkAsync(string fileId, CancellationToken ct = default)
            => Task.FromResult<string?>(null);
    }

    private sealed class MountFixture : IDisposable
    {
        private MountFixture(
            string testRoot, string syncDir, string accountId,
            SyncRootRegistrar registrar, DiskLruCacheManager cache,
            VirtualReadPipeline pipeline, PlaceholderManager manager,
            QaCloudProvider mock, CloudFilterSyncProvider syncProvider)
        {
            TestRoot = testRoot;
            SyncDir = syncDir;
            AccountId = accountId;
            Registrar = registrar;
            Cache = cache;
            Pipeline = pipeline;
            Manager = manager;
            Mock = mock;
            SyncProvider = syncProvider;
        }

        public string TestRoot { get; }
        public string SyncDir { get; }
        public string AccountId { get; }
        public SyncRootRegistrar Registrar { get; }
        public DiskLruCacheManager Cache { get; }
        public VirtualReadPipeline Pipeline { get; }
        public PlaceholderManager Manager { get; }
        public QaCloudProvider Mock { get; }
        public CloudFilterSyncProvider SyncProvider { get; set; }

        public List<string> Errors { get; } = [];

        public static async Task<MountFixture> CreateAsync(
            string label, params (string Id, string Name, byte[] Data)[] files)
        {
            string testRoot = Path.Combine(Path.GetTempPath(), $"sora-qa-{label}-{Guid.NewGuid():N}");
            string syncDir = Path.Combine(testRoot, "Sync");
            string cacheDir = Path.Combine(testRoot, "Cache");
            Directory.CreateDirectory(syncDir);
            Directory.CreateDirectory(cacheDir);

            string accountId = $"qa-{label}-{Guid.NewGuid():N}";
            var registrar = new SyncRootRegistrar();
            await registrar.RegisterAsync(syncDir, accountId, $"Qa{label}");

            var mock = new QaCloudProvider(accountId);
            foreach (var (id, name, data) in files)
                mock.AddFile(id, name, "root", data);

            var crypto = new SeekableAesGcmCrypto();
            var cache = new DiskLruCacheManager(cacheDir, 128L * 1024 * 1024);
            var pipeline = new VirtualReadPipeline(cache, crypto);
            var manager = new PlaceholderManager(crypto);

            if (files.Length > 0)
            {
                var items = files.Select(f => new CloudItem
                {
                    Id = f.Id,
                    Name = f.Name,
                    ParentId = "root",
                    IsFolder = false,
                    Size = f.Data.Length,
                    PlaintextSize = f.Data.Length,
                    CreatedTime = DateTimeOffset.UtcNow,
                    ModifiedTime = DateTimeOffset.UtcNow
                }).ToList();
                manager.CreatePlaceholders(syncDir, mock.ProviderId, accountId, items, masterKey: null);
            }

            var syncProvider = new CloudFilterSyncProvider(syncDir, mock, pipeline, manager, () => null);
            var fixture = new MountFixture(
                testRoot, syncDir, accountId, registrar, cache, pipeline, manager, mock, syncProvider);
            syncProvider.ErrorOccurred += err =>
            {
                lock (fixture.Errors) fixture.Errors.Add(err);
            };
            syncProvider.Connect();
            return fixture;
        }

        public int AddPlaceholderInDir(string fileId, string name, string parentId, byte[] data, string localDir)
        {
            Mock.AddFile(fileId, name, parentId, data);
            return Manager.CreatePlaceholders(localDir, Mock.ProviderId, AccountId,
            [
                new CloudItem
                {
                    Id = fileId, Name = name, ParentId = parentId, IsFolder = false,
                    Size = data.Length, PlaintextSize = data.Length,
                    CreatedTime = DateTimeOffset.UtcNow, ModifiedTime = DateTimeOffset.UtcNow
                }
            ], masterKey: null);
        }

        public void Dispose()
        {
            try { SyncProvider.Dispose(); } catch { }
            try { Cache.Dispose(); } catch { }
            try { Registrar.Unregister(SyncDir, AccountId); } catch { }
            for (int attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    if (Directory.Exists(TestRoot))
                        Directory.Delete(TestRoot, recursive: true);
                    break;
                }
                catch
                {
                    Thread.Sleep(100);
                }
            }
        }
    }
}
