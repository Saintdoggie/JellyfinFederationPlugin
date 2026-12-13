using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

/// <summary>
/// An item first seen without provider ids is cached under a raw key
/// (mapping/raw/server/remoteId). Once the remote starts reporting its ids - a
/// metadata refresh there, or dedup being enabled here - the same item is
/// upserted under a provider key instead, orphaning the raw entry. Pruning could
/// not remove it, because pruning only dropped raw entries whose remote id was
/// no longer seen, and this one still is: it is the same item. The result was a
/// library listing every affected title twice. The title now keeps the key it
/// was first stored under, so no second entry appears at all: a new key would
/// also give the title a new Jellyfin item id, deleting and recreating it (and
/// every season and episode below a series).
/// </summary>
public class FederationDuplicateKeyTests
{
    private static FederationItemCache NewCache() => new(NullLogger<FederationItemCache>.Instance);

    [Fact]
    public void UntaggedDiscCopy_JoinsOnlyOneClearMatch_WithoutChangingSourceOwnership()
    {
        var cache = NewCache();
        var film = new BaseItemDto { Name = "Example 2", ProductionYear = 2008, RunTimeTicks = TimeSpan.FromMinutes(101).Ticks };
        var raw = new BaseItemDto { Name = "Example 2-B1 T00", ProductionYear = 2026, RunTimeTicks = film.RunTimeTicks + TimeSpan.FromSeconds(2).Ticks };
        var a = cache.UpsertByProviderId("Movies", "imdb", "tt10", film, "a", Guid.NewGuid(), 0, "Movie");
        var id = Guid.NewGuid();
        var b = cache.UpsertRaw("Movies", "b", id, raw, 1, "Movie");
        var hidden = new HashSet<string>();
        void Group() => cache.GroupMovieCopies("Movies", cache.GetEntriesForMapping("Movies").ToList(), hidden, true);
        Group();
        Assert.Contains(b.Key, hidden);
        Assert.Equal(2, cache.GetEntryByKey(a.Key)!.GetSourcesSnapshot().Length);
        Assert.Single(a.GetSourcesSnapshot());
        Assert.Equal(b.Key, cache.TryGetLocalKeyForRemoteItem("b", id));
        hidden.Clear();
        hidden.Add(b.Key);
        Group();
        Assert.Single(cache.GetEntryByKey(a.Key)!.GetSourcesSnapshot());
        hidden.Clear();
        cache.UpsertByProviderId("Movies", "imdb", "tt11", film, "c", Guid.NewGuid(), 0, "Movie");
        Group();
        Assert.Empty(hidden);
        Assert.Single(cache.GetEntryByKey(a.Key)!.GetSourcesSnapshot());
    }

    [Fact]
    public void HidingIdentifiedMovie_SuppressesItsUntaggedSiblingOnResync()
    {
        var cache = NewCache();
        var film = new BaseItemDto { Name = "Example", ProductionYear = 2008, RunTimeTicks = TimeSpan.FromMinutes(101).Ticks };
        var tagged = cache.UpsertByProviderId("Movies", "imdb", "tt10", film, "a", Guid.NewGuid(), 0, "Movie");
        var raw = cache.UpsertRaw("Movies", "b", Guid.NewGuid(), film, 1, "Movie");
        var entries = cache.GetEntriesForMapping("Movies").ToList();
        cache.GroupMovieCopies("Movies", entries, new(), true);
        var hidden = new HashSet<string> { tagged.Key };
        cache.GroupMovieCopies("Movies", entries, hidden, true);

        Assert.Contains(raw.Key, hidden);
        Assert.Single(cache.GetEntryByKey(tagged.Key)!.GetSourcesSnapshot());
        Assert.Empty(cache.RawMovieMatches("Movies", MovieIdentity.From(raw.Metadata)));
    }

    [Fact]
    public void ItemThatGainsProviderIds_LeavesExactlyOneEntry_AfterPrune()
    {
        var cache = NewCache();
        var remoteId = Guid.NewGuid();
        var dto = new BaseItemDto { Id = remoteId, Name = "Incredibles 2" };

        // First sync: the remote reported no provider ids.
        cache.UpsertRaw("Movies", "serverA", remoteId, dto, 0, "Movie");
        Assert.Single(cache.GetEntriesForMapping("Movies"));

        // Later sync: the same remote item now reports an imdb id.
        cache.UpsertByProviderId("Movies", "imdb", "tt3606756", dto, "serverA", remoteId, 0, "Movie");
        Assert.Single(cache.GetEntriesForMapping("Movies"));

        // The item is still present on the remote, so it is "seen" this cycle -
        // which is precisely why the stale raw copy used to survive forever.
        cache.PruneServerSources("Movies", "serverA", new HashSet<Guid> { remoteId });

        var remaining = cache.GetEntriesForMapping("Movies").ToList();
        var single = Assert.Single(remaining);
        Assert.Equal("Movies/raw/serverA/" + remoteId, single.Key);
    }

    [Fact]
    public void ItemThatLosesProviderIds_LeavesExactlyOneEntry_AfterPrune()
    {
        // The reverse direction: an item first synced while dedup matched a
        // provider id, then later re-synced without one (dedup turned off, or
        // the remote's metadata dropped the id). The stale provider-keyed entry
        // isn't a raw key, so RemoveSourcesNotIn alone can't catch it - its
        // remote id is still "seen" every sync, just under a new key.
        var cache = NewCache();
        var remoteId = Guid.NewGuid();
        var dto = new BaseItemDto { Id = remoteId, Name = "Incredibles 2" };

        cache.UpsertByProviderId("Movies", "imdb", "tt3606756", dto, "serverA", remoteId, 0, "Movie");
        Assert.Single(cache.GetEntriesForMapping("Movies"));

        cache.UpsertRaw("Movies", "serverA", remoteId, dto, 0, "Movie");
        Assert.Single(cache.GetEntriesForMapping("Movies"));

        cache.PruneServerSources("Movies", "serverA", new HashSet<Guid> { remoteId });

        var remaining = cache.GetEntriesForMapping("Movies").ToList();
        var single = Assert.Single(remaining);
        Assert.Equal("Movies/imdb:tt3606756", single.Key);
    }

    [Fact]
    public void ChangedProviderId_KeepsTheEntry_AndOtherServersStillMergeIntoIt()
    {
        var cache = NewCache();
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        cache.UpsertByProviderId("Shows", "tvdb", "100", new BaseItemDto { Id = idA, Name = "Show" }, "serverA", idA, 0, "Series");

        // Server A's metadata corrects the match to a different tvdb id.
        cache.UpsertByProviderId("Shows", "tvdb", "200", new BaseItemDto { Id = idA, Name = "Show" }, "serverA", idA, 0, "Series");
        var entry = Assert.Single(cache.GetEntriesForMapping("Shows"));
        Assert.Equal("Shows/tvdb:100", entry.Key);

        // Server B reports the corrected id from the start and joins the same entry.
        cache.UpsertByProviderId("Shows", "tvdb", "200", new BaseItemDto { Id = idB, Name = "Show" }, "serverB", idB, 0, "Series");
        entry = Assert.Single(cache.GetEntriesForMapping("Shows"));
        Assert.Equal(2, entry.GetSourcesSnapshot().Length);
    }

    [Fact]
    public void RawEntryStillOwningItsRemoteItem_IsKept()
    {
        var cache = NewCache();
        var remoteId = Guid.NewGuid();
        cache.UpsertRaw("Movies", "serverA", remoteId, new BaseItemDto { Id = remoteId, Name = "No Provider Ids" }, 0, "Movie");

        cache.PruneServerSources("Movies", "serverA", new HashSet<Guid> { remoteId });

        Assert.Single(cache.GetEntriesForMapping("Movies"));
    }

    [Fact]
    public void RawEntryWhoseRemoteItemVanished_IsStillRemoved()
    {
        var cache = NewCache();
        var remoteId = Guid.NewGuid();
        cache.UpsertRaw("Movies", "serverA", remoteId, new BaseItemDto { Id = remoteId, Name = "Deleted Upstream" }, 0, "Movie");

        cache.PruneServerSources("Movies", "serverA", new HashSet<Guid>());

        Assert.Empty(cache.GetEntriesForMapping("Movies"));
    }

    [Fact]
    public void RawEntryFromAnotherServer_IsUntouchedByThisServersPrune()
    {
        var cache = NewCache();
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        cache.UpsertRaw("Movies", "serverA", idA, new BaseItemDto { Id = idA, Name = "On A" }, 0, "Movie");
        cache.UpsertRaw("Movies", "serverB", idB, new BaseItemDto { Id = idB, Name = "On B" }, 0, "Movie");

        // Pruning server A with nothing seen must not touch server B's entry.
        cache.PruneServerSources("Movies", "serverA", new HashSet<Guid>());

        var remaining = cache.GetEntriesForMapping("Movies").ToList();
        var single = Assert.Single(remaining);
        Assert.Contains("serverB", single.Key, StringComparison.OrdinalIgnoreCase);
    }
}
