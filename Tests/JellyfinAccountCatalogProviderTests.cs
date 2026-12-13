using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class JellyfinAccountCatalogProviderTests
{
    private const string Id = "b50ccabf68fc4ce9a0120aeab3b6a088";
    private sealed class Stub : HttpMessageHandler
    {
        public bool Admin { get; init; }
        public bool Reject { get; init; }
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            var path = request.RequestUri!.AbsolutePath;
            var user = "{\"Id\":\"" + Id + "\",\"Policy\":{\"IsAdministrator\":" + (Admin ? "true" : "false") + ",\"EnableMediaPlayback\":true}}";
            if (path.EndsWith("AuthenticateByName"))
            {
                var body = await request.Content!.ReadAsStringAsync(ct);
                Assert.Contains("\"pw\":\"\"", body);
                Assert.Contains("\"username\":\"viewer\"", body);
                Assert.DoesNotContain("Token=", Assert.Single(request.Headers.GetValues("Authorization")));
                if (Reject) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                return Reply("{\"AccessToken\":\"test-session\",\"User\":" + user + "}");
            }
            Assert.Contains("Token=\"test-session\"", Assert.Single(request.Headers.GetValues("Authorization")));
            return Reply(path.EndsWith("/Me") ? user : "{\"ServerName\":\"Fixture\"}");
        }
        private static HttpResponseMessage Reply(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public void Restart_PreservesUnrestrictedVersusExplicitlyDeniedLibraryAccess(int count)
    {
        var server = new RemoteServer { Kind = ServerKind.JellyfinAccount, AllowedExternalLibraryIds = count switch
        {
            -1 => null, 0 => new(), _ => new() { Id }
        } };
        var xml = new System.Xml.Serialization.XmlSerializer(typeof(RemoteServer));
        using var stream = new System.IO.MemoryStream();
        xml.Serialize(stream, server);
        stream.Position = 0;
        var restored = (RemoteServer)xml.Deserialize(stream)!;
        Assert.Equal(server.AllowedExternalLibraryIds, restored.AllowedExternalLibraryIds);
    }

    [Fact]
    public async Task MissingFlexPoster_NeverRequestsAnUntaggedFrame()
    {
        var stub = new Stub();
        var provider = new JellyfinAccountCatalogProvider(new HttpClient(stub));
        var server = await provider.LoginAsync("https://fixture.invalid", "viewer", "", CancellationToken.None);
        using var response = await provider.GetPrimaryImageResponseAsync(server!, Id, CancellationToken.None);
        Assert.Null(response);
        Assert.Equal(3, stub.Calls);
    }

    [Fact]
    public async Task BlankPasswordUsesOrdinaryLoginAndOneWayProxy()
    {
        var stub = new Stub();
        var provider = new JellyfinAccountCatalogProvider(new HttpClient(stub));
        var result = await provider.LoginAsync("https://fixture.invalid/jellyfin", "viewer", "", CancellationToken.None);
        Assert.NotNull(result);
        Assert.Equal(2, stub.Calls);
        Assert.Equal(ServerKind.JellyfinAccount, result.Kind);
        Assert.Equal(StreamingMode.Proxy, result.StreamingMode);
        result.StreamingMode = StreamingMode.Direct;
        Assert.Equal(StreamingMode.Proxy, result.StreamingMode);
        Assert.Equal(int.MaxValue, result.Priority);
        Assert.Equal(Id, result.UserId);
        Assert.False(result.ShareAllLibraries);
        Assert.False(result.AllowDownloads);
        Assert.Empty(result.IssuedApiKey);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AdminOrRejectedAccountIsNotSaved(bool admin, bool reject)
    {
        var stub = new Stub { Admin = admin, Reject = reject };
        var provider = new JellyfinAccountCatalogProvider(new HttpClient(stub));
        Assert.Null(await provider.LoginAsync("https://fixture.invalid", "viewer", "", CancellationToken.None));
        Assert.Equal(1, stub.Calls);
    }

    [Theory]
    [InlineData("http://example.com", false)]
    [InlineData("https://example.com/jellyfin", true)]
    [InlineData("https://user:pass@example.com", false)]
    [InlineData("http://192.168.1.50:8096", true)]
    public void AddressValidation(string url, bool valid) => Assert.Equal(valid, JellyfinAccountCatalogProvider.ValidAddress(url));
}
