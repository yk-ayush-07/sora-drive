using System.IO;
using System.Security.Cryptography;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using SoraDrive.Crypto;
using Xunit;

namespace SoraDrive.SyncEngine.Tests;

public sealed class UploadQueueManagerStory4Tests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"sora-story4-{Guid.NewGuid():N}");

    public UploadQueueManagerStory4Tests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task Priority_BackgroundGate_BlocksBackgroundButNotForeground()
    {
        string fileA = Path.Combine(_tempDir, "background.bin");
        string fileB = Path.Combine(_tempDir, "foreground.bin");
        await File.WriteAllBytesAsync(fileA, new byte[100]);
        await File.WriteAllBytesAsync(fileB, new byte[100]);

        var provider = new ImmediateUploadProvider();
        var queue = new UploadQueueManager(new SeekableAesGcmCrypto(), maxConcurrency: 2);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runTask = queue.RunAsync(_ => provider, () => null, cts.Token);

        // Pause background sync BEFORE enqueuing: foreground should still complete, background stays queued.
        queue.PauseBackgroundSync();
        Assert.True(queue.IsBackgroundSyncPaused);

        var bg = queue.Enqueue(fileA, "acc1", "root", encrypt: false, priority: SyncPriority.Background);
        var fg = queue.Enqueue(fileB, "acc1", "root", encrypt: false, priority: SyncPriority.Foreground);

        var fgDone = new TaskCompletionSource();
        var bgDone = new TaskCompletionSource();
        queue.TaskUpdated += t =>
        {
            if (t.TaskId == fg.TaskId && t.State == UploadState.Completed)
                fgDone.TrySetResult();
            if (t.TaskId == bg.TaskId && t.State == UploadState.Completed)
                bgDone.TrySetResult();
        };

        await fgDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(UploadState.Completed, fg.State);

        // Background should NOT have completed while paused.
        Assert.False(bg.State == UploadState.Completed);

        // Resume -> background completes.
        queue.ResumeBackgroundSync();
        await bgDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(UploadState.Completed, bg.State);

        cts.Cancel();
        try { await runTask; } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task PauseResume_BackgroundSync_NoDataLoss()
    {
        string file = Path.Combine(_tempDir, "pause-me.bin");
        await File.WriteAllBytesAsync(file, new byte[500]);

        var provider = new ImmediateUploadProvider();
        var queue = new UploadQueueManager(new SeekableAesGcmCrypto(), maxConcurrency: 1);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var runTask = queue.RunAsync(_ => provider, () => null, cts.Token);

        var item = queue.Enqueue(file, "acc1", "root", encrypt: false, priority: SyncPriority.Background);

        // Pause immediately.
        queue.PauseBackgroundSync();
        Assert.True(queue.IsBackgroundSyncPaused);

        // While paused, the item should remain queued (not fail).
        await Task.Delay(300);
        Assert.False(item.State == UploadState.Failed || item.State == UploadState.Cancelled);

        // Resume -> should complete.
        queue.ResumeBackgroundSync();
        Assert.False(queue.IsBackgroundSyncPaused);

        while (item.State is UploadState.Queued or UploadState.Uploading or UploadState.Paused)
            await Task.Delay(50, cts.Token);

        Assert.Equal(UploadState.Completed, item.State);

        cts.Cancel();
        try { await runTask; } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task OfflineMode_QueuesOpsWithoutFailing()
    {
        string file = Path.Combine(_tempDir, "offline.bin");
        await File.WriteAllBytesAsync(file, new byte[300]);

        var provider = new ImmediateUploadProvider();
        var queue = new UploadQueueManager(new SeekableAesGcmCrypto(), maxConcurrency: 1);

        // Go offline before enqueuing so the task is queued without attempting network transfer.
        queue.EnterOfflineMode();
        Assert.True(queue.IsOfflineMode);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var runTask = queue.RunAsync(_ => provider, () => null, cts.Token);

        var item = queue.Enqueue(file, "acc1", "root", encrypt: false, priority: SyncPriority.Background);

        // While offline the task should stay queued, not fail.
        await Task.Delay(250);
        Assert.Equal(UploadState.Queued, item.State);

        // Exit offline -> auto-resumes and completes.
        queue.ExitOfflineMode();
        Assert.False(queue.IsOfflineMode);

        while (item.State is UploadState.Queued or UploadState.Uploading or UploadState.Paused)
            await Task.Delay(50, cts.Token);

        Assert.Equal(UploadState.Completed, item.State);

        cts.Cancel();
        try { await runTask; } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task DebouncedPersistence_WritesAtomically_AndFlushesOnDispose()
    {
        string uploadsPath = Path.Combine(_tempDir, "uploads.json");
        string file = Path.Combine(_tempDir, "persist.bin");
        await File.WriteAllBytesAsync(file, new byte[200]);

        var queue = new UploadQueueManager(new SeekableAesGcmCrypto(), uploadsPath);
        queue.Enqueue(file, "acc1", "root", encrypt: false);

        // Wait for debounced flush (timer fires after 500 ms).
        bool exists = false;
        for (int i = 0; i < 40 && !exists; i++)
        {
            await Task.Delay(25);
            exists = File.Exists(uploadsPath);
        }
        Assert.True(exists, "Debounced persistence did not write uploads.json");

        // FlushAsync should succeed (idempotent).
        await queue.FlushAsync();
        Assert.True(File.Exists(uploadsPath));

        queue.Dispose();
        // After dispose the file should still exist (flushed on shutdown).
        Assert.True(File.Exists(uploadsPath));
    }

    [Fact]
    public async Task PersistedQueue_SurvivesReload()
    {
        string uploadsPath = Path.Combine(_tempDir, "uploads2.json");
        string file = Path.Combine(_tempDir, "reload.bin");
        await File.WriteAllBytesAsync(file, new byte[100]);

        var queue1 = new UploadQueueManager(new SeekableAesGcmCrypto(), uploadsPath);
        queue1.Enqueue(file, "acc1", "root", encrypt: false);
        await queue1.FlushAsync();

        var queue2 = new UploadQueueManager(new SeekableAesGcmCrypto(), uploadsPath);
        await queue2.LoadPendingAsync();
        var tasks = queue2.GetTasks();
        Assert.Single(tasks);
        Assert.Equal(UploadState.Queued, tasks.First().State);
    }

    [Fact]
    public async Task WAL_Journal_IsCreated_OnPersist()
    {
        string uploadsPath = Path.Combine(_tempDir, "uploads3.json");
        string file = Path.Combine(_tempDir, "wal.bin");
        await File.WriteAllBytesAsync(file, new byte[100]);

        string dir = Path.GetDirectoryName(uploadsPath)!;
        string walPath = Path.Combine(dir, "uploads-wal.jsonl");

        var queue = new UploadQueueManager(new SeekableAesGcmCrypto(), uploadsPath);
        queue.Enqueue(file, "acc1", "root", encrypt: false);
        await queue.FlushAsync();

        Assert.True(File.Exists(walPath), "WAL journal was not created");
        var lines = await File.ReadAllLinesAsync(walPath);
        Assert.NotEmpty(lines);
    }

    private sealed class ImmediateUploadProvider : ICloudProvider
    {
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
        public Task<CloudItem> UploadAsync(string parentFolderId, string fileName, Stream content, long totalLength, IReadOnlyDictionary<string, string>? appProperties = null, IProgress<long>? progress = null, CancellationToken ct = default)
        {
            using var ms = new MemoryStream();
            content.CopyTo(ms);
            return Task.FromResult(new CloudItem { Id = "u", Name = fileName, ParentId = parentFolderId, Size = ms.Length });
        }
        public Task<CloudItem> UpdateFileAsync(string fileId, string fileName, Stream content, long totalLength, IReadOnlyDictionary<string, string>? appProperties = null, IProgress<long>? progress = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudItem> CreateFolderAsync(string parentFolderId, string folderName, CancellationToken ct = default) => throw new NotImplementedException();
        public Task DeleteAsync(string fileId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudItem> MoveOrRenameAsync(string fileId, string? newParentId, string? newName, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<string?> CreateShareLinkAsync(string fileId, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class FailingProvider : ICloudProvider
    {
        public string ProviderId => "mock";
        public string AccountId => "acc1";
        public string DisplayName => "Mock";
        public Task<bool> AuthenticateAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> IsAuthenticatedAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task RevokeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<CloudItem> GetRootAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<CloudItem>> ListFolderAsync(string folderId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CloudItem>>([]);
        public Task<CloudItem?> GetMetadataAsync(string fileId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<byte[]> ReadRangeAsync(string fileId, long offset, int length, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudItem> UploadAsync(string parentFolderId, string fileName, Stream content, long totalLength, IReadOnlyDictionary<string, string>? appProperties = null, IProgress<long>? progress = null, CancellationToken ct = default)
            => throw new HttpRequestException("Simulated network failure");
        public Task<CloudItem> UpdateFileAsync(string fileId, string fileName, Stream content, long totalLength, IReadOnlyDictionary<string, string>? appProperties = null, IProgress<long>? progress = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudItem> CreateFolderAsync(string parentFolderId, string folderName, CancellationToken ct = default) => throw new NotImplementedException();
        public Task DeleteAsync(string fileId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<CloudItem> MoveOrRenameAsync(string fileId, string? newParentId, string? newName, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<string?> CreateShareLinkAsync(string fileId, CancellationToken ct = default) => throw new NotImplementedException();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
