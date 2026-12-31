using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// In-memory + persisted cache of resolved federated items.
    /// </summary>
    public partial class FederationItemCache
    {
        private readonly ILogger<FederationItemCache> _logger;
        private readonly ConcurrentDictionary<string, FederatedCacheEntry> _entries = new();
        private readonly ConcurrentDictionary<(string ServerId, Guid RemoteItemId), string> _remoteIndex = new();
        private readonly ConcurrentDictionary<string, SyncIndexSnapshot> _syncIndexes = new(StringComparer.OrdinalIgnoreCase);

        // Provider key -> the provider-keyed entry that already holds that title,
        // recorded when an item's provider id changes after it was first stored.
        private readonly ConcurrentDictionary<string, string> _aliases = new(StringComparer.OrdinalIgnoreCase);

        // mapping|server -> titles that were missing from that friend's last
        // complete sync, and whether a large removal is waiting for the admin.
        private readonly ConcurrentDictionary<string, PendingRemoval> _pendingRemovals = new(StringComparer.OrdinalIgnoreCase);
        private string _cacheFilePath = string.Empty;

        // Fingerprint of the file as last written or read, so an unchanged cache
        // (13 MB for 12,600 items) is not rewritten after every sync.
        private byte[]? _savedFingerprint;
        private DateTime _savedRefreshUtc;

        // Only the sync coordinator may skip the deep check. Public SaveAsync
        // still checks mutable DTOs even if no cache method was called.
        internal TimeProvider SaveClock { get; set; } = TimeProvider.System;
        private long _catalogRevision;
        private SyncCommit? _syncCommit;
        private bool _replaceBase;
        private sealed record SyncCommit(long Revision, long Splits, long CheckedAt, FileStamp Base, FileStamp? Delta);
        private readonly record struct FileStamp(long Length, DateTime ModifiedUtc);
        private void CatalogMetadataChanged() => Interlocked.Increment(ref _catalogRevision);

        private static FileStamp? Stamp(string path)
        {
            try
            {
                var file = new FileInfo(path);
                return file.Exists ? new FileStamp(file.Length, file.LastWriteTimeUtc) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }

        // Diagnostic counter for tests: incremented before copying the catalog,
        // including validation passes that eventually decide not to write.
        internal long SnapshotPasses { get; private set; }

        /// <summary>Where the cache is stored; empty until initialized.</summary>
        public string CacheFilePath => _cacheFilePath;
        private DateTime _lastRefreshUtc = DateTime.MinValue;

        public FederationItemCache(ILogger<FederationItemCache> logger)
        {
            _logger = logger;
        }

        /// <summary>
        /// Gets the last refresh time (UTC).
        /// </summary>
        public DateTime LastRefresh => _lastRefreshUtc;

        /// <summary>
        /// Gets the number of entries in the cache.
        /// </summary>
        public int Count => _entries.Count;

        private volatile bool _recoveryPending;

        /// <summary>
        /// After a failed load, missing entries are unknown until every source has recovered.
        /// A partial sync can populate the cache without restoring an offline friend's titles.
        /// </summary>
        public bool DestructiveReconcileBlocked => _recoveryPending;

        /// <summary>
        /// Sets the on-disk cache file location and loads any existing cache.
        /// </summary>
        public void Initialize(string cacheFilePath)
        {
            _cacheFilePath = cacheFilePath ?? string.Empty;
            _syncCommit = null;
            _replaceBase = false;
            _savedFingerprint = _baseFingerprint = null;
            _hasProgress = _hasDelta = _invalidDelta = _closing = false;
            ResetSpans();
            try { LoadFromDisk(); }
            finally { InvalidateAvailabilityRows(); }
        }

        /// <summary>
        /// Gets the cache entry directly by its key (mapping/provider:id or
        /// mapping/raw/server/remoteId, without the <c>federation://</c> prefix).
        /// Used to look entries back up from a <c>FederationKey</c> provider id
        /// stamped on a materialized <see cref="MediaBrowser.Controller.Entities.BaseItem"/>.
        /// </summary>
        public FederatedCacheEntry? GetEntryByKey(string key) => GetEntryByKey(key, null);

        internal FederatedCacheEntry? GetEntryByKey(string key, Func<FederatedCacheEntry, bool>? includeRaw)
        {
            if (string.IsNullOrEmpty(key))
            {
                return null;
            }

            return _entries.TryGetValue(key, out var entry) ? WithMovieCopies(entry, includeRaw) : null;
        }

        // Resolve aliases only for catalogue lookups. Playback and authorization
        // still require the exact owning key, never an alias.
        internal FederatedCacheEntry? FindMovie(string providerKey, string? title, long? ticks, Func<FederatedCacheEntry, bool> includeRaw)
        {
            var cutKey = EditionIdentity.ProviderKey(providerKey, title);
            var entry = GetEntryByKey(cutKey, includeRaw)
                ?? (_aliases.TryGetValue(cutKey, out var alias) ? GetEntryByKey(alias, includeRaw) : null)
                ?? (cutKey != providerKey ? GetEntryByKey(providerKey, includeRaw) : null);
            if (entry is { ItemType: "Movie" } && EditionIdentity.SameTimeline(title, ticks, entry.Metadata.Name, entry.Metadata.RunTimeTicks))
                return entry;
            var alternate = DurationMatch(cutKey, ticks, e => e.ItemType == "Movie"
                && EditionIdentity.SameTimeline(title, ticks, e.Metadata.Name, e.Metadata.RunTimeTicks));
            return alternate == null ? null : WithMovieCopies(alternate, includeRaw);
        }

        // ConcurrentDictionary.Values locks every stripe and copies every
        // reference. Share that read-only row list across unchanged viewer
        // polls. The rows themselves remain live: labels, source membership,
        // hides, grouping, permissions and reachability are resolved anew.
        private Lazy<ICollection<FederatedCacheEntry>>? _availabilityRows;

        private void InvalidateAvailabilityRows() => Volatile.Write(ref _availabilityRows, null);

        internal IEnumerable<FederatedCacheEntry> GetEntriesForAvailability()
        {
            var rows = Volatile.Read(ref _availabilityRows);
            if (rows == null)
            {
                // Publish before taking the snapshot. A concurrent writer
                // can retire the holder even while Values is still running.
                var next = new Lazy<ICollection<FederatedCacheEntry>>(() => _entries.Values);
                rows = Interlocked.CompareExchange(ref _availabilityRows, next, null) ?? next;
            }
            return rows.Value.Select(e => WithMovieCopies(e, null));
        }

        private FederatedCacheEntry WithMovieCopies(FederatedCacheEntry entry, Func<FederatedCacheEntry, bool>? includeRaw)
        {
            if (!_movieCopies.TryGetValue(entry.MappingName, out var copies)
                || !copies.TryGetValue(entry.Key, out var extra)) return entry;

            var view = entry.Snapshot();
            foreach (var rawKey in extra)
            {
                if (_entries.TryGetValue(rawKey, out var raw) && MovieIdentity.Untagged(raw)
                    && MovieIdentity.From(raw.Metadata).Matches(MovieIdentity.From(entry.Metadata))
                    && (includeRaw == null || includeRaw(raw)))
                {
                    view.Sources.AddRange(raw.GetSourcesSnapshot());
                }
            }

            return view;
        }

        // Presentation only: the stored entries and source indexes are still independent.
        // A new scrape, pruning a friend or switching dedup off can undo the grouping.
        private readonly ConcurrentDictionary<string, Dictionary<string, List<string>>> _movieCopies = new(StringComparer.OrdinalIgnoreCase);

        internal void GroupMovieCopies(string mapping, List<FederatedCacheEntry> entries, HashSet<string> hidden, bool enabled)
        {
            foreach (var e in entries)
                if (e.SplitFromKey != null && hidden.Contains(e.SplitFromKey)) hidden.Add(e.Key);
            var groups = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            // A library identified entirely by providers has no raw copies to
            // pair. Skip normalizing every title and allocating an unused index.
            if (enabled && entries.Any(e => MovieIdentity.Untagged(e) && !hidden.Contains(e.Key)))
            {
                var identified = entries.Where(e => e.ItemType == "Movie" && !MovieIdentity.Untagged(e)).ToLookup(e => MovieIdentity.From(e.Metadata).Title);
                foreach (var raw in entries.Where(MovieIdentity.Untagged))
                {
                    if (hidden.Contains(raw.Key)) continue;
                    var id = MovieIdentity.From(raw.Metadata);
                    var matches = identified[id.Title].Where(e => id.Matches(MovieIdentity.From(e.Metadata))).Take(2).ToArray();
                    if (matches.Length != 1) continue;
                    var target = matches[0];
                    var source = raw.GetPrimarySource();
                    if (source == null || target.GetSourcesSnapshot().Any(s => s.ServerId == source.ServerId)) continue;
                    if (hidden.Contains(target.Key))
                    {
                        hidden.Add(raw.Key);
                        continue;
                    }

                    if (!groups.TryGetValue(target.Key, out var keys)) groups[target.Key] = keys = new();
                    keys.Add(raw.Key);
                }
            }

            _movieCopies[mapping] = groups;
            _rawMovies[mapping] = entries.Where(e => MovieIdentity.Untagged(e) && !hidden.Contains(e.Key))
                .ToLookup(e => MovieIdentity.From(e.Metadata).Title, e => e.Key);
            // Visible versions are hidden as standalone rows only, not from owned-title offers.
            hidden.UnionWith(groups.Values.SelectMany(keys => keys));
        }

        private readonly ConcurrentDictionary<string, ILookup<string, string>> _rawMovies = new(StringComparer.OrdinalIgnoreCase);
        internal volatile LocalMovieMatches LocalMovies = new();

        internal IEnumerable<FederatedCacheEntry> RawMovieMatches(string mapping, MovieIdentity wanted, List<string>? hidden = null)
        {
            var keys = _rawMovies.TryGetValue(mapping, out var index) ? index[wanted.Title]
                : GetEntriesForMapping(mapping).Where(MovieIdentity.Untagged).Select(e => e.Key);
            foreach (var key in keys)
            {
                if (!_entries.TryGetValue(key, out var entry) || !MovieIdentity.Untagged(entry)
                    || !wanted.Matches(MovieIdentity.From(entry.Metadata))) continue;

                // A group can be hidden after the last sync, before its index is rebuilt.
                if (hidden is { Count: > 0 } && _movieCopies.TryGetValue(mapping, out var groups)
                    && hidden.Any(target => target != null && groups.TryGetValue(target, out var copies) && copies.Contains(key))) continue;
                yield return entry;
            }
        }

        /// <summary>
        /// Looks up the local cache key of the entry a remote item was synced into,
        /// by the same (server, remote item id) pair it was upserted under. Used to
        /// link an Episode/Season back to its Series entry: an episode only carries
        /// its remote SeriesId/SeasonId (ids on the *remote* server), which can't be
        /// turned into a local cache key without this index, since the parent entry
        /// may be keyed by provider id (dedup) or by raw server+id.
        /// </summary>
        public string? TryGetLocalKeyForRemoteItem(string serverId, Guid remoteItemId)
        {
            return FindExact(serverId, remoteItemId, out var key) == null ? null : key;
        }

        private FederatedCacheEntry? FindExact(string serverId, Guid remoteItemId, out string? key)
        {
            return _remoteIndex.TryGetValue((serverId, remoteItemId), out key)
                && _entries.TryGetValue(key, out var entry)
                && entry.HasSource(serverId, remoteItemId) ? entry : null;
        }

        private void RemoveStaleIndexEntries()
        {
            foreach (var pair in _remoteIndex)
            {
                if (!_entries.TryGetValue(pair.Value, out var entry) || !entry.HasSource(pair.Key.ServerId, pair.Key.RemoteItemId))
                {
                    // Compare both key and value so a concurrent re-key is preserved.
                    ((ICollection<KeyValuePair<(string ServerId, Guid RemoteItemId), string>>)_remoteIndex).Remove(pair);
                }
            }
        }

        /// <summary>
        /// Adds or overwrites the (server, remote item id) -> cache key index
        /// entry without touching the entry itself. Used by the stream path's
        /// stale-lookup self-heal (see
        /// <see cref="FederationStreamHandler.BuildDirectStreamUrlAsync"/>): a
        /// dedup re-key can leave an item's stamped URL pointing at a
        /// (server, item) pair the index no longer contains, and this restores
        /// the mapping so later lookups are exact again. No-op when the entry
        /// does not actually have that remote item as one of its sources.
        /// </summary>
        public void IndexRemoteItem(string serverId, Guid remoteItemId, string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                return;
            }

            _entries.TryGetValue(key, out var entry);
            if (entry == null)
            {
                return;
            }

            if (entry.HasSource(serverId, remoteItemId))
                _remoteIndex[(serverId, remoteItemId)] = key;
        }

        /// <summary>
        /// Finds the entry whose sources contain the given remote item id from
        /// ANY server, or null. Used by the proxy stream path to self-heal a
        /// stale stamped URL whose (server, item) pair no longer matches how
        /// the entry is indexed - most commonly the surviving artifact of a
        /// dedup re-key, where item.Path kept one server's id while the cache
        /// entry was re-keyed under another source. Scans rather than using an
        /// index because this only runs on an otherwise-failed lookup, not per
        /// request.
        /// </summary>
        public FederatedCacheEntry? TryFindEntryByRemoteItemId(Guid remoteItemId)
        {
            foreach (var kvp in _entries)
            {
                if (kvp.Value.HasRemoteId(remoteItemId)) return kvp.Value;
            }

            return null;
        }

        /// <summary>
        /// Gets all entries for a mapping (by mapping name).
        /// </summary>
        public IEnumerable<FederatedCacheEntry> GetEntriesForMapping(string mappingName)
        {
            foreach (var kvp in _entries)
            {
                if (kvp.Value.MappingName.Equals(mappingName, StringComparison.OrdinalIgnoreCase))
                {
                    yield return kvp.Value;
                }
            }
        }

        /// <summary>
        /// All entries currently in the cache.
        /// </summary>
        public IEnumerable<FederatedCacheEntry> GetAllEntries() => _entries.Values;

        /// <summary>
        /// Upserts a cache entry for the given provider id key within a mapping.
        /// </summary>
        public FederatedCacheEntry UpsertByProviderId(
            string mappingName,
            string providerName,
            string providerId,
            BaseItemDto remoteItem,
            string serverId,
            Guid remoteItemId,
            int serverPriority,
            string itemType,
            string? parentKey = null)
        {
            var key = StickyKey(mappingName, serverId, remoteItemId, BuildProviderKey(mappingName, providerName, providerId), itemType, remoteItem, parentKey);
            var entry = _entries.AddOrUpdate(
                key,
                _ => CreateEntry(key, mappingName, itemType, remoteItem, serverId, remoteItemId, serverPriority),
                (_, existing) =>
                {
                    existing.AddSource(serverId, remoteItemId, serverPriority);
                    existing.UpdateFromRemote(remoteItem, serverId, remoteItemId, serverPriority);
                    return existing;
                });

            entry.ParentKey = parentKey;
            _remoteIndex[(serverId, remoteItemId)] = key;
            _lastRefreshUtc = DateTime.UtcNow;
            EntryChanged(key);
            return entry;
        }

        /// <summary>
        /// The key a remote item is stored under. A title keeps the key it was first
        /// stored under even when its friend later reports a provider id (or a
        /// different one): Jellyfin item ids derive from the key, so a new key
        /// deleted and recreated the title - and for a series, every season and
        /// episode below it, since their keys build on the series key - losing
        /// watch state. A friend's metadata refresh adds TVDB/TMDB ids to a large
        /// library over hours, so this happened to whole libraries.
        /// </summary>
        private string StickyKey(string mappingName, string serverId, Guid remoteItemId, string desiredKey, string itemType,
            BaseItemDto dto, string? parentKey)
        {
            var title = itemType is "Movie" or "Episode" ? EditionIdentity.Title(dto) : dto.Name;
            var ticks = EditionIdentity.Duration(dto);
            bool Fits(FederatedCacheEntry e) => MatchesEntry(e, mappingName, itemType, dto, serverId, remoteItemId, parentKey, title, ticks);

            var plainKey = desiredKey;
            if (itemType is "Movie" or "Episode" && !IsRawKey(desiredKey))
                desiredKey = EditionIdentity.ProviderKey(desiredKey, title);

            string? incompatible = null;
            if (FindExact(serverId, remoteItemId, out var existingKey) is { } existing && existingKey != null
                && existing.MappingName.Equals(mappingName, StringComparison.OrdinalIgnoreCase) && existing.ItemType == itemType)
            {
                if (Fits(existing))
                {
                    // A previously raw movie just gained the id of a known movie.
                    // Keep the established poster and move the complete file record.
                    if (itemType == "Movie" && IsRawKey(existingKey) && !IsRawKey(desiredKey)
                        && existing.SingleSource() is { } copy
                        && (_entries.TryGetValue(desiredKey, out var known)
                            || (_aliases.TryGetValue(desiredKey, out var home) && _entries.TryGetValue(home, out known)))
                        && known != existing && Fits(known)
                        && Plugin.Instance?.Configuration.HiddenFederatedItemIds?.Contains(existingKey, StringComparer.OrdinalIgnoreCase) != true)
                    {
                        known.MergeExactSources([copy], true);
                        _entries.TryRemove(existingKey, out _);
                        EntryChanged(existingKey);
                        return known.Key;
                    }
                    if (existingKey != desiredKey && !IsRawKey(desiredKey) && !_entries.ContainsKey(desiredKey))
                        _aliases[desiredKey] = existingKey;
                    return existingKey;
                }

                // A corrected cut must not redirect its siblings to a different timeline.
                incompatible = existingKey;
                // A refresh can be the first evidence that a shared card held
                // different timelines. Quarantine it before it looks unambiguous.
                if (itemType is "Movie" or "Episode" && existing.SourceCount > 1)
                    MarkProgressSplit(existing, serverId, remoteItemId);
                existing.RemoveSources(serverId, new[] { remoteItemId });
                if (existing.SourceCount == 0) _entries.TryRemove(existingKey, out _);
                EntryChanged(existingKey);
            }

            _entries.TryGetValue(desiredKey, out var exact);
            if (exact == null && _aliases.TryGetValue(desiredKey, out var alias)) _entries.TryGetValue(alias, out exact);
            if (exact != null && Fits(exact)) return exact.Key;
            if (itemType is "Movie" or "Episode" && !IsRawKey(desiredKey) && ticks is > 0)
            {
                if (DurationMatch(desiredKey, ticks, Fits) is { } other) return other.Key;
                if (exact != null || incompatible == desiredKey)
                {
                    var longer = DurationKey(desiredKey, ticks.Value);
                    if (!_entries.ContainsKey(longer) && longer != incompatible) return longer;
                }
            }
            if (exact != null || incompatible == desiredKey)
            {
                var raw = BuildRawKey(mappingName, serverId, remoteItemId);
                if (raw != incompatible && !_entries.ContainsKey(raw)) return raw;
                // This raw key is itself the stable home of a different cut.
                // Keep the exact remote id parseable, but never reuse its local id.
                var evidence = FormattableString.Invariant($"{itemType}|{parentKey}|{dto.ParentIndexNumber}|{dto.IndexNumber}|{dto.IndexNumberEnd}|{EditionIdentity.Key(title)}|{ticks}");
                var digest = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(evidence));
                return raw + ":split:" + Convert.ToHexString(digest.AsSpan(0, 16));
            }
            // Before editions, a named cut could own the unsuffixed provider key.
            if (plainKey != desiredKey && _entries.TryGetValue(plainKey, out var legacy) && Fits(legacy))
                return plainKey;
            return desiredKey;
        }

        /// <summary>
        /// Upserts a raw cache entry (no provider id) keyed by server + remote item.
        /// </summary>
        public FederatedCacheEntry UpsertRaw(
            string mappingName,
            string serverId,
            Guid remoteItemId,
            BaseItemDto remoteItem,
            int serverPriority,
            string itemType,
            string? parentKey = null)
        {
            var key = StickyKey(mappingName, serverId, remoteItemId, BuildRawKey(mappingName, serverId, remoteItemId), itemType, remoteItem, parentKey);
            var entry = _entries.AddOrUpdate(
                key,
                _ => CreateEntry(key, mappingName, itemType, remoteItem, serverId, remoteItemId, serverPriority),
                (_, existing) =>
                {
                    existing.AddSource(serverId, remoteItemId, serverPriority);
                    existing.UpdateFromRemote(remoteItem, serverId, remoteItemId, serverPriority);
                    return existing;
                });

            entry.ParentKey = parentKey;
            _remoteIndex[(serverId, remoteItemId)] = key;
            _lastRefreshUtc = DateTime.UtcNow;
            EntryChanged(key);
            return entry;
        }

        /// <summary>
        /// Removes sources belonging to the given server within a mapping when the
        /// remote item id was not seen during the latest successful sync of that
        /// server. Entries left without any source are removed. Returns the number
        /// of entries removed.
        /// </summary>
        public int PruneServerSources(string mappingName, string serverId, IReadOnlyCollection<Guid> seenRemoteItemIds)
        {
            var removed = 0;
            // Bulk callers can supply arrays. Keep membership checks linear
            // for an entire mapping instead of scanning the array for each item.
            if (seenRemoteItemIds is Guid[] or List<Guid> && seenRemoteItemIds.Count > 32)
                seenRemoteItemIds = seenRemoteItemIds.ToHashSet();

            // The predicate is consumed synchronously under each entry lock.
            // Reuse it across the pass instead of allocating one per title.
            string currentKey = string.Empty;
            Func<Guid, bool> stale = id => !seenRemoteItemIds.Contains(id)
                || _remoteIndex.TryGetValue((serverId, id), out var owner)
                    && !string.Equals(owner, currentKey, StringComparison.OrdinalIgnoreCase);
            foreach (var kvp in _entries)
            {
                var entry = kvp.Value;
                if (!entry.MappingName.Equals(mappingName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // A raw key can become the stable home of a provider match after
                // a re-scrape. Prune exact sources, never an entire shared row.
                // Even a seen copy is stale if a different key now owns it.
                currentKey = entry.Key;
                if (entry.PruneSources(serverId, stale) != 0) EntryChanged(kvp.Key);
                if (entry.SourceCount == 0 && _entries.TryRemove(kvp.Key, out _))
                {
                    removed++;
                    EntryChanged(kvp.Key);
                }
            }

            RemoveStaleIndexEntries();
            return removed;
        }

        /// <summary>
        /// Removes all entries belonging to a mapping.
        /// </summary>
        public void ClearMapping(string mappingName)
        {
            var toRemove = _entries.Where(kvp => kvp.Value.MappingName.Equals(mappingName, StringComparison.OrdinalIgnoreCase)).Select(kvp => kvp.Key).ToList();
            foreach (var k in toRemove)
            {
                _entries.TryRemove(k, out _);
            }

            RemoveSyncIndexes(mappingName);

            var removalPrefix = mappingName + "|";
            foreach (var key in _pendingRemovals.Keys.Where(k => k.StartsWith(removalPrefix, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                _pendingRemovals.TryRemove(key, out _);
            }

            RemoveStaleIndexEntries();
            CatalogChanged();
        }

        /// <summary>
        /// Rewrites <see cref="FederatedCacheEntry.Key"/>, MappingName, ParentKey,
        /// and the remote index from <paramref name="oldName"/> to
        /// <paramref name="newName"/>. Colliding provider/raw keys merge sources
        /// so a later prune/upsert of the new mapping hits the same entries.
        /// Item ids hash <see cref="FederatedCacheEntry.FederationPath"/> and will
        /// change with the key; copying UserData across that churn is separate.
        /// </summary>
        public int RemapMapping(string oldName, string newName)
        {
            if (string.IsNullOrWhiteSpace(oldName)
                || string.IsNullOrWhiteSpace(newName)
                || oldName.Equals(newName, StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            var oldKeys = _entries
                .Where(kvp => BelongsToMapping(kvp.Key, kvp.Value, oldName))
                .Select(kvp => kvp.Key)
                .ToList();

            var remapped = 0;
            foreach (var oldKey in oldKeys)
            {
                if (!_entries.TryRemove(oldKey, out var entry) || entry == null)
                {
                    continue;
                }

                var newKey = RewriteMappingPrefix(entry.Key, oldName, newName) ?? newName;
                var newParent = RewriteMappingPrefix(entry.ParentKey, oldName, newName);
                entry.Key = newKey;
                entry.MappingName = newName;
                entry.ParentKey = newParent;
                entry.SplitFromKey = RewriteMappingPrefix(entry.SplitFromKey, oldName, newName);

                var survivor = _entries.AddOrUpdate(
                    newKey,
                    entry,
                    (_, existing) =>
                    {
                        if (ReferenceEquals(existing, entry))
                        {
                            return entry;
                        }

                        MergeSources(existing, entry);
                        if (string.IsNullOrEmpty(existing.ParentKey) && !string.IsNullOrEmpty(newParent))
                        {
                            existing.ParentKey = newParent;
                        }

                        return existing;
                    });

                IndexSources(survivor);
                SeparateEditions(survivor);
                remapped++;
            }

            // Startup probes legacy names even when the destination is already current.
            if (remapped > 0)
            {
                RemoveSyncIndexes(oldName);
                RemoveSyncIndexes(newName);
                foreach (var pair in _aliases.ToArray())
                {
                    var renamed = RewriteMappingPrefix(pair.Key, oldName, newName)!;
                    if (renamed != pair.Key && _aliases.TryRemove(pair.Key, out var previous))
                        _aliases.TryAdd(renamed, RewriteMappingPrefix(previous, oldName, newName)!);
                }
            }

            foreach (var entry in _entries.Values)
            {
                var rewritten = RewriteMappingPrefix(entry.ParentKey, oldName, newName);
                if (!string.Equals(rewritten, entry.ParentKey, StringComparison.Ordinal))
                {
                    entry.ParentKey = rewritten;
                    CatalogChanged();
                }
            }

            RemoveStaleIndexEntries();
            if (remapped > 0) CatalogChanged();
            return remapped;
        }

        internal static string? RewriteMappingPrefix(string? value, string oldName, string newName)
        {
            if (value == null)
            {
                return null;
            }

            if (value.Equals(oldName, StringComparison.OrdinalIgnoreCase))
            {
                return newName;
            }

            if (value.StartsWith(oldName + "/", StringComparison.OrdinalIgnoreCase))
            {
                return newName + value.Substring(oldName.Length);
            }

            return value;
        }

        private static bool BelongsToMapping(string key, FederatedCacheEntry entry, string mappingName)
            => entry.MappingName.Equals(mappingName, StringComparison.OrdinalIgnoreCase)
                || key.Equals(mappingName, StringComparison.OrdinalIgnoreCase)
                || key.StartsWith(mappingName + "/", StringComparison.OrdinalIgnoreCase);

        // A revision, timeline, media details and native id describe one file.
        // Never coalesce fields from different observations of that file.
        private static void MergeSources(FederatedCacheEntry target, FederatedCacheEntry source)
            => target.MergeExactSources(source.GetSourcesSnapshot(), source.LastRefreshedUtc > target.LastRefreshedUtc);

        private void IndexSources(FederatedCacheEntry entry)
        {
            if (entry.SingleSource() is { } only)
            {
                _remoteIndex[(only.ServerId, only.RemoteItemId)] = entry.Key;
                return;
            }
            foreach (var source in entry.GetSourcesSnapshot())
            {
                _remoteIndex[(source.ServerId, source.RemoteItemId)] = entry.Key;
            }
        }

        /// <summary>
        /// Clears the entire cache.
        /// </summary>
        /// <summary>
        /// The per-title hashes a friend's catalog index reported at the last
        /// complete sync of one source, or null. Stored with the cache so the
        /// hashes can never outlive the entries they vouch for.
        /// </summary>
        public SyncIndexSnapshot? GetSyncIndex(string key)
            => _syncIndexes.TryGetValue(key, out var snapshot) ? snapshot : null;

        public void SetSyncIndex(string key, SyncIndexSnapshot snapshot)
        {
            _syncIndexes[key] = snapshot;
            CatalogMetadataChanged();
        }

        public void RemoveSyncIndex(string key)
        {
            if (_syncIndexes.TryRemove(key, out _)) CatalogMetadataChanged();
        }

        /// <summary>
        /// Whether <paramref name="mappingName"/> currently holds the given remote
        /// item - the condition for skipping its download as unchanged.
        /// </summary>
        public bool HoldsRemoteItem(string mappingName, string serverId, Guid remoteItemId)
            => FindExact(serverId, remoteItemId, out _)?.MappingName.Equals(mappingName, StringComparison.OrdinalIgnoreCase) == true;

        // A matching remote hash alone cannot detect another friend's copy
        // overwriting the local metadata. Recheck the actual stored entry.
        internal bool MatchesImport(string mapping, string type, string serverId, Guid id, long stamp)
            => stamp != 0 && FindExact(serverId, id, out _) is { } entry
                && entry.MappingName.Equals(mapping, StringComparison.OrdinalIgnoreCase)
                && entry.ItemType == type && entry.ImportStamp(serverId, id) == stamp;

        private void RemoveSyncIndexes(string mappingName)
        {
            var prefix = mappingName + "|";
            foreach (var key in _syncIndexes.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
            {
                _syncIndexes.TryRemove(key, out _);
            }
        }

        /// <summary>Every remote item id this mapping holds from one friend.</summary>
        public HashSet<Guid> RemoteIdsHeldFor(string mappingName, string serverId)
            => CollectHeldIds(mappingName, serverId, null, out _);

        // For an ordinary refresh retain only the exceptions. A second pass
        // for the exact denominator is needed only on a potential mass removal.
        internal HashSet<Guid> CollectHeldIds(string mappingName, string serverId, HashSet<Guid>? except, out bool needsRepair)
        {
            var ids = new HashSet<Guid>();
            needsRepair = false;
            // Membership alone is insufficient. A seen ID may have moved
            // to another key after a merge or a change of edition.
            bool Moved(string key, Guid id) => _remoteIndex.TryGetValue((serverId, id), out var owner)
                && !string.Equals(owner, key, StringComparison.OrdinalIgnoreCase);
            Func<string, Guid, bool>? changed = except == null ? null : Moved;
            foreach (var (_, entry) in _entries)
            {
                if (!entry.MappingName.Equals(mappingName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                needsRepair |= entry.CollectRemoteIds(serverId, ids, except, changed);
            }

            return ids;
        }

        // One pass across the cache replaces one complete walk per mapping
        // and avoids allocating a source array for each title.
        internal Dictionary<string, HashSet<string>> SourceServersByMapping()
        {
            var result = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (_, entry) in _entries)
            {
                if (!result.TryGetValue(entry.MappingName, out var servers))
                    result[entry.MappingName] = servers = new(StringComparer.OrdinalIgnoreCase);
                entry.CollectServerIds(servers);
            }
            return result;
        }

        public static string RemovalKey(string mappingName, string serverId) => mappingName + "|" + serverId;

        public PendingRemoval? GetPendingRemoval(string key)
            => _pendingRemovals.TryGetValue(key, out var pending) ? pending : null;

        public void SetPendingRemoval(string key, PendingRemoval? pending)
        {
            if (pending == null || (pending.Missing.Count == 0 && !pending.Approved))
            {
                if (_pendingRemovals.TryRemove(key, out _)) CatalogMetadataChanged();
            }
            else
            {
                _pendingRemovals[key] = pending;
                CatalogMetadataChanged();
            }
        }

        /// <summary>The admin confirmed a held removal; the next sync carries it out.</summary>
        public bool ApprovePendingRemoval(string key)
        {
            if (!_pendingRemovals.TryGetValue(key, out var pending) || pending.HeldCount == 0)
            {
                return false;
            }

            pending.Approved = true;
            CatalogMetadataChanged();
            return true;
        }

        public void Clear()
        {
            _entries.Clear();
            _remoteIndex.Clear();
            _syncIndexes.Clear();
            _aliases.Clear();
            _pendingRemovals.Clear();
            _lastRefreshUtc = DateTime.MinValue;
            CatalogChanged();
        }

        // Only the final save of a full run can vouch for the entire catalog. A zero
        // failure count alone misses disabled servers and unfinished mappings.
        internal Task<bool> SaveAfterFullSyncAsync(FederationSyncStatus status, bool allowRecovery, CancellationToken cancellationToken = default)
        {
            var recovered = false;
            if (_recoveryPending && allowRecovery && !cancellationToken.IsCancellationRequested
                && status.Running && status.StartedUtc is DateTime started && !_entries.IsEmpty)
            {
                var sources = status.Snapshot();
                recovered = sources.Count > 0 && sources.All(s =>
                    s.State == FederationSyncStatus.Done && s.LastSuccessUtc >= started);
            }

            return SaveSyncResultAsync(recovered);
        }

        internal Task<bool> SaveAfterSelectedSyncAsync() => SaveSyncResultAsync(recovered: false);

        // Keep the repair requirement across failed saves. An in-memory
        // fingerprint cannot vouch for a file which changed independently.
        private void CheckSavedFiles()
        {
            if (_syncCommit is { } prior &&
                (Stamp(_cacheFilePath) != prior.Base || Stamp(ProgressPath) != prior.Delta))
            {
                _replaceBase = true;
                _syncCommit = null;
            }
        }

        private Task<bool> SaveSyncResultAsync(bool recovered)
        {
            lock (_saveGate)
            {
                // Capture before taking snapshots. A mutation during the save
                // advances its revision and forces another check on the next pass.
                long revision = Volatile.Read(ref _catalogRevision);
                long splits = SplitRevision;
                CheckSavedFiles();
                var prior = _syncCommit;
                if (prior != null && !recovered && !_recoveryPending && !_hasProgress && !_closing
                    && prior.Revision == revision && prior.Splits == splits
                    && SaveClock.GetElapsedTime(prior.CheckedAt) < TimeSpan.FromDays(1))
                    return Task.FromResult(true);

                _syncCommit = null;
                bool sparse = prior != null && !recovered && !_recoveryPending && !_hasProgress && !_closing
                    && !_replaceBase && prior.Splits == splits && SaveClock.GetElapsedTime(prior.CheckedAt) < TimeSpan.FromDays(1)
                    && TrySaveEditedEntries();
                if (!sparse && !WriteSnapshot(recovered, coordinated: true)) return Task.FromResult(false);
                if (!_hasProgress && !_recoveryPending
                    && !_closing && Stamp(_cacheFilePath) is { } file)
                {
                    var delta = Stamp(ProgressPath);
                    if (_hasDelta == delta.HasValue)
                        _syncCommit = new(revision, splits, sparse ? prior!.CheckedAt : SaveClock.GetTimestamp(), file, delta);
                }
            }
            return Task.FromResult(true);
        }

        /// <summary>Persists the cache to disk atomically, checking all mutable entries.</summary>
        public Task SaveAsync(CancellationToken cancellationToken = default)
        {
            lock (_saveGate)
            {
                CheckSavedFiles();
                _syncCommit = null;
                WriteSnapshot(recovered: false);
            }
            return Task.CompletedTask;
        }

        // Atomic replacement retains the temporary file's mode. Set it at
        // creation so even the first bytes of a catalog or sidecar stay private.
        // Never truncate an earlier run's temporary file or inherit its mode.
        internal static FileStream CreateCacheTemp(string destination, FileAccess access, int bufferSize, out string created)
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = access, Share = FileShare.None, BufferSize = bufferSize
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            var path = destination + ".tmp";
            FileStream output;
            try { output = new FileStream(path, options); }
            catch (IOException) when (File.Exists(path))
            {
                // A leftover file must not block later saves. Keep the new file
                // in the same directory and require exclusive creation again.
                path = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
                output = new FileStream(path, options);
            }

            // The caller may clean up only a path that this call actually opened.
            created = path;
            return output;
        }

        private CachePayload SnapshotMetadata(List<FederatedCacheEntry> snapshots, bool recovered)
            => new()
            {
                RecoveryPending = _recoveryPending && !recovered,
                LastRefreshUtc = _lastRefreshUtc,
                Entries = snapshots,
                // A prune or mapping rebuild can outpace the journal checkpoint.
                ProgressSplits = _progressSplits.IsEmpty ? null : _progressSplits.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary(),
                SyncIndexes = _syncIndexes.Count == 0 ? null : _syncIndexes.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase),
                Aliases = _aliases.Count == 0 ? null : _aliases.Where(pair => _entries.ContainsKey(pair.Value)).OrderBy(pair => pair.Key, StringComparer.Ordinal).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase),
                PendingRemovals = _pendingRemovals.Count == 0 ? null : _pendingRemovals.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase)
            };

        private bool WriteSnapshot(bool recovered, bool checkpoint = false, bool coordinated = false)
        {
            ResetSpans();
            long startingRevision = Volatile.Read(ref _catalogRevision);
            long startingSplits = SplitRevision;
            if (string.IsNullOrEmpty(_cacheFilePath))
            {
                return false;
            }

            try
            {
                var dir = Path.GetDirectoryName(_cacheFilePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                SnapshotPasses++;
                // Sorted so the same content always serializes to the same bytes.
                var snapshots = _entries.Values.Select(e => e.Snapshot()).ToList();
                snapshots.Sort(static (a, b) => string.CompareOrdinal(a.Key, b.Key));
                var payload = SnapshotMetadata(snapshots, recovered);
                // Smaller catalogs use ordinary full saves. Build the span map
                // only when the existing file is large enough for deltas or
                // the first import is large enough to justify indexing.
                var spans = coordinated && !checkpoint && (Stamp(_cacheFilePath)?.Length >= MinimumDeltaBase
                    || (_baseFingerprint == null && snapshots.Count >= 256)) ? new EntrySpan[snapshots.Count] : null;
                byte[] SerializeBase(Stream output) => spans == null
                    ? SerializeSnapshot(payload, output) : WriteEntries(payload, output, spans);

                // An upsert changes the persisted timestamp, so a new checkpoint
                // can stream straight to disk. If the clock is unchanged, compare
                // the entire snapshot first: removals and index-only changes do
                // not advance the timestamp. Never allocate one huge JSON buffer.
                if (!_replaceBase && !_hasProgress && (!_hasDelta || File.Exists(ProgressPath)) && _savedFingerprint != null && payload.LastRefreshUtc == _savedRefreshUtc && File.Exists(_cacheFilePath)
                    && SerializeBase(Stream.Null).AsSpan().SequenceEqual(_savedFingerprint))
                {
                    if (!_hasDelta) RememberBase(spans, startingRevision, startingSplits);
                    _logger.LogDebug("[Federation] Cache unchanged; not rewriting {Path}", _cacheFilePath);
                    return true;
                }

                var compact = checkpoint && !_closing && _baseFingerprint != null && File.Exists(_cacheFilePath);
                // A wide edit, remap or an expired incremental generation
                // starts a new indexed base. Keep the original rolling delta
                // writer for explicit saves of mutable DTOs.
                var delta = spans == null && !_replaceBase && !checkpoint && !recovered ? TrySaveDelta(payload) : null;
                var destination = compact || delta != null ? ProgressPath : _cacheFilePath;
                byte[] fingerprint;
                if (delta != null)
                {
                    fingerprint = delta;
                }
                else
                {
                    string? tempPath = null;
                    try
                    {
                        using (var file = CreateCacheTemp(destination, FileAccess.ReadWrite, 131072, out tempPath))
                        {
                            fingerprint = compact ? CompressSnapshot(payload, file) : SerializeBase(file);
                            file.Flush(flushToDisk: true);
                        }
                        File.Move(tempPath, destination, true);
                    }
                    catch
                    {
                        try { if (tempPath != null) File.Delete(tempPath); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                        if (compact)
                        {
                            _logger.LogWarning("[Federation] Cannot save compressed progress. Trying the normal cache file");
                            return WriteSnapshot(recovered);
                        }
                        throw;
                    }
                }
                _hasProgress = compact;
                _hasDelta = delta != null;
                if (!compact && !_hasDelta)
                {
                    _replaceBase = false;
                    _baseFingerprint = fingerprint;
                    RememberBase(spans, startingRevision, startingSplits);
                    try { File.Delete(ProgressPath); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogWarning("[Federation] Could not retire obsolete cache checkpoint");
                    }
                }
                _savedFingerprint = fingerprint;
                _savedRefreshUtc = payload.LastRefreshUtc;
                // Reconciliation stays protected through the recovery pass and any failed save.
                if (recovered)
                {
                    _recoveryPending = false;
                }

                _logger.LogDebug("[Federation] Cache saved to {Path} ({Count} entries)", destination, _entries.Count);
                // Only the superseded cache fingerprint can use these receipts.
                try { File.Delete(ReplayPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning("[Federation] Could not retire obsolete watch repair receipts");
                }
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Federation] Failed to save cache to {Path}", _cacheFilePath);
            }

            return false;
        }

        /// <summary>
        /// Builds a federation path for a deduped entry.
        /// </summary>
        public static string BuildProviderPath(string mappingName, string providerName, string providerId)
            => $"federation://{mappingName}/{providerName}:{providerId}";

        /// <summary>
        /// Builds a federation path for a raw entry.
        /// </summary>
        public static string BuildRawPath(string mappingName, string serverId, Guid remoteItemId)
            => $"federation://{mappingName}/raw/{serverId}/{remoteItemId}";

        /// <summary>
        /// Builds the cache key for a deduped entry.
        /// </summary>
        public static string BuildProviderKey(string mappingName, string providerName, string providerId)
            => $"{mappingName}/{providerName}:{providerId}";

        /// <summary>
        /// Builds the cache key for a raw entry.
        /// </summary>
        public static string BuildRawKey(string mappingName, string serverId, Guid remoteItemId)
            => $"{mappingName}/raw/{serverId}/{remoteItemId}";

        /// <summary>
        /// Tries to parse a federation path into its components.
        /// </summary>
        public static bool TryParsePath(
            string path,
            out string mappingName,
            out string? providerName,
            out string? providerId,
            out string? rawServerId,
            out Guid? rawRemoteItemId)
        {
            mappingName = string.Empty;
            providerName = null;
            providerId = null;
            rawServerId = null;
            rawRemoteItemId = null;

            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            const string prefix = "federation://";
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var rest = path.Substring(prefix.Length);
            var firstSlash = rest.IndexOf('/');
            if (firstSlash <= 0)
            {
                return false;
            }

            mappingName = rest.Substring(0, firstSlash);
            var remainder = rest.Substring(firstSlash + 1);

            if (remainder.StartsWith("raw/", StringComparison.OrdinalIgnoreCase))
            {
                var rawParts = remainder.Substring(4).Split('/', 2);
                if (rawParts.Length != 2)
                {
                    return false;
                }

                rawServerId = rawParts[0];
                var identity = rawParts[1].Split(":split:", 2, StringSplitOptions.None);
                if ((identity.Length == 2 && !Guid.TryParseExact(identity[1], "N", out _)) || !Guid.TryParse(identity[0], out var rawId))
                {
                    return false;
                }

                rawRemoteItemId = rawId;
                return true;
            }

            var colon = remainder.IndexOf(':');
            if (colon <= 0)
            {
                return false;
            }

            providerName = remainder.Substring(0, colon);
            providerId = remainder.Substring(colon + 1);
            return true;
        }

        private static bool IsRawKey(string key)
            => key.Contains("/raw/", StringComparison.OrdinalIgnoreCase);

        private FederatedCacheEntry CreateEntry(
            string key,
            string mappingName,
            string itemType,
            BaseItemDto remoteItem,
            string serverId,
            Guid remoteItemId,
            int serverPriority)
        {
            var entry = new FederatedCacheEntry
            {
                Key = key,
                MappingName = mappingName,
                ItemType = itemType,
                PrimarySourceIndex = 0,
                LastRefreshedUtc = DateTime.UtcNow
            };
            entry.AddSource(serverId, remoteItemId, serverPriority);
            entry.UpdateFromRemote(remoteItem, serverId, remoteItemId, serverPriority);
            return entry;
        }

        private static byte[] SerializeSnapshot(CachePayload snapshot, Stream destination)
        {
            using var digest = SHA256.Create();
            using var stream = new CryptoStream(destination, digest, CryptoStreamMode.Write, leaveOpen: true);
            JsonSerializer.Serialize(stream, snapshot, CacheJsonOptions);
            stream.FlushFinalBlock();
            return digest.Hash!;
        }

        private void RestoreEntries(List<FederatedCacheEntry> entries)
        {
            _entries.Clear();
            _remoteIndex.Clear();

            // Share common strings for the lifetime of this catalog only.
            var common = new Dictionary<string, string>(StringComparer.Ordinal);
            string Shared(string value)
            {
                if (value == null || value.Length > 128) return value!;
                if (common.TryGetValue(value, out var stored)) return stored;
                if (common.Count < 1024) common.Add(value, value);
                return value;
            }

            // Normal snapshots have one row per key and one owner per source.
            // Preserve disk order for the edition migration that follows. Only
            // legacy/conflicting records need the previous stable tie-break sort.
            foreach (var entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.Key)) throw new JsonException("Missing federation cache entry key");
                entry.MappingName = Shared(entry.MappingName);
                entry.ItemType = Shared(entry.ItemType);
                // Iterate the private, freshly deserialized row before publishing it.
                foreach (var source in entry.Sources)
                {
                    source.ServerId = Shared(source.ServerId);
                    if (!_remoteIndex.TryAdd((source.ServerId, source.RemoteItemId), entry.Key))
                    {
                        RestoreConflictingEntries(entries);
                        return;
                    }
                }
                if (!_entries.TryAdd(entry.Key, entry))
                {
                    RestoreConflictingEntries(entries);
                    return;
                }
            }
        }

        private void RestoreConflictingEntries(List<FederatedCacheEntry> entries)
        {
            _entries.Clear();
            _remoteIndex.Clear();
            foreach (var entry in entries.OrderBy(e => e.LastRefreshedUtc).ThenBy(e => e.Key, StringComparer.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(entry.Key)) throw new JsonException("Missing federation cache entry key");
                _entries[entry.Key] = entry;
                IndexSources(entry);
            }
        }

        private void LoadFromDisk()
        {
            if (string.IsNullOrEmpty(_cacheFilePath))
            {
                return;
            }

            try
            {
                if (!File.Exists(_cacheFilePath))
                {
                    // A restart between quarantine and the first save isn't a clean install.
                    var dir = Path.GetDirectoryName(Path.GetFullPath(_cacheFilePath))!;
                    _recoveryPending = File.Exists(ProgressPath) || (Directory.Exists(dir)
                        && Directory.EnumerateFiles(dir, Path.GetFileName(_cacheFilePath) + ".corrupt-*").Any());
                    return;
                }

                // Hash the same bytes we parse. Never reopen a potentially replaced
                // file to generate the fingerprint used by replay receipts.
                CachePayload? payload;
                using (var file = File.OpenRead(_cacheFilePath))
                {
                    payload = ReadProgress(file);
                    if (payload == null)
                    {
                        using var sha = SHA256.Create();
                        using var reader = new CryptoStream(file, sha, CryptoStreamMode.Read);
                        payload = JsonSerializer.Deserialize<CachePayload>(reader, CacheJsonOptions);
                        _baseFingerprint = _savedFingerprint = sha.Hash;
                    }
                }
                if (payload?.Entries == null)
                {
                    throw new JsonException("Missing federation cache entries");
                }

                // Playback validates exact server/item membership through this
                // index. Restoring only _entries made every persisted stream
                // return 404 after restart until its peer synced successfully.
                // Rebuild all sources, including fallback servers, before use.
                RestoreEntries(payload.Entries);

                if (payload.ProgressSplits != null)
                {
                    foreach (var pair in payload.ProgressSplits) _progressSplits[pair.Key] = pair.Value;
                    Interlocked.Increment(ref _splitRevision);
                }
                RestoreReceipts();
                foreach (var entry in payload.Entries) SeparateEditions(entry);

                _pendingRemovals.Clear();
                foreach (var pair in payload.PendingRemovals ?? new Dictionary<string, PendingRemoval>())
                {
                    if (pair.Value?.Missing != null)
                    {
                        _pendingRemovals[pair.Key] = pair.Value;
                    }
                }

                _aliases.Clear();
                foreach (var pair in payload.Aliases ?? new Dictionary<string, string>())
                {
                    _aliases[pair.Key] = pair.Value;
                }

                _syncIndexes.Clear();
                foreach (var pair in payload.SyncIndexes ?? new Dictionary<string, SyncIndexSnapshot>())
                {
                    if (pair.Value?.Items != null)
                    {
                        _syncIndexes[pair.Key] = pair.Value;
                    }
                }

                _lastRefreshUtc = _savedRefreshUtc = payload.LastRefreshUtc;
                _recoveryPending = _invalidDelta || payload.RecoveryPending;
                _logger.LogInformation("[Federation] Loaded {Count} cache entries from {Path}", _entries.Count, _cacheFilePath);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Federation] Failed to load cache from {Path}; moving it aside and starting empty", _cacheFilePath);
                _recoveryPending = true;
                Clear();
                try
                {
                    // Keep the bad file for inspection; the next save would otherwise overwrite it.
                    File.Move(_cacheFilePath, _cacheFilePath + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture), true);
                }
                catch (Exception moveEx)
                {
                    _logger.LogError(moveEx, "[Federation] Could not move unreadable cache file aside");
                }
            }
        }

        private static readonly JsonSerializerOptions CacheJsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false
        };

        private class CachePayload
        {
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
            public bool RecoveryPending { get; set; }

            public DateTime LastRefreshUtc { get; set; }

            public required List<FederatedCacheEntry> Entries { get; set; }

            public Dictionary<string, ProgressSplit>? ProgressSplits { get; set; }

            public Dictionary<string, SyncIndexSnapshot>? SyncIndexes { get; set; }

            public Dictionary<string, string>? Aliases { get; set; }

            public Dictionary<string, PendingRemoval>? PendingRemovals { get; set; }
        }
    }

    /// <summary>
    /// One entry in the federation cache. May represent multiple remote sources (deduped).
    /// Mutations are guarded by an internal lock; readers should use the snapshot accessors.
    /// </summary>
    public class FederatedCacheEntry
    {
        private readonly object _sync = new();

        /// <summary>
        /// Cache key (mapping/provider:id or mapping/raw/server/remoteId).
        /// </summary>
        public string Key { get; set; } = string.Empty;

        /// <summary>
        /// Mapping name this entry belongs to.
        /// </summary>
        public string MappingName { get; set; } = string.Empty;

        /// <summary>
        /// Item type (Movie / Series / Episode / Audio / etc.).
        /// </summary>
        public string ItemType { get; set; } = "Movie";

        /// <summary>
        /// The list of remote sources that provide this item. Do not enumerate directly
        /// from consumers; use <see cref="GetSourcesSnapshot"/> for thread-safe reads.
        /// </summary>
        public List<FederatedSource> Sources { get; set; } = new();

        /// <summary>
        /// Index into <see cref="Sources"/> of the primary source.
        /// </summary>
        public int PrimarySourceIndex { get; set; }

        /// <summary>
        /// Cached metadata snapshot.
        /// </summary>
        public FederatedItemMetadata Metadata { get; set; } = new();

        /// <summary>
        /// Last refreshed UTC.
        /// </summary>
        public DateTime LastRefreshedUtc { get; set; }

        /// <summary>
        /// The federation path for this entry (built from Key).
        /// </summary>
        public string FederationPath => "federation://" + Key;

        /// <summary>
        /// Cache key of the entry this one nests under (Season under Series, Episode
        /// under Season). Null for top-level entries (Movie, Series).
        /// </summary>
        public string? ParentKey { get; set; }

        // Legacy hidden cards remain hidden when a different cut splits out.
        public string? SplitFromKey { get; set; }

        // The surviving card, not its new sibling, owns the old mixed user data.
        public DateTime? ProgressSplitUtc { get; set; }

        // A prune alone is not a split. Keep one aggregate only on the living
        // card so a journal ahead of this cache can verify a replay by removal.
        [JsonInclude]
        internal FederationItemCache.ProgressSplit? ProgressPrunes { get; private set; }

        internal bool ConfirmPruneReplay(FederatedCacheEntry snapshot, FederationItemCache.ProgressSplit? ordinary,
            Func<bool> publish)
        {
            lock (_sync)
            {
                if (ProgressPrunes != snapshot.ProgressPrunes || !Sources.SequenceEqual(snapshot.Sources)
                    || !publish()) return false;
                // The proven split now owns its departures. Keep only unrelated
                // prunes, so a subsequent repair cannot count those copies twice.
                ProgressPrunes = ordinary;
                return true;
            }
        }

        /// <summary>
        /// Captures metadata ownership for the next daily check. No proof
        /// is recorded for an ambiguous, linked or incompletely imported item.
        /// </summary>
        internal long ImportStamp(string serverId, Guid remoteItemId)
        {
            lock (_sync)
            {
                return Sources.Count == 1 && PrimarySourceIndex == 0
                    && Sources[0].ServerId == serverId && Sources[0].RemoteItemId == remoteItemId
                    && string.IsNullOrEmpty(Sources[0].LinkedRevision)
                    && !string.IsNullOrWhiteSpace(Metadata.Name)
                    && ProgressSplitUtc == null && ProgressPrunes == null
                    ? LastRefreshedUtc.Ticks : 0;
            }
        }

        /// <summary>
        /// Checks source membership while holding the entry lock.
        /// </summary>
        internal bool HasSource(string serverId, Guid remoteItemId)
        {
            // The unchanged-index path only needs membership, not a copied list.
            lock (_sync)
            {
                foreach (var source in Sources)
                    if (source.ServerId == serverId && source.RemoteItemId == remoteItemId) return true;
                return false;
            }
        }

        internal int SourceCount
        {
            get { lock (_sync) return Sources.Count; }
        }

        internal bool HasRemoteId(Guid id)
        {
            lock (_sync)
            {
                foreach (var source in Sources)
                    if (source.RemoteItemId == id) return true;
                return false;
            }
        }

        internal bool CollectRemoteIds(string serverId, HashSet<Guid> ids, HashSet<Guid>? except, Func<string, Guid, bool>? moved)
        {
            lock (_sync)
            {
                var repair = Sources.Count == 0;
                foreach (var source in Sources)
                {
                    if (source.ServerId != serverId) continue;
                    if (except?.Contains(source.RemoteItemId) != true) ids.Add(source.RemoteItemId);
                    if (moved != null && moved(Key, source.RemoteItemId)) repair = true;
                }
                return repair;
            }
        }

        internal void CollectServerIds(HashSet<string> ids)
        {
            lock (_sync)
            {
                foreach (var source in Sources)
                    if (!string.IsNullOrEmpty(source.ServerId)) ids.Add(source.ServerId);
            }
        }

        internal FederatedSource? SingleSource()
        {
            lock (_sync) return Sources.Count == 1 ? Sources[0] : null;
        }

        internal bool ContainsSource(FederatedSource source)
        {
            lock (_sync) return Sources.Contains(source);
        }

        public FederatedSource[] GetSourcesSnapshot()
        {
            lock (_sync)
            {
                return Sources.ToArray();
            }
        }

        /// <summary>
        /// Gets the primary source, or null when the entry has no sources.
        /// </summary>
        public FederatedSource? GetPrimarySource()
        {
            lock (_sync)
            {
                return Sources.Count > 0 ? Sources[Math.Min(PrimarySourceIndex, Sources.Count - 1)] : null;
            }
        }

        /// <summary>
        /// Resolves a source product's native id for one exact source. Legacy
        /// cache snapshots stored one id on the merged item; that fallback is
        /// safe for a single source, or when its deterministic Plex Guid proves
        /// that the id belongs to this source.
        /// </summary>
        public string? GetNativeId(FederatedSource source)
        {
            if (!string.IsNullOrWhiteSpace(source.NativeId))
            {
                return source.NativeId;
            }

            var legacy = Metadata.RemoteNativeId;
            return legacy != null
                && (SourceCount == 1 || ExternalItemIds.PlexRatingKeyToGuid(legacy) == source.RemoteItemId)
                ? legacy
                : null;
        }

        /// <summary>Records a native id on the exact source it came from.</summary>
        public void SetNativeId(string serverId, Guid remoteItemId, string nativeId)
        {
            lock (_sync)
            {
                var source = Sources.FirstOrDefault(s => s.ServerId == serverId && s.RemoteItemId == remoteItemId);
                if (source == null)
                {
                    return;
                }

                source.NativeId = nativeId;
                if (ReferenceEquals(source, GetPrimarySource()))
                {
                    Metadata.RemoteNativeId = nativeId;
                }
            }
        }

        /// <summary>
        /// Adds or updates a remote source.
        /// </summary>
        public void AddSource(string serverId, Guid remoteItemId, int serverPriority)
        {
            lock (_sync)
            {
                var existing = Sources.FirstOrDefault(s => s.ServerId == serverId && s.RemoteItemId == remoteItemId);
                if (existing != null)
                {
                    if (existing.Priority != serverPriority)
                    {
                        existing.Priority = serverPriority;
                        ReSortSources();
                    }

                    return;
                }

                Sources.Add(new FederatedSource
                {
                    ServerId = serverId,
                    RemoteItemId = remoteItemId,
                    Priority = serverPriority
                });

                ReSortSources();
            }
        }

        /// <summary>
        /// Removes sources for the given server whose remote item id is not in
        /// <paramref name="keepRemoteItemIds"/>. Returns the number removed.
        /// </summary>
        public int RemoveSourcesNotIn(string serverId, IReadOnlyCollection<Guid> keepRemoteItemIds)
            => PruneSources(serverId, id => !keepRemoteItemIds.Contains(id));

        internal int PruneSources(string serverId, Func<Guid, bool> remove)
        {
            lock (_sync)
            {
                HashSet<FederatedSource>? removed = null;
                foreach (var source in Sources)
                    if (source.ServerId == serverId && remove(source.RemoteItemId))
                        (removed ??= new()).Add(source);
                if (removed == null) return 0;
                var kept = new List<FederatedSource>(Sources.Count - removed.Count);
                foreach (var source in Sources)
                    if (!removed.Contains(source)) kept.Add(source);
                Sources = kept;
                if (Sources.Count != 0 && ItemType is ("Movie" or "Episode"))
                {
                    var prunes = ProgressPrunes ?? new FederationItemCache.ProgressSplit(ItemType, default);
                    foreach (var source in removed) prunes = prunes.Depart(serverId, source.RemoteItemId);
                    ProgressPrunes = prunes;
                }
                if (PrimarySourceIndex >= Sources.Count)
                {
                    PrimarySourceIndex = 0;
                }

                return removed.Count;
            }
        }

        /// <summary>
        /// Removes sources for the given server whose remote item id is in
        /// <paramref name="remoteItemIds"/>. Returns the number removed.
        /// </summary>
        public int RemoveSources(string serverId, ICollection<Guid> remoteItemIds)
        {
            lock (_sync)
            {
                var before = Sources.Count;
                Sources = Sources
                    .Where(s => !(s.ServerId == serverId && remoteItemIds.Contains(s.RemoteItemId)))
                    .ToList();
                if (PrimarySourceIndex >= Sources.Count)
                {
                    PrimarySourceIndex = 0;
                }

                return before - Sources.Count;
            }
        }

        /// <summary>
        /// Updates the metadata snapshot from a remote item, prioritizing the primary source.
        /// </summary>
        public void UpdateFromRemote(BaseItemDto remoteItem, string serverId, Guid remoteItemId, int serverPriority)
        {
            lock (_sync)
            {
                var source = Sources.FirstOrDefault(s => s.ServerId == serverId && s.RemoteItemId == remoteItemId);
                if (source != null)
                {
                    if (remoteItem.ImageTags != null)
                        source.PrimaryImageTag = remoteItem.ImageTags.GetValueOrDefault(ImageType.Primary);

                    // Playback decisions must stay bound to the exact source. A
                    // deduplicated title can be a small H.264 copy on one server
                    // and a 4K HEVC remux on another; merged item metadata cannot
                    // safely describe both.
                    var mediaSource = remoteItem.MediaSources?.FirstOrDefault();
                    source.LinkedRevision = remoteItem.Etag is { Length: 71 } etag && etag.StartsWith("linked:", StringComparison.Ordinal)
                        && etag.AsSpan(7).IndexOfAnyExcept("0123456789ABCDEF") < 0 ? etag[7..] : null;
                    source.PrimaryImageAspectRatio = remoteItem.PrimaryImageAspectRatio;
                    // Empty is an observed unrated file; null is a pre-edition cache row.
                    source.OfficialRating = remoteItem.OfficialRating ?? string.Empty;
                    source.ProviderIds = remoteItem.ProviderIds;
                    source.TimelineName = ItemType is "Movie" or "Episode" ? EditionIdentity.Title(remoteItem) : remoteItem.Name ?? remoteItem.OriginalTitle;
                    source.RecoveryIdentity = PlaybackRecoveryIdentity.From(remoteItem, ItemType);
                    // Refreshes may retain old codec hints. A missing original or
                    // chapter list must instead retire the previous timeline.
                    source.OriginalChapters = ChapterTimeline.Capture(remoteItem, ItemType, source);
                    source.Container = mediaSource?.Container ?? remoteItem.Container ?? source.Container;
                    if (mediaSource?.Size is > 0) source.Size = mediaSource.Size;
                    var streamRate = remoteItem.MediaStreams?.Where(stream => stream.BitRate > 0)
                        .Sum(stream => (long)stream.BitRate!.Value);
                    if (mediaSource?.Bitrate is > 0) source.Bitrate = mediaSource.Bitrate;
                    else if (streamRate > 0) source.Bitrate = (int)Math.Min(int.MaxValue, streamRate.Value);
                    // Zero means the peer could not determine a duration. Keep the
                    // last known duration for the client's playback timeline.
                    if (EditionIdentity.Duration(remoteItem) is > 0 and var duration)
                    {
                        source.RunTimeTicks = duration;
                    }
                    // Sparse refreshes may keep playback hints, but those old
                    // tracks must not authorize destructive quality cleanup.
                    source.MediaStreams = remoteItem.MediaStreams?.ToArray() ?? source.MediaStreams;
                    source.HasCurrentMediaStreams = ItemType is "Movie" or "Episode"
                        && (remoteItem.Id == Guid.Empty || remoteItem.Id == remoteItemId)
                        && remoteItem.MediaStreams is { Length: > 0 } && remoteItem.MediaSources is not { Length: > 1 };
                }

                var isPrimary = Sources.Count <= 1
                    || (Sources.Count > PrimarySourceIndex
                        && Sources[PrimarySourceIndex].ServerId == serverId
                        && Sources[PrimarySourceIndex].RemoteItemId == remoteItemId);

                if (!isPrimary && !string.IsNullOrEmpty(Metadata.Name))
                {
                    return;
                }

                Metadata.Name = source?.TimelineName ?? remoteItem.Name ?? Metadata.Name;
                Metadata.Overview = remoteItem.Overview ?? Metadata.Overview;
                Metadata.ProductionYear = remoteItem.ProductionYear ?? Metadata.ProductionYear;
                Metadata.PremiereDate = remoteItem.PremiereDate ?? Metadata.PremiereDate;
                Metadata.CommunityRating = remoteItem.CommunityRating ?? Metadata.CommunityRating;
                Metadata.OfficialRating = remoteItem.OfficialRating ?? Metadata.OfficialRating;
                if (EditionIdentity.Duration(remoteItem) is > 0 and var runtime)
                {
                    Metadata.RunTimeTicks = runtime;
                }
                Metadata.Container = remoteItem.Container ?? Metadata.Container;
                Metadata.MediaStreams = remoteItem.MediaStreams ?? Metadata.MediaStreams;
                Metadata.SeriesName = remoteItem.SeriesName ?? Metadata.SeriesName;
                Metadata.IndexNumber = remoteItem.IndexNumber ?? Metadata.IndexNumber;
                Metadata.IndexNumberEnd = remoteItem.IndexNumberEnd;
                Metadata.ParentIndexNumber = remoteItem.ParentIndexNumber ?? Metadata.ParentIndexNumber;
                Metadata.Album = remoteItem.Album ?? Metadata.Album;
                Metadata.AlbumArtist = remoteItem.AlbumArtist ?? Metadata.AlbumArtist;
                Metadata.Genres = remoteItem.Genres ?? Metadata.Genres;
                Metadata.Tags = remoteItem.Tags ?? Metadata.Tags;
                Metadata.Studios = remoteItem.Studios?.Select(s => s.Name ?? string.Empty).ToArray() ?? Metadata.Studios;
                Metadata.Artists = remoteItem.Artists != null ? remoteItem.Artists.ToArray() : Metadata.Artists;
                Metadata.OriginalTitle = remoteItem.OriginalTitle ?? Metadata.OriginalTitle;
                Metadata.ProviderIds = remoteItem.ProviderIds ?? Metadata.ProviderIds;
                if (remoteItem.ImageTags != null)
                    Metadata.PrimaryImageTag = remoteItem.ImageTags.GetValueOrDefault(ImageType.Primary);
                Metadata.People = remoteItem.People != null
                    ? remoteItem.People.Select(p => new FederatedPerson
                    {
                        Name = p.Name ?? string.Empty,
                        Role = p.Role,
                        Type = p.Type.ToString()
                    }).ToList()
                    : Metadata.People;
                LastRefreshedUtc = DateTime.UtcNow;
            }
        }

        /// <summary>
        /// Creates a detached copy safe for serialization while the entry is mutated.
        /// </summary>
        public FederatedCacheEntry Snapshot()
        {
            lock (_sync)
            {
                return new FederatedCacheEntry
                {
                    Key = Key,
                    MappingName = MappingName,
                    ItemType = ItemType,
                    Sources = Sources.ToList(),
                    PrimarySourceIndex = PrimarySourceIndex,
                    Metadata = Metadata,
                    LastRefreshedUtc = LastRefreshedUtc,
                    SplitFromKey = SplitFromKey,
                    ProgressSplitUtc = ProgressSplitUtc,
                    ProgressPrunes = ProgressPrunes,
                    ParentKey = ParentKey
                };
            }
        }

        internal void MergeExactSources(IEnumerable<FederatedSource> sources, bool replace)
        {
            lock (_sync)
            {
                foreach (var source in sources)
                {
                    int i = Sources.FindIndex(s => s.ServerId == source.ServerId && s.RemoteItemId == source.RemoteItemId);
                    if (i < 0) Sources.Add(source);
                    else if (replace) Sources[i] = source;
                }
                ReSortSources();
            }
        }

        private void ReSortSources()
        {
            if (Sources.Count > 1) Sources = Sources.OrderBy(s => s.Priority).ThenBy(s => s.ServerId).ToList();
            PrimarySourceIndex = 0;
        }
    }

    // Store only the portable fields. A native ChapterInfo can carry a private
    // image path, a tag, and other properties that do not belong to this server.
    internal sealed record ChapterPoint(long Start, string Name);

    internal sealed record ChapterTimeline(string Copy, long Bytes, long Duration, string Cut, ChapterPoint[] Points)
    {
        internal static ChapterTimeline? Capture(BaseItemDto item, string kind, FederatedSource source)
        {
            if (item.Chapters is not { Count: > 0 and <= FederationChapters.MaxPerItem } chapters
                || kind is not ("Movie" or "Episode") || item.Type.ToString() != kind
                || item.Id == Guid.Empty || item.Id != source.RemoteItemId
                || string.IsNullOrWhiteSpace(source.ServerId) || source.LinkedRevision != null
                || item.MediaSourceCount is > 1 || item.MediaSources is not [var original]
                || !Guid.TryParse(original.Id, out var originalId) || originalId != item.Id
                || original.Size is not > 0 || item.RunTimeTicks is not > 0 || original.RunTimeTicks != item.RunTimeTicks
                || WatchProgressIdentity.Edition(item.Name, item.OriginalTitle, original.Name) is not { } cut)
                return null;

            var points = new ChapterPoint[chapters.Count];
            long previous = -1;
            for (var i = 0; i < points.Length; i++)
            {
                var chapter = chapters[i];
                if (chapter == null || chapter.StartPositionTicks <= previous || chapter.StartPositionTicks >= item.RunTimeTicks)
                    return null;
                previous = chapter.StartPositionTicks;
                points[i] = new(previous, FederationChapters.CleanName(chapter.Name) ?? $"Chapter {i + 1}");
            }
            return new(SourceCandidateFactory.Key(source), original.Size.Value, item.RunTimeTicks.Value, cut, points);
        }
    }

    /// <summary>
    /// One remote source for a federated item.
    /// </summary>
    public class FederatedSource
    {
        public PlaybackRecoveryIdentity? RecoveryIdentity { get; set; }

        /// <summary>Opaque linked-original revision, scoped to this copy, not the merged title.</summary>
        public string? LinkedRevision { get; set; }

        /// <summary>Exact source title used with duration and tracks to reject differing cuts.</summary>
        public string? TimelineName { get; set; }

        public double? PrimaryImageAspectRatio { get; set; }

        public string? OfficialRating { get; set; }

        public Dictionary<string, string>? ProviderIds { get; set; }
        /// <summary>Gets or sets this exact external source's native item id.</summary>
        public string? NativeId { get; set; }

        /// <summary>Gets or sets this exact source's current primary-image tag.</summary>
        public string? PrimaryImageTag { get; set; }

        /// <summary>Gets or sets this exact source's media container.</summary>
        public string? Container { get; set; }

        /// <summary>Gets or sets this exact source's file size.</summary>
        public long? Size { get; set; }

        /// <summary>Gets or sets this exact source's aggregate bitrate.</summary>
        public int? Bitrate { get; set; }

        /// <summary>Gets or sets this exact source's runtime.</summary>
        public long? RunTimeTicks { get; set; }

        /// <summary>Gets or sets codec and resolution data for this exact source.</summary>
        public MediaStream[]? MediaStreams { get; set; }

        // Legacy cache rows have no proof of a current single-copy stream list.
        [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        internal bool HasCurrentMediaStreams { get; set; }

        [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        internal ChapterTimeline? OriginalChapters { get; set; }

        public string ServerId { get; set; } = string.Empty;

        public Guid RemoteItemId { get; set; }

        public int Priority { get; set; }
    }

    /// <summary>
    /// Serializable metadata snapshot for a federated item.
    /// </summary>
    public class FederatedItemMetadata
    {
        public string Name { get; set; } = string.Empty;

        public string? Overview { get; set; }

        public int? ProductionYear { get; set; }

        public DateTime? PremiereDate { get; set; }

        public float? CommunityRating { get; set; }

        public string? OfficialRating { get; set; }

        public long? RunTimeTicks { get; set; }

        /// <summary>
        /// Gets or sets the media container reported by the remote (e.g. "mkv").
        /// Stamped onto the materialized item so Jellyfin can certify direct play
        /// without first probing the remote URL.
        /// </summary>
        public string? Container { get; set; }

        /// <summary>
        /// Gets or sets the remote's real per-stream codec/resolution/audio/subtitle
        /// data (video/audio/subtitle tracks), stamped onto the materialized item so
        /// Jellyfin's own client-compatibility check can certify direct play without
        /// falling back to a live probe over the WAN link on every play - see
        /// FederationLibraryManager.MaterializeItem.
        /// </summary>
        public MediaStream[]? MediaStreams { get; set; }

        public string? SeriesName { get; set; }

        public int? IndexNumber { get; set; }

        public int? IndexNumberEnd { get; set; }

        public int? ParentIndexNumber { get; set; }

        public string? Album { get; set; }

        public string? AlbumArtist { get; set; }

        public string[]? Genres { get; set; }

        public string[]? Tags { get; set; }

        public string[]? Studios { get; set; }

        public string[]? Artists { get; set; }

        public string? OriginalTitle { get; set; }

        public Dictionary<string, string>? ProviderIds { get; set; }

        /// <summary>
        /// Gets or sets the primary source's current poster identity. For Plex
        /// this is its timestamped <c>thumb</c> path, which lets persistence
        /// distinguish an unchanged poster from one the Plex owner replaced.
        /// </summary>
        public string? PrimaryImageTag { get; set; }

        public List<FederatedPerson>? People { get; set; }

        /// <summary>
        /// Gets or sets the source server's own native id for this item, when it
        /// isn't a Guid the way a Jellyfin item id is - specifically a Plex
        /// <c>ratingKey</c>. Needed because a federated item's
        /// <see cref="FederatedSource.RemoteItemId"/> is a Guid, and the Guid a
        /// Plex item gets is *derived* from its ratingKey (see
        /// <c>PlexApiClient.RatingKeyToGuid</c>) and therefore can't be reversed
        /// back into one. Kept here so the stream path can ask Plex for the
        /// item's current file location at play time rather than caching a part
        /// id that a library re-scan on their end would silently invalidate.
        /// Null for Jellyfin-sourced items, which need no such mapping.
        /// </summary>
        public string? RemoteNativeId { get; set; }
    }

    /// <summary>
    /// Serializable person record.
    /// </summary>
    public class FederatedPerson
    {
        public string Name { get; set; } = string.Empty;

        public string? Role { get; set; }

        public string? Type { get; set; }
    }

    /// <summary>
    /// What one friend's catalog index said about one library and item type
    /// at the last complete sync. See FederationSyncService's index sync.
    /// </summary>
    public class SyncIndexSnapshot
    {
        /// <summary>Receiver settings the stored results depend on; a change discards them.</summary>
        public string Context { get; set; } = string.Empty;

        /// <summary>Last full detail fetch. Daily reviews never advance this timestamp.</summary>
        public DateTime FullRefreshUtc { get; set; }

        /// <summary>Last daily review which had to fetch details for uncertain entries.</summary>
        public DateTime? ReviewedUtc { get; set; }

        public Dictionary<Guid, SyncIndexItem> Items { get; set; } = new();
    }

    public class SyncIndexItem
    {
        /// <summary>The friend's hash of the title as it was last fetched.</summary>
        public string H { get; set; } = string.Empty;

        /// <summary>Local refresh timestamp at import. Absent in old snapshots and for ambiguous copies.</summary>
        [JsonPropertyName("T")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public long ImportTicks { get; set; }

        /// <summary>The title was fetched and deliberately not imported (filtered or not owned).</summary>
        public bool Skip { get; set; }

        /// <summary>An episode's remote season, which its import also marks as present.</summary>
        public Guid? Season { get; set; }

        /// <summary>An episode's remote series; a changed series refetches its episodes.</summary>
        public Guid? Series { get; set; }
    }

    /// <summary>
    /// Titles a friend no longer listed at its last complete sync. A title is
    /// removed only when it is missing twice in a row; a large removal waits for
    /// the admin (see FederationSyncService.PruneSafelyAsync).
    /// </summary>
    public class PendingRemoval
    {
        public HashSet<Guid> Missing { get; set; } = new();

        /// <summary>How many titles a held removal would take away; 0 when nothing is held.</summary>
        public int HeldCount { get; set; }

        public DateTime? HeldSinceUtc { get; set; }

        public bool Approved { get; set; }
    }
}
