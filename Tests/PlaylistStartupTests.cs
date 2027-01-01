using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Xunit;
using PlaybackResponse = MediaBrowser.Model.MediaInfo.PlaybackInfoResponse;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class PlaylistStartupTests
{
    private const string Base = "https://media.example";
    private const string Prefix = "/Plugins/Federation/Peer/Play/itemgrant/videos/0123456789abcdef0123456789abcdef/";
    private const string Variant = Base + Prefix + "main.m3u8?PlaySessionId=abcd";
    private const string Media = Prefix + "hls1/main/";
    private const string Playlist = "#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:0\n#EXTINF:3.003,\n" + Media
        + "0.ts?x=1\n#EXTINF:2.500,\n" + Media + "1.ts?x=1\n#EXTINF:3.003,\n" + Media + "2.ts?x=1\n#EXT-X-ENDLIST\n";

    [Theory]
    [InlineData("same", true)]
    [InlineData("size", false)]
    [InlineData("runtime", false)]
    [InlineData("container", false)]
    [InlineData("wrong-index", false)]
    [InlineData("another-language", false)]
    [InlineData("commentary", false)]
    [InlineData("alternate-cut", false)]
    [InlineData("unlabelled", false)]
    [InlineData("another-video", false)]
    [InlineData("old-catalog", false)]
    [InlineData("end", false)]
    public void ResumeOnlyShortcutsAMatchingTimelineAndFile(string mode, bool expected)
    {
        var duration = TimeSpan.FromMinutes(80).Ticks;
        var identity = new PlaybackRecoveryIdentity("Movie", "1234567", null, null, null, null, duration, "Movie", "");
        MediaBrowser.Model.Entities.MediaStream[] Tracks() =>
        [
            new() { Type = MediaBrowser.Model.Entities.MediaStreamType.Video, Index = 0, Codec = "hevc", Width = 3840, Height = 2160 },
            new() { Type = MediaBrowser.Model.Entities.MediaStreamType.Audio, Index = 1, Codec = "aac", Channels = 2, Language = "eng" }
        ];
        FederatedSource Copy() => new()
        {
            TimelineName = "Movie", RecoveryIdentity = identity, RunTimeTicks = duration, Container = "mkv",
            MediaStreams = Tracks(), Size = 100_000_000
        };
        var first = Copy();
        var second = Copy();
        var file = new MediaSourceInfo { Size = first.Size, Container = "mkv", RunTimeTicks = duration, MediaStreams = Tracks() };
        switch (mode)
        {
            case "size": second.Size++; break;
            case "runtime": file.RunTimeTicks--; break;
            case "container": file.Container = "mp4"; break;
            case "wrong-index": file.MediaStreams[1].Index = 7; break;
            case "another-language": file.MediaStreams[1].Language = "fra"; break;
            case "commentary": file.MediaStreams[1].Title = "Commentary"; break;
            case "alternate-cut": second.RecoveryIdentity = identity with { Cut = "extended" }; break;
            case "unlabelled": first.MediaStreams![1].Language = null; break;
            case "another-video": file.MediaStreams[0].Width = 1920; break;
            case "old-catalog": second.RecoveryIdentity = null; break;
        }
        var options = new NativePlaybackRequest(true, 1, 3000000, true, mode == "end" ? duration : 10000000, false);
        Assert.Equal(expected, options.Compatible(first, second, file));
    }

    [Fact]
    public void MatchingTrackNumberCannotHideACutOrLanguageChangeAtTheStart()
    {
        var file = new MediaSourceInfo { MediaStreams = [new MediaBrowser.Model.Entities.MediaStream
            { Type = MediaBrowser.Model.Entities.MediaStreamType.Audio, Index = 1, Language = "eng", Channels = 2 }] };
        var options = new NativePlaybackRequest(true, 1, 3000000, true, 0, false);
        var original = new FederatedSource();
        Assert.True(options.Compatible(original, original, file));
        Assert.False(options.Compatible(original, new FederatedSource(), file));
    }

    [Theory]
    [InlineData("convert", true)]
    [InlineData("audio-only", false)]
    [InlineData("copy", false)]
    [InlineData("disabled", false)]
    [InlineData("duration", false)]
    [InlineData("very-long", false)]
    [InlineData("live", false)]
    [InlineData("player", false)]
    [InlineData("other-item", false)]
    [InlineData("not-hls", false)]
    [InlineData("no-streams", false)]
    public void OnlyShortenConfirmedConversionWhenNoLengthWasRequested(string mode, bool expected)
    {
        var id = Guid.NewGuid();
        var file = mode == "other-item" ? Guid.NewGuid() : id;
        var url = $"/Videos/{file:N}/master.m3u8?VideoCodec=h264&VideoBitrate=2500000&PlaySessionId=fixture";
        if (mode == "player") url += "&segmentLength=5";
        if (mode == "not-hls") url = url.Replace("master.m3u8", "stream.mp4");
        if (mode == "copy") url = url.Replace("h264", "copy");
        if (mode == "audio-only") url += "&TranscodeReasons=AudioCodecNotSupported";
        var source = new MediaSourceInfo
        {
            RunTimeTicks = mode == "duration" ? null : TimeSpan.FromHours(mode == "very-long" ? 7 : 2).Ticks,
            IsInfiniteStream = mode == "live",
            SupportsDirectPlay = false,
            SupportsTranscoding = mode != "disabled",
            MediaStreams = mode == "no-streams" ? [] : [new MediaBrowser.Model.Entities.MediaStream
            {
                Type = MediaBrowser.Model.Entities.MediaStreamType.Video, Codec = "h264",
                BitRate = mode == "audio-only" ? 2000000 : 6000000
            }],
            TranscodingUrl = url
        };
        Assert.Equal(expected, HlsStartup.TryTune(id, source));
        Assert.False(HlsStartup.TryTune(id, source));
        Assert.Equal(expected ? url + "&SegmentLength=2" : url, source.TranscodingUrl);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(30029999, 0)]
    [InlineData(30030000, 1)]
    [InlineData(55029999, 1)]
    [InlineData(55030000, 2)]
    public void ResumeFollowsTheActualDurationOfEachSegment(long ticks, int index)
        => Assert.Equal($"{Base}{Media}{index}.ts?x=1", HlsResume.Target(Playlist, Variant, Base, ticks));

    [Theory]
    [InlineData("#EXT-X-MAP:URI=\"init.mp4\"")]
    [InlineData("#EXT-X-MEDIA-SEQUENCE:10")]
    [InlineData("#EXT-X-DISCONTINUITY")]
    [InlineData("#EXT-X-BYTERANGE:1024@20")]
    [InlineData("#EXT-X-KEY:METHOD=unknown")]
    [InlineData("#EXTINF:3,")]
    public void UncertainTimelinesDoNotStartTheWrongSegment(string extra)
        => Assert.Null(HlsResume.Target(extra + "\n" + Playlist, Variant, Base, 41000000));

    [Fact]
    public void NeverFollowAnUnrelatedGrantOrAPositionPastTheEnd()
    {
        Assert.Null(HlsResume.Target(Playlist, Variant, Base, long.MaxValue));
        Assert.Null(HlsResume.Target(Playlist, Variant, Base, -1));
        Assert.Null(HlsResume.Target(Playlist.Replace("itemgrant", "other"), Variant, Base, 41000000));
        Assert.Null(HlsResume.Target(Playlist.Replace("1.ts", "999.ts"), Variant, Base, 41000000));
        Assert.Null(HlsResume.Target(Playlist.Replace("2.500", "-1.5"), Variant, Base, 41000000));
        Assert.Null(HlsResume.Target(Playlist.Replace("#EXT-X-ENDLIST", ""), Variant, Base, 41000000));
        Assert.Null(HlsResume.Target(Playlist, Variant, "https://alt.example", 41000000));
    }

    [Fact]
    public void ResumeHintRequiresTheSameAuthenticatedViewerDeviceItemAndSession()
    {
        var context = new DefaultHttpContext();
        var item = Guid.NewGuid();
        var viewer = Guid.NewGuid();
        var play = Guid.NewGuid().ToString("N");
        var response = new PlaybackResponse
        {
            PlaySessionId = play,
            MediaSources = [new MediaSourceInfo { TranscodingUrl = "/Videos/fixture/master.m3u8" }]
        };
        HlsResume.MarkRequest(context, viewer, "tv", item, 42000000);
        HlsResume.Publish(context, item, response);
        var request = new DefaultHttpContext().Request;
        request.QueryString = new QueryString("?PlaySessionId=" + play);
        Assert.Equal(0, HlsResume.Position(request, viewer, "other", item));
        Assert.Equal(0, HlsResume.Position(request, Guid.NewGuid(), "tv", item));
        Assert.Equal(0, HlsResume.Position(request, viewer, "tv", Guid.NewGuid()));
        Assert.Equal(42000000, HlsResume.Position(request, viewer, "tv", item));
        request.QueryString = new QueryString("?PlaySessionId=" + play + "&StartTimeTicks=50000000");
        Assert.Equal(50000000, HlsResume.Position(request, viewer, "tv", item));
        request.QueryString = new QueryString("?PlaySessionId=" + Guid.NewGuid());
        Assert.Equal(0, HlsResume.Position(request, viewer, "tv", item));
    }

    private static DefaultHttpContext Context(string encoding)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "GET";
        http.Request.Headers.AcceptEncoding = encoding;
        http.Request.Path = "/Videos/0123456789abcdef0123456789abcdef/main.m3u8";
        return http;
    }

    [Theory]
    [InlineData("gzip", true)]
    [InlineData("br, gzip", true)]
    [InlineData("gzip;q=0", false)]
    [InlineData("identity", false)]
    [InlineData("", false)]
    public async Task VariantNegotiationKeepsExactBytes(string encoding, bool compressed)
    {
        var http = Context(encoding);
        var body = string.Concat(Enumerable.Repeat(Playlist, 50));
        var bytes = HlsPlaylistTransfer.Encode(http, body);
        Assert.Contains("Accept-Encoding", http.Response.Headers.Vary.ToString());
        Assert.Equal(compressed, http.Response.Headers.ContentEncoding == "gzip");
        Assert.Equal(compressed, bytes.Length < Encoding.UTF8.GetByteCount(body));
        using var response = new HttpResponseMessage { Content = new ByteArrayContent(bytes) };
        if (compressed) response.Content.Headers.ContentEncoding.Add("gzip");
        Assert.Equal(body, await HlsPlaylistTransfer.ReadAsync(response, default));
    }

    [Fact]
    public async Task InflatedPlaylistsCannotExceedTheLimit()
    {
        using var stream = new MemoryStream();
        using (var compressor = new GZipStream(stream, CompressionLevel.Fastest, true))
        {
            var block = new byte[65536];
            for (var i = 0; i <= HlsPlaylistTransfer.MaxBytes / block.Length; i++) compressor.Write(block);
        }
        using var response = new HttpResponseMessage { Content = new ByteArrayContent(stream.ToArray()) };
        response.Content.Headers.ContentEncoding.Add("gzip");
        await Assert.ThrowsAsync<InvalidDataException>(() => HlsPlaylistTransfer.ReadAsync(response, default));
    }

    [Fact]
    public async Task WaitForTheSameVariantOnlyAndLetTheViewerCancelIndependently()
    {
        var url = Variant + "&test=" + Guid.NewGuid().ToString("N");
        Assert.True(HandoffPlaylistLinks.BeginWarm(url, out var one));
        try
        {
            Assert.False(HandoffPlaylistLinks.BeginWarm(url, out _));
            Assert.Null(await HandoffPlaylistLinks.TakeOrWaitAsync(url + "b", default));
            using var stop = new CancellationTokenSource();
            var canceled = HandoffPlaylistLinks.TakeOrWaitAsync(url, stop.Token);
            var second = HandoffPlaylistLinks.TakeOrWaitAsync(url, default);
            Assert.False(second.IsCompleted);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
            Assert.False(one.Task.IsCompleted);
            HandoffPlaylistLinks.EndWarm(url, one);
            Assert.Null(await second);
        }
        finally { HandoffPlaylistLinks.EndWarm(url, one); }
    }

    [Theory]
    [InlineData("playlist", true)]
    [InlineData("range", false)]
    [InlineData("head", false)]
    [InlineData("segment", false)]
    [InlineData("encoded", false)]
    [InlineData("small", false)]
    [InlineData("other", false)]
    [InlineData("conditional", false)]
    public void ResultFilterOnlyCompressesPlainHlsFiles(string mode, bool expected)
    {
        var http = Context("gzip");
        if (mode == "head") http.Request.Method = "HEAD";
        if (mode == "range") http.Request.Headers.Range = "bytes=0-";
        if (mode == "encoded") http.Response.Headers.ContentEncoding = "br";
        if (mode == "segment") http.Request.Path = "/Videos/0123456789abcdef0123456789abcdef/hls1/main/8.ts";
        var content = mode == "small" ? Playlist : string.Concat(Enumerable.Repeat(Playlist, 12));
        var original = Encoding.UTF8.GetBytes(content);
        var file = new FileContentResult(original, mode == "other" ? "application/octet-stream" : "application/vnd.apple.mpegurl");
        if (mode == "conditional") file.LastModified = DateTimeOffset.UtcNow;
        var action = new ActionContext(http, new Microsoft.AspNetCore.Routing.RouteData(), new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor());
        new HlsPlaylistResultFilter().OnResultExecuting(new ResultExecutingContext(action, [], file, new object()));
        Assert.Equal(expected, file.FileContents.Length < original.Length);
        if (!expected) Assert.Same(original, file.FileContents);
        if (mode == "encoded") Assert.Equal("br", http.Response.Headers.ContentEncoding.ToString());
    }
}
