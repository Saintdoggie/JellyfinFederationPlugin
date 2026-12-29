using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

/// <summary>
/// Covers <see cref="PlexApiClient"/> against hand-written synthetic Plex API
/// responses (never real captured data from any actual server - see
/// FederationPluginDetectionTests for the same handler-per-path pattern).
/// </summary>
public class PlexApiClientTests
{
    [Theory]
    [InlineData("repeat")]
    [InlineData("empty")]
    [InlineData("wrong-offset")]
    [InlineData("changed-count")]
    [InlineData("wrong-size")]
    [InlineData("ok")]
    public async Task ShortPlexPagesMustContinueAndCoverTheDeclaredTotal(string mode)
    {
        var handler = new ShortPages(mode);
        var client = BuildClient(handler);
        var read = client.GetSectionItemsAsync(new PlexSection("1", "Movies", "movie"), default);
        if (mode == "ok")
            Assert.Equal(new[] { "1", "2" }, (await read).Select(s => s.NativeId));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => read);
        Assert.Equal(2, handler.Pages);
    }

    private sealed class ShortPages(string mode) : HttpMessageHandler
    {
        internal int Pages;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath.StartsWith("/library/metadata/", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var start = Pages++;
            if (start > 1) throw new InvalidOperationException();
            Assert.Contains("X-Plex-Container-Start=" + start, request.RequestUri.Query);
            var scenario = start == 0 ? "ok" : mode;
            var page = new
            {
                totalSize = scenario == "changed-count" ? 3 : 2,
                offset = scenario == "wrong-offset" ? 0 : start,
                size = scenario == "empty" ? 0 : scenario == "wrong-size" ? 2 : 1,
                Metadata = scenario == "empty" ? Array.Empty<object>() :
                    new object[] { new { ratingKey = scenario == "repeat" ? "1" : (1 + start).ToString(), title = "Film", type = "movie" } }
            };
            var body = System.Text.Json.JsonSerializer.Serialize(new { MediaContainer = page });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    [Fact]
    public async Task PlaybackPreflightNeedsARealPartOnTheExactPlexItem()
    {
        const string detail = """
            {"MediaContainer":{"Metadata":[{"ratingKey":"7","Media":[{"id":"summary","container":"mp4"}]},
            {"ratingKey":"8","Media":[{"container":"mkv","Part":[{"key":"/library/parts/8/file.mkv"}]}]}]}}
            """;
        var client = BuildClient(new ScriptedPlexHandler(detail));
        Assert.Null(await client.GetPlayableSourceAsync("7", default));
        Assert.Null(await client.GetPlayableSourceAsync("9", default));
        Assert.Equal("mkv", (await client.GetPlayableSourceAsync("8", default))!.Container);
    }

    [Fact]
    public async Task MediaVersionWithoutAFile_CannotDescribeTheLaterPlayablePart()
    {
        const string body = """
            {"MediaContainer":{"Metadata":[{"ratingKey":"703","title":"Movie","type":"movie","Media":[
            {"container":"mp4","videoCodec":"h264"},
            {"container":"mkv","videoCodec":"hevc","Part":[{"key":"/library/parts/2/file.mkv","size":999}]}]}]}}
            """;
        var dto = Assert.Single(await BuildClient(new ScriptedSectionAndDetailHandler(body, body))
            .GetSectionItemsAsync(new PlexSection("1", "Movies", "movie"), CancellationToken.None)).Dto;
        Assert.Equal("mkv", dto.Container);
        Assert.Equal(999, Assert.Single(dto.MediaSources!).Size);
        Assert.Equal("hevc", Assert.Single(dto.MediaStreams!).Codec);
    }

    [Fact]
    public async Task DetailedPart_ControlsContainerSizeCodecsAndStreamIndicesTogether()
    {
        const string listing = """
            {"MediaContainer":{"Metadata":[{"ratingKey":"700","title":"Changed file","type":"movie",
            "Media":[{"container":"mp4","videoCodec":"h264","Part":[{"key":"/library/parts/old/file.mp4","size":123}]}]}]}}
            """;
        const string detail = """
            {"MediaContainer":{"Metadata":[{"ratingKey":"700","Media":[{"container":"mkv","bitrate":42000,"duration":90000,
            "Part":[{"key":"/library/parts/new/file.mkv","size":"9000000000","container":"mkv","Stream":[
            {"streamType":1,"index":0,"codec":"hevc","width":3840,"height":2160},
            {"streamType":3,"index":1,"codec":"srt","languageTag":"en"},
            {"streamType":2,"index":2,"codec":"ac3","channels":6}]}]}]}]}}
            """;
        var client = BuildClient(new ScriptedSectionAndDetailHandler(listing, detail));
        var dto = Assert.Single(await client.GetSectionItemsAsync(new PlexSection("1", "Movies", "movie"), CancellationToken.None)).Dto;
        Assert.Equal("mkv", dto.Container);
        var source = Assert.Single(dto.MediaSources!);
        Assert.Equal(9_000_000_000L, source.Size);
        Assert.Equal(42_000_000, source.Bitrate);
        Assert.Equal(90 * TimeSpan.TicksPerSecond, source.RunTimeTicks);
        Assert.Equal("hevc", Assert.Single(dto.MediaStreams!, s => s.Type == MediaBrowser.Model.Entities.MediaStreamType.Video).Codec);
        Assert.Equal(2, Assert.Single(dto.MediaStreams!, s => s.Type == MediaBrowser.Model.Entities.MediaStreamType.Audio).Index);
    }

    [Fact]
    public async Task ListingWithoutMedia_StillGetsDetailedFileInformation()
    {
        const string listing = """{"MediaContainer":{"Metadata":[{"ratingKey":"701","title":"Movie","type":"movie"}]}}""";
        const string detail = """{"MediaContainer":{"Metadata":[{"ratingKey":"701","Media":[{"container":"mp4","videoCodec":"h264","Part":[{"key":"/library/parts/1/file.mp4","size":456}]}]}]}}""";
        var dto = Assert.Single(await BuildClient(new ScriptedSectionAndDetailHandler(listing, detail))
            .GetSectionItemsAsync(new PlexSection("1", "Movies", "movie"), CancellationToken.None)).Dto;
        Assert.Equal("mp4", dto.Container);
        Assert.Equal(456, Assert.Single(dto.MediaSources!).Size);
        Assert.Equal("h264", Assert.Single(dto.MediaStreams!).Codec);
    }

    [Fact]
    public async Task EpisodeWithoutOwnThumb_TracksParentPosterChangesInCatalog()
    {
        const string listing = """{"MediaContainer":{"Metadata":[{"ratingKey":"702","title":"Episode","type":"episode","grandparentRatingKey":"70","parentIndex":1,"thumb":"","parentThumb":"/library/metadata/71/thumb/new"}]}}""";
        var dto = Assert.Single(await BuildClient(new ScriptedSectionHandler(listing))
            .GetSectionItemsAsync(new PlexSection("1", "Movies", "movie"), CancellationToken.None)).Dto;
        Assert.Equal("/library/metadata/71/thumb/new", dto.ImageTags![MediaBrowser.Model.Entities.ImageType.Primary]);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"MediaContainer\":{}}")]
    public async Task IncompleteSection_ThrowsInsteadOfReturningAnEmptyCatalog(string body)
    {
        var client = BuildClient(new ScriptedSectionAndDetailHandler(body, "{}"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetSectionItemsAsync(new PlexSection("1", "Movies", "movie"), CancellationToken.None));
    }

    [Fact]
    public async Task GenuineEmptyPlexSection_IsSuccessful()
    {
        var client = BuildClient(new ScriptedSectionAndDetailHandler("{\"MediaContainer\":{\"size\":0}}", "{}"));
        Assert.Empty(await client.GetSectionItemsAsync(new PlexSection("1", "Movies", "movie"), CancellationToken.None));
    }

    private sealed class ScriptedPlexHandler : HttpMessageHandler
    {
        private readonly string? _metadataBody;

        public ScriptedPlexHandler(string? metadataBody = null)
        {
            _metadataBody = metadataBody;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;

            if (path.StartsWith("/library/metadata/", StringComparison.Ordinal))
            {
                return _metadataBody == null
                    ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))
                    : Respond(_metadataBody);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static Task<HttpResponseMessage> Respond(string body) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        });
    }

    private static PlexApiClient BuildClient(HttpMessageHandler handler, string baseUrl = "https://plex.example:32400", string token = "test-token")
    {
        var httpClient = new HttpClient(handler);
        return new PlexApiClient(baseUrl, token, httpClient, NullLogger.Instance);
    }

    [Fact]
    public async Task GetImagePathsAsync_ReturnsThumbAndArt_WhenBothPresent()
    {
        const string body = "{\"MediaContainer\":{\"Metadata\":[{" +
            "\"ratingKey\":\"100\",\"thumb\":\"/library/metadata/100/thumb/111\",\"art\":\"/library/metadata/100/art/111\"" +
            "}]}}";
        var client = BuildClient(new ScriptedPlexHandler(body));

        var result = await client.GetImagePathsAsync("100", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("/library/metadata/100/thumb/111", result!.Value.Thumb);
        Assert.Equal("/library/metadata/100/art/111", result.Value.Art);
    }

    [Fact]
    public async Task GetImagePathsAsync_ReturnsNullArt_WhenSourceHasNoBackdrop()
    {
        // Some items (e.g. many TV episodes) have a thumb but no separate art/fanart.
        const string body = "{\"MediaContainer\":{\"Metadata\":[{" +
            "\"ratingKey\":\"200\",\"thumb\":\"/library/metadata/200/thumb/222\"" +
            "}]}}";
        var client = BuildClient(new ScriptedPlexHandler(body));

        var result = await client.GetImagePathsAsync("200", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("/library/metadata/200/thumb/222", result!.Value.Thumb);
        Assert.Null(result.Value.Art);
    }

    [Fact]
    public async Task GetImagePathsAsync_FallsBackToParentThumb_WhenItemHasNoOwnPoster()
    {
        const string body = "{\"MediaContainer\":{\"Metadata\":[{" +
            "\"ratingKey\":\"201\",\"parentThumb\":\"/library/metadata/80/thumb/8\",\"grandparentArt\":\"/library/metadata/70/art/7\"" +
            "}]}}";
        var client = BuildClient(new ScriptedPlexHandler(body));

        var result = await client.GetImagePathsAsync("201", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("/library/metadata/80/thumb/8", result!.Value.Thumb);
        Assert.Equal("/library/metadata/70/art/7", result.Value.Art);
    }

    [Fact]
    public async Task GetImagePathsAsync_ReturnsNull_WhenItemNotFound()
    {
        var client = BuildClient(new ScriptedPlexHandler(metadataBody: null));

        var result = await client.GetImagePathsAsync("missing", CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetPrimaryImageResponseAsync_FetchesPosterWithHeader_NotCredentialInUrl()
    {
        var handler = new PosterResponseHandler();
        var client = BuildClient(handler, token: "header-secret");

        using var response = await client.GetPrimaryImageResponseAsync("100", CancellationToken.None);

        Assert.NotNull(response);
        Assert.Equal(new byte[] { 1, 2, 3 }, await response!.Content.ReadAsByteArrayAsync());
        Assert.Equal("header-secret", handler.PosterToken);
        Assert.DoesNotContain("header-secret", handler.PosterUrl, StringComparison.Ordinal);
    }

    private sealed class PosterResponseHandler : HttpMessageHandler
    {
        public string PosterUrl { get; private set; } = string.Empty;

        public string? PosterToken { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/thumb/111", StringComparison.Ordinal))
            {
                PosterUrl = request.RequestUri!.ToString();
                PosterToken = request.Headers.TryGetValues("X-Plex-Token", out var values)
                    ? values.SingleOrDefault()
                    : null;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(new byte[] { 1, 2, 3 })
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"MediaContainer\":{\"Metadata\":[{\"ratingKey\":\"100\",\"thumb\":\"/library/metadata/100/thumb/111\"}]}}",
                    Encoding.UTF8,
                    "application/json")
            });
        }
    }

    [Fact]
    public void BuildStreamUrl_AppendsTokenWithQuestionMark_WhenPathHasNoExistingQuery()
    {
        var client = BuildClient(new ScriptedPlexHandler(), baseUrl: "https://plex.example:32400", token: "abc123");

        var url = client.BuildStreamUrl("/library/metadata/100/thumb/111");

        Assert.Equal("https://plex.example:32400/library/metadata/100/thumb/111?X-Plex-Token=abc123", url);
    }

    [Fact]
    public void BuildStreamUrl_EscapesToken()
    {
        var client = BuildClient(new ScriptedPlexHandler(), token: "a b&c");

        var url = client.BuildStreamUrl("/library/parts/1/1/file.mp4");

        Assert.Contains("X-Plex-Token=a%20b%26c", url, StringComparison.Ordinal);
    }

    private sealed class ScriptedSectionHandler : HttpMessageHandler
    {
        private readonly string _body;

        public ScriptedSectionHandler(string body)
        {
            _body = body;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = request.RequestUri?.Query ?? string.Empty;
            var body = query.Contains("type=1", StringComparison.Ordinal)
                ? _body
                : "{\"MediaContainer\":{\"Metadata\":[]}}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    /// <summary>
    /// Regression test: Plex reports one combined bitrate per Media entry (in
    /// kbps), which ApplyMediaDetails used to drop entirely - Jellyfin then had
    /// no idea what a Plex-sourced item's actual data rate was, which is what
    /// made its own client-side quality selector fall back to a low, generic
    /// default regardless of the source's real quality.
    /// </summary>
    [Fact]
    public async Task GetSectionItemsAsync_ConvertsPlexBitrateFromKbpsToVideoStreamBps()
    {
        const string body = "{\"MediaContainer\":{\"Metadata\":[{" +
            "\"ratingKey\":\"300\",\"title\":\"Some Movie\",\"type\":\"movie\"," +
            "\"Media\":[{\"container\":\"mp4\",\"bitrate\":2043,\"videoCodec\":\"h264\",\"width\":1920,\"height\":1080," +
            "\"audioCodec\":\"aac\",\"audioChannels\":2,\"Part\":[{\"key\":\"/library/parts/1/1/file.mp4\"}]}]" +
            "}]}}";
        var client = BuildClient(new ScriptedSectionHandler(body));

        var items = await client.GetSectionItemsAsync(new PlexSection("1", "Movies", "movie"), CancellationToken.None);

        var item = Assert.Single(items);
        var videoStream = Assert.Single(item.Dto.MediaStreams!, s => s.Type == MediaBrowser.Model.Entities.MediaStreamType.Video);
        Assert.Equal(2043 * 1000, videoStream.BitRate);
    }

    [Fact]
    public async Task GetSectionItemsAsync_CopiesCustomPosterMetadataGenresAndCast_FromPlex()
    {
        const string body = "{\"MediaContainer\":{\"Metadata\":[{" +
            "\"ratingKey\":\"500\",\"title\":\"Custom Cut\",\"originalTitle\":\"The Custom Cut\",\"type\":\"movie\"," +
            "\"summary\":\"Friend's plot.\",\"studio\":\"House Studio\",\"contentRating\":\"R\"," +
            "\"originallyAvailableAt\":\"1999-12-31\",\"thumb\":\"/library/metadata/500/thumb/custom\"," +
            "\"Genre\":[{\"tag\":\"Action\"},{\"tag\":\"Noir\"}]," +
            "\"Role\":[{\"tag\":\"Jane Doe\",\"role\":\"Lead\"}]," +
            "\"Director\":[{\"tag\":\"A Director\"}]," +
            "\"Media\":[{\"container\":\"mkv\",\"bitrate\":1000,\"videoCodec\":\"h264\",\"width\":1280,\"height\":720," +
            "\"audioCodec\":\"aac\",\"audioChannels\":2,\"Part\":[{\"key\":\"/library/parts/5/5/file.mkv\"}]}]" +
            "}]}}";
        var client = BuildClient(new ScriptedSectionHandler(body));

        var items = await client.GetSectionItemsAsync(new PlexSection("1", "Movies", "movie"), CancellationToken.None);

        var dto = Assert.Single(items).Dto;
        Assert.Equal("Custom Cut", dto.Name);
        Assert.Equal("The Custom Cut", dto.OriginalTitle);
        Assert.Equal("Friend's plot.", dto.Overview);
        Assert.Equal("House Studio", Assert.Single(dto.Studios!).Name);
        Assert.Equal(new[] { "Action", "Noir" }, dto.Genres);
        Assert.Contains(dto.People!, p => p.Name == "Jane Doe" && p.Role == "Lead" && p.Type == Jellyfin.Data.Enums.PersonKind.Actor);
        Assert.Contains(dto.People!, p => p.Name == "A Director" && p.Type == Jellyfin.Data.Enums.PersonKind.Director);
        Assert.Equal(1999, dto.PremiereDate!.Value.Year);
        Assert.Equal(
            "/library/metadata/500/thumb/custom",
            dto.ImageTags![MediaBrowser.Model.Entities.ImageType.Primary]);
    }

    private sealed class ScriptedSectionAndDetailHandler : HttpMessageHandler
    {
        private readonly string _sectionBody;
        private readonly string _detailBody;

        public ScriptedSectionAndDetailHandler(string sectionBody, string detailBody)
        {
            _sectionBody = sectionBody;
            _detailBody = detailBody;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            var query = request.RequestUri?.Query ?? string.Empty;

            string body;
            if (path.StartsWith("/library/metadata/", StringComparison.Ordinal))
            {
                body = _detailBody;
            }
            else if (query.Contains("type=1", StringComparison.Ordinal))
            {
                body = _sectionBody;
            }
            else
            {
                body = "{\"MediaContainer\":{\"Metadata\":[]}}";
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    /// <summary>
    /// Regression test: the bulk section-listing endpoint (used to sync every
    /// item) never reports color/HDR/Dolby Vision data at all - only the
    /// per-item detail endpoint's Part.Stream array does, confirmed against a
    /// real 4K Dolby Vision/HDR10 remux that the listing endpoint reported no
    /// differently from an ordinary SDR file. ApplyMediaDetailsAsync fetches
    /// that detail endpoint and uses its real per-stream breakdown - both for
    /// HDR classification and for listing every audio track, not just one.
    /// </summary>
    [Fact]
    public async Task GetSectionItemsAsync_CapturesHdrDolbyVisionAndAllAudioTracks_FromDetailEndpoint()
    {
        const string sectionBody = "{\"MediaContainer\":{\"Metadata\":[{" +
            "\"ratingKey\":\"400\",\"title\":\"Some Remux\",\"type\":\"movie\"," +
            "\"Media\":[{\"container\":\"mkv\",\"bitrate\":50000,\"videoCodec\":\"hevc\",\"width\":3840,\"height\":2160," +
            "\"audioCodec\":\"truehd\",\"audioChannels\":8,\"Part\":[{\"key\":\"/library/parts/9/9/file.mkv\"}]}]" +
            "}]}}";

        const string detailBody = "{\"MediaContainer\":{\"Metadata\":[{" +
            "\"ratingKey\":\"400\",\"title\":\"Some Remux\",\"type\":\"movie\"," +
            "\"Media\":[{\"Part\":[{\"key\":\"/library/parts/9/9/file.mkv\",\"Stream\":[" +
            "{\"streamType\":1,\"codec\":\"hevc\",\"width\":3840,\"height\":2160,\"bitrate\":49000,\"bitDepth\":10," +
            "\"colorPrimaries\":\"bt2020\",\"colorSpace\":\"bt2020nc\",\"colorTrc\":\"smpte2084\",\"colorRange\":\"tv\"," +
            "\"DOVIPresent\":true,\"DOVIProfile\":8,\"DOVIBLCompatID\":1,\"DOVIBLPresent\":true,\"DOVIRPUPresent\":true,\"DOVIELPresent\":false}," +
            "{\"streamType\":2,\"codec\":\"truehd\",\"channels\":8,\"bitrate\":5000,\"languageTag\":\"ja\",\"audioChannelLayout\":\"7.1\"}," +
            "{\"streamType\":2,\"codec\":\"ac3\",\"channels\":6,\"bitrate\":448,\"languageTag\":\"en\",\"audioChannelLayout\":\"5.1\",\"selected\":true}" +
            "]}]}]" +
            "}]}}";

        var client = BuildClient(new ScriptedSectionAndDetailHandler(sectionBody, detailBody));

        var items = await client.GetSectionItemsAsync(new PlexSection("1", "Movies", "movie"), CancellationToken.None);

        var item = Assert.Single(items);
        var streams = item.Dto.MediaStreams!;

        var video = Assert.Single(streams, s => s.Type == MediaBrowser.Model.Entities.MediaStreamType.Video);
        Assert.Equal("smpte2084", video.ColorTransfer);
        Assert.Equal(8, video.DvProfile);
        Assert.Equal(Jellyfin.Data.Enums.VideoRangeType.DOVIWithHDR10, video.VideoRangeType);
        Assert.Equal(Jellyfin.Data.Enums.VideoRange.HDR, video.VideoRange);

        var audioStreams = streams.Where(s => s.Type == MediaBrowser.Model.Entities.MediaStreamType.Audio).ToList();
        Assert.Equal(2, audioStreams.Count);
        Assert.Contains(audioStreams, s => s.Codec == "truehd" && s.Channels == 8);
        var acStream = Assert.Single(audioStreams, s => s.Codec == "ac3");
        Assert.True(acStream.IsDefault);
    }

    [Theory]
    [InlineData("/library/metadata/1/thumb/2", true)]
    [InlineData("/", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("library/metadata/1", false)]
    [InlineData("@other.example.com/x", false)]
    [InlineData(".other.example.com/x", false)]
    [InlineData("//other.example.com/x", false)]
    [InlineData("/\\other.example.com/x", false)]
    public void PlexRelativePath_OnlyAcceptsAPathOnThePlexServerItself(string? path, bool expected)
    {
        // The Plex token is sent with the request, so a path that could change the host must be refused.
        Assert.Equal(expected, PlexApiClient.IsPlexRelativePath(path));
    }
}
