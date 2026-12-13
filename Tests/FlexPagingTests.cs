using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class FlexPagingTests
{
    private const string UserId = "b50ccabf68fc4ce9a0120aeab3b6a088";
    private const string LibraryId = "b50ccabf68fc4ce9a0120aeab3b6a089";
    private static readonly RemoteServer Server = new()
    {
        Url = "https://fixture.invalid/jellyfin",
        UserId = UserId,
        ApiKey = "test-session"
    };

    [Fact]
    public async Task ShortPagesAdvanceByActualRowsAndReturnParentsBeforeChildren()
    {
        var series = Guid.NewGuid();
        var season = Guid.NewGuid();
        var episode = Guid.NewGuid();
        var movie = Guid.NewGuid();
        using var handler = new CatalogHandler(query => query["StartIndex"] switch
        {
            "0" => Page(4, new
            {
                Id = episode, Name = "Episode", Type = "Episode", SeriesId = series, SeasonId = season,
                ParentId = season, IndexNumber = 2, ParentIndexNumber = 1, Container = "mkv", Path = "/example/item.mkv",
                MediaStreams = new[] { new { Type = "Video", Codec = "h264", Path = "/example/item.mkv" } }
            }),
            "1" => Page(4, new { Id = movie, Name = "Movie", Type = "Movie" }, new { Id = season, Name = "Season", Type = "Season", SeriesId = series, ParentId = series, IndexNumber = 1 }),
            "3" => Page(4, new { Id = series, Name = "Series", Type = "Series" }),
            _ => throw new InvalidOperationException("Unexpected catalog offset.")
        });
        using var client = Client(handler);
        var result = await new JellyfinAccountCatalogProvider(client).GetItemsAsync(Server, LibraryId, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(new[] { series, season, episode, movie }, result.Select(i => i.Dto.Id));
        Assert.Equal(new[] { "0", "1", "3" }, handler.Queries.Select(q => q["StartIndex"]));
        var importedEpisode = Assert.Single(result, i => i.Dto.Type == BaseItemKind.Episode);
        Assert.Equal(episode.ToString("N"), importedEpisode.NativeId);
        Assert.Equal(series, importedEpisode.Dto.SeriesId);
        Assert.Equal(season, importedEpisode.Dto.SeasonId);
        Assert.Equal(season, importedEpisode.Dto.ParentId);
        Assert.Equal(2, importedEpisode.Dto.IndexNumber);
        Assert.Equal("mkv", importedEpisode.Dto.Container);
        Assert.Null(importedEpisode.Dto.Path);
        var stream = Assert.Single(importedEpisode.Dto.MediaStreams!);
        Assert.Equal("h264", stream.Codec);
        Assert.Null(stream.Path);
    }

    [Theory]
    [InlineData(35_222, "Episode", 45)]
    [InlineData(2_596, "Movie", 4)]
    public async Task LargeCatalogUsesBoundedLeanPages(int count, string type, int maximumRequests)
    {
        using var handler = new CatalogHandler(query =>
        {
            var start = int.Parse(query["StartIndex"]);
            var limit = int.Parse(query["Limit"]);
            Assert.InRange(limit, 800, 1_024);
            var fields = query["Fields"].Split(',');
            Assert.DoesNotContain("People", fields);
            Assert.DoesNotContain("MediaSources", fields);
            Assert.Contains("MediaStreams", fields);
            Assert.Contains("ParentId", fields);
            Assert.Contains("ProviderIds", fields);
            Assert.Equal(LibraryId, query["ParentId"]);
            Assert.Equal(UserId, query["UserId"]);
            Assert.Equal("false", query["EnableUserData"]);
            Assert.Equal("true", query["Recursive"]);
            Assert.Equal(new[] { "Movie", "Series", "Season", "Episode" }, query["IncludeItemTypes"].Split(','));
            return Page(count, Enumerable.Range(start, Math.Min(limit, count - start))
                .Select(i => new { Id = new Guid(i + 1, 0, 0, new byte[8]), Type = type, Name = "Title" }).ToArray());
        });
        using var client = Client(handler);
        var result = await new JellyfinAccountCatalogProvider(client).GetItemsAsync(Server, LibraryId, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(count, result.Count);
        Assert.InRange(handler.Queries.Count, 1, maximumRequests);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true, 2)]
    [InlineData(HttpStatusCode.TooManyRequests, true, 2)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false, 2)]
    [InlineData(HttpStatusCode.Unauthorized, false, 1)]
    [InlineData(HttpStatusCode.Forbidden, false, 1)]
    public async Task CatalogRetryIsBoundedAndDoesNotRetryDeniedAccess(HttpStatusCode failure, bool recover, int calls)
    {
        var id = Guid.NewGuid();
        var attempts = 0;
        using var handler = new CatalogHandler(_ => ++attempts == 2 && recover
            ? Page(1, new { Id = id, Name = "Movie", Type = "Movie" })
            : new HttpResponseMessage(failure) { Content = new StringContent("not a catalog") });
        using var client = Client(handler);
        var result = await new JellyfinAccountCatalogProvider(client).GetItemsAsync(Server, LibraryId, CancellationToken.None);

        if (recover)
        {
            Assert.NotNull(result);
            Assert.Equal(id, Assert.Single(result).Dto.Id);
        }
        else Assert.Null(result);
        Assert.Equal(calls, handler.Queries.Count);
        Assert.All(handler.Queries, query => Assert.Equal("0", query["StartIndex"]));
    }

    [Fact]
    public async Task SlowCatalogHeadersHaveMoreTimeWithoutExtendingControlReads()
    {
        using var handler = new SlowHeaderHandler();
        using var client = Client(handler);
        var provider = new JellyfinAccountCatalogProvider(client);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(85));
        var catalog = provider.GetItemsAsync(Server, LibraryId, stop.Token);
        var ordinary = provider.TestConnectionAsync(Server, stop.Token);

        Assert.Null(await ordinary);
        Assert.Empty((await catalog)!);
        Assert.True(handler.ControlCanceled);
    }

    [Fact]
    public async Task CallerCancellationAfterPartialProgressStopsWithoutRetry()
    {
        using var stop = new CancellationTokenSource();
        using var handler = new CatalogHandler(query =>
        {
            if (query["StartIndex"] == "0") return Page(2, new { Id = Guid.NewGuid(), Name = "Movie", Type = "Movie" });
            stop.Cancel();
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        using var client = Client(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new JellyfinAccountCatalogProvider(client).GetItemsAsync(Server, LibraryId, stop.Token));
        Assert.Equal(new[] { "0", "1" }, handler.Queries.Select(q => q["StartIndex"]));
    }

    [Theory]
    [InlineData("{\"Items\":[],\"TotalRecordCount\":2}")]
    [InlineData("{\"Items\":[],\"TotalRecordCount\":1}")]
    [InlineData("{\"Items\":[],\"TotalRecordCount\":-1}")]
    [InlineData("{\"Items\":null,\"TotalRecordCount\":2}")]
    [InlineData("{\"Items\":[null],\"TotalRecordCount\":2}")]
    [InlineData("{\"Items\":[{\"Id\":123,\"Type\":\"Movie\"}],\"TotalRecordCount\":2}")]
    [InlineData("{\"Items\":[{\"Id\":\"b50ccabf68fc4ce9a0120aeab3b6a090\",\"Type\":\"Movie\",\"MediaStreams\":[null]}],\"TotalRecordCount\":2}")]
    [InlineData("{\"Items\":[{\"Id\":\"b50ccabf68fc4ce9a0120aeab3b6a090\",\"Type\":\"Movie\",\"MediaSources\":[null]}],\"TotalRecordCount\":2}")]
    [InlineData("{\"Items\":[{\"Id\":\"b50ccabf68fc4ce9a0120aeab3b6a089\",\"Type\":\"Movie\"}],\"TotalRecordCount\":2}")]
    [InlineData("{\"Items\":[{\"Id\":\"b50ccabf68fc4ce9a0120aeab3b6a090\",\"Type\":\"Movie\"},{\"Id\":\"b50ccabf68fc4ce9a0120aeab3b6a091\",\"Type\":\"Movie\"}],\"TotalRecordCount\":2}")]
    [InlineData("not JSON")]
    public async Task AContradictoryOrMalformedLaterPageDoesNotReturnPartialResults(string invalidPage)
    {
        using var handler = new CatalogHandler(query => query["StartIndex"] == "0"
            ? Page(2, new { Id = LibraryId, Name = "Movie", Type = "Movie" }) : Reply(invalidPage));
        using var client = Client(handler);
        Assert.Null(await new JellyfinAccountCatalogProvider(client).GetItemsAsync(Server, LibraryId, CancellationToken.None));
        Assert.Equal(2, handler.Queries.Count);
    }

    [Theory]
    [InlineData(2500, true)]
    [InlineData(2501, false)]
    public async Task ExpensiveCountsAreOnlyRequiredAtSnapshotBoundaries(int finalTotal, bool complete)
    {
        using var handler = new CatalogHandler(query =>
        {
            int start = int.Parse(query["StartIndex"]);
            bool omit = query.GetValueOrDefault("EnableTotalRecordCount") == "false";
            Assert.Equal(start == 1000, omit);
            int count = Math.Min(1000, 2500 - start);
            return Page(omit ? count : start == 0 ? 2500 : finalTotal, Enumerable.Range(start, count)
                .Select(i => new { Id = new Guid(i + 1, 0, 0, new byte[8]), Type = "Episode" }).ToArray());
        });
        using var client = Client(handler);
        var result = await new JellyfinAccountCatalogProvider(client).GetItemsAsync(Server, LibraryId, CancellationToken.None);
        if (complete) Assert.Equal(2500, result?.Count); else Assert.Null(result);
        Assert.Equal(3, handler.Queries.Count);
    }

    [Fact]
    public async Task OversizedCatalogBodyIsRejectedWithoutRetry()
    {
        using var handler = new CatalogHandler(_ =>
        {
            var response = Page(0);
            response.Content.Headers.ContentLength = 16 * 1024 * 1024 + 1;
            return response;
        });
        using var client = Client(handler);
        Assert.Null(await new JellyfinAccountCatalogProvider(client).GetItemsAsync(Server, LibraryId, CancellationToken.None));
        Assert.Single(handler.Queries);
    }

    [Fact]
    public async Task AnUnreasonableRecordCountIsRejectedWithoutFurtherPaging()
    {
        using var handler = new CatalogHandler(query => query["StartIndex"] == "0"
            ? Page(1_000_001, new { Id = Guid.NewGuid(), Name = "Movie", Type = "Movie" })
            : throw new InvalidOperationException("The impossible count must be rejected on the first page."));
        using var client = Client(handler);
        Assert.Null(await new JellyfinAccountCatalogProvider(client).GetItemsAsync(Server, LibraryId, CancellationToken.None));
        Assert.Single(handler.Queries);
    }

    [Fact]
    public async Task RepeatedlyTinyPagesCannotForceAnUnboundedRequestLoop()
    {
        using var handler = new CatalogHandler(_ => Page(5_001, new { Id = Guid.NewGuid(), Name = "Movie", Type = "Movie" }));
        using var client = Client(handler);
        Assert.Null(await new JellyfinAccountCatalogProvider(client).GetItemsAsync(Server, LibraryId, CancellationToken.None));
        Assert.Equal(5_000, handler.Queries.Count);
    }

    private sealed class SlowHeaderHandler : HttpMessageHandler
    {
        public bool ControlCanceled { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/Items", StringComparison.Ordinal))
            {
                // The first counted TV page can take 70 seconds before headers.
                await Task.Delay(TimeSpan.FromSeconds(70), cancellationToken);
                return Page(0);
            }
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("The control request must time out.");
            }
            catch (OperationCanceledException)
            {
                ControlCanceled = true;
                throw;
            }
        }
    }

    private static HttpClient Client(HttpMessageHandler handler) => new(handler) { Timeout = Timeout.InfiniteTimeSpan };

    private static HttpResponseMessage Page(int total, params object[] rows)
        => Reply(JsonSerializer.Serialize(new { Items = rows, TotalRecordCount = total }));

    private static HttpResponseMessage Reply(string json)
        => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    private sealed class CatalogHandler(Func<Dictionary<string, string>, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public List<Dictionary<string, string>> Queries { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/jellyfin/Items", request.RequestUri!.AbsolutePath);
            var query = request.RequestUri.Query[1..].Split('&').Select(entry => entry.Split('=', 2))
                .ToDictionary(parts => parts[0], parts => Uri.UnescapeDataString(parts[1]));
            Queries.Add(query);
            return Task.FromResult(reply(query));
        }
    }
}
