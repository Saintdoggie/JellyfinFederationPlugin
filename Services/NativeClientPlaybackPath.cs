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
        private static readonly object AndroidOriginals = new();

        // Check the exact path without recording a speculative winner.
        internal static bool AndroidOriginalSupported(HttpRequest request, string? client, string path)
            => NativeClientCapabilities.UsesAndroidStaticVideo(request, client)
                && request.Host.HasValue && Uri.TryCreate(path, UriKind.Absolute, out var uri)
                && string.Equals(uri.Scheme, request.Scheme, StringComparison.OrdinalIgnoreCase)
                && uri.AbsolutePath.Contains("/Plugins/Federation/DirectStream/", StringComparison.OrdinalIgnoreCase)
                && !QueryHelpers.ParseQuery(uri.Query).ContainsKey("capMbps");

        // Record only a Direct-mode original selected by the provider in this
        // PlaybackInfo request. Leave the server-side HTTP source intact.
        internal static bool TryAndroidOriginal(HttpContext context, string? client, string id, string path)
        {
            if (!Guid.TryParse(id, out _) || !AndroidOriginalSupported(context.Request, client, path)) return false;

            if (context.Items[AndroidOriginals] is not Dictionary<string, string> originals)
            {
                originals = new(StringComparer.OrdinalIgnoreCase);
                context.Items[AndroidOriginals] = originals;
            }
            originals[id] = path;
            return true;
        }

        private static readonly object WebOriginals = new();

        internal static void MarkWebOriginal(HttpContext context, string id, string path)
        {
            if (context.Items[WebOriginals] is not Dictionary<string, string> originals)
            {
                originals = new(StringComparer.OrdinalIgnoreCase);
                context.Items[WebOriginals] = originals;
            }
            originals[id] = path;
        }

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

        internal static void Rewrite(HttpRequest request, IEnumerable<MediaSourceInfo>? sources, Guid? itemId = null, string? playSessionId = null)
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
                // Web 12 reads the play session from the URL when it reports
                // playback. Keep that ID in a browser-only fragment so it
                // reaches neither the owner's gateway nor the signed query.
                var webSession = source.Id != null && Guid.TryParseExact(playSessionId, "N", out _)
                    && request.HttpContext.Items[WebOriginals] is Dictionary<string, string> web
                    && web.TryGetValue(source.Id, out var selected) && selected == source.Path
                    && path.Fragment.Length == 0 && !QueryHelpers.ParseQuery(path.Query).ContainsKey("PlaySessionId")
                    ? "#?PlaySessionId=" + playSessionId : string.Empty;
                if (source.IsRemote)
                {
                    if (webSession.Length != 0)
                    {
                        source.Path += webSession;
                        continue;
                    }

                    // Jellyfin has already applied its codec, bitrate, subtitle
                    // and playback policy checks. Only rewrite surviving originals.
                    // Android builds /Videos/.../stream from the item and source
                    // IDs for File, so the static redirect filter can authorize
                    // the viewer again and direct the player to the owner.
                    if (itemId.HasValue && source.Id != null
                        && request.HttpContext.Items[AndroidOriginals] is Dictionary<string, string> originals
                        && originals.TryGetValue(source.Id, out var original) && source.Path == original)
                    {
                        source.Protocol = MediaProtocol.File;
                        source.IsRemote = false;
                        source.Path = playerBase + $"/Videos/{itemId.Value:N}/stream?Static=true&MediaSourceId={Uri.EscapeDataString(source.Id)}";
                        continue;
                    }

                    // The server resolves this exact source ID again and fetches
                    // the peer's original itself. The player authenticates as
                    // usual; no private peer address or new credential is sent.
                    if (itemId.HasValue && source.Id != null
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
                source.Path = playerBase + "/Plugins/Federation/Stream" + path.Query + webSession;
            }
        }
    }
}
