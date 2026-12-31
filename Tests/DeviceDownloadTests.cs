using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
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

/// <summary>
/// Any viewer can save a friend's title to their device with their app's own
/// Download button: the button is offered when the friend allows it, the file comes
/// straight from the friend when it can, and every refusal says why.
/// </summary>
[Collection("PluginInstance")]
public partial class DeviceDownloadTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly FederationItemCache _cache = new(NullLogger<FederationItemCache>.Instance);
    private readonly Mock<ILibraryManager> _library = new();
    private readonly Guid _remoteId = Guid.NewGuid();
    private readonly User _viewer;
    private readonly RemoteServer _friend;
    private readonly FederatedCacheEntry _entry;
    private readonly Movie _movie;

    public DeviceDownloadTests()
    {
        _viewer = new User("viewer", "auth", "reset") { Id = Guid.NewGuid() };
        _viewer.AddDefaultPermissions();
        _viewer.SetPermission(PermissionKind.EnableContentDownloading, true);
        _friend = new RemoteServer { Id = "friend", Name = "Friend", Url = "https://friend.example", ApiKey = "k", Enabled = true, Kind = ServerKind.Jellyfin };
        _plugin.Configuration.RemoteServers.Add(_friend);
        _entry = _cache.UpsertRaw("Movies", "friend", _remoteId, new BaseItemDto { Name = "Dune", ProductionYear = 2021, Container = "mkv" }, 0, "Movie");
        _movie = new Movie { Id = Guid.NewGuid(), Name = "Dune", ProductionYear = 2021, Path = "http://127.0.0.1:8096/Plugins/Federation/Stream?x=1", ProviderIds = new Dictionary<string, string> { ["FederationKey"] = _entry.Key } };
    }

    public void Dispose() => _plugin.Dispose();

    private FederationDeviceDownloadService Service(HttpMessageHandler handler)
    {
        var factory = new Mock<IRemoteServerClientFactory>();
        factory.Setup(f => f.GetClient(It.IsAny<RemoteServer>()))
            .Returns((RemoteServer server) => new RemoteServerClient(server, NullLogger.Instance, new HttpClient(handler) { BaseAddress = new Uri(server.Url) }));
        var monitor = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, factory.Object);
        var manager = new FederationLibraryManager(_library.Object, NullLogger<FederationLibraryManager>.Instance, factory.Object,
            _cache, monitor, Mock.Of<MediaBrowser.Controller.Persistence.IMediaStreamRepository>());
        return new FederationDeviceDownloadService(manager, factory.Object, NullLogger<FederationDeviceDownloadService>.Instance);
    }

    [Fact]
    public void DeviceNames_PreserveMusicAndMultiEpisodeDetails()
    {
        var song = new MediaBrowser.Controller.Entities.Audio.Audio
        {
            Name = "Song", Album = "Album", Artists = new[] { "Artist" }, IndexNumber = 2
        };
        Assert.Equal("Artist - Album - 02 - Song.flac", FederationDeviceDownloadService.LocalFileName(song, "flac", true));
        var episode = new Episode { Name = "Pilot", SeriesName = "Show", ParentIndexNumber = 1, IndexNumber = 2, IndexNumberEnd = 3 };
        Assert.Equal("Show - S01E02-E03 - Pilot.mkv", FederationDeviceDownloadService.LocalFileName(episode, "mkv", false));
        Assert.Equal("_CON.mkv", DeviceDownload.SafeFileName("CON.mkv"));
        Assert.Equal("_LPT².mp4", DeviceDownload.SafeFileName("LPT².mp4"));
        Assert.Equal("_COM1.mkv", DeviceDownload.SafeFileName("COM1" + new string(' ', 200) + "title.mkv"));
        Assert.Equal("download", DeviceDownload.SafeFileName(". . ."));
        Assert.Equal("test.mkv", DeviceDownload.SafeFileName("test\u202e.mkv"));
        Assert.Equal("Film.mkv", DeviceDownload.TitleFileName("Film.mkv", null, "mkv", "mp4"));
        var unicode = DeviceDownload.SafeFileName(string.Concat(Enumerable.Repeat("\U0001F34E", 100)) + ".mkv");
        Assert.True(Encoding.UTF8.GetByteCount(unicode) <= 200);
        Assert.EndsWith(".mkv", unicode);
        Assert.True(DeviceDownload.SafeFileName("test." + new string('a', 300)).Length <= 200);
        Assert.Equal(new[] { "https://friend.example:8096/jellyfin", "https://friend.example/jellyfin" },
            DeviceDownload.HttpsCandidates("http://friend.example:8096/jellyfin/"));
    }

    [Fact]
    public async Task DeviceResume_RejectsMalformedRangesAndChangedRevisionBeforePermit()
    {
        var source = _entry.Sources.Single();
        source.LinkedRevision = "first";
        var handler = new PermitHandler();
        var service = Service(handler);
        Assert.IsType<RedirectResult>(await DownloadAsync(service, null));
        var tag = _response.Headers.ETag.ToString();
        foreach (var invalid in new[] { "bytes=-0", "bytes=3-2", "bytes=0-1,3-4", "other=0-1" })
            Assert.Equal(416, Assert.IsType<ObjectResult>(await DownloadAsync(service, invalid, ifRange: tag)).StatusCode);
        source.LinkedRevision = "second";
        Assert.Equal(409, Assert.IsType<ObjectResult>(await DownloadAsync(service, "bytes=4-", ifRange: tag)).StatusCode);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public void AttachmentHeader_KeepsUnicodeNames_AndNeverInjectsHeaders()
    {
        var header = DeviceDownload.AttachmentHeader("Amélie \"2001\"\r\nSet-Cookie: x.mkv");
        Assert.StartsWith("attachment", header);
        Assert.DoesNotContain("\r", header);
        Assert.DoesNotContain("\n", header);
        Assert.Contains("filename*=UTF-8''", header);
        Assert.Contains("Am%C3%A9lie", header);

        Assert.Equal("download", DeviceDownload.SafeFileName("  ..  "));
        Assert.Equal("download", DeviceDownload.SafeFileName(null));
        Assert.Equal("etcpasswd", DeviceDownload.SafeFileName("../etc/passwd"));
        var longName = DeviceDownload.SafeFileName(new string('a', 400) + ".mkv");
        Assert.True(longName.Length <= 200);
        Assert.EndsWith(".mkv", longName);
    }

    [Fact]
    public void TitleFileName_UsesYearAndTheFriendsContainer()
    {
        Assert.Equal("Dune (2021).mkv", DeviceDownload.TitleFileName("Dune", 2021, "mkv", "mp4"));
        Assert.Equal("Dune (2021).mkv", DeviceDownload.TitleFileName("Dune.MKV", 2021, "mkv", "mp4"));
        Assert.Equal("Dune (2021).mov", DeviceDownload.TitleFileName("Dune (2021)", 2021, "mov,mp4,m4a", "mkv"));
        Assert.Equal("Dune.mkv", DeviceDownload.TitleFileName("Dune", null, "not a container!", "mkv"));

        var episode = new Episode { Name = "Pilot", SeriesName = "Show", ParentIndexNumber = 1, IndexNumber = 2 };
        Assert.Equal("Show - S01E02 - Pilot.mkv", FederationDeviceDownloadService.LocalFileName(episode, "mkv", audio: false));
        Assert.Equal("Song.flac", FederationDeviceDownloadService.LocalFileName(new MediaBrowser.Controller.Entities.Audio.Audio { Name = "Song" }, "flac", audio: true));
    }

    [Theory]
    [InlineData(true, "https://friend.example", "https", DeviceDownloadRoute.Redirect)]
    [InlineData(true, "http://friend.example", "https", DeviceDownloadRoute.Relay)]
    [InlineData(true, "https://friend.example", "http", DeviceDownloadRoute.Redirect)]
    [InlineData(true, "http://friend.example", "http", DeviceDownloadRoute.Redirect)]
    [InlineData(false, "https://friend.example", "https", DeviceDownloadRoute.Relay)]
    [InlineData(true, "not a url", "https", DeviceDownloadRoute.Relay)]
    public void Route_RedirectsUnlessTheFriendIsOldOrWouldDowngradeAnHttpsApp(bool namesFile, string friend, string scheme, DeviceDownloadRoute expected)
        => Assert.Equal(expected, DeviceDownload.Decide(namesFile, friend, scheme).Route);

    [Fact]
    public void Route_RebuildsAnHttpFriendOnHttps_WhenItIsReachableThere()
    {
        Assert.Equal("https://friend.example:8920", DeviceDownload.HttpsForm("http://friend.example:8920"));
        Assert.Equal("https://friend.example", DeviceDownload.HttpsForm("http://friend.example"));
        Assert.Null(DeviceDownload.HttpsForm("https://friend.example"));

        var (route, baseUrl, reason) = DeviceDownload.Decide(true, "http://friend.example", "https", "https://friend.example");
        Assert.Equal(DeviceDownloadRoute.Redirect, route);
        Assert.Equal("https://friend.example", baseUrl);
        Assert.Null(reason);
        Assert.NotNull(DeviceDownload.Decide(false, "https://friend.example", "https").Reason);
        Assert.Contains("https", DeviceDownload.Decide(true, "http://friend.example", "https").Reason);
    }

    [Fact]
    public void FriendUrl_CarriesOnlyTheDownloadPermit()
    {
        var url = DeviceDownload.FriendDownloadUrl("https://friend.example/", _remoteId, "a b+c", audio: true);
        Assert.Equal($"https://friend.example/Plugins/Federation/DirectStream/{_remoteId:N}?token=a%20b%2Bc&download=true&audio=true", url);
        Assert.DoesNotContain("api_key", url, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FriendAllows_FollowsTheFriendsSwitches_AndOnlyThatViewersRule()
    {
        var other = Guid.NewGuid();
        Assert.True(FederationDeviceDownloadService.FriendAllows(_friend, _viewer.Id, "Movies", _remoteId, _cache));

        _friend.PeerAllowsDownloads = false;
        Assert.False(FederationDeviceDownloadService.FriendAllows(_friend, _viewer.Id, "Movies", _remoteId, _cache));
        _friend.PeerAllowsDownloads = null;

        _friend.FriendUserAccessRules.Add(new RemoteUserAccessRule { RemoteUserId = _viewer.Id.ToString("N"), AllowDownload = false });
        Assert.False(FederationDeviceDownloadService.FriendAllows(_friend, _viewer.Id, "Movies", _remoteId, _cache));
        Assert.True(FederationDeviceDownloadService.FriendAllows(_friend, other, "Movies", _remoteId, _cache));

        _friend.FriendUserAccessRules[0] = new RemoteUserAccessRule { RemoteUserId = _viewer.Id.ToString("N"), Mode = RemoteUserAccessMode.Blocked };
        Assert.False(FederationDeviceDownloadService.FriendAllows(_friend, _viewer.Id, "Movies", _remoteId, _cache));
        _friend.FriendUserAccessRules.Clear();

        _friend.Kind = ServerKind.Plex;
        Assert.False(FederationDeviceDownloadService.FriendAllows(_friend, _viewer.Id, "Movies", _remoteId, _cache));
        _friend.Kind = ServerKind.Jellyfin;
        _friend.Enabled = false;
        Assert.False(FederationDeviceDownloadService.FriendAllows(_friend, _viewer.Id, "Movies", _remoteId, _cache));
    }

    [Fact]
    public void CanOffer_NeedsTheViewersOwnDownloadPermission_AndAFile()
    {
        var service = Service(new PermitHandler());
        Assert.True(service.CanOffer(_viewer, _movie));

        Assert.False(service.CanOffer(_viewer, new Series { Id = Guid.NewGuid(), ProviderIds = _movie.ProviderIds }));

        _viewer.SetPermission(PermissionKind.EnableContentDownloading, false);
        Assert.False(service.CanOffer(_viewer, _movie));
    }

    [Fact]
    public async Task Plan_SendsTheViewerStraightToTheFriend_WithAViewerBoundPermit()
    {
        var handler = new PermitHandler { NamesFile = true };
        var plan = await Service(handler).PlanAsync(_viewer, _movie, "https", CancellationToken.None);

        Assert.Equal(200, plan.Status);
        Assert.Equal(DeviceDownloadRoute.Redirect, plan.Route);
        Assert.StartsWith($"https://friend.example/Plugins/Federation/DirectStream/{_remoteId:N}?token=permit-1&download=true", plan.Url);
        Assert.Equal("Dune (2021).mkv", plan.FileName);
        Assert.Equal(_viewer.Id.ToString("N"), handler.LastUserId);
        Assert.Equal("Download", handler.LastPurpose);
    }

    private HttpResponse _response = null!;

    private async Task<IActionResult?> DownloadAsync(FederationDeviceDownloadService service, string? range, string device = "phone", string? ifRange = null, string method = "GET")
    {
        var info = new AuthorizationInfo { DeviceId = device, IsAuthenticated = true };
        typeof(AuthorizationInfo).GetProperty("User")!.SetValue(info, _viewer);
        var auth = new Mock<IAuthorizationContext>();
        auth.Setup(a => a.GetAuthorizationInfo(It.IsAny<HttpContext>())).ReturnsAsync(info);
        _library.Setup(l => l.GetItemById(_movie.Id)).Returns(_movie);
        _library.Setup(l => l.GetItemById<BaseItem>(_movie.Id, _viewer)).Returns(_movie);
        var users = new Mock<IUserManager>();
        users.Setup(u => u.GetUserById(_viewer.Id)).Returns(_viewer);
        var filter = new FederationDeviceDownloadFilter(auth.Object, users.Object, _library.Object,
            service, new FederationStreamHandler(NullLogger<FederationStreamHandler>.Instance, null!, null!, null!, null!, null!),
            NullLogger<FederationDeviceDownloadFilter>.Instance);
        var context = Context("Library", "GetDownload", _movie.Id);
        context.HttpContext.Request.Method = method;
        context.HttpContext.Request.Scheme = "https";
        context.HttpContext.Request.Headers.Range = range;
        context.HttpContext.Request.Headers.IfRange = ifRange;
        _response = context.HttpContext.Response;
        _response.Body = new System.IO.MemoryStream();
        await filter.OnActionExecutionAsync(context, () => throw new InvalidOperationException());
        return context.Result;
    }

    [Fact]
    public async Task DeviceResume_NewPinAfterRestartCannotAuthorizeOldPartial()
    {
        var sibling = new RemoteServer { Id = "other", Name = "Other", Url = "https://other.example", Enabled = true, ApiKey = "k" };
        _plugin.Configuration.RemoteServers.Add(sibling);
        var entry = _cache.UpsertByProviderId("Movies", "Tmdb", "1", new BaseItemDto { Name = "Dune" }, _friend.Id, Guid.NewGuid(), 0, "Movie");
        _movie.ProviderIds["FederationKey"] = entry.Key;
        var original = entry.Sources.Single();
        original.Size = 1000;
        entry.Sources.Add(new FederatedSource { ServerId = sibling.Id, RemoteItemId = original.RemoteItemId, Size = 1000, Priority = 1 });
        var handler = new PermitHandler { NamesFile = false };
        var relay = new RelayHandler();
        using var upstream = new HttpClient(relay);
        var previous = FederationStreamHandler.HttpClientOverride;
        FederationStreamHandler.HttpClientOverride = upstream;
        try
        {
            Assert.IsType<EmptyResult>(await DownloadAsync(Service(handler), "bytes=0-499"));
            var oldTag = _response.Headers.ETag.ToString();
            Assert.Equal(206, _response.StatusCode);
            var restarted = Service(handler);
            Assert.Equal(409, Assert.IsType<ObjectResult>(await DownloadAsync(restarted, "bytes=500-", ifRange: oldTag)).StatusCode);
            _friend.Enabled = false;
            Assert.IsType<EmptyResult>(await DownloadAsync(restarted, null));
            var tag = _response.Headers.ETag.ToString();
            foreach (var invalid in new[] { null, oldTag, "W/" + tag, "*", "Sun, 06 Nov 1994 08:49:37 GMT" })
            {
                Assert.Equal(409, Assert.IsType<ObjectResult>(await DownloadAsync(restarted, "bytes=500-", ifRange: invalid)).StatusCode);
            }

            // Pruning the old source doesn't turn a provider key into a file identity.
            entry.Sources.Remove(original);
            Assert.Equal(409, Assert.IsType<ObjectResult>(await DownloadAsync(restarted, "bytes=500-")).StatusCode);
            Assert.Equal(2, handler.Calls);
            Assert.StartsWith("\"", oldTag);
            Assert.NotEqual(oldTag, tag);
            Assert.IsType<EmptyResult>(await DownloadAsync(restarted, "bytes=500-", ifRange: tag));
            Assert.Equal(206, _response.StatusCode);
            Assert.Equal(tag, _response.Headers.ETag.ToString());
            Assert.Equal(500, _response.Body.Length);
            Assert.Equal(new[] { "friend.example", "other.example", "other.example" }, relay.Hosts);
            entry.Sources.Single().Size = 1001;
            Assert.Equal(409, Assert.IsType<ObjectResult>(await DownloadAsync(restarted, "bytes=500-", ifRange: tag)).StatusCode);
            Assert.Equal(3, handler.Calls);
        }
        finally
        {
            FederationStreamHandler.HttpClientOverride = previous;
        }
    }

    private sealed class RelayHandler : HttpMessageHandler
    {
        public List<string> Hosts { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Hosts.Add(request.RequestUri!.Host);
            var range = request.Headers.Range?.Ranges.Single();
            var response = new HttpResponseMessage(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(new byte[range == null ? 1000 : 500])
            };
            if (range != null)
            {
                Assert.False(request.Headers.Contains("If-Range"));
                response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(range.From!.Value, range.To ?? 999, 1000);
            }

            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task DeviceResume_OfflineOriginalNeverRedirectsToSameSizeSibling()
    {
        var sibling = new RemoteServer { Id = "other", Name = "Other", Url = "https://other.example", Enabled = true, ApiKey = "k" };
        _plugin.Configuration.RemoteServers.Add(sibling);
        _entry.Sources.Single().Size = 1000;
        // Different servers can use the same item id and byte length for different encodings.
        _entry.Sources.Add(new FederatedSource { ServerId = sibling.Id, RemoteItemId = _remoteId, Size = 1000, Priority = 1 });
        var handler = new PermitHandler();
        var service = Service(handler);
        using var availability = new FederationAvailabilityService(NullLogger<FederationAvailabilityService>.Instance,
            Mock.Of<IRemoteServerClientFactory>(), new ExternalCatalogRegistry(Array.Empty<IExternalCatalogProvider>()), null!);
        var previous = FederationItemPersistenceService.AvailabilityOverride;
        FederationItemPersistenceService.AvailabilityOverride = availability;
        try
        {
            var start = Assert.IsType<RedirectResult>(await DownloadAsync(service, "bytes=0-"));
            Assert.Contains($"/{_remoteId:N}?", start.Url);
            var phoneTag = _response.Headers.ETag.ToString();
            Assert.Equal(409, Assert.IsType<ObjectResult>(await DownloadAsync(service, "bytes=500-")).StatusCode);
            availability.RecordResult(_friend, false, "offline");
            availability.RecordResult(_friend, false, "offline");
            Assert.Equal(503, Assert.IsType<ObjectResult>(await DownloadAsync(service, "bytes=500-", ifRange: phoneTag)).StatusCode);
            Assert.Equal(1, handler.Calls);
            var fresh = Assert.IsType<RedirectResult>(await DownloadAsync(service, null, "tablet"));
            Assert.StartsWith(sibling.Url, fresh.Url);
            var tabletTag = _response.Headers.ETag.ToString();
            availability.RecordResult(_friend, true, null);
            var resume = Assert.IsType<RedirectResult>(await DownloadAsync(service, "bytes=500-", ifRange: phoneTag));
            Assert.Contains($"/{_remoteId:N}?token=permit-3", resume.Url);
            Assert.StartsWith(sibling.Url, Assert.IsType<RedirectResult>(await DownloadAsync(service, "bytes=500-", "tablet", tabletTag)).Url);
        }
        finally
        {
            FederationItemPersistenceService.AvailabilityOverride = previous;
        }
    }

    [Fact]
    public async Task DeviceResume_RechecksLocalAndRemoteConsentWithoutTryingAnotherItem()
    {
        var handler = new PermitHandler();
        var service = Service(handler);
        Assert.IsType<RedirectResult>(await DownloadAsync(service, null));
        var tag = _response.Headers.ETag.ToString();
        _entry.Sources.Add(new FederatedSource { ServerId = _friend.Id, RemoteItemId = Guid.NewGuid(), Priority = 1 });
        _viewer.SetPermission(PermissionKind.EnableContentDownloading, false);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await DownloadAsync(service, "bytes=4-", ifRange: tag)).StatusCode);
        _viewer.SetPermission(PermissionKind.EnableContentDownloading, true);
        _friend.PeerAllowsDownloads = false;
        Assert.Equal(403, Assert.IsType<ObjectResult>(await DownloadAsync(service, "bytes=4-", ifRange: tag)).StatusCode);
        Assert.Equal(1, handler.Calls);
        _friend.PeerAllowsDownloads = true;
        _friend.FriendUserAccessRules.Add(new RemoteUserAccessRule { RemoteUserId = _viewer.Id.ToString("N"), AllowDownload = false });
        Assert.Equal(403, Assert.IsType<ObjectResult>(await DownloadAsync(service, "bytes=4-", ifRange: tag)).StatusCode);
        Assert.Equal(1, handler.Calls);
        _friend.FriendUserAccessRules.Clear();
        handler.Refuse = HttpStatusCode.Forbidden;
        Assert.Equal(403, Assert.IsType<ObjectResult>(await DownloadAsync(service, "bytes=4-", ifRange: tag)).StatusCode);
        Assert.Equal(2, handler.Calls);
        handler.Refuse = null;
        _entry.Sources.RemoveAt(0);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await DownloadAsync(service, "bytes=4-", ifRange: tag)).StatusCode);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task DeviceResume_RawSingleSourceStillAcceptsNativeRangeButNotStaleValidator()
    {
        var handler = new PermitHandler();
        var service = Service(handler);
        Assert.IsType<RedirectResult>(await DownloadAsync(service, null));
        Assert.Equal(409, Assert.IsType<ObjectResult>(await DownloadAsync(service, "bytes=4-", ifRange: "\"wrong\"")).StatusCode);
        var resume = Assert.IsType<RedirectResult>(await DownloadAsync(service, "bytes=4-"));
        Assert.Contains($"/{_remoteId:N}?token=permit-2", resume.Url);
    }

    [Fact]
    public async Task DeviceResume_UnknownOrConflictingStartsRequireRestart()
    {
        var handler = new PermitHandler();
        var service = Service(handler);
        Assert.Equal(409, Assert.IsType<ObjectResult>(await DownloadAsync(service, "bytes=-99")).StatusCode);
        Assert.IsType<RedirectResult>(await DownloadAsync(service, null));
        _entry.Sources.Single().RemoteItemId = Guid.NewGuid();
        Assert.IsType<RedirectResult>(await DownloadAsync(service, null));
        Assert.Equal(409, Assert.IsType<ObjectResult>(await DownloadAsync(service, "bytes=99-")).StatusCode);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task Plan_HttpFriendIsSentToItsHttpsAddress_ForAnHttpsApp_WhenReachable()
    {
        _friend.Url = "http://plan-direct.example";
        var handler = new PermitHandler { NamesFile = true };
        var service = Service(handler);
        service.HttpsProbe = (url, _) => Task.FromResult(url == "https://plan-direct.example");

        var plan = await service.PlanAsync(_viewer, _movie, "https", CancellationToken.None);

        Assert.Equal(DeviceDownloadRoute.Redirect, plan.Route);
        Assert.StartsWith($"https://plan-direct.example/Plugins/Federation/DirectStream/{_remoteId:N}?token=permit-1&download=true", plan.Url);
        Assert.DoesNotContain("api", plan.Url, StringComparison.OrdinalIgnoreCase);
        Assert.Null(plan.RelayReason);
    }

    [Fact]
    public async Task Plan_TriesTheDefaultHttpsPort_WhenTheExplicitPortHasNoHttps()
    {
        Assert.Equal(new[] { "https://p.example:8096", "https://p.example" }, DeviceDownload.HttpsCandidates("http://p.example:8096"));
        Assert.Single(DeviceDownload.HttpsCandidates("http://p.example"));
        Assert.Single(DeviceDownload.HttpsCandidates("http://p.example:443"));

        _friend.Url = "http://plan-port.example:8096";
        var service = Service(new PermitHandler { NamesFile = true });
        service.HttpsProbe = (url, _) => Task.FromResult(url == "https://plan-port.example");

        var plan = await service.PlanAsync(_viewer, _movie, "https", CancellationToken.None);

        Assert.Equal(DeviceDownloadRoute.Redirect, plan.Route);
        Assert.StartsWith("https://plan-port.example/Plugins/", plan.Url);
    }

    [Fact]
    public async Task Plan_RelaysWithAReason_WhenAnHttpFriendHasNoHttps()
    {
        _friend.Url = "http://plan-nohttps.example";
        var service = Service(new PermitHandler { NamesFile = true });
        service.HttpsProbe = (_, _) => Task.FromResult(false);

        var plan = await service.PlanAsync(_viewer, _movie, "https", CancellationToken.None);

        Assert.Equal(DeviceDownloadRoute.Relay, plan.Route);
        Assert.Contains("https", plan.RelayReason);

        // An http app is simply sent to the http address.
        var plain = await service.PlanAsync(_viewer, _movie, "http", CancellationToken.None);
        Assert.Equal(DeviceDownloadRoute.Redirect, plain.Route);
        Assert.StartsWith("http://plan-nohttps.example/", plain.Url);
    }

    [Fact]
    public async Task Plan_RelaysForAnOlderFriend_AndAsksTheFriendEveryTime()
    {
        var handler = new PermitHandler { NamesFile = false };
        var service = Service(handler);
        var first = await service.PlanAsync(_viewer, _movie, "https", CancellationToken.None);
        Assert.Equal(DeviceDownloadRoute.Relay, first.Route);
        Assert.Contains("older", first.RelayReason);

        // A friend that turned downloads off since is asked again, so its reason reaches the viewer.
        handler.Refuse = HttpStatusCode.Forbidden;
        var second = await service.PlanAsync(_viewer, _movie, "https", CancellationToken.None);
        Assert.Equal(403, second.Status);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task Plan_PassesTheFriendsReason_AndWhenToRetry()
    {
        var handler = new PermitHandler { Refuse = HttpStatusCode.TooManyRequests };
        var plan = await Service(handler).PlanAsync(_viewer, _movie, "https", CancellationToken.None);

        Assert.Equal(429, plan.Status);
        Assert.Equal("limit reached", plan.Error);
        Assert.Equal(1200, plan.RetryAfterSeconds);
        Assert.Null(plan.Url);

        // A refusal is never cached: the next press asks again.
        handler.Refuse = null;
        var retry = await Service(handler).PlanAsync(_viewer, _movie, "https", CancellationToken.None);
        Assert.Equal(200, retry.Status);
    }

    [Fact]
    public async Task Plan_RefusesWithoutAskingTheFriend_WhenTheyTurnedDownloadsOff()
    {
        var handler = new PermitHandler();
        _friend.PeerAllowsDownloads = false;
        var plan = await Service(handler).PlanAsync(_viewer, _movie, "https", CancellationToken.None);

        Assert.Equal(403, plan.Status);
        Assert.Equal(0, handler.Calls);

        _viewer.SetPermission(PermissionKind.EnableContentDownloading, false);
        Assert.Equal(403, (await Service(handler).PlanAsync(_viewer, _movie, "https", CancellationToken.None)).Status);
    }

    [Fact]
    public void ViewerDownloads_HaveTheirOwnAllowance_SeparateFromServerCopies()
    {
        var tokens = new FederationPlaybackTokenService();
        for (var i = 0; i < FederationPlaybackTokenService.ViewerDownloadLimit; i++)
        {
            Assert.True(tokens.TryReserveViewerDownload("friend", "alice", "item-" + i, out _));
        }

        Assert.False(tokens.TryReserveViewerDownload("friend", "alice", "one-more", out var retry));
        Assert.True(retry > TimeSpan.Zero);
        Assert.True(tokens.TryReserveViewerDownload("friend", "ALICE", "item-0", out _));
        Assert.True(tokens.TryReserveViewerDownload("friend", "bob", "one-more", out _));

        // Server copies keep the small friend-wide limit, untouched by viewers.
        Assert.True(tokens.TryReserveOrdinaryDownload("friend", "x1", out _));
        Assert.True(tokens.TryReserveOrdinaryDownload("friend", "x2", out _));
        Assert.True(tokens.TryReserveOrdinaryDownload("friend", "x3", out _));
        Assert.False(tokens.TryReserveOrdinaryDownload("friend", "x4", out _));
    }

    [Fact]
    public void ViewerDownloads_AreCappedAcrossAllOfAFriendsViewers()
    {
        var tokens = new FederationPlaybackTokenService();
        var granted = 0;
        for (var viewer = 0; viewer < 10; viewer++)
        {
            for (var item = 0; item < FederationPlaybackTokenService.ViewerDownloadLimit; item++)
            {
                if (tokens.TryReserveViewerDownload("friend", "viewer-" + viewer, "item-" + item, out _))
                {
                    granted++;
                }
            }
        }

        Assert.Equal(FederationPlaybackTokenService.ViewerDownloadFriendLimit, granted);
        Assert.True(tokens.TryReserveViewerDownload("other-friend", "viewer-0", "item-0", out _));
    }

    [Fact]
    public void ViewerPermits_LiveLongEnoughToResume_ServerCopiesStayShort()
    {
        Assert.Equal(TimeSpan.FromHours(12), FederationPlaybackTokenService.GetLifetime(FederationTokenPurpose.Download, viewerBound: true));
        Assert.Equal(TimeSpan.FromMinutes(15), FederationPlaybackTokenService.GetLifetime(FederationTokenPurpose.Download, viewerBound: false));
        Assert.Equal(TimeSpan.FromMinutes(15), FederationPlaybackTokenService.GetLifetime(FederationTokenPurpose.BulkDownload, viewerBound: true));
        Assert.Equal(FederationPlaybackTokenService.GetLifetime(FederationTokenPurpose.Playback), FederationPlaybackTokenService.GetLifetime(FederationTokenPurpose.Playback, viewerBound: true));
    }

    [Fact]
    public void CanDownloadFilter_LooksOnlyAtRefusedRemoteFiles()
    {
        BaseItemDto Dto(bool? canDownload, LocationType location, bool folder, Jellyfin.Data.Enums.MediaType type)
            => new() { Id = Guid.NewGuid(), CanDownload = canDownload, LocationType = location, IsFolder = folder, MediaType = type };

        var friendFile = Dto(false, LocationType.Remote, false, Jellyfin.Data.Enums.MediaType.Video);
        var song = Dto(false, LocationType.Remote, false, Jellyfin.Data.Enums.MediaType.Audio);
        var perViewer = Dto(false, LocationType.Virtual, false, Jellyfin.Data.Enums.MediaType.Video);
        var page = new QueryResult<BaseItemDto>(new[]
        {
            friendFile,
            song,
            perViewer,
            Dto(null, LocationType.Remote, false, Jellyfin.Data.Enums.MediaType.Video),
            Dto(true, LocationType.Remote, false, Jellyfin.Data.Enums.MediaType.Video),
            Dto(false, LocationType.FileSystem, false, Jellyfin.Data.Enums.MediaType.Video),
            Dto(false, LocationType.Remote, true, Jellyfin.Data.Enums.MediaType.Unknown),
            Dto(false, LocationType.Remote, false, Jellyfin.Data.Enums.MediaType.Book)
        });

        Assert.Equal(new[] { friendFile, song, perViewer }, FederationCanDownloadFilter.Candidates(page).ToArray());
        Assert.Equal(new[] { friendFile }, FederationCanDownloadFilter.Candidates(friendFile).ToArray());
        Assert.Empty(FederationCanDownloadFilter.Candidates("not an item"));
    }

    [Fact]
    public void DownloadFilter_MatchesOnlyJellyfinsNativeDownload()
    {
        var id = Guid.NewGuid();
        Assert.True(FederationDeviceDownloadFilter.IsDownload(Context("Library", "GetDownload", id), out var parsed));
        Assert.Equal(id, parsed);
        Assert.False(FederationDeviceDownloadFilter.IsDownload(Context("Library", "GetItemCounts", id), out _));
        Assert.False(FederationDeviceDownloadFilter.IsDownload(Context("Videos", "GetDownload", id), out _));
        Assert.False(FederationDeviceDownloadFilter.IsDownload(Context("Library", "GetDownload", Guid.Empty), out _));
    }

    [Fact]
    public void Refusal_IsJson_WithRetryAfter()
    {
        var http = new DefaultHttpContext();
        var result = Assert.IsType<ObjectResult>(FederationDeviceDownloadFilter.Refuse(http, DeviceDownloadPlan.Refused(429, "limit", 90)));
        Assert.Equal(429, result.StatusCode);
        Assert.Equal("90", http.Response.Headers.RetryAfter.ToString());
        Assert.Equal("no-store", http.Response.Headers.CacheControl.ToString());
    }

    private static ActionExecutingContext Context(string controller, string action, Guid itemId)
    {
        var descriptor = new ActionDescriptor { RouteValues = new Dictionary<string, string?> { ["controller"] = controller, ["action"] = action } };
        var actionContext = new ActionContext(new DefaultHttpContext(), new RouteData(), descriptor);
        return new ActionExecutingContext(actionContext, new List<IFilterMetadata>(), new Dictionary<string, object?> { ["itemId"] = itemId }, new object());
    }

    private sealed class PermitHandler : HttpMessageHandler
    {
        private int _calls;

        public bool NamesFile { get; set; } = true;

        public HttpStatusCode? Refuse { get; set; }

        public int Calls => _calls;

        public string? LastUserId { get; private set; }

        public string? LastPurpose { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/Plugins/Federation/PlaybackToken", request.RequestUri!.AbsolutePath);
            var n = Interlocked.Increment(ref _calls);
            LastUserId = request.Headers.TryGetValues(RemoteServerClient.RemoteUserIdHeader, out var ids) ? ids.First() : null;
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            LastPurpose = System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("Purpose").GetString();
            if (Refuse is { } status)
            {
                return new HttpResponseMessage(status)
                {
                    Content = new StringContent("{\"error\":\"limit reached\",\"retryAfterSeconds\":1200}", Encoding.UTF8, "application/json")
                };
            }

            var json = "{\"token\":\"permit-" + n + "\",\"expiresUtc\":\"" + DateTime.UtcNow.AddHours(12).ToString("O") + "\",\"purpose\":\"Download\""
                + (NamesFile ? ",\"deviceDownload\":true" : string.Empty) + "}";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
