using System;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class AndroidOriginalTests
{
    private const string Owner = "https://owner.example/Plugins/Federation/DirectStream/item?token=opaque";
    private static DefaultHttpContext Context()
    {
        var c = new DefaultHttpContext();
        c.Request.Scheme = "https";
        c.Request.Host = new HostString("viewer.example");
        c.Request.PathBase = "/jellyfin";
        return c;
    }

    [Theory]
    [InlineData("Jellyfin Android")]
    [InlineData("Jellyfin for Android")]
    public void CompatibleOriginalUsesStaticEndpointWithoutForwardingOwnerToken(string client)
    {
        var c = Context();
        var item = Guid.NewGuid();
        var id = Guid.NewGuid().ToString("N");
        Assert.True(NativeClientPlaybackPath.TryAndroidOriginal(c, client, id, Owner));
        var source = new MediaSourceInfo { Id = id, Protocol = MediaProtocol.Http, Path = Owner, IsRemote = true, SupportsDirectPlay = true };
        NativeClientPlaybackPath.Rewrite(c.Request, [source], item);
        Assert.Equal(MediaProtocol.File, source.Protocol);
        Assert.False(source.IsRemote);
        Assert.Equal($"https://viewer.example/jellyfin/Videos/{item:N}/stream?Static=true&MediaSourceId={id}", source.Path);
    }

    [Theory]
    [InlineData("Jellyfin Android TV", Owner)]
    [InlineData("Jellyfin Web", Owner)]
    [InlineData("Jellyfin Android", Owner + "&capMbps=10")]
    [InlineData("Jellyfin Android", "http://owner.example/Plugins/Federation/DirectStream/item")]
    [InlineData("Jellyfin Android", "https://owner.example/Plugins/Federation/Stream?sig=other")]
    public void OtherTransportsStayUnchanged(string client, string path)
    {
        var c = Context();
        var id = Guid.NewGuid().ToString("N");
        Assert.False(NativeClientPlaybackPath.TryAndroidOriginal(c, client, id, path));
        c.Request.Headers.Origin = "https://viewer.example";
        Assert.False(NativeClientPlaybackPath.TryAndroidOriginal(c, "Jellyfin Android", id, Owner));
    }

    [Fact]
    public void NegotiationAndExactSourceBindingAreRequired()
    {
        var c = Context();
        var id = Guid.NewGuid().ToString("N");
        Assert.True(NativeClientPlaybackPath.TryAndroidOriginal(c, "Jellyfin Android", id, Owner));
        var source = new MediaSourceInfo { Id = id, Protocol = MediaProtocol.Http, Path = Owner, IsRemote = true, SupportsDirectPlay = false };
        NativeClientPlaybackPath.Rewrite(c.Request, [source], Guid.NewGuid());
        Assert.Equal(MediaProtocol.Http, source.Protocol);
        source.SupportsDirectPlay = true;
        NativeClientPlaybackPath.Rewrite(Context().Request, [source], Guid.NewGuid());
        Assert.Equal(MediaProtocol.Http, source.Protocol);
        source.Path = Owner + "2";
        NativeClientPlaybackPath.Rewrite(c.Request, [source], Guid.NewGuid());
        Assert.Equal(MediaProtocol.Http, source.Protocol);
    }
}
