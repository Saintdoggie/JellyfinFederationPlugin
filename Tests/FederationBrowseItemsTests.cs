using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class FederationBrowseItemsTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly Mock<ILibraryManager> _library = new();
    private readonly Mock<IRemoteServerClientFactory> _clients = new();
    private readonly User _viewer = new("viewer", "auth", "reset") { Id = Guid.NewGuid() };
    private readonly FederationItemCache _cache = new(NullLogger<FederationItemCache>.Instance);
    private readonly Dictionary<Guid, BaseItem> _items = new();
    private readonly List<Guid[]> _queries = new();
    private readonly RemoteServer _origin = new() { Id = "one", Name = "Origin", Enabled = true, WanCapMode = WanCapMode.Off };
    private readonly RemoteServer _backup = new() { Id = "two", Name = "Backup", Enabled = true, WanCapMode = WanCapMode.Off };
    private readonly FederationMediaSourceNameFilter _labels;
    private readonly FederationCanDownloadFilter _downloads;

    public FederationBrowseItemsTests()
    {
        _plugin.Configuration.RemoteServers.AddRange([_origin, _backup]);
        _viewer.AddDefaultPermissions();
        _viewer.SetPermission(PermissionKind.EnableContentDownloading, true);
        var auth = new Mock<IAuthorizationContext>();
        auth.Setup(a => a.GetAuthorizationInfo(It.IsAny<HttpContext>())).ReturnsAsync(
            new AuthorizationInfo { User = _viewer, DeviceId = "tv", Client = "Jellyfin Android TV", IsAuthenticated = true });
        var monitor = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, _clients.Object);
        var manager = new FederationLibraryManager(_library.Object, NullLogger<FederationLibraryManager>.Instance, _clients.Object,
            _cache, monitor, Mock.Of<IMediaStreamRepository>());
        _labels = new FederationMediaSourceNameFilter(_library.Object, manager, auth.Object,
            new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance, _cache));
        _downloads = new FederationCanDownloadFilter(auth.Object, Mock.Of<IUserManager>(), _library.Object,
            new FederationDeviceDownloadService(manager, _clients.Object, NullLogger<FederationDeviceDownloadService>.Instance),
            NullLogger<FederationCanDownloadFilter>.Instance);
        _library.Setup(l => l.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => _items.GetValueOrDefault(id));
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery q) =>
        {
            _queries.Add(q.ItemIds);
            return q.ItemIds.Reverse().Where(_items.ContainsKey).Select(id => _items[id]).ToArray();
        });
    }

    public void Dispose() => _plugin.Dispose();

    private BaseItemDto Card(bool rich = true)
    {
        var id = Guid.NewGuid();
        var tag = $"tt{1000000 + _items.Count}";
        var entry = _cache.UpsertByProviderId("Movies", "imdb", tag, new BaseItemDto { Name = tag }, _origin.Id, Guid.NewGuid(), 0, "Movie");
        _cache.UpsertByProviderId("Movies", "imdb", tag, new BaseItemDto { Name = tag }, _backup.Id, Guid.NewGuid(), 1, "Movie");
        _items.Add(id, new Movie { Id = id, Name = tag, ProviderIds = new Dictionary<string, string> { ["FederationKey"] = entry.Key } });
        return new BaseItemDto { Id = id, Type = BaseItemKind.Movie, MediaType = MediaType.Video, LocationType = LocationType.Remote,
            CanDownload = false, MediaSources = rich ? [new MediaSourceInfo { Id = id.ToString("N"), Name = "Auto" }] : null };
    }

    private async Task Run(object value, Guid? routeId = null, bool downloadsOnly = false)
    {
        var route = new RouteData();
        if (routeId.HasValue) route.Values["itemId"] = routeId.Value;
        var action = new ActionContext(new DefaultHttpContext(), route, new ActionDescriptor());
        var result = new ObjectResult(value);
        var context = new ResultExecutingContext(action, [], result, this);
        Task<ResultExecutedContext> Next() => Task.FromResult(new ResultExecutedContext(action, [], result, this));
        if (!downloadsOnly) await _labels.OnResultExecutionAsync(context, Next);
        await _downloads.OnResultExecutionAsync(context, Next);
    }

    [Fact]
    public async Task StandardLayoutOnlyFiltersViewerPresentationAndKeepsSelections()
    {
        _plugin.Configuration.UseJellyfinLayout = true;
        var first = Card();
        string[] tags = ["Federated", "Drama", "🌐 Origin", "federation-hidden-abcd"];
        first.Tags = tags;
        _items[first.Id].Tags = tags;
        await Run(new[] { first });
        Assert.Equal(new[] { "Drama" }, first.Tags);
        Assert.Same(tags, _items[first.Id].Tags);
        Assert.Equal(new[] { "Auto", "ORIGIN", "BACKUP" }, first.MediaSources!.Select(x => x.Name));
        _backup.Enabled = false;
        first.Tags = tags;
        await Run(first);
        Assert.Equal(new[] { "Drama" }, first.Tags);
        Assert.Equal("ORIGIN", Assert.Single(first.MediaSources!).Name);
        _cache.PruneServerSources("Movies", _backup.Id, []);
        await Run(first);
        Assert.Equal("Original", Assert.Single(first.MediaSources!).Name);
        _viewer.SetPermission(PermissionKind.IsAdministrator, true);
        first.Tags = tags;
        await Run(first);
        Assert.Same(tags, first.Tags);
    }

    [Fact]
    public async Task StandardLayoutCleansTagOnlyResponsesWithoutTouchingLocalOrVersionData()
    {
        _plugin.Configuration.UseJellyfinLayout = true;
        _plugin.Configuration.EnableDedup = false;
        var group = Enumerable.Range(0, 504).Select(_ => Card(false)).ToArray();
        var local = group[^1];
        _items[local.Id].ProviderIds.Clear();
        string[] tags = ["Federated", "Drama", "🌐 Origin"];
        foreach (var card in group) { card.Tags = tags; card.MediaSourceCount = 7; }
        await Run(group);
        Assert.All(group[..^1], card => Assert.Equal(new[] { "Drama" }, card.Tags));
        Assert.All(group, card => Assert.Equal(7, card.MediaSourceCount));
        Assert.Same(tags, local.Tags);
        Assert.All(_queries, ids => Assert.InRange(ids.Length, 1, FederationBrowseItems.BatchSize));
        var show = Card(false);
        show.Type = BaseItemKind.Series;
        show.Tags = tags;
        await Run(show);
        Assert.Equal(new[] { "Drama" }, show.Tags);
        Assert.Null(show.MediaSources);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NativePageReusesOneExactLocalLookupForSourcesCountsAndDownloadFlags(bool rich)
    {
        var cards = Enumerable.Range(0, 250).Select(i => Card(rich || i % 2 == 0)).ToArray();
        await Run(new QueryResult<BaseItemDto>(cards));
        Assert.Equal(cards.Select(c => c.Id), Assert.Single(_queries));
        _library.Verify(l => l.GetItemList(It.Is<InternalItemsQuery>(q => !q.GroupByPresentationUniqueKey && !q.EnableTotalRecordCount)), Times.Once);
        _library.Verify(l => l.GetItemById(It.IsAny<Guid>()), Times.Never);
        _clients.VerifyNoOtherCalls();
        Assert.All(cards, card =>
        {
            Assert.True(card.CanDownload);
            Assert.Equal(2, card.MediaSourceCount);
            if (card.MediaSources == null) return;
            Assert.Equal(new[] { "Auto", "ORIGIN", "BACKUP" }, card.MediaSources.Select(s => s.Name));
            Assert.Equal(card.Id.ToString("N"), card.MediaSources[0].Id);
            var entry = _cache.GetEntryByKey(_items[card.Id].ProviderIds["FederationKey"])!;
            var expected = entry.GetSourcesSnapshot().Select(s => FederationMediaSourceProvider.BuildSourceId(s));
            Assert.Equal(expected, card.MediaSources.Skip(1).Select(s => s.Id));
            Assert.All(card.MediaSources.Skip(1), copy => Assert.Null(copy.Path));
        });
    }

    [Fact]
    public async Task DuplicateCardsMissingItemsAndChangedPermissionsStayScopedToEachResponse()
    {
        var first = Card();
        var missing = Card();
        _items.Remove(missing.Id);
        var same = new BaseItemDto { Id = first.Id, MediaSources = [new MediaSourceInfo { Id = first.Id.ToString("N") }] };
        await Run(new[] { first, missing, same });
        Assert.Equal(2, Assert.Single(_queries).Length);
        Assert.Equal(2, same.MediaSourceCount);
        Assert.True(first.CanDownload);
        Assert.False(missing.CanDownload);
        Assert.Single(missing.MediaSources!);
        _backup.FriendUserAccessRules.Add(new RemoteUserAccessRule
        {
            RemoteUserId = _viewer.Id.ToString("N"), Mode = RemoteUserAccessMode.Blocked
        });
        _origin.PeerAllowsDownloads = false;
        first.CanDownload = false;
        await Run(new[] { first, missing });
        Assert.Equal(2, _queries.Count);
        Assert.Equal("ORIGIN", Assert.Single(first.MediaSources!).Name);
        Assert.False(first.CanDownload);
    }

    [Fact]
    public async Task SameInitialsAreDistinguishableAndLosingAnOwnerDropsTheOldFileCount()
    {
        _origin.Name = "Family Films";
        _backup.Name = "Florida Films";
        var rich = Card();
        var grid = Card(false);
        await Run(new[] { rich, grid });
        Assert.Contains("Family Films", rich.MediaSources![1].Name);
        Assert.Contains("Florida Films", rich.MediaSources![2].Name);
        Assert.Equal(2, grid.MediaSourceCount);
        _backup.Enabled = false;
        await Run(new[] { rich, grid });
        Assert.Single(rich.MediaSources);
        Assert.Equal(1, grid.MediaSourceCount);
    }

    [Fact]
    public async Task DownloadFilterSkipsLibraryWorkForAccountsWithNoDownloadPermission()
    {
        var cards = new[] { Card(), Card() };
        _viewer.SetPermission(PermissionKind.EnableContentDownloading, false);
        await Run(cards, downloadsOnly: true);
        Assert.Empty(_queries);
        _library.Verify(l => l.GetItemById(It.IsAny<Guid>()), Times.Never);
        Assert.All(cards, card => Assert.False(card.CanDownload));
    }

    [Fact]
    public async Task LargeDownloadPagesAreBoundedAndKeepTheirOrder()
    {
        var cards = Enumerable.Range(0, 1002).Select(_ => Card(false)).ToArray();
        await Run(cards, downloadsOnly: true);
        Assert.Equal(new[] { 500, 500, 2 }, _queries.Select(q => q.Length));
        Assert.Equal(cards.Select(c => c.Id), _queries.SelectMany(q => q));
        Assert.All(cards, c => Assert.True(c.CanDownload));
    }

    [Theory]
    [InlineData("GetItem", "allowed")]
    [InlineData("GetItemLegacy", "allowed")]
    [InlineData("GetItem", "blocked")]
    [InlineData("GetItem", "revoked-during-read")]
    [InlineData("GetItem", "different-user")]
    [InlineData("GetItem", "hidden-parent")]
    [InlineData("GetItem", "real-version")]
    [InlineData("GetItem", "post")]
    [InlineData("GetDownload", "other-action")]
    public async Task SelectorMetadataRequiresAnIssuedVisibleVersionAndNativeLookup(string action, string scenario)
    {
        var dto = Card();
        await Run(dto);
        var selector = Guid.Parse(dto.MediaSources![2].Id);
        var http = new DefaultHttpContext();
        http.Request.Method = scenario == "post" ? "POST" : "GET";
        var api = new ActionContext(http, new RouteData(), new ActionDescriptor
        {
            RouteValues = new Dictionary<string, string?> { ["controller"] = "UserLibrary", ["action"] = action }
        });
        var request = new ActionExecutingContext(api, [], new Dictionary<string, object?>
        {
            ["itemId"] = selector, ["userId"] = scenario == "different-user" ? Guid.NewGuid() : _viewer.Id
        }, this);
        _library.Setup(l => l.GetItemById<BaseItem>(dto.Id, _viewer)).Returns(_items[dto.Id]);
        if (scenario == "blocked") _backup.FriendUserAccessRules.Add(new RemoteUserAccessRule
            { RemoteUserId = _viewer.Id.ToString("N"), Mode = RemoteUserAccessMode.Blocked });
        if (scenario == "hidden-parent") _items.Remove(dto.Id);
        if (scenario == "real-version") _items.Add(selector, new Movie { Id = selector });
        var executed = new ActionExecutedContext(api, [], this);
        Guid? lookup = null;
        await _labels.OnActionExecutionAsync(request, () =>
        {
            lookup = (Guid)request.ActionArguments["itemId"]!;
            if (scenario == "revoked-during-read") _backup.Enabled = false;
            executed.Result = new ObjectResult(new BaseItemDto { Id = lookup.Value, Path = "private" });
            return Task.FromResult(executed);
        });
        if (scenario is "post" or "other-action" or "real-version")
        {
            Assert.Equal(selector, lookup);
            return;
        }

        Assert.Equal("private, no-store", http.Response.Headers.CacheControl);
        if (scenario is not ("allowed" or "revoked-during-read"))
        {
            Assert.Null(lookup);
            Assert.IsType<NotFoundResult>(request.Result);
            return;
        }

        Assert.Equal(dto.Id, lookup);
        if (scenario == "revoked-during-read") Assert.IsType<NotFoundResult>(executed.Result);
        else
        {
            var response = Assert.IsType<BaseItemDto>(Assert.IsType<ObjectResult>(executed.Result).Value);
            Assert.Null(response.Path);
            Assert.Empty(response.MediaStreams);
            Assert.Null(Assert.Single(response.MediaSources).Path);
        }
    }

    [Fact]
    public async Task RankedPlaybackLabelUsesTheDeviceChoiceWhileTheCatalogKeepsItsOwnOrder()
    {
        var dto = Card();
        var entry = _cache.GetEntryByKey(_items[dto.Id].ProviderIds["FederationKey"])!;
        var source = entry.GetSourcesSnapshot().Single(s => s.ServerId == _backup.Id);
        ViewerCopyBinding.Shared.Bind(_viewer.Id, "tv", dto.Id, SourceCandidateFactory.Key(source), null);
        try
        {
            var auto = new MediaSourceInfo { Id = dto.Id.ToString("N"), Name = "Auto" };
            var named = new MediaSourceInfo { Id = Guid.NewGuid().ToString("N"), Name = "Explicit" };
            var play = new MediaBrowser.Model.MediaInfo.PlaybackInfoResponse { MediaSources = [named, auto] };
            await Run(play, dto.Id);
            Assert.Equal("Auto · BACKUP", auto.Name);
            Assert.Equal("Explicit", named.Name);
            await Run(dto);
            Assert.Equal("Auto", dto.MediaSources![0].Name);

            _backup.Enabled = false;
            auto.Name = "Current fallback";
            await Run(play, dto.Id);
            Assert.Equal("Current fallback", auto.Name);
        }
        finally { ViewerCopyBinding.Shared.Forget(_viewer.Id, "tv", dto.Id); }
    }
}
