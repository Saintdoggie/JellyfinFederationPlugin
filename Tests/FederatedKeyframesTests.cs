using System;
using System.Linq;
using System.Text.Json;
using Jellyfin.MediaEncoding.Keyframes;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public class FederatedKeyframesTests
{
    private const long Second = TimeSpan.TicksPerSecond;
    private static readonly KeyframeData Cues = new(30 * Second, [0, 10 * Second, 20 * Second]);

    [Theory]
    [InlineData("empty")]
    [InlineData("unsorted")]
    [InlineData("negative")]
    [InlineData("duplicate")]
    [InlineData("past end")]
    [InlineData("different cut")]
    [InlineData("oversized")]
    [InlineData("truncated")]
    public void IgnoresUnusableCues(string problem)
    {
        long[] ticks = problem switch
        {
            "empty" => [],
            "unsorted" => [0, 10 * Second, Second],
            "negative" => [-1, Second],
            "duplicate" => [0, Second, Second],
            "past end" => [0, 31 * Second],
            "oversized" => Enumerable.Range(0, 8193).Select(i => (long)i).ToArray(),
            "truncated" => [4 * Second, 5 * Second],
            _ => [0, Second]
        };
        Assert.False(FederatedKeyframes.Valid(new KeyframeData(30 * Second, ticks), (problem == "different cut" ? 34 : 30) * Second));
    }

    [Fact]
    public void OnlyTheRequestedMatroskaFileCanSupplyTheTimeline()
    {
        var id = Guid.NewGuid();
        var file = new MediaSourceInfo { Id = id.ToString("N"), Container = "matroska,webm", RunTimeTicks = 30 * Second };
        var json = JsonSerializer.SerializeToElement(Cues);
        Assert.Equal(Cues.KeyframeTicks, FederatedKeyframes.Parse(json, file, id)!.KeyframeTicks);
        Assert.Null(FederatedKeyframes.Parse(json, file, Guid.NewGuid()));
        Assert.Null(FederatedKeyframes.Parse(default, file, id));
        Assert.Null(FederatedKeyframes.Parse(JsonSerializer.SerializeToElement(new { TotalDuration = 30 * Second, KeyframeTicks = new[] { "0", "1" } }), file, id));
        file.Container = "mp4";
        Assert.Null(FederatedKeyframes.Parse(json, file, id));
    }

    [Fact]
    public void VariantIsBoundToOneRequestAndTheExactSourceAndPath()
    {
        var context = new DefaultHttpContext();
        var id = Guid.NewGuid();
        context.Request.Path = $"/Videos/{id:N}/main.m3u8";
        Assert.True(FederatedKeyframes.IsVariant(context, id));
        Assert.False(FederatedKeyframes.IsVariant(context, Guid.NewGuid()));
        var source = new MediaSourceInfo { Id = id.ToString("N"), Path = "http://localhost/Plugins/Federation/Stream?sig=fixture" };
        var url = source.Path;
        FederatedKeyframes.Select(context, source, Cues);
        Assert.Equal(url, new Uri(source.Path).GetLeftPart(UriPartial.Query));
        Assert.Same(Cues, FederatedKeyframes.Find(context, id, source.Path));
        Assert.Null(FederatedKeyframes.Find(new DefaultHttpContext(), id, source.Path));
        Assert.Null(FederatedKeyframes.Find(context, Guid.NewGuid(), source.Path));
        Assert.Null(FederatedKeyframes.Find(context, id, url));
        context.Request.Path = $"/Videos/{id:N}/master.m3u8";
        Assert.False(FederatedKeyframes.IsVariant(context, id));
    }
}
