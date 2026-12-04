using System;
using System.Collections.Generic;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Client-facing URL for the original bytes of a proxied federated source.
    /// The actual server-side source must keep its internal URL for ffmpeg.
    /// </summary>
    internal static class NativeClientPlaybackPath
    {
        private const string StaticFallbackKey = "Federation.NativeStaticFallback";

        internal static void MarkStaticFallback(HttpContext context, string sourceId)
        {
            if (!context.Items.TryGetValue(StaticFallbackKey, out var raw) || raw is not HashSet<string> ids)
            {
                ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                context.Items[StaticFallbackKey] = ids;
            }

            ids.Add(sourceId);
        }

        internal static void Rewrite(HttpRequest request, IEnumerable<MediaSourceInfo>? sources, Guid? itemId = null)
        {
            if (sources == null || !request.Host.HasValue
                || (request.Scheme != "http" && request.Scheme != "https"))
            {
                return;
            }

            foreach (var source in sources)
            {
                if (source == null || !source.SupportsDirectPlay
                    || source.Protocol != MediaProtocol.Http
                    || !Uri.TryCreate(source.Path, UriKind.Absolute, out var path)
                    || (path.Scheme != "http" && path.Scheme != "https"))
                {
                    continue;
                }

                var playerBase = request.Scheme + "://" + request.Host.ToUriComponent()
                    + request.PathBase.ToUriComponent().TrimEnd('/');
                if (source.IsRemote)
                {
                    // The server resolves this exact source ID again and fetches
                    // the peer's original itself. The player authenticates as
                    // usual; no private peer address or new credential is sent.
                    if (itemId.HasValue
                        && request.HttpContext.Items.TryGetValue(StaticFallbackKey, out var marker)
                        && marker is HashSet<string> ids && ids.Contains(source.Id))
                    {
                        source.Path = playerBase + $"/Videos/{itemId.Value:N}/stream?Static=true&MediaSourceId={Uri.EscapeDataString(source.Id)}";
                        source.IsRemote = false;
                    }
                    continue;
                }

                // Only the plugin's signed original-file relay; never rewrite an
                // arbitrary external/local source, a sound-help ticket or a
                // peer's DirectStream address. InternalServerUrl may have a base
                // path, so use the known gateway suffix.
                if (!path.AbsolutePath.EndsWith("/Plugins/Federation/Stream", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var query = QueryHelpers.ParseQuery(path.Query);
                if (!query.ContainsKey("serverId") || !query.ContainsKey("itemId") || !query.ContainsKey("sig"))
                {
                    continue;
                }

                // Jellyfin has already applied its trusted-proxy settings to the
                // request. Never read forwarding headers ourselves, and retain
                // the exact item/user/purpose signature and all query parameters.
                source.Path = playerBase + "/Plugins/Federation/Stream" + path.Query;
            }
        }
    }
}
