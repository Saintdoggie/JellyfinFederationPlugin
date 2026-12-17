using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Federation.Configuration;

namespace Jellyfin.Plugin.Federation.Services;

// Reuse the expensive local scan, never a previous friend's consent. Only
// aggregate counts leave this process. Bound the additional per-user samples.
internal sealed class FriendPrivacyRanking
{
    private readonly IReadOnlyList<(Guid Id, int Count)> _all;
    private readonly (Guid Title, Guid User, DateTime At)[] _samples;
    private readonly int _limit;

    internal FriendPrivacyRanking(IReadOnlyList<(Guid Id, int Count)> all,
        IEnumerable<(Guid Title, Guid User, DateTime At)> contributions, int limit)
    {
        _all = all;
        _limit = limit;
        _samples = contributions.GroupBy(x => x.User)
            .SelectMany(group => group.OrderByDescending(x => x.At).DistinctBy(x => x.Title).Take(limit))
            .Take(65536).ToArray();
    }

    internal IReadOnlyList<(Guid Id, int Count)> For(RemoteServer peer)
    {
        if (peer.Privacy.UserVisibility == PrivacyVisibility.All) return _all;
        if (peer.Privacy.UserVisibility != PrivacyVisibility.Selected || peer.Privacy.UserIds == null)
            return Array.Empty<(Guid, int)>();
        var allowed = peer.Privacy.UserIds.ToHashSet();
        return FederationFriendFavoritesService.Rank(_samples.Where(x => allowed.Contains(x.User))
            .Select(x => (x.Title, x.At))).Take(_limit).ToArray();
    }
}
