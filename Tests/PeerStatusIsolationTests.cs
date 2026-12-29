using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class PeerStatusIsolationTests
{
    private sealed class Peer(string publicInfo, bool installed = false) : HttpMessageHandler
    {
        public int Calls;
        public Action? Receiving;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            Receiving?.Invoke();
            return Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/Config", StringComparison.Ordinal)
                ? new HttpResponseMessage(installed ? HttpStatusCode.OK : HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(publicInfo) });
        }
    }

    private sealed class StalledInfo : HttpMessageHandler
    {
        private sealed class NoReply : System.IO.MemoryStream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return 0;
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/Config", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new NoReply()) });
    }

    [Fact]
    public async Task WaitingForAPublicIdentityBodyCannotHangTheSync()
    {
        var server = new RemoteServer { Id = Guid.NewGuid().ToString(), Url = "https://peer.invalid", Enabled = true };
        using var http = new HttpClient(new StalledInfo()) { BaseAddress = new Uri(server.Url) };
        using var client = new RemoteServerClient(server, NullLogger.Instance, http);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Assert.Equal(FederationPeerStatus.Unknown, await client.GetFederationPeerStatusAsync(stop.Token, TimeSpan.FromMilliseconds(50)));
        Assert.Null(await client.GetUserRulesAsync(stop.Token, TimeSpan.FromMilliseconds(50)));
        Assert.False(stop.IsCancellationRequested);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetFederationPeerStatusAsync(stop.Token));
    }

    [Fact]
    public async Task OneNegativeCheckPerFriendPerPlan()
    {
        var server = new RemoteServer { Id = Guid.NewGuid().ToString(), Url = "https://peer.invalid", Enabled = true };
        using var peer = new Peer(JsonSerializer.Serialize(new { ServerName = "Old", Version = "12.4.0", Id = Guid.NewGuid().ToString("N") }));
        using var http = new HttpClient(peer) { BaseAddress = new Uri(server.Url) };
        using var client = new RemoteServerClient(server, NullLogger.Instance, http);
        for (int round = 1; round <= 2; round++)
        {
            var plan = new RemoteServerClient.PeerCheck();
            for (int row = 0; row < 12; row++)
                Assert.Equal(FederationPeerStatus.NotInstalled, await plan.ReadAsync(client, default));
            Assert.Equal(2 * round, peer.Calls);
        }
    }

    [Theory]
    [InlineData("<html>sign in</html>")]
    [InlineData("{}")]
    [InlineData("")]
    [InlineData("{\"Version\":\"12.4.0\",\"ServerName\":\"unknown\"}")]
    public async Task AGenericSuccessDoesNotAuthorizeRemovingTheLibrary(string body)
    {
        var server = new RemoteServer { Id = Guid.NewGuid().ToString(), Url = "https://peer.invalid", Enabled = true };
        using var http = new HttpClient(new Peer(body)) { BaseAddress = new Uri(server.Url) };
        using var client = new RemoteServerClient(server, NullLogger.Instance, http);
        Assert.Equal(FederationPeerStatus.Unknown, await client.GetFederationPeerStatusAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplacingAFriendNeverReusesAnOldRemovalDecision(bool editDuringRequest)
    {
        using var plugin = new RealPluginInstance();
        var server = new RemoteServer { Id = Guid.NewGuid().ToString(), Url = "https://peer.invalid", Enabled = true };
        plugin.Configuration.RemoteServers.Add(server);
        using var old = new Peer(JsonSerializer.Serialize(new { ServerName = "Old", Version = "12.4.0", Id = Guid.NewGuid().ToString("N") }));
        using var before = new HttpClient(old) { BaseAddress = new Uri(server.Url) };
        using var original = new RemoteServerClient(server, NullLogger.Instance, before);
        void Replace() => server.Url = "https://new.invalid";
        if (editDuringRequest) old.Receiving = Replace;
        Assert.Equal(editDuringRequest ? FederationPeerStatus.Unknown : FederationPeerStatus.NotInstalled, await original.GetFederationPeerStatusAsync());
        Replace();
        using var peer = new Peer("", true);
        using var after = new HttpClient(peer) { BaseAddress = new Uri(server.Url) };
        using var replacement = new RemoteServerClient(server, NullLogger.Instance, after);
        for (var i = 0; i < 2; i++) Assert.Equal(FederationPeerStatus.Installed, await replacement.GetFederationPeerStatusAsync());
        Assert.Equal(1, peer.Calls);
    }
}
