using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>
/// Map virtual children onto unique, real parents in this same Jellyfin library.
/// Never modify a native item, reparent across library permissions, or infer the
/// show from an episode title, number or an episode-level provider id.
/// </summary>
internal sealed class EpisodeUnion
{
    private readonly HashSet<string> _covered = new();
    private readonly Dictionary<string, Series> _series = new();
    private readonly Dictionary<string, Guid> _seasons = new();

    internal EpisodeUnion(List<FederatedCacheEntry> desired, List<BaseItem> children, List<string> providers)
    {
        if (providers.Count == 0 || !desired.Any(e => e.ItemType == "Series")) return;
        var local = children.Where(i => !i.IsVirtualItem && FederationLibraryManager.GetFederationKey(i) == null).ToList();
        var shows = local.OfType<Series>().Where(s => s.Id != Guid.Empty && !string.IsNullOrWhiteSpace(s.PresentationUniqueKey))
            .SelectMany(s => Keys(s.ProviderIds).Select(k => (k, s))).ToLookup(pair => pair.k, pair => pair.s, StringComparer.OrdinalIgnoreCase);
        var seasons = local.OfType<Season>().Where(s => s.Id != Guid.Empty).ToLookup(s => (s.SeriesId, s.IndexNumber));
        var episodes = local.OfType<Episode>().ToLookup(e => (e.SeriesId, e.ParentIndexNumber, e.IndexNumber));
        foreach (var show in desired.Where(e => e.ItemType == "Series"))
        {
            var sources = show.GetSourcesSnapshot();
            var owners = sources.SelectMany(s => Keys(s.ProviderIds ?? show.Metadata.ProviderIds))
                .SelectMany(k => shows[k]).DistinctBy(s => s.Id).Take(2).ToArray();
            if (owners.Length != 1 || sources.Any(s =>
                EditionIdentity.Conflicts(owners[0].ProviderIds, s.ProviderIds ?? show.Metadata.ProviderIds))) continue;
            _covered.Add(show.Key);
            _series[show.Key] = owners[0];
        }
        foreach (var season in desired.Where(e => e.ItemType == "Season"))
        {
            if (season.ParentKey == null || !_series.TryGetValue(season.ParentKey, out var owner)) continue;
            _series[season.Key] = owner;
            if (season.Metadata.IndexNumber is not >= 0) continue;
            var parents = seasons[(owner.Id, season.Metadata.IndexNumber)].Take(2).ToArray();
            if (parents.Length != 1) continue;
            _covered.Add(season.Key);
            _seasons[season.Key] = parents[0].Id;
        }
        foreach (var ep in desired.Where(e => e.ItemType == "Episode"))
        {
            var m = ep.Metadata;
            if (ep.ParentKey == null || !_series.TryGetValue(ep.ParentKey, out var owner)
                || m.ParentIndexNumber is not >= 0 || m.IndexNumber is not > 0) continue;
            if (episodes[(owner.Id, m.ParentIndexNumber, m.IndexNumber)].Any(e =>
                (e.IndexNumberEnd ?? e.IndexNumber) == (m.IndexNumberEnd ?? m.IndexNumber)
                && !EditionIdentity.Conflicts(e.ProviderIds, m.ProviderIds)
                && EditionIdentity.SameTimeline(e.Name, e.RunTimeTicks, m.Name, m.RunTimeTicks))) _covered.Add(ep.Key);
        }

        IEnumerable<string> Keys(IReadOnlyDictionary<string, string>? ids)
        {
            foreach (var key in providers)
                if (FederationLibraryManager.TryGetProviderId(ids, key, out var id) && !string.IsNullOrWhiteSpace(id)) yield return key + ":" + id;
        }
    }

    internal bool Covered(string key) => _covered.Contains(key);

    internal bool Attach(BaseItem item, FederatedCacheEntry entry, Guid parent, Guid? fallbackSeries = null)
    {
        var key = entry.ParentKey ?? string.Empty;
        var owner = _series.GetValueOrDefault(key);
        if (item is Season season)
        {
            var id = owner?.Id ?? parent;
            var presentation = owner?.PresentationUniqueKey ?? id.ToString("N");
            if (item.ParentId == id && season.SeriesId == id && season.SeriesPresentationUniqueKey == presentation) return false;
            item.ParentId = season.SeriesId = id;
            season.SeriesPresentationUniqueKey = presentation;
        }
        else if (item is Episode ep)
        {
            var id = owner?.Id ?? fallbackSeries ?? ep.SeriesId;
            var presentation = owner?.PresentationUniqueKey ?? id.ToString("N");
            var seasonId = _seasons.GetValueOrDefault(key, parent);
            if (item.ParentId == seasonId && ep.SeasonId == seasonId && ep.SeriesId == id && ep.SeriesPresentationUniqueKey == presentation) return false;
            item.ParentId = ep.SeasonId = seasonId;
            ep.SeriesId = id;
            ep.SeriesPresentationUniqueKey = presentation;
        }
        else return false;
        return true;
    }
}
