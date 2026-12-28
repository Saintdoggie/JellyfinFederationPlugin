using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class IncrementalCacheTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("fed-changes-");
    private string PathName => Path.Combine(_dir.FullName, "library.json");
    private string Changes => PathName + ".progress";
    private const string IndexKey = "Movies|s|lib|Movie";

    public void Dispose() => _dir.Delete(true);

    private FederationItemCache Open()
    {
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        cache.Initialize(PathName);
        return cache;
    }

    private static void Put(FederationItemCache cache, Guid id, string name, string? description = null)
    {
        cache.UpsertRaw("Movies", "s", id, new BaseItemDto { Id = id, Name = name, Overview = description }, 0, "Movie");
    }

    private async Task<(FederationItemCache Cache, Guid[] Ids)> Seed()
    {
        var cache = Open();
        var ids = Enumerable.Range(1, 480).Select(i => new Guid(i, 0, 0, new byte[8])).ToArray();
        var index = new SyncIndexSnapshot { Context = "fixture", FullRefreshUtc = DateTime.UtcNow };
        foreach (var id in ids)
        {
            Put(cache, id, id.ToString("N"), new string('m', 20000));
            index.Items[id] = new SyncIndexItem { H = "first" };
        }
        cache.SetSyncIndex(IndexKey, index);
        await cache.SaveAsync();
        Assert.True(new FileInfo(PathName).Length > 8 * 1024 * 1024);
        Assert.False(File.Exists(Changes));
        return (cache, ids);
    }

    [Fact]
    public async Task EditsInsertsRemovalsAndIndexRestartAsOneSnapshot()
    {
        var (cache, ids) = await Seed();
        var original = File.ReadAllBytes(PathName);
        Put(cache, ids[20], "🎬 新しい title", "A shorter description");
        cache.GetSyncIndex(IndexKey)!.Items[ids[20]].H = "new";
        await cache.SaveAsync();
        Assert.InRange(new FileInfo(Changes).Length, 1, 512 * 1024);
        Assert.Equal(original, File.ReadAllBytes(PathName));
        File.SetLastWriteTimeUtc(Changes, DateTime.UtcNow.AddHours(-1));
        var resumed = Open();
        Assert.Equal("🎬 新しい title", resumed.TryFindEntryByRemoteItemId(ids[20])!.Metadata.Name);
        Assert.Equal("new", resumed.GetSyncIndex(IndexKey)!.Items[ids[20]].H);
        var added = Guid.NewGuid();
        Put(resumed, added, "New");
        resumed.GetSyncIndex(IndexKey)!.Items[added] = new SyncIndexItem { H = "added" };
        var keep = ids.Skip(1).Append(added).ToList();
        Assert.Equal(1, resumed.PruneServerSources("Movies", "s", keep));
        resumed.GetSyncIndex(IndexKey)!.Items.Remove(ids[0]);
        resumed.SetPendingRemoval("Movies|s", new PendingRemoval { Missing = [ids[1]], HeldCount = 1 });
        await resumed.SaveAsync();
        Assert.Equal(original, File.ReadAllBytes(PathName));
        var reopened = Open();
        Assert.False(reopened.DestructiveReconcileBlocked);
        Assert.Equal(ids.Length, reopened.Count);
        Assert.True(reopened.RemoteIdsHeldFor("Movies", "s").SetEquals(keep));
        Assert.True(reopened.GetSyncIndex(IndexKey)!.Items.Keys.ToHashSet().SetEquals(keep));
        Assert.Contains(ids[1], reopened.GetPendingRemoval("Movies|s")!.Missing);
        var when = File.GetLastWriteTimeUtc(Changes);
        await reopened.SaveAsync();
        Assert.Equal(when, File.GetLastWriteTimeUtc(Changes));
        // A shutdown must export only the already committed generation.
        Put(reopened, added, "Uncommitted");
        var priorDelta = File.ReadAllBytes(Changes);
        reopened.ConsolidateForShutdown();
        Assert.False(File.Exists(Changes));
        // A process stop between promotion and retirement leaves both files.
        File.WriteAllBytes(Changes, priorDelta);
        var exported = Open();
        Assert.False(exported.DestructiveReconcileBlocked);
        Assert.Equal("New", exported.TryFindEntryByRemoteItemId(added)!.Metadata.Name);
        Assert.Equal("🎬 新しい title", exported.TryFindEntryByRemoteItemId(ids[20])!.Metadata.Name);
    }

    [Fact]
    public async Task TornTemporaryFileNeverHidesThePreviousCommit()
    {
        var (cache, ids) = await Seed();
        Put(cache, ids[10], "Saved");
        await cache.SaveAsync();
        var complete = File.ReadAllBytes(Changes);
        File.WriteAllBytes(Changes + ".tmp", complete[..(complete.Length / 2)]);
        Assert.Equal("Saved", Open().TryFindEntryByRemoteItemId(ids[10])!.Metadata.Name);
        // Force both writes to fail before rename.
        File.Delete(Changes + ".tmp");
        Directory.CreateDirectory(Changes + ".tmp");
        Directory.CreateDirectory(PathName + ".tmp");
        Put(cache, ids[10], "Never committed");
        await cache.SaveAsync();
        Assert.Equal(complete, File.ReadAllBytes(Changes));
        Assert.Equal("Saved", Open().TryFindEntryByRemoteItemId(ids[10])!.Metadata.Name);
    }

    [Theory]
    [InlineData("header")]
    [InlineData("truncate")]
    [InlineData("oversize")]
    [InlineData("parent")]
    [InlineData("digest")]
    [InlineData("offset")]
    public async Task CorruptChangesCannotDestroyTheBase(string fault)
    {
        var (cache, ids) = await Seed();
        Put(cache, ids[3], "Change");
        await cache.SaveAsync();
        var bytes = File.ReadAllBytes(Changes);
        if (fault == "header") Array.Resize(ref bytes, 3);
        if (fault == "truncate") Array.Resize(ref bytes, bytes.Length - 1);
        if (fault == "parent") bytes[5] ^= 1;
        if (fault == "digest") bytes[37] ^= 1;
        if (fault == "oversize") BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(69), int.MinValue);
        if (fault == "offset")
        {
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(69), -10);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(73), long.MaxValue);
        }
        File.WriteAllBytes(Changes, bytes);
        var loaded = Open();
        Assert.Equal(ids.Length, loaded.Count);
        Assert.True(loaded.DestructiveReconcileBlocked);
        Assert.Equal(ids[3].ToString("N"), loaded.TryFindEntryByRemoteItemId(ids[3])!.Metadata.Name);
        Assert.Empty(Directory.GetFiles(_dir.FullName, "*.corrupt-*"));
    }

    [Fact]
    public async Task FullRewriteRejectsStaleChangesAndRetiresLargePatches()
    {
        var (cache, ids) = await Seed();
        Put(cache, ids[8], "First");
        await cache.SaveAsync();
        var old = File.ReadAllBytes(Changes);
        foreach (var id in ids) Put(cache, id, "Different", new string('z', 20000));
        await cache.SaveAsync();
        Assert.False(File.Exists(Changes));
        File.WriteAllBytes(Changes, old);
        Assert.Equal("Different", Open().TryFindEntryByRemoteItemId(ids[8])!.Metadata.Name);
    }

    [Fact]
    public async Task DamagedInterimCheckpointDoesNotRollBackTheLastSuccessfulEdit()
    {
        var (cache, ids) = await Seed();
        Put(cache, ids[8], "Committed");
        await cache.SaveAsync();
        Put(cache, ids[11], "In progress");
        Assert.True(cache.SaveCheckpoint());
        cache.ConsolidateForShutdown();
        Assert.False(cache.SaveCheckpoint());
        var checkpoint = File.ReadAllBytes(Changes);
        File.WriteAllBytes(Changes, checkpoint[..(checkpoint.Length / 2)]);
        var recovered = Open();
        Assert.Equal("Committed", recovered.TryFindEntryByRemoteItemId(ids[8])!.Metadata.Name);
        Assert.Equal(ids[11].ToString("N"), recovered.TryFindEntryByRemoteItemId(ids[11])!.Metadata.Name);
    }

    [Fact]
    public async Task FailedConsolidationDoesNotOverwriteTheLastGoodDelta()
    {
        var (cache, ids) = await Seed();
        Put(cache, ids[4], "Keep");
        await cache.SaveAsync();
        Directory.CreateDirectory(PathName + ".tmp");
        Put(cache, ids[4], "Unsaved");
        Assert.False(cache.SaveCheckpoint());
        Assert.Equal("Keep", Open().TryFindEntryByRemoteItemId(ids[4])!.Metadata.Name);
        File.Delete(PathName);
        Assert.True(Open().DestructiveReconcileBlocked);
    }

    [Fact]
    public async Task InFlightCheckpointReplacesDeltaWithACompleteRecoverableImage()
    {
        var (cache, ids) = await Seed();
        Put(cache, ids[8], "Committed");
        await cache.SaveAsync();
        Put(cache, ids[11], "In progress");
        Assert.True(cache.SaveCheckpoint());
        var recovered = Open();
        Assert.Equal("Committed", recovered.TryFindEntryByRemoteItemId(ids[8])!.Metadata.Name);
        Assert.Equal("In progress", recovered.TryFindEntryByRemoteItemId(ids[11])!.Metadata.Name);
        await recovered.SaveAsync();
        Assert.False(File.Exists(Changes));
        Assert.Equal("In progress", Open().TryFindEntryByRemoteItemId(ids[11])!.Metadata.Name);
    }
}
