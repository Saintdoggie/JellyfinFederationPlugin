using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.AspNetCore.Http;
using PlaybackResponse = MediaBrowser.Model.MediaInfo.PlaybackInfoResponse;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>
/// Remember a requested position for the first master request, even when a
/// player removes StartTimeTicks from the URL and seeks in the VOD playlist.
/// Positions are hints only. Grants and access checks stay on the normal path.
/// </summary>
internal static class HlsResume
{
    private readonly record struct Scope(Guid User, string Device, Guid Item);
    private readonly record struct Mark(Scope Viewer, long Ticks);
    private static readonly object RequestKey = new();
    private static readonly object Gate = new();
    private static readonly Dictionary<Guid, (Mark Mark, long Expires)> Starts = new();
    private const int Limit = 512;

    internal static void MarkRequest(HttpContext context, Guid user, string? device, Guid item, long ticks)
    {
        if (ticks <= 0 || user == Guid.Empty || item == Guid.Empty || device is not { Length: > 0 and <= 128 }) return;
        context.Items[RequestKey] = new Mark(new Scope(user, device, item), ticks);
    }

    internal static void Publish(HttpContext context, Guid item, PlaybackResponse result)
    {
        if (context.Items[RequestKey] is not Mark mark || mark.Viewer.Item != item
            || !Guid.TryParse(result.PlaySessionId, out var session) || session == Guid.Empty
            || result.MediaSources?.Any(s => !string.IsNullOrWhiteSpace(s.TranscodingUrl)) != true) return;
        lock (Gate)
        {
            if (Starts.Count >= Limit) Starts.Remove(Starts.MinBy(x => x.Value.Expires).Key);
            Starts[session] = (mark, Environment.TickCount64 + 120_000);
        }
    }

    internal static long Position(HttpRequest request, Guid user, string? device, Guid item)
    {
        var start = request.Query["StartTimeTicks"].ToString();
        if (start.Length > 0 && start != "0")
            return long.TryParse(start, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) ? ticks : -1;
        if (device is not { Length: > 0 and <= 128 }
            || !Guid.TryParse(request.Query["PlaySessionId"].ToString(), out var session)) return 0;
        lock (Gate)
        {
            if (!Starts.TryGetValue(session, out var found) || found.Mark.Viewer != new Scope(user, device, item)) return 0;
            if (found.Expires > Environment.TickCount64) return found.Mark.Ticks;
            Starts.Remove(session);
        }
        return 0;
    }

    // Resume only whole-file, single-timeline TS variants. Do not guess when
    // there is an initialization map, an offset, a discontinuity or a range.
    internal static string? Target(string playlist, string variantUrl, string peerBase, long position)
    {
        if (position == 0) return HandoffPlaylistLinks.FirstUri(playlist, peerBase);
        if (position < 0 || !playlist.AsSpan().TrimEnd().EndsWith("#EXT-X-ENDLIST", StringComparison.Ordinal)
            || playlist.Contains("#EXT-X-MAP", StringComparison.OrdinalIgnoreCase)
            || playlist.Contains("#EXT-X-BYTERANGE", StringComparison.OrdinalIgnoreCase)
            || playlist.Contains("#EXT-X-DISCONTINUITY", StringComparison.OrdinalIgnoreCase)
            || playlist.Contains("#EXT-X-KEY", StringComparison.OrdinalIgnoreCase)
            || playlist.Contains("#EXT-X-SKIP", StringComparison.OrdinalIgnoreCase)
            || !Uri.TryCreate(variantUrl, UriKind.Absolute, out var variant)
            || !variant.AbsolutePath.EndsWith("/main.m3u8", StringComparison.OrdinalIgnoreCase)) return null;

        var scope = variant.AbsolutePath[..^"main.m3u8".Length];
        if (!scope.Contains(HandoffPlaylistLinks.GatewayPath, StringComparison.OrdinalIgnoreCase)) return null;
        decimal end = 0;
        bool duration = false;
        var index = 0;
        foreach (var raw in playlist.AsSpan().EnumerateLines())
        {
            var line = raw.Trim();
            if (line.IsEmpty) continue;
            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.OrdinalIgnoreCase)
                && !line["#EXT-X-MEDIA-SEQUENCE:".Length..].Trim().SequenceEqual("0")) return null;
            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                var value = line[8..];
                var comma = value.IndexOf(',');
                if (comma >= 0) value = value[..comma];
                if (duration || value.Length > 20
                    || !decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds)
                    || seconds <= 0 || seconds > 120) return null;
                duration = true;
                end += seconds * TimeSpan.TicksPerSecond;
                continue;
            }
            if (line[0] == '#') continue;
            if (!duration) return null;
            if (position < end)
            {
                var segment = HandoffPlaylistLinks.ToPeer(line.ToString(), peerBase);
                if (segment == null || !Uri.TryCreate(segment, UriKind.Absolute, out var target)
                    || target.Scheme != variant.Scheme || target.Authority != variant.Authority
                    || target.UserInfo.Length != 0 || target.Fragment.Length != 0
                    || !target.AbsolutePath.StartsWith(scope, StringComparison.Ordinal)
                    || !string.Equals(target.AbsolutePath[scope.Length..],
                        "hls1/main/" + index.ToString(CultureInfo.InvariantCulture) + ".ts", StringComparison.OrdinalIgnoreCase)) return null;
                return segment;
            }
            duration = false;
            index++;
        }
        return null;
    }
}
