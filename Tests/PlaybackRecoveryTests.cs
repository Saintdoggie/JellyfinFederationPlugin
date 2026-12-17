using System;
using System.Collections.Generic;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class PlaybackRecoveryTests
{
    [Theory]
    [InlineData("Another title")]
    [InlineData("Movie (Director's Cut)")]
    [InlineData("Movie - alternate ending")]
    [InlineData("Movie WORKPRINT")]
    [InlineData("Movie [Special Edition]")]
    [InlineData("Movie (Theatrical)")]
    [InlineData("Movie Extended")]
    [InlineData(null)]
    public void StandbyCannotAssumeSameRuntimeMeansSameCut(string? title)
    {
        var first = new FederatedSource { TimelineName = "Movie", RunTimeTicks = 7200L * TimeSpan.TicksPerSecond };
        var second = new FederatedSource { TimelineName = title, RunTimeTicks = first.RunTimeTicks };
        Assert.False(HandoffStandby.SameCut(first, second));
    }

    internal static BaseItemDto Movie(Guid id, string? provider = "tt0123456", int audio = 1, int height = 2160)
        => new()
        {
            Id = id, Name = "Movie", RunTimeTicks = 7200L * TimeSpan.TicksPerSecond,
            ProviderIds = provider == null ? null : new Dictionary<string, string> { ["Imdb"] = provider },
            MediaSources = new[] { new MediaSourceInfo { Id = id.ToString("N"), Bitrate = height * 12000 } },
            MediaStreams = new[]
            {
                new MediaStream { Type = MediaStreamType.Video, Height = height },
                new MediaStream { Type = MediaStreamType.Audio, Language = "eng", Index = audio, IsDefault = true },
                new MediaStream { Type = MediaStreamType.Subtitle, Language = "spa", Index = audio + 1, IsForced = true }
            }
        };

    [Fact]
    public void AutomaticHandoffRejectsNamedPicksAndConflictingOrMissingSourceEvidence()
    {
        var item = Guid.NewGuid();
        var entry = new FederatedCacheEntry { ItemType = "Movie" };
        var a = Movie(Guid.NewGuid()); var b = Movie(Guid.NewGuid());
        entry.AddSource("a", a.Id, 0); entry.AddSource("b", b.Id, 1);
        bool MaySwitch(string? selector)
        {
            entry.UpdateFromRemote(a, "a", a.Id, 0); entry.UpdateFromRemote(b, "b", b.Id, 1);
            var sources = entry.GetSourcesSnapshot();
            return HandoffStandby.MaySwitch(item, selector, sources[0], sources[1]);
        }

        Assert.True(MaySwitch(null));
        Assert.True(MaySwitch(item.ToString("N")));
        Assert.False(MaySwitch(Guid.NewGuid().ToString("N")));
        a.ProviderIds!["Tvdb"] = "11"; b.ProviderIds!["Tvdb"] = "12";
        Assert.False(MaySwitch(null));
        b.ProviderIds = null;
        Assert.False(MaySwitch(null));
        b = Movie(b.Id); b.RunTimeTicks = null;
        Assert.False(MaySwitch(null));
        b = Movie(b.Id); entry.ItemType = "Episode";
        Assert.False(MaySwitch(null));
        a.ParentIndexNumber = b.ParentIndexNumber = 1; a.IndexNumber = 1; b.IndexNumber = 2;
        Assert.False(MaySwitch(null));
        b.IndexNumber = 1;
        Assert.True(MaySwitch(null));
        b.MediaSources = new[] { new MediaSourceInfo(), new MediaSourceInfo() };
        Assert.False(MaySwitch(null));
    }

    [Fact]
    public async System.Threading.Tasks.Task BridgeLoadsForNormalWebWithoutOptingIntoAdaptive()
    {
        var html = FederationClientScriptHtml.Inject("<html><head><script defer src='main.js'></script></head><body></body></html>", false);
        Assert.True(html.IndexOf(FederationClientScriptHtml.Deferred, StringComparison.Ordinal) < html.IndexOf("main.js", StringComparison.Ordinal));
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Path = "/web/config.json";
        using var body = new System.IO.MemoryStream();
        context.Response.Body = body;
        var middleware = new Middleware.AdaptiveWebConfigMiddleware(async c =>
            await c.Response.Body.WriteAsync(System.Text.Encoding.UTF8.GetBytes("{\"plugins\":[\"other\"]}")));
        await middleware.InvokeAsync(context);
        var config = System.Text.Encoding.UTF8.GetString(body.ToArray());
        Assert.Contains("other", config);
        Assert.Contains("FederationRecoveryBridge", config);
        Assert.DoesNotContain("FederationAdaptivePlayer", config);
    }

    [Fact]
    public async System.Threading.Tasks.Task BridgeAlsoRegistersWhenConfigContainsNoPluginsArray()
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Path = "/web/config.json";
        using var body = new System.IO.MemoryStream();
        context.Response.Body = body;
        var middleware = new Middleware.AdaptiveWebConfigMiddleware(async c =>
            await c.Response.Body.WriteAsync(System.Text.Encoding.UTF8.GetBytes("{}")));
        await middleware.InvokeAsync(context);
        Assert.Contains("FederationRecoveryBridge", System.Text.Encoding.UTF8.GetString(body.ToArray()));
    }

    [Fact]
    public void RecoveryRejectsConflictingFileDuration()
    {
        var dto = Movie(Guid.NewGuid());
        dto.MediaSources![0].RunTimeTicks = dto.RunTimeTicks + TimeSpan.FromMinutes(5).Ticks;
        Assert.Null(PlaybackRecoveryIdentity.From(dto, "Movie"));
    }

    [Fact]
    public void StandbyRejectsMismatchedUnlabelledAudio()
    {
        var original = new FederatedSource { MediaStreams = Movie(Guid.NewGuid()).MediaStreams };
        var copy = new FederatedSource { MediaStreams = Movie(Guid.NewGuid()).MediaStreams };
        original.MediaStreams![1].Language = null;
        copy.MediaStreams![1].Language = "fra";
        Assert.False(HandoffStandby.MapAudio(original, copy, 1).Ok);
    }

    [Fact]
    public void PreparedPlayerOwnsItsFailoverAndStandbyDoesNotRemapCommentary()
    {
        Assert.False(HandoffStandby.AllowsAnotherCopy(RemoteMediaPath.ParseQuery("?federationPrepared=1")));
        var original = new FederatedSource { MediaStreams = Movie(Guid.NewGuid()).MediaStreams };
        var second = new FederatedSource { MediaStreams = Movie(Guid.NewGuid()).MediaStreams };
        second.MediaStreams![1].Title = "Commentary";
        Assert.False(HandoffStandby.MapAudio(original, second, 1).Ok);
    }
}
