using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public class EditionLibraryTests
{
    private readonly FederationItemCache _cache = new(NullLogger<FederationItemCache>.Instance);
    private readonly List<string> _providers = ["imdb", "tvdb"];

    private IReadOnlySet<string> Scan(params BaseItem[] items)
    {
        var library = new Mock<ILibraryManager>();
        library.Setup(x => x.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(items);
        var factory = Mock.Of<IRemoteServerClientFactory>();
        var manager = new FederationLibraryManager(library.Object, NullLogger<FederationLibraryManager>.Instance, factory, _cache,
            new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, factory), Mock.Of<IMediaStreamRepository>());
        var service = new FederationItemPersistenceService(library.Object, NullLogger<FederationItemPersistenceService>.Instance,
            manager, Mock.Of<IItemPersistenceService>());
        var collect = typeof(FederationItemPersistenceService).GetMethod("LocalProviderIdsForSync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (IReadOnlySet<string>)collect.Invoke(service, [_providers])!;
    }

    [Fact]
    public void LocalMovieOnlySuppressesTheSameCutAndDuration()
    {
        var ticks = TimeSpan.FromMinutes(105).Ticks;
        var local = new Movie { Name = "Film Theatrical", RunTimeTicks = ticks, ProviderIds = new() { ["Imdb"] = "tt1" } };
        var index = Scan(local);
        bool Suppressed(string name, long runtime) => FederationItemPersistenceService.HasLocalMatch(
            _cache.UpsertByProviderId("Movies", "imdb", "tt1", new BaseItemDto { Name = name, ProviderIds = local.ProviderIds, RunTimeTicks = runtime },
                "a", Guid.NewGuid(), 0, "Movie"), _providers, index);
        Assert.True(Suppressed("Film (Theatrical Cut)", ticks));
        Assert.False(Suppressed("Film Theatrical", ticks * 2));
        Assert.False(Suppressed("Film Workprint", ticks));
        Assert.False(Suppressed("Film", ticks));
    }

    [Fact]
    public void SeriesIdAloneDoesNotCascadeHideMissingRemoteEpisodes()
    {
        var local = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["Tvdb"] = "44" } };
        var series = _cache.UpsertByProviderId("Shows", "tvdb", "44", new BaseItemDto { ProviderIds = local.ProviderIds }, "a", Guid.NewGuid(), 0, "Series");
        Assert.False(FederationItemPersistenceService.HasLocalMatch(series, _providers, Scan(local)));
    }
    [Fact]
    public void MissingEpisodeJoinsTheRightNativeSeasonWithoutChangingPersonalItems()
    {
        var owner = new Series { Id = Guid.NewGuid(), PresentationUniqueKey = "native", ProviderIds = new() { ["Tvdb"] = "44" } };
        var localSeason = new Season { Id = Guid.NewGuid(), SeriesId = owner.Id, IndexNumber = 1 };
        var owned = new Episode { SeriesId = owner.Id, ParentIndexNumber = 1, IndexNumber = 1 };
        var unrelated = new Episode { SeriesId = Guid.NewGuid(), ParentIndexNumber = 1, IndexNumber = 2 };
        var placeholder = new Episode { SeriesId = owner.Id, ParentIndexNumber = 1, IndexNumber = 2, IsVirtualItem = true };
        var series = _cache.UpsertByProviderId("Shows", "tvdb", "44", new BaseItemDto { ProviderIds = owner.ProviderIds }, "a", Guid.NewGuid(), 0, "Series");
        FederatedCacheEntry Season(int n) => _cache.UpsertRaw("Shows", "a", Guid.NewGuid(), new BaseItemDto { IndexNumber = n }, 0, "Season", series.Key);
        FederatedCacheEntry Ep(FederatedCacheEntry season, int n) => _cache.UpsertRaw("Shows", "a", Guid.NewGuid(),
            new BaseItemDto { IndexNumber = n, ParentIndexNumber = season.Metadata.IndexNumber }, 0, "Episode", season.Key);
        var first = Season(1);
        var second = Season(2);
        var duplicate = Ep(first, 1);
        var missing = Ep(first, 2);
        var later = Ep(second, 1);
        var union = new EpisodeUnion(_cache.GetAllEntries().ToList(), [owner, localSeason, owned, unrelated, placeholder], _providers);
        Assert.True(union.Covered(series.Key));
        Assert.True(union.Covered(first.Key));
        Assert.True(union.Covered(duplicate.Key));
        Assert.False(union.Covered(missing.Key));
        Assert.False(union.Covered(second.Key));
        Assert.False(union.Covered(later.Key));
        var item = new Episode();
        Assert.True(union.Attach(item, missing, Guid.NewGuid()));
        Assert.Equal(owner.Id, item.SeriesId);
        Assert.Equal("native", item.SeriesPresentationUniqueKey);
        Assert.Equal(localSeason.Id, item.SeasonId);
        Assert.Equal(localSeason.Id, item.ParentId);
        Assert.False(union.Attach(item, missing, Guid.NewGuid()));
        var newSeason = new Season();
        Assert.True(union.Attach(newSeason, second, Guid.NewGuid()));
        Assert.Equal(owner.Id, newSeason.ParentId);
        Assert.Equal(owner.Id, newSeason.SeriesId);
        Assert.Equal("native", newSeason.SeriesPresentationUniqueKey);
        Assert.Equal(Guid.Empty, owned.ParentId);
        var ambiguous = new EpisodeUnion(_cache.GetAllEntries().ToList(), [owner, new Series
            { Id = Guid.NewGuid(), PresentationUniqueKey = "other", ProviderIds = owner.ProviderIds }], _providers);
        Assert.False(ambiguous.Covered(series.Key));
    }
    [Fact]
    public void MultiEpisodeAndSingleEpisodeAreNotInterchangeable()
    {
        FederatedCacheEntry Add(int? end, string server) => _cache.UpsertByProviderId("Shows", "federation-episode", "s:1",
            new BaseItemDto { Name = "Episode", IndexNumber = 1, IndexNumberEnd = end, ParentIndexNumber = 1 }, server,
            Guid.NewGuid(), 0, "Episode", "parent");
        var single = Add(null, "a");
        Assert.NotSame(single, Add(2, "b"));
        Assert.Same(single, Add(null, "c"));
    }

    [Fact]
    public void SecondaryShowIdCanResolveANativeParentButNotTwo()
    {
        var owner = new Series { Id = Guid.NewGuid(), PresentationUniqueKey = "native", ProviderIds = new() { ["Tvdb"] = "44" } };
        var other = new Series { Id = Guid.NewGuid(), PresentationUniqueKey = "other", ProviderIds = new() { ["Imdb"] = "tt42" } };
        var show = _cache.UpsertByProviderId("Shows", "imdb", "tt42", new BaseItemDto
            { Name = "Show", ProviderIds = other.ProviderIds }, "a", Guid.NewGuid(), 0, "Series");
        _cache.UpsertByProviderId("Shows", "imdb", "tt42", new BaseItemDto
            { Name = "Show", ProviderIds = new() { ["Imdb"] = "tt42", ["Tvdb"] = "44" } }, "b", Guid.NewGuid(), 1, "Series");
        Assert.True(new EpisodeUnion([show], [owner], _providers).Covered(show.Key));
        Assert.False(new EpisodeUnion([show], [owner, other], _providers).Covered(show.Key));
    }

    [Fact]
    public void VirtualLocalPlaceholderIsNotAnOwnedMovie()
    {
        var local = new Movie { Name = "Film", RunTimeTicks = 123, IsVirtualItem = true, ProviderIds = new() { ["Imdb"] = "tt1" } };
        var film = _cache.UpsertByProviderId("Movies", "imdb", "tt1", new BaseItemDto
            { Name = local.Name, ProviderIds = local.ProviderIds, RunTimeTicks = local.RunTimeTicks }, "a", Guid.NewGuid(), 0, "Movie");
        Assert.False(FederationItemPersistenceService.HasLocalMatch(film, _providers, Scan(local)));
    }

    [Fact]
    public void NativeMovieAndOfferAgreeAboutASecondaryProviderAndOriginalTitleCut()
    {
        var owned = new Movie { Id = Guid.NewGuid(), Name = "Film", RunTimeTicks = TimeSpan.FromMinutes(95).Ticks,
            ProviderIds = new() { ["Tvdb"] = "42" } };
        var film = _cache.UpsertIdentified("Movies", "Movie", new BaseItemDto { Id = Guid.NewGuid(), Name = "Film",
            RunTimeTicks = owned.RunTimeTicks, ProviderIds = new() { ["Imdb"] = "tt1" } }, "a", 0, _providers);
        _cache.UpsertIdentified("Movies", "Movie", new BaseItemDto { Id = Guid.NewGuid(), Name = "Film",
            RunTimeTicks = owned.RunTimeTicks, ProviderIds = new() { ["Imdb"] = "tt1", ["Tvdb"] = "42" } }, "b", 1, _providers);
        var config = new Configuration.PluginConfiguration
            { DedupProviderIds = _providers, LibraryMappings = [new() { LocalLibraryName = "Movies", Enabled = true }] };
        Assert.Same(film, OwnedTitleFriendCopies.FindEntry(_cache, config, owned));
        Assert.True(FederationItemPersistenceService.HasLocalMatch(film, _providers, Scan(owned)));
        owned.OriginalTitle = "Film (Workprint)";
        Assert.Null(OwnedTitleFriendCopies.FindEntry(_cache, config, owned));
        Assert.False(FederationItemPersistenceService.HasLocalMatch(film, _providers, Scan(owned)));
    }
}
