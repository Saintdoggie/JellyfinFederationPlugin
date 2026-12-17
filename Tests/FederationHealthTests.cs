using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public class FederationHealthTests
{
    private static RemoteServer Friend() => new()
    {
        Name = "private-person", Url = "https://private.example", UserId = "private-user", Enabled = true,
        ApiKey = "private-api", IssuedApiKey = "private-issued", FederationId = "private-identity"
    };

    private static FederationAvailabilityService Availability(AdaptiveSourceRanking ranking) => new(
        NullLogger<FederationAvailabilityService>.Instance, Mock.Of<IRemoteServerClientFactory>(MockBehavior.Strict),
        new ExternalCatalogRegistry([]), null!, ranking: ranking);

    [Fact]
    public async Task HealthApi_RequiresElevation_OnlyDirectFriends_NoStore_NoProbes()
    {
        using var plugin = new RealPluginInstance();
        var friend = Friend();
        friend.FederationPluginVersion = "192.0.2.4";
        plugin.Configuration.RemoteServers.AddRange([friend,
            new() { Kind = ServerKind.JellyfinAccount, UserId = "private-login" },
            new() { Kind = ServerKind.Plex }, new() { Kind = ServerKind.Companion },
            new() { ViaLinkedServerId = friend.Id }, new() { Enabled = false }]);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAuthentication("fixture").AddScheme<AuthenticationSchemeOptions, FixtureAuth>("fixture", _ => { });
        builder.Services.AddAuthorization(o => o.AddPolicy("RequiresElevation", p => p.RequireRole("admin")));
        builder.Services.AddControllers().AddApplicationPart(typeof(Plugin).Assembly);
        // Use the production registrations, not a test substitute for the controller or its service.
        var registrations = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(registrations, Mock.Of<IServerApplicationHost>());
        foreach (var entry in registrations.Where(e => e.ServiceType.Name is "FederationHealthService"
            or nameof(AdaptiveSourceRanking) or nameof(LinkSpeedHistory) or nameof(FederationBandwidthAllocator)))
            ((IServiceCollection)builder.Services).Add(entry);
        builder.Services.AddSingleton(_ => new FriendDataLimits(null, () => null));
        builder.Services.AddSingleton(sp => Availability(sp.GetRequiredService<AdaptiveSourceRanking>()));
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(app.Urls.Single()) };
        const string path = "/Plugins/Federation/Health";
        using var anon = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
        client.DefaultRequestHeaders.Add("Fixture-Role", "viewer");
        using var viewer = await client.GetAsync(path + "?userId=admin");
        Assert.Equal(HttpStatusCode.Forbidden, viewer.StatusCode);
        client.DefaultRequestHeaders.Clear();
        client.DefaultRequestHeaders.Add("Fixture-Role", "admin");
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("private-", body);
        Assert.DoesNotContain("https:", body);
        Assert.DoesNotContain("192.0.2.4", body);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        Assert.Equal(typeof(Plugin).Assembly.GetName().Version!.ToString(3), root.GetProperty("pluginVersion").GetString());
        var friends = root.GetProperty("friends");
        Assert.Equal(2, friends.GetArrayLength());
        Assert.Equal("Unknown", friends[0].GetProperty("reachability").GetString());
        Assert.Equal("Disabled", friends[1].GetProperty("reachability").GetString());
        Assert.Null(app.Services.GetRequiredService<FederationAvailabilityService>().GetAvailability(friend.Id));
        plugin.Configuration.RemoteServers.Clear();
        using var empty = JsonDocument.Parse(await client.GetStringAsync(path));
        Assert.Equal(0, empty.RootElement.GetProperty("friends").GetArrayLength());
    }

    [Fact]
    public void Probes_SeparateUnknownPendingOfflineAndStale_KeepLastSuccessAndRedactedFailures()
    {
        var friend = Friend();
        using var availability = Availability(new());
        using var limits = new FriendDataLimits(null, () => null);
        var health = new FederationHealthService(availability, new(), new(), limits, new());
        JsonElement Read() => JsonSerializer.SerializeToElement(health.Snapshot([friend])).GetProperty("Friends")[0];
        availability.RecordResult(friend, true, null, 38.5);
        var online = Read();
        Assert.Equal(38.5, online.GetProperty("LatencyMs").GetDouble());
        var seen = online.GetProperty("LastSeenUtc").GetDateTime();
        availability.RecordResult(friend, false, "HTTP 403");
        Assert.Equal("Online", Read().GetProperty("Reachability").GetString());
        Assert.True(Read().GetProperty("Confirming").GetBoolean());
        Assert.False(availability.IsOffline(friend.Id));
        availability.RecordResult(friend, false, "private-person redirects to private.example; update its address");
        var offline = Read();
        Assert.Equal("Offline", offline.GetProperty("Reachability").GetString());
        Assert.Equal(seen, offline.GetProperty("LastSeenUtc").GetDateTime());
        Assert.Contains("AccessDenied", offline.ToString());
        Assert.Contains("Redirect", offline.ToString());
        Assert.DoesNotContain("private", offline.ToString());
        Assert.True(availability.IsOffline(friend.Id));
        var state = availability.GetAvailability(friend.Id)!;
        state.LastCheckedUtc = DateTime.UtcNow.AddHours(-1);
        state.LastOnlineUtc = DateTime.UtcNow.AddHours(-2);
        var stale = Read();
        Assert.True(stale.GetProperty("Stale").GetBoolean());
        Assert.Equal("Offline", stale.GetProperty("Reachability").GetString());
        Assert.Equal(JsonValueKind.Null, stale.GetProperty("LatencyMs").ValueKind);
        availability.RecordResult(friend, true, null, double.NaN);
        var recovered = Read();
        Assert.Equal("Online", recovered.GetProperty("Reachability").GetString());
        Assert.False(recovered.GetProperty("Confirming").GetBoolean());
        Assert.Equal(JsonValueKind.Null, recovered.GetProperty("LatencyMs").ValueKind);
        Assert.Contains("AccessDenied", recovered.ToString());
        friend.Enabled = false;
        Assert.DoesNotContain("AccessDenied", Read().ToString());
        availability.Forget(friend.Id);
        friend.Enabled = true;
        Assert.Equal("Unknown", Read().GetProperty("Reachability").GetString());
        Assert.DoesNotContain("AccessDenied", Read().ToString());
    }

    [Fact]
    public async Task Version_ComesFromTheExistingProbe_NotAnotherCall_BadMetadataDoesNotBreakReachability()
    {
        using var plugin = new RealPluginInstance();
        var friend = Friend();
        plugin.Configuration.RemoteServers.Add(friend);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        var calls = 0;
        app.MapGet("/Plugins/Federation/Peer/SystemInfo", () => ++calls switch
        {
            1 => """{"FederationPluginVersion":"1.2.3.0","Name":"private"}""",
            2 => """{"federationPluginVersion":"0.0.235"}""",
            3 => """{"FederationPluginVersion":"https://private.example"}""",
            _ => "not json"
        });
        await app.StartAsync();
        friend.Url = app.Urls.Single();
        using var availability = Availability(new());
        using var limits = new FriendDataLimits(null, () => null);
        var health = new FederationHealthService(availability, new(), new(), limits, new());
        foreach (var expected in new string?[] { "1.2.3", "0.0.235", null, null })
        {
            await availability.ProbeAllAsync();
            var snapshot = health.Snapshot([friend]);
            var row = JsonSerializer.SerializeToElement(snapshot.Friends.Single());
            Assert.Equal("Online", row.GetProperty("Reachability").GetString());
            Assert.Equal(expected, row.GetProperty("PluginVersion").GetString());
            Assert.DoesNotContain("private", row.ToString());
            Assert.NotNull(health.Snapshot([friend]));
        }
        Assert.Equal(4, calls);
        Assert.Empty(friend.FederationPluginVersion);
    }

    [Fact]
    public async Task HealthMetrics_OnlyObservedTraffic_DeduplicatesActiveRoutes_AndExpiresOldSamples()
    {
        var friend = Friend();
        var ranking = new AdaptiveSourceRanking();
        using var availability = Availability(ranking);
        var now = DateTime.UtcNow.AddMinutes(1);
        var speeds = new LinkSpeedHistory();
        using var limits = new FriendDataLimits(null, () => null) { UtcNow = () => now };
        var allocator = new FederationBandwidthAllocator { UtcNow = () => now };
        using var services = new ServiceCollection().AddSingleton(availability).AddSingleton(ranking)
            .AddSingleton(speeds).AddSingleton(limits).AddSingleton(allocator).AddSingleton<FederationHealthService>().BuildServiceProvider();
        var health = services.GetRequiredService<FederationHealthService>();
        JsonElement Row() => JsonSerializer.SerializeToElement(health.Snapshot([friend], now).Friends.Single());
        Assert.Equal(JsonValueKind.Null, Row().GetProperty("Throughput").ValueKind);
        speeds.Record(friend.Id, 16, now.AddHours(-4));
        speeds.Record(friend.Id, 72, now.AddHours(-1));
        speeds.Record(friend.Id, 55, now.AddDays(30));
        Assert.Equal(72, Row().GetProperty("Throughput").GetProperty("Mbps").GetDouble());
        ranking.ObserveTransfer(friend.Id, 8_000_000, TimeSpan.FromSeconds(2));
        ranking.ObserveStall(friend.Id);
        Assert.Equal(32, Row().GetProperty("Throughput").GetProperty("Mbps").GetDouble());
        Assert.Contains("RelayStall", Row().ToString());
        limits.TryOpenStream("different", "d:private-remote", 1)!.Dispose();
        limits.TryOpenStream(friend.FederationId, "d:private-title", 0)!.Dispose();
        limits.TryOpenStream(friend.FederationId, "d:private-title", 0)!.Dispose();
        limits.TryOpenStream(friend.FederationId, "p:private-session", 0)!.Dispose();
        allocator.Allocate(friend.Id, "private-session", 18, 80);
        var routes = Row().GetProperty("Traffic");
        Assert.Equal(2, routes.GetProperty("ActiveStreams").GetInt32());
        Assert.Equal(1, routes.GetProperty("GatewayStreams").GetInt32());
        Assert.Equal(18, Row().GetProperty("ReservedMbps").GetInt32());
        Assert.Equal(JsonValueKind.Null, routes.GetProperty("UploadMbps").ValueKind);
        using var cts = new System.Threading.CancellationTokenSource();
        var output = limits.Meter(System.IO.Stream.Null, friend.FederationId, 0, cts);
        var buffer = new byte[2_000_000];
        output.Write(buffer, 0, buffer.Length);
        await output.WriteAsync(buffer.AsMemory());
        now = now.AddSeconds(2);
        Assert.Equal(3.2, Row().GetProperty("Traffic").GetProperty("UploadMbps").GetDouble());
        Assert.DoesNotContain("private-", Row().ToString());
        now = now.AddMinutes(6);
        Assert.Equal(0, Row().GetProperty("Traffic").GetProperty("ActiveStreams").GetInt32());
        Assert.Equal(JsonValueKind.Null, Row().GetProperty("Traffic").GetProperty("UploadMbps").ValueKind);
        Assert.Equal(0, Row().GetProperty("ReservedMbps").GetInt32());
        Assert.Equal("Link", Row().GetProperty("Throughput").GetProperty("Source").GetString());
        now = now.AddDays(2);
        Assert.True(Row().GetProperty("Throughput").GetProperty("Stale").GetBoolean());
        Assert.DoesNotContain("RelayStall", Row().ToString());
        now = now.AddDays(14);
        Assert.Equal(JsonValueKind.Null, Row().GetProperty("Throughput").ValueKind);
        friend.FederationId = string.Empty;
        Assert.Equal(JsonValueKind.Null, Row().GetProperty("Traffic").ValueKind);
    }

    [Fact]
    public void ReplacedPairing_DoesNotInheritDiagnosticsOrPrivateMetadata_FromThePreviousFriend()
    {
        var first = Friend();
        var second = Friend();
        second.Id = first.Id;
        second.FederationId = "other-identity";
        var ranking = new AdaptiveSourceRanking();
        using var availability = Availability(ranking);
        using var limits = new FriendDataLimits(null, () => null);
        var health = new FederationHealthService(availability, ranking, new(), limits, new());
        availability.RecordResult(first, true, null, 15, "1.2.5");
        availability.RecordResult(first, false, "HTTP 404");
        ranking.ObserveStall(first.Id);
        var before = health.Snapshot([first]).Friends.Single();
        Assert.Equal("1.2.5", before.PluginVersion);
        Assert.Equal(2, before.Failures!.Length);
        var replaced = health.Snapshot([second]).Friends.Single();
        Assert.Equal("Unknown", replaced.Reachability);
        Assert.Null(replaced.LatencyMs);
        Assert.Null(replaced.PluginVersion);
        Assert.Null(replaced.LastSeenUtc);
        Assert.Null(replaced.Throughput);
        Assert.Empty(replaced.Failures ?? []);
        availability.RecordResult(second, true, null, 10, "https://private.invalid");
        var fresh = health.Snapshot([second]).Friends.Single();
        Assert.Equal("Online", fresh.Reachability);
        Assert.DoesNotContain("MissingEndpoint", JsonSerializer.Serialize(fresh));
        Assert.Null(fresh.PluginVersion);
    }

    [Theory]
    [InlineData("HTTP 401", "AccessDenied")]
    [InlineData("HTTP 429", "RateLimited")]
    [InlineData("HTTP 503", "ServerError")]
    [InlineData("HTTP 504", "Timeout")]
    [InlineData("The server did not answer in time.", "Timeout")]
    [InlineData("HttpRequestException", "Network")]
    [InlineData("https://private.invalid/192.0.2.1?token=private", "ProbeFailed")]
    public void FailureCategory_IsBoundedDedupeAndExpires(string input, string category)
    {
        using var availability = Availability(new());
        using var limits = new FriendDataLimits(null, () => null);
        var health = new FederationHealthService(availability, new(), new(), limits, new());
        var friend = Friend();
        foreach (var failure in new[] { "HTTP 404", "HTTP 403", "HTTP 429", "HTTP 504", "HTTP 500", input, input })
            availability.RecordResult(friend, false, failure);
        var recent = health.Snapshot([friend]).Friends.Single();
        Assert.Equal(4, recent.Failures!.Length);
        Assert.Equal(category, recent.Failures[0].Category);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(recent));
        var stale = health.Snapshot([friend], DateTime.UtcNow.AddDays(1)).Friends.Single();
        Assert.Empty(stale.Failures!);
        Assert.True(stale.Stale);
        Assert.Equal("Offline", stale.Reachability);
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
