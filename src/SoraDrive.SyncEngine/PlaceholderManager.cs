using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.CloudFilters;
using Windows.Win32.Storage.FileSystem;

namespace SoraDrive.SyncEngine;

/// <summary>
/// Creates and manages Windows Cloud Filter placeholder files/folders inside the Sync Root
/// (zero-byte creation, identity inspection, pinning/hydration, dehydration, and conversion).
/// </summary>
public sealed class PlaceholderManager
{
    private const uint FileReadAttributes = 0x0080;
    private const uint FileWriteAttributes = 0x0100;
    // FILE_ATTRIBUTE_RECALL_ON_OPEN / FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS: set by
    // the Cloud Filter on placeholders (System.IO.FileAttributes may not expose them).
    private const uint RecallOnOpen = 0x00040000;
    private const uint RecallOnDataAccess = 0x00400000;
    private static readonly char[] InvalidWinChars = Path.GetInvalidFileNameChars();
    private readonly ISeekableCrypto _crypto;
    // Paths pinned via HydrateFileAsync / UnpinFileAsync. CfApi exposes no direct
    // pin-state query, so we track pin state here so GetHydrationStatus can report it.
    private readonly ConcurrentDictionary<string, byte> _pinnedPaths = new(StringComparer.OrdinalIgnoreCase);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string lpFileName, out uint lpFileSizeHigh);

    // CfApi (cldapi.dll). CfSetPinState is not surfaced by the bundled CsWin32
    // bindings, so we P/Invoke it directly. Pin state values match cfapi.h:
    // CF_PIN_STATE_UNPINNED = 0, CF_PIN_STATE_PINNED = 2.
    [DllImport("cldapi.dll", SetLastError = true)]
    private static extern int CfSetPinState(
        SafeFileHandle hFile,
        uint pinState,
        uint flags,
        IntPtr overlapped);

    private const uint CfPinStateUnpinned = 0;
    private const uint CfPinStatePinned = 2;
    private const uint CfPinFlagsNone = 0;

    public PlaceholderManager(ISeekableCrypto crypto)
    {
        _crypto = crypto;
    }

    public unsafe int CreatePlaceholders(
        string localDirectoryPath,
        string providerId,
        string accountId,
        IReadOnlyList<CloudItem> remoteItems,
        byte[]? masterKey)
    {
        if (remoteItems.Count == 0) return 0;
        Directory.CreateDirectory(localDirectoryPath);

        var pending = new List<(CloudItem Item, string DisplayName, long DisplaySize)>(remoteItems.Count);
        var batchNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in remoteItems)
        {
            string baseName = SanitizeFileName(ResolveDisplayName(item, masterKey));
            if (string.IsNullOrWhiteSpace(baseName))
                continue;

            string displayName = EnsureUniqueBatchName(baseName, item.Id, batchNames);
            string targetPath = Path.Combine(localDirectoryPath, displayName);
            if (File.Exists(targetPath) || Directory.Exists(targetPath))
                continue;

            batchNames.Add(displayName);
            long displaySize = item.IsEncrypted && item.PlaintextSize.HasValue
                ? item.PlaintextSize.Value
                : item.Size;

            pending.Add((item, displayName, displaySize));
        }

        if (pending.Count == 0) return 0;

        int count = pending.Count;
        var entries = new CF_PLACEHOLDER_CREATE_INFO[count];
        var pinnedHandles = new List<GCHandle>(count * 2);

        try
        {
            for (int i = 0; i < count; i++)
            {
                var (item, displayName, displaySize) = pending[i];

                var identity = new FileIdentity
                {
                    ProviderId = providerId,
                    AccountId = accountId,
                    FileId = item.Id,
                    IsEncrypted = item.IsEncrypted || _crypto.IsEncryptedName(item.Name),
                    PlaintextSize = displaySize,
                    FileSaltBase64 = item.EncryptionSaltBase64,
                    Generation = item.Generation
                };

                byte[] idBytes = identity.ToBytes();
                var idHandle = GCHandle.Alloc(idBytes, GCHandleType.Pinned);
                var nameHandle = GCHandle.Alloc(displayName + '\0', GCHandleType.Pinned);
                pinnedHandles.Add(idHandle);
                pinnedHandles.Add(nameHandle);

                entries[i] = new CF_PLACEHOLDER_CREATE_INFO
                {
                    RelativeFileName = (char*)nameHandle.AddrOfPinnedObject(),
                    FileIdentity = (void*)idHandle.AddrOfPinnedObject(),
                    FileIdentityLength = (uint)idBytes.Length,
                    FsMetadata = new CF_FS_METADATA
                    {
                        FileSize = item.IsFolder ? 0 : displaySize,
                        BasicInfo = new FILE_BASIC_INFO
                        {
                            CreationTime = item.CreatedTime.ToFileTime(),
                            LastWriteTime = item.ModifiedTime.ToFileTime(),
                            LastAccessTime = item.ModifiedTime.ToFileTime(),
                            ChangeTime = item.ModifiedTime.ToFileTime(),
                            FileAttributes = (uint)(item.IsFolder
                                ? FileAttributes.Directory
                                : FileAttributes.Normal)
                        }
                    },
                    Flags = CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC
                };
            }

            uint processed = 0;
            fixed (char* pDir = localDirectoryPath)
            fixed (CF_PLACEHOLDER_CREATE_INFO* pEntries = entries)
            {
                var hr = PInvoke.CfCreatePlaceholders(
                    new PCWSTR(pDir),
                    pEntries,
                    (uint)count,
                    CF_CREATE_FLAGS.CF_CREATE_FLAG_NONE,
                    &processed);
                hr.ThrowOnFailure();
            }

            return (int)processed;
        }
        finally
        {
            foreach (var h in pinnedHandles)
                h.Free();
        }
    }

    public unsafe FileIdentity? TryReadFileIdentity(string localPath)
    {
        if (!File.Exists(localPath) && !Directory.Exists(localPath))
            return null;

        try
        {
            using var handle = OpenPathHandle(localPath, FileReadAttributes);
            if (handle.IsInvalid)
                return null;

            byte[] buffer = new byte[4096];
            uint returned = 0;
            fixed (byte* pBuf = buffer)
            {
                var rawHandle = new HANDLE(handle.DangerousGetHandle());
                var hr = PInvoke.CfGetPlaceholderInfo(
                    rawHandle,
                    CF_PLACEHOLDER_INFO_CLASS.CF_PLACEHOLDER_INFO_STANDARD,
                    pBuf,
                    (uint)buffer.Length,
                    &returned);

                if (hr.Failed)
                    return null;

                var info = (CF_PLACEHOLDER_STANDARD_INFO*)pBuf;
                if (info->FileIdentityLength == 0)
                    return null;

                int offset = (int)Marshal.OffsetOf<CF_PLACEHOLDER_STANDARD_INFO>(nameof(CF_PLACEHOLDER_STANDARD_INFO.FileIdentity));
                if (offset + info->FileIdentityLength > buffer.Length)
                    return null;

                return FileIdentity.FromBytes(buffer.AsSpan(offset, (int)info->FileIdentityLength));
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Returns true if the path is a Cloud Filter placeholder currently marked IN_SYNC.
    /// Windows clears IN_SYNC automatically when a hydrated placeholder is modified locally.
    /// </summary>
    public unsafe bool IsPlaceholderInSync(string localPath)
    {
        if (!File.Exists(localPath) && !Directory.Exists(localPath))
            return false;

        try
        {
            using var handle = OpenPathHandle(localPath, FileReadAttributes);
            if (handle.IsInvalid)
                return false;

            byte[] buffer = new byte[4096];
            uint returned = 0;
            fixed (byte* pBuf = buffer)
            {
                var rawHandle = new HANDLE(handle.DangerousGetHandle());
                var hr = PInvoke.CfGetPlaceholderInfo(
                    rawHandle,
                    CF_PLACEHOLDER_INFO_CLASS.CF_PLACEHOLDER_INFO_STANDARD,
                    pBuf,
                    (uint)buffer.Length,
                    &returned);

                if (hr.Failed)
                    return false;

                var info = (CF_PLACEHOLDER_STANDARD_INFO*)pBuf;
                return info->InSyncState == CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC;
            }
        }
        catch
        {
            return false;
        }
    }

    public unsafe void UpdatePlaceholderAndDehydrate(string localPath, FileIdentity identity, long plaintextSize)
    {
        if ((File.GetAttributes(localPath) & FileAttributes.ReparsePoint) == 0)
        {
            ConvertToPlaceholder(localPath, identity);
            DehydratePlaceholder(localPath);
            return;
        }

        using var handle = OpenPathHandle(localPath, FileReadAttributes | FileWriteAttributes);
        if (handle.IsInvalid)
            throw new IOException($"Cannot open placeholder '{localPath}' (Win32 {Marshal.GetLastWin32Error()}).");

        var fi = new FileInfo(localPath);
        var fsMeta = new CF_FS_METADATA
        {
            FileSize = plaintextSize,
            BasicInfo = new FILE_BASIC_INFO
            {
                CreationTime = fi.CreationTimeUtc.ToFileTime(),
                LastWriteTime = fi.LastWriteTimeUtc.ToFileTime(),
                LastAccessTime = fi.LastAccessTimeUtc.ToFileTime(),
                ChangeTime = fi.LastWriteTimeUtc.ToFileTime(),
                FileAttributes = (uint)FileAttributes.Normal
            }
        };

        byte[] idBytes = identity.ToBytes();
        long usn = 0;
        fixed (byte* pId = idBytes)
        {
            var hr = PInvoke.CfUpdatePlaceholder(
                new HANDLE(handle.DangerousGetHandle()),
                &fsMeta,
                pId,
                (uint)idBytes.Length,
                null,
                0,
                CF_UPDATE_FLAGS.CF_UPDATE_FLAG_MARK_IN_SYNC | CF_UPDATE_FLAGS.CF_UPDATE_FLAG_DEHYDRATE,
                &usn,
                null);
            hr.ThrowOnFailure();
        }
    }

    public unsafe void HydratePlaceholder(string localPath)
    {
        using var handle = OpenPathHandle(localPath, FileReadAttributes | FileWriteAttributes);
        if (handle.IsInvalid)
            throw new IOException($"Cannot open placeholder '{localPath}' (Win32 {Marshal.GetLastWin32Error()}).");

        var hr = PInvoke.CfHydratePlaceholder(
            handle,
            0,
            -1,
            CF_HYDRATE_FLAGS.CF_HYDRATE_FLAG_NONE,
            ref Unsafe.NullRef<NativeOverlapped>());
        hr.ThrowOnFailure();
    }

    public unsafe void DehydratePlaceholder(string localPath)
    {
        using var handle = OpenPathHandle(localPath, FileReadAttributes | FileWriteAttributes);
        if (handle.IsInvalid)
            throw new IOException($"Cannot open placeholder '{localPath}' (Win32 {Marshal.GetLastWin32Error()}).");

        var hr = PInvoke.CfDehydratePlaceholder(
            handle,
            0,
            -1,
            CF_DEHYDRATE_FLAGS.CF_DEHYDRATE_FLAG_NONE,
            ref Unsafe.NullRef<NativeOverlapped>());
        hr.ThrowOnFailure();
    }

    /// <summary>
    /// Safely creates placeholders for a large list of items by splitting them into
    /// batches (default 500) so a single CfCreatePlaceholders call never exceeds the
    /// CFAPI per-call entry limit. Already-existing entries are skipped by the
    /// underlying CreatePlaceholders, so re-running is idempotent.
    /// </summary>
    public Task<int> CreatePlaceholdersBatchAsync(
        string localDirectoryPath,
        string providerId,
        string accountId,
        IReadOnlyList<CloudItem> remoteItems,
        byte[]? masterKey = null,
        int batchSize = 500,
        CancellationToken ct = default)
    {
        if (batchSize <= 0) throw new ArgumentOutOfRangeException(nameof(batchSize), "batch size must be > 0");
        return Task.Run(() =>
        {
            int totalCreated = 0;
            for (int i = 0; i < remoteItems.Count; i += batchSize)
            {
                ct.ThrowIfCancellationRequested();
                int end = Math.Min(i + batchSize, remoteItems.Count);
                var chunk = new List<CloudItem>(end - i);
                for (int j = i; j < end; j++)
                    chunk.Add(remoteItems[j]);
                totalCreated += CreatePlaceholders(localDirectoryPath, providerId, accountId, chunk, masterKey);
            }
            return totalCreated;
        }, ct);
    }

    /// <summary>
    /// Hydrates a placeholder file and pins it (CF_PIN_STATE_PINNED) so Windows
    /// keeps the data resident. Safe to call on live placeholders.
    /// </summary>
    public async Task HydrateFileAsync(string localPath, CancellationToken ct = default)
    {
        if (!File.Exists(localPath))
            throw new FileNotFoundException($"Cannot hydrate missing file '{localPath}'.", localPath);

        // Hydration + pinning issues native CFAPI calls that may block on the network;
        // run them off the caller's thread so this stays genuinely async.
        await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            using var handle = OpenPathHandle(localPath, FileReadAttributes | FileWriteAttributes);
            if (handle.IsInvalid)
                throw new IOException($"Cannot open placeholder '{localPath}' (Win32 {Marshal.GetLastWin32Error()}).");

            // Hydrate the entire placeholder (offset 0, length -1 = whole file).
            var hydrateHr = PInvoke.CfHydratePlaceholder(
                handle,
                0,
                -1,
                CF_HYDRATE_FLAGS.CF_HYDRATE_FLAG_NONE,
                ref Unsafe.NullRef<NativeOverlapped>());
            hydrateHr.ThrowOnFailure();

            ct.ThrowIfCancellationRequested();

            // Pin so the cloud filter keeps the data resident instead of evicting it.
            int pinHr = CfSetPinState(handle, CfPinStatePinned, CfPinFlagsNone, IntPtr.Zero);
            Marshal.ThrowExceptionForHR(pinHr);

            _pinnedPaths[Path.GetFullPath(localPath)] = 0;
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Unpins a placeholder file (CF_PIN_STATE_UNPINNED), allowing the cloud filter
    /// to evict it under pressure.
    /// </summary>
    public Task UnpinFileAsync(string localPath, CancellationToken ct = default)
    {
        if (!File.Exists(localPath))
            throw new FileNotFoundException($"Cannot unpin missing file '{localPath}'.", localPath);

        using var handle = OpenPathHandle(localPath, FileReadAttributes | FileWriteAttributes);
        if (handle.IsInvalid)
            throw new IOException($"Cannot open placeholder '{localPath}' (Win32 {Marshal.GetLastWin32Error()}).");

        int hr = CfSetPinState(handle, CfPinStateUnpinned, CfPinFlagsNone, IntPtr.Zero);
        Marshal.ThrowExceptionForHR(hr);

        _pinnedPaths.TryRemove(Path.GetFullPath(localPath), out _);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Reports the hydration/pinning state of a path.
    /// </summary>
    /// <returns>(Exists, IsPlaceholder, IsPinned, IsFullyHydrated, FileSize, OnDiskSize)</returns>
    public unsafe (bool Exists, bool IsPlaceholder, bool IsPinned, bool IsFullyHydrated, long FileSize, long OnDiskSize)
        GetHydrationStatus(string localPath)
    {
        bool exists = File.Exists(localPath) || Directory.Exists(localPath);
        if (!exists)
            return (false, false, false, false, 0, 0);

        var attrs = File.GetAttributes(localPath);
        bool isDirectory = (attrs & FileAttributes.Directory) != 0;
        // Cloud Filter placeholders are not necessarily surfaced with ReparsePoint;
        // unhydrated placeholders are typically marked RecallOnDataAccess (or
        // RecallOnOpen). Treat any of those signals as a placeholder candidate and
        // let CfGetPlaceholderInfo below confirm it.
        bool isPlaceholder = (attrs & FileAttributes.ReparsePoint) != 0
            || ((uint)attrs & RecallOnDataAccess) != 0
            || ((uint)attrs & RecallOnOpen) != 0;

        long fileSize = 0;
        long onDiskSize = 0;
        bool isFullyHydrated = false;
        bool isPinned = false;

        string fullPath;
        try { fullPath = Path.GetFullPath(localPath); }
        catch { fullPath = localPath; }

        isPinned = _pinnedPaths.ContainsKey(fullPath);

        if (isPlaceholder && !isDirectory)
        {
            try
            {
                // CfGetPlaceholderInfo confirms the path is a genuine, readable
                // Cloud Filter placeholder (metadata only — no hydration triggered).
                using var h = OpenPathHandle(localPath, FileReadAttributes);
                if (!h.IsInvalid)
                {
                    byte[] buffer = new byte[4096];
                    uint returned = 0;
                    fixed (byte* pBuf = buffer)
                    {
                        var infoHr = PInvoke.CfGetPlaceholderInfo(
                            new HANDLE(h.DangerousGetHandle()),
                            CF_PLACEHOLDER_INFO_CLASS.CF_PLACEHOLDER_INFO_STANDARD,
                            pBuf,
                            (uint)buffer.Length,
                            &returned);
                        if (infoHr.Value == unchecked((int)0x80070179)) // ERROR_NOT_A_CLOUD_FILE
                            isPlaceholder = false;
                    }
                }
            }
            catch
            {
                // Best-effort; attribute signal remains authoritative (e.g. when the
                // sync root is temporarily disconnected and cldflt.sys returns 0x801F0005).
            }
        }

        // FileSize = virtual size reported by the file system (full size for placeholders).
        try { fileSize = new FileInfo(localPath).Length; } catch { }

        // Win32 compressed / allocated size on disk (0 for dehydrated placeholders).
        uint high = 0;
        uint compressed = GetCompressedFileSizeW(localPath, out high);
        long allocatedSize = compressed == uint.MaxValue && Marshal.GetLastWin32Error() != 0
            ? 0L
            : ((long)high << 32) | compressed;

        if (!isPlaceholder)
        {
            // Regular (non-placeholder) file is fully present on disk.
            isFullyHydrated = true;
            onDiskSize = allocatedSize;
        }
        else
        {
            onDiskSize = allocatedSize;
            // A placeholder whose Offline/Recall flags are clear AND that actually has
            // non-zero on-disk allocation (not a 0-byte sparse/dehydrated placeholder)
            // is fully hydrated locally.
            bool hasRecallFlag = ((uint)attrs & RecallOnDataAccess) != 0
                || ((uint)attrs & RecallOnOpen) != 0;
            if ((attrs & FileAttributes.Offline) == 0 && !hasRecallFlag && fileSize > 0 && allocatedSize > 0)
                isFullyHydrated = true;
        }

        return (exists, isPlaceholder, isPinned, isFullyHydrated, fileSize, onDiskSize);
    }

    /// <summary>
    /// Walks the folder tree under <paramref name="rootPath"/> but never descends into
    /// unpopulated <see cref="FileAttributes.Offline"/> placeholder directories, so
    /// walking never triggers unwanted Cloud Filter hydration.
    /// </summary>
    public IEnumerable<string> WalkPopulatedFoldersSafe(string rootPath)
    {
        if (!Directory.Exists(rootPath)) yield break;

        var pending = new Stack<string>();
        pending.Push(rootPath);

        while (pending.Count > 0)
        {
            string current;
            try { current = pending.Pop(); }
            catch { break; }

            yield return current;

            try
            {
                foreach (string sub in Directory.EnumerateDirectories(current))
                {
                    try
                    {
                        var subAttrs = File.GetAttributes(sub);
                        // Respect the Cloud Filter invariant: skip unpopulated offline
                        // placeholder directories so we never force hydration of cloud-only data.
                        if ((subAttrs & FileAttributes.Offline) != 0) continue;
                        pending.Push(sub);
                    }
                    catch
                    {
                        // Skip inaccessible or transiently offline directories.
                    }
                }
            }
            catch
            {
                // Skip directories that cannot be enumerated.
            }
        }
    }

    public unsafe void ConvertToPlaceholder(string localPath, FileIdentity identity)
    {
        using var handle = OpenPathHandle(localPath, FileReadAttributes | FileWriteAttributes);
        if (handle.IsInvalid)
            throw new IOException($"Cannot open file '{localPath}' (Win32 {Marshal.GetLastWin32Error()}).");

        byte[] idBytes = identity.ToBytes();
        fixed (byte* pId = idBytes)
        {
            var hr = PInvoke.CfConvertToPlaceholder(
                new HANDLE(handle.DangerousGetHandle()),
                pId,
                (uint)idBytes.Length,
                CF_CONVERT_FLAGS.CF_CONVERT_FLAG_MARK_IN_SYNC,
                null,
                null);
            hr.ThrowOnFailure();
        }
    }

    private static SafeFileHandle OpenPathHandle(string localPath, uint desiredAccess)
        => PInvoke.CreateFile(
            localPath,
            desiredAccess,
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT,
            null);

    public string ResolveDisplayName(CloudItem item, byte[]? masterKey)
    {
        if (masterKey is not null && _crypto.IsEncryptedName(item.Name))
        {
            try { return _crypto.DecryptName(item.Name, masterKey); }
            catch { return item.Name; }
        }
        return item.Name;
    }

    public static string SanitizeFileName(string name)
    {
        if (string.IsNullOrEmpty(name)) return "untitled";
        char[] chars = name.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(InvalidWinChars, chars[i]) >= 0)
                chars[i] = '_';
        }
        return new string(chars).TrimEnd(' ', '.');
    }

    private static string EnsureUniqueBatchName(string baseName, string itemId, HashSet<string> batchNames)
    {
        if (!batchNames.Contains(baseName))
            return baseName;

        string shortId = itemId.Length > 6 ? itemId[..6] : itemId;
        string stem = Path.GetFileNameWithoutExtension(baseName);
        string ext = Path.GetExtension(baseName);
        string candidate = $"{stem} ({shortId}){ext}";
        int n = 2;
        while (batchNames.Contains(candidate))
            candidate = $"{stem} ({shortId}-{n++}){ext}";
        return candidate;
    }
}
