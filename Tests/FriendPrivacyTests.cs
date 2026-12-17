using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Api;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Http;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class FriendPrivacyTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly Mock<ILibraryManager> _library = new();

    public void Dispose() => _plugin.Dispose();

    [Fact]
    public async Task NativeRecheckAlwaysAsksTheOwnerAndFailsClosedOnRevocationOrBorrowing()
    {
        var peer = new RemoteServer { Url = "https://friend.example" };
        var controller = Controller(peer);
        var item = new Movie { Id = Guid.NewGuid() };
        _library.Setup(l => l.GetItemById(item.Id)).Returns(item);
        var viewer = Guid.NewGuid();
        var request = new NativeAccessCheck(item.Id, item.Id, "Playback");
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(controller.CheckNativeAccess(request)).StatusCode);
        Assert.IsType<BadRequestResult>(controller.CheckNativeAccess(request with { Purpose = "1" }));
        controller.Request.Headers.Clear();
        Assert.IsType<UnauthorizedResult>(controller.CheckNativeAccess(request));
        using var handler = new NativeAccessHandler(controller);
        using var http = new HttpClient(handler) { BaseAddress = new Uri(peer.Url) };
        http.DefaultRequestHeaders.Add(FederationTokenAuth.Header, peer.IssuedApiKey);
        using var client = new RemoteServerClient(peer, NullLogger.Instance, http);
        Task<bool> Check(FriendAccessPurpose purpose = FriendAccessPurpose.Playback) =>
            client.RecheckNativeAccessAsync(viewer, item.Id, purpose, item.Id, CancellationToken.None);
        Assert.True(await Check());
        Assert.Equal(viewer.ToString("N"), controller.Request.Headers[RemoteServerClient.RemoteUserIdHeader].ToString());
        Assert.True(await Check(FriendAccessPurpose.Request));
        Assert.False(await Check(FriendAccessPurpose.Replica));
        peer.AllowBulkDownloads = true;
        Assert.True(await Check(FriendAccessPurpose.Replica));
        peer.ExcludedItemIds.Add(item.Id.ToString());
        Assert.False(await Check());
        peer.ExcludedItemIds.Clear();
        handler.AfterCheck = () => peer.Privacy = new();
        Assert.False(await Check());
        var count = handler.Count;
        peer.ViaLinkedServerId = "borrowed";
        Assert.False(await Check());
        peer.ViaLinkedServerId = "";
        peer.ApiKey = FederationTokenAuth.GenerateToken();
        Assert.False(await Check());
        Assert.Equal(count, handler.Count);
    }

    private sealed class NativeAccessHandler(FederationController controller) : HttpMessageHandler
    {
        public Action? AfterCheck { get; set; }
        public int Count { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Count++;
            Assert.Equal("/Plugins/Federation/Peer/NativeAccess", request.RequestUri!.AbsolutePath);
            Assert.False(request.Headers.Contains(RemoteServerClient.RemoteUserNameHeader));
            foreach (var header in new[] { FederationTokenAuth.Header, RemoteServerClient.RemoteUserIdHeader })
                controller.Request.Headers[header] = request.Headers.GetValues(header).Single();
            var body = JsonSerializer.Deserialize<NativeAccessCheck>(await request.Content!.ReadAsStringAsync(cancellationToken), JsonSerializerOptions.Web);
            var result = Assert.IsAssignableFrom<StatusCodeResult>(controller.CheckNativeAccess(body));
            AfterCheck?.Invoke();
            return new HttpResponseMessage((HttpStatusCode)result.StatusCode);
        }
    }

    [Fact]
    public void UnknownRuleModesNeverBecomeLibraryOrRequestGrants()
    {
        var peer = new RemoteServer();
        Controller(peer);
        var movie = new Movie { Id = Guid.NewGuid() };
        _library.Setup(l => l.GetItemById(movie.Id)).Returns(movie);
        var user = Guid.NewGuid().ToString("N");
        peer.RemoteUserAccessRules.Add(new RemoteUserAccessRule { RemoteUserId = user, Mode = (RemoteUserAccessMode)999 });
        var access = new FederationPeerAccessService(_library.Object);
        Assert.False(access.IsLibraryVisible(peer, user, Guid.NewGuid().ToString()));
        Assert.False(access.AuthorizeNative(peer, user, movie.Id, FriendAccessPurpose.Request));
        Assert.False(access.AuthorizeNative(peer, user, movie.Id, FriendAccessPurpose.Playback));
    }

    [Fact]
    public void PastConversionDoesNotGrantLogAccessAfterTitleRevocation()
    {
        var peer = new RemoteServer();
        var controller = Controller(peer);
        var movie = new Movie { Id = Guid.NewGuid() };
        _library.Setup(l => l.GetItemById(movie.Id)).Returns(movie);
        var sessions = new RemoteTranscodeSessionRegistry();
        Set(controller, "_remoteTranscodeSessions", sessions);
        _plugin.Configuration.ShareConversionLogsWithFriends = true;
        controller.HttpContext.RequestServices = new Mock<IServiceProvider>().Object;
        Assert.True(sessions.TryTouch(peer.FederationId, "session", null, 0, movie.Id));
        peer.ExcludedItemIds.Add(movie.Id.ToString("N"));
        Assert.IsType<NotFoundResult>(controller.GetRemoteTranscodeLog("session"));
        peer.ExcludedItemIds.Clear();
        peer.IssuedApiKey = FederationTokenAuth.GenerateToken();
        controller.Request.Headers[FederationTokenAuth.Header] = peer.IssuedApiKey;
        Assert.IsType<NotFoundResult>(controller.GetRemoteTranscodeLog("session"));
    }

    [Fact]
    public async Task BorrowedCardSetupCannotSurviveRevocationDuringSessionCreation()
    {
        var peer = new RemoteServer();
        Controller(peer);
        var movie = new Movie { Id = Guid.NewGuid() };
        _library.Setup(l => l.GetItemById(movie.Id)).Returns(movie);
        var sessions = new Mock<ISessionManager>();
        var pending = new TaskCompletionSource<SessionInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        sessions.SetReturnsDefault(pending.Task);
        var service = new FederationRemoteViewerService(sessions.Object, _library.Object, new FederationPeerAccessService(_library.Object),
            NullLogger<FederationRemoteViewerService>.Instance);
        var user = Guid.NewGuid();
        var pulse = new BorrowedViewerPulse(BorrowedViewer.Proof("synthetic", movie.Id, user), false);
        service.OriginalOpened(BorrowedViewer.Link(peer), pulse.Proof, movie.Id, user);
        var opening = service.ReceiveBorrowedAsync(peer, pulse);
        Assert.False(opening.IsCompleted);
        peer.ExcludedItemIds.Add(movie.Id.ToString("N"));
        pending.SetResult(new SessionInfo(sessions.Object, NullLogger.Instance) { Id = "pending" });
        Assert.Equal(403, await opening);
        Assert.Empty(service.Current());
        sessions.Verify(s => s.ReportSessionEnded("pending"), Times.Once);
    }

    [Fact]
    public async Task BorrowedProgressCannotOverwriteARealLogin()
    {
        var peer = new RemoteServer();
        Controller(peer);
        var movie = new Movie { Id = Guid.NewGuid() };
        _library.Setup(l => l.GetItemById(movie.Id)).Returns(movie);
        var sessions = new Mock<ISessionManager>();
        var card = new SessionInfo(sessions.Object, NullLogger.Instance) { Id = "temporary" };
        sessions.SetReturnsDefault(Task.FromResult(card));
        var service = new FederationRemoteViewerService(sessions.Object, _library.Object, new FederationPeerAccessService(_library.Object),
            NullLogger<FederationRemoteViewerService>.Instance);
        var user = Guid.NewGuid();
        var pulse = new BorrowedViewerPulse(BorrowedViewer.Proof("synthetic", movie.Id, user), false);
        service.OriginalOpened(BorrowedViewer.Link(peer), pulse.Proof, movie.Id, user);
        Assert.Equal(204, await service.ReceiveBorrowedAsync(peer, pulse));
        card.UserId = Guid.NewGuid();
        card.UserName = "Local login";
        Assert.Equal(403, await service.ReceiveBorrowedAsync(peer, pulse));
        Assert.Equal("Local login", card.UserName);
        Assert.Empty(service.Current());
        sessions.Verify(s => s.ReportSessionEnded(card.Id), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RevocationDuringRankingCannotReturnSocialRows(bool popular)
    {
        var peer = new RemoteServer();
        var controller = Controller(peer);
        var users = new Mock<IUserManager>();
        users.Setup(u => u.GetUsers()).Callback(() => _plugin.Configuration.RemoteServers.Clear()).Returns(new[] { Local("Hidden") });
        var item = new Movie { Id = Guid.NewGuid() };
        _library.Setup(l => l.GetItemById(item.Id)).Returns(item);
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(new List<BaseItem> { item });
        var watch = new Mock<IUserDataManager>();
        watch.Setup(d => d.GetUserData(It.IsAny<User>(), item)).Returns(new UserItemData { Key = item.Id.ToString("N"), LastPlayedDate = DateTime.UtcNow });
        var access = new FederationPeerAccessService(_library.Object);
        Set(controller, "_friendFavorites", new FederationFriendFavoritesService(_library.Object, users.Object, null!, access, null!, NullLogger<FederationFriendFavoritesService>.Instance));
        Set(controller, "_friendPopular", new FederationFriendPopularService(_library.Object, users.Object, watch.Object, null!, access, null!, NullLogger<FederationFriendPopularService>.Instance));
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(popular ? controller.GetPeerPopular() : controller.GetPeerFavorites()).StatusCode);
    }

    [Fact]
    public void RevocationDuringRosterReadCannotReturnNames()
    {
        var peer = new RemoteServer();
        var controller = Controller(peer);
        var users = new Mock<IUserManager>();
        users.Setup(u => u.GetUsers()).Callback(() => _plugin.Configuration.RemoteServers.Clear()).Returns(new[] { Local("Hidden") });
        Set(controller, "_userManager", users.Object);
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(controller.GetPeerUsers()).StatusCode);
    }

    [Fact]
    public void StaleLibraryAutosaveCannotUndoANewerExclusion()
    {
        var peer = new RemoteServer();
        var controller = Controller(peer);
        var row = JsonSerializer.SerializeToElement(FederationServerPresentation.Sanitize(peer, null));
        Assert.True(row.TryGetProperty("SharingRevision", out var revision));
        var excluded = Guid.NewGuid().ToString("N");
        var request = JsonSerializer.Deserialize<UpdateSharingBody>(JsonSerializer.Serialize(new
            { SharingRevision = revision.GetString(), ShareAll = true, ExcludedItemIds = new[] { excluded } }))!;
        Set(controller, "_federationManager", RuntimeHelpers.GetUninitializedObject(typeof(FederationLibraryManager)));
        peer.Enabled = false; // no network notification
        Assert.IsType<OkObjectResult>(controller.UpdateFriendSharing(peer.Id, request));
        request.ExcludedItemIds!.Clear();
        Assert.IsType<ConflictObjectResult>(controller.UpdateFriendSharing(peer.Id, request));
        // An older Manage tab posts a complete unversioned snapshot. It
        // must not silently undo the exclusion either.
        request.SharingRevision = null;
        request.FolderIds = new List<string>();
        Assert.IsType<ConflictObjectResult>(controller.UpdateFriendSharing(peer.Id, request));
        Assert.Contains(excluded, peer.ExcludedItemIds);
    }

    [Fact]
    public void DiscoveryDoesNotDescribeExcludedAlternateSources()
    {
        var peer = new RemoteServer();
        Controller(peer);
        var access = new FederationPeerAccessService(_library.Object);
        var item = new Movie { Id = Guid.NewGuid() };
        var alternate = new Movie { Id = Guid.NewGuid() };
        _library.Setup(l => l.GetItemById(item.Id)).Returns(item);
        _library.Setup(l => l.GetItemById(alternate.Id)).Returns(alternate);
        peer.ExcludedItemIds.Add(alternate.Id.ToString());
        var json = JsonSerializer.SerializeToNode(new { MediaSources = new[] {
            new { Id = item.Id.ToString("N"), Name = "Primary" },
            new { Id = alternate.Id.ToString(), Name = "Secret edition" },
            new { Id = "not-a-source-id", Name = "Unknown" }
        } })!.AsObject();
        access.FilterSources(peer, null, item.Id, json);
        Assert.Equal("Primary", Assert.Single(json["MediaSources"]!.AsArray())!["Name"]!.GetValue<string>());
    }

    [Fact]
    public void NoRosterOrExpiredUnresolvedScopeDoesNotLeakIdentityOrCounts()
    {
        var viewer = Local("unlisted");
        var peer = new RemoteServer { Privacy = new FriendPrivacy { UserVisibility = PrivacyVisibility.None } };
        var controller = Controller(peer);
        Users(controller, viewer);
        Assert.False(FriendPrivacyPolicy.MaySendName(peer, viewer.Id.ToString()));
        Assert.False(FriendPrivacyPolicy.Favorites(peer));
        Assert.False(FriendPrivacyPolicy.Popular(peer));
        var expired = Guid.NewGuid();
        peer.Privacy.UserVisibility = PrivacyVisibility.All;
        peer.Privacy.LibraryExpirations.Add(new LibraryExpiration { LibraryId = expired, ExpiresUtc = DateTime.UtcNow.AddMinutes(-1) });
        _library.Setup(l => l.GetVirtualFolders()).Returns(new List<MediaBrowser.Model.Entities.VirtualFolderInfo>
            { new() { ItemId = expired.ToString(), Name = "Expired", Locations = new[] { "/media" } } });
        Assert.Equal(403, Assert.IsType<ObjectResult>(controller.GetPeerUsers()).StatusCode);
        Assert.False(FriendPrivacyPolicy.MaySendName(peer, viewer.Id.ToString()));
        var reporter = new FederationViewerReporter(null!, null!, null!, NullLogger<FederationViewerReporter>.Instance);
        var send = reporter.PrepareReport(peer, new PeerViewerReport { Key = "one", ItemId = Guid.NewGuid(), ViewerId = viewer.Id.ToString(), ViewerName = viewer.Username });
        Assert.Null(send?.ViewerName);
    }

    [Fact]
    public void LegacyXmlRetainsExplicitDenyAndRoundTripsPrivacyTimers()
    {
        var xml = new System.Xml.Serialization.XmlSerializer(typeof(RemoteServer));
        using var old = new System.IO.StringReader("<RemoteServer><ShareAllLibraries>false</ShareAllLibraries><AllowDownloads>false</AllowDownloads></RemoteServer>");
        var peer = Assert.IsType<RemoteServer>(xml.Deserialize(old));
        Assert.False(peer.ShareAllLibraries || peer.AllowDownloads || FriendPrivacyPolicy.HasScope(peer));
        var deadline = DateTime.UtcNow.AddDays(1);
        peer.Privacy.ViewerReports = ViewerReporting.Off;
        peer.Privacy.UserVisibility = PrivacyVisibility.Selected;
        peer.Privacy.UserIds.Add(Guid.NewGuid());
        peer.Privacy.LibraryExpirations.Add(new LibraryExpiration { LibraryId = Guid.NewGuid(), ExpiresUtc = deadline });
        using var buffer = new System.IO.MemoryStream();
        xml.Serialize(buffer, peer);
        buffer.Position = 0;
        var saved = Assert.IsType<RemoteServer>(xml.Deserialize(buffer));
        Assert.False(saved.ShareAllLibraries || saved.AllowDownloads);
        Assert.Equal(ViewerReporting.Off, saved.Privacy.ViewerReports);
        Assert.Equal(peer.Privacy.Revision, saved.Privacy.Revision);
        Assert.Equal(peer.Privacy.UserIds, saved.Privacy.UserIds);
        var timer = Assert.Single(saved.Privacy.LibraryExpirations);
        Assert.Equal(DateTimeKind.Utc, timer.ExpiresUtc.Kind);
        Assert.Equal(deadline, timer.ExpiresUtc);
    }

    [Fact]
    public void IntegrationGateRejectsUnboundRequestsAndSeparatesPlaybackFromBulkCopy()
    {
        var peer = new RemoteServer { AllowDownloads = true, AllowBulkDownloads = false };
        Controller(peer);
        var viewer = Guid.NewGuid();
        var item = new Movie { Id = Guid.NewGuid() };
        _library.Setup(l => l.GetItemById(item.Id)).Returns(item);
        var access = new FederationPeerAccessService(_library.Object);
        const FriendAccessPurpose request = FriendAccessPurpose.Request;
        Assert.False(access.AuthorizeNative(peer, null, item.Id, request));
        Assert.False(access.AuthorizeNative(peer, Guid.Empty.ToString(), item.Id, request));
        Assert.True(access.AuthorizeNative(peer, viewer.ToString(), item.Id, request));
        Assert.True(access.AuthorizeNative(peer, viewer.ToString(), item.Id, FriendAccessPurpose.Playback));
        Assert.True(access.AuthorizeNative(peer, viewer.ToString(), item.Id, FriendAccessPurpose.Download));
        Assert.False(access.AuthorizeNative(peer, viewer.ToString(), item.Id, FriendAccessPurpose.Replica));
        peer.AllowBulkDownloads = true;
        Assert.True(access.AuthorizeNative(peer, viewer.ToString(), item.Id, FriendAccessPurpose.Replica));
        peer.AllowDownloads = false;
        Assert.False(access.AuthorizeNative(peer, viewer.ToString(), item.Id, FriendAccessPurpose.Replica));
        peer.RemoteUserAccessRules.Add(new RemoteUserAccessRule { RemoteUserId = viewer.ToString("N"), Mode = RemoteUserAccessMode.Blocked });
        Assert.False(access.AuthorizeNative(peer, viewer.ToString(), item.Id, request));
        Assert.False(access.AuthorizeNative(peer, viewer.ToString(), item.Id, FriendAccessPurpose.Playback));
        peer.RemoteUserAccessRules.Clear();
        peer.ViaLinkedServerId = "loan";
        Assert.False(access.AuthorizeNative(peer, viewer.ToString(), item.Id, request));
        peer.ViaLinkedServerId = "";
        item.ProviderIds[FederationLibraryManager.FederationDownloadedFromProviderId] = "foreign";
        Assert.False(access.AuthorizeNative(peer, viewer.ToString(), item.Id, request));
    }

    [Fact]
    public async Task RemovalDuringDiscoveryOrIssuanceCannotLeaveDataOrNewGrants()
    {
        var peer = new RemoteServer();
        var controller = Controller(peer);
        using var tokens = new FederationPlaybackTokenService(null);
        Set(controller, "_playbackTokens", tokens);
        var item = new Movie { Id = Guid.NewGuid() };
        _library.Setup(l => l.GetItemById(item.Id)).Callback(() => _plugin.Configuration.RemoteServers.Clear()).Returns(item);
        var result = await controller.IssuePlaybackToken(new() { ItemId = item.Id.ToString("N"), Purpose = "Playback" });
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(result).StatusCode);
        _plugin.Configuration.RemoteServers.Add(peer);
        _library.Setup(l => l.GetVirtualFolders()).Callback(() => _plugin.Configuration.RemoteServers.Clear())
            .Returns(new List<MediaBrowser.Model.Entities.VirtualFolderInfo> { new() { ItemId = Guid.NewGuid().ToString(), Name = "Formerly visible", Locations = new[] { "/media" } } });
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(controller.GetPeerLibraries()).StatusCode);
    }

    [Fact]
    public void OwnerDecisionCannotSurviveReplacementDuringLibraryRead()
    {
        var peer = new RemoteServer();
        Controller(peer);
        var item = new Movie { Id = Guid.NewGuid() };
        _library.Setup(l => l.GetItemById(item.Id)).Callback(() => _plugin.Configuration.RemoteServers.Clear()).Returns(item);
        var access = new FederationPeerAccessService(_library.Object);
        Assert.False(access.AuthorizeNative(peer, Guid.NewGuid().ToString(), item.Id, FriendAccessPurpose.Discovery));
    }

    [Fact]
    public void ChangingRosterFiltersBothWarmOwnerRankings()
    {
        var peer = new RemoteServer();
        Controller(peer);
        var shown = Local("shown");
        var hidden = Local("hidden");
        var users = new Mock<IUserManager>();
        users.Setup(u => u.GetUsers()).Returns(new[] { shown, hidden });
        var watch = new Mock<IUserDataManager>();
        var both = new Movie { Id = Guid.NewGuid() };
        var secret = new Movie { Id = Guid.NewGuid() };
        foreach (var item in new[] { both, secret })
        {
            _library.Setup(l => l.GetItemById(item.Id)).Returns(item);
            watch.Setup(d => d.GetUserData(It.IsAny<User>(), item)).Returns(new UserItemData { Key = item.Id.ToString("N"), LastPlayedDate = DateTime.UtcNow });
        }

        _library.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.User == shown))).Returns(new List<BaseItem> { both });
        _library.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.User == hidden))).Returns(new List<BaseItem> { secret, both });
        var access = new FederationPeerAccessService(_library.Object);
        var favorites = new FederationFriendFavoritesService(_library.Object, users.Object, null!, access, null!, NullLogger<FederationFriendFavoritesService>.Instance);
        var popular = new FederationFriendPopularService(_library.Object, users.Object, watch.Object, null!, access, null!, NullLogger<FederationFriendPopularService>.Instance);
        Assert.Equal(2, favorites.GetSharedFavorites(peer, null).Items!.Count);
        Assert.Equal(2, popular.GetSharedPopular(peer, null).Items!.Count);
        peer.Privacy = new FriendPrivacy { UserVisibility = PrivacyVisibility.Selected, UserIds = { shown.Id } };
        Assert.Equal(new PeerFavorite(both.Id.ToString("N"), 1), Assert.Single(favorites.GetSharedFavorites(peer, null).Items!));
        Assert.Equal(new PeerPopular(both.Id.ToString("N"), 1), Assert.Single(popular.GetSharedPopular(peer, null).Items!));
    }

    [Fact]
    public async Task ConnectionEditPublishesAddressAndKeyTogetherAndRetiresPriorClient()
    {
        var peer = new RemoteServer { Enabled = false, Url = "https://before.example", AllowDownloads = false };
        var controller = Controller(peer);
        var key = peer.ApiKey;
        var clients = new Mock<IRemoteServerClientFactory>();
        Set(controller, "_clientFactory", clients.Object);
        var next = new RemoteServer { Id = peer.Id, Name = "After", Url = "https://after.example", ApiKey = FederationTokenAuth.GenerateToken() };
        Assert.IsType<OkObjectResult>(await controller.UpdateServer(peer.Id, next, default));
        var current = Assert.Single(_plugin.Configuration.RemoteServers);
        Assert.NotSame(peer, current);
        Assert.Equal("https://before.example", peer.Url);
        Assert.True(peer.ApiKey == key);
        Assert.Equal(next.Url, current.Url);
        Assert.True(current.ApiKey == next.ApiKey && current.IssuedApiKey == peer.IssuedApiKey);
        Assert.Equal(peer.SharingRevision, current.SharingRevision);
        Assert.False(current.Enabled);
        Assert.False(current.AllowDownloads);
        clients.Verify(f => f.Invalidate(peer.Id), Times.Once);
    }

    [Theory]
    [InlineData("downloads")]
    [InlineData("conversion")]
    [InlineData("limits")]
    public async Task DownloadRevocationWaitsForPublicationAndUpdatesOnlyTheActiveEndpoint(string setting)
    {
        var peer = new RemoteServer { Enabled = true, Url = "https://before.example", AllowDownloads = true,
            AllowBulkDownloads = true, AllowRemoteTranscode = true };
        var controller = Controller(peer);
        using var clients = new RemoteServerClientFactory(NullLoggerFactory.Instance);
        Set(controller, "_clientFactory", clients);
        using var oldClient = clients.GetClient(peer);
        Assert.True(oldClient.CurrentPairing);
        var next = new RemoteServer { Id = peer.Id, Url = "https://after.example", ApiKey = FederationTokenAuth.GenerateToken() };
        using var started = new ManualResetEventSlim();
        using var finished = new ManualResetEventSlim();
        Task<IActionResult> revoke, update;
        bool finishedEarly;
        lock (Plugin.Instance!.SharingLock)
        {
            revoke = Task.Run(() =>
            {
                started.Set();
                try
                {
                    return setting switch
                    {
                        "limits" => controller.SetFriendLimits(peer.Id, new FriendLimitsBody { MaxConcurrentStreams = 1, MonthlyDataCapGb = 7 }),
                        "conversion" => controller.SetFriendRemoteTranscode(peer.Id, new RemoteTranscodeFriendBody { Allow = false }),
                        _ => controller.SetFriendDownloadAccess(peer.Id, new DownloadAccessBody { AllowDownloads = false, AllowBulkDownloads = false })
                    };
                }
                finally { finished.Set(); }
            });
            Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
            finishedEarly = finished.Wait(TimeSpan.FromMilliseconds(150));
            update = controller.UpdateServer(peer.Id, next, default);
        }
        Assert.IsType<OkObjectResult>(await update);
        Assert.IsType<OkObjectResult>(await revoke.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(finishedEarly);
        var current = Assert.Single(_plugin.Configuration.RemoteServers);
        Assert.NotSame(peer, current);
        Assert.True(peer.AllowDownloads && peer.AllowBulkDownloads && peer.AllowRemoteTranscode);
        Assert.Equal(setting != "downloads", current.AllowDownloads);
        Assert.Equal(setting != "downloads", current.AllowBulkDownloads);
        Assert.Equal(setting != "conversion", current.AllowRemoteTranscode);
        if (setting == "limits")
        {
            Assert.Equal(1, current.MaxConcurrentStreams);
            Assert.Equal(7, current.MonthlyDataCapGb);
        }
        Assert.False(oldClient.CurrentPairing);
        using var newClient = clients.GetClient(current);
        Assert.True(newClient.CurrentPairing);
    }

    [Fact]
    public async Task RetiredRowCannotSilentlyRemoveItsReplacementOrReportSuccess()
    {
        var peer = new RemoteServer { Url = "https://before.example" };
        var controller = Controller(peer);
        Set(controller, "_clientFactory", Mock.Of<IRemoteServerClientFactory>());
        var next = new RemoteServer { Id = peer.Id, Url = "https://after.example", ApiKey = FederationTokenAuth.GenerateToken() };
        Assert.IsType<OkObjectResult>(await controller.UpdateServer(peer.Id, next, default));
        Assert.IsType<ConflictResult>(await controller.RemoveServerLocallyAsync(peer, _plugin.Configuration, default));
        Assert.Equal(next.Url, Assert.Single(_plugin.Configuration.RemoteServers).Url);
    }

    [Fact]
    public async Task BorrowedAutosaveDoesNotRewriteCaseSensitiveEndpoint()
    {
        var peer = new RemoteServer { ViaLinkedServerId = "sender", Url = "https://friend.example/Case" };
        var controller = Controller(peer);
        Set(controller, "_clientFactory", Mock.Of<IRemoteServerClientFactory>());
        var stale = new RemoteServer { Id = peer.Id, Url = "https://friend.example/case", Priority = 4 };
        Assert.IsType<OkObjectResult>(await controller.UpdateServer(peer.Id, stale, default));
        var saved = Assert.Single(_plugin.Configuration.RemoteServers);
        Assert.Same(peer, saved);
        Assert.Equal("https://friend.example/Case", saved.Url);
        Assert.Equal(4, saved.Priority);
    }

    [Fact]
    public async Task SavingConnectionDetailsDoesNotEnableDisabledFriend()
    {
        var peer = new RemoteServer { Enabled = false, Url = "https://peer.example" };
        var controller = Controller(peer);
        Set(controller, "_clientFactory", Mock.Of<IRemoteServerClientFactory>());
        var stale = new RemoteServer { Id = peer.Id, Name = "Edited", Url = peer.Url, Enabled = true };
        Assert.IsType<OkObjectResult>(await controller.UpdateServer(peer.Id, stale, default));
        Assert.False(peer.Enabled);
        controller.Request.QueryString = new QueryString("?setEnabled=true");
        Assert.IsType<OkObjectResult>(await controller.UpdateServer(peer.Id, stale, default));
        Assert.True(peer.Enabled);
    }

    [Fact]
    public async Task RemoteMediaGatewayRejectsExcludedSourcesInPathAndQuery()
    {
        var peer = new RemoteServer { AllowRemoteTranscode = true };
        var controller = Controller(peer);
        var item = new Movie { Id = Guid.NewGuid() };
        var excluded = new Movie { Id = Guid.NewGuid() };
        _library.Setup(l => l.GetItemById(item.Id)).Returns(item);
        _library.Setup(l => l.GetItemById(excluded.Id)).Returns(excluded);
        peer.ExcludedItemIds.Add(excluded.Id.ToString("N"));
        using var items = new FederationPlaybackTokenService(null);
        Set(controller, "_playbackTokens", items);
        var token = items.Issue(item.Id.ToString("N"), peer.FederationId);
        async Task Denied(string path, string query)
        {
            controller.Request.QueryString = new QueryString(query);
            var result = await controller.RemoteTranscodeGateway(token, $"videos/{item.Id:N}/" + path, default);
            Assert.Equal(403, Assert.IsType<StatusCodeResult>(result).StatusCode);
        }

        await Denied($"{excluded.Id:N}/Subtitles/0/Stream.srt", "");
        await Denied("master.m3u8", $"?MediaSourceId={excluded.Id:N}");
        await Denied("master.m3u8", $"?MediaSourceId={item.Id:N}&mediasourceid={excluded.Id:N}");
    }

    [Fact]
    public async Task OptionalListsRecheckCapableOwnersRatherThanServingOldConsent()
    {
        var peer = new RemoteServer { Url = "https://friend.example" };
        Controller(peer);
        using var handler = new RecheckLists();
        using var http = new HttpClient(handler) { BaseAddress = new Uri(peer.Url) };
        using var client = new RemoteServerClient(peer, NullLogger.Instance, http);
        var clients = new Mock<IRemoteServerClientFactory>();
        clients.Setup(c => c.GetClient(peer)).Returns(client);
        var access = new FederationPeerAccessService(_library.Object);
        var favorites = new FederationFriendFavoritesService(_library.Object, null!, null!, access, clients.Object, NullLogger<FederationFriendFavoritesService>.Instance);
        var popular = new FederationFriendPopularService(_library.Object, null!, null!, null!, access, clients.Object, NullLogger<FederationFriendPopularService>.Instance);
        var user = Local("viewer");
        for (var i = 0; i < 2; i++)
        {
            Assert.Empty(await favorites.GetSectionsAsync(user, default));
            Assert.Empty(await popular.GetSectionsAsync(user, default));
        }

        Assert.Equal(4, handler.Requests);
    }

    private sealed class RecheckLists : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("""{"shared":true,"recheck":true,"items":[]}""") });
        }
    }

    [Fact]
    public async Task PlaybackCannotSubstituteAnExcludedMediaSource()
    {
        var peer = new RemoteServer();
        var controller = Controller(peer);
        var item = new Movie { Id = Guid.NewGuid() };
        var alternate = new Movie { Id = Guid.NewGuid() };
        _library.Setup(l => l.GetItemById(item.Id)).Returns(item);
        _library.Setup(l => l.GetItemById(alternate.Id)).Returns(alternate);
        peer.ExcludedItemIds.Add(alternate.Id.ToString("N"));
        using var items = new FederationPlaybackTokenService(null);
        Set(controller, "_playbackTokens", items);
        var id = item.Id.ToString("N");
        var token = items.Issue(id, peer.FederationId);
        var result = await controller.DirectStream(id, token, default, mediaSourceId: alternate.Id.ToString("N"));
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(result).StatusCode);
    }

    [Theory]
    [InlineData("privacy")]
    [InlineData("image")]
    [InlineData("download")]
    [InlineData("pairing")]
    [InlineData("libraries")]
    public async Task ActiveTransferStopsBeforeNextWriteAfterPrivacyChange(string change)
    {
        var peer = new RemoteServer();
        var controller = Controller(peer);
        using var limits = new FriendDataLimits(null, () => null);
        Set(controller, "_limits", limits);
        using var output = new System.IO.MemoryStream();
        controller.Response.Body = output;
        var pairing = BorrowedViewer.Link(peer);
        async Task Transfer(CancellationToken ct)
        {
            await controller.Response.Body.WriteAsync(new byte[] { 1 }, ct);
            switch (change)
            {
                case "download": peer.AllowDownloads = false; break;
                case "pairing": peer.IssuedApiKey = FederationTokenAuth.GenerateToken(); break;
                case "libraries": peer.ShareAllLibraries = false; break;
                default: peer.Privacy = new FriendPrivacy { ExpiresUtc = DateTime.UtcNow.AddSeconds(-1) }; break;
            }
            await controller.Response.Body.WriteAsync(new byte[] { 2 }, ct);
        }

        await controller.RelayWithDataLimitAsync(peer, default, Transfer,
            () => FriendPrivacyPolicy.HasScope(peer) && peer.AllowDownloads && pairing == BorrowedViewer.Link(peer), image: change == "image");
        // DefaultHttpContext buffers the reply: the denial clears those bytes.
        Assert.Equal(403, controller.Response.StatusCode);
        Assert.Empty(output.ToArray());
        Assert.Equal(change == "image" ? 0 : 1, limits.UsedThisMonth(peer.FederationId));
    }

    [Fact]
    public void LibraryHintCannotBypassActualExpiredMembership()
    {
        var library = new CollectionFolder { Id = Guid.NewGuid() };
        var other = new CollectionFolder { Id = Guid.NewGuid() };
        var item = new Movie { Id = Guid.NewGuid() };
        _library.Setup(l => l.GetItemById(item.Id)).Returns(item);
        _library.Setup(l => l.GetCollectionFolders(item)).Returns(new List<Folder> { library });
        var peer = new RemoteServer();
        peer.Privacy.LibraryExpirations.Add(new() { LibraryId = library.Id, ExpiresUtc = DateTime.UtcNow.AddDays(-1) });
        var access = new FederationPeerAccessService(_library.Object);
        Assert.False(access.IsItemVisible(peer, null, item.Id, other.Id.ToString()));
    }

    [Fact]
    public void RepairedSameFederationIdCannotReuseSessionOrItemUrls()
    {
        var peer = new RemoteServer();
        Controller(peer);
        using var items = new FederationPlaybackTokenService(null);
        using var sessions = new FederationUserSessionTokenService(storePath: null);
        var item = Guid.NewGuid().ToString("N");
        var user = Guid.NewGuid().ToString("N");
        var play = items.Issue(item, peer.FederationId, FederationTokenPurpose.Playback, user);
        var session = sessions.Issue(peer.FederationId, user);
        Assert.True(items.TryValidate(play, item, out _));
        Assert.True(sessions.TryValidate(session, out _, out _));
        peer.IssuedApiKey = FederationTokenAuth.GenerateToken();
        Assert.NotEqual(play, items.Issue(item, peer.FederationId, FederationTokenPurpose.Playback, user));
        Assert.False(items.TryValidate(play, item, out _));
        Assert.False(sessions.TryValidate(session, out _, out _));
    }

    [Fact]
    public void AnonymousLinkedPlayRequiresExactPinAndAppliesTheRealSubjectsRestrictions()
    {
        using var pins = new LinkedViewerPins();
        var peer = new RemoteServer { Privacy = new() { ViewerReports = ViewerReporting.Anonymous } };
        Controller(peer);
        var user = Guid.NewGuid();
        peer.RemoteUserAccessRules.Add(new RemoteUserAccessRule { RemoteUserId = user.ToString(), Mode = RemoteUserAccessMode.Blocked });
        var reporter = new FederationViewerReporter(null!, null!, null!, NullLogger<FederationViewerReporter>.Instance);
        var report = reporter.PrepareReport(peer, new PeerViewerReport { ViewerId = user.ToString(), Key = "opaque", ItemId = Guid.NewGuid(), Event = ViewerEvents.Start })!;
        Assert.Equal(user.ToString(), AnonymousViewer.RuleSubject(peer, report));
        Assert.False(pins.Accept(peer.Id, report, "copy"));
        pins.Opened(peer.Id, Guid.NewGuid(), report.ItemId, "copy");
        Assert.False(pins.Accept(peer.Id, report, "copy"));
        pins.Opened(peer.Id, user, report.ItemId, "copy");
        Assert.True(pins.Accept(peer.Id, report, "copy"));
        Assert.False(pins.Accept(peer.Id, report, "other"));
        Assert.Null(report.ViewerId);
    }

    [Fact]
    public void PreviewMatchesSavedSharingAndRejectsStalePartialOrUnknownSelections()
    {
        var peer = new RemoteServer { Url = "https://friend.example" };
        var controller = Controller(peer);
        var first = Local("one");
        var second = Local("two");
        Users(controller, first, second);
        var folder = new CollectionFolder { Id = Guid.NewGuid() };
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Visible title" };
        var hidden = new Movie { Id = Guid.NewGuid(), Name = "Private title" };
        peer.ExcludedItemIds.Add(hidden.Id.ToString());
        _library.Setup(l => l.GetVirtualFolders()).Returns(new List<MediaBrowser.Model.Entities.VirtualFolderInfo> { new MediaBrowser.Model.Entities.VirtualFolderInfo { ItemId = folder.Id.ToString("N"), Name = "Movies", Locations = new[] { "/videos" } } });
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(new BaseItem[] { movie, hidden });
        foreach (var item in new[] { movie, hidden })
        {
            _library.Setup(l => l.GetItemById(item.Id)).Returns(item);
            _library.Setup(l => l.GetCollectionFolders(item)).Returns(new List<Folder> { folder });
        }

        var next = new FriendPrivacyEdit(peer.Privacy.Revision, "Selected", new[] { first.Id }, "None", Array.Empty<string>(), "Anonymous", false, true, null, Array.Empty<LibraryExpiration>());
        Assert.IsType<BadRequestResult>(controller.SaveFriendPrivacy(peer.Id, next with { UserIds = new[] { Guid.NewGuid() } }));
        Assert.IsType<BadRequestResult>(controller.SaveFriendPrivacy(peer.Id, next with { ViewerReports = "0" }));
        Assert.IsType<BadRequestResult>(controller.SaveFriendPrivacy(peer.Id, next with { SharePopular = null }));
        Assert.IsType<OkObjectResult>(controller.SaveFriendPrivacy(peer.Id, next));
        Assert.IsType<ConflictResult>(controller.SaveFriendPrivacy(peer.Id, next with { UserVisibility = "All" }));
        _plugin.Configuration.SharePopularWithFriends = false;
        var data = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(controller.GetFriendPrivacy(peer.Id)).Value);
        var preview = data.GetProperty("preview");
        Assert.Equal("one", Assert.Single(preview.GetProperty("users").EnumerateArray()).GetString());
        Assert.Equal("Visible title", Assert.Single(preview.GetProperty("titles").EnumerateArray()).GetString());
        Assert.False(preview.GetProperty("favorites").GetBoolean());
        Assert.False(preview.GetProperty("popular").GetBoolean());
        Assert.DoesNotContain(peer.Url, data.ToString());
        Assert.DoesNotContain(peer.ApiKey, data.ToString());
        Assert.DoesNotContain("/videos", data.ToString());
        Assert.IsType<BadRequestResult>(controller.GetFriendPrivacy(peer.Id, "unknown"));
        peer.Privacy.LibraryExpirations.Add(new() { LibraryId = folder.Id, ExpiresUtc = DateTime.UtcNow.AddMinutes(-1) });
        Assert.Empty(JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(controller.GetFriendPrivacy(peer.Id)).Value)
            .GetProperty("preview").GetProperty("users").EnumerateArray());
    }

    [Fact]
    public async Task AnonymousReportHasNoPersonalFieldsAndRequiresAnAuthenticatedOneUseConfirmation()
    {
        var peer = new RemoteServer { Privacy = new() { ViewerReports = ViewerReporting.Anonymous } };
        var controller = Controller(peer);
        var user = Local("personal-name");
        var users = new Mock<IUserManager>();
        users.Setup(u => u.GetUserById(user.Id)).Returns(user);
        Set(controller, "_userManager", users.Object);
        var reporter = new FederationViewerReporter(null!, null!, null!, NullLogger<FederationViewerReporter>.Instance);
        Set(controller, "_viewerReporter", reporter);
        var original = new PeerViewerReport { Event = ViewerEvents.Start, Key = "opaque", ItemId = Guid.NewGuid(),
            ViewerId = user.Id.ToString("N"), ViewerName = user.Username, Client = "personal-client", ClientVersion = "personal-version",
            DeviceName = "personal-device", DeviceId = "personal-serial", PlaySessionId = "personal-session", PlayMethod = "DirectStream" };
        PeerViewerReport? Make() => reporter.PrepareReport(peer, original);
        var report = Assert.IsType<PeerViewerReport>(Make());
        Assert.DoesNotContain("personal-", JsonSerializer.Serialize(report));
        Assert.DoesNotContain(user.Id.ToString("N"), JsonSerializer.Serialize(report));
        using var callback = new VerificationHandler(value => controller.VerifyViewerProof(value) is NoContentResult);
        using var http = new HttpClient(callback) { BaseAddress = new Uri("https://friend.example") };
        using var client = new RemoteServerClient(peer, NullLogger.Instance, http);
        var clients = new Mock<IRemoteServerClientFactory>();
        clients.Setup(c => c.GetClient(peer)).Returns(client);
        var sessions = new Mock<ISessionManager>();
        var card = new SessionInfo(sessions.Object, NullLogger.Instance) { Id = "temporary" };
        sessions.SetReturnsDefault(Task.FromResult(card));
        _library.Setup(l => l.GetItemById(original.ItemId)).Returns(new Movie { Id = original.ItemId });
        var service = new FederationRemoteViewerService(sessions.Object, _library.Object, new FederationPeerAccessService(_library.Object),
            NullLogger<FederationRemoteViewerService>.Instance, clients.Object);
        report.ViewerName = "admin";
        Assert.False(await service.IsVerifiedViewer(peer, report));
        report.ViewerName = null;
        Assert.True(await service.IsVerifiedViewer(peer, report));
        Assert.False(await service.IsVerifiedViewer(peer, report));
        var forged = Make()!;
        forged.ItemId = Guid.NewGuid();
        Assert.False(await service.IsVerifiedViewer(peer, forged));
        peer.RemoteUserAccessRules.Add(new RemoteUserAccessRule { RemoteUserId = user.Id.ToString(), Mode = RemoteUserAccessMode.Blocked });
        Assert.Equal(403, await service.ReceiveAsync(peer, Make()!, "private"));
        Assert.Empty(service.Current());
        peer.RemoteUserAccessRules.Clear();
        Assert.Equal(204, await service.ReceiveAsync(peer, Make()!, "private"));
        Assert.StartsWith("Anonymous viewer (", Assert.Single(service.Current()).Viewer);
        Assert.Equal(Guid.Empty, card.UserId);
        var login = Assert.Single(sessions.Invocations, call => call.Method.Name == nameof(ISessionManager.LogSessionActivity));
        Assert.DoesNotContain(login.Arguments, x => x?.ToString()?.Contains("private", StringComparison.Ordinal) == true);
        peer.ExcludedItemIds.Add(original.ItemId.ToString("N"));
        Assert.Empty(service.Current());
        peer.ExcludedItemIds.Clear();
        Assert.Equal(204, await service.ReceiveAsync(peer, new PeerViewerReport { Key = original.Key, ItemId = original.ItemId, Event = ViewerEvents.Stop }, null));
        Assert.Empty(service.Current());
        card.UserId = Guid.NewGuid();
        card.UserName = "real local login";
        Assert.Equal(403, await service.ReceiveAsync(peer, Make()!, null));
        Assert.Equal("real local login", card.UserName);
        Assert.Empty(service.Current());
        var beforeRevision = Make()!;
        peer.Privacy = new FriendPrivacy { ViewerReports = ViewerReporting.Anonymous };
        Assert.False(await service.IsVerifiedViewer(peer, beforeRevision));
        var pending = Make()!;
        peer.Privacy.ViewerReports = ViewerReporting.Off;
        Assert.Null(Make());
        Assert.False(await service.IsVerifiedViewer(peer, pending));
        peer.Privacy.ViewerReports = ViewerReporting.Named;
        Assert.Equal(user.Username, Make()!.ViewerName);
        peer.Privacy.UserVisibility = PrivacyVisibility.None;
        Assert.Null(Make()!.ViewerName);
    }

    private sealed class VerificationHandler(Func<PeerViewerReport, bool> confirm) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath != "/Plugins/Federation/Peer/ViewerProof") return new HttpResponseMessage(HttpStatusCode.NotFound);
            var value = JsonSerializer.Deserialize<PeerViewerReport>(await request.Content!.ReadAsStringAsync(cancellationToken), JsonSerializerOptions.Web)!;
            return new HttpResponseMessage(confirm(value) ? HttpStatusCode.NoContent : HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task CompletingALinkDuringSettingsValidationCannotTransferItToAnotherEndpoint()
    {
        var peer = new RemoteServer { Url = "https://old.example" };
        var controller = Controller(peer);
        Set(controller, "_logger", NullLogger<FederationController>.Instance);
        Set(controller, "_clientFactory", Mock.Of<IRemoteServerClientFactory>());
        var posted = peer.WithEndpoint("https://new.example", peer.ApiKey);
        var body = new System.Text.Json.Nodes.JsonObject
        {
            ["RemoteServers"] = JsonSerializer.SerializeToNode(new[] { posted })
        };
        _library.Setup(l => l.GetVirtualFolders()).Callback(() =>
        {
            peer.LinkKey = FederationTokenAuth.GenerateToken();
            peer.IssuedLinkKey = FederationTokenAuth.GenerateToken();
            peer.LinkedAtUtc = DateTime.UtcNow;
            peer.Linked = true;
        }).Returns(new List<MediaBrowser.Model.Entities.VirtualFolderInfo>());
        var result = await controller.UpdateConfiguration(body, default);
        Assert.True(peer.Linked);
        Assert.Same(peer, Assert.Single(_plugin.Configuration.RemoteServers));
        Assert.IsType<ConflictResult>(result);
        Assert.Equal("https://old.example", peer.Url);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LinkedEndpointRequiresUnlinkBeforeMovingTheConnection(bool changeUrl)
    {
        var peer = new RemoteServer { Url = "https://old.example/Media", Linked = true,
            LinkKey = FederationTokenAuth.GenerateToken(), IssuedLinkKey = FederationTokenAuth.GenerateToken() };
        var controller = Controller(peer);
        Set(controller, "_clientFactory", Mock.Of<IRemoteServerClientFactory>());
        var posted = changeUrl ? peer.WithEndpoint("https://old.example/media", peer.ApiKey)
            : peer.WithEndpoint(peer.Url, FederationTokenAuth.GenerateToken());
        Assert.IsType<ConflictResult>(await controller.UpdateServer(peer.Id, posted, default));
        Assert.Same(peer, Assert.Single(_plugin.Configuration.RemoteServers));
        Assert.True(peer.Linked);
    }

    [Fact]
    public async Task SettingsValidatedBeforeReconnectCannotRestoreThePreviousEndpoint()
    {
        var peer = new RemoteServer { Url = "https://old.example" };
        var controller = Controller(peer);
        Set(controller, "_logger", NullLogger<FederationController>.Instance);
        Set(controller, "_clientFactory", Mock.Of<IRemoteServerClientFactory>());
        var renewed = peer.WithEndpoint("https://new.example", FederationTokenAuth.GenerateToken());
        renewed.IssuedApiKey = FederationTokenAuth.GenerateToken();
        var replaced = false;
        _library.Setup(l => l.GetVirtualFolders()).Callback(() =>
        {
            _plugin.Configuration.RemoteServers[0] = renewed;
            replaced = true;
        }).Returns(new List<MediaBrowser.Model.Entities.VirtualFolderInfo>());
        var result = await controller.UpdateConfiguration(new System.Text.Json.Nodes.JsonObject(), default);
        Assert.True(replaced);
        Assert.Same(renewed, Assert.Single(_plugin.Configuration.RemoteServers));
        Assert.IsType<ConflictResult>(result);
    }

    [Fact]
    public void StaleSettingsCannotRestoreALinkOrRemoveANewerStreamLimit()
    {
        var peer = new RemoteServer { Linked = true, LinkKey = FederationTokenAuth.GenerateToken(),
            IssuedLinkKey = FederationTokenAuth.GenerateToken(), Url = "https://friend.example" };
        Controller(peer);
        var stale = JsonSerializer.Deserialize<PluginConfiguration>(JsonSerializer.Serialize(_plugin.Configuration))!;
        peer.MaxConcurrentStreams = 1;
        peer.MonthlyDataCapGb = 8;
        peer.Linked = false;
        peer.LinkKey = peer.IssuedLinkKey = string.Empty;
        Plugin.Instance!.UpdateConfigurationPreservingHiddenItems(stale);
        var saved = Assert.Single(_plugin.Configuration.RemoteServers);
        Assert.False(saved.Linked);
        Assert.Empty(saved.IssuedLinkKey);
        Assert.Empty(saved.LinkKey);
        Assert.Equal(1, saved.MaxConcurrentStreams);
        Assert.Equal(8, saved.MonthlyDataCapGb);
    }

    [Fact]
    public void StaleAutosaveCannotReenableAnythingOrReplacePrivatePolicy()
    {
        var peer = new RemoteServer();
        Controller(peer);
        _plugin.Configuration.AllowFriendsOfFriends = true;
        var stale = JsonSerializer.Deserialize<PluginConfiguration>(JsonSerializer.Serialize(_plugin.Configuration))!;
        _plugin.Configuration.AllowFriendsOfFriends = false;
        _plugin.Configuration.ShareViewersWithFriends = false;
        peer.Enabled = false;
        peer.AllowDownloads = false;
        peer.ShareAllLibraries = false;
        peer.Privacy = new() { ViewerReports = ViewerReporting.Off, ExpiresUtc = DateTime.UtcNow.AddMinutes(-1) };
        Plugin.Instance!.UpdateConfigurationPreservingHiddenItems(stale);
        var saved = _plugin.Configuration.RemoteServers.Single();
        Assert.False(saved.Enabled || saved.AllowDownloads || saved.ShareAllLibraries || _plugin.Configuration.AllowFriendsOfFriends || _plugin.Configuration.ShareViewersWithFriends);
        Assert.Equal(ViewerReporting.Off, saved.Privacy.ViewerReports);
        Assert.Equal(peer.Privacy.ExpiresUtc, saved.Privacy.ExpiresUtc);
    }

    [Fact]
    public void PrivacyRoutesAreAdminOnly()
    {
        foreach (var method in new[] { "GetFriendPrivacy", "SaveFriendPrivacy", "SetPrivacyIntroductions" })
        {
            var action = typeof(FederationController).GetMethod(method);
            Assert.NotNull(action);
            Assert.Equal("RequiresElevation", action.GetCustomAttribute<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()?.Policy);
        }
    }

    private sealed class Capture : HttpMessageHandler
    {
        public List<string> Names { get; } = new();
        public List<string> Subjects { get; } = new();
        public string Body { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.TryGetValues(RemoteServerClient.RemoteUserNameHeader, out var names)) Names.AddRange(names);
            if (request.Headers.TryGetValues(RemoteServerClient.RemoteUserIdHeader, out var ids)) Subjects.AddRange(ids);
            if (request.Content != null) Body = await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task OutboundRequestsRetainRuleSubjectButNeverLeakHiddenNamesEvenFromCachedClients()
    {
        var user = Guid.NewGuid().ToString("N");
        var peer = new RemoteServer { Url = "https://friend.example" };
        Controller(peer);
        using var requests = new Capture();
        using var http = new HttpClient(requests) { BaseAddress = new Uri(peer.Url) };
        using var client = new RemoteServerClient(peer, NullLogger.Instance, http);
        await client.GetPopularAsync(user, "visible");
        var current = JsonSerializer.Deserialize<RemoteServer>(JsonSerializer.Serialize(peer))!;
        _plugin.Configuration.RemoteServers[0] = current;
        current.Privacy.UserVisibility = PrivacyVisibility.Selected;
        await client.GetFavoritesAsync(user, "hidden");
        current.Privacy.UserIds.Add(Guid.Parse(user));
        current.Privacy.ViewerReports = ViewerReporting.Anonymous;
        await client.GetPopularAsync(user, "hidden");
        current.Privacy.ViewerReports = ViewerReporting.Off;
        await client.GetItemGrantAsync(Guid.NewGuid().ToString("N"), default, user, "hidden");
        await client.GetOrRegisterUserSessionTokenAsync(user, "hidden");
        Assert.Equal(new[] { "visible" }, requests.Names);
        Assert.Equal(4, requests.Subjects.Count);
        Assert.All(requests.Subjects, subject => Assert.Equal(user, subject));
        Assert.Contains(user, requests.Body);
        Assert.DoesNotContain("hidden", requests.Body);

        // The same row can be edited in place while an HTTP client to its
        // previous destination is still alive.
        _plugin.Configuration.RemoteServers[0] = peer;
        peer.Url = "https://replacement.example";
        await client.GetFavoritesAsync(user, "new pairing");
        Assert.Equal(new[] { "visible" }, requests.Names);
    }

    [Fact]
    public void DisabledSocialRowsNeverReadViewingHistory()
    {
        var peer = new RemoteServer { Privacy = new() { ShareFavorites = false, SharePopular = false } };
        var users = new Mock<IUserManager>();
        var access = new FederationPeerAccessService(_library.Object);
        var favorites = new FederationFriendFavoritesService(_library.Object, users.Object, null!, access, null!, NullLogger<FederationFriendFavoritesService>.Instance);
        var popular = new FederationFriendPopularService(_library.Object, users.Object, null!, null!, access, null!, NullLogger<FederationFriendPopularService>.Instance);
        Assert.False(favorites.GetSharedFavorites(peer, null).Shared);
        Assert.False(popular.GetSharedPopular(peer, null).Shared);
        users.Verify(u => u.GetUsers(), Times.Never);
    }

    private static User Local(string name)
    {
        var user = new User(name, "auth", "reset") { Id = Guid.NewGuid() };
        user.AddDefaultPermissions();
        return user;
    }

    private void Users(FederationController controller, params User[] accounts)
    {
        var users = new Mock<IUserManager>();
        users.Setup(u => u.GetUsers()).Returns(accounts);
        Set(controller, "_userManager", users.Object);
    }

    [Fact]
    public void DirectAndLinkedDiscoveryAreScopedToSelectedRows()
    {
        var visible = Local("Visible");
        var hidden = Local("Hidden");
        var included = new RemoteServer { Url = "https://included.example", Name = "Included", FederationId = "other", ApiKey = FederationTokenAuth.GenerateToken(), IssuedApiKey = FederationTokenAuth.GenerateToken() };
        var omitted = new RemoteServer { Url = "https://omitted.example", Name = "Omitted", FederationId = "another", ApiKey = FederationTokenAuth.GenerateToken(), IssuedApiKey = FederationTokenAuth.GenerateToken() };
        var peer = JsonSerializer.Deserialize<RemoteServer>(JsonSerializer.Serialize(new { Privacy = new { UserVisibility = 1, UserIds = new[] { visible.Id }, FriendVisibility = 1, FriendIds = new[] { included.Id }, ShareFavorites = false } }))!;
        var controller = Controller(peer);
        Users(controller, visible, hidden);
        _plugin.Configuration.AllowFriendsOfFriends = true;
        _plugin.Configuration.RemoteServers.AddRange(new[] { included, omitted });
        static string Json(IActionResult result) => JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(result).Value);
        var users = Json(controller.GetPeerUsers());
        Assert.Contains("Visible", users);
        Assert.DoesNotContain("Hidden", users);
        var friends = Json(controller.GetFriendsList());
        Assert.Contains("Included", friends);
        Assert.DoesNotContain("Omitted", friends);
        Assert.Equal("Included", Assert.Single(LinkedServerService.Export(peer)).Name);
        Assert.False(JsonSerializer.Deserialize<PeerUserRulesBody>(Json(controller.GetPeerUserRules()))!.ShareFavorites);
        _plugin.Configuration.AllowFriendsOfFriends = false;
        Assert.DoesNotContain("Included", Json(controller.GetFriendsList()));
    }

    private static void Set(object target, string field, object value)
        => target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    [Fact]
    public void CatalogSelectionReachesMovieAfterFiveThousandLocalItems()
    {
        var controller = Controller(new RemoteServer());
        Set(controller, "_logger", NullLogger<FederationController>.Instance);
        var rows = Enumerable.Range(0, 5000).Select(i => (BaseItem)new Movie { Id = Guid.NewGuid(), Name = "Match " + i }).ToList();
        var remote = new Movie { Id = Guid.NewGuid(), Name = "Match late", ProviderIds = new() { ["FederationKey"] = "remote/late" } };
        rows.Add(remote);
        var offsets = new List<int>();
        _library.Setup(l => l.GetItemsResult(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) =>
        {
            Assert.Equal("Match", query.SearchTerm);
            var start = query.StartIndex ?? 0;
            var limit = query.Limit ?? int.MaxValue;
            Assert.InRange(limit, 1, 5000);
            offsets.Add(start);
            return new MediaBrowser.Model.Querying.QueryResult<BaseItem>(start, rows.Count, rows.Skip(start).Take(limit).ToList());
        });
        var page = Assert.IsType<OkObjectResult>(controller.BrowseLocalItems("Match", "Movie", incoming: true));
        var result = JsonSerializer.SerializeToElement(page.Value);
        Assert.Equal(1, result.GetProperty("totalRecordCount").GetInt32());
        Assert.Equal(remote.Id.ToString("N"), result.GetProperty("items")[0].GetProperty("id").GetString());
        Assert.True(offsets.Count > 1 && offsets.Distinct().Count() == offsets.Count);
        var browse = typeof(FederationController).GetMethod(nameof(FederationController.BrowseLocalItems))!;
        Assert.Contains(browse.GetParameters(), parameter => parameter.Name == "selectionOnly");
        Assert.Equal("RequiresElevation", browse.GetCustomAttribute<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()?.Policy);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DetailPageSharingEditsWaitForBatchPublication(bool hide)
    {
        var controller = Controller(new RemoteServer());
        var batchMovie = new Movie { Id = Guid.NewGuid() };
        _library.Setup(l => l.GetItemById(batchMovie.Id)).Returns(batchMovie);
        var batchId = batchMovie.Id.ToString("N");
        var detailId = Guid.NewGuid().ToString("N");
        var original = _plugin.Configuration.GloballyExcludedItemIds = hide ? [] : [detailId];
        using var started = new ManualResetEventSlim();
        using var finished = new ManualResetEventSlim();
        Task<IActionResult> edit;
        bool finishedEarly;
        List<string> published;
        lock (Plugin.Instance!.SharingLock)
        {
            edit = Task.Run(() =>
            {
                started.Set();
                try
                {
                    var body = new HideItemBody { ItemId = detailId };
                    return hide ? controller.DisableSharing(body) : controller.EnableSharing(body);
                }
                finally { finished.Set(); }
            });
            Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
            finishedEarly = finished.Wait(TimeSpan.FromMilliseconds(150));
            Assert.IsType<OkObjectResult>(controller.DisableSharingBatch(new HideItemsBody([batchId])).Result);
            published = _plugin.Configuration.GloballyExcludedItemIds;
        }
        Assert.IsType<OkObjectResult>(await edit.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(finishedEarly, "A detail-page write bypassed the global sharing lock.");
        Assert.Equal(hide ? Array.Empty<string>() : [detailId], original);
        Assert.Equal(hide ? new[] { batchId } : [detailId, batchId], published);
        Assert.Equal(hide ? new[] { batchId, detailId } : [batchId], _plugin.Configuration.GloballyExcludedItemIds);
    }

    [Fact]
    public void DetailPageReplacementWithSameCountInvalidatesPrivacyLease()
    {
        var peer = new RemoteServer { Enabled = true, Url = "https://peer.example" };
        var controller = Controller(peer);
        var oldId = Guid.NewGuid().ToString("N");
        var newId = Guid.NewGuid().ToString("N");
        _plugin.Configuration.GloballyExcludedItemIds = [oldId];
        var lease = new FriendPrivacyLease(peer);
        Assert.True(lease.Current());
        Assert.IsType<OkObjectResult>(controller.DisableSharing(new HideItemBody { ItemId = newId }));
        Assert.IsType<OkObjectResult>(controller.EnableSharing(new HideItemBody { ItemId = oldId }));
        Assert.Equal(newId, Assert.Single(_plugin.Configuration.GloballyExcludedItemIds));
        Assert.False(lease.Current());
    }

    [Fact]
    public void OutgoingCatalogBulkHideIsAdminOnlyAndRejectsRemoteListings()
    {
        var controller = Controller(new RemoteServer());
        var method = typeof(FederationController).GetMethod("DisableSharingBatch");
        Assert.NotNull(method);
        Assert.Equal("RequiresElevation", method.GetCustomAttribute<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()?.Policy);
        var here = new Movie { Id = Guid.NewGuid() };
        var there = new Movie { Id = Guid.NewGuid(), ProviderIds = new() { ["FederationKey"] = "remote/1" } };
        _library.Setup(l => l.GetItemById(here.Id)).Returns(here);
        _library.Setup(l => l.GetItemById(there.Id)).Returns(there);
        var before = Guid.NewGuid().ToString("N");
        _plugin.Configuration.GloballyExcludedItemIds = [before];
        var id = here.Id.ToString("N");
        var data = new HideItemsBody([id, there.Id.ToString("N"), here.Id.ToString()]);
        for (var i = 0; i < 2; i++)
        {
            var action = Assert.IsType<ActionResult<HideItemsResult>>(method.Invoke(controller, [data]));
            var result = Assert.IsType<HideItemsResult>(Assert.IsType<OkObjectResult>(action.Result).Value);
            Assert.Equal(id, Assert.Single(result.HiddenItemIds));
            Assert.Equal(there.Id.ToString("N"), Assert.Single(result.UnavailableItemIds));
            Assert.Equal(new[] { before, id }, _plugin.Configuration.GloballyExcludedItemIds);
        }
        var tooMany = new HideItemsBody(Enumerable.Repeat(id, 201).ToArray());
        Assert.IsType<BadRequestObjectResult>(Assert.IsType<ActionResult<HideItemsResult>>(method.Invoke(controller, [tooMany])).Result);
    }

    private FederationController Controller(RemoteServer peer)
    {
        peer.ApiKey = FederationTokenAuth.GenerateToken();
        peer.IssuedApiKey = FederationTokenAuth.GenerateToken();
        peer.FederationId = Guid.NewGuid().ToString("N");
        _plugin.Configuration.RemoteServers.Add(peer);
        var controller = (FederationController)RuntimeHelpers.GetUninitializedObject(typeof(FederationController));
        Set(controller, "_friends", RuntimeHelpers.GetUninitializedObject(typeof(FederationFriendService)));
        Set(controller, "_libraryManager", _library.Object);
        Set(controller, "_peerAccess", new FederationPeerAccessService(_library.Object));
        var http = new DefaultHttpContext();
        http.Request.Headers[FederationTokenAuth.Header] = peer.IssuedApiKey;
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        return controller;
    }

    [Fact]
    public async Task LibraryDeadlineRevokesLiveUrlsAndDiscoveryEvenUnderShareAll()
    {
        var library = new CollectionFolder { Id = Guid.NewGuid() };
        var other = new CollectionFolder { Id = Guid.NewGuid() };
        var item = new Movie { Id = Guid.NewGuid() };
        _library.Setup(l => l.GetItemById(item.Id)).Returns(item);
        _library.Setup(l => l.GetCollectionFolders(item)).Returns(new List<Folder> { library });
        _library.Setup(l => l.GetVirtualFolders()).Returns(new[] { library, other }.Select(f =>
            new MediaBrowser.Model.Entities.VirtualFolderInfo { ItemId = f.Id.ToString(), Name = "Videos", Locations = new[] { "/videos" } }).ToList());
        var peer = new RemoteServer { AllowBulkDownloads = true };
        var controller = Controller(peer);
        using var tokens = new FederationPlaybackTokenService(null);
        using var sessions = new FederationUserSessionTokenService(storePath: null);
        Set(controller, "_playbackTokens", tokens);
        Set(controller, "_userSessionTokens", sessions);
        var id = item.Id.ToString("N");
        var grants = new Dictionary<string, string>();
        foreach (var purpose in new[] { "Playback", "Download", "BulkDownload", "Image" })
        {
            var ok = Assert.IsType<OkObjectResult>(await controller.IssuePlaybackToken(new() { ItemId = id, Purpose = purpose }));
            grants.Add(purpose, JsonSerializer.SerializeToElement(ok.Value).GetProperty("token").GetString()!);
        }

        grants.Add("Session", sessions.Issue(peer.FederationId, Guid.NewGuid().ToString()));
        JsonElement Libraries() => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(controller.GetPeerLibraries()).Value).GetProperty("Items");
        Assert.Equal(2, Libraries().GetArrayLength());
        peer.Privacy.LibraryExpirations.Add(new LibraryExpiration { LibraryId = library.Id, ExpiresUtc = DateTime.UtcNow.AddMinutes(-1) });
        Assert.Equal(other.Id.ToString(), Libraries()[0].GetProperty("Id").GetString());
        Assert.Equal(1, Libraries().GetArrayLength());
        var policy = new FederationPeerAccessService(_library.Object);
        Assert.False(policy.WithinLinkedScope(peer, null, item));
        Assert.False(policy.IsItemVisible(peer, null, item.Id, library.Id.ToString("N")));
        foreach (var (purpose, token) in grants)
        {
            var denied = purpose == "Image" ? await controller.DirectImage(id, "Primary", null, token, null, default)
                : await controller.DirectStream(id, token, default, download: purpose.Contains("Download", StringComparison.Ordinal));
            Assert.Equal(403, Assert.IsType<StatusCodeResult>(denied).StatusCode);
            if (purpose != "Session") Assert.Equal(403, Assert.IsType<StatusCodeResult>(await controller.IssuePlaybackToken(new() { ItemId = id, Purpose = purpose })).StatusCode);
        }
    }

    [Fact]
    public void ExpiredSharingRejectsPeerAndOldPlaybackAndDownloadGrants()
    {
        var peer = JsonSerializer.Deserialize<RemoteServer>("""{"Privacy":{"ExpiresUtc":"2001-01-01T00:00:00Z"}}""")!;
        peer.ApiKey = FederationTokenAuth.GenerateToken();
        peer.IssuedApiKey = FederationTokenAuth.GenerateToken();
        peer.AllowBulkDownloads = true;
        _plugin.Configuration.RemoteServers.Add(peer);
        var request = new DefaultHttpContext().Request;
        request.Headers[FederationTokenAuth.Header] = peer.IssuedApiKey;
        var item = new Movie { Id = Guid.NewGuid() };
        _library.Setup(l => l.GetItemById(item.Id)).Returns(item);
        var access = new FederationPeerAccessService(_library.Object);
        Assert.Null(FederationTokenAuth.ResolveCaller(request));
        Assert.False(access.IsLibraryVisible(peer, null, "movies"));
        Assert.False(access.IsItemVisible(peer, null, item.Id));
        Assert.False(access.WithinLinkedScope(peer, null, item));
        Assert.False(access.IsDownloadAllowedForRemoteUser(peer, null));
        Assert.False(access.IsBulkDownloadAllowedForRemoteUser(peer, "viewer"));
    }
}
