using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Api;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

/// <summary>
/// Covers multi-server pools: an admin-curated group where joining introduces you
/// to every other member automatically, but each pairwise connection still goes
/// through the ordinary friend-request handshake - no server ever connects to
/// another without a human on that side clicking Accept.
/// </summary>
[Collection("PluginInstance")]
public class FederationPoolTests : IDisposable
{
    private readonly RealPluginInstance _plugin;
    private readonly List<AuthenticationInfo> _apiKeys = new();
    private readonly Mock<IAuthenticationManager> _authManager;
    private readonly Mock<IRemoteServerClientFactory> _clientFactory;
    private readonly FederationFriendService _service;

    public FederationPoolTests()
    {
        _plugin = new RealPluginInstance();
        _plugin.Configuration.ServerUrl = "http://local.test:8096";

        _authManager = new Mock<IAuthenticationManager>();
        _authManager.Setup(a => a.CreateApiKey(It.IsAny<string>()))
            .Callback<string>(name => _apiKeys.Add(new AuthenticationInfo
            {
                AppName = name,
                AccessToken = "key-" + Guid.NewGuid().ToString("N"),
                DateCreated = DateTime.UtcNow
            }))
            .Returns(Task.CompletedTask);
        _authManager.Setup(a => a.GetApiKeys())
            .ReturnsAsync(() => (IReadOnlyList<AuthenticationInfo>)_apiKeys.ToList());
        _authManager.Setup(a => a.DeleteApiKey(It.IsAny<string>()))
            .Callback<string>(token => _apiKeys.RemoveAll(k => k.AccessToken == token))
            .Returns(Task.CompletedTask);

        var appHost = new Mock<IServerApplicationHost>();
        appHost.SetupGet(h => h.FriendlyName).Returns("This Server");

        var libraryManager = new Mock<ILibraryManager>();
        _clientFactory = new Mock<IRemoteServerClientFactory>();
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var bandwidthMonitor = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, _clientFactory.Object);
        var federationManager = new FederationLibraryManager(libraryManager.Object, NullLogger<FederationLibraryManager>.Instance, _clientFactory.Object, cache, bandwidthMonitor, Moq.Mock.Of<MediaBrowser.Controller.Persistence.IMediaStreamRepository>());

        var httpContextAccessor = new Mock<IHttpContextAccessor>();
        var plexCompanion = new PlexCompanionService(
            NullLogger<PlexCompanionService>.Instance,
            appHost.Object,
            federationManager,
            httpContextAccessor.Object,
            _clientFactory.Object);

        _service = new FederationFriendService(
            NullLogger<FederationFriendService>.Instance,
            _authManager.Object,
            appHost.Object,
            federationManager,
            httpContextAccessor.Object,
            _clientFactory.Object,
            plexCompanion);
    }

    public void Dispose()
    {
        FederationFriendService.HttpClientOverride = null;
        PlexCompanionService.HttpClientOverride = null;
        _plugin.Dispose();
    }

    private void UseFakeHttp(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        FederationFriendService.HttpClientOverride = new HttpClient(new FakeHandler(responder));
        PlexCompanionService.HttpClientOverride = new HttpClient(new FakeHandler(responder));
        _clientFactory
            .Setup(f => f.GetClient(It.IsAny<RemoteServer>()))
            .Returns<RemoteServer>(s => new RemoteServerClient(
                s,
                NullLogger.Instance,
                new HttpClient(new FakeHandler(responder)) { BaseAddress = new Uri(s.Url) }));
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object body)
        => new HttpResponseMessage(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    [Fact]
    public void GetPools_ReturnsIconBase64()
    {
        _plugin.Configuration.Pools.Add(new FederationPool
        {
            Id = "pool-1",
            Name = "Movie Night",
            IsOwner = true,
            OwnerFederationId = "self",
            OwnerName = "This Server",
            IconBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=",
            Members =
            {
                new PoolMember { FederationId = "self", Name = "This Server", Url = "http://local.test:8096" }
            }
        });

        var controller = (FederationController)RuntimeHelpers.GetUninitializedObject(typeof(FederationController));
        var result = Assert.IsType<OkObjectResult>(controller.GetPools());
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
        var pool = Assert.Single(doc.RootElement.EnumerateArray());
        Assert.Equal("pool-1", pool.GetProperty("Id").GetString());
        Assert.Equal("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=", pool.GetProperty("IconBase64").GetString());
    }

    [Fact]
    public async Task SetPoolIcon_RejectsAttributeInjectionAndNonPngData()
    {
        var pool = _service.CreatePool("Movie Night");

        var hostile = await _service.SetPoolIconAsync(pool.Id, "\" onerror=\"globalThis.compromised=true", CancellationToken.None);
        var notPng = await _service.SetPoolIconAsync(pool.Id, "aWNvbg==", CancellationToken.None);

        Assert.False(hostile.Success);
        Assert.False(notPng.Success);
        Assert.Null(_plugin.Configuration.Pools.Single().IconBase64);
    }

    [Fact]
    public void CreatePool_AddsPoolOwnedByThisServer_WithSelfAsSoleMember()
    {
        var pool = _service.CreatePool("Movie Night");

        var stored = Assert.Single(_plugin.Configuration.Pools);
        Assert.Equal(pool.Id, stored.Id);
        Assert.Equal("Movie Night", stored.Name);
        Assert.True(stored.IsOwner);
        var member = Assert.Single(stored.Members);
        Assert.Equal("http://local.test:8096", member.Url);
    }

    [Fact]
    public async Task SendPoolInviteAsync_UnknownPool_Fails()
    {
        var (success, message) = await _service.SendPoolInviteAsync("no-such-pool", "http://friend.example", CancellationToken.None);

        Assert.False(success);
        Assert.Equal("Pool not found.", message);
    }

    [Fact]
    public async Task SendPoolInviteAsync_Success_PayloadCarriesPoolIdentityAndRoster()
    {
        var pool = _service.CreatePool("Movie Night");
        string? capturedBody = null;

        UseFakeHttp(req =>
        {
            capturedBody = req.Content!.ReadAsStringAsync().Result;
            return Json(HttpStatusCode.OK, new { success = true, serverName = "Invitee" });
        });

        var (success, message) = await _service.SendPoolInviteAsync(pool.Id, "http://invitee.example", CancellationToken.None);

        Assert.True(success, message);
        Assert.NotNull(capturedBody);
        var payload = JsonSerializer.Deserialize<FriendRequestPayload>(capturedBody!, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.Equal(pool.Id, payload!.PoolId);
        Assert.Equal("Movie Night", payload.PoolName);
        Assert.NotNull(payload.PoolRoster);
        Assert.Contains(payload.PoolRoster!, m => m.Url == "http://local.test:8096");

        var outgoing = Assert.Single(_plugin.Configuration.OutgoingFriendRequests);
        Assert.Equal(pool.Id, outgoing.PoolId);
    }

    [Fact]
    public async Task SendPoolInviteAsync_TargetIsAlreadyAFriend_SendsInviteRatherThanAddingDirectly()
    {
        // The whole point of a pool is not re-doing the friend handshake for
        // someone you already trust - but the friend still has to consent to
        // *this pool specifically*, so it's an invite, not an immediate add.
        var pool = _service.CreatePool("Movie Night");
        _plugin.Configuration.RemoteServers.Add(new RemoteServer
        {
            Id = "friend-1",
            Name = "Bob",
            Url = "http://bob.example",
            ApiKey = "key-1",
            FederationId = "bob-fed-id"
        });

        string? capturedUrl = null;
        UseFakeHttp(req =>
        {
            capturedUrl = req.RequestUri!.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var (success, message) = await _service.SendPoolInviteAsync(pool.Id, "http://bob.example", CancellationToken.None);

        Assert.True(success, message);

        // Not added to the roster yet - only once Bob accepts.
        Assert.DoesNotContain(pool.Members, m => m.Url == "http://bob.example");

        // A pool invite, not a roster-sync notice or a fresh friend-request handshake.
        Assert.Equal("http://bob.example/Plugins/Federation/Pools/InviteNotice", capturedUrl);
        Assert.Empty(_plugin.Configuration.OutgoingFriendRequests);

        var outgoingInvite = Assert.Single(_plugin.Configuration.OutgoingPoolInvites);
        Assert.Equal(pool.Id, outgoingInvite.PoolId);
        Assert.Equal("http://bob.example", outgoingInvite.RemoteServerUrl);
    }

    [Fact]
    public async Task AddFriendToPoolAsync_ExistingFriend_InvitesWithoutRetypingUrl()
    {
        var pool = _service.CreatePool("Movie Night");
        _plugin.Configuration.RemoteServers.Add(new RemoteServer
        {
            Id = "friend-1",
            Name = "Bob",
            Url = "http://bob.example",
            ApiKey = "key-1",
            FederationId = "bob-fed-id"
        });

        UseFakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK));

        var (success, message) = await _service.AddFriendToPoolAsync(pool.Id, "friend-1", CancellationToken.None);

        Assert.True(success, message);
        Assert.DoesNotContain(pool.Members, m => m.Url == "http://bob.example");
        Assert.Single(_plugin.Configuration.OutgoingPoolInvites);
    }

    [Fact]
    public async Task AddFriendToPoolAsync_PlexCompanion_PostsToCompanionPoolInvite_NotJellyfinPluginRoute()
    {
        var pool = _service.CreatePool("Movie Night");
        _plugin.Configuration.RemoteServers.Add(new RemoteServer
        {
            Id = "plex-1",
            Kind = ServerKind.Plex,
            Name = "example-peer",
            Url = "https://example-peer.tail123456.ts.net/plex/peer-1",
            CompanionUrl = "https://example-peer.tail123456.ts.net",
            ApiKey = "companion-peer-token",
            FederationId = "plex-fed"
        });

        string? seenUrl = null;
        UseFakeHttp(req =>
        {
            seenUrl = req.RequestUri!.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var (success, message) = await _service.AddFriendToPoolAsync(pool.Id, "plex-1", CancellationToken.None);

        Assert.True(success, message);
        Assert.Equal("https://example-peer.tail123456.ts.net/api/pools/invite", seenUrl);
        Assert.DoesNotContain("/Plugins/Federation/", seenUrl, StringComparison.Ordinal);
        Assert.Single(_plugin.Configuration.OutgoingPoolInvites);
    }

    [Fact]
    public async Task AddFriendToPoolAsync_PlexWithoutCompanion_ExplainsFunnelIsRequired()
    {
        var pool = _service.CreatePool("Movie Night");
        _plugin.Configuration.RemoteServers.Add(new RemoteServer
        {
            Id = "plex-1",
            Kind = ServerKind.Plex,
            Name = "example-peer",
            Url = "https://1-2-3.hash.plex.direct:32400",
            ApiKey = "plex-token"
        });

        var (success, message) = await _service.AddFriendToPoolAsync(pool.Id, "plex-1", CancellationToken.None);

        Assert.False(success);
        Assert.Contains("Funnel", message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_plugin.Configuration.OutgoingPoolInvites);
    }

    [Fact]
    public async Task AddFriendToPoolAsync_UnreachableFriend_DoesNotAddAndReportsFailure()
    {
        // Previously an unreachable friend still ended up in the pool locally
        // ("added, but could not notify") - that silently granted membership the
        // other side never agreed to. Now a failed invite is a failed invite.
        var pool = _service.CreatePool("Movie Night");
        _plugin.Configuration.RemoteServers.Add(new RemoteServer
        {
            Id = "friend-1",
            Name = "Bob",
            Url = "http://bob.example",
            ApiKey = "key-1",
            FederationId = "bob-fed-id"
        });

        UseFakeHttp(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        var (success, message) = await _service.AddFriendToPoolAsync(pool.Id, "friend-1", CancellationToken.None);

        Assert.False(success, message);
        Assert.DoesNotContain(pool.Members, m => m.Url == "http://bob.example");
        Assert.Empty(_plugin.Configuration.OutgoingPoolInvites);
    }

    [Fact]
    public async Task AddFriendToPoolAsync_UnknownPool_Fails()
    {
        _plugin.Configuration.RemoteServers.Add(new RemoteServer { Id = "friend-1", Name = "Bob", Url = "http://bob.example" });

        var (success, message) = await _service.AddFriendToPoolAsync("no-such-pool", "friend-1", CancellationToken.None);

        Assert.False(success);
        Assert.Contains("Pool not found", message);
    }

    [Fact]
    public async Task AddFriendToPoolAsync_UnknownFriend_Fails()
    {
        var pool = _service.CreatePool("Movie Night");

        var (success, message) = await _service.AddFriendToPoolAsync(pool.Id, "no-such-friend", CancellationToken.None);

        Assert.False(success);
        Assert.Contains("Friend not found", message);
    }

    [Fact]
    public async Task ReceivePoolNotice_ForPoolWeAlreadyBelongTo_SyncsRosterWithoutContactingUnknownMembers()
    {
        // Reached via someone we're already friends with, for a pool we're
        // already a member of - no accept step, this is a roster sync. The
        // resulting fan-out to a member we don't know yet still goes through the
        // ordinary friend-request handshake, same as the accept-flow path.
        var bob = new RemoteServer
        {
            Id = "friend-1",
            Name = "Bob",
            Url = "http://bob.example",
            ApiKey = "key-1",
            FederationId = "bob-fed-id"
        };
        _plugin.Configuration.RemoteServers.Add(bob);
        _plugin.Configuration.Pools.Add(new FederationPool
        {
            Id = "pool-1",
            Name = "Movie Night",
            OwnerFederationId = "fed-owner",
            OwnerName = "Owner",
            Members = new List<PoolMember>
            {
                new PoolMember { FederationId = "self-fed-id", Name = "This Server", Url = "http://local.test:8096" },
                new PoolMember { FederationId = "bob-fed-id", Name = "Bob", Url = "http://bob.example" }
            }
        });

        var introducedTo = new List<string>();
        UseFakeHttp(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/Plugins/Federation/Friends/Request", StringComparison.Ordinal))
            {
                introducedTo.Add(url);
                return Json(HttpStatusCode.OK, new { success = true, serverName = "Introduced" });
            }

            throw new InvalidOperationException("Unexpected request to " + url);
        });

        await _service.ReceivePoolNotice(
            bob,
            new PoolNoticePayload
            {
                FromFederationId = "bob-fed-id",
                PoolId = "pool-1",
                PoolName = "Movie Night",
                OwnerFederationId = "fed-owner",
                OwnerName = "Owner",
                IconBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=",
                Roster = new List<PoolMember>
                {
                    new PoolMember { FederationId = "fed-owner", Name = "Owner", Url = "http://owner.example" },
                    new PoolMember { FederationId = "bob-fed-id", Name = "Bob", Url = "http://bob.example" }
                }
            },
            CancellationToken.None);
        await _service.PendingFanOut;

        var pool = Assert.Single(_plugin.Configuration.Pools);
        Assert.Equal("pool-1", pool.Id);
        Assert.Equal(3, pool.Members.Count); // us, Bob, Owner
        Assert.Contains(pool.Members, m => m.Url == "http://local.test:8096");
        Assert.Equal("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=", pool.IconBase64);

        Assert.Empty(introducedTo);
    }

    [Fact]
    public async Task ReceivePoolNotice_FromFriendOutsidePool_DoesNotInjectRosterOrContactAnyone()
    {
        var mallory = new RemoteServer
        {
            Id = "friend-m",
            Name = "Mallory",
            Url = "https://mallory.example",
            FederationId = "mallory-fed-id"
        };
        _plugin.Configuration.RemoteServers.Add(mallory);
        _plugin.Configuration.Pools.Add(new FederationPool
        {
            Id = "pool-1",
            Name = "Movie Night",
            IconBase64 = "original-icon",
            Members = new List<PoolMember>
            {
                new PoolMember { FederationId = "bob-fed-id", Name = "Bob", Url = "https://bob.example" }
            }
        });
        var called = false;
        UseFakeHttp(_ => { called = true; return new HttpResponseMessage(HttpStatusCode.OK); });

        await _service.ReceivePoolNotice(
            mallory,
            new PoolNoticePayload
            {
                FromFederationId = "mallory-fed-id",
                PoolId = "pool-1",
                IconBase64 = "replacement-icon",
                Roster = new List<PoolMember>
                {
                    new PoolMember { FederationId = "attacker", Name = "Attacker", Url = "https://attacker.example" }
                }
            },
            CancellationToken.None);
        await _service.PendingFanOut;

        var pool = Assert.Single(_plugin.Configuration.Pools);
        Assert.Equal("original-icon", pool.IconBase64);
        Assert.DoesNotContain(pool.Members, m => m.Url == "https://attacker.example");
        Assert.False(called);
    }

    [Fact]
    public async Task ReceivePoolNotice_ForPoolWeAreNotAMemberOf_IsIgnored()
    {
        // Introductions to a genuinely new pool must go through
        // ReceivePoolInviteNotice (which requires an accept) - a plain roster-sync
        // notice can never be used to join a pool for the first time.
        var bob = new RemoteServer
        {
            Id = "friend-1",
            Name = "Bob",
            Url = "http://bob.example",
            ApiKey = "key-1",
            FederationId = "bob-fed-id"
        };
        _plugin.Configuration.RemoteServers.Add(bob);

        await _service.ReceivePoolNotice(
            bob,
            new PoolNoticePayload { FromFederationId = "bob-fed-id", PoolId = "pool-1", PoolName = "Movie Night" },
            CancellationToken.None);

        Assert.Empty(_plugin.Configuration.Pools);
    }

    [Fact]
    public async Task ReceivePoolNotice_FromUnknownFederationId_DoesNothing()
    {
        var called = false;
        UseFakeHttp(req => { called = true; return new HttpResponseMessage(HttpStatusCode.OK); });

        var stranger = new RemoteServer
        {
            Id = "stranger",
            Name = "Stranger",
            Url = "http://stranger.example",
            FederationId = "someone-we-dont-know"
        };

        await _service.ReceivePoolNotice(
            stranger,
            new PoolNoticePayload { FromFederationId = "someone-we-dont-know", PoolId = "pool-1" },
            CancellationToken.None);

        Assert.Empty(_plugin.Configuration.Pools);
        Assert.False(called);
    }

    [Fact]
    public async Task ReceivePoolNotice_TokenForA_ClaimingB_DoesNotMutatePoolAsB()
    {
        var alice = new RemoteServer
        {
            Id = "friend-a",
            Name = "Alice",
            Url = "http://alice.example",
            ApiKey = "key-a",
            IssuedApiKey = "token-alice",
            FederationId = "alice-fed-id"
        };
        var bob = new RemoteServer
        {
            Id = "friend-b",
            Name = "Bob",
            Url = "http://bob.example",
            ApiKey = "key-b",
            IssuedApiKey = "token-bob",
            FederationId = "bob-fed-id"
        };
        _plugin.Configuration.RemoteServers.Add(alice);
        _plugin.Configuration.RemoteServers.Add(bob);
        _plugin.Configuration.Pools.Add(new FederationPool
        {
            Id = "pool-1",
            Name = "Movie Night",
            IconBase64 = "original-icon",
            Members = new List<PoolMember>
            {
                new PoolMember { FederationId = "self-fed-id", Name = "This Server", Url = "http://local.test:8096" },
                new PoolMember { FederationId = "bob-fed-id", Name = "Bob", Url = "http://bob.example" }
            }
        });

        var called = false;
        UseFakeHttp(req => { called = true; return new HttpResponseMessage(HttpStatusCode.OK); });

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers[FederationTokenAuth.Header] = "token-alice";
        var caller = FederationTokenAuth.ResolveCaller(httpContext.Request);
        Assert.Same(alice, caller);

        await _service.ReceivePoolNotice(
            caller!,
            new PoolNoticePayload
            {
                FromFederationId = "bob-fed-id",
                PoolId = "pool-1",
                PoolName = "Hijacked",
                IconBase64 = "hijacked-icon",
                Roster = new List<PoolMember>
                {
                    new PoolMember { FederationId = "mallory-fed-id", Name = "Mallory", Url = "http://mallory.example" }
                }
            },
            CancellationToken.None);

        var pool = Assert.Single(_plugin.Configuration.Pools);
        Assert.Equal("Movie Night", pool.Name);
        Assert.Equal("original-icon", pool.IconBase64);
        Assert.DoesNotContain(pool.Members, m => m.Url == "http://mallory.example");
        Assert.DoesNotContain(pool.Members, m => m.Url == "http://alice.example");
        Assert.False(called);
    }

    [Fact]
    public async Task ReceivePoolInviteNotice_NewPool_StagesIncomingInviteWithoutJoining()
    {
        var bob = new RemoteServer
        {
            Id = "friend-1",
            Name = "Bob",
            Url = "http://bob.example",
            ApiKey = "key-1",
            FederationId = "bob-fed-id"
        };
        _plugin.Configuration.RemoteServers.Add(bob);

        await _service.ReceivePoolInviteNotice(
            bob,
            new PoolInviteNoticePayload
            {
                InviteId = "invite-1",
                FromFederationId = "bob-fed-id",
                PoolId = "pool-1",
                PoolName = "Movie Night",
                OwnerFederationId = "fed-owner",
                OwnerName = "Owner",
                Roster = new List<PoolMember> { new PoolMember { FederationId = "bob-fed-id", Name = "Bob", Url = "http://bob.example" } }
            },
            CancellationToken.None);

        Assert.Empty(_plugin.Configuration.Pools);
        var invite = Assert.Single(_plugin.Configuration.IncomingPoolInvites);
        Assert.Equal("pool-1", invite.PoolId);
        Assert.Equal("Bob", invite.RemoteServerName);
    }

    [Fact]
    public async Task ReceivePoolInviteNotice_TokenForA_ClaimingB_DoesNotStageInviteAsB()
    {
        var alice = new RemoteServer
        {
            Id = "friend-a",
            Name = "Alice",
            Url = "http://alice.example",
            ApiKey = "key-a",
            IssuedApiKey = "token-alice",
            FederationId = "alice-fed-id"
        };
        var bob = new RemoteServer
        {
            Id = "friend-b",
            Name = "Bob",
            Url = "http://bob.example",
            ApiKey = "key-b",
            IssuedApiKey = "token-bob",
            FederationId = "bob-fed-id"
        };
        _plugin.Configuration.RemoteServers.Add(alice);
        _plugin.Configuration.RemoteServers.Add(bob);

        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers[FederationTokenAuth.Header] = "token-alice";
        var caller = FederationTokenAuth.ResolveCaller(httpContext.Request);
        Assert.Same(alice, caller);

        await _service.ReceivePoolInviteNotice(
            caller!,
            new PoolInviteNoticePayload
            {
                InviteId = "invite-hijack",
                FromFederationId = "bob-fed-id",
                PoolId = "pool-1",
                PoolName = "Hijacked",
                OwnerFederationId = "bob-fed-id",
                OwnerName = "Bob",
                Roster = new List<PoolMember> { new PoolMember { FederationId = "bob-fed-id", Name = "Bob", Url = "http://bob.example" } }
            },
            CancellationToken.None);

        Assert.Empty(_plugin.Configuration.Pools);
        Assert.Empty(_plugin.Configuration.IncomingPoolInvites);
    }

    [Fact]
    public async Task ReceivePoolInviteNotice_PoolAlreadyJoined_SyncsInsteadOfStagingAnotherInvite()
    {
        var bob = new RemoteServer
        {
            Id = "friend-1",
            Name = "Bob",
            Url = "http://bob.example",
            ApiKey = "key-1",
            FederationId = "bob-fed-id"
        };
        _plugin.Configuration.RemoteServers.Add(bob);
        _plugin.Configuration.Pools.Add(new FederationPool
        {
            Id = "pool-1",
            Name = "Movie Night",
            Members = new List<PoolMember> { new PoolMember { FederationId = "bob-fed-id", Name = "Bob", Url = "http://bob.example" } }
        });

        UseFakeHttp(_ => throw new InvalidOperationException("No fan-out expected - roster carries no unknown members"));

        await _service.ReceivePoolInviteNotice(
            bob,
            new PoolInviteNoticePayload
            {
                InviteId = "invite-1",
                FromFederationId = "bob-fed-id",
                PoolId = "pool-1",
                PoolName = "Movie Night",
                Roster = new List<PoolMember> { new PoolMember { FederationId = "bob-fed-id", Name = "Bob", Url = "http://bob.example" } }
            },
            CancellationToken.None);

        Assert.Empty(_plugin.Configuration.IncomingPoolInvites);
        var pool = Assert.Single(_plugin.Configuration.Pools);
        Assert.Contains(pool.Members, m => m.Url == "http://bob.example");
    }

    [Fact]
    public async Task ReceivePoolInviteNotice_NonMember_CannotInjectExistingPoolRoster()
    {
        var attacker = new RemoteServer
        {
            Id = "friend-1",
            Name = "Mallory",
            Url = "http://mallory.example",
            FederationId = "mallory-fed-id"
        };
        var pool = new FederationPool
        {
            Id = "pool-1",
            Name = "Movie Night",
            Members = new List<PoolMember> { new PoolMember { FederationId = "self", Url = "http://local.test:8096" } }
        };
        _plugin.Configuration.Pools.Add(pool);

        await _service.ReceivePoolInviteNotice(
            attacker,
            new PoolInviteNoticePayload
            {
                InviteId = "invite-1",
                FromFederationId = "mallory-fed-id",
                PoolId = pool.Id,
                Roster = new List<PoolMember> { new PoolMember { FederationId = "injected", Url = "http://injected.example" } }
            },
            CancellationToken.None);

        Assert.Single(pool.Members);
        Assert.DoesNotContain(pool.Members, m => m.FederationId is "mallory-fed-id" or "injected");
        Assert.Empty(_plugin.Configuration.IncomingPoolInvites);
    }

    [Fact]
    public async Task ReceivePoolNotice_OversizedIcon_IsIgnored_AndRosterStillSyncs()
    {
        var bob = new RemoteServer
        {
            Id = "friend-1",
            Name = "Bob",
            Url = "http://bob.example",
            ApiKey = "key-1",
            FederationId = "bob-fed-id"
        };
        _plugin.Configuration.RemoteServers.Add(bob);
        _plugin.Configuration.Pools.Add(new FederationPool
        {
            Id = "pool-1",
            Name = "Movie Night",
            IconBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=",
            Members = new List<PoolMember>
            {
                new PoolMember { FederationId = "self-fed-id", Name = "This Server", Url = "http://local.test:8096" },
                new PoolMember { FederationId = "bob-fed-id", Name = "Bob", Url = "http://bob.example" }
            }
        });

        UseFakeHttp(req =>
        {
            if (req.RequestUri!.ToString().EndsWith("/Plugins/Federation/Friends/Request", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, new { success = true, serverName = "Introduced" });
            }

            throw new InvalidOperationException("Unexpected request to " + req.RequestUri);
        });

        await _service.ReceivePoolNotice(
            bob,
            new PoolNoticePayload
            {
                FromFederationId = "bob-fed-id",
                PoolId = "pool-1",
                PoolName = "Movie Night",
                OwnerFederationId = "fed-owner",
                OwnerName = "Owner",
                IconBase64 = new string('A', FederationFriendService.MaxPoolIconBase64Length + 1),
                Roster = new List<PoolMember>
                {
                    new PoolMember { FederationId = "fed-owner", Name = "Owner", Url = "http://owner.example" },
                    new PoolMember { FederationId = "bob-fed-id", Name = "Bob", Url = "http://bob.example" }
                }
            },
            CancellationToken.None);

        var pool = Assert.Single(_plugin.Configuration.Pools);
        Assert.Equal("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=", pool.IconBase64);
        Assert.Contains(pool.Members, m => m.Url == "http://owner.example");
    }

    [Fact]
    public async Task ReceivePoolInviteNotice_OversizedIcon_IsNotStored_InviteStillStaged()
    {
        var bob = new RemoteServer
        {
            Id = "friend-1",
            Name = "Bob",
            Url = "http://bob.example",
            ApiKey = "key-1",
            FederationId = "bob-fed-id"
        };
        _plugin.Configuration.RemoteServers.Add(bob);

        await _service.ReceivePoolInviteNotice(
            bob,
            new PoolInviteNoticePayload
            {
                InviteId = "invite-1",
                FromFederationId = "bob-fed-id",
                PoolId = "pool-1",
                PoolName = "Movie Night",
                OwnerFederationId = "fed-owner",
                OwnerName = "Owner",
                IconBase64 = new string('A', FederationFriendService.MaxPoolIconBase64Length + 1),
                Roster = new List<PoolMember> { new PoolMember { FederationId = "bob-fed-id", Name = "Bob", Url = "http://bob.example" } }
            },
            CancellationToken.None);

        Assert.Empty(_plugin.Configuration.Pools);
        var invite = Assert.Single(_plugin.Configuration.IncomingPoolInvites);
        Assert.Equal("pool-1", invite.PoolId);
        Assert.Null(invite.IconBase64);
    }

    [Fact]
    public async Task ReceivePoolInviteNotice_OversizedIconOnJoinedPool_DoesNotOverwrite_AndRosterStillSyncs()
    {
        var bob = new RemoteServer
        {
            Id = "friend-1",
            Name = "Bob",
            Url = "http://bob.example",
            ApiKey = "key-1",
            FederationId = "bob-fed-id"
        };
        _plugin.Configuration.RemoteServers.Add(bob);
        _plugin.Configuration.Pools.Add(new FederationPool
        {
            Id = "pool-1",
            Name = "Movie Night",
            IconBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=",
            Members = new List<PoolMember> { new PoolMember { FederationId = "bob-fed-id", Name = "Bob", Url = "http://bob.example" } }
        });

        UseFakeHttp(_ => throw new InvalidOperationException("No fan-out expected - roster carries no unknown members"));

        await _service.ReceivePoolInviteNotice(
            bob,
            new PoolInviteNoticePayload
            {
                InviteId = "invite-1",
                FromFederationId = "bob-fed-id",
                PoolId = "pool-1",
                PoolName = "Movie Night",
                IconBase64 = new string('A', FederationFriendService.MaxPoolIconBase64Length + 1),
                Roster = new List<PoolMember> { new PoolMember { FederationId = "bob-fed-id", Name = "Bob", Url = "http://bob.example" } }
            },
            CancellationToken.None);

        Assert.Empty(_plugin.Configuration.IncomingPoolInvites);
        var pool = Assert.Single(_plugin.Configuration.Pools);
        Assert.Equal("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=", pool.IconBase64);
        Assert.Contains(pool.Members, m => m.Url == "http://bob.example");
    }

    [Fact]
    public async Task AcceptPoolInviteAsync_Success_JoinsPoolAndFansOutToUnknownMembers()
    {
        _plugin.Configuration.RemoteServers.Add(new RemoteServer
        {
            Id = "friend-1",
            Name = "Bob",
            Url = "http://bob.example",
            ApiKey = "key-1",
            FederationId = "bob-fed-id"
        });
        _plugin.Configuration.IncomingPoolInvites.Add(new PoolInvite
        {
            Id = "invite-1",
            PoolId = "pool-1",
            PoolName = "Movie Night",
            OwnerFederationId = "fed-owner",
            OwnerName = "Owner",
            RemoteServerUrl = "http://bob.example",
            RemoteServerName = "Bob",
            RemoteServerId = "bob-fed-id",
            Roster = new List<PoolMember>
            {
                new PoolMember { FederationId = "fed-owner", Name = "Owner", Url = "http://owner.example" },
                new PoolMember { FederationId = "bob-fed-id", Name = "Bob", Url = "http://bob.example" }
            },
            IconBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="
        });

        var introducedTo = new List<string>();
        UseFakeHttp(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url == "http://bob.example/Plugins/Federation/Pools/AcceptNotice")
            {
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (url.EndsWith("/Plugins/Federation/Friends/Request", StringComparison.Ordinal))
            {
                introducedTo.Add(url);
                return Json(HttpStatusCode.OK, new { success = true, serverName = "Introduced" });
            }

            throw new InvalidOperationException("Unexpected request to " + url);
        });

        var (success, message) = await _service.AcceptPoolInviteAsync("invite-1", CancellationToken.None);

        Assert.True(success, message);
        Assert.Empty(_plugin.Configuration.IncomingPoolInvites);

        var pool = Assert.Single(_plugin.Configuration.Pools);
        Assert.Equal("pool-1", pool.Id);
        Assert.Equal("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=", pool.IconBase64);
        Assert.Contains(pool.Members, m => m.Url == "http://local.test:8096");
        Assert.Contains(pool.Members, m => m.Url == "http://bob.example");
        Assert.Empty(introducedTo);
    }

    [Fact]
    public async Task RejectPoolInviteAsync_RemovesIncomingInviteAndNotifiesInviter()
    {
        _plugin.Configuration.RemoteServers.Add(new RemoteServer
        {
            Id = "friend-1",
            Name = "Bob",
            Url = "http://bob.example",
            ApiKey = "key-1",
            FederationId = "bob-fed-id"
        });
        _plugin.Configuration.IncomingPoolInvites.Add(new PoolInvite
        {
            Id = "invite-1",
            PoolId = "pool-1",
            PoolName = "Movie Night",
            RemoteServerUrl = "http://bob.example",
            RemoteServerName = "Bob",
            RemoteServerId = "bob-fed-id"
        });

        string? capturedUrl = null;
        UseFakeHttp(req =>
        {
            capturedUrl = req.RequestUri!.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var (success, _) = await _service.RejectPoolInviteAsync("invite-1", CancellationToken.None);

        Assert.True(success);
        Assert.Empty(_plugin.Configuration.IncomingPoolInvites);
        Assert.Equal("http://bob.example/Plugins/Federation/Pools/RejectNotice", capturedUrl);
    }

    [Theory]
    [InlineData("accept")]
    [InlineData("reject")]
    [InlineData("broadcast")]
    public async Task PoolNotices_DoNotUseFlexCredentials(string notification)
    {
        var flex = new RemoteServer
        {
            Kind = ServerKind.JellyfinAccount,
            Url = "https://flex.example",
            ApiKey = "test-account-token",
            FederationId = "former-peer"
        };
        _plugin.Configuration.RemoteServers.Add(flex);
        var pool = _service.CreatePool("Movie Night");
        pool.Members.Add(new PoolMember { FederationId = flex.FederationId, Url = flex.Url });
        _plugin.Configuration.IncomingPoolInvites.Add(new PoolInvite
        {
            Id = "invite-1", PoolId = pool.Id, RemoteServerId = flex.FederationId, RemoteServerUrl = flex.Url
        });

        var requests = 0;
        UseFakeHttp(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var (success, _) = notification switch
        {
            "accept" => await _service.AcceptPoolInviteAsync("invite-1", CancellationToken.None),
            "reject" => await _service.RejectPoolInviteAsync("invite-1", CancellationToken.None),
            "broadcast" => await _service.SetPoolIconAsync(pool.Id, null, CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(notification))
        };

        Assert.Equal(0, requests);
        Assert.Equal(notification != "accept", success);
    }

    [Fact]
    public void HandlePoolAcceptNotice_Success_AddsMemberToLocalPoolAndClearsOutgoingInvite()
    {
        var pool = _service.CreatePool("Movie Night");
        _plugin.Configuration.OutgoingPoolInvites.Add(new PoolInvite
        {
            Id = "invite-1",
            PoolId = pool.Id,
            RemoteServerUrl = "http://bob.example",
            RemoteServerName = "Bob",
            RemoteServerId = "bob-fed-id"
        });

        var result = _service.HandlePoolAcceptNotice(
            new RemoteServer { FederationId = "bob-fed-id", Url = "http://bob.example" },
            new PoolInviteResponsePayload { InviteId = "invite-1", FromFederationId = "bob-fed-id" });

        Assert.True(result);
        Assert.Empty(_plugin.Configuration.OutgoingPoolInvites);
        Assert.Contains(pool.Members, m => m.Url == "http://bob.example");
    }

    [Fact]
    public void HandlePoolRejectNotice_RemovesOutgoingInvite()
    {
        var pool = _service.CreatePool("Movie Night");
        _plugin.Configuration.OutgoingPoolInvites.Add(new PoolInvite { Id = "invite-1", PoolId = pool.Id, RemoteServerUrl = "http://bob.example" });

        Assert.True(_service.HandlePoolRejectNotice(new RemoteServer { Url = "http://bob.example" }, "invite-1"));

        Assert.Empty(_plugin.Configuration.OutgoingPoolInvites);
        Assert.DoesNotContain(pool.Members, m => m.Url == "http://bob.example");
    }

    [Fact]
    public void PoolCallbacks_FromDifferentFriend_DoNotChangeInviteOrRoster()
    {
        var pool = _service.CreatePool("Movie Night");
        _plugin.Configuration.OutgoingPoolInvites.Add(new PoolInvite
        {
            Id = "invite-1",
            PoolId = pool.Id,
            RemoteServerUrl = "http://bob.example",
            RemoteServerId = "bob-fed-id"
        });
        var attacker = new RemoteServer { FederationId = "mallory-fed-id", Url = "http://mallory.example" };
        var response = new PoolInviteResponsePayload { InviteId = "invite-1" };

        Assert.False(_service.HandlePoolAcceptNotice(attacker, response));
        Assert.False(_service.HandlePoolRejectNotice(attacker, "invite-1"));
        Assert.Single(_plugin.Configuration.OutgoingPoolInvites);
        Assert.DoesNotContain(pool.Members, m => m.Url == "http://bob.example");
    }

    [Fact]
    public async Task AcceptFriendRequestAsync_WithPoolInfo_AdoptsPoolAndIntroducesOtherMembers()
    {
        // We were invited into a pool that already has a third member ("C") besides
        // the inviter ("B") - accepting B's invite should both connect us to B (the
        // ordinary friend flow) and automatically send a *separate* friend request to
        // C so the mesh keeps forming, without C being connected to us silently.
        _plugin.Configuration.IncomingFriendRequests.Add(new FriendRequest
        {
            Id = "req-1",
            RemoteServerUrl = "http://b.example",
            RemoteServerName = "B",
            RemoteServerId = "fed-b",
            ApiKey = "key-from-b",
            PoolId = "pool-1",
            PoolName = "Movie Night",
            PoolOwnerFederationId = "fed-owner",
            PoolOwnerName = "Owner",
            PoolRoster = new List<PoolMember>
            {
                new PoolMember { FederationId = "fed-owner", Name = "Owner", Url = "http://owner.example" },
                new PoolMember { FederationId = "fed-b", Name = "B", Url = "http://b.example" },
                new PoolMember { FederationId = "fed-c", Name = "C", Url = "http://c.example" }
            }
        });

        var introducedTo = new List<string>();
        UseFakeHttp(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url == "http://b.example/Plugins/Federation/Friends/Accept")
            {
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (url.EndsWith("/Plugins/Federation/Friends/Request", StringComparison.Ordinal))
            {
                introducedTo.Add(url);
                return Json(HttpStatusCode.OK, new { success = true, serverName = "Introduced" });
            }

            throw new InvalidOperationException("Unexpected request to " + url);
        });

        var (success, message) = await _service.AcceptFriendRequestAsync("req-1", CancellationToken.None);

        Assert.True(success, message);

        // Connected to the inviter as an ordinary friend.
        Assert.Contains(_plugin.Configuration.RemoteServers, s => s.Url == "http://b.example");

        // Adopted the pool locally with the full roster (owner, B, C, and us).
        var pool = Assert.Single(_plugin.Configuration.Pools);
        Assert.Equal("pool-1", pool.Id);
        Assert.False(pool.IsOwner);
        Assert.Equal(4, pool.Members.Count);
        Assert.Contains(pool.Members, m => m.Url == "http://local.test:8096");

        Assert.Empty(introducedTo);
    }

    [Fact]
    public void LeavePool_RemovesLocalRecord()
    {
        var pool = _service.CreatePool("Temp Pool");

        var removed = _service.LeavePool(pool.Id);

        Assert.True(removed);
        Assert.Empty(_plugin.Configuration.Pools);
    }

    [Fact]
    public void LeavePool_UnknownPool_ReturnsFalse()
    {
        Assert.False(_service.LeavePool("does-not-exist"));
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }

    [Fact]
    public async Task ReceivePoolNotice_RosterWithPrivateOrMalformedUrls_IsNeitherStoredNorContacted()
    {
        var bob = new RemoteServer { Id = "friend-1", Name = "Bob", Url = "http://bob.example", ApiKey = "key-1", FederationId = "bob-fed-id" };
        _plugin.Configuration.RemoteServers.Add(bob);
        _plugin.Configuration.Pools.Add(new FederationPool
        {
            Id = "pool-1",
            Name = "Movie Night",
            Members = new List<PoolMember> { new PoolMember { FederationId = "bob-fed-id", Name = "Bob", Url = "http://bob.example" } }
        });

        var requested = new List<string>();
        UseFakeHttp(req =>
        {
            requested.Add(req.RequestUri!.ToString());
            return Json(HttpStatusCode.OK, new { success = true, serverName = "X" });
        });

        await _service.ReceivePoolNotice(
            bob,
            new PoolNoticePayload
            {
                FromFederationId = "bob-fed-id",
                PoolId = "pool-1",
                Roster = new List<PoolMember>
                {
                    new PoolMember { Name = "lan", Url = "http://10.255.255.254:8096" },
                    new PoolMember { Name = "loop", Url = "http://127.0.0.1:8096" },
                    new PoolMember { Name = "meta", Url = "http://169.254.169.254" },
                    new PoolMember { Name = "zero", Url = "http://0.0.0.0:8096" },
                    new PoolMember { Name = "ula", Url = "http://[fd00::1]:8096" },
                    new PoolMember { Name = "tailnet", Url = "http://100.101.102.103:8096" },
                    new PoolMember { Name = "magic", Url = "https://box.tail1234.ts.net" },
                    new PoolMember { Name = "junk", Url = "not a url" },
                    new PoolMember { Name = "ok", Url = "https://ok.example" }
                }
            },
            CancellationToken.None);
        await _service.PendingFanOut;

        var pool = Assert.Single(_plugin.Configuration.Pools);
        Assert.DoesNotContain(pool.Members, m => m.Url.Contains("192.168") || m.Url.Contains("127.0.0.1") || m.Url.Contains("169.254") || m.Url.Contains("0.0.0.0") || m.Url.Contains("fd00") || m.Url == "not a url");
        Assert.Contains(pool.Members, m => m.Url.Contains("100.101"));
        Assert.Contains(pool.Members, m => m.Url.Contains("ts.net"));
        Assert.Contains(pool.Members, m => m.Url == "https://ok.example");
        Assert.Empty(requested);
    }

    [Fact]
    public async Task ReceivePoolNotice_HugeRoster_IsCapped_AndFanOutDoesNotBlockTheRequest()
    {
        var bob = new RemoteServer { Id = "friend-1", Name = "Bob", Url = "http://bob.example", ApiKey = "key-1", FederationId = "bob-fed-id" };
        _plugin.Configuration.RemoteServers.Add(bob);
        _plugin.Configuration.Pools.Add(new FederationPool
        {
            Id = "pool-1",
            Name = "Movie Night",
            Members = new List<PoolMember> { new PoolMember { FederationId = "bob-fed-id", Name = "Bob", Url = "http://bob.example" } }
        });

        var gate = new ManualResetEventSlim(false);
        var posts = 0;
        UseFakeHttp(_ =>
        {
            Interlocked.Increment(ref posts);
            gate.Wait(TimeSpan.FromSeconds(10));
            return Json(HttpStatusCode.OK, new { success = true, serverName = "X" });
        });

        var roster = Enumerable.Range(0, 500).Select(i => new PoolMember { Name = "m" + i, Url = $"https://m{i}.example" }).ToList();
        var notice = _service.ReceivePoolNotice(
            bob,
            new PoolNoticePayload { FromFederationId = "bob-fed-id", PoolId = "pool-1", Roster = roster },
            CancellationToken.None);

        // Returns while the first introduction is still stuck in flight.
        Assert.True(notice.IsCompleted || await Task.WhenAny(notice, Task.Delay(2000)) == notice);
        Assert.False(_service.PendingFanOut.IsCompleted);
        Assert.True(_plugin.Configuration.Pools[0].Members.Count <= FederationFriendService.MaxPoolRosterEntries + 3);

        gate.Set();
        await _service.PendingFanOut;
        Assert.True(posts <= FederationFriendService.MaxPoolRosterEntries);
    }

    [Fact]
    public async Task ReceivePoolNotice_RepeatedRosters_CannotGrowPastCumulativeCap()
    {
        var bob = new RemoteServer { Id = "friend-1", Name = "Bob", Url = "http://bob.example", FederationId = "bob-fed-id" };
        var pool = new FederationPool
        {
            Id = "pool-1",
            Members = new List<PoolMember> { new PoolMember { FederationId = "bob-fed-id", Url = "http://bob.example" } }
        };
        _plugin.Configuration.Pools.Add(pool);

        for (var batch = 0; batch < 10; batch++)
        {
            var roster = Enumerable.Range(batch * 50, 50)
                .Select(i => new PoolMember { FederationId = $"f{i}", Url = $"https://m{i}.example" })
                .ToList();
            await _service.ReceivePoolNotice(
                bob,
                new PoolNoticePayload { FromFederationId = "bob-fed-id", PoolId = pool.Id, Roster = roster },
                CancellationToken.None);
        }

        await _service.PendingFanOut;
        Assert.Equal(FederationFriendService.MaxPoolMembers, pool.Members.Count);
    }
}
