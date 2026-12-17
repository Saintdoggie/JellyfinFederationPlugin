using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.CompilerServices;
using Jellyfin.Plugin.Federation.Api;
using MediaBrowser.Controller.Security;
using Microsoft.AspNetCore.Mvc;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using static Jellyfin.Plugin.Federation.Services.PlaybackCacheEpisodes;
using static Jellyfin.Plugin.Federation.Services.PlaybackCacheProtocol;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class PlaybackCacheNextTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly User _user = new("viewer", "test", "test") { Id = Guid.NewGuid() };
    private readonly RemoteServer _peer = new()
    {
        Id = Guid.NewGuid().ToString("N"), FederationId = Guid.NewGuid().ToString("N"), Url = "https://friend.example",
        StreamingMode = StreamingMode.Proxy, ApiKey = FederationTokenAuth.GenerateToken(),
        IssuedApiKey = FederationTokenAuth.GenerateToken(), WanCapMode = WanCapMode.Off
    };
    private readonly Guid _current = Guid.NewGuid(), _next = Guid.NewGuid(), _series = Guid.NewGuid(), _season = Guid.NewGuid();
    private string _grant = FederationTokenAuth.GenerateToken();
    private readonly string _revision = FederationTokenAuth.GenerateToken();
    private readonly string _prepared = FederationTokenAuth.GenerateToken(), _nextRevision = FederationTokenAuth.GenerateToken();
    private readonly Mock<ISessionManager> _sessions = new();
    private readonly SessionInfo _session;
    private readonly PlaybackProgressEventArgs _progress;
    private readonly Episode _now, _later;
    private readonly FederatedCacheEntry _nextEntry;
    private readonly FederationLibraryManager _manager;
    private readonly FederationStreamHandler _relay;
    private readonly PlaybackCache _cache;
    private readonly Clock _clock = new();
    private int _mints, _plays, _preparations, _uses;
    private bool _offer = true, _deny, _stall, _invalidReceipt, _changeRevision, _rejectOld;
    private Action? _onAnswer, _onLookup;
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private PlaybackCacheNextRequest? _ask;

    private sealed class Clock : TimeProvider
    {
        public long Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now;
    }

    private sealed class Transport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }

    public PlaybackCacheNextTests()
    {
        _plugin.Configuration.PlaybackCacheMiB = 4;
        _plugin.Configuration.PlaybackCacheNextEpisode = true;
        _plugin.Configuration.RemoteServers.Add(_peer);
        _user.AddDefaultPermissions();
        _user.SetPermission(PermissionKind.EnableMediaPlayback, true);
        var users = new Mock<IUserManager>();
        users.Setup(x => x.GetUserById(_user.Id)).Returns(_user);
        var catalog = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var library = new Mock<ILibraryManager>();
        var clients = new Mock<IRemoteServerClientFactory>();
        var issuer = new HttpClient(new Transport((req, ct) =>
        {
            _mints++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { token = _grant }) });
        })) { BaseAddress = new Uri(_peer.Url) };
        clients.Setup(c => c.GetClient(_peer)).Returns(new RemoteServerClient(_peer, NullLogger.Instance, issuer));
        var monitor = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, clients.Object);
        _manager = new FederationLibraryManager(library.Object, NullLogger<FederationLibraryManager>.Instance,
            clients.Object, catalog, monitor, Mock.Of<IMediaStreamRepository>());
        var access = new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance, catalog);
        var length = TimeSpan.FromMinutes(20).Ticks;
        FederatedCacheEntry Add(Guid id, string kind, string? parent, int? number)
        {
            var entry = catalog.UpsertRaw("TV", _peer.Id, id, new BaseItemDto { IndexNumber = number,
                ParentIndexNumber = 1, RunTimeTicks = length, Name = "Synthetic" }, 0, kind, parent);
            library.Setup(l => l.GetNewItemId(entry.FederationPath, It.IsAny<Type>())).Returns(Guid.NewGuid());
            return entry;
        }
        var series = Add(_series, "Series", null, null);
        var season = Add(_season, "Season", series.Key, 1);
        var now = Add(_current, "Episode", season.Key, 2);
        _nextEntry = Add(_next, "Episode", season.Key, 3);
        Episode Make(FederatedCacheEntry entry)
        {
            var item = new Episode { Id = _manager.ComputeItemId(entry), SeriesId = _manager.ComputeItemId(series),
                SeasonId = _manager.ComputeItemId(season), ParentIndexNumber = 1, IndexNumber = entry.Metadata.IndexNumber,
                RunTimeTicks = length, ProviderIds = new Dictionary<string, string> { ["FederationKey"] = entry.Key } };
            library.Setup(l => l.GetItemById<BaseItem>(item.Id, _user)).Returns(item);
            return item;
        }
        _now = Make(now);
        _later = Make(_nextEntry);
        library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Callback(() => _onLookup?.Invoke()).Returns((InternalItemsQuery q) =>
            new[] { _now, _later }.Where(e => e.IndexNumber == q.IndexNumber).Cast<BaseItem>().ToArray());
        _session = new SessionInfo(_sessions.Object, NullLogger.Instance)
        {
            Id = "device", UserId = _user.Id, DeviceId = "local", NowPlayingItem = new BaseItemDto { Id = _now.Id, RunTimeTicks = length },
            PlayState = new PlayerStateInfo { PositionTicks = length - TimeSpan.FromSeconds(16).Ticks, MediaSourceId = _now.Id.ToString("N") }
        };
        _sessions.Setup(s => s.Sessions).Returns(new[] { _session });
        _progress = new PlaybackProgressEventArgs { Session = _session, Item = _now, PlaySessionId = "one",
            MediaSourceId = _session.PlayState.MediaSourceId, PlaybackPositionTicks = _session.PlayState.PositionTicks };
        _cache = new PlaybackCache(_manager, access, monitor, users.Object, library.Object, _clock, _sessions.Object);
        _relay = new FederationStreamHandler(NullLogger<FederationStreamHandler>.Instance, _manager, access,
            clients.Object, new ExternalCatalogRegistry([]), monitor, playbackCache: _cache);
        FederationStreamHandler.HttpClientOverride = new HttpClient(new Transport(Serve));
    }

    private async Task<HttpResponseMessage> Serve(HttpRequestMessage req, CancellationToken ct)
    {
        Assert.Equal("friend.example", req.RequestUri!.Host);
        if (req.Method == HttpMethod.Post)
        {
            _preparations++;
            Assert.Equal(PlaybackCacheEpisodes.Path, req.RequestUri.PathAndQuery);
            Assert.Equal(_peer.ApiKey, req.Headers.GetValues(FederationTokenAuth.Header).Single());
            Assert.Equal(_user.Id.ToString("N"), req.Headers.GetValues(RemoteServerClient.RemoteUserIdHeader).Single());
            Assert.Equal(_grant, req.Headers.GetValues(CurrentHeader).Single());
            _ask = await req.Content!.ReadFromJsonAsync<PlaybackCacheNextRequest>(ct);
            Assert.NotNull(_ask);
            _started.TrySetResult();
            if (_stall) await Task.Delay(Timeout.Infinite, ct);
            _onAnswer?.Invoke();
            var answer = new HttpResponseMessage(HttpStatusCode.NoContent);
            answer.Headers.Add(GrantHeader, _prepared);
            answer.Headers.Add(RevisionHeader, _nextRevision);
            answer.Headers.Add(ProofHeader, _invalidReceipt ? _revision : Receipt(_peer.ApiKey, _ask, _user.Id, _nextRevision, _prepared));
            return answer;
        }
        _plays++;
        var current = req.RequestUri.AbsolutePath.EndsWith(_current.ToString("N"), StringComparison.Ordinal);
        var usingWarm = !current && PeerPlaybackGrants.TokenFromDirectPath(req.RequestUri.AbsoluteUri) == _prepared;
        if (usingWarm && _rejectOld) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        if (usingWarm)
        {
            Assert.Equal(_nextRevision, req.Headers.GetValues(UseHeader).Single());
            _uses++;
        }
        if (!current && _deny) return new HttpResponseMessage(HttpStatusCode.Forbidden);
        var result = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(new byte[100]) };
        result.Content.Headers.ContentType = new MediaTypeHeaderValue("video/x-matroska");
        result.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 99, 200);
        result.Headers.Add(RevisionHeader, current ? _revision : _changeRevision && usingWarm ? _revision : _nextRevision);
        if (_offer && current) result.Headers.Add(OfferHeader, Consent(_peer.ApiKey, _revision));
        return result;
    }

    private async Task<DefaultHttpContext> Play(Guid id, string? playSession = null)
    {
        var viewer = _user.Id.ToString("N");
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Headers.Range = "bytes=0-99";
        context.Request.QueryString = new QueryString("?sig=" + _manager.CreateProxySignature(_peer.Id, id, false, viewer, DateTimeOffset.UtcNow));
        context.Response.Body = new MemoryStream();
        if (playSession != null) context.Request.QueryString = context.Request.QueryString.Add("PlaySessionId", playSession);
        await _relay.HandleProxyAsync(_peer.Id, id.ToString("N"), context.Request, context.Response, default, requestingUserId: viewer);
        return context;
    }

    private Task Progress()
    {
        _sessions.Raise(s => s.PlaybackProgress += null, _progress);
        return _cache.Preparation;
    }

    public void Dispose()
    {
        _cache.Dispose();
        FederationStreamHandler.HttpClientOverride?.Dispose();
        FederationStreamHandler.HttpClientOverride = null;
        _plugin.Dispose();
    }

    [Fact]
    public async Task NearEndPreparesOnceAndOnlyRealNextPlaySpendsTheVerifiedGrant()
    {
        await Play(_current);
        await Progress();
        await Progress();
        Assert.Equal(1, _preparations);
        Assert.Equal(1, _plays);
        Assert.Equal(_current, _ask!.Current);
        Assert.Equal(_series, _ask.Series);
        Assert.Equal(_season, _ask.Season);
        Assert.Equal(_next, _ask.Next);
        Assert.Equal(206, (await Play(_next)).Response.StatusCode);
        Assert.Equal(1, _uses);
        Assert.Equal(2, _plays);
        Assert.Equal(1, _mints);
    }

    [Theory]
    [InlineData("noPlay")]
    [InlineData("disabled")]
    [InlineData("legacy")]
    [InlineData("early")]
    [InlineData("paused")]
    [InlineData("gone")]
    [InlineData("userless")]
    [InlineData("other")]
    [InlineData("source")]
    [InlineData("stale")]
    [InlineData("pair")]
    [InlineData("linked")]
    [InlineData("borrowed")]
    [InlineData("flex")]
    [InlineData("alsoFlex")]
    [InlineData("badRuntime")]
    [InlineData("latePressure")]
    [InlineData("uncertain")]
    [InlineData("ambiguous")]
    [InlineData("deniedNext")]
    [InlineData("expired")]
    public async Task NoSpeculationWhenEvidenceIsMissingOrChanged(string reason)
    {
        _offer = reason != "legacy";
        if (reason != "noPlay") await Play(_current);
        switch (reason)
        {
            case "disabled": _plugin.Configuration.PlaybackCacheNextEpisode = false; break;
            case "early": _session.PlayState.PositionTicks = 1; break;
            case "paused": _session.PlayState.IsPaused = true; break;
            case "gone": _sessions.Setup(s => s.Sessions).Returns(Array.Empty<SessionInfo>()); break;
            case "userless": _session.UserId = Guid.Empty; break;
            case "other": _session.UserId = Guid.NewGuid(); break;
            case "source": _session.PlayState.MediaSourceId = Guid.NewGuid().ToString("N"); break;
            case "stale": _session.NowPlayingItem = null; break;
            case "pair": _peer.IssuedApiKey = FederationTokenAuth.GenerateToken(); break;
            case "linked": _nextEntry.GetSourcesSnapshot()[0].LinkedRevision = _revision; break;
            case "borrowed": _peer.ViaLinkedServerId = "borrowed"; break;
            case "flex": _peer.Kind = ServerKind.JellyfinAccount; break;
            case "alsoFlex": _plugin.Configuration.RemoteServers.Add(new RemoteServer { Kind = ServerKind.JellyfinAccount, Url = _peer.Url }); break;
            case "badRuntime": _session.NowPlayingItem!.RunTimeTicks = TimeSpan.FromHours(3).Ticks; break;
            case "latePressure": _peer.MaxConcurrentStreams = 1; break;
            case "uncertain": _peer.WanCapMode = WanCapMode.Auto; break;
            case "ambiguous": _nextEntry.AddSource("another", Guid.NewGuid(), 0); break;
            case "deniedNext": _peer.FriendUserAccessRules.Add(new RemoteUserAccessRule { RemoteUserId = _user.Id.ToString("N"),
                Mode = RemoteUserAccessMode.AllLibraries, BlockedItemIds = [_next.ToString("N")] }); break;
            case "expired": _clock.Now = PlaybackCache.Lifetime.Ticks; break;
        }
        await Progress();
        Assert.Equal(0, _preparations);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("pause")]
    [InlineData("shutdown")]
    [InlineData("disable")]
    public async Task InFlightPreparationCancelsWithoutBlockingPlayback(string reason)
    {
        await Play(_current);
        _stall = true;
        var pending = Progress();
        await _started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(206, (await Play(_current).WaitAsync(TimeSpan.FromSeconds(1))).Response.StatusCode);
        switch (reason)
        {
            case "stop": _sessions.Raise(s => s.PlaybackStopped += null, new PlaybackStopEventArgs { Session = _session, PlaySessionId = "one", Item = _now }); break;
            case "pause": _session.PlayState.IsPaused = true; _ = Progress(); break;
            case "shutdown": _cache.Dispose(); break;
            case "disable": _plugin.Configuration.PlaybackCacheNextEpisode = false; _cache.Refresh(); break;
        }
        await pending.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1, _preparations);
        await Play(_next);
        Assert.Equal(0, _uses);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("tamper")]
    [InlineData("disable")]
    [InlineData("denied")]
    [InlineData("remoteDenied")]
    public async Task PreparedGrantIsNotAccessAndCanNeverSupplyStaleBytes(string reason)
    {
        await Play(_current);
        _invalidReceipt = reason == "tamper";
        await Progress();
        Assert.Equal(1, _preparations);
        switch (reason)
        {
            case "expired": _clock.Now = PlaybackCache.Lifetime.Ticks; break;
            case "disable": _plugin.Configuration.PlaybackCacheNextEpisode = false; _cache.Refresh(); break;
            case "denied": _user.SetPermission(PermissionKind.EnableMediaPlayback, false); break;
            case "remoteDenied": _deny = true; break;
        }
        var http = await Play(_next);
        Assert.Equal(reason == "remoteDenied" ? 1 : 0, _uses);
        if (reason is "denied" or "remoteDenied")
        {
            Assert.Equal(403, http.Response.StatusCode);
            Assert.Equal(0, http.Response.Body.Length);
        }
        else Assert.Equal(206, http.Response.StatusCode);
    }

    [Theory]
    [InlineData("changeOnUse")]
    [InlineData("ambiguousOnUse")]
    [InlineData("ambiguousDuringPost")]
    [InlineData("stoppedDuringPost")]
    [InlineData("revokedDuringPost")]
    [InlineData("staleBlock")]
    public async Task ObsoletePreparationFallsBackToNormalMintWithoutInterruptingPlayback(string reason)
    {
        await Play(_current);
        if (reason == "staleBlock")
        {
            _plugin.Configuration.PlaybackCacheNextEpisode = false;
            _cache.Refresh();
            _plugin.Configuration.PlaybackCacheNextEpisode = true;
        }
        _onAnswer = () =>
        {
            if (reason == "ambiguousDuringPost") _later.SeriesId = Guid.NewGuid();
            if (reason == "stoppedDuringPost") _session.NowPlayingItem = null;
            if (reason == "revokedDuringPost") _user.SetPermission(PermissionKind.EnableMediaPlayback, false);
        };
        await Progress();
        Assert.Equal(reason == "staleBlock" ? 0 : 1, _preparations);
        _user.SetPermission(PermissionKind.EnableMediaPlayback, true);
        _later.SeriesId = _now.SeriesId;
        if (reason == "ambiguousOnUse") _nextEntry.AddSource("another", Guid.NewGuid(), 1);
        _changeRevision = reason == "changeOnUse";
        var result = await Play(_next);
        Assert.Equal(206, result.Response.StatusCode);
        Assert.Equal(100, result.Response.Body.Length);
        Assert.Equal(_changeRevision ? 1 : 0, _uses);
        Assert.Equal(2, _mints);
    }

    [Fact]
    public async Task PairedRelaysExchangeOnePreparationAndReauthorizeTheRealNextPlay()
    {
        // Only Jellyfin's stores, native original, and HTTP transport are synthetic.
        using var tokens = new FederationPlaybackTokenService(null);
        using var limits = new FriendDataLimits(null, () => null);
        var ownerPeer = new RemoteServer { Id = "viewer", FederationId = Guid.NewGuid().ToString("N"),
            ApiKey = _peer.IssuedApiKey, IssuedApiKey = _peer.ApiKey, ShareAllLibraries = true };
        _plugin.Configuration.RemoteServers.Add(ownerPeer);
        _plugin.Configuration.InternalServerUrl = "http://127.0.0.1:8096";
        _grant = tokens.Issue(_current.ToString("N"), ownerPeer.FederationId, FederationTokenPurpose.Playback, _user.Id.ToString("N"));
        Episode Native(Guid id, int number) => new() { Id = id, SeriesId = _series, SeasonId = _season,
            ParentIndexNumber = 1, IndexNumber = number, Path = $"/synthetic/{number}.mkv" };
        var originals = new[] { Native(_current, 2), Native(_next, 3) };
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => originals.SingleOrDefault(x => x.Id == id));
        library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery q) =>
            originals.Where(x => x.IndexNumber == q.IndexNumber).Cast<BaseItem>().ToArray());
        var auth = new Mock<IAuthenticationManager>();
        auth.Setup(a => a.GetApiKeys()).ReturnsAsync(new[] { new AuthenticationInfo
            { AppName = FederationFriendService.InternalRelayKeyName, AccessToken = "synthetic" } });
        var friends = new FederationFriendService(NullLogger<FederationFriendService>.Instance, auth.Object, null!, _manager, null!, null!);
        var nativeReads = 0;
        var statuses = new List<int>();
        async Task<HttpResponseMessage> Route(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.IsLoopback)
            {
                nativeReads++;
                var original = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(new byte[100]) };
                original.Content.Headers.ContentType = new MediaTypeHeaderValue("video/x-matroska");
                original.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 99, 200);
                return original;
            }
            var c = (FederationController)RuntimeHelpers.GetUninitializedObject(typeof(FederationController));
            c.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
            void Set(string name, object value) => typeof(FederationController).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(c, value);
            Set("_friends", friends);
            Set("_libraryManager", library.Object);
            Set("_peerAccess", new FederationPeerAccessService(library.Object));
            Set("_limits", limits);
            Set("_playbackTokens", tokens);
            Set("_federationManager", _manager);
            Set("_streamHandler", _relay);
            Set("_logger", NullLogger<FederationController>.Instance);
            c.Request.Method = request.Method.Method;
            c.HttpContext.RequestAborted = ct;
            foreach (var field in request.Headers) c.Request.Headers[field.Key] = field.Value.ToArray();
            using var body = new MemoryStream();
            c.Response.Body = body;
            IActionResult result;
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal(PlaybackCacheEpisodes.Path, request.RequestUri.PathAndQuery);
                result = c.PreparePlaybackCacheNext(await request.Content!.ReadFromJsonAsync<PlaybackCacheNextRequest>(ct));
            }
            else
            {
                var id = request.RequestUri.Segments.Last();
                if (id == _next.ToString("N")) Assert.True(request.Headers.Contains(UseHeader));
                result = await c.DirectStream(id, PeerPlaybackGrants.TokenFromDirectPath(request.RequestUri.AbsoluteUri)!, ct);
            }
            var status = (result as StatusCodeResult)?.StatusCode ?? c.Response.StatusCode;
            statuses.Add(status);
            var message = new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent(body.ToArray()) };
            foreach (var field in c.Response.Headers)
                if (!message.Headers.TryAddWithoutValidation(field.Key, field.Value.ToString()))
                    message.Content.Headers.TryAddWithoutValidation(field.Key, field.Value.ToString());
            return message;
        }

        FederationFriendService.ResetRelayKeyCheckForTests();
        FederationStreamHandler.HttpClientOverride!.Dispose();
        FederationStreamHandler.HttpClientOverride = new HttpClient(new Transport(Route));
        try
        {
            var first = await Play(_current);
            Assert.Equal(206, first.Response.StatusCode);
            Assert.False(first.Response.Headers.ContainsKey(OfferHeader));
            await Progress();
            Assert.Equal(new[] { 206, 204 }, statuses);
            Assert.Equal(1, nativeReads);
            Assert.Equal(100, limits.UsedThisMonth(ownerPeer.FederationId));
            Assert.Equal(1, limits.ActiveStreams(ownerPeer.FederationId));
            var next = await Play(_next);
            Assert.Equal(206, next.Response.StatusCode);
            Assert.Equal(new[] { 206, 204, 206 }, statuses);
            Assert.False(next.Response.Headers.ContainsKey(GrantHeader));
            Assert.Equal(2, nativeReads);
            Assert.Equal(200, limits.UsedThisMonth(ownerPeer.FederationId));
            Assert.Equal(1, _mints);
        }
        finally { FederationFriendService.ResetRelayKeyCheckForTests(); }
    }

    [Theory]
    [InlineData("syntheticViewer")]
    [InlineData("twoDevices")]
    [InlineData("otherCopy")]
    [InlineData("converted")]
    [InlineData("directRoute")]
    [InlineData("externalId")]
    [InlineData("differentSession")]
    public async Task ProgressMustDescribeThisLocalOriginalProxyPlay(string reason)
    {
        await Play(_current, reason == "differentSession" ? "another" : "one");
        try
        {
            switch (reason)
            {
                case "syntheticViewer": _session.DeviceId = FederationRemoteViewerService.DeviceIdPrefix + "remote"; break;
                case "twoDevices":
                    var other = new SessionInfo(_sessions.Object, NullLogger.Instance) { UserId = _user.Id, Id = "other", NowPlayingItem = _session.NowPlayingItem };
                    _sessions.Setup(s => s.Sessions).Returns(new[] { _session, other });
                    break;
                case "otherCopy": ViewerCopyBinding.Shared.Bind(_user.Id, _session.DeviceId, _now.Id, "another-copy", null); break;
                case "converted": _session.PlayState.PlayMethod = PlayMethod.Transcode; break;
                case "directRoute": FederationPlaybackRoutes.Record(_progress.PlaySessionId, FederatedRoute.Direct); break;
                case "externalId": _nextEntry.SetNativeId(_peer.Id, _next, "external"); break;
            }
            await Progress();
            Assert.Equal(0, _preparations);
        }
        finally
        {
            ViewerCopyBinding.Shared.Forget(_user.Id, _session.DeviceId, _now.Id);
            FederationPlaybackRoutes.Forget(_progress.PlaySessionId);
            FederationPlaybackRoutes.Forget("another");
        }
    }

    [Fact]
    public async Task LocalRevocationDuringEpisodeLookupPreventsThePostItself()
    {
        await Play(_current);
        _onLookup = () => _user.SetPermission(PermissionKind.EnableMediaPlayback, false);
        await Progress();
        Assert.Equal(0, _preparations);
    }

    [Fact]
    public async Task RejectedPreparationDoesNotRetryAnIdenticalOldOrdinaryGrant()
    {
        await Play(_current);
        await Progress();
        using var issuer = new HttpClient(new Transport((req, ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { token = _prepared, remoteTranscode = true })
        }))) { BaseAddress = new Uri(_peer.Url) };
        var client = new RemoteServerClient(_peer, NullLogger.Instance, issuer);
        var old = await client.GetItemGrantAsync(_next.ToString("N"), default, _user.Id.ToString("N"));
        Assert.Equal(_prepared, old.Token);
        _rejectOld = true;
        var play = await Play(_next);
        Assert.Equal(206, play.Response.StatusCode);
        Assert.Equal(100, play.Response.Body.Length);
        Assert.Equal(2, _mints);
    }

    [Fact]
    public async Task RealPlaybackPressureCancelsTheBackgroundPost()
    {
        await Play(_current);
        _stall = true;
        var pending = Progress();
        await _started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var viewer = _user.Id.ToString("N");
        var http = new DefaultHttpContext();
        http.Request.Method = "GET";
        http.Request.Headers.Range = "bytes=0-99";
        http.Request.QueryString = new QueryString("?sig=" + _manager.CreateProxySignature(_peer.Id, _current, false, viewer, DateTimeOffset.UtcNow));
        using var scope = _cache.Open(_peer.Id, _current, _user.Id, http.Request, default);
        var url = $"{_peer.Url}/Plugins/Federation/DirectStream/{_current:N}?token={_grant}";
        using var one = new HttpRequestMessage(HttpMethod.Get, url);
        using var two = new HttpRequestMessage(HttpMethod.Get, url);
        await using var first = scope!.Begin(one);
        await using var second = scope.Begin(two);
        Assert.NotNull(first);
        Assert.NotNull(second);
        await pending.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(1, _preparations);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AViewerSpecificLinkedGrantOverridesStaleNativeCatalogEvidence(bool afterPost)
    {
        await Play(_current);
        if (afterPost) await Progress();
        using var issuer = new HttpClient(new Transport((req, ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { token = FederationTokenAuth.GenerateToken(), linkedOriginal = true, linkedRevision = _revision })
        }))) { BaseAddress = new Uri(_peer.Url) };
        var client = new RemoteServerClient(_peer, NullLogger.Instance, issuer);
        var scope = await client.GetItemGrantAsync(_next.ToString("N"), default, _user.Id.ToString("N"));
        Assert.True(scope.Linked);
        if (!afterPost) await Progress();
        Assert.Equal(afterPost ? 1 : 0, _preparations);
        var play = await Play(_next);
        Assert.Equal(0, _uses);
        Assert.Equal(403, play.Response.StatusCode);
        Assert.Equal(0, play.Response.Body.Length);
    }
}
