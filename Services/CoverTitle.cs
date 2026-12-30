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
    private static readonly Regex YearMarker = new(@" (?<year>(?:19|20)[0-9]{2})(?: |$)", Options);
    private static readonly Regex Separator = new(@"[\s_.:\[\](){}–—-]+", Options);
    private const string Format = @"4320p|2160p|1080[pi]|720p|576p|480p|4k|8k|uhd|web ?dl|web ?rip|blu ?ray|b[dr]rip|b[rd]remux|hdtv|dvdrip|remux";
    private static readonly Regex QualityMarker = new(" (?:" + Format + ")(?: |$)", Options);
    private static readonly Regex Suffix = new(
        "^(?:(?:" + Format + @"|hdr10\+?|hdr|dv|dolby vision|sdr|[hx] ?26[45]|hevc|av[1c]|(?:8|10|12) ?bit|"
        + @"aac|dts(?: hd(?: ma)?)?|truehd|atmos|ddp?|eac3|ac3|(?:ddp?|aac|eac3)?[257] [01]|"
        + @"amzn|nf|dsnp|hmax|multi|proper|repack|dual audio)(?: |$))+$", Options);
    private static readonly Regex Group = new(@"-(?<group>[a-z][a-z0-9]{1,14})$", Options);
    private static readonly Regex Parts = new(
        @"[0-9]+|\b(?:[ivx]{1,6}|part|pt|chapter|volume|vol|one|two|three|four|five|six|seven|eight|nine|ten|imax)\b", Options);
    private static readonly Regex Unparsed = new(
        @"\b(?:" + Format + @"|[hx] ?26[45]|hevc|aac|ddp[0-9]?|av1|atmos|truehd|dts|hdr10?|[0-9]{1,2}bit|"
        + @"mkv|mp4|avi|m4v|torrent|sample|repack|proper|https?|www)\b", Options);

    internal bool HasReleaseTokens => Unparsed.IsMatch(Name);

    internal static CoverTitle? Parse(string? value, int? productionYear)
    {
        if (value is not { Length: > 0 and <= 300 } || value.Any(char.IsControl) || value.IndexOfAny(['/', '\\', '?', '@', '=']) >= 0) return null;
        var raw = Extension.Replace(value.Trim(), "");
        var identity = MovieIdentity.From(raw, productionYear, null);
        var title = identity.Title;
        var year = identity.Year;
        if (productionYear is > 0 && productionYear != year) return null;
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
            foreach (Match marker in YearMarker.Matches(text))
            {
                if (marker.Index == 0) continue;
                var tail = text[(marker.Index + marker.Length)..];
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
                break;
            }
            if (title == identity.Title && productionYear > 0)
            {
                var quality = QualityMarker.Match(text);
                if (quality.Success && IsRelease(text[(quality.Index + 1)..])) title = text[..quality.Index];
            }
        }
        if (year is not (>= 1900 and <= 2099)) return null;
        title = Separator.Replace(title, " ").Trim().Replace("’", "", StringComparison.Ordinal).Replace("'", "", StringComparison.Ordinal);
        if (title.Length == 0) return null;
        // Remove combining accents while retaining non-Latin letters and every numeral.
        if (!System.Text.Ascii.IsValid(title))
        {
            try
            {
                title = string.Concat(title.Normalize(NormalizationForm.FormD)
                    .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark));
            }
            catch (ArgumentException) { return null; }
            if (title.Length == 0) return null;
        }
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
        x = a[common..];
        y = b[common..];
        if (x.Length != y.Length) return x.Length > y.Length ? x[1..].SequenceEqual(y) : y[1..].SequenceEqual(x);
        return x[1..].SequenceEqual(y[1..])
            || x.Length >= 2 && x[0] == y[1] && x[1] == y[0] && x[2..].SequenceEqual(y[2..]);
    }
}
