using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Federation.Services;

// Artwork hints only. Never use these names for grouping, playback or progress.
internal readonly record struct CoverTitle(string Name, int Year, string Cut)
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Extension = new(@"\.(mkv|mp4|m4v|avi|webm|mov|m2ts|ts|wmv|mpg|mpeg)$", Options);
    // Leave the next separator available when a title ends with a year-like
    // number, as in "Blade.Runner.2049.2017.1080p".
    private static readonly Regex YearMarker = new(@" (?<year>(?:19|20)[0-9]{2})\b", Options);
    private static readonly Regex PaddedYear = new(
        @"(?:\([._ ]*(?<y>(?:19|20)[0-9]{2})[._ ]*\)|\[[._ ]*(?<y>(?:19|20)[0-9]{2})[._ ]*\])$", Options);
    private static readonly Regex Separator = new(@"[\s_.:\[\](){}–—-]+", Options);
    private const string Resolution = @"4320p|2160p|1080[pi]|720p|576p|480p|4k|8k|uhd";
    private const string Codec = @"[hx] ?26[45]|hevc|av[1c]";
    private const string Format = Resolution + @"|web ?(?:dl|rip)|blu ?ray|b[dr]rip|b[rd]remux|hdtv|dvdrip|remux";
    // Expand only glued technical words, never split a title at a bare "web".
    private static readonly Regex CompactWeb = new(
        @"\b(" + Resolution + @")?(web ?(?:dl|rip))(" + Codec + @")?\b", Options);
    private static readonly Regex QualityMarker = new(" (?:" + Format + ")(?: |$)", Options);
    private static readonly Regex Suffix = new(
        "^(?:(?:" + Format + "|" + Codec + @"|hdr10\+?|hdr|dv|dolby vision|sdr|(?:8|10|12) ?bit|"
        + @"dts(?: hd(?: ma)?)?|truehd|atmos|(?:dd(?:p|\+)?|aac|e ?ac3|ac3)(?: ?(?:2 ?0|[57] ?1))?|[257] [01]|"
        + @"amzn|nf|dsnp|hmax|multi|proper|repack|dual audio)(?: |$))+$", Options);
    // An unknown bracket can be a title, cut, or provider ID. Only remove
    // these group labels when we also recognize a technical suffix.
    private const string ReleaseGroup = @"yts(?:[. ](?:mx|ag|am|lt))?|yify|rarbg|galaxyrg|tgx|qxr|tigole|psa|fgt|megusta|ntb|grp|group";
    private static readonly Regex LeadingGroup = new(@"^\[(?:" + ReleaseGroup + @")\][\s_.-]*", Options);
    private static readonly Regex TrailingGroup = new(@"(?:[\s_.-]*\[(?:" + ReleaseGroup + @")\])+$", Options);
    private static readonly Regex Group = new(@"-(?<group>[a-z][a-z0-9]{1,14})$", Options);
    private static readonly Regex Parts = new(
        @"\d+|\b(?:[ivx]{1,6}|part|pt|chapter|volume|vol|one|two|three|four|five|six|seven|eight|nine|ten|"
        + @"imax|trailer|sample|extras?|bonus|featurette|disc|disk|cd|remastered|remaster|edition|cut|version|(?:imdb|tmdb|tvdb)(?:id)?)\b", Options);
    private static readonly Regex Unparsed = new(
        @"\b(?:" + Format + "|" + Codec + @"|aac[0-9]*|ddp[0-9]*|atmos|truehd|dts|hdr10?|[0-9]{1,2}bit|"
        + @"mkv|mp4|avi|m4v|torrent|sample|repack|proper|https?|www|(?:imdb|tmdb|tvdb)(?:id)?)\b", Options);

    internal bool HasReleaseTokens => Unparsed.IsMatch(Name) || CompactWeb.IsMatch(Name);

    // Only called after the length check. A truncated label should not
    // turn into a confident match just because punctuation is normalized.
    internal static bool HasBalancedBrackets(string text)
    {
        if (text.Length > 300) return false;
        Span<char> expected = stackalloc char[text.Length];
        int count = 0;
        foreach (var c in text)
        {
            if (c is '(' or '[' or '{') expected[count++] = c switch { '(' => ')', '[' => ']', _ => '}' };
            else if (c is ')' or ']' or '}' && (count == 0 || expected[--count] != c)) return false;
        }
        return count == 0;
    }

    internal static CoverTitle? Parse(string? value, int? productionYear)
    {
        if (value is not { Length: > 0 and <= 300 } || value.Any(char.IsControl) || value.IndexOfAny(['/', '\\', '?', '@', '=']) >= 0) return null;
        var raw = Extension.Replace(value.Trim(), "");
        if (raw.StartsWith("www.", StringComparison.OrdinalIgnoreCase) || !HasBalancedBrackets(raw)) return null;
        var hasGroup = false;
        if (raw.Contains('['))
        {
            var ungrouped = TrailingGroup.Replace(LeadingGroup.Replace(raw, ""), "");
            hasGroup = ungrouped != raw;
            raw = ungrouped;
        }
        if (raw.EndsWith(')') || raw.EndsWith(']'))
            raw = PaddedYear.Replace(raw, " ($1)").Trim();
        var identity = MovieIdentity.From(raw, productionYear, null);
        var title = identity.Title;
        var year = identity.Year;
        if (productionYear is > 0 && productionYear != year) return null;
        bool release = false;
        bool IsRelease(string tail)
        {
            if (Suffix.IsMatch(tail)) return true;
            var group = Group.Match(raw);
            return group.Success && !Parts.IsMatch(group.Groups["group"].Value)
                && tail.EndsWith(" " + group.Groups["group"].Value, StringComparison.OrdinalIgnoreCase)
                && Suffix.IsMatch(tail[..^group.Length]);
        }

        if (!identity.ExplicitYear)
        {
            var text = Separator.Replace(title, " ").Trim();
            if (text.Contains("web", StringComparison.Ordinal))
                text = Separator.Replace(CompactWeb.Replace(text, "$1 $2 $3"), " ").Trim();
            foreach (Match marker in YearMarker.Matches(text))
            {
                var end = marker.Index + marker.Length;
                if (end < text.Length && text[end] != ' ') continue;
                var tail = end == text.Length ? string.Empty : text[(end + 1)..];
                if (tail.Length == 0 && productionYear is not > 0) continue;
                if (tail.Length != 0 && !IsRelease(tail)) continue;
                var found = int.Parse(marker.Groups["year"].Value, CultureInfo.InvariantCulture);
                if (productionYear is > 0 && productionYear != found)
                {
                    if (tail.Length != 0) return null;
                    continue;
                }
                year = found;
                title = text[..marker.Index];
                release = tail.Length > 0;
                break;
            }
            if (title == identity.Title && productionYear > 0)
            {
                var quality = QualityMarker.Match(text);
                if (quality.Success && IsRelease(text[(quality.Index + 1)..]))
                {
                    title = text[..quality.Index];
                    release = true;
                }
            }
        }
        if (year is not (>= 1900 and <= 2099) || hasGroup && !release) return null;
        title = Separator.Replace(title, " ").Trim().Replace("’", "", StringComparison.Ordinal).Replace("'", "", StringComparison.Ordinal);
        // Ignore Latin accent differences without conflating unrelated letters
        // such as Japanese kana that differ only by a voicing mark.
        if (!System.Text.Ascii.IsValid(title))
        {
            try
            {
                var clean = new StringBuilder(title.Length);
                bool latin = false;
                foreach (var c in title.Normalize(NormalizationForm.FormD))
                {
                    var category = CharUnicodeInfo.GetUnicodeCategory(c);
                    if (category == UnicodeCategory.Format) return null;
                    if (category == UnicodeCategory.NonSpacingMark && latin) continue;
                    latin = char.IsAsciiLetter(c);
                    clean.Append(c);
                }
                title = clean.ToString().Normalize(NormalizationForm.FormC);
            }
            catch (ArgumentException) { return null; }
        }
        if (!title.Any(char.IsLetterOrDigit)) return null;
        return new(title, year.Value, identity.Cut);
    }

    internal bool CanUseAlias(CoverTitle other) => Year == other.Year && Cut == other.Cut && Name != other.Name
        && Parts.Matches(Name).Select(m => m.Value).SequenceEqual(Parts.Matches(other.Name).Select(m => m.Value));

    internal bool SameName(CoverTitle other)
    {
        if (Year != other.Year || Cut != other.Cut) return false;
        if (Name == other.Name) return true;
        if (Name.Length < 10 || other.Name.Length < 10 || Math.Abs(Name.Length - other.Name.Length) > 1) return false;
        // Missing separators may join words. Keep numbers at their original boundaries.
        if (Name.Length != other.Name.Length && !Name.Any(char.IsDigit) && !other.Name.Any(char.IsDigit)
            && Name.Replace(" ", "", StringComparison.Ordinal) == other.Name.Replace(" ", "", StringComparison.Ordinal)) return true;
        var a = Name.AsSpan();
        var b = other.Name.AsSpan();
        int common = a.CommonPrefixLength(b);
        int start = a[..common].LastIndexOf(' ') + 1;
        var x = a[start..];
        var y = b[start..];
        int endX = x.IndexOf(' '), endY = y.IndexOf(' ');
        if (endX < 0) endX = x.Length;
        if (endY < 0) endY = y.Length;
        if (endX < 6 || endY < 6 || !x[endX..].SequenceEqual(y[endY..])) return false;
        foreach (char c in x[..endX]) if (!char.IsLetter(c)) return false;
        foreach (char c in y[..endY]) if (!char.IsLetter(c)) return false;
        if (Parts.IsMatch(x[..endX]) || Parts.IsMatch(y[..endY])) return false;
        x = a[common..];
        y = b[common..];
        if (x.Length != y.Length) return x.Length > y.Length ? x[1..].SequenceEqual(y) : y[1..].SequenceEqual(x);
        return x[1..].SequenceEqual(y[1..])
            || x.Length >= 2 && x[0] == y[1] && x[1] == y[0] && x[2..].SequenceEqual(y[2..]);
    }
}
