using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Federation.Services
{
    internal static class FederationRating
    {
        internal static string? Resolve(FederationItemCache? cache, string? serverId, Guid remoteItemId, string? ownRating)
        {
            if (!string.IsNullOrWhiteSpace(ownRating) || cache == null || string.IsNullOrEmpty(serverId))
            {
                return ownRating;
            }

            var key = cache.TryGetLocalKeyForRemoteItem(serverId, remoteItemId);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            for (var depth = 0; depth < 64 && !string.IsNullOrEmpty(key) && visited.Add(key); depth++)
            {
                var entry = cache.GetEntryByKey(key);
                if (entry == null)
                {
                    break;
                }

                var sources = entry.GetSourcesSnapshot();
                var exact = sources.FirstOrDefault(s => s.ServerId == serverId && (depth > 0 || s.RemoteItemId == remoteItemId));
                if (!string.IsNullOrWhiteSpace(exact?.OfficialRating)) return exact.OfficialRating;
                if (exact?.OfficialRating == null && !string.IsNullOrWhiteSpace(entry.Metadata.OfficialRating))
                {
                    // A cached shared rating has no provenance on older versions.
                    // An unknown nonempty rating fails closed under a ceiling;
                    // null would mean an explicitly unrated item (allowed).
                    return exact != null && sources.Length == 1 ? entry.Metadata.OfficialRating : "unknown-source-rating";
                }

                key = entry.ParentKey;
            }

            return ownRating;
        }

        internal static string? Resolve(ILibraryManager libraryManager, Guid itemId)
        {
            var visited = new HashSet<Guid>();
            for (var depth = 0; depth < 64 && itemId != Guid.Empty && visited.Add(itemId); depth++)
            {
                var item = libraryManager.GetItemById(itemId);
                if (item == null)
                {
                    break;
                }

                if (!string.IsNullOrWhiteSpace(item.OfficialRating))
                {
                    return item.OfficialRating;
                }

                itemId = item.ParentId;
            }

            return null;
        }
    }
}
