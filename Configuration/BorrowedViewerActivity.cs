using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Federation.Api;

public partial class FederationController
{
    private static bool ValidDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitUpper);

    // A: require the owner-to-owner channel. A lends the row but never opens a
    // card, and can only forward the fixed receipt to that exact direct friend.
    [HttpPost("Peer/Linked/BorrowedViewer")]
    [AllowAnonymous]
    public async Task<IActionResult> LinkedBorrowedViewer([FromBody] LinkedViewerPulse? pulse, CancellationToken cancellationToken)
    {
        var link = FederationTokenAuth.ResolveCaller(Request);
        if (link == null || !LinkedServerService.IsLinkedCaller(link, Request.Headers[RemoteServerClient.OwnerKeyHeader].ToString())
            || LinkedServerService.CannotLink(link) != null || string.IsNullOrEmpty(link.LinkKey)) return Unauthorized();
        if (pulse == null || !ValidDigest(pulse.Proof) || !ValidDigest(pulse.Owner)) return BadRequest();
        var owner = Plugin.Instance!.Configuration.RemoteServers.FirstOrDefault(s =>
            s is { Enabled: true, Kind: ServerKind.Jellyfin, IsThroughLink: false, Paired: false, Linked: false }
            && s.Id != link.Id && !string.IsNullOrWhiteSpace(s.FederationId) && !string.IsNullOrEmpty(s.ApiKey)
            && !LinkedServerService.SameServer(link, s.FederationId, s.Url) && ConfigValidator.IsValidServerUrl(s.Url)
            && FederationTokenAuth.FixedTimeEquals(BorrowedViewer.Owner(s, pulse.Proof), pulse.Owner));
        if (owner == null || !FriendPrivacyPolicy.ShowsFriend(link, owner)
            || FriendPrivacyPolicy.Reports(owner) == ViewerReporting.Off) return StatusCode(403);
        var status = await _clientFactory.GetClient(owner).PostPeerAsync("BorrowedViewer",
            new BorrowedViewerPulse(pulse.Proof, pulse.Stopped), cancellationToken).ConfigureAwait(false);
        return status is >= 200 and < 300 ? NoContent() : StatusCode(403);
    }

    [HttpPost("Peer/BorrowedViewer")]
    [AllowAnonymous]
    public async Task<IActionResult> PeerBorrowedViewer([FromBody] BorrowedViewerPulse? pulse)
    {
        var caller = FederationTokenAuth.ResolveCaller(Request);
        if (caller is not { Kind: ServerKind.Jellyfin, IsThroughLink: false, Paired: false, Linked: false }) return Unauthorized();
        if (pulse == null || !ValidDigest(pulse.Proof)) return BadRequest();
        if (_remoteViewers == null) return StatusCode(403);
        return StatusCode(await _remoteViewers.ReceiveBorrowedAsync(caller, pulse).ConfigureAwait(false));
    }

    // Called only on DirectStream's native branch, after the stream grant and
    // limits have been checked. Neither a token mint nor a probe opens a card.
    internal void ObserveBorrowedOriginal(RemoteServer? caller, Guid item, string token, string? remoteUser,
        bool download, int? appliedCap, string? mediaSourceId)
    {
        if (_remoteViewers == null || download || appliedCap is > 0 || !HttpMethods.IsGet(Request.Method)
            || caller is not { Enabled: true, Kind: ServerKind.Jellyfin, IsThroughLink: false, Linked: false, Paired: false }
            || Plugin.Instance?.Configuration.ShowFriendsViewers != true || !Guid.TryParse(remoteUser, out var user) || user == Guid.Empty
            || (!string.IsNullOrEmpty(mediaSourceId) && (!Guid.TryParse(mediaSourceId, out var selected) || selected != item))) return;
        var proof = BorrowedViewer.Proof(token, item, user);
        var pairing = BorrowedViewer.Link(caller);
        Response.OnStarting(() =>
        {
            if (Response.StatusCode is 200 or 206 && Response.ContentLength != 0)
                _remoteViewers.OriginalOpened(pairing, proof, item, user);
            return Task.CompletedTask;
        });
    }
}
