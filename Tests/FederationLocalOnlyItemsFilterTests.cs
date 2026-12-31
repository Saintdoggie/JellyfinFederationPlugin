using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using BaseItemKind = Jellyfin.Data.Enums.BaseItemKind;

namespace Jellyfin.Plugin.Federation.Tests;

/// <summary>
/// Jellyfin 12 dropped ExcludeItemTags from its items endpoint, so the library
/// "This server" tab's query was silently unfiltered and the browser hid most of
/// each page. These pin the server-side exclusion that replaces it.
/// </summary>
// Real syncs clear the shared browse memo when persistence finishes. Run the
// memo reuse assertions in the same collection as those sync fixtures.
[Collection("PluginInstance")]
public class FederationLocalOnlyItemsFilterTests
{
    [Fact]
    public async Task ArtworkFailureDoesNotDisableOfflineOrHomeRowRules()
    {
        FederationLocalOnlyItemsFilter.ResetMemo();
        var library = new Mock<ILibraryManager>();
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var config = new Configuration.PluginConfiguration { RemoteServers = new()
        {
            new() { Id = "down", Enabled = false },
            new() { Id = "flex", Enabled = true, Kind = Configuration.ServerKind.JellyfinAccount }
        } };
        var offline = Guid.NewGuid();
        var remote = Guid.NewGuid();
        cache.UpsertRaw("Movies", "down", Guid.NewGuid(), new(), 0, "Movie");
        library.Setup(l => l.GetItemIds(It.IsAny<InternalItemsQuery>())).Throws(new InvalidOperationException("image lookup"));
        library.Setup(l => l.GetItemIds(It.Is<InternalItemsQuery>(q => q.Tags.Contains("Federated")))).Returns(new List<Guid> { remote });
        var filter = new FederationLocalOnlyItemsFilter(library.Object, NullLogger<FederationLocalOnlyItemsFilter>.Instance)
            { CacheOverride = cache, Settings = () => config, ItemIdOf = _ => offline };
        var (ctx, _) = await RunAsync("GetItems", "", Array.Empty<Guid>(), library, provided: filter);
        Assert.Contains(offline, (Guid[])ctx.ActionArguments["excludeItemIds"]!);
        var keep = filter.HomeRowRule(null, true)!;
        Assert.False(keep(new() { Id = offline }));
        Assert.False(keep(new() { Id = remote }));
        Assert.True(keep(new() { Id = Guid.NewGuid() }));
        Assert.False(filter.HomeRowRule("unknown-server", false)!(new() { Id = Guid.NewGuid() }));
        FederationLocalOnlyItemsFilter.ResetMemo();
    }

    [Theory]
    [InlineData("TvShows", "GetNextUp", false)]
    [InlineData("Items", "GetResumeItems", true)]
    [InlineData("Items", "GetResumeItems", false)]
    public async Task UnrelatedMissingPosterDoesNotTruncateEpisodePages(string controller, string action, bool typed)
    {
        FederationLocalOnlyItemsFilter.ResetMemo();
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns(new List<Guid>());
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        cache.UpsertRaw("Movies", "flex", Guid.NewGuid(), new(), 0, "Movie");
        var config = new Configuration.PluginConfiguration { RemoteServers = new()
        {
            new() { Id = "flex", Enabled = true, Kind = Configuration.ServerKind.JellyfinAccount }
        } };
        var filter = new FederationLocalOnlyItemsFilter(library.Object, NullLogger<FederationLocalOnlyItemsFilter>.Instance)
            { CacheOverride = cache, Settings = () => config, ItemIdOf = _ => Guid.NewGuid() };
        var descriptor = new ActionDescriptor { RouteValues = new Dictionary<string, string?> { ["controller"] = controller, ["action"] = action } };
        var args = new Dictionary<string, object?> { ["limit"] = 1, ["startIndex"] = 3 };
        if (typed) args["includeItemTypes"] = new[] { Jellyfin.Data.Enums.BaseItemKind.Episode };
        var ctx = new ActionExecutingContext(new ActionContext(new DefaultHttpContext(), new RouteData(), descriptor), new List<IFilterMetadata>(), args, new object());
        var original = new MediaBrowser.Model.Querying.QueryResult<MediaBrowser.Model.Dto.BaseItemDto>(3, 27,
            new List<MediaBrowser.Model.Dto.BaseItemDto> { new() { Id = Guid.NewGuid(), Type = Jellyfin.Data.Enums.BaseItemKind.Episode } });
        var result = new ObjectResult(original);
        await filter.OnActionExecutionAsync(ctx, () => Task.FromResult(new ActionExecutedContext(ctx, new List<IFilterMetadata>(), new object()) { Result = result }));
        Assert.Equal(1, args["limit"]);
        Assert.Same(original, result.Value);
        if (typed || action == "GetNextUp") library.Verify(l => l.GetItemIds(It.IsAny<InternalItemsQuery>()), Times.Never);
        FederationLocalOnlyItemsFilter.ResetMemo();
    }

    [Fact]
    public async Task ResumeFilteringPreservesOffsetsAndConsistentTotalsWhenAnotherSourceIsOffline()
    {
        FederationLocalOnlyItemsFilter.ResetMemo();
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns(new List<Guid>());
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var missing = cache.UpsertRaw("Movies", "flex", Guid.NewGuid(), new(), 0, "Movie");
        cache.UpsertRaw("Movies", "down", Guid.NewGuid(), new(), 0, "Movie");
        var config = new Configuration.PluginConfiguration { RemoteServers = new()
        {
            new() { Id = "flex", Enabled = true, Kind = Configuration.ServerKind.JellyfinAccount },
            new() { Id = "down", Enabled = false }
        } };
        var first = Guid.NewGuid();
        var offline = Guid.NewGuid();
        var filter = new FederationLocalOnlyItemsFilter(library.Object, NullLogger<FederationLocalOnlyItemsFilter>.Instance)
            { CacheOverride = cache, Settings = () => config, ItemIdOf = e => e.Key == missing.Key ? first : offline };
        var rows = new[] { first, Guid.NewGuid(), Guid.NewGuid() };
        var seen = new List<Guid>();
        for (int i = 0; i < rows.Length; i++)
        {
            var descriptor = new ActionDescriptor { RouteValues = new Dictionary<string, string?> { ["controller"] = "Items", ["action"] = "GetResumeItems" } };
            var args = new Dictionary<string, object?> { ["limit"] = 1, ["startIndex"] = i };
            var ctx = new ActionExecutingContext(new ActionContext(new DefaultHttpContext(), new RouteData(), descriptor), new List<IFilterMetadata>(), args, new object());
            var result = new ObjectResult(null);
            await filter.OnActionExecutionAsync(ctx, () =>
            {
                var items = rows.Skip(i).Take((int)args["limit"]!).Select(id => new MediaBrowser.Model.Dto.BaseItemDto { Id = id }).ToList();
                result.Value = new MediaBrowser.Model.Querying.QueryResult<MediaBrowser.Model.Dto.BaseItemDto>(i, rows.Length, items);
                return Task.FromResult(new ActionExecutedContext(ctx, new List<IFilterMetadata>(), new object()) { Result = result });
            });
            var page = (MediaBrowser.Model.Querying.QueryResult<MediaBrowser.Model.Dto.BaseItemDto>)result.Value!;
            Assert.Equal(rows.Length, page.TotalRecordCount);
            seen.AddRange(page.Items.Select(x => x.Id));
        }
        Assert.Equal(rows.Skip(1), seen);
        FederationLocalOnlyItemsFilter.ResetMemo();
    }

    [Fact]
    public async Task FlexOnlyMoviesAndShowsWithoutRealCoversAreExcludedBeforeAnySort()
    {
        FederationLocalOnlyItemsFilter.ResetMemo();
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var config = new Configuration.PluginConfiguration { RemoteServers = new()
        {
            new() { Id = "flex", Kind = Configuration.ServerKind.JellyfinAccount, Enabled = true },
            new() { Id = "friend", Kind = Configuration.ServerKind.Jellyfin, Enabled = true }
        } };
        var ids = new Dictionary<string, Guid>();
        Guid Add(string key, string kind, string source)
        {
            var e = cache.UpsertByProviderId("QA", "imdb", key, new MediaBrowser.Model.Dto.BaseItemDto { Name = key }, source, Guid.NewGuid(), 0, kind);
            if (!ids.ContainsKey(e.Key)) ids[e.Key] = Guid.NewGuid();
            return ids[e.Key];
        }
        var placeholder = Add("one", "Movie", "flex");
        var missing = Add("two", "Series", "flex");
        var covered = Add("three", "Movie", "flex");
        var shared = Add("four", "Movie", "flex");
        Add("four", "Movie", "friend");
        Add("five", "Episode", "flex");
        Add("six", "Season", "flex");
        Add("seven", "Movie", "friend");
        var local = Guid.NewGuid();
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery q) =>
            q.HasAnyProviderId?.ContainsKey("FederationPrimaryImageTag") == true ? new List<Guid> { placeholder, shared, local }
                : new List<Guid> { placeholder, covered });
        var filter = new FederationLocalOnlyItemsFilter(library.Object, NullLogger<FederationLocalOnlyItemsFilter>.Instance)
            { CacheOverride = cache, Settings = () => config, ItemIdOf = e => ids[e.Key] };
        foreach (var sort in new[] { "SortName", "DateCreated", "CommunityRating", "Random" })
        {
            var args = new Dictionary<string, object?> { ["excludeItemIds"] = new[] { local }, ["startIndex"] = 5, ["limit"] = 2 };
            await RunAsync("GetItems", "?SortBy=" + sort, Array.Empty<Guid>(), library, args, cache, config, filter);
            Assert.True(new HashSet<Guid> { local, placeholder, missing }.SetEquals((Guid[])args["excludeItemIds"]!));
            Assert.Equal(5, args["startIndex"]);
            Assert.Equal(2, args["limit"]);
        }
        var row = filter.HomeRowRule(null, false);
        Assert.NotNull(row);
        Assert.False(row(new() { Id = placeholder }));
        Assert.True(row(new() { Id = shared }));
        Assert.True(row(new() { Id = Guid.NewGuid(), SeriesId = missing }));
        library.Verify(l => l.GetItemIds(It.IsAny<InternalItemsQuery>()), Times.Exactly(2));
        FederationLocalOnlyItemsFilter.ResetMemo();
    }

    [Theory]
    [InlineData("Federated", true)]
    [InlineData("federated", true)]
    [InlineData("Kids,Federated", true)]
    [InlineData("Kids|Federated", true)]
    [InlineData("Kids", false)]
    [InlineData("FederatedX", false)]
    [InlineData("", false)]
    public void AsksForLocalOnly_MatchesTheMarkerTagOnly(string value, bool expected)
        => Assert.Equal(expected, FederationLocalOnlyItemsFilter.AsksForLocalOnly(new[] { value }));

    [Fact]
    public void MergeExcluded_KeepsTheQuerysOwnExclusions()
    {
        var own = Guid.NewGuid();
        var federated = Guid.NewGuid();

        Assert.Equal(new[] { own, federated }, FederationLocalOnlyItemsFilter.MergeExcluded(new[] { own }, new[] { federated, own }));
        Assert.Equal(new[] { federated }, FederationLocalOnlyItemsFilter.MergeExcluded(null, new[] { federated }));
    }

    [Theory]
    [InlineData("GetItems")]
    [InlineData("GetItemsByUserIdLegacy")]
    public async Task LocalOnlyQuery_ExcludesEveryFederatedItem(string action)
    {
        var federated = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var (context, nextCalled) = await RunAsync(action, "?ExcludeItemTags=Federated", federated);

        Assert.True(nextCalled);
        Assert.Equal(federated, (Guid[])context.ActionArguments["excludeItemIds"]!);
    }

    [Fact]
    public async Task LargeLocalTab_OnlyExcludesMatchingKinds_AndKeepsCallerFilters()
    {
        var movie = Guid.NewGuid();
        var original = Guid.NewGuid();
        var tagged = Enumerable.Range(0, 37000).Select(_ => Guid.NewGuid()).Append(movie).ToList();
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery q) =>
            q.IncludeItemTypes.Contains(Jellyfin.Data.Enums.BaseItemKind.Movie)
                ? new List<Guid> { movie, original, Guid.NewGuid() } : tagged);
        var args = new Dictionary<string, object?> { ["excludeItemIds"] = new[] { original }, ["ids"] = Array.Empty<Guid>(),
            ["includeItemTypes"] = new[] { Jellyfin.Data.Enums.BaseItemKind.Movie } };
        await RunAsync("GetItems", "?ExcludeItemTags=Federated", Array.Empty<Guid>(), library, args);
        Assert.Equal(2, ((Guid[])args["excludeItemIds"]!).Length);
        Assert.Equal(new[] { original, movie }, (Guid[])args["excludeItemIds"]!);
    }

    [Fact]
    public async Task LargeLocalTab_UsesSmallComplementForEpisodes_OrNarrowsExplicitIds()
    {
        var local = Guid.NewGuid();
        var tagged = Enumerable.Range(0, 37000).Select(_ => Guid.NewGuid()).ToList();
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery q) =>
            q.Tags.Contains("Federated") ? tagged : tagged.Append(local).ToList());
        foreach (var ids in new[] { Array.Empty<Guid>(), new[] { tagged[0], local }, new[] { tagged[1] } })
        {
            var args = new Dictionary<string, object?> { ["excludeItemIds"] = Array.Empty<Guid>(), ["ids"] = ids,
                ["includeItemTypes"] = new[] { Jellyfin.Data.Enums.BaseItemKind.Episode } };
            await RunAsync("GetItemsByUserIdLegacy", "?ExcludeItemTags=Federated", Array.Empty<Guid>(), library, args);
            Assert.Empty((Guid[])args["excludeItemIds"]!);
            Assert.Equal(ids.Length == 1 ? FederationLocalOnlyItemsFilter.NoMatch : local, Assert.Single((Guid[])args["ids"]!));
        }
    }

    [Fact]
    public void LargeOfflineList_StaysBoundedAndFiltersBothSidesWithoutLosingCallerExclusions()
    {
        var all = Enumerable.Range(0, 75000).Select(_ => Guid.NewGuid()).ToList();
        var ownExclusion = new[] { all[^1] };
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns(all);
        var filter = new FederationLocalOnlyItemsFilter(library.Object, NullLogger<FederationLocalOnlyItemsFilter>.Instance);
        var args = new Dictionary<string, object?> { ["ids"] = Array.Empty<Guid>(), ["excludeItemIds"] = all.Take(37000).Concat(ownExclusion).ToArray() };
        var keep = filter.BoundLibraryFilter(args, null, ownExclusion);
        Assert.NotNull(keep);
        Assert.False(keep(all[0]));
        Assert.False(keep(all[^1]));
        Assert.True(keep(all[37000]));
        Assert.Same(ownExclusion, args["excludeItemIds"]);
        Assert.Empty((Guid[])args["ids"]!);
    }

    [Fact]
    public void LargeOriginList_UsesSmallExclusionAndChecksOriginInResponse()
    {
        var all = Enumerable.Range(0, 33000).Select(_ => Guid.NewGuid()).ToList();
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns(all);
        var filter = new FederationLocalOnlyItemsFilter(library.Object, NullLogger<FederationLocalOnlyItemsFilter>.Instance);
        var args = new Dictionary<string, object?> { ["ids"] = all.Skip(1).ToArray(), ["excludeItemIds"] = Array.Empty<Guid>() };
        var keep = filter.BoundLibraryFilter(args, null, null);
        Assert.Equal(new[] { all[0] }, (Guid[])args["excludeItemIds"]!);
        Assert.Empty((Guid[])args["ids"]!);
        Assert.NotNull(keep);
        Assert.False(keep(Guid.NewGuid()));
        Assert.True(keep(all[1]));
    }

    [Fact]
    public void LargeCallerSelection_SkipsComplementThatDoesNotFitAlongsideCallerIds()
    {
        var all = Enumerable.Range(0, 33000).Select(_ => Guid.NewGuid()).ToList();
        var callerIds = all.Take(22000).ToArray();
        var callerExclusions = new[] { callerIds[0] };
        var pluginExclusion = callerIds[1];
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns(all);
        var filter = new FederationLocalOnlyItemsFilter(library.Object, NullLogger<FederationLocalOnlyItemsFilter>.Instance);
        var args = new Dictionary<string, object?>
        {
            ["ids"] = callerIds,
            ["excludeItemIds"] = new[] { callerExclusions[0], pluginExclusion }
        };

        var keep = filter.BoundLibraryFilter(args, callerIds, callerExclusions);

        Assert.Same(callerIds, args["ids"]);
        Assert.Same(callerExclusions, args["excludeItemIds"]);
        Assert.NotNull(keep);
        Assert.False(keep(callerExclusions[0]));
        Assert.False(keep(pluginExclusion));
        Assert.False(keep(all[^1]));
        Assert.True(keep(callerIds[2]));
    }

    [Fact]
    public async Task OrdinaryQueryOrOtherAction_IsUntouched()
    {
        var federated = new[] { Guid.NewGuid() };

        var (plain, _) = await RunAsync("GetItems", "?ParentId=1", federated);
        Assert.Empty((Guid[])plain.ActionArguments["excludeItemIds"]!);

        var (other, _) = await RunAsync("GetResumeItems", "?ExcludeItemTags=Federated", federated);
        Assert.Empty((Guid[])other.ActionArguments["excludeItemIds"]!);
    }

    [Fact]
    public async Task LibraryFailure_LeavesTheRequestAlone()
    {
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemIds(It.IsAny<InternalItemsQuery>())).Throws(new InvalidOperationException());
        var (context, nextCalled) = await RunAsync("GetItems", "?ExcludeItemTags=Federated", Array.Empty<Guid>(), library);

        Assert.True(nextCalled);
        Assert.Empty((Guid[])context.ActionArguments["excludeItemIds"]!);
    }

    [Fact]
    public void NarrowTo_KeepsTheQuerysOwnIds_AndIsNeverEmpty()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        Assert.Equal(new[] { a, b }, FederationLocalOnlyItemsFilter.NarrowTo(null, new[] { a, b }));
        Assert.Equal(new[] { b }, FederationLocalOnlyItemsFilter.NarrowTo(new[] { b, Guid.NewGuid() }, new[] { a, b }));

        // An empty id list would mean "no filter" to Jellyfin and show every title.
        Assert.Equal(new[] { FederationLocalOnlyItemsFilter.NoMatch }, FederationLocalOnlyItemsFilter.NarrowTo(null, Array.Empty<Guid>()));
        Assert.Equal(new[] { FederationLocalOnlyItemsFilter.NoMatch }, FederationLocalOnlyItemsFilter.NarrowTo(new[] { Guid.NewGuid() }, new[] { a }));
    }

    /// <summary>
    /// A server's tab used to hide cards in the browser, page by page. The server
    /// now answers it, and a title owned here that the server also has belongs
    /// to its tab although its one card is the own one.
    /// </summary>
    [Fact]
    public async Task ServerTabQuery_IsHeldToThatServersTitles_IncludingOwnedOnes()
    {
        FederationLocalOnlyItemsFilter.ResetMemo();
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "federation-origin-test-" + Guid.NewGuid() + ".json");
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        cache.Initialize(path);
        MediaBrowser.Model.Dto.BaseItemDto Dto(string name, string imdb) => new()
        {
            Name = name,
            Type = Jellyfin.Data.Enums.BaseItemKind.Movie,
            ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["imdb"] = imdb }
        };
        var fromVps = cache.UpsertByProviderId("Movies", "imdb", "tt1", Dto("Only there", "tt1"), "vps", Guid.NewGuid(), 0, "Movie");
        var fromFriend = cache.UpsertByProviderId("Movies", "imdb", "tt2", Dto("Friend's", "tt2"), "friend", Guid.NewGuid(), 0, "Movie");
        cache.UpsertByProviderId("Movies", "imdb", "tt3", Dto("Owned and there", "tt3"), "vps", Guid.NewGuid(), 0, "Movie");

        Movie Item(string? federationKey, string? imdb)
        {
            var movie = new Movie { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) };
            if (federationKey != null) { movie.ProviderIds["FederationKey"] = federationKey; }
            if (imdb != null) { movie.ProviderIds["imdb"] = imdb; }
            return movie;
        }

        var shownFromVps = Item(fromVps.Key, "tt1");
        var shownFromFriend = Item(fromFriend.Key, "tt2");
        var ownedAlsoOnVps = Item(null, "tt3");
        var ownedOnlyHere = Item(null, "tt4");
        var parent = Guid.NewGuid();
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.Recursive && q.ParentId == parent)))
            .Returns(new List<BaseItem> { shownFromVps, shownFromFriend, ownedAlsoOnVps, ownedOnlyHere });

        var config = new Jellyfin.Plugin.Federation.Configuration.PluginConfiguration
        {
            RemoteServers = new List<Jellyfin.Plugin.Federation.Configuration.RemoteServer>
            {
                new() { Id = "vps", Name = "ubuntu-vps", Enabled = true },
                new() { Id = "friend", Name = "Friend", Enabled = true }
            },
            LibraryMappings = new List<Jellyfin.Plugin.Federation.Configuration.LibraryMapping>
            {
                new() { LocalLibraryName = "Movies", Enabled = true }
            }
        };

        var arguments = new Dictionary<string, object?>
        {
            ["excludeItemIds"] = Array.Empty<Guid>(),
            ["ids"] = Array.Empty<Guid>(),
            ["parentId"] = (Guid?)parent,
            ["includeItemTypes"] = new[] { Jellyfin.Data.Enums.BaseItemKind.Movie },
            ["startIndex"] = (int?)200
        };
        var (context, nextCalled) = await RunAsync("GetItems", "?federationOrigin=Ubuntu-VPS", Array.Empty<Guid>(), library, arguments, cache, config);

        Assert.True(nextCalled);
        Assert.Equal(new[] { shownFromVps.Id, ownedAlsoOnVps.Id }, (Guid[])context.ActionArguments["ids"]!);
        Assert.Equal(0, context.ActionArguments["startIndex"]);
        Assert.Empty((Guid[])context.ActionArguments["excludeItemIds"]!);

        // A name no enabled server has shows nothing rather than everything.
        var (unknown, _) = await RunAsync("GetItems", "?federationOrigin=Nobody", Array.Empty<Guid>(), library, new Dictionary<string, object?> { ["ids"] = Array.Empty<Guid>() }, cache, config);
        Assert.Equal(new[] { FederationLocalOnlyItemsFilter.NoMatch }, (Guid[])unknown.ActionArguments["ids"]!);

        // Not a library list: untouched.
        var (other, _) = await RunAsync("GetResumeItems", "?federationOrigin=Ubuntu-VPS", Array.Empty<Guid>(), library, new Dictionary<string, object?> { ["ids"] = Array.Empty<Guid>() }, cache, config);
        Assert.Empty((Guid[])other.ActionArguments["ids"]!);
    }

    /// <summary>
    /// Titles of an offline server used to be hidden by the browser after the page
    /// had been filled, which left short pages. The server leaves them out.
    /// </summary>
    [Fact]
    public async Task NativeMovieAndExplicitPagesIgnoreThousandsOfUnrelatedOfflineEpisodes()
    {
        FederationLocalOnlyItemsFilter.ResetMemo();
        var library = new Mock<ILibraryManager>(MockBehavior.Strict);
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var config = new Configuration.PluginConfiguration { RemoteServers =
            [new() { Id = "down", Enabled = false }, new() { Id = "up", Enabled = true }] };
        Guid Add(string kind)
        {
            var id = Guid.NewGuid();
            cache.UpsertRaw("Mixed", "down", id, new() { Id = id }, 0, kind);
            return id;
        }
        var movie = Add("Movie");
        var external = Add("ExternalMovie");
        var show = Add("Series");
        var album = Add("MusicAlbum");
        var episode = Add("Episode");
        var episodes = Enumerable.Range(0, 12000).Select(_ => Add("Episode")).Append(episode).ToList();
        var caller = Guid.NewGuid();
        int reads = 0;
        var filter = new FederationLocalOnlyItemsFilter(library.Object, NullLogger<FederationLocalOnlyItemsFilter>.Instance)
        {
            CacheOverride = cache, Settings = () => config,
            ItemIdOf = entry => { reads++; return entry.SingleSource()!.RemoteItemId; }
        };
        async Task Check(BaseItemKind[] include, BaseItemKind[] exclude, Guid[] selected, params Guid[] expected)
        {
            var args = new Dictionary<string, object?>
            {
                ["ids"] = selected, ["excludeItemIds"] = new[] { caller },
                ["includeItemTypes"] = include, ["excludeItemTypes"] = exclude, ["startIndex"] = 12, ["limit"] = 6
            };
            await RunAsync("GetItems", "", [], library, args, provided: filter);
            Assert.Same(selected, args["ids"]);
            Assert.Equal(12, args["startIndex"]);
            Assert.Equal(6, args["limit"]);
            Assert.Equal(expected.Append(caller).Order(), ((Guid[])args["excludeItemIds"]!).Order());
        }
        await Check([BaseItemKind.Movie], [], [], movie, external);
        await Check([BaseItemKind.Series, BaseItemKind.Movie, BaseItemKind.Episode],
            [BaseItemKind.Episode, BaseItemKind.MusicAlbum], [], movie, external, show);
        await Check([], [BaseItemKind.Episode, BaseItemKind.Movie], [], show, album);
        await Check([], [], [Guid.NewGuid(), episode], episode);
        await Check([BaseItemKind.Audio], [], []);
        library.Verify(l => l.GetItemIds(It.IsAny<InternalItemsQuery>()), Times.Never);

        // Home rows must retain parent visibility and avoid rebuilding an ID
        // set per row. A single copy of this set would already exceed 256 KiB.
        var card = new MediaBrowser.Model.Dto.BaseItemDto { Id = Guid.NewGuid(), SeriesId = show };
        Assert.False(filter.HomeRowRule(null, false, false)!(card));
        card.SeriesId = null;
        card.AlbumId = album;
        Assert.False(filter.HomeRowRule(null, false, false)!(card));
        card.AlbumId = null;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10; i++)
            if (!filter.HomeRowRule(null, false, false)!(card)) throw new InvalidOperationException("Local card hidden");
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 256 * 1024, $"Ten warm rows allocated {allocated} bytes");
        Assert.Equal(12005, reads);

        // Even a matching 12,001-ID predicate must fit SQLite's parameter
        // budget. Include just the surviving local ID and keep caller exclusions.
        var local = Guid.NewGuid();
        episodes.AddRange([caller, local]);
        library.Setup(l => l.GetItemIds(It.Is<InternalItemsQuery>(q =>
            q.IncludeItemTypes.Contains(BaseItemKind.Episode)))).Returns(episodes);
        var pageArgs = new Dictionary<string, object?>
        {
            ["includeItemTypes"] = new[] { BaseItemKind.Episode },
            ["ids"] = Array.Empty<Guid>(), ["excludeItemIds"] = new[] { caller }
        };
        await RunAsync("GetItems", "", [], library, pageArgs, provided: filter);
        Assert.Equal(local, Assert.Single((Guid[])pageArgs["ids"]!));
        Assert.Equal(caller, Assert.Single((Guid[])pageArgs["excludeItemIds"]!));
        FederationLocalOnlyItemsFilter.ResetMemo();
    }

    [Theory]
    [InlineData(0, 3, 3)]
    [InlineData(2, 5, 5)]
    [InlineData(0, 2, 1)]
    public async Task SearchCanIgnoreRequestedIdsWithoutLosingOfflineFilteringOrTheLastPage(int start, int total, int expectedTotal)
    {
        FederationLocalOnlyItemsFilter.ResetMemo();
        var local = Guid.NewGuid();
        var offline = Guid.NewGuid();
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        cache.UpsertRaw("Shows", "down", offline, new() { Id = offline }, 0, "Episode");
        var config = new Configuration.PluginConfiguration { RemoteServers = [new() { Id = "down", Enabled = false }] };
        var filter = new FederationLocalOnlyItemsFilter(Mock.Of<ILibraryManager>(), NullLogger<FederationLocalOnlyItemsFilter>.Instance)
        {
            CacheOverride = cache, Settings = () => config, ItemIdOf = entry => entry.SingleSource()!.RemoteItemId
        };
        var http = new DefaultHttpContext();
        http.Request.QueryString = new QueryString("?searchTerm=example");
        var descriptor = new ActionDescriptor { RouteValues = new Dictionary<string, string?> { ["controller"] = "Items", ["action"] = "GetItems" } };
        var args = new Dictionary<string, object?>
        {
            ["ids"] = new[] { local }, ["excludeItemIds"] = Array.Empty<Guid>(), ["includeItemTypes"] = new[] { BaseItemKind.Movie },
            ["startIndex"] = start, ["limit"] = 2
        };
        var ctx = new ActionExecutingContext(new ActionContext(http, new RouteData(), descriptor), new List<IFilterMetadata>(), args, new object());
        var result = new ObjectResult(new MediaBrowser.Model.Querying.QueryResult<MediaBrowser.Model.Dto.BaseItemDto>(start, total,
            new List<MediaBrowser.Model.Dto.BaseItemDto> { new() { Id = offline }, new() { Id = local } }));
        await filter.OnActionExecutionAsync(ctx, () => Task.FromResult(new ActionExecutedContext(ctx, new List<IFilterMetadata>(), new object()) { Result = result }));
        Assert.Empty((Guid[])args["excludeItemIds"]!);
        var page = Assert.IsType<MediaBrowser.Model.Querying.QueryResult<MediaBrowser.Model.Dto.BaseItemDto>>(result.Value);
        Assert.Equal(start, page.StartIndex);
        Assert.Equal(expectedTotal, page.TotalRecordCount);
        Assert.Equal(local, Assert.Single(page.Items).Id);
        FederationLocalOnlyItemsFilter.ResetMemo();
    }

    [Fact]
    public async Task ConcurrentNativeRowsShareOneColdScanAndRetryFailedScans()
    {
        FederationLocalOnlyItemsFilter.ResetMemo();
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var config = new Configuration.PluginConfiguration { RemoteServers = [new() { Id = "down", Enabled = true }] };
        var movie = Guid.NewGuid();
        cache.UpsertRaw("Movies", "down", movie, new(), 0, "Movie");
        int reads = 0;
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var filter = new FederationLocalOnlyItemsFilter(Mock.Of<ILibraryManager>(), NullLogger<FederationLocalOnlyItemsFilter>.Instance)
        {
            CacheOverride = cache, Settings = () => config, IsOffline = _ => true,
            ItemIdOf = _ =>
            {
                Interlocked.Increment(ref reads);
                started.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                return movie;
            }
        };
        var first = Task.Run(filter.UnavailableItemIds);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // The second request reads the memo before checking live status.
        // Unblock the first scan only after this second request arrives.
        filter.IsOffline = _ => { release.Set(); return true; };
        var second = filter.UnavailableItemIds();
        Assert.Same(await first, second);
        Assert.Equal(movie, Assert.Single(second));
        Assert.Equal(1, reads);

        FederationLocalOnlyItemsFilter.ResetMemo();
        filter.ItemIdOf = _ => throw new InvalidOperationException("Interrupted lookup");
        Assert.Throws<InvalidOperationException>(() => filter.UnavailableItemIds());
        filter.ItemIdOf = _ => movie;
        Assert.Equal(movie, Assert.Single(filter.UnavailableItemIds()));
        FederationLocalOnlyItemsFilter.ResetMemo();
    }

    [Fact]
    public async Task InFlightScanCannotReplaceThePostSyncIndex()
    {
        FederationLocalOnlyItemsFilter.ResetMemo();
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var config = new Configuration.PluginConfiguration { RemoteServers =
            [new() { Id = "down", Enabled = false }, new() { Id = "up", Enabled = true }] };
        var movie = Guid.NewGuid();
        var entry = cache.UpsertRaw("Movies", "down", movie, new(), 0, "Movie");
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var filter = new FederationLocalOnlyItemsFilter(Mock.Of<ILibraryManager>(), NullLogger<FederationLocalOnlyItemsFilter>.Instance)
        {
            CacheOverride = cache, Settings = () => config,
            ItemIdOf = _ =>
            {
                started.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                return movie;
            }
        };
        var first = Task.Run(filter.UnavailableItemIds);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        entry.AddSource("up", Guid.NewGuid(), 1);
        FederationLocalOnlyItemsFilter.ResetMemo();
        var fresh = filter.UnavailableItemIds();
        release.Set();
        Assert.Equal(movie, Assert.Single(await first));
        Assert.Empty(fresh);
        Assert.Same(fresh, filter.UnavailableItemIds());
        FederationLocalOnlyItemsFilter.ResetMemo();
    }

    [Fact]
    public void OfflineMemoTracksChangingHostsAndDoesNotOutliveSyncInvalidation()
    {
        FederationLocalOnlyItemsFilter.ResetMemo();
        try
        {
            var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
            var one = cache.UpsertRaw("Movies", "one", Guid.NewGuid(), new(), 0, "Movie");
            var two = cache.UpsertRaw("Movies", "two", Guid.NewGuid(), new(), 0, "Movie");
            var config = new Configuration.PluginConfiguration { RemoteServers =
                [new() { Id = "one", Enabled = true }, new() { Id = "two", Enabled = true }] };
            var id1 = Guid.NewGuid();
            var id2 = Guid.NewGuid();
            var down = "two";
            var lookups = 0;
            var filter = new FederationLocalOnlyItemsFilter(Mock.Of<ILibraryManager>(), NullLogger<FederationLocalOnlyItemsFilter>.Instance)
            {
                CacheOverride = cache, Settings = () => config, IsOffline = id => id == down,
                ItemIdOf = entry => { lookups++; return entry.Key == one.Key ? id1 : id2; }
            };

            Assert.Equal(id2, Assert.Single(filter.UnavailableItemIds()));
            Assert.Equal(id2, Assert.Single(filter.UnavailableItemIds()));
            Assert.Equal(1, lookups);
            down = "one";
            Assert.Equal(id1, Assert.Single(filter.UnavailableItemIds()));
            down = "";
            Assert.Empty(filter.UnavailableItemIds());
            config.RemoteServers[1].Enabled = false;
            Assert.Equal(id2, Assert.Single(filter.UnavailableItemIds()));
            two.AddSource("one", Guid.NewGuid(), 1);
            FederationLocalOnlyItemsFilter.ResetMemo();
            Assert.Empty(filter.UnavailableItemIds());
        }
        finally { FederationLocalOnlyItemsFilter.ResetMemo(); }
    }

    [Fact]
    public void OfflineServersTitles_AreLeftOutOfLibraryQueries_ButNotUncheckedOnes()
    {
        FederationLocalOnlyItemsFilter.ResetMemo();
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "federation-offline-test-" + Guid.NewGuid() + ".json");
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        cache.Initialize(path);
        MediaBrowser.Model.Dto.BaseItemDto Dto(string name, string imdb) => new()
        {
            Name = name,
            Type = Jellyfin.Data.Enums.BaseItemKind.Movie,
            ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["imdb"] = imdb }
        };
        var onlyOffline = cache.UpsertByProviderId("Movies", "imdb", "tt1", Dto("Only on the offline one", "tt1"), "down", Guid.NewGuid(), 0, "Movie");
        var both = cache.UpsertByProviderId("Movies", "imdb", "tt2", Dto("On both", "tt2"), "down", Guid.NewGuid(), 0, "Movie");
        cache.UpsertByProviderId("Movies", "imdb", "tt2", Dto("On both", "tt2"), "up", Guid.NewGuid(), 1, "Movie");
        var onlyOff = cache.UpsertByProviderId("Movies", "imdb", "tt3", Dto("On the switched-off one", "tt3"), "off", Guid.NewGuid(), 0, "Movie");
        var unchecked_ = cache.UpsertByProviderId("Movies", "imdb", "tt4", Dto("Not checked yet", "tt4"), "new", Guid.NewGuid(), 0, "Movie");
        var movie = new MediaBrowser.Model.Dto.BaseItemDto { Name = "Grouped", ProductionYear = 2010, RunTimeTicks = TimeSpan.FromMinutes(90).Ticks };
        var grouped = cache.UpsertByProviderId("Movies", "imdb", "tt5", movie, "down", Guid.NewGuid(), 0, "Movie");
        cache.UpsertRaw("Movies", "up", Guid.NewGuid(), movie, 1, "Movie");
        cache.GroupMovieCopies("Movies", cache.GetEntriesForMapping("Movies").ToList(), new(), true);
        var ids = new Dictionary<FederatedCacheEntry, Guid>
        {
            [onlyOffline] = Guid.NewGuid(), [both] = Guid.NewGuid(), [onlyOff] = Guid.NewGuid(), [unchecked_] = Guid.NewGuid(), [grouped] = Guid.NewGuid()
        };
        var config = new Jellyfin.Plugin.Federation.Configuration.PluginConfiguration
        {
            RemoteServers = new List<Jellyfin.Plugin.Federation.Configuration.RemoteServer>
            {
                new() { Id = "down", Name = "Down", Enabled = true },
                new() { Id = "up", Name = "Up", Enabled = true },
                new() { Id = "off", Name = "Off", Enabled = false },
                new() { Id = "new", Name = "New", Enabled = true }
            }
        };
        var filter = new FederationLocalOnlyItemsFilter(new Mock<ILibraryManager>().Object, NullLogger<FederationLocalOnlyItemsFilter>.Instance)
        {
            CacheOverride = cache,
            Settings = () => config,
            IsOffline = id => id == "down",
            ItemIdOf = entry => ids[entry]
        };

        Assert.Equal(new[] { ids[onlyOffline], ids[onlyOff] }.OrderBy(g => g), filter.UnavailableItemIds().OrderBy(g => g));

        // Everybody up: nothing is added to any query.
        FederationLocalOnlyItemsFilter.ResetMemo();
        config.RemoteServers[2].Enabled = true;
        filter.IsOffline = _ => false;
        Assert.Empty(filter.UnavailableItemIds());
        FederationLocalOnlyItemsFilter.ResetMemo();
        try { System.IO.File.Delete(path); } catch (System.IO.IOException) { }
    }

    /// <summary>
    /// The home page's rows have no id list to narrow, so the answer is narrowed:
    /// more is asked for, the row keeps only what the chosen tab holds (an episode
    /// goes by its show) and is cut back to the asked length.
    /// </summary>
    [Fact]
    public async Task HomeRows_AreNarrowedOnTheServer_ForServerTabAndThisServerTab()
    {
        FederationLocalOnlyItemsFilter.ResetMemo();
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "federation-home-test-" + Guid.NewGuid() + ".json");
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        cache.Initialize(path);
        var fromVps = cache.UpsertByProviderId("Movies", "imdb", "tt1", new MediaBrowser.Model.Dto.BaseItemDto
        {
            Name = "Only there",
            Type = Jellyfin.Data.Enums.BaseItemKind.Movie,
            ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["imdb"] = "tt1" }
        }, "vps", Guid.NewGuid(), 0, "Movie");
        var vpsShow = new Movie { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["FederationKey"] = fromVps.Key, ["imdb"] = "tt1" } };
        var own = new Movie { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["imdb"] = "tt9" } };
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(new List<BaseItem> { vpsShow, own });
        library.Setup(l => l.GetItemIds(It.Is<InternalItemsQuery>(q => q.Tags.SequenceEqual(new[] { "Federated" }) && q.Recursive)))
            .Returns(new List<Guid> { vpsShow.Id });
        var config = new Jellyfin.Plugin.Federation.Configuration.PluginConfiguration
        {
            RemoteServers = new List<Jellyfin.Plugin.Federation.Configuration.RemoteServer> { new() { Id = "vps", Name = "ubuntu-vps", Enabled = true } },
            LibraryMappings = new List<Jellyfin.Plugin.Federation.Configuration.LibraryMapping> { new() { LocalLibraryName = "Movies", Enabled = true } }
        };
        var filter = new FederationLocalOnlyItemsFilter(library.Object, NullLogger<FederationLocalOnlyItemsFilter>.Instance) { CacheOverride = cache, Settings = () => config };
        filter.ItemIdOf = _ => Guid.NewGuid();

        MediaBrowser.Model.Dto.BaseItemDto Card(Guid id, Guid? series = null) => new() { Id = id, SeriesId = series };
        var episodeOfVps = Card(Guid.NewGuid(), vpsShow.Id);
        var ownEpisode = Card(Guid.NewGuid(), own.Id);
        var row = new List<MediaBrowser.Model.Dto.BaseItemDto> { Card(own.Id), Card(vpsShow.Id), ownEpisode, episodeOfVps, Card(vpsShow.Id), Card(vpsShow.Id) };

        async Task<(object? Value, object? Limit)> Ask(string controller, string action, string query, object value, int? limit)
        {
            var http = new DefaultHttpContext();
            http.Request.QueryString = new QueryString(query);
            var descriptor = new ActionDescriptor { RouteValues = new Dictionary<string, string?> { ["controller"] = controller, ["action"] = action } };
            var arguments = new Dictionary<string, object?> { ["limit"] = limit };
            var context = new ActionExecutingContext(new ActionContext(http, new RouteData(), descriptor), new List<IFilterMetadata>(), arguments, new object());
            var result = new Microsoft.AspNetCore.Mvc.ObjectResult(value);
            await filter.OnActionExecutionAsync(context, () => Task.FromResult(new ActionExecutedContext(context, new List<IFilterMetadata>(), new object()) { Result = result }));
            return (result.Value, arguments["limit"]);
        }

        // The server's tab: its titles and its shows' episodes, cut to the 3 asked for; 60 were asked of Jellyfin.
        var (latest, widened) = await Ask("UserLibrary", "GetLatestMedia", "?federationOrigin=Ubuntu-VPS", row, 3);
        Assert.Equal(60, widened);
        Assert.Equal(new[] { vpsShow.Id, episodeOfVps.Id, vpsShow.Id }, ((IEnumerable<MediaBrowser.Model.Dto.BaseItemDto>)latest!).Select(d => d.Id));

        // "This server": nothing shown from another server, in a paged answer too.
        var (resume, _) = await Ask("Items", "GetResumeItems", "?ExcludeItemTags=Federated", new MediaBrowser.Model.Querying.QueryResult<MediaBrowser.Model.Dto.BaseItemDto>(0, row.Count, row), 12);
        var page = (MediaBrowser.Model.Querying.QueryResult<MediaBrowser.Model.Dto.BaseItemDto>)resume!;
        Assert.Equal(new[] { own.Id, ownEpisode.Id }, page.Items.Select(d => d.Id));
        Assert.Equal(2, page.TotalRecordCount);

        // No tab chosen and nothing offline: the answer and the limit are Jellyfin's own.
        var (untouched, limit) = await Ask("TvShows", "GetNextUp", string.Empty, row, 3);
        Assert.Same(row, untouched);
        Assert.Equal(3, limit);

        // Another endpoint with the same parameter is left alone.
        var (other, _) = await Ask("UserLibrary", "GetItem", "?federationOrigin=Ubuntu-VPS", row, 3);
        Assert.Same(row, other);

        // A search under the server's tab: Jellyfin ignores the id list there, so the answer is narrowed.
        var (search, _) = await Ask("Items", "GetItems", "?federationOrigin=Ubuntu-VPS&searchTerm=the", new MediaBrowser.Model.Querying.QueryResult<MediaBrowser.Model.Dto.BaseItemDto>(0, row.Count, row), 100);
        var hits = (MediaBrowser.Model.Querying.QueryResult<MediaBrowser.Model.Dto.BaseItemDto>)search!;
        Assert.Equal(new[] { vpsShow.Id, episodeOfVps.Id, vpsShow.Id, vpsShow.Id }, hits.Items.Select(d => d.Id));
        Assert.Equal(4, hits.TotalRecordCount);

        // A library page (no search) keeps Jellyfin's own paged answer: it was asked by id.
        var paged = new MediaBrowser.Model.Querying.QueryResult<MediaBrowser.Model.Dto.BaseItemDto>(0, row.Count, row);
        var (library1, _) = await Ask("Items", "GetItems", "?federationOrigin=Ubuntu-VPS", paged, 100);
        Assert.Same(paged, library1);

        Assert.Equal(300, FederationLocalOnlyItemsFilter.WidenedLimit(100));
        Assert.Equal(450, FederationLocalOnlyItemsFilter.WidenedLimit(450));
        Assert.Equal(int.MaxValue, FederationLocalOnlyItemsFilter.WidenedLimit(int.MaxValue));
    }

    private static async Task<(ActionExecutingContext Context, bool NextCalled)> RunAsync(
        string action,
        string query,
        Guid[] federated,
        Mock<ILibraryManager>? library = null,
        Dictionary<string, object?>? arguments = null,
        FederationItemCache? cache = null,
        Jellyfin.Plugin.Federation.Configuration.PluginConfiguration? config = null,
        FederationLocalOnlyItemsFilter? provided = null)
    {
        if (library == null)
        {
            library = new Mock<ILibraryManager>();
            library.Setup(l => l.GetItemIds(It.Is<InternalItemsQuery>(q => q.Tags.SequenceEqual(new[] { "Federated" }) && q.Recursive)))
                .Returns(federated.ToList());
        }

        var filter = provided ?? new FederationLocalOnlyItemsFilter(library.Object, NullLogger<FederationLocalOnlyItemsFilter>.Instance) { CacheOverride = cache };
        if (config != null)
        {
            filter.Settings = () => config;
        }

        var http = new DefaultHttpContext();
        http.Request.QueryString = new QueryString(query);
        var descriptor = new ActionDescriptor
        {
            RouteValues = new Dictionary<string, string?> { ["controller"] = "Items", ["action"] = action }
        };
        var context = new ActionExecutingContext(
            new ActionContext(http, new RouteData(), descriptor),
            new List<IFilterMetadata>(),
            arguments ?? new Dictionary<string, object?> { ["excludeItemIds"] = Array.Empty<Guid>() },
            new object());

        var nextCalled = false;
        await filter.OnActionExecutionAsync(context, () =>
        {
            nextCalled = true;
            return Task.FromResult(new ActionExecutedContext(context, new List<IFilterMetadata>(), new object()));
        });

        return (context, nextCalled);
    }
}
