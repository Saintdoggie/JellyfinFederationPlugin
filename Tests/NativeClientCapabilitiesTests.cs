using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public class NativeClientCapabilitiesTests
{
    [Fact]
    public void MoonfinSessionWithoutRepeatedHeadersSkipsBrowserProbeUnlessOriginPresent()
    {
        var request = new DefaultHttpContext().Request;
        request.Headers.UserAgent = "Mozilla/5.0 (compatible; Moonfin/3.2.0)";
        var info = new AuthorizationInfo { Client = "Moonfin for Android TV", Device = "Fire TV" };
        Assert.True(FederationRemoteTranscodeFilter.IsBrowser(request));
        Assert.False(FederationRemoteTranscodeFilter.IsBrowser(request, info));
        request.Headers.Origin = "https://media.example.com";
        Assert.True(FederationRemoteTranscodeFilter.IsBrowser(request, info));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("?StartTimeTicks=0&SubtitleStreamIndex=-1", true)]
    [InlineData("?StartTimeTicks=100", false)]
    [InlineData("?MediaSourceId=pick", false)]
    [InlineData("?AudioStreamIndex=1", false)]
    [InlineData("?SubtitleStreamIndex=0", false)]
    [InlineData("?EnableDirectPlay=true", false)]
    [InlineData("?EnableTranscoding=false", false)]
    [InlineData("?IsPlayback=false", false)]
    public void OnlyFreshForcedConversionCanSkipSlowAlternates(string query, bool expected)
    {
        var request = new DefaultHttpContext().Request;
        request.QueryString = new QueryString(query);
        var body = new { IsPlayback = true, EnableDirectPlay = false, EnableDirectStream = false, EnableTranscoding = true };
        Assert.Equal(expected, FederationPlaybackProfileFilter.FreshConversion(body, _ => null, request.Query));
        var dto = new { EnableDirectPlay = false, EnableDirectStream = false, EnableTranscoding = true };
        Assert.Equal(expected, FederationPlaybackProfileFilter.FreshConversion(dto, _ => null, request.Query));
        Assert.False(FederationPlaybackProfileFilter.FreshConversion(new { EnableTranscoding = true }, _ => null, request.Query));
        Assert.False(FederationPlaybackProfileFilter.FreshConversion(body, k => k == "LiveStreamId" ? "active" : null, request.Query));
    }

    [Fact]
    public void Identify_UsesSessionThenStandardHeadersWithoutReturningToken()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = "MediaBrowser Client=\"Findroid\", Device=\"Pixel 9\", Token=\"secret\"";
        context.Request.Headers["X-Emby-Client"] = "Ignored when session exists";
        var info = new AuthorizationInfo { Client = "Jellyfin for Android", Device = "Galaxy S24" };
        Assert.Equal(("Jellyfin for Android", "Galaxy S24"), NativeClientCapabilities.Identify(context.Request, info));

        context.Request.Headers.Remove("X-Emby-Client");
        var headerOnly = NativeClientCapabilities.Identify(context.Request, null);
        Assert.Equal(("Findroid", "Pixel 9"), headerOnly);
        Assert.DoesNotContain("secret", headerOnly.Client + headerOnly.Device);
    }

    [Theory]
    [InlineData("Jellyfin for Android", false)]
    [InlineData("Jellyfin Android TV", true)]
    [InlineData("Jellyfin Android", false)]
    [InlineData("Android", false)]
    [InlineData("Jellyfin Web", false)]
    [InlineData("Moonfin on Github", false)]
    [InlineData("Moonfin for Web", false)]
    [InlineData("Moonfin for Android TV", true)]
    [InlineData("Moonfin for tvOS", true)]
    [InlineData("Firefox", false)]
    [InlineData("Findroid", true)]
    [InlineData("Swiftfin", true)]
    [InlineData("Jellyfin Roku", true)]
    [InlineData("Kodi", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void RawHttpDirectPlay_UsesKnownTransportBehavior(string? client, bool expected)
    {
        Assert.Equal(expected, NativeClientCapabilities.SupportsRawHttpDirectPlay(new DefaultHttpContext().Request, client, "device"));
    }

    [Theory]
    [InlineData("Moonfin for Android TV", true)]
    [InlineData("Moonfin for Android", true)]
    [InlineData("Moonfin for tvOS", true)]
    [InlineData("Findroid", true)]
    [InlineData("Moonfin for Web", false)]
    [InlineData("Moonfin on Github", false)]
    [InlineData("Jellyfin for Android", false)]
    [InlineData("Jellyfin Web", false)]
    public void ServerStaticFallback_IsLimitedToKnownNativeTransports(string client, bool expected)
        => Assert.Equal(expected, NativeClientCapabilities.SupportsServerStaticFallback(client));

    [Fact]
    public void BrowserUserAgentCannotUseRawDirectPlayEvenWithNativeClientName()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.UserAgent = "Mozilla/5.0";
        Assert.False(NativeClientCapabilities.SupportsRawHttpDirectPlay(context.Request, "Swiftfin", "iPhone"));
    }

    [Theory]
    [InlineData("Moonfin for Android TV", false, true)]
    [InlineData("Moonfin for Android", false, true)]
    [InlineData("Moonfin for tvOS", false, true)]
    [InlineData("Moonfin for Web", false, false)]
    [InlineData("Moonfin for Android TV", true, false)]
    [InlineData("Jellyfin Web", false, false)]
    public void MoonfinCompatibilityUserAgentUsesNativePlayback(string client, bool origin, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.UserAgent = "Mozilla/5.0 (compatible; Moonfin/3.1.1)";
        context.Request.Headers["X-Emby-Client"] = client;
        if (origin) context.Request.Headers.Origin = "https://media.example.com";
        Assert.Equal(expected, NativeClientCapabilities.SupportsRawHttpDirectPlay(context.Request, client, "Fire TV"));
        Assert.Equal(!expected, FederationRemoteTranscodeFilter.IsBrowser(context.Request));
    }

    [Theory]
    [InlineData("Jellyfin Desktop")]
    [InlineData("Jellyfin Media Player")]
    public void TheDesktopApp_GetsOriginalsDirectly_ThoughItSendsABrowsersHeaders(string client)
    {
        // The desktop app is the web interface around its own player, which opens
        // a friend's file as it is; its requests still look like a browser's.
        var context = new DefaultHttpContext();
        context.Request.Headers.UserAgent = "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 QtWebEngine/6.9 Chrome/130 Safari/537.36";
        context.Request.Headers.Origin = "https://media.example.com";

        Assert.True(NativeClientCapabilities.SupportsRawHttpDirectPlay(context.Request, client, "Desktop"));
        Assert.False(NativeClientCapabilities.SupportsRawHttpDirectPlay(context.Request, "Jellyfin Web", "Chrome"));
    }
}
