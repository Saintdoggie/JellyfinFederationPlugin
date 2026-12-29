using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class SparseCatalogTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("fed-edits-");
    private string PathName => Path.Combine(_dir.FullName, "catalog.json");
    private static Guid Id(int n) => new(n, 2, 3, new byte[8]);
    public void Dispose() => _dir.Delete(true);

    private FederationItemCache Open()
    {
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        cache.Initialize(PathName);
        return cache;
    }

    private static void Put(FederationItemCache cache, int n, string name)
        => cache.UpsertRaw("Films", "server", Id(n), new BaseItemDto
        {
            Id = Id(n), Name = name, Overview = new string('x', 8800 + n % 59)
        }, 0, "Movie");

    private async Task<FederationItemCache> Seed()
    {
        var cache = Open();
        for (var i = 1; i <= 1024; i++) Put(cache, i * 2, $"Film {i}");
        Assert.True(await cache.SaveAfterSelectedSyncAsync());
        return cache;
    }

    [Fact]
    public async Task MultipleGenerationsMatchFullJsonIncludingIndexAndRemovals()
    {
        var cache = await Seed();
        var baseline = File.ReadAllBytes(PathName);
        foreach (var n in new[] { 1, 2, 500, 501, 2048, 2049 })
        {
            Put(cache, n, $"Changed {n} 🎥");
            Assert.True(await cache.SaveAfterSelectedSyncAsync());
        }
        var held = Enumerable.Range(1, 2049).Where(n => n != 2 && n != 502 && n != 2048).Select(Id).ToHashSet();
        Assert.Equal(3, cache.PruneServerSources("Films", "server", held));
        cache.SetSyncIndex("Films|server", new SyncIndexSnapshot { Context = "revision" });
        cache.SetPendingRemoval("Films|server", new PendingRemoval { Missing = [Id(42)], HeldCount = 100 });
        Assert.True(await cache.SaveAfterSelectedSyncAsync());
        Assert.Equal(1, cache.SnapshotPasses);
        Assert.Equal(7, cache.SparsePasses);
        Assert.Equal(baseline, File.ReadAllBytes(PathName));
        var loaded = Open();
        Assert.False(loaded.DestructiveReconcileBlocked);
        Assert.Equal(1024, loaded.Count);
        Assert.Equal("revision", loaded.GetSyncIndex("Films|server")!.Context);
        Assert.Contains(Id(42), loaded.GetPendingRemoval("Films|server")!.Missing);
        foreach (var n in new[] { 1, 500, 501, 2049 })
            Assert.Equal($"Changed {n} 🎥", loaded.TryFindEntryByRemoteItemId(Id(n))!.Metadata.Name);
        foreach (var n in new[] { 2, 502, 2048 }) Assert.Null(loaded.TryFindEntryByRemoteItemId(Id(n)));

        // Consolidation must leave exactly the bytes of an ordinary full
        // save, including ordering, escaping, nulls and dictionary fields.
        cache.ConsolidateForShutdown();
        var consolidated = File.ReadAllBytes(PathName);
        File.Delete(PathName);
        await cache.SaveAsync();
        Assert.Equal(consolidated, File.ReadAllBytes(PathName));
    }

    [Fact]
    public async Task BulkRenameAndExternalBaseChangesRebuildTheIndex()
    {
        var cache = await Seed();
        Put(cache, 44, "Before");
        Assert.True(await cache.SaveAfterSelectedSyncAsync());
        File.WriteAllText(PathName, "{}");
        Put(cache, 46, "Repair");
        Assert.True(await cache.SaveAfterSelectedSyncAsync());
        Assert.Equal(2, cache.SnapshotPasses);
        Assert.Equal(1024, Open().Count);
        Assert.Equal(1024, cache.RemapMapping("Films", "Cinema"));
        Assert.True(await cache.SaveAfterSelectedSyncAsync());
        Assert.Equal(3, cache.SnapshotPasses);
        var reloaded = Open();
        Assert.True(reloaded.HoldsRemoteItem("Cinema", "server", Id(44)));
        Assert.False(reloaded.HoldsRemoteItem("Films", "server", Id(46)));
    }

    private sealed class Clock : TimeProvider
    {
        internal long Hours;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Hours * 3600;
    }

    [Fact]
    public async Task SmallSavesCannotPostponeDeepCheckOrHideMutableChangesIndefinitely()
    {
        var cache = Open();
        var clock = new Clock();
        cache.SaveClock = clock;
        for (int i = 1; i <= 1024; i++) Put(cache, i, "Original");
        Assert.True(await cache.SaveAfterSelectedSyncAsync());
        cache.TryFindEntryByRemoteItemId(Id(3))!.Metadata.Name = "Changed outside sync";
        clock.Hours = 23;
        Put(cache, 11, "Sync");
        Assert.True(await cache.SaveAfterSelectedSyncAsync());
        Assert.Equal(1, cache.SparsePasses);
        clock.Hours = 24;
        Assert.True(await cache.SaveAfterSelectedSyncAsync());
        Assert.Equal(2, cache.SnapshotPasses);
        Assert.Equal("Changed outside sync", Open().TryFindEntryByRemoteItemId(Id(3))!.Metadata.Name);
    }

    [Fact]
    public async Task FailedCommitLeavesPreviousPairUsableAndRetryPersistsBothChanges()
    {
        var cache = await Seed();
        Put(cache, 1000, "Committed");
        Assert.True(await cache.SaveAfterSelectedSyncAsync());
        Put(cache, 1002, "Retry");
        var blockPatch = Directory.CreateDirectory(PathName + ".progress.tmp");
        var blockBase = Directory.CreateDirectory(PathName + ".tmp");
        Assert.False(await cache.SaveAfterSelectedSyncAsync());
        var previous = Open();
        Assert.Equal("Committed", previous.TryFindEntryByRemoteItemId(Id(1000))!.Metadata.Name);
        Assert.NotEqual("Retry", previous.TryFindEntryByRemoteItemId(Id(1002))!.Metadata.Name);
        blockPatch.Delete();
        blockBase.Delete();
        Assert.True(await cache.SaveAfterSelectedSyncAsync());
        Assert.Equal("Retry", Open().TryFindEntryByRemoteItemId(Id(1002))!.Metadata.Name);
    }
}
