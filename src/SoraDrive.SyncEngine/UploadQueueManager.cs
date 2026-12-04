using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;

namespace SoraDrive.SyncEngine;

/// <summary>
/// Manages queued uploads with optional Seekable AES-256-GCM encryption before upload,
/// multi-device conflict-safe naming, retry backoff on transient network failures,
/// cancellation, and optional atomic disk persistence across restarts.
/// </summary>
public sealed class UploadQueueManager
{
    private sealed record CachedFolderNames(HashSet<string> Names, DateTimeOffset ExpiresUtc, SemaphoreSlim Lock);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly TimeSpan FolderNameCacheTtl = TimeSpan.FromSeconds(15);

    private readonly Channel<UploadTaskItem> _channel = Channel.CreateUnbounded<UploadTaskItem>();
    private readonly ConcurrentDictionary<string, UploadTaskItem> _tasks = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _taskCts = new();
    private readonly ConcurrentDictionary<string, CachedFolderNames> _folderNamesCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _persistLock = new(1, 1);
    private readonly ISeekableCrypto _crypto;
    private readonly string? _persistenceFilePath;
    private readonly int _maxConcurrency;

    public event Action<UploadTaskItem>? TaskUpdated;
    public event Action<UploadTaskItem, CloudItem>? UploadCompleted;

    public UploadQueueManager(
        ISeekableCrypto crypto,
        string? persistenceFilePath = null,
        int maxConcurrency = 4)
    {
        _crypto = crypto;
        _persistenceFilePath = persistenceFilePath;
        _maxConcurrency = Math.Max(1, maxConcurrency);
    }

    public IReadOnlyCollection<UploadTaskItem> GetTasks() => _tasks.Values.ToArray();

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
        bool deleteSourceOnSuccess = false)
    {
        string normPath = Path.GetFullPath(localFilePath);
        foreach (var existing in _tasks.Values)
        {
            if (existing.State is UploadState.Queued or UploadState.Uploading or UploadState.Paused &&
                string.Equals(existing.AccountId, accountId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(existing.TargetParentFolderId, targetParentFolderId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetFullPath(existing.LocalFilePath), normPath, StringComparison.OrdinalIgnoreCase))
            {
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
            FileName = fi.Name,
            Encrypt = encrypt,
            DeleteSourceOnSuccess = deleteSourceOnSuccess,
            TotalBytes = fi.Exists ? fi.Length : 0,
            State = UploadState.Queued
        };

        _tasks[item.TaskId] = item;
        _channel.Writer.TryWrite(item);
        TaskUpdated?.Invoke(item);
        _ = PersistPendingAsync();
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
            _ = PersistPendingAsync();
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
        _ = PersistPendingAsync();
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

            if (!File.Exists(item.LocalFilePath))
            {
                item.State = UploadState.Cancelled;
                TaskUpdated?.Invoke(item);
                await PersistPendingAsync(serviceCt);
                continue;
            }

            var provider = resolveProvider(item.AccountId);
            if (provider is null)
            {
                item.State = UploadState.Failed;
                item.ErrorMessage = $"Provider for account '{item.AccountId}' not found.";
                TaskUpdated?.Invoke(item);
                await PersistPendingAsync(serviceCt);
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

    private async Task PersistPendingAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(_persistenceFilePath)) return;

        await _persistLock.WaitAsync(ct);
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
        }
        catch
        {
            // Non-fatal persistence error
        }
        finally
        {
            _persistLock.Release();
        }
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
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct);
                item.State = UploadState.Uploading;
                TaskUpdated?.Invoke(item);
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

        long currentLength = new FileInfo(item.LocalFilePath).Length;
        string currentSha256 = await ComputeFileSha256HexAsync(item.LocalFilePath, ct);

        bool fingerprintMatches = !string.IsNullOrEmpty(item.SourceFingerprintSha256) &&
                                  string.Equals(item.SourceFingerprintSha256, currentSha256, StringComparison.OrdinalIgnoreCase) &&
                                  item.TotalBytes == currentLength;

        if (!fingerprintMatches)
        {
            item.ResumableSessionUri = null;
            item.ResumableFileSaltBase64 = null;
            item.ResumableCommittedBytes = 0;
            item.UploadedBytes = 0;
            item.TotalBytes = currentLength;
            item.SourceFingerprintSha256 = currentSha256;
            await PersistPendingAsync(ct);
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

        if (!item.Encrypt)
        {
            await using var plainFs = new FileStream(item.LocalFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (provider is IResumableCloudProvider resumablePlain)
            {
                return await resumablePlain.UploadResumableAsync(
                    item.TargetParentFolderId,
                    targetFileName,
                    plainFs,
                    plainFs.Length,
                    item.ExistingRemoteFileId,
                    item.ResumableSessionUri,
                    OnResumableSessionUpdated,
                    null,
                    progress,
                    ct);
            }

            return isUpdate
                ? await provider.UpdateFileAsync(item.ExistingRemoteFileId!, targetFileName, plainFs, plainFs.Length, null, progress, ct)
                : await provider.UploadAsync(item.TargetParentFolderId, targetFileName, plainFs, plainFs.Length, null, progress, ct);
        }

        if (masterKey is null)
            throw new InvalidOperationException("Cannot upload encrypted file while vault is locked.");

        byte[]? existingSalt = !string.IsNullOrEmpty(item.ResumableFileSaltBase64)
            ? Convert.FromBase64String(item.ResumableFileSaltBase64)
            : null;

        // Stream deterministic SHA-256-verified encrypted chunks directly without a temporary staging file
        await using var src = new FileStream(item.LocalFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        long plaintextLength = src.Length;
        await using var encStream = _crypto.CreateDeterministicEncryptingReadStream(src, masterKey, plaintextLength, existingSalt, out var header);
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

        if (provider is IResumableCloudProvider resumableEnc)
        {
            return await resumableEnc.UploadResumableAsync(
                item.TargetParentFolderId,
                encFileName,
                encStream,
                encryptedLength,
                item.ExistingRemoteFileId,
                item.ResumableSessionUri,
                OnResumableSessionUpdated,
                appProps,
                progress,
                ct);
        }

        return isUpdate
            ? await provider.UpdateFileAsync(item.ExistingRemoteFileId!, encFileName, encStream, encryptedLength, appProps, progress, ct)
            : await provider.UploadAsync(item.TargetParentFolderId, encFileName, encStream, encryptedLength, appProps, progress, ct);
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
}
