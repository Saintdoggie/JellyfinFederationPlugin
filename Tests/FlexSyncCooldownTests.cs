using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Jellyfin.Plugin.Federation.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class FlexSyncCooldownTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
    private readonly RemoteServer _flex = new()
    {
        Id = "flex", Kind = ServerKind.JellyfinAccount, Enabled = true, WanCapMode = WanCapMode.Off,
        AllowedExternalLibraryIds = new() { "first", "second" }
    };
    private readonly LibraryMapping _mapping = new() { LocalLibraryName = "Movies" };
    private readonly List<string> _calls = new();
    private readonly HashSet<string> _empty = new();
    private readonly HashSet<string> _unavailable = new();
    private readonly Dictionary<string, Guid> _ids = new();
    private readonly Mock<ILibraryManager> _library = new();
    private readonly List<BaseItem> _folders = new();
    private FederationItemCache _cache = null!;
    private FederationSyncService _sync = null!;

    public FlexSyncCooldownTests()
    {
        _plugin.Configuration.AutoProvisionLibraries = false;
        _plugin.Configuration.RemoteServers.Add(_flex);
        _mapping.RemoteLibrarySources.Add(new() { ServerId = _flex.Id, RemoteLibraryId = "first" });
        _plugin.Configuration.LibraryMappings.Add(_mapping);
        var root = new Mock<Folder>();
        root.SetupGet(f => f.Children).Returns(_folders);
        _library.Setup(l => l.GetUserRootFolder()).Returns(root.Object);
        _library.Setup(l => l.GetNewItemId(It.IsAny<string>(), It.IsAny<Type>())).Returns(() => Guid.NewGuid());
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(Array.Empty<BaseItem>());
        Provision("Movies");
        Provision("More");
        Restart();
    }

    public void Dispose()
    {
        _plugin.Dispose();
        _dir.Delete(true);
    }

    private void Provision(string name)
    {
        var folder = new Mock<Folder> { CallBase = true };
        folder.Object.Name = name;
        folder.Object.Id = Guid.NewGuid();
        folder.SetupGet(f => f.Children).Returns(Array.Empty<BaseItem>());
        _folders.Add(folder.Object);
    }

    private void Restart(IExternalCatalogProvider? flex = null)
    {
        _cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        _cache.Initialize(Path.Combine(_dir.FullName, "cache.json"));
        var factory = Mock.Of<IRemoteServerClientFactory>();
        var lm = _library.Object;
        var monitor = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, factory);
        var manager = new FederationLibraryManager(lm, NullLogger<FederationLibraryManager>.Instance, factory, _cache, monitor, Mock.Of<IMediaStreamRepository>());
        var persistence = new FederationItemPersistenceService(lm, NullLogger<FederationItemPersistenceService>.Instance, manager, Mock.Of<IItemPersistenceService>());
        _sync = new FederationSyncService(NullLogger<FederationSyncService>.Instance, manager, factory, _cache, persistence,
            monitor, Mock.Of<IServiceProvider>(), new ExternalCatalogRegistry(new[] { flex ?? Provider(ServerKind.JellyfinAccount), Provider(ServerKind.Plex) }));
    }

    private sealed class TvHandler : HttpMessageHandler
    {
        public object[] Rows { get; set; } = Array.Empty<object>();
        public Action? BeforeReply { get; set; }
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("/Items", request.RequestUri!.AbsolutePath);
            Calls++;
            BeforeReply?.Invoke();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { Items = Rows, TotalRecordCount = Rows.Length })
            });
        }
    }

    private JellyfinAccountCatalogProvider StartTv(HttpClient http)
    {
        var libraryId = Guid.NewGuid().ToString("N");
        _mapping.MediaType = "Series";
        _mapping.LocalLibraryName = "More";
        _mapping.RemoteLibrarySources.Single().RemoteLibraryId = libraryId;
        _flex.Url = "https://fixture.invalid";
        _flex.UserId = Guid.NewGuid().ToString("N");
        _flex.ApiKey = "test-session";
        _flex.AllowedExternalLibraryIds = new() { libraryId };
        var provider = new JellyfinAccountCatalogProvider(http);
        Restart(provider);
        return provider;
    }

    [Fact]
    public async Task RecentFlexChangesRefreshTheMappedLibraryAndRecheckConsent()
    {
        using var handler = new TvHandler();
        using var http = new HttpClient(handler);
        StartTv(http);
        var show = new { Id = Guid.NewGuid(), Type = "Series", Name = "First" };
        var next = new { Id = Guid.NewGuid(), Type = "Series", Name = "Next" };
        handler.Rows = [show];
        Assert.True((await _sync.SyncServerAsync(_flex.Id)).Success);
        await _sync.CheckFlexAsync(default);
        Assert.Equal(2, handler.Calls); // warm snapshot, one small check only
        handler.Rows = [next, show];
        await _sync.CheckFlexAsync(default);
        Assert.Equal(4, handler.Calls);
        Assert.True(_cache.HoldsRemoteItem("More", _flex.Id, next.Id));
        handler.Rows = [show, next];
        await _sync.CheckFlexAsync(default);
        Assert.Equal(5, handler.Calls); // tied ordering is not a change
        handler.BeforeReply = () => _flex.AllowedExternalLibraryIds!.Clear();
        handler.Rows = [next];
        await _sync.CheckFlexAsync(default);
        await _sync.CheckFlexAsync(default);
        Assert.Equal(6, handler.Calls);
        Assert.True(_cache.HoldsRemoteItem("More", _flex.Id, show.Id));
    }

    [Theory]
    [InlineData("account")]
    [InlineData("mapping")]
    [InlineData("library")]
    public async Task ReplacedAccountOrMappingDuringFetchDoesNotPopulateItsSuccessor(string change)
    {
        using var handler = new TvHandler();
        using var http = new HttpClient(handler);
        StartTv(http);
        handler.Rows = [new { Id = Guid.NewGuid(), Type = "Series", Name = "Previous account" }];
        handler.BeforeReply = () =>
        {
            if (change == "mapping") _plugin.Configuration.LibraryMappings.Clear();
            else if (change == "library")
            {
                var other = Guid.NewGuid().ToString("N");
                _flex.AllowedExternalLibraryIds!.Add(other);
                _mapping.RemoteLibrarySources[0].RemoteLibraryId = other;
            }
            else _plugin.Configuration.RemoteServers[0] = new RemoteServer
            {
                Id = _flex.Id, Kind = ServerKind.JellyfinAccount, AllowedExternalLibraryIds = new()
            };
        };
        Assert.False((await _sync.SyncServerAsync(_flex.Id)).Success);
        Assert.Null(Assert.Single(_sync.Status.Snapshot()).LastSuccessUtc);
        Assert.Equal(0, _cache.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IncompleteTvRefreshCannotPruneOrRenewSuccessEvenAfterRestart(bool contradictory)
    {
        using var handler = new TvHandler();
        using var http = new HttpClient(handler);
        var provider = StartTv(http);
        var show = new { Id = Guid.NewGuid(), Name = "Show", Type = "Series" };
        var season = new { Id = Guid.NewGuid(), Name = "First", Type = "Season", SeriesId = show.Id, IndexNumber = 1 };
        var episode = new { Id = Guid.NewGuid(), Name = "Pilot", Type = "Episode", SeriesId = show.Id, SeasonId = season.Id, ParentIndexNumber = 1, IndexNumber = 1 };
        handler.Rows = [episode, season, show];
        Assert.True((await _sync.SyncServerAsync(_flex.Id)).Success);
        var success = Assert.Single(_sync.Status.Snapshot()).LastSuccessUtc;
        Assert.NotNull(success);
        var original = _cache.TryGetLocalKeyForRemoteItem(_flex.Id, episode.Id);
        Assert.NotNull(original);

        // The count is correct but this episode is not safe to file. An old cache
        // entry (or a show with the same name) must not be taken as evidence.
        handler.Rows = [new { show.Id, Name = "Changed", show.Type }, season,
            new { episode.Id, episode.Type, episode.Name, SeriesId = show.Id, SeasonId = contradictory ? season.Id : (Guid?)null,
                ParentIndexNumber = contradictory ? 2 : (int?)null }];
        for (var i = 0; i < 2; i++)
        {
            var refresh = await _sync.SyncServerAsync(_flex.Id);
            Assert.True(_cache.HoldsRemoteItem("More", _flex.Id, episode.Id));
            var state = Assert.Single(_sync.Status.Snapshot());
            Assert.False(refresh.Success);
            Assert.Equal(1, refresh.FailedSources);
            Assert.Equal(FederationSyncStatus.Failed, state.State);
            Assert.Contains("complete", state.Error);
            Assert.DoesNotContain("fixture.invalid", state.Error);
            Assert.DoesNotContain(_flex.ApiKey, state.Error);
            Assert.Equal(3, state.LastTotal);
            Assert.Equal(success, state.LastSuccessUtc);
            Assert.Equal(success, _cache.GetSyncIndex("More|flex|Flex")!.FullRefreshUtc);
            Assert.Equal(0, state.WaitingRemovals);
            Assert.Equal("Show", Assert.Single(_cache.GetEntriesForMapping("More"), e => e.ItemType == "Series").Metadata.Name);
            Assert.Equal(original, _cache.TryGetLocalKeyForRemoteItem(_flex.Id, episode.Id));
            Restart(provider);
        }

        handler.Rows = [episode, season, show];
        await ScheduledAsync();
        Assert.True(_sync.LastSync!.Success);
        Assert.Equal(4, handler.Calls);
        Assert.Equal(original, _cache.TryGetLocalKeyForRemoteItem(_flex.Id, episode.Id));
    }

    [Fact]
    public async Task TwoFlexAccountsContributeToOneSeasonWithoutDuplicatingTheSharedEpisode()
    {
        using var handler = new TvHandler();
        using var http = new HttpClient(handler);
        var provider = StartTv(http);
        _plugin.Configuration.EnableDedup = true;
        _plugin.Configuration.DedupProviderIds = ["Tvdb"];
        var library = Guid.NewGuid().ToString("N");
        var other = new RemoteServer { Id = "second-flex", Kind = ServerKind.JellyfinAccount, Enabled = true,
            Url = "https://second.invalid", UserId = Guid.NewGuid().ToString("N"), ApiKey = FederationTokenAuth.GenerateToken(),
            AllowedExternalLibraryIds = [library], WanCapMode = WanCapMode.Off };
        _plugin.Configuration.RemoteServers.Add(other);
        _mapping.RemoteLibrarySources.Add(new() { ServerId = other.Id, RemoteLibraryId = library });
        async Task Import(RemoteServer peer, int number)
        {
            var series = new { Id = Guid.NewGuid(), Type = "Series", Name = "Example", ProviderIds = new { Tvdb = "821" } };
            var season = new { Id = Guid.NewGuid(), Type = "Season", ParentId = series.Id, Name = "Extras", IndexNumber = 0 };
            object Episode(int n) => new { Id = Guid.NewGuid(), Type = "Episode", Name = "Part " + n, ParentId = season.Id, IndexNumber = n };
            handler.Rows = [Episode(1), Episode(number), season, series];
            Assert.True((await _sync.SyncServerAsync(peer.Id)).Success);
        }
        await Import(_flex, 2);
        Restart(provider);
        await Import(other, 3);
        var tree = _cache.GetEntriesForMapping("More").ToArray();
        var show = Assert.Single(tree, e => e.ItemType == "Series");
        var season = Assert.Single(tree, e => e.ItemType == "Season");
        Assert.Equal(show.Key, season.ParentKey);
        Assert.Equal(2, season.GetSourcesSnapshot().Length);
        var episodes = tree.Where(e => e.ItemType == "Episode").OrderBy(e => e.Metadata.IndexNumber).ToArray();
        Assert.Equal(new int?[] { 1, 2, 3 }, episodes.Select(e => e.Metadata.IndexNumber));
        Assert.Equal(2, episodes[0].GetSourcesSnapshot().Length);
        Assert.All(episodes, e => Assert.Equal(season.Key, e.ParentKey));
    }

    [Fact]
    public async Task RefreshSeparatesLegacySameNumberFlexEpisodesWithoutLosingTheOldCard()
    {
        using var handler = new TvHandler();
        using var http = new HttpClient(handler);
        var provider = StartTv(http);
        var series = new { Id = Guid.NewGuid(), Type = "Series", Name = "Show" };
        var season = new { Id = Guid.NewGuid(), Type = "Season", ParentId = series.Id, Name = "Extras", IndexNumber = 0 };
        var first = new { Id = Guid.NewGuid(), Type = "Episode", Name = "Interview", ParentId = season.Id, IndexNumber = 1 };
        var other = new { Id = Guid.NewGuid(), Type = "Episode", Name = "Concert", ParentId = season.Id, IndexNumber = 1 };
        handler.Rows = [first, series, season];
        Assert.True((await _sync.SyncServerAsync(_flex.Id)).Success);
        var original = _cache.TryGetLocalKeyForRemoteItem(_flex.Id, first.Id)!;
        _cache.GetEntryByKey(original)!.AddSource(_flex.Id, other.Id, _flex.Priority);
        await _cache.SaveAsync();
        Restart(provider);
        Assert.Equal(original, _cache.TryGetLocalKeyForRemoteItem(_flex.Id, other.Id));
        handler.Rows = [other, series, season, first];
        Assert.True((await _sync.SyncServerAsync(_flex.Id)).Success);
        Assert.Equal(original, _cache.TryGetLocalKeyForRemoteItem(_flex.Id, first.Id));
        var split = _cache.TryGetLocalKeyForRemoteItem(_flex.Id, other.Id);
        Assert.NotNull(split);
        Assert.NotEqual(original, split);
        Assert.Equal(original, _cache.GetEntryByKey(split)!.SplitFromKey);
        Assert.Equal(first.Id, Assert.Single(_cache.GetEntryByKey(original)!.GetSourcesSnapshot()).RemoteItemId);
        Assert.Equal(other.Id, Assert.Single(_cache.GetEntryByKey(split)!.GetSourcesSnapshot()).RemoteItemId);
    }

    [Fact]
    public async Task OverlappingEpisodeNumbersOnOneAccountKeepBothOriginalIdsAfterRefresh()
    {
        using var handler = new TvHandler();
        using var http = new HttpClient(handler);
        var provider = StartTv(http);
        var show = new { Id = Guid.NewGuid(), Type = "Series", Name = "Series" };
        var season = new { Id = Guid.NewGuid(), Type = "Season", Name = "Extras", ParentId = show.Id, IndexNumber = 0 };
        var first = new { Id = Guid.NewGuid(), Type = "Episode", Name = "Interview", ParentId = season.Id, IndexNumber = 1 };
        var special = new { Id = Guid.NewGuid(), Type = "Episode", Name = "Concert", ParentId = season.Id, IndexNumber = 1 };
        handler.Rows = [first, show, season];
        Assert.True((await _sync.SyncServerAsync(_flex.Id)).Success);
        var firstKey = _cache.TryGetLocalKeyForRemoteItem(_flex.Id, first.Id);
        Assert.NotNull(firstKey);

        handler.Rows = [special, first, season, show];
        Assert.True((await _sync.SyncServerAsync(_flex.Id)).Success);
        var specialKey = _cache.TryGetLocalKeyForRemoteItem(_flex.Id, special.Id);
        Assert.NotNull(specialKey);
        Assert.NotEqual(firstKey, specialKey);
        Restart(provider);
        handler.Rows = [first, special, show, season];
        Assert.True((await _sync.SyncServerAsync(_flex.Id)).Success);
        Assert.Equal(4, _cache.Count);
        foreach (var (id, key) in new[] { (first.Id, firstKey), (special.Id, specialKey) })
        {
            Assert.Equal(key, _cache.TryGetLocalKeyForRemoteItem(_flex.Id, id));
            var entry = _cache.GetEntryByKey(key)!;
            Assert.Equal(1, entry.Metadata.IndexNumber);
            Assert.Equal(_cache.TryGetLocalKeyForRemoteItem(_flex.Id, season.Id), entry.ParentKey);
            Assert.Equal(id.ToString("N"), Assert.Single(entry.GetSourcesSnapshot()).NativeId);
        }
    }

    [Theory]
    [InlineData("bitrate")]
    [InlineData("underflow")]
    [InlineData("tag")]
    public async Task BadMetadataOnTheLastEpisodeCannotPartiallyOverwriteTheCache(string problem)
    {
        using var handler = new TvHandler();
        using var http = new HttpClient(handler);
        var provider = StartTv(http);
        var show = new { Id = Guid.NewGuid(), Type = "Series", Name = "Series" };
        var season = new { Id = Guid.NewGuid(), Type = "Season", Name = "First", ParentId = show.Id, IndexNumber = 1 };
        var pilot = new { Id = Guid.NewGuid(), Type = "Episode", Name = "Pilot", ParentId = season.Id, IndexNumber = 1 };
        handler.Rows = [show, season, pilot];
        Assert.True((await _sync.SyncServerAsync(_flex.Id)).Success);
        var last = Assert.Single(_sync.Status.Snapshot()).LastSuccessUtc;
        handler.Rows = [new { show.Id, show.Type, Name = "Changed" }, season, pilot,
            new { Id = Guid.NewGuid(), Type = "Episode", ParentId = season.Id, IndexNumber = 2,
                Tags = problem == "tag" ? new string?[] { null } : null,
                MediaStreams = problem == "tag" ? null : new[] { new { BitRate = problem == "bitrate" ? int.MaxValue : int.MinValue },
                    new { BitRate = problem == "bitrate" ? 1 : -1 } } }];
        var result = await _sync.SyncServerAsync(_flex.Id);
        Restart(provider);
        Assert.Equal("Series", Assert.Single(_cache.GetEntriesForMapping("More"), e => e.ItemType == "Series").Metadata.Name);
        Assert.Equal(3, _cache.Count);
        Assert.False(result.Success);
        _sync.EnsureStatusLoaded();
        Assert.Equal(last, Assert.Single(_sync.Status.Snapshot()).LastSuccessUtc);
    }

    [Fact]
    public async Task ExplicitSeasonsStayNestedAndKeepTheirMetadataWhenNewEpisodesArrive()
    {
        using var handler = new TvHandler();
        using var http = new HttpClient(handler);
        var provider = StartTv(http);
        var show = new { Id = Guid.NewGuid(), Type = "Series", Name = "Series" };
        var specials = new { Id = Guid.NewGuid(), Type = "Season", Name = "Extras", ParentId = show.Id, IndexNumber = 0,
            Overview = "Bonus footage", ImageTags = new { Primary = "poster" } };
        var unnumbered = new { Id = Guid.NewGuid(), Type = "Season", Name = "Other", SeriesId = show.Id };
        var first = new { Id = Guid.NewGuid(), Type = "Episode", Name = "Part", ParentId = specials.Id, SeasonName = "Stale label" };
        var second = new { Id = Guid.NewGuid(), Type = "Episode", Name = "Part", ParentId = specials.Id };
        var third = new { Id = Guid.NewGuid(), Type = "Episode", Name = "Part", SeasonId = unnumbered.Id };

        handler.Rows = [first, unnumbered, specials, show];
        Assert.True((await _sync.SyncServerAsync(_flex.Id)).Success);
        FederatedCacheEntry Entry(Guid id) => _cache.GetEntryByKey(_cache.TryGetLocalKeyForRemoteItem(_flex.Id, id)!)!;
        Assert.Equal(Entry(show.Id).Key, Entry(unnumbered.Id).ParentKey);
        var keys = _cache.GetEntriesForMapping("More").Select(e => e.Key).ToArray();
        Assert.Equal(4, keys.Length);
        Restart(provider);
        handler.Rows = [second, show, third, specials, first, unnumbered];
        for (var pass = 0; pass < 2; pass++)
        {
            var refresh = await _sync.SyncServerAsync(_flex.Id);
            Assert.True(refresh.Success);
            Assert.Equal(6, refresh.ItemCount);
            Assert.Equal(6, _cache.Count);
            Assert.All(keys, key => Assert.NotNull(_cache.GetEntryByKey(key)));
            Assert.Equal(Entry(show.Id).Key, Entry(specials.Id).ParentKey);
            Assert.Equal("Extras", Entry(specials.Id).Metadata.Name);
            Assert.Equal("Bonus footage", Entry(specials.Id).Metadata.Overview);
            Assert.Equal("poster", Entry(specials.Id).GetPrimarySource()!.PrimaryImageTag);
            Assert.Equal(0, Entry(specials.Id).Metadata.IndexNumber);
            Assert.Equal(Entry(specials.Id).Key, Entry(first.Id).ParentKey);
            Assert.Equal(Entry(specials.Id).Key, Entry(second.Id).ParentKey);
            Assert.NotEqual(Entry(first.Id).Key, Entry(second.Id).Key);
            Assert.Equal(Entry(unnumbered.Id).Key, Entry(third.Id).ParentKey);
            Assert.Null(Entry(unnumbered.Id).Metadata.IndexNumber);
            Assert.Null(Entry(third.Id).Metadata.ParentIndexNumber);
            Assert.Null(Entry(third.Id).Metadata.IndexNumber);
            Assert.All(_cache.GetEntriesForMapping("More"), e =>
            {
                var src = Assert.Single(e.GetSourcesSnapshot());
                Assert.Equal(src.RemoteItemId.ToString("N"), src.NativeId);
            });
        }
        Assert.Equal(3, handler.Calls);
    }

    [Theory]
    [InlineData("Series")]
    [InlineData("Season")]
    public async Task FilteredTvParentCannotBeReusedFromLastImport(string blocked)
    {
        using var handler = new TvHandler();
        using var http = new HttpClient(handler);
        StartTv(http);
        var show = new { Id = Guid.NewGuid(), Type = "Series", Name = "Show", Tags = new[] { "Series" } };
        var season = new { Id = Guid.NewGuid(), Type = "Season", Name = "Season", SeriesId = show.Id, IndexNumber = 2, Tags = new[] { "Season" } };
        handler.Rows = [show, season];
        Assert.True((await _sync.SyncServerAsync(_flex.Id)).Success);
        _plugin.Configuration.IncomingFilter.BlockedTags.Add(blocked);
        var episode = new { Id = Guid.NewGuid(), Type = "Episode", Name = "New", SeasonId = season.Id, SeriesId = show.Id, ParentIndexNumber = 2 };
        handler.Rows = [show, season, episode];
        var result = await _sync.SyncServerAsync(_flex.Id);
        Assert.True(result.Success);
        Assert.False(_cache.HoldsRemoteItem("More", _flex.Id, episode.Id));
        Assert.Equal(blocked == "Series" ? 0 : 1, result.ItemCount);
    }

    private IExternalCatalogProvider Provider(ServerKind kind)
    {
        var provider = new Mock<IExternalCatalogProvider>();
        provider.SetupGet(p => p.Kind).Returns(kind);
        provider.Setup(p => p.GetItemsAsync(It.IsAny<RemoteServer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RemoteServer server, string library, CancellationToken _) =>
            {
                _calls.Add(library);
                if (_unavailable.Contains(library) || server.AllowedExternalLibraryIds?.Contains(library, StringComparer.OrdinalIgnoreCase) == false) return null;
                if (_empty.Contains(library)) return Array.Empty<ExternalItem>();
                if (!_ids.TryGetValue(library, out var id)) _ids[library] = id = Guid.NewGuid();
                return new[] { new ExternalItem(new BaseItemDto { Id = id, Name = library, Type = BaseItemKind.Movie }, id.ToString("N")) };
            });
        return provider.Object;
    }

    [Fact]
    public async Task RecoveringCacheRefreshesAllGroupsTogetherEvenAfterRestart()
    {
        var other = new LibraryMapping { LocalLibraryName = "More" };
        other.RemoteLibrarySources.Add(new() { ServerId = _flex.Id, RemoteLibraryId = "second" });
        _plugin.Configuration.LibraryMappings.Add(other);
        File.WriteAllText(_cache.CacheFilePath, "{broken");
        Restart();
        _unavailable.Add("second");
        await ScheduledAsync();
        Assert.True(_cache.DestructiveReconcileBlocked);
        Restart();
        _unavailable.Clear();
        Assert.True(_cache.DestructiveReconcileBlocked);
        await ScheduledAsync();
        Assert.Equal(new[] { "first", "second", "first", "second" }, _calls);
        Assert.False(_cache.DestructiveReconcileBlocked);
        Restart();
        Assert.False(_cache.DestructiveReconcileBlocked);
        await ScheduledAsync();
        Assert.Equal(4, _calls.Count);
    }

    [Fact]
    public async Task MissingLibraryDoesNotStartCooldown()
    {
        _folders.Clear();
        await ScheduledAsync();
        Assert.False(_sync.LastSync!.Success);
        var failure = Assert.Single(_sync.Status.Snapshot());
        Assert.Equal(FederationSyncStatus.Failed, failure.State);
        Assert.Null(failure.LastSuccessUtc);
        Provision("Movies");
        Restart();
        await ScheduledAsync();
        Assert.Equal(new[] { "first", "first" }, _calls);
        Assert.True(_sync.LastSync!.Success);
    }

    [Fact]
    public async Task FailedSingleServerWritePreservesPriorSuccessButForcesRetry()
    {
        await ScheduledAsync();
        var saved = Assert.Single(_sync.Status.Snapshot()).LastSuccessUtc;
        Assert.NotNull(saved);
        _library.Setup(l => l.CreateItems(It.IsAny<IReadOnlyList<BaseItem>>(), It.IsAny<BaseItem>(), It.IsAny<CancellationToken>()))
            .Throws(new IOException("write failed"));
        var result = await _sync.SyncServerAsync(_flex.Id);
        Assert.False(result.Success);
        Assert.Equal(1, result.FailedSources);
        var failed = Assert.Single(_sync.Status.Snapshot());
        Assert.Equal(FederationSyncStatus.Failed, failed.State);
        Assert.Equal(saved, failed.LastSuccessUtc);
        _library.Setup(l => l.CreateItems(It.IsAny<IReadOnlyList<BaseItem>>(), It.IsAny<BaseItem>(), It.IsAny<CancellationToken>()));
        Restart();
        await ScheduledAsync();
        Assert.True(_sync.LastSync!.Success);
        Assert.Equal(3, _calls.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelledWriteDoesNotStartCooldown(bool throwOnWrite)
    {
        using var cts = new CancellationTokenSource();
        _library.Setup(l => l.CreateItems(It.IsAny<IReadOnlyList<BaseItem>>(), It.IsAny<BaseItem>(), cts.Token))
            .Callback(() =>
            {
                cts.Cancel();
                if (throwOnWrite) cts.Token.ThrowIfCancellationRequested();
            });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sync.SyncAllAsync(cts.Token));
        var failed = Assert.Single(_sync.Status.Snapshot());
        Assert.Equal(FederationSyncStatus.Failed, failed.State);
        Assert.Null(failed.LastSuccessUtc);
        await ScheduledAsync();
        Assert.Equal(2, _calls.Count);
        Assert.True(_sync.LastSync!.Success);
    }

    [Fact]
    public async Task SameCountWithDifferentHeldIdsRequiresRefresh()
    {
        await ScheduledAsync();
        var wrong = Guid.NewGuid();
        _cache.UpsertRaw("Movies", _flex.Id, wrong, new BaseItemDto { Id = wrong, Name = "other", Type = BaseItemKind.Movie }, 1, "Movie");
        _cache.PruneServerSources("Movies", _flex.Id, new[] { wrong });
        Assert.Equal(wrong, Assert.Single(_cache.RemoteIdsHeldFor("Movies", _flex.Id)));
        await _cache.SaveAsync();
        Restart();
        await ScheduledAsync();
        Assert.Equal(2, _calls.Count);
        Assert.True(_cache.HoldsRemoteItem("Movies", _flex.Id, _ids["first"]));
        Assert.Equal(1, Assert.Single(_sync.Status.Snapshot()).WaitingRemovals);
    }

    [Fact]
    public async Task PersistedEmptyCatalogStaysWarmButClearedCacheDoesNot()
    {
        _empty.Add("first");
        await ScheduledAsync();
        Assert.True(_sync.LastSync!.Success);
        Assert.Equal(0, _cache.Count);
        Restart();
        await ScheduledAsync();
        Assert.Single(_calls);
        _cache.ClearMapping("Movies");
        await ScheduledAsync();
        Assert.Equal(2, _calls.Count);
    }

    [Fact]
    public async Task KnownDenialKeepsSiblingWarmWithoutPruningOrRenewingItsSuccess()
    {
        _mapping.RemoteLibrarySources.Add(new() { ServerId = _flex.Id, RemoteLibraryId = "second" });
        await ScheduledAsync();
        var deniedItem = _ids["second"];
        _flex.AllowedExternalLibraryIds = new() { "FIRST" };
        await ScheduledAsync(); // Changed consent requires a fresh import of the allowed subset.
        var healthy = _sync.Status.Snapshot().Single(s => s.RemoteLibraryId == "first");
        Assert.Equal(FederationSyncStatus.Done, healthy.State);
        Assert.Equal(2, _calls.Count(c => c == "first"));
        Restart();
        await ScheduledAsync();
        Assert.False(_sync.LastSync!.Success);
        Assert.Equal(1, _sync.LastSync.FailedSources);
        Assert.Equal(2, _calls.Count(c => c == "first"));
        Assert.Equal(healthy.LastSuccessUtc, _sync.Status.Snapshot().Single(s => s.RemoteLibraryId == "first").LastSuccessUtc);
        Assert.Equal(FederationSyncStatus.Failed, _sync.Status.Snapshot().Single(s => s.RemoteLibraryId == "second").State);
        Assert.True(_cache.HoldsRemoteItem("Movies", _flex.Id, deniedItem));
        Assert.Single(_calls, c => c == "second");
        Assert.Null(_cache.GetPendingRemoval(FederationItemCache.RemovalKey("Movies", _flex.Id)));
        Assert.Equal(new[] { "FIRST" }, _flex.AllowedExternalLibraryIds);
        _flex.AllowedExternalLibraryIds.Add("second");
        await ScheduledAsync();
        Assert.True(_sync.LastSync!.Success);
        Assert.Equal(new[] { "first", "second" }, _calls.TakeLast(2));
        Assert.Equal(3, _calls.Count(c => c == "first"));
    }

    [Fact]
    public async Task FailedAllowedSiblingIsNotMistakenForDenial()
    {
        _mapping.RemoteLibrarySources.Add(new() { ServerId = _flex.Id, RemoteLibraryId = "second" });
        _unavailable.Add("second");
        await ScheduledAsync();
        Assert.False(_sync.LastSync!.Success);
        _unavailable.Clear();
        await ScheduledAsync();
        Assert.True(_sync.LastSync!.Success);
        Assert.Equal(new[] { "first", "second", "first", "second" }, _calls);
    }

    [Fact]
    public async Task MissingLibraryAndDeniedSiblingFailTheGroupOnceWithoutMaskingDenial()
    {
        _mapping.RemoteLibrarySources.Add(new() { ServerId = _flex.Id, RemoteLibraryId = "denied" });
        _folders.Clear();
        await ScheduledAsync();
        Assert.Equal(1, _sync.LastSync!.FailedSources);
        Assert.All(_sync.Status.Snapshot(), state => Assert.Equal(FederationSyncStatus.Failed, state.State));
        Assert.Contains("not allowed", _sync.Status.Snapshot().Single(s => s.RemoteLibraryId == "denied").Error);
        Provision("Movies");
        await ScheduledAsync();
        Assert.Equal(new[] { "first", "first" }, _calls);
    }

    [Fact]
    public async Task ChangedGrantRechecksConsentAndFailureDoesNotStartCooldown()
    {
        await ScheduledAsync();
        var success = Assert.Single(_sync.Status.Snapshot()).LastSuccessUtc;
        _flex.AllowedExternalLibraryIds = new();
        await ScheduledAsync();
        Assert.False(_sync.LastSync!.Success);
        var failure = Assert.Single(_sync.Status.Snapshot());
        Assert.Equal(FederationSyncStatus.Failed, failure.State);
        Assert.Equal(success, failure.LastSuccessUtc);
        Assert.Equal(1, _cache.Count);
        _flex.AllowedExternalLibraryIds = new() { "first", "second" };
        Restart();
        await ScheduledAsync();
        Assert.Equal(new[] { "first", "first" }, _calls); // No provider call while denied.
        Assert.True(_sync.LastSync!.Success);
    }

    [Fact]
    public async Task ChangedSiblingLibrariesRefreshTogetherAndSkipsDoNotConfirmPendingPrunes()
    {
        await ScheduledAsync();
        _mapping.RemoteLibrarySources.Add(new() { ServerId = _flex.Id, RemoteLibraryId = "second" });
        await ScheduledAsync();
        Assert.Equal(2, _cache.Count);
        _mapping.RemoteLibrarySources.RemoveAt(1);
        _sync.ForgetUnconfiguredLibraries(_plugin.Configuration);
        await ScheduledAsync();
        Assert.Equal(new[] { "first", "first", "second", "first" }, _calls);
        Assert.Equal(1, Assert.Single(_sync.Status.Snapshot()).WaitingRemovals);
        await ScheduledAsync();
        Assert.Equal(4, _calls.Count);
        Assert.Equal(2, _cache.Count);
        Assert.Equal(1, Assert.Single(_sync.Status.Snapshot()).WaitingRemovals);
        Assert.True((await _sync.SyncServerAsync(_flex.Id)).Success);
        Assert.Equal(1, _cache.Count);
    }

    [Fact]
    public async Task SameKeyButChangedAccountOrImportSettingsRequiresNewFetch()
    {
        await ScheduledAsync();
        _flex.UserId = "new-user";
        await ScheduledAsync();
        _mapping.MediaType = "Series";
        await ScheduledAsync();
        _plugin.Configuration.EnableDedup = !_plugin.Configuration.EnableDedup;
        await ScheduledAsync();
        _flex.ApiKey = "different-token";
        await ScheduledAsync();
        _flex.AllowedExternalLibraryIds = null;
        await ScheduledAsync();
        Assert.Equal(6, _calls.Count);
        foreach (var file in _dir.GetFiles("*.json"))
        {
            var json = File.ReadAllText(file.FullName);
            Assert.DoesNotContain("different-token", json);
            Assert.DoesNotContain("new-user", json);
        }
    }

    [Fact]
    public async Task PartialCacheIsColdEvenWhenSiblingLibraryStillHasTitles()
    {
        _mapping.RemoteLibrarySources.Add(new() { ServerId = _flex.Id, RemoteLibraryId = "second" });
        await ScheduledAsync();
        _cache.PruneServerSources("Movies", "flex", new[] { _ids["first"] });
        Assert.Equal(1, _cache.Count);
        await ScheduledAsync();
        Assert.Equal(2, _cache.Count);
        Assert.Equal(new[] { "first", "second", "first", "second" }, _calls);
    }

    [Fact]
    public async Task RestoredOldItemCacheDoesNotBorrowSuccessFromNewerStatusFile()
    {
        await ScheduledAsync();
        var path = _cache.CacheFilePath;
        var oldCache = File.ReadAllBytes(path);
        await _sync.SyncAllAsync();
        File.WriteAllBytes(path, oldCache);
        Restart();
        await ScheduledAsync();
        Assert.Equal(3, _calls.Count);
    }

    [Theory]
    [InlineData(359, 1)]
    [InlineData(360, 2)]
    [InlineData(-1, 2)]
    public async Task OnlySuccessWithinPreviousSixHoursIsFresh(int minutesAgo, int expectedCalls)
    {
        Assert.True((await _sync.SyncAllAsync()).Success);
        var timestamp = DateTime.UtcNow.AddMinutes(-minutesAgo);
        var state = Assert.Single(_sync.Status.Snapshot());
        _sync.Status.Update(state.Key, s => s.LastAttemptUtc = s.LastSuccessUtc = timestamp);
        _cache.GetSyncIndex("Movies|flex|Flex")!.FullRefreshUtc = timestamp;
        await ScheduledAsync();
        Assert.Equal(expectedCalls, _calls.Count);
    }

    [Fact]
    public async Task MixedMappingRefreshesPlexAndColdFlexWithoutRefetchingWarmFlex()
    {
        _plugin.Configuration.RemoteServers.Add(new() { Id = "plex", Kind = ServerKind.Plex, Enabled = true, WanCapMode = WanCapMode.Off });
        _mapping.RemoteLibrarySources.Add(new() { ServerId = "plex", RemoteLibraryId = "third" });
        await ScheduledAsync();
        var other = new LibraryMapping { LocalLibraryName = "More" };
        other.RemoteLibrarySources.Add(new() { ServerId = _flex.Id, RemoteLibraryId = "second" });
        _plugin.Configuration.LibraryMappings.Add(other);
        await ScheduledAsync();
        Assert.Equal(new[] { "first", "third", "third", "second" }, _calls);
        Assert.Equal(2, _sync.LastSync!.ItemCount);
        Assert.All(_sync.Status.Snapshot(), s => Assert.Equal(FederationSyncStatus.Done, s.State));
        _cache.ClearMapping("Movies");
        await ScheduledAsync();
        Assert.Equal(new[] { "first", "third" }, _calls.Skip(4));
    }

    [Fact]
    public async Task ExplicitFullAndSingleServerRefreshBypassCooldown()
    {
        await ScheduledAsync();
        Assert.True((await _sync.SyncAllAsync()).Success);
        Assert.True((await _sync.SyncServerAsync(_flex.Id)).Success);
        Assert.Equal(3, _calls.Count);
        await ScheduledAsync();
        Assert.Equal(3, _calls.Count);
    }

    [Fact]
    public async Task DisabledServerStillShowsDisabledAndMustRefreshOnReenable()
    {
        await ScheduledAsync();
        _flex.Enabled = false;
        await ScheduledAsync();
        Assert.Single(_calls);
        Assert.Equal(FederationSyncStatus.Failed, Assert.Single(_sync.Status.Snapshot()).State);
        _flex.Enabled = true;
        await ScheduledAsync();
        Assert.Equal(2, _calls.Count);
    }

    private Task ScheduledAsync() => new FederationRefreshTask(NullLogger<FederationRefreshTask>.Instance,
        _sync, null!, new NoopFederationPostSyncExport()).ExecuteAsync(null!, CancellationToken.None);

    [Fact]
    public async Task ScheduledRefreshKeepsWarmFlexCatalogAndLastOutcomeAcrossRestart()
    {
        await ScheduledAsync();
        var before = Assert.Single(_sync.Status.Snapshot());
        Assert.NotNull(before.LastSuccessUtc);
        _library.Verify(l => l.CreateItems(It.Is<IReadOnlyList<BaseItem>>(items => items.Count == 1 && items[0].Name == "first"),
            _folders[0], It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(1, _cache.Count);
        Restart();
        await ScheduledAsync();
        Assert.Equal(new[] { "first" }, _calls);
        var after = Assert.Single(_sync.Status.Snapshot());
        Assert.Equal(FederationSyncStatus.Done, after.State);
        Assert.Equal(before.LastSuccessUtc, after.LastSuccessUtc);
        Assert.Equal(before.LastAttemptUtc, after.LastAttemptUtc);
        Assert.Equal(before.LastTotal, after.LastTotal);
        Assert.False(_sync.Status.Running);
        Assert.True(_sync.LastSync!.Success);
        Assert.Equal(0, _sync.LastSync.ItemCount);
        Assert.Contains("skipped 1 fresh Flex", _sync.LastSync.Message);
        Assert.True(_cache.HoldsRemoteItem("Movies", "flex", _ids["first"]));
    }
}
