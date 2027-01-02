using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>
/// Optional limit for this machine's HLS encoder. Registered after handoff
/// so it never rewrites another server's URL or an already granted original.
/// </summary>
internal sealed class H264ConversionLimit : IAsyncActionFilter
{
    internal const int VideoBits = 8_000_000;
    private static readonly HashSet<string> Reasons = new(StringComparer.OrdinalIgnoreCase)
    {
        "VideoCodecNotSupported", "VideoRangeTypeNotSupported", "VideoBitrateNotSupported",
        "VideoResolutionNotSupported", "VideoProfileNotSupported", "VideoLevelNotSupported",
        "ContainerBitrateExceedsLimit", "InterlacedVideoNotSupported", "RefFramesNotSupported"
    };

    public Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (Plugin.Instance?.Configuration.LimitH264Conversions == true) Apply(context);
        return next();
    }

    internal static bool Confirmed(IQueryCollection query)
    {
        foreach (var field in new[] { "Static", "VideoCodec", "TranscodeReasons", "AllowVideoStreamCopy",
            "VideoBitRate", "MaxWidth", "MaxHeight" })
            if (query[field].Count > 1) return false;
        if (query.ContainsKey("LiveStreamId") || query.ContainsKey("MediaSourceLiveStreamId")
            || query.ContainsKey("Static") && !string.Equals(query["Static"], "false", StringComparison.OrdinalIgnoreCase))
            return false;
        var codec = query["VideoCodec"].ToString();
        if (codec.Length is 0 or > 256 || !codec.Split(',')[0].Trim().Equals("h264", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.Equals(query["AllowVideoStreamCopy"], "false", StringComparison.OrdinalIgnoreCase)) return true;
        var reasons = query["TranscodeReasons"].ToString();
        return reasons.Length is > 0 and <= 1024 && reasons.Split(',').Any(r => Reasons.Contains(r.Trim()));
    }

    internal static void Apply(ActionExecutingContext context)
    {
        var request = context.HttpContext.Request;
        if (!HttpMethods.IsGet(request.Method) || !request.Path.StartsWithSegments("/Videos")
            || !RemoteMediaPath.TryParse(request.Path.Value, out var path)
            || path is not { Audio: false, Kind: RemoteMediaKind.HlsMaster or RemoteMediaKind.HlsVariant or RemoteMediaKind.HlsSegment }
            || !Confirmed(request.Query)) return;

        foreach (var parameter in context.ActionDescriptor.Parameters)
        {
            if (parameter.ParameterType != typeof(int?) && parameter.ParameterType != typeof(int)) continue;
            var name = parameter.Name;
            var limit = name.ToLowerInvariant() switch
            {
                "maxwidth" => 1920,
                "maxheight" => 1080,
                "videobitrate" => VideoBits,
                _ => 0
            };
            if (limit == 0) continue;
            context.ActionArguments.TryGetValue(name, out var prior);
            if (prior is int value && value > 0 && value <= limit) continue;
            // An omitted bitrate must never be raised above a smaller,
            // implicit device or user budget chosen inside Jellyfin.
            if (limit == VideoBits && (prior is not int bits || bits <= 0)) continue;
            context.ActionArguments[name] = limit;
        }
    }
}
