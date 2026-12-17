using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.SyncPlay;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Federation.Configuration;

public sealed record PlaybackRecoveryRequest(Guid ItemId, string PlaySessionId, long PositionTicks,
    int AudioStreamIndex, int SubtitleStreamIndex, bool Slow, Guid? OfferId = null, bool WebPlaylist = false);

public sealed record PlaybackRecoveryPlan(string MediaSourceId, long StartTimeTicks, int AudioStreamIndex,
    int SubtitleStreamIndex, int Height, bool Automatic, Guid OfferId);

/// <summary>Offers a selector, not a capability. Jellyfin must still negotiate a
/// fresh PlaybackInfo for this user and the exact named copy before playing.</summary>
[ApiController]
[Authorize]
[Route("Plugins/Federation/Playback/Recovery")]
public sealed class PlaybackRecoveryController(IAuthorizationContext authorization, ILibraryManager library,
    FederationLibraryManager manager, RemoteAccessControlService access, PlaybackRecoverySessions sessions,
    ISyncPlayManager sync, AdaptiveSourceRanking ranking, PlaybackRouteMetrics metrics, WanBandwidthMonitor monitor) : ControllerBase
{
    [HttpPost]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Recover([FromBody] PlaybackRecoveryRequest request)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (request.ItemId == Guid.Empty || request.PlaySessionId is not { Length: > 0 and <= 128 }
            || request.PositionTicks <= 0 || request.AudioStreamIndex is < 0 or > 65535
            || request.SubtitleStreamIndex is < -1 or > 65535) return BadRequest();
        var auth = await authorization.GetAuthorizationInfo(HttpContext).ConfigureAwait(false);
        if (auth is not { IsAuthenticated: true, User: { } user, DeviceId: { Length: > 0 } device } || user.Id == Guid.Empty)
            return Unauthorized();
        var play = sessions.Find(user.Id, device, request);
        if (play == null || sync.IsUserActive(user.Id)) return Conflict();
        if (request.PositionTicks >= play.Identity.Duration) return BadRequest();
        if (!sessions.Enter(play, request, out var offer)) return request.OfferId.HasValue ? Conflict() : StatusCode(429);
        try
        {
            bool Visible() => auth.IsAuthenticated && auth.User?.Id == user.Id && auth.DeviceId == device
                && user.HasPermission(PermissionKind.EnableMediaPlayback) && !user.HasPermission(PermissionKind.IsDisabled)
                && library.GetItemById<BaseItem>(play.Item, user) is { } item && FederationLibraryManager.GetFederationKey(item) == play.Key
                && library.GetItemList(new InternalItemsQuery(user) { ItemIds = new[] { play.Item }, Recursive = true, Limit = 1 }).Any(i => i.Id == play.Item);
            if (!Visible()) return StatusCode(403);
            var entry = manager.Cache.GetEntryByKey(play.Key);
            if (entry == null) return NotFound();
            var copies = entry.GetSourcesSnapshot();
            var original = copies.FirstOrDefault(s => SourceCandidateFactory.Key(s) == play.Copy);
            if (original == null || original.RecoveryIdentity != play.Identity || PlaybackRecoverySessions.TrackStamp(original) != play.Tracks || original.LinkedRevision != null
                || Allowed(entry, original, user.Id) is not { } origin || PlaybackRecoverySessions.Pairing(origin) != play.Pairing)
                return StatusCode(403);

            var candidates = new List<SourceCandidate>();
            foreach (var copy in copies)
            {
                if (offer != null && FederationMediaSourceProvider.BuildSourceId(copy) != offer.Plan.MediaSourceId) continue;
                if (copy.ServerId == original.ServerId || !HandoffStandby.MaySwitch(play.Item, null, original, copy)
                    || request.PositionTicks >= copy.RunTimeTicks || !Tracks(original, copy.MediaStreams, request).HasValue
                    || !Online(copy) || Allowed(entry, copy, user.Id) is not { } peer) continue;
                var candidate = SourceCandidateFactory.FromCached(copy, peer, monitor, Plugin.Instance?.Configuration);
                var route = metrics.Snapshot(user.Id, device, peer.Id,
                    peer.StreamingMode == StreamingMode.Direct ? FederatedRoute.Direct : FederatedRoute.Relay);
                candidates.Add(candidate with { RouteMbps = route?.MeasuredMbps, RecentlyStalled = route?.RecentlyStalled == true,
                    Reliability = ranking.Reliability(peer.Id) });
            }

            if (candidates.Count == 0) return NotFound();
            var ranked = SourceSelectionScorer.Rank(candidates, new ViewerDevice(ViewerClientKind.Web)).Ranked.Select(r => r.Candidate);
            // Sustained starvation on a large original: prefer a smaller playable
            // copy. A dead host alone is not evidence the viewer needs less quality.
            var choices = ranked.OrderBy(c => request.Slow && original.Bitrate is > 0
                && c.BitrateBps > 0 && c.BitrateBps < original.Bitrate ? 0 : 1);
            foreach (var choice in choices.Take(2))
            {
                var copy = copies.First(s => SourceCandidateFactory.Key(s) == choice.Key);
                if (Allowed(entry, copy, user.Id) is not { } server || manager.GetClient(copy.ServerId) is not { } client) continue;
                var pairing = PlaybackRecoverySessions.Pairing(server);
                var identity = copy.RecoveryIdentity;
                if (PlaybackRecoverySessions.Pairing(client.ServerConfig) != pairing || identity == null
                    || (offer != null && (offer.Pairing != pairing || offer.Identity != identity))) continue;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                // The ordinary cached PlaybackInfo is not a current permission check.
                var actual = await client.GetItemAsync(copy.RemoteItemId.ToString("N"), cancellationToken: timeout.Token,
                    localActingUserId: user.Id.ToString("N")).ConfigureAwait(false);
                HttpContext.RequestAborted.ThrowIfCancellationRequested();
                if (!ReferenceEquals(play, sessions.Find(user.Id, device, request)) || sync.IsUserActive(user.Id)) return Conflict();
                if (!Visible() || manager.Cache.GetEntryByKey(play.Key) is not { } current
                    || !current.GetSourcesSnapshot().Contains(original) || original.RecoveryIdentity != play.Identity || PlaybackRecoverySessions.TrackStamp(original) != play.Tracks
                    || Allowed(current, original, user.Id) is not { } first || PlaybackRecoverySessions.Pairing(first) != play.Pairing)
                    return StatusCode(403);
                if (timeout.IsCancellationRequested || actual == null || actual.Id != copy.RemoteItemId || actual.Type.ToString() != entry.ItemType
                    || actual.Etag != null || !Online(copy) || !current.GetSourcesSnapshot().Contains(copy)
                    || copy.RecoveryIdentity != identity || !HandoffStandby.MaySwitch(play.Item, null, original, copy)
                    || PlaybackRecoveryIdentity.From(actual, entry.ItemType) != identity
                    || Allowed(current, copy, user.Id) is not { } allowed || PlaybackRecoverySessions.Pairing(allowed) != pairing
                    || Tracks(original, actual.MediaStreams, request) is not { } tracks) continue;
                var plan = new PlaybackRecoveryPlan(FederationMediaSourceProvider.BuildSourceId(copy), request.PositionTicks,
                    tracks.Audio, tracks.Subtitle, choice.Height, request.Slow && original.Bitrate is > 0
                        && choice.BitrateBps > 0 && choice.BitrateBps <= original.Bitrate && Plugin.Instance?.Configuration.SmartSourceSelection == true,
                    offer?.Plan.OfferId ?? Guid.NewGuid());
                if (offer != null && (plan != offer.Plan || offer.Until <= sessions.Now())) return Conflict();
                if (offer == null) sessions.OfferOnce(play, request, plan, pairing, identity);
                return Ok(plan);
            }

            return NotFound();
        }
        finally { sessions.Exit(play); }
    }

    private static bool Online(FederatedSource source)
        => FederationItemPersistenceService.AvailabilityOverride?.IsOffline(source.ServerId) != true;

    private RemoteServer? Allowed(FederatedCacheEntry entry, FederatedSource source, Guid viewer)
        => manager.GetServer(source.ServerId) is { Enabled: true, Kind: ServerKind.Jellyfin, IsThroughLink: false } server
            && !string.IsNullOrWhiteSpace(server.ApiKey) && !LinkCatalog.IsHiddenLinkedSource(server)
            && access.IsAllowed(server, viewer, entry.MappingName, source.RemoteItemId) ? server : null;

    internal static (int Audio, int Subtitle)? Tracks(FederatedSource original, MediaStream[]? streams, PlaybackRecoveryRequest request)
    {
        int? Match(MediaStreamType type, int index)
        {
            if (type == MediaStreamType.Subtitle && index == -1) return -1;
            var selected = original.MediaStreams?.Where(s => s.Type == type && s.Index == index).ToList();
            if (selected is not { Count: 1 } || streams == null) return null;
            var old = selected[0];
            if (string.IsNullOrWhiteSpace(old.Language) || old.Language.ToLowerInvariant() is "und" or "unk") return null;
            var matches = streams.Where(s => s.Type == type && s.Index >= 0 && !string.IsNullOrWhiteSpace(s.Language)
                && DevicePlayFit.SameLanguage(s.Language, old.Language) && s.IsForced == old.IsForced
                && s.IsHearingImpaired == old.IsHearingImpaired
                && string.Equals(old.Title?.Trim() ?? "", s.Title?.Trim() ?? "", StringComparison.OrdinalIgnoreCase)).ToList();
            return matches.Count == 1 ? matches[0].Index : null;
        }

        return Match(MediaStreamType.Audio, request.AudioStreamIndex) is int audio
            && Match(MediaStreamType.Subtitle, request.SubtitleStreamIndex) is int subtitle ? (audio, subtitle) : null;
    }
}
