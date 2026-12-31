using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class ChapterPageTests
{
    private static JsonObject Original(Guid id) => new()
    {
        ["Type"] = "Episode", ["Id"] = id.ToString("N"), ["RunTimeTicks"] = 500,
        ["MediaSources"] = new JsonArray(new JsonObject { ["Id"] = id.ToString("N"), ["RunTimeTicks"] = 500, ["Size"] = 1024 })
    };

    [Fact]
    public void OnlySanitizedNamesAndValidSortedTimestampsSurviveCompaction()
    {
        var page = new FederationChapters();
        var id = Guid.NewGuid();
        var row = Original(id);
        page.Consider(id, row);
        PeerCatalogWire.CompactItem(row);
        page.Attach(id, [(500, "End"), (20, "https://example.com"), (0, "Opening"), (-1, "Invalid"), (20, "Repeat")]);
        var chapters = Assert.IsType<JsonArray>(row["Chapters"]);
        Assert.Equal(2, chapters.Count);
        Assert.Equal("Opening", chapters[0]!["Name"]!.ToString());
        Assert.Equal("Chapter 2", chapters[1]!["Name"]!.ToString());
        Assert.Equal(20L, chapters[1]!["StartPositionTicks"]!.GetValue<long>());
        Assert.Equal(id.ToString("N"), row["ChapterSourceId"]!.GetValue<string>());
    }

    [Fact]
    public async Task CompactPageRoundTripsThroughTheRealCacheAfterRestart()
    {
        var page = new FederationChapters();
        var id = Guid.NewGuid();
        var row = Original(id);
        page.Consider(id, row);
        PeerCatalogWire.CompactItem(row);
        page.Attach(id, [(0, "L’épisode – Début"), (20, "Part two — Again")]);
        using var doc = JsonDocument.Parse(row.ToJsonString());
        var item = new BaseItemDto
        {
            Id = id, Type = BaseItemKind.Episode, Name = "Sample", RunTimeTicks = 500,
            MediaSources = [new() { RunTimeTicks = 500, Size = 1024 }]
        };
        RemoteServerClient.ReadChapters(doc.RootElement, item);
        Assert.Equal(id.ToString("N"), Assert.Single(item.MediaSources!).Id);
        var folder = Directory.CreateTempSubdirectory("chapter-cache-");
        try
        {
            var path = Path.Combine(folder.FullName, "cache.json");
            var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
            cache.Initialize(path);
            var saved = cache.UpsertRaw("Shows", "friend", id, item, 0, "Episode");
            await cache.SaveAsync();
            var opened = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
            opened.Initialize(path);
            var entry = Assert.IsType<FederatedCacheEntry>(opened.GetEntryByKey(saved.Key));
            var dto = new BaseItemDto { RunTimeTicks = 500 };
            FederationMediaSourceNameFilter.ApplyChapters(dto, entry, Assert.Single(entry.Sources));
            Assert.Equal(new[] { "L’épisode – Début", "Part two — Again" }, dto.Chapters!.Select(c => c.Name));
            Assert.All(dto.Chapters!, c => Assert.Null(c.ImagePath));
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("ambiguous")]
    [InlineData("duration")]
    [InlineData("different")]
    [InlineData("wrong-item")]
    [InlineData("alternate-count")]
    [InlineData("linked")]
    [InlineData("filtered")]
    [InlineData("excess")]
    public void SuppressUncertainOrOversizedTimeline(string reason)
    {
        var page = new FederationChapters();
        var id = Guid.NewGuid();
        var row = Original(id);
        if (reason == "ambiguous") row["MediaSources"]!.AsArray().Add(new JsonObject());
        if (reason == "duration") row["RunTimeTicks"] = 501;
        if (reason == "different") row["MediaSources"]![0]!["Id"] = Guid.NewGuid().ToString("N");
        if (reason == "wrong-item") row["Id"] = Guid.NewGuid().ToString("N");
        if (reason == "alternate-count") row["MediaSourceCount"] = 2;
        if (reason == "linked") row["LinkedRevision"] = "changed";
        page.Consider(id, row);
        if (reason == "filtered") row["MediaSources"]!.AsArray().Clear();
        page.Attach(id, Enumerable.Range(0, reason == "excess" ? 129 : 1).Select(i => ((long)i, (string?)"Intro")));
        Assert.Null(row["Chapters"]);
        Assert.Null(row["ChapterSourceId"]);
    }
}
