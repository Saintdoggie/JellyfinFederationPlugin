using System;
using System.Linq;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Federation.Services;

// One per viewer-bound proxy request. The controller authenticates the URL;
// the signed identity is not proof that the account can still use this item.
internal sealed class ProxyViewerGuard(
    FederationLibraryManager manager, RemoteAccessControlService access,
    IUserManager users, ILibraryManager library, TimeProvider clock,
    Guid viewer, string key, bool download)
{
    private long _checked;
    private string _server = string.Empty;
    private Guid _item;
    private string _pairing = string.Empty;
    private string? _revision;
    private Guid? _titleId;
    private string? _titleKey;

    internal bool CacheEligible => _titleKey == key;

    internal void Select(RemoteServer server, Guid item, string? revision = null)
    {
        _server = server.Id;
        _item = item;
        _pairing = BorrowedViewer.Link(server);
        _revision = revision;
        Check();
    }

    internal void CheckIfDue()
    {
        if (clock.GetElapsedTime(_checked) >= TimeSpan.FromSeconds(5)) Check();
    }

    internal void Check()
    {
        bool allowed;
        // A failed lookup is not a recoverable upstream stall.
        try { allowed = Allowed(); }
        catch (Exception) { throw new PlaybackCache.RevokedException(503); }
        if (!allowed) throw new PlaybackCache.RevokedException();
        _checked = clock.GetTimestamp();
    }

    private bool Allowed()
    {
        var user = users.GetUserById(viewer);
        if (user == null || user.Id != viewer || user.HasPermission(PermissionKind.IsDisabled)
            || !user.HasPermission(download ? PermissionKind.EnableContentDownloading : PermissionKind.EnableMediaPlayback)) return false;
        var entry = manager.Cache.GetEntryByKey(key);
        if (entry == null || !Visible(entry, user)) return false;
        var server = manager.GetServer(_server);
        return server is { Enabled: true } && _pairing == BorrowedViewer.Link(server)
            && manager.Cache.TryGetLocalKeyForRemoteItem(_server, _item) == key
            && HasSource(entry)
            && access.IsAllowed(server, viewer, entry.MappingName, _item)
            && (!download || access.IsDownloadAllowed(server, viewer));
    }

    private bool HasSource(FederatedCacheEntry? entry) => entry != null && entry.GetSourcesSnapshot().Any(s =>
        s.ServerId == _server && s.RemoteItemId == _item && (s.LinkedRevision ?? string.Empty) == (_revision ?? string.Empty));

    private bool Visible(FederatedCacheEntry entry, User user)
    {
        var id = _titleId ?? manager.ComputeItemId(entry);
        var item = library.GetItemById<BaseItem>(id, user);
        if (_titleId.HasValue || item != null)
        {
            if (item == null || item.Id != id) return false;
            if (!_titleId.HasValue) { _titleId = id; _titleKey = key; }
            if (_titleKey == key) return FederationLibraryManager.GetFederationKey(item) == key;
            return VersionVisible(item, _titleKey);
        }

        // Merged versions have no standalone library row. Require the same
        // visible title and exact source the provider can still offer. Never
        // substitute another title after a revocation, or cache its bytes.
        if (download || Plugin.Instance?.Configuration is not { EnableDedup: true }
            || library.GetItemById(id) != null) return false;
        bool Pin(Guid candidate, string? titleKey)
        {
            if (candidate == Guid.Empty || library.GetItemById<BaseItem>(candidate, user) is not { } title
                || title.Id != candidate || !VersionVisible(title, titleKey)) return false;
            _titleId = candidate;
            _titleKey = titleKey;
            return true;
        }

        if (MovieIdentity.Untagged(entry))
        {
            if (manager.Cache.VersionParent(entry) is { } parent && Pin(manager.ComputeItemId(parent), parent.Key)) return true;
            return manager.Cache.LocalMovies.UniqueId(MovieIdentity.From(entry.Metadata)) is Guid owned && Pin(owned, null);
        }
        if (entry.Metadata.ProviderIds is not { Count: > 0 } ids || !Enum.TryParse<BaseItemKind>(entry.ItemType, out var kind)) return false;
        return library.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [kind], HasAnyProviderId = ids, Recursive = true, Limit = 16
        }).Any(candidate => Pin(candidate.Id, null));
    }

    private bool VersionVisible(BaseItem title, string? titleKey)
    {
        if (Plugin.Instance?.Configuration is not { EnableDedup: true } config
            || FederationLibraryManager.GetFederationKey(title) != titleKey) return false;
        if (titleKey != null) return HasSource(manager.Cache.GetEntryByKey(titleKey));
        return title is Video && !title.IsVirtualItem && manager.GetServer(_server) is { Kind: ServerKind.Jellyfin } peer
            && !LinkCatalog.IsHiddenLinkedSource(peer) && HasSource(OwnedTitleFriendCopies.FindEntry(manager.Cache, config, title));
    }
}

public partial class FederationItemCache
{
    // The remote index points at the raw version, not the displayed movie.
    internal FederatedCacheEntry? VersionParent(FederatedCacheEntry raw)
    {
        if (_movieCopies.TryGetValue(raw.MappingName, out var groups))
            foreach (var group in groups)
                if (group.Value.Contains(raw.Key)) return GetEntryByKey(group.Key);
        return null;
    }
}
