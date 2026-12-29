using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class SyncSaveTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("fed-sync-save-");
    private string FileName => Path.Combine(_dir.FullName, "catalog.json");
    private readonly Guid _id = Guid.NewGuid();
    private FederationItemCache Open()
    {
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        cache.Initialize(FileName);
        return cache;
    }

    private FederatedCacheEntry Put(FederationItemCache cache, string name) =>
        cache.UpsertRaw("Movies", "s", _id, new BaseItemDto { Id = _id, Name = name }, 0, "Movie");

    public void Dispose() => _dir.Delete(true);

    private sealed class TestClock : TimeProvider
    {
        public long Hours { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Hours * 3600;
    }

    [Fact]
    public async Task FullAndSelectedRefreshReportFailureUntilTheCatalogCanCommit()
    {
        var cache = Open();
        Put(cache, "Original");
        Assert.True(await cache.SaveAfterSelectedSyncAsync());
        Put(cache, "New");
        var blocked = Directory.CreateDirectory(FileName + ".tmp");
        Assert.False(await cache.SaveAfterFullSyncAsync(new FederationSyncStatus(), false));
        Assert.False(await cache.SaveAfterSelectedSyncAsync());
        Assert.Equal("Original", Open().TryFindEntryByRemoteItemId(_id)!.Metadata.Name);
        blocked.Delete();
        Assert.True(await cache.SaveAfterFullSyncAsync(new FederationSyncStatus(), false));
        Assert.Equal("New", Open().TryFindEntryByRemoteItemId(_id)!.Metadata.Name);
    }

    [Fact]
    public async Task OnlyCoordinatedCleanSavesSkipSerializationAndVerificationExpires()
    {
        var clock = new TestClock();
        var cache = Open();
        cache.SaveClock = clock;
        var entry = Put(cache, "One");
        await cache.SaveAfterSelectedSyncAsync();
        clock.Hours = 23;
        await cache.SaveAfterFullSyncAsync(new FederationSyncStatus(), false);
        Assert.Equal(1, cache.SnapshotPasses);
        clock.Hours = 24;
        await cache.SaveAfterSelectedSyncAsync();
        Assert.Equal(2, cache.SnapshotPasses);
        entry.Metadata.Name = "Explicit change";
        await cache.SaveAsync();
        Assert.Equal(3, cache.SnapshotPasses);
        var restarted = Open();
        Assert.Equal("Explicit change", restarted.TryFindEntryByRemoteItemId(_id)!.Metadata.Name);
        await restarted.SaveAfterSelectedSyncAsync();
        await restarted.SaveAfterSelectedSyncAsync();
        Assert.Equal(1, restarted.SnapshotPasses);
    }

    [Fact]
    public async Task MutationsWithoutATimestampStillSurviveRestarts()
    {
        var cache = Open();
        Put(cache, "Movie");
        await cache.SaveAfterSelectedSyncAsync();
        cache.SetSyncIndex("index", new SyncIndexSnapshot { Context = "new" });
        await cache.SaveAfterSelectedSyncAsync();
        Assert.Equal("new", Open().GetSyncIndex("index")!.Context);
        cache.SetPendingRemoval("Movies|s", new PendingRemoval { HeldCount = 1, Missing = [_id] });
        await cache.SaveAfterSelectedSyncAsync();
        Assert.False(Open().GetPendingRemoval("Movies|s")!.Approved);
        Assert.True(cache.ApprovePendingRemoval("Movies|s"));
        await cache.SaveAfterSelectedSyncAsync();
        Assert.True(Open().GetPendingRemoval("Movies|s")!.Approved);
        cache.RemoveSyncIndex("index");
        cache.SetPendingRemoval("Movies|s", null);
        await cache.SaveAfterSelectedSyncAsync();
        Assert.Null(Open().GetPendingRemoval("Movies|s"));
        Assert.Null(Open().GetSyncIndex("index"));
        Assert.Equal(1, cache.RemapMapping("Movies", "Films"));
        await cache.SaveAfterSelectedSyncAsync();
        Assert.True(Open().HoldsRemoteItem("Films", "s", _id));
        cache.ClearMapping("Films");
        await cache.SaveAfterSelectedSyncAsync();
        Assert.Empty(Open().GetAllEntries());
    }

    [Fact]
    public async Task PruningOneCopyDirtiesASurvivingCardAndUpdatesTheSourceInventory()
    {
        var cache = Open();
        var second = Guid.NewGuid();
        cache.UpsertByProviderId("Films","imdb","tt1",new BaseItemDto { Id=_id, Name="Film" },"a",_id,0,"Movie");
        cache.UpsertByProviderId("Films","imdb","tt1",new BaseItemDto { Id=second, Name="Film" },"b",second,1,"Movie");
        await cache.SaveAfterSelectedSyncAsync();
        Assert.Equal(2, cache.SourceServersByMapping()["films"].Count);
        Assert.Equal(0, cache.PruneServerSources("Films", "b", Array.Empty<Guid>()));
        await cache.SaveAfterSelectedSyncAsync();
        var loaded = Open();
        Assert.True(loaded.HoldsRemoteItem("Films","a",_id));
        Assert.False(loaded.HoldsRemoteItem("Films","b",second));
        Assert.Equal("a", Assert.Single(loaded.SourceServersByMapping()["Films"]));
    }

    [Fact]
    public async Task MissingOrReplacedFilesAndFailedSavesMustNeverBeConsideredClean()
    {
        var cache = Open();
        Put(cache, "Original");
        await cache.SaveAfterSelectedSyncAsync();
        File.WriteAllText(FileName,"{}");
        await cache.SaveAfterSelectedSyncAsync();
        Assert.Equal(1, Open().Count);
        File.Delete(FileName);
        await cache.SaveAfterSelectedSyncAsync();
        Assert.Equal(1, Open().Count);
        var tmp = Directory.CreateDirectory(FileName+".tmp");
        Put(cache, "Revised");
        await cache.SaveAfterSelectedSyncAsync();
        Assert.Equal("Original", Open().TryFindEntryByRemoteItemId(_id)!.Metadata.Name);
        tmp.Delete();
        await cache.SaveAfterSelectedSyncAsync();
        Assert.Equal("Revised", Open().TryFindEntryByRemoteItemId(_id)!.Metadata.Name);
    }

    [Theory]
    [InlineData("sync")]
    [InlineData("manual")]
    [InlineData("checkpoint")]
    public async Task InterruptedFileRepairMustRetryEvenWhenMemoryIsUnchanged(string mode)
    {
        var cache = Open();
        Put(cache, "Original");
        await cache.SaveAfterSelectedSyncAsync();
        File.WriteAllText(FileName, "{}");
        var block = Directory.CreateDirectory(FileName + ".tmp");
        if (mode == "sync") Assert.False(await cache.SaveAfterSelectedSyncAsync());
        else if (mode == "manual") await cache.SaveAsync();
        else Assert.False(cache.SaveCheckpoint());
        Assert.Equal("{}", File.ReadAllText(FileName));
        block.Delete();
        await cache.SaveAfterSelectedSyncAsync();
        Assert.Equal("Original", Open().TryFindEntryByRemoteItemId(_id)!.Metadata.Name);
    }

    [Fact]
    public async Task MissingDeltaRestoresCommittedStateAndCheckpointStillFinishes()
    {
        var cache = Open();
        var big = new string('A', 32000);
        for (var i = 0; i < 280; i++)
        {
            var id = Guid.NewGuid();
            cache.UpsertRaw("Films","s",id,new BaseItemDto {Id=id,Name="Title "+i,Overview=big},0,"Movie");
        }
        await cache.SaveAfterSelectedSyncAsync();
        Put(cache, "Small addition");
        await cache.SaveAfterSelectedSyncAsync();
        var count = cache.SnapshotPasses;
        Assert.True(File.Exists(FileName+".progress"));
        await cache.SaveAfterSelectedSyncAsync();
        Assert.Equal(count, cache.SnapshotPasses);
        File.Delete(FileName+".progress");
        await cache.SaveAfterSelectedSyncAsync();
        Assert.Equal(281, Open().Count);
        Put(cache, "In progress");
        Assert.True(cache.SaveCheckpoint());
        Assert.True(File.Exists(FileName+".progress"));
        await cache.SaveAfterSelectedSyncAsync();
        Assert.False(File.Exists(FileName+".progress"));
        Assert.Equal("In progress", Open().TryFindEntryByRemoteItemId(_id)!.Metadata.Name);
    }
}

public partial class FederationSyncServiceTests
{
    [Fact]
    public async Task IdenticalIndexKeepsPublishedSnapshotAndSkipsSaveButRepairsMissingEntries()
    {
        var dir = Directory.CreateTempSubdirectory("fed-steady-");
        try
        {
            var peer = new IndexedPeerHandler();
            var ids = Enumerable.Range(0, 31).Select(i => peer.Add("Movie","Film "+i)).ToList();
            using var conditional = new ConditionalIndex(peer);
            var (sync, cache, mapping, config, server) = CreateMovieSync(conditional);
            sync.IndexPageSize = 10;
            cache.Initialize(Path.Combine(dir.FullName,"cache.json"));
            await RunWithStatusAsync(sync,mapping,config);
            await cache.SaveAfterFullSyncAsync(sync.Status,false);
            var index = cache.GetSyncIndex($"Movies|{server.Id}|lib1|Movie");
            Assert.NotNull(index);
            peer.Fetched.Clear();
            var state = await RunWithStatusAsync(sync,mapping,config);
            await cache.SaveAfterFullSyncAsync(sync.Status,false);
            Assert.Equal(31, state.Total);
            Assert.Equal(0, state.ToDownload);
            Assert.Equal(1, cache.SnapshotPasses);
            Assert.Empty(peer.Fetched);
            Assert.Same(index,cache.GetSyncIndex($"Movies|{server.Id}|lib1|Movie"));
            Assert.Equal(1,cache.PruneServerSources("Movies",server.Id,ids.Skip(1).ToList()));
            await RunWithStatusAsync(sync,mapping,config);
            await cache.SaveAfterFullSyncAsync(sync.Status,false);
            Assert.Equal(ids[0],Assert.Single(peer.Fetched));
            Assert.Equal(2, cache.SnapshotPasses);
            Assert.Equal(31, cache.Count);
            peer.Fetched.Clear();
            peer.Change(ids[25],"Changed after matching pages");
            await RunWithStatusAsync(sync,mapping,config);
            Assert.Equal(ids[25],Assert.Single(peer.Fetched));
            Assert.Equal("Changed after matching pages",cache.TryFindEntryByRemoteItemId(ids[25])!.Metadata.Name);
        }
        finally { dir.Delete(true); }
    }
}
