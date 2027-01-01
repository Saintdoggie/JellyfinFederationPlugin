using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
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
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.SyncPlay;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class PlaybackRecoveryControllerTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly Mock<ISessionManager> _events = new();
    private readonly Mock<ISyncPlayManager> _sync = new();
    private readonly Mock<ILibraryManager> _library = new();
    private readonly User _user = new("viewer", "test", "test") { Id = Guid.NewGuid() };
    private readonly AuthorizationInfo _auth = new() { IsAuthenticated = true, DeviceId = "web" };
    private readonly Movie _movie = new() { Id = Guid.NewGuid() };
    private readonly FederationItemCache _cache = new(NullLogger<FederationItemCache>.Instance);
    private readonly Mock<IRemoteServerClientFactory> _clients = new();
    private readonly RemoteTranscodeHandoffs _handoffs = new();
    private readonly PlaybackRecoverySessions _sessions;
    private readonly PlaybackRecoveryController _controller;
    private readonly FederationLibraryManager _manager;
    private readonly FederationMediaSourceProvider _provider;
    private readonly PlaybackRecoveryRequest _request;
    private readonly Dictionary<string, Peer> _peers = new();
    private readonly List<HttpClient> _http = new();
    private FederatedCacheEntry _entry = null!;

    public PlaybackRecoveryControllerTests()
    {
        _user.AddDefaultPermissions(); _auth.User = _user;
        var authorization = new Mock<IAuthorizationContext>();
        authorization.Setup(a => a.GetAuthorizationInfo(It.IsAny<HttpContext>())).ReturnsAsync(_auth);
        _library.Setup(l => l.GetItemById<BaseItem>(_movie.Id, _user)).Returns(_movie);
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(new BaseItem[] { _movie });
        var monitor = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, _clients.Object);
        var manager = _manager = new FederationLibraryManager(_library.Object, NullLogger<FederationLibraryManager>.Instance,
            _clients.Object, _cache, monitor, Mock.Of<MediaBrowser.Controller.Persistence.IMediaStreamRepository>());
        Add("origin", 2160, 1); Add("alternate", 1080, 7);
        _movie.ProviderIds = new Dictionary<string, string> { ["FederationKey"] = _entry.Key };
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.SetupGet(a => a.HttpContext).Returns(() => _controller!.HttpContext);
        _provider = new FederationMediaSourceProvider(NullLogger<FederationMediaSourceProvider>.Instance, manager, accessor.Object,
            authorization.Object, new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance));
        _sessions = new PlaybackRecoverySessions(_events.Object, manager, _handoffs);
        _request = new PlaybackRecoveryRequest(_movie.Id, "session", 1234567890, 1, 2, false);
        _controller = new PlaybackRecoveryController(authorization.Object, _library.Object, manager,
            new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance), _sessions,
            _sync.Object, new AdaptiveSourceRanking(), new PlaybackRouteMetrics(), monitor)
        { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
    }

    private void Add(string server, int height, int audio)
    {
        var peer = new RemoteServer { Id = server, Name = server, Url = "https://" + server + ".invalid", Enabled = true,
            ApiKey = FederationTokenAuth.GenerateToken(), StreamingMode = StreamingMode.Direct };
        _plugin.Configuration.RemoteServers.Add(peer);
        var item = PlaybackRecoveryTests.Movie(Guid.NewGuid(), audio: audio, height: height);
        item.Type = Jellyfin.Data.Enums.BaseItemKind.Movie;
        _entry = _cache.UpsertByProviderId("Movies", "Imdb", "tt0123456", item, server, item.Id, _peers.Count, "Movie");
        var http = new HttpClient(_peers[server] = new Peer(item)) { BaseAddress = new Uri(peer.Url) };
        _http.Add(http);
        _clients.Setup(c => c.GetClient(server)).Returns(new RemoteServerClient(peer, NullLogger.Instance, http));
    }

    private async Task Start(string? selector = null)
    {
        await _sessions.StartAsync(default);
        var session = new SessionInfo(_events.Object, NullLogger.Instance) { UserId = _user.Id, DeviceId = "web", Id = "session-id" };
        ViewerCopyBinding.Shared.Bind(_user.Id, "web", _movie.Id, SourceCandidateFactory.Key(_entry.GetSourcesSnapshot()[0]), null);
        _events.Raise(s => s.PlaybackStart += null, new PlaybackProgressEventArgs { Session = session, Item = _movie,
            MediaSourceId = selector ?? _movie.Id.ToString("N"), PlaySessionId = "session", PlaybackPositionTicks = 1200000000 });
    }

    public void Dispose()
    {
        ViewerCopyBinding.Shared.Forget(_user.Id, "web", _movie.Id);
        foreach (var http in _http) http.Dispose();
        _plugin.Dispose();
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("unobserved")]
    [InlineData("other owner")]
    [InlineData("new route")]
    [InlineData("legacy original")]
    [InlineData("lost binding")]
    [InlineData("changed owner")]
    [InlineData("slow")]
    public async Task WebPlaylistRequiresObservedStableOwnerAndManualFailure(string mode)
    {
        var id = _request.PlaySessionId;
        try
        {
            _handoffs.Record(id, mode == "other owner" ? "alternate" : "origin");
            if (mode != "unobserved") FederationPlaybackRoutes.Record(id, FederatedRoute.FriendConverts);
            await Start();
            if (mode == "changed owner") _peers["alternate"].During = () => _handoffs.Record(id, "alternate");
            if (mode == "new route") FederationPlaybackRoutes.Record(id, FederatedRoute.Relay);
            if (mode == "lost binding") ViewerCopyBinding.Shared.Forget(_user.Id, "web", _movie.Id);
            var result = await _controller.Recover(_request with { Slow = mode == "slow", WebPlaylist = mode != "legacy original" });
            if (mode == "manual") Assert.False(Assert.IsType<PlaybackRecoveryPlan>(Assert.IsType<OkObjectResult>(result).Value).Automatic);
            else Assert.IsNotType<OkObjectResult>(result);
        }
        finally { FederationPlaybackRoutes.Forget(id); }
    }

    [Fact]
    public async Task AuthorizedFreshPlayUsesExactCopyConfirmedTimeAndMappedTracksOnly()
    {
        await Start();
        var result = Assert.IsType<OkObjectResult>(await _controller.Recover(_request));
        var plan = Assert.IsType<PlaybackRecoveryPlan>(result.Value);
        Assert.Equal(FederationMediaSourceProvider.BuildSourceId(_entry.GetSourcesSnapshot()[1]), plan.MediaSourceId);
        Assert.Equal(_request.PositionTicks, plan.StartTimeTicks);
        Assert.Equal(7, plan.AudioStreamIndex); Assert.Equal(8, plan.SubtitleStreamIndex);
        Assert.False(plan.Automatic);
        Assert.DoesNotContain("invalid", JsonSerializer.Serialize(plan));
        Assert.Equal(0, _peers["origin"].Calls);
        Assert.Equal(1, _peers["alternate"].Calls);
        Assert.Equal(429, Assert.IsType<StatusCodeResult>(await _controller.Recover(_request)).StatusCode);
        await _sessions.StopAsync(default);
    }

    [Theory]
    [InlineData("viewer")]
    [InlineData("device")]
    [InlineData("hidden")]
    [InlineData("removed")]
    [InlineData("blocked")]
    [InlineData("repaired")]
    [InlineData("linked")]
    [InlineData("expired")]
    [InlineData("group")]
    [InlineData("handoff")]
    [InlineData("version")]
    [InlineData("playback")]
    public async Task NoRemoteLookupWithoutAValidAutomaticPlay(string reason)
    {
        await Start(reason == "version" ? Guid.NewGuid().ToString("N") : null);
        var servers = _plugin.Configuration.RemoteServers;
        switch (reason)
        {
            case "viewer": _auth.User = new User("other", "test", "test") { Id = Guid.NewGuid() }; break;
            case "device": _auth.DeviceId = "different"; break;
            case "hidden": _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(Array.Empty<BaseItem>()); break;
            case "removed": servers.RemoveAt(1); break;
            case "blocked": servers[1].FriendUserAccessRules.Add(new RemoteUserAccessRule { RemoteUserId = _user.Id.ToString("N"), Mode = RemoteUserAccessMode.Blocked }); break;
            case "repaired": servers[0].ApiKey = FederationTokenAuth.GenerateToken(); break;
            case "linked": _entry.GetSourcesSnapshot()[1].LinkedRevision = new string('A', 64); break;
            case "expired": _sessions.Now = () => DateTime.UtcNow.AddMinutes(5); break;
            case "group": _sync.Setup(s => s.IsUserActive(_user.Id)).Returns(true); break;
            case "handoff": _handoffs.Record(_request.PlaySessionId, "origin"); break;
            case "playback": _user.SetPermission(PermissionKind.EnableMediaPlayback, false); break;
        }
        Assert.IsNotType<OkObjectResult>(await _controller.Recover(_request));
        Assert.All(_peers.Values, peer => Assert.Equal(0, peer.Calls));
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("remote refusal")]
    [InlineData("grant")]
    [InlineData("pairing")]
    [InlineData("language")]
    [InlineData("forced")]
    [InlineData("cut")]
    [InlineData("group")]
    [InlineData("source changed")]
    public async Task DelayedOrStaleResponseCannotAuthorizeAReplacement(string reason)
    {
        await Start();
        var peer = _peers["alternate"];
        peer.During = () =>
        {
            var server = _plugin.Configuration.RemoteServers[1];
            switch (reason)
            {
                case "unavailable": peer.Status = HttpStatusCode.ServiceUnavailable; break;
                case "remote refusal": peer.Status = HttpStatusCode.Forbidden; break;
                case "grant": server.Enabled = false; break;
                case "pairing": server.ApiKey = FederationTokenAuth.GenerateToken(); break;
                case "language": peer.Item.MediaStreams![1].Language = "fra"; break;
                case "forced": peer.Item.MediaStreams![2].IsForced = false; break;
                case "cut": peer.Item.Name = "Movie - workprint"; break;
                case "group": _sync.Setup(s => s.IsUserActive(_user.Id)).Returns(true); break;
                case "source changed": _entry.GetSourcesSnapshot()[0].MediaStreams![1].Title = "Commentary"; break;
            }
        };
        Assert.IsNotType<OkObjectResult>(await _controller.Recover(_request));
        Assert.Equal(1, peer.Calls);
    }

    [Theory]
    [InlineData(true, 1080)]
    [InlineData(false, 2160)]
    public async Task SlowAutoPrefersSmallerOriginalButHostFailureKeepsQuality(bool slow, int height)
    {
        _plugin.Configuration.SmartSourceSelection = true;
        Add("other", 2160, 4);
        await Start();
        var result = Assert.IsType<OkObjectResult>(await _controller.Recover(_request with { Slow = slow, SubtitleStreamIndex = -1 }));
        var plan = Assert.IsType<PlaybackRecoveryPlan>(result.Value);
        Assert.Equal(height, plan.Height);
        Assert.Equal(slow, plan.Automatic);
        Assert.Equal(-1, plan.SubtitleStreamIndex);
    }

    [Fact]
    public async Task OriginTrackChangesAfterStartCannotTurnAnExplicitLanguageIntoAnotherOne()
    {
        await Start();
        _entry.GetSourcesSnapshot()[0].MediaStreams![1].Language = "fra";
        _peers["alternate"].Item.MediaStreams![1].Language = "fra";
        Assert.IsNotType<OkObjectResult>(await _controller.Recover(_request));
        Assert.Equal(0, _peers["alternate"].Calls);
    }

    [Theory]
    [InlineData("allowed")]
    [InlineData("pairing")]
    [InlineData("denied")]
    [InlineData("changed request")]
    [InlineData("timeout")]
    public async Task ClickRechecksOriginalOfferExactlyOnceAfterNegotiation(string change)
    {
        await Start();
        var result = Assert.IsType<OkObjectResult>(await _controller.Recover(_request));
        var plan = Assert.IsType<PlaybackRecoveryPlan>(result.Value);
        var confirm = _request with { OfferId = plan.OfferId };
        if (change == "pairing") _plugin.Configuration.RemoteServers[1].ApiKey = FederationTokenAuth.GenerateToken();
        if (change == "denied") _peers["alternate"].Status = HttpStatusCode.Forbidden;
        if (change == "changed request") confirm = confirm with { PositionTicks = 2 };
        if (change == "timeout") _sessions.Now = () => DateTime.UtcNow.AddSeconds(61);
        var answer = await _controller.Recover(confirm);
        Assert.Equal(change == "allowed", answer is OkObjectResult);
        Assert.IsNotType<OkObjectResult>(await _controller.Recover(confirm));
        if (change == "allowed") Assert.Equal(2, _peers["alternate"].Calls);
        if (change == "pairing") Assert.Equal(1, _peers["alternate"].Calls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ProviderNeverWaitsForADeadSiblingOfANamedResumeOrAutoPicksAnotherCut(bool named, bool revoke)
    {
        _plugin.Configuration.SmartSourceSelection = true;
        foreach (var peer in _plugin.Configuration.RemoteServers) peer.StreamingMode = StreamingMode.Proxy;
        var copy = _entry.GetSourcesSnapshot()[1];
        if (!named)
        {
            var alt = _peers["alternate"].Item;
            alt.Name = "Movie (extended)";
            _entry.UpdateFromRemote(alt, "alternate", alt.Id, 1);
        }
        else _controller.Request.QueryString = new QueryString("?mediaSourceId=" + FederationMediaSourceProvider.BuildSourceId(copy));
        if (revoke) _peers["alternate"].During = () => _plugin.Configuration.RemoteServers[1].Enabled = false;
        FederationPlaybackProfileFilter.Set(_controller.HttpContext, new MediaBrowser.Model.Dlna.DeviceProfile());
        var sources = (await _provider.GetMediaSources(_movie, default)).ToArray();
        Assert.Equal(0, _peers[named ? "origin" : "alternate"].Calls);
        if (revoke) Assert.Empty(sources);
        else Assert.Contains(named ? "serverId=alternate" : "serverId=origin", Assert.Single(sources).Path);
    }

    [Theory]
    [InlineData(0, StreamingMode.Direct)]
    [InlineData(1, StreamingMode.Direct)]
    [InlineData(0, StreamingMode.Proxy)]
    [InlineData(1, StreamingMode.Proxy)]
    public async Task ManualPickerOnLegacyCardsContactsOnlyTheChosenOwner(int index, StreamingMode mode)
    {
        NativePlayback("play");
        foreach (var server in _plugin.Configuration.RemoteServers) server.StreamingMode = mode;
        var copy = _entry.GetSourcesSnapshot()[index];
        copy.RecoveryIdentity = null;
        var selector = FederationMediaSourceProvider.BuildSourceId(copy);
        _controller.Request.QueryString = new QueryString("?MediaSourceId=" + selector);
        var result = Assert.Single(await _provider.GetMediaSources(_movie, default));
        Assert.Equal(selector, result.Id);
        Assert.DoesNotContain("(Auto)", result.Name);
        var other = _peers[index == 0 ? "alternate" : "origin"];
        Assert.Equal(0, other.Calls);
        Assert.False(other.GrantViewer.Task.IsCompleted);
    }

    [Fact]
    public async Task DevicePlayBindsOnlySurvivingCopyInsteadOfTrustingAPreviousPlay()
    {
        _plugin.Configuration.SmartSourceSelection = true;
        foreach (var peer in _plugin.Configuration.RemoteServers) peer.StreamingMode = StreamingMode.Proxy;
        var sources = _entry.GetSourcesSnapshot();
        ViewerCopyBinding.Shared.Bind(_user.Id, "web", _movie.Id, SourceCandidateFactory.Key(sources[1]), null);
        _peers["alternate"].Status = HttpStatusCode.NotFound;
        FederationPlaybackProfileFilter.Set(_controller.HttpContext, new MediaBrowser.Model.Dlna.DeviceProfile());
        var single = Assert.Single(await _provider.GetMediaSources(_movie, default));
        Assert.Contains("serverId=origin", single.Path);
        Assert.Equal(SourceCandidateFactory.Key(sources[0]), ViewerCopyBinding.Shared.Find(_user.Id, "web", _movie.Id)?.CopyKey);
    }

    [Fact]
    public async Task DelayedPeerLookupInvalidAfterAccountOrDeviceChanges()
    {
        await Start();
        _peers["alternate"].During = () => _auth.DeviceId = "other-device";
        Assert.IsNotType<OkObjectResult>(await _controller.Recover(_request));
    }

    [Fact]
    public async Task SlowRecoveryDoesNotAutomaticallyUpgradeToAHigherBitrate()
    {
        _plugin.Configuration.SmartSourceSelection = true;
        _entry.GetSourcesSnapshot()[0].Bitrate = 1_000_000;
        await Start();
        var result = Assert.IsType<OkObjectResult>(await _controller.Recover(_request with { Slow = true }));
        Assert.False(Assert.IsType<PlaybackRecoveryPlan>(result.Value).Automatic);
    }

    [Theory]
    [InlineData("group")]
    [InlineData("origin denied")]
    [InlineData("changed pairing")]
    [InlineData("not a member")]
    [InlineData("allowed")]
    public void StandbyRechecksBothFriendsAtUse(string reason)
    {
        var sources = _entry.GetSourcesSnapshot();
        var original = _plugin.Configuration.RemoteServers[0];
        var alternate = _plugin.Configuration.RemoteServers[1];
        var first = PlaybackRecoverySessions.Pairing(original);
        var second = PlaybackRecoverySessions.Pairing(alternate);
        var filter = new FederationRemoteTranscodeFilter(null!, null!, _library.Object, null!, _manager,
            new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance), _handoffs,
            NullLogger<FederationRemoteTranscodeFilter>.Instance, sync: _sync.Object);
        var handoff = new FederationRemoteTranscodeFilter.Handoff("", original.Id, original.Name, _user.Id,
            _movie.Id.ToString("N"), "", RemoteMediaKind.HlsMaster, "", false)
            { ItemId = _movie.Id, Entry = _entry, Source = sources[0], Pairing = first };
        switch (reason)
        {
            case "group": _sync.Setup(s => s.IsUserActive(_user.Id)).Returns(true); break;
            case "origin denied": original.FriendUserAccessRules.Add(new RemoteUserAccessRule
                { RemoteUserId = _user.Id.ToString("N"), Mode = RemoteUserAccessMode.Blocked }); break;
            case "changed pairing": alternate.ApiKey = FederationTokenAuth.GenerateToken(); break;
            case "not a member": _entry.Sources.Remove(sources[1]); break;
        }
        Assert.Equal(reason == "allowed", filter.StandbyAllowed(handoff, sources[1], second));
    }

    [Theory]
    [InlineData(StreamingMode.Direct, false)]
    [InlineData(StreamingMode.Proxy, false)]
    [InlineData(StreamingMode.Direct, true)]
    [InlineData(StreamingMode.Proxy, true)]
    public async Task NegotiatedOfferReachesOnlyNamedPeerAndRejectsRevisionChanges(StreamingMode mode, bool change)
    {
        foreach (var server in _plugin.Configuration.RemoteServers) server.StreamingMode = mode;
        await Start();
        var result = Assert.IsType<OkObjectResult>(await _controller.Recover(_request));
        var plan = Assert.IsType<PlaybackRecoveryPlan>(result.Value);
        var peer = _peers["alternate"];
        var copy = _entry.GetSourcesSnapshot()[1];
        if (change) peer.During = () => copy.LinkedRevision = new string('F', 64);
        var mvc = new Microsoft.AspNetCore.Mvc.ActionContext(_controller.HttpContext, new Microsoft.AspNetCore.Routing.RouteData(),
            new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor { RouteValues = new Dictionary<string, string?> { ["controller"] = "MediaInfo" } });
        var dto = new { plan.MediaSourceId, DeviceProfile = new MediaBrowser.Model.Dlna.DeviceProfile() };
        new FederationPlaybackProfileFilter().OnActionExecuting(new Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext(mvc,
            new List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>(), new Dictionary<string, object?> { ["body"] = dto }, _controller));
        var sources = (await _provider.GetMediaSources(_movie, default)).ToArray();
        if (change) Assert.Empty(sources);
        else
        {
            var source = Assert.Single(sources);
            Assert.Equal(plan.MediaSourceId, source.Id);
            Assert.Contains(mode == StreamingMode.Direct ? "/DirectStream/" : "/Federation/Stream?", source.Path);
            Assert.Contains(copy.RemoteItemId.ToString("N"), source.Path);
            // Proxy warms its grant off the negotiation path. Wait on the
            // captured request, not the scheduling of its worker.
            Assert.Equal(_user.Id.ToString("N"), await peer.GrantViewer.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        var confirmed = await _controller.Recover(_request with { OfferId = plan.OfferId });
        Assert.Equal(!change, confirmed is OkObjectResult);
        Assert.Equal(0, _peers["origin"].Calls);
        Assert.False(_peers["origin"].GrantViewer.Task.IsCompleted);
    }

    [Fact]
    public void MappingMergePreservesTimelineAndLinkedExclusionTogether()
    {
        var other = PlaybackRecoveryTests.Movie(Guid.NewGuid());
        other.Etag = "linked:" + new string('A', 64);
        _cache.UpsertByProviderId("Before", "Imdb", "tt0123456", other, "third", other.Id, 3, "Movie");
        Assert.Equal(1, _cache.RemapMapping("Before", "Movies"));
        var added = _entry.GetSourcesSnapshot().Single(s => s.ServerId == "third");
        Assert.NotNull(added.RecoveryIdentity);
        Assert.Equal(other.Name, added.TimelineName);
        Assert.NotNull(added.LinkedRevision);
        Assert.Empty(PlaybackRecoveryIdentity.AdaptiveTag(added));
    }

    [Fact]
    public async Task RecoveryFilterLeavesNonVideoRankingAlone()
    {
        _plugin.Configuration.SmartSourceSelection = true;
        foreach (var server in _plugin.Configuration.RemoteServers) server.StreamingMode = StreamingMode.Proxy;
        _entry.ItemType = "Audio";
        foreach (var source in _entry.GetSourcesSnapshot())
        {
            source.RecoveryIdentity = null;
            source.TimelineName = source.ServerId;
        }
        FederationPlaybackProfileFilter.Set(_controller.HttpContext, new MediaBrowser.Model.Dlna.DeviceProfile());
        var track = new MediaBrowser.Controller.Entities.Audio.Audio { Id = _movie.Id, ProviderIds = _movie.ProviderIds };
        Assert.Equal(2, (await _provider.GetMediaSources(track, default)).Count());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlaybackContinuityRechecksBothCopiesBeforePreferringTheLastPlayedVersion(bool flex)
    {
        _plugin.Configuration.SmartSourceSelection = true;
        foreach (var server in _plugin.Configuration.RemoteServers) server.StreamingMode = StreamingMode.Proxy;
        foreach (var peer in _peers.Values)
        {
            var data = peer.Item;
            data.MediaStreams[0].Height = 1080;
            data.MediaSources[0].Bitrate = 6000000;
            data.MediaSources[0].RunTimeTicks = data.RunTimeTicks;
            data.MediaSources[0].MediaStreams = data.MediaStreams;
        }

        var authorization = new Mock<IAuthorizationContext>();
        authorization.Setup(a => a.GetAuthorizationInfo(It.IsAny<HttpContext>())).ReturnsAsync(_auth);
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.SetupGet(a => a.HttpContext).Returns(() => _controller.HttpContext);
        var external = new Mock<IExternalCatalogProvider>();
        external.SetupGet(p => p.Kind).Returns(ServerKind.JellyfinAccount);
        external.Setup(p => p.GetMediaSourceAsync(It.IsAny<RemoteServer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RemoteServer server, string nativeId, CancellationToken ct) => _peers[server.Id].Item.MediaSources[0]);
        if (flex)
        {
            foreach (var server in _plugin.Configuration.RemoteServers) server.Kind = ServerKind.JellyfinAccount;
            foreach (var source in _entry.GetSourcesSnapshot()) source.NativeId = Guid.NewGuid().ToString("N");
        }
        var continuity = new PlaybackContinuity(_events.Object, _handoffs);
        var provider = new FederationMediaSourceProvider(NullLogger<FederationMediaSourceProvider>.Instance,
            _manager, accessor.Object, authorization.Object, new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance),
            new ExternalCatalogRegistry([external.Object]), continuity: continuity);
        await continuity.StartAsync(default);
        try
        {
            async Task<MediaSourceInfo[]> Ask(string query)
            {
                var ctx = _controller.ControllerContext.HttpContext = new DefaultHttpContext();
                ctx.Request.QueryString = new QueryString(query);
                FederationPlaybackProfileFilter.Set(ctx, new MediaBrowser.Model.Dlna.DeviceProfile());
                return (await provider.GetMediaSources(_movie, default)).ToArray();
            }
            var first = await Ask("");
            Assert.Contains("serverId=origin", first[0].Path);
            Assert.Equal(2, first.Length);
            PlaybackContinuity.Publish(_controller.HttpContext, new MediaBrowser.Model.MediaInfo.PlaybackInfoResponse
                { PlaySessionId = "first", MediaSources = first });
            var session = new SessionInfo(_events.Object, NullLogger.Instance) { UserId = _user.Id, DeviceId = "web", Id = "play" };
            var play = new PlaybackProgressEventArgs { Session = session, Item = _movie, MediaSourceId = first[1].Id, PlaySessionId = "first" };
            _events.Raise(s => s.PlaybackStart += null, play);
            play.PlaybackPositionTicks = 100000000;
            _events.Raise(s => s.PlaybackProgress += null, play);

            var resume = await Ask("?StartTimeTicks=100000000");
            Assert.Contains("serverId=alternate", resume[0].Path);
            Assert.Equal(_movie.Id.ToString("N"), resume[0].Id);
            if (flex)
            {
                Assert.DoesNotContain(".invalid", resume[0].Path);
                Assert.Contains("/Plugins/Federation/Stream?", resume[0].Path);
                _plugin.Configuration.RemoteServers[0].Kind = ServerKind.Jellyfin;
                Assert.Contains("serverId=origin", (await Ask("?StartTimeTicks=100000000"))[0].Path);
            }
            var original = FederationMediaSourceProvider.BuildSourceId(_entry.GetSourcesSnapshot()[0]);
            var named = await Ask("?StartTimeTicks=100000000&MediaSourceId=" + original);
            Assert.Contains("serverId=origin", Assert.Single(named).Path);
            _plugin.Configuration.RemoteServers[1].Enabled = false;
            Assert.Contains("serverId=origin", Assert.Single(await Ask("?StartTimeTicks=100000000")).Path);
        }
        finally
        {
            ViewerCopyBinding.Shared.Forget(_user.Id, "web", _movie.Id);
            await continuity.StopAsync(default);
        }
    }

    [Theory]
    [InlineData("automatic", true)]
    [InlineData("tracks", true)]
    [InlineData("slow-primary", true)]
    [InlineData("rate", true)]
    [InlineData("disabled-conversion", false)]
    [InlineData("wrong-audio", false)]
    [InlineData("multiple-audio", false)]
    [InlineData("browser-origin", false)]
    [InlineData("nonzero", false)]
    [InlineData("subtitles", false)]
    [InlineData("disabled-open", false)]
    [InlineData("anonymous", false)]
    [InlineData("live", false)]
    [InlineData("conflicting", false)]
    [InlineData("disabled-policy", false)]
    [InlineData("denied-owner", false)]
    public async Task NativeAutomaticPostWithNoLegacyFlagSelectsOnlyAUsableOwner(string mode, bool early)
    {
        NativePlayback("play");
        var http = _controller.HttpContext;
        var request = http.Request;
        var profile = FederationPlaybackProfileFilter.Get(http)!;
        http.Items.Clear();
        request.Method = "POST";
        request.Headers.UserAgent = "Mozilla/5.0 (compatible; Moonfin/3.1.1)";
        _auth.Client = "Moonfin for Android TV";
        if (mode == "anonymous") _auth.DeviceId = "";
        if (mode == "browser-origin") request.Headers.Origin = "https://receiver.invalid";
        if (mode == "conflicting") request.QueryString = new QueryString("?EnableDirectStream=false");
        if (mode == "denied-owner") _peers["origin"].Status = HttpStatusCode.Forbidden;
        if (mode == "multiple-audio")
        {
            var file = _peers["origin"].Item.MediaSources![0];
            file.MediaStreams = file.MediaStreams.Append(new MediaBrowser.Model.Entities.MediaStream
                { Type = MediaBrowser.Model.Entities.MediaStreamType.Audio, Index = 5, Codec = "aac" }).ToArray();
        }
        _user.SetPermission(PermissionKind.EnableVideoPlaybackTranscoding, mode != "disabled-policy");
        var capped = mode is "rate" or "disabled-policy" or "disabled-conversion";
        _plugin.Configuration.UseFriendsTranscoders = true;
        _plugin.Configuration.LocalTranscodeRestriction = LocalTranscodeRestriction.AlwaysAllow;
        foreach (var peer in _peers.Values) peer.Converts = true;
        profile.TranscodingProfiles = [new MediaBrowser.Model.Dlna.TranscodingProfile
        {
            Type = MediaBrowser.Model.Dlna.DlnaProfileType.Video, Protocol = Jellyfin.Data.Enums.MediaStreamProtocol.hls,
            Context = MediaBrowser.Model.Dlna.EncodingContext.Streaming, Container = "ts", VideoCodec = "h264", AudioCodec = "aac"
        }];
        var mvc = new ActionContext(http, new Microsoft.AspNetCore.Routing.RouteData(),
            new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor { RouteValues = new Dictionary<string, string?> { ["controller"] = "MediaInfo" } });
        var dto = new
        {
            DeviceProfile = profile, EnableDirectPlay = true, EnableDirectStream = true,
            EnableTranscoding = mode != "disabled-conversion", AllowVideoStreamCopy = true, AllowAudioStreamCopy = true,
            AutoOpenLiveStream = mode != "disabled-open", MaxStreamingBitrate = capped ? 3_000_000 : 60_000_000,
            StartTimeTicks = mode == "nonzero" ? 20000000 : 0,
            LiveStreamId = mode == "live" ? "live" : null,
            AudioStreamIndex = mode switch { "tracks" or "multiple-audio" => 1, "wrong-audio" => 8, _ => (int?)null },
            SubtitleStreamIndex = mode == "subtitles" ? 3 : -1
        };
        new FederationPlaybackProfileFilter().OnActionExecuting(new Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext(
            mvc, [], new Dictionary<string, object?> { ["body"] = dto, ["itemId"] = _movie.Id }, _controller));
        _provider.AlternateWait = TimeSpan.FromMilliseconds(30);
        var slow = _peers[mode == "slow-primary" ? "origin" : "alternate"];
        slow.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var pending = _provider.GetMediaSources(_movie, default);
            await slow.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (early)
            {
                var only = Assert.Single(await pending.WaitAsync(TimeSpan.FromSeconds(2)));
                Assert.Equal(_movie.Id.ToString("N"), only.Id);
                Assert.Equal(!capped, only.SupportsDirectPlay);
                Assert.Equal(!capped, only.SupportsDirectStream);
                Assert.True(only.SupportsTranscoding);
                Assert.StartsWith(mode == "slow-primary" ? "https://alternate.invalid/" : "https://origin.invalid/", only.Path);
                await slow.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(2));
            }
            else
            {
                await Task.Delay(100);
                Assert.False(pending.IsCompleted);
                slow.Hold.SetResult();
                Assert.NotEmpty(await pending);
            }
        }
        finally
        {
            slow.Hold.TrySetResult();
            foreach (var peer in _peers.Keys) PeerTranscodeCapability.Record(peer, false);
        }
    }

    private void NativePlayback(string mode)
    {
        _auth.Client = mode switch
        {
            "browser" => "Jellyfin Web",
            "phone" or "mixed-scheme" => "Jellyfin Android",
            _ => "Jellyfin Android TV"
        };
        _controller.Request.Scheme = mode == "mixed-scheme" ? "http" : "https";
        _controller.Request.Host = new HostString("receiver.invalid");
        _plugin.Configuration.SmartSourceSelection = true;
        foreach (var server in _plugin.Configuration.RemoteServers)
        {
            server.WanCapMode = WanCapMode.Off;
            var source = _peers[server.Id].Item;
            var file = source.MediaSources![0];
            file.MediaStreams = source.MediaStreams;
            file.RunTimeTicks = source.RunTimeTicks;
            file.Container = "mp4";
            file.MediaStreams[0].Codec = mode == "codec" && server.Id == "origin" ? "hevc" : "h264";
            file.MediaStreams[1].Codec = "aac";
        }
        var mvc = new ActionContext(_controller.HttpContext, new Microsoft.AspNetCore.Routing.RouteData(),
            new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor { RouteValues = new Dictionary<string, string?> { ["controller"] = "MediaInfo" } });
        var dto = new
        {
            DeviceProfile = new MediaBrowser.Model.Dlna.DeviceProfile
            {
                MaxStreamingBitrate = mode == "devicecap" ? 8000000 : 60000000,
                DirectPlayProfiles = [new MediaBrowser.Model.Dlna.DirectPlayProfile
                { Type = MediaBrowser.Model.Dlna.DlnaProfileType.Video, Container = "mp4", VideoCodec = "h264", AudioCodec = "aac" }]
            },
            EnableDirectStream = mode != "no-stream",
            IsPlayback = mode != "versions",
            StartTimeTicks = mode == "resume" ? 60000000L : 0L,
            MaxStreamingBitrate = mode == "cap" ? 5000000 : 60000000,
            SubtitleStreamIndex = mode == "subtitle" ? (int?)2 : null
        };
        new FederationPlaybackProfileFilter().OnActionExecuting(new Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext(
            mvc, [], new Dictionary<string, object?> { ["body"] = dto }, _controller));
    }

    [Theory]
    [InlineData("web", true)]
    [InlineData("web-subtitles", false)]
    [InlineData("no-stream", false)]
    [InlineData("foreign-page", false)]
    [InlineData("codec", false)]
    [InlineData("cap", false)]
    [InlineData("resume", false)]
    [InlineData("versions", false)]
    public async Task BrowserShortcutRequiresACompatiblePrimaryAndAnUnambiguousStart(string mode, bool early)
    {
        NativePlayback(mode);
        _auth.Client = "Jellyfin Web";
        _controller.Request.Headers.Origin = mode == "foreign-page" ? "https://other.invalid" : "https://receiver.invalid";
        if (mode != "web-subtitles")
            foreach (var peer in _peers.Values)
                peer.Item.MediaSources![0].MediaStreams = peer.Item.MediaStreams!.Take(2).ToArray();
        _provider.AlternateWait = TimeSpan.FromMilliseconds(30);
        var slow = _peers["alternate"];
        slow.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var play = _provider.GetMediaSources(_movie, default);
            await slow.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (early)
            {
                var file = Assert.Single(await play.WaitAsync(TimeSpan.FromSeconds(2)));
                Assert.True(file.SupportsDirectPlay);
                Assert.True(file.SupportsDirectStream);
                Assert.StartsWith("https://origin.invalid/", file.Path);
                Assert.Equal(_movie.Id.ToString("N"), file.Id);
            }
            else
            {
                await Task.Delay(100);
                Assert.False(play.IsCompleted);
                slow.Hold.TrySetResult();
                Assert.Equal(2, (await play).Count());
            }
        }
        finally { slow.Hold.TrySetResult(); }
    }

    [Theory]
    [InlineData("AudioStreamIndex=1&SubtitleStreamIndex=-1", true)]
    [InlineData("AudioStreamIndex=7&SubtitleStreamIndex=-1", false)]
    [InlineData("AudioStreamIndex=1&SubtitleStreamIndex=2", false)]
    [InlineData("AudioStreamIndex=1&SubtitleStreamIndex=-1&EnableDirectPlay=false", false)]
    [InlineData("AudioStreamIndex=1&SubtitleStreamIndex=-1&StartTimeTicks=10000000", false)]
    public async Task WebDetailsOnlySkipsDuplicatesForTheSoleMatchingTrack(string query, bool eligible)
    {
        _controller.Request.QueryString = new QueryString("?" + query);
        NativePlayback("browser");
        foreach (var peer in _peers.Values)
            peer.Item.MediaSources![0].MediaStreams = peer.Item.MediaStreams!.Take(2).ToArray();
        _provider.AlternateWait = TimeSpan.FromMilliseconds(25);
        var slow = _peers["alternate"];
        slow.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var play = _provider.GetMediaSources(_movie, default);
            await slow.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (eligible)
            {
                var chosen = Assert.Single(await play.WaitAsync(TimeSpan.FromSeconds(2)));
                Assert.StartsWith("https://origin.invalid/", chosen.Path);
                Assert.True(chosen.SupportsDirectPlay);
            }
            else
            {
                Assert.NotEqual(1, FederationPlaybackProfileFilter.SingleAudioStart(_controller.HttpContext)?.Audio);
                slow.Hold.SetResult();
                Assert.Equal(2, (await play).Count());
            }
        }
        finally { slow.Hold.TrySetResult(); }
    }

    [Theory]
    [InlineData("aliases", true)]
    [InlineData("proxy", true)]
    [InlineData("cap", false)]
    [InlineData("codec", false)]
    [InlineData("container", false)]
    [InlineData("extra-track", false)]
    [InlineData("foreign", false)]
    [InlineData("audio", false)]
    [InlineData("unknown-client", false)]
    [InlineData("adaptive", false)]
    [InlineData("no-profile", false)]
    [InlineData("profile-rejects", false)]
    public async Task WebOriginalRequiresACompatibleSeekableFile(string mode, bool expected)
    {
        NativePlayback(mode);
        _auth.Client = mode == "unknown-client" ? "Jellyfin Webview" : "Jellyfin Web";
        _plugin.Configuration.EnableAdaptivePlayback = mode == "adaptive";
        if (mode == "foreign") _controller.Request.Headers.Origin = "https://other.invalid";
        if (mode == "no-profile") _controller.HttpContext.Items.Clear();
        if (mode == "profile-rejects")
            FederationPlaybackProfileFilter.Get(_controller.HttpContext)!.DirectPlayProfiles[0].VideoCodec = "av1";
        foreach (var server in _plugin.Configuration.RemoteServers)
        {
            if (mode == "proxy") server.StreamingMode = StreamingMode.Proxy;
            var file = _peers[server.Id].Item.MediaSources![0];
            file.Container = mode == "container" ? "mkv" : "mov,mp4,m4a,3gp,3g2,mj2";
            if (mode != "extra-track") file.MediaStreams = file.MediaStreams.Take(2).ToArray();
            if (mode == "audio") file.MediaStreams[1].Codec = "dts";
            if (mode == "codec") file.MediaStreams[0].Codec = "hevc";
        }
        var sources = (await _provider.GetMediaSources(_movie, default)).ToList();
        Assert.NotEmpty(sources);
        Assert.All(sources, s => Assert.Equal(expected, s.SupportsDirectPlay));
        if (mode == "proxy")
        {
            NativeClientPlaybackPath.Rewrite(_controller.Request, sources, _movie.Id);
            Assert.All(sources, s => Assert.StartsWith("https://receiver.invalid/Plugins/Federation/Stream?", s.Path));
        }
    }

    [Theory]
    [InlineData("cap", 5)]
    [InlineData("devicecap", 8)]
    [InlineData("play", 60)]
    public void EffectiveDeviceRateIncludesProfileAndRequest(string mode, int mbps)
    {
        NativePlayback(mode);
        Assert.Equal(mbps, FederationPlaybackProfileFilter.BitrateMbps(_controller.HttpContext));
    }

    [Theory]
    [InlineData("devicecap", "alternate")]
    [InlineData("play", "origin")]
    public async Task AutoPicksTheCompatibleOriginalForTheDeviceBudget(string mode, string expected)
    {
        NativePlayback(mode);
        _peers["alternate"].Item.MediaSources![0].Bitrate = 6_000_000;
        var sources = await _provider.GetMediaSources(_movie, default);
        var selected = Assert.Single(sources, source => source.Id == _movie.Id.ToString("N"));
        Assert.StartsWith($"https://{expected}.invalid/", selected.Path);
    }

    [Fact]
    public async Task ResumeCanStopWaitingOnlyAfterPlaybackOfThisExactFile()
    {
        var auth = new Mock<IAuthorizationContext>();
        auth.Setup(a => a.GetAuthorizationInfo(It.IsAny<HttpContext>())).ReturnsAsync(_auth);
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.SetupGet(a => a.HttpContext).Returns(() => _controller.HttpContext);
        var continuity = new PlaybackContinuity(_events.Object, _handoffs);
        await continuity.StartAsync(default);
        var provider = new FederationMediaSourceProvider(NullLogger<FederationMediaSourceProvider>.Instance,
            _manager, accessor.Object, auth.Object, new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance),
            continuity: continuity) { AlternateWait = TimeSpan.FromMilliseconds(30) };
        var slow = _peers["alternate"];
        slow.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            NativePlayback("play");
            var selected = Assert.Single(await provider.GetMediaSources(_movie, default));
            PlaybackContinuity.Publish(_controller.HttpContext, new MediaBrowser.Model.MediaInfo.PlaybackInfoResponse
                { PlaySessionId = "first", MediaSources = [selected] });
            var session = new SessionInfo(_events.Object, NullLogger.Instance) { UserId = _user.Id, DeviceId = "web", Id = "play" };
            var play = new PlaybackProgressEventArgs { Session = session, Item = _movie, MediaSourceId = selected.Id, PlaySessionId = "first" };
            _events.Raise(s => s.PlaybackStart += null, play);
            play.PlaybackPositionTicks = 60000000;
            _events.Raise(s => s.PlaybackProgress += null, play);
            _controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
            NativePlayback("resume");
            var resumed = Assert.Single(await provider.GetMediaSources(_movie, default).WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.StartsWith("https://origin.invalid/", resumed.Path);
        }
        finally { slow.Hold.TrySetResult(); await continuity.StopAsync(default); }
    }

    [Theory]
    [InlineData("play", true)]
    [InlineData("grant", true)]
    [InlineData("slow-primary", true)]
    [InlineData("phone", true)]
    [InlineData("late", true)]
    [InlineData("mixed-scheme", false)]
    [InlineData("codec", false)]
    [InlineData("cap", false)]
    [InlineData("devicecap", false)]
    [InlineData("resume", false)]
    [InlineData("browser", false)]
    [InlineData("versions", false)]
    [InlineData("subtitle", false)]
    [InlineData("mixed", true)]
    [InlineData("denied", false)]
    public async Task NativeStartOnlyStopsWaitingForOptionalCopiesAfterDirectPreflight(string mode, bool early)
    {
        NativePlayback(mode);
        if (early)
        {
            Assert.Equal(60000000, FederationPlaybackProfileFilter.StartBitrateLimit(_controller.HttpContext));
            Assert.Equal("origin", _manager.GetPlaybackSource(_entry)?.ServerId);
            Assert.NotNull(_entry.GetPrimarySource()?.RecoveryIdentity);
            var file = _peers["origin"].Item.MediaSources![0];
            var fit = DevicePlayFit.Evaluate(FederationPlaybackProfileFilter.Get(_controller.HttpContext), file.Container, file.MediaStreams, _user.AudioLanguagePreference);
            Assert.Equal(PlayFit.Direct, fit.Fit);
            Assert.True(fit.HasPreferredLanguage);
        }
        _provider.AlternateWait = TimeSpan.FromMilliseconds(35);
        if (mode == "mixed") _plugin.Configuration.RemoteServers[1].StreamingMode = StreamingMode.Proxy;
        if (mode == "denied") _peers["origin"].Status = HttpStatusCode.Forbidden;
        var slow = _peers[mode == "slow-primary" ? "origin" : "alternate"];
        slow.DelayGrant = mode == "grant";
        slow.IgnoreStop = mode == "late";
        slow.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var play = _provider.GetMediaSources(_movie, default);
            await slow.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (early)
            {
                var only = Assert.Single(await play.WaitAsync(TimeSpan.FromSeconds(3)));
                Assert.True(only.SupportsDirectPlay);
                Assert.StartsWith(mode == "slow-primary" ? "https://alternate.invalid/" : "https://origin.invalid/", only.Path);
                Assert.Equal(_movie.Id.ToString("N"), only.Id);
                if (mode == "phone")
                {
                    NativeClientPlaybackPath.Rewrite(_controller.Request, [only], _movie.Id);
                    Assert.Contains($"/Videos/{_movie.Id:N}/stream?Static=true", only.Path);
                }
                if (mode == "late") Assert.False(slow.Hold.Task.IsCompleted);
                else await slow.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(2));
            }
            else
            {
                await Task.Delay(110);
                Assert.False(play.IsCompleted);
                slow.Hold.SetResult();
                Assert.Contains(await play, p => p.Path.Contains("alternate", StringComparison.Ordinal));
            }
        }
        finally { slow.Hold.TrySetResult(); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ExactWarmSeekOnlyContactsThisDevicesBoundOwner(int index)
    {
        _plugin.Configuration.SmartSourceSelection = true;
        var src = _entry.GetSourcesSnapshot()[index];
        var other = _peers[index == 0 ? "alternate" : "origin"];
        ViewerCopyBinding.Shared.Bind(_user.Id, "web", _movie.Id, SourceCandidateFactory.Key(src), null);
        var inner = new Mock<IMediaSourceManager>();
        inner.Setup(m => m.GetPlaybackMediaSources(_movie, null!, false, false, It.IsAny<CancellationToken>()))
            .Returns(async () => (await _provider.GetMediaSources(_movie, default)).ToList());
        var manager = new FederationMediaSourceManager(inner.Object);
        _controller.Request.QueryString = new QueryString("?MediaSourceId=" + FederationMediaSourceProvider.BuildSourceId(src));
        Assert.Single(await _provider.GetMediaSources(_movie, default));
        _controller.Request.QueryString = QueryString.Empty;
        for (var i = 0; i < 5; i++)
        {
            var chosen = await manager.GetMediaSource(_movie, _movie.Id.ToString("N"), null!, false, default);
            Assert.StartsWith("https://" + src.ServerId + ".invalid/", chosen.Path);
        }
        Assert.Equal(0, other.Calls);
        Assert.False(other.GrantViewer.Task.IsCompleted);
        Assert.Equal(2, (await _provider.GetMediaSources(_movie, default)).Count());
    }

    private (FederationMediaSourceManager Manager, MediaSourceInfo File) BindVersion(int owner, int version)
    {
        NativePlayback("versions");
        foreach (var source in _entry.GetSourcesSnapshot())
        {
            var item = _peers[source.ServerId].Item;
            var first = item.MediaSources![0];
            first.Size = 200_000_000;
            first.ETag = "original";
            item.MediaSources = [first, new MediaSourceInfo
            {
                Id = Guid.NewGuid().ToString("N"), Container = first.Container, RunTimeTicks = first.RunTimeTicks,
                MediaStreams = first.MediaStreams, Bitrate = 6_000_000, Size = 100_000_000, ETag = "smaller"
            }];
            _entry.UpdateFromRemote(item, source.ServerId, item.Id, source.Priority);
            Assert.Null(source.RecoveryIdentity);
        }

        var selected = _entry.GetSourcesSnapshot()[owner];
        var file = _peers[selected.ServerId].Item.MediaSources![version];
        ViewerCopyBinding.Shared.Bind(_user.Id, "web", _movie.Id, SourceCandidateFactory.Key(selected), file.Id, file);
        _controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        var inner = new Mock<IMediaSourceManager>();
        inner.Setup(m => m.GetPlaybackMediaSources(_movie, _user, false, false, It.IsAny<CancellationToken>()))
            .Returns(async () => (await _provider.GetMediaSources(_movie, default)).ToList());
        return (new FederationMediaSourceManager(inner.Object), file);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    public async Task ExactVersionLookupSkipsTheSlowDuplicateEvenAfterMetadataExpires(int owner, int version)
    {
        var (manager, file) = BindVersion(owner, version);
        var source = _entry.GetSourcesSnapshot()[owner];
        var duplicate = _peers[owner == 0 ? "alternate" : "origin"];
        duplicate.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var auto = _movie.Id.ToString("N");
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (attempt == 2) RemoteServerClient.InvalidatePlaybackInfo(source.ServerId, [source.RemoteItemId]);
                var result = Assert.Single(await manager.GetSelectedSourcesAsync(_movie, _user, auto, false, default)
                    .WaitAsync(TimeSpan.FromSeconds(3)));
                Assert.Equal(auto, result.Id);
                Assert.StartsWith($"https://{source.ServerId}.invalid/", result.Path);
                Assert.Contains("&mediaSourceId=" + file.Id, result.Path);
                Assert.Equal(file.Size, result.Size);
                Assert.Equal(file.MediaStreams.Select(s => s.Index), result.MediaStreams.Select(s => s.Index));
                Assert.Null(FederationMediaSourceManager.RequestedSourceId(_movie.Id));
            }
            Assert.Equal(2, _peers[source.ServerId].Calls);
            Assert.False(duplicate.Waiting.Task.IsCompleted);
            Assert.False(duplicate.GrantViewer.Task.IsCompleted);
        }
        finally { duplicate.Hold.TrySetResult(); }

        // A general listing still includes all four playable originals.
        Assert.Equal(4, (await _provider.GetMediaSources(_movie, default)).Count());
    }

    [Theory]
    [InlineData("other device")]
    [InlineData("changed size")]
    [InlineData("changed tag")]
    [InlineData("new play during lookup")]
    [InlineData("explicit pick")]
    public async Task ExactVersionShortcutRequiresCurrentEvidenceAndAnAutoLookup(string change)
    {
        var (manager, file) = BindVersion(1, 1);
        var original = _entry.GetSourcesSnapshot()[0];
        var selector = _movie.Id.ToString("N");
        switch (change)
        {
            case "other device": _auth.DeviceId = "desktop"; break;
            case "changed size": file.Size++; break;
            case "changed tag": file.ETag = "replacement"; break;
            case "new play during lookup":
                _peers["alternate"].During = () =>
                {
                    var replacement = _peers["origin"].Item.MediaSources![0];
                    ViewerCopyBinding.Shared.Bind(_user.Id, "web", _movie.Id, SourceCandidateFactory.Key(original),
                        replacement.Id, replacement);
                };
                break;
            case "explicit pick":
                selector = FederationMediaSourceProvider.BuildSourceId(original, _peers["origin"].Item.MediaSources![1].Id);
                break;
        }
        var results = await manager.GetSelectedSourcesAsync(_movie, _user, selector, false, default);
        Assert.Equal(1, _peers["origin"].Calls);
        var pick = Assert.Single(results, s => s.Id == selector);
        if (change is "new play during lookup" or "explicit pick")
            Assert.StartsWith("https://origin.invalid/", pick.Path);
        if (change == "explicit pick")
            Assert.Contains("&mediaSourceId=" + _peers["origin"].Item.MediaSources![1].Id, pick.Path);
    }

    [Theory]
    [InlineData("size")]
    [InlineData("tag")]
    [InlineData("duration")]
    [InlineData("version")]
    [InlineData("edition")]
    [InlineData("ambiguous id")]
    [InlineData("owner denied")]
    [InlineData("revoked during lookup")]
    public async Task BoundVersionRangeRejectsChangesWithoutAskingAnAlternateOwner(string change)
    {
        var (manager, file) = BindVersion(1, 1);
        var owner = _peers["alternate"];
        var server = _plugin.Configuration.RemoteServers[1];
        _controller.Request.Headers.Range = "bytes=123456-";
        var guard = ViewerCopyBinding.Shared.GuardRange(_controller.HttpContext, _user.Id, "web", _movie.Id);
        Assert.NotNull(guard);
        switch (change)
        {
            case "size": file.Size++; break;
            case "tag": file.ETag = "replacement"; break;
            case "duration": file.RunTimeTicks += TimeSpan.TicksPerSecond; break;
            case "version": file.Id = Guid.NewGuid().ToString("N"); break;
            case "edition": file.Name = "Extended Cut"; break;
            case "ambiguous id": owner.Item.MediaSources![0].Id = file.Id!.ToUpperInvariant(); break;
            case "owner denied": owner.Status = HttpStatusCode.Forbidden; break;
            case "revoked during lookup":
                owner.During = () => server.FriendUserAccessRules.Add(new RemoteUserAccessRule
                    { RemoteUserId = _user.Id.ToString("N"), Mode = RemoteUserAccessMode.Blocked });
                break;
        }
        Assert.Empty(await manager.GetSelectedSourcesAsync(_movie, _user, _movie.Id.ToString("N"), false, default));
        Assert.Null(guard.Verified);
        Assert.Equal(1, owner.Calls);
        Assert.Equal(0, _peers["origin"].Calls);
        Assert.False(_peers["origin"].GrantViewer.Task.IsCompleted);
    }

    [Fact]
    public void LongDeviceIdsWithTheSamePrefixCannotShareAFileOrRange()
    {
        var binding = new ViewerCopyBinding();
        var prefix = new string('x', 128);
        var file = new MediaSourceInfo { Id = Guid.NewGuid().ToString("N"), Size = 50_000_000 };
        binding.Bind(_user.Id, prefix + "tv", _movie.Id, "owner", file.Id, file);
        Assert.Null(binding.Find(_user.Id, prefix + "phone", _movie.Id, out var choice));
        Assert.Null(choice);
        _controller.Request.Headers.Range = "bytes=123456-";
        Assert.Null(binding.GuardRange(_controller.HttpContext, _user.Id, prefix + "phone", _movie.Id));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task AndroidStreamAndRangeKeepTheNegotiatedOriginalWithoutWaitingAgain(bool smart, bool seek)
    {
        NativePlayback("phone");
        _plugin.Configuration.SmartSourceSelection = smart;
        _provider.AlternateWait = TimeSpan.FromMilliseconds(30);
        var other = _peers["alternate"];
        other.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var chosen = Assert.Single(await _provider.GetMediaSources(_movie, default));
            Assert.StartsWith("https://origin.invalid/", chosen.Path);
            await other.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var auth = new Mock<IAuthorizationContext>();
            auth.Setup(a => a.GetAuthorizationInfo(It.IsAny<HttpContext>())).ReturnsAsync(_auth);
            _library.Setup(l => l.GetItemById(_movie.Id)).Returns(_movie);
            var inner = new Mock<IMediaSourceManager>();
            inner.Setup(m => m.GetPlaybackMediaSources(_movie, _user, false, false, It.IsAny<CancellationToken>()))
                .Returns(async () => (await _provider.GetMediaSources(_movie, default)).ToList());
            var manager = new FederationMediaSourceManager(inner.Object);
            var filter = new FederationDirectStreamRedirectFilter(auth.Object, null!, _library.Object, manager,
                NullLogger<FederationDirectStreamRedirectFilter>.Instance);
            var http = new DefaultHttpContext();
            _controller.ControllerContext = new ControllerContext { HttpContext = http };
            http.Request.Scheme = "https";
            http.Request.Host = new HostString("receiver.invalid");
            http.Request.QueryString = new QueryString("?static=true&MediaSourceId=" + chosen.Id);
            if (seek) http.Request.Headers.Range = "bytes=15000000-";
            var mvc = new ActionContext(http, new Microsoft.AspNetCore.Routing.RouteData(),
                new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor
                { RouteValues = new Dictionary<string, string?> { ["controller"] = "Videos", ["action"] = "GetVideoStream" } });
            var action = new Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext(mvc, [],
                new Dictionary<string, object?> { ["static"] = true, ["itemId"] = _movie.Id, ["mediaSourceId"] = chosen.Id }, _controller);
            await filter.OnActionExecutionAsync(action, () => throw new InvalidOperationException()).WaitAsync(TimeSpan.FromSeconds(2));
            // A renewed item grant may differ. Compare the owner and file.
            var redirect = new Uri(Assert.IsType<RedirectResult>(action.Result).Url);
            Assert.Equal(new Uri(chosen.Path).GetLeftPart(UriPartial.Path), redirect.GetLeftPart(UriPartial.Path));
            Assert.Contains("token=", redirect.Query);
            Assert.Null(FederationMediaSourceManager.RequestedSourceId(_movie.Id));
        }
        finally { other.Hold.TrySetResult(); }
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("denied")]
    [InlineData("changed bytes")]
    public async Task AndroidNeverRedirectsOldOffsetToAnotherFile(string change)
    {
        NativePlayback("phone");
        _peers["origin"].Status = HttpStatusCode.Forbidden;
        var chosen = Assert.Single(await _provider.GetMediaSources(_movie, default));
        Assert.StartsWith("https://alternate.invalid/", chosen.Path);
        _peers["origin"].Status = HttpStatusCode.OK;
        var alternate = _peers["alternate"];
        RemoteServerClient.InvalidatePlaybackInfo("alternate", [alternate.Item.Id]);
        if (change == "disabled") _plugin.Configuration.RemoteServers[1].Enabled = false;
        if (change == "denied") alternate.Status = HttpStatusCode.Forbidden;
        if (change == "changed bytes") alternate.Item.MediaSources![0].Size = 1234567;
        var auth = new Mock<IAuthorizationContext>();
        auth.Setup(a => a.GetAuthorizationInfo(It.IsAny<HttpContext>())).ReturnsAsync(_auth);
        _library.Setup(l => l.GetItemById(_movie.Id)).Returns(_movie);
        var inner = new Mock<IMediaSourceManager>();
        inner.Setup(m => m.GetPlaybackMediaSources(_movie, _user, false, false, It.IsAny<CancellationToken>()))
            .Returns(async () => (await _provider.GetMediaSources(_movie, default)).ToList());
        var manager = new FederationMediaSourceManager(inner.Object);
        var filter = new FederationDirectStreamRedirectFilter(auth.Object, null!, _library.Object, manager,
            NullLogger<FederationDirectStreamRedirectFilter>.Instance);
        var http = new DefaultHttpContext();
        _controller.ControllerContext = new ControllerContext { HttpContext = http };
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("receiver.invalid");
        http.Request.QueryString = new QueryString("?static=true&MediaSourceId=" + chosen.Id);
        http.Request.Headers.Range = "bytes=15000000-";
        var mvc = new ActionContext(http, new Microsoft.AspNetCore.Routing.RouteData(),
            new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor
            { RouteValues = new Dictionary<string, string?> { ["controller"] = "Videos", ["action"] = "GetVideoStream" } });
        var action = new Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext(mvc, [],
            new Dictionary<string, object?> { ["static"] = true, ["itemId"] = _movie.Id, ["mediaSourceId"] = chosen.Id }, _controller);
        await filter.OnActionExecutionAsync(action, () => throw new InvalidOperationException()).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(503, Assert.IsType<StatusCodeResult>(action.Result).StatusCode);
        Assert.Equal("private, no-store", http.Response.Headers.CacheControl);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ExactSeekRefreshesExpiredMetadataWithoutWaitingOnAnotherOwner(int index)
    {
        NativePlayback("phone");
        var src = _entry.GetSourcesSnapshot()[index];
        _controller.Request.QueryString = new QueryString("?MediaSourceId=" + FederationMediaSourceProvider.BuildSourceId(src));
        Assert.Single(await _provider.GetMediaSources(_movie, default));
        ViewerCopyBinding.Shared.Bind(_user.Id, "web", _movie.Id, SourceCandidateFactory.Key(src), null);
        RemoteServerClient.InvalidatePlaybackInfo(src.ServerId, [src.RemoteItemId]);
        _controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        var selected = _peers[src.ServerId];
        var other = _peers[index == 0 ? "alternate" : "origin"];
        selected.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        other.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new Mock<IMediaSourceManager>();
        inner.Setup(m => m.GetPlaybackMediaSources(_movie, null!, false, false, It.IsAny<CancellationToken>()))
            .Returns(async () => (await _provider.GetMediaSources(_movie, default)).ToList());
        try
        {
            var manager = new FederationMediaSourceManager(inner.Object);
            var seek = manager.GetMediaSource(_movie, _movie.Id.ToString("N"), null!, false, default);
            await selected.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(2));
            selected.Hold.SetResult();
            var answer = await seek.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.StartsWith($"https://{src.ServerId}.invalid/", answer.Path);
            Assert.False(other.Waiting.Task.IsCompleted);
            Assert.False(other.GrantViewer.Task.IsCompleted);
        }
        finally { selected.Hold.TrySetResult(); other.Hold.TrySetResult(); }
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task SmartStartWithFailedPrimaryKeepsTheSurvivorOnAndroidRange(HttpStatusCode failure)
    {
        NativePlayback("phone");
        _peers["origin"].Status = failure;
        var chosen = Assert.Single(await _provider.GetMediaSources(_movie, default));
        Assert.StartsWith("https://alternate.invalid/", chosen.Path);
        Assert.Equal(_movie.Id.ToString("N"), chosen.Id);
        _peers["origin"].Status = HttpStatusCode.OK;
        _controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        _controller.Request.Headers.Range = "bytes=123456-";
        var inner = new Mock<IMediaSourceManager>();
        inner.Setup(m => m.GetPlaybackMediaSources(_movie, null!, false, false, It.IsAny<CancellationToken>()))
            .Returns(async () => (await _provider.GetMediaSources(_movie, default)).ToList());
        var next = await new FederationMediaSourceManager(inner.Object).GetMediaSource(_movie, chosen.Id, null!, false, default);
        Assert.StartsWith("https://alternate.invalid/", next.Path);
    }

    [Fact]
    public async Task WarmSeekWaitsForItsPendingGrantWithoutProbingAnotherOwner()
    {
        NativePlayback("phone");
        var src = _entry.GetSourcesSnapshot()[0];
        _controller.Request.QueryString = new QueryString("?MediaSourceId=" + FederationMediaSourceProvider.BuildSourceId(src));
        Assert.Single(await _provider.GetMediaSources(_movie, default));
        ViewerCopyBinding.Shared.Bind(_user.Id, "web", _movie.Id, SourceCandidateFactory.Key(src), null);
        RemoteServerClient.InvalidatePlaybackTokens("origin");
        _controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        var owner = _peers["origin"];
        owner.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.DelayGrant = true;
        var inner = new Mock<IMediaSourceManager>();
        inner.Setup(m => m.GetPlaybackMediaSources(_movie, null!, false, false, It.IsAny<CancellationToken>()))
            .Returns(async () => (await _provider.GetMediaSources(_movie, default)).ToList());
        var manager = new FederationMediaSourceManager(inner.Object);
        var play = manager.GetMediaSource(_movie, _movie.Id.ToString("N"), null!, false, default);
        try
        {
            await owner.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(play.IsCompleted);
        }
        finally { owner.Hold.TrySetResult(); }
        Assert.StartsWith("https://origin.invalid/", (await play).Path);
        Assert.Equal(0, _peers["alternate"].Calls);
    }

    private sealed class Peer(BaseItemDto item) : HttpMessageHandler
    {
        public TaskCompletionSource<string> GrantViewer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public BaseItemDto Item => item;
        public Action? During;
        public HttpStatusCode Status = HttpStatusCode.OK;
        public bool Converts;
        public bool DelayGrant;
        public bool IgnoreStop;
        public TaskCompletionSource? Hold;
        public readonly TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Hold != null && (request.Method == HttpMethod.Post) == DelayGrant)
            {
                Waiting.TrySetResult();
                try { await Hold.Task.WaitAsync(IgnoreStop ? CancellationToken.None : cancellationToken); }
                catch (OperationCanceledException) { Canceled.TrySetResult(); throw; }
            }
            return await Respond(request);
        }

        private Task<HttpResponseMessage> Respond(HttpRequestMessage request)
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/Plugins/Federation/PlaybackToken")
            {
                GrantViewer.TrySetResult(request.Headers.GetValues(RemoteServerClient.RemoteUserIdHeader).Single());
                return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(JsonSerializer.Serialize(
                    new { Token = FederationTokenAuth.GenerateToken(), RemoteTranscode = Converts })) });
            }
            if (request.Method != HttpMethod.Get) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            if (request.RequestUri!.AbsolutePath.StartsWith("/Plugins/Federation/Peer/PlaybackInfo/", StringComparison.Ordinal))
            {
                Calls++; During?.Invoke();
                return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(JsonSerializer.Serialize(new { item.MediaSources })) });
            }
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/Plugins/Federation/Peer/Items/" + item.Id.ToString("N"), request.RequestUri!.AbsolutePath);
            Calls++; During?.Invoke();
            var options = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
            options.Converters.Add(new JsonStringEnumConverter());
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(JsonSerializer.Serialize(item, options)) });
        }
    }
}
