using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Microsoft.Extensions.DependencyInjection;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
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
public sealed class PeerPlaybackGrantsTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly RemoteServer _owner = new()
    {
        Id = Guid.NewGuid().ToString("N"), Url = "https://original.invalid", ApiKey = "first",
        Enabled = true, StreamingMode = StreamingMode.Direct
    };
    private readonly User _user = new("viewer", "test", "test") { Id = Guid.NewGuid() };
    private readonly Movie _movie = new() { Id = Guid.NewGuid() };
    private readonly DefaultHttpContext _http = new();
    private readonly Peer _peer = new();
    private readonly Mock<IRemoteServerClientFactory> _factory = new();
    private readonly HttpClient _client;
    private readonly FederationMediaSourceProvider _provider;
    private readonly FederationRemoteTranscodeFilter _filter;
    private readonly List<Uri> _requests = new();
    private readonly FederationBandwidthAllocator _bandwidth = new();

    public PeerPlaybackGrantsTests()
    {
        _plugin.Configuration.RemoteServers.Add(_owner);
        _plugin.Configuration.UseFriendsTranscoders = true;
        _user.AddDefaultPermissions();
        var auth = new Mock<IAuthorizationContext>();
        auth.Setup(a => a.GetAuthorizationInfo(_http)).ReturnsAsync(new AuthorizationInfo { User = _user, IsAuthenticated = true, DeviceId = "web" });
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(_movie.Id)).Returns(_movie);
        library.Setup(l => l.GetItemById<BaseItem>(_movie.Id, _user)).Returns(_movie);
        _client = new HttpClient(_peer) { BaseAddress = new Uri(_owner.Url) };
        _factory.Setup(c => c.GetClient(_owner.Id)).Returns(new RemoteServerClient(_owner, NullLogger.Instance, _client));
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var item = PlaybackRecoveryTests.Movie(Guid.NewGuid());
        item.Type = Jellyfin.Data.Enums.BaseItemKind.Movie;
        _peer.Metadata = JsonSerializer.Serialize(new { item.MediaSources });
        var entry = cache.UpsertByProviderId("Movies", "Imdb", "tt0123456", item, _owner.Id, item.Id, 1, "Movie");
        _movie.ProviderIds = new Dictionary<string, string> { ["FederationKey"] = entry.Key };
        var manager = new FederationLibraryManager(library.Object, NullLogger<FederationLibraryManager>.Instance,
            _factory.Object, cache, new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, _factory.Object), null!);
        var access = new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance);
        _provider = new FederationMediaSourceProvider(NullLogger<FederationMediaSourceProvider>.Instance, manager,
            Mock.Of<IHttpContextAccessor>(a => a.HttpContext == _http), auth.Object, access);
        _filter = new FederationRemoteTranscodeFilter(auth.Object, Mock.Of<IUserManager>(), library.Object,
            Mock.Of<IMediaSourceManager>(), manager, access, new RemoteTranscodeHandoffs(), NullLogger<FederationRemoteTranscodeFilter>.Instance,
            bandwidth: _bandwidth);
        _filter.Send = (request, _) =>
        {
            _requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("#EXTM3U\n") });
        };
    }

    [Theory]
    [InlineData("conversion", false)]
    [InlineData("copy", true)]
    [InlineData("subtitle", false)]
    public async Task LocalDenialStopsCachedHandoffAndNewSourceGrants(string route, bool disabled)
    {
        _peer.Converts = route == "conversion";
        var offered = Assert.Single(await _provider.GetMediaSources(_movie, default));
        if (disabled) _user.SetPermission(PermissionKind.IsDisabled, true);
        else _user.SetPermission(PermissionKind.EnableMediaPlayback, false);
        Assert.Empty(await _provider.GetMediaSources(_movie, default));
        var action = await Play(route, offered.Id);
        Assert.Empty(_requests);
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(action.Result).StatusCode);
        Assert.Equal("private, no-store", _http.Response.Headers.CacheControl.ToString());
    }

    [Theory]
    [InlineData("conversion")]
    [InlineData("copy")]
    [InlineData("subtitle")]
    public async Task PendingHandoffStopsIfLocalPermissionIsWithdrawn(string route)
    {
        _peer.Converts = route == "conversion";
        var offered = Assert.Single(await _provider.GetMediaSources(_movie, default));
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _filter.Send = (_, _) => pending.Task;
        var action = Play(route, offered.Id);
        Assert.False(action.IsCompleted);
        _user.SetPermission(PermissionKind.EnableMediaPlayback, false);
        pending.SetResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("#EXTM3U\n") });
        Assert.Equal(403, Assert.IsType<StatusCodeResult>((await action).Result).StatusCode);
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("disabled")]
    [InlineData("allowed")]
    public async Task LateProviderChecksTheCurrentLocalAccountBeforePublishing(string scenario)
    {
        var users = new Mock<IUserManager>();
        using var services = new ServiceCollection().AddSingleton(users.Object).BuildServiceProvider();
        _http.RequestServices = services;
        _peer.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var negotiation = _provider.GetMediaSources(_movie, default);
        await _peer.Requested.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var fresh = new User("viewer", "auth", "reset") { Id = _user.Id };
        fresh.AddDefaultPermissions();
        fresh.SetPermission(PermissionKind.IsDisabled, scenario == "disabled");
        users.Setup(m => m.GetUserById(_user.Id)).Returns(scenario == "removed" ? null : fresh);
        _peer.Pending.SetResult();
        var sources = await negotiation;
        users.Verify(m => m.GetUserById(_user.Id), Times.Once);
        if (scenario == "allowed") Assert.Single(sources);
        else
        {
            Assert.Empty(sources);
            Assert.Null(PeerPlaybackGrants.Find(_user.Id, _movie.Id, null));
            Assert.Null(PeerPlaybackGrants.FindDirect(_user.Id, _movie.Id, null));
        }
    }

    [Theory]
    [InlineData("conversion", "unchanged")]
    [InlineData("conversion", "url")]
    [InlineData("conversion", "key")]
    [InlineData("copy", "unchanged")]
    [InlineData("copy", "url")]
    [InlineData("subtitle", "unchanged")]
    [InlineData("subtitle", "key")]
    public async Task HandoffOnlySendsTheTokenToItsIssuingPairing(string route, string change)
    {
        _peer.Converts = route == "conversion";
        var offered = Assert.Single(await _provider.GetMediaSources(_movie, default));
        Assert.Equal("original-token", PeerPlaybackGrants.TokenFromDirectPath(offered.Path));
        if (change == "url") ReplaceOwner();
        if (change == "key") _owner.ApiKey = "rotated";

        var context = await Play(route, offered.Id);
        if (change == "unchanged")
        {
            Assert.StartsWith(_owner.Url + "/Plugins/Federation/Peer/Play/original-token/", Assert.Single(_requests).AbsoluteUri);
            Assert.IsType<FileContentResult>(context.Result);
        }
        else
        {
            Assert.Empty(_requests);
            Assert.Null(PeerPlaybackGrants.Find(_user.Id, _movie.Id, offered.Id));
            Assert.Null(PeerPlaybackGrants.FindDirect(_user.Id, _movie.Id, offered.Id));
            Assert.False(SoundHelpService.FriendConverts(_user.Id, _movie.Id, offered.Id));
        }
    }

    [Theory]
    [InlineData("conversion", true)]
    [InlineData("copy", false)]
    public async Task PendingHandoffCannotRetryOrReturnAPlaylistAfterKeyRotation(string route, bool failure)
    {
        _peer.Converts = route == "conversion";
        var offered = Assert.Single(await _provider.GetMediaSources(_movie, default));
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _filter.Send = (request, _) =>
        {
            _requests.Add(request.RequestUri!);
            return pending.Task;
        };
        var request = Play(route, offered.Id);
        Assert.Single(_requests);
        _owner.ApiKey = "rotated";
        if (failure) pending.SetException(new HttpRequestException());
        else pending.SetResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("#EXTM3U\n") });
        var response = await request;
        Assert.Single(_requests);
        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsType<StatusCodeResult>(response.Result).StatusCode);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(10)]
    public async Task UpgradeMasterUsesOnlySpareBandwidthAndNeverForwardsTheTrialHint(int occupied)
    {
        _owner.WanCapMode = WanCapMode.Manual;
        _owner.WanMaxBitrateMbps = 10;
        _plugin.Configuration.EnableAdaptivePlayback = true;
        _plugin.Configuration.UseSingleUpgrade = true;
        _peer.Converts = true;
        var offered = Assert.Single(await _provider.GetMediaSources(_movie, default));
        _bandwidth.Allocate(_owner.Id, "live", occupied, 10, "another-viewer");
        var action = await Play("conversion", offered.Id, "&PlaySessionId=trial&VideoBitrate=10000000&AudioBitrate=200000"
            + "&AllowVideoStreamCopy=false&federationPrepared=1&federationTrial=1&federationOwnerOnly=1");
        if (occupied == 10)
        {
            Assert.Equal(429, Assert.IsType<ObjectResult>(action.Result).StatusCode);
            Assert.Empty(_requests);
        }
        else
        {
            Assert.IsType<FileContentResult>(action.Result);
            var uri = Assert.Single(_requests);
            Assert.DoesNotContain("federationTrial", uri.Query);
            Assert.DoesNotContain("federationOwnerOnly", uri.Query);
            Assert.Contains("VideoBitrate=2650000", uri.Query);
            Assert.Equal(10, _bandwidth.ReservedMbps(_owner.Id));
        }
        _bandwidth.Release(_owner.Id, "trial");
        Assert.Equal(occupied, _bandwidth.ReservedMbps(_owner.Id));
    }

    [Fact]
    public async Task FailedUpgradeMasterReturnsOnlyItsOwnSpareShare()
    {
        _owner.WanCapMode = WanCapMode.Manual;
        _owner.WanMaxBitrateMbps = 10;
        _plugin.Configuration.EnableAdaptivePlayback = true;
        _plugin.Configuration.UseSingleUpgrade = true;
        _peer.Converts = true;
        var offered = Assert.Single(await _provider.GetMediaSources(_movie, default));
        _bandwidth.Allocate(_owner.Id, "live", 7, 10, "another-viewer");
        var during = 0;
        _filter.Send = (_, _) =>
        {
            during = _bandwidth.ReservedMbps(_owner.Id);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
        };
        var result = await Play("conversion", offered.Id, "&PlaySessionId=trial&VideoBitrate=10000000&AudioBitrate=200000"
            + "&AllowVideoStreamCopy=false&federationPrepared=1&federationTrial=1&federationOwnerOnly=1");
        Assert.Equal(10, during);
        Assert.Equal(502, Assert.IsType<StatusCodeResult>(result.Result).StatusCode);
        Assert.Equal(7, _bandwidth.ReservedMbps(_owner.Id));
    }

    private async Task<ActionExecutingContext> Play(string route, string sourceId, string extra = "")
    {
        _http.Request.Method = "GET";
        _http.Request.Path = route == "subtitle" ? $"/Videos/{_movie.Id:N}/{sourceId}/Subtitles/3/Stream.vtt" : $"/Videos/{_movie.Id:N}/master.m3u8";
        _http.Request.QueryString = new QueryString($"?MediaSourceId={sourceId}&TranscodeReasons=ContainerNotSupported" + extra);
        var descriptor = new ActionDescriptor { RouteValues = new Dictionary<string, string?> { ["controller"] = "Videos" } };
        var context = new ActionExecutingContext(new ActionContext(_http, new RouteData(), descriptor), [], new Dictionary<string, object?>(), this);
        await _filter.OnActionExecutionAsync(context, () => Task.FromResult(new ActionExecutedContext(context, [], this)));
        return context;
    }

    [Fact]
    public void LateRecordingCannotOverwriteNewPairingGrants()
    {
        var original = PeerPlaybackGrants.Issuer.Capture(_owner);
        var item = Guid.NewGuid();
        var source = _movie.Id.ToString("N");
        _owner.IssuedApiKey = "rotated";
        var current = PeerPlaybackGrants.Issuer.Capture(_owner);
        PeerPlaybackGrants.Record(_user.Id, _movie.Id, source, current, item, "new");
        PeerPlaybackGrants.RecordDirect(_user.Id, _movie.Id, source, current, item, "new");
        PeerPlaybackGrants.Record(_user.Id, _movie.Id, source, original, item, "old");
        PeerPlaybackGrants.RecordDirect(_user.Id, _movie.Id, source, original, item, "old");
        Assert.Equal("new", PeerPlaybackGrants.Find(_user.Id, _movie.Id, source)?.Token);
        Assert.Equal("new", PeerPlaybackGrants.FindDirect(_user.Id, _movie.Id, source)?.Token);
    }

    [Fact]
    public async Task NegotiationCannotRelabelADetachedClientsTokenAfterRowReuse()
    {
        // The factory still returns the original client, whose own row has not changed.
        ReplaceOwner();
        Assert.Empty(await _provider.GetMediaSources(_movie, default));
        Assert.Null(PeerPlaybackGrants.Find(_user.Id, _movie.Id, null));
        Assert.Null(PeerPlaybackGrants.FindDirect(_user.Id, _movie.Id, null));
    }

    [Fact]
    public async Task PendingTokenCannotPublishAfterRowReuse()
    {
        _peer.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var negotiation = _provider.GetMediaSources(_movie, default);
        await _peer.Requested.Task.WaitAsync(TimeSpan.FromSeconds(3));
        ReplaceOwner();
        _peer.Pending.SetResult();
        Assert.Empty(await negotiation);
        Assert.Null(PeerPlaybackGrants.Find(_user.Id, _movie.Id, null));
        Assert.Null(PeerPlaybackGrants.FindDirect(_user.Id, _movie.Id, null));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BorrowedRenegotiationRemintsAfterLenderRotationOrSwitch(bool switchLender)
    {
        var lender = new RemoteServer { Url = "https://lender.invalid", Linked = true,
            ApiKey = "out", IssuedApiKey = "in", LinkKey = "link", IssuedLinkKey = "issued" };
        _plugin.Configuration.RemoteServers.Add(lender);
        _owner.ViaLinkedServerId = lender.Id;
        // Like the real factory, mint a fresh wrapper per negotiation.
        _factory.Setup(c => c.GetClient(_owner.Id)).Returns(() => new RemoteServerClient(_owner, NullLogger.Instance, _client));
        var offered = Assert.Single(await _provider.GetMediaSources(_movie, default));
        Assert.Equal("original-token", PeerPlaybackGrants.FindDirect(_user.Id, _movie.Id, offered.Id)?.Token);
        if (switchLender)
        {
            var other = new RemoteServer { Url = "https://other.invalid", Linked = true,
                ApiKey = "out", IssuedApiKey = "in", LinkKey = "link", IssuedLinkKey = "issued" };
            _plugin.Configuration.RemoteServers.Add(other);
            _owner.ViaLinkedServerId = other.Id;
        }
        else lender.LinkKey = "rotated";
        Assert.Null(PeerPlaybackGrants.FindDirect(_user.Id, _movie.Id, offered.Id));
        _peer.Token = "replacement-token";
        var fresh = Assert.Single(await _provider.GetMediaSources(_movie, default));
        Assert.Equal(_peer.Token, PeerPlaybackGrants.TokenFromDirectPath(fresh.Path));
        Assert.Equal(_peer.Token, PeerPlaybackGrants.FindDirect(_user.Id, _movie.Id, fresh.Id)?.Token);
        Assert.Equal(_peer.Token, PeerPlaybackGrants.Find(_user.Id, _movie.Id, fresh.Id)?.Token);
    }

    private void ReplaceOwner() => _plugin.Configuration.RemoteServers[0] = new RemoteServer
    {
        Id = _owner.Id, Url = "https://replacement.invalid", ApiKey = _owner.ApiKey,
        Enabled = true, StreamingMode = StreamingMode.Direct
    };

    public void Dispose()
    {
        _client.Dispose();
        _plugin.Dispose();
    }

    private sealed class Peer : HttpMessageHandler
    {
        public string Metadata = "";
        public string Token = "original-token";
        public bool Converts = true;
        public TaskCompletionSource? Pending;
        public TaskCompletionSource Requested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post && Pending != null)
            {
                Requested.SetResult();
                await Pending.Task.WaitAsync(cancellationToken);
            }
            var result = request.Method == HttpMethod.Get ? Metadata : JsonSerializer.Serialize(new
            {
                Token, RemoteTranscode = Converts, Subtitles = true, CopyPlay = true
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(result) };
        }
    }
}
