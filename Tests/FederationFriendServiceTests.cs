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
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

/// <summary>
/// Covers the friend-request handshake in <see cref="FederationFriendService"/>:
/// sending a request, receiving one, accepting/rejecting, and the callbacks that
/// complete it on the sender's side. Network calls are faked via
/// <see cref="FederationFriendService.HttpClientOverride"/> so these run as fast,
/// deterministic unit tests instead of needing two live Jellyfin servers.
/// </summary>
[Collection("PluginInstance")]
public class FederationFriendServiceTests : IDisposable
{
    private readonly RealPluginInstance _plugin;
    private readonly List<AuthenticationInfo> _apiKeys = new();
    private readonly Mock<IAuthenticationManager> _authManager;
    private readonly Mock<IRemoteServerClientFactory> _clientFactory;
    private readonly FederationFriendService _service;

    public FederationFriendServiceTests()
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

    /// <summary>
    /// Routes every HTTP call the same responder: FederationFriendService's own
    /// direct calls (Send/Accept/Reject/Verify - via the static HttpClientOverride
    /// seam) as well as calls made through a RemoteServerClient (e.g.
    /// GetFriendsListAsync, which uses its own constructor-injected HttpClient, not
    /// the override). Both need the same fake so a friends-of-friends discovery test
    /// can fake both the "ask my friend for their friends" call and the "send a
    /// request to the friend-of-friend" call in one place.
    /// </summary>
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

    private bool AcceptCallback(FriendRequestPayload payload)
        => _service.HandleAcceptCallback(
            payload,
            _plugin.Configuration.OutgoingFriendRequests.SingleOrDefault(r => r.Id == payload.RequestId)?.ApiKey);

    private static HttpResponseMessage Json(HttpStatusCode status, object body)
        => new HttpResponseMessage(status) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    private void FillIncomingFriendRequests(int count)
    {
        for (var i = 0; i < count; i++)
        {
            _plugin.Configuration.IncomingFriendRequests.Add(new FriendRequest
            {
                Id = $"req-{i}",
                RemoteServerUrl = $"http://sender-{i}.example",
                RemoteServerName = $"Sender {i}",
                ApiKey = $"key-{i}",
                CreatedUtc = DateTime.UtcNow
            });
        }
    }

    [Fact]
    public async Task InvitationVerifiesDuringPostAndOnlyOncePerAddress()
    {
        string? requestId = null;
        var calls = 0;
        var verified = false;
        // The verification GET and the duplicate POST each use another scoped service.
        var another = new FederationFriendService(NullLogger<FederationFriendService>.Instance,
            _authManager.Object, Mock.Of<IServerApplicationHost>(), null!, Mock.Of<IHttpContextAccessor>(), _clientFactory.Object);
        Task<(bool Success, string Message)>? second = null;
        UseFakeHttp(request =>
        {
            calls++;
            var json = System.Text.Json.JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            requestId = json.RootElement.GetProperty("RequestId").GetString()!;
            verified = another.HasOutgoingRequest(requestId);
            if (calls == 1) second = another.SendFriendRequestAsync("https://friend.example/", default);
            return Json(HttpStatusCode.OK, new { success = true, serverName = "Friend" });
        });
        Assert.True((await _service.SendFriendRequestAsync("https://friend.example", default)).Success);
        Assert.False((await second!).Success);
        Assert.True(verified);
        Assert.Equal(1, calls);
        Assert.Equal(requestId, Assert.Single(_plugin.Configuration.OutgoingFriendRequests).Id);
    }

    [Fact]
    public async Task FailedSendReleasesAddressAndVerification()
    {
        var calls = 0;
        var sent = new List<string>();
        UseFakeHttp(req =>
        {
            using var json = System.Text.Json.JsonDocument.Parse(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            sent.Add(json.RootElement.GetProperty("RequestId").GetString()!);
            return ++calls == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : Json(HttpStatusCode.OK, new { success = true, serverName = "Friend" });
        });
        Assert.False((await _service.SendFriendRequestAsync("https://friend.example", default)).Success);
        Assert.False(_service.HasOutgoingRequest(Assert.Single(sent)));
        Assert.True((await _service.SendFriendRequestAsync("https://friend.example", default)).Success);
        Assert.Single(_plugin.Configuration.OutgoingFriendRequests);
    }

    [Fact]
    public void WithdrawalOnlyClearsItsMatchingPendingRequest()
    {
        FillIncomingFriendRequests(2);
        var friend = new RemoteServer { Id = "active" };
        _plugin.Configuration.RemoteServers.Add(friend);
        Assert.False(_service.WithdrawIncoming("req-1", null));
        Assert.False(_service.WithdrawIncoming("req-1", "key-0"));
        Assert.Equal(2, _plugin.Configuration.IncomingFriendRequests.Count);
        Assert.True(_service.WithdrawIncoming("req-1", "key-1"));
        Assert.False(_service.WithdrawIncoming("req-1", "key-1"));
        Assert.Equal("req-0", Assert.Single(_plugin.Configuration.IncomingFriendRequests).Id);
        Assert.Same(friend, Assert.Single(_plugin.Configuration.RemoteServers));
    }

    [Fact]
    public async Task RemovedFriendDropsOnlyTheirRowsAndReconnectRequestsEvenAfterRestart()
    {
        var config = _plugin.Configuration;
        config.LibraryMappings = [
            new() { LocalLibraryName = "Films", RemoteLibrarySources = [new() { ServerId = "leaving" }, new() { ServerId = "other" }] },
            new() { LocalLibraryName = "TV", RemoteServerIds = ["leaving", "other"] },
            new() { LocalLibraryName = "Home", RemoteServerIds = ["other"] }
        ];
        config.OutgoingFriendRequests.Add(new() { Id = "renew", ReplacesServerId = "leaving" });
        config.IncomingFriendRequests.Add(new() { Id = "keep", ReplacesServerId = "other" });
        var affected = FederationSyncService.DetachMappings(config, "leaving");
        Assert.True(affected.SetEquals(["Films", "TV"]));
        Assert.Empty(config.OutgoingFriendRequests);
        Assert.Equal("keep", Assert.Single(config.IncomingFriendRequests).Id);
        Assert.Equal("other", Assert.Single(config.LibraryMappings[0].RemoteLibrarySources).ServerId);
        Assert.Equal("other", Assert.Single(config.LibraryMappings[1].RemoteServerIds));
        var root = System.IO.Directory.CreateTempSubdirectory();
        try
        {
            var path = System.IO.Path.Combine(root.FullName, "catalog.json");
            var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
            cache.Initialize(path);
            var film = new MediaBrowser.Model.Dto.BaseItemDto { Id = Guid.NewGuid(), Name = "Film" };
            var remaining = Guid.NewGuid();
            cache.UpsertByProviderId("Films","imdb","tt1",film,"leaving",film.Id,0,"Movie");
            cache.UpsertByProviderId("Films","imdb","tt1",film,"other",remaining,1,"Movie");
            cache.UpsertRaw("Old","leaving",Guid.NewGuid(),film,0,"Movie");
            cache.SetSyncIndex("Films|leaving|id|Movie",new());
            cache.SetSyncIndex("Films|other|id|Movie",new());
            cache.SetPendingRemoval("Films|leaving",new() { Missing = [film.Id] });
            Assert.True(await cache.SaveAfterSelectedSyncAsync());
            cache.PruneRemovedFriend("leaving", affected);
            Assert.True(await cache.SaveAfterSelectedSyncAsync());
            Assert.Contains("Old", affected);
            var loaded = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
            loaded.Initialize(path);
            Assert.Equal("other",Assert.Single(Assert.Single(loaded.GetAllEntries()).GetSourcesSnapshot()).ServerId);
            Assert.NotNull(loaded.GetSyncIndex("Films|other|id|Movie"));
            Assert.Null(loaded.GetSyncIndex("Films|leaving|id|Movie"));
            Assert.Null(loaded.GetPendingRemoval("Films|leaving"));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task SharingChosenBeforeSending_AppliesWhenTheFriendAccepts()
    {
        UseFakeHttp(_ => Json(HttpStatusCode.OK, new { success = true, serverName = "Anna" }));

        var (sent, message) = await _service.SendFriendRequestAsync("http://anna.example", CancellationToken.None, sharing: new FriendSharing(false, new[] { "movies-lib" }));
        Assert.True(sent, message);
        var outgoing = Assert.Single(_plugin.Configuration.OutgoingFriendRequests);

        Assert.True(AcceptCallback(new FriendRequestPayload
        {
            RequestId = outgoing.Id,
            FromServerUrl = "http://anna.example",
            FromServerName = "Anna",
            FromServerId = "anna-1",
            ApiKeyForYou = "key-for-us",
            SupportsFederationToken = true
        }));

        var friend = Assert.Single(_plugin.Configuration.RemoteServers);
        Assert.False(friend.ShareAllLibraries);
        Assert.Equal(new List<string> { "movies-lib" }, friend.SharedLibraryFolderIds);
    }

    [Fact]
    public async Task EmptyRequest_SharesNothing_AndAcceptingWithAChoiceAppliesIt()
    {
        UseFakeHttp(_ => Json(HttpStatusCode.OK, new { success = true, serverName = "Ben" }));
        await _service.SendFriendRequestAsync("http://ben.example", CancellationToken.None, sharing: new FriendSharing(false, Array.Empty<string>()));
        var outgoing = Assert.Single(_plugin.Configuration.OutgoingFriendRequests);
        Assert.True(AcceptCallback(new FriendRequestPayload { RequestId = outgoing.Id, FromServerUrl = "http://ben.example", ApiKeyForYou = "k", SupportsFederationToken = true }));
        var ben = Assert.Single(_plugin.Configuration.RemoteServers);
        Assert.False(ben.ShareAllLibraries);
        Assert.Empty(ben.SharedLibraryFolderIds);

        _plugin.Configuration.IncomingFriendRequests.Add(new FriendRequest { Id = "in-1", RemoteServerUrl = "http://cara.example", RemoteServerName = "Cara", ApiKey = "k2" });
        var (accepted, msg) = await _service.AcceptFriendRequestAsync("in-1", CancellationToken.None, new FriendSharing(false, new[] { "music-lib" }));
        Assert.True(accepted, msg);
        var cara = _plugin.Configuration.RemoteServers.Single(s => s.Url == "http://cara.example");
        Assert.False(cara.ShareAllLibraries);
        Assert.Equal(new List<string> { "music-lib" }, cara.SharedLibraryFolderIds);

        // Without a choice (older pages and scripts) the old default stays.
        _plugin.Configuration.IncomingFriendRequests.Add(new FriendRequest { Id = "in-2", RemoteServerUrl = "http://dan.example", RemoteServerName = "Dan", ApiKey = "k3" });
        Assert.True((await _service.AcceptFriendRequestAsync("in-2", CancellationToken.None)).Success);
        Assert.True(_plugin.Configuration.RemoteServers.Single(s => s.Url == "http://dan.example").ShareAllLibraries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmationCannotRenewAReplacedOrEditedFriend(bool replace)
    {
        var peer = new RemoteServer { Url = "https://old.example", ApiKey = FederationTokenAuth.GenerateToken(),
            IssuedApiKey = FederationTokenAuth.GenerateToken(), FederationId = Guid.NewGuid().ToString("N") };
        var config = _plugin.Configuration;
        config.RemoteServers.Add(peer);
        var offered = FederationTokenAuth.GenerateToken();
        var request = new FriendRequest { Id = "incoming-reconnect", ReplacesServerId = peer.Id,
            RemoteServerUrl = peer.Url, RemoteServerId = peer.FederationId, ApiKey = offered };
        config.IncomingFriendRequests.Add(request);
        var callbacks = 0;
        UseFakeHttp(_ =>
        {
            callbacks++;
            if (replace) config.RemoteServers[0] = peer.WithEndpoint("https://other.example", FederationTokenAuth.GenerateToken());
            else peer.Url = "https://other.example";
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        Assert.False((await _service.AcceptFriendRequestAsync(request.Id, default)).Success);
        Assert.Equal(1, callbacks);
        Assert.Same(request, Assert.Single(config.IncomingFriendRequests));
        Assert.False(config.RemoteServers[0].ApiKey == offered);
        // A retry must not send the old pending approval to the new address.
        Assert.False((await _service.AcceptFriendRequestAsync(request.Id, default)).Success);
        Assert.Equal(1, callbacks);
    }

    [Theory]
    [InlineData("path")]
    [InlineData("credentials")]
    [InlineData("removed")]
    public async Task OutgoingReconnectRequiresTheSameFriendAtConfirmation(string change)
    {
        var friend = new RemoteServer { Url = "https://friend.example/Media", ApiKey = FederationTokenAuth.GenerateToken(),
            IssuedApiKey = FederationTokenAuth.GenerateToken(), FederationId = Guid.NewGuid().ToString("N") };
        var config = _plugin.Configuration;
        config.RemoteServers.Add(friend);
        UseFakeHttp(_ => Json(HttpStatusCode.OK, new { success = true }));
        Assert.True((await _service.ReconnectFriendAsync(friend.Id, default)).Success);
        var pending = Assert.Single(config.OutgoingFriendRequests);
        if (change == "removed") config.RemoteServers.Clear();
        else config.RemoteServers[0] = change == "path"
            ? friend.WithEndpoint("https://friend.example/media", friend.ApiKey)
            : friend.WithEndpoint(friend.Url, FederationTokenAuth.GenerateToken());
        Assert.False(AcceptCallback(new FriendRequestPayload { RequestId = pending.Id, FromServerId = friend.FederationId,
            ApiKeyForYou = FederationTokenAuth.GenerateToken(), SupportsFederationToken = true }));
        Assert.Same(pending, Assert.Single(config.OutgoingFriendRequests));
        if (change == "removed") Assert.Empty(config.RemoteServers);
        else Assert.True(Assert.Single(config.RemoteServers).IssuedApiKey == friend.IssuedApiKey);
    }

    [Fact]
    public async Task IncomingReconnectCannotTransferApprovalToNewCredentialsAtTheSameAddress()
    {
        var friend = new RemoteServer { Url = "https://friend.example/Media", ApiKey = FederationTokenAuth.GenerateToken(),
            IssuedApiKey = FederationTokenAuth.GenerateToken(), FederationId = Guid.NewGuid().ToString("N") };
        var config = _plugin.Configuration;
        config.RemoteServers.Add(friend);
        UseFakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var received = await _service.ReceiveFriendRequestAsync(new FriendRequestPayload { RequestId = "renew",
            FromServerUrl = friend.Url, FromServerId = friend.FederationId,
            ApiKeyForYou = FederationTokenAuth.GenerateToken(), SupportsFederationToken = true }, default);
        Assert.True(received.Success);
        var request = Assert.Single(config.IncomingFriendRequests);
        Assert.Equal(friend.Id, request.ReplacesServerId);
        config.RemoteServers[0] = friend.WithEndpoint(friend.Url, FederationTokenAuth.GenerateToken());
        var callbacks = 0;
        UseFakeHttp(_ => { callbacks++; return new HttpResponseMessage(HttpStatusCode.OK); });
        Assert.False((await _service.AcceptFriendRequestAsync(request.Id, default)).Success);
        Assert.Equal(0, callbacks);
        Assert.Same(request, Assert.Single(config.IncomingFriendRequests));
        Assert.True(Assert.Single(config.RemoteServers).IssuedApiKey == friend.IssuedApiKey);
    }

    [Fact]
    public async Task ReconnectCannotOverrideARequestRejectedDuringConfirmation()
    {
        var config = _plugin.Configuration;
        var peer = new RemoteServer { Url = "https://friend.example", ApiKey = FederationTokenAuth.GenerateToken(),
            IssuedApiKey = FederationTokenAuth.GenerateToken(), FederationId = Guid.NewGuid().ToString("N") };
        config.RemoteServers.Add(peer);
        var request = new FriendRequest { Id = "rejected-in-flight", ReplacesServerId = peer.Id,
            RemoteServerUrl = peer.Url, RemoteServerId = peer.FederationId, ApiKey = FederationTokenAuth.GenerateToken() };
        config.IncomingFriendRequests.Add(request);
        UseFakeHttp(_ => { config.IncomingFriendRequests.Remove(request); return new HttpResponseMessage(HttpStatusCode.OK); });
        Assert.False((await _service.AcceptFriendRequestAsync(request.Id, default)).Success);
        Assert.Same(peer, Assert.Single(config.RemoteServers));
        Assert.True(peer.ApiKey != request.ApiKey);
    }

    [Fact]
    public async Task UserRuleRevocationAndServerPublicationUseTheSameLock()
    {
        var config = _plugin.Configuration;
        var peer = new RemoteServer { Url = "https://before.example", ApiKey = FederationTokenAuth.GenerateToken(),
            IssuedApiKey = FederationTokenAuth.GenerateToken(), FederationId = Guid.NewGuid().ToString("N") };
        config.RemoteServers.Add(peer);
        var rule = new RemoteUserAccessRule { RemoteUserId = "viewer", Mode = RemoteUserAccessMode.Blocked };
        using var started = new ManualResetEventSlim();
        using var posted = new ManualResetEventSlim();
        UseFakeHttp(_ => { posted.Set(); return new HttpResponseMessage(HttpStatusCode.OK); });
        Task<(bool Success, string Message)> saving;
        lock (Plugin.Instance!.SharingLock)
        {
            saving = Task.Run(() => { started.Set(); return _service.SetRemoteUserAccessRuleAsync(peer.Id, rule, default); });
            Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
            posted.Wait(TimeSpan.FromMilliseconds(150));
            config.RemoteServers[0] = peer.WithEndpoint("https://changed.example", FederationTokenAuth.GenerateToken());
        }
        Assert.True((await saving.WaitAsync(TimeSpan.FromSeconds(5))).Success);
        Assert.Empty(peer.RemoteUserAccessRules);
        Assert.Same(rule, Assert.Single(config.RemoteServers[0].RemoteUserAccessRules));
        var incoming = new RemoteUserAccessRulesPayload { FromFederationId = peer.FederationId, Rules = [rule] };
        Assert.Equal(RemoteUserRulesUpdateResult.Invalid, _service.ReceiveRemoteUserAccessRules(peer, incoming));
        Assert.Empty(peer.FriendUserAccessRules);
    }

    [Fact]
    public async Task ReinstalledFriend_RequestFromKnownAddress_RenewsKeysOfTheExistingEntry()
    {
        var friend = new RemoteServer
        {
            Id = "friend-entry",
            Name = "Flix",
            Url = "http://flix.example",
            ApiKey = "old-key-for-them",
            IssuedApiKey = "old-key-from-them",
            FederationId = "flix-identity-1",
            Enabled = true,
            ShareAllLibraries = false,
            SharedLibraryFolderIds = new() { "movies" }
        };
        _plugin.Configuration.RemoteServers.Add(friend);
        var posts = new List<string>();
        UseFakeHttp(req =>
        {
            if (req.Method == HttpMethod.Post)
            {
                posts.Add(req.RequestUri!.ToString());
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        // The reinstalled server has a new identity and simply sends a friend request.
        var result = await _service.ReceiveFriendRequestAsync(new FriendRequestPayload
        {
            RequestId = "reinstall-1",
            FromServerUrl = "http://flix.example/",
            FromServerName = "Flix",
            FromServerId = "flix-identity-2",
            ApiKeyForYou = "new-key-for-us",
            SupportsFederationToken = true
        }, CancellationToken.None);
        Assert.True(result.Success);
        var request = Assert.Single(_plugin.Configuration.IncomingFriendRequests);
        Assert.Equal("friend-entry", request.ReplacesServerId);
        Assert.True(request.IdentityChanged);

        var (accepted, message) = await _service.AcceptFriendRequestAsync("reinstall-1", CancellationToken.None);

        Assert.True(accepted, message);
        var entry = Assert.Single(_plugin.Configuration.RemoteServers);
        Assert.Equal("friend-entry", entry.Id);
        Assert.Equal("new-key-for-us", entry.ApiKey);
        Assert.NotEqual("old-key-from-them", entry.IssuedApiKey);
        Assert.False(string.IsNullOrEmpty(entry.IssuedApiKey));
        Assert.Equal("flix-identity-2", entry.FederationId);
        Assert.Equal(new List<string> { "movies" }, entry.SharedLibraryFolderIds);
        Assert.False(entry.ShareAllLibraries);
        Assert.Equal("http://flix.example/Plugins/Federation/Friends/Accept", Assert.Single(posts));
        Assert.Empty(_plugin.Configuration.IncomingFriendRequests);
    }

    [Fact]
    public async Task RequestFromAnUnknownAddress_IsANormalFriendRequest()
    {
        _plugin.Configuration.RemoteServers.Add(new RemoteServer { Id = "friend-entry", Name = "Flix", Url = "http://flix.example", FederationId = "flix-identity-1", Enabled = true });
        UseFakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK));

        var result = await _service.ReceiveFriendRequestAsync(new FriendRequestPayload
        {
            RequestId = "other-1",
            FromServerUrl = "http://impostor.example",
            FromServerName = "Flix",
            FromServerId = "flix-identity-1",
            ApiKeyForYou = "key",
            SupportsFederationToken = true
        }, CancellationToken.None);

        Assert.True(result.Success);
        var request = Assert.Single(_plugin.Configuration.IncomingFriendRequests);
        Assert.Null(request.ReplacesServerId);
    }

    [Fact]
    public async Task OurReconnect_GoesToTheStoredAddress_AndAcceptanceOnlyRenewsKeys()
    {
        var friend = new RemoteServer { Id = "friend-entry", Name = "Flix", Url = "http://flix.example", ApiKey = "old-out", IssuedApiKey = "old-in", FederationId = "flix-1", Enabled = true, Kind = ServerKind.Jellyfin };
        _plugin.Configuration.RemoteServers.Add(friend);
        var posts = new List<string>();
        UseFakeHttp(req =>
        {
            posts.Add(req.RequestUri!.ToString());
            return Json(HttpStatusCode.OK, new { success = true, serverName = "Flix" });
        });

        var (sent, message) = await _service.ReconnectFriendAsync("friend-entry", CancellationToken.None);
        Assert.True(sent, message);
        Assert.Equal("http://flix.example/Plugins/Federation/Friends/Request", Assert.Single(posts));
        var outgoing = Assert.Single(_plugin.Configuration.OutgoingFriendRequests);
        Assert.Equal("friend-entry", outgoing.ReplacesServerId);

        // The accept callback names a different address; only the keys may change.
        Assert.True(AcceptCallback(new FriendRequestPayload
        {
            RequestId = outgoing.Id,
            FromServerUrl = "http://attacker.example",
            FromServerName = "Someone else",
            FromServerId = "flix-2",
            ApiKeyForYou = "new-out",
            SupportsFederationToken = true
        }));

        var entry = Assert.Single(_plugin.Configuration.RemoteServers);
        Assert.Equal("friend-entry", entry.Id);
        Assert.Equal("http://flix.example", entry.Url);
        Assert.Equal("Flix", entry.Name);
        Assert.Equal("new-out", entry.ApiKey);
        Assert.Equal(outgoing.ApiKey, entry.IssuedApiKey);
        Assert.Equal("flix-2", entry.FederationId);
        Assert.Empty(_plugin.Configuration.OutgoingFriendRequests);
    }

    [Fact]
    public async Task SecondReconnectRequest_WhileOneIsPending_IsRefused()
    {
        _plugin.Configuration.RemoteServers.Add(new RemoteServer { Id = "friend-entry", Name = "Flix", Url = "http://flix.example", Enabled = true });
        UseFakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK));
        FriendRequestPayload Payload(string id) => new() { RequestId = id, FromServerUrl = "http://flix.example", FromServerName = "Flix", FromServerId = "x", ApiKeyForYou = "k", SupportsFederationToken = true };

        Assert.True((await _service.ReceiveFriendRequestAsync(Payload("r1"), CancellationToken.None)).Success);
        Assert.False((await _service.ReceiveFriendRequestAsync(Payload("r2"), CancellationToken.None)).Success);
        Assert.Single(_plugin.Configuration.IncomingFriendRequests);
    }

    [Fact]
    public async Task InternalRelayKey_DeletedInJellyfin_IsReplaced_ValidKeyIsKept()
    {
        FederationFriendService.ResetRelayKeyCheckForTests();
        try
        {
            var first = await _service.GetOrCreateInternalRelayApiKeyAsync();
            Assert.Single(_apiKeys);
            Assert.Equal(first, await _service.GetOrCreateInternalRelayApiKeyAsync(forceCheck: true));
            Assert.Single(_apiKeys);

            // An admin deletes the key under Dashboard > API Keys. Within the
            // check interval the stored key is still used...
            _apiKeys.Clear();
            Assert.Equal(first, await _service.GetOrCreateInternalRelayApiKeyAsync());

            // ...until a request is rejected and forces a check.
            var renewed = await _service.GetOrCreateInternalRelayApiKeyAsync(forceCheck: true);
            Assert.NotEqual(first, renewed);
            Assert.Equal(renewed, Assert.Single(_apiKeys).AccessToken);
            Assert.Equal(string.Empty, _plugin.Configuration.InternalRelayApiKey);

            _apiKeys.Clear();
            var again = await _service.GetOrCreateInternalRelayApiKeyAsync(forceCheck: true);
            Assert.NotEqual(renewed, again);
            Assert.Equal(again, Assert.Single(_apiKeys).AccessToken);
            Assert.Equal(string.Empty, _plugin.Configuration.InternalRelayApiKey);
        }
        finally
        {
            FederationFriendService.ResetRelayKeyCheckForTests();
        }
    }

    [Fact]
    public void GetOrCreateLocalFederationId_IsStableAcrossCalls()
    {
        var first = _service.GetOrCreateLocalFederationId();
        var second = _service.GetOrCreateLocalFederationId();

        Assert.False(string.IsNullOrEmpty(first));
        Assert.Equal(first, second);
    }

    [Fact]
    public async Task DiscoverFriendsOfFriendsAsync_Disabled_DoesNothing()
    {
        _plugin.Configuration.RemoteServers.Add(new RemoteServer { Id = "b", Url = "http://friend-b.example", Name = "B", Enabled = true });
        var calls = 0;
        UseFakeHttp(_ => { calls++; return new HttpResponseMessage(HttpStatusCode.OK); });

        var sent = await _service.DiscoverFriendsOfFriendsAsync(CancellationToken.None);

        Assert.Equal(0, sent);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task RefreshDiscoveredServersAsync_SkipsPlexAndAddresslessCompanionEntries()
    {
        _plugin.Configuration.RemoteServers.Add(new RemoteServer
        {
            Id = "plex",
            Kind = ServerKind.Plex,
            Url = "https://plex.example",
            Enabled = true
        });
        _plugin.Configuration.RemoteServers.Add(new RemoteServer
        {
            Id = "receiver",
            Kind = ServerKind.Companion,
            Url = string.Empty,
            Enabled = true
        });

        var found = await _service.RefreshDiscoveredServersAsync(CancellationToken.None);

        Assert.Equal(0, found);
        _clientFactory.Verify(f => f.GetClient(It.IsAny<RemoteServer>()), Times.Never);
    }

    [Fact]
    public async Task DiscoverFriendsOfFriendsAsync_CachesCandidate_WithoutSendingRequest()
    {
        _plugin.Configuration.AllowFriendsOfFriends = true;
        _plugin.Configuration.RemoteServers.Add(new RemoteServer { Id = "b", Url = "http://friend-b.example", Name = "B", Enabled = true });

        UseFakeHttp(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url == "http://friend-b.example/Plugins/Federation/Friends/List")
            {
                return Json(HttpStatusCode.OK, new { allowsIntroductions = true, friends = new[] { new { name = "C", url = "http://friend-c.example" } } });
            }

            throw new InvalidOperationException("Unexpected request to " + url);
        });

        var found = await _service.DiscoverFriendsOfFriendsAsync(CancellationToken.None);

        Assert.Equal(1, found);
        Assert.Empty(_plugin.Configuration.OutgoingFriendRequests);
        Assert.Equal("http://friend-c.example", Assert.Single(_service.SearchDiscoveredServers("C")).Url);
    }

    [Fact]
    public async Task DiscoverFriendsOfFriendsAsync_AlreadyAFriend_DoesNotResend()
    {
        _plugin.Configuration.AllowFriendsOfFriends = true;
        _plugin.Configuration.RemoteServers.Add(new RemoteServer { Id = "b", Url = "http://friend-b.example", Name = "B", Enabled = true });
        _plugin.Configuration.RemoteServers.Add(new RemoteServer { Id = "c", Url = "http://friend-c.example", Name = "C", Enabled = true });

        UseFakeHttp(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url == "http://friend-b.example/Plugins/Federation/Friends/List")
            {
                return Json(HttpStatusCode.OK, new { allowsIntroductions = true, friends = new[] { new { name = "C", url = "http://friend-c.example" } } });
            }

            throw new InvalidOperationException("Should not have requested " + url + " - already a friend");
        });

        var sent = await _service.DiscoverFriendsOfFriendsAsync(CancellationToken.None);

        Assert.Equal(0, sent);
    }

    [Fact]
    public async Task DiscoverFriendsOfFriendsAsync_SkipsItself()
    {
        _plugin.Configuration.AllowFriendsOfFriends = true;
        _plugin.Configuration.ServerUrl = "http://local.test:8096";
        _plugin.Configuration.RemoteServers.Add(new RemoteServer { Id = "b", Url = "http://friend-b.example", Name = "B", Enabled = true });

        UseFakeHttp(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url == "http://friend-b.example/Plugins/Federation/Friends/List")
            {
                return Json(HttpStatusCode.OK, new { allowsIntroductions = true, friends = new[] { new { name = "Me", url = "http://local.test:8096" } } });
            }

            throw new InvalidOperationException("Should not have requested " + url + " - that's us");
        });

        var sent = await _service.DiscoverFriendsOfFriendsAsync(CancellationToken.None);

        Assert.Equal(0, sent);
    }

    [Fact]
    public async Task SendFriendRequestAsync_Success_MintsTokenAndStoresOutgoingRequest()
    {
        var calls = 0;
        FriendRequestPayload? sentPayload = null;
        UseFakeHttp(req =>
        {
            calls++;
            Assert.Equal("http://friend.example/Plugins/Federation/Friends/Request", req.RequestUri!.ToString());
            sentPayload = System.Text.Json.JsonSerializer.Deserialize<FriendRequestPayload>(
                req.Content!.ReadAsStringAsync().Result,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return Json(HttpStatusCode.OK, new { success = true, serverName = "Friend Server" });
        });

        var (success, message) = await _service.SendFriendRequestAsync("http://friend.example", CancellationToken.None);

        Assert.True(success, message);
        Assert.Equal(1, calls);
        var outgoing = Assert.Single(_plugin.Configuration.OutgoingFriendRequests);
        Assert.Equal("http://friend.example", outgoing.RemoteServerUrl);
        Assert.Equal("Friend Server", outgoing.RemoteServerName);
        Assert.False(string.IsNullOrEmpty(outgoing.ApiKey));
        Assert.True(sentPayload?.SupportsFederationToken);
        Assert.Equal(outgoing.ApiKey, sentPayload?.ApiKeyForYou);
    }

    [Fact]
    public async Task SendFriendRequestAsync_RemoteRejects_DoesNotStoreOutgoingRequest()
    {
        UseFakeHttp(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var (success, _) = await _service.SendFriendRequestAsync("http://friend.example", CancellationToken.None);

        Assert.False(success);
        Assert.Empty(_plugin.Configuration.OutgoingFriendRequests);
    }

    [Fact]
    public async Task SendFriendRequestAsync_AlreadyFriends_FailsWithoutCallingRemote()
    {
        _plugin.Configuration.RemoteServers.Add(new RemoteServer { Id = "x", Url = "http://friend.example", Name = "Friend" });
        var calls = 0;
        UseFakeHttp(_ => { calls++; return new HttpResponseMessage(HttpStatusCode.OK); });

        var (success, message) = await _service.SendFriendRequestAsync("http://friend.example", CancellationToken.None);

        Assert.False(success);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task SendFriendRequestAsync_LanUrl_StillContactsRemote()
    {
        var calls = 0;
        UseFakeHttp(req =>
        {
            calls++;
            Assert.Equal("http://192.168.1.20:8096/Plugins/Federation/Friends/Request", req.RequestUri!.ToString());
            return Json(HttpStatusCode.OK, new { success = true, serverName = "Lan Friend" });
        });

        var (success, message) = await _service.SendFriendRequestAsync("http://192.168.1.20:8096", CancellationToken.None);

        Assert.True(success, message);
        Assert.Equal(1, calls);
        var outgoing = Assert.Single(_plugin.Configuration.OutgoingFriendRequests);
        Assert.Equal("http://192.168.1.20:8096", outgoing.RemoteServerUrl);
    }

    [Fact]
    public void VerifyHttpClient_DoesNotFollowRedirects()
        => Assert.False(FederationFriendService.DefaultVerifyHandler.AllowAutoRedirect);

    [Fact]
    public async Task ReceiveFriendRequestAsync_Valid_StoresIncomingRequest_AndMarksVerifiedWhenSenderConfirms()
    {
        UseFakeHttp(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var payload = new FriendRequestPayload
        {
            RequestId = "req-1",
            FromServerUrl = "http://sender.example",
            FromServerName = "Sender",
            FromServerId = "sender-id",
            ApiKeyForYou = "key-from-sender",
            SupportsFederationToken = true
        };

        var result = await _service.ReceiveFriendRequestAsync(payload, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("This Server", result.ServerName);
        var incoming = Assert.Single(_plugin.Configuration.IncomingFriendRequests);
        Assert.Equal("http://sender.example", incoming.RemoteServerUrl);
        Assert.Equal("key-from-sender", incoming.ApiKey);
        Assert.True(incoming.Verified);
    }

    [Fact]
    public async Task ReceiveFriendRequestAsync_SenderDoesNotConfirm_StoresAsUnverified()
    {
        UseFakeHttp(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var payload = new FriendRequestPayload
        {
            RequestId = "req-1",
            FromServerUrl = "http://sender.example",
            FromServerName = "Sender",
            ApiKeyForYou = "key-from-sender",
            SupportsFederationToken = true
        };

        var result = await _service.ReceiveFriendRequestAsync(payload, CancellationToken.None);

        Assert.True(result.Success);
        var incoming = Assert.Single(_plugin.Configuration.IncomingFriendRequests);
        Assert.False(incoming.Verified);
    }

    [Fact]
    public async Task ReceiveFriendRequestAsync_MissingFederationTokenSupport_Rejected()
    {
        var payload = new FriendRequestPayload
        {
            RequestId = "req-1",
            FromServerUrl = "http://sender.example",
            FromServerName = "Sender",
            ApiKeyForYou = "key-from-sender"
        };

        var result = await _service.ReceiveFriendRequestAsync(payload, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Empty(_plugin.Configuration.IncomingFriendRequests);
    }

    [Fact]
    public async Task ReceiveFriendRequestAsync_Malformed_Fails_AndStoresNothing()
    {
        var result = await _service.ReceiveFriendRequestAsync(new FriendRequestPayload(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Empty(_plugin.Configuration.IncomingFriendRequests);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8096")]
    [InlineData("http://192.168.1.10:8096")]
    [InlineData("http://10.0.0.5:8096")]
    [InlineData("http://172.16.0.2:8096")]
    [InlineData("http://169.254.169.254")]
    [InlineData("http://100.64.1.20:8096")]
    [InlineData("http://localhost:8096")]
    [InlineData("http://metadata.google.internal")]
    [InlineData("http://[::1]:8096")]
    [InlineData("http://[fc00::1]:8096")]
    [InlineData("http://[fe80::1]:8096")]
    [InlineData("http://[::ffff:169.254.169.254]")]
    public async Task ReceiveFriendRequestAsync_PrivateFromServerUrl_StoresUnverifiedWithoutFetching(string fromUrl)
    {
        var calls = 0;
        UseFakeHttp(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var payload = new FriendRequestPayload
        {
            RequestId = "req-private",
            FromServerUrl = fromUrl,
            FromServerName = "Sender",
            ApiKeyForYou = "key-from-sender",
            SupportsFederationToken = true
        };

        var result = await _service.ReceiveFriendRequestAsync(payload, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(0, calls);
        var incoming = Assert.Single(_plugin.Configuration.IncomingFriendRequests);
        Assert.Equal(fromUrl, incoming.RemoteServerUrl);
        Assert.False(incoming.Verified);
    }

    [Fact]
    public async Task ReceiveFriendRequestAsync_VerifyRedirect_LeavesUnverified()
    {
        UseFakeHttp(req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            Assert.DoesNotContain("169.254.169.254", req.RequestUri!.ToString(), StringComparison.Ordinal);
            return new HttpResponseMessage(HttpStatusCode.Found)
            {
                Headers = { Location = new Uri("http://169.254.169.254/latest/meta-data/") }
            };
        });

        var payload = new FriendRequestPayload
        {
            RequestId = "req-redirect",
            FromServerUrl = "http://sender.example",
            FromServerName = "Sender",
            ApiKeyForYou = "key-from-sender",
            SupportsFederationToken = true
        };

        var result = await _service.ReceiveFriendRequestAsync(payload, CancellationToken.None);

        Assert.True(result.Success);
        var incoming = Assert.Single(_plugin.Configuration.IncomingFriendRequests);
        Assert.False(incoming.Verified);
    }

    [Fact]
    public async Task ReceiveFriendRequestAsync_DuplicateRequestId_IsIdempotent()
    {
        var verifyCalls = 0;
        UseFakeHttp(_ =>
        {
            verifyCalls++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var payload = new FriendRequestPayload
        {
            RequestId = "req-dup",
            FromServerUrl = "http://sender.example",
            FromServerName = "Sender",
            ApiKeyForYou = "key-from-sender",
            SupportsFederationToken = true
        };

        var first = await _service.ReceiveFriendRequestAsync(payload, CancellationToken.None);
        var second = await _service.ReceiveFriendRequestAsync(payload, CancellationToken.None);

        Assert.True(first.Success);
        Assert.True(second.Success);
        Assert.Equal(2, verifyCalls);
        var incoming = Assert.Single(_plugin.Configuration.IncomingFriendRequests);
        Assert.Equal("req-dup", incoming.Id);
        Assert.Equal("key-from-sender", incoming.ApiKey);
    }

    [Fact]
    public async Task ReceiveFriendRequestAsync_AtCap_RejectsNewRequest()
    {
        FillIncomingFriendRequests(FederationFriendService.MaxPendingIncomingFriendRequests);
        var calls = 0;
        UseFakeHttp(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var result = await _service.ReceiveFriendRequestAsync(
            new FriendRequestPayload
            {
                RequestId = "req-new",
                FromServerUrl = "http://new-sender.example",
                FromServerName = "New Sender",
                ApiKeyForYou = "key-new",
                SupportsFederationToken = true
            },
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("too many pending friend requests", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, calls);
        Assert.Equal(FederationFriendService.MaxPendingIncomingFriendRequests, _plugin.Configuration.IncomingFriendRequests.Count);
        Assert.DoesNotContain(_plugin.Configuration.IncomingFriendRequests, r => r.Id == "req-new");
    }

    [Fact]
    public async Task ReceiveFriendRequestAsync_FloodLeavesReconnectCapacity_AndLimitsSourceIp()
    {
        FillIncomingFriendRequests(FederationFriendService.MaxPendingIncomingFriendRequests - 5);
        UseFakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK));
        FriendRequestPayload Payload(string id, string url) => new()
        {
            RequestId = id,
            FromServerUrl = url,
            FromServerName = "Sender",
            ApiKeyForYou = "key",
            SupportsFederationToken = true
        };

        Assert.False((await _service.ReceiveFriendRequestAsync(Payload("unknown", "http://unknown.example"), CancellationToken.None)).Success);
        _plugin.Configuration.RemoteServers.Add(new RemoteServer { Id = "known", Url = "http://known.example", Kind = ServerKind.Jellyfin });
        Assert.True((await _service.ReceiveFriendRequestAsync(Payload("known-request", "http://known.example"), CancellationToken.None)).Success);

        _plugin.Configuration.IncomingFriendRequests.Clear();
        var sourceAddress = "test-" + Guid.NewGuid().ToString("N");
        for (var i = 0; i < 5; i++)
        {
            Assert.True((await _service.ReceiveFriendRequestAsync(Payload($"flood-{i}", $"http://flood-{i}.example"), CancellationToken.None, sourceAddress)).Success);
        }

        Assert.False((await _service.ReceiveFriendRequestAsync(Payload("flood-last", "http://flood-last.example"), CancellationToken.None, sourceAddress)).Success);
    }

    [Fact]
    public async Task ReceiveFriendRequestAsync_DuplicateRequestIdAtCap_DoesNotConsumeSlot()
    {
        FillIncomingFriendRequests(FederationFriendService.MaxPendingIncomingFriendRequests);
        _plugin.Configuration.IncomingFriendRequests[0].Id = "req-dup";
        UseFakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK));

        var result = await _service.ReceiveFriendRequestAsync(
            new FriendRequestPayload
            {
                RequestId = "req-dup",
                FromServerUrl = "http://sender-0.example",
                FromServerName = "Sender 0",
                ApiKeyForYou = "key-0",
                SupportsFederationToken = true
            },
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(FederationFriendService.MaxPendingIncomingFriendRequests, _plugin.Configuration.IncomingFriendRequests.Count);
        Assert.Single(_plugin.Configuration.IncomingFriendRequests, r => r.Id == "req-dup");
    }

    [Fact]
    public async Task ReceiveFriendRequestAsync_StaleIncoming_SweptToMakeRoomForNewRequest()
    {
        FillIncomingFriendRequests(FederationFriendService.MaxPendingIncomingFriendRequests);
        _plugin.Configuration.IncomingFriendRequests.ForEach(r => r.CreatedUtc = DateTime.UtcNow.AddDays(-2));
        var staleId = _plugin.Configuration.IncomingFriendRequests[0].Id;
        UseFakeHttp(_ => new HttpResponseMessage(HttpStatusCode.OK));

        var result = await _service.ReceiveFriendRequestAsync(
            new FriendRequestPayload
            {
                RequestId = "req-new",
                FromServerUrl = "http://new-sender.example",
                FromServerName = "New Sender",
                ApiKeyForYou = "key-new",
                SupportsFederationToken = true
            },
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Single(_plugin.Configuration.IncomingFriendRequests);
        Assert.DoesNotContain(_plugin.Configuration.IncomingFriendRequests, r => r.Id == staleId);
        Assert.Contains(_plugin.Configuration.IncomingFriendRequests, r => r.Id == "req-new");
    }

    [Fact]
    public async Task AcceptFriendRequestAsync_ConfirmsWithSender_AddsFriendUsingTheirKey()
    {
        _plugin.Configuration.IncomingFriendRequests.Add(new FriendRequest
        {
            Id = "req-1",
            RemoteServerUrl = "http://sender.example",
            RemoteServerName = "Sender",
            ApiKey = "key-from-sender"
        });

        UseFakeHttp(req =>
        {
            Assert.Equal("http://sender.example/Plugins/Federation/Friends/Accept", req.RequestUri!.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var (success, message) = await _service.AcceptFriendRequestAsync("req-1", CancellationToken.None);

        Assert.True(success, message);
        Assert.Empty(_plugin.Configuration.IncomingFriendRequests);
        var server = Assert.Single(_plugin.Configuration.RemoteServers);
        Assert.Equal("http://sender.example", server.Url);
        Assert.Equal("key-from-sender", server.ApiKey);
        Assert.Equal("Sender", server.Name);
    }

    [Fact]
    public async Task AcceptFriendRequestAsync_SenderUnreachable_DoesNotAddFriend()
    {
        _plugin.Configuration.IncomingFriendRequests.Add(new FriendRequest
        {
            Id = "req-1",
            RemoteServerUrl = "http://sender.example",
            RemoteServerName = "Sender",
            ApiKey = "key-from-sender"
        });

        UseFakeHttp(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var (success, _) = await _service.AcceptFriendRequestAsync("req-1", CancellationToken.None);

        Assert.False(success);
        Assert.Empty(_plugin.Configuration.RemoteServers);

        // The incoming request is untouched so the admin can retry later.
        Assert.Single(_plugin.Configuration.IncomingFriendRequests);
    }

    [Fact]
    public async Task RejectFriendRequestAsync_RemovesRequest_RegardlessOfNotifyOutcome()
    {
        _plugin.Configuration.IncomingFriendRequests.Add(new FriendRequest { Id = "req-1", RemoteServerUrl = "http://sender.example" });
        UseFakeHttp(_ => throw new HttpRequestException("sender is offline"));

        var (success, _) = await _service.RejectFriendRequestAsync("req-1", CancellationToken.None);

        Assert.True(success);
        Assert.Empty(_plugin.Configuration.IncomingFriendRequests);
    }

    [Fact]
    public async Task CancelOutgoingFriendRequestAsync_RemovesRequest()
    {
        _plugin.Configuration.OutgoingFriendRequests.Add(new FriendRequest { Id = "req-1", RemoteServerUrl = "http://friend.example", ApiKey = "key-1" });

        var (success, _) = await _service.CancelOutgoingFriendRequestAsync("req-1", CancellationToken.None);

        Assert.True(success);
        Assert.Empty(_plugin.Configuration.OutgoingFriendRequests);
    }

    [Fact]
    public void HandleAcceptCallback_AddsFriend_UsingGivenKey_AndClearsOutgoingRequest()
    {
        _plugin.Configuration.OutgoingFriendRequests.Add(new FriendRequest { Id = "req-1", RemoteServerUrl = "http://friend.example", RemoteServerName = "Friend", ApiKey = "pending" });

        var accepted = AcceptCallback(new FriendRequestPayload
        {
            RequestId = "req-1",
            FromServerUrl = "http://friend.example",
            FromServerName = "Friend",
            ApiKeyForYou = "key-from-friend",
            SupportsFederationToken = true
        });

        Assert.True(accepted);
        Assert.Empty(_plugin.Configuration.OutgoingFriendRequests);
        var server = Assert.Single(_plugin.Configuration.RemoteServers);
        Assert.Equal("key-from-friend", server.ApiKey);
        Assert.Equal("http://friend.example", server.Url);
    }

    [Fact]
    public void HandleAcceptCallback_UnknownRequestId_DoesNothing()
    {
        var accepted = AcceptCallback(new FriendRequestPayload { RequestId = "does-not-exist", ApiKeyForYou = "key", SupportsFederationToken = true });

        Assert.False(accepted);
        Assert.Empty(_plugin.Configuration.RemoteServers);
    }

    [Fact]
    public void HandleAcceptCallback_MissingFederationTokenSupport_Rejected()
    {
        _plugin.Configuration.OutgoingFriendRequests.Add(new FriendRequest { Id = "req-1", RemoteServerUrl = "http://friend.example", RemoteServerName = "Friend", ApiKey = "pending" });

        var accepted = AcceptCallback(new FriendRequestPayload
        {
            RequestId = "req-1",
            FromServerUrl = "http://friend.example",
            ApiKeyForYou = "key-from-friend"
        });

        Assert.False(accepted);
        Assert.Empty(_plugin.Configuration.RemoteServers);
        Assert.Single(_plugin.Configuration.OutgoingFriendRequests);
    }

    [Fact]
    public void HandleRejectCallbackAsync_RemovesOutgoingRequest()
    {
        _plugin.Configuration.OutgoingFriendRequests.Add(new FriendRequest { Id = "req-1", ApiKey = "key-1" });

        Assert.True(_service.HandleRejectCallbackAsync("req-1", "key-1"));

        Assert.Empty(_plugin.Configuration.OutgoingFriendRequests);
    }

    [Fact]
    public void HandleAcceptCallback_StoresTheKeyWeMinted_AsIssuedApiKey()
    {
        // The key minted for the friend when the outgoing request was first sent
        // (FriendRequest.ApiKey) must survive onto the resulting RemoteServer as
        // IssuedApiKey, so it can be revoked later if this friendship is removed -
        // previously it was minted, sent, and then simply forgotten.
        _plugin.Configuration.OutgoingFriendRequests.Add(new FriendRequest
        {
            Id = "req-1",
            RemoteServerUrl = "http://friend.example",
            RemoteServerName = "Friend",
            ApiKey = "key-we-minted-for-them"
        });

        AcceptCallback(new FriendRequestPayload
        {
            RequestId = "req-1",
            FromServerUrl = "http://friend.example",
            FromServerName = "Friend",
            ApiKeyForYou = "key-from-friend",
            SupportsFederationToken = true
        });

        var server = Assert.Single(_plugin.Configuration.RemoteServers);
        Assert.Equal("key-from-friend", server.ApiKey);
        Assert.Equal("key-we-minted-for-them", server.IssuedApiKey);
    }

    [Fact]
    public async Task NotifyAndRevokeOnUnfriendAsync_NotifiesFriend()
    {
        var posted = false;
        FederationFriendService.HttpClientOverride = new HttpClient(new FakeHandler(req =>
        {
            posted = req.RequestUri!.ToString().EndsWith("/Plugins/Federation/Friends/Unfriend", StringComparison.Ordinal);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        var server = new RemoteServer { Url = "http://friend.example", ApiKey = "their-token", IssuedApiKey = "issued-token" };

        await _service.NotifyAndRevokeOnUnfriendAsync(server, CancellationToken.None);

        Assert.True(posted);
    }

    [Theory]
    [InlineData(ServerKind.JellyfinAccount)]
    [InlineData(ServerKind.Plex)]
    [InlineData(ServerKind.Companion)]
    public async Task NotifyAndRevokeOnUnfriendAsync_NonJellyfinFriend_DoesNotPost(ServerKind kind)
    {
        var requests = 0;
        UseFakeHttp(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var server = new RemoteServer { Kind = kind, Url = "https://remote.example", ApiKey = "test-native-credential" };

        await _service.NotifyAndRevokeOnUnfriendAsync(server, CancellationToken.None);

        Assert.Equal(0, requests);
    }

    [Fact]
    public async Task NotifyAndRevokeOnUnfriendAsync_NotifyFailure_DoesNotThrow()
    {
        FederationFriendService.HttpClientOverride = new HttpClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));

        var server = new RemoteServer { Url = "http://friend.example", ApiKey = "their-token", IssuedApiKey = "issued-token" };

        // Their access is cut the moment the caller deletes this RemoteServer
        // entry (FederationTokenAuth only ever matches a token against a
        // currently-configured friend) - this method's only remaining job is a
        // best-effort notification, which must never throw even when it fails
        // (offline, unreachable, or an old plugin version without this endpoint).
        await _service.NotifyAndRevokeOnUnfriendAsync(server, CancellationToken.None);
    }

    [Fact]
    public void FindByFederationId_MatchesOnFederationId_CaseInsensitive()
    {
        _plugin.Configuration.RemoteServers.Add(new RemoteServer { Id = "s1", FederationId = "ABC-123" });

        var found = _service.FindByFederationId("abc-123");

        Assert.NotNull(found);
        Assert.Equal("s1", found!.Id);
    }

    [Fact]
    public void FindByFederationId_UnknownId_ReturnsNull()
    {
        Assert.Null(_service.FindByFederationId("does-not-exist"));
        Assert.Null(_service.FindByFederationId(null));
    }

    [Fact]
    public void CreateCompanionFriend_Success_AddsCompanionServer_AndReturnsConnectCode()
    {
        var (success, message, connectCode) = _service.CreateCompanionFriend("Alex's Plex", false, new List<string> { "folder-1" });

        Assert.True(success, message);
        Assert.False(string.IsNullOrEmpty(connectCode));

        var server = Assert.Single(_plugin.Configuration.RemoteServers);
        Assert.Equal(ServerKind.Companion, server.Kind);
        Assert.Equal("Alex's Plex", server.Name);
        Assert.False(server.ShareAllLibraries);
        Assert.Equal(new List<string> { "folder-1" }, server.SharedLibraryFolderIds);
        Assert.False(string.IsNullOrEmpty(server.IssuedApiKey));
        Assert.True(server.Enabled);

        var decoded = System.Text.Json.JsonDocument.Parse(Convert.FromBase64String(connectCode!)).RootElement;
        Assert.Equal("http://local.test:8096", decoded.GetProperty("url").GetString());
        Assert.Equal(server.IssuedApiKey, decoded.GetProperty("token").GetString());
        Assert.Equal("Alex's Plex", decoded.GetProperty("name").GetString());
    }

    [Fact]
    public void CreateCompanionFriend_NoLocalUrlConfigured_Fails()
    {
        _plugin.Configuration.ServerUrl = string.Empty;

        var (success, _, connectCode) = _service.CreateCompanionFriend("Alex's Plex", true, null);

        Assert.False(success);
        Assert.Null(connectCode);
        Assert.Empty(_plugin.Configuration.RemoteServers);
    }

    [Fact]
    public void CreateCompanionFriend_BlankName_DefaultsToPlexFriend()
    {
        var (success, _, _) = _service.CreateCompanionFriend(string.Empty, true, null);

        Assert.True(success);
        Assert.Equal("Plex friend", Assert.Single(_plugin.Configuration.RemoteServers).Name);
    }

    [Fact]
    public void CreateCompanionFriend_AssignsFederationId_SoMintedPlaybackTokensResolve()
    {
        var (success, _, _) = _service.CreateCompanionFriend("Alex's Plex", true, null);

        Assert.True(success);
        var server = Assert.Single(_plugin.Configuration.RemoteServers);
        Assert.False(string.IsNullOrEmpty(server.FederationId));
    }

    [Fact]
    public void EnsureFederationId_EmptyId_BackfillsAndPersists()
    {
        var server = new RemoteServer { Kind = ServerKind.Companion, Name = "Legacy companion" };
        _plugin.Configuration.RemoteServers.Add(server);

        _service.EnsureFederationId(server);

        Assert.False(string.IsNullOrEmpty(server.FederationId));
        Assert.Equal(
            server.FederationId,
            _plugin.Configuration.RemoteServers.Single(s => s.Id == server.Id).FederationId);
    }

    [Fact]
    public void EnsureFederationId_ExistingId_IsNoOp()
    {
        var server = new RemoteServer { FederationId = "keep-me" };

        _service.EnsureFederationId(server);

        Assert.Equal("keep-me", server.FederationId);
    }

    [Fact]
    public void EnsureFederationId_AfterBackfill_PlaybackTokenBindsToResolvableFriend()
    {
        // Simulates the 0.0.116 Companion break end to end: an entry with an
        // empty FederationId minted playback tokens bound to "", which
        // FindByFederationId could never re-resolve at stream time - every
        // DirectStream request from that friend 403'd. After the heal, the same
        // mint/resolve round trip finds the friend again.
        var server = new RemoteServer { Kind = ServerKind.Companion, Name = "Legacy companion" };
        _plugin.Configuration.RemoteServers.Add(server);
        _service.EnsureFederationId(server);

        var tokenService = new FederationPlaybackTokenService();
        var token = tokenService.Issue("item-1", server.FederationId);

        Assert.True(tokenService.TryValidate(token, "item-1", out var ownerFederationId));
        Assert.NotNull(_service.FindByFederationId(ownerFederationId));
    }

    [Fact]
    public void GetCompanionConnectCode_ReconstructsFromStoredToken_WithoutRotatingIt()
    {
        var (_, _, firstCode) = _service.CreateCompanionFriend("Alex's Plex", true, null);
        var server = Assert.Single(_plugin.Configuration.RemoteServers);

        var (success, message, secondCode) = _service.GetCompanionConnectCode(server);

        Assert.True(success, message);
        Assert.Equal(firstCode, secondCode);
    }

    [Fact]
    public void GetCompanionConnectCode_NoIssuedToken_Fails()
    {
        var server = new RemoteServer { Kind = ServerKind.Companion, Name = "Alex's Plex" };

        var (success, _, connectCode) = _service.GetCompanionConnectCode(server);

        Assert.False(success);
        Assert.Null(connectCode);
    }

    [Fact]
    public async Task ConnectPlexCompanionAsync_ClaimsCompanionCode_AndMapsSharedLibraries()
    {
        PlexCompanionService.HttpClientOverride = new HttpClient(new FakeHandler(req =>
        {
            Assert.Equal("https://friend.ts.net/api/link/complete", req.RequestUri!.ToString());
            return Json(HttpStatusCode.OK, new
            {
                plexUrl = "https://1-2-3-4.hash.plex.direct:32400",
                plexToken = "plex-server-token",
                serverName = "Alex Plex",
                libraries = new[]
                {
                    new { sectionKey = "1", title = "Movies", type = "movie" },
                    new { sectionKey = "2", title = "TV", type = "show" }
                }
            });
        }));

        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            """{"url":"https://friend.ts.net","token":"claim-token","name":"Alex Plex"}"""));

        var (success, message, server) = await _service.ConnectPlexCompanionAsync(payload, CancellationToken.None);

        Assert.True(success, message);
        Assert.NotNull(server);
        Assert.Equal(ServerKind.Plex, server!.Kind);
        Assert.Equal("https://1-2-3-4.hash.plex.direct:32400", server.Url);
        Assert.Equal("plex-server-token", server.ApiKey);
        Assert.Equal(new List<string> { "1", "2" }, server.AllowedExternalLibraryIds);
        Assert.Equal(StreamingMode.Proxy, server.StreamingMode);
        Assert.Contains(_plugin.Configuration.LibraryMappings, m => m.LocalLibraryName == "Movies" && m.RemoteLibrarySources.Any(s => s.RemoteLibraryId == "1"));
        Assert.Contains(_plugin.Configuration.LibraryMappings, m => m.LocalLibraryName == "Shows" && m.RemoteLibrarySources.Any(s => s.RemoteLibraryId == "2"));
    }

    [Fact]
    public async Task ConnectPlexCompanionAsync_RejectsLanOrTailscalePlexUrl()
    {
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            """{"url":"http://100.64.1.20:32400","token":"plex-token","name":"LAN Plex","claim":false}"""));

        var (success, message, server) = await _service.ConnectPlexCompanionAsync(payload, CancellationToken.None);

        Assert.False(success);
        Assert.Null(server);
        Assert.Contains("Tailscale", message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(_plugin.Configuration.RemoteServers);
    }

    [Fact]
    public async Task ConnectPlexCompanionAsync_DirectPublicPlexCode_ConnectsWithoutClaim()
    {
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            """{"url":"https://5-6-7-8.hash.plex.direct:32400","token":"plex-token","name":"Remote Plex","claim":false,"libraries":[{"sectionKey":"9","title":"Films","type":"movie"}]}"""));

        var (success, message, server) = await _service.ConnectPlexCompanionAsync(payload, CancellationToken.None);

        Assert.True(success, message);
        Assert.Equal("https://5-6-7-8.hash.plex.direct:32400", server!.Url);
        Assert.Equal("plex-token", server.ApiKey);
        Assert.Equal(new List<string> { "9" }, server.AllowedExternalLibraryIds);
        Assert.Contains(_plugin.Configuration.LibraryMappings, m => m.LocalLibraryName == "Movies");
    }

    [Fact]
    public async Task ConnectPlexCompanionAsync_CompanionClaimError_SurfacesRemoteMessage()
    {
        PlexCompanionService.HttpClientOverride = new HttpClient(new FakeHandler(_ =>
            Json(HttpStatusCode.BadRequest, new { error = "This connect code is invalid or has expired. Generate a new one." })));

        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            """{"url":"https://friend.ts.net","token":"stale","name":"Alex Plex"}"""));

        var (success, message, server) = await _service.ConnectPlexCompanionAsync(payload, CancellationToken.None);

        Assert.False(success);
        Assert.Null(server);
        Assert.Contains("expired", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReceivePlexOffer_StoresPendingShare_WithoutConnectingYet()
    {
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            """{"url":"https://example-peer.tail123456.ts.net","token":"claim-token","name":"example-peer","claim":true}"""));

        var (success, message) = _service.ReceivePlexOffer(payload);

        Assert.True(success, message);
        var offer = Assert.Single(_plugin.Configuration.IncomingPlexOffers);
        Assert.Equal("example-peer", offer.ServerName);
        Assert.Equal("https://example-peer.tail123456.ts.net", offer.CompanionUrl);
        Assert.Empty(_plugin.Configuration.RemoteServers);
    }

    [Fact]
    public async Task AcceptPlexOfferAsync_ConnectsStoredCode()
    {
        PlexCompanionService.HttpClientOverride = new HttpClient(new FakeHandler(req =>
        {
            Assert.Equal("https://friend.ts.net/api/link/complete", req.RequestUri!.ToString());
            return Json(HttpStatusCode.OK, new
            {
                plexUrl = "https://friend.ts.net/plex/peer-1",
                plexToken = "relay-token",
                serverName = "Alex Plex",
                libraries = new[] { new { sectionKey = "1", title = "Movies", type = "movie" } }
            });
        }));

        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            """{"url":"https://friend.ts.net","token":"claim-token","name":"Alex Plex","claim":true}"""));
        _service.ReceivePlexOffer(payload);
        var id = Assert.Single(_plugin.Configuration.IncomingPlexOffers).Id;

        var (success, message, server) = await _service.AcceptPlexOfferAsync(id, CancellationToken.None);

        Assert.True(success, message);
        Assert.NotNull(server);
        Assert.Empty(_plugin.Configuration.IncomingPlexOffers);
        Assert.Equal("https://friend.ts.net/plex/peer-1", server!.Url);
    }

    [Fact]
    public async Task ConnectPlexCompanionAsync_ClaimTlsFailure_UsesFallbackPlexRelay()
    {
        PlexCompanionService.HttpClientOverride = new HttpClient(new FakeHandler(_ =>
            throw new HttpRequestException(
                "The SSL connection could not be established, see inner exception.",
                new System.IO.IOException("Received an unexpected EOF or 0 bytes from the transport stream."))));

        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            """{"url":"https://example-peer.tail123456.ts.net","token":"claim-token","name":"example-peer","claim":true,"fallbackUrl":"https://relay.plex.direct:443","fallbackToken":"plex-token","libraries":[{"sectionKey":"1","title":"Movies","type":"movie"}]}"""));

        var (success, message, server) = await _service.ConnectPlexCompanionAsync(payload, CancellationToken.None);

        Assert.True(success, message);
        Assert.Equal("https://relay.plex.direct:443", server!.Url);
        Assert.Equal("plex-token", server.ApiKey);
    }

    [Fact]
    public async Task ConnectPlexCompanionAsync_FunnelTlsFailure_TellsFriendToUsePlexRelay()
    {
        PlexCompanionService.HttpClientOverride = new HttpClient(new FakeHandler(_ =>
            throw new HttpRequestException(
                "The SSL connection could not be established, see inner exception.",
                new System.IO.IOException("Received an unexpected EOF or 0 bytes from the transport stream."))));

        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            """{"url":"https://example-peer.tail123456.ts.net","token":"claim-token","name":"example-peer","claim":true}"""));

        var (success, message, server) = await _service.ConnectPlexCompanionAsync(payload, CancellationToken.None);

        Assert.False(success);
        Assert.Null(server);
        Assert.Contains("example-peer.tail123456.ts.net", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("TLS", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Plex Remote Access", message, StringComparison.OrdinalIgnoreCase);
        Assert.True(PlexCompanionService.IsTlsHandshakeFailure(
            new HttpRequestException("SSL", new System.IO.IOException("unexpected EOF"))));
    }

    [Fact]
    public async Task ConnectPlexCompanionAsync_FunnelIsPlex_TellsFriendToResendDirectShare()
    {
        PlexCompanionService.HttpClientOverride = new HttpClient(new FakeHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<MediaContainer size=\"0\"></MediaContainer>", Encoding.UTF8, "application/xml")
            }));

        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            """{"url":"https://example-peer.tail123456.ts.net","token":"claim-token","name":"example-peer","claim":true}"""));

        var (success, message, server) = await _service.ConnectPlexCompanionAsync(payload, CancellationToken.None);

        Assert.False(success);
        Assert.Null(server);
        Assert.Contains("Plex, not Companion", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("send the share request again", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DiscoverFriendsOfFriendsAsync_SkipsPrivateCandidates_AndNonJellyfinFriends()
    {
        _plugin.Configuration.AllowFriendsOfFriends = true;
        _plugin.Configuration.RemoteServers.Add(new RemoteServer { Id = "b", Url = "http://friend-b.example", Name = "B", Enabled = true });
        _plugin.Configuration.RemoteServers.Add(new RemoteServer { Id = "plex", Kind = ServerKind.Plex, Url = "https://plex.example", Name = "P", Enabled = true });
        _plugin.Configuration.RemoteServers.Add(new RemoteServer { Id = "recv", Kind = ServerKind.Companion, Url = string.Empty, Name = "R", Enabled = true });

        var requested = new List<string>();
        UseFakeHttp(req =>
        {
            var url = req.RequestUri!.ToString();
            requested.Add(url);
            if (url == "http://friend-b.example/Plugins/Federation/Friends/List")
            {
                return Json(HttpStatusCode.OK, new
                {
                    allowsIntroductions = true,
                    friends = new[]
                    {
                        new { name = "lan", url = "http://10.0.0.5:8096" },
                        new { name = "meta", url = "http://169.254.169.254" },
                        new { name = "ok", url = "http://friend-c.example" }
                    }
                });
            }

            return Json(HttpStatusCode.OK, new { success = true, serverName = "C" });
        });

        var sent = await _service.DiscoverFriendsOfFriendsAsync(CancellationToken.None);

        Assert.Equal(1, sent);
        Assert.DoesNotContain(requested, u => u.Contains("10.0.0.5") || u.Contains("169.254") || u.Contains("plex.example"));
    }

    [Fact]
    public async Task DiscoverFriendsOfFriendsAsync_CachesCandidatesWithoutContactingThem()
    {
        _plugin.Configuration.AllowFriendsOfFriends = true;
        _plugin.Configuration.RemoteServers.Add(new RemoteServer { Id = "b", Url = "http://friend-b.example", Name = "B", Enabled = true });
        UseFakeHttp(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/Friends/List", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, new { allowsIntroductions = true, friends = Enumerable.Range(0, 30).Select(i => new { name = "n" + i, url = $"http://cand{i}.example" }).ToArray() });
            }

            throw new InvalidOperationException("A discovered candidate was contacted: " + url);
        });

        var found = await _service.DiscoverFriendsOfFriendsAsync(CancellationToken.None);

        Assert.Equal(30, found);
        Assert.Empty(_plugin.Configuration.OutgoingFriendRequests);
    }

    [Fact]
    public void HandleRejectCallbackAsync_RequiresPendingCredential()
    {
        _plugin.Configuration.OutgoingFriendRequests.Add(new FriendRequest
        {
            Id = "req-1",
            RemoteServerUrl = "http://friend.example",
            ApiKey = "pending-secret"
        });

        Assert.False(_service.HandleRejectCallbackAsync("req-1"));
        Assert.False(_service.HandleRejectCallbackAsync("req-1", "wrong"));
        Assert.Single(_plugin.Configuration.OutgoingFriendRequests);
        Assert.Empty(_plugin.Configuration.DeclinedDiscoveryCandidates);

        Assert.True(_service.HandleRejectCallbackAsync("req-1", "pending-secret"));
        Assert.Empty(_plugin.Configuration.OutgoingFriendRequests);
        Assert.Single(_plugin.Configuration.DeclinedDiscoveryCandidates);
    }

    [Fact]
    public async Task DiscoverFriendsOfFriendsAsync_FactoryThrowing_DoesNotAbortThePass()
    {
        _plugin.Configuration.AllowFriendsOfFriends = true;
        _plugin.Configuration.RemoteServers.Add(new RemoteServer { Id = "bad", Url = "http://bad.example", Name = "Bad", Enabled = true });
        _plugin.Configuration.RemoteServers.Add(new RemoteServer { Id = "b", Url = "http://friend-b.example", Name = "B", Enabled = true });
        UseFakeHttp(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/Friends/List", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, new { allowsIntroductions = true, friends = new[] { new { name = "C", url = "http://friend-c.example" } } });
            }

            return Json(HttpStatusCode.OK, new { success = true, serverName = "C" });
        });
        _clientFactory.Setup(f => f.GetClient(It.Is<RemoteServer>(s => s.Id == "bad"))).Throws(new UriFormatException("bad"));

        Assert.Equal(1, await _service.DiscoverFriendsOfFriendsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task DiscoveryIgnoresSlowRepliesAndDropsSuggestionsAfterReconfiguration()
    {
        var slow = new RemoteServer { Id = "slow", Url = "https://slow.example", Enabled = true };
        var healthy = new RemoteServer { Id = "ok", Url = "https://healthy.example", Enabled = true };
        _plugin.Configuration.RemoteServers = [slow, healthy];
        var stalled = new SlowDiscovery();
        UseFakeHttp(_ => Json(HttpStatusCode.OK, new { allowsIntroductions = true, friends = new[]
        {
            new { name = "One", url = "https://one.example" }, new { name = "One", url = "https://one.example/" }
        } }));
        _clientFactory.Setup(f => f.GetClient(slow)).Returns(new RemoteServerClient(slow, NullLogger.Instance,
            new HttpClient(stalled) { BaseAddress = new Uri(slow.Url) }));
        _service.DiscoveryTimeout = TimeSpan.FromMilliseconds(500);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        Assert.Equal(1, await _service.RefreshDiscoveredServersAsync(stop.Token));
        Assert.True(stalled.Cancelled);
        Assert.Single(_service.SearchDiscoveredServers(null));
        healthy.ApiKey = FederationTokenAuth.GenerateToken();
        Assert.Empty(_service.SearchDiscoveredServers(null));
        Assert.Empty(_plugin.Configuration.OutgoingFriendRequests);
    }

    private sealed class SlowDiscovery : HttpMessageHandler
    {
        internal bool Cancelled;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { Cancelled = token.IsCancellationRequested; }
            throw new InvalidOperationException();
        }
    }

    [Fact]
    public async Task RefreshDiscoveredServersAsync_DropsWhatAFriendNoLongerLists_AndOrphans()
    {
        var friend = new RemoteServer { Id = "dd-b", Url = "http://dd-b.example", Name = "DDB", Enabled = true };
        _plugin.Configuration.RemoteServers.Add(friend);
        var listed = new[] { new { name = "X", url = "http://dd-x.example" }, new { name = "Y", url = "http://dd-y.example" } };
        var allows = true;
        UseFakeHttp(_ => Json(HttpStatusCode.OK, new { allowsIntroductions = allows, friends = allows ? listed : Array.Empty<object>().Select(o => new { name = "", url = "" }).ToArray() }));

        await _service.RefreshDiscoveredServersAsync(CancellationToken.None);
        Assert.Equal(2, _service.SearchDiscoveredServers(null).Count(d => d.DiscoveredViaFriendName == "DDB"));

        listed = new[] { new { name = "X", url = "http://dd-x.example" } };
        await _service.RefreshDiscoveredServersAsync(CancellationToken.None);
        Assert.Single(_service.SearchDiscoveredServers(null), d => d.DiscoveredViaFriendName == "DDB");

        allows = false; // friend turned introductions off: an answer, so its entries go
        await _service.RefreshDiscoveredServersAsync(CancellationToken.None);
        Assert.DoesNotContain(_service.SearchDiscoveredServers(null), d => d.DiscoveredViaFriendName == "DDB");

        allows = true;
        listed = new[] { new { name = "X", url = "http://dd-x.example" } };
        await _service.RefreshDiscoveredServersAsync(CancellationToken.None);
        friend.Enabled = false; // orphan: its friend is switched off
        await _service.RefreshDiscoveredServersAsync(CancellationToken.None);
        Assert.DoesNotContain(_service.SearchDiscoveredServers(null), d => d.DiscoveredViaFriendName == "DDB");
    }

    [Fact]
    public async Task RefreshDiscoveredServersAsync_UnreadableReply_KeepsWhatWasFound()
    {
        var friend = new RemoteServer { Id = "dd-c", Url = "http://dd-c.example", Name = "DDC", Enabled = true };
        _plugin.Configuration.RemoteServers.Add(friend);
        var garbled = false;
        UseFakeHttp(_ => garbled
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>nope</html>") }
            : Json(HttpStatusCode.OK, new { allowsIntroductions = true, friends = new[] { new { name = "Z", url = "http://dd-z.example" } } }));

        await _service.RefreshDiscoveredServersAsync(CancellationToken.None);
        garbled = true;
        await _service.RefreshDiscoveredServersAsync(CancellationToken.None);

        Assert.Single(_service.SearchDiscoveredServers(null), d => d.DiscoveredViaFriendName == "DDC");
    }

    [Fact]
    public async Task GetFriendsListAsync_OnlyExplicitNoOrRealListMeansEmpty()
    {
        var server = new RemoteServer { Id = "g", Url = "http://g.example", Name = "G", ApiKey = "k" };
        async Task<List<FriendListEntry>?> Ask(string body)
        {
            var client = new RemoteServerClient(server, NullLogger.Instance, new HttpClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) })) { BaseAddress = new Uri(server.Url) });
            return await client.GetFriendsListAsync();
        }

        Assert.Empty(await Ask("{\"allowsIntroductions\":false,\"friends\":[]}") ?? throw new Xunit.Sdk.XunitException("null"));
        Assert.Empty(await Ask("{\"allowsIntroductions\":true,\"friends\":[]}") ?? throw new Xunit.Sdk.XunitException("null"));
        Assert.Null(await Ask("garbled"));
        Assert.Null(await Ask("{}"));
        Assert.Null(await Ask("null"));
        Assert.Null(await Ask("{\"allowsIntroductions\":true}"));
    }

    [Fact]
    public void HandleAcceptCallback_UsesTheAddressWeSentTheRequestTo_NotThePayloads()
    {
        _plugin.Configuration.OutgoingFriendRequests.Add(new FriendRequest { Id = "req-9", RemoteServerUrl = "http://friend.example/", RemoteServerName = "Friend", ApiKey = "pending" });

        Assert.True(AcceptCallback(new FriendRequestPayload
        {
            RequestId = "req-9",
            FromServerUrl = "http://evil.example",
            FromServerName = "Friend",
            ApiKeyForYou = "key-from-friend",
            SupportsFederationToken = true
        }));

        Assert.Equal("http://friend.example", Assert.Single(_plugin.Configuration.RemoteServers).Url);
    }

    [Fact]
    public void TokenCarryingClients_DoNotFollowRedirectsAutomatically()
    {
        Assert.False(FederationFriendService.DefaultTokenHandler.AllowAutoRedirect);
        Assert.False(FederationAvailabilityService.ProbeHandler.AllowAutoRedirect);
    }

    [Theory]
    [InlineData("http://a.example/x", "https://a.example/x", true)]
    [InlineData("https://a.example/x", "https://a.example/y", true)]
    [InlineData("https://a.example/x", "http://a.example/x", false)]
    [InlineData("http://a.example/x", "http://b.example/x", false)]
    [InlineData("http://a.example:8096/x", "http://a.example:9/x", false)]
    public void TokenRedirect_OnlyFollowsSameHostHops(string from, string to, bool expected)
        => Assert.Equal(expected, TokenRedirect.IsSameHostHop(new Uri(from), new Uri(to)));

    [Fact]
    public async Task TokenRedirect_SameHostHopKeepsToken_CrossHostHopIsNotFollowed()
    {
        var seen = new List<(string Url, string? Token)>();
        var handler = new FakeHandler(req =>
        {
            seen.Add((req.RequestUri!.ToString(), req.Headers.TryGetValues("X-Federation-Token", out var v) ? v.First() : null));
            if (req.RequestUri.Host == "a.example" && req.RequestUri.Scheme == "http")
            {
                var r = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                r.Headers.Location = new Uri("https://a.example/p");
                return r;
            }

            if (req.RequestUri.Host == "c.example")
            {
                var r = new HttpResponseMessage(HttpStatusCode.Found);
                r.Headers.Location = new Uri("http://evil.example/steal");
                return r;
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var client = new HttpClient(handler);
        HttpRequestMessage Make(string url)
        {
            var m = new HttpRequestMessage(HttpMethod.Get, url);
            m.Headers.TryAddWithoutValidation("X-Federation-Token", "tok");
            return m;
        }

        using var up = await TokenRedirect.SendAsync(client, () => Make("http://a.example/p"), CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, up.StatusCode);
        Assert.Equal(("https://a.example/p", "tok"), seen[^1]);

        seen.Clear();
        using var away = await TokenRedirect.SendAsync(client, () => Make("http://c.example/p"), CancellationToken.None);
        Assert.Equal(HttpStatusCode.Found, away.StatusCode);
        Assert.DoesNotContain(seen, s => s.Url.Contains("evil.example"));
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
}
