using System;
using System.Linq;
using Jellyfin.Plugin.Federation.Configuration;

namespace Jellyfin.Plugin.Federation.Services;

internal enum FriendAccessPurpose { Discovery, Playback, Download, Replica, Request }

/// <summary>Re-evaluate against the current pairing at use time, including on cache hits.</summary>
internal static class FriendPrivacyPolicy
{
    internal static bool Active(RemoteServer? friend)
        => friend is { Enabled: true, Privacy: not null }
            && (friend.Privacy.ExpiresUtc is not { } end || end.Kind == DateTimeKind.Utc && end > DateTime.UtcNow);

    internal static bool LibraryActive(RemoteServer friend, string? libraryId)
    {
        if (!Active(friend)) return false;
        var ends = friend.Privacy.LibraryExpirations;
        return ends != null && (ends.Count == 0 || (Guid.TryParse(libraryId, out var id) && id != Guid.Empty
            && ends.All(e => e != null && e.LibraryId != Guid.Empty && (e.LibraryId != id || (e.ExpiresUtc.Kind == DateTimeKind.Utc && e.ExpiresUtc > DateTime.UtcNow)))));
    }

    internal static bool HasScope(RemoteServer peer) => Active(peer) && (peer.ShareAllLibraries
        || peer.SharedLibraryFolderIds?.Any(id => LibraryActive(peer, id)) == true);

    internal static bool ShowsUser(RemoteServer peer, Guid user) => user != Guid.Empty && HasScope(peer)
        && (peer.Privacy.UserVisibility == PrivacyVisibility.All
            || (peer.Privacy.UserVisibility == PrivacyVisibility.Selected && peer.Privacy.UserIds?.Contains(user) == true));

    // Applies to introductions *and* the more privileged linked-server lending list.
    // Linking and friends-of-friends remain independent opt-ins.
    internal static bool ShowsFriend(RemoteServer peer, RemoteServer candidate) => Active(peer) && Active(candidate)
        && peer.Id != candidate.Id && candidate.Kind == ServerKind.Jellyfin && !candidate.IsThroughLink
        && (peer.Privacy.FriendVisibility == PrivacyVisibility.All
            || (peer.Privacy.FriendVisibility == PrivacyVisibility.Selected && peer.Privacy.FriendIds?.Contains(candidate.Id) == true));

    internal static bool Introductions(RemoteServer peer, PluginConfiguration config) => Active(peer) && config.AllowFriendsOfFriends
        && peer.Privacy.FriendVisibility is PrivacyVisibility.All or PrivacyVisibility.Selected;

    internal static bool MayIntroduce(RemoteServer peer, RemoteServer candidate) => ShowsFriend(peer, candidate)
        && FlexPrivacy.MayIntroduce(candidate) && !candidate.Paired && !string.IsNullOrWhiteSpace(candidate.IssuedApiKey)
        && !string.IsNullOrWhiteSpace(candidate.ApiKey) && ConfigValidator.IsValidServerUrl(candidate.Url);

    private static bool HasContributors(RemoteServer peer) => HasScope(peer)
        && (peer.Privacy.UserVisibility == PrivacyVisibility.All
            || (peer.Privacy.UserVisibility == PrivacyVisibility.Selected && peer.Privacy.UserIds is { Count: > 0 }));

    internal static bool Favorites(RemoteServer peer) => HasContributors(peer) && peer.Privacy.ShareFavorites
        && Plugin.Instance?.Configuration.ShareFavoritesWithFriends == true;

    internal static bool Popular(RemoteServer peer) => HasContributors(peer) && peer.Privacy.SharePopular
        && Plugin.Instance?.Configuration.SharePopularWithFriends == true;

    internal static ViewerReporting Reports(RemoteServer peer)
        => Active(peer) && Plugin.Instance?.Configuration.ShareViewersWithFriends == true
            && Enum.IsDefined(peer.Privacy.ViewerReports) ? peer.Privacy.ViewerReports : ViewerReporting.Off;

    internal static bool Named(RemoteServer peer, Guid user)
        => !peer.IsThroughLink && Reports(peer) == ViewerReporting.Named && ShowsUser(peer, user)
            // An outgoing request has no local library context. Share All alone
            // cannot prove another collection remains after a deadline passed.
            && (!peer.ShareAllLibraries || peer.Privacy.LibraryExpirations?.All(timer => timer != null
                && timer.ExpiresUtc.Kind == DateTimeKind.Utc && timer.ExpiresUtc > DateTime.UtcNow) == true);

    // Clients and tasks can outlive a configuration replacement. Never infer the
    // destination from the URL or a display name, and never drop the ACL subject.
    internal static bool MaySendName(RemoteServer destination, string? localUserId)
    {
        var current = Plugin.Instance?.Configuration.RemoteServers.FirstOrDefault(s => s.Id == destination.Id);
        return current != null && current.Kind == ServerKind.Jellyfin && current.ApiKey == destination.ApiKey
            && !string.IsNullOrEmpty(current.IssuedApiKey) && current.IssuedApiKey == destination.IssuedApiKey
            && current.FederationId == destination.FederationId && current.Url == destination.Url
            && Guid.TryParse(localUserId, out var user) && Named(current, user);
    }

    // Called inside the same critical section as the dedicated privacy writer.
    // A dashboard tab may still be submitting the pre-revocation server list.
    internal static void Preserve(PluginConfiguration current, PluginConfiguration incoming)
    {
        incoming.AllowFriendsOfFriends = current.AllowFriendsOfFriends;
        incoming.ShareViewersWithFriends = current.ShareViewersWithFriends;
        incoming.ShareFavoritesWithFriends = current.ShareFavoritesWithFriends;
        incoming.SharePopularWithFriends = current.SharePopularWithFriends;
        incoming.GloballyExcludedItemIds = current.GloballyExcludedItemIds;
        foreach (var row in incoming.RemoteServers)
        {
            var live = current.RemoteServers.FirstOrDefault(s => s.Id == row.Id);
            if (live == null)
            {
                // New connections only receive an inbound token through a handshake.
                row.IssuedApiKey = string.Empty;
                row.Privacy = new FriendPrivacy();
                continue;
            }

            row.Enabled = live.Enabled;
            row.SharingRevision = live.SharingRevision;
            row.Privacy = live.Privacy;
            row.IssuedApiKey = live.IssuedApiKey;
            row.ShareAllLibraries = live.ShareAllLibraries;
            row.SharedLibraryFolderIds = live.SharedLibraryFolderIds;
            row.ExcludedItemIds = live.ExcludedItemIds;
            row.RemoteUserAccessRules = live.RemoteUserAccessRules;
            row.FriendUserAccessRules = live.FriendUserAccessRules;
            row.AllowDownloads = live.AllowDownloads;
            row.AllowBulkDownloads = live.AllowBulkDownloads;
            row.AllowRemoteTranscode = live.AllowRemoteTranscode;
            row.MonthlyDataCapGb = live.MonthlyDataCapGb;
            row.MaxConcurrentStreams = live.MaxConcurrentStreams;
            // Re-read inside SharingLock: the controller may have prepared its
            // snapshot before an unlink, direction change or handshake finished.
            row.Linked = live.Linked;
            row.LinkedAtUtc = live.LinkedAtUtc;
            row.LinkKey = live.LinkKey;
            row.IssuedLinkKey = live.IssuedLinkKey;
            row.LinkCatalog = live.LinkCatalog;
            row.LinkCatalogPeer = live.LinkCatalogPeer;
            row.AllowedExternalLibraryIds = live.AllowedExternalLibraryIds;
        }
    }

    // Bind even long-lived user sessions to the original row and keys. Never
    // serialize this fingerprint in a peer response or use it as an access grant.
    internal static string? Pairing(string federationId)
    {
        var row = Plugin.Instance?.Configuration.RemoteServers.FirstOrDefault(s => !s.IsThroughLink
            && string.Equals(s.FederationId, federationId, StringComparison.OrdinalIgnoreCase));
        return row == null ? null : BorrowedViewer.Link(row);
    }

    internal static DateTime NextDeadline(RemoteServer peer, DateTime now)
    {
        if (peer.Privacy?.LibraryExpirations == null) return DateTime.MinValue;
        var next = peer.Privacy.ExpiresUtc ?? DateTime.MaxValue;
        foreach (var timer in peer.Privacy.LibraryExpirations)
        {
            if (timer == null || timer.ExpiresUtc.Kind != DateTimeKind.Utc) return DateTime.MinValue;
            if (timer.ExpiresUtc > now && timer.ExpiresUtc < next) next = timer.ExpiresUtc;
        }
        return next;
    }
}
