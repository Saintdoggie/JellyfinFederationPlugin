using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using Jellyfin.Database.Implementations;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Reconciles the Jellyfin library database with the federation cache after a
    /// sync: creates virtual items for new cache entries and removes items whose
    /// cache entries are gone. Runs per mapping under the mapping's provisioned
    /// library folder.
    /// </summary>
    public partial class FederationItemPersistenceService
    {
        /// <summary>
        /// The item kinds local-dedup compares against - everything this plugin can
        /// federate and that carries provider ids. See the comment in
        /// <see cref="CollectServerWideLocalProviderIds"/> for why the query must name
        /// them rather than enumerate the library unrestricted.
        /// </summary>
        private static readonly Jellyfin.Data.Enums.BaseItemKind[] DedupCandidateKinds =
        {
            Jellyfin.Data.Enums.BaseItemKind.Movie,
            Jellyfin.Data.Enums.BaseItemKind.Series,
            Jellyfin.Data.Enums.BaseItemKind.Season,
            Jellyfin.Data.Enums.BaseItemKind.Episode,
            Jellyfin.Data.Enums.BaseItemKind.Video,
            Jellyfin.Data.Enums.BaseItemKind.MusicVideo,
            Jellyfin.Data.Enums.BaseItemKind.Audio,
            Jellyfin.Data.Enums.BaseItemKind.MusicAlbum,
            Jellyfin.Data.Enums.BaseItemKind.BoxSet,
            Jellyfin.Data.Enums.BaseItemKind.Book
        };

        private readonly IDbContextFactory<JellyfinDbContext>? _database;
        private readonly ILibraryManager _libraryManager;
        private readonly IItemPersistenceService _itemPersistence;
        private readonly ILogger<FederationItemPersistenceService> _logger;
        private readonly FederationLibraryManager _federationManager;
        private readonly FederationVisibilityService? _visibility;
        private readonly WatchProgressService? _progress;
        private readonly FederationArtworkService? _artworkService;
        private readonly SemaphoreSlim _reconcileGate = new(1, 1);
        private long? _lastFolderScan;

        /// <summary>
        /// Initializes a new instance of the <see cref="FederationItemPersistenceService"/> class.
        /// </summary>
        public FederationItemPersistenceService(
            ILibraryManager libraryManager,
            ILogger<FederationItemPersistenceService> logger,
            FederationLibraryManager federationManager,
            IItemPersistenceService itemPersistence,
            FederationArtworkService? artworkService = null,
            FederationVisibilityService? visibility = null,
            WatchProgressService? progress = null,
            IDbContextFactory<JellyfinDbContext>? database = null,
            MediaBrowser.Controller.Session.ISessionManager? sessions = null)
        {
            _sessions = sessions;
            _database = database;
            _libraryManager = libraryManager;
            _itemPersistence = itemPersistence;
            _logger = logger;
            _federationManager = federationManager;
            _artworkService = artworkService;
            _visibility = visibility;
            _progress = progress;
        }

        // Unlike normal reconciliation, these callers also drop the cache or
        // remove the virtual folder. Get a durable snapshot before either step.
        internal async Task CheckpointMappingAsync(string name, CancellationToken token)
        {
            if (_progress == null) return;
            await _reconcileGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var folder = _libraryManager.GetUserRootFolder().Children.OfType<Folder>()
                    .FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
                if (folder != null && !_progress.Checkpoint(folder.GetRecursiveChildren()
                    .Where(i => FederationLibraryManager.GetFederationKey(i) != null), token))
                    throw new InvalidOperationException("Local watch progress could not be saved.");
            }
            finally { _reconcileGate.Release(); }
        }

        internal async Task ReconcileBeforeRemovalAsync(LibraryMapping mapping, CancellationToken token)
        {
            if (!await TryReconcileMappingAsync(mapping, token, false, false, false, checkpointedBeforeClear: true).ConfigureAwait(false)
                && _progress != null && _libraryManager.GetUserRootFolder().Children.OfType<Folder>()
                    .Any(f => string.Equals(f.Name, mapping.LocalLibraryName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Library removal stopped because reconciliation did not finish.");
        }

        /// <summary>
        /// Creates/removes persisted virtual items so the mapping's library folder
        /// mirrors the cache. Failures are logged; cancellation propagates.
        /// </summary>
        /// <param name="mapping">The mapping to reconcile.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <param name="forceRecreateNested">
        /// One-time migration flag (see <see cref="Configuration.PluginConfiguration.MigratedTieredCreationV3"/>):
        /// when true, every existing Series/Season/Episode item is deleted and
        /// recreated fresh, since anything created before the fix that stamps
        /// PresentationUniqueKey/SeriesPresentationUniqueKey won't have it set,
        /// making it undiscoverable from the show/season browsing pages.
        /// </param>
        /// <param name="sweepSyntheticSeasons">
        /// One-time migration flag (see <see cref="Configuration.PluginConfiguration.MigratedSeasonIndexV5"/>):
        /// when true, Season items that sit under a federated Series but carry no
        /// FederationKey are deleted. Those are duplicates Jellyfin's
        /// SeriesMetadataService created while federated seasons had no IndexNumber
        /// for it to match against.
        /// </param>
        /// <param name="forceRecreateAll">
        /// One-time migration flag (see <see cref="Configuration.PluginConfiguration.MigratedRemoteLocationV6"/>):
        /// when true, every existing federated item is deleted and recreated, because its
        /// CLR type changed (Episode -&gt; FederatedEpisode, Movie -&gt; FederatedMovie, ...)
        /// and item ids are derived from the CLR type. Movies/Audio/... are included here that
        /// <paramref name="forceRecreateNested"/> deliberately leaves out (they have no
        /// Series-matching mechanism).
        /// </param>
        public Task ReconcileMappingAsync(
            LibraryMapping mapping,
            CancellationToken cancellationToken = default,
            bool forceRecreateNested = false,
            bool sweepSyntheticSeasons = false,
            bool forceRecreateAll = false)
            => TryReconcileMappingAsync(mapping, cancellationToken, forceRecreateNested, sweepSyntheticSeasons, forceRecreateAll);

        // A better episode is not a replacement if normal reconciliation
        // would suppress its entire series or season. Use the same policy.
        internal bool CanAddReplacement(FederatedCacheEntry entry, PluginConfiguration config)
        {
            var folder = _libraryManager.GetUserRootFolder().Children.OfType<Folder>()
                .FirstOrDefault(f => string.Equals(f.Name, entry.MappingName, StringComparison.OrdinalIgnoreCase));
            if (folder == null || folder is CollectionFolder collection && !collection.GetPhysicalFolders().Any()) return false;
            if (entry.ParentKey == null) return entry.ItemType == "Movie";
            var keys = config.DedupProviderIds;
            var parent = _federationManager.Cache.GetEntryByKey(entry.ParentKey);
            if (entry.ItemType == "Episode")
            {
                // EpisodeUnion can display missing episodes under real parents,
                // but that alone is not a safe reason to delete a local file.
                // Require an exact, numbered season before altering the library.
                if (parent is not { ItemType: "Season", ParentKey: not null }
                    || parent.Metadata.IndexNumber is not >= 0 || parent.Metadata.IndexNumber != entry.Metadata.ParentIndexNumber
                    || parent.MappingName != entry.MappingName
                    || _federationManager.Cache.GetEntryByKey(parent.ParentKey) is not { ItemType: "Series" } show
                    || show.MappingName != entry.MappingName) return false;
            }
            return IsEntryValid(parent, keys, LocalProviderIdsForSync(keys),
                new HashSet<string>(config.HiddenFederatedItemIds, StringComparer.OrdinalIgnoreCase), ResolveOfflineServerIds(config));
        }

        // A scan alone does not materialize a shadow item. Offer the approved
        // replacements now, without running any reconciliation deletions,
        // unrelated restamps, network artwork requests or new downloads.
        internal async Task AddReplacementsAsync(IEnumerable<FederatedCacheEntry> entries, CancellationToken token)
        {
            ResetLocalMatchCache();
            foreach (var batch in entries.GroupBy(e => e.MappingName, StringComparer.OrdinalIgnoreCase))
            {
                var mapping = Plugin.Instance?.Configuration.LibraryMappings.FirstOrDefault(m => m.Enabled
                    && string.Equals(m.LocalLibraryName, batch.Key, StringComparison.OrdinalIgnoreCase));
                if (mapping == null) continue;
                var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in batch)
                {
                    var next = entry;
                    while (next != null && keys.Add(next.Key))
                        next = next.ParentKey == null ? null : _federationManager.Cache.GetEntryByKey(next.ParentKey);
                }
                await TryReconcileMappingAsync(mapping, token, false, false, false, keys).ConfigureAwait(false);
            }
        }

        private async Task<(Folder Library, Folder Parent)?> WaitForPhysicalFolderAsync(
            LibraryMapping mapping, Guid libraryId, CancellationToken token)
        {
            // The reconciliation gate serializes these requests. One scan
            // covers all new paths. A broken mount must not trigger a loop.
            if (_lastFolderScan.HasValue && System.Diagnostics.Stopwatch.GetElapsedTime(_lastFolderScan.Value) < TimeSpan.FromMinutes(1))
                return null;
            var root = LibraryProvisioningService.GetFederationRoot();
            if (string.IsNullOrEmpty(root) || !_libraryManager.GetVirtualFolders().Any(folder =>
                string.Equals(folder.Name, mapping.LocalLibraryName, StringComparison.OrdinalIgnoreCase)
                && LibraryProvisioningService.IsFederationFolder(folder, root))) return null;
            token.ThrowIfCancellationRequested();
            _lastFolderScan = System.Diagnostics.Stopwatch.GetTimestamp();
            _libraryManager.QueueLibraryScan();
            for (int attempt = 0; attempt < 20; attempt++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), token).ConfigureAwait(false);
                if (Plugin.Instance?.Configuration.LibraryMappings?.Any(m => m.Enabled && m.AutoProvision
                    && string.Equals(m.LocalLibraryName, mapping.LocalLibraryName, StringComparison.OrdinalIgnoreCase)) != true)
                    return null;
                var current = _libraryManager.GetUserRootFolder().Children.OfType<CollectionFolder>()
                    .FirstOrDefault(f => f.Id == libraryId && string.Equals(f.Name, mapping.LocalLibraryName, StringComparison.OrdinalIgnoreCase));
                if (current?.GetPhysicalFolders().FirstOrDefault() is Folder parent) return (current, parent);
            }
            return null;
        }

        // Best-effort callers keep the Task API; sync needs to distinguish a completed
        // reconciliation from a skipped or failed write before recording success.
        internal async Task<bool> TryReconcileMappingAsync(
            LibraryMapping mapping,
            CancellationToken cancellationToken,
            bool forceRecreateNested,
            bool sweepSyntheticSeasons,
            bool forceRecreateAll,
            IReadOnlySet<string>? additionsOnly = null,
            bool checkpointedBeforeClear = false)
        {
            await _reconcileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var root = _libraryManager.GetUserRootFolder();
                var libraryFolder = root.Children.OfType<Folder>()
                    .FirstOrDefault(f => string.Equals(f.Name, mapping.LocalLibraryName, StringComparison.OrdinalIgnoreCase));

                if (libraryFolder == null)
                {
                    _logger.LogDebug("[Federation] Library {Name} is not provisioned; skipping item persistence", mapping.LocalLibraryName);
                    return false;
                }

                var desired = _federationManager.GetEntriesForMapping(mapping.LocalLibraryName).ToList();

                // A Library (CollectionFolder) does not query its own children by
                // ParentId. Its Children/GetRecursiveChildren is overridden to union
                // the children of its *physical folders* - one real Folder row per
                // registered media path/location - found via PhysicalFolderIds. The
                // recursive browsing API filters the same way: by a TopParentId column
                // that must match one of those physical folder ids, not the library's
                // own id. Parenting an item directly to the library itself (as earlier
                // versions of this fix did) makes it invisible to both: it never shows
                // up in GetRecursiveChildren, and its own TopParentId (computed by
                // walking up to the nearest "top parent", which is the library itself)
                // never matches PhysicalFolderIds. Items must be parented to one of the
                // library's existing physical folders instead - any of them works,
                // since PhysicalFolderIds is a set and membership in any one counts.
                var itemParent = (libraryFolder as CollectionFolder)?.GetPhysicalFolders().FirstOrDefault() as Folder
                    ?? libraryFolder;

                if (libraryFolder is CollectionFolder && ReferenceEquals(itemParent, libraryFolder))
                {
                    // AddMediaPath alone does not register a physical folder
                    // when the original library had no local media. Wait for
                    // Jellyfin to register our newly attached shadow folder.
                    if (desired.Count == 0 || !mapping.Enabled || !mapping.AutoProvision
                        || await WaitForPhysicalFolderAsync(mapping, libraryFolder.Id, cancellationToken).ConfigureAwait(false)
                            is not { } ready)
                    {
                        _logger.LogWarning("[Federation] Waiting for a physical folder for {Name}. Retry after Jellyfin finishes scanning.",
                            mapping.LocalLibraryName);
                        return false;
                    }
                    (libraryFolder, itemParent) = ready;
                    desired = _federationManager.GetEntriesForMapping(mapping.LocalLibraryName).ToList();
                }

                // Friends' per-user rules, captured once for this pass: which local
                // users each item must be hidden from (see FederationVisibilityService).
                var visibility = _visibility?.TakeSnapshot(Plugin.Instance?.Configuration);

                var complete = true;

                List<BaseItem> allChildren;
                try
                {
                    allChildren = libraryFolder.GetRecursiveChildren().ToList();
                }
                catch (InvalidOperationException ex) when (additionsOnly == null && ex.Message.Contains("deserialize", StringComparison.OrdinalIgnoreCase))
                {
                    // Self-healing: 0.0.22-0.0.24 persisted items under plugin subclasses
                    // (FederatedMovie, FederatedSeries, ...) that no longer exist as of
                    // 0.0.27 (see MigratedStockTypesV8). Jellyfin's item repository can't
                    // resolve those rows' stored CLR type name back to a Type and throws -
                    // and that throw aborts the *entire* enumeration, not just the bad row,
                    // so every reconciliation of an affected library fails before it can
                    // even see what needs deleting. Purge them directly (bypassing
                    // deserialization) and retry once.
                    _logger.LogWarning(
                        ex,
                        "[Federation] {Name}: hit unrecoverable legacy item(s) while listing children; purging and retrying",
                        mapping.LocalLibraryName);

                    var purgedCount = PurgeUndeserializableDescendants(GetPhysicalFolders(libraryFolder));
                    _logger.LogWarning(
                        "[Federation] {Name}: purged {Count} unrecoverable legacy item(s) left over from an earlier plugin version",
                        mapping.LocalLibraryName,
                        purgedCount);

                    itemParent.Children = null;
                    allChildren = libraryFolder.GetRecursiveChildren().ToList();
                }

                _logger.LogInformation(
                    "[Federation] Debug {Name}: libraryFolder.Id={FolderId}, itemParent.Id={ParentId} (physical={IsPhysical}), allChildren={ChildCount}, withFederationKey={KeyCount}",
                    mapping.LocalLibraryName,
                    libraryFolder.Id,
                    itemParent.Id,
                    !ReferenceEquals(itemParent, libraryFolder),
                    allChildren.Count,
                    allChildren.Count(i => FederationLibraryManager.GetFederationKey(i) != null));

                _logger.LogInformation(
                    "[Federation] Debug {Name}: desired={DesiredCount} (Series={Series}, Season={Season}, Episode={Episode}, Movie={Movie}, Other={Other}), withParentKey={WithParentKey}",
                    mapping.LocalLibraryName,
                    desired.Count,
                    desired.Count(e => e.ItemType == "Series"),
                    desired.Count(e => e.ItemType == "Season"),
                    desired.Count(e => e.ItemType == "Episode"),
                    desired.Count(e => e.ItemType == "Movie"),
                    desired.Count(e => e.ItemType != "Series" && e.ItemType != "Season" && e.ItemType != "Episode" && e.ItemType != "Movie"),
                    desired.Count(e => e.ParentKey != null));

                // Self-healing migration: earlier plugin versions stamped a
                // "federation://" URI on item.Path. Jellyfin treated that as an
                // unrecognized/missing path and hid the items everywhere -
                // including from this exact dedup check - so every hourly sync
                // recreated a full duplicate set forever. Nothing this version
                // creates will ever match this pattern again, so sweep any
                // leftovers unconditionally; this becomes a no-op after the
                // first run on each upgraded server.
                var legacy = allChildren
                    .Where(i => additionsOnly == null && i.Path != null && i.Path.StartsWith("federation://", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (legacy.Count > 0 && _progress?.Checkpoint(legacy, cancellationToken) == false) return false;
                foreach (var stale in legacy)
                {
                    _libraryManager.DeleteItem(stale, new DeleteOptions { DeleteFileLocation = false });
                }

                if (legacy.Count > 0)
                {
                    _logger.LogInformation(
                        "[Federation] Removed {Count} legacy federation:// item(s) from {Name} (identity scheme migration)",
                        legacy.Count,
                        mapping.LocalLibraryName);
                }

                var existing = allChildren
                    .Except(legacy)
                    .Select(i => new { Item = i, Key = FederationLibraryManager.GetFederationKey(i) })
                    .Where(x => x.Key != null)
                    .ToList();
                var existingKeys = new HashSet<string>(existing.Select(x => x.Key!), StringComparer.OrdinalIgnoreCase);

                // One-time migration: drop existing Series/Season/Episode items from
                // existingKeys so the toCreate loop below treats them as new and
                // rebuilds them fresh (in proper tier order). Series are included
                // here (not just Season/Episode) because a Series created before
                // 0.0.16 never had PresentationUniqueKey explicitly set - Jellyfin's
                // fallback computation for that (CreatePresentationUniqueKey) only
                // matches the value now stamped on its Season/Episode children when
                // the library's "EnableAutomaticSeriesGrouping" option is off, which
                // this plugin has no way to verify, so the series needs the same
                // explicit stamp. Movies are untouched - they don't participate in
                // this Series-matching mechanism at all.
                var forcedRecreateKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (forceRecreateAll)
                {
                    // V6: every federated item's CLR type changed (Episode -> FederatedEpisode,
                    // Movie -> FederatedMovie, ...), and ids derive from the CLR type, so they
                    // all need rebuilding under the new types.
                    foreach (var x in existing)
                    {
                        forcedRecreateKeys.Add(x.Key!);
                    }

                    existingKeys.ExceptWith(forcedRecreateKeys);

                    if (forcedRecreateKeys.Count > 0)
                    {
                        _logger.LogInformation(
                            "[Federation] One-time migration: recreating all {Count} existing federated item(s) in {Name} under remapped (Remote LocationType) types",
                            forcedRecreateKeys.Count,
                            mapping.LocalLibraryName);
                    }
                }
                else if (forceRecreateNested)
                {
                    foreach (var x in existing)
                    {
                        if (x.Item is MediaBrowser.Controller.Entities.TV.Episode
                            or MediaBrowser.Controller.Entities.TV.Season
                            or MediaBrowser.Controller.Entities.TV.Series)
                        {
                            forcedRecreateKeys.Add(x.Key!);
                        }
                    }

                    existingKeys.ExceptWith(forcedRecreateKeys);

                    if (forcedRecreateKeys.Count > 0)
                    {
                        _logger.LogInformation(
                            "[Federation] One-time migration: recreating {Count} existing Series/Season/Episode item(s) in {Name} to set PresentationUniqueKey",
                            forcedRecreateKeys.Count,
                            mapping.LocalLibraryName);
                    }
                }

                // Content the user already owns locally (not federated in) - checked
                // by the same provider ids used to dedup across remote servers, so a
                // show that exists both on disk here and on a federated partner
                // doesn't get a second, episode-less shell created next to the real
                // one. Checked server-wide (not just this mapping's own library
                // folder) - a duplicate is just as real when the local copy lives in
                // a separate, non-federated library as when it shares this one.
                var config = Plugin.Instance?.Configuration;
                var dedupKeys = (config?.EnableDedup ?? true)
                    ? (config?.DedupProviderIds ?? new List<string>())
                    : new List<string>();
                var localProviderIds = LocalProviderIdsForSync(dedupKeys);
                var episodes = new EpisodeUnion(desired, allChildren, dedupKeys);

                // Offline servers (see FederationAvailabilityService): entries
                // whose every source server is currently unreachable are never
                // newly created, but items that already exist are KEPT. Deleting
                // them on every outage and recreating them on return churned
                // hundreds of items per flap (and lost watch state); the web
                // client already hides unavailable titles through the client
                // catalog's unavailableIds, so the library rows can stay put.
                // Only disabled or removed servers (removedServerIds) still
                // remove their items.
                var offlineServerIds = ResolveOfflineServerIds(config);
                var removedServerIds = ResolveDisabledServerIds(config);
                var hideOffline = offlineServerIds.Count > 0;

                // Admin-chosen local suppression list (see PluginConfiguration.
                // HiddenFederatedItemIds) - keyed on the same stable cache key as
                // dedup, folded into IsEntryValid/HasLocalMatch below so a hidden
                // entry is treated exactly like a local-dedup match: never created,
                // and removed if it already exists. Purely local; never touches the
                // cache or is communicated to the friend server.
                var hiddenKeys = new HashSet<string>(config?.HiddenFederatedItemIds ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
                _federationManager.Cache.GroupMovieCopies(mapping.LocalLibraryName, desired, hiddenKeys, dedupKeys.Count > 0);
                desired = desired.Select(e => _federationManager.Cache.GetEntryByKey(e.Key) ?? e).ToList();

                _logger.LogInformation(
                    "[Federation] Debug {Name}: localProviderIds collected={LocalProviderIdCount}, hiddenKeys={HiddenKeyCount}, offlineServers={OfflineCount} [{OfflineIds}]",
                    mapping.LocalLibraryName,
                    localProviderIds.Count,
                    hiddenKeys.Count,
                    offlineServerIds.Count,
                    string.Join(",", offlineServerIds));

                // Seasons/Episodes nest under a Series entry via ParentKey instead of
                // itemParent directly (see IsEntryValid). An entry is only safe to
                // create if it, and everything above it in the ParentKey chain, is
                // either already persisted or still in the cache and not itself a
                // local-dedup match - otherwise it would get a ParentId pointing at
                // an item that will never exist (parent skipped/removed).
                var toCreate = new List<(BaseItem Item, FederatedCacheEntry Entry, int Depth)>();
                var skipExisting = 0;
                var skipLocalMatch = 0;
                var skipHidden = 0;
                var skipOffline = 0;
                var skipOrphan = 0;
                var skipOrphanNoParentEntry = 0;
                var localMatchSamples = new List<string>();
                var orphanSamples = new List<string>();
                foreach (var e in desired)
                {
                    if (additionsOnly != null && (!additionsOnly.Contains(e.Key)
                        || !IsEntryValid(e, dedupKeys, localProviderIds, hiddenKeys, offlineServerIds))) continue;
                    if (existingKeys.Contains(e.Key))
                    {
                        skipExisting++;
                        continue;
                    }

                    if (IsHidden(e, hiddenKeys))
                    {
                        skipHidden++;
                        continue;
                    }

                    if (hideOffline && IsEntryOffline(e, offlineServerIds))
                    {
                        skipOffline++;
                        continue;
                    }

                    if (episodes.Covered(e.Key) || HasLocalMatch(e, dedupKeys, localProviderIds))
                    {
                        skipLocalMatch++;
                        if (localMatchSamples.Count < 5)
                        {
                            localMatchSamples.Add($"{e.ItemType}:{e.Metadata.Name}");
                        }

                        continue;
                    }

                    FederatedCacheEntry? parentEntry = null;
                    var depth = 0;
                    if (e.ParentKey != null)
                    {
                        parentEntry = _federationManager.Cache.GetEntryByKey(e.ParentKey);
                        if (!IsEntryValid(parentEntry, dedupKeys, localProviderIds, hiddenKeys, offlineServerIds))
                        {
                            skipOrphan++;
                            if (parentEntry == null)
                            {
                                skipOrphanNoParentEntry++;
                            }

                            if (orphanSamples.Count < 5)
                            {
                                orphanSamples.Add($"{e.ItemType}:{e.Metadata.Name} (parentKey={e.ParentKey}, parentFound={parentEntry != null})");
                            }

                            continue;
                        }

                        var walk = parentEntry;
                        while (walk != null)
                        {
                            depth++;
                            walk = walk.ParentKey != null ? _federationManager.Cache.GetEntryByKey(walk.ParentKey) : null;
                        }
                    }

                    var item = _federationManager.MaterializeItem(e);
                    if (visibility != null)
                    {
                        item.Tags = FederationLibraryManager.ComposeTags(item.Tags, FederationLibraryManager.GetServerNameFromTags(item.Tags), visibility.HiddenTags(e));
                    }

                    item.ParentId = parentEntry != null ? _federationManager.ComputeItemId(parentEntry) : itemParent.Id;
                    episodes.Attach(item, e, item.ParentId);
                    toCreate.Add((item, e, depth));
                }

                _logger.LogInformation(
                    "[Federation] Debug {Name}: skipExisting={SkipExisting}, skipHidden={SkipHidden}, skipOffline={SkipOffline}, skipLocalMatch={SkipLocalMatch} [{LocalMatchSamples}], skipOrphan={SkipOrphan} (noParentEntry={NoParentEntry}) [{OrphanSamples}], willCreate={WillCreate} (byDepth={ByDepth})",
                    mapping.LocalLibraryName,
                    skipExisting,
                    skipHidden,
                    skipOffline,
                    skipLocalMatch,
                    string.Join(" | ", localMatchSamples),
                    skipOrphan,
                    skipOrphanNoParentEntry,
                    string.Join(" | ", orphanSamples),
                    toCreate.Count,
                    string.Join(", ", toCreate.GroupBy(x => x.Depth).OrderBy(g => g.Key).Select(g => $"{g.Key}:{g.Count()}")));

                // Never delete or mutate pre-existing items on the cleanup path.
                if (additionsOnly != null) existing.Clear();

                // Retroactively remove federated items that duplicate content the
                // user already owns locally (added by earlier plugin versions before
                // this dedup check existed, or left behind by a config change), and
                // cascade that removal down to their Seasons/Episodes so nothing is
                // left pointing at a deleted parent. Items on temporarily offline
                // servers are deliberately NOT removed here (see offlineServerIds
                // above); only items whose servers were disabled are.
                // Defer a local duplicate while a player still resolves its
                // virtual id. Never defer a removal for an access change.
                var playing = _sessions?.Sessions.Select(s => s.NowPlayingItem?.Id)
                    .OfType<Guid>().ToHashSet();
                bool CanDefer(BaseItem item, string key) => item is MediaBrowser.Controller.Entities.Movies.Movie
                    && !forcedRecreateKeys.Contains(key)
                    && IsEntryValid(_federationManager.Cache.GetEntryByKey(key), [], localProviderIds, hiddenKeys, removedServerIds);
                var toDelete = existing
                    .Where(x => !IsEntryValid(_federationManager.Cache.GetEntryByKey(x.Key!), dedupKeys, localProviderIds, hiddenKeys, removedServerIds)
                        || episodes.Covered(x.Key!) || forcedRecreateKeys.Contains(x.Key!))
                    .Where(x => playing?.Contains(x.Item.Id) != true || !CanDefer(x.Item, x.Key!))
                    .Select(x => x.Item)
                    .ToList();
                var hideExisting = hideOffline
                    ? existing.Count(x => IsEntryOffline(_federationManager.Cache.GetEntryByKey(x.Key!), offlineServerIds))
                    : 0;

                _logger.LogInformation(
                    "[Federation] Debug {Name}: existing(federated)={ExistingCount}, toDelete={ToDeleteCount}, hideExisting={HideExisting} (already-materialized offline titles are kept; skipOffline only counts not-yet-created)",
                    mapping.LocalLibraryName,
                    existing.Count,
                    toDelete.Count,
                    hideExisting);

                if (toDelete.Count > 0 && _federationManager.Cache.DestructiveReconcileBlocked)
                {
                    _logger.LogError(
                        "[Federation] Skipping deletion of {Count} federated item(s) in {Name}: the cache failed to load and has not been repopulated by a sync yet",
                        toDelete.Count,
                        mapping.LocalLibraryName);
                    toDelete.Clear();
                }

                // Do not reinterpret mixed timelines as safe after ClearMapping
                // has stripped their evidence. The pre-clear snapshot is authoritative.
                if (!checkpointedBeforeClear && toDelete.Count > 0 && _progress?.Checkpoint(toDelete, cancellationToken) == false) return false;
                var deletedIds = new HashSet<Guid>();
                foreach (var stale in toDelete)
                {
                    if (stale is MediaBrowser.Controller.Entities.Movies.Movie
                        && _sessions?.Sessions.Any(s => s.NowPlayingItem?.Id == stale.Id) == true
                        && FederationLibraryManager.GetFederationKey(stale) is { } key && CanDefer(stale, key))
                        continue;
                    _libraryManager.DeleteItem(stale, new DeleteOptions { DeleteFileLocation = false });
                    deletedIds.Add(stale.Id);
                }

                // Reconciliation creates and deletes but has never updated an item in
                // place, so the stream URL stamped on an item was effectively frozen at
                // creation time. That is what made switching a server to Proxy mode look
                // like it did nothing: item.Path still held the Direct URL built when the
                // item was created, and Jellyfin serves that stored path as a *static*
                // media source alongside the one this plugin builds fresh - with the
                // stale entry first, so clients play it and none of Proxy's resumable
                // relay is ever involved. The same freeze applies after a server changes
                // address or mints a new API key.
                //
                // Restamped in place rather than by delete-and-recreate (the tool every
                // earlier migration reached for) specifically because deleting an item
                // discards its watch progress, and there is no reason to lose a resume
                // point over a URL change.
                var restamped = new List<BaseItem>();
                var existingSeasonIds = existing.Where(x => !deletedIds.Contains(x.Item.Id)
                        && x.Item is MediaBrowser.Controller.Entities.TV.Episode { IsVirtualItem: false }
                        && _federationManager.Cache.GetEntryByKey(x.Key!) is { ItemType: "Episode" } ep
                        && FirstEnabledSource(ep, config, offlineServerIds) != null)
                    .Select(x => x.Item.ParentId).ToHashSet();
                var artworkCandidates = new List<(BaseItem Item, FederatedCacheEntry Entry)>();
                await foreach (var (x, streamPage) in ReconcileStreams.Pages(existing,
                    row => !deletedIds.Contains(row.Item.Id) && row.Item is Video or MediaBrowser.Controller.Entities.Audio.Audio
                        ? row.Item.Id : (Guid?)null,
                    _database == null ? null : (ids, token) => ReconcileStreams.ReadAsync(_database, ids, token),
                    _logger, cancellationToken).ConfigureAwait(false))
                {
                    if (deletedIds.Contains(x.Item.Id))
                    {
                        continue;
                    }

                    var entry = _federationManager.Cache.GetEntryByKey(x.Key!);
                    if (entry == null) continue;
                    artworkCandidates.Add((x.Item, entry));
                    var sourceMetadataChanged = ApplySourceMetadata(x.Item, entry.Metadata, includeRuntime: !FederationLibraryManager.IsStreamableType(entry.ItemType));

                    // An item whose parent changed is moved in place, never recreated,
                    // so its play state stays. This happens when a library's type is
                    // changed (songs synced as "Audio" stayed outside the albums that
                    // a later "MusicAlbum" sync created), with the same parent rule as
                    // for new items above.
                    var parentEntry = entry.ParentKey != null ? _federationManager.Cache.GetEntryByKey(entry.ParentKey) : null;
                    var expectedParent = parentEntry != null ? _federationManager.ComputeItemId(parentEntry) : itemParent.Id;
                    if (entry.ItemType is "Episode" or "Season")
                    {
                        var series = parentEntry?.ParentKey is { } key ? _federationManager.Cache.GetEntryByKey(key) : null;
                        sourceMetadataChanged |= episodes.Attach(x.Item, entry, expectedParent,
                            series == null ? null : _federationManager.ComputeItemId(series));
                    }
                    else if (x.Item.ParentId != expectedParent)
                    {
                        x.Item.ParentId = expectedParent;
                        if (x.Item is MediaBrowser.Controller.Entities.Audio.Audio song)
                        {
                            song.Album = entry.Metadata.Album;
                        }

                        sourceMetadataChanged = true;
                    }
                    var playable = SourceForRestamp(entry, config, offlineServerIds);
                    sourceMetadataChanged |= RestoreSeason(x.Item, playable, existingSeasonIds);
                    var copyChanged = false;
                    if (playable != null)
                    {
                        var remoteId = playable.RemoteItemId.ToString();
                        var tags = FederationLibraryManager.AppendServerTag(x.Item.Tags ?? Array.Empty<string>(), _federationManager.GetServer(playable.ServerId)?.Name);
                        copyChanged = x.Item.GetProviderId("FederationSource") != playable.ServerId
                            || x.Item.GetProviderId("FederationRemoteId") != remoteId;
                        if (copyChanged || !(x.Item.Tags ?? Array.Empty<string>()).SequenceEqual(tags))
                        {
                            x.Item.SetProviderId("FederationSource", playable.ServerId);
                            x.Item.SetProviderId("FederationRemoteId", remoteId);
                            x.Item.Tags = tags;
                            sourceMetadataChanged = true;
                        }
                    }
                    else if (entry.GetSourcesSnapshot().Select(src => _federationManager.GetServer(src.ServerId)).FirstOrDefault(FlexPrivacy.IsFlex) is { } privateSource)
                    {
                        // Even an offline Flex entry may retain a v0.0.232 source-name tag.
                        var tags = FederationLibraryManager.AppendServerTag(x.Item.Tags, privateSource.Name);
                        if (!(x.Item.Tags ?? Array.Empty<string>()).SequenceEqual(tags))
                        {
                            x.Item.Tags = tags;
                            sourceMetadataChanged = true;
                        }
                    }
                    // Who this title is hidden from. Applied to every item type
                    // (a hidden series hides its seasons/episodes through Jellyfin's
                    // inherited-tag filter) and regardless of whether the source is
                    // online, since offline titles stay listed.
                    if (visibility != null)
                    {
                        var tagsNow = x.Item.Tags ?? Array.Empty<string>();
                        var visibilityTags = FederationLibraryManager.ComposeTags(
                            tagsNow,
                            FederationLibraryManager.GetServerNameFromTags(tagsNow),
                            visibility.HiddenTags(entry));
                        if (!tagsNow.SequenceEqual(visibilityTags))
                        {
                            x.Item.Tags = visibilityTags;
                            sourceMetadataChanged = true;
                        }
                    }

                    if (!FederationLibraryManager.IsStreamableType(entry.ItemType))
                    {
                        if (sourceMetadataChanged) restamped.Add(x.Item);
                        continue;
                    }

                    // Switching a server off has to actually stop its titles playing.
                    // The dynamic provider already refuses to serve a source for a
                    // disabled server, but Jellyfin independently exposes whatever is
                    // stamped on item.Path as a *static* source, so a stale URL kept
                    // the title playing straight from a server the admin had just
                    // turned off - silently contradicting what the switch claims to do.
                    //
                    // Resolved against every source in priority order rather than just
                    // GetPrimarySource(), because sources are ordered by Priority alone
                    // and never re-ordered by enabled state. On a deduped entry - the
                    // same title matched across servers, which is the whole point of
                    // dedup - the primary can be switched off while another server
                    // still serves it. Keying off the primary alone would blank the
                    // path and remove the Play button from an item that is perfectly
                    // playable elsewhere, breaking exactly the redundancy dedup exists
                    // to provide. The dynamic provider already picks the first enabled
                    // source this way; this keeps the stamped path consistent with it.
                    var changed = sourceMetadataChanged;
                    if (x.Item.Size != playable?.Size)
                    {
                        x.Item.Size = playable?.Size;
                        changed = true;
                    }

                    // The duration/container shown on an item (grid badge, detail page,
                    // and - via item.RunTimeTicks as GetMediaSources' last-resort
                    // fallback when a live remote fetch fails - occasionally the actual
                    // playback bar) is stamped once at creation from whatever the cache
                    // held that sync and, unlike Path below, was never refreshed after
                    // that. The cache's own copy does get corrected on every sync (see
                    // UpdateFromRemote), so a bad value from one flaky sync - or from
                    // before some earlier fix - stayed wrong on the materialized item
                    // forever with no self-healing path. This is exactly what "the
                    // playbar shows the wrong length" turned out to be: not a live
                    // per-play miscalculation, but a stale value frozen in at creation
                    // time. Comparing and restamping it here, the same way Path already
                    // self-heals below, fixes it going forward without a full
                    // delete/recreate - so watch progress on the item is preserved.
                    var media = FederationLibraryManager.MediaForSource(entry, playable);
                    // Preserve a duration Jellyfin probed for this very file,
                    // but never carry the previous copy's duration across a switch.
                    if (playable != null && x.Item.RunTimeTicks != media.Runtime
                        && (media.Runtime.HasValue || copyChanged || x.Item.RunTimeTicks == entry.Metadata.RunTimeTicks))
                    {
                        x.Item.RunTimeTicks = media.Runtime;
                        changed = true;
                    }

                    // Self-heals items whose Name was overwritten by a local metadata
                    // provider's bad "identify" match before LockedFields below existed
                    // to stop it (see FederationLibraryManager.MaterializeItem) - the
                    // cache's own copy is always the source of truth, unaffected by
                    // anything Jellyfin's local scrapers do.
                    if (!string.IsNullOrEmpty(entry.Metadata.Name) && !string.Equals(x.Item.Name, entry.Metadata.Name, StringComparison.Ordinal))
                    {
                        x.Item.Name = entry.Metadata.Name;
                        changed = true;
                    }

                    // Backfill the constant "Federated" filter tag onto items
                    // materialized before it existed, via the same in-place
                    // restamp path (no delete/recreate, so watch progress is
                    // preserved). Items created from 0.0.117 on already carry it
                    // through AppendServerTag, so this is a no-op for them; the
                    // existing per-server tag (if any) is preserved as-is.
                    var currentTags = x.Item.Tags ?? Array.Empty<string>();
                    if (!currentTags.Contains(FederationLibraryManager.FederationTagName, StringComparer.OrdinalIgnoreCase))
                    {
                        x.Item.Tags = FederationLibraryManager.AppendServerTag(
                            currentTags,
                            FederationLibraryManager.GetServerNameFromTags(currentTags));
                        changed = true;
                    }

                    // One-time backfill for items created before this locking existed -
                    // only when not already fully set, so this doesn't re-save on every
                    // sync once it's already been backfilled.
                    if (!FederationLibraryManager.LockedMetadataFields.All(x.Item.LockedFields.Contains))
                    {
                        x.Item.LockedFields = FederationLibraryManager.LockedMetadataFields;
                        changed = true;
                    }

                    // Recheck the actual stored stream records on every pass. A
                    // transient outage must never erase the last usable tracks.
                    if (playable == null || !offlineServerIds.Contains(playable.ServerId))
                    {
                        var cachedStreams = media.Streams ?? Array.Empty<MediaStream>();
                        var matches = streamPage != null && x.Item is Video or MediaBrowser.Controller.Entities.Audio.Audio
                            ? ReconcileStreams.Same(streamPage[x.Item.Id], cachedStreams)
                            : System.Text.Json.JsonSerializer.Serialize(x.Item.GetMediaStreams())
                                .Equals(System.Text.Json.JsonSerializer.Serialize(cachedStreams), StringComparison.Ordinal);
                        if (!matches) _federationManager.TryPersistSelectedStreams(x.Item, cachedStreams);
                    }

                    if (x.Item.Container != media.Container)
                    {
                        x.Item.Container = media.Container;
                        changed = true;
                    }

                    // Only when no source has an enabled home does the title genuinely
                    // have nowhere to play from. Clearing the path leaves Jellyfin with
                    // a placeholder source and no Play button, which is the intended
                    // meaning of "disabled"; a URL is stamped back automatically on the
                    // first sync after any of its servers is re-enabled.
                    if (playable == null)
                    {
                        if (!string.IsNullOrEmpty(x.Item.Path))
                        {
                            x.Item.Path = null;
                            changed = true;
                        }

                        if (changed)
                        {
                            restamped.Add(x.Item);
                        }

                        continue;
                    }

                    // BuildStaticPath now evaluates every configured user rule for
                    // this exact item. A broad rule that allows it no longer removes
                    // the Play button from everyone; a genuinely user-dependent item
                    // still gets no shared static path and relies on the per-request
                    // provider source.
                    var expected = _federationManager.BuildStaticPath(entry, playable);
                    if (string.IsNullOrEmpty(expected))
                    {
                        if (!string.IsNullOrEmpty(x.Item.Path))
                        {
                            x.Item.Path = null;
                            changed = true;
                        }
                    }
                    else if (!_federationManager.IsStoredStaticPathCurrent(x.Item.Path, expected, FederationLibraryManager.StaticPathRefreshMargin))
                    {
                        x.Item.Path = expected;
                        changed = true;
                    }

                    if (changed)
                    {
                        restamped.Add(x.Item);
                    }
                }

                if (restamped.Count > 0)
                {
                    var skipped = await SaveRestampsAsync(restamped, batch => _libraryManager.UpdateItemsAsync(
                        batch, itemParent, ItemUpdateType.MetadataEdit, cancellationToken), cancellationToken).ConfigureAwait(false);
                    if (skipped.Count > 0)
                    {
                        complete = false;
                        artworkCandidates.RemoveAll(x => skipped.Contains(x.Item.Id));
                        _logger.LogWarning("[Federation] Deferred {Count} stale item references until the next reconciliation", skipped.Count);
                    }

                    _logger.LogInformation(
                        "[Federation] Refreshed the stored stream URL and/or duration on {Count} item(s) in {Name}; watch progress preserved",
                        restamped.Count - skipped.Count,
                        mapping.LocalLibraryName);
                }

                if (toCreate.Count > 0)
                {
                    // Created tier-by-tier (Series/Movies, then Seasons, then Episodes)
                    // rather than in one flat batch. ParentId itself doesn't need this -
                    // ids are deterministic hashes, computable before the parent is
                    // persisted - but Jellyfin derives each item's AncestorIds (a
                    // separate, indexed column the show-navigation endpoints query
                    // against, distinct from the raw ParentId walk GetRecursiveChildren
                    // below uses) from its parent's own AncestorIds *at save time*. If a
                    // child is saved in the same batch before its parent has actually
                    // been persisted, Jellyfin has nothing to derive from and the child's
                    // ancestry ends up incomplete - invisible to ancestor-based queries
                    // even though it's still a normal row reachable by ParentId. This bit
                    // the plugin once before (see the 0.0.6 changelog); nothing here
                    // proves it's the same failure again, but it's the same shape.
                    foreach (var tier in toCreate.GroupBy(x => x.Depth).OrderBy(g => g.Key))
                    {
                        var tierList = tier.ToList();
                        _libraryManager.CreateItems(tierList.Select(x => x.Item).ToList(), itemParent, cancellationToken);

                        // Only safe now that CreateItems has actually persisted this
                        // tier's BaseItems rows - MediaStreamInfos has a foreign key on
                        // them, so saving any earlier (e.g. inside MaterializeItem, before
                        // any tier is created) always fails.
                        foreach (var (item, entry, _) in tierList)
                        {
                            artworkCandidates.Add((item, entry));
                            if (FederationLibraryManager.IsStreamableType(entry.ItemType))
                                _federationManager.TryPersistMediaStreams(item, entry);
                            var people = FederationLibraryManager.ToPersonInfos(entry);
                            if (people.Count > 0)
                            {
                                _libraryManager.UpdatePeople(item, people);
                            }
                        }
                    }

                    itemParent.Children = null;
                }

                // Includes reachability-only reconciliations with no creations.
                _progress?.Schedule();
                if (additionsOnly != null) return true;
                if (_artworkService != null && artworkCandidates.Count > 0)
                {
                    var artworkUpdated = new List<BaseItem>();
                    // Cover hints never merge titles. Include identified copies which
                    // are already owned locally and lack a separate imported card.
                    var covers = new MoviePosterIndex(desired.Where(e => !hiddenKeys.Contains(e.Key)));
                    // Only allocate workers for active downloads. A slow batch
                    // must not create a waiting task for every title in a library.
                    await Parallel.ForEachAsync(_artworkService.PreparePostersAsync(artworkCandidates, cancellationToken),
                        new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
                        async (candidate, token) =>
                        {
                            if (await _artworkService.SyncPrimaryImageAsync(candidate.Item, candidate.Entry, covers, token).ConfigureAwait(false))
                            {
                                lock (artworkUpdated) artworkUpdated.Add(candidate.Item);
                            }
                        }).ConfigureAwait(false);
                    if (artworkUpdated.Count > 0)
                    {
                        await _libraryManager.UpdateItemsAsync(
                            artworkUpdated,
                            itemParent,
                            ItemUpdateType.MetadataEdit,
                            cancellationToken).ConfigureAwait(false);
                        _logger.LogInformation(
                            "[Federation] Refreshed {Count} source-controlled poster(s) in {Name}",
                            artworkUpdated.Count,
                            mapping.LocalLibraryName);
                    }
                }

                // Runs after creation so the federated seasons above are back in
                // place and have re-adopted their episodes; anything still parented
                // to a duplicate at this point is unexpected, so those are left alone
                // and logged rather than deleted with their children.
                if (sweepSyntheticSeasons)
                {
                    itemParent.Children = null;
                    var current = libraryFolder.GetRecursiveChildren().ToList();
                    var federatedSeriesIds = new HashSet<Guid>(current
                        .Where(i => i is MediaBrowser.Controller.Entities.TV.Series
                            && FederationLibraryManager.GetFederationKey(i) != null)
                        .Select(i => i.Id));

                    var duplicates = current
                        .OfType<MediaBrowser.Controller.Entities.TV.Season>()
                        .Where(s => FederationLibraryManager.GetFederationKey(s) == null
                            && (federatedSeriesIds.Contains(s.ParentId) || federatedSeriesIds.Contains(s.SeriesId)))
                        .ToList();

                    var removed = 0;
                    var skipped = 0;
                    foreach (var dupe in duplicates)
                    {
                        if (dupe.GetRecursiveChildren().Count > 0)
                        {
                            skipped++;
                            continue;
                        }

                        _libraryManager.DeleteItem(dupe, new DeleteOptions { DeleteFileLocation = false });
                        removed++;
                    }

                    if (duplicates.Count > 0)
                    {
                        _logger.LogInformation(
                            "[Federation] One-time migration: removed {Removed} duplicate season(s) auto-created by Jellyfin under federated series in {Name} ({Skipped} skipped for still having children)",
                            removed,
                            mapping.LocalLibraryName,
                            skipped);
                    }
                }

                _logger.LogInformation(
                    "[Federation] Reconciled library {Name}: {Created} item(s) created, {Deleted} removed, {Total} total",
                    mapping.LocalLibraryName,
                    toCreate.Count,
                    deletedIds.Count,
                    desired.Count);

                await EnsureArtistsAsync(desired, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (complete && _artworkService != null)
                    PublishCovers(LibraryCovers.Count(mapping.LocalLibraryName, artworkCandidates));
                return complete;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Federation] Failed to reconcile library items for {Name}", mapping.LocalLibraryName);
                return false;
            }
            finally
            {
                _reconcileGate.Release();
            }
        }

        /// <summary>
        /// Returns the highest-priority source of <paramref name="entry"/> whose server
        /// is still enabled, or null when none is - meaning the title genuinely has
        /// nowhere left to play from and its stamped path should be cleared.
        /// <para>
        /// Deliberately not <c>GetPrimarySource()</c>. Sources are ordered by Priority
        /// and never re-ordered by enabled state, so on a deduped entry (the same title
        /// matched across several servers) the primary can be switched off while another
        /// server still serves it. Treating that as "nowhere to play" would strip the
        /// Play button from an item that is perfectly playable elsewhere - breaking the
        /// exact redundancy dedup exists to provide.
        /// </para>
        /// </summary>
        internal static FederatedSource? FirstEnabledSource(
            FederatedCacheEntry entry,
            PluginConfiguration? config,
            HashSet<string>? offlineServerIds = null)
        {
            // One copy needs no list, source array, sorting, or speed ranking.
            if (config?.RemoteServers is not { Count: > 0 } servers) return null;
            if (entry.SingleSource() is { } only)
            {
                if (offlineServerIds?.Contains(only.ServerId) == true) return null;
                foreach (var server in servers)
                    if (string.Equals(server.Id, only.ServerId, StringComparison.OrdinalIgnoreCase))
                        return server.Enabled ? only : null;
                return null;
            }

            var playable = new List<(FederatedSource Source, RemoteServer Server)>();
            foreach (var candidate in entry.GetSourcesSnapshot())
            {
                var candidateServer = config?.RemoteServers?.FirstOrDefault(s =>
                    string.Equals(s.Id, candidate.ServerId, StringComparison.OrdinalIgnoreCase));
                if (candidateServer == null || !candidateServer.Enabled)
                {
                    continue;
                }

                if (offlineServerIds != null && offlineServerIds.Contains(candidate.ServerId))
                {
                    continue;
                }

                playable.Add((candidate, candidateServer));
            }

            if (playable.Count == 0)
            {
                return null;
            }

            // Flex accounts are a fallback, not competitors on speed or quality.
            if (playable.Any(p => p.Server.Kind != ServerKind.JellyfinAccount))
                playable.RemoveAll(p => p.Server.Kind == ServerKind.JellyfinAccount);

            if (config?.SmartSourceSelection == true && playable.Count > 1)
            {
                return SmartChoice(entry, playable, config) ?? playable[0].Source;
            }

            return PreferFasterStart(playable) ?? playable[0].Source;
        }

        // Reachability controls which cards are visible and which live copy wins.
        // An outage must not turn a saved episode into a pathless placeholder.
        // BuildStaticPath still rechecks access for the selected source below.
        internal static FederatedSource? SourceForRestamp(FederatedCacheEntry entry, PluginConfiguration? config, HashSet<string> offline)
            => FirstEnabledSource(entry, config, offline) ?? (offline.Count > 0 ? FirstEnabledSource(entry, config) : null);

        internal static bool RestoreSeason(BaseItem item, FederatedSource? source, HashSet<Guid> populatedSeasons)
        {
            if (source == null || item is not MediaBrowser.Controller.Entities.TV.Season { IsVirtualItem: true }
                || !populatedSeasons.Contains(item.Id)) return false;
            item.IsVirtualItem = false;
            return true;
        }

        // A scan may remove a row or parent after GetRecursiveChildren. Isolate
        // failed SQLite FK transactions; never retry locks, cancellation or other errors.
        internal static async Task<HashSet<Guid>> SaveRestampsAsync(IReadOnlyList<BaseItem> items,
            Func<IReadOnlyList<BaseItem>, Task> save, CancellationToken token)
        {
            var skipped = new HashSet<Guid>();
            async Task Persist(BaseItem[] batch)
            {
                token.ThrowIfCancellationRequested();
                try { await save(batch).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException && skipped.Count < 32
                    && ex.GetBaseException().Message.Contains("SQLite Error 19: 'FOREIGN KEY constraint failed'", StringComparison.Ordinal))
                {
                    token.ThrowIfCancellationRequested();
                    if (batch.Length == 1) { skipped.Add(batch[0].Id); return; }
                    var middle = batch.Length / 2;
                    await Persist(batch[..middle]).ConfigureAwait(false);
                    await Persist(batch[middle..]).ConfigureAwait(false);
                }
            }

            foreach (var batch in items.Chunk(256)) await Persist(batch).ConfigureAwait(false);
            return skipped;
        }

        /// <summary>
        /// Remembers which copy each title last played from by default, so the smart
        /// choice needs a clear improvement before it changes (no flipping between
        /// servers on every speed sample). In memory only.
        /// </summary>
        internal static SourceSelectionMemory SmartSelectionMemory { get; } = new();

        /// <summary>
        /// The copy <see cref="SourceSelectionScorer"/> ranks first for an unknown
        /// device, using measured link speed, the link's cap and who may convert.
        /// Every caller of <see cref="FirstEnabledSource"/> gets this same answer, so
        /// the stored path, playback, labels and estimates cannot disagree.
        /// </summary>
        private static FederatedSource? SmartChoice(FederatedCacheEntry entry, List<(FederatedSource Source, RemoteServer Server)> playable, PluginConfiguration config)
        {
            var candidates = new List<SourceCandidate>(playable.Count);
            var byKey = new Dictionary<string, FederatedSource>(StringComparer.Ordinal);
            foreach (var (source, server) in playable)
            {
                var candidate = SourceCandidateFactory.FromCached(source, server, BandwidthOverride, config);
                if (byKey.TryAdd(candidate.Key, source))
                {
                    candidates.Add(candidate);
                }
            }

            var scope = "entry|" + entry.Key;
            var (currentKey, mayLeave) = SmartSelectionMemory.Current(scope);
            var selection = SourceSelectionScorer.Rank(candidates, ViewerDevice.Unknown, currentKey, mayLeave);
            if (selection.Chosen == null)
            {
                return null;
            }

            SmartSelectionMemory.Remember(scope, selection.Chosen.Candidate.Key, selection.Reason);
            return byKey[selection.Chosen.Candidate.Key];
        }

        /// <summary>
        /// Seam for the speed monitor, so the choice of source can use measured connection
        /// speeds without every caller carrying the monitor around (same pattern as
        /// <see cref="AvailabilityOverride"/>). Null leaves the priority order untouched.
        /// </summary>
        internal static WanBandwidthMonitor? BandwidthOverride { get; set; }

        /// <summary>
        /// Sources stay in priority order unless the first would take longer than
        /// <see cref="StartEstimator.StartBudgetSeconds"/> to start and another online
        /// source is clearly faster. Only measured sources can win: an unmeasured
        /// alternative is never preferred on a guess, and an unmeasured first source is
        /// never demoted.
        /// </summary>
        private static FederatedSource? PreferFasterStart(List<(FederatedSource Source, RemoteServer Server)> playable)
        {
            var monitor = BandwidthOverride;
            if (monitor == null || playable.Count < 2)
            {
                return null;
            }

            double? Projected((FederatedSource Source, RemoteServer Server) c)
                => monitor.ProjectedStartSeconds(c.Server, c.Source.Bitrate is > 0
                    ? c.Source.Bitrate
                    : c.Source.MediaStreams?.Where(s => s.BitRate is > 0).Sum(s => (long)s.BitRate!.Value));

            var first = Projected(playable[0]);
            if (first is not > StartEstimator.StartBudgetSeconds)
            {
                return null;
            }

            // Priority order among the sources that start within the budget...
            foreach (var candidate in playable.Skip(1))
            {
                var seconds = Projected(candidate);
                if (seconds <= StartEstimator.StartBudgetSeconds && seconds <= first * StartEstimator.SwitchImprovement)
                {
                    return candidate.Source;
                }
            }

            // ...and when none does, the quickest one, if it is clearly quicker.
            FederatedSource? quickest = null;
            var quickestSeconds = first.Value * StartEstimator.SwitchImprovement;
            foreach (var candidate in playable.Skip(1))
            {
                var seconds = Projected(candidate);
                if (seconds < quickestSeconds)
                {
                    quickest = candidate.Source;
                    quickestSeconds = seconds.Value;
                }
            }

            return quickest;
        }

        /// <summary>
        /// Sweeps every provisioned mapping's library folder for unrecoverable legacy
        /// items and deletes them, up front - before <see cref="ReconcileMappingAsync"/>
        /// or anything else touches them. <see cref="ReconcileMappingAsync"/> only
        /// discovers these reactively, by catching the deserialization failure that
        /// happens when it lists a library that has one; that leaves a window (this
        /// plugin's background startup sync waits several seconds before its first run)
        /// during which any other Jellyfin code path that enumerates the same folder
        /// first - the web UI browsing it, a native library scan, another plugin -
        /// would hit the same crash outside this plugin's control. Called synchronously
        /// from <see cref="FederationEntryPoint.StartAsync"/>, before that delay, so the
        /// purge has already happened by the time anything else gets a chance to run.
        /// </summary>
        /// <param name="mappings">The configured library mappings to sweep.</param>
        public void PurgeUndeserializableItemsAtStartup(IEnumerable<LibraryMapping> mappings)
        {
            Folder root;
            try
            {
                root = _libraryManager.GetUserRootFolder();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Federation] Startup purge sweep: could not resolve the root folder");
                return;
            }

            foreach (var mapping in mappings)
            {
                try
                {
                    var libraryFolder = root.Children.OfType<Folder>()
                        .FirstOrDefault(f => string.Equals(f.Name, mapping.LocalLibraryName, StringComparison.OrdinalIgnoreCase));
                    if (libraryFolder == null)
                    {
                        continue;
                    }

                    var purgedCount = PurgeUndeserializableDescendants(GetPhysicalFolders(libraryFolder));
                    if (purgedCount > 0)
                    {
                        _logger.LogWarning(
                            "[Federation] Startup sweep: purged {Count} unrecoverable legacy item(s) from {Name} left over from an earlier plugin version",
                            purgedCount,
                            mapping.LocalLibraryName);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[Federation] Startup purge sweep failed for {Name}", mapping.LocalLibraryName);
                }
            }
        }

        /// <summary>
        /// Resolves the real, physical Folder rows backing a library
        /// (<see cref="Configuration.LibraryMapping.LocalLibraryName"/>'s CollectionFolder
        /// is a virtual union of these - see the comment in
        /// <see cref="ReconcileMappingAsync"/>). Falls back to the library folder itself
        /// if it has none yet (not fully provisioned).
        /// </summary>
        private static List<Folder> GetPhysicalFolders(Folder libraryFolder)
        {
            var physicalFolders = (libraryFolder as CollectionFolder)?.GetPhysicalFolders().OfType<Folder>().ToList();
            return physicalFolders is { Count: > 0 } ? physicalFolders : new List<Folder> { libraryFolder };
        }

        /// <summary>
        /// Finds and deletes every descendant of <paramref name="physicalFolders"/> that
        /// Jellyfin's item repository can no longer deserialize (rows whose stored CLR
        /// type name no longer resolves to a type - see the migration comment at the
        /// call site). <see cref="IItemRepository.GetItemIdsList"/> only selects the Id
        /// column, so unlike <see cref="Folder.GetRecursiveChildren()"/> it cannot choke
        /// on a bad row; each id is then probed individually with
        /// <see cref="IItemRepository.RetrieveItem"/> so one bad row can't hide the rest,
        /// and the bad ones are deleted directly by id (also deserialization-free).
        /// </summary>
        private int PurgeUndeserializableDescendants(List<Folder> physicalFolders)
        {
            var allIds = BaseItem.ItemRepository.GetItemIdsList(new InternalItemsQuery
            {
                AncestorIds = physicalFolders.Select(f => f.Id).ToArray(),
                Recursive = true
            });

            var badIds = new List<Guid>();
            foreach (var id in allIds)
            {
                try
                {
                    BaseItem.ItemRepository.RetrieveItem(id);
                }
                catch (InvalidOperationException)
                {
                    badIds.Add(id);
                }
            }

            if (badIds.Count > 0)
            {
                _itemPersistence.DeleteItem(badIds);
            }

            return badIds.Count;
        }

        /// <summary>
        /// True if the entry, and everything above it in the ParentKey chain, is
        /// still present in the cache, none of them duplicates content the user
        /// already owns locally, and none of them is locally hidden (see
        /// <see cref="Configuration.PluginConfiguration.HiddenFederatedItemIds"/>).
        /// An entry with a missing/invalid ancestor is not safe to create (its
        /// ParentId would point at an item that will never exist) and not safe to
        /// leave persisted (its parent is about to be, or already was, removed) -
        /// the same reasoning applies to hiding a Series/Season: its children have
        /// nothing sensible to nest under once it's gone from local browsing, so
        /// they are hidden along with it.
        /// </summary>
        private bool IsEntryValid(FederatedCacheEntry? entry, List<string> dedupKeys, IReadOnlySet<string> localProviderIds, HashSet<string> hiddenKeys, HashSet<string>? offlineServerIds = null)
        {
            var depth = 0;
            while (entry != null)
            {
                if (depth++ > 16)
                {
                    return false;
                }

                if (IsHidden(entry, hiddenKeys))
                {
                    return false;
                }

                if (offlineServerIds != null && offlineServerIds.Count > 0 && IsEntryOffline(entry, offlineServerIds))
                {
                    return false;
                }

                if (HasLocalMatch(entry, dedupKeys, localProviderIds))
                {
                    return false;
                }

                if (entry.ParentKey == null)
                {
                    return true;
                }

                entry = _federationManager.Cache.GetEntryByKey(entry.ParentKey);
            }

            return false;
        }

        /// <summary>
        /// Collects provider ids (e.g. <c>imdb:tt1517268</c>) from every non-federated
        /// item on the whole server, not just this mapping's own library folder - a
        /// user's local copy of a movie is just as real a duplicate if it lives in a
        /// separate, ordinary library as if it happens to share the federated one.
        /// </summary>
        private readonly object _localIdsLock = new();
        private (DateTime At, string Signature, IReadOnlySet<string> Ids)? _localIdsMemo;

        /// <summary>
        /// Forgets the collected local provider ids, so the next reconciliation
        /// scans the server again. Called when a sync starts.
        /// </summary>
        public void ResetLocalMatchCache()
        {
            lock (_localIdsLock)
            {
                _localIdsMemo = null;
            }
        }

        /// <summary>
        /// The server-wide scan below, done once per sync instead of once per
        /// friend library: it loads every movie, series and episode on the server
        /// (several seconds for a large library), and its result cannot change
        /// while a sync only adds or removes federated items, which it skips.
        /// </summary>
        private IReadOnlySet<string> LocalProviderIdsForSync(List<string> dedupKeys)
        {
            var signature = string.Join("|", dedupKeys);
            lock (_localIdsLock)
            {
                if (_localIdsMemo is { } memo
                    && string.Equals(memo.Signature, signature, StringComparison.OrdinalIgnoreCase)
                    && DateTime.UtcNow - memo.At < TimeSpan.FromMinutes(10))
                {
                    return memo.Ids;
                }
            }

            var ids = CollectServerWideLocalProviderIds(dedupKeys);
            lock (_localIdsLock)
            {
                _localIdsMemo = (DateTime.UtcNow, signature, ids);
                _federationManager.Cache.LocalMovies = ids.Movies;
            }

            return ids;
        }

        private LocalMovieIndex CollectServerWideLocalProviderIds(List<string> dedupKeys)
        {
            var localProviderIds = new LocalMovieIndex();
            if (dedupKeys.Count == 0)
            {
                return localProviderIds;
            }

            IReadOnlyList<BaseItem> allItems;
            try
            {
                // Restricted to the kinds that can actually carry a provider id and be
                // duplicated. An unrestricted Recursive query walks every row in the
                // library, and Jellyfin keeps rows there that are not media at all -
                // including a built-in "PLACEHOLDER" row (id 0000...0001) that holds
                // UserData detached from deleted items and whose stored type resolves
                // to no CLR type. Deserializing the result set threw on that single
                // row, and because the throw aborts the whole enumeration, dedup was
                // silently skipped on every sync - which is exactly how a library ends
                // up showing every title twice, once local and once federated. Naming
                // the types both avoids that row and skips the thousands of
                // Person/Studio/Genre rows this never needed to load.
                allItems = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    Recursive = true,
                    IncludeItemTypes = DedupCandidateKinds
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Federation] Could not enumerate the server for local-dedup matching; dedup against locally-owned content will be skipped this cycle");
                return localProviderIds;
            }

            foreach (var item in allItems)
            {
                if (item.IsVirtualItem || FederationLibraryManager.GetFederationKey(item) != null)
                {
                    continue;
                }

                if (item is MediaBrowser.Controller.Entities.Movies.Movie movie && movie.RunTimeTicks is > 0)
                {
                    localProviderIds.Movies.Add(movie);
                }

                if (item.ProviderIds == null) continue;
                foreach (var key in dedupKeys)
                {
                    if (FederationLibraryManager.TryGetProviderId(item.ProviderIds, key, out var val))
                    {
                        localProviderIds.Add($"{key}:{val}");
                        if (item is MediaBrowser.Controller.Entities.Movies.Movie film)
                            localProviderIds.Films.Add($"{key}:{val}", film);
                    }
                }
            }

            return localProviderIds;
        }

        /// <summary>
        /// True if the entry's stable cache key is on the admin's local hide list
        /// (see <see cref="Configuration.PluginConfiguration.HiddenFederatedItemIds"/>).
        /// Extracted as its own static helper (rather than folded silently into
        /// <see cref="HasLocalMatch"/>) so it is independently unit-testable and so a
        /// log line/skip-reason can distinguish "hidden by choice" from "duplicates
        /// something you already own" - the two look identical downstream (neither
        /// gets created) but mean very different things to an admin reading logs.
        /// </summary>
        internal static bool IsHidden(FederatedCacheEntry? entry, HashSet<string> hiddenKeys)
        {
            return entry != null && hiddenKeys.Count > 0 && hiddenKeys.Contains(entry.Key);
        }

        /// <summary>
        /// Test seam: the live availability service, resolved lazily so unit
        /// tests (which construct this service without DI) get "no server is
        /// offline" instead of a null reference. Production wires the real
        /// singleton via <see cref="AvailabilityOverride"/>.
        /// </summary>
        internal static FederationAvailabilityService? AvailabilityOverride { get; set; }

        /// <summary>
        /// Servers whose items must be removed from the library outright: those the
        /// admin disabled. Unlike <see cref="ResolveOfflineServerIds"/> this ignores
        /// transient reachability, so an outage never deletes items.
        /// </summary>
        internal static HashSet<string> ResolveDisabledServerIds(PluginConfiguration? config)
        {
            var disabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (config?.RemoteServers == null)
            {
                return disabled;
            }

            foreach (var server in config.RemoteServers)
            {
                if (!server.Enabled)
                {
                    disabled.Add(server.Id);
                }
            }

            return disabled;
        }

        internal static HashSet<string> ResolveOfflineServerIds(PluginConfiguration? config)
        {
            var offline = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var availability = AvailabilityOverride;
            if (config?.RemoteServers == null)
            {
                return offline;
            }

            foreach (var server in config.RemoteServers)
            {
                if (!server.Enabled || availability?.IsOffline(server.Id) == true)
                {
                    offline.Add(server.Id);
                }
            }

            return offline;
        }

        /// <summary>
        /// True when every source backing <paramref name="entry"/> sits on a
        /// currently-offline server. A deduped entry with at least one reachable
        /// source stays visible.
        /// </summary>
        internal static bool IsEntryOffline(FederatedCacheEntry? entry, HashSet<string> offlineServerIds)
        {
            if (entry == null || offlineServerIds.Count == 0)
            {
                return false;
            }

            var sources = entry.GetSourcesSnapshot();
            if (sources.Length == 0)
            {
                return false;
            }

            return sources.All(s => offlineServerIds.Contains(s.ServerId));
        }

        private sealed class LocalMovieIndex() : HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            internal LocalMovieMatches Movies { get; } = new();
            internal IdentifiedMovieMatches Films { get; } = new();
        }

        internal static bool HasLocalMatch(FederatedCacheEntry? entry, List<string> dedupKeys, IReadOnlySet<string> localProviderIds)
        {
            if (entry == null || dedupKeys.Count == 0) return false;
            // TV coverage is determined by EpisodeUnion, not a server-wide id set.
            if (entry.ItemType is "Series" or "Season" or "Episode") return false;
            if (localProviderIds is LocalMovieIndex index && entry.ItemType == "Movie")
            {
                return MovieIdentity.Untagged(entry)
                    ? index.Movies.UniqueId(MovieIdentity.From(entry.Metadata)).HasValue
                    : index.Films.Matches(entry, dedupKeys);
            }

            if (localProviderIds.Count == 0 || entry.Metadata.ProviderIds == null)
            {
                return false;
            }

            foreach (var key in dedupKeys)
            {
                if (FederationLibraryManager.TryGetProviderId(entry.Metadata.ProviderIds, key, out var val)
                    && localProviderIds.Contains($"{key}:{val}"))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Creates the artist entries Jellyfin's artist views are built from.
        /// Jellyfin normally creates them during a library scan; items this plugin
        /// creates are not scanned, so a friend's music showed no artists until the
        /// next full scan. GetArtist creates a missing artist exactly as the scan
        /// does and returns an existing one unchanged. A new artist has no
        /// PresentationUniqueKey until Jellyfin's next metadata refresh, and artist
        /// queries group by that key - so every new artist collapsed into one entry
        /// until then. It is set here the way Jellyfin sets it for people.
        /// </summary>
        private async Task EnsureArtistsAsync(IEnumerable<FederatedCacheEntry> entries, CancellationToken cancellationToken)
        {
            var names = entries
                .Where(e => e.ItemType is "MusicAlbum" or "Audio")
                .SelectMany(e => (e.Metadata.Artists ?? Array.Empty<string>()).Append(e.Metadata.AlbumArtist ?? string.Empty))
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var name in names)
            {
                try
                {
                    var artist = _libraryManager.GetArtist(name);
                    if (artist != null && string.IsNullOrEmpty(artist.PresentationUniqueKey))
                    {
                        artist.PresentationUniqueKey = artist.CreatePresentationUniqueKey();
                        await artist.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "[Federation] Could not create the artist entry for {Artist}", name);
                }
            }
        }

        /// <summary>
        /// Applies the cache's latest title/plot/year/rating/genre/studio values
        /// onto an already-persisted item so corrections from the source reach
        /// it without a delete/recreate (which would lose watch progress). A
        /// missing remote field preserves the last known value. Local-only
        /// restamp of what the cache already holds - no network, no credentials.
        /// </summary>
        internal static bool ApplySourceMetadata(BaseItem item, FederatedItemMetadata metadata, bool includeRuntime = true)
        {
            // Only values that really differ are written. Jellyfin reads an empty
            // Studios list back as [""] and returns dates in UTC while the cache may
            // hold local times, so a plain before/after comparison reported every
            // item as changed and rewrote the whole library on every sync.
            var changed = false;
            if (!string.IsNullOrEmpty(metadata.Name) && !string.Equals(item.Name, metadata.Name, StringComparison.Ordinal))
            {
                item.Name = metadata.Name;
                changed = true;
            }

            changed |= SetIfDifferent(metadata.Overview, item.Overview, v => item.Overview = v);
            changed |= SetIfDifferent(metadata.OriginalTitle, item.OriginalTitle, v => item.OriginalTitle = v);
            changed |= SetIfDifferent(metadata.OfficialRating, item.OfficialRating, v => item.OfficialRating = v);
            if (metadata.ProductionYear.HasValue && item.ProductionYear != metadata.ProductionYear)
            {
                item.ProductionYear = metadata.ProductionYear;
                changed = true;
            }

            if (metadata.PremiereDate.HasValue && !SameInstant(item.PremiereDate, metadata.PremiereDate))
            {
                item.PremiereDate = metadata.PremiereDate;
                changed = true;
            }

            if (metadata.CommunityRating.HasValue && item.CommunityRating != metadata.CommunityRating)
            {
                item.CommunityRating = metadata.CommunityRating;
                changed = true;
            }

            if (includeRuntime && metadata.RunTimeTicks.HasValue && item.RunTimeTicks != metadata.RunTimeTicks)
            {
                item.RunTimeTicks = metadata.RunTimeTicks;
                changed = true;
            }

            if (metadata.Genres != null && !NonEmpty(item.Genres).SequenceEqual(NonEmpty(metadata.Genres), StringComparer.Ordinal))
            {
                item.Genres = NonEmpty(metadata.Genres);
                changed = true;
            }

            if (metadata.Studios != null && !NonEmpty(item.Studios).SequenceEqual(NonEmpty(metadata.Studios), StringComparer.Ordinal))
            {
                item.Studios = NonEmpty(metadata.Studios);
                changed = true;
            }

            // A friend's Jellyfin reads song tags after its scan, so artists often
            // arrive in a later sync; without this they never reached the items here.
            if (item is MediaBrowser.Controller.Entities.Audio.IHasArtist withArtists
                && metadata.Artists != null
                && NonEmpty(metadata.Artists).Length > 0
                && !NonEmpty(withArtists.Artists).SequenceEqual(NonEmpty(metadata.Artists), StringComparer.Ordinal))
            {
                withArtists.Artists = NonEmpty(metadata.Artists);
                changed = true;
            }

            if (item is MediaBrowser.Controller.Entities.Audio.IHasAlbumArtist withAlbumArtist
                && !string.IsNullOrWhiteSpace(metadata.AlbumArtist)
                && !NonEmpty(withAlbumArtist.AlbumArtists).SequenceEqual(new[] { metadata.AlbumArtist! }, StringComparer.Ordinal))
            {
                withAlbumArtist.AlbumArtists = new[] { metadata.AlbumArtist! };
                changed = true;
            }

            return changed;
        }

        private static bool SetIfDifferent(string? value, string? current, Action<string> set)
        {
            if (value == null || string.Equals(value, current, StringComparison.Ordinal))
            {
                return false;
            }

            set(value);
            return true;
        }

        private static string[] NonEmpty(IEnumerable<string>? values)
            => (values ?? Array.Empty<string>()).Where(v => !string.IsNullOrWhiteSpace(v)).ToArray();

        /// <summary>Compares two dates as moments in time, treating an unspecified kind as UTC like Jellyfin's database does.</summary>
        internal static bool SameInstant(DateTime? a, DateTime? b)
        {
            if (!a.HasValue || !b.HasValue)
            {
                return a.HasValue == b.HasValue;
            }

            static DateTime Utc(DateTime d) => d.Kind == DateTimeKind.Local ? d.ToUniversalTime() : DateTime.SpecifyKind(d, DateTimeKind.Utc);
            return Utc(a.Value) == Utc(b.Value);
        }
    }
}
