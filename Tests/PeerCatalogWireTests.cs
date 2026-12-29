using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

/// <summary>
/// Compact, gzipped Peer/Items pages must parse to exactly what the full,
/// uncompressed page did - the receiver only reads a fixed set of fields.
/// </summary>
public sealed class PeerCatalogWireTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Nested4KTracksOnlyPromotedForOneFile(bool single)
    {
        var item = JsonNode.Parse("""{"MediaStreams":[],"MediaSources":[{"MediaStreams":[{"Type":"Video","Width":3840,"Height":1608,"Path":"private","DeliveryUrl":"private"}]}]}""")!.AsObject();
        if (!single) item["MediaSources"]!.AsArray().Add(new JsonObject());
        PeerCatalogWire.CompactItem(item);
        Assert.DoesNotContain("private", item.ToJsonString());
        if (single) Assert.Equal(3840, item["MediaStreams"]![0]!["Width"]!.GetValue<int>());
        else Assert.Empty(item["MediaStreams"]!.AsArray());
    }

    private const string ItemId = "a6f6a6b1c0de4f6f9a1b2c3d4e5f6a7b";

    // Shaped like Jellyfin 12's /Users/{id}/Items output for a sync request.
    private const string FullItem = """
        {
          "Name": "The Matrix", "OriginalTitle": "The Matrix", "ServerId": "f1e2", "Id": "a6f6a6b1c0de4f6f9a1b2c3d4e5f6a7b",
          "Etag": "9c1d", "DateCreated": "2026-10-16T00:00:00.0000000Z", "CanDelete": true, "CanDownload": true,
          "Container": "mkv", "SortName": "matrix", "PremiereDate": "1999-03-30T00:00:00.0000000Z",
          "ExternalUrls": [ { "Name": "IMDb", "Url": "https://www.imdb.com/title/tt0133093" } ],
          "Path": "/srv/media/movies/The Matrix (1999).mkv", "EnableMediaSourceDisplay": true,
          "OfficialRating": "R", "Overview": "A hacker learns the truth.", "Taglines": [ "Free your mind." ],
          "Genres": [ "Action", "Science Fiction" ], "CommunityRating": 8.2, "RunTimeTicks": 81840000000,
          "ProductionYear": 1999, "ProviderIds": { "Tmdb": "603", "Imdb": "tt0133093" },
          "IsHD": false, "IsFolder": false, "ParentId": "0c1d", "Type": "Movie",
          "People": [
            { "Name": "Keanu Reeves", "Id": "11aa", "Role": "Neo", "Type": "Actor", "PrimaryImageTag": "ab12",
              "ImageBlurHashes": { "Primary": { "ab12": "dGF1bG9yZW1pcHN1bWRvbG9yc2l0YW1ldA" } } },
            { "Name": "Lana Wachowski", "Id": "22bb", "Type": "Director" }
          ],
          "Studios": [ { "Name": "Warner Bros. Pictures", "Id": "33cc" } ],
          "GenreItems": [ { "Name": "Action", "Id": "44dd" } ], "LocalTrailerCount": 0,
          "UserData": { "PlaybackPositionTicks": 0, "PlayCount": 3, "IsFavorite": true, "Played": true, "Key": "603" },
          "Tags": [ "cyberpunk" ],
          "MediaSources": [ {
            "Protocol": "File", "Id": "a6f6", "Path": "/srv/media/movies/The Matrix (1999).mkv", "Type": "Default",
            "Container": "mkv", "Size": 1234567890, "Name": "The Matrix", "IsRemote": false, "RunTimeTicks": 81840000000,
            "SupportsTranscoding": true, "SupportsDirectStream": true, "SupportsDirectPlay": true, "Bitrate": 1200000,
            "MediaStreams": [ { "Codec": "h264", "Type": "Video", "Index": 0, "Width": 1920, "Height": 1080, "IsExternal": false } ],
            "MediaAttachments": [], "Formats": [], "RequiredHttpHeaders": {}, "DefaultAudioStreamIndex": 1
          } ],
          "MediaStreams": [
            { "Codec": "h264", "Language": null, "TimeBase": "1/1000", "VideoRange": "SDR", "DisplayTitle": "1080p H264 SDR",
              "IsInterlaced": false, "BitRate": 1000000, "Height": 1080, "Width": 1920, "Type": "Video", "Index": 0, "IsExternal": false },
            { "Codec": "aac", "Language": "eng", "DisplayTitle": "English - AAC - Stereo", "Channels": 2, "SampleRate": 48000,
              "Type": "Audio", "Index": 1, "IsDefault": true, "IsExternal": false },
            { "Codec": "subrip", "Language": "ger", "DisplayTitle": "German - SUBRIP - External", "Type": "Subtitle", "Index": 2,
              "IsExternal": true, "Path": "/srv/media/movies/The Matrix (1999).de.srt" }
          ],
          "ImageTags": { "Primary": "ff01" }, "BackdropImageTags": [ "ee02" ],
          "ImageBlurHashes": { "Primary": { "ff01": "dGF1bG9yZW1pcHN1bWRvbG9yc2l0YW1ldA" } },
          "LocationType": "FileSystem", "MediaType": "Video"
        }
        """;

    [Fact]
    public void IndexDetailsKeepStableOrderAndAllowDeletesButRejectUnexpectedRows()
    {
        var first = Guid.NewGuid();
        var cached = Guid.NewGuid();
        var deleted = Guid.NewGuid();
        var last = Guid.NewGuid();
        List<(Guid Id, JsonNode? Node, string? Hash)> Rows() =>
            [(first, null, null), (cached, null, "known"), (deleted, null, null), (last, null, null)];
        static JsonObject Row(Guid id) => new() { ["Id"] = id.ToString("N") };

        var rows = Rows();
        var response = new JsonArray(Row(last), Row(first));
        Assert.True(PeerCatalogWire.MatchDetails(rows, response, 3, index: true));
        Assert.Same(response[1], rows[0].Node);
        Assert.Equal("known", rows[1].Hash);
        Assert.Null(rows[2].Node);
        Assert.Same(response[0], rows[3].Node);

        foreach (var bad in new JsonNode?[] { null, new JsonObject(), new JsonArray(),
            new JsonObject { ["Id"] = 42 }, new JsonObject { ["Id"] = "bad" },
            Row(Guid.Empty), Row(first), Row(cached), Row(Guid.NewGuid()) })
            Assert.False(PeerCatalogWire.MatchDetails(Rows(), new JsonArray(Row(first), bad), 3, index: true));
    }

    [Fact]
    public async Task CompactGzippedPage_ParsesExactlyLikeTheFullPage()
    {
        var full = await ParseAsync(Page(FullItem), compress: false);

        var compactItem = JsonNode.Parse(FullItem)!.AsObject();
        PeerCatalogWire.CompactItem(compactItem);
        var handler = new PageHandler(Page(compactItem.ToJsonString()), compress: true);
        var compact = await ParseWithAsync(handler);

        Assert.Equal(Serialize(full), Serialize(compact));
        Assert.Contains("compact=true", handler.Query, StringComparison.Ordinal);
        Assert.True(handler.AcceptedGzip);
    }

    [Fact]
    public void CompactItem_DropsWhatTheReceiverNeverReads()
    {
        var item = JsonNode.Parse(FullItem)!.AsObject();
        var before = item.ToJsonString().Length;

        PeerCatalogWire.CompactItem(item);
        var json = item.ToJsonString();

        foreach (var gone in new[] { "UserData", "ImageBlurHashes", "ExternalUrls", "/srv/media", "PrimaryImageTag", "\"Path\"", "Taglines", "GenreItems" })
        {
            Assert.DoesNotContain(gone, json, StringComparison.Ordinal);
        }

        var source = Assert.Single(item["MediaSources"]!.AsArray())!.AsObject();
        Assert.Equal(new[] { "Bitrate", "Container", "RunTimeTicks", "Size" }, source.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal(3, item["MediaStreams"]!.AsArray().Count);
        Assert.True(json.Length < before * 6 / 10, $"compact {json.Length} vs full {before}");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("br", false)]
    [InlineData("gzip", true)]
    [InlineData("GZIP", true)]
    [InlineData("br, gzip;q=0.5", true)]
    [InlineData("gzip;q=0", false)]
    [InlineData("gzip; q=0.000", false)]
    [InlineData("deflate, gzip ;q=1", true)]
    public void AcceptsGzip_FollowsTheHeader(string? header, bool expected)
        => Assert.Equal(expected, PeerCatalogWire.AcceptsGzip(header));

    [Fact]
    public void Encode_LeavesSmallOrUnacceptedBodiesAlone()
    {
        var small = PeerCatalogWire.Encode("{\"Items\":[]}", "gzip");
        Assert.Null(small.ContentEncoding);
        Assert.Equal("{\"Items\":[]}", Encoding.UTF8.GetString(small.Body));

        var large = Page(FullItem);
        Assert.Null(PeerCatalogWire.Encode(large, null).ContentEncoding);
        var gz = PeerCatalogWire.Encode(large, "gzip");
        Assert.Equal("gzip", gz.ContentEncoding);
        Assert.True(gz.Body.Length < Encoding.UTF8.GetByteCount(large));
    }

    [Fact]
    public async Task BrotliPage_RoundTrips_AndUsesFewerBytesThanGzip()
    {
        var page = Page(FullItem);
        var brotli = PeerCatalogWire.Encode(page, "br, gzip");
        var gzip = PeerCatalogWire.Encode(page, "gzip");
        Assert.Equal("br", brotli.ContentEncoding);
        Assert.True(brotli.Body.Length < gzip.Body.Length, $"Brotli {brotli.Body.Length} vs gzip {gzip.Body.Length}");

        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(brotli.Body) };
        response.Content.Headers.ContentEncoding.Add("br");
        Assert.Equal(page, await PeerCatalogWire.ReadBodyAsync(response, CancellationToken.None));
    }

    [Fact]
    public async Task ReadBody_EnforcesTheExpandedSizeLimit()
    {
        var encoded = PeerCatalogWire.Encode(Page(FullItem), "br");
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(encoded.Body) };
        response.Content.Headers.ContentEncoding.Add("br");
        await Assert.ThrowsAsync<System.IO.InvalidDataException>(() => PeerCatalogWire.ReadBodyAsync(response, CancellationToken.None, maximumBytes: 100));
    }

    [Fact]
    public async Task ReadBody_RejectsAnEncodingItCannotUndo()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 1, 2, 3 }) };
        response.Content.Headers.ContentEncoding.Add("deflate");
        await Assert.ThrowsAsync<System.IO.InvalidDataException>(() => PeerCatalogWire.ReadBodyAsync(response, CancellationToken.None));
    }

    [Fact]
    public void ItemHash_IsStableAndChangesWithAnyReceivedField()
    {
        var a = JsonNode.Parse(FullItem)!.AsObject();
        var b = JsonNode.Parse(FullItem)!.AsObject();
        PeerCatalogWire.CompactItem(a);
        PeerCatalogWire.CompactItem(b);
        Assert.Equal(PeerCatalogWire.ItemHash(a), PeerCatalogWire.ItemHash(b));

        b["Overview"] = "A hacker learns the truth, again.";
        Assert.NotEqual(PeerCatalogWire.ItemHash(a), PeerCatalogWire.ItemHash(b));

        // Fields the receiver never gets do not count.
        var c = JsonNode.Parse(FullItem)!.AsObject();
        c["UserData"]!["PlayCount"] = 99;
        PeerCatalogWire.CompactItem(c);
        Assert.Equal(PeerCatalogWire.ItemHash(a), PeerCatalogWire.ItemHash(c));
    }

    [Fact]
    public void ParseIds_AcceptsUpToTheLimitOnly()
    {
        var ids = Enumerable.Range(0, PeerCatalogWire.MaxIdsPerRequest).Select(_ => Guid.NewGuid()).ToList();
        Assert.Equal(ids, PeerCatalogWire.ParseIds(string.Join(",", ids.Select(i => i.ToString("N")))));
        Assert.Null(PeerCatalogWire.ParseIds(string.Join(",", ids.Append(Guid.NewGuid()))));
        Assert.Null(PeerCatalogWire.ParseIds("not-a-guid"));
        Assert.Null(PeerCatalogWire.ParseIds(""));
        Assert.Single(PeerCatalogWire.ParseIds($"{ids[0]},{ids[0]:N}")!);
    }

    private static string Page(string item)
        => "{\"Items\":[" + item + "],\"TotalRecordCount\":1,\"HasMore\":false,\"NextCursor\":1}";

    private static Task<List<MediaBrowser.Model.Dto.BaseItemDto>?> ParseAsync(string body, bool compress)
        => ParseWithAsync(new PageHandler(body, compress));

    private static async Task<List<MediaBrowser.Model.Dto.BaseItemDto>?> ParseWithAsync(PageHandler handler)
    {
        var server = new RemoteServer { Id = "s", Name = "Friend", Url = "http://friend.local", ApiKey = "token", Enabled = true };
        var client = new RemoteServerClient(server, NullLogger.Instance, new HttpClient(handler) { BaseAddress = new Uri(server.Url) });
        var items = await client.GetItemsAsync(mediaType: "Movie", parentId: "lib", startIndex: 0, limit: 200);
        Assert.NotNull(items);
        Assert.Equal(Guid.Parse(ItemId), Assert.Single(items!).Id);
        return items;
    }

    private static string Serialize(object? value) => JsonSerializer.Serialize(value);

    private sealed class PageHandler : HttpMessageHandler
    {
        private readonly string _body;
        private readonly bool _compress;

        public PageHandler(string body, bool compress)
        {
            _body = body;
            _compress = compress;
        }

        public string Query { get; private set; } = string.Empty;

        public bool AcceptedGzip { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Query = request.RequestUri?.Query ?? string.Empty;
            AcceptedGzip = request.Headers.AcceptEncoding.Any(e => e.Value == "gzip");
            var (body, encoding) = _compress
                ? PeerCatalogWire.Encode(_body, string.Join(", ", request.Headers.AcceptEncoding))
                : (Encoding.UTF8.GetBytes(_body), null);
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            if (encoding != null)
            {
                content.Headers.ContentEncoding.Add(encoding);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    [Theory]
    [InlineData("DirectorsCut", "Director's Cut")]
    [InlineData("TheatricalCut", "Theatrical")]
    [InlineData("ExtendedEdition", "Extended")]
    [InlineData("AltEnding.B", "Alternate ending b")]
    [InlineData("ExtendedEdition.DirectorsCut.AltEnding.B.DirectorsCut", "Alternate ending b + Director's Cut + Extended")]
    public async Task FileEditionSurvivesCompactAndFullPages(string marker, string label)
    {
        async Task<MediaBrowser.Model.Dto.BaseItemDto> RoundTrip(string version)
        {
            var item = JsonNode.Parse(FullItem)!.AsObject();
            item["MediaSources"]![0]!["Name"] = $"/private/secret-file.{version}.1080p.mkv";
            var full = Assert.Single((await ParseAsync(Page(item.ToJsonString()), compress: false))!);
            PeerCatalogWire.CompactItem(item);
            var json = item.ToJsonString();
            Assert.DoesNotContain("private", json);
            Assert.DoesNotContain("secret-file", json);
            var compact = Assert.Single((await ParseAsync(Page(json), compress: true))!);
            Assert.Equal(Serialize(full), Serialize(compact));
            return compact;
        }

        var marked = await RoundTrip(marker);
        EditionMergeTests.AssertSeparateTimelines(marked, await RoundTrip("Remux"), await RoundTrip("Workprint.v2"));
        Assert.Equal(label, Assert.Single(marked.MediaSources!).Name);
        Assert.Equal(label, EditionIdentity.Label(label));
        Assert.Equal(label, EditionIdentity.Label(EditionIdentity.Key(label)));
    }

    [Fact]
    public async Task CompactEditionPreservesOnlyTheSafeCutNotTheSourceFilename()
    {
        var item = JsonNode.Parse(FullItem)!.AsObject();
        item["MediaSources"]![0]!["Name"] = "/private/Film.Directors.Cut.mkv";
        item["PrimaryImageAspectRatio"] = 0.65;
        item["IndexNumberEnd"] = 4;
        PeerCatalogWire.CompactItem(item);
        Assert.DoesNotContain("private", item.ToJsonString());
        var parsed = Assert.Single((await ParseAsync(Page(item.ToJsonString()), compress: true))!);
        Assert.Equal("Director's Cut", Assert.Single(parsed.MediaSources!).Name);
        Assert.Equal(0.65, parsed.PrimaryImageAspectRatio);
        Assert.Equal(4, parsed.IndexNumberEnd);
    }
}
