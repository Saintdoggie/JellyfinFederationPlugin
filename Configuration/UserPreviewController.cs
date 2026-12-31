using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Federation.Configuration;

public sealed record UserPreviewRequest(string UserId, string ServerId, string MappingName, string? Search = null, int Offset = 0);
public sealed record UserPreviewItem(string? Name, bool Browse, bool Play, bool Download, string Reason, string DownloadReason,
    long? EstimatedBytes = null);
public sealed record UserPreviewPage(IReadOnlyList<UserPreviewItem> Items, bool HasMore, int NextOffset, string Message,
    string Availability);

/// <summary>Checks the selected friend's copy only. No session, playback grant or download permit is created.</summary>
[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("Plugins/Federation/UserPreview")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class UserPreviewController(IAuthorizationContext authorization, IUserManager users,
    ILibraryManager library, FederationLibraryManager federation, FederationAvailabilityService availability) : ControllerBase
{
    private const int PageSize = 20;
    private const int VisibilityBatch = 128;
    private const string Caveat = "Local estimate for this friend only. The owner checks access and download limits at request time.";
    private readonly record struct Candidate(string Key, Guid LocalId, Guid RemoteId);

    [HttpPost]
    [RequestSizeLimit(8192)]
    public async Task<IActionResult> Preview([FromBody] UserPreviewRequest request, CancellationToken cancellationToken)
    {
        var info = await authorization.GetAuthorizationInfo(HttpContext).ConfigureAwait(false);
        var admin = info?.User?.Id ?? info?.UserId ?? Guid.Empty;
        if (info?.IsAuthenticated != true || admin == Guid.Empty
            || users.GetUserById(admin) is not { } caller || caller.Id != admin
            || !caller.HasPermission(PermissionKind.IsAdministrator) || caller.HasPermission(PermissionKind.IsDisabled))
            return StatusCode(403);

        if (request == null || !Guid.TryParse(request.UserId, out var id) || id == Guid.Empty
            || string.IsNullOrWhiteSpace(request.ServerId) || string.IsNullOrWhiteSpace(request.MappingName)
            || request.Offset < 0 || request.Offset > int.MaxValue - PageSize || request.Search?.Length > 128)
            return BadRequest();

        var viewer = users.GetUserById(id);
        var peer = federation.GetServer(request.ServerId);
        var mapping = Plugin.Instance?.Configuration.LibraryMappings.FirstOrDefault(m =>
            m.LocalLibraryName == request.MappingName && (m.RemoteLibrarySources.Any(s => s.ServerId == request.ServerId)
                || m.RemoteServerIds.Contains(request.ServerId)));
        if (viewer == null || viewer.Id != id || mapping == null
            || peer is not { Kind: ServerKind.Jellyfin, IsThroughLink: false }) return NotFound();

        var state = "unknown";
        IActionResult Empty(string why) => Ok(new UserPreviewPage([], false, 0, why + " " + Caveat, state));
        if (viewer.HasPermission(PermissionKind.IsDisabled)) return Empty("This account is disabled in Jellyfin.");
        if (!mapping.Enabled) return Empty("This library mapping is disabled. Review Libraries.");
        if (!FriendPrivacyPolicy.Active(peer) || LinkCatalog.IsHiddenLinkedSource(peer))
            return Empty("This friend is disabled or sharing has expired. Review Friends.");
        state = availability.GetAvailability(peer.Id)?.Reachability switch
        {
            ServerReachability.Online => "online",
            ServerReachability.Offline => "offline",
            _ => "unknown"
        };
        if (state == "offline") return Empty("This friend is offline. Retry when the server reconnects.");

        var matches = AccessibleTitles(caller, viewer.Id, peer, mapping.LocalLibraryName, request.Search?.Trim() ?? string.Empty, cancellationToken)
            .Skip(request.Offset).Take(PageSize + 1).ToArray();
        if (matches.Length == 0) return Empty("No matching imported titles. Check the search and import progress.");

        var page = matches.Take(PageSize).ToArray();
        var visible = library.GetItemList(new InternalItemsQuery(viewer)
        {
            ItemIds = page.Select(p => p.LocalId).ToArray(), Recursive = true, Limit = PageSize
        }).Select(item => item.Id).ToHashSet();
        var results = new List<UserPreviewItem>();
        foreach (var (key, localId, remoteId) in page)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = federation.Cache.GetEntryByKey(key);
            var sources = current?.GetSourcesSnapshot().Where(s => s.ServerId == peer.Id).ToArray() ?? [];
            var source = sources.FirstOrDefault(s => s.RemoteItemId == remoteId);
            if (current == null || current.MappingName != mapping.LocalLibraryName || source == null
                || !mapping.Enabled || federation.GetServer(peer.Id) != peer || availability.IsOffline(peer.Id)
                || Plugin.Instance?.Configuration.HiddenFederatedItemIds?.Contains(key, StringComparer.OrdinalIgnoreCase) == true)
                return StatusCode(409);

            // An elevated account may also have a restricted library.
            if (!RemoteAccessControlService.Evaluate(peer, admin, current.MappingName, source.RemoteItemId, federation.Cache, out _)
                || library.GetItemById<BaseItem>(localId, caller) is not { } adminItem
                || adminItem.Id != localId || FederationLibraryManager.GetFederationKey(adminItem) != key)
            {
                return StatusCode(409);
            }
            if (!RemoteAccessControlService.Evaluate(peer, id, current.MappingName, source.RemoteItemId, federation.Cache, out var reason))
            {
                // Never return raw rule text, item IDs or the name of a denied title.
                results.Add(Hidden(reason?.StartsWith("per-user rating", StringComparison.Ordinal) == true
                    ? "The friend's rating limit excludes this title."
                    : "The friend's sharing rules exclude this account or title."));
                continue;
            }
            if (!visible.Contains(localId) || library.GetItemById<BaseItem>(localId, viewer) is not { } item
                || item.Id != localId || FederationLibraryManager.GetFederationKey(item) != key)
            {
                results.Add(Hidden("Check Jellyfin library access, parental controls and import progress."));
                continue;
            }

            var playable = FederationLibraryManager.IsStreamableType(current.ItemType) && !item.IsFolder;
            var play = playable && viewer.HasPermission(PermissionKind.EnableMediaPlayback);
            var downloadReason = !FederationDeviceDownloadService.IsDownloadableKind(item) ? "Only video and music files can be saved."
                : !viewer.HasPermission(PermissionKind.EnableContentDownloading) ? "Device downloads are disabled for this Jellyfin account."
                : !FederationDeviceDownloadService.FriendAllows(peer, id, current.MappingName, source.RemoteItemId, federation.Cache)
                    ? peer.PeerAllowsDownloads == false ? "The friend disabled downloads for this server." : "The friend disabled downloads for this account."
                : string.Empty;
            // The chosen friend may have several editions of one movie. A
            // cached size is useful only when there is one eligible source.
            var download = downloadReason.Length == 0;
            var estimate = download && sources.Length == 1 && source.Size is > 0 ? source.Size : null;
            results.Add(new UserPreviewItem(BackupCatalog.Label(item.Name, "Imported title"), true, play, download,
                play ? string.Empty : playable ? "Playback is disabled for this Jellyfin account." : "Select a playable episode, video or track.",
                downloadReason, estimate));
        }

        return Ok(new UserPreviewPage(results, matches.Length > PageSize, request.Offset + page.Length, Caveat, state));
    }

    private IEnumerable<Candidate> AccessibleTitles(User caller, Guid viewer, RemoteServer peer, string mapping, string search,
        CancellationToken cancellationToken)
    {
        var hidden = new HashSet<string>(Plugin.Instance?.Configuration.HiddenFederatedItemIds ?? [], StringComparer.OrdinalIgnoreCase);
        var entries = federation.GetEntriesForMapping(mapping)
            .Where(entry =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return !hidden.Contains(entry.Key) && entry.Metadata.Name?.Contains(search, StringComparison.OrdinalIgnoreCase) == true
                    && (entry.SingleSource() is { } only ? only.ServerId == peer.Id
                        : entry.GetSourcesSnapshot().Any(s => s.ServerId == peer.Id));
            })
            .OrderBy(entry => entry.Metadata.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Key, StringComparer.Ordinal);

        // A library may be entirely hidden even from an administrator. Resolve
        // Jellyfin's permitted IDs in batches before doing individual lookups.
        // Neither the offset nor HasMore may count a title hidden from the caller.
        foreach (var batch in entries.Chunk(VisibilityBatch))
        {
            var candidates = new List<Candidate>(batch.Length);
            foreach (var entry in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = SelectSource(entry, peer, caller.Id, viewer);
                if (source != null) candidates.Add(new(entry.Key, federation.ComputeItemId(entry), source.RemoteItemId));
            }
            if (candidates.Count == 0) continue;
            var permitted = library.GetItemIds(new InternalItemsQuery(caller)
            {
                ItemIds = candidates.Select(c => c.LocalId).ToArray(), Recursive = true
            }).ToHashSet();
            foreach (var candidate in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (permitted.Contains(candidate.LocalId)
                    && library.GetItemById<BaseItem>(candidate.LocalId, caller) is { } item && item.Id == candidate.LocalId
                    && FederationLibraryManager.GetFederationKey(item) == candidate.Key)
                    yield return candidate;
            }
        }
    }

    private FederatedSource? SelectSource(FederatedCacheEntry entry, RemoteServer peer, Guid admin, Guid viewer)
    {
        FederatedSource? first = null;
        foreach (var source in entry.GetSourcesSnapshot())
        {
            if (source.ServerId != peer.Id || source.RemoteItemId == Guid.Empty
                || !RemoteAccessControlService.Evaluate(peer, admin, entry.MappingName, source.RemoteItemId, federation.Cache, out _))
                continue;
            first ??= source;
            if (RemoteAccessControlService.Evaluate(peer, viewer, entry.MappingName, source.RemoteItemId, federation.Cache, out _))
                return source;
        }
        return first;
    }

    private static UserPreviewItem Hidden(string reason) => new(null, false, false, false, reason, string.Empty);
}
