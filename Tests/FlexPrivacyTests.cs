using System;
using System.Text.Json;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class FlexPrivacyTests
{
    private static RemoteServer Source() => new()
    {
        Id = "01234567-89ab-cdef-0123-456789abcdef", Kind = ServerKind.JellyfinAccount,
        Url = "https://private-source.invalid/jellyfin", Name = "private-source.invalid",
        UserId = "remote-user", ApiKey = "account-session"
    };

    [Fact]
    public void PresentationsUseOpaqueAliasAndNeverReturnAddressOrRemoteAccount()
    {
        var source = Source();
        Assert.Equal("Flex 01234567", source.Name);
        var json = JsonSerializer.Serialize(FederationServerPresentation.Sanitize(source, null));
        Assert.Contains("Flex 01234567", json);
        Assert.DoesNotContain("private-source.invalid", json);
        Assert.DoesNotContain("remote-user", json);
        Assert.DoesNotContain("account-session", json);
        Assert.False(FlexPrivacy.MayIntroduce(source));
        Assert.True(FlexPrivacy.MayIntroduce(new RemoteServer()));
    }

    [Fact]
    public void OnlyExactSavedNativeMediaOriginAndBasePathReceivesAccountAuthorization()
    {
        var source = Source();
        var item = Guid.NewGuid().ToString("N");
        Assert.Same(source, FlexPrivacy.FindUpstream(source.Url + "/Videos/" + item + "/stream?Static=true", new[] { source }));
        Assert.Null(FlexPrivacy.FindUpstream("https://different.invalid/jellyfin/Videos/" + item + "/stream", new[] { source }));
        Assert.Null(FlexPrivacy.FindUpstream("https://private-source.invalid/other/Videos/" + item + "/stream", new[] { source }));
        Assert.Null(FlexPrivacy.FindUpstream(source.Url + "/Plugins/Federation/DirectStream/" + item, new[] { source }));
        Assert.True(FlexPrivacy.IsPrivateHost(source.Url + "/anything", new[] { source }));
    }

    [Theory]
    [InlineData("video/x-matroska", true)]
    [InlineData("video/mp4", true)]
    [InlineData("application/octet-stream", true)]
    [InlineData("text/html", false)]
    [InlineData("application/vnd.apple.mpegurl", false)]
    [InlineData("video/x-mpegurl", false)]
    [InlineData("application/json", false)]
    public void OnlyRawMediaCanBeRelayed(string mediaType, bool allowed) => Assert.Equal(allowed, FlexPrivacy.IsRawMedia(mediaType));
}
