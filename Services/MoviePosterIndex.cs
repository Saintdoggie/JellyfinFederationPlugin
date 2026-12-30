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
    private readonly record struct Label(CoverTitle Title, long Ticks, CoverTitle? Original, DateOnly? Premiere, bool Exact)
    {
        // A series has no comparable movie runtime. Use a separate namespace
        // for its premiere day, and never search adjacent days.
        internal long Bucket => Ticks > 0 ? Ticks / Tolerance : Premiere!.Value.DayNumber;

        internal bool Matches(Label other)
        {
            if (Math.Abs(Ticks - other.Ticks) > Tolerance
                || Premiere.HasValue && other.Premiere.HasValue && Premiere != other.Premiere) return false;
            if (Ticks == 0 && Original != null && other.Original != null && Original != other.Original) return false;
            var exact = Exact || other.Exact;
            static bool Same(CoverTitle a, CoverTitle b, bool strict) => strict ? a == b : a.SameName(b);
            return Same(Title, other.Title, exact)
                || other.Original is { } original && Same(Title, original, exact)
                || Original is { } alias && (Same(alias, other.Title, exact) || alias == other.Original);
        }
    }
    private readonly Lazy<Dictionary<(string Type, int Year, long Bucket), List<(Label Label, FederatedCacheEntry Entry)>>> _byTime;
    private readonly Lazy<Dictionary<(string Type, string Provider, string Id), List<FederatedCacheEntry>>> _byId;

    internal MoviePosterIndex(IEnumerable<FederatedCacheEntry> entries)
    {
        _byTime = new(() =>
        {
            var index = new Dictionary<(string, int, long), List<(Label, FederatedCacheEntry)>>();
            foreach (var entry in entries)
            {
                if (entry.ItemType is not ("Movie" or "Series") || WatchProviders.From(entry.Metadata.ProviderIds) == null
                    || Describe(entry) is not { } label) continue;
                var key = (entry.ItemType, label.Title.Year, label.Bucket);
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

    private static bool Placeholder(CoverTitle title)
        => title.Name is "unknown" or "untitled" or "no title" or "unknown title" or "movie" or "video" or "series" or "tv show";

    private static bool Useful(CoverTitle title)
        => !Placeholder(title) && !title.HasReleaseTokens && title.Name.Count(char.IsLetter) >= 6;

    private static Label? Describe(FederatedCacheEntry entry)
    {
        var meta = entry.Metadata;
        var series = entry.ItemType == "Series";
        var premiere = meta.PremiereDate is { Year: >= 1900 and <= 2099 } day ? DateOnly.FromDateTime(day) : (DateOnly?)null;
        // January 1 is also how a year-only date can be represented.
        if (series ? premiere is not { DayOfYear: > 1 } : meta.RunTimeTicks is not > 0) return null;
        if (premiere.HasValue && meta.ProductionYear > 0 && meta.ProductionYear != premiere.Value.Year) return null;
        var year = meta.ProductionYear > 0 ? meta.ProductionYear : premiere?.Year;
        var name = CoverTitle.Parse(meta.Name, year);
        var original = CoverTitle.Parse(meta.OriginalTitle, name?.Year ?? year);
        // Never treat two empty names as a match, or bypass a malformed
        // label, conflicting year, provider hint or edition via OriginalTitle.
        var missing = meta.Name is null or "" or "..." or "???" or "-" or "_"
            || meta.Name.Length <= 300 && meta.Name.All(c => c == ' ')
            || name is { Cut.Length: 0 } known && Placeholder(known);
        if (missing)
        {
            if (original is not { } real || !Useful(real)) return null;
            name = real;
            original = null;
        }
        if (name is not { } title || title.HasReleaseTokens || series && !Useful(title)) return null;
        var alias = original is { } alt && title.CanUseAlias(alt) && Useful(alt) ? alt : (CoverTitle?)null;
        if (series && original.HasValue && original != title && alias == null) return null;
        return new Label(title, series ? 0 : meta.RunTimeTicks!.Value, alias, premiere,
            series || missing || meta.ProductionYear is not > 0 && premiere.HasValue);
    }

    internal FederatedCacheEntry? Match(FederatedCacheEntry target)
    {
        if (target.ItemType is not ("Movie" or "Series") || target.SplitFromKey != null
            || target.SingleSource() is not { LinkedRevision: null } source) return null;
        if (CoverHint.Ids(target) is { } ids)
        {
            if (EditionIdentity.Conflicts(target.Metadata.ProviderIds, source.ProviderIds)) return null;
            return MatchById(target, ids);
        }
        if (!target.Key.StartsWith(target.MappingName, StringComparison.OrdinalIgnoreCase)
            || !target.Key.AsSpan(target.MappingName.Length).StartsWith("/raw/", StringComparison.OrdinalIgnoreCase)
            || target.Metadata.ProviderIds?.Values.Any(v => !string.IsNullOrWhiteSpace(v)) == true
            || source.ProviderIds?.Values.Any(v => !string.IsNullOrWhiteSpace(v)) == true
            || Describe(target) is not { } wanted) return null;
        FederatedCacheEntry? match = null;
        var radius = target.ItemType == "Series" ? 0 : 1;
        for (var delta = -radius; delta <= radius; delta++)
        {
            if (!_byTime.Value.TryGetValue((target.ItemType, wanted.Title.Year, wanted.Bucket + delta), out var rows)) continue;
            foreach (var (label, entry) in rows)
            {
                if (target.MappingName != entry.MappingName || entry.SplitFromKey != null
                    || !wanted.Matches(label)) continue;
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
