using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Dto;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public partial class FederationSyncServiceTests
{
    [Fact]
    public void EditionCatalogue_OverlappingSeriesFormOneTreeWithMissingEpisodesAndStableParents()
    {
        var (sync, cache, mapping, config, a) = CreateMovieSync(new IndexedPeerHandler());
        mapping.MediaType = "Series";
        config.EnableDedup = true;
        config.DedupProviderIds = ["imdb", "tvdb"];
        var b = new RemoteServer { Enabled = true, Id = "b" };
        var seen = new HashSet<Guid>();
        var method = typeof(FederationSyncService).GetMethod("UpsertRemoteItem", BindingFlags.NonPublic | BindingFlags.Instance)!;
        FederatedCacheEntry? Add(RemoteServer server, BaseItemDto item)
        {
            var entry = (FederatedCacheEntry?)method.Invoke(sync, [mapping, item, server, config, seen, null]);
            if (entry != null) seen.Add(item.Id);
            return entry;
        }

        var alpha = new BaseItemDto { Id = Guid.NewGuid(), Type = BaseItemKind.Series, Name = "Show", ProviderIds = new() { ["Tvdb"] = "14" } };
        var beta = new BaseItemDto { Id = Guid.NewGuid(), Type = BaseItemKind.Series, Name = "Show", ProviderIds = new() { ["Tvdb"] = "14", ["Imdb"] = "tt12" } };
        BaseItemDto Episode(BaseItemDto show, Guid season, int number) => new()
        {
            Id = Guid.NewGuid(), Type = BaseItemKind.Episode, Name = "Episode " + number, SeriesId = show.Id,
            SeasonId = season, ParentIndexNumber = 1, IndexNumber = number, RunTimeTicks = TimeSpan.FromMinutes(20).Ticks
        };
        var sa = Guid.NewGuid();
        var sb = Guid.NewGuid();
        var series = Add(a, alpha)!;
        var ep = Add(a, Episode(alpha, sa, 1))!;
        seen.Clear();
        Assert.Same(series, Add(b, beta));
        var shared = Episode(beta, sb, 1);
        Assert.Same(ep, Add(b, shared));
        var missing = Add(b, Episode(beta, sb, 2))!;
        Assert.Equal(ep.ParentKey, missing.ParentKey);
        Assert.Equal(2, ep.Sources.Count);
        Assert.Equal(4, cache.Count);

        // A stale episode id cannot move the other friend's episode to a different show.
        var other = new BaseItemDto { Id = Guid.NewGuid(), Type = BaseItemKind.Series, Name = "Show", ProviderIds = new() { ["Tvdb"] = "77", ["Imdb"] = "tt12" } };
        var otherSeries = Add(b, other);
        Assert.NotSame(series, otherSeries);
        // The next copy carries the same conflicting first-choice IMDb id.
        // Its unambiguous secondary provider still identifies the second show.
        var third = new RemoteServer { Enabled = true, Id = "c" };
        Assert.Same(otherSeries, Add(third, new BaseItemDto
            { Id = Guid.NewGuid(), Type = BaseItemKind.Series, Name = other.Name, ProviderIds = other.ProviderIds }));
        shared.SeriesId = other.Id;
        shared.SeasonId = Guid.NewGuid();
        var moved = Add(b, shared)!;
        Assert.NotEqual(missing.ParentKey, moved.ParentKey);
        Assert.Equal(missing.ParentKey, ep.ParentKey);
        Assert.Equal(a.Id, Assert.Single(ep.Sources).ServerId);
        var collision = Episode(other, sb, 3);
        Assert.Null(Add(b, collision));
        seen.Clear();
        Assert.Null(Add(b, Episode(beta, sb, 4)));
    }
}
