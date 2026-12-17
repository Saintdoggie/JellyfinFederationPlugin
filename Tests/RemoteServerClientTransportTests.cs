using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class RemoteServerClientTransportTests
{
    private static HttpClient Transport(RemoteServerClient client)
        => ((BoundedHttpClient)typeof(RemoteServerClient).GetField("_httpClient", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(client)!).InnerClient;

    private static RemoteServer Friend(string id) => new()
    {
        Id = id, Url = "https://original.invalid", ApiKey = "outgoing", IssuedApiKey = "incoming"
    };

    private static void AssertTransport(RemoteServer row, HttpClient http)
    {
        Assert.Equal(new Uri(row.Url), http.BaseAddress);
        Assert.Equal(row.ApiKey, Assert.Single(http.DefaultRequestHeaders.GetValues(FederationTokenAuth.Header)));
        Assert.False(http.DefaultRequestHeaders.Contains("X-Emby-Token"));
    }

    [Theory]
    [InlineData("url")]
    [InlineData("outgoing")]
    [InlineData("incoming")]
    public void LateSyncCannotRepopulateOrDisplaceTheReplacementPool(string changed)
    {
        using var plugin = new RealPluginInstance();
        using var factory = new RemoteServerClientFactory(NullLoggerFactory.Instance);
        var old = Friend(Guid.NewGuid().ToString("N"));
        plugin.Configuration.RemoteServers.Add(old);
        var inUse = factory.GetClient(old);
        var replacement = Friend(old.Id);
        if (changed == "url") replacement.Url = "https://replacement.invalid";
        if (changed == "outgoing") replacement.ApiKey = "new";
        if (changed == "incoming") replacement.IssuedApiKey = "new";
        plugin.Configuration.RemoteServers[0] = replacement;
        factory.Invalidate(old.Id);
        var stale = factory.GetClient(old);
        var current = factory.GetClient(old.Id)!;
        AssertTransport(replacement, Transport(current));
        Assert.NotSame(Transport(stale), Transport(current));
        Assert.True(current.CurrentPairing);
        Assert.False(stale.CurrentPairing);
        Assert.False(inUse.CurrentPairing);
        AssertTransport(old, Transport(factory.GetClient(old)));
        Assert.Same(Transport(current), Transport(factory.GetClient(replacement)));
        Transport(inUse).CancelPendingRequests(); // retirement must not dispose active handlers
    }

    [Fact]
    public void ReuseChecksTheActualTransportEvenWithoutAnInvalidation()
    {
        using var plugin = new RealPluginInstance();
        using var factory = new RemoteServerClientFactory(NullLoggerFactory.Instance);
        var row = Friend(Guid.NewGuid().ToString("N"));
        plugin.Configuration.RemoteServers.Add(row);
        var first = factory.GetClient(row);
        var alias = Friend(row.Id);
        alias.Name = "another display name";
        Assert.Same(Transport(first), Transport(factory.GetClient(alias)));
        row.ApiKey = "rotated";
        Assert.False(first.CurrentPairing);
        var next = factory.GetClient(row);
        AssertTransport(row, Transport(next));
        Assert.NotSame(Transport(first), Transport(next));
        Assert.True(next.CurrentPairing);
    }

    private static (RemoteServer Owner, RemoteServer Lender) Borrow(RealPluginInstance plugin)
    {
        var lender = Friend(Guid.NewGuid().ToString("N"));
        lender.Url = "https://lender.invalid";
        lender.Linked = true;
        lender.LinkKey = "link";
        lender.IssuedLinkKey = "issued";
        var owner = Friend(Guid.NewGuid().ToString("N"));
        owner.IssuedApiKey = string.Empty;
        owner.ViaLinkedServerId = lender.Id;
        plugin.Configuration.RemoteServers.AddRange([lender, owner]);
        return (owner, lender);
    }

    [Theory]
    [InlineData("session")]
    [InlineData("batch")]
    [InlineData("single")]
    public async Task LenderOnlyRotationInvalidatesUnderlyingGrants(string kind)
    {
        using var plugin = new RealPluginInstance();
        var (owner, lender) = Borrow(plugin);
        var handler = new Grants();
        using var http = new HttpClient(handler) { BaseAddress = new Uri(owner.Url) };
        using var old = new RemoteServerClient(owner, NullLogger.Instance, http);
        async Task<string?> Mint(RemoteServerClient client) => kind switch
        {
            "session" => await client.GetOrRegisterUserSessionTokenAsync("viewer", null),
            "batch" => (await client.GetImageTokensAsync(["poster"], default, "viewer")).GetValueOrDefault("poster"),
            _ => (await client.GetImageTokenAsync("poster", default, "viewer")).Token
        };
        Assert.Equal("old", await Mint(old));
        Assert.Equal("old", await Mint(old));
        Assert.Equal(1, handler.Calls);
        lender.IssuedLinkKey = "rotated";
        handler.Token = "new";
        using var fresh = new RemoteServerClient(owner, NullLogger.Instance, http);
        Assert.Equal("new", await Mint(fresh));
        Assert.Null(await Mint(old));
        Assert.Equal("new", await Mint(fresh));
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("expired")]
    [InlineData("missing")]
    [InlineData("circular")]
    [InlineData("unlinked")]
    public async Task BorrowedGrantsRequireAnActiveDirectLenderBeforeAndAfterMint(string change)
    {
        using var plugin = new RealPluginInstance();
        var (owner, lender) = Borrow(plugin);
        var handler = new Grants();
        using var http = new HttpClient(handler) { BaseAddress = new Uri(owner.Url) };
        using var old = new RemoteServerClient(owner, NullLogger.Instance, http);
        handler.OnRequest = () =>
        {
            switch (change)
            {
                case "disabled": lender.Enabled = false; break;
                case "expired": lender.Privacy.ExpiresUtc = DateTime.UtcNow.AddMinutes(-1); break;
                case "missing": plugin.Configuration.RemoteServers.Remove(lender); break;
                case "circular": lender.ViaLinkedServerId = owner.Id; break;
                case "unlinked": lender.Linked = false; break;
            }
        };
        Assert.Null(await old.GetOrRegisterUserSessionTokenAsync("viewer", null));
        using var fresh = new RemoteServerClient(owner, NullLogger.Instance, http);
        Assert.Null((await fresh.GetPlaybackTokenAsync("movie")).Token);
        Assert.Empty(await fresh.GetImageTokensAsync(["poster"]));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task EditedRowCannotReuseOldMetadataOrElevateABorrowedTransport()
    {
        using var plugin = new RealPluginInstance();
        var (owner, _) = Borrow(plugin);
        var handler = new Grants();
        using var http = new HttpClient(handler) { BaseAddress = new Uri(owner.Url) };
        using var client = new RemoteServerClient(owner, NullLogger.Instance, http);
        Assert.NotNull(await client.GetPlaybackInfoAsync("movie"));
        owner.ViaLinkedServerId = string.Empty;
        owner.IssuedApiKey = "incoming";
        Assert.False(await client.RecheckNativeAccessAsync(Guid.NewGuid(), Guid.NewGuid(), FriendAccessPurpose.Playback, null, default));
        Assert.Null(await client.GetPlaybackInfoAsync("movie"));
        Assert.False(await client.NotifyCatalogChangedAsync());
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetachedClientCannotReturnOrReissuePendingDownloadCredential(bool device)
    {
        using var plugin = new RealPluginInstance();
        var owner = Friend(Guid.NewGuid().ToString("N"));
        plugin.Configuration.RemoteServers.Add(owner);
        var handler = new Grants { Purpose = "Download", OnRequest = () =>
        {
            var replacement = Friend(owner.Id);
            replacement.ApiKey = "replacement";
            plugin.Configuration.RemoteServers[0] = replacement;
        } };
        using var http = new HttpClient(handler) { BaseAddress = new Uri(owner.Url) };
        using var client = new RemoteServerClient(owner, NullLogger.Instance, http);
        async Task<string?> Mint() => device
            ? (await client.GetDeviceDownloadTokenAsync("movie", "viewer", null)).Token
            : (await client.GetDownloadTokenAsync("movie", false)).Token;
        Assert.Null(await Mint());
        Assert.Null(await Mint());
        Assert.Equal(1, handler.Calls);
    }

    private sealed class Grants : HttpMessageHandler
    {
        internal string Token = "old";
        internal string Purpose = "Image";
        internal int Calls;
        internal Action? OnRequest;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            OnRequest?.Invoke();
            var body = request.Method == HttpMethod.Get
                ? """{"MediaSources":[{"Id":"movie","Container":"mp4"}]}"""
                : JsonSerializer.Serialize(new { Token, Purpose, Tokens = new[] { new { ItemId = "poster", Token } } });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    [Fact]
    public void ConcurrentInvalidationNeverMixesWrapperAndTransport()
    {
        using var plugin = new RealPluginInstance();
        using var factory = new RemoteServerClientFactory(NullLoggerFactory.Instance);
        var old = Friend(Guid.NewGuid().ToString("N"));
        var live = Friend(old.Id);
        live.ApiKey = "replacement";
        plugin.Configuration.RemoteServers.Add(live);
        Parallel.For(0, 64, i =>
        {
            if (i % 4 == 0) factory.InvalidateAll();
            else if (i % 4 == 1) factory.Invalidate(old.Id);
            var row = i % 2 == 0 ? old : live;
            var client = factory.GetClient(row);
            AssertTransport(row, Transport(client));
            Assert.Equal(row == live, client.CurrentPairing);
        });
        AssertTransport(live, Transport(factory.GetClient(live.Id)!));
    }
}
