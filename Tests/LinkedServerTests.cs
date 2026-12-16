using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public class LinkCodeTests
{
    // RFC 6238 appendix B, SHA-1, last six digits of the eight-digit values.
    [Theory]
    [InlineData(59L, "287082")]
    [InlineData(1111111109L, "081804")]
    [InlineData(1111111111L, "050471")]
    [InlineData(1234567890L, "005924")]
    [InlineData(2000000000L, "279037")]
    public void MatchesTheRfcTestVectors(long unixSeconds, string expected)
    {
        var secret = Encoding.ASCII.GetBytes("12345678901234567890");
        Assert.Equal(expected, LinkCode.At(secret, unixSeconds / LinkCode.StepSeconds));
    }

    [Fact]
    public void AcceptsTheCurrentAndThePreviousCode_Only()
    {
        var secret = LinkCode.NewSecret();
        var now = new DateTime(2026, 11, 11, 4, 0, 10, DateTimeKind.Utc);
        var step = LinkCode.Step(now);

        Assert.True(LinkCode.Matches(secret, LinkCode.At(secret, step), now));
        Assert.True(LinkCode.Matches(secret, LinkCode.At(secret, step - 1), now));
        Assert.False(LinkCode.Matches(secret, LinkCode.At(secret, step - 2), now));
        Assert.False(LinkCode.Matches(secret, LinkCode.At(secret, step + 1), now));
        Assert.True(LinkCode.Matches(secret, LinkCode.At(secret, step).Insert(3, " "), now));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("12a456")]
    [InlineData("١٢٣٤٥٦")]
    public void RejectsAnythingThatIsNotSixDigits(string? typed)
        => Assert.Null(LinkCode.Normalize(typed));

    [Fact]
    public void SecondsLeft_CountsDownWithinAStep()
    {
        Assert.Equal(30, LinkCode.SecondsLeft(new DateTime(2026, 11, 11, 4, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(1, LinkCode.SecondsLeft(new DateTime(2026, 11, 11, 4, 0, 29, DateTimeKind.Utc)));
    }
}

[Collection("PluginInstance")]
public sealed class LinkedServerServiceTests
{
    private static readonly DateTime Now = new(2026, 11, 11, 4, 0, 5, DateTimeKind.Utc);

    private sealed class Handler : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? Body, string? OwnerKey)> Calls { get; } = new();

        public Func<string, string?, (HttpStatusCode, string)> Answer { get; set; } = (_, _) => (HttpStatusCode.OK, "{\"ok\":true}");

        private Task _beforeReply = Task.CompletedTask;

        public TaskCompletionSource HoldReply()
        {
            var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _beforeReply = reply.Task;
            return reply;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            request.Headers.TryGetValues(RemoteServerClient.OwnerKeyHeader, out var keys);
            Calls.Add((request.Method, request.RequestUri!.AbsolutePath, body, keys?.FirstOrDefault()));
            var (status, text) = Answer(request.RequestUri!.AbsolutePath, body);
            await _beforeReply.WaitAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }
    }

    private static RemoteServer Friend(string name, string url = "https://friend.example.com") => new()
    {
        Id = Guid.NewGuid().ToString(),
        Name = name,
        Url = url,
        Kind = ServerKind.Jellyfin,
        Enabled = true,
        ApiKey = FederationTokenAuth.GenerateToken(),
        IssuedApiKey = FederationTokenAuth.GenerateToken(),
        FederationId = Guid.NewGuid().ToString()
    };

    private static RemoteServer LinkedPeer(PluginConfiguration config)
    {
        var linked = Friend("Linked");
        linked.Linked = true;
        linked.LinkKey = FederationTokenAuth.GenerateToken();
        linked.IssuedLinkKey = FederationTokenAuth.GenerateToken();
        config.RemoteServers.Add(linked);
        return linked;
    }

    private static (LinkedServerService Service, Handler Handler) NewService()
    {
        var handler = new Handler();
        var factory = new Mock<IRemoteServerClientFactory>();
        factory.Setup(f => f.GetClient(It.IsAny<RemoteServer>()))
            .Returns<RemoteServer>(s => new RemoteServerClient(s, NullLogger.Instance, new HttpClient(handler) { BaseAddress = new Uri(s.Url) }));
        var service = new LinkedServerService(NullLogger<LinkedServerService>.Instance, factory.Object)
        {
            UtcNow = () => Now,
            AfterImport = (_, _) => Task.CompletedTask
        };
        return (service, handler);
    }

    [Theory]
    [InlineData("https://friend.example.com", true)]
    [InlineData("http://friend.example.com", false)]
    [InlineData("http://192.168.1.20:8096", true)]
    [InlineData("http://100.77.1.2:8096", true)]
    [InlineData("http://jellyfin:8096", true)]
    [InlineData("http://media.lan:8096", true)]
    [InlineData("http://203.0.113.9:8096", false)]
    [InlineData("ftp://friend.example.com", false)]
    public void KeysOnlyTravelOverHttpsOrPrivateAddresses(string url, bool ok)
        => Assert.Equal(ok, LinkedServerService.TransportIsPrivate(url));

    [Fact]
    public void OnlyADirectFullyConnectedJellyfinFriendCanBeLinked()
    {
        Assert.Null(LinkedServerService.CannotLink(Friend("A")));
        Assert.NotNull(LinkedServerService.CannotLink(null));
        var plex = Friend("P"); plex.Kind = ServerKind.Plex;
        Assert.NotNull(LinkedServerService.CannotLink(plex));
        var through = Friend("T"); through.ViaLinkedServerId = "x";
        Assert.NotNull(LinkedServerService.CannotLink(through));
        var paired = Friend("Q"); paired.Paired = true;
        Assert.NotNull(LinkedServerService.CannotLink(paired));
        var off = Friend("O"); off.Enabled = false;
        Assert.NotNull(LinkedServerService.CannotLink(off));
        var plain = Friend("H", "http://friend.example.com");
        Assert.Contains("https", LinkedServerService.CannotLink(plain)!);
    }

    [Fact]
    public async Task BothCodesMustBeAccepted_ThenTheLinkIsMadeWithTwoFreshKeys()
    {
        using var plugin = new RealPluginInstance();
        var friend = Friend("B");
        Plugin.Instance!.Configuration.RemoteServers.Add(friend);
        var (service, handler) = NewService();
        handler.Answer = (path, _) => path.EndsWith("/Friends", StringComparison.Ordinal) ? (HttpStatusCode.OK, "[]") : (HttpStatusCode.OK, "{\"ok\":true}");

        // Without clicking Link here first, neither a peer's entry nor ours counts.
        Assert.Equal("not-started", service.PeerVerify(friend, new LinkVerifyBody { Code = "123456", Key = FederationTokenAuth.GenerateToken() }).Error);
        Assert.False((await service.EnterCodeAsync(friend.Id, "123456", CancellationToken.None)).Ok);

        Assert.True((await service.StartAsync(friend.Id, CancellationToken.None)).Ok);
        Assert.Contains(handler.Calls, c => c.Path.EndsWith("/Peer/Linked/Request", StringComparison.Ordinal));
        var status = Assert.Single(service.Status());
        Assert.Matches("^[0-9]{6}$", status.Code);
        Assert.False(status.Linked);

        // Our admin types the friend's code; the friend accepts it.
        var mine = await service.EnterCodeAsync(friend.Id, "654321", CancellationToken.None);
        Assert.True(mine.Ok);
        Assert.False(friend.Linked);
        var sent = handler.Calls.Last(c => c.Path.EndsWith("/Peer/Linked/Verify", StringComparison.Ordinal));
        Assert.Contains("654321", sent.Body);

        // The friend's admin types our code.
        var theirKey = FederationTokenAuth.GenerateToken();
        var answer = service.PeerVerify(friend, new LinkVerifyBody { Code = status.Code, Key = theirKey });
        Assert.True(answer.Ok);
        Assert.True(answer.Linked);
        Assert.True(friend.Linked);
        Assert.Equal(theirKey, friend.LinkKey);
        Assert.Equal(64, friend.IssuedLinkKey.Length);
        Assert.Contains(friend.IssuedLinkKey, sent.Body);
        Assert.NotEqual(friend.ApiKey, friend.IssuedLinkKey);
        Assert.NotEqual(friend.IssuedApiKey, friend.IssuedLinkKey);
        Assert.True(LinkedServerService.IsLinkedCaller(friend, friend.IssuedLinkKey));
        Assert.False(LinkedServerService.IsLinkedCaller(friend, friend.IssuedApiKey));
        Assert.False(LinkedServerService.IsLinkedCaller(friend, null));
    }

    [Fact]
    public async Task FiveWrongCodes_StopTheLink()
    {
        using var plugin = new RealPluginInstance();
        var friend = Friend("B");
        Plugin.Instance!.Configuration.RemoteServers.Add(friend);
        var (service, _) = NewService();
        await service.StartAsync(friend.Id, CancellationToken.None);
        var right = service.Status().Single().Code!;
        var wrong = right == "000000" ? "111111" : "000000";

        for (var i = 1; i < LinkedServerService.MaxAttempts; i++)
        {
            Assert.Equal("wrong-code", service.PeerVerify(friend, new LinkVerifyBody { Code = wrong, Key = FederationTokenAuth.GenerateToken() }).Error);
        }

        Assert.Equal("too-many", service.PeerVerify(friend, new LinkVerifyBody { Code = wrong, Key = FederationTokenAuth.GenerateToken() }).Error);
        Assert.Equal("not-started", service.PeerVerify(friend, new LinkVerifyBody { Code = right, Key = FederationTokenAuth.GenerateToken() }).Error);
        Assert.False(friend.Linked);
    }

    [Fact]
    public async Task AStartedLinkExpires()
    {
        using var plugin = new RealPluginInstance();
        var friend = Friend("B");
        Plugin.Instance!.Configuration.RemoteServers.Add(friend);
        var (service, _) = NewService();
        var clock = Now;
        service.UtcNow = () => clock;
        await service.StartAsync(friend.Id, CancellationToken.None);
        var code = service.Status().Single().Code!;

        clock = Now + LinkedServerService.PendingLifetime + TimeSpan.FromSeconds(1);
        Assert.Equal("not-started", service.PeerVerify(friend, new LinkVerifyBody { Code = code, Key = FederationTokenAuth.GenerateToken() }).Error);
    }

    [Fact]
    public void NativeExport_RequiresThisLinksLentFriend_AndNeverOverridesEvenADisabledDirectFriend()
    {
        var config = new PluginConfiguration();
        var link = LinkedPeer(config);
        var friend = Friend("C", "https://c.example");
        friend.ViaLinkedServerId = link.Id;
        config.RemoteServers.Add(friend);
        RemoteServer? Recipient() => Api.FederationController.LentRecipient(config, link, friend.FederationId);
        Assert.Same(friend, Recipient());
        link.LinkCatalogPeer = LinkCatalogDirection.OnlyTheirsComes;
        Assert.Null(Recipient());
        link.LinkCatalogPeer = null;
        friend.ViaLinkedServerId = "elsewhere";
        Assert.Null(Recipient());
        friend.ViaLinkedServerId = link.Id;
        var direct = Friend("Direct", "https://C.example/");
        direct.Enabled = false;
        config.RemoteServers.Add(direct);
        Assert.Null(Recipient());
        direct.Url = "https://new.example";
        direct.FederationId = Guid.Parse(friend.FederationId).ToString("N");
        Assert.Null(Recipient());
    }

    [Fact]
    public void Export_GivesOwnDirectFriendsAndTheirLibraries_NeverTheCallerChainsOrPairedFriends()
    {
        using var plugin = new RealPluginInstance();
        var config = Plugin.Instance!.Configuration;
        var linked = Friend("Linked"); linked.Linked = true;
        var c = Friend("C");
        var through = Friend("Through"); through.ViaLinkedServerId = linked.Id;
        var paired = Friend("Paired"); paired.Paired = true;
        var off = Friend("Off"); off.Enabled = false;
        var plex = Friend("Plex"); plex.Kind = ServerKind.Plex;
        config.RemoteServers.AddRange(new[] { linked, c, through, paired, off, plex });
        config.LibraryMappings.Add(new LibraryMapping
        {
            LocalLibraryName = "Shows", MediaType = "Series", Enabled = true,
            RemoteLibrarySources = new List<RemoteLibrarySource> { new() { ServerId = c.Id, RemoteLibraryId = "lib-tv", RemoteLibraryName = "TV" } }
        });

        var export = LinkedServerService.Export(linked);

        var only = Assert.Single(export);
        Assert.Equal(c.FederationId, only.FederationId);
        Assert.Equal(c.ApiKey, only.Key);
        Assert.Equal("lib-tv", Assert.Single(only.Libraries!).Id);
        Assert.Equal("Series", only.Libraries![0].MediaType);
    }

    [Fact]
    public async Task Import_AddsUpdatesAndRemovesFriendsThroughTheLink_DirectFriendsWin()
    {
        using var plugin = new RealPluginInstance();
        var config = Plugin.Instance!.Configuration;
        config.LocalFederationId = "self";
        var linked = Friend("Linked"); linked.Linked = true;
        var direct = Friend("Direct");
        config.RemoteServers.AddRange(new[] { linked, direct });
        var (service, _) = NewService();

        var c = new LinkedFriend { FederationId = "fed-c", Name = "C", Url = "https://c.example.com", Key = new string('a', 64), Libraries = new() { new LinkedLibrary { Id = "m1", Name = "Films", MediaType = "Movie" } } };
        var asDirect = new LinkedFriend { FederationId = direct.FederationId, Name = "Direct", Url = direct.Url, Key = new string('b', 64) };
        var self = new LinkedFriend { FederationId = "self", Name = "Me", Url = "https://me.example.com", Key = new string('c', 64) };

        Assert.Equal(1, await service.ApplyAsync(linked, new[] { c, asDirect, self }, CancellationToken.None));
        var row = Assert.Single(config.RemoteServers, s => s.IsThroughLink);
        Assert.Equal(linked.Id, row.ViaLinkedServerId);
        Assert.Equal("fed-c", row.FederationId);
        Assert.Equal(c.Key, row.ApiKey);
        Assert.Empty(row.IssuedApiKey);
        var mapping = Assert.Single(config.LibraryMappings);
        Assert.Equal("Movie", mapping.MediaType);
        Assert.Contains(mapping.RemoteLibrarySources, s => s.ServerId == row.Id && s.RemoteLibraryId == "m1");
        Assert.Equal(direct.ApiKey, config.RemoteServers.Single(s => s.Id == direct.Id).ApiKey);

        // Same list again: nothing changes. A new key: updated in place.
        Assert.Equal(0, await service.ApplyAsync(linked, new[] { c }, CancellationToken.None));
        c.Key = new string('d', 64);
        Assert.Equal(1, await service.ApplyAsync(linked, new[] { c }, CancellationToken.None));
        Assert.Equal(c.Key, config.RemoteServers.Single(s => s.Id == row.Id).ApiKey);

        // Gone from the linked server: gone here, with its library.
        Assert.Equal(1, await service.ApplyAsync(linked, Array.Empty<LinkedFriend>(), CancellationToken.None));
        Assert.DoesNotContain(config.RemoteServers, s => s.IsThroughLink);
        Assert.DoesNotContain(mapping.RemoteLibrarySources, s => s.ServerId == row.Id);
    }

    [Fact]
    public async Task RefreshStatus_ReplyAfterUnlinkCannotRestorePeerState()
    {
        using var plugin = new RealPluginInstance();
        var linked = LinkedPeer(plugin.Configuration);
        var (service, handler) = NewService();
        var reply = handler.HoldReply();
        handler.Answer = (_, _) => (HttpStatusCode.OK, "{\"direction\":2}");
        var refresh = service.RefreshStatusAsync(linked, CancellationToken.None);
        Assert.Single(handler.Calls);
        await service.PeerRemovedAsync(linked, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        reply.SetResult();

        Assert.Null(await refresh);
        Assert.Null(linked.LinkCatalogPeer);
        Assert.False(service.PeerStatus.ContainsKey(linked.Id));
    }

    [Fact]
    public async Task Import_ReplyAfterPeerUnlinkCannotRestoreFriendsOrLibraries()
    {
        using var plugin = new RealPluginInstance();
        var config = plugin.Configuration;
        var linked = LinkedPeer(config);
        var (service, handler) = NewService();
        handler.Answer = (_, _) => (HttpStatusCode.OK, """
            [{"federationId":"fed-c","url":"https://c.example.com","key":"friend-key","libraries":[{"id":"m1","mediaType":"Movie"}]}]
            """);
        Assert.Equal(1, await service.ImportFromAsync(linked, CancellationToken.None));
        var mapping = Assert.Single(config.LibraryMappings);
        Assert.Single(mapping.RemoteLibrarySources);

        var reply = handler.HoldReply();
        var refresh = service.ImportFromAsync(linked, CancellationToken.None);
        Assert.Equal(2, handler.Calls.Count);
        await service.PeerRemovedAsync(linked, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        reply.SetResult();

        Assert.Equal(-1, await refresh);
        Assert.Same(linked, Assert.Single(config.RemoteServers));
        Assert.Empty(mapping.RemoteLibrarySources);
        Assert.Empty(mapping.RemoteServerIds);
    }

    [Fact]
    public async Task Import_RechecksLiveLinkAfterWaitingToApply()
    {
        using var plugin = new RealPluginInstance();
        var config = plugin.Configuration;
        var linked = LinkedPeer(config);
        var (service, handler) = NewService();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.AfterImport = (_, _) => release.Task;
        var first = service.ApplyAsync(linked, new[]
        {
            new LinkedFriend { FederationId = "fed-c", Url = "https://c.example.com", Key = "friend-key" }
        }, CancellationToken.None);
        var row = Assert.Single(config.RemoteServers, s => s.IsThroughLink);

        // The empty reply has arrived but is queued behind the first apply.
        handler.Answer = (_, _) => (HttpStatusCode.OK, "[]");
        var queued = service.ImportFromAsync(linked, CancellationToken.None);
        Assert.Single(handler.Calls);
        Assert.False(queued.IsCompleted);
        linked.Enabled = false;
        release.SetResult();

        Assert.Equal(1, await first);
        Assert.Equal(-1, await queued);
        Assert.Contains(row, config.RemoteServers);
    }

    [Fact]
    public async Task Import_ReplyFromPreviousLinkCannotPruneNewLinksFriends()
    {
        using var plugin = new RealPluginInstance();
        var linked = LinkedPeer(plugin.Configuration);
        var (service, handler) = NewService();
        var reply = handler.HoldReply();
        handler.Answer = (_, _) => (HttpStatusCode.OK, "[]");
        var refresh = service.ImportFromAsync(linked, CancellationToken.None);
        Assert.Single(handler.Calls);
        await service.PeerRemovedAsync(linked, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // A new handshake reuses this same mutable row, but not the link keys.
        linked.Linked = true;
        linked.LinkKey = FederationTokenAuth.GenerateToken();
        linked.IssuedLinkKey = FederationTokenAuth.GenerateToken();
        var current = Friend("Current", "https://current.example.com");
        current.ViaLinkedServerId = linked.Id;
        plugin.Configuration.RemoteServers.Add(current);
        reply.SetResult();

        Assert.Equal(-1, await refresh);
        Assert.Contains(current, plugin.Configuration.RemoteServers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unlink_CancellationAfterRemoveRevokesOnlyTheOriginalLink(bool relinked)
    {
        using var plugin = new RealPluginInstance();
        using var request = new CancellationTokenSource();
        var config = plugin.Configuration;
        var linked = LinkedPeer(config);
        var (service, handler) = NewService();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.AfterImport = (_, _) => release.Task;
        var importing = service.ApplyAsync(linked, new[]
        {
            new LinkedFriend { FederationId = "fed-c", Url = "https://c.example.com", Key = "friend-key" }
        }, CancellationToken.None);
        var row = Assert.Single(config.RemoteServers, s => s.IsThroughLink);

        // The peer replies synchronously, but applying the removal must wait for import.
        var unlink = service.UnlinkAsync(linked.Id, request.Token);
        Assert.EndsWith("/Peer/Linked/Remove", Assert.Single(handler.Calls).Path);
        Assert.False(unlink.IsCompleted);
        request.Cancel();
        if (relinked)
        {
            linked.LinkKey = FederationTokenAuth.GenerateToken();
            linked.IssuedLinkKey = FederationTokenAuth.GenerateToken();
        }

        var key = linked.LinkKey;
        var issued = linked.IssuedLinkKey;
        release.SetResult();
        await importing;
        var result = await unlink.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(!relinked, result.Ok);
        Assert.Equal(relinked, linked.Linked);
        Assert.Equal(relinked ? key : string.Empty, linked.LinkKey);
        Assert.Equal(relinked ? issued : string.Empty, linked.IssuedLinkKey);
        Assert.Equal(relinked, config.RemoteServers.Contains(row));
        Assert.Contains(linked, config.RemoteServers);
    }

    [Fact]
    public async Task Unlink_RevokesTheLiveLinkWhenConfigReplacedTheRowDuringRemove()
    {
        using var plugin = new RealPluginInstance();
        var linked = LinkedPeer(plugin.Configuration);
        var (service, handler) = NewService();
        var reply = handler.HoldReply();
        var unlink = service.UnlinkAsync(linked.Id, CancellationToken.None);
        Assert.Single(handler.Calls);

        var current = Friend("Updated");
        current.Id = linked.Id;
        current.FederationId = linked.FederationId;
        current.Linked = true;
        current.LinkKey = linked.LinkKey;
        current.IssuedLinkKey = linked.IssuedLinkKey;
        plugin.Configuration.RemoteServers[0] = current;
        reply.SetResult();

        Assert.True((await unlink).Ok);
        Assert.False(current.Linked);
        Assert.Empty(current.LinkKey);
        Assert.Empty(current.IssuedLinkKey);
    }

    [Fact]
    public async Task Unlink_TellsTheOtherServerAndDropsTheFriendsThroughIt_ButKeepsTheFriendship()
    {
        using var plugin = new RealPluginInstance();
        var config = Plugin.Instance!.Configuration;
        var linked = Friend("Linked"); linked.Linked = true; linked.LinkKey = new string('e', 64); linked.IssuedLinkKey = new string('f', 64);
        config.RemoteServers.Add(linked);
        var (service, handler) = NewService();
        await service.ApplyAsync(linked, new[] { new LinkedFriend { FederationId = "fed-c", Name = "C", Url = "https://c.example.com", Key = new string('a', 64) } }, CancellationToken.None);

        var (ok, _) = await service.UnlinkAsync(linked.Id, CancellationToken.None);

        Assert.True(ok);
        var call = Assert.Single(handler.Calls, c => c.Path.EndsWith("/Peer/Linked/Remove", StringComparison.Ordinal));
        Assert.Equal(new string('e', 64), call.OwnerKey);
        Assert.False(linked.Linked);
        Assert.Empty(linked.LinkKey);
        Assert.Empty(linked.IssuedLinkKey);
        Assert.Contains(linked, config.RemoteServers);
        Assert.DoesNotContain(config.RemoteServers, s => s.IsThroughLink);
    }

    [Fact]
    public async Task AFriendThroughTheLink_IsSentOnlyConversionControl_NeverFriendshipMessages()
    {
        var handler = new Handler();
        var through = Friend("C"); through.ViaLinkedServerId = "linked";
        var client = new RemoteServerClient(through, NullLogger.Instance, new HttpClient(handler) { BaseAddress = new Uri(through.Url) });

        Assert.Equal(0, await client.PostPeerAsync("Viewers", new { }));
        Assert.Equal(0, await client.PostPeerAsync("Party/Announce", new { }));
        Assert.Equal(0, (await client.PostPeerForJsonAsync<LinkAnswer>("DirectLink/Offer", new { })).Status);
        Assert.False(await client.NotifyCatalogChangedAsync());
        Assert.Equal(0, (await client.SendLinkAsync<LinkAnswer>(HttpMethod.Get, "Friends", null, "x")).Status);
        Assert.Empty(handler.Calls);

        Assert.Equal(200, await client.PostPeerAsync("PlayControl", new { }));
        Assert.Single(handler.Calls);
    }
}
