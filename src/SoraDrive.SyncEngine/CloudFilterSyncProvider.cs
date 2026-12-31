using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.CloudFilters;

namespace SoraDrive.SyncEngine;

/// <summary>
/// Connects to a registered Cloud Filter Sync Root and services kernel callbacks
/// (FETCH_DATA, FETCH_PLACEHOLDERS, CANCEL_FETCH_DATA, NOTIFY_DELETE, NOTIFY_RENAME).
/// </summary>
public sealed class CloudFilterSyncProvider : IDisposable
{
    // Bounded backpressure for concurrent CFAPI data transfers so heavy
    // parallel random reads (games / IDEs / NLEs) stay fast without
    // threadpool starvation.
    private const int MaxConcurrentTransfers = 8;
    // Fetch timeout guard: stalled network fetches must never wedge kernel
    // callbacks indefinitely; on timeout we report a proper CFAPI failure status.
    private const int FetchTimeoutMs = 30_000;
    private const int MaxFetchRetries = 2;

    private readonly string _syncRootPath;
    private readonly ICloudProvider _cloudProvider;
    private readonly VirtualReadPipeline _readPipeline;
    private readonly PlaceholderManager _placeholderManager;
    private readonly Func<byte[]?> _getMasterKey;
    private readonly Func<bool> _isPaused;
    private readonly Func<string, IReadOnlyList<CloudItem>?>? _tryGetCachedFolder;
    private readonly StorageMetricsCollector? _metrics;
    // Limits concurrent in-flight CF_OPERATION_TYPE_TRANSFER_DATA transfers.
    private SemaphoreSlim _transferSemaphore = new(MaxConcurrentTransfers, MaxConcurrentTransfers);
    private int _transferSemaphoreDisposed;
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _activeFetches = new();
    private readonly ConcurrentDictionary<string, byte> _suppressedDeletes = new(StringComparer.OrdinalIgnoreCase);

    public void SuppressRemoteDelete(string fileId)
        => _suppressedDeletes[fileId] = 0;

    // Keep delegate references rooted so GC never collects native callback thunks
    private readonly List<CF_CALLBACK> _pinnedDelegates = [];
    private CF_CONNECTION_KEY _connectionKey;
    private bool _connected;

    // TEMP-DIAGNOSTIC (Phase 3 QA): callback observability for rename/delete/close.
    private int _renameCallbackCount;
    private int _deleteCallbackCount;
    private int _closeCompletionCallbackCount;
    private int _lastRenameIdentityLength = -1;
    private int _lastDeleteIdentityLength = -1;
    public int RenameCallbackCount => Volatile.Read(ref _renameCallbackCount);
    public int DeleteCallbackCount => Volatile.Read(ref _deleteCallbackCount);
    public int CloseCompletionCallbackCount => Volatile.Read(ref _closeCompletionCallbackCount);
    public int LastRenameIdentityLength => Volatile.Read(ref _lastRenameIdentityLength);
    public int LastDeleteIdentityLength => Volatile.Read(ref _lastDeleteIdentityLength);

    public event Action<string>? FileAccessed;
    public event Action<string, FileIdentity>? FileCloseCompleted;
    public event Action<string>? ErrorOccurred;
    public event Action<string>? ReauthRequired;
    public event Action<int, long>? PlaceholdersPopulated;
    public event Action<string, string, long, long>? HydrationTrace;

    private static readonly string[] BackgroundIndexerExecutables =
    [
        "SearchProtocolHost.exe",
        "SearchIndexer.exe",
        "SearchFilterHost.exe",
        "dllhost.exe",
        "prevhost.exe"
    ];

    public CloudFilterSyncProvider(
        string syncRootPath,
        ICloudProvider cloudProvider,
        VirtualReadPipeline readPipeline,
        PlaceholderManager placeholderManager,
        Func<byte[]?> getMasterKey,
        Func<bool>? isPaused = null,
        Func<string, IReadOnlyList<CloudItem>?>? tryGetCachedFolder = null,
        StorageMetricsCollector? metrics = null)
    {
        _syncRootPath = syncRootPath;
        _cloudProvider = cloudProvider;
        _readPipeline = readPipeline;
        _placeholderManager = placeholderManager;
        _getMasterKey = getMasterKey;
        _isPaused = isPaused ?? (() => false);
        _tryGetCachedFolder = tryGetCachedFolder;
        _metrics = metrics;
    }

    /// <summary>
    /// Combines CF_CALLBACK_INFO.VolumeDosName (e.g. "C:") and NormalizedPath
    /// (e.g. "\Users\HP\SoraDrive\Google Drive\Movies") into a full Windows path.
    /// </summary>
    public static string ResolveLocalPath(string volumeDosName, string normalizedPath)
    {
        string trimmedVol = volumeDosName.TrimEnd('\\');
        string cleanNorm = normalizedPath.StartsWith('\\') ? normalizedPath : "\\" + normalizedPath;
        return trimmedVol + cleanNorm;
    }

    public unsafe void Connect()
    {
        if (_connected) return;

        // Support Dispose() -> Connect() on the same instance (mount/unmount
        // lifecycle): recreate the transfer semaphore disposed by Dispose()
        // and drop any stale cancelled fetch entries from the prior connection.
        if (Volatile.Read(ref _transferSemaphoreDisposed) == 1)
        {
            _transferSemaphore = new SemaphoreSlim(MaxConcurrentTransfers, MaxConcurrentTransfers);
            Volatile.Write(ref _transferSemaphoreDisposed, 0);
            _activeFetches.Clear();
        }

        CF_CALLBACK fetchDataCb = OnFetchData;
        CF_CALLBACK cancelFetchCb = OnCancelFetchData;
        CF_CALLBACK fetchPlaceholdersCb = OnFetchPlaceholders;
        CF_CALLBACK notifyDeleteCb = OnNotifyDelete;
        CF_CALLBACK notifyRenameCb = OnNotifyRename;
        CF_CALLBACK notifyCloseCb = OnNotifyFileCloseCompletion;

        _pinnedDelegates.AddRange([fetchDataCb, cancelFetchCb, fetchPlaceholdersCb, notifyDeleteCb, notifyRenameCb, notifyCloseCb]);

        var table = new CF_CALLBACK_REGISTRATION[]
        {
            new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_DATA, Callback = fetchDataCb },
            new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_CANCEL_FETCH_DATA, Callback = cancelFetchCb },
            new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_PLACEHOLDERS, Callback = fetchPlaceholdersCb },
            new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_DELETE, Callback = notifyDeleteCb },
            new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_RENAME, Callback = notifyRenameCb },
            new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_FILE_CLOSE_COMPLETION, Callback = notifyCloseCb },
            new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NONE, Callback = null }
        };

        var hr = PInvoke.CfConnectSyncRoot(
            _syncRootPath,
            table,
            null,
            CF_CONNECT_FLAGS.CF_CONNECT_FLAG_REQUIRE_FULL_FILE_PATH,
            out _connectionKey);
        hr.ThrowOnFailure();

        _connected = true;
    }

    private unsafe void OnFetchData(CF_CALLBACK_INFO* callbackInfo, CF_CALLBACK_PARAMETERS* callbackParameters)
    {
        var infoCopy = *callbackInfo;
        var fetchParams = callbackParameters->Anonymous.FetchData;
        long reqOffset = fetchParams.RequiredFileOffset;
        long reqLength = fetchParams.RequiredLength;

        if (_isPaused())
        {
            CompleteTransferFailure(infoCopy, reqOffset, reqLength);
            return;
        }

        var idBytes = new ReadOnlySpan<byte>(infoCopy.FileIdentity, (int)infoCopy.FileIdentityLength);
        FileIdentity? identity = FileIdentity.FromBytes(idBytes);
        if (identity is null)
        {
            CompleteTransferFailure(infoCopy, reqOffset, reqLength);
            return;
        }

        string filePath = ResolveLocalPath(infoCopy.VolumeDosName.ToString(), infoCopy.NormalizedPath.ToString());
        string callerProcess = TryGetCallerProcessName(infoCopy.ProcessInfo);

        // Prevent Windows Search Indexer from bulk-hydrating unpinned cloud files in the background
        if (IsBackgroundIndexerSweep(callerProcess, reqLength))
        {
            CompleteTransferFailure(infoCopy, reqOffset, reqLength);
            return;
        }

        FileAccessed?.Invoke(filePath);
        HydrationTrace?.Invoke(callerProcess, filePath, reqOffset, reqLength);

        long requestKey = infoCopy.RequestKey;

        // Per-RequestKey cancellation coalescing: cancel any in-flight fetch for
        // the same RequestKey before starting a new one, then release its CTS.
        if (_activeFetches.TryRemove(requestKey, out var previousCts))
        {
            previousCts.Cancel();
            previousCts.Dispose();
        }

        var cts = new CancellationTokenSource();
        _activeFetches[requestKey] = cts;

        _ = Task.Run(() => HandleFetchDataAsync(infoCopy, identity, filePath, reqOffset, reqLength, requestKey, cts));
    }

    private async Task HandleFetchDataAsync(
        CF_CALLBACK_INFO infoCopy,
        FileIdentity identity,
        string filePath,
        long reqOffset,
        long reqLength,
        long requestKey,
        CancellationTokenSource cts)
    {
        long cursor = reqOffset;
        long remaining = reqLength;
        var stopwatch = Stopwatch.StartNew();

        try
        {
            // Timeout guard: link a hard fetch timeout with the fetch CTS so a
            // stalled network fetch can never wedge the kernel callback forever.
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(FetchTimeoutMs));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, timeoutCts.Token);

            const int chunkStep = 4 * 1024 * 1024;
            long progressTotal = Math.Max(1L, reqLength);
            PInvoke.CfReportProviderProgress(infoCopy.ConnectionKey, infoCopy.TransferKey, progressTotal, 0);

            if (_metrics is not null)
                _metrics.IncrementActiveTransfers();

            while (remaining > 0 && !linkedCts.Token.IsCancellationRequested)
            {
                int toRead = (int)Math.Min(chunkStep, remaining);
                byte[]? masterKey = _getMasterKey();

                // Backpressure: bound concurrent CFAPI data transfers.
                // Capture the semaphore instance so a concurrent Dispose()/re-Connect()
                // swapping the field cannot make this fetch release the wrong semaphore.
                var transferSemaphore = _transferSemaphore;
                await transferSemaphore.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                try
                {
                    _readPipeline.TriggerPrefetch(
                        _cloudProvider,
                        identity,
                        cursor + toRead,
                        chunkStep,
                        masterKey,
                        linkedCts.Token);

                    byte[] data = await ReadWithRetriesAsync(
                        _cloudProvider, identity, cursor, toRead, masterKey, linkedCts.Token);

                    if (data.Length == 0)
                        break;

                    TransferChunk(infoCopy, cursor, data);
                    HydrationTrace?.Invoke("TransferChunk", filePath, cursor, data.Length);
                    cursor += data.Length;
                    remaining -= data.Length;

                    long completedProgress = Math.Min(progressTotal, cursor - reqOffset);
                    PInvoke.CfReportProviderProgress(infoCopy.ConnectionKey, infoCopy.TransferKey, progressTotal, completedProgress);
                }
                finally
                {
                    try { transferSemaphore.Release(); }
                    catch (SemaphoreFullException) { /* released after a reconnect swap */ }
                    catch (ObjectDisposedException) { /* semaphore disposed mid-fetch */ }
                }
            }

            if (remaining > 0 && !linkedCts.Token.IsCancellationRequested)
            {
                CompleteTransferFailure(infoCopy, cursor, remaining);
            }
        }
        catch (OperationCanceledException)
        {
            // Fetch was cancelled (kernel CANCEL_FETCH_DATA) or timed out:
            // report a proper CFAPI failure status for the outstanding range.
            if (remaining > 0)
                CompleteTransferFailure(infoCopy, cursor, remaining);
        }
        catch (CloudReauthRequiredException ex)
        {
            ReauthRequired?.Invoke(ex.Message);
            ErrorOccurred?.Invoke($"Hydration failed for {filePath}: {ex.Message}");
            if (remaining > 0)
                CompleteTransferFailure(infoCopy, cursor, remaining);
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"Hydration failed for {filePath}: {ex.Message}");
            if (remaining > 0)
                CompleteTransferFailure(infoCopy, cursor, remaining);
        }
        finally
        {
            stopwatch.Stop();

            // Telemetry: record bytes downloaded through CFAPI and the read
            // latency sample, plus track active hydration count.
            if (_metrics is not null)
            {
                long transferred = Math.Max(0, reqLength - remaining);
                if (transferred > 0)
                    _metrics.RecordCloudDownload(transferred);
                _metrics.RecordReadLatency(stopwatch.Elapsed.TotalMilliseconds);
                _metrics.DecrementActiveTransfers();
            }

            // Release only THIS fetch's CTS entry for RequestKey (never clobber a newer coalesced fetch).
            ((ICollection<KeyValuePair<long, CancellationTokenSource>>)_activeFetches)
                .Remove(new KeyValuePair<long, CancellationTokenSource>(requestKey, cts));
            cts.Dispose();
        }
    }

    private async Task<byte[]> ReadWithRetriesAsync(
        ICloudProvider provider,
        FileIdentity identity,
        long offset,
        int length,
        byte[]? masterKey,
        CancellationToken ct)
    {
        int retries = 0;
        for (;;)
        {
            try
            {
                return await _readPipeline.ReadPlaintextRangeAsync(
                    provider, identity, offset, length, masterKey, ct: ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (retries < MaxFetchRetries && IsTransient(ex))
            {
                retries++;
                // Brief backoff before retrying a transient network fetch so a
                // momentary blip doesn't fail the whole hydration.
                await Task.Delay(TimeSpan.FromMilliseconds(100 * retries), ct).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTransient(Exception ex)
    {
        // OperationCanceledException is deliberately excluded: a fetch cancelled
        // by the kernel (CANCEL_FETCH_DATA) or a timeout must fail fast, not retry.
        return ex is IOException
            || ex is System.Net.Http.HttpRequestException
            || ex is System.Net.Sockets.SocketException;
    }

    private unsafe void OnCancelFetchData(CF_CALLBACK_INFO* callbackInfo, CF_CALLBACK_PARAMETERS* callbackParameters)
        => CancelFetchRequest(callbackInfo->RequestKey);

    /// <summary>
    /// Cancels an in-flight fetch identified by its CFAPI <paramref name="requestKey"/>.
    /// Called by the kernel <c>CANCEL_FETCH_DATA</c> callback and safe to invoke directly.
    /// </summary>
    public bool CancelFetchRequest(long requestKey)
    {
        if (_activeFetches.TryRemove(requestKey, out var cts))
        {
            cts.Cancel();
            // The CTS is disposed by the owning fetch task's finally block once
            // it observes the cancellation, avoiding a use-after-dispose race.
            return true;
        }
        return false;
    }

    private unsafe void OnFetchPlaceholders(CF_CALLBACK_INFO* callbackInfo, CF_CALLBACK_PARAMETERS* callbackParameters)
    {
        var infoCopy = *callbackInfo;
        var idBytes = new ReadOnlySpan<byte>(infoCopy.FileIdentity, (int)infoCopy.FileIdentityLength);
        FileIdentity? identity = FileIdentity.FromBytes(idBytes);
        string folderId = identity?.FileId ?? "root";
        string folderPath = ResolveLocalPath(infoCopy.VolumeDosName.ToString(), infoCopy.NormalizedPath.ToString());

        _ = Task.Run(() => HandleFetchPlaceholdersAsync(infoCopy, folderId, folderPath));
    }

    private async Task HandleFetchPlaceholdersAsync(CF_CALLBACK_INFO infoCopy, string folderId, string folderPath)
    {
        try
        {
            var items = _tryGetCachedFolder?.Invoke(folderId)
                        ?? await _cloudProvider.ListFolderAsync(folderId);
            int created = _placeholderManager.CreatePlaceholders(
                folderPath,
                _cloudProvider.ProviderId,
                _cloudProvider.AccountId,
                items,
                _getMasterKey());

            if (created > 0)
            {
                long saved = items.Where(i => !i.IsFolder).Sum(i => i.PlaintextSize ?? i.Size);
                PlaceholdersPopulated?.Invoke(created, saved);
            }

            CompleteTransferPlaceholders(infoCopy, success: true);
        }
        catch (CloudReauthRequiredException ex)
        {
            ReauthRequired?.Invoke(ex.Message);
            ErrorOccurred?.Invoke($"Placeholder listing failed: {ex.Message}");
            CompleteTransferPlaceholders(infoCopy, success: false);
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"Placeholder listing failed: {ex.Message}");
            CompleteTransferPlaceholders(infoCopy, success: false);
        }
    }

    private unsafe void OnNotifyDelete(CF_CALLBACK_INFO* callbackInfo, CF_CALLBACK_PARAMETERS* callbackParameters)
    {
        Interlocked.Increment(ref _deleteCallbackCount);
        Volatile.Write(ref _lastDeleteIdentityLength, (int)callbackInfo->FileIdentityLength);
        var idBytes = new ReadOnlySpan<byte>(callbackInfo->FileIdentity, (int)callbackInfo->FileIdentityLength);
        FileIdentity? identity = FileIdentity.FromBytes(idBytes);
        if (identity is null) return;

        var infoCopy = *callbackInfo;
        _ = Task.Run(() => HandleNotifyDeleteAsync(infoCopy, identity.FileId));
    }

    private async Task HandleNotifyDeleteAsync(CF_CALLBACK_INFO infoCopy, string fileId)
    {
        if (_suppressedDeletes.TryRemove(fileId, out _))
        {
            AckDelete(infoCopy, success: true);
            return;
        }

        try
        {
            await _cloudProvider.DeleteAsync(fileId);
            AckDelete(infoCopy, success: true);
        }
        catch (CloudReauthRequiredException ex)
        {
            ReauthRequired?.Invoke(ex.Message);
            ErrorOccurred?.Invoke($"Remote delete failed: {ex.Message}");
            AckDelete(infoCopy, success: false);
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"Remote delete failed: {ex.Message}");
            AckDelete(infoCopy, success: false);
        }
    }

    private unsafe void OnNotifyRename(CF_CALLBACK_INFO* callbackInfo, CF_CALLBACK_PARAMETERS* callbackParameters)
    {
        Interlocked.Increment(ref _renameCallbackCount);
        Volatile.Write(ref _lastRenameIdentityLength, (int)callbackInfo->FileIdentityLength);
        var idBytes = new ReadOnlySpan<byte>(callbackInfo->FileIdentity, (int)callbackInfo->FileIdentityLength);
        FileIdentity? identity = FileIdentity.FromBytes(idBytes);
        if (identity is null) return;

        var infoCopy = *callbackInfo;
        string targetPath = ResolveLocalPath(
            infoCopy.VolumeDosName.ToString(),
            callbackParameters->Anonymous.Rename.TargetPath.ToString());

        _ = Task.Run(() => HandleNotifyRenameAsync(infoCopy, identity, targetPath));
    }

    private async Task HandleNotifyRenameAsync(CF_CALLBACK_INFO infoCopy, FileIdentity identity, string targetFullPath)
    {
        try
        {
            string? targetDir = Path.GetDirectoryName(targetFullPath);
            string newPlainName = Path.GetFileName(targetFullPath);

            string? newParentId = null;
            if (!string.IsNullOrEmpty(targetDir))
            {
                if (string.Equals(Path.GetFullPath(targetDir).TrimEnd('\\'), Path.GetFullPath(_syncRootPath).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    newParentId = "root";
                }
                else
                {
                    var parentIdentity = _placeholderManager.TryReadFileIdentity(targetDir);
                    newParentId = parentIdentity?.FileId;
                }
            }

            string remoteName = identity.IsEncrypted && _getMasterKey() is { } key
                ? new Crypto.SeekableAesGcmCrypto().EncryptName(newPlainName, key)
                : newPlainName;

            await _cloudProvider.MoveOrRenameAsync(identity.FileId, newParentId, remoteName);
            AckRename(infoCopy, success: true);
        }
        catch (CloudReauthRequiredException ex)
        {
            ReauthRequired?.Invoke(ex.Message);
            ErrorOccurred?.Invoke($"Remote rename/move failed: {ex.Message}");
            AckRename(infoCopy, success: false);
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"Remote rename/move failed: {ex.Message}");
            AckRename(infoCopy, success: false);
        }
    }

    private unsafe void OnNotifyFileCloseCompletion(CF_CALLBACK_INFO* callbackInfo, CF_CALLBACK_PARAMETERS* callbackParameters)
    {
        Interlocked.Increment(ref _closeCompletionCallbackCount);

        if (callbackInfo->FileIdentityLength == 0)
            return;

        // Ignore close-after-delete; NOTIFY_DELETE owns remote deletion.
        var flags = callbackParameters->Anonymous.CloseCompletion.Flags;
        if ((flags & CF_CALLBACK_CLOSE_COMPLETION_FLAGS.CF_CALLBACK_CLOSE_COMPLETION_FLAG_DELETED) != 0)
            return;

        byte[] idBytes = new byte[callbackInfo->FileIdentityLength];
        Marshal.Copy((IntPtr)callbackInfo->FileIdentity, idBytes, 0, idBytes.Length);
        var identity = FileIdentity.FromBytes(idBytes);
        if (identity is null)
            return;

        string filePath = ResolveLocalPath(callbackInfo->VolumeDosName.ToString(), callbackInfo->NormalizedPath.ToString());

        // Fire-and-forget notification callback: dispatch asynchronously so cldflt.sys is never blocked.
        _ = Task.Run(() => FileCloseCompleted?.Invoke(filePath, identity));
    }

    private static unsafe CF_OPERATION_INFO CreateOperationInfo(in CF_CALLBACK_INFO info, CF_OPERATION_TYPE type)
        => new()
        {
            StructSize = (uint)Marshal.SizeOf<CF_OPERATION_INFO>(),
            Type = type,
            ConnectionKey = info.ConnectionKey,
            TransferKey = info.TransferKey,
            RequestKey = info.RequestKey
        };

    private static uint OpParamSize<T>(in T _) where T : unmanaged
        => (uint)(Marshal.OffsetOf<CF_OPERATION_PARAMETERS>(nameof(CF_OPERATION_PARAMETERS.Anonymous)) + Marshal.SizeOf<T>());

    private unsafe void CompleteTransferPlaceholders(CF_CALLBACK_INFO infoCopy, bool success)
    {
        var opInfo = CreateOperationInfo(in infoCopy, CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_PLACEHOLDERS);

        var opParams = new CF_OPERATION_PARAMETERS();
        opParams.Anonymous.TransferPlaceholders.CompletionStatus = new NTSTATUS(success ? 0 : unchecked((int)0xC0000001));
        opParams.Anonymous.TransferPlaceholders.Flags =
            CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAGS.CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_DISABLE_ON_DEMAND_POPULATION;
        opParams.ParamSize = OpParamSize(opParams.Anonymous.TransferPlaceholders);

        var hr = PInvoke.CfExecute(in opInfo, ref opParams);
        if (hr.Failed)
            ErrorOccurred?.Invoke($"CfExecute(TRANSFER_PLACEHOLDERS) failed: 0x{hr.Value:X8}");
    }

    private unsafe void TransferChunk(CF_CALLBACK_INFO info, long offset, byte[] data)
    {
        fixed (byte* pData = data)
        {
            var opInfo = CreateOperationInfo(in info, CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA);

            var opParams = new CF_OPERATION_PARAMETERS();
            opParams.Anonymous.TransferData.CompletionStatus = new NTSTATUS(0);
            opParams.Anonymous.TransferData.Buffer = pData;
            opParams.Anonymous.TransferData.Offset = offset;
            opParams.Anonymous.TransferData.Length = data.Length;
            opParams.ParamSize = OpParamSize(opParams.Anonymous.TransferData);

            var hr = PInvoke.CfExecute(in opInfo, ref opParams);
            if (hr.Failed)
                ErrorOccurred?.Invoke($"CfExecute(TRANSFER_DATA) failed: 0x{hr.Value:X8}");
        }
    }

    private unsafe void CompleteTransferFailure(CF_CALLBACK_INFO info, long offset, long length)
    {
        var opInfo = CreateOperationInfo(in info, CF_OPERATION_TYPE.CF_OPERATION_TYPE_TRANSFER_DATA);

        var opParams = new CF_OPERATION_PARAMETERS();
        opParams.Anonymous.TransferData.CompletionStatus = new NTSTATUS(unchecked((int)0xC0000001));
        opParams.Anonymous.TransferData.Offset = offset;
        opParams.Anonymous.TransferData.Length = length;
        opParams.ParamSize = OpParamSize(opParams.Anonymous.TransferData);

        var hr = PInvoke.CfExecute(in opInfo, ref opParams);
        if (hr.Failed)
            ErrorOccurred?.Invoke($"CfExecute(TRANSFER_DATA error ack) failed: 0x{hr.Value:X8}");
    }

    private unsafe void AckDelete(CF_CALLBACK_INFO info, bool success)
    {
        var opInfo = CreateOperationInfo(in info, CF_OPERATION_TYPE.CF_OPERATION_TYPE_ACK_DELETE);

        var opParams = new CF_OPERATION_PARAMETERS();
        opParams.Anonymous.AckDelete.CompletionStatus = new NTSTATUS(success ? 0 : unchecked((int)0xC0000022));
        opParams.ParamSize = OpParamSize(opParams.Anonymous.AckDelete);

        var hr = PInvoke.CfExecute(in opInfo, ref opParams);
        if (hr.Failed)
            ErrorOccurred?.Invoke($"CfExecute(ACK_DELETE) failed: 0x{hr.Value:X8}");
    }

    private unsafe void AckRename(CF_CALLBACK_INFO info, bool success)
    {
        var opInfo = CreateOperationInfo(in info, CF_OPERATION_TYPE.CF_OPERATION_TYPE_ACK_RENAME);

        var opParams = new CF_OPERATION_PARAMETERS();
        opParams.Anonymous.AckRename.CompletionStatus = new NTSTATUS(success ? 0 : unchecked((int)0xC0000022));
        opParams.ParamSize = OpParamSize(opParams.Anonymous.AckRename);

        var hr = PInvoke.CfExecute(in opInfo, ref opParams);
        if (hr.Failed)
            ErrorOccurred?.Invoke($"CfExecute(ACK_RENAME) failed: 0x{hr.Value:X8}");
    }

    private static unsafe string TryGetCallerProcessName(CF_PROCESS_INFO* processInfo)
    {
        if (processInfo is null || processInfo->ImagePath.Value is null)
            return "unknown";
        string imagePath = processInfo->ImagePath.ToString();
        return string.IsNullOrEmpty(imagePath) ? "unknown" : Path.GetFileName(imagePath);
    }

    public static bool IsBackgroundIndexerSweep(string? callerProcessName, long requestedLength)
    {
        if (string.IsNullOrEmpty(callerProcessName)) return false;
        return requestedLength > 4L * 1024 * 1024 &&
               Array.Exists(BackgroundIndexerExecutables, exe => exe.Equals(callerProcessName, StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose()
    {
        foreach (var cts in _activeFetches.Values)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { /* already disposed by its fetch task */ }
        }

        if (_connected)
        {
            PInvoke.CfDisconnectSyncRoot(_connectionKey);
            _connected = false;
        }

        if (Interlocked.Exchange(ref _transferSemaphoreDisposed, 1) == 0)
            _transferSemaphore.Dispose();
    }
}
