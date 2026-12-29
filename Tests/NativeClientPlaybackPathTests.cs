using System;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public class NativeClientPlaybackPathTests
{
    private const string Query = "?serverId=friend&itemId=123&requestingUserId=456&sig=opaque%2Bsignature";
    private const string Gateway = "/Plugins/Federation/Stream";

    [Theory]
    [InlineData("owner", true)]
    [InlineData("relay", true)]
    [InlineData("unmarked", false)]
    [InlineData("changed", false)]
    [InlineData("denied", false)]
    [InlineData("bad-session", false)]
    [InlineData("existing", false)]
    public void WebSessionStaysInThePlayerOnTheExactNegotiatedOriginal(string mode, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("receiver.example");
        var id = Guid.NewGuid().ToString("N");
        var session = mode == "bad-session" ? "other&value" : Guid.NewGuid().ToString("N");
        var path = mode == "relay" ? "http://localhost:8096" + Gateway + Query
            : "https://owner.example/Plugins/Federation/DirectStream/abc?token=opaque";
        if (mode == "existing") path += "&playSessionId=prior";
        if (mode != "unmarked") NativeClientPlaybackPath.MarkWebOriginal(context, id, path);
        if (mode == "changed") path += "&other=1";
        var source = new MediaSourceInfo { Id = id, Path = path, Protocol = MediaProtocol.Http,
            IsRemote = mode != "relay", SupportsDirectPlay = mode != "denied" };
        NativeClientPlaybackPath.Rewrite(context.Request, [source], Guid.NewGuid(), session);
        var sent = mode == "relay" ? "https://receiver.example" + Gateway + Query : path;
        Assert.Equal(sent + (expected ? "#?PlaySessionId=" + session : ""), source.Path);
        Assert.Equal(new Uri(path).Query, new Uri(source.Path!).Query);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8096", "http", "receiver.example:8096", "")]
    [InlineData("http://10.0.0.5:9000/internal", "https", "media.example", "/jellyfin")]
    public void A_direct_play_proxy_path_uses_the_players_server_and_preserves_the_capability(
        string internalBase, string scheme, string host, string basePath)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = scheme;
        context.Request.Host = new HostString(host);
        context.Request.PathBase = basePath;
        // Forwarded values are not trusted unless Jellyfin has applied them.
        context.Request.Headers["X-Forwarded-Host"] = "wrong.example";
        context.Request.Headers["X-Forwarded-Proto"] = "http";
        var source = new MediaSourceInfo
        {
            Path = internalBase + Gateway + Query,
            Protocol = MediaProtocol.Http,
            SupportsDirectPlay = true,
            Container = "mkv"
        };

        NativeClientPlaybackPath.Rewrite(context.Request, new[] { source });

        Assert.Equal(scheme + "://" + host + basePath + Gateway + Query, source.Path);
        Assert.Equal("mkv", source.Container);
        Assert.True(source.SupportsDirectPlay);
    }

    [Fact]
    public void Only_the_marked_private_peer_source_is_rebased_to_the_authenticated_static_route()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("receiver.example");
        context.Request.PathBase = "/jellyfin";
        var item = Guid.NewGuid();
        var id = Guid.NewGuid().ToString("N");
        const string path = "http://private-peer/Plugins/Federation/DirectStream/abc?token=opaque";
        var marked = new MediaSourceInfo { Id = id, Path = path, Protocol = MediaProtocol.Http, IsRemote = true, SupportsDirectPlay = true };
        var other = new MediaSourceInfo { Id = "other", Path = path, Protocol = MediaProtocol.Http, IsRemote = true, SupportsDirectPlay = true };
        NativeClientPlaybackPath.MarkStaticFallback(context, id);

        NativeClientPlaybackPath.Rewrite(context.Request, new[] { marked, other }, item);

        Assert.Equal($"https://receiver.example/jellyfin/Videos/{item:N}/stream?Static=true&MediaSourceId={id}", marked.Path);
        Assert.False(marked.IsRemote);
        Assert.True(marked.SupportsDirectPlay);
        Assert.Equal(path, other.Path);
        Assert.True(other.IsRemote);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8096/Plugins/Federation/Stream" + Query, false, false, MediaProtocol.Http)]
    [InlineData("http://peer.example/Plugins/Federation/DirectStream/abc?token=opaque", true, true, MediaProtocol.Http)]
    [InlineData("http://peer.example/Plugins/Federation/Stream" + Query, true, true, MediaProtocol.Http)]
    [InlineData("http://127.0.0.1:8096/Plugins/Federation/Stream?serverId=friend&itemId=abc", true, false, MediaProtocol.Http)]
    [InlineData("http://127.0.0.1:8096/Plugins/Federation/SoundHelp/abc", true, false, MediaProtocol.Http)]
    [InlineData("/media/local.mkv", true, false, MediaProtocol.File)]
    public void Non_proxy_or_non_direct_play_sources_remain_unchanged(string path, bool direct, bool remote, MediaProtocol protocol)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("media.example");
        var source = new MediaSourceInfo
        {
            Path = path, SupportsDirectPlay = direct, IsRemote = remote, Protocol = protocol
        };

        NativeClientPlaybackPath.Rewrite(context.Request, new[] { source });

        Assert.Equal(path, source.Path);
    }
}
