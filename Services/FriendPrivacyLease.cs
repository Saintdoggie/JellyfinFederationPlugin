using System;
using System.Linq;
using Jellyfin.Plugin.Federation.Configuration;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>
/// Invalidation only, never an authorization grant. Capture before a slow call
/// and discard its result if the pairing, sharing scope or deadlines changed.
/// ACL writers replace their lists. Check identity and count so even a newly
/// added exclusion invalidates a response before another buffer is sent.
/// </summary>
internal sealed class FriendPrivacyLease(RemoteServer peer)
{
    private readonly string _id = peer.Id;
    private readonly string _url = peer.Url;
    private readonly string _federation = peer.FederationId;
    private readonly string _inbound = peer.IssuedApiKey;
    private readonly string _outbound = peer.ApiKey;
    private readonly string _issuedLink = peer.IssuedLinkKey;
    private readonly string _link = peer.LinkKey;
    private readonly FriendPrivacy _policy = peer.Privacy;
    private readonly DateTime _deadline = FriendPrivacyPolicy.NextDeadline(peer, DateTime.UtcNow);
    private readonly bool _shareAll = peer.ShareAllLibraries;
    private readonly bool _downloads = peer.AllowDownloads;
    private readonly bool _bulk = peer.AllowBulkDownloads;
    private readonly bool _convert = peer.AllowRemoteTranscode;
    private readonly bool _linked = peer.Linked;
    private readonly object? _folders = peer.SharedLibraryFolderIds;
    private readonly object? _rules = peer.RemoteUserAccessRules;
    private readonly object? _exclusions = peer.ExcludedItemIds;
    private readonly object? _global = Plugin.Instance?.Configuration.GloballyExcludedItemIds;
    private readonly int _count = Count(peer);

    private static int Count(RemoteServer row)
        => (row.SharedLibraryFolderIds?.Count ?? 0) + (row.RemoteUserAccessRules?.Count ?? 0)
            + (row.ExcludedItemIds?.Count ?? 0) + (row.Privacy?.LibraryExpirations?.Count ?? 0)
            + (Plugin.Instance?.Configuration.GloballyExcludedItemIds?.Count ?? 0);

    internal bool Current()
        => Plugin.Instance?.Configuration.RemoteServers.Contains(peer) == true && FriendPrivacyPolicy.Active(peer)
            && peer.Id == _id && peer.Url == _url && peer.FederationId == _federation
            && peer.IssuedApiKey == _inbound && peer.ApiKey == _outbound && peer.LinkKey == _link && peer.IssuedLinkKey == _issuedLink
            && peer.Privacy == _policy && DateTime.UtcNow < _deadline && peer.Linked == _linked
            && peer.ShareAllLibraries == _shareAll && peer.AllowDownloads == _downloads && peer.AllowBulkDownloads == _bulk
            && peer.AllowRemoteTranscode == _convert && peer.SharedLibraryFolderIds == _folders && peer.RemoteUserAccessRules == _rules
            && peer.ExcludedItemIds == _exclusions && Plugin.Instance.Configuration.GloballyExcludedItemIds == _global && Count(peer) == _count;
}
