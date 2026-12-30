using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Federation.Services;

// A bracketed ID in a release label is useful even if the rest of the
// title is unreadable. It can request art, never establish media identity.
// Only a separately identified entry can donate an image to this one.
internal static class CoverHint
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking;
    private static readonly Regex Marker = new(@"[\[{]\s*(?:tmdb|imdb|tvdb)", Options);
    private static readonly Regex Tag = new(
        @"[\[{]\s*(?<provider>tmdb|imdb|tvdb)(?:id)?\s*[-=]\s*(?<id>(?:tt)?[0-9]{1,12})\s*[\]}]", Options);

    internal static WatchProviders? Ids(FederatedCacheEntry entry)
    {
        var meta = entry.Metadata;
        if (meta.ProviderIds is { Count: > 0 }) return WatchProviders.From(meta.ProviderIds);
        if (meta.Name is not { Length: > 0 and <= 300 } name || name.AsSpan().IndexOfAny('[', '{') < 0
            || entry.ItemType is not ("Movie" or "Series") || entry.SplitFromKey != null
            || entry.SingleSource() is not { LinkedRevision: null } source
            || source.ProviderIds?.Values.Any(v => !string.IsNullOrWhiteSpace(v)) == true
            || !entry.Key.StartsWith(entry.MappingName + "/raw/", StringComparison.OrdinalIgnoreCase)
            || name.Any(char.IsControl) || name.IndexOfAny(['/', '\\', '?', '@']) >= 0
            || !CoverTitle.HasBalancedBrackets(name) || Marker.Count(name) != 1) return null;

        var match = Tag.Match(name);
        if (!match.Success) return null;
        var provider = match.Groups["provider"].Value;
        var id = match.Groups["id"].Value;
        if (provider.Equals("imdb", StringComparison.OrdinalIgnoreCase) != id.StartsWith("tt", StringComparison.OrdinalIgnoreCase)) return null;
        return WatchProviders.From(new Dictionary<string, string> { [provider] = id });
    }
}
