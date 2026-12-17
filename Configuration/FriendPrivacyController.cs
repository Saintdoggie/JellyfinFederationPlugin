using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Federation.Api;

// Full replacement, never a merge with permissive defaults. Only an explicit
// null clears the overall deadline. A fresh revision is returned after saving.
public sealed record FriendPrivacyEdit(Guid Revision, string UserVisibility, Guid[] UserIds,
    string FriendVisibility, string[] FriendIds, string ViewerReports, bool? ShareFavorites, bool? SharePopular,
    [property: JsonRequired] DateTime? ExpiresUtc, LibraryExpiration[] LibraryExpirations);

public partial class FederationController
{
    private static RemoteServer? PrivacyFriend(PluginConfiguration config, string id)
        => config.RemoteServers.FirstOrDefault(s => s.Id == id && !s.IsThroughLink && s.Kind == ServerKind.Jellyfin
            && !string.IsNullOrEmpty(s.ApiKey) && !string.IsNullOrEmpty(s.IssuedApiKey));

    private sealed record PrivacyChoice(string Id, string Name);

    private static string PrivacyLabel(string? text, string fallback)
        => string.IsNullOrWhiteSpace(text) || text.Length > 150 || text.Contains('/') || text.Contains('\\')
            || text.Contains('@') || text.Any(char.IsControl) ? fallback : text;

    private IEnumerable<PrivacyChoice> PrivacyUsers()
        => _userManager.GetUsers().Where(u => !u.HasPermission(PermissionKind.IsDisabled) && u.Id != Guid.Empty)
            .Select(u => new PrivacyChoice(u.Id.ToString("N"), PrivacyLabel(u.Username, "Local user")));

    private IEnumerable<PrivacyChoice> PrivacyLibraries(RemoteServer peer)
        => _libraryManager.GetVirtualFolders().Where(f => Guid.TryParse(f.ItemId, out var id) && id != Guid.Empty
            && (!LibraryProvisioningService.IsEntirelyFederatedFolder(f, LibraryProvisioningService.GetFederationRoot())
                || (MayReadLinkedTitles(peer) && HasLinkedMapping(f.Name, peer))))
            .Select(f => new PrivacyChoice(f.ItemId, PrivacyLabel(f.Name, "Library")));

    private bool PrivacyRosterActive(RemoteServer peer, PrivacyChoice[]? folders = null)
        => FriendPrivacyPolicy.HasScope(peer) && (peer.Privacy.LibraryExpirations.Count == 0
            || (folders ?? PrivacyLibraries(peer).ToArray()).Any(f => _peerAccess.IsLibraryVisible(peer, null, f.Id)));

    private static IEnumerable<RemoteServer> PrivacyFriends(PluginConfiguration config, RemoteServer peer)
        => config.RemoteServers.Where(s => s.Id != peer.Id && !s.Paired && PrivacyFriend(config, s.Id) == s);

    [HttpPost("Peer/NativeAccess")]
    [AllowAnonymous]
    [RequestSizeLimit(1024)]
    public IActionResult CheckNativeAccess([FromBody] NativeAccessCheck? check)
    {
        Response.Headers.CacheControl = "private, no-store";
        var caller = FederationTokenAuth.ResolveCaller(Request);
        if (caller is not { Kind: ServerKind.Jellyfin, IsThroughLink: false } || string.IsNullOrWhiteSpace(caller.ApiKey)) return Unauthorized();
        if (check == null || check.ItemId == Guid.Empty || check.MediaSourceId == Guid.Empty
            || !Enum.GetNames<FriendAccessPurpose>().Contains(check.Purpose)) return BadRequest();
        if (!Guid.TryParse(RequestingRemoteUserId(), out var user) || user == Guid.Empty) return StatusCode(403);
        return _peerAccess.AuthorizeNative(caller, user.ToString("N"), check.ItemId,
            Enum.Parse<FriendAccessPurpose>(check.Purpose), check.MediaSourceId?.ToString("N")) ? NoContent() : StatusCode(403);
    }

    [HttpPost("Peer/ViewerProof")]
    [AllowAnonymous]
    [RequestSizeLimit(4096)]
    public IActionResult VerifyViewerProof([FromBody] PeerViewerReport? report)
    {
        var caller = FederationTokenAuth.ResolveCaller(Request);
        if (caller is not { Kind: ServerKind.Jellyfin, IsThroughLink: false } || string.IsNullOrEmpty(caller.ApiKey)) return Unauthorized();
        return report != null && _viewerReporter?.Confirm(caller, report, _userManager) == true ? NoContent() : StatusCode(403);
    }

    [HttpGet("Friends/{id}/Privacy")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult GetFriendPrivacy(string id, [FromQuery] string? previewRule = null)
    {
        Response.Headers.CacheControl = "private, no-store";
        var config = Plugin.Instance!.Configuration;
        var peer = PrivacyFriend(config, id);
        if (peer == null) return NotFound();
        var rules = peer.RemoteUserAccessRules;
        var rule = rules.FirstOrDefault(r => FederationPeerAccessService.IdsEqual(r.RemoteUserId, previewRule));
        if (!string.IsNullOrEmpty(previewRule) && rule == null) return BadRequest();
        // This selector is a simulation for an elevated administrator, not a credential.
        var subject = rule?.RemoteUserId;
        var privacy = peer.Privacy;
        var users = PrivacyUsers().ToArray();
        var candidates = PrivacyFriends(config, peer).ToArray();
        var libraries = PrivacyLibraries(peer).ToArray();
        var visible = libraries.Where(f => _peerAccess.IsLibraryVisible(peer, subject, f.Id)).ToArray();
        var named = !PrivacyRosterActive(peer, libraries) ? Array.Empty<string>() : users.Where(u => FriendPrivacyPolicy.ShowsUser(peer, Guid.Parse(u.Id))).Select(u => u.Name).ToArray();
        var listed = FriendPrivacyPolicy.Introductions(peer, config)
            ? candidates.Where(s => FriendPrivacyPolicy.MayIntroduce(peer, s)).Select(s => PrivacyLabel(s.Name, "Friend")).ToArray()
            : Array.Empty<string>();
        var sample = visible.Length == 0 ? Array.Empty<string>() : _libraryManager.GetItemList(new InternalItemsQuery
        {
            Recursive = true, IsVirtualItem = false, Limit = 48,
            IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.MusicAlbum }
        }).Where(i => _peerAccess.IsItemVisible(peer, subject, i.Id)).Take(8).Select(i => PrivacyLabel(i.Name, "Title")).ToArray();
        var reports = FriendPrivacyPolicy.Reports(peer);
        if (reports == ViewerReporting.Named && (named.Length == 0 || !users.Any(u => FriendPrivacyPolicy.Named(peer, Guid.Parse(u.Id)))))
            reports = ViewerReporting.Anonymous;
        var access = visible.Length > 0;
        if (privacy != peer.Privacy || !Plugin.Instance.Configuration.RemoteServers.Contains(peer)) return Conflict();
        return Ok(new
        {
            settings = new FriendPrivacyEdit(privacy.Revision, privacy.UserVisibility.ToString(), privacy.UserIds.ToArray(),
                privacy.FriendVisibility.ToString(), privacy.FriendIds.ToArray(), privacy.ViewerReports.ToString(),
                privacy.ShareFavorites, privacy.SharePopular, privacy.ExpiresUtc, privacy.LibraryExpirations.ToArray()),
            users, libraries, friends = candidates.Select(s => new PrivacyChoice(s.Id, PrivacyLabel(s.Name, "Friend"))).ToArray(),
            rules = rules.Select(r => new PrivacyChoice(r.RemoteUserId, PrivacyLabel(r.RemoteUserName, "Restricted viewer"))).ToArray(),
            preview = new
            {
                active = FriendPrivacyPolicy.Active(peer), libraries = visible.Select(f => f.Name).ToArray(),
                users = named, friends = listed, titles = sample, viewerReports = reports.ToString(),
                lent = peer.Linked ? LinkedServerService.Export(peer).Select(f => PrivacyLabel(f.Name, "Friend")).ToArray() : null,
                downloads = access && _peerAccess.IsDownloadAllowedForRemoteUser(peer, subject),
                bulk = access && _peerAccess.IsBulkDownloadAllowedForRemoteUser(peer, subject),
                favorites = access && FriendPrivacyPolicy.Favorites(peer), popular = access && FriendPrivacyPolicy.Popular(peer),
                exclusions = peer.ExcludedItemIds.Count + config.GloballyExcludedItemIds.Count + (rule?.BlockedItemIds.Count ?? 0),
                rule = rule?.Mode.ToString(), rating = rule?.MaxAllowedRating
            }
        });
    }

    [HttpPost("Friends/{id}/Privacy")]
    [Authorize(Policy = "RequiresElevation")]
    [RequestSizeLimit(131072)]
    public IActionResult SaveFriendPrivacy(string id, [FromBody] FriendPrivacyEdit? edit)
    {
        var plugin = Plugin.Instance!;
        if (edit == null || edit.Revision == Guid.Empty || !Enum.GetNames<PrivacyVisibility>().Contains(edit.UserVisibility)
            || !Enum.GetNames<PrivacyVisibility>().Contains(edit.FriendVisibility) || !Enum.GetNames<ViewerReporting>().Contains(edit.ViewerReports)
            || edit.ShareFavorites == null || edit.SharePopular == null || edit.ExpiresUtc is { Kind: not DateTimeKind.Utc }
            || edit.UserIds is not { Length: <= 1024 } || edit.FriendIds is not { Length: <= 512 }
            || edit.LibraryExpirations is not { Length: <= 512 } || edit.UserIds.Distinct().Count() != edit.UserIds.Length
            || edit.FriendIds.Distinct().Count() != edit.FriendIds.Length || edit.FriendIds.Any(x => x is not { Length: > 0 and <= 128 })
            || edit.LibraryExpirations.Any(x => x == null || x.LibraryId == Guid.Empty || x.ExpiresUtc.Kind != DateTimeKind.Utc)
            || edit.LibraryExpirations.DistinctBy(x => x.LibraryId).Count() != edit.LibraryExpirations.Length) return BadRequest();
        var config = plugin.Configuration;
        var peer = PrivacyFriend(config, id);
        if (peer == null) return NotFound();
        var live = peer.Privacy;
        if (live.Revision != edit.Revision) return Conflict();
        // Unavailable libraries must keep their deadlines, not disappear when another option changes.
        var folders = PrivacyLibraries(peer).Select(f => Guid.Parse(f.Id)).ToHashSet();
        if (edit.UserIds.Except(PrivacyUsers().Select(u => Guid.Parse(u.Id))).Any()
            || edit.FriendIds.Except(PrivacyFriends(config, peer).Select(s => s.Id)).Any()
            || edit.LibraryExpirations.Any(x => !folders.Contains(x.LibraryId))) return BadRequest();
        var next = new FriendPrivacy
        {
            UserVisibility = Enum.Parse<PrivacyVisibility>(edit.UserVisibility), UserIds = edit.UserIds.ToList(),
            FriendVisibility = Enum.Parse<PrivacyVisibility>(edit.FriendVisibility), FriendIds = edit.FriendIds.ToList(),
            ViewerReports = Enum.Parse<ViewerReporting>(edit.ViewerReports), ShareFavorites = edit.ShareFavorites.Value,
            SharePopular = edit.SharePopular.Value, ExpiresUtc = edit.ExpiresUtc,
            LibraryExpirations = edit.LibraryExpirations.Concat(live.LibraryExpirations.Where(x => !folders.Contains(x.LibraryId))).ToList()
        };
        lock (plugin.SharingLock)
        {
            if (PrivacyFriend(plugin.Configuration, id) != peer || peer.Privacy != live) return Conflict();
            peer.Privacy = next;
            try { plugin.SaveConfiguration(); }
            catch (Exception) { peer.Privacy = live; return StatusCode(503); }
        }

        if (_federationManager != null) NotifyFriendOfSharingChange(id);
        return Ok(new { success = true, revision = next.Revision });
    }

    [HttpPost("Settings/Introductions")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult SetPrivacyIntroductions([FromBody] bool? enabled)
    {
        if (!enabled.HasValue) return BadRequest();
        var plugin = Plugin.Instance!;
        lock (plugin.SharingLock)
        {
            var previous = plugin.Configuration.AllowFriendsOfFriends;
            plugin.Configuration.AllowFriendsOfFriends = enabled.Value;
            try { plugin.SaveConfiguration(); }
            catch (Exception) { plugin.Configuration.AllowFriendsOfFriends = previous; return StatusCode(503); }
        }

        return Ok(new { success = true });
    }
}
