using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>Conservative fallback only for untagged movies. Never erase sequel numbers.</summary>
internal readonly record struct MovieIdentity(string Title, int? Year, long Ticks, bool DiscLabel, bool ExplicitYear, string Cut)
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
        return new(title.ToLowerInvariant(), year, ticks ?? 0, title != text, dated.Success, EditionIdentity.Key(raw));
    }

    internal static MovieIdentity From(FederatedItemMetadata m) => From(m.Name, m.ProductionYear, m.RunTimeTicks);

    internal bool Matches(MovieIdentity other)
    {
        if (Title.Length == 0 || Title != other.Title || Cut != other.Cut || Ticks <= 0 || other.Ticks <= 0) return false;
        bool sameYear = Year > 0 && Year == other.Year;
        if (!sameYear && (ExplicitYear || other.ExplicitYear || !(DiscLabel || other.DiscLabel))) return false;
        int tolerance = sameYear && (ExplicitYear || other.ExplicitYear) ? 90 : 30;
        return Math.Abs(Ticks - other.Ticks) <= TimeSpan.FromSeconds(tolerance).Ticks;
    }

    internal static bool Untagged(FederatedCacheEntry entry) => entry.ItemType == "Movie"
        && entry.Key.StartsWith(entry.MappingName, StringComparison.OrdinalIgnoreCase)
        && entry.Key.AsSpan(entry.MappingName.Length).StartsWith("/raw/", StringComparison.OrdinalIgnoreCase)
        && entry.Metadata.ProviderIds?.Values.Any(v => !string.IsNullOrWhiteSpace(v)) != true;
}

// Built once per local scan. Both persistence and version offers must agree on the owner.
internal sealed class LocalMovieMatches
{
    private readonly Dictionary<string, List<(MovieIdentity Identity, Guid Id)>> _movies = new();

    internal void Add(MediaBrowser.Controller.Entities.Movies.Movie movie)
    {
        var identity = MovieIdentity.From(EditionIdentity.LocalTitle(movie), movie.ProductionYear, movie.RunTimeTicks);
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

// Keep only identity evidence during reconciliation, not a library of live movie objects.
internal sealed class IdentifiedMovieMatches
{
    private readonly record struct Film(string? Title, long? RunTimeTicks, IReadOnlyDictionary<string, string>? ProviderIds);
    private readonly Dictionary<string, List<Film>> _films = new(StringComparer.OrdinalIgnoreCase);

    internal void Add(string key, MediaBrowser.Controller.Entities.Movies.Movie film)
    {
        if (!_films.TryGetValue(key, out var matches)) _films[key] = matches = new();
        matches.Add(new Film(EditionIdentity.LocalTitle(film), film.RunTimeTicks, film.ProviderIds));
    }

    internal bool Matches(FederatedCacheEntry entry, List<string> providers)
    {
        var sources = entry.GetSourcesSnapshot();
        foreach (var source in sources)
        foreach (var provider in providers)
        {
            if (!FederationLibraryManager.TryGetProviderId(source.ProviderIds ?? entry.Metadata.ProviderIds, provider, out var id)
                || !_films.TryGetValue($"{provider}:{id}", out var films)) continue;
            if (films.Any(f => sources.All(s => !EditionIdentity.Conflicts(f.ProviderIds, s.ProviderIds ?? entry.Metadata.ProviderIds)
                && EditionIdentity.SameTimeline(f.Title, f.RunTimeTicks,
                    s.TimelineName ?? entry.Metadata.Name, s.RunTimeTicks ?? entry.Metadata.RunTimeTicks)))) return true;
        }
        return false;
    }
}
