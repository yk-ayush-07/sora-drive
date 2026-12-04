using System.Collections.Concurrent;
using System.Text.Json;
using SoraDrive.Core.Interfaces;
using SoraDrive.Core.Models;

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
/// Persists a lightweight searchable metadata index across mounted cloud accounts
/// so Quick Search (Ctrl+Alt+F) finds files even in subfolders not yet opened in Explorer.
/// </summary>
public sealed class MetadataIndexStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private readonly string _indexPath;
    private readonly ConcurrentDictionary<string, IndexedCloudEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IReadOnlyList<CloudItem>> _folderListings = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _saveLock = new(1, 1);

    public MetadataIndexStore(string? indexPath = null)
    {
        _indexPath = indexPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SoraDrive",
            "index.json");
    }

    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_indexPath)) return;
        try
        {
            await using var fs = new FileStream(_indexPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
            var list = await JsonSerializer.DeserializeAsync<List<IndexedCloudEntry>>(fs, cancellationToken: ct);
            if (list is null) return;

            _entries.Clear();
            foreach (var entry in list)
                _entries[MakeKey(entry.AccountId, entry.ItemId)] = entry;
        }
        catch
        {
            // Ignore corrupted cache index; will rebuild in background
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
    }

    public void RemoveItem(string accountId, string itemId)
        => _entries.TryRemove(MakeKey(accountId, itemId), out _);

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

    private static string MakeKey(string accountId, string itemId) => $"{accountId}:{itemId}";
}
