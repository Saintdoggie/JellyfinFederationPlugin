using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Model.Dto;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class CatalogProjectionTests
{
    [Fact]
    public void GroupedCatalogPreservesFinalLabelsAndOfflineMembershipAndHasASeparateValidator()
    {
        var ids = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid().ToString("N")).ToArray();
        var labels = new Dictionary<string, string> { [ids[0]] = "Home", [ids[1]] = "home", [ids[2]] = "Home" };
        var catalog = new CatalogProjection.Snapshot(labels, [ids[3]], true, false, 1, "old");
        using var stop = new System.Threading.CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => catalog.Groups(stop.Token));
        var groups = catalog.Groups(default);
        Assert.Same(groups, catalog.Groups(default));
        Assert.NotEqual(catalog.GroupedTag, catalog.Tag);
        Assert.Equal(2, groups.Length);
        Assert.Equal(new[] { ids[0], ids[2] }, groups.Single(g => g.Label == "Home").Ids);
        Assert.Equal(ids[1], Assert.Single(groups.Single(g => g.Label == "home").Ids));
        Assert.DoesNotContain(ids[3], groups.SelectMany(g => g.Ids));
    }

    [Fact]
    public void WarmPollSeesNewSourcesRemapsPruningAndSameSizeReplacements()
    {
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var movie = cache.UpsertRaw("Films", "one", Guid.NewGuid(), new BaseItemDto { Name = "A" }, 0, "Movie");
        var prior = cache.GetEntriesForAvailability();
        Assert.Same(movie, Assert.Single(prior));
        movie.AddSource("two", Guid.NewGuid(), 1);
        Assert.Equal(2, Assert.Single(cache.GetEntriesForAvailability()).SourceCount);
        cache.UpsertRaw("Other", "one", Guid.NewGuid(), new BaseItemDto { Name = "B" }, 0, "Movie");
        Assert.Equal(2, cache.GetEntriesForAvailability().Count());
        cache.ClearMapping("Films");
        Assert.Equal("B", Assert.Single(cache.GetEntriesForAvailability()).Metadata.Name);
        cache.RemapMapping("Other", "Library");
        Assert.Equal("Library", Assert.Single(cache.GetEntriesForAvailability()).MappingName);
        cache.PruneServerSources("Library", "one", []);
        Assert.Empty(cache.GetEntriesForAvailability());
        cache.UpsertRaw("Films", "two", Guid.NewGuid(), new BaseItemDto { Name = "C" }, 0, "Movie");
        Assert.Equal("C", Assert.Single(cache.GetEntriesForAvailability()).Metadata.Name);
        cache.Clear();
        Assert.Empty(cache.GetEntriesForAvailability());
        Assert.Same(movie, Assert.Single(prior));
    }

    [Fact]
    public void AddingOrHidingOneEarlyCardDoesNotRecomputeEveryFollowingLocalId()
    {
        var projection = new CatalogProjection();
        var server = new RemoteServer { Id = "source", Enabled = true, Name = "Room" };
        FederatedCacheEntry New() => new() { Key = Guid.NewGuid().ToString("N"), Sources = [new() { ServerId = server.Id }] };
        var cards = new List<FederatedCacheEntry>();
        for (var n = 0; n < 1000; n++) cards.Add(New());
        var hidden = new HashSet<string>();
        var calls = 0;
        CatalogProjection.Snapshot Poll() => projection.Read(cards, [server], _ => ServerReachability.Online,
            c => { calls++; return Guid.Parse(c.Key); }, hidden);
        var start = Poll();
        Assert.Equal(1000, calls);
        var added = New();
        cards.Insert(1, added);
        var extended = Poll();
        Assert.Equal(1001, calls);
        Assert.Equal(1001, extended.Items.Count);
        Assert.False(start.Items.ContainsKey(added.Key));
        hidden.Add(added.Key);
        var reduced = Poll();
        Assert.Equal(1001, calls);
        Assert.Equal(1000, reduced.Items.Count);
        Assert.DoesNotContain(added.Key, reduced.Items.Keys);
        Assert.Same(reduced, Poll());
        cards[20].ItemType = "Series";
        Assert.NotEqual(reduced.Tag, Poll().Tag);
        Assert.Equal(1002, calls);
    }

    [Fact]
    public void ChangedSecondaryAvailabilityOnlyUpdatesCountsAndStillChecksEveryFallback()
    {
        var projection = new CatalogProjection();
        var first = new RemoteServer { Id = "a", Enabled = true, Name = "First" };
        var second = new RemoteServer { Id = "b", Enabled = true, Name = "Second" };
        var id = Guid.NewGuid();
        var card = new FederatedCacheEntry { Key = "movie", Sources = [new() { ServerId = "a" }, new() { ServerId = "b" }] };
        var states = new Dictionary<string, ServerReachability> { ["a"] = ServerReachability.Online, ["b"] = ServerReachability.Online };
        CatalogProjection.Snapshot Poll() => projection.Read([card], [first, second], host => states[host], _ => id);
        var before = Poll();
        Assert.Equal(first.Name, before.Items[id.ToString("N")]);
        states["b"] = ServerReachability.Offline;
        var after = Poll();
        Assert.Equal(1, after.OfflineSources);
        Assert.NotEqual(before.Tag, after.Tag);
        Assert.Same(before.Items, after.Items);
        Assert.Same(before.UnavailableIds, after.UnavailableIds);
        states["b"] = ServerReachability.Online;
        states["a"] = ServerReachability.Unknown;
        Assert.Equal("Second", Poll().Items[id.ToString("N")]);
        second.Enabled = false;
        Assert.Equal("First", Poll().Items[id.ToString("N")]);
        first.Enabled = false;
        Assert.Equal(id.ToString("N"), Assert.Single(Poll().UnavailableIds));
    }

    [Fact]
    public void AnOlderSlowScanCannotReplaceANewerPublishedSnapshot()
    {
        var projection = new CatalogProjection();
        var peer = new RemoteServer { Id = "a", Enabled = true, Name = "Room" };
        var card = new FederatedCacheEntry { Key = "movie", Sources = [new() { ServerId = "a" }] };
        var id = Guid.NewGuid();
        CatalogProjection.Snapshot Poll() => projection.Read([card], [peer], _ => ServerReachability.Online, _ => id);
        CatalogProjection.Snapshot? updated = null;
        var slow = projection.Read([card], [peer], _ => ServerReachability.Offline, _ =>
        {
            updated = Poll();
            return id;
        });
        Assert.Empty(slow.Items);
        Assert.NotNull(updated);
        Assert.Same(updated, Poll());
        var stop = new System.Threading.CancellationToken(canceled: true);
        Assert.Throws<OperationCanceledException>(() => projection.Read([], [peer], _ => ServerReachability.Online,
            _ => id, cancellationToken: stop));
        Assert.Same(updated, Poll());
    }

    [Fact]
    public void UnchangedPollSkipsIdGenerationAndRevalidatesSourceAndVisibilityChanges()
    {
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var projection = CatalogProjection.For(cache);
        Assert.Same(projection, CatalogProjection.For(cache));
        var a = new RemoteServer { Id = "a", Enabled = true, Name = "First" };
        var b = new RemoteServer { Id = "b", Enabled = true, Name = "Second" };
        var key = Guid.NewGuid().ToString("N");
        var card = new FederatedCacheEntry { Key = key, Sources = [new() { ServerId = a.Id }] };
        var states = new Dictionary<string, ServerReachability> { ["a"] = ServerReachability.Online, ["b"] = ServerReachability.Unknown };
        var entries = new List<FederatedCacheEntry> { card };
        var hidden = new HashSet<string>();
        var computed = 0;
        CatalogProjection.Snapshot Poll() => projection.Read(entries, [a, b], id => states[id],
            e => { computed++; return Guid.Parse(e.Key); }, hidden);

        var initial = Poll();
        Assert.Equal("First", initial.Items[key]);
        Assert.Same(initial, Poll());
        Assert.Equal(1, computed);
        a.Name = "Changed";
        var changed = Poll();
        Assert.NotEqual(initial.Tag, changed.Tag);
        Assert.Equal("Changed", changed.Items[key]);
        Assert.Equal(1, computed);
        Assert.Equal("First", initial.Items[key]);
        states["a"] = ServerReachability.Offline;
        var offline = Poll();
        Assert.Equal(1, offline.OfflineSources);
        Assert.Equal(key, Assert.Single(offline.UnavailableIds));
        card.AddSource(b.Id, Guid.NewGuid(), 2);
        Assert.Equal("Second", Poll().Items[key]);
        b.Privacy.ExpiresUtc = DateTime.UtcNow.AddMinutes(-1);
        Assert.Empty(Poll().Items);
        b.Privacy.ExpiresUtc = null;
        states["a"] = ServerReachability.Online;
        a.Enabled = false;
        Assert.Equal("Second", Poll().Items[key]);
        hidden.Add(card.Key);
        var excluded = Poll();
        Assert.Empty(excluded.Items);
        Assert.Empty(excluded.UnavailableIds);
        hidden.Clear();
        Assert.Equal("Second", Poll().Items[key]);
        entries.Clear();
        var empty = Poll();
        Assert.Empty(empty.Items);
        b.Enabled = false;
        Assert.NotEqual(empty.Tag, Poll().Tag);
        Assert.False(Poll().HasFriends);
    }

    [Fact]
    public void ConditionalRepresentationIncludesFlexFlagsAndNeverCarriesUpstreamIdentity()
    {
        var projection = new CatalogProjection();
        var account = new RemoteServer { Kind = ServerKind.JellyfinAccount, Id = Guid.NewGuid().ToString("N"),
            Name = "Hidden", Url = "https://private.invalid", Enabled = true };
        var id = Guid.NewGuid();
        var source = new FederatedCacheEntry { Key = "movie", Sources = [new() { ServerId = account.Id }] };
        CatalogProjection.Snapshot Poll() => projection.Read([source], [account], _ => ServerReachability.Online, _ => id);
        var first = Poll();
        Assert.True(first.HasFlex);
        Assert.StartsWith("Flex ", first.Items[id.ToString("N")]);
        Assert.Matches("^W/\\\"[a-f0-9]{32}\\\"$", first.Tag);
        account.Enabled = false;
        var next = Poll();
        Assert.NotEqual(first.Tag, next.Tag);
        Assert.False(next.HasFlex);
        Assert.Empty(next.Items);
    }
}
