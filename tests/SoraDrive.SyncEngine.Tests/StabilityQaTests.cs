using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using SoraDrive.Cache;
using SoraDrive.CloudProviders;
using SoraDrive.Core.Configuration;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;
using SoraDrive.Crypto;
using SoraDrive.SyncEngine;
using Xunit;

namespace SoraDrive.SyncEngine.Tests;

/// <summary>
/// Production-readiness Phase 3: stability QA — network loss/recovery, crash
/// recovery through a fresh cache + engine over the same on-disk directory,
/// nearly-full cache eviction, auth expiration, transient 429/500 retry,
/// HTTP 412 conflict preservation, dedup/conflict-safe naming, and a clean
/// orchestrator startup/shutdown lifecycle.
/// </summary>
[Collection("CloudFilter")]
public sealed class StabilityQaTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sora-stability-{Guid.NewGuid():N}");

    public StabilityQaTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, recursive: true);
                break;
            }
            catch
            {
                Thread.Sleep(100);
            }
        }
    }

    // ------------------------------------------------------------------
    // Network disconnection & recovery
    // ------------------------------------------------------------------

    [Fact]
    public async Task NetworkDisconnection_OfflineQueue_PreservedThenCompletesOnRecovery()
    {
        var provider = new RecordingProvider();
        var queue = new UploadQueueManager(
            new SeekableAesGcmCrypto(), Path.Combine(_tempDir, "uploads-offline.json"), maxConcurrency: 2);

        queue.EnterOfflineMode();
        Assert.True(queue.IsOfflineMode);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task runTask = queue.RunAsync(_ => provider, () => null, cts.Token);

        try
        {
            var files = new List<(string Path, byte[] Data)>();
            for (int i = 0; i < 3; i++)
            {
                string path = Path.Combine(_tempDir, $"offline-{i}.bin");
                byte[] data = RandomBytes(4096 + i * 1000, seed: 300 + i);
                await File.WriteAllBytesAsync(path, data);
                files.Add((path, data));
            }

            var items = files
                .Select(f => queue.Enqueue(f.Path, "acc-stab", "root", encrypt: false, priority: SyncPriority.Background))
                .ToList();

            // While offline, ops are preserved queued — not failed, not discarded, no uploads.
            await Task.Delay(500);
            Assert.True(queue.IsOfflineMode);
            Assert.All(items, item => Assert.Equal(UploadState.Queued, item.State));
            Assert.Empty(provider.Uploads);

            // Recovery: queued ops complete and arrive byte-exact.
            queue.ExitOfflineMode();
            Assert.False(queue.IsOfflineMode);

            bool completed = await WaitForAsync(
                () => items.All(i => i.State == UploadState.Completed), timeoutMs: 10000);
            Assert.True(completed, "queued offline uploads did not complete after recovery");
            Assert.True(provider.Uploads.Count == 3, $"expected 3 uploads, got {provider.Uploads.Count}");
            foreach (var (path, data) in files)
            {
                string name = Path.GetFileName(path);
                var upload = provider.Uploads.Single(u => u.FileName == name);
                Assert.True(data.AsSpan().SequenceEqual(upload.Data), $"offline upload mismatch for {name}");
            }
        }
        finally
        {
            cts.Cancel();
            try { await runTask; } catch (OperationCanceledException) { }
            queue.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // Crash recovery: WriteBack WAL -> abandon -> fresh engine + fresh cache
    // over the same directory -> RecoverPendingWritesAsync -> 100% uploaded.
    // ------------------------------------------------------------------

    [Fact]
    public async Task CrashRecovery_WriteBackWal_FreshEngineAndCache_UploadsAllDirtyBlocks()
    {
        string cacheRoot = Path.Combine(_tempDir, "crash-cache");
        string journalPath = Path.Combine(_tempDir, "crash-write.wal");
        const string accountId = "acc-crash";
        var provider = new RecordingProvider();

        byte[] blockA = RandomBytes(8000, seed: 401);
        byte[] blockB = RandomBytes(8000, seed: 402);
        byte[] blockC = RandomBytes(6000, seed: 403);

        // Phase 1: write dirty blocks in WriteBack mode, then abandon the engine
        // WITHOUT flushing (background flusher parked on a 1-hour interval).
        {
            using var metrics = new StorageMetricsCollector();
            var cache = new HybridCacheManager(
                cacheRoot: cacheRoot, maxCacheBytes: 100L * 1024 * 1024);
            var journal = new CrashSafeWriteAheadJournal<WriteJournalRecord>(
                journalPath, DeserializeRecord, SerializeRecord);
            var engine = new WriteCacheEngine(
                _ => provider, cache, journal, metrics,
                CacheWriteMode.WriteBack, flushInterval: TimeSpan.FromHours(1));

            Assert.Equal(WriteSyncState.PendingLocalDirty,
                await engine.WriteAsync(accountId, "crash-file-1", "/remote/crash1.bin", 0, blockA, blockIndex: 0));
            Assert.Equal(WriteSyncState.PendingLocalDirty,
                await engine.WriteAsync(accountId, "crash-file-1", "/remote/crash1.bin", 4L * 1024 * 1024, blockB, blockIndex: 1));
            Assert.Equal(WriteSyncState.PendingLocalDirty,
                await engine.WriteAsync(accountId, "crash-file-2", "/remote/crash2.bin", 0, blockC, blockIndex: 0));

            Assert.Equal(3, engine.PendingCount);
            Assert.Empty(provider.Uploads); // nothing flushed before the "crash"

            engine.Dispose();
            journal.Dispose();
            cache.Dispose();
        }

        Assert.Empty(provider.Uploads);

        // Phase 2: fresh cache + fresh journal + fresh engine on the SAME
        // directories, replay the WAL, and flush every recovered dirty block.
        {
            using var metrics = new StorageMetricsCollector();
            var cache = new HybridCacheManager(
                cacheRoot: cacheRoot, maxCacheBytes: 100L * 1024 * 1024);
            var journal = new CrashSafeWriteAheadJournal<WriteJournalRecord>(
                journalPath, DeserializeRecord, SerializeRecord);
            var engine = new WriteCacheEngine(
                _ => provider, cache, journal, metrics,
                CacheWriteMode.WriteBack, flushInterval: TimeSpan.FromHours(1));

            try
            {
                await engine.RecoverPendingWritesAsync();

                Assert.Equal(3, engine.PendingCount);
                Assert.Equal((long)(blockA.Length + blockB.Length + blockC.Length), engine.PendingBytes);

                Assert.Equal(WriteSyncState.CloudAcked,
                    await engine.FlushFileAsync(accountId, "crash-file-1"));
                Assert.Equal(WriteSyncState.CloudAcked,
                    await engine.FlushFileAsync(accountId, "crash-file-2"));

                Assert.Equal(0, engine.PendingCount);
            }
            finally
            {
                engine.Dispose();
                journal.Dispose();
                cache.Dispose();
            }
        }

        // 100% of the dirty data reached the cloud, byte-exact.
        Assert.True(provider.Uploads.Count == 3, $"expected 3 recovered uploads, got {provider.Uploads.Count}");
        string[] expectedHashes =
        [
            Convert.ToHexString(SHA256.HashData(blockA)),
            Convert.ToHexString(SHA256.HashData(blockB)),
            Convert.ToHexString(SHA256.HashData(blockC))
        ];
        string[] actualHashes = provider.Uploads
            .Select(u => Convert.ToHexString(SHA256.HashData(u.Data)))
            .ToArray();
        Assert.Equal(expectedHashes.OrderBy(h => h), actualHashes.OrderBy(h => h));
    }

    // ------------------------------------------------------------------
    // Nearly full cache: cold clean blocks evicted; dirty + pinned survive.
    // ------------------------------------------------------------------

    [Fact]
    public async Task NearlyFullCache_EvictsColdCleanBlocks_DirtyAndPinnedSurvive100Percent()
    {
        string cacheRoot = Path.Combine(_tempDir, "evict-cache");
        const string accountId = "acc-evict";
        const int blockSize = 32 * 1024;
        const long maxCacheBytes = 96 * 1024; // room for exactly 3 blocks

        byte[] dirtyData = RandomBytes(blockSize, seed: 501);
        byte[] pinnedData = RandomBytes(blockSize, seed: 502);
        var coldData = Enumerable.Range(0, 8)
            .Select(i => RandomBytes(blockSize, seed: 600 + i))
            .ToArray();

        HybridCacheManager CreateCache() => new(
            cacheRoot: cacheRoot,
            maxCacheBytes: maxCacheBytes,
            maxMemoryCacheBytes: 64 * 1024,
            blockSize: blockSize);

        using (var cache = CreateCache())
        {
            await cache.WriteRangeAsync(accountId, "dirty.bin", 0, dirtyData);
            await cache.MarkDirtyAsync(accountId, "dirty.bin", 0);

            await cache.WriteRangeAsync(accountId, "pinned.bin", 0, pinnedData);
            await cache.PinAsync(accountId, "pinned.bin", 0);

            for (int i = 0; i < coldData.Length; i++)
            {
                await cache.WriteRangeAsync(accountId, $"cold{i}.bin", 0, coldData[i]);
            }

            // 10 blocks written into a 3-block cache: pressure must evict cold blocks.
            await cache.EvictIfNeededAsync();
        }

        // Verify through a FRESH cache over the same root (L1 empty, L2 disk only,
        // file-block mappings + dirty/pinned flags rebuilt from the persisted index).
        using (var fresh = CreateCache())
        {
            byte[]? dirtyRead = await fresh.TryReadRangeAsync(accountId, "dirty.bin", 0, blockSize);
            Assert.NotNull(dirtyRead);
            Assert.True(dirtyData.AsSpan().SequenceEqual(dirtyRead));

            byte[]? pinnedRead = await fresh.TryReadRangeAsync(accountId, "pinned.bin", 0, blockSize);
            Assert.NotNull(pinnedRead);
            Assert.True(pinnedData.AsSpan().SequenceEqual(pinnedRead));

            int evicted = 0;
            for (int i = 0; i < coldData.Length; i++)
            {
                byte[]? coldRead = await fresh.TryReadRangeAsync(accountId, $"cold{i}.bin", 0, blockSize);
                if (coldRead is null)
                {
                    evicted++;
                }
                else
                {
                    Assert.True(coldData[i].AsSpan().SequenceEqual(coldRead),
                        $"surviving cold block {i} must still be byte-exact");
                }
            }

            Assert.True(evicted >= 5,
                $"expected at least 5 of 8 cold clean blocks evicted under pressure, got {evicted}");
        }
    }

    // ------------------------------------------------------------------
    // Auth expiration through the live CFAPI provider.
    // ------------------------------------------------------------------

    [Fact]
    [Trait("Category", "CloudFilter")]
    public async Task AuthExpiration_CloudFilterProvider_RaisesReauthRequiredWithoutCrashing()
    {
        string testRoot = Path.Combine(_tempDir, "reauth");
        string syncDir = Path.Combine(testRoot, "Sync");
        string cacheDir = Path.Combine(testRoot, "Cache");
        Directory.CreateDirectory(syncDir);
        Directory.CreateDirectory(cacheDir);

        const string accountId = "reauth-acc";
        var registrar = new SyncRootRegistrar();
        await registrar.RegisterAsync(syncDir, accountId, "ReauthQa");

        var provider = new ReauthThrowingProvider(accountId, RandomBytes(64 * 1024, seed: 701));
        var crypto = new SeekableAesGcmCrypto();
        using var cache = new DiskLruCacheManager(cacheDir, 16L * 1024 * 1024);
        var pipeline = new VirtualReadPipeline(cache, crypto);
        var manager = new PlaceholderManager(crypto);
        manager.CreatePlaceholders(syncDir, provider.ProviderId, accountId,
        [
            new CloudItem
            {
                Id = "reauth-file-1", Name = "secret.bin", ParentId = "root", IsFolder = false,
                Size = provider.DataLength, PlaintextSize = provider.DataLength,
                CreatedTime = DateTimeOffset.UtcNow, ModifiedTime = DateTimeOffset.UtcNow
            }
        ], masterKey: null);

        using var syncProvider = new CloudFilterSyncProvider(syncDir, provider, pipeline, manager, () => null);
        var reauthSignal = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new List<string>();
        syncProvider.ReauthRequired += message =>
        {
            lock (errors) errors.Add(message);
            reauthSignal.TrySetResult(message);
        };
        syncProvider.ErrorOccurred += err =>
        {
            lock (errors) errors.Add(err);
        };
        syncProvider.Connect();

        try
        {
            string path = Path.Combine(syncDir, "secret.bin");
            Exception? readFailure = null;
            var readTask = Task.Run(() =>
            {
                try { _ = File.ReadAllBytes(path); }
                catch (Exception ex) { readFailure = ex; }
            });

            var completed = await Task.WhenAny(readTask, Task.Delay(TimeSpan.FromSeconds(30)));
            Assert.Same(readTask, completed);

            // The expired-auth fetch surfaces as a clean read failure, never a crash/hang.
            Assert.NotNull(readFailure);

            var signaled = await Task.WhenAny(reauthSignal.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(reauthSignal.Task, signaled);
            lock (errors) Assert.NotEmpty(errors);
        }
        finally
        {
            syncProvider.Dispose();
            registrar.Unregister(syncDir, accountId);
        }
    }

    // ------------------------------------------------------------------
    // Cloud API 429/500 transient retry.
    // ------------------------------------------------------------------

    [Fact]
    public async Task Transient429And500_HttpRetryHelper_RetriesWithBackoffUntilSuccess()
    {
        Assert.True(HttpRetryHelper.IsTransientStatus(HttpStatusCode.TooManyRequests));
        Assert.True(HttpRetryHelper.IsTransientStatus(HttpStatusCode.InternalServerError));
        Assert.False(HttpRetryHelper.IsTransientStatus(HttpStatusCode.PreconditionFailed));

        int calls = 0;
        HttpStatusCode[] script =
        [
            HttpStatusCode.TooManyRequests,       // 429
            HttpStatusCode.InternalServerError,   // 500
            HttpStatusCode.OK
        ];

        using var response = await HttpRetryHelper.SendWithBackoffAsync(() =>
        {
            var status = script[Math.Min(calls, script.Length - 1)];
            calls++;
            return Task.FromResult(new HttpResponseMessage(status));
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, calls); // 429 + 500 retried, third attempt succeeded
    }

    [Fact]
    public async Task Transient429_WriteBackEngine_RetriesUploadUntilCloudAcked()
    {
        using var metrics = new StorageMetricsCollector();
        var cache = new HybridCacheManager(
            cacheRoot: Path.Combine(_tempDir, "retry-cache"),
            maxCacheBytes: 100L * 1024 * 1024);
        var journal = new CrashSafeWriteAheadJournal<WriteJournalRecord>(
            Path.Combine(_tempDir, "retry-write.wal"), DeserializeRecord, SerializeRecord);
        var provider = new RecordingProvider
        {
            UploadFailureForAttempt = attempt => attempt == 1
                ? new HttpRequestException("429 Too Many Requests", inner: null, HttpStatusCode.TooManyRequests)
                : null
        };
        var engine = new WriteCacheEngine(
            _ => provider, cache, journal, metrics,
            CacheWriteMode.WriteBack, flushInterval: TimeSpan.FromHours(1));

        try
        {
            byte[] data = RandomBytes(10_000, seed: 801);
            Assert.Equal(WriteSyncState.PendingLocalDirty,
                await engine.WriteAsync("acc-retry", "retry-file-1", "/remote/retry.bin", 0, data, blockIndex: 0));

            Assert.Equal(WriteSyncState.CloudAcked,
                await engine.FlushFileAsync("acc-retry", "retry-file-1"));

            Assert.Equal(2, provider.UploadAttempts); // 429, then success
            Assert.Single(provider.Uploads);
            Assert.True(data.AsSpan().SequenceEqual(provider.Uploads[0].Data));
            Assert.Equal(0, engine.PendingCount);
        }
        finally
        {
            engine.Dispose();
            journal.Dispose();
            cache.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // HTTP 412 conflict preservation.
    // ------------------------------------------------------------------

    [Fact]
    public async Task Http412_GenerationPrecondition_ConflictPreserved_RemoteNeverOverwritten()
    {
        byte[] originalRemote = RandomBytes(4096, seed: 901);
        var provider = new Generation412Provider(originalRemote);

        using var metrics = new StorageMetricsCollector();
        var cache = new HybridCacheManager(
            cacheRoot: Path.Combine(_tempDir, "412-cache"),
            maxCacheBytes: 100L * 1024 * 1024);
        var journal = new CrashSafeWriteAheadJournal<WriteJournalRecord>(
            Path.Combine(_tempDir, "412-write.wal"), DeserializeRecord, SerializeRecord);
        var engine = new WriteCacheEngine(
            _ => provider, cache, journal, metrics,
            CacheWriteMode.WriteBack, flushInterval: TimeSpan.FromHours(1));

        try
        {
            byte[] localEdit = RandomBytes(10_000, seed: 902);
            Assert.Equal(WriteSyncState.PendingLocalDirty,
                await engine.WriteAsync("acc-412", "gcs-file-1", "/remote/gcs.bin", 0, localEdit,
                    blockIndex: 0, expectedGeneration: "1710000000000001"));

            WriteSyncState flushState = await engine.FlushFileAsync("acc-412", "gcs-file-1");

            // HTTP 412 surfaces as a conflict: exactly one preconditioned attempt,
            // no plain (unconditional) overwrite, remote bytes untouched.
            Assert.Equal(WriteSyncState.Conflict, flushState);
            Assert.Equal(1, provider.UpdateWithGenerationCallCount);
            Assert.Empty(provider.Uploads);
            Assert.True(originalRemote.AsSpan().SequenceEqual(provider.RemoteData));
            Assert.Equal(0, engine.PendingCount);
        }
        finally
        {
            engine.Dispose();
            journal.Dispose();
            cache.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // Duplicate enqueue deduplication + conflict-safe naming.
    // ------------------------------------------------------------------

    [Fact]
    public async Task DuplicateEnqueue_Deduplicated_AndUploadUsesConflictSafeName()
    {
        // Static conflict-safe naming contract.
        Assert.Equal("free.txt",
            UploadQueueManager.MakeConflictSafeName("free.txt", new HashSet<string>()));
        string conflict = UploadQueueManager.MakeConflictSafeName(
            "report.txt", new HashSet<string> { "report.txt" });
        Assert.NotEqual("report.txt", conflict);
        Assert.Contains("(conflict", conflict);
        Assert.EndsWith(".txt", conflict);

        string localPath = Path.Combine(_tempDir, "report.txt");
        byte[] data = RandomBytes(8192, seed: 1001);
        await File.WriteAllBytesAsync(localPath, data);

        var provider = new RecordingProvider
        {
            ExistingFileNames = ["report.txt"] // a same-named remote file already exists
        };
        var queue = new UploadQueueManager(new SeekableAesGcmCrypto(), maxConcurrency: 1);

        // Duplicate enqueue of the same account/parent/path returns the existing task.
        var first = queue.Enqueue(localPath, "acc-dedup", "root", encrypt: false);
        var second = queue.Enqueue(localPath, "acc-dedup", "root", encrypt: false);
        Assert.Equal(first.TaskId, second.TaskId);
        Assert.Single(queue.GetTasks());

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task runTask = queue.RunAsync(_ => provider, () => null, cts.Token);
        try
        {
            bool completed = await WaitForAsync(
                () => first.State == UploadState.Completed, timeoutMs: 10000);
            Assert.True(completed, "deduped upload did not complete");

            Assert.Single(provider.Uploads);
            string uploadedName = provider.Uploads[0].FileName;
            Assert.NotEqual("report.txt", uploadedName);
            Assert.Contains("(conflict", uploadedName);
            Assert.True(data.AsSpan().SequenceEqual(provider.Uploads[0].Data));
        }
        finally
        {
            cts.Cancel();
            try { await runTask; } catch (OperationCanceledException) { }
            queue.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // Clean orchestrator startup + shutdown.
    // ------------------------------------------------------------------

    [Fact]
    public async Task Orchestrator_InitializeAndDispose_CleanLifecycle()
    {
        var configStore = new ConfigStore(Path.Combine(_tempDir, "orch-config.json"));
        var keyManager = new KeyManager(Path.Combine(_tempDir, "orch-keystore.json"));

        var orch = new SoraSyncOrchestrator(configStore, keyManager);
        await orch.InitializeAsync();

        Assert.False(orch.IsBackgroundSyncPaused);
        Assert.False(orch.IsOfflineMode);

        orch.EnterOfflineMode();
        Assert.True(orch.IsOfflineMode);
        orch.ExitOfflineMode();
        Assert.False(orch.IsOfflineMode);

        orch.PauseBackgroundSync();
        Assert.True(orch.IsBackgroundSyncPaused);
        orch.ResumeBackgroundSync();
        Assert.False(orch.IsBackgroundSyncPaused);

        // Shutdown is clean and does not throw.
        var disposeError = Record.Exception(() => orch.Dispose());
        Assert.Null(disposeError);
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

    private static async Task<bool> WaitForAsync(Func<bool> condition, int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(50);
        }
        return condition();
    }

    private static byte[] SerializeRecord(WriteJournalRecord record)
        => JsonSerializer.SerializeToUtf8Bytes(record);

    private static WriteJournalRecord DeserializeRecord(byte[] bytes)
        => JsonSerializer.Deserialize<WriteJournalRecord>(bytes)!
           ?? throw new InvalidDataException("Bad record");

    // ------------------------------------------------------------------
    // Mock providers
    // ------------------------------------------------------------------

    private class RecordingProvider : ICloudProvider
    {
        private readonly object _gate = new();

        public List<(string FileName, byte[] Data)> Uploads { get; } = [];
        public int UploadAttempts { get; private set; }
        public List<string> ExistingFileNames { get; set; } = [];
        public Func<int, Exception?>? UploadFailureForAttempt { get; set; }

        public string ProviderId => "mock";
        public string AccountId => "acc-stab";
        public string DisplayName => "Recording Mock";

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
            IReadOnlyList<CloudItem> items = ExistingFileNames
                .Select((name, i) => new CloudItem
                {
                    Id = $"existing-{i}",
                    Name = name,
                    ParentId = folderId,
                    IsFolder = false,
                    Size = 1,
                    CreatedTime = DateTimeOffset.UtcNow,
                    ModifiedTime = DateTimeOffset.UtcNow
                })
                .ToList();
            return Task.FromResult(items);
        }

        public virtual Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default)
            => Task.FromResult<CloudItem?>(null);

        public virtual Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default)
            => Task.FromResult(Array.Empty<byte>());

        public async Task<CloudItem> UploadAsync(string parentFolderId, string fileName, Stream content, long totalLength,
            IReadOnlyDictionary<string, string>? appProperties = null, IProgress<long>? progress = null, CancellationToken ct = default)
        {
            int attempt;
            lock (_gate) attempt = ++UploadAttempts;

            Exception? failure = UploadFailureForAttempt?.Invoke(attempt);
            if (failure is not null) throw failure;

            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, ct);
            byte[] bytes = ms.ToArray();
            lock (_gate) Uploads.Add((fileName, bytes));

            return new CloudItem
            {
                Id = $"uploaded-{fileName}",
                Name = fileName,
                ParentId = parentFolderId,
                IsFolder = false,
                Size = bytes.Length,
                CreatedTime = DateTimeOffset.UtcNow,
                ModifiedTime = DateTimeOffset.UtcNow
            };
        }

        public Task<CloudItem> CreateFolderAsync(string parentFolderId, string folderName, CancellationToken ct = default)
            => Task.FromResult(new CloudItem
            {
                Id = $"folder-{folderName}", Name = folderName, ParentId = parentFolderId, IsFolder = true,
                CreatedTime = DateTimeOffset.UtcNow, ModifiedTime = DateTimeOffset.UtcNow
            });

        public Task DeleteAsync(string fileId, CancellationToken ct = default) => Task.CompletedTask;

        public Task<CloudItem> MoveOrRenameAsync(string fileId, string? newParentId, string? newName, CancellationToken ct = default)
            => Task.FromResult(new CloudItem
            {
                Id = fileId, Name = newName ?? fileId, ParentId = newParentId ?? "root", IsFolder = false,
                CreatedTime = DateTimeOffset.UtcNow, ModifiedTime = DateTimeOffset.UtcNow
            });

        public Task<string?> CreateShareLinkAsync(string fileId, CancellationToken ct = default)
            => Task.FromResult<string?>(null);
    }

    private sealed class Generation412Provider(byte[] remoteData) : RecordingProvider, IGenerationAwareCloudProvider
    {
        public byte[] RemoteData => remoteData;
        public int UpdateWithGenerationCallCount { get; private set; }

        public override Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default)
            => Task.FromResult<CloudItem?>(new CloudItem
            {
                Id = fileId,
                Name = fileId,
                ParentId = "root",
                IsFolder = false,
                Size = remoteData.Length,
                Generation = "1710000000000001", // matches expected: fast-path passes, server 412 is authoritative
                CreatedTime = DateTimeOffset.UtcNow,
                ModifiedTime = DateTimeOffset.UtcNow
            });

        public Task<byte[]> ReadRangeFromGenerationAsync(string fileId, long offset, int length, string? expectedGeneration, CancellationToken ct = default)
            => Task.FromResult(Array.Empty<byte>());

        public Task<CloudItem> UpdateWithGenerationAsync(string fileId, string fileName, Stream content, long totalLength,
            string? expectedGeneration, IReadOnlyDictionary<string, string>? appProperties = null,
            IProgress<long>? progress = null, CancellationToken ct = default)
        {
            UpdateWithGenerationCallCount++;
            throw new CloudPreconditionFailedException(fileId, expectedGeneration);
        }

        public Task DeleteWithGenerationAsync(string fileId, string? expectedGeneration, CancellationToken ct = default)
            => throw new CloudPreconditionFailedException(fileId, expectedGeneration);
    }

    private sealed class ReauthThrowingProvider(string accountId, byte[] data) : RecordingProvider
    {
        public int DataLength => data.Length;

        public override Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default)
            => throw new CloudReauthRequiredException(
                accountId, "Access token expired and no refresh token is available. Re-sign in required.");
    }
}
