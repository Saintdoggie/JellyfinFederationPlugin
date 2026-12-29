using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;

namespace Jellyfin.Plugin.Federation.Services;

internal sealed record BackupCandidate(string Key, Guid ItemId, string Identity, string Title, string Library, string Label,
    string Mapping, long Size, bool Duplicate, string CopyKey, string? Container);

// One copy means one distinct (server, native item) in the synchronized cache for
// each reliable provider ID, and no matching non-virtual Jellyfin item here. It
// does not claim knowledge of an unshared library or of the rest of the network.
public sealed class BackupCatalog(FederationItemCache cache, ILibraryManager library, IUserManager users)
{
    internal const int PageSize = 32;

    internal static string Label(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 160 || value.Any(char.IsControl)
            || value.IndexOfAny(['/', '\\', '@', '?', '=']) >= 0 || value.Contains('.')) return fallback;
        return value;
    }

    internal bool CanPull(RemoteServer peer, Guid admin) => BackupPolicies.Direct(peer) && LinkCatalog.ReceivesHere(peer)
        && peer.PeerAllowsDownloads != false && Plugin.Instance?.Configuration.IncomingFilter?.AllowDownloads == true
        && BackupTitle.Admin(users, admin, true);

    internal static IEnumerable<(string Id, string Name)> Libraries(RemoteServer peer)
    {
        foreach (var mapping in Plugin.Instance!.Configuration.LibraryMappings.Where(m => m.Enabled))
        {
            var ids = mapping.RemoteLibrarySources.Where(s => s.ServerId == peer.Id).Select(s => s.RemoteLibraryId).Order(StringComparer.Ordinal).ToArray();
            if (ids.Length == 0 && !mapping.RemoteServerIds.Contains(peer.Id)) continue;
            yield return (BackupPolicies.Hash("library", peer.Id, mapping.LocalLibraryName, mapping.MediaType, string.Join(',', ids)), mapping.LocalLibraryName);
        }
    }

    internal bool Known(RemoteServer peer, Guid admin, string[] selected)
    {
        var mappings = Libraries(peer).ToDictionary(l => l.Name, l => l.Id);
        var missing = selected.Except(mappings.Values).ToHashSet();
        if (missing.Count == 0) return true;
        foreach (var entry in cache.GetAllEntries())
        {
            if (mappings.TryGetValue(entry.MappingName, out var id) && Candidate(peer, admin, entry, id) is { } row
                && missing.Remove(row.Title) && missing.Count == 0) return true;
        }
        return false;
    }

    internal BackupCandidate[] Page(RemoteServer peer, Guid admin, string[]? selected, int offset)
    {
        if (!CanPull(peer, admin)) return [];
        var libraries = Libraries(peer).ToDictionary(l => l.Name, l => l.Id);
        var page = cache.GetAllEntries().Where(e => e.ItemType is "Movie" or "Episode" && libraries.ContainsKey(e.MappingName))
            .OrderBy(e => e.Key, StringComparer.Ordinal)
            .Select(e => Candidate(peer, admin, e, libraries[e.MappingName]))
            .OfType<BackupCandidate>()
            .Where(c => selected == null || selected.Contains(c.Title) || selected.Contains(c.Library))
            .Skip(offset).Take(PageSize).ToArray();
        return page.Length == 0 ? page : CheckCopies(peer, page);
    }

    internal bool Current(RemoteServer peer, Guid admin, BackupCandidate row, bool checkCopies)
    {
        if (!CanPull(peer, admin) || row.Duplicate || cache.GetEntryByKey(row.Key) is not { } entry
            || Libraries(peer).SingleOrDefault(l => l.Name == entry.MappingName).Id is not { } mapping
            || Candidate(peer, admin, entry, mapping) != row) return false;
        return !checkCopies || !CheckCopies(peer, [row])[0].Duplicate;
    }

    private BackupCandidate? Candidate(RemoteServer peer, Guid admin, FederatedCacheEntry entry, string libraryId)
    {
        var sources = entry.GetSourcesSnapshot();
        var source = sources.FirstOrDefault(s => s.ServerId == peer.Id);
        var meta = entry.Metadata;
        var config = Plugin.Instance!.Configuration;
        if (source == null || source.RemoteItemId == Guid.Empty || source.LinkedRevision != null || !string.IsNullOrEmpty(source.NativeId)
            || source.RunTimeTicks is not > 0 || source.RunTimeTicks != meta.RunTimeTicks || source.TimelineName != meta.Name
            || config.HiddenFederatedItemIds.Contains(entry.Key, StringComparer.OrdinalIgnoreCase)
            || FederationLibraryManager.IsIneligibleForOutgoingShare(meta.ProviderIds)
            || !FederationDeviceDownloadService.FriendAllows(peer, admin, entry.MappingName, source.RemoteItemId, cache)) return null;
        var ids = BackupTitle.Providers(meta.ProviderIds);
        var identity = BackupTitle.Identity(entry.ItemType, meta.Name, meta.RunTimeTicks, meta.ParentIndexNumber, meta.IndexNumber, ids);
        if (identity == null || !IncomingContentFilterService.IsAllowedByIncomingFilter(config.IncomingFilter, new BaseItemDto
        {
            Type = entry.ItemType == "Movie" ? BaseItemKind.Movie : BaseItemKind.Episode,
            OfficialRating = meta.OfficialRating, Tags = meta.Tags, Genres = meta.Genres
        }, FederationRating.Resolve(cache, peer.Id, source.RemoteItemId, meta.OfficialRating))) return null;
        var title = BackupPolicies.Hash("title", peer.Id, source.RemoteItemId.ToString("N"), identity);
        var label = Label(meta.Name, "Title " + title[..8]);
        if (entry.ItemType == "Episode") label = $"{Label(meta.SeriesName, "Series")} S{meta.ParentIndexNumber} E{meta.IndexNumber}: {label}";
        else if (meta.ProductionYear > 0) label += $" ({meta.ProductionYear})";
        var provider = ids.First();
        return new(entry.Key, source.RemoteItemId, identity, title, libraryId, label, Label(entry.MappingName, "Library " + libraryId[..8]),
            source.Size ?? 0, sources.Length != 1, BackupPolicies.Hash(entry.ItemType, provider.Key, provider.Value),
            source.Container is "mkv" or "mp4" or "m4v" or "avi" or "webm" or "ts" or "mov" ? source.Container : null);
    }

    private BackupCandidate[] CheckCopies(RemoteServer peer, BackupCandidate[] page)
    {
        var matches = new Dictionary<(string, string, string), (string Server, Guid Item)>();
        // Retain identity evidence only for this page. The scan must still
        // cover every mapping, including ones excluded from the backup.
        var wanted = new HashSet<(string Type, string Provider, string Id)>();
        var entries = new Dictionary<string, FederatedCacheEntry>();
        foreach (var row in page)
        {
            if (row.Duplicate || cache.GetEntryByKey(row.Key, static _ => false) is not { } entry) continue;
            entries[row.Key] = entry;
            foreach (var id in BackupTitle.Providers(entry.Metadata.ProviderIds))
                wanted.Add((entry.ItemType, id.Key, id.Value));
        }
        if (wanted.Count != 0)
        {
            foreach (var entry in cache.GetAllEntries())
            {
                if (entry.ItemType is not ("Movie" or "Episode") || entry.Metadata.ProviderIds == null) continue;
                foreach (var id in entry.Metadata.ProviderIds)
                {
                    var provider = id.Key.Equals("Tmdb", StringComparison.OrdinalIgnoreCase) ? "Tmdb"
                        : id.Key.Equals("Tvdb", StringComparison.OrdinalIgnoreCase) ? "Tvdb"
                        : id.Key.Equals("Imdb", StringComparison.OrdinalIgnoreCase) ? "Imdb" : null;
                    if (provider == null || !wanted.Contains((entry.ItemType, provider, id.Value))) continue;
                    var key = (entry.ItemType, provider, id.Value);
                    foreach (var src in entry.GetSourcesSnapshot())
                    {
                        var copy = (src.ServerId, src.RemoteItemId);
                        if (!matches.TryAdd(key, copy) && matches[key] != copy) matches[key] = (string.Empty, Guid.Empty);
                    }
                }
            }
        }

        // Ask Jellyfin once per media kind. Keep single-row verification
        // for the final transfer check and ambiguous or truncated replies.
        var known = new HashSet<(string, string, string)>();
        var complete = new HashSet<string>();
        foreach (var group in wanted.GroupBy(id => id.Type))
        {
            if (page.Length == 1) break;
            var ids = group.GroupBy(id => id.Provider).ToDictionary(g => g.Key, g => g.Select(id => id.Id).ToArray());
            const int limit = PageSize * 32;
            var local = library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [group.Key == "Movie" ? BaseItemKind.Movie : BaseItemKind.Episode],
                HasAnyProviderIds = ids, Recursive = true, Limit = limit
            });
            if (local == null || local.Count >= limit) continue;
            bool certain = true;
            foreach (var item in local)
            {
                if (FederationLibraryManager.GetFederationKey(item) != null) continue;
                var hits = BackupTitle.Providers(item.ProviderIds)
                    .Where(p => wanted.Contains((group.Key, p.Key, p.Value))).ToArray();
                if (hits.Length == 0) { certain = false; break; }
                foreach (var id in hits) known.Add((group.Key, id.Key, id.Value));
            }
            if (certain) complete.Add(group.Key);
        }
        return page.Select(row => row with { Duplicate = row.Duplicate || Other(row) }).ToArray();

        bool Other(BackupCandidate row)
        {
            if (!entries.TryGetValue(row.Key, out var entry)) return true;
            var ids = BackupTitle.Providers(entry.Metadata.ProviderIds);
            if (ids.Count == 0 || ids.Any(id => matches.GetValueOrDefault((entry.ItemType, id.Key, id.Value)) != (peer.Id, row.ItemId))) return true;
            if (complete.Contains(entry.ItemType))
                return ids.Any(id => known.Contains((entry.ItemType, id.Key, id.Value)));
            var local = library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [entry.ItemType == "Movie" ? BaseItemKind.Movie : BaseItemKind.Episode],
                HasAnyProviderId = ids, Recursive = true, Limit = 32
            });
            return local == null || local.Count >= 32 || local.Any(item => FederationLibraryManager.GetFederationKey(item) == null);
        }
    }
}
