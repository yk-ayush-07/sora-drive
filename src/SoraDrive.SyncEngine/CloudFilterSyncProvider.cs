using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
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
    private readonly string _syncRootPath;
    private readonly ICloudProvider _cloudProvider;
    private readonly VirtualReadPipeline _readPipeline;
    private readonly PlaceholderManager _placeholderManager;
    private readonly Func<byte[]?> _getMasterKey;
    private readonly Func<bool> _isPaused;
    private readonly Func<string, IReadOnlyList<CloudItem>?>? _tryGetCachedFolder;
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _activeFetches = new();
    private readonly ConcurrentDictionary<string, byte> _suppressedDeletes = new(StringComparer.OrdinalIgnoreCase);

    public void SuppressRemoteDelete(string fileId)
        => _suppressedDeletes[fileId] = 0;

    // Keep delegate references rooted so GC never collects native callback thunks
    private readonly List<CF_CALLBACK> _pinnedDelegates = [];
    private CF_CONNECTION_KEY _connectionKey;
    private bool _connected;

    public event Action<string>? FileAccessed;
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
        Func<string, IReadOnlyList<CloudItem>?>? tryGetCachedFolder = null)
    {
        _syncRootPath = syncRootPath;
        _cloudProvider = cloudProvider;
        _readPipeline = readPipeline;
        _placeholderManager = placeholderManager;
        _getMasterKey = getMasterKey;
        _isPaused = isPaused ?? (() => false);
        _tryGetCachedFolder = tryGetCachedFolder;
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

        CF_CALLBACK fetchDataCb = OnFetchData;
        CF_CALLBACK cancelFetchCb = OnCancelFetchData;
        CF_CALLBACK fetchPlaceholdersCb = OnFetchPlaceholders;
        CF_CALLBACK notifyDeleteCb = OnNotifyDelete;
        CF_CALLBACK notifyRenameCb = OnNotifyRename;

        _pinnedDelegates.AddRange([fetchDataCb, cancelFetchCb, fetchPlaceholdersCb, notifyDeleteCb, notifyRenameCb]);

        var table = new CF_CALLBACK_REGISTRATION[]
        {
            new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_DATA, Callback = fetchDataCb },
            new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_CANCEL_FETCH_DATA, Callback = cancelFetchCb },
            new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_FETCH_PLACEHOLDERS, Callback = fetchPlaceholdersCb },
            new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_DELETE, Callback = notifyDeleteCb },
            new() { Type = CF_CALLBACK_TYPE.CF_CALLBACK_TYPE_NOTIFY_RENAME, Callback = notifyRenameCb },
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

        try
        {
            const int chunkStep = 4 * 1024 * 1024;
            long progressTotal = Math.Max(1L, reqLength);
            PInvoke.CfReportProviderProgress(infoCopy.ConnectionKey, infoCopy.TransferKey, progressTotal, 0);

            while (remaining > 0 && !cts.Token.IsCancellationRequested)
            {
                int toRead = (int)Math.Min(chunkStep, remaining);
                byte[]? masterKey = _getMasterKey();
                _readPipeline.TriggerPrefetch(
                    _cloudProvider,
                    identity,
                    cursor + toRead,
                    chunkStep,
                    masterKey,
                    cts.Token);

                byte[] data = await _readPipeline.ReadPlaintextRangeAsync(
                    _cloudProvider,
                    identity,
                    cursor,
                    toRead,
                    masterKey,
                    cts.Token);

                if (data.Length == 0)
                    break;

                TransferChunk(infoCopy, cursor, data);
                HydrationTrace?.Invoke("TransferChunk", filePath, cursor, data.Length);
                cursor += data.Length;
                remaining -= data.Length;

                long completedProgress = Math.Min(progressTotal, cursor - reqOffset);
                PInvoke.CfReportProviderProgress(infoCopy.ConnectionKey, infoCopy.TransferKey, progressTotal, completedProgress);
            }

            if (remaining > 0)
            {
                CompleteTransferFailure(infoCopy, cursor, remaining);
            }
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
            _activeFetches.TryRemove(requestKey, out _);
            cts.Dispose();
        }
    }

    private unsafe void OnCancelFetchData(CF_CALLBACK_INFO* callbackInfo, CF_CALLBACK_PARAMETERS* callbackParameters)
    {
        if (_activeFetches.TryRemove(callbackInfo->RequestKey, out var cts))
        {
            cts.Cancel();
        }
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
            cts.Cancel();

        if (_connected)
        {
            PInvoke.CfDisconnectSyncRoot(_connectionKey);
            _connected = false;
        }
    }
}
