using System;
using System.Threading;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using static Jellyfin.Plugin.Federation.Services.PlaybackCacheEpisodes;

namespace Jellyfin.Plugin.Federation.Api;

public partial class FederationController
{
    private static readonly SemaphoreSlim NextChecks = new(1, 1);

    // No speculative media request: the original-file relay uses Static=true.
    // Perform only the exact native playback grant exchange, not a session,
    // a linked fallback, an activity receipt, or a read of a library path.
    [HttpPost("Peer/PlaybackCache/Next")]
    [AllowAnonymous]
    [RequestSizeLimit(2048)]
    public IActionResult PreparePlaybackCacheNext([FromBody] PlaybackCacheNextRequest? ask)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (!Enabled || _limits == null) return StatusCode(403);
        if (ask == null || ask.Current == Guid.Empty || ask.Next == Guid.Empty || ask.Current == ask.Next
            || !PlaybackCacheProtocol.Hex(ask.Revision) || ask.Consent is not { Length: 129 }
            || !PlaybackCacheProtocol.Hex(ask.Nonce)) return StatusCode(400);
        if (!NextChecks.Wait(0)) return StatusCode(429);
        try
        {
            var epoch = ConsentEpoch;
            var peer = FederationTokenAuth.ResolveCaller(Request);
            var user = Request.Headers[RemoteServerClient.RemoteUserIdHeader].ToString();
            var grant = Request.Headers[CurrentHeader].ToString();
            if (peer == null || !Eligible(peer) || !Guid.TryParseExact(user, "N", out var viewer) || viewer == Guid.Empty
                || grant.Length is 0 or > 256 || !HasConsent(peer.IssuedApiKey, ask.Revision, ask.Consent)
                || !ClaimUpload(ask.Consent))
                return StatusCode(403);
            var link = BorrowedViewer.Link(peer);
            bool AuthorizedNow()
            {
                var current = FederationTokenAuth.ResolveCaller(Request);
                if (current == null || !Eligible(current) || link != BorrowedViewer.Link(current)
                    || _limits.ActiveStreams(current.FederationId) == 0 || HttpContext.RequestAborted.IsCancellationRequested
                    || !_playbackTokens.TryValidate(grant, ask.Current.ToString("N"), out var origin, out var purpose, out var actor)
                    || origin != current.FederationId || purpose != FederationTokenPurpose.Playback || actor != user
                    || !_peerAccess.IsItemVisible(current, user, ask.Current) || !_peerAccess.IsItemVisible(current, user, ask.Next)) return false;
                return !HttpContext.RequestAborted.IsCancellationRequested && epoch == ConsentEpoch
                    && Eligible(current) && link == BorrowedViewer.Link(current);
            }

            bool ExactPair() => _libraryManager.GetItemById(ask.Current) is Episode now && now.SeriesId == ask.Series
                && now.SeasonId == ask.Season && now.ParentIndexNumber == ask.SeasonNumber && now.IndexNumber == ask.EpisodeNumber
                && PlaybackCacheEpisodes.Next(_libraryManager, now)?.Id == ask.Next
                && CacheNativeRevision(peer, ask.Current, grant, viewer) == ask.Revision;

            // Check access before discovery and after the potentially slow library lookups.
            if (!AuthorizedNow() || !ExactPair() || CacheNativeRevision(peer, ask.Next, grant, viewer) is not { } source
                || !AuthorizedNow()) return StatusCode(403);
            if (!_playbackTokens.TryIssue(ask.Next.ToString("N"), peer.FederationId, FederationTokenPurpose.Playback,
                user, out var prepared, out _) || prepared == null) return StatusCode(429);
            if (!ExactPair() || CacheNativeRevision(peer, ask.Next, grant, viewer) != source
                || CacheNativeRevision(peer, ask.Next, prepared, viewer) is not { } revision || !AuthorizedNow()) return StatusCode(403);
            Response.Headers[PlaybackCacheProtocol.ProofHeader] = Receipt(peer.IssuedApiKey, ask, viewer, revision, prepared);
            Response.Headers[PlaybackCacheProtocol.RevisionHeader] = revision;
            Response.Headers[GrantHeader] = prepared;
            return NoContent();
        }
        catch (Exception) { return StatusCode(503); }
        finally { NextChecks.Release(); }
    }
}
