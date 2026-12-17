using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Federation.Api;

/// <summary>One bounded lookup between two servers linked by their owner. No friend keys leave the link.</summary>
public sealed class LinkedNativeRequest
{
    public string Recipient { get; set; } = string.Empty;
    public Guid[] Libraries { get; set; } = Array.Empty<Guid>();
    public Guid[] Items { get; set; } = Array.Empty<Guid>();
    public bool Metadata { get; set; }
}

public partial class FederationController
{
    // C is friends with A. A and B belong to one owner. C sees only A's library
    // and A's ids. B must attest to the native copy; never export A's placeholder,
    // its URL, the default copy of a merged card, or a friend's credentials.
    private sealed record LinkedCopy(Guid LocalId, RemoteServer Owner, Guid NativeId, LibraryMapping Mapping, Guid[] Libraries, string Scope)
    {
        // Public, opaque version of the original behind A's stable item id.
        // No credentials, owner id or playable token travel in the catalog.
        internal string Revision => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("linked-revision\n" + Scope)));
    }

    // Only this digest is stored in an item grant. Unlink/relink, re-pairing,
    // or changing the underlying file must not revive an old player URL.
    private static string LinkScope(RemoteServer recipient, RemoteServer origin, Guid item)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', recipient.Id, recipient.IssuedApiKey,
            origin.Id, origin.FederationId, origin.Url, origin.LinkKey, origin.IssuedLinkKey, item.ToString("N")))));

    private bool MayReadLinkedTitles(RemoteServer recipient) =>
        recipient is { Enabled: true, Kind: ServerKind.Jellyfin, Linked: false, IsThroughLink: false, Paired: false }
        && !string.IsNullOrWhiteSpace(recipient.FederationId)
        && !Request.Headers.ContainsKey("X-Federation-Native-Only")
        && Plugin.Instance?.Configuration.RemoteServers.Any(IsOrigin) == true;

    private static bool IsOrigin(RemoteServer server) => server.Linked && FriendPrivacyPolicy.Active(server) && LinkCatalog.ReceivesHere(server)
        && !string.IsNullOrEmpty(server.LinkKey) && !string.IsNullOrEmpty(server.IssuedLinkKey)
        && LinkedServerService.CannotLink(server) == null;

    private static bool HasLinkedMapping(string name, RemoteServer recipient)
    {
        var config = Plugin.Instance!.Configuration;
        return config.LibraryMappings.Any(m => m.Enabled && string.Equals(m.LocalLibraryName, name, StringComparison.OrdinalIgnoreCase)
            && m.RemoteLibrarySources.Any(src => config.RemoteServers.Any(s => s.Id == src.ServerId && IsOrigin(s) && FriendPrivacyPolicy.ShowsFriend(s, recipient))));
    }

    private LinkedCopy? LinkedSource(RemoteServer recipient, string? user, Guid localId)
    {
        if (!MayReadLinkedTitles(recipient)) return null;
        var local = _libraryManager.GetItemById(localId);
        var config = Plugin.Instance!.Configuration;
        if (local == null || FederationLibraryManager.GetFederationKey(local) is not { } key
            || FederationLibraryManager.GetFederationDownloadedFrom(local) != null
            || config.HiddenFederatedItemIds.Contains(key, StringComparer.OrdinalIgnoreCase)
            || _cache.GetEntryByKey(key, _ => false) is not { } entry || _federationManager.ComputeItemId(entry) != localId
            || !_peerAccess.WithinLinkedScope(recipient, user, local)) return null;

        var mapping = config.LibraryMappings.FirstOrDefault(m => m.Enabled && string.Equals(m.LocalLibraryName, entry.MappingName, StringComparison.OrdinalIgnoreCase));
        if (mapping == null) return null;
        foreach (var source in entry.GetSourcesSnapshot())
        {
            var owner = config.RemoteServers.FirstOrDefault(s => s.Id == source.ServerId);
            if (owner == null || !IsOrigin(owner) || !FriendPrivacyPolicy.ShowsFriend(owner, recipient) || LinkedServerService.SameServer(owner, recipient.FederationId, recipient.Url)
                || !RemoteAccessControlService.IsAllowedForEveryConfiguredUser(owner, entry.MappingName, source.RemoteItemId, entry.Metadata.OfficialRating, _cache)) continue;
            var libraries = mapping.RemoteLibrarySources.Where(s => s.ServerId == owner.Id)
                .Select(s => Guid.TryParse(s.RemoteLibraryId, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct().ToArray();
            if (libraries.Length > 0) return new LinkedCopy(localId, owner, source.RemoteItemId, mapping, libraries, LinkScope(recipient, owner, source.RemoteItemId));
        }

        return null;
    }

    // A disabled direct friendship still wins: never use a link to work around
    // either side's choice. Only a friend lent by this specific link qualifies.
    internal static RemoteServer? LentRecipient(PluginConfiguration config, RemoteServer link, string recipient)
    {
        if (!link.Linked || !FriendPrivacyPolicy.Active(link) || link.IsThroughLink || string.IsNullOrWhiteSpace(recipient) || !LinkCatalog.SendsThere(link)
            || FederationPeerAccessService.IdsEqual(recipient, config.LocalFederationId)) return null;
        var lent = config.RemoteServers.FirstOrDefault(s => s.ViaLinkedServerId == link.Id && FriendPrivacyPolicy.Active(s)
            && s.Kind == ServerKind.Jellyfin && FederationPeerAccessService.IdsEqual(s.FederationId, recipient));
        return lent == null || config.RemoteServers.Any(s => !s.IsThroughLink && LinkedServerService.SameServer(s, recipient, lent.Url)) ? null : lent;
    }

    /// <summary>On B: confirm that A may present these native items to one of its existing friends.</summary>
    [HttpPost("Peer/Linked/Native")]
    [AllowAnonymous]
    public async Task<IActionResult> LinkedNative([FromBody] LinkedNativeRequest? request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var link = FederationTokenAuth.ResolveCaller(Request);
        if (link == null || !LinkedServerService.IsLinkedCaller(link, Request.Headers[RemoteServerClient.OwnerKeyHeader].ToString())
            || LinkedServerService.CannotLink(link) != null) return Unauthorized();
        if (request?.Items is not { Length: > 0 and <= InternalIdsPerFetch } || request.Libraries is not { Length: > 0 and <= 200 }) return BadRequest();
        var result = new JsonArray();
        if (LentRecipient(Plugin.Instance!.Configuration, link, request.Recipient) == null) return Ok(result);
        var lease = new FriendPrivacyLease(link);
        var libraries = request.Libraries.ToHashSet();
        var ids = request.Items.Distinct().Where(id => _libraryManager.GetItemById(id) is { } item
            && _peerAccess.IsItemVisible(link, null, id)
            && _peerAccess.ResolveLibraryFolderIds(item).Any(folder => Guid.TryParse(folder, out var library) && libraries.Contains(library) && _peerAccess.IsLibraryVisible(link, null, folder))
            && link.RemoteUserAccessRules.All(rule => _peerAccess.IsItemVisible(link, rule.RemoteUserId, id))).ToHashSet();
        if (!lease.Current()) return StatusCode(403);
        if (ids.Count == 0) return Ok(result);
        if (!request.Metadata)
        {
            foreach (var id in ids) result.Add(new JsonObject { ["Id"] = id.ToString("N") });
            return Ok(result);
        }

        var user = ResolveInternalQueryUserId();
        if (user == null) return StatusCode(503);
        var path = $"/Users/{user:N}/Items?Recursive=true&EnableUserData=false&Ids={string.Join(',', ids.Select(id => id.ToString("N")))}"
            + "&Fields=BasicSyncInfo,MediaSources,MediaStreams,Overview,Genres,Tags,Studios,People,ProviderIds,OriginalTitle,OfficialRating,CommunityRating,PremiereDate,ProductionYear,DateCreated,ImageTags,BackdropImageTags";
        var response = await FetchInternalJsonAsync(path, cancellationToken).ConfigureAwait(false);
        if (!lease.Current() || LentRecipient(Plugin.Instance!.Configuration, link, request.Recipient) == null) return StatusCode(403);
        if (response?["Items"] is not JsonArray items) return StatusCode(503);
        foreach (var row in items.OfType<JsonObject>())
        {
            if (!Guid.TryParse(row["Id"]?.GetValue<string>(), out var id) || !ids.Contains(id) || !_peerAccess.IsItemVisible(link, null, id)) continue;
            _peerAccess.FilterSources(link, null, id, row, originalOnly: true);
            PeerCatalogWire.CompactItem(row);
            result.Add(row.DeepClone());
        }

        return Ok(result);
    }

    private async Task<JsonArray?> AskOriginAsync(RemoteServer recipient, LinkedCopy copy, Guid[] ids, bool metadata, CancellationToken ct)
    {
        var query = new LinkedNativeRequest { Recipient = recipient.FederationId, Libraries = copy.Libraries, Items = ids, Metadata = metadata };
        var (status, body) = await _clientFactory.GetClient(copy.Owner).SendLinkAsync<JsonArray>(HttpMethod.Post, "Native", query, copy.Owner.LinkKey, ct).ConfigureAwait(false);
        if (status is 404 or 405) return new JsonArray(); // Older linked server: no native export support.
        return status == 200 && body != null && body.Count <= ids.Length ? body : null;
    }

    private async Task<Dictionary<Guid, JsonObject>?> ReadLinkedRowsAsync(RemoteServer recipient, string? user, IEnumerable<JsonNode?> rows, CancellationToken ct)
    {
        var result = new Dictionary<Guid, JsonObject>();
        if (!MayReadLinkedTitles(recipient)) return result;
        var copies = new List<(LinkedCopy Copy, JsonObject Local)>();
        foreach (var local in rows.OfType<JsonObject>())
        {
            if (Guid.TryParse(local["Id"]?.GetValue<string>(), out var id) && LinkedSource(recipient, user, id) is { } copy) copies.Add((copy, local));
        }

        foreach (var group in copies.GroupBy(x => (x.Copy.Owner.Id, x.Copy.Mapping)))
        {
            foreach (var batch in group.Chunk(InternalIdsPerFetch))
            {
                var native = await AskOriginAsync(recipient, batch[0].Copy, batch.Select(x => x.Copy.NativeId).ToArray(), true, ct).ConfigureAwait(false);
                if (native == null) return null; // Never describe an offline origin as a successful empty sync.
                foreach (var item in native.OfType<JsonObject>())
                {
                    if (!Guid.TryParse(item["Id"]?.GetValue<string>(), out var id)) return null;
                    var (copy, local) = batch.FirstOrDefault(x => x.Copy.NativeId == id);
                    if (copy == null || item["Type"]?.GetValue<string>() != local["Type"]?.GetValue<string>() || !StillLinked(recipient, user, copy)) continue;
                    PeerCatalogWire.CompactItem(item);
                    item["LinkedRevision"] = copy.Revision;
                    foreach (var field in new[] { "Id", "SeriesId", "SeasonId", "AlbumId" }) item[field] = local[field]?.DeepClone();
                    result[copy.LocalId] = (JsonObject)item.DeepClone();
                }
            }
        }

        return result;
    }

    private static readonly LinkedViewerPins ViewerPins = new();

    private async Task<IActionResult> RouteLinkedViewerAsync(RemoteServer caller, PeerViewerReport report, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(report.Key) || report.Key.Length > 64 || report.ItemId == Guid.Empty) return BadRequest();
        // This server has no card. The original owner's dashboard setting applies.
        var subject = AnonymousViewer.RuleSubject(caller, report);
        var pin = LinkedSource(caller, subject, report.ItemId);
        if (pin == null || FriendPrivacyPolicy.Reports(pin.Owner) == ViewerReporting.Off) return NoContent();
        var stopping = report.Event == ViewerEvents.Stop;
        if (!stopping && (_remoteViewers == null || !await _remoteViewers.IsVerifiedViewer(caller, report).ConfigureAwait(false))) return StatusCode(403);
        if (!ViewerPins.Accept(caller.Id, report, pin.Scope, out var viewer)) return NoContent();
        var copy = await ConfirmLinkedAsync(caller, stopping ? null : viewer.ToString("N"), report.ItemId, ct).ConfigureAwait(false);
        if (copy == null || copy.Scope != pin.Scope || FriendPrivacyPolicy.Reports(copy.Owner) == ViewerReporting.Off) return StatusCode(403);
        report.ItemId = copy.NativeId;
        if (stopping) report = new PeerViewerReport { Key = report.Key, ItemId = copy.NativeId, Event = ViewerEvents.Stop };
        else if (report.AnonymousProof != null || !FriendPrivacyPolicy.Named(copy.Owner, viewer))
        {
            if (_viewerReporter == null) return StatusCode(403);
            report = _viewerReporter.Redact(copy.Owner, report, viewer, caller);
        }
        var (status, _) = await _clientFactory.GetClient(copy.Owner).SendLinkAsync<LinkAnswer>(HttpMethod.Post,
            "Viewer/" + Uri.EscapeDataString(caller.FederationId), report, copy.Owner.LinkKey, ct).ConfigureAwait(false);
        return status is >= 200 and < 300 ? NoContent() : StatusCode(403);
    }

    /// <summary>The native owner handles a lent friend's report, without creating a session on the intermediary.</summary>
    [HttpPost("Peer/Linked/Viewer/{recipient}")]
    [AllowAnonymous]
    public async Task<IActionResult> LinkedViewer([FromRoute] string recipient, [FromBody] PeerViewerReport? report)
    {
        var link = FederationTokenAuth.ResolveCaller(Request);
        if (link == null || !LinkedServerService.IsLinkedCaller(link, Request.Headers[RemoteServerClient.OwnerKeyHeader].ToString())
            || LinkedServerService.CannotLink(link) != null) return Unauthorized();
        if (_remoteViewers == null || report == null || LentRecipient(Plugin.Instance!.Configuration, link, recipient) is not { } friend) return StatusCode(403);
        return StatusCode(await _remoteViewers.ReceiveAsync(friend, report, RemoteIp(), link).ConfigureAwait(false));
    }

    private bool IsLinkedPlaybackToken(string token, Guid itemId, out string? scope)
    {
        return _playbackTokens.TryReadScope(token, itemId.ToString("N"), out _, out var purpose, out _, out scope)
            && purpose == FederationTokenPurpose.Playback && !string.IsNullOrEmpty(scope);
    }

    private async Task<LinkedCopy?> ConfirmLinkedAsync(RemoteServer recipient, string? user, Guid localId, CancellationToken ct)
    {
        var copy = LinkedSource(recipient, user, localId);
        if (copy == null) return null;
        var reply = await AskOriginAsync(recipient, copy, new[] { copy.NativeId }, false, ct).ConfigureAwait(false);
        return reply is { Count: 1 } && Guid.TryParse(reply[0]?["Id"]?.GetValue<string>(), out var id)
            && id == copy.NativeId && StillLinked(recipient, user, copy) ? copy : null;
    }

    private async Task<string?> LinkedUrlAsync(RemoteServer recipient, string? user, LinkedCopy copy, bool image, CancellationToken ct,
        string? type = null, int? index = null)
    {
        var client = _clientFactory.GetClient(copy.Owner);
        var id = copy.NativeId.ToString("N");
        var (token, _) = image ? await client.GetImageTokenAsync(id, ct).ConfigureAwait(false)
            : await client.GetPlaybackTokenAsync(id, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(token) || !StillLinked(recipient, user, copy)) return null;
        var path = image ? $"Peer/Images/{id}/{type}" + (index.HasValue ? $"/{index.Value}" : string.Empty) : $"DirectStream/{id}";
        return $"{RemoteServerClientFactory.EffectiveUrl(copy.Owner)}/Plugins/Federation/{path}?token={Uri.EscapeDataString(token)}";
    }

    private async Task<IActionResult> LinkedItemAsync(RemoteServer recipient, string? user, Guid id, bool playback, CancellationToken ct)
    {
        if (LinkedSource(recipient, user, id) is not { } copy) return NotFound();
        var reply = await AskOriginAsync(recipient, copy, new[] { copy.NativeId }, true, ct).ConfigureAwait(false);
        if (reply is not { Count: 1 } || reply[0] is not JsonObject item || !Guid.TryParse(item["Id"]?.GetValue<string>(), out var originId)
            || originId != copy.NativeId || !StillLinked(recipient, user, copy)) return NotFound();
        PeerCatalogWire.CompactItem(item);
        item["Id"] = id.ToString("N");
        item["LinkedRevision"] = copy.Revision;
        if (!playback)
        {
            foreach (var field in new[] { "SeriesId", "SeasonId", "AlbumId" }) item.Remove(field);
            return Ok(item);
        }

        if (item["MediaSources"] is not JsonArray { Count: > 0 } sources || sources[0] is not JsonObject source) return NotFound();
        source["Id"] = id.ToString("N");
        source["MediaStreams"] = item["MediaStreams"]?.DeepClone();
        return Ok(new JsonObject { ["MediaSources"] = new JsonArray(source.DeepClone()), ["LinkedOriginal"] = true });
    }

    private bool StillLinked(RemoteServer recipient, string? user, LinkedCopy copy)
        => Plugin.Instance!.Configuration.RemoteServers.Contains(recipient)
            && LinkedSource(recipient, user, copy.LocalId) is { } current && current.Owner == copy.Owner
            && current.Scope == copy.Scope && current.Libraries.SequenceEqual(copy.Libraries);
}
