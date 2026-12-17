using System;
using System.Linq;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Enforces what a federated friend (identified by <see cref="FederationTokenAuth.ResolveCaller"/>,
    /// optionally narrowed to one of their own local users via
    /// <see cref="RemoteServerClient.RemoteUserIdHeader"/>) may see of this
    /// server's own content - <see cref="RemoteServer.ShareAllLibraries"/>/
    /// <see cref="RemoteServer.SharedLibraryFolderIds"/>, per-friend
    /// <see cref="RemoteServer.ExcludedItemIds"/>, and per-remote-user
    /// <see cref="RemoteUserAccessRule"/>s - all applied server-side, in this
    /// plugin's own code, before any Peer/* endpoint (or <c>PlaybackToken</c>)
    /// returns anything. This is what replaces the old model's dependency on a
    /// dummy local Jellyfin account + native <c>EnabledFolders</c> policy to
    /// enforce sharing scope: a friend's federation token never authenticates as
    /// any Jellyfin user at all, so there is nothing for Jellyfin's own
    /// permission system to enforce here even if there were an account to use.
    /// </summary>
    public class FederationPeerAccessService
    {
        /// <summary>Owner gate for requests, live cache validation and replicas.
        /// Pass a fresh authenticated direct row and the bound viewer, never a query
        /// string. This does not grant a linked re-export or mint a token.</summary>
        internal bool AuthorizeNative(RemoteServer friend, string? viewer, Guid itemId, FriendAccessPurpose purpose, string? mediaSourceId = null)
        {
            if (purpose == FriendAccessPurpose.Request && (!Guid.TryParse(viewer, out var subject) || subject == Guid.Empty)) return false;
            if (!HasCurrentShare(friend, viewer, itemId, mediaSourceId, allowCompanion: false)) return false;
            return purpose switch
            {
                FriendAccessPurpose.Request or FriendAccessPurpose.Discovery or FriendAccessPurpose.Playback => true,
                FriendAccessPurpose.Download => IsDownloadAllowedForRemoteUser(friend, viewer),
                FriendAccessPurpose.Replica => IsBulkDownloadAllowedForRemoteUser(friend, viewer),
                _ => false
            };
        }

        // Only after DirectStream or DirectImage validates a playback, session or image grant.
        // Companion receives our media but never issues us a reciprocal credential.
        internal bool AuthorizeIssuedMedia(RemoteServer friend, string? viewer, Guid itemId, string? mediaSourceId = null)
            => HasCurrentShare(friend, viewer, itemId, mediaSourceId, allowCompanion: true);

        private bool HasCurrentShare(RemoteServer friend, string? viewer, Guid itemId, string? mediaSourceId, bool allowCompanion)
        {
            var lease = new FriendPrivacyLease(friend);
            var eligible = friend.Kind == ServerKind.Companion
                ? allowCompanion
                : friend.Kind == ServerKind.Jellyfin && !string.IsNullOrEmpty(friend.ApiKey);
            return eligible && itemId != Guid.Empty && !friend.IsThroughLink && !string.IsNullOrWhiteSpace(friend.IssuedApiKey)
                && Plugin.Instance?.Configuration.RemoteServers.Contains(friend) == true
                && IsItemVisible(friend, viewer, itemId) && SourceVisible(friend, viewer, itemId, mediaSourceId) && lease.Current();
        }

        internal bool SourceVisible(RemoteServer peer, string? viewer, Guid item, string? mediaSourceId)
        {
            if (string.IsNullOrEmpty(mediaSourceId)) return true;
            if (!Guid.TryParse(mediaSourceId, out var source)) return false;
            return source == item || (IsItemVisible(peer, viewer, source) && _libraryManager.GetItemById(item) is Video video
                && video.GetAlternateVersion(source)?.Id == source);
        }

        // Filter before compacting: compact wire rows no longer carry source IDs.
        // Linked copies expose exactly the pinned original, never its other files.
        internal void FilterSources(RemoteServer peer, string? viewer, Guid itemId, JsonObject item, bool originalOnly = false)
        {
            if (item["MediaSources"] is not JsonArray sources) return;
            for (var i = sources.Count - 1; i >= 0; i--)
            {
                if (sources[i] is not JsonObject row || row["Id"] is not JsonValue value
                    || !value.TryGetValue<string>(out var id) || !Guid.TryParse(id, out var source)
                    || source == Guid.Empty || (source != itemId && (originalOnly || !SourceVisible(peer, viewer, itemId, id))))
                    sources.RemoveAt(i);
            }
        }

        private readonly ILibraryManager _libraryManager;

        /// <summary>
        /// Initializes a new instance of the <see cref="FederationPeerAccessService"/> class.
        /// </summary>
        public FederationPeerAccessService(ILibraryManager libraryManager)
        {
            _libraryManager = libraryManager;
        }

        /// <summary>
        /// Whether <paramref name="libraryFolderId"/> (this server's own top-level
        /// library folder id, same id space as <see cref="RemoteServer.SharedLibraryFolderIds"/>)
        /// is visible to <paramref name="caller"/>, optionally narrowed further by
        /// a <see cref="RemoteUserAccessRule"/> for <paramref name="remoteUserId"/>.
        /// </summary>
        public bool IsLibraryVisible(RemoteServer caller, string? remoteUserId, string libraryFolderId)
        {
            if (!FriendPrivacyPolicy.LibraryActive(caller, libraryFolderId)) return false;
            if (!caller.ShareAllLibraries
                && !(caller.SharedLibraryFolderIds ?? new System.Collections.Generic.List<string>())
                    .Any(id => IdsEqual(id, libraryFolderId)))
            {
                return false;
            }

            var rule = FindRule(caller, remoteUserId);
            if (rule == null)
            {
                return true;
            }

            return rule.Mode switch
            {
                RemoteUserAccessMode.Blocked => false,
                RemoteUserAccessMode.AllLibraries => true,
                RemoteUserAccessMode.CertainLibraries => rule.LibraryFolderIds.Any(id => IdsEqual(id, libraryFolderId)),
                // A CertainItems rule narrows to specific items, not whole
                // libraries - the library itself stays "visible" so a client can
                // still browse into it; IsItemVisible is what actually filters
                // which items inside it come back.
                RemoteUserAccessMode.CertainItems => true,
                _ => false
            };
        }

        /// <summary>
        /// Whether <paramref name="itemId"/> (one of this server's own local
        /// items) is visible to <paramref name="caller"/>. Resolves the item's
        /// own top-level library folder to evaluate
        /// <see cref="RemoteServer.SharedLibraryFolderIds"/>/
        /// <see cref="RemoteUserAccessMode.CertainLibraries"/> against - prefer
        /// the overload taking <paramref name="libraryFolderId"/> directly when
        /// the caller already knows it (e.g. iterating one library's contents),
        /// since this overload pays a library lookup per item.
        /// </summary>
        public bool IsItemVisible(RemoteServer caller, string? remoteUserId, Guid itemId)
        {
            var item = _libraryManager.GetItemById(itemId);
            if (item == null)
            {
                return false;
            }

            // Resolved only when a library-scoped setting needs it: Peer/Items
            // runs this for every row of a friend's catalog.
            return IsItemVisible(
                caller,
                remoteUserId,
                itemId,
                new Lazy<System.Collections.Generic.IReadOnlyCollection<string>>(() => ResolveLibraryFolderIds(item)));
        }

        /// <summary>
        /// Whether <paramref name="itemId"/> is visible to <paramref name="caller"/>,
        /// given its already-known top-level library folder id (or null if it
        /// could not be resolved - treated as "not in any shared library" for
        /// the whole-library scope check, same as a genuinely unmatched folder).
        /// </summary>
        public bool IsItemVisible(RemoteServer caller, string? remoteUserId, Guid itemId, string? libraryFolderId)
        {
            if (caller.Privacy?.LibraryExpirations is not { Count: 0 })
                return FriendPrivacyPolicy.LibraryActive(caller, libraryFolderId) && IsItemVisible(caller, remoteUserId, itemId);

            return IsItemVisible(
                caller,
                remoteUserId,
                itemId,
                new Lazy<System.Collections.Generic.IReadOnlyCollection<string>>(
                    string.IsNullOrEmpty(libraryFolderId) ? Array.Empty<string>() : new[] { libraryFolderId }));
        }

        private bool IsItemVisible(RemoteServer caller, string? remoteUserId, Guid itemId, Lazy<System.Collections.Generic.IReadOnlyCollection<string>> libraryFolderIds)
        {
            // Apply this before every allow-all shortcut. Catalogs and playback
            // token issuance share this gate; a friend may only receive our
            // own media, even when remote items live inside a local library.
            var sourceItem = _libraryManager.GetItemById(itemId);
            if (FederationLibraryManager.IsIneligibleForOutgoingShare(sourceItem)
                || FederationDownloadService.IsDownloadedFilePath(sourceItem?.Path))
            {
                return false;
            }

            return WithinSharingScope(caller, remoteUserId, itemId, libraryFolderIds);
        }

        // A linked title uses a local id for library/user policy only. It is
        // never eligible for the ordinary native export or loopback gateway.
        internal bool WithinLinkedScope(RemoteServer caller, string? remoteUserId, BaseItem item)
            => WithinSharingScope(caller, remoteUserId, item.Id,
                new Lazy<System.Collections.Generic.IReadOnlyCollection<string>>(() => ResolveLibraryFolderIds(item)));

        private bool WithinSharingScope(RemoteServer caller, string? remoteUserId, Guid itemId, Lazy<System.Collections.Generic.IReadOnlyCollection<string>> libraryFolderIds)
        {
            if (IsItemOrAncestorListed(itemId, Plugin.Instance?.Configuration?.GloballyExcludedItemIds))
            {
                return false;
            }

            if (IsItemOrAncestorListed(itemId, caller.ExcludedItemIds))
            {
                return false;
            }

            if (!FriendPrivacyPolicy.Active(caller)) return false;
            // An expired collection cannot be bypassed via Share All, another parent,
            // or a missing library association. Resolve only when deadlines exist.
            if (caller.Privacy.LibraryExpirations is not { Count: 0 }
                && (libraryFolderIds.Value.Count == 0 || !libraryFolderIds.Value.All(id => FriendPrivacyPolicy.LibraryActive(caller, id)))) return false;
            if (!caller.ShareAllLibraries
                && !libraryFolderIds.Value.Any(folderId => (caller.SharedLibraryFolderIds ?? new System.Collections.Generic.List<string>())
                    .Any(id => IdsEqual(id, folderId))))
            {
                return false;
            }

            var rule = FindRule(caller, remoteUserId);
            if (rule == null)
            {
                return true;
            }

            // A per-item deny-list applies even when Mode is AllLibraries (no
            // other restriction): the only way to hide one specific item from
            // someone who otherwise sees everything, without narrowing their
            // whole access mode down to an allow-list of items.
            if (IsItemOrAncestorListed(itemId, rule.BlockedItemIds))
            {
                return false;
            }

            // Per-user rating ceiling applies even when Mode is AllLibraries (no
            // library/item restriction): a parent can still allow a kid to browse
            // "all shared libraries" but block adult-rated titles.
            if (!string.IsNullOrWhiteSpace(rule.MaxAllowedRating))
            {
                var rating = FederationRating.Resolve(_libraryManager, itemId);
                if (!string.IsNullOrWhiteSpace(rating)
                    && !IncomingContentFilterService.IsWithinRatingCeiling(rating!, rule.MaxAllowedRating))
                {
                    return false;
                }
            }

            return rule.Mode switch
            {
                RemoteUserAccessMode.Blocked => false,
                RemoteUserAccessMode.AllLibraries => true,
                RemoteUserAccessMode.CertainLibraries => libraryFolderIds.Value.Any(folderId =>
                    rule.LibraryFolderIds.Any(id => IdsEqual(id, folderId))),
                RemoteUserAccessMode.CertainItems => IsItemOrAncestorListed(itemId, rule.ItemIds),
                _ => false
            };
        }

        /// <summary>
        /// Checks an exact item and its Jellyfin parent chain. This makes a TV
        /// series selection meaningful: excluding a show also excludes its
        /// seasons/episodes, while selecting a show in a CertainItems allow-list
        /// includes those descendants. The walk is bounded and cycle-safe so a
        /// corrupt parent chain cannot hang a peer request.
        /// </summary>
        private bool IsItemOrAncestorListed(Guid itemId, System.Collections.Generic.IEnumerable<string>? configuredIds)
        {
            var ids = new System.Collections.Generic.HashSet<string>(
                configuredIds ?? Array.Empty<string>(),
                StringComparer.OrdinalIgnoreCase);
            if (ids.Count == 0)
            {
                return false;
            }

            var current = itemId;
            var visited = new System.Collections.Generic.HashSet<Guid>();
            for (var depth = 0; depth < 64 && current != Guid.Empty && visited.Add(current); depth++)
            {
                if (ids.Contains(current.ToString("N")) || ids.Contains(current.ToString()))
                {
                    return true;
                }

                var item = _libraryManager.GetItemById(current);
                if (item == null || item.ParentId == Guid.Empty)
                {
                    break;
                }

                current = item.ParentId;
            }

            return false;
        }

        /// <summary>
        /// Whether a specific remote user may download (server-side fetch) items
        /// from this server. Separate from <see cref="IsItemVisible"/> which
        /// gates browsing/streaming — a user may be allowed to stream but not
        /// download. Anonymous / no-rule users inherit the friend-level and
        /// global gates only.
        /// </summary>
        public bool IsDownloadAllowedForRemoteUser(RemoteServer caller, string? remoteUserId)
        {
            if (!FriendPrivacyPolicy.Active(caller)) return false;
            if (string.IsNullOrWhiteSpace(remoteUserId))
            {
                // Friend-level gate still applies; per-user gate is skipped when
                // there is no user identity (e.g. background sync).
                return caller.AllowDownloads;
            }

            if (!caller.AllowDownloads)
            {
                return false;
            }

            var rule = FindRule(caller, remoteUserId);
            if (rule != null && !rule.AllowDownload)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Bulk pulls require every ordinary download gate plus the separate,
        /// opt-in friend permission. Keeping this decision here makes the source
        /// server authoritative for both token minting and focused tests.
        /// </summary>
        public bool IsBulkDownloadAllowedForRemoteUser(RemoteServer caller, string? remoteUserId)
        {
            return caller.AllowBulkDownloads && IsDownloadAllowedForRemoteUser(caller, remoteUserId);
        }

        /// <summary>
        /// Resolves the id of the top-level library folder an item belongs to, or
        /// null if it could not be determined (e.g. an item not under any real
        /// library folder). Compared against <see cref="RemoteServer.SharedLibraryFolderIds"/>/
        /// <see cref="RemoteUserAccessRule.LibraryFolderIds"/> via
        /// <see cref="FolderIdsEqual"/> rather than raw string equality, since
        /// <see cref="ILibraryManager.GetVirtualFolders"/> - the source of what
        /// gets stored in those lists via the <c>LocalLibraries</c> picker - is
        /// not guaranteed to report a folder's id in the same string format
        /// <see cref="Guid.ToString(string)"/> with the "N" specifier produces.
        /// </summary>
        public string? ResolveTopLibraryFolderId(BaseItem item)
        {
            var top = item.GetTopParent();
            return top?.Id.ToString("N");
        }

        /// <summary>
        /// Every library id an item can be matched against: the library
        /// (CollectionFolder) ids Jellyfin itself resolves for it, plus
        /// <see cref="ResolveTopLibraryFolderId"/>. A real item's top parent is
        /// its library's physical media folder, not the library - so the top
        /// parent alone never matches the CollectionFolder ids stored by the
        /// library picker, which hid every item from a friend shared specific
        /// libraries instead of all of them.
        /// </summary>
        public System.Collections.Generic.IReadOnlyCollection<string> ResolveLibraryFolderIds(BaseItem item)
        {
            var ids = new System.Collections.Generic.List<string>();
            foreach (var folder in _libraryManager.GetCollectionFolders(item) ?? new System.Collections.Generic.List<Folder>())
            {
                if (folder != null)
                {
                    ids.Add(folder.Id.ToString("N"));
                }
            }

            var top = ResolveTopLibraryFolderId(item);
            if (!string.IsNullOrEmpty(top))
            {
                ids.Add(top);
            }

            return ids;
        }

        /// <summary>
        /// Compares two library folder id strings for equality tolerant of
        /// formatting differences (with/without dashes, casing) - both are
        /// parsed as a <see cref="Guid"/> and compared by value when possible,
        /// falling back to an ordinal, case-insensitive string compare only if
        /// either side fails to parse as a Guid at all.
        /// </summary>
        internal static bool IdsEqual(string? a, string? b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
            {
                return false;
            }

            if (Guid.TryParse(a, out var guidA) && Guid.TryParse(b, out var guidB))
            {
                return guidA == guidB;
            }

            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        private static RemoteUserAccessRule? FindRule(RemoteServer caller, string? remoteUserId)
        {
            if (string.IsNullOrEmpty(remoteUserId))
            {
                return null;
            }

            return caller.RemoteUserAccessRules?.FirstOrDefault(r => IdsEqual(r.RemoteUserId, remoteUserId));
        }
    }
}
