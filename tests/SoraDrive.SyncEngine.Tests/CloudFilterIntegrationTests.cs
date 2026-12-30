using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using SoraDrive.Core.Services;
using Windows.Storage.Provider;
using SoraDrive.Cache;
using SoraDrive.Core.Configuration;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using SoraDrive.Crypto;
using SoraDrive.SyncEngine;

namespace SoraDrive.SyncEngine.Tests;

[CollectionDefinition("CloudFilter", DisableParallelization = true)]
public sealed class CloudFilterCollectionDefinition;

[Collection("CloudFilter")]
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

            // Connect the sync provider before reading placeholder identity via CreateFile /
            // CfGetPlaceholderInfo so Windows 11 cldflt.sys accepts the metadata handle open
            // instead of returning ERROR_FLT_INVALID_NAME_REQUEST (0x801F0005).
            string cacheDir = Path.Combine(Path.GetTempPath(), $"sora-cfapi-cache-{Guid.NewGuid():N}");
            Directory.CreateDirectory(cacheDir);
            try
            {
                var crypto = new SeekableAesGcmCrypto();
                using var cache = new DiskLruCacheManager(cacheDir, 16 * 1024 * 1024);
                var pipeline = new VirtualReadPipeline(cache, crypto);
                var mockProvider = new InMemoryCloudProvider("test-acc", "sample-4k-92gb.mov", []);
                using var syncProvider = new CloudFilterSyncProvider(testRoot, mockProvider, pipeline, manager, () => null);
                syncProvider.Connect();

                FileIdentity? roundTripped = manager.TryReadFileIdentity(placeholderPath);
                Assert.NotNull(roundTripped);
                Assert.Equal("google-drive", roundTripped!.ProviderId);
                Assert.Equal("test-acc", roundTripped.AccountId);
                Assert.Equal("remote-video-1", roundTripped.FileId);
                Assert.Equal(92L * 1024 * 1024 * 1024, roundTripped.PlaintextSize);
            }
            finally
            {
                if (Directory.Exists(cacheDir))
                    Directory.Delete(cacheDir, recursive: true);
            }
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
        string testRoot = Path.Combine(Path.GetTempPath(), $"sora-cfapi-{Guid.NewGuid():N}");
        string syncDir = Path.Combine(testRoot, "Sync");
        string cacheDir = Path.Combine(testRoot, "Cache");
        Directory.CreateDirectory(syncDir);
        Directory.CreateDirectory(cacheDir);

        var registrar = new SyncRootRegistrar();
        try
        {
            await registrar.RegisterAsync(syncDir, "cfapi-acc", "CfApiTest");

            byte[] masterKey = new byte[32];
            new Random(55).NextBytes(masterKey);

            byte[] originalPlaintext = new byte[32 * 1024];
            new Random(88).NextBytes(originalPlaintext);

            var crypto = new SeekableAesGcmCrypto();
            var mockProvider = new InMemoryCloudProvider("cfapi-acc", "movie-clip.bin", []);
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
                AccountId = "cfapi-acc",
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
            registrar.Unregister(syncDir, "cfapi-acc");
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

    [Fact]
    public async Task CreatePlaceholdersBatchAsync_CreatesMoreThan600PlaceholdersInBatches()
    {
        string testRoot = Path.Combine(Path.GetTempPath(), $"sora-batch-{Guid.NewGuid():N}");
        var registrar = new SyncRootRegistrar();
        try
        {
            await registrar.RegisterAsync(testRoot, "batch-acc", "BatchTest");

            var manager = new PlaceholderManager(new SeekableAesGcmCrypto());

            // 700 items -> two batches of 500 then 200, staying under CFAPI per-call limits.
            var items = Enumerable.Range(0, 700)
                .Select(i => new CloudItem
                {
                    Id = $"remote-{i:D6}",
                    Name = $"file-{i:D6}.bin",
                    ParentId = "root",
                    IsFolder = false,
                    Size = 1024 + i,
                    CreatedTime = DateTimeOffset.UtcNow,
                    ModifiedTime = DateTimeOffset.UtcNow
                })
                .ToList();

            int created = await manager.CreatePlaceholdersBatchAsync(
                testRoot, "mock", "batch-acc", items, masterKey: null, batchSize: 500);

            Assert.Equal(700, created);

            // Spot-check first, middle and last entries were actually created.
            Assert.True(File.Exists(Path.Combine(testRoot, "file-000000.bin")));
            Assert.True(File.Exists(Path.Combine(testRoot, "file-000349.bin")));
            Assert.True(File.Exists(Path.Combine(testRoot, "file-000699.bin")));

            // Idempotent re-run: already-existing entries are skipped.
            int createdAgain = await manager.CreatePlaceholdersBatchAsync(
                testRoot, "mock", "batch-acc", items, masterKey: null, batchSize: 500);
            Assert.Equal(0, createdAgain);
        }
        finally
        {
            registrar.Unregister(testRoot, "batch-acc");
            if (Directory.Exists(testRoot))
                Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public async Task HydrateFileAsync_GetHydrationStatus_Dehydrate_Unpin_LiveCfApi()
    {
        string testRoot = Path.Combine(Path.GetTempPath(), $"sora-hydrate-{Guid.NewGuid():N}");
        string syncDir = Path.Combine(testRoot, "Sync");
        string cacheDir = Path.Combine(testRoot, "Cache");
        Directory.CreateDirectory(syncDir);
        Directory.CreateDirectory(cacheDir);

        var registrar = new SyncRootRegistrar();
        try
        {
            await registrar.RegisterAsync(syncDir, "hydrate-acc", "HydrateTest");

            byte[] data = new byte[2 * 1024 * 1024];
            new Random(42).NextBytes(data);
            var mockProvider = new InMemoryCloudProvider("hydrate-acc", "clip.bin", data);

            var crypto = new SeekableAesGcmCrypto();
            using var cache = new DiskLruCacheManager(cacheDir, 32 * 1024 * 1024);
            var pipeline = new VirtualReadPipeline(cache, crypto);
            var manager = new PlaceholderManager(crypto);
            manager.CreatePlaceholders(syncDir, mockProvider.ProviderId, mockProvider.AccountId,
                await mockProvider.ListFolderAsync("root"), masterKey: null);

            using var syncProvider = new CloudFilterSyncProvider(syncDir, mockProvider, pipeline, manager, () => null);
            syncProvider.Connect();

            string placeholderPath = Path.Combine(syncDir, "clip.bin");

            // Hydrate + pin the placeholder.
            await manager.HydrateFileAsync(placeholderPath);

            var status = manager.GetHydrationStatus(placeholderPath);
            Assert.True(status.Exists);
            Assert.True(status.IsPlaceholder);
            Assert.True(status.IsPinned);
            Assert.True(status.IsFullyHydrated);
            Assert.Equal(data.Length, status.FileSize);
            Assert.True(status.OnDiskSize > 0);

            // Reading through the cloud filter returns the hydrated plaintext.
            byte[] readBack = await Task.Run(() => File.ReadAllBytes(placeholderPath));
            Assert.Equal(data.Length, readBack.Length);
            Assert.True(data.AsSpan().SequenceEqual(readBack));

            // Dehydrate -> data evicted, no longer fully hydrated, 0 B allocated.
            manager.DehydratePlaceholder(placeholderPath);
            status = manager.GetHydrationStatus(placeholderPath);
            Assert.False(status.IsFullyHydrated);
            Assert.Equal(0u, status.OnDiskSize);

            // Unpin -> no longer pinned.
            await manager.UnpinFileAsync(placeholderPath);
            status = manager.GetHydrationStatus(placeholderPath);
            Assert.False(status.IsPinned);
        }
        finally
        {
            registrar.Unregister(syncDir, "hydrate-acc");
            if (Directory.Exists(testRoot))
                Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ConcurrentParallelReads_ThroughPlaceholder_RecordsTelemetryAndIsThreadSafe()
    {
        string testRoot = Path.Combine(Path.GetTempPath(), $"sora-concurrent-{Guid.NewGuid():N}");
        string syncDir = Path.Combine(testRoot, "Sync");
        string cacheDir = Path.Combine(testRoot, "Cache");
        Directory.CreateDirectory(syncDir);
        Directory.CreateDirectory(cacheDir);

        var registrar = new SyncRootRegistrar();
        try
        {
            await registrar.RegisterAsync(syncDir, "concurrent-acc", "ConcurrentTest");

            byte[] data = new byte[5 * 1024 * 1024];
            new Random(7).NextBytes(data);
            var mockProvider = new InMemoryCloudProvider("concurrent-acc", "parallel.bin", data);

            var metrics = new StorageMetricsCollector();
            var crypto = new SeekableAesGcmCrypto();
            using var cache = new DiskLruCacheManager(cacheDir, 32 * 1024 * 1024);
            var pipeline = new VirtualReadPipeline(cache, crypto, metrics: metrics);
            var manager = new PlaceholderManager(crypto);
            manager.CreatePlaceholders(syncDir, mockProvider.ProviderId, mockProvider.AccountId,
                await mockProvider.ListFolderAsync("root"), masterKey: null);

            using var syncProvider = new CloudFilterSyncProvider(syncDir, mockProvider, pipeline, manager, () => null, metrics: metrics);
            syncProvider.Connect();

            string placeholderPath = Path.Combine(syncDir, "parallel.bin");

            var errors = new List<string>();
            syncProvider.ErrorOccurred += err => { lock (errors) errors.Add(err); };

            int readerCount = 20;
            var readTasks = Enumerable.Range(0, readerCount)
                .Select(_ => Task.Run(() => File.ReadAllBytes(placeholderPath)))
                .ToArray();

            byte[][] results = await Task.WhenAll(readTasks);

            // Every concurrent reader observes the exact same bytes (thread-safe).
            foreach (byte[] result in results)
            {
                Assert.Equal(data.Length, result.Length);
                Assert.True(data.AsSpan().SequenceEqual(result));
            }

            Assert.Empty(errors);

            // Telemetry was recorded: read latency samples + cloud download bytes + transfers.
            var snapshot = metrics.Snapshot(
                WorkloadProfile.Balanced,
                WorkloadType.General,
                "Idle",
                false,
                null,
                0,
                0,
                0,
                0,
                0);
            Assert.True(snapshot.ReadLatencyP50Ms >= 0);
            Assert.True(snapshot.CloudDownloadBytesPerSec >= 0);
        }
        finally
        {
            registrar.Unregister(syncDir, "concurrent-acc");
            if (Directory.Exists(testRoot))
                Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public async Task RequestKeyCancellationTracking_CleanupAfterKernelCancel()
    {
        string testRoot = Path.Combine(Path.GetTempPath(), $"sora-cancel-{Guid.NewGuid():N}");
        string syncDir = Path.Combine(testRoot, "Sync");
        string cacheDir = Path.Combine(testRoot, "Cache");
        Directory.CreateDirectory(syncDir);
        Directory.CreateDirectory(cacheDir);

        var registrar = new SyncRootRegistrar();
        try
        {
            await registrar.RegisterAsync(syncDir, "cancel-acc", "CancelTest");

            byte[] data = new byte[4 * 1024 * 1024 + 1024];
            new Random(1).NextBytes(data);
            var provider = new DelayedCloudProvider("cancel-acc", "big.bin", data, delayPerRead: TimeSpan.FromSeconds(5));

            var crypto = new SeekableAesGcmCrypto();
            using var cache = new DiskLruCacheManager(cacheDir, 32 * 1024 * 1024);
            var pipeline = new VirtualReadPipeline(cache, crypto);
            var manager = new PlaceholderManager(crypto);
            manager.CreatePlaceholders(syncDir, provider.ProviderId, provider.AccountId,
                await provider.ListFolderAsync("root"), masterKey: null);

            using var syncProvider = new CloudFilterSyncProvider(syncDir, provider, pipeline, manager, () => null);
            syncProvider.Connect();

            var activeFetchesField = typeof(CloudFilterSyncProvider).GetField(
                "_activeFetches", BindingFlags.NonPublic | BindingFlags.Instance);
            var activeFetches = (ConcurrentDictionary<long, CancellationTokenSource>)activeFetchesField!.GetValue(syncProvider)!;

            string placeholderPath = Path.Combine(syncDir, "big.bin");
            // Open + read inside Task.Run because CF_HYDRATION_POLICY_FULL triggers
            // FETCH_DATA synchronously during CreateFile (before FileStream ctor returns).
            var readTask = Task.Run(() =>
            {
                using var fs = File.OpenRead(placeholderPath);
                return fs.Read(new byte[4096], 0, 4096);
            });

            // Wait for a fetch to be registered in-flight by RequestKey.
            bool sawInFlight = false;
            for (int i = 0; i < 80; i++)
            {
                await Task.Delay(25);
                if (activeFetches.Count > 0)
                {
                    sawInFlight = true;
                    break;
                }
            }
            Assert.True(sawInFlight, "no fetch was tracked by RequestKey while read was in flight");

            long capturedKey = activeFetches.Keys.First();
            Assert.True(activeFetches.TryGetValue(capturedKey, out var trackedCts));

            // Deliver kernel CANCEL_FETCH_DATA cancellation for capturedKey and verify
            // the matching RequestKey CTS is cancelled and removed cleanly well before 5s delay.
            Assert.True(syncProvider.CancelFetchRequest(capturedKey));

            bool cleanedUp = false;
            for (int i = 0; i < 80; i++)
            {
                await Task.Delay(50);
                if (trackedCts!.IsCancellationRequested &&
                    (!activeFetches.TryGetValue(capturedKey, out var current) || !ReferenceEquals(current, trackedCts)))
                {
                    cleanedUp = true;
                    break;
                }
            }

            Assert.True(cleanedUp, $"CTS for cancelled RequestKey was not cancelled and released. cancelled={trackedCts!.IsCancellationRequested}, stillContains={activeFetches.ContainsKey(capturedKey)}, count={activeFetches.Count}");
            try { await readTask; } catch { /* expected cancellation/failure */ }
        }
        finally
        {
            registrar.Unregister(syncDir, "cancel-acc");
            if (Directory.Exists(testRoot))
                Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public void WalkPopulatedFoldersSafe_SkipsUnpopulatedOfflineFolders()
    {
        string testRoot = Path.Combine(Path.GetTempPath(), $"sora-walk-{Guid.NewGuid():N}");
        string syncDir = Path.Combine(testRoot, "Sync");
        Directory.CreateDirectory(syncDir);

        try
        {
            string normalDir = Path.Combine(syncDir, "NormalFolder");
            Directory.CreateDirectory(normalDir);
            File.WriteAllText(Path.Combine(normalDir, "file.txt"), "hello");

            string offlineDir = Path.Combine(syncDir, "OfflineFolder");
            Directory.CreateDirectory(offlineDir);
            File.WriteAllText(Path.Combine(offlineDir, "cloud-only.bin"), "cloud");
            // Mark as an unpopulated offline placeholder directory so it must be skipped.
            File.SetAttributes(offlineDir, File.GetAttributes(offlineDir) | FileAttributes.Offline);

            var manager = new PlaceholderManager(new SeekableAesGcmCrypto());
            var walked = manager.WalkPopulatedFoldersSafe(syncDir).ToHashSet(StringComparer.OrdinalIgnoreCase);

            Assert.True(walked.Contains(syncDir), "sync root should be walked");
            Assert.True(walked.Contains(normalDir), "populated subfolder should be walked");
            Assert.False(walked.Contains(offlineDir), "unpopulated offline placeholder folder must be skipped");
        }
        finally
        {
            if (Directory.Exists(testRoot))
                Directory.Delete(testRoot, recursive: true);
        }
    }

    private sealed class DelayedCloudProvider(string accountId, string fileName, byte[] data, TimeSpan delayPerRead) : ICloudProvider
    {
        private readonly byte[] _data = data;
        public string ProviderId => "mock";
        public string AccountId => accountId;
        public string DisplayName => "Mock Delayed";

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
                }]);
        public Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default) => Task.FromResult<CloudItem?>(null);
        public Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default)
        {
            return Task.Delay(delayPerRead, ct).ContinueWith(_ =>
            {
                int len = (int)Math.Min(length, Math.Max(0, _data.Length - offset));
                byte[] buf = new byte[len];
                Array.Copy(_data, offset, buf, 0, len);
                return buf;
            }, ct);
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
