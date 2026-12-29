using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Federation.Services;

// Reconciliation-only hints for missing movie art. Never feed a title
// approximation into deduplication, playback, grants, or watch history.
internal sealed class MoviePosterIndex
{
    private const long Bucket = TimeSpan.TicksPerSecond * 5;
    private readonly Dictionary<(int Year, long Bucket), List<(Label Label, FederatedCacheEntry Entry)>> _byTime = new();
    private readonly record struct Label(string Name, int Year, long Ticks, string Cut);
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking;
    private static readonly Regex Extension = new(@"\.(mkv|mp4|m4v|avi|webm|mov)$", Options);
    private static readonly Regex Release = new(
        @"^(?<name>.+?)\s+(?:\[|\()?(?<year>(?:19|20)\d{2})(?:\]|\))?(?:\s+(?:2160p|1080p|720p|4k|uhd|web dl|webdl|webrip|blu ray|bluray|remux|hdr10?|hdr|dv|sdr|h264|h265|x264|x265|hevc|av1|aac|dts|truehd|atmos|ddp|5 1|7 1))+$", Options);

    private static Label? Describe(FederatedCacheEntry entry)
    {
        var meta = entry.Metadata;
        if (entry.ItemType != "Movie" || meta.Name is not { Length: > 0 and <= 300 } name
            || meta.RunTimeTicks is not > 0) return null;
        var id = MovieIdentity.From(Extension.Replace(name.Trim(), ""), meta.ProductionYear, meta.RunTimeTicks);
        var title = id.Title;
        var year = id.Year;
        var release = Release.Match(title);
        if (release.Success)
        {
            year = int.Parse(release.Groups["year"].Value, System.Globalization.CultureInfo.InvariantCulture);
            title = release.Groups["name"].Value.Trim();
        }
        if (year is not (>= 1900 and <= 2099) || (meta.ProductionYear > 0 && meta.ProductionYear != year)) return null;
        title = title.Replace("’", "", StringComparison.Ordinal).Replace("'", "", StringComparison.Ordinal);
        return title.Length == 0 ? null : new Label(title, year.Value, id.Ticks, id.Cut);
    }

    private static bool SameName(string left, string right)
    {
        if (left == right) return true;
        // A single transposition or one letter out of place in one long
        // word. Preserve word boundaries, numerals and short qualifiers.
        if (left.Length < 10 || right.Length < 10 || Math.Abs(left.Length - right.Length) > 1) return false;
        var a = left.Split(' ');
        var b = right.Split(' ');
        if (a.Length != b.Length) return false;
        bool changed = false;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] == b[i]) continue;
            if (changed || a[i].Length < 6 || b[i].Length < 6 || !a[i].All(char.IsLetter) || !b[i].All(char.IsLetter))
                return false;
            changed = true;
            var x = a[i].AsSpan();
            var y = b[i].AsSpan();
            int common = x.CommonPrefixLength(y);
            x = x[common..];
            y = y[common..];
            if (x.Length != y.Length)
                return (x.Length > y.Length ? x[1..].SequenceEqual(y) : y[1..].SequenceEqual(x))
                    && a.Skip(i + 1).SequenceEqual(b.Skip(i + 1));
            if (!x[1..].SequenceEqual(y[1..])
                && !(x.Length >= 2 && x[0] == y[1] && x[1] == y[0] && x[2..].SequenceEqual(y[2..]))) return false;
        }
        return changed;
    }

    internal static bool NeedsMatch(FederatedCacheEntry entry) => MovieIdentity.Untagged(entry)
        && string.IsNullOrEmpty(entry.Metadata.PrimaryImageTag)
        && entry.GetSourcesSnapshot() is [var own] && string.IsNullOrEmpty(own.PrimaryImageTag)
        && own.LinkedRevision == null && WatchProviders.From(own.ProviderIds) == null;

    internal MoviePosterIndex(IEnumerable<FederatedCacheEntry> movies)
    {
        foreach (var entry in movies)
        {
            if (entry.ItemType != "Movie" || WatchProviders.From(entry.Metadata.ProviderIds) == null
                || Describe(entry) is not { } label) continue;
            var key = (label.Year, label.Ticks / Bucket);
            if (!_byTime.TryGetValue(key, out var rows)) _byTime[key] = rows = new();
            rows.Add((label, entry));
        }
    }

    internal FederatedCacheEntry? Match(FederatedCacheEntry target)
    {
        if (!NeedsMatch(target) || Describe(target) is not { } wanted) return null;
        FederatedCacheEntry? match = null;
        for (long delta = -1; delta <= 1; delta++)
        {
            if (!_byTime.TryGetValue((wanted.Year, wanted.Ticks / Bucket + delta), out var rows)) continue;
            foreach (var (label, entry) in rows)
            {
                if (target.MappingName != entry.MappingName || wanted.Cut != label.Cut
                    || Math.Abs(wanted.Ticks - label.Ticks) > Bucket || !SameName(wanted.Name, label.Name)) continue;
                if (match != null) return null;
                if (Describe(entry) != label || WatchProviders.From(entry.Metadata.ProviderIds) == null) return null;
                match = entry;
            }
        }
        return match;
    }
}
