using System;
using System.Globalization;
using System.Linq;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>
/// Negotiation options from the current playback POST. Jellyfin 12.4 has no
/// IsPlayback member on its body DTO. Native apps can ask for all three
/// delivery methods and automatic opening without sending that older flag.
/// </summary>
internal sealed record NativePlaybackRequest(bool Automatic, int? Audio, long? MaxBits, bool Hls, long Position, bool Forced)
{
    private static readonly object Key = new();

    internal static NativePlaybackRequest? Get(HttpContext? context)
        => context?.Items[Key] as NativePlaybackRequest;

    internal static void Capture(ActionExecutingContext action, object body, DeviceProfile profile)
    {
        if (!HttpMethods.IsPost(action.HttpContext.Request.Method)
            || !action.ActionArguments.TryGetValue("itemId", out var rawId) || rawId is not Guid itemId)
            return;

        var query = action.HttpContext.Request.Query;
        // Use the most restrictive positive limit. Ignore an implicit device
        // default when the client did not actually set a streaming bitrate.
        long? rate = null;
        int? audio = null;
        long? position = null;
        bool automatic = true;
        bool? directPlay = null;
        bool? directStream = null;
        bool copyAllowed = true;
        bool conversion = false;
        var type = body.GetType();
        foreach (var field in new[] { "MaxStreamingBitrate", "IsPlayback", "EnableDirectPlay", "EnableDirectStream",
            "EnableTranscoding", "AllowVideoStreamCopy", "AllowAudioStreamCopy", "AutoOpenLiveStream",
            "StartTimeTicks", "AudioStreamIndex", "SubtitleStreamIndex", "MediaSourceId", "LiveStreamId" })
        {
            action.ActionArguments.TryGetValue(char.ToLowerInvariant(field[0]) + field[1..], out var argument);
            bool seen = false;
            foreach (var raw in new[] { type.GetProperty(field)?.GetValue(body), argument, query[field].ToString() })
            {
                if (raw?.ToString() is not { Length: > 0 } value) continue;
                seen = true;
                switch (field)
                {
                    case "MaxStreamingBitrate":
                        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var bits) || bits <= 0) return;
                        rate = Math.Min(rate ?? int.MaxValue, bits);
                        break;
                    case "MediaSourceId":
                        automatic &= Guid.TryParse(value, out var id) && id == itemId;
                        break;
                    case "AudioStreamIndex":
                        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                            || (audio.HasValue && audio != index)) return;
                        audio = index;
                        break;
                    case "SubtitleStreamIndex": automatic &= value == "-1"; break;
                    case "StartTimeTicks":
                        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                            || position.HasValue && position.Value != ticks) return;
                        position = ticks;
                        break;
                    case "EnableDirectPlay":
                        if (!bool.TryParse(value, out var play) || directPlay.HasValue && directPlay != play) return;
                        directPlay = play;
                        break;
                    case "EnableDirectStream":
                        if (!bool.TryParse(value, out var stream) || directStream.HasValue && directStream != stream) return;
                        directStream = stream;
                        break;
                    case "AllowVideoStreamCopy":
                    case "AllowAudioStreamCopy":
                        copyAllowed &= bool.TryParse(value, out var copy) && copy;
                        break;
                    case "LiveStreamId": return;
                    case "EnableTranscoding":
                        if (!bool.TryParse(value, out var allowed) || !allowed) return;
                        conversion = true;
                        break;
                    default:
                        automatic &= bool.TryParse(value, out var enabled) && enabled;
                        break;
                }
            }

            if (!seen && field is "EnableDirectPlay" or "EnableDirectStream" or "AllowVideoStreamCopy"
                or "AllowAudioStreamCopy" or "AutoOpenLiveStream") automatic = false;
        }

        if (!conversion) return;
        bool hls = profile.TranscodingProfiles?.Any(p => p.Type == DlnaProfileType.Video
            && p.Protocol == Jellyfin.Data.Enums.MediaStreamProtocol.hls
            && p.Context == EncodingContext.Streaming && !string.IsNullOrWhiteSpace(p.VideoCodec)) == true;
        bool forced = directPlay == false && directStream == false;
        automatic &= (directPlay == true && directStream == true && copyAllowed) || forced;
        action.HttpContext.Items[Key] = new NativePlaybackRequest(automatic, audio, rate, hls, position ?? 0, forced);
    }

    // A selected track number is only unambiguous for the one matching sound
    // track. Multiple tracks require normal selection, including language.
    internal bool MatchesAudio(MediaSourceInfo source)
        => !Audio.HasValue || (source.MediaStreams?.Count(s => s.Type == MediaStreamType.Audio) == 1
            && source.MediaStreams.Any(s => s.Type == MediaStreamType.Audio && s.Index == Audio.Value));

    // Switching owners is safe for a time-based resume only with the same
    // edition, exact length, file size and matching video and audio metadata.
    // Byte ranges are never mapped across files by this optimization.
    internal bool Compatible(FederatedSource anchor, FederatedSource source, MediaSourceInfo file)
    {
        if (!MatchesAudio(file)) return false;
        if (Position == 0 && (!Audio.HasValue || ReferenceEquals(anchor, source))) return true;
        if (!HandoffStandby.SameCut(anchor, source)
            || anchor.RecoveryIdentity?.Matches(source.RecoveryIdentity) != true
            || !SingleAudioAgrees(anchor, file)) return false;
        if (Position == 0) return true;

        if (file.RunTimeTicks is not > 0 || Position >= file.RunTimeTicks
            || anchor.RunTimeTicks != file.RunTimeTicks || source.RunTimeTicks != file.RunTimeTicks
            || file.Size is not > 0 || source.Size != file.Size || anchor.Size != file.Size
            || string.IsNullOrEmpty(file.Container)
            || !string.Equals(file.Container, anchor.Container, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(file.Container, source.Container, StringComparison.OrdinalIgnoreCase)) return false;
        var cached = anchor.MediaStreams?.FirstOrDefault(t => t.Type == MediaStreamType.Video);
        var live = file.MediaStreams?.FirstOrDefault(t => t.Type == MediaStreamType.Video);
        return live != null && cached != null && cached.Width is > 0 && cached.Height is > 0
            && cached.Width == live.Width && cached.Height == live.Height && cached.Index == live.Index
            && !string.IsNullOrEmpty(live.Codec) && string.Equals(live.Codec, cached.Codec, StringComparison.OrdinalIgnoreCase);
    }

    private static bool SingleAudioAgrees(FederatedSource anchor, MediaSourceInfo file)
    {
        static MediaStream? Only(System.Collections.Generic.IEnumerable<MediaStream>? streams)
        {
            var tracks = streams?.Where(t => t.Type == MediaStreamType.Audio).Take(2).ToArray();
            return tracks is [var only] ? only : null;
        }

        return Only(anchor.MediaStreams) is { } a && Only(file.MediaStreams) is { } b
            && a.Index == b.Index && a.IsForced == b.IsForced && a.IsHearingImpaired == b.IsHearingImpaired
            && a.Channels == b.Channels && !string.IsNullOrWhiteSpace(a.Language)
            && string.Equals(a.Language, b.Language, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.Title ?? "", b.Title ?? "", StringComparison.OrdinalIgnoreCase);
    }

    internal bool NeedsLowerRate(long bits) => Hls && MaxBits is > 0 && bits > MaxBits;
}
