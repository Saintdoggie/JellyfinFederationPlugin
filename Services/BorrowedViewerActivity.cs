using System;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services;

// Neither message carries a user, device, playback identifier, title, address or
// bearer token. Only the server which actually served the grant can resolve it.
public sealed record BorrowedViewerPulse(string Proof, bool Stopped);
public sealed record LinkedViewerPulse(string Owner, string Proof, bool Stopped);

internal static class BorrowedViewer
{
    internal static string Proof(string token, Guid item, Guid user)
        => Digest($"original-viewer\n{token}\n{item:N}\n{user:N}");

    // Match the exact lent row, not merely a potentially stale federation id.
    internal static string Owner(RemoteServer server, string proof)
        => Digest($"original-owner\n{server.FederationId}\n{server.Url.TrimEnd('/')}\n{server.ApiKey}\n{proof}");

    internal static string Link(RemoteServer link)
        => Digest($"{link.Id}\n{link.FederationId}\n{link.Url}\n{link.ApiKey}\n{link.IssuedApiKey}\n{link.LinkKey}\n{link.IssuedLinkKey}");

    private static string Digest(string input) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
}

public sealed partial class FederationRemoteViewerService
{
    // A receipt is only meaningful on C. It grants no access and is consumed
    // on stop. One anonymous card per actual viewer-bound original grant.
    private readonly MemoryCache _openedOriginals = new(new MemoryCacheOptions { SizeLimit = 4096 });
    private sealed record Original(Guid Item, Guid User);

    internal void OriginalOpened(string pairing, string proof, Guid item, Guid user)
        => _openedOriginals.Set((pairing, proof), new Original(item, user), new MemoryCacheEntryOptions
        {
            Size = 1, SlidingExpiration = Silence, AbsoluteExpirationRelativeToNow = PeerPlaybackGrants.Lifetime
        });

    internal async Task<int> ReceiveBorrowedAsync(RemoteServer caller, BorrowedViewerPulse pulse)
    {
        // Too long to be addressed by a 64-character Peer/Viewers key. No
        // other endpoint can update or stop this anonymous session by name.
        var pairing = BorrowedViewer.Link(caller);
        var lease = new FriendPrivacyLease(caller);
        var key = caller.Id + "|borrowed:" + pairing + pulse.Proof;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var receipt = (pairing, pulse.Proof);
            if (pulse.Stopped || Plugin.Instance?.Configuration.ShowFriendsViewers != true
                || !_openedOriginals.TryGetValue(receipt, out Original? original) || original == null
                || !lease.Current() || BorrowedViewer.Link(caller) != pairing
                || !_peerAccess.IsItemVisible(caller, original.User.ToString("N"), original.Item))
            {
                _openedOriginals.Remove(receipt);
                await EndAsync(key).ConfigureAwait(false);
                return pulse.Stopped ? 204 : 403;
            }

            if (!_viewers.TryGetValue(key, out var viewer))
            {
                if (_viewers.Keys.Count(k => k.StartsWith(caller.Id + "|", StringComparison.Ordinal)) >= MaxViewersPerFriend) return 429;
                var session = await _sessions.LogSessionActivity("Federation", "0", DeviceIdPrefix + Guid.NewGuid().ToString("N"),
                    "Linked playback", "0.0.0.0", null!).ConfigureAwait(false);
                if (session.UserId != Guid.Empty) return 403;
                viewer = new Viewer(session, "Linked playback", "Anonymous viewer") { ItemId = original.Item, Route = FederatedRoute.Direct };
                _viewers[key] = viewer;
            }

            viewer.Permission = lease;
            if (!viewer.Visible)
            {
                _openedOriginals.Remove(receipt);
                await EndAsync(key).ConfigureAwait(false);
                return 403;
            }

            viewer.LastReportUtc = UtcNow();
            viewer.Session.UserName = viewer.ViewerName;
            if (!viewer.Started)
            {
                await _sessions.OnPlaybackStart(new PlaybackStartInfo
                {
                    ItemId = viewer.ItemId, MediaSourceId = viewer.ItemId.ToString("N"), SessionId = viewer.Session.Id,
                    PlayMethod = PlayMethod.DirectStream, CanSeek = false
                }).ConfigureAwait(false);
                viewer.Started = true;
            }
            else
            {
                await _sessions.OnPlaybackProgress(new PlaybackProgressInfo
                {
                    ItemId = viewer.ItemId, MediaSourceId = viewer.ItemId.ToString("N"), SessionId = viewer.Session.Id,
                    PlayMethod = PlayMethod.DirectStream, CanSeek = false
                }).ConfigureAwait(false);
            }

            return 204;
        }
        catch (Exception ex)
        {
            await EndAsync(key).ConfigureAwait(false);
            _logger.LogDebug(ex, "[Federation] Could not show a borrowed original");
            return 500;
        }
        finally
        {
            _gate.Release();
        }
    }
}

public sealed partial class FederationViewerReporter
{
    // Keep a slow or unsupported two-hop route out of the direct viewer queue.
    private Channel<BorrowedSend>? _borrowedQueue;
    internal sealed record BorrowedSend(PeerPlaybackGrants.Issuer Origin, LinkedViewerPulse Pulse);

    private BorrowedSend? BorrowedGrant(RemoteServer owner, FederatedSource source, Guid user, Guid item, string? mediaSourceId)
    {
        var grant = PeerPlaybackGrants.FindDirect(user, item, mediaSourceId);
        if (grant == null || !grant.Origin.Matches(owner) || grant.RemoteItemId != source.RemoteItemId
            || (!string.IsNullOrEmpty(grant.RemoteMediaSourceId) && (!Guid.TryParse(grant.RemoteMediaSourceId, out var selected) || selected != grant.RemoteItemId))
            || string.IsNullOrEmpty(grant.Token) || !CanBorrow(owner, out var lender)
            || grant.Origin.LenderBinding != BorrowedViewer.Link(lender)) return null;
        var proof = BorrowedViewer.Proof(grant.Token, grant.RemoteItemId, user);
        return new(grant.Origin, new(BorrowedViewer.Owner(owner, proof), proof, false));
    }

    private bool CanBorrow(RemoteServer owner, out RemoteServer lender)
    {
        lender = _federationManager.GetServer(owner.ViaLinkedServerId)!;
        return FriendPrivacyPolicy.Reports(owner) != ViewerReporting.Off
            && owner is { Enabled: true, IsThroughLink: true, Kind: ServerKind.Jellyfin, Paired: false, Linked: false, StreamingMode: StreamingMode.Direct }
            && !string.IsNullOrWhiteSpace(owner.FederationId) && !string.IsNullOrEmpty(owner.ApiKey)
            && lender is { Linked: true } && FriendPrivacyPolicy.Reports(lender) != ViewerReporting.Off && LinkedServerService.CannotLink(lender) == null
            && !string.IsNullOrEmpty(lender.LinkKey) && !string.IsNullOrEmpty(lender.IssuedLinkKey)
            && !Plugin.Instance!.Configuration.RemoteServers.Any(s => !s.IsThroughLink && LinkedServerService.SameServer(s, owner.FederationId, owner.Url));
    }

    private async Task SendBorrowedAsync(ChannelReader<BorrowedSend> queue, CancellationToken token)
    {
        await foreach (var send in queue.ReadAllAsync(token).ConfigureAwait(false))
        {
            try
            {
                if (Plugin.Instance?.Configuration.ShareViewersWithFriends != true
                    || _federationManager.GetServer(send.Origin.ServerId) is not { } owner || !send.Origin.Matches(owner)
                    || !CanBorrow(owner, out var lender)
                    || lender.Id != send.Origin.LenderId || BorrowedViewer.Link(lender) != send.Origin.LenderBinding
                    || BorrowedViewer.Owner(owner, send.Pulse.Proof) != send.Pulse.Owner
                    || _federationManager.GetClient(lender.Id) is not { } client
                    || !client.CurrentPairing || BorrowedViewer.Link(client.ServerConfig) != send.Origin.LenderBinding) continue;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                await client.SendLinkAsync<LinkAnswer>(HttpMethod.Post, "BorrowedViewer", send.Pulse, lender.LinkKey, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogDebug("[Federation] Borrowed viewer report skipped ({Reason})", ex.GetType().Name);
            }
        }
    }
}
