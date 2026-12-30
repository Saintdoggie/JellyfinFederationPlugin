using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Federation.Services;

// Cache evidence for an automatic selection. This never authorizes a play:
// the browser must still match its actual tracks and negotiate that exact file.
internal sealed record SingleUpgradeSource(FederatedSource Source, string TimelineId,
    string OwnerKey, int Width, int Height, bool CanConvert, bool Identified)
{
    private const long Tolerance = TimeSpan.TicksPerSecond / 4;

    internal static SingleUpgradeSource Describe(FederatedSource source, RemoteServer server, string kind,
        Guid viewer, bool automatic, bool allowConversion, string timelineId, long bitrate)
    {
        var owner = string.IsNullOrWhiteSpace(server.FederationId) ? server.Id : server.FederationId;
        var ownerKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner.Trim().ToUpperInvariant())));
        var tracks = source.MediaStreams ?? [];
        var video = tracks.Where(s => s.Type == MediaStreamType.Video && !s.IsExternal)
            .OrderByDescending(s => s.Height ?? 0).FirstOrDefault();
        var width = Math.Max(0, video?.Width ?? 0);
        var height = Math.Max(0, video?.Height ?? 0);
        var ordinary = server is { Enabled: true, Kind: ServerKind.Jellyfin, StreamingMode: StreamingMode.Direct,
                Paired: false, Linked: false, IsThroughLink: false }
            && source.LinkedRevision == null && !string.IsNullOrWhiteSpace(server.ApiKey)
            && source.RemoteItemId != Guid.Empty && source.ServerId == server.Id && !string.IsNullOrWhiteSpace(server.Id)
            && FriendPrivacyPolicy.Active(server) && !RemoteServerClient.IsLinkedOriginal(source, viewer);
        // Only a positive playback-token response confirms the owner's consent.
        // AllowRemoteTranscode controls the reverse direction.
        var converts = ordinary && allowConversion && PeerTranscodeCapability.IsAvailable(server.Id);
        var identified = automatic && ordinary && timelineId.Length > 0 && source.HasCurrentMediaStreams
            && source.RecoveryIdentity is { Duration: > 0, Cut: not null } identity && identity.Kind == kind
            && identity.Duration == source.RunTimeTicks && !string.IsNullOrWhiteSpace(identity.Title)
            && string.Equals(identity.Title, source.TimelineName?.Trim(), StringComparison.OrdinalIgnoreCase)
            && bitrate > 0 && width > 0 && height > 0
            && tracks.Count(s => s.Type == MediaStreamType.Video && !s.IsExternal) == 1
            && tracks.All(s => s.Index >= 0) && tracks.DistinctBy(s => s.Index).Count() == tracks.Length;
        return new(source, timelineId, ownerKey, width, height, converts, identified);
    }

    internal static (HashSet<FederatedSource> Auto, HashSet<FederatedSource> Fallback) Eligible(
        IEnumerable<SingleUpgradeSource> sources)
    {
        var eligible = new HashSet<FederatedSource>();
        var candidates = sources.GroupBy(c => c.OwnerKey)
            .Where(g => g.Count() == 1 && g.First().Identified)
            .Select(g => g.First()).Where(c => MatchingAudio(c.Source, c.Source)).ToArray();
        foreach (var first in candidates)
        {
            foreach (var other in candidates)
            {
                if (first.OwnerKey == other.OwnerKey || first.TimelineId != other.TimelineId
                    || !first.Source.RecoveryIdentity!.Matches(other.Source.RecoveryIdentity)
                    || Math.Abs(first.Source.RunTimeTicks!.Value - other.Source.RunTimeTicks!.Value) > Tolerance
                    || !MatchingAudio(first.Source, other.Source)) continue;
                eligible.Add(first.Source);
                break;
            }
        }
        // A previously verified pair may lose its active member. The player
        // must still compare the survivor with its original session evidence.
        return (eligible, candidates.Select(c => c.Source).ToHashSet());
    }

    // The active audio/subtitle indices belong to the player. Require at least
    // one unambiguous shared audio role before offering a possible upgrade.
    private static bool MatchingAudio(FederatedSource first, FederatedSource other)
    {
        foreach (var audio in first.MediaStreams!)
        {
            if (audio.Type != MediaStreamType.Audio || string.IsNullOrWhiteSpace(audio.Language)
                || audio.Language.Trim().ToLowerInvariant() is "unk" or "und") continue;
            bool Matches(MediaStream track) => track.Type == MediaStreamType.Audio
                && string.Equals(audio.Language.Trim(), track.Language?.Trim(), StringComparison.OrdinalIgnoreCase)
                && string.Equals(audio.Title?.Trim() ?? "", track.Title?.Trim() ?? "", StringComparison.OrdinalIgnoreCase)
                && audio.IsForced == track.IsForced && audio.IsHearingImpaired == track.IsHearingImpaired;
            if (first.MediaStreams!.Count(Matches) == 1 && other.MediaStreams!.Count(Matches) == 1) return true;
        }
        return false;
    }
}
