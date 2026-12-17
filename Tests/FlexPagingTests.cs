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
        Kind = ServerKind.JellyfinAccount,
        Url = "https://fixture.invalid/jellyfin",
        UserId = UserId,
        ApiKey = "test-session"
    };

    [Theory]
    [InlineData("retry")]
    [InlineData("page")]
    [InlineData("last")]
    [InlineData("reconnect")]
    [InlineData("disable")]
    public async Task RevokedConsentOrChangedAccountStopsEvenARetryOrTerminalPage(string change)
    {
        var source = new RemoteServer { Kind = ServerKind.JellyfinAccount, UserId = UserId, ApiKey = Server.ApiKey,
            Url = Server.Url, AllowedExternalLibraryIds = new() { LibraryId } };
        using var handler = new CatalogHandler(query =>
        {
            if (change == "disable") source.Enabled = false;
            else if (change == "reconnect") source.UserId = Guid.NewGuid().ToString("N");
            else source.AllowedExternalLibraryIds = new();
            if (change == "retry") return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            return Page(change is "last" or "disable" ? 1 : 2, new { Id = Guid.NewGuid(), Type = "Movie" });
        });
        using var client = Client(handler);
        var provider = new JellyfinAccountCatalogProvider(client);
        Assert.Null(await provider.GetItemsAsync(source, LibraryId, CancellationToken.None));
        Assert.Single(handler.Queries);
    }

    [Fact]
    public async Task ExplicitlyDeniedSyncDoesNotChangeElevatedBrowseOrMutateConsent()
    {
        var source = new RemoteServer { Kind = ServerKind.JellyfinAccount, UserId = UserId, ApiKey = Server.ApiKey,
            Url = Server.Url, AllowedExternalLibraryIds = new() };
        using var handler = new CatalogHandler(_ => Page(1, new { Id = Guid.NewGuid(), Type = "Movie" }));
        using var client = Client(handler);
        var provider = new JellyfinAccountCatalogProvider(client);
        Assert.Null(await provider.GetItemsAsync(source, LibraryId, CancellationToken.None));
        Assert.Empty(handler.Queries);
        Assert.Single((await provider.GetAllItemsAsync(source, LibraryId, CancellationToken.None))!);
        Assert.Empty(source.AllowedExternalLibraryIds);
        Assert.Single(handler.Queries);
        source.AllowedExternalLibraryIds.Add(LibraryId.ToUpperInvariant());
        Assert.Single((await provider.GetItemsAsync(source, LibraryId, CancellationToken.None))!);
        Assert.Equal(2, handler.Queries.Count);
    }

    [Fact]
    public async Task APartialHttpResponseIsNotProofOfAnEmptyCatalog()
    {
        using var handler = new CatalogHandler(_ =>
        {
            var response = Page(0);
            response.StatusCode = HttpStatusCode.PartialContent;
            return response;
        });
        using var client = Client(handler);
        Assert.Null(await new JellyfinAccountCatalogProvider(client).GetItemsAsync(Server, LibraryId, CancellationToken.None));
        Assert.Single(handler.Queries);
    }

    [Fact]
    public async Task FlatShowAndBlankLabelsUseTheExactParentWithoutInventingNumbers()
    {
        var show = Guid.NewGuid();
        var season = Guid.NewGuid();
        using var handler = new CatalogHandler(_ => Page(4,
            new { Id = Guid.NewGuid(), Type = "Episode", SeriesId = Guid.Empty, SeasonId = Guid.Empty, ParentId = show, ParentIndexNumber = 1, SeriesName = "" },
            new { Id = season, Type = "Season", SeriesId = show, IndexNumber = 1, Name = "" },
            new { Id = Guid.NewGuid(), Type = "Season", ParentId = show },
            new { Id = show, Type = "Series", Name = "Show" }));
        using var client = Client(handler);
        var items = await new JellyfinAccountCatalogProvider(client).GetItemsAsync(Server, LibraryId, CancellationToken.None);
        var episode = Assert.Single(items!, i => i.Dto.Type == BaseItemKind.Episode).Dto;
        Assert.Equal(show, episode.SeriesId);
        Assert.Equal(season, episode.ParentId);
        Assert.Equal(season, episode.SeasonId);
        Assert.Equal("Show", episode.SeriesName);
        Assert.Equal("Season 1", episode.SeasonName);
        Assert.Null(episode.IndexNumber);
        var blank = Assert.Single(items!, i => i.Dto.Type == BaseItemKind.Season && i.Dto.Id != season).Dto;
        Assert.Equal("Season", blank.Name);
        Assert.Null(blank.IndexNumber);
    }

    [Fact]
    public async Task PlaceholderOrFederatedRowsNeverTurnIntoLocalOriginals()
    {
        var movie = Guid.NewGuid();
        using var handler = new CatalogHandler(_ => Page(4,
            new { Id = movie, Type = "Movie" },
            new { Id = Guid.NewGuid(), Type = "Movie", ProviderIds = new { FederationKey = "remote" } },
            new { Id = Guid.NewGuid(), Type = "Episode", LocationType = "Virtual" },
            new { Id = Guid.NewGuid(), Type = "Episode", ProviderIds = new { FederationKey = "remote" } }));
        using var client = Client(handler);
        var items = await new JellyfinAccountCatalogProvider(client).GetItemsAsync(Server, LibraryId, CancellationToken.None);
        Assert.Equal(movie, Assert.Single(items!).Dto.Id);
    }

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
    [InlineData("Episode")]
    [InlineData("Movie")]
    public async Task TracksAndArtworkDescribeOnlyTheOriginalWithoutPrivateTransportData(string type)
    {
        var id = Guid.NewGuid();
        var show = Guid.NewGuid();
        var season = Guid.NewGuid();
        const string privateValue = "https://private.invalid/file?key=fixture";
        var media = new
        {
            Id = id, Type = type, Name = "Fixture", OriginalTitle = "Original", Overview = "Summary",
            // In a multi-version response only the matching file is authoritative.
            Container = "mp4", RunTimeTicks = 1, MediaStreams = new[] { new { Type = "Video", Codec = "wrong" } },
            ParentId = type == "Episode" ? season : (Guid?)null, ProviderIds = new { Tvdb = "1234" },
            ImageTags = new { Primary = "art" }, BackdropImageTags = new[] { "backdrop" },
            Path = privateValue, ServerId = "private.invalid", ExternalUrls = new[] { new { Name = "Private", Url = privateValue } },
            MediaSources = new object[]
            {
                new { Id = Guid.NewGuid(), Container = "mp4", RunTimeTicks = 1, MediaStreams = new[] { new { Type = "Video", Codec = "wrong" } } },
                new { Id = id.ToString("N"), Path = privateValue, TranscodingUrl = privateValue, RequiredHttpHeaders = new { Authorization = privateValue },
                    Container = "mkv", Size = 123456, Bitrate = 654321, RunTimeTicks = 30000000,
                    MediaStreams = new object[]
                    {
                        new { Index = 0, Type = "Video", Codec = "h264", Width = 1920, Path = privateValue },
                        new { Index = 2, Type = "Audio", Codec = "aac", Language = "eng", IsDefault = true },
                        new { Index = 3, Type = "Subtitle", Language = "spa", IsExternal = true, Path = privateValue, DeliveryUrl = privateValue }
                    } }
            }
        };
        using var handler = new CatalogHandler(_ => type == "Episode"
            ? Page(3, media, new { Id = show, Type = "Series" }, new { Id = season, ParentId = show, Type = "Season" })
            : Page(1, media));
        using var client = Client(handler);
        var result = await new JellyfinAccountCatalogProvider(client).GetItemsAsync(Server, LibraryId, CancellationToken.None);
        var item = Assert.Single(result!, i => i.Dto.Id == id);
        Assert.Equal(id.ToString("N"), item.NativeId);
        Assert.DoesNotContain("private.invalid", JsonSerializer.Serialize(item));
        Assert.Equal("art", item.Dto.ImageTags![MediaBrowser.Model.Entities.ImageType.Primary]);
        Assert.Equal("backdrop", Assert.Single(item.Dto.BackdropImageTags!));
        Assert.Equal("1234", item.Dto.ProviderIds!["Tvdb"]);
        Assert.Equal("Original", item.Dto.OriginalTitle);
        Assert.Equal("Summary", item.Dto.Overview);
        Assert.Equal("mkv", item.Dto.Container);
        Assert.Equal(30000000, item.Dto.RunTimeTicks);
        var original = Assert.Single(item.Dto.MediaSources!);
        Assert.Equal(123456, original.Size);
        Assert.Equal(654321, original.Bitrate);
        var streams = item.Dto.MediaStreams!;
        Assert.Equal(new[] { 0, 2, 3 }, streams.Select(s => s.Index));
        Assert.Equal("h264", streams[0].Codec);
        Assert.Equal(1920, streams[0].Width);
        Assert.Null(streams[0].Path);
        Assert.True(streams[1].IsDefault);
        Assert.Equal("eng", streams[1].Language);
        Assert.Equal("spa", streams[2].Language);
        Assert.Equal(FederationLibraryManager.ExternalStreamPathPrefix + "3", streams[2].Path);
        Assert.Single(handler.Queries);
    }

    [Fact]
    public async Task OriginalTrackFallbackUsesItemFieldsWhenTheFileOmitsThem()
    {
        var id = Guid.NewGuid();
        using var handler = new CatalogHandler(_ => Page(1, new
        {
            Id = id, Type = "Movie", Container = "mkv", RunTimeTicks = 30000000,
            MediaStreams = new[] { new { Type = "Audio", Codec = "aac", DeliveryUrl = "https://private.invalid/subtitle" } },
            MediaSources = new[] { new { Id = id, Size = 123456 } }
        }));
        using var client = Client(handler);
        var items = await new JellyfinAccountCatalogProvider(client).GetItemsAsync(Server, LibraryId, CancellationToken.None);
        var dto = Assert.Single(items!).Dto;
        Assert.Equal("mkv", dto.Container);
        Assert.Equal(30000000, dto.RunTimeTicks);
        var audio = Assert.Single(dto.MediaStreams!);
        Assert.Equal("aac", audio.Codec);
        Assert.Null(audio.DeliveryUrl);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("placeholder")]
    public async Task ContradictoryOriginalDoesNotCountAsACompletedImport(string condition)
    {
        var id = Guid.NewGuid();
        using var handler = new CatalogHandler(_ => Page(1, new
        {
            Id = id, Type = "Movie", MediaSources = new object[]
            {
                new { Id = condition == "duplicate" ? id : Guid.NewGuid(), Type = "Default" },
                new { Id = condition == "missing" ? Guid.NewGuid() : id, Type = condition == "placeholder" ? "Placeholder" : "Default" }
            }
        }));
        using var client = Client(handler);
        Assert.Null(await new JellyfinAccountCatalogProvider(client).GetItemsAsync(Server, LibraryId, CancellationToken.None));
        Assert.Single(handler.Queries);
    }

    [Fact]
    public async Task MissingPointersAreResolvedFromThisLibraryOnlyAfterAllPagesArrive()
    {
        var series = Guid.NewGuid();
        var other = Guid.NewGuid();
        var specials = Guid.NewGuid();
        var season = Guid.NewGuid();
        var rows = new object[]
        {
            new { Id = Guid.NewGuid(), Type = "Episode", ParentId = specials, Name = "Unnumbered" },
            new { Id = Guid.NewGuid(), Type = "Episode", SeriesId = series, ParentIndexNumber = 0, IndexNumber = 2 },
            new { Id = Guid.NewGuid(), Type = "Episode", SeasonId = season, IndexNumber = 1 },
            new { Id = season, Type = "Season", ParentId = series, IndexNumber = 1, Name = "First" },
            new { Id = Guid.NewGuid(), Type = "Season", SeriesId = other, IndexNumber = 0 },
            new { Id = specials, Type = "Season", Name = "Extras" },
            // Exact episode pointers supply missing season fields even for earlier siblings.
            new { Id = Guid.NewGuid(), Type = "Episode", SeasonId = specials, SeriesId = series, ParentIndexNumber = 0 },
            new { Id = other, Type = "Series", Name = "Same title" },
            new { Id = series, Type = "Series", Name = "Same title" }
        };
        using var handler = new CatalogHandler(q => Page(rows.Length, rows.Skip(int.Parse(q["StartIndex"])).Take(3).ToArray()));
        using var client = Client(handler);
        var items = await new JellyfinAccountCatalogProvider(client).GetItemsAsync(Server, LibraryId, CancellationToken.None);
        Assert.NotNull(items);
        Assert.Equal(new[] { "0", "3", "6" }, handler.Queries.Select(q => q["StartIndex"]));
        var episodes = items.Where(i => i.Dto.Type == BaseItemKind.Episode).Select(i => i.Dto).ToArray();
        Assert.Equal(4, episodes.Length);
        Assert.All(episodes, e =>
        {
            Assert.Equal(series, e.SeriesId);
            Assert.Equal("Same title", e.SeriesName);
            Assert.Equal(e.SeasonId, e.ParentId);
        });
        Assert.Equal(new Guid?[] { specials, specials, season, specials }, episodes.Select(e => e.SeasonId));
        Assert.Equal(new int?[] { 0, 0, 1, 0 }, episodes.Select(e => e.ParentIndexNumber));
        Assert.Equal(new int?[] { null, 2, 1, null }, episodes.Select(e => e.IndexNumber));
        Assert.Equal("Extras", episodes[0].SeasonName);
        Assert.Equal("First", episodes[2].SeasonName);
        Assert.All(items.Where(i => i.Dto.Type == BaseItemKind.Season), i => Assert.Equal(i.Dto.SeriesId, i.Dto.ParentId));
        Assert.Equal(0, items.Single(i => i.Dto.Id == specials).Dto.IndexNumber);
    }

    [Theory]
    [InlineData("title-only")]
    [InlineData("ambiguous")]
    [InlineData("missing-season-row")]
    [InlineData("missing-series-row")]
    [InlineData("wrong-type")]
    [InlineData("episode-series-conflict")]
    [InlineData("season-series-conflict")]
    [InlineData("episode-season-conflict")]
    [InlineData("sibling-conflict")]
    public async Task UnsafeTvGraphIsNotACompleteSnapshot(string problem)
    {
        var series = Guid.NewGuid();
        var other = Guid.NewGuid();
        var season = Guid.NewGuid();
        var second = Guid.NewGuid();
        var rows = new List<object>
        {
            new { Id = other, Type = "Series", Name = "Show" },
            new { Id = second, Type = "Season", SeriesId = series, IndexNumber = problem == "ambiguous" ? 1 : 2 },
            new { Id = Guid.NewGuid(), Type = "Episode", SeriesName = "Show", ParentIndexNumber = 1,
                SeriesId = problem == "title-only" ? (Guid?)null : problem == "episode-series-conflict" ? other : series,
                SeasonId = problem is "title-only" or "ambiguous" ? (Guid?)null : season,
                ParentId = problem == "episode-season-conflict" ? second : (Guid?)null }
        };
        if (problem != "missing-series-row") rows.Add(new { Id = series, Type = "Series", Name = "Show" });
        if (problem != "missing-season-row") rows.Add(new { Id = season, Type = problem == "wrong-type" ? "Movie" : "Season",
            SeriesId = series, ParentId = problem == "season-series-conflict" ? other : series, IndexNumber = problem == "sibling-conflict" ? (int?)null : 1 });
        if (problem == "sibling-conflict") rows.Add(new { Id = Guid.NewGuid(), Type = "Episode", SeasonId = season, ParentIndexNumber = 3 });
        using var handler = new CatalogHandler(_ => Page(rows.Count, rows.ToArray()));
        using var client = Client(handler);
        Assert.Null(await new JellyfinAccountCatalogProvider(client).GetItemsAsync(Server, LibraryId, CancellationToken.None));
        Assert.Single(handler.Queries);
    }

    // Keep the large paging fixtures structurally valid: the two parents are
    // the very last rows, after thousands of episodes missing their SeriesId.
    private static object LargeRow(int i, int total, string type = "Episode")
    {
        static Guid Id(int n) => new(n, 0, 0, new byte[8]);
        var id = Id(i + 1);
        if (type == "Movie") return new { Id = id, Type = type, Name = "Title" };
        if (i == total - 1) return new { Id = id, Type = "Series", Name = "Title" };
        if (i == total - 2) return new { Id = id, Type = "Season", ParentId = Id(total), IndexNumber = 1 };
        return new { Id = id, Type = "Episode", Name = "Title", ParentId = Id(total - 1), IndexNumber = i + 1 };
    }

    [Fact]
    public async Task FullPageWithNestedTracksRetainsOnlyOriginalMetadataAndUsesNoPerItemReads()
    {
        const int episodes = 1000;
        var series = Guid.NewGuid();
        var season = Guid.NewGuid();
        var tracks = Enumerable.Range(0, 12).Select(i => new
        {
            Index = i, Type = i == 0 ? "Video" : i <= 2 ? "Audio" : "Subtitle",
            Codec = i == 0 ? "hevc" : i <= 2 ? "ac3" : "subrip", Language = i % 2 == 0 ? "eng" : "spa",
            IsDefault = i <= 1, IsExternal = i > 2, DisplayTitle = $"Track {i}",
            Path = "/private/track.srt", DeliveryUrl = "https://private.invalid/track"
        }).ToArray();
        var rows = Enumerable.Range(1, episodes).Select(i =>
        {
            var id = Guid.NewGuid();
            return (object)new
            {
                Id = id, Type = "Episode", ParentId = season, Name = $"Story {i}", IndexNumber = i,
                Overview = new string('x', 600), MediaStreams = tracks,
                MediaSources = new[] { new { Id = id, Name = "/private/Episode.DirectorsCut.mkv", Container = "mkv",
                    RunTimeTicks = TimeSpan.FromMinutes(44).Ticks, MediaStreams = tracks } }
            };
        }).ToArray();
        using var handler = new CatalogHandler(query =>
        {
            Assert.Contains("MediaSources", query["Fields"].Split(','));
            Assert.Contains("MediaStreams", query["Fields"].Split(','));
            if (query["StartIndex"] == "0")
            {
                var page = Page(episodes + 2, rows);
                Assert.InRange(page.Content.Headers.ContentLength!.Value, 4L << 20, 16L << 20);
                return page;
            }
            Assert.Equal("1000", query["StartIndex"]);
            return Page(episodes + 2, new { Id = series, Type = "Series", Name = "Show" },
                new { Id = season, Type = "Season", ParentId = series, IndexNumber = 1 });
        });
        using var client = Client(handler);
        var items = await new JellyfinAccountCatalogProvider(client).GetItemsAsync(Server, LibraryId, default);
        Assert.Equal(2, handler.Queries.Count);
        Assert.NotNull(items);
        Assert.Equal(episodes + 2, items.Count);
        Assert.All(items.Skip(2), row =>
        {
            Assert.Equal(series, row.Dto.SeriesId);
            var source = Assert.Single(row.Dto.MediaSources!);
            Assert.Equal("Director's Cut", source.Name);
            Assert.Equal(tracks.Length, source.MediaStreams!.Count);
            Assert.All(source.MediaStreams, track =>
            {
                Assert.Null(track.DeliveryUrl);
                Assert.DoesNotContain("private", track.Path ?? string.Empty);
            });
        });
    }

    [Theory]
    [InlineData(35_224, "Episode", 45)]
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
            // The old lean contract excluded MediaSources to save payload, but
            // MediaStreams alone loses file-only cuts. Fetch both per page, not per item.
            Assert.Contains("MediaSources", fields);
            Assert.DoesNotContain("Path", fields);
            Assert.Contains("MediaStreams", fields);
            Assert.Contains("ParentId", fields);
            Assert.Contains("ProviderIds", fields);
            Assert.Equal(LibraryId, query["ParentId"]);
            Assert.Equal(UserId, query["UserId"]);
            Assert.Equal("false", query["EnableUserData"]);
            Assert.Equal("true", query["Recursive"]);
            Assert.Equal(new[] { "Movie", "Series", "Season", "Episode" }, query["IncludeItemTypes"].Split(','));
            return Page(count, Enumerable.Range(start, Math.Min(limit, count - start))
                .Select(i => LargeRow(i, count, type)).ToArray());
        });
        using var client = Client(handler);
        var result = await new JellyfinAccountCatalogProvider(client).GetItemsAsync(Server, LibraryId, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(count, result.Count);
        if (type == "Episode")
        {
            Assert.Equal(BaseItemKind.Series, result[0].Dto.Type);
            Assert.Equal(BaseItemKind.Season, result[1].Dto.Type);
            Assert.All(result.Skip(2), row => Assert.Equal(result[0].Dto.Id, row.Dto.SeriesId));
        }
        Assert.InRange(handler.Queries.Count, 1, maximumRequests);
        Assert.Equal((count + 999) / 1000, handler.Queries.Count);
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
    [InlineData("{\"Items\":[{\"Id\":\"b50ccabf68fc4ce9a0120aeab3b6a090\",\"Type\":\"Movie\"}],\"StartIndex\":7,\"TotalRecordCount\":2}")]
    [InlineData("{\"Items\":[{\"Id\":\"b50ccabf68fc4ce9a0120aeab3b6a090\",\"Type\":\"Movie\",\"Studios\":[null]}],\"TotalRecordCount\":2}")]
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
                .Select(i => LargeRow(i, 2500)).ToArray());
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
