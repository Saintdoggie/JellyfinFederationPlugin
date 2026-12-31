using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;
using static Jellyfin.Plugin.Federation.Services.FriendConnectionCheck;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class FriendConnectionCheckTests
{
    private const string Address = "https://private.example/media";
    private const string Public = """{"Id":"4d2d48bc079a47cea8f392cd820363b0","Version":"12.0.0","ServerName":"private-friend"}""";
    private const string Compatible = """{"scopedInvitationProtocol":1}""";

    private sealed class Probe(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Empty(request.Headers);
            Assert.StartsWith(Address + "/", request.RequestUri!.AbsoluteUri);
            return Task.FromResult(send(request));
        }
    }

    private static HttpResponseMessage Reply(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
    private static Step Check(Report result, string label) => Assert.Single(result.Checks, s => s.Label == label);

    private static async Task<Report> Run(Func<HttpRequestMessage, HttpResponseMessage> send, string url = Address,
        PluginConfiguration? config = null, CancellationToken token = default)
    {
        using var client = new HttpClient(new Probe(send));
        var result = await RunAsync(client, url, address => ReadLocalState(config ?? new(), address, "https://dashboard.example"), token);
        var json = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("private", json);
        Assert.DoesNotContain("4d2d48bc", json);
        return result;
    }

    [Theory]
    [InlineData("https://private.example/media?key=private")]
    [InlineData("http://private.example/#private")]
    [InlineData("https://private@private.example")]
    [InlineData("file:///private")]
    [InlineData("http://[100::1]")]
    public async Task InvalidAddressesNeverConnect(string address)
    {
        var result = await Run(_ => throw new InvalidOperationException(), address);
        Assert.False(result.Success);
        Assert.Equal("Failed", Check(result, "Address").Status);
    }

    [Fact]
    public async Task ChecksOnlySpecifiedBasePathWithNoSecretsAndNoCallback()
    {
        var result = await Run(r => r.RequestUri!.AbsolutePath switch
        {
            "/media/System/Info/Public" => Reply(Public),
            "/media/Plugins/Federation/Friends/Protocol" => Reply(Compatible),
            _ => throw new InvalidOperationException()
        }, Address + "/");
        Assert.True(result.Success);
        Assert.Equal("Passed", Check(result, "DNS").Status);
        Assert.Equal("Passed", Check(result, "TLS").Status);
        Assert.Equal("12.0.0", Check(result, "Jellyfin").Detail);
        Assert.Equal("Unknown", Check(result, "Return path").Status);
    }

    [Theory]
    [InlineData(HttpRequestError.NameResolutionError, "DNS")]
    [InlineData(HttpRequestError.SecureConnectionError, "TLS")]
    [InlineData(HttpRequestError.ConnectionError, "Server")]
    public async Task DiagnosesFailuresWithoutReturningExceptionText(HttpRequestError error, string step)
    {
        var result = await Run(_ => throw new HttpRequestException(error, "private-exception"));
        Assert.False(result.Success);
        Assert.Equal("Failed", Check(result, step).Status);
        Assert.Equal("Unknown", Check(result, "Federation").Status);
    }

    [Theory]
    [InlineData(404, "Base path")]
    [InlineData(302, "Base path")]
    [InlineData(403, "Base path")]
    [InlineData(503, "Server")]
    [InlineData(200, "Base path")]
    public async Task NeverRetriesOtherPathsAfterRedirectProxyOrLoginPage(int code, string step)
    {
        var requests = 0;
        var result = await Run(_ =>
        {
            requests++;
            return new HttpResponseMessage((HttpStatusCode)code)
            {
                Content = new StringContent("<html>private-login</html>"), Headers = { Location = new Uri("https://private.example/elsewhere") }
            };
        });
        Assert.False(result.Success);
        Assert.Equal("Failed", Check(result, step).Status);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task BoundsPublicAndProtocolResponsesAndHonorsCancellation()
    {
        Assert.Equal("Failed", Check(await Run(_ => Reply(new string('x', 65537))), "Base path").Status);
        var oversized = await Run(r => Reply(r.RequestUri!.AbsolutePath.EndsWith("Public") ? Public : new string('x', 4097)));
        Assert.Equal("Unknown", Check(oversized, "Federation").Status);
        Assert.False(oversized.Success);
        Assert.Contains("timed out", (await Run(_ => throw new TaskCanceledException("private-timeout"))).Message);
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(_ =>
        {
            stop.Cancel();
            throw new TaskCanceledException();
        }, token: stop.Token));
    }

    [Theory]
    [InlineData(401, "Unknown")]
    [InlineData(404, "Failed")]
    public async Task MissingProtocolFallsBackToInconclusiveOrMissingPlugin(int legacyStatus, string expected)
    {
        var result = await Run(r => r.RequestUri!.AbsolutePath switch
        {
            "/media/System/Info/Public" => Reply(Public),
            "/media/Plugins/Federation/Friends/Protocol" => new(HttpStatusCode.NotFound),
            "/media/Plugins/Federation/Peer/SystemInfo" => new((HttpStatusCode)legacyStatus),
            _ => throw new InvalidOperationException()
        });
        Assert.False(result.Success);
        Assert.Equal(expected, Check(result, "Federation").Status);
    }

    [Fact]
    public async Task LegacyJellyfinWithoutProtocolNeedsAuthenticatedInvitations()
    {
        var result = await Run(r => r.RequestUri!.AbsolutePath.EndsWith("Public")
            ? Reply(Public.Replace("12.0.0", "10.11.0")) : new(HttpStatusCode.NotFound));
        Assert.False(result.Success);
        Assert.Equal("10.11.0", Check(result, "Jellyfin").Detail);
        Assert.Contains("upgrade Jellyfin", result.Message);
    }

    [Fact]
    public async Task IncompatibleProtocolAndPendingApprovalsAreSeparateDecisions()
    {
        var mismatch = await Run(r => Reply(r.RequestUri!.AbsolutePath.EndsWith("Public") ? Public : """{"ScopedInvitationProtocol":2}"""));
        Assert.False(mismatch.Success);
        Assert.Equal("Failed", Check(mismatch, "Federation").Status);
        var config = new PluginConfiguration();
        var invitation = new FriendRequest { RemoteServerUrl = Address + "/", ApiKey = "private-secret" };
        var pending = await Run(r =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("Public")) return Reply(Public);
            config.OutgoingFriendRequests.Add(invitation);
            return Reply(Compatible);
        }, config: config);
        Assert.False(pending.Success);
        Assert.Contains("their admin", Check(pending, "Approval").Detail);
        Assert.Same(invitation, Assert.Single(config.OutgoingFriendRequests));
        config.IncomingFriendRequests.Add(invitation);
        var incoming = ReadLocalState(config, Address, "http://127.0.0.1");
        Assert.Contains("Your admin", incoming.Approval.Detail);
        Assert.Equal("Failed", incoming.ReturnPath.Status);
        config.IncomingFriendRequests.Clear();
        config.OutgoingFriendRequests.Clear();
        config.RemoteServers.Add(new() { Url = Address, ApiKey = "private-token" });
        var stored = await Run(r => Reply(r.RequestUri!.AbsolutePath.EndsWith("Public") ? Public : Compatible), config: config);
        Assert.False(stored.Success);
        Assert.Contains("already", stored.Message);
    }

    [Fact]
    public async Task OnlyAdminCanContactTargetAndProtocolDisclosesNoLocalState()
    {
        using var plugin = new RealPluginInstance();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAuthentication("fixture").AddScheme<AuthenticationSchemeOptions, FixtureAuth>("fixture", _ => { });
        builder.Services.AddAuthorization(o => o.AddPolicy("RequiresElevation", p => p.RequireRole("admin")));
        builder.Services.AddControllers().AddApplicationPart(typeof(Plugin).Assembly);
        await using var app = builder.Build();
        app.UsePathBase("/nested");
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        var contacts = 0;
        app.MapGet("/System/Info/Public", (HttpRequest request) =>
        {
            Interlocked.Increment(ref contacts);
            Assert.Equal("/nested", request.PathBase.Value);
            Assert.False(request.Headers.ContainsKey("Fixture-Role"));
            return Results.Text(Public, "application/json");
        });
        app.MapControllers();
        await app.StartAsync();
        plugin.Configuration.ServerUrl = "https://private.example";
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(app.Urls.Single()) };
        var target = new { Url = app.Urls.Single() + "/nested" };
        const string route = "/Plugins/Federation/Friends/Check";
        Assert.Equal(Compatible, await client.GetStringAsync("/Plugins/Federation/Friends/Protocol"));
        using var anonymous = await client.PostAsJsonAsync(route, target);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        client.DefaultRequestHeaders.Add("Fixture-Role", "viewer");
        using var viewer = await client.PostAsJsonAsync(route + "?userId=admin", target);
        Assert.Equal(HttpStatusCode.Forbidden, viewer.StatusCode);
        Assert.Equal(0, contacts);
        client.DefaultRequestHeaders.Clear();
        client.DefaultRequestHeaders.Add("Fixture-Role", "admin");
        using var response = await client.PostAsJsonAsync(route, target);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.True((await response.Content.ReadFromJsonAsync<Report>())!.Success);
        Assert.Equal(1, contacts);
        Assert.Empty(plugin.Configuration.OutgoingFriendRequests);
        Assert.Empty(plugin.Configuration.RemoteServers);
    }

    private sealed class FixtureAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("Fixture-Role", out var role)) return Task.FromResult(AuthenticateResult.NoResult());
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role.ToString())], Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}
