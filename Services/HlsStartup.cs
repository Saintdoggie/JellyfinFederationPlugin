using System;
using System.Linq;
using System.Text;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>
/// Keep player-specified durations and copy plays intact. For a confirmed
/// video conversion a shorter first chunk cuts both encode and download time.
/// </summary>
internal static class HlsStartup
{
    internal static bool TryTune(Guid itemId, MediaSourceInfo source, NativePlaybackRequest? request = null)
    {
        if (source.TranscodingUrl is not { Length: > 0 and <= 4096 } url
            || !source.SupportsTranscoding || source.SupportsDirectPlay
            || source.RequiresOpening || source.IsInfiniteStream || !string.IsNullOrEmpty(source.LiveStreamId)
            || source.RunTimeTicks is not > 0 || source.RunTimeTicks > 4L * TimeSpan.TicksPerHour
            || url.Contains('#') || url.IndexOf('?') is not > 0) return false;

        var separator = url.IndexOf('?');
        if (!RemoteMediaPath.TryParse(url[..separator], out var target)
            || target is not { Kind: RemoteMediaKind.HlsMaster, Audio: false } || target.ItemId != itemId) return false;
        var query = RemoteMediaPath.ParseQuery(url[separator..]);
        if (query.Any(pair => pair.Key.Equals("SegmentLength", StringComparison.OrdinalIgnoreCase)
            || pair.Key.Equals("LiveStreamId", StringComparison.OrdinalIgnoreCase))) return false;
        var video = source.MediaStreams?.FirstOrDefault(s => s.Type == MediaStreamType.Video);
        if (video == null || !HlsQualityLadder.VideoIsConverted(query, video.BitRate)) return false;

        // Leave headroom for the owner's absolute address, scoped grant
        // and rendition parameters repeated on every line of a long VOD.
        // Keep the number of segments at or below the usual two-hour movie
        // for players with a small, explicit bitrate limit. A resume, an
        // unknown profile or a longer title retains the two-second cadence.
        var seconds = request is { Automatic: true, Hls: true, Position: 0, MaxBits: > 0 and <= 3_000_000 }
            && source.RunTimeTicks.Value <= TimeSpan.TicksPerHour ? 1 : 2;
        var segments = source.RunTimeTicks.Value / (seconds * TimeSpan.TicksPerSecond) + 2;
        if (segments * (Encoding.UTF8.GetByteCount(url) + 640L) > HlsPlaylistTransfer.MaxBytes) return false;
        source.TranscodingUrl = url + (seconds == 1 ? "&SegmentLength=1" : "&SegmentLength=2");
        return true;
    }
}
