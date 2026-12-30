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

        public string Attempt { get; } = Guid.NewGuid().ToString("N");
        public Func<string, string?, (HttpStatusCode, string)> Answer { get; set; }

        public Handler()
        {
            Answer = (path, _) => path.EndsWith("/Friends", StringComparison.Ordinal)
                ? (HttpStatusCode.OK, "[]")
                : (HttpStatusCode.OK, System.Text.Json.JsonSerializer.Serialize(new { ok = true, attempt = Attempt }));
        }

        public TaskCompletionSource? VerificationSent { get; set; }
        public Task DeliverVerification { get; set; } = Task.CompletedTask;
        private Task _beforeReply = Task.CompletedTask;

        public TaskCompletionSource HoldReply()
        {
            var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _beforeReply = reply.Task;
            return reply;
        }

        public void AllowNewReplies() => _beforeReply = Task.CompletedTask;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            request.Headers.TryGetValues(RemoteServerClient.OwnerKeyHeader, out var keys);
            Calls.Add((request.Method, request.RequestUri!.AbsolutePath, body, keys?.FirstOrDefault()));
            if (request.RequestUri!.AbsolutePath.EndsWith("/Verify", StringComparison.Ordinal))
            {
                VerificationSent?.TrySetResult();
                await DeliverVerification.WaitAsync(cancellationToken);
            }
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

    [Fact]
    public async Task StopCancelsPendingLinkedRefreshBeforeImport()
    {
        using var plugin = new RealPluginInstance();
        LinkedPeer(plugin.Configuration);
        var (service, handler) = NewService();
        using var cleanup = service;
        var hold = handler.HoldReply();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Answer = (_, _) => { entered.TrySetResult(); return (HttpStatusCode.OK, "{}"); };
        service.InitialRefreshDelay = TimeSpan.Zero;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            await service.StartAsync(default);
            await entered.Task.WaitAsync(stop.Token);
            await service.StopAsync(stop.Token);
            Assert.True(service.ExecuteTask!.IsCompleted);
            Assert.Single(handler.Calls);
        }
        finally { hold.TrySetResult(); }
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
        var standard = handler.Answer;
        handler.Answer = (path, body) =>
        {
            if (!path.EndsWith("/Confirm", StringComparison.Ordinal)) return standard(path, body);
            var message = System.Text.Json.JsonSerializer.Deserialize<LinkFinal>(body!, System.Text.Json.JsonSerializerOptions.Web)!;
            var current = Assert.Single(Plugin.Instance!.Configuration.RemoteServers);
            Assert.True(service.PeerWitness(current, message).Ok);
            return (HttpStatusCode.OK, System.Text.Json.JsonSerializer.Serialize(new { ok = true, linked = true, attempt = handler.Attempt }));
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

    [Theory]
    [InlineData("replace")]
    [InlineData("change")]
    [InlineData("cancel")]
    public async Task LinkVerificationDoesNotCommitAcrossAChangedPairingOrCancellation(string change)
    {
        using var plugin = new RealPluginInstance();
        var friend = Friend("B");
        plugin.Configuration.RemoteServers.Add(friend);
        var (service, handler) = NewService();
        Assert.True((await service.StartAsync(friend.Id, default)).Ok);
        var incoming = new LinkVerifyBody { Attempt = handler.Attempt, Code = Assert.Single(service.Status()).Code, Key = FederationTokenAuth.GenerateToken() };
        Assert.True(service.PeerVerify(friend, incoming).Ok);
        var release = handler.HoldReply();
        var verifying = service.EnterCodeAsync(friend.Id, "654321", default);
        Assert.False(verifying.IsCompleted);
        if (change == "replace") plugin.Configuration.RemoteServers[0] = friend.WithEndpoint("https://new.example", FederationTokenAuth.GenerateToken());
        else if (change == "change") friend.Url = "https://new.example";
        else service.Cancel(friend.Id);
        release.TrySetResult();
        Assert.False((await verifying).Ok);
        Assert.False(friend.Linked);
        Assert.False(Assert.Single(plugin.Configuration.RemoteServers).Linked);
        Assert.False(service.PeerVerify(plugin.Configuration.RemoteServers[0], incoming).Ok);
    }

    [Theory]
    [InlineData("rotate")]
    [InlineData("restart")]
    [InlineData("expire")]
    public async Task LinkVerificationResultCannotConsumeANewerOrInvalidAttempt(string change)
    {
        using var plugin = new RealPluginInstance();
        var friend = Friend("B");
        plugin.Configuration.RemoteServers.Add(friend);
        var (service, handler) = NewService();
        Assert.True((await service.StartAsync(friend.Id, default)).Ok);
        var incoming = new LinkVerifyBody { Attempt = handler.Attempt, Code = Assert.Single(service.Status()).Code, Key = FederationTokenAuth.GenerateToken() };
        Assert.True(service.PeerVerify(friend, incoming).Ok);
        var release = handler.HoldReply();
        var stale = service.EnterCodeAsync(friend.Id, "654321", default);
        Assert.False(stale.IsCompleted);
        Task<(bool Ok, string Message)>? newer = null;
        if (change == "rotate") friend.IssuedApiKey = FederationTokenAuth.GenerateToken();
        else if (change == "expire") service.UtcNow = () => Now.AddDays(1);
        else newer = service.StartAsync(friend.Id, default);
        release.TrySetResult();
        Assert.False((await stale).Ok);
        Assert.False(friend.Linked);
        if (newer != null)
        {
            Assert.True((await newer).Ok);
            Assert.NotNull(Assert.Single(service.Status()).Code);
        }
        else Assert.Empty(service.Status());
    }

    [Fact]
    public async Task PendingLinkDoesNotCarryTheOtherSidesApprovalToTheNewEndpoint()
    {
        using var plugin = new RealPluginInstance();
        var friend = Friend("B");
        plugin.Configuration.RemoteServers.Add(friend);
        var (service, handler) = NewService();
        Assert.True((await service.StartAsync(friend.Id, default)).Ok);
        var approved = new LinkVerifyBody { Attempt = handler.Attempt, Code = Assert.Single(service.Status()).Code, Key = FederationTokenAuth.GenerateToken() };
        Assert.True(service.PeerVerify(friend, approved).Ok);
        plugin.Configuration.RemoteServers[0] = friend.WithEndpoint("https://new.example", FederationTokenAuth.GenerateToken());
        Assert.False((await service.EnterCodeAsync(friend.Id, "654321", default)).Ok);
        Assert.Single(handler.Calls);
        Assert.Empty(service.Status());
        Assert.False(plugin.Configuration.RemoteServers[0].Linked);
    }

    private sealed class LinkWire
    {
        public bool DropRequest { get; set; }
        public bool DropConfirm { get; set; }
        public bool LoseAcknowledgement { get; set; }
        public bool DropWitness { get; set; }

        public LinkWire(LinkedServerService a, LinkedServerService b, Handler outboundA, Handler outboundB,
            RemoteServer bOnA, RemoteServer aOnB)
        {
            outboundA.Answer = (path, body) => Answer(b, aOnB, path, body);
            outboundB.Answer = (path, body) => Answer(a, bOnA, path, body);
        }

        private (HttpStatusCode, string) Answer(LinkedServerService remote, RemoteServer caller, string path, string? body)
        {
            if (path.EndsWith("/Request", StringComparison.Ordinal))
            {
                if (DropRequest) return (HttpStatusCode.ServiceUnavailable, "{}");
                remote.PeerRequested(caller);
                return (HttpStatusCode.OK, "{\"ok\":true}");
            }
            if (path.EndsWith("/Confirm", StringComparison.Ordinal) || path.EndsWith("/Witness", StringComparison.Ordinal))
            {
                bool confirming = path.EndsWith("/Confirm", StringComparison.Ordinal);
                if (confirming ? DropConfirm : DropWitness) return (HttpStatusCode.ServiceUnavailable, "{}");
                var proposal = System.Text.Json.JsonSerializer.Deserialize<LinkFinal>(body!, System.Text.Json.JsonSerializerOptions.Web);
                var result = confirming ? remote.PeerConfirmAsync(caller, proposal, default).GetAwaiter().GetResult()
                    : remote.PeerWitness(caller, proposal);
                if (confirming && LoseAcknowledgement) return (HttpStatusCode.ServiceUnavailable, "{}");
                return (HttpStatusCode.OK, System.Text.Json.JsonSerializer.Serialize(result));
            }
            if (!path.EndsWith("/Verify", StringComparison.Ordinal)) return (HttpStatusCode.OK, "[]");
            var incoming = System.Text.Json.JsonSerializer.Deserialize<LinkVerifyBody>(body!, System.Text.Json.JsonSerializerOptions.Web);
            var reply = remote.PeerVerify(caller, incoming);
            return (HttpStatusCode.OK, System.Text.Json.JsonSerializer.Serialize(reply));
        }
    }

    [Theory]
    [InlineData("request")]
    [InlineData("witness")]
    [InlineData("ack")]
    public async Task InterruptedFinalApprovalCanRetryOnlyTheOriginalPair(string failure)
    {
        using var plugin = new RealPluginInstance();
        var bOnA = Friend("B", "https://b.example");
        var aOnB = Friend("A", "https://a.example");
        plugin.Configuration.RemoteServers.AddRange([bOnA, aOnB]);
        var (a, outboundA) = NewService();
        var (b, outboundB) = NewService();
        var wire = new LinkWire(a, b, outboundA, outboundB, bOnA, aOnB);
        Assert.True((await a.StartAsync(bOnA.Id, default)).Ok);
        Assert.True((await b.StartAsync(aOnB.Id, default)).Ok);
        Assert.True((await a.EnterCodeAsync(bOnA.Id, Assert.Single(b.Status()).Code, default)).Ok);
        wire.DropConfirm = failure == "request";
        wire.DropWitness = failure == "witness";
        wire.LoseAcknowledgement = failure == "ack";
        var code = Assert.Single(a.Status()).Code;
        Assert.False((await b.EnterCodeAsync(aOnB.Id, code, default)).Ok);
        Assert.False(aOnB.Linked);
        if (failure != "ack") Assert.False(bOnA.Linked);
        Assert.False(LinkedServerService.IsLinkedCaller(aOnB, bOnA.LinkKey));
        if (failure == "ack")
        {
            Assert.False(b.Cancel(aOnB.Id));
            Assert.False((await b.StartAsync(aOnB.Id, default)).Ok);
        }
        wire.DropConfirm = wire.DropWitness = wire.LoseAcknowledgement = false;
        Assert.True((await b.EnterCodeAsync(aOnB.Id, null, default)).Ok);
        Assert.True(aOnB.Linked && bOnA.Linked);
        Assert.True(bOnA.LinkKey == aOnB.IssuedLinkKey && aOnB.LinkKey == bOnA.IssuedLinkKey);
    }

    [Theory]
    [InlineData("lost-ack", false)]
    [InlineData("lost-confirm", false)]
    [InlineData("incoming-only", false)]
    [InlineData("incoming-only", true)]
    [InlineData("outgoing-only", false)]
    public async Task DelayedVerifySuccessCannotDisplaceRestartedPeer(string stage, bool priorApproval)
    {
        using var plugin = new RealPluginInstance();
        var bOnA = Friend("B", "https://b.example");
        var aOnB = Friend("A", "https://a.example");
        plugin.Configuration.RemoteServers.AddRange([bOnA, aOnB]);
        var (a, outboundA) = NewService();
        var (b, outboundB) = NewService();
        var wire = new LinkWire(a, b, outboundA, outboundB, bOnA, aOnB);
        Assert.True((await a.StartAsync(bOnA.Id, default)).Ok);
        Assert.True((await b.StartAsync(aOnB.Id, default)).Ok);
        var codeA = Assert.Single(a.Status()).Code;
        // Also exercise a received approval changing from B1 to B2 in flight,
        // without a newer outbound Verify to invalidate the old reply.
        if (priorApproval) Assert.True((await b.EnterCodeAsync(aOnB.Id, codeA, default)).Ok);

        // B1 processed Verify successfully; only the return trip is delayed.
        var release = outboundA.HoldReply();
        var stale = a.EnterCodeAsync(bOnA.Id, Assert.Single(b.Status()).Code, default);
        Assert.True(Assert.Single(b.Status()).IAcceptedTheirEntry);
        Assert.False(stale.IsCompleted);
        outboundA.AllowNewReplies();
        Assert.True(b.Cancel(aOnB.Id));
        wire.DropRequest = true;
        Assert.True((await b.StartAsync(aOnB.Id, default)).Ok);
        var codeB2 = Assert.Single(b.Status()).Code;
        if (stage != "outgoing-only") Assert.True((await b.EnterCodeAsync(aOnB.Id, codeA, default)).Ok);
        wire.LoseAcknowledgement = stage == "lost-ack";
        wire.DropConfirm = stage == "lost-confirm";
        if (stage != "incoming-only")
        {
            var current = await a.EnterCodeAsync(bOnA.Id, codeB2, default);
            Assert.Equal(stage == "outgoing-only", current.Ok);
        }
        Assert.Equal(stage == "lost-ack", aOnB.Linked);
        Assert.False(bOnA.Linked);

        release.SetResult();
        var late = await stale.WaitAsync(TimeSpan.FromSeconds(5));
        var pending = Assert.Single(a.Status(), s => s.FriendId == bOnA.Id);
        Assert.Equal(stage != "outgoing-only", pending.IAcceptedTheirEntry);
        Assert.Equal(stage != "incoming-only", pending.TheyAcceptedMyEntry);
        Assert.False(late.Ok);
        if (stage == "lost-ack") Assert.False(a.Cancel(bOnA.Id));

        wire.LoseAcknowledgement = wire.DropConfirm = false;
        var result = stage == "outgoing-only"
            ? await b.EnterCodeAsync(aOnB.Id, codeA, default)
            : await a.EnterCodeAsync(bOnA.Id, stage == "incoming-only" ? codeB2 : null, default);
        Assert.True(result.Ok);
        Assert.True(bOnA.Linked && aOnB.Linked);
        Assert.True(bOnA.LinkKey == aOnB.IssuedLinkKey && aOnB.LinkKey == bOnA.IssuedLinkKey);
    }

    [Fact]
    public async Task DelayedFinalRequestCannotActivateACancelledSender()
    {
        using var plugin = new RealPluginInstance();
        var bOnA = Friend("B", "https://b.example");
        var aOnB = Friend("A", "https://a.example");
        plugin.Configuration.RemoteServers.AddRange([bOnA, aOnB]);
        var (a, outboundA) = NewService();
        var (b, outboundB) = NewService();
        var wire = new LinkWire(a, b, outboundA, outboundB, bOnA, aOnB);
        Assert.True((await a.StartAsync(bOnA.Id, default)).Ok);
        Assert.True((await b.StartAsync(aOnB.Id, default)).Ok);
        Assert.True((await a.EnterCodeAsync(bOnA.Id, Assert.Single(b.Status()).Code, default)).Ok);
        var delivery = outboundB.Answer;
        outboundB.Answer = (path, body) =>
        {
            if (path.EndsWith("/Confirm", StringComparison.Ordinal)) Assert.True(b.Cancel(aOnB.Id));
            return delivery(path, body);
        };
        Assert.False((await b.EnterCodeAsync(aOnB.Id, Assert.Single(a.Status()).Code, default)).Ok);
        Assert.True(outboundA.Calls.Any(c => c.Path.EndsWith("/Witness", StringComparison.Ordinal)));
        Assert.False(aOnB.Linked || bOnA.Linked);
        Assert.Empty(bOnA.IssuedLinkKey);
        Assert.Empty(aOnB.IssuedLinkKey);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellingEitherEndRequiresTwoApprovalsForTheSamePairOfAttempts(bool loseRestartNotice)
    {
        using var plugin = new RealPluginInstance();
        var bOnA = Friend("B", "https://b.example");
        var aOnB = Friend("A", "https://a.example");
        plugin.Configuration.RemoteServers.AddRange([bOnA, aOnB]);
        var (a, outboundA) = NewService();
        var (b, outboundB) = NewService();
        var wire = new LinkWire(a, b, outboundA, outboundB, bOnA, aOnB);
        Assert.True((await a.StartAsync(bOnA.Id, default)).Ok);
        Assert.True((await b.StartAsync(aOnB.Id, default)).Ok);
        Assert.True((await a.EnterCodeAsync(bOnA.Id, Assert.Single(b.Status()).Code, default)).Ok);
        Assert.False(bOnA.Linked || aOnB.Linked);
        b.Cancel(aOnB.Id);
        wire.DropRequest = loseRestartNotice;
        Assert.True((await b.StartAsync(aOnB.Id, default)).Ok);
        var entered = await b.EnterCodeAsync(aOnB.Id, Assert.Single(a.Status()).Code, default);
        Assert.False(bOnA.Linked || aOnB.Linked);
        Assert.True(entered.Ok);
        Assert.False(Assert.Single(a.Status()).TheyAcceptedMyEntry);
        Assert.True((await a.EnterCodeAsync(bOnA.Id, Assert.Single(b.Status()).Code, default)).Ok);
        Assert.True(bOnA.Linked && aOnB.Linked);
        Assert.True(bOnA.LinkKey == aOnB.IssuedLinkKey && aOnB.LinkKey == bOnA.IssuedLinkKey);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewDelayedReciprocalApprovalAfterPeerRestart(bool dropNotice)
    {
        using var plugin = new RealPluginInstance();
        var bOnA = Friend("B", "https://b.example");
        var aOnB = Friend("A", "https://a.example");
        plugin.Configuration.RemoteServers.AddRange([bOnA, aOnB]);
        var (a, outboundA) = NewService();
        var (b, outboundB) = NewService();
        var wire = new LinkWire(a, b, outboundA, outboundB, bOnA, aOnB);
        Assert.True((await a.StartAsync(bOnA.Id, default)).Ok);
        Assert.True((await b.StartAsync(aOnB.Id, default)).Ok);
        Assert.True((await a.EnterCodeAsync(bOnA.Id, Assert.Single(b.Status()).Code, default)).Ok);
        Assert.False(bOnA.Linked || aOnB.Linked);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        outboundB.VerificationSent = sent;
        outboundB.DeliverVerification = release.Task;
        var reciprocal = b.EnterCodeAsync(aOnB.Id, Assert.Single(a.Status()).Code, default);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(reciprocal.IsCompleted);
        b.Cancel(aOnB.Id);
        wire.DropRequest = dropNotice;
        Assert.True((await b.StartAsync(aOnB.Id, default)).Ok);
        release.SetResult();
        Assert.False((await reciprocal.WaitAsync(TimeSpan.FromSeconds(5))).Ok);
        Assert.False(aOnB.Linked);
        Assert.False(bOnA.Linked, "The non-restarted peer committed a cancelled attempt");
        Assert.Empty(bOnA.IssuedLinkKey);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewRestartOnTheSideThatEnteredFirst(bool dropNotice)
    {
        using var plugin = new RealPluginInstance();
        var bOnA = Friend("B", "https://b.example");
        var aOnB = Friend("A", "https://a.example");
        plugin.Configuration.RemoteServers.AddRange([bOnA, aOnB]);
        var (a, outboundA) = NewService();
        var (b, outboundB) = NewService();
        var wire = new LinkWire(a, b, outboundA, outboundB, bOnA, aOnB);
        Assert.True((await a.StartAsync(bOnA.Id, default)).Ok);
        Assert.True((await b.StartAsync(aOnB.Id, default)).Ok);
        Assert.True((await a.EnterCodeAsync(bOnA.Id, Assert.Single(b.Status()).Code, default)).Ok);
        Assert.False(bOnA.Linked || aOnB.Linked);
        a.Cancel(bOnA.Id);
        wire.DropRequest = dropNotice;
        Assert.True((await a.StartAsync(bOnA.Id, default)).Ok);
        var first = await b.EnterCodeAsync(aOnB.Id, Assert.Single(a.Status()).Code, default);
        Assert.False(bOnA.Linked || aOnB.Linked);
        var second = await a.EnterCodeAsync(bOnA.Id, Assert.Single(b.Status()).Code, default);
        Assert.True(bOnA.Linked == aOnB.Linked,
            $"Attempt diverged: first acknowledged={first.Ok}; second acknowledged={second.Ok}; A linked={bOnA.Linked}; B linked={aOnB.Linked}");
        Assert.True(bOnA.Linked && aOnB.Linked);
        Assert.True(bOnA.LinkKey == aOnB.IssuedLinkKey && aOnB.LinkKey == bOnA.IssuedLinkKey);
    }

    [Fact]
    public async Task LinkApprovalNeedsAnAttemptFromBothServers()
    {
        using var plugin = new RealPluginInstance();
        var friend = Friend("B");
        plugin.Configuration.RemoteServers.Add(friend);
        var (service, handler) = NewService();
        Assert.True((await service.StartAsync(friend.Id, default)).Ok);
        handler.Answer = (_, _) => (HttpStatusCode.OK, "{\"ok\":true}");
        Assert.False((await service.EnterCodeAsync(friend.Id, "654321", default)).Ok);
        var unbound = new LinkVerifyBody { Code = Assert.Single(service.Status()).Code, Key = FederationTokenAuth.GenerateToken() };
        Assert.False(service.PeerVerify(friend, unbound).Ok);
        Assert.False(friend.Linked);
    }

    [Fact]
    public async Task RestartNoticeDuringVerificationDiscardsTheLateAnswer()
    {
        using var plugin = new RealPluginInstance();
        var friend = Friend("B");
        plugin.Configuration.RemoteServers.Add(friend);
        var (service, handler) = NewService();
        Assert.True((await service.StartAsync(friend.Id, default)).Ok);
        var release = handler.HoldReply();
        var verifying = service.EnterCodeAsync(friend.Id, "654321", default);
        Assert.False(verifying.IsCompleted);
        service.PeerRequested(friend);
        release.SetResult();
        Assert.False((await verifying).Ok);
        Assert.False(Assert.Single(service.Status()).TheyAcceptedMyEntry);
        Assert.False(friend.Linked);
    }

    [Fact]
    public async Task BothCodesMustBeAccepted_ThenTheLinkIsMadeWithTwoFreshKeys()
    {
        using var plugin = new RealPluginInstance();
        var friend = Friend("B");
        Plugin.Instance!.Configuration.RemoteServers.Add(friend);
        var (service, handler) = NewService();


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
        var answer = service.PeerVerify(friend, new LinkVerifyBody { Attempt = handler.Attempt, Code = status.Code, Key = theirKey });
        Assert.True(answer.Ok);
        Assert.False(answer.Linked);
        Assert.False(friend.Linked);
        Assert.Empty(friend.IssuedLinkKey);
        Assert.True((await service.EnterCodeAsync(friend.Id, "654321", default)).Ok);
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
    public async Task ChangingBorrowedEndpointPublishesANewRowAndPreservesLocalChoices()
    {
        using var plugin = new RealPluginInstance();
        var config = Plugin.Instance!.Configuration;
        config.LocalFederationId = "self";
        var linked = Friend("Linked"); linked.Linked = true;
        config.RemoteServers.Add(linked);
        var (service, _) = NewService();
        var c = new LinkedFriend { FederationId = "fed-c", Name = "C", Url = "https://initial.example", Key = FederationTokenAuth.GenerateToken() };
        Assert.Equal(1, await service.ApplyAsync(linked, [c], CancellationToken.None));
        var prior = Assert.Single(config.RemoteServers, s => s.IsThroughLink);
        var first = prior.Url;
        var firstKey = prior.ApiKey;
        prior.Enabled = false;
        prior.Priority = 17;
        c.Url = "https://changed.example";
        c.Key = FederationTokenAuth.GenerateToken();
        Assert.Equal(1, await service.ApplyAsync(linked, [c], CancellationToken.None));
        var current = Assert.Single(config.RemoteServers, s => s.IsThroughLink);
        Assert.Equal(prior.Id, current.Id);
        Assert.Equal(c.Url, current.Url);
        Assert.Equal(first, prior.Url);
        Assert.True(firstKey == prior.ApiKey && current.ApiKey == c.Key);
        Assert.False(current.Enabled);
        Assert.Equal(17, current.Priority);
        Assert.Equal(prior.SharingRevision, current.SharingRevision);
        Assert.Equal(0, await service.ApplyAsync(linked, [c], CancellationToken.None));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LinkRefreshRespectsAnExistingSecondDestination(bool enabled)
    {
        using var plugin = new RealPluginInstance();
        var config = plugin.Configuration;
        config.LocalFederationId = "self";
        var linked = Friend("Linked");
        linked.Linked = true;
        config.RemoteServers.Add(linked);
        var (service, _) = NewService();
        var friend = new LinkedFriend
        {
            FederationId = "fed-c", Name = "C", Url = "https://friend.example", Key = FederationTokenAuth.GenerateToken(),
            Libraries = [new LinkedLibrary { Id = "films", Name = "Films", MediaType = "Movie" }]
        };
        await service.ApplyAsync(linked, [friend], CancellationToken.None);
        var selected = Assert.Single(config.LibraryMappings);
        selected.LocalLibraryName = "Family";
        selected.Enabled = enabled;
        config.LibraryMappings.Insert(0, new LibraryMapping { LocalLibraryName = "Movies", Enabled = true, AutoManaged = true, MediaType = "Movie" });
        await service.ApplyAsync(linked, [friend], CancellationToken.None);
        Assert.Empty(config.LibraryMappings[0].RemoteLibrarySources);
        Assert.Equal("films", Assert.Single(selected.RemoteLibrarySources).RemoteLibraryId);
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

        // Same list again: nothing changes. A new key retains the server ID.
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
    public async Task LinkApprovalsCanFinishOnAnIdenticalPairingAfterSettingsSave()
    {
        using var plugin = new RealPluginInstance();
        var friend = Friend("B");
        plugin.Configuration.RemoteServers.Add(friend);
        var (service, handler) = NewService();
        Assert.True((await service.StartAsync(friend.Id, default)).Ok);
        var incoming = new LinkVerifyBody { Attempt = handler.Attempt, Code = Assert.Single(service.Status()).Code, Key = FederationTokenAuth.GenerateToken() };
        Assert.True(service.PeerVerify(friend, incoming).Ok);
        var release = handler.HoldReply();
        var verifying = service.EnterCodeAsync(friend.Id, "654321", default);
        Assert.False(verifying.IsCompleted);
        var current = friend.WithEndpoint(friend.Url, friend.ApiKey);
        plugin.Configuration.RemoteServers[0] = current;
        release.TrySetResult();
        Assert.True((await verifying).Ok);
        Assert.True(current.Linked);
        Assert.False(friend.Linked);
        Assert.True(current.LinkKey == incoming.Key);
        Assert.False(string.IsNullOrEmpty(current.IssuedLinkKey));
    }

    [Fact]
    public async Task OldDirectionConfirmationCannotClaimAgreementForTheReplacement()
    {
        using var plugin = new RealPluginInstance();
        var linked = LinkedPeer(plugin.Configuration);
        var (service, handler) = NewService();
        var release = handler.HoldReply();
        var change = service.SetDirectionAsync(linked.Id, (int)LinkCatalogDirection.OnlyMineGoes, default);
        Assert.Single(handler.Calls);
        var current = linked.WithEndpoint("https://changed.example", FederationTokenAuth.GenerateToken());
        plugin.Configuration.RemoteServers[0] = current;
        release.TrySetResult();
        Assert.False((await change).Ok);
        Assert.Null(current.LinkCatalogPeer);
        Assert.Equal(LinkCatalogDirection.OnlyMineGoes, current.LinkCatalog);
    }

    [Fact]
    public async Task RetiredEndpointCannotApplyDirectionOrPruneBorrowedFriends()
    {
        using var plugin = new RealPluginInstance();
        var linked = LinkedPeer(plugin.Configuration);
        var (service, handler) = NewService();
        var peer = Friend("C", "https://c.example");
        peer.ViaLinkedServerId = linked.Id;
        plugin.Configuration.RemoteServers.Add(peer);
        var release = handler.HoldReply();
        handler.Answer = (path, _) => (HttpStatusCode.OK, path.EndsWith("/Status", StringComparison.Ordinal) ? "{\"direction\":2}" : "[]");
        var status = service.RefreshStatusAsync(linked, default);
        var import = service.ImportFromAsync(linked, default);
        Assert.Equal(2, handler.Calls.Count);
        var current = linked.WithEndpoint("https://changed.example", FederationTokenAuth.GenerateToken());
        plugin.Configuration.RemoteServers[0] = current;
        release.TrySetResult();
        await Task.WhenAll(status, import);
        Assert.Null(await status);
        Assert.Equal(-1, await import);
        Assert.Contains(peer, plugin.Configuration.RemoteServers);
        Assert.Null(current.LinkCatalogPeer);
        Assert.False((await service.PeerSetDirectionAsync(linked, new LinkDirectionBody { Direction = 1 })).Ok);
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
