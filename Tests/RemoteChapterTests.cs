using System;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class RemoteChapterTests
{
    private const string Original = "e3ff8fdd87324d36a19ae8598fa3bbec";

    private static BaseItemDto Read(string chapters, int copies = 1, long runtime = 100, string? evidence = Original)
    {
        var sourceId = evidence == null ? string.Empty : $"\"ChapterSourceId\":\"{evidence}\",";
        using var doc = JsonDocument.Parse("{" + sourceId + "\"Chapters\":" + chapters + "}");
        var item = new BaseItemDto
        {
            Id = Guid.Parse(Original),
            Type = BaseItemKind.Episode,
            RunTimeTicks = 100,
            MediaSources = [.. Enumerable.Range(0, copies).Select(_ => new MediaSourceInfo { RunTimeTicks = runtime })]
        };
        RemoteServerClient.ReadChapters(doc.RootElement, item);
        return item;
    }

    [Fact]
    public void OnlyNamesAndOffsetsSurvive()
    {
        var item = Read("""[{"StartPositionTicks":0,"Name":"Opening","ImagePath":"private.jpg"},{"StartPositionTicks":99}]""");
        Assert.Equal(2, item.Chapters!.Count);
        Assert.Equal(Original, Assert.Single(item.MediaSources!).Id);
        Assert.Equal("Opening", item.Chapters[0].Name);
        Assert.Null(item.Chapters[0].ImagePath);
        Assert.Equal(99L, item.Chapters[1].StartPositionTicks);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[{}]")]
    [InlineData("""[{"StartPositionTicks":-1}]""")]
    [InlineData("""[{"StartPositionTicks":100}]""")]
    [InlineData("""[{"StartPositionTicks":"12"}]""")]
    [InlineData("""[{"StartPositionTicks":3},{"StartPositionTicks":3}]""")]
    [InlineData("""[{"StartPositionTicks":5},{"StartPositionTicks":3}]""")]
    public void MalformedTimelinesAreDropped(string chapters)
        => Assert.True(Read(chapters).Chapters is not { Count: > 0 });

    [Theory]
    [InlineData(0, 100)]
    [InlineData(2, 100)]
    [InlineData(1, 99)]
    public void AmbiguousOriginalHasNoChapters(int copies, int runtime)
        => Assert.True(Read("""[{"StartPositionTicks":0}]""", copies, runtime).Chapters is not { Count: > 0 });

    [Theory]
    [InlineData(null)]
    [InlineData("opaque-selector")]
    [InlineData("f3ff8fdd87324d36a19ae8598fa3bbec")]
    public void MissingOrConflictingOwnerEvidenceIsNotACutMatch(string? evidence)
    {
        var item = Read("""[{"StartPositionTicks":0}]""", evidence: evidence);
        Assert.True(item.Chapters is not { Count: > 0 });
        Assert.True(string.IsNullOrEmpty(item.MediaSources![0].Id));
    }

    [Fact]
    public void PeerNamesAreSanitizedIndependentlyAndTimelinesAreBounded()
    {
        var item = Read("""[{"StartPositionTicks":0,"Name":"https://friend.invalid/a?key=unsafe","ImagePath":"private.jpg"}]""");
        var clean = Assert.Single(item.Chapters!);
        Assert.Null(clean.Name);
        Assert.Null(clean.ImagePath);
        var oversized = JsonSerializer.Serialize(Enumerable.Range(0, FederationChapters.MaxPerItem + 1)
            .Select(i => new { StartPositionTicks = i }));
        Assert.True(Read(oversized).Chapters is not { Count: > 0 });
    }
}
