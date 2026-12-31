using System;
using System.Text.Json;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Dto;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public class NativeChapterTests
{
    private static BaseItemDto Original(Guid id, long second = 50) => new()
    {
        Id = id, Type = BaseItemKind.Movie, Name = "Sample", RunTimeTicks = 100,
        MediaSources = [new() { Id = id.ToString("N"), Size = 300, RunTimeTicks = 100 }],
        Chapters = [new() { Name = "Opening", StartPositionTicks = 0 }, new() { Name = "Act two", StartPositionTicks = second }]
    };

    private static FederatedCacheEntry Capture(long second = 50)
    {
        var source = new FederatedSource { ServerId = "friend", RemoteItemId = Guid.NewGuid() };
        var entry = new FederatedCacheEntry { Sources = [source] };
        entry.UpdateFromRemote(Original(source.RemoteItemId, second), "friend", source.RemoteItemId, 0);
        return entry;
    }

    [Fact]
    public void OriginalChaptersSurviveSerializationAndRefreshClearsStaleChapters()
    {
        var entry = JsonSerializer.Deserialize<FederatedCacheEntry>(JsonSerializer.Serialize(Capture()))!;
        var source = Assert.Single(entry.Sources);
        Assert.Equal(2, source.OriginalChapters!.Points.Length);
        var local = new BaseItemDto { RunTimeTicks = 100 };
        FederationMediaSourceNameFilter.ApplyChapters(local, entry, source);
        Assert.Equal("Opening", local.Chapters![0].Name);
        var dto = Original(source.RemoteItemId);
        dto.Chapters = null;
        entry.UpdateFromRemote(dto, "friend", source.RemoteItemId, 0);
        Assert.Null(source.OriginalChapters);
    }

    [Theory]
    [InlineData(100, 50, false, true)]
    [InlineData(100, 50, true, false)]
    [InlineData(101, 50, false, false)]
    [InlineData(100, 100, false, false)]
    [InlineData(100, 0, false, false)]
    public void OnlyExactSingleTimelineGetsNativeChapters(long duration, long second, bool merged, bool expected)
    {
        var entry = Capture(second);
        var source = entry.Sources[0];
        if (merged) entry.Sources.Add(new FederatedSource());
        var dto = new BaseItemDto { RunTimeTicks = duration };
        FederationMediaSourceNameFilter.ApplyChapters(dto, entry, source);
        Assert.Equal(expected ? 2 : 0, dto.Chapters?.Count ?? 0);
    }

    [Theory]
    [InlineData("size")]
    [InlineData("owner")]
    [InlineData("revision")]
    [InlineData("edition")]
    [InlineData("timeline")]
    [InlineData("stale")]
    [InlineData("multiple")]
    public void ChangedOrUncertainMetadataCannotTransferChapters(string reason)
    {
        var entry = Capture();
        var source = entry.Sources[0];
        var dto = new BaseItemDto { RunTimeTicks = 100 };
        switch (reason)
        {
            case "size": source.Size++; break;
            case "owner": source.ServerId = "other"; break;
            case "revision": source.LinkedRevision = "new"; break;
            case "edition": source.TimelineName = "Sample Extended Cut"; break;
            case "timeline": source.OriginalChapters = source.OriginalChapters! with { Duration = 99 }; break;
            case "stale": dto.MediaSources = [new() { Size = 301 }]; break;
            case "multiple": dto.MediaSourceCount = 2; break;
        }
        FederationMediaSourceNameFilter.ApplyChapters(dto, entry, source);
        Assert.Empty(dto.Chapters ?? []);
    }
}
