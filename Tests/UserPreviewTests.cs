using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Data;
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
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class UserPreviewTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly RemoteServer _peer = new() { Id = "peer", Name = "Friend", PeerAllowsDownloads = true };
    private readonly User _admin = new("admin", "test", "test") { Id = Guid.NewGuid() };
    private readonly User _viewer = new("viewer", "test", "test") { Id = Guid.NewGuid() };
    private readonly Mock<ILibraryManager> _library = new();
    private readonly Mock<IRemoteServerClientFactory> _clients = new(MockBehavior.Strict);
    private readonly FederationItemCache _cache = new(NullLogger<FederationItemCache>.Instance);
    private readonly List<BaseItem> _items = new();
    private readonly FederationAvailabilityService _availability;
    private readonly UserPreviewController _controller;
    private readonly AuthorizationInfo _auth = new() { IsAuthenticated = true };
    private readonly UserPreviewRequest _request;

    public UserPreviewTests()
    {
        _admin.AddDefaultPermissions();
        _admin.SetPermission(PermissionKind.IsAdministrator, true);
        _viewer.AddDefaultPermissions();
        _viewer.SetPermission(PermissionKind.EnableMediaPlayback, true);
        _viewer.SetPermission(PermissionKind.EnableContentDownloading, true);
        _auth.User = _admin;
        var authorization = new Mock<IAuthorizationContext>();
        authorization.Setup(a => a.GetAuthorizationInfo(It.IsAny<HttpContext>())).ReturnsAsync(_auth);
        var users = new Mock<IUserManager>();
        users.Setup(u => u.GetUserById(_viewer.Id)).Returns(_viewer);
        users.Setup(u => u.GetUserById(_admin.Id)).Returns(_admin);
        _plugin.Configuration.RemoteServers.Add(_peer);
        _plugin.Configuration.LibraryMappings.Add(new LibraryMapping { LocalLibraryName = "Films", RemoteServerIds = [_peer.Id] });
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) => _items.Where(i => q.ItemIds.Contains(i.Id)).ToArray());
        _library.Setup(l => l.GetItemIds(It.IsAny<InternalItemsQuery>()))
            .Returns((InternalItemsQuery q) => _items.Where(i => q.ItemIds.Contains(i.Id)).Select(i => i.Id).ToList());
        var monitor = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, _clients.Object);
        var manager = new FederationLibraryManager(_library.Object, NullLogger<FederationLibraryManager>.Instance,
            _clients.Object, _cache, monitor, Mock.Of<MediaBrowser.Controller.Persistence.IMediaStreamRepository>());
        var persistence = new FederationItemPersistenceService(_library.Object, NullLogger<FederationItemPersistenceService>.Instance,
            manager, Mock.Of<IItemPersistenceService>());
        _availability = new FederationAvailabilityService(NullLogger<FederationAvailabilityService>.Instance,
            _clients.Object, new ExternalCatalogRegistry([]), persistence);
        _controller = new UserPreviewController(authorization.Object, users.Object, _library.Object, manager, _availability)
            { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        _request = new UserPreviewRequest(_viewer.Id.ToString("N"), _peer.Id, "Films");
    }

    private void Add(string name)
    {
        var dto = new BaseItemDto { Name = name, Id = Guid.NewGuid(), OfficialRating = "R" };
        var entry = _cache.UpsertRaw("Films", _peer.Id, dto.Id, dto, 0, "Movie");
        var movie = new Movie { Id = Guid.NewGuid(), Name = name, ProviderIds = new Dictionary<string, string> { ["FederationKey"] = entry.Key } };
        _library.Setup(l => l.GetNewItemId(entry.FederationPath, typeof(Movie))).Returns(movie.Id);
        _library.Setup(l => l.GetItemById<BaseItem>(movie.Id, _viewer)).Returns(movie);
        _library.Setup(l => l.GetItemById<BaseItem>(movie.Id, _admin)).Returns(movie);
        _items.Add(movie);
    }

    private async Task<UserPreviewPage> Page(UserPreviewRequest? request = null)
        => Assert.IsType<UserPreviewPage>(Assert.IsType<OkObjectResult>(await _controller.Preview(request ?? _request, default)).Value);

    [Fact]
    public async Task OrdinaryUserCannotPreviewEvenTheAdmin()
    {
        Assert.Equal("RequiresElevation", typeof(UserPreviewController).GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        _auth.User = _viewer;
        var result = await _controller.Preview(_request with { UserId = _admin.Id.ToString() }, default);
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(result).StatusCode);
        _library.VerifyNoOtherCalls();
        _clients.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ChecksCurrentUserAndFriendDownloadRulesWithoutAnOwnerRequest()
    {
        Add("Pilot");
        var row = Assert.Single((await Page()).Items);
        Assert.True(row.Browse && row.Play && row.Download);
        _viewer.SetPermission(PermissionKind.EnableContentDownloading, false);
        row = Assert.Single((await Page()).Items);
        Assert.False(row.Download);
        Assert.Contains("Jellyfin account", row.DownloadReason);
        _viewer.SetPermission(PermissionKind.EnableContentDownloading, true);
        _peer.FriendUserAccessRules.Add(new RemoteUserAccessRule { RemoteUserId = _viewer.Id.ToString(), AllowDownload = false });
        _viewer.SetPermission(PermissionKind.EnableMediaPlayback, false);
        row = Assert.Single((await Page()).Items);
        Assert.True(row.Browse);
        Assert.False(row.Play || row.Download);
        Assert.Contains("friend", row.DownloadReason);
        _clients.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("rating")]
    [InlineData("blocked")]
    [InlineData("library")]
    [InlineData("changed")]
    public async Task DoesNotReturnRestrictedTitleOrSourceIdentifiers(string change)
    {
        Add("Private Film");
        if (change == "library") _library.Setup(l => l.GetItemById<BaseItem>(_items[0].Id, _viewer)).Returns((BaseItem?)null);
        if (change == "changed") _items[0].ProviderIds["FederationKey"] = "other";
        if (change == "rating") _peer.FriendUserAccessRules.Add(new RemoteUserAccessRule
            { RemoteUserId = _viewer.Id.ToString(), MaxAllowedRating = "G" });
        if (change == "blocked") _peer.FriendUserAccessRules.Add(new RemoteUserAccessRule
            { RemoteUserId = _viewer.Id.ToString(), Mode = RemoteUserAccessMode.Blocked });
        var page = await Page();
        if (change == "changed")
        {
            Assert.Empty(page.Items);
            return;
        }
        var row = Assert.Single(page.Items);
        Assert.Null(row.Name);
        Assert.False(row.Browse || row.Play || row.Download);
        if (change == "rating") Assert.Contains("rating", row.Reason);
        var json = JsonSerializer.Serialize(page);
        Assert.DoesNotContain("Private Film", json);
        Assert.DoesNotContain(_peer.Id, json);
        _clients.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RestrictedAdminCannotInferTitlesFromSearchOrPagination()
    {
        Add("Hidden");
        _library.Setup(l => l.GetItemById<BaseItem>(_items[0].Id, _admin)).Returns((BaseItem?)null);
        for (var i = 0; i < 20; i++) Add($"Title {i}");
        var page = await Page();
        Assert.False(page.HasMore);
        Assert.Equal(20, page.Items.Count);
        var search = await Page(_request with { Search = "Hidden" });
        Assert.Empty(search.Items);
        Assert.Equal(0, search.NextOffset);
    }

    [Fact]
    public async Task LocalHideTakesEffectBeforeTheLibraryRowIsRemoved()
    {
        Add("Private Film");
        _plugin.Configuration.HiddenFederatedItemIds.Add(_items[0].ProviderIds["FederationKey"].ToUpperInvariant());
        Assert.Empty((await Page()).Items);
        _clients.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task PagesByTitleAndFiltersBeforeCheckingThePage()
    {
        for (int n = 20; n >= 0; --n) Add($"Film {n:00}");
        var first = await Page();
        Assert.Equal(20, first.Items.Count);
        Assert.True(first.HasMore);
        Assert.Equal("Film 00", first.Items[0].Name);
        var second = await Page(_request with { Offset = first.NextOffset });
        Assert.False(second.HasMore);
        Assert.Equal("Film 20", Assert.Single(second.Items).Name);
        Assert.Equal("Film 01", Assert.Single((await Page(_request with { Search = "film 01" })).Items).Name);
        _clients.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OfflineFriendIsReportedBeforeInspectingTitles()
    {
        _availability.RecordResult(_peer, false, "offline");
        _availability.RecordResult(_peer, false, "offline");
        var page = await Page();
        Assert.Equal("offline", page.Availability);
        Assert.Empty(page.Items);
        _library.VerifyNoOtherCalls();
    }

    public void Dispose()
    {
        _availability.Dispose();
        _plugin.Dispose();
    }
}
