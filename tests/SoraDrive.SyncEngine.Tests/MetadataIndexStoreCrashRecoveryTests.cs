using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using SoraDrive.Core.Models;
using SoraDrive.SyncEngine;
using Xunit;

namespace SoraDrive.SyncEngine.Tests;

public class MetadataIndexStoreCrashRecoveryTests : IDisposable
{
    private readonly string _tempDir;

    public MetadataIndexStoreCrashRecoveryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sora-metadata-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task LoadAsync_StaleIndexJson_ReplaysWalMutations()
    {
        string indexPath = Path.Combine(_tempDir, "index.json");

        // Store 1: upsert entries and save
        var store1 = new MetadataIndexStore(indexPath);
        store1.UpsertFolderEntries(
            "acc1",
            @"C:\Mount",
            string.Empty,
            [
                new CloudItem
                {
                    Id = "item-1", Name = "alpha.txt", ParentId = "root", IsFolder = false,
                    Size = 100, CreatedTime = DateTimeOffset.UtcNow, ModifiedTime = DateTimeOffset.UtcNow
                }
            ],
            i => i.Name);
        await store1.SaveAsync();

        // Store 1: upsert another entry but DON'T save (only WAL has it)
        store1.UpsertFolderEntries(
            "acc1",
            @"C:\Mount",
            string.Empty,
            [
                new CloudItem
                {
                    Id = "item-2", Name = "beta.txt", ParentId = "root", IsFolder = false,
                    Size = 200, CreatedTime = DateTimeOffset.UtcNow, ModifiedTime = DateTimeOffset.UtcNow
                }
            ],
            i => i.Name);

        // Store 2: fresh instance loads index.json (stale: only item-1) then replays WAL (has item-2)
        var store2 = new MetadataIndexStore(indexPath);
        await store2.LoadAsync();

        Assert.True(store2.TryGetEntry("acc1", "item-1", out var e1));
        Assert.Equal("alpha.txt", e1!.PlaintextName);
        Assert.True(store2.TryGetEntry("acc1", "item-2", out var e2));
        Assert.Equal("beta.txt", e2!.PlaintextName);
    }

    [Fact]
    public async Task LoadAsync_RemoveItem_InWal_IsReplayed()
    {
        string indexPath = Path.Combine(_tempDir, "index2.json");

        var store1 = new MetadataIndexStore(indexPath);
        store1.UpsertFolderEntries(
            "acc1",
            @"C:\Mount",
            string.Empty,
            [
                new CloudItem
                {
                    Id = "item-1", Name = "to-delete.txt", ParentId = "root", IsFolder = false,
                    Size = 50, CreatedTime = DateTimeOffset.UtcNow, ModifiedTime = DateTimeOffset.UtcNow
                }
            ],
            i => i.Name);
        await store1.SaveAsync();

        // Remove the item (WAL only)
        store1.RemoveItem("acc1", "item-1");

        var store2 = new MetadataIndexStore(indexPath);
        await store2.LoadAsync();

        Assert.False(store2.TryGetEntry("acc1", "item-1", out _));
    }

    [Fact]
    public async Task SaveAsync_Checkpoint_WalAndIndexStayInSync()
    {
        string indexPath = Path.Combine(_tempDir, "index3.json");

        var store1 = new MetadataIndexStore(indexPath);
        store1.UpsertFolderEntries(
            "acc1",
            @"C:\Mount",
            string.Empty,
            [
                new CloudItem
                {
                    Id = "item-1", Name = "checkpointed.txt", ParentId = "root", IsFolder = false,
                    Size = 777, CreatedTime = DateTimeOffset.UtcNow, ModifiedTime = DateTimeOffset.UtcNow
                }
            ],
            i => i.Name);
        await store1.SaveAsync();

        // Verify index.json contains the entry
        string json = await File.ReadAllTextAsync(indexPath);
        var list = JsonSerializer.Deserialize<List<IndexedCloudEntry>>(json);
        Assert.NotNull(list);
        Assert.Single(list);
        Assert.Equal("checkpointed.txt", list![0].PlaintextName);
    }

    [Fact]
    public void UpsertFolderEntries_And_Search_WorkWithNewEntries()
    {
        string indexPath = Path.Combine(_tempDir, "index4.json");
        var store = new MetadataIndexStore(indexPath);

        store.UpsertFolderEntries(
            "acc1",
            @"C:\Mount",
            "Movies\\4K",
            [
                new CloudItem
                {
                    Id = "vid-99", Name = "dune-part-two.mkv", ParentId = "folder-4k", IsFolder = false,
                    Size = 92_000_000_000L, CreatedTime = DateTimeOffset.UtcNow, ModifiedTime = DateTimeOffset.UtcNow
                }
            ],
            i => i.Name);

        var hits = store.Search("dune");
        Assert.Single(hits);
        Assert.Equal(@"C:\Mount\Movies\4K\dune-part-two.mkv", hits[0].LocalPath);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }
}
