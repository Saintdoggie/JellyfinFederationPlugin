using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Jellyfin.Plugin.Federation.Services;

// One reconciliation only. Do not build either index unless a cover actually needs repair.
internal sealed class MoviePosterIndex
{
    private int _onlineLookups;
    private readonly Lazy<System.Diagnostics.Stopwatch> _lookupWindow = new(System.Diagnostics.Stopwatch.StartNew);
    internal TimeSpan RemainingLookupTime => TimeSpan.FromSeconds(12) - _lookupWindow.Value.Elapsed;
    // Bound optional external work on a first import. Further titles get
    // their turn on later syncs as repaired covers and recent misses skip it.
    internal bool TryReserveLookup() => Interlocked.Increment(ref _onlineLookups) <= 32 && RemainingLookupTime > TimeSpan.Zero;

    private const long Tolerance = TimeSpan.TicksPerSecond * 5;
    private readonly record struct Label(CoverTitle Title, long Ticks, CoverTitle? Original);
    private readonly Lazy<Dictionary<(int Year, long Bucket), List<(Label Label, FederatedCacheEntry Entry)>>> _byTime;
    private readonly Lazy<Dictionary<(string Type, string Provider, string Id), List<FederatedCacheEntry>>> _byId;

    internal MoviePosterIndex(IEnumerable<FederatedCacheEntry> entries)
    {
        _byTime = new(() =>
        {
            var index = new Dictionary<(int, long), List<(Label, FederatedCacheEntry)>>();
            foreach (var entry in entries)
            {
                if (entry.ItemType != "Movie" || WatchProviders.From(entry.Metadata.ProviderIds) == null
                    || Describe(entry) is not { } label) continue;
                var key = (label.Title.Year, label.Ticks / Tolerance);
                if (!index.TryGetValue(key, out var rows)) index[key] = rows = new();
                rows.Add((label, entry));
            }
            return index;
        });
        _byId = new(() =>
        {
            var index = new Dictionary<(string, string, string), List<FederatedCacheEntry>>();
            foreach (var entry in entries)
            {
                if (entry.ItemType is not ("Movie" or "Series") || WatchProviders.From(entry.Metadata.ProviderIds) is not { } ids) continue;
                foreach (var (provider, id) in ids.Keys())
                {
                    var key = (entry.ItemType, provider, id);
                    if (!index.TryGetValue(key, out var rows)) index[key] = rows = new();
                    rows.Add(entry);
                }
            }
            return index;
        });
    }

    private static Label? Describe(FederatedCacheEntry entry)
    {
        var meta = entry.Metadata;
        if (meta.RunTimeTicks is not > 0 || CoverTitle.Parse(meta.Name, meta.ProductionYear) is not { } title) return null;
        var original = CoverTitle.Parse(meta.OriginalTitle, title.Year);
        return new Label(title, meta.RunTimeTicks.Value, original is { } alias && title.CanUseAlias(alias) ? alias : null);
    }

    internal FederatedCacheEntry? Match(FederatedCacheEntry target)
    {
        if (target.ItemType is not ("Movie" or "Series") || target.SplitFromKey != null
            || target.SingleSource() is not { LinkedRevision: null } source) return null;
        if (WatchProviders.From(target.Metadata.ProviderIds) is { } ids)
        {
            if (EditionIdentity.Conflicts(target.Metadata.ProviderIds, source.ProviderIds)) return null;
            return MatchById(target, ids);
        }
        if (!MovieIdentity.Untagged(target) || source.ProviderIds?.Values.Any(v => !string.IsNullOrWhiteSpace(v)) == true
            || Describe(target) is not { } wanted) return null;
        FederatedCacheEntry? match = null;
        for (long delta = -1; delta <= 1; delta++)
        {
            if (!_byTime.Value.TryGetValue((wanted.Title.Year, wanted.Ticks / Tolerance + delta), out var rows)) continue;
            foreach (var (label, entry) in rows)
            {
                if (target.MappingName != entry.MappingName || entry.SplitFromKey != null
                    || Math.Abs(wanted.Ticks - label.Ticks) > Tolerance
                    || !(wanted.Title.SameName(label.Title)
                         || label.Original is { } original && wanted.Title.SameName(original)
                         || wanted.Original is { } alias && alias.SameName(label.Title))) continue;
                if (match != null || Describe(entry) != label || WatchProviders.From(entry.Metadata.ProviderIds) == null) return null;
                match = entry;
            }
        }
        return match;
    }

    private FederatedCacheEntry? MatchById(FederatedCacheEntry target, WatchProviders ids)
    {
        FederatedCacheEntry? match = null;
        foreach (var (provider, id) in ids.Keys())
        {
            if (!_byId.Value.TryGetValue((target.ItemType, provider, id), out var rows)) continue;
            foreach (var entry in rows)
            {
                if (entry.Key == target.Key || entry.MappingName != target.MappingName || entry.SplitFromKey != null || entry == match) continue;
                var left = target.Metadata;
                var right = entry.Metadata;
                if (!ids.Matches(WatchProviders.From(right.ProviderIds))
                    || left.ProductionYear > 0 && right.ProductionYear > 0 && left.ProductionYear != right.ProductionYear
                    || !EditionIdentity.Compatible(left.Name, right.Name)
                    || target.ItemType == "Movie" && left.RunTimeTicks > 0 && right.RunTimeTicks > 0
                        && Math.Abs(left.RunTimeTicks.Value - right.RunTimeTicks.Value) > Tolerance) continue;
                if (match != null) return null;
                match = entry;
            }
        }
        return match;
    }
}
