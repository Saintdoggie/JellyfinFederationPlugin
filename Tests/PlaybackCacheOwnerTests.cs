using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Api;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class PlaybackCacheOwnerTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly FederationPlaybackTokenService _tokens = new(null);
    private readonly FriendDataLimits _limits = new(null, () => null);
    private readonly Movie _movie = new() { Id = Guid.NewGuid(), Path = "/synthetic/test.mkv" };
    private readonly Guid _viewer = Guid.NewGuid();
    private readonly RemoteServer _friend = new()
    {
        Id = "viewer", FederationId = Guid.NewGuid().ToString("N"), ShareAllLibraries = true,
        ApiKey = FederationTokenAuth.GenerateToken(), IssuedApiKey = FederationTokenAuth.GenerateToken()
    };
    private readonly FederationController _controller;
    private readonly string _grant;

    public PlaybackCacheOwnerTests()
    {
        _plugin.Configuration.RemoteServers.Add(_friend);
        _grant = _tokens.Issue(_movie.Id.ToString("N"), _friend.FederationId, FederationTokenPurpose.Playback, _viewer.ToString("N"));
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(_movie.Id)).Returns(_movie);
        _controller = (FederationController)RuntimeHelpers.GetUninitializedObject(typeof(FederationController));
        _controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        void Set(string name, object value) => typeof(FederationController).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(_controller, value);
        Set("_libraryManager", library.Object);
        Set("_playbackTokens", _tokens);
        Set("_peerAccess", new FederationPeerAccessService(library.Object));
        Set("_limits", _limits);
        _controller.Request.Method = "GET";
        _controller.Request.Headers[FederationTokenAuth.Header] = _friend.IssuedApiKey;
        _controller.Request.Headers[RemoteServerClient.RemoteUserIdHeader] = _viewer.ToString("N");
        _controller.Request.Headers["X-Federation-Playback-Cache"] = "1";
        _controller.Request.Headers.Range = "bytes=100-199";
        _controller.Response.Body = new MemoryStream();
    }

    private PlaybackCacheProtocol.Owner? Open(int? refusal = null, string? viewer = null)
    {
        var status = _controller.CheckPlaybackCacheOwner(_friend, _movie.Id, _grant, viewer ?? _viewer.ToString("N"), out var owner);
        Assert.Equal(refusal, status);
        return owner;
    }

    public void Dispose()
    {
        FederationStreamHandler.HttpClientOverride = null;
        _tokens.Dispose();
        _limits.Dispose();
        _plugin.Dispose();
    }

    [Fact]
    public void NativePlaybackRequiresCurrentOwnerAccessAndAnExactGrant()
    {
        var check = Open();
        Assert.NotNull(check);
        Assert.True(check.Authorized());
        _friend.ExcludedItemIds.Add(_movie.Id.ToString("N"));
        Assert.False(check.Authorized());
        _friend.ExcludedItemIds.Clear();
        Assert.Null(Open(403, Guid.NewGuid().ToString("N")));
        _friend.MonthlyDataCapGb = 1;
        Assert.False(check.Authorized());
        _friend.MonthlyDataCapGb = 0;
        _movie.Path = "/synthetic/replaced.mkv";
        Assert.False(check.Authorized());
    }

    [Theory]
    [InlineData(false, false, 204)]
    [InlineData(true, false, 206)]
    [InlineData(false, true, 403)]
    public async Task OnlyTheExactCurrentBytesEarnAFreshProof(bool changed, bool revoked, int status)
    {
        var check = Open()!;
        var bytes = RandomNumberGenerator.GetBytes(100);
        var challenge = PlaybackCacheProtocol.Challenge(check.Revision, bytes);
        _controller.Request.Headers[PlaybackCacheProtocol.RequestHeader] = challenge;
        if (changed) bytes[80] ^= 127;
        using var http = new HttpClient(new Native(() =>
        {
            if (revoked) _friend.Enabled = false;
            var reply = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(bytes) };
            reply.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
            reply.Content.Headers.ContentRange = new ContentRangeHeaderValue(100, 199, 400);
            return reply;
        }));
        FederationStreamHandler.HttpClientOverride = http;
        var relay = new FederationStreamHandler(NullLogger<FederationStreamHandler>.Instance, null!, null!, null!, null!, null!);
        await relay.HandleOriginalMediaGatewayAsync("http://127.0.0.1/Videos/test/stream?Static=true",
            _controller.Request, _controller.Response, default, "synthetic", owner: check);
        Assert.Equal(status, _controller.Response.StatusCode);
        if (status == 204)
        {
            var proof = PlaybackCacheProtocol.Proof(_friend.IssuedApiKey, challenge, 100, 199, 400);
            Assert.Equal(proof, _controller.Response.Headers[PlaybackCacheProtocol.ProofHeader].ToString());
        }
        else Assert.False(_controller.Response.Headers.ContainsKey(PlaybackCacheProtocol.ProofHeader));
        Assert.Equal(status == 206 ? bytes : Array.Empty<byte>(), ((MemoryStream)_controller.Response.Body).ToArray());
    }

    private sealed class Native(Func<HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(response());
    }

    [Fact]
    public void PeerMustAuthenticateTheExactViewerAndKeepItsCurrentPairing()
    {
        var viewer = _viewer.ToString("N");
        _controller.Request.Headers[RemoteServerClient.RemoteUserIdHeader] = Guid.NewGuid().ToString("N");
        Assert.Null(Open(403));
        _controller.Request.Headers[RemoteServerClient.RemoteUserIdHeader] = viewer;
        var check = Open();
        Assert.NotNull(check);
        _friend.IssuedApiKey = FederationTokenAuth.GenerateToken();
        Assert.False(check.Authorized());
        Assert.Null(Open(403));
    }

    [Theory]
    [InlineData("https://unsupported.example/video.mp4")]
    [InlineData("/synthetic/show.strm")]
    [InlineData("//unsupported.example/share/title.mkv")]
    [InlineData("path/relative.mp4")]
    public void RejectNonNativeAndIndirectVideo(string path)
    {
        _movie.Path = path;
        Assert.Null(Open());
    }

    [Fact]
    public async Task OwnerDenialDuringNativeReadReturnsNeitherReceiptNorRevision()
    {
        var check = Open()!;
        var bytes = new byte[100];
        _controller.Request.Headers[PlaybackCacheProtocol.RequestHeader] = PlaybackCacheProtocol.Challenge(check.Revision, bytes);
        using var native = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new StreamContent(new RevokeOnRead(bytes, () => _friend.Enabled = false))
        };
        native.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
        native.Content.Headers.ContentRange = new ContentRangeHeaderValue(100, 199, 400);
        Assert.True(await PlaybackCacheProtocol.ConfirmAsync(check, _controller.Request, _controller.Response, native, default));
        Assert.Equal(403, _controller.Response.StatusCode);
        Assert.False(_controller.Response.Headers.ContainsKey(PlaybackCacheProtocol.RevisionHeader));
        Assert.False(_controller.Response.Headers.ContainsKey(PlaybackCacheProtocol.ProofHeader));
        Assert.Equal(0, _controller.Response.Body.Length);
    }

    private sealed class RevokeOnRead(byte[] data, Action revoke) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            revoke();
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    [Fact]
    public async Task RevokedOwnerDoesNotRetryEvenBeforeResponseHeaders()
    {
        var check = Open()!;
        int attempts = 0;
        using var http = new HttpClient(new Native(() =>
        {
            attempts++;
            _friend.Enabled = false;
            throw new HttpRequestException();
        }));
        FederationStreamHandler.HttpClientOverride = http;
        var relay = new FederationStreamHandler(NullLogger<FederationStreamHandler>.Instance, null!, null!, null!, null!, null!);
        await relay.HandleOriginalMediaGatewayAsync("http://127.0.0.1/Videos/test/stream?Static=true",
            _controller.Request, _controller.Response, default, "synthetic", owner: check);
        Assert.Equal(1, attempts);
        Assert.Equal(403, _controller.Response.StatusCode);
        Assert.Equal(0, _controller.Response.Body.Length);
    }

    [Fact]
    public async Task OwnerPolicyErrorAfterHeadersCannotBecomeATransportRetry()
    {
        var original = Open()!;
        int attempts = 0;
        var check = new PlaybackCacheProtocol.Owner(original.Revision, () => attempts == 0 ? original.Authorized() : throw new InvalidOperationException());
        using var http = new HttpClient(new Native(() =>
        {
            attempts++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[100]) };
        }));
        FederationStreamHandler.HttpClientOverride = http;
        var relay = new FederationStreamHandler(NullLogger<FederationStreamHandler>.Instance, null!, null!, null!, null!, null!);
        await relay.HandleOriginalMediaGatewayAsync("http://127.0.0.1/Videos/test/stream?Static=true",
            _controller.Request, _controller.Response, default, "synthetic", owner: check);
        Assert.Equal(1, attempts);
        Assert.Equal(503, _controller.Response.StatusCode);
        Assert.Equal(0, _controller.Response.Body.Length);
    }
}
