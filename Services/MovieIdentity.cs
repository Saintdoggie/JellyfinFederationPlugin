using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>Conservative fallback only for untagged movies. Never erase sequel numbers.</summary>
internal readonly record struct MovieIdentity(string Title, int? Year, long Ticks, bool DiscLabel, bool ExplicitYear)
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Suffix = new(
        @"(?: (?:t[0-9]{2}|b[0-9]{1,2}|[chx][0-9]{1,2} t[0-9]{2}|md[0-9]|fpl mainfeature|"
        + @"[0-9]{1,3}(?:st|nd|rd|th) anniversary edition|\(widescreen\)|\(live action\)|\(theatrical\)|"
        + @"theatrical(?: cut)?|extended(?: cut)?|\(extended cut\)|\(special edition\)|[a-z]{2,4}(?: \+ [a-z]{2,4})+ audio))+$", Options);
    private static readonly Regex YearSuffix = new(@" (?:\[(?<y>(?:19|20)[0-9]{2})\]|\((?<y>(?:19|20)[0-9]{2})\))$", Options);
    private static readonly Regex CollectionPrefix = new(@"^\d{2}\s+[-–]\s+", Options);
    private static readonly Regex StudioPrefix = new(@"^marvel['’]s\s+", Options);
    private static readonly Regex Separators = new(@"[\s_.:–-]+", RegexOptions.NonBacktracking);

    internal static MovieIdentity From(string? name, int? year, long? ticks)
    {
        var raw = name?.Trim() ?? string.Empty;
        var text = Separators.Replace(raw.Replace("&", " and ", StringComparison.Ordinal), " ").Trim();
        var stripped = Suffix.Replace(text, string.Empty);
        var dated = YearSuffix.Match(stripped);
        if (dated.Success)
        {
            // A bracketed release year is evidence; bare numbers can be sequels.
            year = int.Parse(dated.Groups["y"].Value, System.Globalization.CultureInfo.InvariantCulture);
            stripped = stripped[..dated.Index];
            if (CollectionPrefix.IsMatch(raw)) stripped = stripped.Length > 3 ? stripped[3..] : string.Empty;
        }
        var title = StudioPrefix.Replace(stripped, string.Empty).Trim();
        return new(title.ToLowerInvariant(), year, ticks ?? 0, title != text, dated.Success);
    }

    internal static MovieIdentity From(FederatedItemMetadata m) => From(m.Name, m.ProductionYear, m.RunTimeTicks);

    internal bool Matches(MovieIdentity other)
    {
        if (Title.Length == 0 || Title != other.Title || Ticks <= 0 || other.Ticks <= 0) return false;
        bool sameYear = Year > 0 && Year == other.Year;
        if (!sameYear && (ExplicitYear || other.ExplicitYear || !(DiscLabel || other.DiscLabel))) return false;
        int tolerance = sameYear && (ExplicitYear || other.ExplicitYear) ? 90 : 30;
        return Math.Abs(Ticks - other.Ticks) <= TimeSpan.FromSeconds(tolerance).Ticks;
    }

    internal static bool Untagged(FederatedCacheEntry entry) => entry.ItemType == "Movie"
        && entry.Key.StartsWith(entry.MappingName + "/raw/", StringComparison.OrdinalIgnoreCase)
        && entry.Metadata.ProviderIds?.Values.Any(v => !string.IsNullOrWhiteSpace(v)) != true;
}

// Built once per local scan. Both persistence and version offers must agree on the owner.
internal sealed class LocalMovieMatches
{
    private readonly Dictionary<string, List<(MovieIdentity Identity, Guid Id)>> _movies = new();

    internal void Add(MediaBrowser.Controller.Entities.Movies.Movie movie)
    {
        var identity = MovieIdentity.From(movie.Name, movie.ProductionYear, movie.RunTimeTicks);
        if (!_movies.TryGetValue(identity.Title, out var list)) _movies[identity.Title] = list = new();
        list.Add((identity, movie.Id));
    }

    internal Guid? UniqueId(MovieIdentity raw)
    {
        if (!_movies.TryGetValue(raw.Title, out var candidates)) return null;
        Guid? match = null;
        foreach (var candidate in candidates)
        {
            if (!raw.Matches(candidate.Identity)) continue;
            if (match.HasValue) return null;
            match = candidate.Id;
        }

        return match;
    }
}
