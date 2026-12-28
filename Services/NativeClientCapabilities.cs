using System;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>Native client identity and transport capabilities, not a codec blacklist.</summary>
    public static class NativeClientCapabilities
    {
        public static (string Client, string Device) Identify(HttpRequest? request, AuthorizationInfo? info)
        {
            var authorization = request?.Headers.Authorization.ToString();
            var client = First(info?.Client, Header(request, "X-Emby-Client"), Value(authorization, "Client"));
            var device = First(info?.Device, Header(request, "X-Emby-Device-Name"), Value(authorization, "Device"));
            return (client, device);
        }

        public static bool SupportsRawHttpDirectPlay(HttpRequest? request, string? client, string? device)
        {
            if (IsDesktopShell(client))
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(client)
                || request?.Headers.Origin.Count > 0
                || (request?.Headers.UserAgent.ToString().StartsWith("Mozilla/", StringComparison.Ordinal) == true
                    && !IsMoonfinNativeAgent(request, client)))
            {
                return false;
            }

            var app = client.Trim().ToLowerInvariant();
            if (app.Contains("web", StringComparison.Ordinal)
                || app.Contains("browser", StringComparison.Ordinal)
                || app.Contains("chrome", StringComparison.Ordinal)
                || app.Contains("firefox", StringComparison.Ordinal)
                || app == "android"
                || app == "moonfin on github"
                || IsAndroidPhoneApp(app))
            {
                return false;
            }

            return true;
        }

        // The integrated Android player constructs an authenticated static
        // request for File sources. Its HTTP branch instead forces HLS.
        internal static bool UsesAndroidStaticVideo(HttpRequest request, string? client)
        {
            var app = client?.Trim();
            return (string.Equals(app, "Jellyfin Android", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(app, "Jellyfin for Android", StringComparison.OrdinalIgnoreCase))
                && request.Headers.Origin.Count == 0
                && !request.Headers.UserAgent.ToString().StartsWith("Mozilla/", StringComparison.OrdinalIgnoreCase);
        }

        // Moonfin uses this compatibility agent for native API traffic, including
        // TV playback. Match both its declared native client and its exact agent
        // form; browser requests with an Origin still take the browser path.
        internal static bool IsMoonfinNativeAgent(HttpRequest? request, string? client)
        {
            var app = client?.Trim() ?? string.Empty;
            return app.StartsWith("Moonfin", StringComparison.OrdinalIgnoreCase)
                && SupportsServerStaticFallback(app)
                && request?.Headers.Origin.Count == 0
                && System.Text.RegularExpressions.Regex.IsMatch(request.Headers.UserAgent.ToString(),
                    @"^Mozilla/5\.0 \(compatible; Moonfin/[A-Za-z0-9.\-+_]{1,32}\)$");
        }

        /// <summary>
        /// Clients whose native resolver opens Jellyfin's authenticated static
        /// video endpoint when a remote HTTP address cannot be reached. This is
        /// a transport feature, not a claim about HDR or audio support.
        /// </summary>
        internal static bool SupportsServerStaticFallback(string? client)
        {
            var app = client?.Trim() ?? string.Empty;
            return app.Equals("Findroid", StringComparison.OrdinalIgnoreCase)
                || app.Equals("Moonfin", StringComparison.OrdinalIgnoreCase)
                || app.Equals("Moonfin for Android TV", StringComparison.OrdinalIgnoreCase)
                || app.Equals("Moonfin for Android", StringComparison.OrdinalIgnoreCase)
                || app.Equals("Moonfin for tvOS", StringComparison.OrdinalIgnoreCase)
                || app.Equals("Moonfin for iOS", StringComparison.OrdinalIgnoreCase)
                || app.Equals("Moonfin for macOS", StringComparison.OrdinalIgnoreCase)
                || app.Equals("Moonfin for Windows", StringComparison.OrdinalIgnoreCase)
                || app.Equals("Moonfin for Linux", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The Jellyfin phone/tablet app for Android. Its player hands a direct-play
        /// Http source to an HLS-only reader, which rejects an ordinary file, so it
        /// uses static video requests for eligible originals. Android TV is a different player:
        /// it opens the source's own address as an ordinary file, which is what lets
        /// a TV fetch a friend's original straight from the friend's server.
        /// </summary>
        private static bool IsAndroidPhoneApp(string app)
            => app.Contains("jellyfin", StringComparison.Ordinal)
                && app.Contains("android", StringComparison.Ordinal)
                && !app.Contains("tv", StringComparison.Ordinal);

        /// <summary>
        /// The Jellyfin desktop app: the web interface in a shell whose own player
        /// (mpv) opens a source's address as an ordinary file and plays what a
        /// browser cannot. It sends a browser's headers, so it is known by name.
        /// </summary>
        private static bool IsDesktopShell(string? client)
        {
            var app = client?.Trim() ?? string.Empty;
            return app.StartsWith("Jellyfin Desktop", StringComparison.OrdinalIgnoreCase)
                || app.StartsWith("Jellyfin Media Player", StringComparison.OrdinalIgnoreCase);
        }

        private static string Header(HttpRequest? request, string name)
            => request?.Headers.TryGetValue(name, out var value) == true ? value.ToString() : string.Empty;

        private static string Value(string? authorization, string name)
        {
            if (string.IsNullOrEmpty(authorization))
            {
                return string.Empty;
            }

            var marker = name + "=\"";
            var start = authorization.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                return string.Empty;
            }

            start += marker.Length;
            var end = authorization.IndexOf('"', start);
            return end > start ? authorization.Substring(start, end - start) : string.Empty;
        }

        private static string First(params string?[] values)
        {
            foreach (var value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value.Trim();
                }
            }

            return string.Empty;
        }
    }
}
