using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using static Jellyfin.Plugin.Federation.Services.PlaybackContinuity;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class PlaybackContinuityTests
{
    private readonly Mock<ISessionManager> _sessions = new();
    private readonly RemoteTranscodeHandoffs _handoffs = new();
    private readonly Episode _first = new() { Id = Guid.NewGuid(), SeriesId = Guid.NewGuid(), ParentIndexNumber = 2, IndexNumber = 3 };
    private readonly Viewer _viewer = new(Guid.NewGuid(), "TV");
    private readonly Copy _copy = new("Host", "ExactSelector", "theatrical", 1000000000);
    private readonly PlaybackContinuity _memory;
    private readonly PlaybackProgressEventArgs _play;

    public PlaybackContinuityTests()
    {
        _memory = new PlaybackContinuity(_sessions.Object, _handoffs);
        _play = new PlaybackProgressEventArgs {
            PlaySessionId = "play", Item = _first, MediaSourceId = _first.Id.ToString("N"),
            Session = new SessionInfo(_sessions.Object, NullLogger.Instance) { UserId = _viewer.User, DeviceId = _viewer.Device,
                PlayState = new PlayerStateInfo { AudioStreamIndex = 2, SubtitleStreamIndex = 3 } }
        };
    }

    private Episode Next => new() { Id = Guid.NewGuid(), SeriesId = _first.SeriesId, ParentIndexNumber = 2, IndexNumber = 4 };

    private static HttpContext Context()
    {
        var ctx = new DefaultHttpContext();
        var profile = SoundHelpPlanTests.Browser();
        profile.SubtitleProfiles = [new SubtitleProfile { Format = "srt", Method = SubtitleDeliveryMethod.Embed }];
        FederationPlaybackProfileFilter.Set(ctx, profile);
        return ctx;
    }

    private static MediaSourceInfo File(Guid id, int audio) => new()
    {
        Id = id.ToString("N"), Container = "mp4", MediaStreams = new List<MediaStream>
        {
            new() { Index = 0, Type = MediaStreamType.Video, Codec = "h264" },
            new() { Index = audio, Type = MediaStreamType.Audio, Codec = "aac", Language = "eng" },
            new() { Index = audio + 1, Type = MediaStreamType.Subtitle, Codec = "srt", Language = "spa" }
        }
    };

    private async Task OfferFirst(bool automatic = false)
    {
        await _memory.StartAsync(default);
        var ctx = Context();
        var play = _memory.Begin(ctx, _viewer.User, _viewer.Device, _first, automatic)!;
        play.Copies.Add(_first.Id, _copy);
        Publish(ctx, new MediaBrowser.Model.MediaInfo.PlaybackInfoResponse { PlaySessionId = "play", MediaSources = [File(_first.Id, 2)] });
        _sessions.Raise(s => s.PlaybackStart += null, _play);
    }

    private void Advance()
    {
        _play.PlaybackPositionTicks = TimeSpan.FromSeconds(20).Ticks;
        _sessions.Raise(s => s.PlaybackProgress += null, _play);
    }

    [Theory]
    [InlineData("valid", true)]
    [InlineData("manual", false)]
    [InlineData("other session", false)]
    [InlineData("other device", false)]
    [InlineData("other source", false)]
    [InlineData("normal stop", false)]
    [InlineData("expired", false)]
    public async Task FailureHintRequiresExactActiveAutoSessionAndExpires(string scenario, bool retry)
    {
        var now = DateTime.UtcNow;
        _memory.Now = () => now;
        await OfferFirst(scenario != "manual");
        if (scenario == "expired") now += TimeSpan.FromMinutes(12);
        var report = new PlaybackStopInfo { ItemId = _first.Id,
            PlaySessionId = scenario == "other session" ? "different" : "play",
            MediaSourceId = (scenario == "other source" ? Guid.NewGuid() : _first.Id).ToString("N"),
            Failed = scenario != "normal stop" };
        _memory.FailedStop(scenario == "other device" ? _viewer with { Device = "phone" } : _viewer, report);
        Assert.Equal(retry ? _copy : null, _memory.RecentFailure(_viewer, _first.Id));
        Assert.Null(_memory.RecentFailure(_viewer with { User = Guid.NewGuid() }, _first.Id));
        Assert.Null(_memory.RecentFailure(_viewer, Next.Id));
        now += TimeSpan.FromSeconds(91);
        Assert.Null(_memory.RecentFailure(_viewer, _first.Id));
        await _memory.StopAsync(default);
    }

    [Fact]
    public async Task OnlyConfirmedProgressOnThisDeviceCanBreakATieForAnAdjacentEpisode()
    {
        var now = DateTime.UtcNow;
        _memory.Now = () => now;
        await OfferFirst();
        Assert.Null(_memory.Find(_viewer, Next, false));
        _play.IsAutomated = true;
        Advance();
        Assert.Null(_memory.Find(_viewer, Next, false));
        _play.IsAutomated = false;
        Advance();
        Assert.Equal(_copy, _memory.Find(_viewer, Next, false)?.Copy);
        Assert.Null(_memory.Find(_viewer with { Device = "Phone" }, Next, false));
        Assert.Null(_memory.Find(_viewer with { User = Guid.NewGuid() }, Next, false));
        var other = Next;
        other.IndexNumber = 5;
        Assert.Null(_memory.Find(_viewer, other, false));
        other = Next;
        other.ParentIndexNumber = 3;
        Assert.Null(_memory.Find(_viewer, other, false));
        Assert.Null(_memory.Begin(Context(), _viewer.User, _viewer.Device, Next, false)!.Preference);
        now += TimeSpan.FromDays(2);
        Assert.Null(_memory.Find(_viewer, Next, false));
        await _memory.StopAsync(default);
    }

    [Fact]
    public async Task ResumeRequiresTheOriginalEditionDurationAndExactlyTheOfferedSelector()
    {
        await OfferFirst();
        Advance();
        var ctx = Context();
        Assert.Null(_memory.Begin(ctx, _viewer.User, _viewer.Device, _first, true)!.Preference);
        MarkResume(ctx, new { StartTimeTicks = 100L });
        var resumed = _memory.Begin(ctx, _viewer.User, _viewer.Device, _first, true)!;
        Assert.True(resumed.Matches(_copy));
        Assert.False(resumed.Matches(_copy with { Duration = null }));
        Assert.False(resumed.Matches(_copy with { Duration = 3 }));
        Assert.False(resumed.Matches(_copy with { Cut = "extended" }));
        Assert.False(resumed.Matches(_copy with { Version = "other" }));
        Assert.False(resumed.Matches(_copy with { Server = "other" }));
        ctx = Context();
        ctx.Request.QueryString = new QueryString("?StartTimeTicks=2000");
        Assert.True(_memory.Begin(ctx, _viewer.User, _viewer.Device, _first, true)!.Matches(_copy));
        await _memory.StopAsync(default);
    }

    [Fact]
    public async Task AChangedHandoffAndLateProgressCannotBecomePreferences()
    {
        await OfferFirst();
        _handoffs.Record("play", "Elsewhere");
        Advance();
        Assert.Null(_memory.Find(_viewer, _first, true));
        _sessions.Raise(s => s.PlaybackStopped += null, new PlaybackStopEventArgs { Session = _play.Session, PlaySessionId = "play" });
        _handoffs.Record("play", "Host");
        Advance();
        Assert.Null(_memory.Find(_viewer, _first, true));
        await _memory.StopAsync(default);
    }

    [Fact]
    public async Task TracksMatchByLanguageAndFormatAcrossEpisodesAndRespectUserSettings()
    {
        await OfferFirst();
        Advance();
        var ctx = Context();
        var episode = Next;
        var play = _memory.Begin(ctx, _viewer.User, _viewer.Device, episode, true)!;
        play.Copies.Add(episode.Id, _copy with { Version = "next" });
        var user = new User("viewer", "auth", "reset") { Id = _viewer.User, RememberAudioSelections = true,
            RememberSubtitleSelections = true, SubtitleMode = SubtitlePlaybackMode.Default };
        var source = File(episode.Id, 7);
        ApplyTracks(ctx, user, episode.Id, [source]);
        Assert.Equal(7, source.DefaultAudioStreamIndex);
        Assert.Equal(8, source.DefaultSubtitleStreamIndex);
        source = File(episode.Id, 7);
        user.RememberAudioSelections = false;
        user.SubtitleMode = SubtitlePlaybackMode.None;
        ApplyTracks(ctx, user, episode.Id, [source]);
        Assert.Null(source.DefaultAudioStreamIndex);
        Assert.Null(source.DefaultSubtitleStreamIndex);
        user.RememberAudioSelections = true;
        user.SubtitleMode = SubtitlePlaybackMode.Default;
        source.MediaStreams[1].Title = "Commentary";
        source.MediaStreams[2].Language = "eng";
        ApplyTracks(ctx, user, episode.Id, [source]);
        Assert.Null(source.DefaultAudioStreamIndex);
        Assert.Null(source.DefaultSubtitleStreamIndex);
        await _memory.StopAsync(default);
    }

    [Fact]
    public void ContinuityCannotDefeatFlexOrderingPlaybackQualityOrHealth()
    {
        var c = new SourceCandidate { Key = "1", ServerId = "one", Height = 1080, Fit = PlayFit.Direct };
        var score = SourceSelectionScorer.Score(c, ViewerDevice.Unknown);
        Assert.True(Comparable(score, score with { Total = score.Total - 1 }));
        Assert.False(Comparable(score, score with { Candidate = c with { IsFlex = true } }));
        Assert.False(Comparable(score, score with { Candidate = c with { Fit = PlayFit.Convert } }));
        Assert.False(Comparable(score, score with { Candidate = c with { RecentlyStalled = true } }));
        Assert.False(Comparable(score, score with { WillStruggle = true }));
        Assert.False(Comparable(score, score with { DeliveredHeight = 720 }));
        Assert.False(Comparable(score, score with { Total = score.Total - 10 }));
    }
}
