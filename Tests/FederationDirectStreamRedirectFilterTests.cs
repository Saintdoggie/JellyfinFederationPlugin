using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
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
/// Native apps (Findroid and similar) direct-play by asking this server for
/// /Videos/{id}/stream?static=true, which Jellyfin serves for an Http source by
/// relaying the friend's file over this server's upload. These pin the redirect
/// that sends such a request straight to the friend's server, and every case where
/// it must not happen.
/// </summary>
public class FederationDirectStreamRedirectFilterTests
{
    private const string PeerUrl = "https://peer.example/Plugins/Federation/DirectStream/abc?token=item-tok";

    private static MediaSourceInfo Direct(string path = PeerUrl) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Path = path,
        Protocol = MediaProtocol.Http,
        IsRemote = true,
    };

    [Theory]
    [InlineData("Moonfin for Android TV", "Dalvik/2.1.0", true)]
    [InlineData("Moonfin for Android", "Mozilla/5.0 (compatible; Moonfin/3.1.1)", true)]
    [InlineData("Moonfin for Android TV", "Mozilla/5.0", false)]
    [InlineData("Moonfin for tvOS", "Apple", false)]
    [InlineData("Findroid", "ExoPlayer", false)]
    [InlineData("Jellyfin Web", "Mozilla/5.0", false)]
    public void OnlyKnownNativePlayersMayUpgradeALocalHttpPlay(string client, string agent, bool allowed)
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "http";
        http.Request.Headers.UserAgent = agent;
        http.Request.QueryString = new QueryString("?Static=true&api_key=viewer-secret");
        var auth = new AuthorizationInfo { Client = client, IsAuthenticated = true };
        string? Resolve(MediaSourceInfo source) => FederationDirectStreamRedirectFilter.PlayerTarget(source, http.Request, auth);
        Assert.Equal(allowed ? PeerUrl : null, Resolve(Direct()));
        Assert.Null(Resolve(Direct("https://192.168.1.10/Plugins/Federation/DirectStream/abc?token=item")));
        Assert.Null(Resolve(Direct("https://peer.example/Plugins/Federation/DirectStream/abc")));
        Assert.Null(Resolve(Direct(PeerUrl + "&api_key=secret")));
        http.Request.Headers.Origin = "http://receiver.example";
        Assert.Null(Resolve(Direct()));
        http.Request.Headers.Remove("Origin");
        foreach (var name in new[] { "Cookie", "Authorization", "X-Emby-Token", "X-MediaBrowser-Token", "X-Emby-Authorization" })
        {
            http.Request.Headers[name] = "sensitive";
            Assert.Null(Resolve(Direct()));
            http.Request.Headers.Remove(name);
        }
        http.Request.Scheme = "https";
        Assert.Null(Resolve(Direct(PeerUrl.Replace("https:", "http:"))));
    }


    [Fact]
    public void RedirectTarget_PeerDirectStreamSameScheme_IsThePath()
        => Assert.Equal(PeerUrl, FederationDirectStreamRedirectFilter.RedirectTarget(Direct(), "https"));

    [Fact]
    public void ObservedRoute_RedirectIsDirect_UnredirectedOriginalIsRelay_OtherwiseUnknown()
    {
        Assert.Equal(FederatedRoute.Direct, FederationDirectStreamRedirectFilter.ObservedRoute(Direct(), PeerUrl));
        var loopback = new MediaSourceInfo { Path = "http://127.0.0.1:8096/Plugins/Federation/Stream?x", Protocol = MediaProtocol.Http, IsRemote = false };
        Assert.Equal(FederatedRoute.Relay, FederationDirectStreamRedirectFilter.ObservedRoute(loopback, null));
        // A gateway the player could not be redirected to (scheme differs) is fetched by this server.
        Assert.Equal(FederatedRoute.Relay, FederationDirectStreamRedirectFilter.ObservedRoute(Direct(), null));
        Assert.Null(FederationDirectStreamRedirectFilter.ObservedRoute(null, null));
        var file = Direct();
        file.Protocol = MediaProtocol.File;
        Assert.Null(FederationDirectStreamRedirectFilter.ObservedRoute(file, null));
    }

    [Fact]
    public void RedirectTarget_NeverForLoopbackProxyOrOtherSources()
    {
        Assert.Null(FederationDirectStreamRedirectFilter.RedirectTarget(null, "https"));
        Assert.Null(FederationDirectStreamRedirectFilter.RedirectTarget(
            new MediaSourceInfo { Path = "http://127.0.0.1:8096/Plugins/Federation/Stream?x", Protocol = MediaProtocol.Http, IsRemote = false }, "http"));
        var notRemote = Direct();
        notRemote.IsRemote = false;
        Assert.Null(FederationDirectStreamRedirectFilter.RedirectTarget(notRemote, "https"));
        Assert.Null(FederationDirectStreamRedirectFilter.RedirectTarget(Direct("https://cdn.example/movie.mkv"), "https"));
        var file = Direct();
        file.Protocol = MediaProtocol.File;
        Assert.Null(FederationDirectStreamRedirectFilter.RedirectTarget(file, "https"));
    }

    [Fact]
    public void RedirectTarget_SchemeChange_IsRefused()
    {
        // ExoPlayer does not follow cross-protocol redirects by default.
        Assert.Null(FederationDirectStreamRedirectFilter.RedirectTarget(Direct(), "http"));
        Assert.Null(FederationDirectStreamRedirectFilter.RedirectTarget(Direct("http://peer.example/Plugins/Federation/DirectStream/abc?token=t"), "https"));
    }

    [Fact]
    public void RequestScheme_UsesTrustedProxyMiddlewareResult_NotRawHeaders()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Request.Headers["X-Forwarded-Proto"] = "https";
        Assert.Equal("http", FederationDirectStreamRedirectFilter.RequestScheme(context.Request));
        context.Request.Scheme = "https";
        context.Request.Headers["X-Forwarded-Proto"] = "http";
        Assert.Equal("https", FederationDirectStreamRedirectFilter.RequestScheme(context.Request));
    }

    [Fact]
    public async Task AuthenticatedStaticRequest_ForFederatedDirectSource_Redirects()
    {
        var harness = new Harness();

        var (result, nextCalled) = await harness.RunAsync();

        Assert.False(nextCalled);
        var redirect = Assert.IsType<RedirectResult>(result);
        Assert.Equal(PeerUrl, redirect.Url);
        Assert.False(redirect.Permanent);
        Assert.Equal("private, no-store", harness.Response.Headers.CacheControl.ToString());
        Assert.Equal("no-referrer", harness.Response.Headers["Referrer-Policy"].ToString());
    }

    [Theory]
    [InlineData("GetAudioStream")]
    [InlineData("GetAudioStreamByContainer")]
    public async Task StaticMusicGoesStraightToTheOwnerWhileNegotiationStaysLocal(string action)
    {
        var harness = new Harness { Audio = true, Action = action };
        harness.Sources[0].Path = PeerUrl + "&audio=true";
        var (result, next) = await harness.RunAsync();
        Assert.False(next);
        Assert.Equal(PeerUrl + "&audio=true", Assert.IsType<RedirectResult>(result).Url);
        harness.Static = false;
        Assert.True((await harness.RunAsync()).NextCalled);
        harness.Static = true;
        harness.UserCanSeeItem = false;
        Assert.True((await harness.RunAsync()).NextCalled);
    }

    [Fact]
    public async Task AnonymousRequest_IsLeftToJellyfin()
    {
        var harness = new Harness { Authenticated = false };

        var (result, nextCalled) = await harness.RunAsync();

        Assert.True(nextCalled);
        Assert.Null(result);
        harness.MediaSources.Verify(m => m.GetPlaybackMediaSources(It.IsAny<BaseItem>(), It.IsAny<User>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task UserWhoCannotSeeTheItem_IsLeftToJellyfin()
    {
        var harness = new Harness { UserCanSeeItem = false };

        Assert.True((await harness.RunAsync()).NextCalled);
    }

    [Fact]
    public async Task TranscodeOrLiveStreamOrOtherAction_IsLeftToJellyfin()
    {
        Assert.True((await new Harness { Static = false }.RunAsync()).NextCalled);
        Assert.True((await new Harness { LiveStreamId = "live" }.RunAsync()).NextCalled);
        Assert.True((await new Harness { Action = "GetAdditionalPart" }.RunAsync()).NextCalled);
    }

    [Fact]
    public async Task LocalItem_IsLeftToJellyfin()
        => Assert.True((await new Harness { Federated = false }.RunAsync()).NextCalled);

    [Fact]
    public async Task RequestedSourceId_PicksThatSource()
    {
        var harness = new Harness();
        var proxied = new MediaSourceInfo { Id = "proxied", Path = "http://127.0.0.1:8096/Plugins/Federation/Stream?x", Protocol = MediaProtocol.Http };
        harness.Sources.Add(proxied);
        harness.MediaSourceId = "proxied";

        Assert.True((await harness.RunAsync()).NextCalled);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task DeniedPlaybackStopsBeforeStaticSourceLookup(bool play, bool disabled)
    {
        var harness = new Harness { CanPlay = play, Disabled = disabled };
        var (result, next) = await harness.RunAsync();
        Assert.False(next);
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(result).StatusCode);
        Assert.Equal("private, no-store", harness.Response.Headers.CacheControl.ToString());
        harness.MediaSources.Verify(m => m.GetPlaybackMediaSources(It.IsAny<BaseItem>(), It.IsAny<User>(),
            It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RevokedWhileResolvingStaticSourceDoesNotRedirectOrRelay()
    {
        var pending = new TaskCompletionSource<IReadOnlyList<MediaSourceInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var harness = new Harness { Pending = pending };
        var action = harness.RunAsync();
        Assert.False(action.IsCompleted);
        harness.Viewer.SetPermission(PermissionKind.EnableMediaPlayback, false);
        pending.SetResult(harness.Sources);
        var (result, next) = await action;
        Assert.False(next);
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(result).StatusCode);
        Assert.Empty(harness.Response.Headers.Location.ToString());
    }

    private sealed class Harness
    {
        public bool Authenticated { get; set; } = true;
        public bool CanPlay { get; set; } = true;
        public bool Disabled { get; set; }
        public User Viewer { get; } = new("alice", "auth", "reset") { Id = Guid.NewGuid() };
        public TaskCompletionSource<IReadOnlyList<MediaSourceInfo>>? Pending { get; set; }

        public bool UserCanSeeItem { get; set; } = true;

        public bool Federated { get; set; } = true;

        public bool Static { get; set; } = true;

        public string? LiveStreamId { get; set; }

        public string? MediaSourceId { get; set; }

        public bool Audio { get; set; }

        public string Action { get; set; } = "GetVideoStream";

        public List<MediaSourceInfo> Sources { get; } = new() { Direct() };

        public Mock<IMediaSourceManager> MediaSources { get; } = new();

        public HttpResponse Response { get; private set; } = null!;

        public async Task<(IActionResult? Result, bool NextCalled)> RunAsync()
        {
            BaseItem item = Audio ? new MediaBrowser.Controller.Entities.Audio.Audio() : new Movie();
            item.Id = Guid.NewGuid();
            if (Federated)
            {
                item.ProviderIds = new Dictionary<string, string> { ["FederationKey"] = "Movies/imdb/tt1" };
            }

            var user = Viewer;
            user.AddDefaultPermissions();
            user.SetPermission(PermissionKind.EnableMediaPlayback, CanPlay);
            user.SetPermission(PermissionKind.IsDisabled, Disabled);
            var library = new Mock<ILibraryManager>();
            library.Setup(l => l.GetItemById(item.Id)).Returns(item);
            library.Setup(l => l.GetItemById<BaseItem>(item.Id, It.IsAny<User>())).Returns(UserCanSeeItem ? item : null);

            var authorization = new Mock<IAuthorizationContext>();
            var info = new AuthorizationInfo { IsAuthenticated = Authenticated };
            if (Authenticated)
            {
                info.User = user;
            }

            authorization.Setup(a => a.GetAuthorizationInfo(It.IsAny<HttpContext>())).ReturnsAsync(info);
            MediaSources.Setup(m => m.GetPlaybackMediaSources(item, user, false, false, It.IsAny<CancellationToken>()))
                .Returns(Pending?.Task ?? Task.FromResult<IReadOnlyList<MediaSourceInfo>>(Sources));

            var filter = new FederationDirectStreamRedirectFilter(
                authorization.Object,
                Mock.Of<IUserManager>(),
                library.Object,
                MediaSources.Object,
                NullLogger<FederationDirectStreamRedirectFilter>.Instance);

            var http = new DefaultHttpContext();
            Response = http.Response;
            http.Request.Scheme = "https";
            var descriptor = new ActionDescriptor
            {
                RouteValues = new Dictionary<string, string?> { ["controller"] = Audio ? "Audio" : "Videos", ["action"] = Action }
            };
            var arguments = new Dictionary<string, object?>
            {
                ["itemId"] = item.Id,
                ["static"] = Static,
                ["liveStreamId"] = LiveStreamId,
                ["mediaSourceId"] = MediaSourceId,
            };
            var context = new ActionExecutingContext(
                new ActionContext(http, new RouteData(), descriptor),
                new List<IFilterMetadata>(),
                arguments,
                new object());

            var nextCalled = false;
            await filter.OnActionExecutionAsync(context, () =>
            {
                nextCalled = true;
                return Task.FromResult(new ActionExecutedContext(context, new List<IFilterMetadata>(), new object()));
            });

            return (context.Result, nextCalled);
        }
    }
}
