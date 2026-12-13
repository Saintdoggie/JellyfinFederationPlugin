using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>Conservative fallback only for untagged movies. Never erase sequel numbers.</summary>
internal readonly record struct MovieIdentity(string Title, int? Year, long Ticks, bool DiscLabel)
{
    private static readonly Regex Suffix = new(@"(?:[\s_.-]+(?:t\d{2}|b\d{1,2}|md\d))+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Separators = new(@"[\s_.:–-]+", RegexOptions.NonBacktracking);

    internal static MovieIdentity From(string? name, int? year, long? ticks)
    {
        var raw = name?.Trim() ?? string.Empty;
        var stripped = Suffix.Replace(raw, string.Empty);
        return new(Separators.Replace(stripped, " ").Trim().ToLowerInvariant(), year, ticks ?? 0, stripped.Length != raw.Length);
    }

    internal static MovieIdentity From(FederatedItemMetadata m) => From(m.Name, m.ProductionYear, m.RunTimeTicks);

    internal bool Matches(MovieIdentity other) => Title.Length != 0 && Title == other.Title
        && Ticks > 0 && other.Ticks > 0 && Math.Abs(Ticks - other.Ticks) <= TimeSpan.FromSeconds(30).Ticks
        && (DiscLabel || other.DiscLabel || (Year > 0 && Year == other.Year));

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
