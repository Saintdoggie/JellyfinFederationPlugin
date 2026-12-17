using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;

namespace Jellyfin.Plugin.Federation.Services;

// Deliberately independent of dedup. A presentation match (including by name)
// is NOT proof that two versions have the same playback timeline. Do not store
// titles, paths, remote ids, media URLs or arbitrary provider keys in the journal.
internal sealed record WatchProgressIdentity(WatchProviders Ids, long Runtime, string Cut,
    WatchProviders? SeriesIds = null, int? Season = null, int? Number = null)
{
    internal static WatchProgressIdentity? From(BaseItem item, Func<Guid, BaseItem?> lookup)
    {
        if (item is not (Movie or Episode) || item is Video { LocalAlternateVersions.Length: > 0 } or Video { LinkedAlternateVersions.Length: > 0 }
            || item.RunTimeTicks is not > 0 || string.IsNullOrWhiteSpace(item.Name)
            || WatchProviders.From(item.ProviderIds) is not { } ids) return null;
        var file = FederationLibraryManager.GetFederationKey(item) == null ? Path.GetFileNameWithoutExtension(item.Path) : null;
        var cut = Edition(item.Name, item.OriginalTitle, file);
        if (cut == null) return null;
        if (item is not Episode episode) return new(ids, item.RunTimeTicks.Value, cut);
        if (episode.ParentIndexNumber is not >= 0 || episode.IndexNumber is not > 0
            || episode.IndexNumberEnd != null && episode.IndexNumberEnd != episode.IndexNumber
            || episode.SeriesId == Guid.Empty || lookup(episode.SeriesId) is not Series series
            || WatchProviders.From(series.ProviderIds) is not { } seriesIds) return null;
        return new(ids, item.RunTimeTicks.Value, cut, seriesIds, episode.ParentIndexNumber, episode.IndexNumber);
    }

    internal bool Matches(WatchProgressIdentity? other) => other != null && Ids.Matches(other.Ids)
        && Cut == other.Cut && Close(other.Runtime) && Season == other.Season && Number == other.Number
        && (SeriesIds == null ? other.SeriesIds == null : SeriesIds.Matches(other.SeriesIds));

    // A single Jellyfin row may offer several files. Never stamp a position
    // on that row if even one offered timeline is unknown or a different cut.
    internal bool MatchesEntry(FederatedCacheEntry entry, FederationItemCache cache)
    {
        var metadata = entry.Metadata;
        if (entry.ItemType != (SeriesIds == null ? "Movie" : "Episode")
            || !Ids.Matches(WatchProviders.From(metadata.ProviderIds)) || !Close(metadata.RunTimeTicks)
            || string.IsNullOrWhiteSpace(metadata.Name) || Edition(metadata.Name, metadata.OriginalTitle) != Cut) return false;
        if (SeriesIds != null && (metadata.ParentIndexNumber != Season || metadata.IndexNumber != Number
            || metadata.IndexNumberEnd.HasValue && metadata.IndexNumberEnd != Number
            || entry.ParentKey == null || cache.GetEntryByKey(entry.ParentKey)?.ParentKey is not { } series
            || !SeriesIds.Matches(WatchProviders.From(cache.GetEntryByKey(series)?.Metadata.ProviderIds)))) return false;
        var sources = entry.GetSourcesSnapshot();
        return sources.Length != 0 && sources.All(s => !string.IsNullOrWhiteSpace(s.TimelineName)
            && Edition(s.TimelineName) == Cut && Close(s.RunTimeTicks)
            && cache.TryGetLocalKeyForRemoteItem(s.ServerId, s.RemoteItemId) == entry.Key);
    }

    private bool Close(long? ticks) => ticks is > 0 && Runtime > 0
        && Math.Abs(Runtime - ticks.Value) <= Math.Min(TimeSpan.TicksPerSecond * 5, Math.Min(Runtime, ticks.Value) / 200);

    private static readonly Regex Labels = new(
        @"\b(work ?print|theatrical|extended|director(?:s| s)?|alternate|alternative|alt|ending|unrated|uncut|censored|uncensored|special|final|anniversary|remaster(?:ed)?|restored|redux|international|broadcast|festival|imax|fan ?edit|editor(?:s| s)?|assembly|producer(?:s| s)?|original|black and white|monochrome|open matte|longer|shorter|revised|roadshow|ultimate|collector(?:s| s)?|tv cut)\b",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string? Edition(params string?[] evidence)
    {
        var cut = string.Empty;
        foreach (var value in evidence)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (value.Length > 1024) return null;
            var label = Regex.Replace(value.ToLowerInvariant(), @"[^\p{L}\p{N}]+", " ");
            label = Regex.Replace(label, @"\b(directors?|theatrical|extended|special|final|alt(?:ernate|ernative)?)(cut|edition|ending|version)\b", "$1 $2");
            var first = Labels.Match(label);
            if (!first.Success)
            {
                // A marker recognized by the catalogue (e.g. Rare or VHS)
                // cannot be treated as an unmarked timeline here.
                var canonical = EditionIdentity.Key(value);
                if (canonical.Length == 0)
                {
                    if (Regex.IsMatch(label, @"\b(?:cut|edition|ending|version|edit|dc)\b")) return null;
                    continue;
                }
                label = canonical;
            }

            // Retain qualifiers, e.g. ending A vs ending B. Hash the normalized
            // suffix so filenames and title fragments never enter the journal.
            var suffix = first.Success ? label[first.Index..].TrimEnd() : label;
            suffix = Regex.Replace(suffix, @"\b(extended|theatrical) cut\b", "$1");
            suffix = Regex.Replace(suffix, @"\b(director|producer|collector|editor) s\b", "${1}s");
            suffix = Regex.Replace(suffix, @"\bwork print\b", "workprint");
            suffix = Regex.Replace(suffix, @" (?:\d{3,4}p|[248]k|bluray|web dl|hevc|x26[45]|hdr|sdr)\b", "");
            var next = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(suffix)));
            if (cut.Length != 0 && cut != next) return null;
            cut = next;
        }

        return cut;
    }
}

internal sealed record WatchProviders(string? Tmdb, string? Tvdb, string? Imdb)
{
    internal static WatchProviders? From(IReadOnlyDictionary<string, string>? values)
    {
        if (values == null) return null;
        string? tmdb = null, tvdb = null, imdb = null;
        foreach (var (key, value) in values)
        {
            switch (key.ToLowerInvariant())
            {
                case "tmdb" when tmdb == null && Numeric(value): tmdb = value; break;
                case "tvdb" when tvdb == null && Numeric(value): tvdb = value; break;
                case "imdb" when imdb == null && value != null && Regex.IsMatch(value, @"\Att[0-9]{7,12}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant):
                    imdb = value.ToLowerInvariant(); break;
                case "tmdb" or "tvdb" or "imdb": return null;
            }
        }

        return tmdb == null && tvdb == null && imdb == null ? null : new(tmdb, tvdb, imdb);
        static bool Numeric(string? value) => uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            && n > 0 && value![0] != '0';
    }

    internal IEnumerable<(string Name, string Value)> Keys()
    {
        if (Tmdb != null) yield return ("Tmdb", Tmdb);
        if (Tvdb != null) yield return ("Tvdb", Tvdb);
        if (Imdb != null) yield return ("Imdb", Imdb);
    }

    internal bool Matches(WatchProviders? other) => other != null
        && (Tmdb != null && Tmdb == other.Tmdb || Tvdb != null && Tvdb == other.Tvdb || Imdb != null && Imdb == other.Imdb)
        && (Tmdb == null || other.Tmdb == null || Tmdb == other.Tmdb)
        && (Tvdb == null || other.Tvdb == null || Tvdb == other.Tvdb)
        && (Imdb == null || other.Imdb == null || Imdb == other.Imdb);
}
