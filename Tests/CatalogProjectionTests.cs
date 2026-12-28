using System;
using System.Collections.Generic;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class CatalogProjectionTests
{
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
