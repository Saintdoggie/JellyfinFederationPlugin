using System;
using System.Collections.Concurrent;
using Jellyfin.Plugin.Federation.Configuration;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Receiver side: the friend Playback token behind each media source this
    /// server just offered a viewer, so the remote-transcode filter can hand that
    /// viewer's transcode/subtitle requests to the friend without minting again.
    /// Keyed by viewer, item and media source id (what the player's requests carry).
    /// A token is bound by the friend to that viewer, so it is never shared across
    /// viewers.
    /// </summary>
    public static class PeerPlaybackGrants
    {
        /// <summary>Kept a little under the friend's 24 h token lifetime.</summary>
        internal static readonly TimeSpan Lifetime = TimeSpan.FromHours(20);

        private static readonly ConcurrentDictionary<(Guid User, Guid Item, string Source), Grant> Grants = new();

        private static readonly ConcurrentDictionary<(Guid User, Guid Item, string Source), Grant> DirectGrants = new();

        /// <summary>Clock, replaceable in tests.</summary>
        internal static Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

        // Snapshot before requesting a token, never from a mutable row after the await.
        // Link hashes both directions' keys, the configured URL and federation identity.
        internal sealed record Issuer(string ServerId, string Binding, string PeerBase, string LenderId, string? LenderBinding)
        {
            internal static Issuer Capture(RemoteServer peer)
            {
                var lender = peer.IsThroughLink ? Configured(peer.ViaLinkedServerId) : null;
                return new(peer.Id, BorrowedViewer.Link(peer), RemoteServerClientFactory.EffectiveUrl(peer).TrimEnd('/'),
                    peer.ViaLinkedServerId, lender == null ? null : BorrowedViewer.Link(lender));
            }

            private static RemoteServer? Configured(string id) => Plugin.Instance?.Configuration.RemoteServers.Find(s => s.Id == id);

            internal bool Matches(RemoteServer? peer) => peer != null && FriendPrivacyPolicy.Active(peer)
                && FederationMediaSourceProvider.IsPeerDirect(peer) && !LinkCatalog.IsHiddenLinkedSource(peer)
                && this == Capture(peer);

            internal bool Current() => Matches(Configured(ServerId));
        }

        /// <summary>Remembers the grant behind one offered source.</summary>
        internal static void Record(Guid userId, Guid itemId, string sourceId, Issuer issuer, Guid remoteItemId, string token, string? remoteMediaSourceId = null)
            => Store(Grants, userId, itemId, sourceId, issuer, remoteItemId, token, remoteMediaSourceId);

        /// <summary>The grant for this viewer's source, or null when unknown, replaced or expired.</summary>
        public static Grant? Find(Guid userId, Guid itemId, string? sourceId)
            => Lookup(Grants, userId, itemId, sourceId);

        /// <summary>No-conversion grants for subtitles, fonts and copy plays only.</summary>
        internal static void RecordDirect(Guid userId, Guid itemId, string sourceId, Issuer issuer, Guid remoteItemId, string token, string? remoteMediaSourceId = null)
            => Store(DirectGrants, userId, itemId, sourceId, issuer, remoteItemId, token, remoteMediaSourceId);

        /// <summary>The no-conversion grant for a source, or null.</summary>
        public static Grant? FindDirect(Guid userId, Guid itemId, string? sourceId)
            => Lookup(DirectGrants, userId, itemId, sourceId);

        private static void Store(ConcurrentDictionary<(Guid, Guid, string), Grant> grants, Guid user, Guid item,
            string source, Issuer issuer, Guid remoteItem, string token, string? remoteSource)
        {
            Prune();
            var key = (user, item, Normalize(source));
            var grant = new Grant(issuer, remoteItem, token, UtcNow() + Lifetime, remoteSource);
            // An older negotiation must not overwrite a replacement between
            // checking the live row and publishing its result.
            while (true)
            {
                grants.TryGetValue(key, out var previous);
                if (!issuer.Current()) return;
                if (previous == null ? grants.TryAdd(key, grant) : grants.TryUpdate(key, grant, previous)) break;
            }

            if (!issuer.Current()) grants.TryRemove(new(key, grant));
        }

        private static Grant? Lookup(ConcurrentDictionary<(Guid, Guid, string), Grant> grants, Guid user, Guid item, string? source)
        {
            var key = (user, item, Normalize(string.IsNullOrEmpty(source) ? item.ToString("N") : source));
            if (!grants.TryGetValue(key, out var grant)) return null;
            if (grant.ExpiresUtc > UtcNow() && grant.Origin.Current()) return grant;
            // Never remove a replacement grant installed while we checked the old one.
            grants.TryRemove(new(key, grant));
            return null;
        }

        /// <summary>Drops a no-conversion grant (the friend refused its token).</summary>
        public static void ForgetDirect(Guid userId, Guid itemId, string? sourceId)
            => DirectGrants.TryRemove((userId, itemId, Normalize(string.IsNullOrEmpty(sourceId) ? itemId.ToString("N") : sourceId)), out _);

        public static void Forget(Guid userId, Guid itemId, string? sourceId)
            => Grants.TryRemove((userId, itemId, Normalize(string.IsNullOrEmpty(sourceId) ? itemId.ToString("N") : sourceId)), out _);

        /// <summary>
        /// The token on a Direct-mode source path
        /// (<c>.../Plugins/Federation/DirectStream/{id}?token=...</c>), or null.
        /// </summary>
        public static string? TokenFromDirectPath(string? path)
        {
            if (string.IsNullOrEmpty(path)
                || !Uri.TryCreate(path, UriKind.Absolute, out var uri)
                || !uri.AbsolutePath.Contains("/Plugins/Federation/DirectStream/", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var token = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query).TryGetValue("token", out var value)
                ? value.ToString()
                : null;
            return string.IsNullOrEmpty(token) ? null : token;
        }

        /// <summary>Test hook.</summary>
        internal static void Reset()
        {
            Grants.Clear();
            DirectGrants.Clear();
        }

        private static string Normalize(string sourceId)
            => Guid.TryParse(sourceId, out var g) ? g.ToString("N") : sourceId.ToLowerInvariant();

        private static void Prune()
        {
            var now = UtcNow();
            foreach (var kv in Grants)
            {
                if (kv.Value.ExpiresUtc <= now)
                {
                    Grants.TryRemove(kv);
                }
            }

            foreach (var kv in DirectGrants)
            {
                if (kv.Value.ExpiresUtc <= now)
                {
                    DirectGrants.TryRemove(kv);
                }
            }
        }

        /// <summary>One remembered grant.</summary>
        public sealed class Grant
        {
            internal Grant(Issuer origin, Guid remoteItemId, string token, DateTime expiresUtc, string? remoteMediaSourceId)
            {
                Origin = origin;
                RemoteItemId = remoteItemId;
                Token = token;
                ExpiresUtc = expiresUtc;
                RemoteMediaSourceId = remoteMediaSourceId;
            }

            internal Issuer Origin { get; }
            public string ServerId => Origin.ServerId;
            public Guid RemoteItemId { get; }
            public string Token { get; }
            public DateTime ExpiresUtc { get; }
            public string? RemoteMediaSourceId { get; }
        }
    }
}
