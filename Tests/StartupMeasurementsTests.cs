using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class StartupMeasurementsTests
{
    [Fact]
    public async Task HoldsOnlyStartupWorkAndDeduplicatesRepeatedRefreshes()
    {
        long now = 10;
        var gate = new StartupMeasurements { Now = () => now };
        Assert.False(gate.Defer("a"));
        gate.Begin();
        Assert.True(gate.Defer("a"));
        Assert.True(gate.Defer("a"));
        Assert.True(gate.Defer("b"));
        Assert.False(gate.Defer(""));
        now += StartupMeasurements.DelayMilliseconds;
        Assert.False(gate.Defer("outside"));
        var received = await gate.TakeAsync(default);
        Assert.Equal(2, received.Length);
        Assert.Contains("a", received);
        Assert.Contains("b", received);
        Assert.Empty(await gate.TakeAsync(default));
        Assert.False(gate.Defer("after"));
    }

    [Fact]
    public async Task ShutdownCancelsWaitAndNeverStartsNewTransfers()
    {
        var gate = new StartupMeasurements { Now = () => 100 };
        gate.Begin();
        gate.Defer("one");
        using var cts = new CancellationTokenSource();
        var queued = gate.TakeAsync(cts.Token);
        Assert.False(queued.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(await gate.TakeAsync(default));
    }

    [Fact]
    public async Task TheQueueHasAFixedSize()
    {
        long now = 0;
        var gate = new StartupMeasurements { Now = () => now };
        gate.Begin();
        for (int i = 0; i < 1000; i++) Assert.True(gate.Defer(i.ToString()));
        now = 60_000;
        Assert.Equal(256, (await gate.TakeAsync(default)).Length);
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("disabled")]
    [InlineData("replaced")]
    [InlineData("playing")]
    public async Task RecheckSettingsAndPlaybackBeforeSampling(string scenario)
    {
        var factory = new Mock<IRemoteServerClientFactory>(MockBehavior.Strict);
        var monitor = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, factory.Object);
        var peer = new RemoteServer
        {
            Id = Guid.NewGuid().ToString("N"), Enabled = true, Kind = ServerKind.Jellyfin,
            WanCapMode = WanCapMode.Off, Url = "https://fixture.invalid/"
        };
        long now = 0;
        monitor.Startup.Now = () => now;
        monitor.Startup.Begin();
        await monitor.MeasureLinkIfDueAsync(peer);
        await monitor.MeasureLinkIfDueAsync(peer);
        factory.VerifyNoOtherCalls();
        if (scenario == "playing") monitor.Playback.Playing();
        now = 60_000;
        var count = 0;
        await monitor.ResumeStartupMeasurementsAsync(id =>
        {
            count++;
            Assert.Equal(peer.Id, id);
            return scenario switch
            {
                "removed" => null,
                "disabled" => new RemoteServer { Id = peer.Id, Enabled = false },
                "replaced" => new RemoteServer { Id = "other", Enabled = true },
                _ => peer
            };
        }, default);
        Assert.InRange(count, 1, 2);
        factory.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DeferredSampleIsDueExactlyOnceForAnIdleFriend()
    {
        var factory = new Mock<IRemoteServerClientFactory>();
        var monitor = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, factory.Object);
        var id = Guid.NewGuid().ToString("N");
        var peer = new RemoteServer { Id = id, Enabled = true, Kind = ServerKind.Jellyfin, WanCapMode = WanCapMode.Off };
        long now = 0;
        monitor.Startup.Now = () => now;
        monitor.Startup.Begin();
        await monitor.MeasureLinkIfDueAsync(peer);
        factory.Verify(c => c.GetClient(id), Times.Never);
        now = 60_000;
        await monitor.ResumeStartupMeasurementsAsync(_ => peer, default);
        await monitor.ResumeStartupMeasurementsAsync(_ => peer, default);
        factory.Verify(c => c.GetClient(id), Times.Once);
    }
}

public sealed class H264ConversionLimitTests
{
    private const string Item = "afe0f349afcb4c5b83ec8338b1186ef7";
    private const string Prefix = "/Videos/" + Item + "/";
    private const string Force = "VideoCodec=h264&AllowVideoStreamCopy=false&VideoBitrate=44000000";

    private static ActionExecutingContext Request(string query, string? path = null, string method = "GET")
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Path = path ?? Prefix + "master.m3u8";
        http.Request.QueryString = new QueryString("?" + query);
        var action = new ActionDescriptor
        {
            Parameters = [
                new ParameterDescriptor { Name = "maxWidth", ParameterType = typeof(int?) },
                new ParameterDescriptor { Name = "maxHeight", ParameterType = typeof(int?) },
                new ParameterDescriptor { Name = "videoBitRate", ParameterType = typeof(int?) },
                new ParameterDescriptor { Name = "audioBitRate", ParameterType = typeof(int?) },
                new ParameterDescriptor { Name = "maxStreamingBitrate", ParameterType = typeof(long?) }
            ]
        };
        return new ActionExecutingContext(new ActionContext(http, new RouteData(), action), [],
            new Dictionary<string,object?> { ["maxWidth"]=3840, ["maxHeight"]=2160, ["videoBitRate"]=44_000_000,
                ["audioBitRate"]=384000, ["maxStreamingBitrate"]=48_000_000L }, new object());
    }

    [Fact]
    public void OptInOnly() => Assert.False(new PluginConfiguration().LimitH264Conversions);

    [Theory]
    [InlineData("master.m3u8")]
    [InlineData("main.m3u8")]
    [InlineData("hls1/main/1.ts")]
    [InlineData("hls1/main/1.mp4")]
    public void AppliesOnlyToTheVideoEncoderAndLeavesRequestIntact(string route)
    {
        var c = Request(Force, Prefix + route);
        H264ConversionLimit.Apply(c);
        Assert.Equal(1920, c.ActionArguments["maxWidth"]);
        Assert.Equal(1080, c.ActionArguments["maxHeight"]);
        Assert.Equal(8_000_000, c.ActionArguments["videoBitRate"]);
        Assert.Equal(384000, c.ActionArguments["audioBitRate"]);
        Assert.Equal(48_000_000L, c.ActionArguments["maxStreamingBitrate"]);
        Assert.Equal("?" + Force, c.HttpContext.Request.QueryString.Value);
    }

    [Theory]
    [InlineData("VideoCodecNotSupported")]
    [InlineData("VideoRangeTypeNotSupported")]
    [InlineData("ContainerBitrateExceedsLimit")]
    [InlineData("AudioCodecNotSupported,VideoLevelNotSupported")]
    public void ConfirmedVideoConversionsApplyTheLimit(string reason)
    {
        var c = Request("VideoCodec=h264&TranscodeReasons=" + reason);
        H264ConversionLimit.Apply(c);
        Assert.Equal(8_000_000, c.ActionArguments["videoBitRate"]);
    }

    [Theory]
    [InlineData("VideoCodec=hevc,h264&AllowVideoStreamCopy=false")]
    [InlineData("VideoCodec=copy&AllowVideoStreamCopy=false")]
    [InlineData("VideoCodec=h264&TranscodeReasons=AudioCodecNotSupported")]
    [InlineData("VideoCodec=h264&TranscodeReasons=ContainerNotSupported")]
    [InlineData("VideoCodec=h264&TranscodeReasons=NotVideoCodecNotSupported")]
    [InlineData("VideoCodec=h264&AllowVideoStreamCopy=true")]
    [InlineData("VideoCodec=h264")]
    [InlineData("AllowVideoStreamCopy=false")]
    [InlineData(Force + "&LiveStreamId=abc")]
    [InlineData(Force + "&Static=true")]
    [InlineData(Force + "&VideoCodec=hevc")]
    [InlineData(Force + "&VideoBitrate=1")]
    [InlineData(Force + "&AllowVideoStreamCopy=true")]
    public void UncertainOriginalAndAudioOnlyRequestsRemainUntouched(string query)
    {
        var c = Request(query);
        H264ConversionLimit.Apply(c);
        Assert.Equal(44_000_000, c.ActionArguments["videoBitRate"]);
        Assert.Equal(3840, c.ActionArguments["maxWidth"]);
    }

    [Theory]
    [InlineData(Prefix + "master.m3u8", "HEAD")]
    [InlineData(Prefix + "stream.mp4", "GET")]
    [InlineData(Prefix + "master.m3u8", "POST")]
    [InlineData("/Audio/" + Item + "/master.m3u8", "GET")]
    [InlineData("/Items/" + Item + "/Download", "GET")]
    [InlineData("/Videos/unrelated/master.m3u8", "GET")]
    public void OnlyVideoHlsGetsAnOverride(string path, string method)
    {
        var c = Request(Force, path, method);
        H264ConversionLimit.Apply(c);
        Assert.Equal(44_000_000, c.ActionArguments["videoBitRate"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(700000)]
    public void NeverRaisesSmallerOrUnspecifiedLimits(int? value)
    {
        var c = Request(Force);
        c.ActionArguments["videoBitRate"] = value;
        c.ActionArguments["maxWidth"] = 854;
        c.ActionArguments["maxHeight"] = 480;
        H264ConversionLimit.Apply(c);
        Assert.Equal(value, c.ActionArguments["videoBitRate"]);
        Assert.Equal(854, c.ActionArguments["maxWidth"]);
        Assert.Equal(480, c.ActionArguments["maxHeight"]);
    }

    [Theory]
    [InlineData(true, 0, 60, 1)]
    [InlineData(false, 0, 60, 2)]
    [InlineData(true, 1, 30, 2)]
    [InlineData(true, 0, 61, 2)]
    public void CappedShortH264StartsUseShorterSegmentsOnlyWithConsent(bool enabled, long position, int minutes, int expected)
    {
        var id = Guid.Parse(Item);
        var url = Prefix + "master.m3u8?" + Force;
        var file = new MediaSourceInfo
        {
            SupportsDirectPlay = false, SupportsTranscoding = true,
            RunTimeTicks = TimeSpan.FromMinutes(minutes).Ticks,
            MediaStreams = [new() { Type = MediaStreamType.Video, Codec = "hevc", BitRate = 58_000_000 }],
            TranscodingUrl = url
        };
        var request = new NativePlaybackRequest(true, null, 120_000_000, true, position, false);
        Assert.True(HlsStartup.TryTune(id, file, request, enabled));
        Assert.Equal(url + "&SegmentLength=" + expected, file.TranscodingUrl);
        file.TranscodingUrl = url + "&SegmentLength=4";
        Assert.False(HlsStartup.TryTune(id, file, request, enabled));
        Assert.Equal(url + "&SegmentLength=4", file.TranscodingUrl);
        file.TranscodingUrl = url.Replace("VideoCodec=h264", "VideoCodec=hevc");
        Assert.True(HlsStartup.TryTune(id, file, request, enabled));
        Assert.EndsWith("&SegmentLength=2", file.TranscodingUrl);
    }
}
