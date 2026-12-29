using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MediaBrowser.Model.Dto;

namespace Jellyfin.Plugin.Federation.Services;

public partial class FederationItemCache
{
    // Old snapshots could collapse two specials from a single account onto
    // one entry. Retain the established first source's card, not whichever
    // one happened to arrive first in this refresh. Preserve inherited hides.
    internal FederatedCacheEntry UpsertDistinctChild(string mapping, string server, BaseItemDto item, int priority, string parent)
    {
        var kind = item.Type.ToString();
        string? splitFrom = null;
        if (TryGetLocalKeyForRemoteItem(server, item.Id) is { } key
            && _entries.TryGetValue(key, out var existing) && existing.ItemType == kind
            && existing.MappingName.Equals(mapping, StringComparison.OrdinalIgnoreCase)
            && existing.GetSourcesSnapshot().FirstOrDefault(s => s.ServerId == server) is { } first
            && first.RemoteItemId != item.Id && existing.RemoveSources(server, [item.Id]) != 0)
        {
            splitFrom = key;
            EntryChanged(key);
            _remoteIndex.TryRemove(new KeyValuePair<(string, Guid), string>((server, item.Id), key));
        }
        var child = UpsertRaw(mapping, server, item.Id, item, priority, kind, parent);
        if (splitFrom != null && child.Key != splitFrom)
        {
            child.SplitFromKey = splitFrom;
            EntryChanged(child.Key);
        }
        return child;
    }

    // Only provider ids explicitly selected for this mapping can connect two
    // catalogues. A secondary id can bridge different provider preferences;
    // conflicting evidence from ANY source must still veto the match.
    internal FederatedCacheEntry UpsertIdentified(string mapping, string kind, BaseItemDto item,
        string server, int priority, List<string> providers)
    {
        var title = kind == "Movie" ? EditionIdentity.Title(item) : item.Name;
        var keys = new List<(string Provider, string Value, string Key)>();
        foreach (var provider in providers)
        {
            if (!FederationLibraryManager.TryGetProviderId(item.ProviderIds, provider, out var id) || string.IsNullOrWhiteSpace(id))
                continue;
            var key = BuildProviderKey(mapping, provider, id);
            keys.Add((provider, id, kind == "Movie" ? EditionIdentity.ProviderKey(key, title) : key));
        }
        if (keys.Count == 0) return UpsertRaw(mapping, server, item.Id, item, priority, kind);

        // A contested first-choice id must not mask a usable secondary id.
        var match = keys[0];
        var haveFreeKey = false;
        foreach (var candidate in keys)
        {
            if (!_entries.TryGetValue(candidate.Key, out var target)
                && (!_aliases.TryGetValue(candidate.Key, out var alias) || !_entries.TryGetValue(alias, out target)))
            {
                if (!haveFreeKey) match = candidate;
                haveFreeKey = true;
                continue;
            }
            if (!MatchesEntry(target, mapping, kind, item, server, item.Id, null, title, EditionIdentity.Duration(item))) continue;
            match = candidate;
            break;
        }
        var entry = UpsertByProviderId(mapping, match.Provider, match.Value, item, server, item.Id, priority, kind);
        foreach (var (_, _, key) in keys)
        {
            if (key != entry.Key && !_entries.ContainsKey(key) && _aliases.TryAdd(key, entry.Key)) CatalogMetadataChanged();
        }
        return entry;
    }

    private static bool MatchesEntry(FederatedCacheEntry e, string mappingName, string itemType, BaseItemDto dto,
        string serverId, Guid remoteItemId, string? parentKey, string? title, long? ticks)
        => e.MappingName.Equals(mappingName, StringComparison.OrdinalIgnoreCase)
        && e.ItemType == itemType
        && (itemType is not ("Season" or "Episode") || (e.ParentKey == parentKey
            && e.Metadata.IndexNumber == dto.IndexNumber && e.Metadata.ParentIndexNumber == dto.ParentIndexNumber
            && (e.Metadata.IndexNumberEnd ?? e.Metadata.IndexNumber) == (dto.IndexNumberEnd ?? dto.IndexNumber)))
        && (itemType is not ("Series" or "Movie" or "Episode") || !e.GetSourcesSnapshot().Any(s =>
            (s.ServerId != serverId || s.RemoteItemId != remoteItemId)
            && (EditionIdentity.Conflicts(s.ProviderIds ?? e.Metadata.ProviderIds, dto.ProviderIds)
                || (itemType is "Movie" or "Episode" && !EditionIdentity.SameTimeline(
                    title, ticks, s.TimelineName ?? e.Metadata.Name, s.RunTimeTicks)))))
        && (itemType is not ("Movie" or "Episode") || EditionIdentity.SameTimeline(
            title, ticks, e.Metadata.Name, e.Metadata.RunTimeTicks));

    // Only the exceptional case (two otherwise identical ids with materially
    // different durations) needs an extra key. Probe adjacent buckets as well;
    // a bucket alone is never evidence of a match. Do not scan the library.
    private static string DurationKey(string key, long ticks, int offset = 0)
        => key + ":duration:" + (ticks / EditionIdentity.RuntimeTolerance + offset).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private FederatedCacheEntry? DurationMatch(string key, long? ticks, Func<FederatedCacheEntry, bool> fits)
    {
        if (ticks is not > 0) return null;
        for (var offset = -1; offset <= 1; offset++)
            if (_entries.TryGetValue(DurationKey(key, ticks.Value, offset), out var entry) && fits(entry)) return entry;
        return null;
    }

    // Retain split identities even if a sync prunes the card before the
    // progress worker has checkpointed its Jellyfin id. Never retain sources.
    internal sealed record ProgressSplit(string Kind, DateTime Since, Guid? RefreshId = null, long RefreshCount = 0)
    {
        // A pre-count token is an opaque common base for later departures.
        internal long Count => RefreshId.HasValue ? Math.Max(1, RefreshCount) : 0;

        internal ProgressSplit Depart(string serverId, Guid remoteItemId)
        {
            // Successive refreshes can replay in any order. Add (don't XOR)
            // the digests so even a second departure of the same copy counts.
            // Keep the old first-departure digest and no list of source IDs.
            var evidence = $"|{serverId}|{remoteItemId:N}";
            var digest = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(evidence));
            return Combine(new(Kind, DateTime.UtcNow, new Guid(digest.AsSpan(0, 16)), 1));
        }

        internal ProgressSplit Combine(ProgressSplit other)
        {
            if (RefreshId is not { } prior) return other;
            if (other.RefreshId is not { } next) return this;
            var bytes = next.ToByteArray();
            var sum = unchecked(BinaryPrimitives.ReadUInt128LittleEndian(prior.ToByteArray())
                + BinaryPrimitives.ReadUInt128LittleEndian(bytes));
            BinaryPrimitives.WriteUInt128LittleEndian(bytes, sum);
            return new(Kind, Since > other.Since ? Since : other.Since, new Guid(bytes), checked(Count + other.Count));
        }
    }
    private readonly ConcurrentDictionary<string, ProgressSplit> _progressSplits = new();
    internal IReadOnlyDictionary<string, ProgressSplit> ProgressSplits => _progressSplits;
    private long _splitRevision;
    internal long SplitRevision => Volatile.Read(ref _splitRevision);

    // Restore the same durable split the journal already witnessed. Otherwise
    // the next ordinary change of copies would break a completed prune replay.
    internal bool ConfirmPruneReplay(FederatedCacheEntry snapshot, ProgressSplit? previous,
        ProgressSplit confirmed, ProgressSplit? ordinary, bool restoring = false)
    {
        lock (_saveGate)
        {
            if (!_entries.TryGetValue(snapshot.Key, out var entry)) return false;
            return entry.ConfirmPruneReplay(snapshot, ordinary, () =>
            {
                if (!_entries.TryGetValue(snapshot.Key, out var current) || current != entry
                    || _progressSplits.GetValueOrDefault(snapshot.Key) != previous) return false;
                if (!restoring) WriteReceipt(snapshot, previous, confirmed, ordinary);
                var committed = previous == null ? _progressSplits.TryAdd(snapshot.Key, confirmed)
                    : _progressSplits.TryUpdate(snapshot.Key, confirmed, previous);
                if (committed) Interlocked.Increment(ref _splitRevision);
                return committed;
            });
        }
    }

    private void MarkProgressSplit(FederatedCacheEntry survivor, string? serverId = null, Guid remoteItemId = default)
    {
        var split = _progressSplits.AddOrUpdate(survivor.Key,
            _ => Next(new(survivor.ItemType, survivor.ProgressSplitUtc ?? DateTime.UtcNow)),
            (_, prior) => Next(prior));
        ProgressSplit Next(ProgressSplit prior) => serverId == null ? prior : prior.Depart(serverId, remoteItemId);
        survivor.ProgressSplitUtc = split.Since;
        Interlocked.Increment(ref _splitRevision);
    }

    // Older caches could contain several cuts under one provider key. Keep
    // the original card and separate only proven conflicts before serving it.
    private void SeparateEditions(FederatedCacheEntry entry)
    {
        if (entry.ItemType is not ("Movie" or "Episode")) return;
        if (entry.ProgressSplitUtc != null) MarkProgressSplit(entry);
        // Earlier repairs only persisted the link on the new sibling.
        if (entry.SplitFromKey is { } original && _entries.TryGetValue(original, out var survivor)
            && survivor.ItemType == entry.ItemType && !EditionIdentity.SameTimeline(entry.Metadata.Name,
                entry.Metadata.RunTimeTicks, survivor.Metadata.Name, survivor.Metadata.RunTimeTicks))
            MarkProgressSplit(survivor);
        if (entry.GetSourcesSnapshot().Length < 2) return;
        var m = entry.Metadata;
        foreach (var source in entry.GetSourcesSnapshot())
        {
            if (source.TimelineName == null || EditionIdentity.SameTimeline(source.TimelineName, source.RunTimeTicks, m.Name, m.RunTimeTicks)) continue;
            var key = EditionIdentity.ProviderKey(entry.Key, source.TimelineName);
            // The unsuffixed legacy key can belong to the marked cut. Use the
            // very same collision key a fresh upsert of the plain cut would use.
            if (key == entry.Key && source.RunTimeTicks is > 0) key = DurationKey(key, source.RunTimeTicks.Value);
            if (IsRawKey(entry.Key) || key == entry.Key || (_entries.TryGetValue(key, out var sibling)
                && (entry.ItemType != sibling.ItemType || entry.ParentKey != sibling.ParentKey
                    || EditionIdentity.Conflicts(source.ProviderIds, sibling.Metadata.ProviderIds)
                    || !EditionIdentity.SameTimeline(source.TimelineName, source.RunTimeTicks, sibling.Metadata.Name, sibling.Metadata.RunTimeTicks))))
                key = BuildRawKey(entry.MappingName, source.ServerId, source.RemoteItemId);
            if (key == entry.Key) continue;
            var separate = _entries.GetOrAdd(key, _ => new FederatedCacheEntry
            {
                Key = key, MappingName = entry.MappingName, ItemType = entry.ItemType, ParentKey = entry.ParentKey,
                SplitFromKey = entry.Key, LastRefreshedUtc = entry.LastRefreshedUtc,
                Metadata = new FederatedItemMetadata
                {
                    Name = source.TimelineName, RunTimeTicks = source.RunTimeTicks, Container = source.Container,
                    MediaStreams = source.MediaStreams, RemoteNativeId = source.NativeId, PrimaryImageTag = source.PrimaryImageTag,
                    OfficialRating = source.OfficialRating, ProductionYear = m.ProductionYear, ProviderIds = source.ProviderIds ?? m.ProviderIds,
                    IndexNumber = m.IndexNumber, IndexNumberEnd = m.IndexNumberEnd, ParentIndexNumber = m.ParentIndexNumber, SeriesName = m.SeriesName
                }
            });
            // Publish the boundary before the surviving source list looks safe.
            MarkProgressSplit(entry);
            separate.MergeExactSources([source], false);
            entry.RemoveSources(source.ServerId, [source.RemoteItemId]);
            IndexSources(separate);
        }
    }
}
