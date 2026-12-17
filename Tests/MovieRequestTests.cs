using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Jellyfin.Plugin.Federation.Services.Pairing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class MovieRequestTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly Mock<ILibraryManager> _library = new();
    private readonly Mock<IUserManager> _users = new();
    private readonly FederationItemCache _cache = new(NullLogger<FederationItemCache>.Instance);
    private readonly User _viewer = new("private viewer", "auth", "reset") { Id = Guid.NewGuid() };
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly Mock<Movie> _movie = new();
    private readonly MovieTitle _title = new("Paper Sky", 2024);

    public MovieRequestTests()
    {
        _viewer.AddDefaultPermissions();
        _users.Setup(u => u.GetUserById(_viewer.Id)).Returns(_viewer);
        _movie.SetupAllProperties();
        _movie.Object.Id = Guid.NewGuid();
        _movie.Object.Name = "Paper Sky";
        _movie.Object.ProductionYear = 2024;
        _movie.Object.Path = Path.Combine(_dir, "private.mkv");
        _movie.Setup(m => m.IsVisible(_viewer, false)).Returns(true);
        _library.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.User == _viewer))).Returns(new BaseItem[] { _movie.Object });
    }

    private readonly Guid _here = Guid.NewGuid();
    private readonly Guid _there = Guid.NewGuid();
    private readonly RemoteServer _friend = new()
    {
        Id = Guid.NewGuid().ToString(), Url = "https://friend.invalid", Name = "private name",
        ApiKey = FederationTokenAuth.GenerateToken(), IssuedApiKey = FederationTokenAuth.GenerateToken()
    };

    private void Connect()
    {
        _plugin.Configuration.LocalFederationId = _here.ToString();
        _friend.FederationId = _there.ToString();
        _plugin.Configuration.RemoteServers.Add(_friend);
    }

    private MovieRequestsController Controller(string dir = "local", HttpMessageHandler? handler = null, User? user = null)
    {
        var auth = new Mock<IAuthorizationContext>();
        var info = new AuthorizationInfo { IsAuthenticated = true };
        typeof(AuthorizationInfo).GetProperty("User")!.SetValue(info, user ?? _viewer);
        auth.Setup(a => a.GetAuthorizationInfo(It.IsAny<HttpContext>())).ReturnsAsync(info);
        var peer = new MovieRequestPeer(new HttpClient(handler ?? Mock.Of<HttpMessageHandler>()));
        var catalog = new MovieRequestCatalog(_library.Object, _cache, _users.Object, peer);
        return new MovieRequestsController(auth.Object, new MovieRequestService(
            new MovieRequestBook(Path.Combine(_dir, dir)), peer, catalog, new FederationPeerAccessService(_library.Object)))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private static T Value<T>(IActionResult result) => Assert.IsType<T>(Assert.IsType<OkObjectResult>(result).Value);
    private static void Error(int status, IActionResult result) => Assert.Equal(status, Assert.IsAssignableFrom<StatusCodeResult>(result).StatusCode);

    private static MovieRequestOwner PolicyRow(MovieRequestsController api) => Assert.Single(Value<MovieRequestSettings>(api.Admin()).Friends);

    private static MovieRequestPolicy Edit(MovieRequestOwner row, bool send, bool receive)
        => new(row.ServerId, send, receive, row.Revision);

    private static NoContentResult Save(MovieRequestsController api, bool send, bool receive)
        => Assert.IsType<NoContentResult>(api.Policy(Edit(PolicyRow(api), send, receive)));

    [Fact]
    public void StaleTabCannotRestoreRevokedConsentAfterAnotherTabSaves()
    {
        Connect();
        var api = Controller();
        Save(api, true, true);
        var first = PolicyRow(api);
        var second = PolicyRow(api);
        Assert.Equal(first.Revision, second.Revision);
        Assert.IsType<NoContentResult>(api.Policy(Edit(first, true, false)));
        Error(409, api.Policy(Edit(second, false, true)));
        var fresh = PolicyRow(api);
        Assert.True(fresh.Send);
        Assert.False(fresh.Receive);
        Assert.Equal(first.OwnerCode, fresh.OwnerCode);
        Assert.IsType<NoContentResult>(api.Policy(Edit(fresh, false, false)));
    }

    [Fact]
    public void PolicyEditCannotFollowAReusedServerIdToANewPairing()
    {
        Connect();
        var api = Controller();
        var stale = PolicyRow(api);
        _plugin.Configuration.RemoteServers[0] = new RemoteServer
        {
            Id = _friend.Id, Url = _friend.Url, FederationId = _friend.FederationId,
            ApiKey = FederationTokenAuth.GenerateToken(), IssuedApiKey = FederationTokenAuth.GenerateToken()
        };
        Error(409, api.Policy(Edit(stale, true, true)));
        var fresh = PolicyRow(api);
        Assert.False(fresh.Send || fresh.Receive);
        Assert.IsType<NoContentResult>(api.Policy(Edit(fresh, false, true)));
        Assert.True(PolicyRow(api).Receive);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void PolicyRevisionDoesNotRepeatWhenPermissionsRoundTrip(bool send, bool receive)
    {
        Connect();
        var api = Controller();
        if (send || receive) Save(api, send, receive);
        var stale = PolicyRow(api);
        Save(api, send, !receive);
        Save(api, send, receive);
        Error(409, api.Policy(Edit(stale, !send, receive)));
        var fresh = PolicyRow(api);
        Assert.NotEqual(stale.Revision, fresh.Revision);
        Assert.Equal(stale.OwnerCode, fresh.OwnerCode);
        Assert.Equal((send, receive), (fresh.Send, fresh.Receive));
    }

    [Fact]
    public void PolicyEditCannotFollowAReplacementRowEvenWhenConnectionFieldsMatch()
    {
        Connect();
        var api = Controller();
        var stale = PolicyRow(api);
        _plugin.Configuration.RemoteServers[0] = JsonSerializer.Deserialize<RemoteServer>(JsonSerializer.Serialize(_friend))!;
        Error(409, api.Policy(Edit(stale, true, true)));
        Save(api, true, false);
        var previous = PolicyRow(api);
        _plugin.Configuration.RemoteServers[0].ApiKey = FederationTokenAuth.GenerateToken();
        Error(409, api.Policy(Edit(previous, true, true)));
        Assert.False(PolicyRow(api).Send);
        Save(api, false, true);
    }

    [Fact]
    public void ChangesToTheCurrentPairInvalidateOpenPolicyEditsEvenWithoutAnExistingGrant()
    {
        Connect();
        var api = Controller();
        var original = PolicyRow(api);
        _friend.IssuedApiKey = FederationTokenAuth.GenerateToken();
        Error(409, api.Policy(Edit(original, false, true)));
        var rotated = PolicyRow(api);
        _friend.Privacy = new FriendPrivacy();
        Error(409, api.Policy(Edit(rotated, true, false)));
        var shared = PolicyRow(api);
        _friend.SharingRevision = Guid.NewGuid();
        Error(409, api.Policy(Edit(shared, true, false)));
        var current = PolicyRow(api);
        _friend.Enabled = false;
        Error(409, api.Policy(Edit(current, true, true)));
        _friend.Enabled = true;
        Save(api, false, true);
        var json = JsonSerializer.Serialize(PolicyRow(api));
        foreach (var secret in new[] { _friend.IssuedApiKey, _friend.ApiKey, _friend.Url, MovieFriend.Get(_friend.Id)!.Binding })
            Assert.DoesNotContain(secret, json);
    }

    [Fact]
    public void ExpiredFriendCannotSendOrReceiveRequestsUsingAnExistingBinding()
    {
        Connect();
        var pair = Assert.IsType<MovieFriend>(MovieFriend.Get(_friend.Id));
        Assert.True(pair.CanSend(_viewer.Id));
        Assert.True(pair.CanReceive(_viewer.Id));
        _friend.Privacy.ExpiresUtc = DateTime.UtcNow.AddSeconds(-1);
        Assert.False(pair.CanSend(_viewer.Id));
        Assert.False(pair.CanReceive(_viewer.Id));
    }

    [Fact]
    public void InboxRequiresMutualProofBothIdentitiesAndOptInThenSurvivesRestart()
    {
        Connect();
        var api = Controller();
        var msg = new MovieRequestMessage(_there, _here, Guid.NewGuid(), "Check", _viewer.Id);
        IActionResult Deliver(MovieRequestMessage m) => api.Peer(m.Sign(_friend.ApiKey));
        Error(401, Deliver(msg));
        api.Request.Headers[FederationTokenAuth.Header] = _friend.IssuedApiKey;
        Error(403, Deliver(msg));
        Save(api, false, true);
        Error(403, api.Peer(msg.Sign(_friend.IssuedApiKey))); // A lent key is insufficient.
        Error(403, Deliver(msg with { Recipient = Guid.NewGuid() }));
        Error(403, Deliver(msg with { Sender = Guid.NewGuid() }));
        var grant = Value<MovieRequestReply>(Deliver(msg)).Grant;
        Assert.NotEqual(Guid.Empty, grant);
        var send = msg with { Operation = "Submit", Grant = grant, Id = Guid.NewGuid(), Film = _title };
        Assert.Equal("Pending", Value<MovieRequestReply>(Deliver(send)).State);
        Assert.Equal("Pending", Value<MovieRequestReply>(Deliver(send)).State);
        Error(409, Deliver(send with { Film = new("Other", 2002) }));
        Error(409, Deliver(send with { Id = Guid.NewGuid() }));
        Save(api, true, true);
        Save(api, false, true);
        Assert.Equal(grant, Value<MovieRequestReply>(Deliver(msg)).Grant);
        var beforeRestart = PolicyRow(api);
        api = Controller();
        Error(409, api.Policy(Edit(beforeRestart, false, false)));
        api.Request.Headers[FederationTokenAuth.Header] = _friend.IssuedApiKey;
        var inbox = Value<MovieRequestSettings>(api.Admin());
        var row = Assert.Single(inbox.Inbox);
        Assert.Equal(_title, row.Film);
        Assert.DoesNotContain(_viewer.Id.ToString(), JsonSerializer.Serialize(inbox));
        Assert.DoesNotContain(_friend.Url, JsonSerializer.Serialize(inbox));
        Assert.IsType<NoContentResult>(api.Decide(new(row.Id, false)));
        Assert.IsType<NoContentResult>(api.Decide(new(row.Id, false)));
        Error(409, api.Decide(new(row.Id, true)));
        var status = send with { Operation = "Status", Film = null };
        Assert.Equal("Denied", Value<MovieRequestReply>(Deliver(status)).State);
        Error(404, Deliver(status with { Viewer = Guid.NewGuid() }));
        Save(api, false, false);
        Error(403, Deliver(status));
        Save(api, false, true);
        Error(403, Deliver(send));
        Assert.Empty(Value<MovieRequestSettings>(api.Admin()).Inbox);
    }

    private sealed class Bridge(Func<HttpRequestMessage, MovieRequestMessage, IActionResult> post) : HttpMessageHandler
    {
        internal readonly List<MovieRequestMessage> Messages = new();
        internal Action<MovieRequestMessage>? After;
        internal bool LoseSubmit;
        internal bool Compact;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var message = JsonSerializer.Deserialize<MovieRequestMessage>(await request.Content!.ReadAsStringAsync(ct))!;
            Messages.Add(message);
            var result = post(request, message);
            After?.Invoke(message);
            if (LoseSubmit && message.Operation == "Submit") throw new HttpRequestException("redact me");
            if (result is not OkObjectResult ok) return new((HttpStatusCode)((StatusCodeResult)result).StatusCode);
            var reply = (MovieRequestReply)ok.Value!;
            var json = Compact ? JsonSerializer.Serialize(new { Nonce = reply.Nonce.ToString("N"), Grant = reply.Grant.ToString("N"), reply.State, reply.Proof })
                : JsonSerializer.Serialize(reply, JsonSerializerOptions.Web);
            return new(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }

    private RemoteServer _mirror = null!;
    private T Owner<T>(Func<MovieRequestsController, T> call)
    {
        // Exercise both actual controllers with independent data folders. The fake
        // server exists only while servicing this in-memory HTTP request.
        using var owner = new RealPluginInstance();
        owner.Configuration.LocalFederationId = _there.ToString();
        owner.Configuration.RemoteServers.Add(_mirror);
        return call(Controller("owner"));
    }

    private Bridge Pair()
    {
        Connect();
        _mirror = new RemoteServer { Id = Guid.NewGuid().ToString(), Url = "https://sender.invalid", FederationId = _here.ToString(),
            ApiKey = _friend.IssuedApiKey, IssuedApiKey = _friend.ApiKey };
        return new Bridge((http, message) => Owner(api =>
        {
            Assert.Equal("/Plugins/Federation/Peer/MovieRequests", http.RequestUri!.AbsolutePath);
            Assert.False(http.Headers.Contains(RemoteServerClient.RemoteUserNameHeader));
            api.Request.Headers[FederationTokenAuth.Header] = http.Headers.GetValues(FederationTokenAuth.Header).Single();
            return api.Peer(message);
        }));
    }

    [Fact]
    public async Task ViewerFlowChecksBeforeSendingRecoversLostReplyAndNotifiesOnlyWhenPlayable()
    {
        var bridge = Pair();
        var api = Controller(handler: bridge);
        async Task<MovieRequestSearch> Search() => Value<MovieRequestSearch>(await api.Search(_title));
        async Task<MovieRequestView[]> Mine() => Value<MovieRequestView[]>(await api.Mine());
        Assert.Empty((await Search()).Routes);
        Assert.Empty(bridge.Messages);
        Save(api, true, false);
        Assert.Empty((await Search()).Routes);
        Owner(c => Save(c, false, true));
        var route = Assert.Single((await Search()).Routes);
        Assert.Equal(route.ToString("N")[..6], Assert.Single(Value<MovieRequestSettings>(api.Admin()).Friends).OwnerCode);
        Assert.All(bridge.Messages, m => Assert.Null(m.Film));
        File.WriteAllBytes(_movie.Object.Path, [1]);
        Assert.Equal(_movie.Object.Id, (await Search()).ItemId);
        var ask = new MovieRequestSubmit(route, _title);
        bridge.Messages.Clear();
        Error(409, await api.Submit(ask));
        Assert.Empty(bridge.Messages);
        File.Delete(_movie.Object.Path);
        bridge.LoseSubmit = true;
        Error(503, await api.Submit(ask));
        api = Controller(handler: bridge);
        var pending = Assert.Single(await Mine());
        Assert.Equal("Pending", pending.State);
        Save(api, true, true);
        Save(api, true, false);
        Assert.Equal(pending.Id, Assert.Single(await Mine()).Id);
        Assert.Null(pending.ItemId);
        Assert.False(pending.Unread);
        Assert.Equal(pending.Id, (await Search()).Existing);
        Assert.Equal(pending.Id, Value<MovieRequestView>(await api.Submit(new(route, new(" PAPER   Sky ", 2024)))).Id);
        Assert.Single(bridge.Messages, m => m.Operation == "Submit");
        var row = Assert.Single(Owner(c => Value<MovieRequestSettings>(c.Admin())).Inbox);
        Owner(c => c.Decide(new(row.Id, true)));
        var approved = Assert.Single(await Mine());
        Assert.Equal("Approved", approved.State);
        Assert.False(approved.Unread);
        File.WriteAllBytes(_movie.Object.Path, [1]);
        Assert.True(Assert.Single(await Mine()).Unread);
        api = Controller(handler: bridge);
        var ready = Assert.Single(await Mine());
        Assert.Equal(_movie.Object.Id, ready.ItemId);
        Assert.True(ready.Unread);
        var other = new User("other", "auth", "reset") { Id = Guid.NewGuid() };
        other.AddDefaultPermissions();
        _users.Setup(u => u.GetUserById(other.Id)).Returns(other);
        var otherApi = Controller(handler: bridge, user: other);
        Assert.Empty(Value<MovieRequestView[]>(await otherApi.Mine()));
        Error(404, await otherApi.Seen(ready.Id));
        _movie.Setup(m => m.IsVisible(_viewer, false)).Returns(false);
        Assert.Null(Assert.Single(await Mine()).ItemId);
        Assert.False(Assert.Single(await Mine()).Unread);
        Error(409, await api.Seen(ready.Id));
        _movie.Setup(m => m.IsVisible(_viewer, false)).Returns(true);
        Assert.True(Assert.Single(await Mine()).Unread);
        Assert.IsType<NoContentResult>(await api.Seen(ready.Id));
        Assert.IsType<NoContentResult>(await api.Seen(ready.Id));
        api = Controller(handler: bridge);
        Assert.DoesNotContain(await Mine(), r => r.Unread);
        var json = JsonSerializer.Serialize(ready);
        foreach (var secret in new[] { _viewer.Username, _friend.Id, _friend.Url, _friend.Name, _movie.Object.Path, _friend.ApiKey })
            Assert.DoesNotContain(secret, json);
    }

    [Fact]
    public async Task RemoteLookupChecksExactSyncedCopyAndBothPoliciesEvenAfterSlowOwnerReply()
    {
        var bridge = Pair();
        var remote = new Movie { Id = Guid.NewGuid(), Name = _title.Title, ProductionYear = _title.Year,
            Path = Path.Combine(_dir, "owner.mkv") };
        File.WriteAllBytes(remote.Path, [1]);
        _library.Setup(l => l.GetItemById(remote.Id)).Returns(remote);
        var entry = _cache.UpsertRaw("Movies", _friend.Id, remote.Id,
            new BaseItemDto { Id = remote.Id, Name = remote.Name, ProductionYear = remote.ProductionYear }, 0, "Movie");
        _library.Setup(l => l.GetNewItemId(entry.FederationPath, typeof(Movie))).Returns(_movie.Object.Id);
        _movie.Object.ProviderIds = new Dictionary<string, string> { ["FederationKey"] = entry.Key };
        _plugin.Configuration.LibraryMappings.Add(new() { LocalLibraryName = "Movies", RemoteServerIds = [_friend.Id] });
        var api = Controller(handler: bridge);
        async Task<Guid?> Find() => Value<MovieRequestSearch>(await api.Search(_title)).ItemId;
        Assert.Equal(_movie.Object.Id, await Find());
        var lookup = Assert.Single(bridge.Messages);
        Assert.Equal(remote.Id, lookup.Id);
        Assert.Null(lookup.Film);
        _mirror.ExcludedItemIds.Add(remote.Id.ToString());
        Assert.Null(await Find());
        _mirror.ExcludedItemIds.Clear();
        remote.ProductionYear = 2009;
        Assert.Null(await Find());
        remote.ProductionYear = _title.Year;
        var deny = new RemoteUserAccessRule { RemoteUserId = _viewer.Id.ToString(), Mode = RemoteUserAccessMode.Blocked };
        _mirror.RemoteUserAccessRules.Add(deny);
        Assert.Null(await Find());
        _mirror.RemoteUserAccessRules.Clear();
        bridge.After = _ => _friend.FriendUserAccessRules.Add(deny);
        Assert.Null(await Find());
        bridge.After = null;
        bridge.Messages.Clear();
        Assert.Null(await Find());
        _friend.FriendUserAccessRules.Clear();
        _plugin.Configuration.HiddenFederatedItemIds.Add(entry.Key);
        Assert.Null(await Find());
        _plugin.Configuration.HiddenFederatedItemIds.Clear();
        _friend.ViaLinkedServerId = "lent";
        Assert.Null(await Find());
        _friend.ViaLinkedServerId = string.Empty;
        _friend.Kind = ServerKind.JellyfinAccount;
        Assert.Null(await Find());
        Assert.Empty(bridge.Messages);
    }

    [Fact]
    public async Task NoBorrowedPostsOrSubmissionAfterPolicyOrPairingChanges()
    {
        var bridge = Pair();
        var api = Controller(handler: bridge);
        Save(api, true, false);
        Owner(c => Save(c, false, true));
        var route = Assert.Single(Value<MovieRequestSearch>(await api.Search(_title)).Routes);
        bridge.After = _ => Save(api, false, false);
        Error(403, await api.Submit(new(route, _title)));
        Assert.DoesNotContain(bridge.Messages, m => m.Film != null);
        bridge.After = null;
        Save(api, true, false);
        var next = Assert.Single(Value<MovieRequestSearch>(await api.Search(_title)).Routes);
        Assert.NotEqual(route, next);
        bridge.Messages.Clear();
        _friend.ViaLinkedServerId = "borrowed";
        Error(403, await api.Submit(new(next, _title)));
        Error(403, api.Policy(new(_friend.Id, true, true, null)));
        _friend.ViaLinkedServerId = string.Empty;
        _friend.ApiKey = FederationTokenAuth.GenerateToken();
        Error(403, await api.Submit(new(next, _title)));
        Assert.Empty(bridge.Messages);
    }

    [Theory]
    [InlineData("https://third.example/")]
    [InlineData("private.example.org")]
    [InlineData("<script>")]
    [InlineData("hi\nfriend")]
    [InlineData("  ")]
    public async Task InvalidTitlesAreRejectedBeforeAnyFriendIsContacted(string title)
    {
        var bridge = Pair();
        var api = Controller(handler: bridge);
        Save(api, true, false);
        Error(400, await api.Search(new(title, 2022)));
        Error(400, await api.Submit(new(Guid.NewGuid(), new(title, 2022))));
        Assert.Empty(bridge.Messages);
    }

    // Drive routing, binding, the authorization middleware, real DI and the
    // response formatter without starting a listener or a Jellyfin instance.
    private sealed class OnlyRequests : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear();
            feature.Controllers.Add(typeof(MovieRequestsController).GetTypeInfo());
        }
    }

    private sealed class Session(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory log, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, log, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Context.User.Identity?.IsAuthenticated != true) return Task.FromResult(AuthenticateResult.NoResult());
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(Context.User, Scheme.Name)));
        }
    }

    [Fact]
    public async Task MvcPipelineIsolatesPeerAdminAndViewerApisAndIgnoresSpoofedUserId()
    {
        Connect();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        var services = builder.Services;
        services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, Session>("test", _ => { });
        services.AddAuthorization(options => options.AddPolicy("RequiresElevation", p => p.RequireRole("owner")));
        services.AddControllers().ConfigureApplicationPartManager(p => p.FeatureProviders.Add(new OnlyRequests()));
        var info = new AuthorizationInfo { IsAuthenticated = true };
        typeof(AuthorizationInfo).GetProperty("User")!.SetValue(info, _viewer);
        var auth = new Mock<IAuthorizationContext>();
        auth.Setup(a => a.GetAuthorizationInfo(It.IsAny<HttpContext>())).ReturnsAsync(info);
        services.AddSingleton(auth.Object);
        services.AddSingleton(_library.Object);
        services.AddSingleton(_cache);
        services.AddSingleton(_users.Object);
        services.AddSingleton<FederationPeerAccessService>();
        MovieRequestService.Register(services);
        services.AddSingleton(new MovieRequestBook(Path.Combine(_dir, "api")));
        await using var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        app.UseEndpoints(_ => { }); // No host startup: explicitly dispatch the mapped endpoints.
        var dispatch = ((IApplicationBuilder)app).Build();
        async Task<string> Call(int expected, string role, string route, object? body = null)
        {
            using var scope = app.Services.CreateScope();
            var ctx = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            if (role != "") ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], "test"));
            ctx.Request.Method = body == null ? "GET" : "POST";
            ctx.Request.Path = "/Plugins/Federation/" + route;
            ctx.Request.QueryString = QueryString.Create("userId", Guid.NewGuid().ToString());
            if (body != null)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(body);
                ctx.Request.ContentType = "application/json";
                ctx.Request.ContentLength = bytes.Length;
                ctx.Request.Body = new MemoryStream(bytes);
                ctx.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>(new BodyPresent());
            }
            using var output = new MemoryStream();
            ctx.Response.Body = output;
            await dispatch(ctx);
            Assert.Equal(expected, ctx.Response.StatusCode);
            if (expected == 200) Assert.Contains("no-store", ctx.Response.Headers.CacheControl.ToString());
            return Encoding.UTF8.GetString(output.ToArray());
        }

        await Call(401, "", "MovieRequests");
        await Call(403, "viewer", "MovieRequests/Admin");
        await Call(403, "viewer", "MovieRequests/Policy", new MovieRequestPolicy(_friend.Id, true, true, null));
        await Call(403, "viewer", "MovieRequests/Decide", new MovieRequestDecision(Guid.NewGuid(), true));
        await Call(401, "owner", "Peer/MovieRequests", new MovieRequestMessage(_there, _here, Guid.NewGuid(), "Check", _viewer.Id));
        await Call(400, "owner", "MovieRequests/Policy", new { ServerId = _friend.Id, Receive = true });
        await Call(400, "owner", "MovieRequests/Policy", new { ServerId = _friend.Id, Send = false, Receive = true });
        var initial = await Call(200, "owner", "MovieRequests/Admin");
        var row = Assert.Single(JsonSerializer.Deserialize<MovieRequestSettings>(initial, JsonSerializerOptions.Web)!.Friends);
        var edit = Edit(row, false, true);
        await Call(400, "owner", "MovieRequests/Policy", edit with { ExpectedRevision = " " });
        await Call(409, "owner", "MovieRequests/Policy", edit with { ExpectedRevision = "stale" });
        await Call(204, "owner", "MovieRequests/Policy", edit);
        await Call(409, "owner", "MovieRequests/Policy", edit);
        var json = await Call(200, "owner", "MovieRequests/Admin");
        Assert.Contains("\"receive\":true", json);
        Assert.DoesNotContain(_friend.ApiKey, json);
        File.WriteAllBytes(_movie.Object.Path, [1]);
        var result = await Call(200, "viewer", "MovieRequests/Search", new { _title.Title, _title.Year, UserId = Guid.NewGuid() });
        Assert.Contains(_movie.Object.Id.ToString(), result);
        info.IsAuthenticated = false;
        await Call(401, "viewer", "MovieRequests/Search", _title);
    }

    private sealed class BodyPresent : Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    [Fact]
    public async Task PeerAcceptsJellyfinCompactGuidsAndPascalCase()
    {
        var bridge = Pair();
        bridge.Compact = true;
        var api = Controller(handler: bridge);
        Save(api, true, false);
        Owner(c => Save(c, false, true));
        Assert.Single(Value<MovieRequestSearch>(await api.Search(_title)).Routes);
    }

    [Fact]
    public async Task SameMovieFromTwoViewersIsReviewedOnceWithoutSharingHistory()
    {
        var bridge = Pair();
        var api = Controller(handler: bridge);
        Save(api, true, false);
        Owner(c => Save(c, false, true));
        var route = Assert.Single(Value<MovieRequestSearch>(await api.Search(_title)).Routes);
        var first = Value<MovieRequestView>(await api.Submit(new(route, _title)));
        var other = new User("second", "auth", "reset") { Id = Guid.NewGuid() };
        other.AddDefaultPermissions();
        _users.Setup(u => u.GetUserById(other.Id)).Returns(other);
        _library.Setup(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.User == other))).Returns(Array.Empty<BaseItem>());
        var second = Controller(handler: bridge, user: other);
        Assert.Null(Value<MovieRequestSearch>(await second.Search(_title)).Existing);
        var next = Value<MovieRequestView>(await second.Submit(new(route, new("PAPER SKY", 2024))));
        Assert.NotEqual(first.Id, next.Id);
        var review = Assert.Single(Owner(c => Value<MovieRequestSettings>(c.Admin())).Inbox);
        Owner(c => c.Decide(new(review.Id, false)));
        Assert.Equal("Denied", Assert.Single(Value<MovieRequestView[]>(await second.Mine())).State);
        api = Controller(handler: bridge);
        var denied = Assert.Single(Value<MovieRequestView[]>(await api.Mine()));
        Assert.Equal(first.Id, denied.Id);
        Assert.Equal("Denied", denied.State);
        Assert.Null(denied.ItemId);
    }

    [Fact]
    public async Task RevokeConsentWhileCheckingAnApprovedMovieDoesNotCompleteOrExposeAnItem()
    {
        var bridge = Pair();
        var api = Controller(handler: bridge);
        Save(api, true, false);
        Owner(c => Save(c, false, true));
        var route = Assert.Single(Value<MovieRequestSearch>(await api.Search(_title)).Routes);
        Value<MovieRequestView>(await api.Submit(new(route, _title)));
        var row = Assert.Single(Owner(c => Value<MovieRequestSettings>(c.Admin())).Inbox);
        Owner(c => c.Decide(new(row.Id, true)));
        File.WriteAllBytes(_movie.Object.Path, [1]);
        bridge.After = m =>
        {
            if (m.Operation == "Status") Owner(c => Save(c, false, false));
        };
        var view = Assert.Single(Value<MovieRequestView[]>(await api.Mine()));
        Assert.Null(view.ItemId);
        Assert.False(view.Unread);
        Assert.DoesNotContain("Available", view.State);
    }

    [Fact]
    public async Task ImportedCopyNotifiesOnlyWhileBothServersStillAuthorizeThisViewerAndFile()
    {
        var bridge = Pair();
        var api = Controller(handler: bridge);
        Save(api, true, false);
        Owner(c => Save(c, false, true));
        var route = Assert.Single(Value<MovieRequestSearch>(await api.Search(_title)).Routes);
        Value<MovieRequestView>(await api.Submit(new(route, _title)));
        var ticket = Assert.Single(Owner(c => Value<MovieRequestSettings>(c.Admin())).Inbox);
        Owner(c => c.Decide(new(ticket.Id, true)));
        async Task<MovieRequestView> Poll() => Assert.Single(Value<MovieRequestView[]>(await api.Mine()));
        Assert.Equal("Approved", (await Poll()).State);
        var remote = new Movie { Id = Guid.NewGuid(), Name = _title.Title, ProductionYear = _title.Year,
            Path = Path.Combine(_dir, "remote.mkv") };
        _library.Setup(l => l.GetItemById(remote.Id)).Returns(remote);
        var entry = _cache.UpsertRaw("Movies", _friend.Id, remote.Id,
            new BaseItemDto { Id = remote.Id, Name = remote.Name, ProductionYear = remote.ProductionYear }, 0, "Movie");
        _library.Setup(l => l.GetNewItemId(entry.FederationPath, typeof(Movie))).Returns(_movie.Object.Id);
        _movie.Object.ProviderIds = new Dictionary<string, string> { ["FederationKey"] = entry.Key };
        _plugin.Configuration.LibraryMappings.Add(new() { LocalLibraryName = "Movies", RemoteLibrarySources = [new() { ServerId = _friend.Id }] });
        Assert.False((await Poll()).Unread);
        File.WriteAllBytes(remote.Path, [1]);
        var ready = await Poll();
        Assert.True(ready.Unread);
        Assert.Equal(_movie.Object.Id, ready.ItemId);
        _mirror.RemoteUserAccessRules.Add(new() { RemoteUserId = _viewer.Id.ToString(), BlockedItemIds = [remote.Id.ToString()] });
        Assert.Null((await Poll()).ItemId);
        _mirror.RemoteUserAccessRules.Clear();
        _friend.FriendUserAccessRules.Add(new() { RemoteUserId = _viewer.Id.ToString(), BlockedItemIds = [remote.Id.ToString()] });
        Assert.Null((await Poll()).ItemId);
        _friend.FriendUserAccessRules.Clear();
        _friend.Enabled = false;
        Assert.Empty(Value<MovieRequestView[]>(await api.Mine()));
        _friend.Enabled = true;
        Assert.True((await Poll()).Unread);
        _plugin.Configuration.RemoteServers.Clear();
        Assert.Empty(Value<MovieRequestView[]>(await api.Mine()));
    }

    [Fact]
    public void ADisabledUnrelatedOwnerDoesNotLoseExplicitChoicesOnAnotherPolicySave()
    {
        Connect();
        var api = Controller();
        Save(api, false, true);
        _friend.Enabled = false;
        var other = new RemoteServer { Id = Guid.NewGuid().ToString(), Url = "https://next.invalid", FederationId = Guid.NewGuid().ToString(),
            ApiKey = FederationTokenAuth.GenerateToken(), IssuedApiKey = FederationTokenAuth.GenerateToken() };
        _plugin.Configuration.RemoteServers.Add(other);
        Save(api, true, false);
        _friend.Enabled = true;
        Assert.True(Value<MovieRequestSettings>(api.Admin()).Friends.Single(f => f.ServerId == _friend.Id).Receive);
    }

    [Fact]
    public void ConfirmedDirectPairRequestsNeedTheirOwnLinkAndOnlyTheExactPeerRoute()
    {
        Connect();
        var api = Controller();
        _friend.Paired = true;
        _friend.PairingId = FederationHttp.FormatPairingId(71);
        _friend.Url = FederationHttp.PairUrl(71);
        _friend.PairSafetyConfirmed = true;
        Error(403, api.Policy(new(_friend.Id, false, true, null)));
        _friend.PairPeerConfirmed = true;
        Save(api, false, true);
        var message = new MovieRequestMessage(_there, _here, Guid.NewGuid(), "Check", _viewer.Id).Sign(_friend.ApiKey);
        api.Request.Headers[FederationTokenAuth.Header] = _friend.IssuedApiKey;
        Error(403, api.Peer(message));
        api.Request.Headers[PairedLinkContext.FriendHeader] = _friend.Id;
        api.Request.Headers[PairedLinkContext.SecretHeader] = PairedLinkContext.Secret;
        Assert.Equal("Ready", Value<MovieRequestReply>(api.Peer(message)).State);
        static PairedRequestGate? Parse(string path, bool confirmed) => PairedRequestGate.Parse(
            Encoding.ASCII.GetBytes("POST /Plugins/Federation/" + path + " HTTP/1.1\r\nHost: x\r\nContent-Length: 2\r\n\r\n"), confirmed, out _);
        Assert.Null(Parse("Peer/MovieRequests", false));
        Assert.Equal(PairedAuth.HeaderToken, Parse("Peer/MovieRequests", true)?.Auth);
        Assert.Null(Parse("MovieRequests/Policy", true));
        Assert.Null(Parse("Peer/MovieRequests/Decide", true));
    }

    public void Dispose()
    {
        _plugin.Dispose();
        Directory.Delete(_dir, true);
    }

    [Fact]
    public async Task LocalLookupRequiresViewerVisibilityExactYearAndRealFile()
    {
        var catalog = new MovieRequestCatalog(_library.Object, _cache, _users.Object, new MovieRequestPeer());
        Task<Guid?> Find(MovieTitle title) => catalog.FindAsync(_viewer.Id, title, default);
        Assert.Null(await Find(_title));
        File.WriteAllBytes(_movie.Object.Path, [1]);
        Assert.Equal(_movie.Object.Id, await Find(new MovieTitle("paper sky", 2024)));
        Assert.Null(await Find(new MovieTitle("Paper Sky", 2023)));
        _movie.Setup(m => m.IsVisible(_viewer, false)).Returns(false);
        Assert.Null(await Find(_title));
        _movie.Setup(m => m.IsVisible(_viewer, false)).Returns(true);
        _viewer.SetPermission(PermissionKind.EnableMediaPlayback, false);
        Assert.Null(await Find(_title));
        _library.Verify(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.User != _viewer)), Times.Never);
    }
}
