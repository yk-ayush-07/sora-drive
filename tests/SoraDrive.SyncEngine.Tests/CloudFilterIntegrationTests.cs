using System.Runtime.InteropServices;
using Windows.Storage.Provider;
using SoraDrive.Cache;
using SoraDrive.Core.Configuration;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using SoraDrive.Crypto;
using SoraDrive.SyncEngine;

namespace SoraDrive.SyncEngine.Tests;

[Trait("Category", "CloudFilter")]
public class CloudFilterIntegrationTests
{
    [Fact]
    public async Task RegisterSyncRootAndCreatePlaceholder_CreatesZeroAllocationCloudFile()
    {
        string testRoot = Path.Combine(Path.GetTempPath(), $"sora-cfapi-{Guid.NewGuid():N}");
        var registrar = new SyncRootRegistrar();

        try
        {
            await registrar.RegisterAsync(testRoot, "test-acc", "SoraTest");

            var manager = new PlaceholderManager(new SeekableAesGcmCrypto());
            int created = manager.CreatePlaceholders(
                testRoot,
                "google-drive",
                "test-acc",
                [
                    new CloudItem
                    {
                        Id = "remote-video-1",
                        Name = "sample-4k-92gb.mov",
                        ParentId = "root",
                        IsFolder = false,
                        Size = 92L * 1024 * 1024 * 1024,
                        CreatedTime = DateTimeOffset.UtcNow,
                        ModifiedTime = DateTimeOffset.UtcNow
                    }
                ],
                masterKey: null);

            Assert.Equal(1, created);
            string placeholderPath = Path.Combine(testRoot, "sample-4k-92gb.mov");
            Assert.True(File.Exists(placeholderPath));

            var fi = new FileInfo(placeholderPath);
            Assert.Equal(92L * 1024 * 1024 * 1024, fi.Length);

            FileIdentity? roundTripped = manager.TryReadFileIdentity(placeholderPath);
            Assert.NotNull(roundTripped);
            Assert.Equal("google-drive", roundTripped!.ProviderId);
            Assert.Equal("test-acc", roundTripped.AccountId);
            Assert.Equal("remote-video-1", roundTripped.FileId);
            Assert.Equal(92L * 1024 * 1024 * 1024, roundTripped.PlaintextSize);
        }
        finally
        {
            registrar.Unregister(testRoot, "test-acc");
            if (Directory.Exists(testRoot))
                Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public async Task RegisterSyncRoot_IsIdempotentAcrossRepeatedCallsAndDeduplicatesBatchNames()
    {
        string testRoot = Path.Combine(Path.GetTempPath(), $"sora-idem-{Guid.NewGuid():N}");
        var registrar = new SyncRootRegistrar();

        try
        {
            await registrar.RegisterAsync(testRoot, "idem-acc", "IdemTest");
            await registrar.RegisterAsync(testRoot, "idem-acc", "IdemTest");

            Assert.DoesNotContain(
                StorageProviderSyncRootManager.GetCurrentSyncRoots(),
                r => string.Equals(r.Id, "SoraDrive!idem-acc", StringComparison.OrdinalIgnoreCase));

            var manager = new PlaceholderManager(new SeekableAesGcmCrypto());
            int created = manager.CreatePlaceholders(
                testRoot,
                "google-drive",
                "idem-acc",
                [
                    new CloudItem { Id = "id-aaa111", Name = "notes.txt", ParentId = "root", IsFolder = false, Size = 100, CreatedTime = DateTimeOffset.UtcNow, ModifiedTime = DateTimeOffset.UtcNow },
                    new CloudItem { Id = "id-bbb222", Name = "notes.txt", ParentId = "root", IsFolder = false, Size = 200, CreatedTime = DateTimeOffset.UtcNow, ModifiedTime = DateTimeOffset.UtcNow }
                ],
                masterKey: null);

            Assert.Equal(2, created);
            Assert.True(File.Exists(Path.Combine(testRoot, "notes.txt")));
            Assert.True(File.Exists(Path.Combine(testRoot, "notes (id-bbb).txt")));
        }
        finally
        {
            registrar.Unregister(testRoot, "idem-acc");
            if (Directory.Exists(testRoot))
                Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ConnectAndReadPlaceholder_StreamsBytesThroughCloudFilter()
    {
        string testRoot = Path.Combine(Path.GetTempPath(), $"sora-read-{Guid.NewGuid():N}");
        string syncDir = Path.Combine(testRoot, "Sync");
        string cacheDir = Path.Combine(testRoot, "Cache");
        Directory.CreateDirectory(syncDir);
        Directory.CreateDirectory(cacheDir);

        var registrar = new SyncRootRegistrar();
        try
        {
            await registrar.RegisterAsync(syncDir, "read-acc", "ReadTest");

            byte[] remotePayload = new byte[5 * 1024 * 1024 + 1234];
            new Random(12345).NextBytes(remotePayload);
            var mockProvider = new InMemoryCloudProvider("read-acc", "sample.bin", remotePayload);

            var crypto = new SeekableAesGcmCrypto();
            using var cache = new DiskLruCacheManager(cacheDir, 32 * 1024 * 1024);
            var pipeline = new VirtualReadPipeline(cache, crypto);
            var manager = new PlaceholderManager(crypto);
            manager.CreatePlaceholders(
                syncDir,
                mockProvider.ProviderId,
                mockProvider.AccountId,
                await mockProvider.ListFolderAsync("root"),
                masterKey: null);

            var transferredOffsets = new List<(long Offset, long Length)>();
            var errors = new List<string>();
            using var provider = new CloudFilterSyncProvider(syncDir, mockProvider, pipeline, manager, () => null);
            provider.HydrationTrace += (proc, _, offset, length) =>
            {
                if (proc == "TransferChunk")
                    lock (transferredOffsets) transferredOffsets.Add((offset, length));
            };
            provider.ErrorOccurred += err => { lock (errors) errors.Add(err); };
            provider.Connect();

            string placeholderPath = Path.Combine(syncDir, "sample.bin");
            var readTask = Task.Run(() => File.ReadAllBytes(placeholderPath));
            var completed = await Task.WhenAny(readTask, Task.Delay(TimeSpan.FromSeconds(15)));
            Assert.Same(readTask, completed);

            byte[] actual = await readTask;
            Assert.Empty(errors);
            Assert.Equal(remotePayload.Length, actual.Length);
            Assert.True(remotePayload.AsSpan().SequenceEqual(actual));
            Assert.Equal(2, transferredOffsets.Count);
            Assert.Equal((0L, 4L * 1024 * 1024), transferredOffsets[0]);
            Assert.Equal((4L * 1024 * 1024, (long)(1024 * 1024 + 1234)), transferredOffsets[1]);

            manager.DehydratePlaceholder(placeholderPath);
        }
        finally
        {
            registrar.Unregister(syncDir, "read-acc");
            if (Directory.Exists(testRoot))
                Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ConvertDirectoryToPlaceholder_PreservesIdentityAndSupportsFolderFreeUpSpace()
    {
        string testRoot = Path.Combine(Path.GetTempPath(), $"sora-dir-{Guid.NewGuid():N}");
        string syncDir = Path.Combine(testRoot, "Sync");
        string cacheDir = Path.Combine(testRoot, "Cache");
        string subDir = Path.Combine(syncDir, "Projects");
        Directory.CreateDirectory(syncDir);
        Directory.CreateDirectory(cacheDir);

        var registrar = new SyncRootRegistrar();
        try
        {
            await registrar.RegisterAsync(syncDir, "dir-acc", "DirTest");

            byte[] payload = new byte[8192];
            new Random(77).NextBytes(payload);
            var mockProvider = new InMemoryCloudProvider("dir-acc", "design.bin", payload);

            var crypto = new SeekableAesGcmCrypto();
            using var cache = new DiskLruCacheManager(cacheDir, 16 * 1024 * 1024);
            var pipeline = new VirtualReadPipeline(cache, crypto);
            var manager = new PlaceholderManager(crypto);

            using var syncProvider = new CloudFilterSyncProvider(syncDir, mockProvider, pipeline, manager, () => null);
            syncProvider.Connect();

            Directory.CreateDirectory(subDir);
            var folderIdentity = new FileIdentity
            {
                ProviderId = "mock",
                AccountId = "dir-acc",
                FileId = "remote-folder-42",
                IsEncrypted = false,
                PlaintextSize = 0
            };
            manager.ConvertToPlaceholder(subDir, folderIdentity);

            FileIdentity? roundTrippedDir = manager.TryReadFileIdentity(subDir);
            Assert.NotNull(roundTrippedDir);
            Assert.Equal("remote-folder-42", roundTrippedDir!.FileId);

            manager.CreatePlaceholders(subDir, "mock", "dir-acc", await mockProvider.ListFolderAsync("remote-folder-42"), null);
            string nestedFile = Path.Combine(subDir, "design.bin");

            using var orch = new SoraSyncOrchestrator(
                new ConfigStore(Path.Combine(testRoot, "config.json")),
                new KeyManager(Path.Combine(testRoot, "keystore.json")));
            await orch.InitializeAsync();
            await orch.PinFileOfflineAsync(subDir);
            Assert.Equal((uint)payload.Length, GetCompressedFileSizeW(nestedFile, out _));

            await orch.FreeUpSpaceAsync(subDir);
            Assert.Equal(0u, GetCompressedFileSizeW(nestedFile, out _));
            Assert.True(File.Exists(nestedFile));
        }
        finally
        {
            registrar.Unregister(syncDir, "dir-acc");
            if (Directory.Exists(testRoot))
                Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ConvertUploadedFileAndDehydrate_ReclaimsDiskSpaceAndStreamsBackPlaintext()
    {
        string testRoot = Path.Combine(Path.GetTempPath(), $"sora-feather-{Guid.NewGuid():N}");
        string syncDir = Path.Combine(testRoot, "Sync");
        string cacheDir = Path.Combine(testRoot, "Cache");
        Directory.CreateDirectory(syncDir);
        Directory.CreateDirectory(cacheDir);

        var registrar = new SyncRootRegistrar();
        try
        {
            await registrar.RegisterAsync(syncDir, "feather-acc", "FeatherTest");

            byte[] masterKey = new byte[32];
            new Random(55).NextBytes(masterKey);

            byte[] originalPlaintext = new byte[32 * 1024];
            new Random(88).NextBytes(originalPlaintext);

            var crypto = new SeekableAesGcmCrypto();
            var mockProvider = new InMemoryCloudProvider("feather-acc", "movie-clip.bin", []);
            using var cache = new DiskLruCacheManager(cacheDir, 16 * 1024 * 1024);
            var pipeline = new VirtualReadPipeline(cache, crypto);
            var manager = new PlaceholderManager(crypto);

            using var syncProvider = new CloudFilterSyncProvider(syncDir, mockProvider, pipeline, manager, () => masterKey);
            syncProvider.Connect();

            string localUploadPath = Path.Combine(syncDir, "movie-clip.bin");
            await File.WriteAllBytesAsync(localUploadPath, originalPlaintext);

            EncryptedContainerHeader header;
            await using (var src = File.OpenRead(localUploadPath))
            await using (var encStream = crypto.CreateEncryptingReadStream(src, masterKey, src.Length, out header))
            {
                using var remoteMs = new MemoryStream();
                await encStream.CopyToAsync(remoteMs);
                mockProvider.SetData(remoteMs.ToArray());
            }

            // Convert newly uploaded local file to in-sync placeholder and dehydrate to 0 B on disk
            var identity = new FileIdentity
            {
                ProviderId = "mock",
                AccountId = "feather-acc",
                FileId = "file-1",
                IsEncrypted = true,
                PlaintextSize = originalPlaintext.Length,
                FileSaltBase64 = Convert.ToBase64String(header.FileSalt)
            };
            manager.ConvertToPlaceholder(localUploadPath, identity);
            manager.DehydratePlaceholder(localUploadPath);

            Assert.Equal(0u, GetCompressedFileSizeW(localUploadPath, out _));
            Assert.Equal(originalPlaintext.Length, new FileInfo(localUploadPath).Length);

            // Re-reading through Windows Cloud Filter fetches encrypted bytes, decrypts on the fly, and returns plaintext
            byte[] streamedBack = await Task.Run(() => File.ReadAllBytes(localUploadPath));
            Assert.True(originalPlaintext.AsSpan().SequenceEqual(streamedBack));
        }
        finally
        {
            registrar.Unregister(syncDir, "feather-acc");
            if (Directory.Exists(testRoot))
                Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ModifyHydratedPlaceholder_ClearsInSyncAndUpdatePlaceholderAndDehydrateReclaimsSpace()
    {
        string testRoot = Path.Combine(Path.GetTempPath(), $"sora_edit_sync_{Guid.NewGuid():N}");
        string syncDir = Path.Combine(testRoot, "SyncRoot");
        string cacheDir = Path.Combine(testRoot, "Cache");
        Directory.CreateDirectory(syncDir);
        Directory.CreateDirectory(cacheDir);

        var registrar = new SyncRootRegistrar();
        try
        {
            await registrar.RegisterAsync(syncDir, "edit-acc", "EditSyncTest");

            byte[] initial = new byte[8192];
            Random.Shared.NextBytes(initial);
            var crypto = new SeekableAesGcmCrypto();
            var mockProvider = new InMemoryCloudProvider("edit-acc", "doc.bin", initial);
            using var cache = new DiskLruCacheManager(cacheDir, 16 * 1024 * 1024);
            var pipeline = new VirtualReadPipeline(cache, crypto);
            var manager = new PlaceholderManager(crypto);

            using var syncProvider = new CloudFilterSyncProvider(syncDir, mockProvider, pipeline, manager, () => null);
            syncProvider.Connect();

            manager.CreatePlaceholders(syncDir, "mock", "edit-acc",
            [
                new CloudItem
                {
                    Id = "doc-1",
                    Name = "doc.bin",
                    ParentId = "root",
                    IsFolder = false,
                    Size = initial.Length,
                    CreatedTime = DateTimeOffset.UtcNow,
                    ModifiedTime = DateTimeOffset.UtcNow
                }
            ], masterKey: null);

            string localPath = Path.Combine(syncDir, "doc.bin");
            manager.HydratePlaceholder(localPath);
            Assert.True(manager.IsPlaceholderInSync(localPath));

            // In-place local edit clears Windows Cloud Filter IN_SYNC state while keeping placeholder identity
            byte[] edited = new byte[12288];
            Random.Shared.NextBytes(edited);
            await using (var fs = new FileStream(localPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                await fs.WriteAsync(edited);
                await fs.FlushAsync();
            }
            Assert.False(manager.IsPlaceholderInSync(localPath));

            // After uploading modified bytes, UpdatePlaceholderAndDehydrate restores IN_SYNC and 0 B footprint
            mockProvider.SetData(edited);
            var updatedIdentity = new FileIdentity
            {
                ProviderId = "mock",
                AccountId = "edit-acc",
                FileId = "doc-1",
                IsEncrypted = false,
                PlaintextSize = edited.Length
            };
            manager.UpdatePlaceholderAndDehydrate(localPath, updatedIdentity, edited.Length);

            Assert.True(manager.IsPlaceholderInSync(localPath));
            Assert.Equal(0u, GetCompressedFileSizeW(localPath, out _));
            Assert.Equal(edited.Length, new FileInfo(localPath).Length);

            syncProvider.SuppressRemoteDelete("doc-1");
            File.Delete(localPath);
        }
        finally
        {
            registrar.Unregister(syncDir, "edit-acc");
            if (Directory.Exists(testRoot))
            {
                try { Directory.Delete(testRoot, recursive: true); }
                catch { /* Sync root cleanup may lag transiently if AV/Explorer holds handle */ }
            }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetCompressedFileSizeW(string lpFileName, out uint lpFileSizeHigh);

    private sealed class InMemoryCloudProvider(string accountId, string fileName, byte[] data) : ICloudProvider
    {
        private byte[] _data = data;
        public void SetData(byte[] updated) => _data = updated;
        public string ProviderId => "mock";
        public string AccountId => accountId;
        public string DisplayName => "Mock";

        public Task<bool> AuthenticateAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> IsAuthenticatedAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task RevokeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<CloudItem> GetRootAsync(CancellationToken ct = default)
            => Task.FromResult(new CloudItem { Id = "root", ParentId = "root", Name = "Root", IsFolder = true });

        public Task<IReadOnlyList<CloudItem>> ListFolderAsync(string folderId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CloudItem>>([
                new CloudItem
                {
                    Id = "file-1",
                    ParentId = "root",
                    Name = fileName,
                    Size = _data.Length,
                    PlaintextSize = _data.Length,
                    CreatedTime = DateTimeOffset.UtcNow,
                    ModifiedTime = DateTimeOffset.UtcNow
                }
            ]);

        public Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default) => Task.FromResult<CloudItem?>(null);

        public Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default)
        {
            int len = (int)Math.Min(length, Math.Max(0, _data.Length - offset));
            byte[] buf = new byte[len];
            Array.Copy(_data, offset, buf, 0, len);
            return Task.FromResult(buf);
        }

        public Task<CloudItem> UploadAsync(string parentFolderId, string fileName1, Stream content, long totalLength, IReadOnlyDictionary<string, string>? appProperties = null, IProgress<long>? progress = null, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<CloudItem> CreateFolderAsync(string parentFolderId, string folderName, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task DeleteAsync(string fileId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CloudItem> MoveOrRenameAsync(string fileId, string? newParentId, string? newName, CancellationToken ct = default)
            => throw new NotSupportedException();
        public Task<string?> CreateShareLinkAsync(string fileId, CancellationToken ct = default) => Task.FromResult<string?>(null);
    }
}
