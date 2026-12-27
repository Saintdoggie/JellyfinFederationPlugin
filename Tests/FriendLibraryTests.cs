using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Jellyfin.Plugin.Federation.Api;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class FriendLibraryTests
{
    private static PluginConfiguration Configuration() => new()
    {
        RemoteServers =
        [
            new() { Id = "a", Name = "First", Enabled = true },
            new() { Id = "b", Name = "Second", Enabled = true },
            new() { Id = "x", Enabled = false },
            new() { Id = "linked", Enabled = true, Linked = true },
            new() { Id = "via", Enabled = true, ViaLinkedServerId = "linked" },
            new() { Id = "flex", Enabled = true, Kind = ServerKind.JellyfinAccount }
        ]
    };

    [Fact]
    public void CountsOnlyImportedCardsAndCountsEachFriendOnce()
    {
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var config = Configuration();
        var library = new Mock<ILibraryManager>();
        var cardIds = new Dictionary<string, Guid>();
        void Add(string title, string server, int? width = null, string kind = "Movie")
        {
            var entry = cache.UpsertByProviderId("QA", "imdb", title, new()
            {
                Name = title,
                MediaStreams = width == null ? null : [new MediaStream { Type = MediaStreamType.Video, Width = width }]
            }, server, Guid.NewGuid(), 0, kind);
            if (title != "unlisted") cardIds.TryAdd(entry.Key, Guid.NewGuid());
            if (title == "hidden") config.HiddenFederatedItemIds.Add(entry.Key);
        }
        Add("both", "a", 3840);
        Add("both", "a", 1920);
        Add("both", "b");
        Add("mine", "a", 1920);
        Add("show", "b", kind: "Series");
        Add("part", "b", kind: "Episode");
        Add("hidden", "a", 3840);
        Add("unlisted", "a");
        foreach (var other in new[] { "flex", "via", "linked", "x", "removed" }) Add(other, other);
        library.Setup(x => x.GetItemIds(It.Is<InternalItemsQuery>(q => q.Tags.Contains("Federated"))))
            .Returns(cardIds.Values.ToList());
        var result = FriendLibrary.Count(config, cache, library.Object, e => cardIds.GetValueOrDefault(e.Key), default);
        Assert.Equal((2, 1, 1), (result.Movies, result.Shows, result.Shared));
        Assert.Equal(2, result.Friends.Length);
        var first = result.Friends.Single(row => row.ServerId == "a");
        var second = result.Friends.Single(row => row.ServerId == "b");
        Assert.Equal((2, 0, 1, 1, 2), (first.Movies, first.Shows, first.Exclusive, first.Movies4K, first.KnownResolution));
        Assert.Equal((1, 1, 1, 0, 0), (second.Movies, second.Shows, second.Exclusive, second.Movies4K, second.KnownResolution));
        var route = typeof(FederationController).GetMethod(nameof(FederationController.GetFriendLibrary))!;
        Assert.Equal("RequiresElevation", route.GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        Assert.Null(route.GetCustomAttribute<AllowAnonymousAttribute>());
    }

    [Fact]
    public void FriendsTabOmitsLocalLinkedDisabledOfflineAndAccountCards()
    {
        FederationLocalOnlyItemsFilter.ResetMemo();
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var config = Configuration();
        var library = new Mock<ILibraryManager>();
        var movies = new List<BaseItem>();
        foreach (var server in config.RemoteServers)
        {
            var card = cache.UpsertRaw("Films", server.Id, Guid.NewGuid(), new(), 0, "Movie");
            movies.Add(new Movie { Id = Guid.NewGuid(), ProviderIds = new() { ["FederationKey"] = card.Key } });
        }
        movies.Add(new Movie { Id = Guid.NewGuid() });
        library.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(movies);
        var filter = new FederationLocalOnlyItemsFilter(library.Object, NullLogger<FederationLocalOnlyItemsFilter>.Instance)
        {
            Settings = () => config, CacheOverride = cache, IsOffline = id => id == "b"
        };
        Assert.Equal(new[] { movies[0].Id }, filter.ItemIdsOnServer(null, null, null, true));
        Assert.Equal(new[] { movies[0].Id, movies[5].Id }, filter.ItemIdsOnServer(null, null, null, true, true));
        filter.IsOffline = _ => false;
        Assert.Equal(movies.Take(2).Select(m => m.Id), filter.ItemIdsOnServer(null, null, null, true));
        FederationLocalOnlyItemsFilter.ResetMemo();
    }

    [Fact]
    public void CatalogPrefersOnlineCopiesAndChecksEachHostOnce()
    {
        var servers = Configuration().RemoteServers;
        var visited = new List<string>();
        ServerReachability State(string id)
        {
            visited.Add(id);
            return id switch { "b" => ServerReachability.Online, "a" => ServerReachability.Unknown, _ => ServerReachability.Offline };
        }
        FederatedCacheEntry Card(params string[] ids) => new()
        {
            Key = Guid.NewGuid().ToString("N"),
            Sources = ids.Select(id => new FederatedSource { ServerId = id }).ToList()
        };
        var one = Card("a", "b");
        var two = Card("x", "a");
        var three = Card("via", "removed");
        var result = CatalogProjection.Build([one, two, three], servers, State, e => Guid.Parse(e.Key));
        Assert.Equal("Second", result.Items[one.Key]);
        Assert.Equal("First", result.Items[two.Key]);
        Assert.Equal(three.Key, Assert.Single(result.UnavailableIds));
        Assert.DoesNotContain("x", visited);
        Assert.Equal(visited.Count, visited.Distinct().Count());
    }
}
