using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Services;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public partial class FederationSyncServiceTests
{
    private sealed class IndexReviewClock(double hours) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddHours(hours);
    }

    [Fact]
    public async Task DailyReviewAfterRestartKeepsVerifiedTitlesAndFetchesLocalDrift()
    {
        var dir = Directory.CreateTempSubdirectory("fed-daily-");
        try
        {
            var path = Path.Combine(dir.FullName, "cache.json");
            var peer = new IndexedPeerHandler();
            var ids = Enumerable.Range(0, 7).Select(i => peer.Add("Movie", $"Film {i}")).ToArray();
            var (first, cache, mapping, config, server) = CreateMovieSync(peer);
            cache.Initialize(path);
            await RunWithStatusAsync(first, mapping, config);
            await cache.SaveAsync();
            peer.Fetched.Clear();
            var (other, loaded, _, _, _) = CreateMovieSync(peer);
            loaded.Initialize(path);
            other.IndexClock = new IndexReviewClock(25);
            var oldTime = DateTime.UtcNow.AddHours(-1);
            File.SetLastWriteTimeUtc(path, oldTime);
            oldTime = File.GetLastWriteTimeUtc(path);
            var state = await RunWithStatusAsync(other, mapping, config);
            Assert.Equal("changes", state.Mode);
            Assert.Empty(peer.Fetched);
            Assert.Equal(ids.Length, loaded.Count);
            await loaded.SaveAsync();
            Assert.Equal(oldTime, File.GetLastWriteTimeUtc(path));

            FederatedCacheEntry Entry(Guid id)
                => loaded.GetEntryByKey(loaded.TryGetLocalKeyForRemoteItem(server.Id, id)!)!;
            Entry(ids[0]).LastRefreshedUtc = DateTime.UtcNow.AddMinutes(-3);
            Entry(ids[1]).AddSource("second", Guid.NewGuid(), 2);
            Entry(ids[2]).Metadata.Name = "";
            peer.Change(ids[3], "New name");
            peer.Remove(ids[4]);
            var outcome = await RunWithStatusAsync(other, mapping, config);
            Assert.Equal(FederationSyncStatus.Done, outcome.State);
            Assert.Equal(ids.Take(4).ToHashSet(), peer.Fetched.ToHashSet());
            Assert.Equal("New name", Entry(ids[3]).Metadata.Name);
            Assert.Equal(1, outcome.WaitingRemovals);
            Assert.True(loaded.HoldsRemoteItem(mapping.LocalLibraryName, server.Id, ids[4]));
            peer.Fetched.Clear();
            await RunWithStatusAsync(other, mapping, config);
            Assert.Empty(peer.Fetched);
            Assert.False(loaded.HoldsRemoteItem(mapping.LocalLibraryName, server.Id, ids[4]));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task WeeklyRefreshIsNotPostponedByDailyChecks()
    {
        var peer = new IndexedPeerHandler();
        var ids = Enumerable.Range(0, 5).Select(i => peer.Add("Movie", $"Film {i}")).ToArray();
        var (sync, cache, mapping, config, server) = CreateMovieSync(peer);
        await RunWithStatusAsync(sync, mapping, config);
        var key = $"Movies|{server.Id}|lib1|Movie";
        var first = cache.GetSyncIndex(key)!;
        first.Items[ids[0]].ImportTicks = 0;
        peer.Fetched.Clear();
        sync.IndexClock = new IndexReviewClock(145);
        await RunWithStatusAsync(sync, mapping, config);
        Assert.Equal(ids[0], Assert.Single(peer.Fetched));
        Assert.Equal(first.FullRefreshUtc, cache.GetSyncIndex(key)!.FullRefreshUtc);
        peer.Fetched.Clear();
        sync.IndexClock = new IndexReviewClock(168.5);
        var state = await RunWithStatusAsync(sync, mapping, config);
        Assert.Equal("full", state.Mode);
        Assert.Equal(ids.Length, peer.Fetched.Count);
        Assert.Null(cache.GetSyncIndex(key)!.ReviewedUtc);
    }

    [Theory]
    [InlineData("filter")]
    [InlineData("clock")]
    [InlineData("config")]
    [InlineData("legacy")]
    public async Task DailyReviewFallsBackForFiltersClockChangesAndMissingProof(string reason)
    {
        var peer = new IndexedPeerHandler();
        peer.Add("Movie", "One");
        peer.Add("Movie", "Two");
        var (sync, cache, mapping, config, server) = CreateMovieSync(peer);
        if (reason == "filter") config.IncomingFilter.BlockedGenres.Add("Horror");
        await RunWithStatusAsync(sync, mapping, config);
        peer.Fetched.Clear();
        if (reason == "legacy")
            foreach (var item in cache.GetSyncIndex($"Movies|{server.Id}|lib1|Movie")!.Items.Values) item.ImportTicks = 0;
        if (reason == "config") config.EnableDedup = !config.EnableDedup;
        sync.IndexClock = new IndexReviewClock(reason == "clock" ? -1 : 25);
        await RunWithStatusAsync(sync, mapping, config);
        Assert.Equal(2, peer.Fetched.Count);
    }

    [Fact]
    public async Task DailyReviewPreservesSeasonLinksAndReimportsChildrenOfChangedShows()
    {
        var peer = new IndexedPeerHandler();
        var show = peer.Add("Series", "A");
        var season = Guid.NewGuid();
        var episode = peer.Add("Episode", "Pilot", show, season);
        var (sync, cache, mapping, config, server) = CreateMovieSync(peer);
        mapping.MediaType = "Series";
        await RunWithStatusAsync(sync, mapping, config);
        peer.Fetched.Clear();
        sync.IndexClock = new IndexReviewClock(25);
        await RunWithStatusAsync(sync, mapping, config);
        Assert.Empty(peer.Fetched);
        Assert.True(cache.HoldsRemoteItem(mapping.LocalLibraryName, server.Id, season));
        peer.Change(show, "Revised");
        await RunWithStatusAsync(sync, mapping, config);
        Assert.Equal(new[] { show, episode }, peer.Fetched);
    }
}
