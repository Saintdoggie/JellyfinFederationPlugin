using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using MediaBrowser.Model.Dto;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>A cut is a timeline boundary, not an encoding. Never echo a source name or filename as a label.</summary>
internal static class EditionIdentity
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking;
    private static readonly Regex Separators = new(@"[\s_./:#–—-]+", Options);
    // File labels commonly omit the separator in a compound marker. Split
    // only known forms, then apply the same allowlist as for spaced titles.
    private static readonly Regex JoinedMarker = new(
        @"\b(director(?:['’]?s)?|theatrical|extended|alt(?:ernate|ernative)?|rare|rough|assembly|final|festival|preview|"
        + @"international|original|tv|ultimate|special|restored|open)(cut|edition|version|endings?|edit|matte)\b", Options);
    private static readonly Regex DirectorLabel = new(@"(?:^|[\[(]|[-–—+]\s*)director(?:['’]?s)?(?:[\])]|\s*\+|$)", Options);
    private static readonly Regex Markers = new(
        @"\b(?:director(?:['’]?s)? (?:cut|edition|version)|theatrical|extended|work ?print(?: (?:[a-d]|v?[0-9]{1,2}))?|"
        + @"alt(?:ernate|ernative)? (?:endings?|cut|version)(?: (?:[a-d]|v?[0-9]{1,2}))?|fan ?edit|unrated|uncut|uncensored|censored|"
        + @"rare(?: (?:cut|version|edition) (?:[a-d]|v?[0-9]{1,2}))?|vhs|rough cut|assembly cut|final cut|festival cut|preview cut|"
        + @"international cut|original cut|tv (?:cut|edit|version)|ultimate cut|"
        + @"special edition|ultimate edition|redux|open matte|restored cut)\b", Options);

    internal static string Key(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        var normalized = JoinedMarker.Replace(Separators.Replace(title, " "), "$1 $2");
        SortedSet<string>? cuts = DirectorLabel.IsMatch(title.Trim()) ? new(StringComparer.Ordinal) { "director" } : null;
        foreach (Match match in Markers.Matches(normalized))
        {
            var value = match.Value.ToLowerInvariant();
            var cut = value switch
            {
                _ when value.StartsWith("work print", StringComparison.Ordinal) => "workprint" + value[10..],
                "fanedit" => "fan edit",
                _ when value.StartsWith("director", StringComparison.Ordinal) => "director",
                _ when value.StartsWith("alt", StringComparison.Ordinal) => "alternate" + value[value.IndexOf(' ')..].Replace("endings", "ending", StringComparison.Ordinal),
                _ => value
            };
            (cuts ??= new(StringComparer.Ordinal)).Add(cut);
        }

        return cuts == null ? string.Empty : string.Join(" + ", cuts);
    }

    internal static bool Compatible(string? left, string? right) => Key(left) == Key(right);

    internal static bool Conflicts(IReadOnlyDictionary<string, string>? left, IReadOnlyDictionary<string, string>? right)
    {
        if (left == null || right == null) return false;
        foreach (var pair in left)
        {
            if (pair.Key.ToLowerInvariant() is not ("imdb" or "tmdb" or "tvdb") || string.IsNullOrWhiteSpace(pair.Value)) continue;
            if (FederationLibraryManager.TryGetProviderId(right, pair.Key, out var value)
                && !string.Equals(pair.Value, value, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    internal static long? Duration(BaseItemDto item)
        => item.RunTimeTicks is > 0 ? item.RunTimeTicks : item.MediaSources?.FirstOrDefault()?.RunTimeTicks;

    internal static string? LocalTitle(MediaBrowser.Controller.Entities.BaseItem item)
        => Key(item.OriginalTitle).Length > 0 && !Compatible(item.Name, item.OriginalTitle)
            ? Describe(item.Name ?? string.Empty, item.OriginalTitle) : item.Name;

    internal static string? Title(BaseItemDto item)
    {
        var name = item.Name ?? item.OriginalTitle;
        foreach (var evidence in new[] { item.OriginalTitle, item.MediaSources?.FirstOrDefault()?.Name })
        {
            if (Key(evidence).Length > 0 && !Compatible(name, evidence)) name = Describe(name ?? string.Empty, evidence);
        }
        return name;
    }

    // A peer may group other cuts as alternate files of one Jellyfin item.
    // Such a file still gets an exact selector, never the automatic slot.
    internal static bool Automatic(FederatedSource source, MediaSourceInfo file, bool primary)
    {
        var title = primary && Key(file.Name).Length == 0 ? source.TimelineName : file.Name;
        return SameTimeline(source.TimelineName, source.RunTimeTicks, title, file.RunTimeTicks);
    }

    internal static string ProviderKey(string key, string? title)
    {
        var cut = Key(title);
        return cut.Length == 0 ? key : key + ":edition:" + cut;
    }

    // The catalogue also has legacy entries without a duration. Do not infer
    // transfer/resume safety from catalogue membership: those need positive times.
    internal static readonly long RuntimeTolerance = TimeSpan.FromSeconds(90).Ticks;

    internal static bool SameTimeline(string? left, long? leftTicks, string? right, long? rightTicks)
        => Compatible(left, right) && (leftTicks is not > 0 || rightTicks is not > 0
            || Math.Abs(leftTicks.Value - rightTicks.Value) <= RuntimeTolerance);

    internal static string Describe(string name, string? title)
        => Label(title) is { Length: > 0 } label ? name + " · " + label : name;

    // Source names may be filenames. Never fall back to the upstream text.
    internal static string? SourceLabel(string? name) => Label(name) is { Length: > 0 } label ? label : null;

    internal static string Label(string? title) => string.Join(" + ", Key(title).Split(" + ", StringSplitOptions.RemoveEmptyEntries)
        .Select(cut => cut switch
        {
            "director" => "Director's Cut",
            "tv cut" => "TV cut",
            "tv edit" => "TV edit",
            "tv version" => "TV version",
            "vhs" => "VHS",
            _ => char.ToUpperInvariant(cut[0]) + cut[1..]
        }));
}
