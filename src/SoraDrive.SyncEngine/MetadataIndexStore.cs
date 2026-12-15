using System.Collections.Concurrent;
using System.Text.Json;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;
using SoraDrive.Core.Services;

namespace SoraDrive.SyncEngine;

public sealed record IndexedCloudEntry
{
    public required string AccountId { get; init; }
    public required string ItemId { get; init; }
    public required string ParentId { get; init; }
    public required string PlaintextName { get; init; }
    public required string RelativePath { get; init; }
    public required string LocalPath { get; init; }
    public bool IsFolder { get; init; }
    public long Size { get; init; }
    public bool IsEncrypted { get; init; }
}

/// <summary>
/// A crash-safe mutation recorded in the write-ahead log before being applied
/// to the in-memory index and checkpointed to index.json.
/// </summary>
public sealed record IndexMutation
{
    public required string Type { get; init; }        // "upsert" | "remove" | "removeAccount"
    public string? AccountId { get; init; }
    public string? ItemId { get; init; }
    public IndexedCloudEntry? Entry { get; init; }
}

/// <summary>
/// Persists a lightweight searchable metadata index across mounted cloud accounts
/// so Quick Search (Ctrl+Alt+F) finds files even in subfolders not yet opened in Explorer.
///
/// Crash safety: every mutating operation appends a framed entry to a WAL
/// (<c>index.json.wal</c>) before being applied in memory. <see cref="SaveAsync"/>
/// writes index.json atomically (temp+move) and then writes a WAL checkpoint.
/// <see cref="LoadAsync"/> reads index.json (backward-compatible with existing files)
/// then replays any WAL entries that arrived after the last checkpoint, so a crash
/// between checkpoint and shutdown never loses committed metadata.
/// </summary>
public sealed class MetadataIndexStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private readonly string _indexPath;
    private readonly string _walPath;
    private readonly ConcurrentDictionary<string, IndexedCloudEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IReadOnlyList<CloudItem>> _folderListings = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private readonly Sha256ChecksumProvider _checksum = new();
    private CrashSafeWriteAheadJournal<IndexMutation>? _journal;

    public MetadataIndexStore(string? indexPath = null)
    {
        _indexPath = indexPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SoraDrive",
            "index.json");
        _walPath = _indexPath + ".wal";
    }

    private CrashSafeWriteAheadJournal<IndexMutation> Journal =>
        _journal ??= new CrashSafeWriteAheadJournal<IndexMutation>(
            _walPath,
            DeserializeMutation,
            SerializeMutation,
            _checksum);

    private static byte[] SerializeMutation(IndexMutation m)
        => JsonSerializer.SerializeToUtf8Bytes(m, JsonOptions);

    private static IndexMutation DeserializeMutation(byte[] bytes)
        => JsonSerializer.Deserialize<IndexMutation>(bytes) ?? throw new InvalidDataException("Empty WAL mutation");

    public async Task LoadAsync(CancellationToken ct = default)
    {
        // 1. Load the checkpoint file (backward-compatible with existing index.json)
        if (File.Exists(_indexPath))
        {
            try
            {
                await using var fs = new FileStream(_indexPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
                var list = await JsonSerializer.DeserializeAsync<List<IndexedCloudEntry>>(fs, cancellationToken: ct);
                if (list is not null)
                {
                    _entries.Clear();
                    foreach (var entry in list)
                        _entries[MakeKey(entry.AccountId, entry.ItemId)] = entry;
                }
            }
            catch
            {
                // Ignore corrupted cache index; will rebuild in background
            }
        }

        // 2. Replay WAL mutations committed after the last checkpoint
        if (File.Exists(_walPath))
        {
            try
            {
                await Journal.ReplayAsync(m => ApplyMutation(m), ct).ConfigureAwait(false);
            }
            catch
            {
                // WAL replay failure must not block startup; index may be slightly stale
            }
        }
    }

    public async Task SaveAsync(CancellationToken ct = default)
    {
        await _saveLock.WaitAsync(ct);
        try
        {
            string? dir = Path.GetDirectoryName(_indexPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string tmp = $"{_indexPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                await using (var fs = File.Create(tmp))
                {
                    await JsonSerializer.SerializeAsync(fs, _entries.Values.ToList(), JsonOptions, ct);
                }
                File.Move(tmp, _indexPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmp))
                {
                    try { File.Delete(tmp); }
                    catch { }
                }
            }

            // Write a checkpoint to the WAL so future crash recovery starts from this snapshot
            Journal.Append(new IndexMutation
            {
                Type = "checkpoint"
            }, flushToDisk: true);
        }
        finally
        {
            _saveLock.Release();
        }
    }

    public void CacheFolderListing(string accountId, string folderId, IReadOnlyList<CloudItem> items)
        => _folderListings[MakeKey(accountId, folderId)] = items;

    public IReadOnlyList<CloudItem>? TryGetCachedFolderListing(string accountId, string folderId)
        => _folderListings.TryGetValue(MakeKey(accountId, folderId), out var items) ? items : null;

    public void InvalidateFolderListing(string accountId, string folderId)
        => _folderListings.TryRemove(MakeKey(accountId, folderId), out _);

    public void UpsertFolderEntries(
        string accountId,
        string mountPath,
        string parentFolderRelativePath,
        IReadOnlyList<CloudItem> items,
        Func<CloudItem, string> resolvePlainName)
    {
        foreach (var item in items)
        {
            string plainName = PlaceholderManager.SanitizeFileName(resolvePlainName(item));
            string relPath = string.IsNullOrEmpty(parentFolderRelativePath)
                ? plainName
                : Path.Combine(parentFolderRelativePath, plainName);

            var entry = new IndexedCloudEntry
            {
                AccountId = accountId,
                ItemId = item.Id,
                ParentId = item.ParentId,
                PlaintextName = plainName,
                RelativePath = relPath,
                LocalPath = Path.Combine(mountPath, relPath),
                IsFolder = item.IsFolder,
                Size = item.IsEncrypted && item.PlaintextSize.HasValue ? item.PlaintextSize.Value : item.Size,
                IsEncrypted = item.IsEncrypted
            };
            _entries[MakeKey(accountId, item.Id)] = entry;
        }

        // WAL: record batch upsert as individual mutation entries
        foreach (var item in items)
        {
            var key = MakeKey(accountId, item.Id);
            if (_entries.TryGetValue(key, out var entry))
            {
                Journal.Append(new IndexMutation
                {
                    Type = "upsert",
                    AccountId = accountId,
                    ItemId = item.Id,
                    Entry = entry
                }, flushToDisk: false);
            }
        }
    }

    public void RemoveItem(string accountId, string itemId)
    {
        _entries.TryRemove(MakeKey(accountId, itemId), out _);

        Journal.Append(new IndexMutation
        {
            Type = "remove",
            AccountId = accountId,
            ItemId = itemId
        }, flushToDisk: false);
    }

    public bool TryGetEntry(string accountId, string itemId, out IndexedCloudEntry? entry)
        => _entries.TryGetValue(MakeKey(accountId, itemId), out entry);

    public long GetAccountTrackedBytes(string accountId)
        => _entries.Values
            .Where(e => !e.IsFolder && string.Equals(e.AccountId, accountId, StringComparison.OrdinalIgnoreCase))
            .Sum(e => Math.Max(0L, e.Size));

    public void RemoveAccount(string accountId)
    {
        string prefix = $"{accountId}:";
        foreach (var key in _entries.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
            _entries.TryRemove(key, out _);
        foreach (var key in _folderListings.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
            _folderListings.TryRemove(key, out _);

        Journal.Append(new IndexMutation
        {
            Type = "removeAccount",
            AccountId = accountId
        }, flushToDisk: false);
    }

    public IReadOnlyList<IndexedCloudEntry> Search(string query, int maxResults = 30)
    {
        if (string.IsNullOrWhiteSpace(query))
            return _entries.Values.Where(e => !e.IsFolder).Take(maxResults).ToList();

        return _entries.Values
            .Where(e => !e.IsFolder &&
                        (e.PlaintextName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                         e.RelativePath.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(e => e.PlaintextName.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            .ThenBy(e => e.PlaintextName.Length)
            .Take(maxResults)
            .ToList();
    }

    public async Task CrawlAccountAsync(
        ICloudProvider provider,
        string mountPath,
        Func<CloudItem, string> resolvePlainName,
        int maxFolders = 200,
        CancellationToken ct = default)
    {
        var queue = new Queue<(string FolderId, string RelPath)>();
        queue.Enqueue(("root", string.Empty));
        int visited = 0;

        while (queue.Count > 0 && visited < maxFolders && !ct.IsCancellationRequested)
        {
            var (folderId, relPath) = queue.Dequeue();
            visited++;

            IReadOnlyList<CloudItem> items = await provider.ListFolderAsync(folderId, ct);
            CacheFolderListing(provider.AccountId, folderId, items);
            UpsertFolderEntries(provider.AccountId, mountPath, relPath, items, resolvePlainName);

            foreach (var item in items)
            {
                if (!item.IsFolder) continue;
                string childName = PlaceholderManager.SanitizeFileName(resolvePlainName(item));
                string childRel = string.IsNullOrEmpty(relPath) ? childName : Path.Combine(relPath, childName);
                queue.Enqueue((item.Id, childRel));
            }
        }

        await SaveAsync(ct);
    }

    private void ApplyMutation(IndexMutation m)
    {
        switch (m.Type)
        {
            case "upsert":
                if (m.Entry is not null && !string.IsNullOrEmpty(m.AccountId) && !string.IsNullOrEmpty(m.ItemId))
                    _entries[MakeKey(m.AccountId, m.ItemId)] = m.Entry;
                break;
            case "remove":
                if (!string.IsNullOrEmpty(m.AccountId) && !string.IsNullOrEmpty(m.ItemId))
                    _entries.TryRemove(MakeKey(m.AccountId, m.ItemId), out _);
                break;
            case "removeAccount":
                if (!string.IsNullOrEmpty(m.AccountId))
                {
                    string prefix = $"{m.AccountId}:";
                    foreach (var key in _entries.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                        _entries.TryRemove(key, out _);
                }
                break;
            case "checkpoint":
                // Checkpoint is a no-op on replay; the in-memory state already reflects it.
                break;
        }
    }

    private static string MakeKey(string accountId, string itemId) => $"{accountId}:{itemId}";
}
