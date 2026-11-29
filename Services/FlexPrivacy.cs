using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Federation.Configuration;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>Private account sources have no public address or upstream identity.</summary>
internal static class FlexPrivacy
{
    public static string Alias(string? id) => Guid.TryParse(id, out var guid)
        ? "Flex " + guid.ToString("N")[..8]
        : "Flex server";

    public static bool IsFlex(RemoteServer? server) => server?.Kind == ServerKind.JellyfinAccount;

    public static bool MayIntroduce(RemoteServer server) => server.Enabled && !server.IsThroughLink && !IsFlex(server);

    /// <summary>Resolve only an exact saved origin and base path; never send a credential to a redirect.</summary>
    public static RemoteServer? FindUpstream(string url, IEnumerable<RemoteServer>? servers)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var target)) return null;
        return servers?.Where(IsFlex).FirstOrDefault(s =>
            Uri.TryCreate(s.Url, UriKind.Absolute, out var origin)
            && string.Equals(origin.GetLeftPart(UriPartial.Authority), target.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)
            && IsNativeStreamPath(target.AbsolutePath, origin.AbsolutePath));
    }

    private static bool IsNativeStreamPath(string target, string basePath)
    {
        var prefix = basePath.TrimEnd('/') + "/Videos/";
        if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var parts = target[prefix.Length..].Split('/');
        return parts.Length == 2 && Guid.TryParse(parts[0], out _) && parts[1].Equals("stream", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsPrivateHost(string url, IEnumerable<RemoteServer>? servers)
        => Uri.TryCreate(url, UriKind.Absolute, out var target)
            && servers?.Any(s => IsFlex(s) && Uri.TryCreate(s.Url, UriKind.Absolute, out var origin)
                && string.Equals(origin.IdnHost, target.IdnHost, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>Flex passes original media bytes, not upstream HTML, manifests, or redirect pages.</summary>
    public static bool IsRawMedia(string? mediaType)
        => mediaType != null && (mediaType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase)
            || (mediaType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) || mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                && !mediaType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase));
}
