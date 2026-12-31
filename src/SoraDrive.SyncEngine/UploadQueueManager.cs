using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;
using SoraDrive.CloudProviders;

namespace SoraDrive.SyncEngine;

/// <summary>
/// Manages queued uploads with optional Seekable AES-256-GCM encryption before upload,
/// multi-device conflict-safe naming, retry backoff on transient network failures,
/// cancellation, sync priority (foreground/normal/background), pause/resume control,
/// offline-mode safe queuing, debounced atomic persistence with WAL durability tracking,
/// and bandwidth/health/metrics integration.
/// </summary>
public sealed class UploadQueueManager
{
    private sealed record CachedFolderNames(HashSet<string> Names, DateTimeOffset ExpiresUtc, SemaphoreSlim Lock);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly TimeSpan FolderNameCacheTtl = TimeSpan.FromSeconds(15);

    private readonly Channel<UploadTaskItem> _channel = Channel.CreateUnbounded<UploadTaskItem>();
    private readonly ConcurrentDictionary<string, UploadTaskItem> _tasks = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _taskCts = new();
    private readonly ConcurrentDictionary<string, (string? ExpectedGeneration, SyncPriority Priority)> _pendingReuploads = new();
    private readonly ConcurrentDictionary<string, CachedFolderNames> _folderNamesCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ISeekableCrypto _crypto;
    private readonly string? _persistenceFilePath;
    private readonly int _maxConcurrency;

    // Debounced persistence: coalesce multiple state changes into a single atomic write.
    private readonly Timer? _persistTimer;
    private readonly object _persistLock = new();
    private volatile bool _persistPending;
    private readonly SemaphoreSlim _flushLock = new(1, 1);
    private bool _disposed;

    // Background sync control
    private int _backgroundSyncPaused;        // 0 = running, 1 = paused
    private int _offlineMode;                 // 0 = online, 1 = offline
    private readonly SemaphoreSlim _backgroundGate = new(1, 1); // serializes background workers
    private readonly SemaphoreSlim _wakeSignal = new(0);        // wakes workers immediately on resume/exit-offline

    // WAL journal for sync durability: records every persisted state mutation.
    private readonly string? _walPath;
    private long _walSequence;

    public event Action<UploadTaskItem>? TaskUpdated;
    public event Action<UploadTaskItem, CloudItem>? UploadCompleted;

    // Dependencies (optional, wired by SoraSyncOrchestrator)
    private BandwidthLimiter? _bandwidthLimiter;
    private NetworkHealthMonitor? _networkHealth;
    private StorageMetricsCollector? _metrics;

    public UploadQueueManager(
        ISeekableCrypto crypto,
        string? persistenceFilePath = null,
        int maxConcurrency = 4)
    {
        _crypto = crypto;
        _persistenceFilePath = persistenceFilePath;
        _maxConcurrency = Math.Max(1, maxConcurrency);

        if (!string.IsNullOrEmpty(persistenceFilePath))
        {
            string dir = Path.GetDirectoryName(persistenceFilePath) ?? string.Empty;
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            _walPath = Path.Combine(dir, "uploads-wal.jsonl");
        }

        // Debounced persistence timer: fires every 500ms and flushes if pending.
        _persistTimer = new Timer(_ => MaybeFlushPersistAsyncSafe(), null,
            Timeout.Infinite, Timeout.Infinite);
    }

    public IReadOnlyCollection<UploadTaskItem> GetTasks() => _tasks.Values.ToArray();

    public int PendingTaskCount => _tasks.Count(t => t.Value.State is UploadState.Queued or UploadState.Uploading);

    /// <summary>True when background sync is paused.</summary>
    public bool IsBackgroundSyncPaused => Volatile.Read(ref _backgroundSyncPaused) == 1;

    /// <summary>True when in offline mode (ops queued, not discarded).</summary>
    public bool IsOfflineMode => Volatile.Read(ref _offlineMode) == 1;

    /// <summary>Wire bandwidth limiter, network health monitor, and metrics collector.</summary>
    public void WireDependencies(
        BandwidthLimiter? bandwidthLimiter = null,
        NetworkHealthMonitor? networkHealth = null,
        StorageMetricsCollector? metrics = null)
    {
        _bandwidthLimiter = bandwidthLimiter;
        _networkHealth = networkHealth;
        _metrics = metrics;
    }

    /// <summary>Pause background sync. Foreground uploads continue.</summary>
    public void PauseBackgroundSync()
    {
        Interlocked.Exchange(ref _backgroundSyncPaused, 1);
        UpdateBackgroundStatus();
    }

    /// <summary>Resume background sync.</summary>
    public void ResumeBackgroundSync()
    {
        Interlocked.Exchange(ref _backgroundSyncPaused, 0);
        UpdateBackgroundStatus();
        SignalWake();
    }

    /// <summary>Enter offline mode: pending ops are queued safely, not failed/discarded.</summary>
    public void EnterOfflineMode()
    {
        Interlocked.Exchange(ref _offlineMode, 1);
        UpdateBackgroundStatus();
    }

    /// <summary>Exit offline mode: queued ops resume automatically.</summary>
    public void ExitOfflineMode()
    {
        Interlocked.Exchange(ref _offlineMode, 0);
        UpdateBackgroundStatus();
        SignalWake();
    }

    private void SignalWake()
    {
        // Release enough permits for waiting workers without unbounded growth.
        int toRelease = _maxConcurrency;
        for (int i = 0; i < toRelease; i++)
        {
            if (_wakeSignal.CurrentCount < _maxConcurrency)
                _wakeSignal.Release();
        }
    }

    private void UpdateBackgroundStatus()
    {
        StatusBackground = ComputeBackgroundStatus();
    }

    public string StatusBackground { get; private set; } = "Idle";

    private string ComputeBackgroundStatus()
    {
        if (Volatile.Read(ref _offlineMode) == 1) return "Offline (queueing)";
        if (Volatile.Read(ref _backgroundSyncPaused) == 1) return "Paused";
        int pending = _tasks.Count(t => t.Value.State == UploadState.Queued);
        int active = _tasks.Count(t => t.Value.State == UploadState.Uploading);
        if (pending == 0 && active == 0) return "Idle";
        return $"Syncing ({active} active, {pending} pending)";
    }

    public async Task LoadPendingAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(_persistenceFilePath) || !File.Exists(_persistenceFilePath))
            return;

        try
        {
            await using var fs = File.OpenRead(_persistenceFilePath);
            var saved = await JsonSerializer.DeserializeAsync<List<UploadTaskItem>>(fs, JsonOptions, ct);
            if (saved is null) return;

            foreach (var item in saved)
            {
                if (!File.Exists(item.LocalFilePath)) continue;
                if (item.State is UploadState.Completed or UploadState.Cancelled) continue;

                item.State = UploadState.Queued;
                item.UploadedBytes = Math.Max(0, item.ResumableCommittedBytes);
                item.ErrorMessage = null;
                _tasks[item.TaskId] = item;
                _channel.Writer.TryWrite(item);
            }
        }
        catch
        {
            // Ignore malformed persisted queue
        }
    }

    public UploadTaskItem Enqueue(
        string localFilePath,
        string accountId,
        string targetParentFolderId,
        bool encrypt,
        string? existingRemoteFileId = null,
        string? targetMountRelativeDir = null,
        bool deleteSourceOnSuccess = false,
        SyncPriority priority = SyncPriority.Normal,
        string? expectedGeneration = null)
    {
        string normPath = Path.GetFullPath(localFilePath);
        foreach (var existing in _tasks.Values)
        {
            if (existing.State is UploadState.Queued or UploadState.Uploading or UploadState.Paused &&
                string.Equals(existing.AccountId, accountId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existing.TargetParentFolderId, targetParentFolderId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetFullPath(existing.LocalFilePath), normPath, StringComparison.OrdinalIgnoreCase))
            {
                // If an upload is already in flight, schedule a follow-up upload on completion
                // so a close/edit event arriving mid-upload is never silently dropped.
                if (existing.State == UploadState.Uploading)
                    _pendingReuploads[existing.TaskId] = (expectedGeneration ?? existing.ExpectedGeneration, priority);
                return existing;
            }
        }

        var fi = new FileInfo(normPath);
        var item = new UploadTaskItem
        {
            TaskId = Guid.NewGuid().ToString("N"),
            LocalFilePath = localFilePath,
            AccountId = accountId,
            TargetParentFolderId = targetParentFolderId,
            TargetMountRelativeDir = targetMountRelativeDir,
            ExistingRemoteFileId = existingRemoteFileId,
            ExpectedGeneration = expectedGeneration,
            FileName = fi.Name,
            Encrypt = encrypt,
            DeleteSourceOnSuccess = deleteSourceOnSuccess,
            TotalBytes = fi.Exists ? fi.Length : 0,
            State = UploadState.Queued,
            SyncPriority = priority
        };

        _tasks[item.TaskId] = item;
        _channel.Writer.TryWrite(item);
        TaskUpdated?.Invoke(item);
        RequestPersist();
        return item;
    }

    public void Cancel(string taskId)
    {
        if (_taskCts.TryGetValue(taskId, out var cts))
            cts.Cancel();
        if (_tasks.TryGetValue(taskId, out var item))
        {
            item.State = UploadState.Cancelled;
            TaskUpdated?.Invoke(item);
            RequestPersist();
        }
    }

    public bool Retry(string taskId)
    {
        if (!_tasks.TryGetValue(taskId, out var item))
            return false;
        if (item.State is not (UploadState.Failed or UploadState.Cancelled))
            return false;
        if (!File.Exists(item.LocalFilePath))
            return false;

        item.State = UploadState.Queued;
        item.UploadedBytes = 0;
        item.ErrorMessage = null;
        item.ResumableSessionUri = null;
        item.ResumableFileSaltBase64 = null;
        item.ResumableCommittedBytes = 0;
        item.SourceFingerprintSha256 = null;
        _channel.Writer.TryWrite(item);
        TaskUpdated?.Invoke(item);
        RequestPersist();
        return true;
    }

    public int ClearFinished()
    {
        int removed = 0;
        foreach (var kvp in _tasks.ToArray())
        {
            if (kvp.Value.State is UploadState.Completed or UploadState.Cancelled &&
                _tasks.TryRemove(kvp.Key, out _))
            {
                removed++;
            }
        }
        if (removed > 0) RequestPersist();
        return removed;
    }

    public Task RunAsync(
        Func<string, ICloudProvider?> resolveProvider,
        Func<byte[]?> getMasterKey,
        CancellationToken serviceCt)
    {
        var workers = Enumerable.Range(0, _maxConcurrency)
            .Select(_ => ProcessWorkerAsync(resolveProvider, getMasterKey, serviceCt));
        return Task.WhenAll(workers);
    }

    private async Task ProcessWorkerAsync(
        Func<string, ICloudProvider?> resolveProvider,
        Func<byte[]?> getMasterKey,
        CancellationToken serviceCt)
    {
        await foreach (var item in _channel.Reader.ReadAllAsync(serviceCt))
        {
            if (item.State == UploadState.Cancelled) continue;

            // Respect offline mode and background-sync pause: wait cleanly without failing or discarding.
            bool shouldWait = Volatile.Read(ref _offlineMode) == 1 ||
                              (item.SyncPriority == SyncPriority.Background && Volatile.Read(ref _backgroundSyncPaused) == 1);
            if (shouldWait)
            {
                item.State = UploadState.Queued;
                TaskUpdated?.Invoke(item);
                while (!serviceCt.IsCancellationRequested &&
                       (Volatile.Read(ref _offlineMode) == 1 ||
                        (item.SyncPriority == SyncPriority.Background && Volatile.Read(ref _backgroundSyncPaused) == 1)))
                {
                    try { await _wakeSignal.WaitAsync(serviceCt).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
                if (serviceCt.IsCancellationRequested) continue;
            }

            // Background-priority tasks yield to the background gate (serialized behind
            // foreground work). Foreground/Normal proceed immediately.
            if (item.SyncPriority == SyncPriority.Background)
            {
                await _backgroundGate.WaitAsync(serviceCt).ConfigureAwait(false);
                try
                {
                    if (Volatile.Read(ref _offlineMode) == 1 || Volatile.Read(ref _backgroundSyncPaused) == 1)
                    {
                        item.State = UploadState.Queued;
                        TaskUpdated?.Invoke(item);
                        _channel.Writer.TryWrite(item);
                        continue;
                    }
                }
                finally
                {
                    _backgroundGate.Release();
                }
            }

            if (!File.Exists(item.LocalFilePath))
            {
                item.State = UploadState.Cancelled;
                TaskUpdated?.Invoke(item);
                await PersistPendingAsync(CancellationToken.None);
                continue;
            }

            var provider = resolveProvider(item.AccountId);
            if (provider is null)
            {
                item.State = UploadState.Failed;
                item.ErrorMessage = $"Provider for account '{item.AccountId}' not found.";
                TaskUpdated?.Invoke(item);
                await PersistPendingAsync(CancellationToken.None);
                continue;
            }

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(serviceCt);
            _taskCts[item.TaskId] = linkedCts;

            try
            {
                item.State = UploadState.Uploading;
                TaskUpdated?.Invoke(item);

                CloudItem uploaded = await UploadWithRetryAsync(item, provider, getMasterKey(), linkedCts.Token);

                item.UploadedBytes = item.TotalBytes;
                item.ResumableSessionUri = null;
                item.ResumableFileSaltBase64 = null;
                item.ResumableCommittedBytes = item.TotalBytes;
                item.State = UploadState.Completed;
                TaskUpdated?.Invoke(item);
                UploadCompleted?.Invoke(item, uploaded);
                await PersistPendingAsync(CancellationToken.None);

                if (_pendingReuploads.TryRemove(item.TaskId, out var followUp) &&
                    !item.DeleteSourceOnSuccess &&
                    File.Exists(item.LocalFilePath))
                {
                    Enqueue(
                        item.LocalFilePath,
                        item.AccountId,
                        item.TargetParentFolderId,
                        item.Encrypt,
                        existingRemoteFileId: uploaded.Id ?? item.ExistingRemoteFileId,
                        targetMountRelativeDir: item.TargetMountRelativeDir,
                        deleteSourceOnSuccess: false,
                        priority: followUp.Priority,
                        expectedGeneration: uploaded.Generation ?? followUp.ExpectedGeneration);
                }
            }
            catch (CloudPreconditionFailedException ex)
            {
                // Never overwrite or discard local dirty data on HTTP 412 conflict.
                _pendingReuploads.TryRemove(item.TaskId, out _);
                item.State = UploadState.Failed;
                item.ErrorMessage = $"Conflict: {ex.Message}";
                TaskUpdated?.Invoke(item);
                await PersistPendingAsync(CancellationToken.None);
            }
            catch (OperationCanceledException) when (serviceCt.IsCancellationRequested && item.State != UploadState.Cancelled)
            {
                // Preserve queued state + resumable session URI across app shutdown/restart
                item.State = UploadState.Queued;
                TaskUpdated?.Invoke(item);
                await PersistPendingAsync(CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                item.State = UploadState.Cancelled;
                TaskUpdated?.Invoke(item);
                await PersistPendingAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                item.State = UploadState.Failed;
                item.ErrorMessage = ex.Message;
                TaskUpdated?.Invoke(item);
                await PersistPendingAsync(CancellationToken.None);
            }
            finally
            {
                _taskCts.TryRemove(item.TaskId, out _);
            }
        }
    }

    private void RequestPersist()
    {
        if (string.IsNullOrEmpty(_persistenceFilePath) || _disposed) return;
        lock (_persistLock)
        {
            _persistPending = true;
        }
        _persistTimer?.Change(500, Timeout.Infinite);
    }

    private async void MaybeFlushPersistAsyncSafe()
    {
        try
        {
            await MaybeFlushPersistAsync().ConfigureAwait(false);
        }
        catch
        {
            // Timer callbacks must not throw; persistence errors are non-fatal.
        }
    }

    private async Task MaybeFlushPersistAsync()
    {
        if (_disposed) return;
        bool pending;
        lock (_persistLock) { pending = _persistPending; _persistPending = false; }
        if (!pending) return;

        await FlushPersistAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task FlushPersistAsync(CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_persistenceFilePath)) return;

        await _flushLock.WaitAsync(ct);
        try
        {
            string? dir = Path.GetDirectoryName(_persistenceFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var pending = _tasks.Values
                .Where(t => t.State is UploadState.Queued or UploadState.Uploading or UploadState.Paused)
                .ToList();

            string tmp = $"{_persistenceFilePath}.{Guid.NewGuid():N}.tmp";
            await using (var fs = File.Create(tmp))
            {
                await JsonSerializer.SerializeAsync(fs, pending, JsonOptions, ct);
            }
            File.Move(tmp, _persistenceFilePath, overwrite: true);

            // Append a WAL record for durability tracking.
            await AppendWalRecordAsync(pending.Count, ct);
        }
        catch
        {
            // Non-fatal persistence error
        }
        finally
        {
            _flushLock.Release();
        }
    }

    private async Task AppendWalRecordAsync(int pendingCount, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_walPath)) return;
        try
        {
            long seq = Interlocked.Increment(ref _walSequence);
            var record = new
            {
                seq,
                ts = DateTimeOffset.UtcNow,
                pendingCount
            };
            string line = JsonSerializer.Serialize(record) + "\n";
            await File.AppendAllTextAsync(_walPath, line, ct);
        }
        catch
        {
            // WAL is best-effort durability tracking; never fail uploads because of it.
        }
    }

    /// <summary>Flush any pending debounced persist synchronously. Call on dispose/shutdown.</summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        RequestPersist();
        await FlushPersistAsync(ct).ConfigureAwait(false);
    }

    private async Task<CloudItem> UploadWithRetryAsync(
        UploadTaskItem item,
        ICloudProvider provider,
        byte[]? masterKey,
        CancellationToken ct)
    {
        const int maxAttempts = 5;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                return await ExecuteSingleUploadAsync(item, provider, masterKey, ct);
            }
            catch (HttpRequestException) when (attempt < maxAttempts)
            {
                item.State = UploadState.Paused;
                TaskUpdated?.Invoke(item);
                RequestPersist();
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct);
                item.State = UploadState.Uploading;
                TaskUpdated?.Invoke(item);
                RequestPersist();
            }
        }

        throw new InvalidOperationException("Upload failed after maximum retry attempts.");
    }

    private async Task<CloudItem> ExecuteSingleUploadAsync(
        UploadTaskItem item,
        ICloudProvider provider,
        byte[]? masterKey,
        CancellationToken ct)
    {
        var progress = new Progress<long>(bytes =>
        {
            item.UploadedBytes = item.TotalBytes > 0 ? Math.Min(item.TotalBytes, bytes) : bytes;
            TaskUpdated?.Invoke(item);
        });

        var fi = new FileInfo(item.LocalFilePath);
        long currentLength = fi.Length;
        DateTimeOffset currentLastWriteUtc = fi.LastWriteTimeUtc;
        bool hasPriorSession = !string.IsNullOrEmpty(item.ResumableSessionUri);
        Sha256HashingReadStream? inlineHashStream = null;

        if (hasPriorSession)
        {
            // Resumed upload safety: validate size + timestamp first, falling back to full
            // SHA-256 verification when metadata differs or no prior hash is recorded.
            bool metadataMatches = item.TotalBytes == currentLength &&
                                   item.SourceLastWriteUtc.HasValue &&
                                   item.SourceLastWriteUtc.Value == currentLastWriteUtc &&
                                   !string.IsNullOrEmpty(item.SourceFingerprintSha256);
            bool fingerprintMatches = metadataMatches;
            if (!metadataMatches)
            {
                string currentSha256 = await ComputeFileSha256HexAsync(item.LocalFilePath, ct);
                fingerprintMatches = !string.IsNullOrEmpty(item.SourceFingerprintSha256) &&
                                     string.Equals(item.SourceFingerprintSha256, currentSha256, StringComparison.OrdinalIgnoreCase) &&
                                     item.TotalBytes == currentLength;
                if (!fingerprintMatches)
                {
                    item.ResumableSessionUri = null;
                    item.ResumableFileSaltBase64 = null;
                    item.ResumableCommittedBytes = 0;
                    item.UploadedBytes = 0;
                    item.TotalBytes = currentLength;
                    item.SourceLastWriteUtc = currentLastWriteUtc;
                    item.SourceFingerprintSha256 = currentSha256;
                    await PersistPendingAsync(ct);
                }
            }
        }
        else
        {
            // Fresh upload: skip full-file pre-scan so byte 0 hits the network immediately.
            // SHA-256 is computed inline as the outbound stream is read.
            item.TotalBytes = currentLength;
            item.SourceLastWriteUtc = currentLastWriteUtc;
        }

        void OnResumableSessionUpdated(ResumableUploadState state)
        {
            bool changed = !string.Equals(item.ResumableSessionUri, state.SessionUri, StringComparison.Ordinal) ||
                           item.ResumableCommittedBytes != state.CommittedBytes;
            item.ResumableSessionUri = state.SessionUri;
            item.ResumableCommittedBytes = state.CommittedBytes;
            item.UploadedBytes = item.TotalBytes > 0
                ? Math.Min(item.TotalBytes, Math.Max(item.UploadedBytes, state.CommittedBytes))
                : Math.Max(item.UploadedBytes, state.CommittedBytes);

            if (changed)
            {
                TaskUpdated?.Invoke(item);
                _ = PersistPendingAsync(CancellationToken.None);
            }
        }

        bool isUpdate = !string.IsNullOrEmpty(item.ExistingRemoteFileId);
        string targetFileName = isUpdate
            ? item.FileName
            : await ResolveConflictSafeNameAsync(item, provider, masterKey, ct);

        // Bandwidth throttle for the upload payload (foreground bypasses).
        long payloadBytes = currentLength;
        if (_bandwidthLimiter is not null)
            await _bandwidthLimiter.ThrottleUploadAsync(
                payloadBytes,
                item.SyncPriority == SyncPriority.Foreground ? BandwidthPriority.Foreground : BandwidthPriority.Normal,
                ct);

        if (!item.Encrypt)
        {
            await using var plainFs = new FileStream(item.LocalFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Stream outboundStream = plainFs;
            if (!hasPriorSession)
            {
                inlineHashStream = new Sha256HashingReadStream(plainFs);
                outboundStream = inlineHashStream;
            }

            try
            {
                CloudItem result;
                if (provider is IResumableCloudProvider resumablePlain)
                {
                    result = await resumablePlain.UploadResumableAsync(
                        item.TargetParentFolderId,
                        targetFileName,
                        outboundStream,
                        plainFs.Length,
                        item.ExistingRemoteFileId,
                        item.ResumableSessionUri,
                        OnResumableSessionUpdated,
                        null,
                        progress,
                        item.ExpectedGeneration,
                        ct);
                }
                else if (isUpdate && provider is IGenerationAwareCloudProvider genPlain && item.ExpectedGeneration is not null)
                {
                    result = await genPlain.UpdateWithGenerationAsync(item.ExistingRemoteFileId!, targetFileName, outboundStream, plainFs.Length, item.ExpectedGeneration, null, progress, ct);
                }
                else
                {
                    result = isUpdate
                        ? await provider.UpdateFileAsync(item.ExistingRemoteFileId!, targetFileName, outboundStream, plainFs.Length, null, progress, ct)
                        : await provider.UploadAsync(item.TargetParentFolderId, targetFileName, outboundStream, plainFs.Length, null, progress, ct);
                }

                if (inlineHashStream is not null && inlineHashStream.TryGetHexHash(out string? hexHash))
                    item.SourceFingerprintSha256 = hexHash;
                return result;
            }
            catch
            {
                // If interrupted after establishing a resumable session, persist the source
                // SHA-256 lazily so restarts can still detect local tampering before resuming.
                if (!string.IsNullOrEmpty(item.ResumableSessionUri) && string.IsNullOrEmpty(item.SourceFingerprintSha256) && File.Exists(item.LocalFilePath))
                    item.SourceFingerprintSha256 = await ComputeFileSha256HexAsync(item.LocalFilePath, CancellationToken.None);
                throw;
            }
            finally
            {
                inlineHashStream?.Dispose();
            }
        }

        if (masterKey is null)
            throw new InvalidOperationException("Cannot upload encrypted file while vault is locked.");

        byte[]? existingSalt = !string.IsNullOrEmpty(item.ResumableFileSaltBase64)
            ? Convert.FromBase64String(item.ResumableFileSaltBase64)
            : null;

        await using var src = new FileStream(item.LocalFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Stream plaintextSrc = src;
        if (!hasPriorSession)
        {
            inlineHashStream = new Sha256HashingReadStream(src);
            plaintextSrc = inlineHashStream;
        }
        long plaintextLength = src.Length;
        await using var encStream = _crypto.CreateDeterministicEncryptingReadStream(plaintextSrc, masterKey, plaintextLength, existingSalt, out var header);
        long encryptedLength = _crypto.ComputeEncryptedLength(plaintextLength);

        string saltBase64 = Convert.ToBase64String(header.FileSalt);
        if (!string.Equals(item.ResumableFileSaltBase64, saltBase64, StringComparison.Ordinal))
        {
            item.ResumableFileSaltBase64 = saltBase64;
            await PersistPendingAsync(ct);
        }

        string encFileName = _crypto.EncryptName(targetFileName, masterKey);
        var appProps = new Dictionary<string, string>
        {
            ["sora_enc"] = "1",
            ["sora_plain_size"] = header.PlaintextLength.ToString(),
            ["sora_salt"] = saltBase64
        };

        try
        {
            CloudItem result;
            if (provider is IResumableCloudProvider resumableEnc)
            {
                result = await resumableEnc.UploadResumableAsync(
                    item.TargetParentFolderId,
                    encFileName,
                    encStream,
                    encryptedLength,
                    item.ExistingRemoteFileId,
                    item.ResumableSessionUri,
                    OnResumableSessionUpdated,
                    appProps,
                    progress,
                    item.ExpectedGeneration,
                    ct);
            }
            else if (isUpdate && provider is IGenerationAwareCloudProvider genEnc && item.ExpectedGeneration is not null)
            {
                result = await genEnc.UpdateWithGenerationAsync(item.ExistingRemoteFileId!, encFileName, encStream, encryptedLength, item.ExpectedGeneration, appProps, progress, ct);
            }
            else
            {
                result = isUpdate
                    ? await provider.UpdateFileAsync(item.ExistingRemoteFileId!, encFileName, encStream, encryptedLength, appProps, progress, ct)
                    : await provider.UploadAsync(item.TargetParentFolderId, encFileName, encStream, encryptedLength, appProps, progress, ct);
            }

            if (inlineHashStream is not null && inlineHashStream.TryGetHexHash(out string? encHexHash))
                item.SourceFingerprintSha256 = encHexHash;
            return result;
        }
        catch
        {
            if (!string.IsNullOrEmpty(item.ResumableSessionUri) && string.IsNullOrEmpty(item.SourceFingerprintSha256) && File.Exists(item.LocalFilePath))
                item.SourceFingerprintSha256 = await ComputeFileSha256HexAsync(item.LocalFilePath, CancellationToken.None);
            throw;
        }
        finally
        {
            inlineHashStream?.Dispose();
        }
    }

    private sealed class Sha256HashingReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly IncrementalHash _sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private long _hashedUpTo;
        private bool _hashValid = true;
        private bool _disposed;

        public Sha256HashingReadStream(Stream inner) => _inner = inner;

        public bool TryGetHexHash(out string? hex)
        {
            if (!_hashValid || _hashedUpTo != _inner.Length)
            {
                hex = null;
                return false;
            }
            hex = Convert.ToHexString(_sha256.GetHashAndReset());
            return true;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            long pos = _inner.Position;
            int n = _inner.Read(buffer, offset, count);
            if (n > 0) Track(pos, buffer.AsSpan(offset, n));
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            long pos = _inner.Position;
            int n = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (n > 0) Track(pos, buffer.Span[..n]);
            return n;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            long pos = _inner.Position;
            int n = await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            if (n > 0) Track(pos, buffer.AsSpan(offset, n));
            return n;
        }

        private void Track(long pos, ReadOnlySpan<byte> span)
        {
            if (!_hashValid) return;
            if (pos == _hashedUpTo)
            {
                _sha256.AppendData(span);
                _hashedUpTo += span.Length;
            }
            else if (pos + span.Length > _hashedUpTo)
            {
                int skip = (int)(_hashedUpTo - pos);
                if (skip >= 0 && skip < span.Length)
                {
                    _sha256.AppendData(span[skip..]);
                    _hashedUpTo += span.Length - skip;
                }
                else
                {
                    _hashValid = false;
                }
            }
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (!_disposed && disposing)
            {
                _disposed = true;
                _sha256.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Immediate (non-debounced) persist used during a single upload's resumable-session updates
    /// to keep the persisted state consistent with in-flight session progress.
    /// </summary>
    private async Task PersistPendingAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(_persistenceFilePath)) return;

        await _flushLock.WaitAsync(ct);
        try
        {
            string? dir = Path.GetDirectoryName(_persistenceFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var pending = _tasks.Values
                .Where(t => t.State is UploadState.Queued or UploadState.Uploading or UploadState.Paused)
                .ToList();

            string tmp = $"{_persistenceFilePath}.{Guid.NewGuid():N}.tmp";
            await using (var fs = File.Create(tmp))
            {
                await JsonSerializer.SerializeAsync(fs, pending, JsonOptions, ct);
            }
            File.Move(tmp, _persistenceFilePath, overwrite: true);

            await AppendWalRecordAsync(pending.Count, ct);
        }
        catch
        {
            // Non-fatal persistence error
        }
        finally
        {
            _flushLock.Release();
        }
    }

    private static async Task<string> ComputeFileSha256HexAsync(string filePath, CancellationToken ct)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexString(hash);
    }

    private async Task<string> ResolveConflictSafeNameAsync(
        UploadTaskItem item,
        ICloudProvider provider,
        byte[]? masterKey,
        CancellationToken ct)
    {
        string cacheKey = $"{item.AccountId}:{item.TargetParentFolderId}";
        var gate = _folderNamesCache.GetOrAdd(cacheKey, _ => new CachedFolderNames([], DateTimeOffset.MinValue, new SemaphoreSlim(1, 1)));

        await gate.Lock.WaitAsync(ct);
        try
        {
            // Re-fetch the current cache entry: a previous waiter may have refreshed it
            // while this task was blocked on the gate lock. Using the stale local
            // `gate` would see ExpiresUtc == DateTimeOffset.MinValue and refetch
            // the folder listing unnecessarily (causes redundant ListFolderAsync calls).
            gate = _folderNamesCache[cacheKey];

            if (gate.ExpiresUtc <= DateTimeOffset.UtcNow)
            {
                try
                {
                    var existing = await provider.ListFolderAsync(item.TargetParentFolderId, ct);
                    var existingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var entry in existing)
                    {
                        string resolved = entry.Name;
                        if (entry.IsEncrypted && masterKey is not null && _crypto.IsEncryptedName(entry.Name))
                        {
                            try { resolved = _crypto.DecryptName(entry.Name, masterKey); }
                            catch { /* ignore foreign-key entries */ }
                        }
                        existingNames.Add(resolved);
                    }

                    gate = new CachedFolderNames(existingNames, DateTimeOffset.UtcNow + FolderNameCacheTtl, gate.Lock);
                    _folderNamesCache[cacheKey] = gate;
                }
                catch (NotImplementedException)
                {
                    return item.FileName;
                }
                catch (HttpRequestException)
                {
                    throw;
                }
                catch
                {
                    return item.FileName;
                }
            }

            string candidate = MakeConflictSafeName(item.FileName, gate.Names);
            gate.Names.Add(candidate);
            return candidate;
        }
        finally
        {
            gate.Lock.Release();
        }
    }

    public static string MakeConflictSafeName(string fileName, IReadOnlySet<string> existingNames)
    {
        if (!existingNames.Contains(fileName))
            return fileName;

        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        string host = Environment.MachineName;
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        string candidate = $"{stem} (conflict {host} {stamp}){ext}";

        int suffix = 1;
        while (existingNames.Contains(candidate))
        {
            candidate = $"{stem} (conflict {host} {stamp}-{suffix++}){ext}";
        }
        return candidate;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _persistTimer?.Dispose();
        _flushLock.Dispose();
        _backgroundGate.Dispose();
    }
}
