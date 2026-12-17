using System;
using System.Linq;
using MediaBrowser.Model.Dto;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>Per-copy evidence from one catalog response, never inherited from a merged title.
/// Older caches have no evidence and cannot authorize a change until refreshed.</summary>
public sealed record PlaybackRecoveryIdentity(string Kind, string? Imdb, string? Tmdb, string? Tvdb,
    int? Season, int? Episode, long Duration, string Title, string Cut)
{
    internal static PlaybackRecoveryIdentity? From(BaseItemDto item, string kind)
    {
        var title = EditionIdentity.Title(item)?.Trim();
        if (kind is not ("Movie" or "Episode") || string.IsNullOrWhiteSpace(title)
            || item.RunTimeTicks is not > 0 || item.MediaSources is { Length: > 1 }
            || (item.MediaSources?.FirstOrDefault()?.RunTimeTicks is > 0 and var fileLength
                && Math.Abs(item.RunTimeTicks.Value - fileLength) > HandoffStandby.MaxRuntimeDifferenceTicks)
            || (kind == "Episode" && (item.ParentIndexNumber is not >= 0 || item.IndexNumber is not > 0
                || item.IndexNumberEnd.HasValue && item.IndexNumberEnd != item.IndexNumber))) return null;
        var cut = WatchProgressIdentity.Edition(item.Name, item.OriginalTitle, item.MediaSources?.FirstOrDefault()?.Name);
        if (cut == null) return null;

        string? Id(string provider)
        {
            var id = item.ProviderIds?.FirstOrDefault(p => p.Key.Equals(provider, StringComparison.OrdinalIgnoreCase)).Value?.Trim().ToLowerInvariant();
            if (id is not { Length: > 0 and <= 32 }) return null;
            if (provider == "Imdb")
            {
                if (!id.StartsWith("tt", StringComparison.Ordinal) || id.Length < 9) return null;
                id = id[2..];
            }

            return id.All(char.IsAsciiDigit) && id.Any(c => c != '0') ? id : null;
        }

        var identity = new PlaybackRecoveryIdentity(kind, Id("Imdb"), Id("Tmdb"), Id("Tvdb"),
            item.ParentIndexNumber, item.IndexNumber, item.RunTimeTicks.Value, title, cut);
        return identity.Imdb == null && identity.Tmdb == null && identity.Tvdb == null ? null : identity;
    }

    // At initial discovery old caches may contain only the two unversioned
    // titles. Preserve legacy first-play ranking there, never for a resume.
    internal static bool CanStartTogether(FederatedSource anchor, FederatedSource copy)
    {
        if (anchor.RecoveryIdentity != null || copy.RecoveryIdentity != null)
            return anchor.RecoveryIdentity?.Matches(copy.RecoveryIdentity) == true;
        return string.Equals(anchor.TimelineName?.Trim(), copy.TimelineName?.Trim(), StringComparison.OrdinalIgnoreCase)
            && (anchor.RunTimeTicks is not > 0 || copy.RunTimeTicks is not > 0 || HandoffStandby.SameCut(anchor, copy));
    }

    // Adaptive compares these opaque tags in the browser. Require the complete
    // set to agree there, not just a title and two similar durations.
    internal static string AdaptiveTag(FederatedSource source)
        => source.RecoveryIdentity is { Cut: not null } id && source.LinkedRevision == null
            ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(id with { Duration = 0 }))) : string.Empty;

    internal bool Matches(PlaybackRecoveryIdentity? other)
    {
        if (other == null || Cut == null || Cut != other.Cut || Kind != other.Kind || Season != other.Season || Episode != other.Episode
            || !string.Equals(Title, other.Title, StringComparison.OrdinalIgnoreCase)
            || Duration <= 0 || other.Duration <= 0 || Math.Abs(Duration - other.Duration) > HandoffStandby.MaxRuntimeDifferenceTicks) return false;
        var shared = false;
        foreach (var (a, b) in new[] { (Imdb, other.Imdb), (Tmdb, other.Tmdb), (Tvdb, other.Tvdb) })
        {
            if (a == null || b == null) continue;
            if (a != b) return false;
            shared = true;
        }

        return shared;
    }
}
