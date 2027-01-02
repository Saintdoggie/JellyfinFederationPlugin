using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class PlaybackTrafficTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task PlayInterruptsExistingSamplesAndExtendsQuietPeriod()
    {
        long now = 100;
        var traffic = new PlaybackTrafficPriority { Now = () => now };
        using var a = traffic.Begin(default)!;
        using var b = traffic.Begin(default)!;
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var callback = a.Token.Register(() => canceled.TrySetResult());
        traffic.Playing();
        await canceled.Task.WaitAsync(Bound);
        Assert.True(a.IsCancellationRequested);
        Assert.True(b.IsCancellationRequested);
        Assert.Null(traffic.Begin(default));
        now += PlaybackTrafficPriority.QuietMilliseconds - 1;
        traffic.Playing();
        now++;
        Assert.Null(traffic.Begin(default));
        now += PlaybackTrafficPriority.QuietMilliseconds;
        using var later = traffic.Begin(default)!;
        Assert.NotNull(later);
        Assert.False(later.IsCancellationRequested);
    }

    [Fact]
    public void CancelingOneProbeDoesNotAffectOthers()
    {
        var priority = new PlaybackTrafficPriority();
        using var stop = new CancellationTokenSource();
        using var a = priority.Begin(stop.Token)!;
        using var b = priority.Begin(default)!;
        stop.Cancel();
        Assert.True(a.IsCancellationRequested);
        Assert.False(b.IsCancellationRequested);
        Assert.Null(priority.Begin(stop.Token));
    }

    [Fact]
    public async Task ActiveViewerSkipsBothSamplesAndKeepsPreviousEstimate()
    {
        var factory = new Mock<IRemoteServerClientFactory>(MockBehavior.Strict);
        var bandwidth = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, factory.Object);
        var server = new RemoteServer { Id = Guid.NewGuid().ToString("N"), Enabled = true,
            Kind = ServerKind.Jellyfin, WanCapMode = WanCapMode.Auto, Url = "https://fixture.invalid/" };
        bandwidth.SeedForTests(server.Id, false, 42d);
        var estimate = bandwidth.GetEffectiveCapMbps(server);
        bandwidth.Playback.Playing();
        await bandwidth.MeasureLinkIfDueAsync(server);
        await bandwidth.RefreshIfDueAsync(server);
        factory.VerifyNoOtherCalls();
        Assert.Equal(estimate, bandwidth.GetEffectiveCapMbps(server));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    public async Task NoComparisonForOneOrExcessiveHosts(int count)
    {
        var hits = 0;
        var routes = new Dictionary<string,Func<CancellationToken,Task<bool>>>();
        for (var i=0; i<count; i++)
            routes.Add(i.ToString(), _ => { hits++; return Task.FromResult(true); });
        Assert.Null(await CachedPlaybackRoutes.CompareAsync(routes, default));
        Assert.Equal(0, hits);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task EquallyResponsiveOrUnavailableOwnersPreserveRanking(bool left, bool right)
    {
        var routes = new Dictionary<string,Func<CancellationToken,Task<bool>>> {
            ["left"] = _ => Task.FromResult(left), ["right"] = _ => Task.FromResult(right)
        };
        Assert.Null(await CachedPlaybackRoutes.CompareAsync(routes, default));
    }

    [Theory]
    [InlineData("left")]
    [InlineData("right")]
    public async Task RouteOrderDoesNotChooseTheWinner(string healthy)
    {
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var routes = new Dictionary<string,Func<CancellationToken,Task<bool>>>();
        foreach (var name in new[] { "left", "right" })
            routes.Add(name, ct =>
            {
                if (name == healthy) return Task.FromResult(true);
                ct.Register(() => stopped.TrySetResult());
                return release.Task;
            });
        var result = await CachedPlaybackRoutes.CompareAsync(routes, default,
            TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(10)).WaitAsync(Bound);
        await stopped.Task.WaitAsync(Bound);
        release.SetResult(true);
        Assert.NotNull(result);
        Assert.Equal(healthy, Assert.Single(result));
    }

    [Fact]
    public async Task NoAnswerByDeadlineDoesNotAbandonExistingPaths()
    {
        var routes = new Dictionary<string,Func<CancellationToken,Task<bool>>> {
            ["a"] = _ => throw new HttpRequestException(),
            ["b"] = async ct => { await Task.Delay(Timeout.Infinite, ct); return true; }
        };
        Assert.Null(await CachedPlaybackRoutes.CompareAsync(routes, default,
            TimeSpan.FromMilliseconds(12)).WaitAsync(Bound));
    }

    [Fact]
    public async Task CancellationInvalidatesAnEarlySuccess()
    {
        using var stop = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var routes = new Dictionary<string,Func<CancellationToken,Task<bool>>> {
            ["a"] = _ => Task.FromResult(true),
            ["b"] = async ct => { started.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return true; }
        };
        var race = CachedPlaybackRoutes.CompareAsync(routes, stop.Token, Bound, Bound);
        await started.Task.WaitAsync(Bound);
        stop.Cancel();
        Assert.Null(await race.WaitAsync(Bound));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task CompletedStatusNeverTriggersAnotherRead(HttpStatusCode code)
    {
        var calls = 0;
        using var reply = await PlaybackMetadataRequest.ReadAsync(
            _ => { calls++; return Task.FromResult(new HttpResponseMessage(code)); },
            () => true, default, TimeSpan.Zero);
        Assert.Equal(code, reply.StatusCode);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task InFlightResponseWinsWithoutAdditionalRequest()
    {
        var calls = 0;
        var gate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = PlaybackMetadataRequest.ReadAsync(_ => { calls++; return gate.Task; },
            () => true, default, Bound);
        gate.SetResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        using var response = await task.WaitAsync(Bound);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrChangedGrantCannotStartExtraRead(bool changedAfterFirstCheck)
    {
        int calls = 0, checks = 0;
        var original = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool Permission()
        {
            if (++checks == 1 && changedAfterFirstCheck) return true;
            barrier.TrySetResult();
            return false;
        }
        var read = PlaybackMetadataRequest.ReadAsync(_ => { calls++; return original.Task; },
            Permission, default, TimeSpan.FromMilliseconds(8));
        await barrier.Task.WaitAsync(Bound);
        original.SetResult(new HttpResponseMessage(HttpStatusCode.OK));
        using var result = await read.WaitAsync(Bound);
        Assert.Equal(1, calls);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
    }

    [Fact]
    public async Task HungReadGetsOneMoreAttemptAndItsLateResponseIsDisposed()
    {
        var late = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var firstToken = CancellationToken.None;
        var marker = new Response();
        using var response = await PlaybackMetadataRequest.ReadAsync(
            ct =>
            {
                if (++calls > 1) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                firstToken = ct;
                return late.Task;
            }, () => true, default, TimeSpan.FromMilliseconds(8)).WaitAsync(Bound);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(firstToken.IsCancellationRequested);
        Assert.Equal(2, calls);
        late.SetResult(marker);
        await marker.Disposed.Task.WaitAsync(Bound);
    }

    [Fact]
    public async Task OriginalDenialDuringRecoveryIsFinalAndCancelsTheLateRead()
    {
        var original = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var extra = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var marker = new Response();
        var token = CancellationToken.None;
        using var response = await PlaybackMetadataRequest.ReadAsync(ct =>
        {
            if (++calls == 1) return original.Task;
            token = ct;
            original.SetResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            return extra.Task;
        }, () => true, default, TimeSpan.FromMilliseconds(8)).WaitAsync(Bound);
        Assert.True(token.IsCancellationRequested);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        extra.SetResult(marker);
        await marker.Disposed.Task.WaitAsync(Bound);
    }

    [Fact]
    public async Task CallerCancellationStopsBothReads()
    {
        var calls = 0;
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        var tokens = new List<CancellationToken>();
        var read = PlaybackMetadataRequest.ReadAsync(async ct =>
        {
            tokens.Add(ct);
            if (++calls == 2) second.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage();
        }, () => true, stop.Token, TimeSpan.FromMilliseconds(5));
        await second.Task.WaitAsync(Bound);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(Bound));
        Assert.Equal(2, calls);
        Assert.All(tokens, t => Assert.True(t.IsCancellationRequested));
    }


    [Theory]
    [InlineData("same", true)]
    [InlineData("language", false)]
    [InlineData("title", false)]
    [InlineData("order", false)]
    [InlineData("duplicate", false)]
    [InlineData("external", false)]
    [InlineData("length", false)]
    [InlineData("size", false)]
    [InlineData("codec", false)]
    [InlineData("default", false)]
    [InlineData("channels", false)]
    [InlineData("forced", false)]
    [InlineData("missing", false)]
    [InlineData("video", false)]
    [InlineData("timing", false)]
    public void TrackSelectionMustSurviveAnAutomaticOwnerChange(string scenario, bool expected)
    {
        static MediaSourceInfo New() => new()
        {
            RunTimeTicks = TimeSpan.TicksPerMinute * 100, Size = 300_000_000,
            Container = "mkv", MediaStreams = [
                new() { Type = MediaStreamType.Video, Codec = "h264", Width = 1920, Height = 1080, Index = 0 },
                new() { Type = MediaStreamType.Audio, Codec = "aac", Channels = 2, Index = 1, Language = "eng" },
                new() { Type = MediaStreamType.Audio, Codec = "eac3", Channels = 6, Index = 2, Language = "fra" },
                new() { Type = MediaStreamType.Subtitle, Codec = "pgs", Index = 3, Language = "eng" }
            ]
        };
        var first = New();
        var second = New();
        switch (scenario)
        {
            case "language": second.MediaStreams[2].Language = "jpn"; break;
            case "title": second.MediaStreams[1].Title = "Commentary"; break;
            case "order": second.MediaStreams = second.MediaStreams.Reverse().ToArray(); break;
            case "duplicate": first.MediaStreams[3].Index = second.MediaStreams[3].Index = 2; break;
            case "external": second.MediaStreams[3].IsExternal = true; break;
            case "length": second.RunTimeTicks++; break;
            case "size": second.Size++; break;
            case "codec": second.MediaStreams[2].Codec = "dts"; break;
            case "default": second.MediaStreams[1].IsDefault = true; break;
            case "channels": second.MediaStreams[2].Channels = 2; break;
            case "forced": second.MediaStreams[3].IsForced = true; break;
            case "missing": first.MediaStreams[1].Language = second.MediaStreams[1].Language = null; break;
            case "video": second.MediaStreams[0].Width = 1280; break;
            case "timing": second.MediaStreams[1].SampleRate = 48000; break;
        }
        Assert.Equal(expected, CachedPlaybackRoutes.SameTracks(first, second));
    }


    [Theory]
    [InlineData(2_000_000, 0, 60, true, true, 1)]
    [InlineData(3_000_000, 0, 60, true, true, 1)]
    [InlineData(3_000_001, 0, 60, true, true, 2)]
    [InlineData(2_000_000, 1, 60, true, true, 2)]
    [InlineData(2_000_000, 0, 61, true, true, 2)]
    [InlineData(2_000_000, 0, 30, false, true, 2)]
    [InlineData(2_000_000, 0, 30, true, false, 2)]
    [InlineData(0, 0, 30, true, true, 2)]
    public void OnlyEligibleStartsUseOneSecond(long bits, long position, int minutes, bool automatic, bool hls, int seconds)
    {
        var id = Guid.NewGuid();
        var url = $"/Videos/{id:N}/master.m3u8?VideoCodec=h264&VideoBitrate=1800000&PlaySessionId=fixture";
        var source = new MediaSourceInfo
        {
            SupportsDirectPlay = false, SupportsTranscoding = true,
            RunTimeTicks = TimeSpan.FromMinutes(minutes).Ticks,
            MediaStreams = [new() { Type = MediaStreamType.Video, Codec = "hevc", BitRate = 6000000 }],
            TranscodingUrl = url
        };
        var profile = new NativePlaybackRequest(automatic, null, bits, hls, position, false);
        Assert.True(HlsStartup.TryTune(id, source, profile));
        Assert.Equal(url + "&SegmentLength=" + seconds, source.TranscodingUrl);
        Assert.False(HlsStartup.TryTune(id, source, profile));
        source.TranscodingUrl = url + "&segmentLength=7";
        Assert.False(HlsStartup.TryTune(id, source, profile));
        Assert.Equal(url + "&segmentLength=7", source.TranscodingUrl);
    }


    [Fact]
    public async Task CanceledPreflightStopsOriginalBeforeDisposingItsRegistration()
    {
        using var caller = new CancellationTokenSource();
        var interrupted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = 0;
        var task = PlaybackMetadataRequest.ReadAsync(async ct =>
        {
            requests++;
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { interrupted.TrySetResult(); throw; }
            return new HttpResponseMessage();
        }, () => true, caller.Token, Bound);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(Bound));
        await interrupted.Task.WaitAsync(Bound);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task NoRetryForAnUnverifiedCaller()
    {
        using var release = new CancellationTokenSource();
        var requests = 0;
        var task = PlaybackMetadataRequest.ReadAsync(async ct =>
        {
            requests++;
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage();
        }, null, release.Token, TimeSpan.Zero);
        release.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(Bound));
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task FirstSuccessfulReplyCanOutlastAQueuedPacketFromThePreviousPlay()
    {
        var routes = new Dictionary<string,Func<CancellationToken,Task<bool>>> {
            ["stalled"] = async ct => { await Task.Delay(Timeout.Infinite, ct); return true; },
            ["recovering"] = async ct => { await Task.Delay(550, ct); return true; }
        };
        var result = await CachedPlaybackRoutes.CompareAsync(routes, default).WaitAsync(Bound);
        Assert.NotNull(result);
        Assert.Equal("recovering", Assert.Single(result));
    }

    [Fact]
    public async Task SlowestPathDoesNotSetTheNormalStartupDelay()
    {
        var routes = new Dictionary<string,Func<CancellationToken,Task<bool>>> {
            ["fast"] = _ => Task.FromResult(true),
            ["slow"] = async ct => { await Task.Delay(Timeout.Infinite, ct); return true; }
        };
        var race = CachedPlaybackRoutes.CompareAsync(routes, default, TimeSpan.FromSeconds(20));
        var result = await race.WaitAsync(Bound);
        Assert.NotNull(result);
        Assert.Equal("fast", Assert.Single(result));
    }

    [Fact]
    public async Task WhenAllRepliesAreLatePreferTheOwnerThatRecovered()
    {
        int first = 0, second = 0;
        var routes = new Dictionary<string,Func<CancellationToken,Task<bool>>>
        {
            ["still-slow"] = async ct =>
            {
                await Task.Delay(++first == 1 ? 750 : Timeout.Infinite, ct);
                return true;
            },
            ["recovered"] = async ct =>
            {
                if (++second == 1) await Task.Delay(820, ct);
                return true;
            }
        };
        var result = await CachedPlaybackRoutes.CompareAsync(routes, default).WaitAsync(Bound);
        Assert.NotNull(result);
        Assert.Equal("recovered", Assert.Single(result));
        Assert.Equal(2, first);
        Assert.Equal(2, second);
    }

    private sealed class Response : HttpResponseMessage
    {
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override void Dispose(bool disposing)
        {
            if (disposing) Disposed.TrySetResult();
            base.Dispose(disposing);
        }
    }
}
