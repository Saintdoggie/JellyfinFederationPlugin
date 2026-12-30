using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Federation.Services;

// A dashboard read must never scan Jellyfin's image store or contact a peer.
// Keep only the counts from each library's most recent completed pass.
internal sealed record LibraryCovers(string Library, int Checked, int Matched, int Online, int Wide, int Missing)
{
    internal static LibraryCovers Count(string library, List<(BaseItem Item, FederatedCacheEntry Entry)> rows)
    {
        int total = 0, matched = 0, online = 0, wide = 0, missing = 0;
        foreach (var (item, entry) in rows)
        {
            if (entry.ItemType is not ("Movie" or "Series")) continue;
            total++;
            var marker = item.GetProviderId(FederationArtworkService.PrimaryImageTagProviderId);
            if (marker == "placeholder:1" || !item.HasImage(ImageType.Primary, 0))
            {
                missing++;
                continue;
            }

            if (string.IsNullOrEmpty(marker)) continue;
            // Manual replacements can retain a provider ID. Check stamps
            // only for images counted in one of the special categories.
            if (marker.StartsWith("matched:", StringComparison.Ordinal))
            {
                if (!FederationArtworkService.PersonalArt(item)) matched++;
            }
            else if (marker.StartsWith("tmdb:", StringComparison.Ordinal))
            {
                if (!FederationArtworkService.PersonalArt(item)) online++;
            }
            else if (entry.SingleSource() is { PrimaryImageAspectRatio: >= 1 } source
                && marker.StartsWith($"{source.ServerId}:{source.RemoteItemId:N}:", StringComparison.Ordinal)
                && !FederationArtworkService.PersonalArt(item)) wide++;
        }
        return new(library, total, matched, online, wide, missing);
    }
}

public partial class FederationItemPersistenceService
{
    private readonly Dictionary<string, LibraryCovers> _coverReports = new(StringComparer.OrdinalIgnoreCase);

    private void PublishCovers(LibraryCovers report)
    {
        lock (_coverReports)
        {
            if (report.Checked > 0) _coverReports[report.Library] = report;
            else _coverReports.Remove(report.Library);
        }
    }

    internal LibraryCovers[] CoverReports(PluginConfiguration? config)
    {
        var enabled = (config?.LibraryMappings ?? []).Where(m => m.Enabled)
            .Select(m => m.LocalLibraryName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        lock (_coverReports)
        {
            foreach (var key in _coverReports.Keys.Where(k => !enabled.Contains(k)).ToArray()) _coverReports.Remove(key);
            return _coverReports.Values.OrderBy(row => row.Library, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }
}
