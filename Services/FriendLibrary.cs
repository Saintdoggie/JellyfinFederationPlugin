using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Federation.Services;

// Inspired by the library comparison in Jellyswarrm's proxy package.
// See Jellyswarrm-MIT.txt for attribution and license.
internal static class FriendLibrary
{
    internal static bool Direct(RemoteServer s) => s.Enabled && s.Kind == ServerKind.Jellyfin
        && !s.Linked && !s.IsThroughLink && !string.IsNullOrWhiteSpace(s.Id);

    internal sealed record Totals(int Movies, int Shows, int Shared, Row[] Friends);
    internal sealed record Row(string ServerId)
    {
        public int Movies { get; set; }
        public int Shows { get; set; }
        public int Exclusive { get; set; }
        public int Movies4K { get; set; }
        public int KnownResolution { get; set; }
    }

    // Count library cards, not every entry in the import cache. A suppressed
    // raw copy or a title merged into a local card has no separate card here.
    internal static Totals Count(PluginConfiguration config, FederationItemCache cache,
        ILibraryManager library, Func<FederatedCacheEntry, Guid> itemId, CancellationToken token)
    {
        var rows = config.RemoteServers.Where(Direct).Select(s => s.Id)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(id => id, id => new Row(id), StringComparer.OrdinalIgnoreCase);
        if (rows.Count == 0) return new(0, 0, 0, []);
        var cards = library.GetItemIds(new InternalItemsQuery
        {
            Recursive = true, Tags = [FederationLocalOnlyItemsFilter.Marker],
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series]
        }).ToHashSet();
        var hidden = new HashSet<string>(config.HiddenFederatedItemIds, StringComparer.OrdinalIgnoreCase);
        bool Visible(FederatedCacheEntry e) => !hidden.Contains(e.Key)
            && (e.SplitFromKey == null || !hidden.Contains(e.SplitFromKey));

        int movies = 0, shows = 0, shared = 0;
        foreach (var card in cache.GetAllEntries())
        {
            token.ThrowIfCancellationRequested();
            if (card.ItemType is not ("Movie" or "Series") || !Visible(card) || !cards.Remove(itemId(card))) continue;
            var entry = cache.GetEntryByKey(card.Key, Visible);
            if (entry == null) continue;
            var hosts = entry.GetSourcesSnapshot().Where(s => rows.ContainsKey(s.ServerId))
                .GroupBy(s => s.ServerId, StringComparer.OrdinalIgnoreCase).ToArray();
            if (hosts.Length == 0) continue;
            if (hosts.Length > 1) shared++;
            if (card.ItemType == "Movie") movies++;
            else shows++;
            foreach (var host in hosts)
            {
                var row = rows[host.Key];
                if (hosts.Length == 1) row.Exclusive++;
                if (card.ItemType == "Series") { row.Shows++; continue; }
                row.Movies++;
                var resolution = host.Where(s => s.HasCurrentMediaStreams)
                    .SelectMany(s => s.MediaStreams ?? [])
                    .Where(track => track.Type == MediaStreamType.Video && !track.IsExternal)
                    .Select(track => track.Width >= 3840 || track.Height >= 2160 ? 2
                        : track.Width > 0 || track.Height > 0 ? 1 : 0)
                    .DefaultIfEmpty().Max();
                if (resolution > 0) row.KnownResolution++;
                if (resolution == 2) row.Movies4K++;
            }
        }
        return new(movies, shows, shared, rows.Values.OrderByDescending(r => r.Exclusive).ToArray());
    }
}
