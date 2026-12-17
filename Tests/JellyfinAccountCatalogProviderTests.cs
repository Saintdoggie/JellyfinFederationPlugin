using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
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

    private sealed class AccountHandler(Func<HttpRequestMessage, object> reply) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(reply(request)) });
        }
    }

    [Theory]
    [InlineData("libraries")]
    [InlineData("health")]
    public async Task ReplacedSessionCannotAnswerForCurrentAccount(string query)
    {
        var server = new RemoteServer { Kind = ServerKind.JellyfinAccount, Url = "https://fixture.invalid", UserId = Id, ApiKey = "test-session" };
        using var handler = new AccountHandler(_ =>
        {
            server.ApiKey = "replacement-session";
            if (query == "health") return new { Id, Policy = new { IsAdministrator = false, EnableMediaPlayback = true } };
            return new { Items = new[] { new { Id, CollectionType = "tvshows", Name = "Previous library" } } };
        });
        using var client = new HttpClient(handler);
        var provider = new JellyfinAccountCatalogProvider(client);
        if (query == "health") Assert.Null(await provider.TestConnectionAsync(server, CancellationToken.None));
        else Assert.Null(await provider.TryGetLibrariesAsync(server, CancellationToken.None));
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("poster")]
    [InlineData("playback")]
    [InlineData("mismatched-poster")]
    public async Task StaleResponsesCannotResolveAnotherAccountsArtOrPlayback(string request)
    {
        var server = new RemoteServer { Kind = ServerKind.JellyfinAccount, Url = "https://fixture.invalid/jellyfin", UserId = Guid.NewGuid().ToString("N"), ApiKey = "test-session" };
        using var handler = new AccountHandler(_ =>
        {
            if (request == "mismatched-poster") return new { Id = Guid.NewGuid(), Type = "Season", ImageTags = new { Primary = "poster" } };
            server.UserId = Guid.NewGuid().ToString("N");
            if (request == "poster") return new { Id, Type = "Season", ImageTags = new { Primary = "poster" } };
            return new { MediaSources = new[] { new { Id, Container = "mkv", SupportsDirectPlay = true } } };
        });
        using var client = new HttpClient(handler);
        var provider = new JellyfinAccountCatalogProvider(client);
        if (request == "playback") Assert.Null(await provider.ResolveStreamUrlAsync(server, Id, CancellationToken.None));
        else
        {
            using var poster = await provider.GetPrimaryImageResponseAsync(server, Id, CancellationToken.None);
            Assert.Null(poster);
        }
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("DirectorsCut", "Director's Cut")]
    [InlineData("ExtendedEdition.DirectorsCut", "Director's Cut + Extended")]
    public async Task FlexFileEditionUsesOnlyExactOriginalForCatalogAndPlayback(string fileMarker, string label)
    {
        var server = new RemoteServer { Kind = ServerKind.JellyfinAccount, Url = "https://fixture.invalid", UserId = Id, ApiKey = "test-session" };
        var runtime = TimeSpan.FromMinutes(95).Ticks;
        object[] Sources(Guid id, string marker) =>
        [
            new { Id = Guid.NewGuid(), Name = "Workprint", SupportsDirectPlay = true },
            new { Id = id, Name = $"/private/secret-file.{marker}.mkv", Path = "/private/file.mkv", RunTimeTicks = runtime, SupportsDirectPlay = true }
        ];
        var items = new[] { fileMarker, "Remux", "TheatricalCut" }.Select(cut =>
        {
            var id = Guid.NewGuid();
            return new { Id = id, MediaSources = Sources(id, cut) };
        }).ToArray();
        using var handler = new AccountHandler(request =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == $"/Items/{items[0].Id:N}/PlaybackInfo") return new { items[0].MediaSources };
            Assert.Equal("/Items", uri.AbsolutePath);
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            var fields = (query["Fields"] ?? "").Split(',');
            var start = int.Parse(query["StartIndex"]!);
            // A field-selective server omits unrequested data, even on later pages.
            var page = items.Skip(start).Take(2).Select(item =>
            {
                var row = new Dictionary<string, object>
                    { ["Id"] = item.Id, ["Type"] = "Movie", ["Name"] = "Film" };
                if (fields.Contains("ProviderIds")) row["ProviderIds"] = new Dictionary<string, string> { ["Imdb"] = "tt0123456" };
                if (fields.Contains("MediaSources")) row["MediaSources"] = item.MediaSources;
                return row;
            });
            return new { Items = page, StartIndex = start, TotalRecordCount = items.Length };
        });
        using var client = new HttpClient(handler);
        var provider = new JellyfinAccountCatalogProvider(client);
        var rows = await provider.GetItemsAsync(server, Id, CancellationToken.None);
        Assert.Equal(2, handler.Calls);
        var movies = items.Select(item => Assert.Single(rows!, row => row.Dto.Id == item.Id).Dto).ToArray();
        Assert.Equal(label, movies[0].MediaSources?.SingleOrDefault()?.Name);
        Assert.All(movies, movie => Assert.Equal(runtime, movie.RunTimeTicks));
        EditionMergeTests.AssertSeparateTimelines(movies[0], movies[1], movies[2]);
        var playback = await provider.GetMediaSourceAsync(server, items[0].Id.ToString("N"), CancellationToken.None);
        Assert.Equal(label, playback?.Name);
        Assert.Null(Assert.Single(movies[1].MediaSources!).Name);
        Assert.Equal("Theatrical", Assert.Single(movies[2].MediaSources!).Name);
        var json = JsonSerializer.Serialize(new { rows, playback });
        Assert.DoesNotContain("private", json);
        Assert.DoesNotContain("secret-file", json);
        Assert.DoesNotContain("Workprint", json);
    }

    private sealed class PlaybackHandler(object[] sources) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal($"/jellyfin/Items/{Id}/PlaybackInfo", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { MediaSources = sources }) });
        }
    }

    [Theory]
    [InlineData("original")]
    [InlineData("unplayable")]
    [InlineData("placeholder")]
    [InlineData("ambiguous")]
    [InlineData("missing")]
    public async Task PlaybackAndSeekingUseTheSameOriginalNotTheFirstPlayableSibling(string condition)
    {
        var server = new RemoteServer { Kind = ServerKind.JellyfinAccount, Url = "https://fixture.invalid/jellyfin", UserId = Guid.NewGuid().ToString("N"), ApiKey = "test-session" };
        var original = new
        {
            Id = condition == "missing" ? Guid.NewGuid().ToString("N") : Id, Container = "mkv",
            Type = condition == "placeholder" ? "Placeholder" : "Default",
            SupportsDirectPlay = condition != "unplayable", SupportsDirectStream = false,
            Path = "/private/file.mkv", MediaStreams = new[] { new { Type = "Subtitle", Index = 3, DeliveryUrl = "https://private.invalid/subtitle" } }
        };
        using var client = new HttpClient(new PlaybackHandler([
            new { Id = condition == "ambiguous" ? Id : Guid.NewGuid().ToString("N"), Container = "mp4", SupportsDirectPlay = true }, original]));
        var provider = new JellyfinAccountCatalogProvider(client);
        var media = await provider.GetMediaSourceAsync(server, Id, CancellationToken.None);
        var url = await provider.ResolveStreamUrlAsync(server, Id, CancellationToken.None);
        if (condition != "original")
        {
            Assert.Null(media);
            Assert.Null(url);
            return;
        }

        Assert.Equal("mkv", media?.Container);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(media));
        Assert.StartsWith($"{server.Url}/Videos/{Id}/stream?Static=true", url);
        Assert.Contains($"&MediaSourceId={Id}", url);
        Assert.DoesNotContain(server.ApiKey, url);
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
