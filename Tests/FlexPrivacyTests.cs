using System;
using System.Text.Json;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class FlexPrivacyTests
{
    [Fact]
    public async System.Threading.Tasks.Task ProtectedFlex_DeniesPlaintextAndInvalidProxyInsteadOfFallingBack()
    {
        using var invalid = FlexTransport.Create("not a URL");
        await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(() => invalid.GetAsync("https://fixture.invalid/"));
        using var restricted = FlexTransport.Create("http://127.0.0.1:1");
        var denied = await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(() => restricted.GetAsync("http://127.0.0.1/"));
        Assert.Contains("HTTPS", denied.Message);
    }

    [Fact]
    public async System.Threading.Tasks.Task ProtectedFlex_ApiAndMediaUseConnectWithoutUserHeaders()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        using var client = FlexTransport.Create("http://" + listener.LocalEndpoint);
        using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, "https://media.invalid/Videos/sample/stream");
        request.Headers.TryAddWithoutValidation("Authorization", "fixture-private-value");
        var pending = client.SendAsync(request, timeout.Token);
        using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
        using var stream = connection.GetStream();
        using var reader = new System.IO.StreamReader(stream);
        Assert.Equal("CONNECT media.invalid:443 HTTP/1.1", await reader.ReadLineAsync(timeout.Token));
        while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 } line)
            Assert.DoesNotContain("fixture-private-value", line);
        await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), timeout.Token);
        await Assert.ThrowsAsync<System.Net.Http.HttpRequestException>(() => pending);
    }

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
