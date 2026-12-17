using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Api;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class CompanionGrantTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly FederationPlaybackTokenService _tokens = new(null);
    private readonly FederationUserSessionTokenService _sessions = new(storePath: null);
    private readonly FriendDataLimits _limits = new(null, () => null);
    private readonly Movie _item = new() { Id = Guid.NewGuid() };
    private readonly CollectionFolder _folder = new() { Id = Guid.NewGuid() };
    private readonly string _viewer = Guid.NewGuid().ToString("N");
    private readonly RemoteServer _peer = new()
    {
        Kind = ServerKind.Companion, FederationId = Guid.NewGuid().ToString(),
        IssuedApiKey = FederationTokenAuth.GenerateToken(), ShareAllLibraries = false
    };
    private readonly FederationPeerAccessService _access;
    private readonly FederationController _controller;
    private readonly NativeMedia _media = new();
    private readonly HttpClient _native;

    public CompanionGrantTests()
    {
        _native = new HttpClient(_media);
        _peer.SharedLibraryFolderIds.Add(_folder.Id.ToString());
        _plugin.Configuration.RemoteServers.Add(_peer);
        _plugin.Configuration.InternalServerUrl = "http://127.0.0.1:8096";
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(_item.Id)).Returns(_item);
        library.Setup(l => l.GetCollectionFolders(_item)).Returns(new List<Folder> { _folder });
        _access = new FederationPeerAccessService(library.Object);
        var auth = new Mock<IAuthenticationManager>();
        auth.Setup(a => a.GetApiKeys()).ReturnsAsync(new[] { new AuthenticationInfo
            { AppName = FederationFriendService.InternalRelayKeyName, AccessToken = "synthetic" } });
        var factory = Mock.Of<IRemoteServerClientFactory>();
        var monitor = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, factory);
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var manager = new FederationLibraryManager(library.Object, NullLogger<FederationLibraryManager>.Instance,
            factory, cache, monitor, Mock.Of<IMediaStreamRepository>());
        var friends = new FederationFriendService(NullLogger<FederationFriendService>.Instance, auth.Object, null!, manager, null!, factory);
        var catalogs = new ExternalCatalogRegistry([]);
        var relay = new FederationStreamHandler(NullLogger<FederationStreamHandler>.Instance, manager,
            new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance, cache), factory, catalogs, monitor);
        _controller = new FederationController(NullLogger<FederationController>.Instance, null!, manager, null!, relay,
            factory, cache, null!, monitor, friends, library.Object, null!, null!, _tokens, _sessions, _access,
            null!, null!, catalogs, null!, null!, null!, null!, null!, null!, limits: _limits);
        FederationFriendService.ResetRelayKeyCheckForTests();
        FederationStreamHandler.HttpClientOverride = _native;
    }

    public void Dispose()
    {
        FederationStreamHandler.HttpClientOverride = null;
        FederationFriendService.ResetRelayKeyCheckForTests();
        _native.Dispose();
        _limits.Dispose();
        _tokens.Dispose();
        _sessions.Dispose();
        _plugin.Dispose();
    }

    // Exercise both relays, including their first-write recheck, without sockets.
    private sealed class NativeMedia : HttpMessageHandler
    {
        public Uri? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request.RequestUri!;
            var path = LastRequest.AbsolutePath;
            if (request.Headers.Range?.ToString() == "bytes=0-0")
            {
                var content = new StringContent(path[..1]);
                content.Headers.ContentRange = new(0, 0, path.Length);
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.PartialContent) { Content = content });
            }

            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(path) });
        }
    }

    private async Task<string> Mint(string purpose, bool named = true)
        => (await MintGrant(purpose, named)).GetProperty("token").GetString()!;

    private async Task<JsonElement> MintGrant(string purpose, bool named = true)
    {
        _controller.ControllerContext = new() { HttpContext = new DefaultHttpContext() };
        _controller.Request.Headers[FederationTokenAuth.Header] = _peer.IssuedApiKey;
        if (named) _controller.Request.Headers[RemoteServerClient.RemoteUserIdHeader] = _viewer;
        var result = purpose == "Session" ? _controller.RegisterUserSession(new() { RemoteUserId = _viewer })
            : await _controller.IssuePlaybackToken(new() { ItemId = _item.Id.ToString("N"), Purpose = purpose });
        return JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value);
    }

    private async Task<int> Fetch(string token, bool image = false, bool download = false, string? source = null)
    {
        _controller.ControllerContext = new() { HttpContext = new DefaultHttpContext() };
        _controller.Request.Method = "GET";
        using var body = new MemoryStream();
        _controller.Response.Body = body;
        var id = _item.Id.ToString("N");
        var result = image ? await _controller.DirectImage(id, "Primary", null, token, null, default)
            : await _controller.DirectStream(id, token, default, download: download, mediaSourceId: source);
        var status = (result as StatusCodeResult)?.StatusCode ?? _controller.Response.StatusCode;
        if (status == 200)
            Assert.Equal(image ? $"/Items/{id}/Images/Primary" : $"/Videos/{id}/stream", System.Text.Encoding.UTF8.GetString(body.ToArray()));
        else Assert.Empty(body.ToArray());
        return status;
    }

    [Theory]
    [InlineData(ServerKind.Companion, false)]
    [InlineData(ServerKind.Jellyfin, true)]
    public async Task PlaybackGrantAdvertisesOnlySupportedGatewayFeatures(ServerKind kind, bool supported)
    {
        _peer.Kind = kind;
        if (kind == ServerKind.Jellyfin) _peer.ApiKey = FederationTokenAuth.GenerateToken();
        _plugin.Configuration.AllowSoundOnlyConversion = true;
        var grant = await MintGrant("Playback");
        foreach (var feature in new[] { "remoteTranscode", "sharedSegments", "qualityLadder", "subtitles", "copyPlay", "soundOnly" })
            Assert.Equal(supported, grant.GetProperty(feature).GetBoolean());
    }

    [Theory]
    [InlineData("Playback")]
    [InlineData("Session")]
    public async Task CompanionCannotUseProgressiveOrPlaylistGateways(string purpose)
    {
        _plugin.Configuration.AllowSoundOnlyConversion = true;
        var token = await Mint(purpose);
        foreach (var path in new[] { "stream.mp4", "master.m3u8", "hls1/main/0.ts" })
        {
            _controller.ControllerContext = new() { HttpContext = new DefaultHttpContext() };
            _controller.Request.Method = "GET";
            var result = await _controller.RemoteTranscodeGateway(token, $"videos/{_item.Id:N}/{path}", default);
            Assert.Equal(403, Assert.IsType<StatusCodeResult>(result).StatusCode);
            Assert.Equal(0, _limits.ActiveStreams(_peer.FederationId));
        }
    }

    [Theory]
    [InlineData("Playback", true)]
    [InlineData("Playback", false)]
    [InlineData("Session", true)]
    public async Task CompanionCannotConvertOrReserveAStreamButCanStillResumeTheOriginal(string purpose, bool named)
    {
        _peer.AllowRemoteTranscode = true;
        var token = await Mint(purpose, named);
        var id = _item.Id.ToString("N");
        _controller.ControllerContext = new() { HttpContext = new DefaultHttpContext() };
        _controller.Request.Method = "GET";
        using var body = new MemoryStream();
        _controller.Response.Body = body;

        var result = await _controller.DirectStream(id, token, default, capMbps: 4, maxHeight: 720);
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(result).StatusCode);
        Assert.Equal(0, _limits.ActiveStreams(_peer.FederationId));
        Assert.Null(_media.LastRequest);

        _controller.Request.Headers.Range = "bytes=0-0";
        await _controller.DirectStream(id, token, default, capMbps: 0, maxHeight: 720);
        Assert.Equal(206, _controller.Response.StatusCode);
        Assert.Equal("?Static=true", _media.LastRequest!.Query);
        Assert.Equal("/", System.Text.Encoding.UTF8.GetString(body.ToArray()));
    }

    [Theory]
    [InlineData("Playback")]
    [InlineData("Session")]
    public async Task MutualJellyfinCanStillRequestACappedStream(string purpose)
    {
        _peer.Kind = ServerKind.Jellyfin;
        _peer.ApiKey = FederationTokenAuth.GenerateToken();
        var token = await Mint(purpose);
        _controller.ControllerContext = new() { HttpContext = new DefaultHttpContext() };
        _controller.Request.Method = "GET";
        await _controller.DirectStream(_item.Id.ToString("N"), token, default, capMbps: 4);
        Assert.Equal(200, _controller.Response.StatusCode);
        Assert.Equal($"/Videos/{_item.Id:N}/stream.mp4", _media.LastRequest!.AbsolutePath);
        Assert.Contains("VideoCodec=h264", _media.LastRequest.Query);
    }

    [Theory]
    [InlineData("Playback")]
    [InlineData("Session")]
    [InlineData("Image")]
    public async Task InboundGrantRelaysOnlyItsPurposeAndRechecksTheBoundViewer(string purpose)
    {
        var token = await Mint(purpose);
        var image = purpose == "Image";
        Assert.Equal(200, await Fetch(token, image));
        Assert.Equal(403, await Fetch(token, !image));
        Assert.Equal(403, await Fetch(token, download: true));
        _peer.RemoteUserAccessRules.Add(new() { RemoteUserId = _viewer, Mode = RemoteUserAccessMode.Blocked });
        Assert.Equal(403, await Fetch(token, image));
    }

    [Theory]
    [InlineData("Playback")]
    [InlineData("Image")]
    public async Task ViewerlessCompanionUsesOnlyLiveShareAndCurrentPairing(string purpose)
    {
        var token = await Mint(purpose, named: false);
        var image = purpose == "Image";
        Assert.Equal(200, await Fetch(token, image));
        if (!image) Assert.Equal(403, await Fetch(token, source: Guid.NewGuid().ToString()));
        _peer.SharedLibraryFolderIds.Clear();
        Assert.Equal(403, await Fetch(token, image));
        _peer.SharedLibraryFolderIds.Add(_folder.Id.ToString());
        _peer.Privacy.LibraryExpirations.Add(new() { LibraryId = _folder.Id, ExpiresUtc = DateTime.UtcNow.AddMinutes(-1) });
        Assert.Equal(403, await Fetch(token, image));
        _peer.Privacy.LibraryExpirations.Clear();
        _peer.Privacy.ExpiresUtc = DateTime.UtcNow.AddMinutes(-1);
        Assert.Equal(403, await Fetch(token, image));
        _peer.Privacy.ExpiresUtc = null;
        Assert.Equal(200, await Fetch(token, image));
        _peer.IssuedApiKey = FederationTokenAuth.GenerateToken();
        Assert.Equal(403, await Fetch(token, image));
        var renewed = await Mint(purpose, named: false);
        Assert.Equal(200, await Fetch(renewed, image));
        _plugin.Configuration.RemoteServers.Remove(_peer);
        Assert.Equal(403, await Fetch(renewed, image));
    }

    [Fact]
    public async Task SessionCannotOutliveItsIssuedCredentialOrShare()
    {
        var token = await Mint("Session");
        _peer.Enabled = false;
        Assert.Equal(403, await Fetch(token));
        _peer.Enabled = true;
        _peer.ExcludedItemIds.Add(_item.Id.ToString());
        Assert.Equal(403, await Fetch(token));
        _peer.ExcludedItemIds.Clear();
        Assert.Equal(200, await Fetch(token));
        _peer.IssuedApiKey = string.Empty;
        Assert.Equal(403, await Fetch(token));
        // Even a matching persisted grant must not work on a row with no issued key.
        Assert.Equal(403, await Fetch(_sessions.Issue(_peer.FederationId, _viewer)));
    }

    [Fact]
    public async Task CompanionDoesNotGainMutualAccessCacheOrDownloads()
    {
        _peer.AllowDownloads = _peer.AllowBulkDownloads = true;
        var playback = await Mint("Playback");
        foreach (var purpose in Enum.GetValues<FriendAccessPurpose>())
        {
            Assert.False(_access.AuthorizeNative(_peer, _viewer, _item.Id, purpose));
            Assert.IsType<UnauthorizedResult>(_controller.CheckNativeAccess(new(_item.Id, _item.Id, purpose.ToString())));
        }
        _controller.Request.Method = "GET";
        _controller.Request.Headers[PlaybackCacheProtocol.RequestHeader] = "1";
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(await _controller.DirectStream(_item.Id.ToString("N"), playback, default)).StatusCode);
        foreach (var purpose in new[] { FederationTokenPurpose.Download, FederationTokenPurpose.BulkDownload })
        {
            var token = _tokens.Issue(_item.Id.ToString("N"), _peer.FederationId, purpose, _viewer);
            Assert.Equal(403, await Fetch(token, download: true));
            Assert.Equal(403, await Fetch(token));
        }
    }

    [Theory]
    [InlineData(ServerKind.Jellyfin)]
    [InlineData(ServerKind.JellyfinAccount)]
    [InlineData(ServerKind.Plex)]
    public async Task InboundOnlyExceptionIsNotAvailableToOtherKinds(ServerKind kind)
    {
        _peer.Kind = kind;
        Assert.Equal(403, await Fetch(_tokens.Issue(_item.Id.ToString("N"), _peer.FederationId)));
        Assert.Equal(403, await Fetch(_tokens.Issue(_item.Id.ToString("N"), _peer.FederationId, FederationTokenPurpose.Image), image: true));
    }
}
