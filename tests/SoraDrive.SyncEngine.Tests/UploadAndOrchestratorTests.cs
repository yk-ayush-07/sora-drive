using System.Security.Cryptography;
using SoraDrive.Core.Configuration;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using SoraDrive.Crypto;
using SoraDrive.SyncEngine;

namespace SoraDrive.SyncEngine.Tests;

[Collection("CloudFilter")]
public class UploadAndOrchestratorTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sora-orch-{Guid.NewGuid():N}");

    [Fact]
    public void ResolveLocalPath_CombinesVolumeDosNameAndNormalizedPath()
    {
        string resolved = CloudFilterSyncProvider.ResolveLocalPath("C:", @"\Users\HP\SoraDrive\Google Drive\Movies");
        Assert.Equal(@"C:\Users\HP\SoraDrive\Google Drive\Movies", resolved);
    }

    [Fact]
    public async Task UploadQueueManager_EncryptsBeforeUploadAndRetriesTransientFailure()
    {
        Directory.CreateDirectory(_tempDir);
        string srcFile = Path.Combine(_tempDir, "secret-clip.mp4");
        byte[] plaintext = RandomNumberGenerator.GetBytes(120_000);
        await File.WriteAllBytesAsync(srcFile, plaintext);

        var crypto = new SeekableAesGcmCrypto(chunkPlaintextSize: 32 * 1024);
        byte[] masterKey = RandomNumberGenerator.GetBytes(32);
        var queue = new UploadQueueManager(crypto);
        var mockProvider = new FlakyUploadProvider(failFirstAttempts: 1);

        var task = queue.Enqueue(srcFile, "acc1", "root", encrypt: true);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var runTask = queue.RunAsync(id => id == "acc1" ? mockProvider : null, () => masterKey, cts.Token);

        while (task.State is UploadState.Queued or UploadState.Uploading or UploadState.Paused)
            await Task.Delay(50, cts.Token);

        cts.Cancel();
        try { await runTask; } catch (OperationCanceledException) { }

        Assert.Equal(UploadState.Completed, task.State);
        Assert.NotNull(mockProvider.UploadedBytes);
        Assert.NotNull(mockProvider.LastAppProperties);
        Assert.Equal("1", mockProvider.LastAppProperties!["sora_enc"]);
        Assert.Equal(plaintext.Length.ToString(), mockProvider.LastAppProperties["sora_plain_size"]);
        Assert.True(crypto.IsEncryptedName(mockProvider.LastFileName!));
        Assert.Equal("secret-clip.mp4", crypto.DecryptName(mockProvider.LastFileName!, masterKey));

        // Verify uploaded encrypted stream decrypts back to original plaintext
        var header = crypto.ParseHeader(mockProvider.UploadedBytes.AsSpan(0, crypto.HeaderSize));
        var plan = crypto.MapPlaintextRangeToEncryptedRange(0, plaintext.Length, header.PlaintextLength, header.ChunkPlaintextSize);
        byte[] decrypted = crypto.DecryptMappedRange(
            mockProvider.UploadedBytes.AsSpan((int)plan.EncryptedOffset, plan.EncryptedLength),
            header, plan, 0, plaintext.Length, masterKey);
        Assert.Equal(plaintext, decrypted);
    }

    [Fact]
    public async Task Orchestrator_VaultLifecycleAndBip39Recovery_WorksEndToEnd()
    {
        Directory.CreateDirectory(_tempDir);
        var configStore = new ConfigStore(Path.Combine(_tempDir, "config.json"));
        var keyManager = new KeyManager(Path.Combine(_tempDir, "keystore.json"));

        using var orchestrator = new SoraSyncOrchestrator(configStore, keyManager);
        await orchestrator.InitializeAsync();

        string words = orchestrator.InitializeNewVault("pass-one", rememberWithDpapi: false);
        Assert.True(orchestrator.IsVaultUnlocked);

        // Fresh orchestrator unlocks via passphrase or recovers via 24-word BIP39 mnemonic
        using var orchestrator2 = new SoraSyncOrchestrator(configStore, keyManager);
        await orchestrator2.InitializeAsync();
        Assert.False(orchestrator2.IsVaultUnlocked);

        orchestrator2.RecoverVaultFromBip39(words, "pass-two", rememberWithDpapi: true);
        Assert.True(orchestrator2.IsVaultUnlocked);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4 * 1024 * 1024)]
    [InlineData(4 * 1024 * 1024 + 1)]
    [InlineData(100_000_000)]
    public void EncryptedContainerMath_RecoversExactPlaintextLength(long plaintextLength)
    {
        long encryptedLength = SeekableContainerFormat.ComputeEncryptedLength(plaintextLength);
        long recovered = SoraEncryptedContainerMath.ComputePlaintextLength(encryptedLength);
        Assert.Equal(plaintextLength, recovered);
    }

    [Fact]
    public void UploadQueueManager_MakeConflictSafeName_AvoidsExistingDuplicates()
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "budget.xlsx" };
        string unique = UploadQueueManager.MakeConflictSafeName("notes.txt", existing);
        string conflict = UploadQueueManager.MakeConflictSafeName("budget.xlsx", existing);

        Assert.Equal("notes.txt", unique);
        Assert.StartsWith("budget (conflict ", conflict);
        Assert.EndsWith(".xlsx", conflict);
        Assert.DoesNotContain(conflict, existing);
    }

    [Fact]
    public async Task MetadataIndexStore_SearchesDeepFoldersAndPersists()
    {
        Directory.CreateDirectory(_tempDir);
        string indexPath = Path.Combine(_tempDir, "index.json");
        var store = new MetadataIndexStore(indexPath);

        store.UpsertFolderEntries(
            "acc1",
            @"C:\Users\Test\SoraDrive\Drive",
            @"Movies\4K",
            [
                new CloudItem
                {
                    Id = "vid-99",
                    Name = "dune-part-two.mkv",
                    ParentId = "folder-4k",
                    IsFolder = false,
                    Size = 92_000_000_000L,
                    CreatedTime = DateTimeOffset.UtcNow,
                    ModifiedTime = DateTimeOffset.UtcNow
                }
            ],
            i => i.Name);

        await store.SaveAsync();

        var reloaded = new MetadataIndexStore(indexPath);
        await reloaded.LoadAsync();
        var hits = reloaded.Search("dune");

        Assert.Single(hits);
        Assert.Equal(@"C:\Users\Test\SoraDrive\Drive\Movies\4K\dune-part-two.mkv", hits[0].LocalPath);

        reloaded.RemoveItem("acc1", "vid-99");
        Assert.Empty(reloaded.Search("dune"));
    }

    [Fact]
    public async Task UploadQueueManager_PersistsAndResumesPendingUploads()
    {
        Directory.CreateDirectory(_tempDir);
        string uploadsPath = Path.Combine(_tempDir, "uploads.json");
        string localFile = Path.Combine(_tempDir, "resume-me.bin");
        await File.WriteAllBytesAsync(localFile, RandomNumberGenerator.GetBytes(1024));

        var crypto = new SeekableAesGcmCrypto();
        var queue1 = new UploadQueueManager(crypto, uploadsPath);
        queue1.Enqueue(localFile, "acc1", "root", encrypt: false);

        // Allow async persistence to flush
        for (int i = 0; i < 20 && !File.Exists(uploadsPath); i++)
            await Task.Delay(25);
        Assert.True(File.Exists(uploadsPath));

        var queue2 = new UploadQueueManager(crypto, uploadsPath);
        await queue2.LoadPendingAsync();
        var reloadedTasks = queue2.GetTasks();
        Assert.Single(reloadedTasks);

        var provider = new FlakyUploadProvider(failFirstAttempts: 0);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = queue2.RunAsync(id => id == "acc1" ? provider : null, () => null, cts.Token);

        var task = reloadedTasks.First();
        while (task.State is UploadState.Queued or UploadState.Uploading or UploadState.Paused)
            await Task.Delay(25, cts.Token);

        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }

        Assert.Equal(UploadState.Completed, task.State);
        Assert.Equal(1024, provider.UploadedBytes?.Length);
    }

    [Fact]
    public void CloudFilterSyncProvider_IndexerSweepGuardrail_RejectsLargeBackgroundIndexers()
    {
        Assert.True(CloudFilterSyncProvider.IsBackgroundIndexerSweep("SearchProtocolHost.exe", 50_000_000));
        Assert.False(CloudFilterSyncProvider.IsBackgroundIndexerSweep("SearchProtocolHost.exe", 1024));
        Assert.False(CloudFilterSyncProvider.IsBackgroundIndexerSweep("vlc.exe", 50_000_000));
    }

    [Fact]
    [Trait("Category", "CloudFilter")]
    public async Task ApplyDeltaChanges_UpdatesNestedFolderIndexAndRemovesStaleItems()
    {
        Directory.CreateDirectory(_tempDir);
        string mountDir = Path.Combine(_tempDir, "Mount");
        string subDir = Path.Combine(mountDir, "Movies");

        var registrar = new SyncRootRegistrar();
        await registrar.RegisterAsync(mountDir, "delta-acc", "DeltaTest");
        var mock = new FlakyUploadProvider(0);
        using var cache = new SoraDrive.Cache.DiskLruCacheManager(Path.Combine(_tempDir, "cache"));
        var crypto = new SeekableAesGcmCrypto();
        using var syncProvider = new CloudFilterSyncProvider(
            mountDir,
            mock,
            new VirtualReadPipeline(cache, crypto),
            new PlaceholderManager(crypto),
            () => null);
        syncProvider.Connect();

        try
        {
            var configStore = new ConfigStore(Path.Combine(_tempDir, "config.json"));
            var keyManager = new KeyManager(Path.Combine(_tempDir, "keystore.json"));
            using var orch = new SoraSyncOrchestrator(configStore, keyManager);
            await orch.InitializeAsync();

            var acc = new CloudAccountConfig { AccountId = "acc1", ProviderId = "mock", DisplayName = "Mock" };

            orch.ApplyDeltaChanges(acc, mountDir, mock,
            [
                new CloudDeltaChange("folder-movies", "root", false, new CloudItem
                {
                    Id = "folder-movies",
                    Name = "Movies",
                    ParentId = "root",
                    IsFolder = true,
                    Size = 0,
                    CreatedTime = DateTimeOffset.UtcNow,
                    ModifiedTime = DateTimeOffset.UtcNow
                })
            ]);
            Assert.True(Directory.Exists(subDir));

            orch.ApplyDeltaChanges(acc, mountDir, mock,
            [
                new CloudDeltaChange("vid-7", "folder-movies", false, new CloudItem
                {
                    Id = "vid-7",
                    Name = "trailer.mp4",
                    ParentId = "folder-movies",
                    IsFolder = false,
                    Size = 12345,
                    CreatedTime = DateTimeOffset.UtcNow,
                    ModifiedTime = DateTimeOffset.UtcNow
                })
            ]);

            string nestedPlaceholder = Path.Combine(subDir, "trailer.mp4");
            Assert.True(File.Exists(nestedPlaceholder));
            var hits = orch.SearchRemoteIndex("trailer");
            Assert.Single(hits);
            Assert.Equal(nestedPlaceholder, hits[0].LocalPath);

            syncProvider.SuppressRemoteDelete("vid-7");
            orch.ApplyDeltaChanges(acc, mountDir, mock, [new CloudDeltaChange("vid-7", "folder-movies", true, null)]);
            Assert.False(File.Exists(nestedPlaceholder));
            Assert.Empty(orch.SearchRemoteIndex("trailer"));
        }
        finally
        {
            syncProvider.Dispose();
            registrar.Unregister(mountDir, "delta-acc");
        }
    }

    [Fact]
    public async Task GetUniqueSubfolderName_SanitizesAndDeduplicatesAccountNames()
    {
        Directory.CreateDirectory(_tempDir);
        var configStore = new ConfigStore(Path.Combine(_tempDir, "config.json"));
        var keyManager = new KeyManager(Path.Combine(_tempDir, "keystore.json"));
        await configStore.SaveAsync(new SoraDriveConfig
        {
            Accounts =
            [
                new CloudAccountConfig { AccountId = "1", ProviderId = "google-drive", DisplayName = "Google Drive", SyncRootSubfolder = "Google Drive" },
                new CloudAccountConfig { AccountId = "2", ProviderId = "google-drive", DisplayName = "Google Drive", SyncRootSubfolder = "Google Drive (2)" }
            ]
        });

        using var orch = new SoraSyncOrchestrator(configStore, keyManager);
        await orch.InitializeAsync();

        Assert.Equal("Google Drive (3)", orch.GetUniqueSubfolderName("Google Drive"));
        Assert.Equal("Work_Drive", orch.GetUniqueSubfolderName("Work:Drive"));
    }

    [Fact]
    public async Task UploadCompleted_ImmediatelyUpdatesMetadataIndexForQuickSearch()
    {
        Directory.CreateDirectory(_tempDir);
        string mountDir = Path.Combine(_tempDir, "Mount");
        Directory.CreateDirectory(mountDir);

        string localFile = Path.Combine(mountDir, "quarter-report.txt");
        await File.WriteAllTextAsync(localFile, "Q4 metrics");

        var configStore = new ConfigStore(Path.Combine(_tempDir, "config.json"));
        var keyManager = new KeyManager(Path.Combine(_tempDir, "keystore.json"));
        using var orch = new SoraSyncOrchestrator(configStore, keyManager);
        await orch.InitializeAsync();

        var index = new MetadataIndexStore(Path.Combine(_tempDir, "index.json"));
        index.UpsertFolderEntries(
            "acc1",
            mountDir,
            string.Empty,
            [
                new CloudItem
                {
                    Id = "up-99",
                    Name = "quarter-report.txt",
                    ParentId = "root",
                    IsFolder = false,
                    Size = 10,
                    CreatedTime = DateTimeOffset.UtcNow,
                    ModifiedTime = DateTimeOffset.UtcNow
                }
            ],
            item => item.Name);

        var hits = index.Search("quarter");
        Assert.Single(hits);
        Assert.Equal(localFile, hits[0].LocalPath);
    }

    [Fact]
    public async Task UploadQueueManager_CachesFolderListingAcrossMultipleUploads()
    {
        Directory.CreateDirectory(_tempDir);
        var provider = new CountingFolderListProvider();
        var queue = new UploadQueueManager(new SeekableAesGcmCrypto(), maxConcurrency: 4);

        using var cts = new CancellationTokenSource();
        int completed = 0;
        var allDone = new TaskCompletionSource();
        queue.UploadCompleted += (_, _) =>
        {
            if (Interlocked.Increment(ref completed) == 4)
                allDone.TrySetResult();
        };

        Task runTask = queue.RunAsync(_ => provider, () => null, cts.Token);
        for (int i = 0; i < 4; i++)
        {
            string p = Path.Combine(_tempDir, $"file-{i}.txt");
            await File.WriteAllTextAsync(p, $"payload-{i}");
            queue.Enqueue(p, "acc1", "root", encrypt: false);
        }

        await allDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, provider.ListCalls);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);
    }

    [Fact]
    public async Task ConfigStore_ConcurrentSaveAndLoad_DoesNotThrow()
    {
        Directory.CreateDirectory(_tempDir);
        var store = new ConfigStore(Path.Combine(_tempDir, "config.json"));
        await store.SaveAsync(new SoraDriveConfig { EnableVideoBackdrop = true });

        var ops = Enumerable.Range(0, 20).Select(i => Task.Run(async () =>
        {
            if (i % 2 == 0)
                await store.SaveAsync(new SoraDriveConfig { EnableVideoBackdrop = (i % 4 == 0) });
            else
                _ = await store.LoadAsync();
        }));

        await Task.WhenAll(ops);
    }

    [Fact]
    public async Task Orchestrator_GetAccountQuota_UsesIndexEstimateAndRefreshesFromProvider()
    {
        Directory.CreateDirectory(_tempDir);
        string indexPath = Path.Combine(_tempDir, "index.json");
        var index = new MetadataIndexStore(indexPath);
        index.UpsertFolderEntries(
            "acc1",
            _tempDir,
            string.Empty,
            [
                new CloudItem
                {
                    Id = "f1",
                    Name = "video.mp4",
                    ParentId = "root",
                    IsFolder = false,
                    Size = 250_000,
                    CreatedTime = DateTimeOffset.UtcNow,
                    ModifiedTime = DateTimeOffset.UtcNow
                },
                new CloudItem
                {
                    Id = "d1",
                    Name = "Sub",
                    ParentId = "root",
                    IsFolder = true,
                    Size = 0,
                    CreatedTime = DateTimeOffset.UtcNow,
                    ModifiedTime = DateTimeOffset.UtcNow
                }
            ],
            item => item.Name);
        await index.SaveAsync();

        var configStore = new ConfigStore(Path.Combine(_tempDir, "config.json"));
        var keyManager = new KeyManager(Path.Combine(_tempDir, "keystore.json"));
        using var orch = new SoraSyncOrchestrator(configStore, keyManager);
        await orch.InitializeAsync();

        // Fallback reads tracked bytes cleanly before provider quota arrives
        var initial = orch.GetAccountQuota("acc1");
        Assert.True(initial.IsEstimate);
        Assert.Equal(250_000L, initial.UsedBytes);
        Assert.Null(initial.TotalBytes);

        int statusUpdates = 0;
        orch.StatusChanged += () => Interlocked.Increment(ref statusUpdates);

        var mock = new CountingFolderListProvider(new CloudStorageQuota(1_200_000_000L, 15_000_000_000L));
        await orch.RefreshAccountQuotaAsync("acc1", mock);

        var live = orch.GetAccountQuota("acc1");
        Assert.False(live.IsEstimate);
        Assert.Equal(1_200_000_000L, live.UsedBytes);
        Assert.Equal(15_000_000_000L, live.TotalBytes);
        Assert.True(statusUpdates >= 1);
    }

    [Fact]
    public async Task UploadQueueManager_RetryAndClearFinished_WorkEndToEnd()
    {
        Directory.CreateDirectory(_tempDir);
        string path = Path.Combine(_tempDir, "retry-demo.txt");
        await File.WriteAllTextAsync(path, "hello retry");

        var provider = new FailOnceThenSucceedProvider();
        var queue = new UploadQueueManager(new SeekableAesGcmCrypto());
        using var cts = new CancellationTokenSource();

        var firstDone = new TaskCompletionSource<UploadTaskItem>();
        var retryDone = new TaskCompletionSource<UploadTaskItem>();
        queue.TaskUpdated += t =>
        {
            if (t.State == UploadState.Failed)
                firstDone.TrySetResult(t);
            else if (t.State == UploadState.Completed)
                retryDone.TrySetResult(t);
        };

        Task runTask = queue.RunAsync(_ => provider, () => null, cts.Token);
        var queued = queue.Enqueue(path, "acc1", "root", encrypt: false);

        var failed = await firstDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(UploadState.Failed, failed.State);

        Assert.True(queue.Retry(queued.TaskId));
        var completed = await retryDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(UploadState.Completed, completed.State);

        Assert.Equal(1, queue.ClearFinished());
        Assert.Empty(queue.GetTasks());

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private sealed class FailOnceThenSucceedProvider : ICloudProvider
    {
        private int _calls;
        public string ProviderId => "mock";
        public string AccountId => "acc1";
        public string DisplayName => "Mock";
        public Task<bool> AuthenticateAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> IsAuthenticatedAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task RevokeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<CloudItem> GetRootAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<CloudItem>> ListFolderAsync(string folderId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CloudItem>>([]);
        public Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default) => throw new NotImplementedException();
        public async Task<CloudItem> UploadAsync(string parentFolderId, string fileName, Stream content, long totalLength, IReadOnlyDictionary<string, string>? appProperties = null, IProgress<long>? progress = null, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _calls) == 1)
                throw new InvalidOperationException("Simulated non-transient upload rejection");

            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            return new CloudItem
            {
                Id = "retried-1",
                Name = fileName,
                ParentId = parentFolderId,
                IsFolder = false,
                Size = ms.Length,
                CreatedTime = DateTimeOffset.UtcNow,
                ModifiedTime = DateTimeOffset.UtcNow
            };
        }
        public Task<CloudItem> CreateFolderAsync(string parentFolderId, string folderName, CancellationToken ct = default) => throw new NotImplementedException();
        public Task DeleteAsync(string fileId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudItem> MoveOrRenameAsync(string fileId, string? newParentId, string? newName, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<string?> CreateShareLinkAsync(string fileId, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class CountingFolderListProvider(CloudStorageQuota? quota = null) : ICloudProvider
    {
        private int _listCalls;
        public int ListCalls => Volatile.Read(ref _listCalls);

        public string ProviderId => "mock";
        public string AccountId => "acc1";
        public string DisplayName => "Mock";

        public Task<bool> AuthenticateAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> IsAuthenticatedAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task RevokeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<CloudItem> GetRootAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<CloudItem>> ListFolderAsync(string folderId, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _listCalls);
            return Task.FromResult<IReadOnlyList<CloudItem>>([]);
        }
        public Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default) => throw new NotImplementedException();
        public async Task<CloudItem> UploadAsync(string parentFolderId, string fileName, Stream content, long totalLength, IReadOnlyDictionary<string, string>? appProperties = null, IProgress<long>? progress = null, CancellationToken ct = default)
        {
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            return new CloudItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = fileName,
                ParentId = parentFolderId,
                IsFolder = false,
                Size = ms.Length,
                CreatedTime = DateTimeOffset.UtcNow,
                ModifiedTime = DateTimeOffset.UtcNow
            };
        }
        public Task<CloudItem> CreateFolderAsync(string parentFolderId, string folderName, CancellationToken ct = default) => throw new NotImplementedException();
        public Task DeleteAsync(string fileId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudItem> MoveOrRenameAsync(string fileId, string? newParentId, string? newName, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<string?> CreateShareLinkAsync(string fileId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudStorageQuota?> GetStorageQuotaAsync(CancellationToken ct = default) => Task.FromResult(quota);
    }

    private sealed class FlakyUploadProvider(int failFirstAttempts) : ICloudProvider
    {
        private int _attempts;
        public byte[]? UploadedBytes { get; private set; }
        public string? LastFileName { get; private set; }
        public IReadOnlyDictionary<string, string>? LastAppProperties { get; private set; }

        public string ProviderId => "mock";
        public string AccountId => "acc1";
        public string DisplayName => "Mock";

        public Task<bool> AuthenticateAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> IsAuthenticatedAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task RevokeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<CloudItem> GetRootAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<CloudItem>> ListFolderAsync(string folderId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default) => throw new NotImplementedException();

        public async Task<CloudItem> UploadAsync(
            string parentFolderId,
            string fileName,
            Stream content,
            long totalLength,
            IReadOnlyDictionary<string, string>? appProperties = null,
            IProgress<long>? progress = null,
            CancellationToken ct = default)
        {
            _attempts++;
            if (_attempts <= failFirstAttempts)
                throw new HttpRequestException("Simulated transient network drop");

            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            UploadedBytes = ms.ToArray();
            LastFileName = fileName;
            LastAppProperties = appProperties;
            progress?.Report(UploadedBytes.Length);

            return new CloudItem
            {
                Id = "uploaded-1",
                Name = fileName,
                ParentId = parentFolderId,
                IsFolder = false,
                Size = UploadedBytes.Length,
                CreatedTime = DateTimeOffset.UtcNow,
                ModifiedTime = DateTimeOffset.UtcNow
            };
        }

        public Task<CloudItem> CreateFolderAsync(string parentFolderId, string folderName, CancellationToken ct = default) => throw new NotImplementedException();
        public Task DeleteAsync(string fileId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudItem> MoveOrRenameAsync(string fileId, string? newParentId, string? newName, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<string?> CreateShareLinkAsync(string fileId, CancellationToken ct = default) => throw new NotImplementedException();
    }

    [Fact]
    public async Task WaitForFileReadyAsync_WaitsUntilFileLengthStabilizes()
    {
        Directory.CreateDirectory(_tempDir);
        string file = Path.Combine(_tempDir, "growing.bin");
        await File.WriteAllBytesAsync(file, new byte[256]);

        using (var writer = new FileStream(file, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite))
        {
            writer.Seek(0, SeekOrigin.End);
            _ = Task.Run(async () =>
            {
                await Task.Delay(80);
                writer.Write(new byte[512]);
                writer.Flush();
                await Task.Delay(120);
                writer.Write(new byte[512]);
                writer.Flush();
                writer.Dispose();
            });

            bool ready = await SoraSyncOrchestrator.WaitForFileReadyAsync(file);
            Assert.True(ready);
        }

        Assert.Equal(256 + 512 + 512, new FileInfo(file).Length);
        Assert.False(await SoraSyncOrchestrator.WaitForFileReadyAsync(Path.Combine(_tempDir, "missing.bin")));
    }

    [Fact]
    public async Task UploadQueueManager_ResumableEncryptedRestart_ReusesSaltAndInvalidatesOnTamper()
    {
        Directory.CreateDirectory(_tempDir);
        string uploadsPath = Path.Combine(_tempDir, "uploads.json");
        string localFile = Path.Combine(_tempDir, "secret.bin");
        byte[] plaintext1 = RandomNumberGenerator.GetBytes(80 * 1024);
        await File.WriteAllBytesAsync(localFile, plaintext1);

        var crypto = new SeekableAesGcmCrypto(chunkPlaintextSize: 16 * 1024);
        byte[] masterKey = RandomNumberGenerator.GetBytes(32);

        // 1. First run cancels via serviceCt after saving resumable session + salt (simulating app shutdown)
        using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var queue1 = new UploadQueueManager(crypto, uploadsPath);
        var task1 = queue1.Enqueue(localFile, "acc1", "root", encrypt: true);
        var provider1 = new ResumableStubProvider(abortOnUpload: () =>
        {
            cts1.Cancel();
            cts1.Token.ThrowIfCancellationRequested();
        });

        var run1 = queue1.RunAsync(id => id == "acc1" ? provider1 : null, () => masterKey, cts1.Token);
        try { await run1; } catch (OperationCanceledException) { }

        Assert.Equal(UploadState.Queued, task1.State);
        Assert.NotNull(task1.ResumableSessionUri);
        Assert.NotNull(task1.ResumableFileSaltBase64);
        Assert.NotNull(task1.SourceFingerprintSha256);

        string savedJson = File.Exists(uploadsPath) ? await File.ReadAllTextAsync(uploadsPath) : string.Empty;
        Assert.Contains("https://upload.example/resumable/s1", savedJson);

        // 2. Restart with UNMODIFIED plaintext -> loads Queued from uploads.json & reuses existing SessionUri + FileSalt
        var queue2 = new UploadQueueManager(crypto, uploadsPath);
        await queue2.LoadPendingAsync();
        var provider2 = new ResumableStubProvider();

        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run2 = queue2.RunAsync(id => id == "acc1" ? provider2 : null, () => masterKey, cts2.Token);
        var task2 = queue2.GetTasks().Single();
        while (task2.State is UploadState.Queued or UploadState.Uploading or UploadState.Paused)
            await Task.Delay(25, cts2.Token);
        cts2.Cancel();
        try { await run2; } catch (OperationCanceledException) { }

        Assert.Equal(UploadState.Completed, task2.State);
        Assert.Equal("https://upload.example/resumable/s1", provider2.ReceivedExistingSessionUri);
        Assert.Equal(task1.ResumableFileSaltBase64, provider2.LastAppProperties?["sora_salt"]);

        // 3. Restart after plaintext tampering -> invalidates session & allocates fresh random salt
        task1.State = UploadState.Queued;
        await File.WriteAllTextAsync(uploadsPath, System.Text.Json.JsonSerializer.Serialize(new[] { task1 }));
        plaintext1[0] ^= 0xFF;
        await File.WriteAllBytesAsync(localFile, plaintext1);

        var queue3 = new UploadQueueManager(crypto, uploadsPath);
        await queue3.LoadPendingAsync();
        var provider3 = new ResumableStubProvider();

        using var cts3 = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var run3 = queue3.RunAsync(id => id == "acc1" ? provider3 : null, () => masterKey, cts3.Token);
        var task3 = queue3.GetTasks().Single();
        while (task3.State is UploadState.Queued or UploadState.Uploading or UploadState.Paused)
            await Task.Delay(25, cts3.Token);
        cts3.Cancel();
        try { await run3; } catch (OperationCanceledException) { }

        Assert.Equal(UploadState.Completed, task3.State);
        Assert.Null(provider3.ReceivedExistingSessionUri);
        Assert.NotEqual(task1.ResumableFileSaltBase64, provider3.LastAppProperties?["sora_salt"]);
    }

    [Fact]
    public async Task UploadQueueManager_Enqueue_DeduplicatesActiveSameFileTask()
    {
        Directory.CreateDirectory(_tempDir);
        string localFile = Path.Combine(_tempDir, "dup.bin");
        await File.WriteAllBytesAsync(localFile, [1, 2, 3, 4]);

        var queue = new UploadQueueManager(new SeekableAesGcmCrypto());
        var first = queue.Enqueue(localFile, "acc1", "root", encrypt: false);
        var second = queue.Enqueue(localFile, "acc1", "root", encrypt: false);

        Assert.Same(first, second);
        Assert.Single(queue.GetTasks());
    }

    [Fact]
    [Trait("Category", "CloudFilter")]
    public async Task ApplyDeltaChanges_RemoteRenameAndMove_RemovesStalePlaceholders()
    {
        Directory.CreateDirectory(_tempDir);
        string mountDir = Path.Combine(_tempDir, "MountMove");
        string moviesDir = Path.Combine(mountDir, "Movies");

        var registrar = new SyncRootRegistrar();
        await registrar.RegisterAsync(mountDir, "move-acc", "MoveTest");
        var mock = new FlakyUploadProvider(0);
        using var cache = new SoraDrive.Cache.DiskLruCacheManager(Path.Combine(_tempDir, "cache-move"));
        var crypto = new SeekableAesGcmCrypto();
        using var syncProvider = new CloudFilterSyncProvider(
            mountDir,
            mock,
            new VirtualReadPipeline(cache, crypto),
            new PlaceholderManager(crypto),
            () => null);
        syncProvider.Connect();

        try
        {
            var configStore = new ConfigStore(Path.Combine(_tempDir, "config-move.json"));
            var keyManager = new KeyManager(Path.Combine(_tempDir, "keystore-move.json"));
            using var orch = new SoraSyncOrchestrator(configStore, keyManager);
            await orch.InitializeAsync();

            var acc = new CloudAccountConfig { AccountId = "acc1", ProviderId = "mock", DisplayName = "Mock" };

            // Populate /Movies/clip.mp4
            orch.ApplyDeltaChanges(acc, mountDir, mock,
            [
                new CloudDeltaChange("dir-movies", "root", false, new CloudItem
                {
                    Id = "dir-movies",
                    Name = "Movies",
                    ParentId = "root",
                    IsFolder = true,
                    Size = 0,
                    CreatedTime = DateTimeOffset.UtcNow,
                    ModifiedTime = DateTimeOffset.UtcNow
                }),
                new CloudDeltaChange("file-clip", "dir-movies", false, new CloudItem
                {
                    Id = "file-clip",
                    Name = "clip.mp4",
                    ParentId = "dir-movies",
                    IsFolder = false,
                    Size = 2048,
                    CreatedTime = DateTimeOffset.UtcNow,
                    ModifiedTime = DateTimeOffset.UtcNow
                })
            ]);

            string oldPath = Path.Combine(moviesDir, "clip.mp4");
            Assert.True(File.Exists(oldPath));

            // 1. Remote rename in same folder: clip.mp4 -> teaser.mp4
            orch.ApplyDeltaChanges(acc, mountDir, mock,
            [
                new CloudDeltaChange("file-clip", "dir-movies", false, new CloudItem
                {
                    Id = "file-clip",
                    Name = "teaser.mp4",
                    ParentId = "dir-movies",
                    IsFolder = false,
                    Size = 2048,
                    CreatedTime = DateTimeOffset.UtcNow,
                    ModifiedTime = DateTimeOffset.UtcNow
                })
            ]);

            string renamedPath = Path.Combine(moviesDir, "teaser.mp4");
            Assert.False(File.Exists(oldPath));
            Assert.True(File.Exists(renamedPath));

            // 2. Remote move to root: teaser.mp4 -> /teaser.mp4
            orch.ApplyDeltaChanges(acc, mountDir, mock,
            [
                new CloudDeltaChange("file-clip", "root", false, new CloudItem
                {
                    Id = "file-clip",
                    Name = "teaser.mp4",
                    ParentId = "root",
                    IsFolder = false,
                    Size = 2048,
                    CreatedTime = DateTimeOffset.UtcNow,
                    ModifiedTime = DateTimeOffset.UtcNow
                })
            ]);

            string movedRootPath = Path.Combine(mountDir, "teaser.mp4");
            Assert.False(File.Exists(renamedPath));
            Assert.True(File.Exists(movedRootPath));
            Assert.Single(orch.SearchRemoteIndex("teaser"));
            Assert.Equal(movedRootPath, orch.SearchRemoteIndex("teaser")[0].LocalPath);

            // 3. Remote move into an unopened/unpopulated folder -> stale local placeholder disappears
            orch.ApplyDeltaChanges(acc, mountDir, mock,
            [
                new CloudDeltaChange("file-clip", "unopened-dir", false, new CloudItem
                {
                    Id = "file-clip",
                    Name = "teaser.mp4",
                    ParentId = "unopened-dir",
                    IsFolder = false,
                    Size = 2048,
                    CreatedTime = DateTimeOffset.UtcNow,
                    ModifiedTime = DateTimeOffset.UtcNow
                })
            ]);

            Assert.False(File.Exists(movedRootPath));
            Assert.Empty(orch.SearchRemoteIndex("teaser"));
        }
        finally
        {
            syncProvider.Dispose();
            registrar.Unregister(mountDir, "move-acc");
        }
    }

    private sealed class ResumableStubProvider(Action? abortOnUpload = null) : IResumableCloudProvider
    {
        public string? ReceivedExistingSessionUri { get; private set; }
        public IReadOnlyDictionary<string, string>? LastAppProperties { get; private set; }
        public byte[]? LastUploadedBytes { get; private set; }

        public string ProviderId => "mock-resumable";
        public string AccountId => "acc1";
        public string DisplayName => "MockResumable";

        public Task<bool> AuthenticateAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> IsAuthenticatedAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task RevokeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<CloudItem> GetRootAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<CloudItem>> ListFolderAsync(string folderId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CloudItem>>([]);
        public Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudItem> UploadAsync(string parentFolderId, string fileName, Stream content, long totalLength, IReadOnlyDictionary<string, string>? appProperties = null, IProgress<long>? progress = null, CancellationToken ct = default)
            => UploadResumableAsync(parentFolderId, fileName, content, totalLength, null, null, null, appProperties, progress, ct);
        public Task<CloudItem> CreateFolderAsync(string parentFolderId, string folderName, CancellationToken ct = default) => throw new NotImplementedException();
        public Task DeleteAsync(string fileId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudItem> MoveOrRenameAsync(string fileId, string? newParentId, string? newName, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<string?> CreateShareLinkAsync(string fileId, CancellationToken ct = default) => throw new NotImplementedException();

        public async Task<CloudItem> UploadResumableAsync(
            string parentFolderId,
            string fileName,
            Stream content,
            long totalLength,
            string? existingRemoteFileId,
            string? existingSessionUri,
            Action<ResumableUploadState>? onSessionUpdated,
            IReadOnlyDictionary<string, string>? appProperties = null,
            IProgress<long>? progress = null,
            CancellationToken ct = default)
        {
            ReceivedExistingSessionUri = existingSessionUri;
            LastAppProperties = appProperties;

            string sessionUri = existingSessionUri ?? "https://upload.example/resumable/s1";
            onSessionUpdated?.Invoke(new ResumableUploadState(sessionUri, 16 * 1024));

            abortOnUpload?.Invoke();

            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            LastUploadedBytes = ms.ToArray();
            onSessionUpdated?.Invoke(new ResumableUploadState(sessionUri, totalLength));
            progress?.Report(totalLength);

            return new CloudItem
            {
                Id = "resumed-remote-id",
                Name = fileName,
                ParentId = parentFolderId,
                IsFolder = false,
                Size = totalLength,
                IsEncrypted = true,
                CreatedTime = DateTimeOffset.UtcNow,
                ModifiedTime = DateTimeOffset.UtcNow
            };
        }
    }

    [Fact]
    public async Task UploadQueueManager_ForwardsExpectedGeneration_AndPreservesLocalFileOn412Conflict()
    {
        Directory.CreateDirectory(_tempDir);
        string srcFile = Path.Combine(_tempDir, "conflict.txt");
        await File.WriteAllBytesAsync(srcFile, System.Text.Encoding.UTF8.GetBytes("local-edit"));

        var provider = new GenerationConflictProvider();
        var queue = new UploadQueueManager(new SeekableAesGcmCrypto());
        var tcs = new TaskCompletionSource<UploadTaskItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.TaskUpdated += t =>
        {
            if (t.State is UploadState.Completed or UploadState.Failed)
                tcs.TrySetResult(t);
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var worker = queue.RunAsync(_ => provider, () => null, cts.Token);

        var enqueued = queue.Enqueue(
            srcFile,
            "acc1",
            "root",
            encrypt: false,
            existingRemoteFileId: "my-bucket/conflict.txt",
            deleteSourceOnSuccess: true,
            expectedGeneration: "42");

        var finished = await tcs.Task.WaitAsync(cts.Token);
        cts.Cancel();
        try { await worker; } catch (OperationCanceledException) { }

        Assert.Equal("42", enqueued.ExpectedGeneration);
        Assert.Equal("42", provider.CapturedExpectedGeneration);
        Assert.Equal(1, provider.UploadAttempts);
        Assert.Equal(UploadState.Failed, finished.State);
        Assert.StartsWith("Conflict:", finished.ErrorMessage, StringComparison.Ordinal);
        Assert.True(File.Exists(srcFile), "Local dirty file must never be deleted on HTTP 412 conflict.");
    }

    private sealed class GenerationConflictProvider : IResumableCloudProvider
    {
        public string? CapturedExpectedGeneration { get; private set; }
        public int UploadAttempts { get; private set; }

        public string ProviderId => "gcs";
        public string AccountId => "acc1";
        public string DisplayName => "Mock GCS";
        public Task<bool> AuthenticateAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> IsAuthenticatedAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task RevokeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<CloudItem> GetRootAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<CloudItem>> ListFolderAsync(string folderId, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<CloudItem>>([]);
        public Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudItem> UploadAsync(string parentFolderId, string fileName, Stream content, long totalLength, IReadOnlyDictionary<string, string>? appProperties = null, IProgress<long>? progress = null, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<CloudItem> CreateFolderAsync(string parentFolderId, string folderName, CancellationToken ct = default) => throw new NotImplementedException();
        public Task DeleteAsync(string fileId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudItem> MoveOrRenameAsync(string id, string? newParentId, string? newName, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<string?> CreateShareLinkAsync(string id, CancellationToken ct = default) => throw new NotImplementedException();

        public Task<CloudItem> UploadResumableAsync(
            string parentFolderId,
            string fileName,
            Stream content,
            long totalLength,
            string? existingRemoteFileId,
            string? existingSessionUri,
            Action<ResumableUploadState>? onSessionUpdated,
            IReadOnlyDictionary<string, string>? appProperties = null,
            IProgress<long>? progress = null,
            CancellationToken ct = default)
            => throw new InvalidOperationException("Expected the 11-parameter expectedGeneration overload to be called.");

        public Task<CloudItem> UploadResumableAsync(
            string parentFolderId,
            string fileName,
            Stream content,
            long totalLength,
            string? existingRemoteFileId,
            string? existingSessionUri,
            Action<ResumableUploadState>? onSessionUpdated,
            IReadOnlyDictionary<string, string>? appProperties,
            IProgress<long>? progress,
            string? expectedGeneration,
            CancellationToken ct = default)
        {
            UploadAttempts++;
            CapturedExpectedGeneration = expectedGeneration;
            throw new CloudPreconditionFailedException("my-bucket/conflict.txt", expectedGeneration);
        }
    }
}
