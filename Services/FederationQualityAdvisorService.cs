using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Finds locally-owned items where a federated friend's server holds a
    /// meaningfully higher-resolution or higher-bitrate copy of the same title
    /// (matched the same way dedup already matches "the same movie" across
    /// servers - see <see cref="PluginConfiguration.DedupProviderIds"/>).
    /// <para>
    /// Purely advisory: nothing here ever deletes or downloads anything by
    /// itself. It only runs when <see cref="PluginConfiguration.PreferHigherQualityRemotes"/>
    /// is on, and its output is a plain list the config page shows the admin to
    /// review and act on by hand, item by item - see
    /// <see cref="FederationDownloadService.StartQualityReplace"/> for the
    /// actual download-then-remove step once the admin picks which ones.
    /// </para>
    /// </summary>
    public class FederationQualityAdvisorService
    {
        // Deliberately narrower than dedup's own DedupCandidateKinds
        // (FederationItemPersistenceService) - Series/Season are containers with
        // no media stream of their own to compare, so only the kinds that carry
        // an actual video file are worth a quality check.
        private static readonly BaseItemKind[] CandidateKinds =
        {
            BaseItemKind.Movie,
            BaseItemKind.Episode
        };

        // A remote at the same resolution needs to beat the local bitrate by
        // more than this to count as an upgrade - otherwise ordinary re-encode
        // noise between two copies of the same resolution would flag constantly
        // for a difference nobody would notice watching it.
        private const double BitrateUpgradeThreshold = 1.15;

        private readonly ILibraryManager _libraryManager;
        private readonly FederationItemCache _cache;
        private readonly ILogger<FederationQualityAdvisorService> _logger;
        private readonly WatchProgressService _progress;
        private readonly FederationItemPersistenceService _persistence;

        /// <summary>
        /// Initializes a new instance of the <see cref="FederationQualityAdvisorService"/> class.
        /// </summary>
        public FederationQualityAdvisorService(ILibraryManager libraryManager, FederationLibraryManager federationManager,
            ILogger<FederationQualityAdvisorService> logger, WatchProgressService progress,
            FederationItemPersistenceService persistence)
        {
            _libraryManager = libraryManager;
            _cache = federationManager.Cache;
            _logger = logger;
            _progress = progress;
            _persistence = persistence;
        }

        /// <summary>
        /// Scans every locally-owned Movie/Episode for a federated, dedup-matched
        /// counterpart with meaningfully better resolution or bitrate. Returns an
        /// empty list (never throws) when dedup is off, no provider ids are
        /// configured, or enumeration fails - matching the local-dedup scan's own
        /// fail-safe behavior in <c>FederationItemPersistenceService.CollectServerWideLocalProviderIds</c>.
        /// </summary>
        public List<QualityUpgradeCandidate> FindUpgrades()
        {
            var results = new List<QualityUpgradeCandidate>();
            var config = Plugin.Instance?.Configuration;
            var dedupKeys = (config?.EnableDedup ?? true) ? (config?.DedupProviderIds ?? new List<string>()) : new List<string>();
            if (dedupKeys.Count == 0)
            {
                return results;
            }

            var servers = (config?.RemoteServers ?? new List<RemoteServer>()).ToDictionary(s => s.Id, s => s);
            var excludedItemIds = new HashSet<string>(config?.QualityUpgradeExcludedItemIds ?? new List<string>(), StringComparer.OrdinalIgnoreCase);

            IReadOnlyList<BaseItem> localItems;
            try
            {
                localItems = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    Recursive = true,
                    IncludeItemTypes = CandidateKinds
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Federation] Could not enumerate the server for quality-upgrade matching");
                return results;
            }

            // Every cache entry with a dedup provider id, indexed for O(1) lookup
            // instead of re-scanning the whole cache per local item.
            var byProviderKey = new Dictionary<string, FederatedCacheEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in _cache.GetAllEntries())
            {
                if (entry.Metadata.ProviderIds == null)
                {
                    continue;
                }

                // Fail closed against circular suggestions from an old or modified
                // peer which re-exports media it originally federated from us. A
                // FederationKey says the peer's catalog row is itself a remote
                // placeholder, so it can never prove that peer owns a better local
                // copy. Current peers already filter these rows at their catalog
                // boundary; keeping the guard here protects mixed-version setups.
                if (!IsOwnedRemoteCopy(entry.Metadata.ProviderIds))
                {
                    continue;
                }

                foreach (var key in dedupKeys)
                {
                    if (FederationLibraryManager.TryGetProviderId(entry.Metadata.ProviderIds, key, out var val))
                    {
                        byProviderKey[$"{key}:{val}"] = entry;
                    }
                }
            }

            foreach (var item in localItems)
            {
                // Already a federated virtual item (streamed from elsewhere) -
                // nothing local to compare against or replace.
                if (FederationLibraryManager.GetFederationKey(item) != null || item.ProviderIds == null)
                {
                    continue;
                }

                // Admin's per-title override: never suggest replacing this exact
                // local copy, even though it would otherwise qualify.
                if (excludedItemIds.Contains(item.Id.ToString()))
                {
                    continue;
                }

                FederatedCacheEntry? match = null;
                foreach (var key in dedupKeys)
                {
                    if (FederationLibraryManager.TryGetProviderId(item.ProviderIds, key, out var val)
                        && byProviderKey.TryGetValue($"{key}:{val}", out var found))
                    {
                        match = found;
                        break;
                    }
                }

                if (match == null)
                {
                    continue;
                }

                var source = match.GetPrimarySource();
                if (source == null || !servers.TryGetValue(source.ServerId, out var server) || !server.Enabled)
                {
                    continue;
                }

                if (WatchProgressIdentity.From(item, _libraryManager.GetItemById) is not { } identity
                    || !identity.MatchesEntry(match, _cache)) continue;
                var (localHeight, localBitrate) = BestVideoStream(item.GetMediaStreams());
                // A merged row can retain a departed primary's streams even
                // after pruning leaves only one source. Never infer ownership
                // of that summary from the current source count.
                var streams = source.MediaStreams;
                var (remoteHeight, remoteBitrate) = BestVideoStream(streams);

                if (localHeight <= 0 || !IsUpgrade(localHeight, localBitrate, remoteHeight, remoteBitrate)
                    || !HasQualityEvidence(match, source, identity))
                {
                    continue;
                }

                var nativeItemId = ExactNativeId(server, source);
                if (string.IsNullOrWhiteSpace(nativeItemId))
                {
                    continue;
                }

                var candidate = new QualityUpgradeCandidate
                {
                    LocalItemId = item.Id.ToString(),
                    CacheKey = match.Key,
                    RemoteId = source.RemoteItemId,
                    LinkedRevision = source.LinkedRevision,
                    RemoteStreams = streams,
                    LocalPath = item.Path,
                    Name = item.Name,
                    Year = item.ProductionYear,
                    LocalHeight = localHeight,
                    LocalBitrate = localBitrate,
                    RemoteHeight = remoteHeight,
                    RemoteBitrate = remoteBitrate,
                    RemoteServerId = server.Id,
                    RemoteServerName = server.Name,
                    RemoteNativeItemId = nativeItemId,
                    ItemType = item.GetBaseItemKind().ToString(),
                    LocalSizeBytes = GetLocalFileSize(item.Path)
                };

                if (item is MediaBrowser.Controller.Entities.TV.Episode episode)
                {
                    candidate.SeriesId = episode.SeriesId == Guid.Empty ? null : episode.SeriesId.ToString();
                    candidate.SeriesName = episode.SeriesName;
                    candidate.ParentIndexNumber = episode.ParentIndexNumber;
                    candidate.IndexNumber = episode.IndexNumber;
                }

                results.Add(candidate);
            }

            return results;
        }

        /// <summary>
        /// Finds the same candidate this scan would have found for one specific
        /// local item, re-run fresh rather than cached from a prior
        /// <see cref="FindUpgrades"/> call - the config page's Apply step only
        /// carries item ids back, and re-deriving here means the local/remote
        /// state actually gets re-checked at apply time instead of trusting
        /// whatever was true when the review list was first shown.
        /// </summary>
        public QualityUpgradeCandidate? FindUpgradeFor(string localItemId)
        {
            return FindUpgrades().FirstOrDefault(c => string.Equals(c.LocalItemId, localItemId, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Removes only the exact locally-owned file ids an administrator approved,
        /// after rebuilding the better-copy candidate set at action time. Folder-
        /// based media and missing paths fail closed; this endpoint is intentionally
        /// a cleanup operation and never downloads the remote replacement.
        /// </summary>
        public async Task<QualityCleanupBatchResult> RemoveLocalCopiesAsync(IEnumerable<string> approvedItemIds, CancellationToken token)
        {
            var approved = new HashSet<string>(approvedItemIds ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            _persistence.ResetLocalMatchCache();
            var current = FindUpgrades()
                .Where(c => approved.Contains(c.LocalItemId))
                .ToDictionary(c => c.LocalItemId, StringComparer.OrdinalIgnoreCase);
            var result = new QualityCleanupBatchResult();
            var replacements = new List<FederatedCacheEntry>();

            foreach (var itemId in approved)
            {
                if (token.IsCancellationRequested) break;
                if (!current.TryGetValue(itemId, out var candidate) || !Guid.TryParse(itemId, out var guid))
                {
                    result.Items.Add(new QualityCleanupItemResult(itemId, false, 0, "This item is no longer an exact better-copy candidate."));
                    continue;
                }

                var item = _libraryManager.GetItemById(guid);
                if (!IsExactRemovableLocalFile(item, candidate))
                {
                    result.Items.Add(new QualityCleanupItemResult(itemId, false, 0, "The approved local media file is missing or is not a single removable file."));
                    continue;
                }

                try
                {
                    if (!_progress.Checkpoint([item!], token))
                    {
                        result.Items.Add(new QualityCleanupItemResult(itemId, false, 0, "Watch progress could not be saved. The local copy was kept."));
                        continue;
                    }

                    // The checkpoint can take time. Do not delete a changed local
                    // file or rely on stale evidence about the selected friend.
                    item = _libraryManager.GetItemById(guid);
                    var size = GetLocalFileSize(item?.Path);
                    if (!IsExactRemovableLocalFile(item, candidate) || item!.Path != candidate.LocalPath
                        || !StillAvailable(item, candidate, out var replacement))
                    {
                        result.Items.Add(new QualityCleanupItemResult(itemId, false, 0, "The matching copy changed or is unavailable. The local copy was kept."));
                        continue;
                    }

                    token.ThrowIfCancellationRequested();
                    _libraryManager.DeleteItem(item, new DeleteOptions { DeleteFileLocation = true });
                    replacements.Add(replacement!);
                    result.Items.Add(new QualityCleanupItemResult(itemId, true, size, "Removed the approved local copy."));
                    _logger.LogInformation("[Federation] Removed approved local cleanup copy {ItemId} ({Name})", itemId, candidate.Name);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[Federation] Failed to remove approved local cleanup copy {ItemId}", itemId);
                    result.Items.Add(new QualityCleanupItemResult(itemId, false, 0, "Jellyfin could not remove this local copy."));
                }
            }

            if (result.Items.Any(i => i.Success))
            {
                try
                {
                    _progress.Schedule();
                    await _persistence.AddReplacementsAsync(replacements, token).ConfigureAwait(false);
                    _libraryManager.QueueLibraryScan();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Federation] Cleanup succeeded but a follow-up library scan could not be queued");
                }
            }

            return result;
        }

        private bool StillAvailable(BaseItem item, QualityUpgradeCandidate candidate, out FederatedCacheEntry? entry)
        {
            var (height, bitrate) = BestVideoStream(item.GetMediaStreams());
            var config = Plugin.Instance?.Configuration;
            entry = _cache.GetEntryByKey(candidate.CacheKey);
            if (config == null || !config.PreferHigherQualityRemotes || !config.EnableDedup || entry == null || _cache.DestructiveReconcileBlocked
                || config.HiddenFederatedItemIds.Contains(candidate.CacheKey, StringComparer.OrdinalIgnoreCase)
                || config.QualityUpgradeExcludedItemIds.Contains(candidate.LocalItemId, StringComparer.OrdinalIgnoreCase)
                || !IsOwnedRemoteCopy(entry.Metadata.ProviderIds)
                || !_persistence.CanAddReplacement(entry, config)
                || WatchProgressIdentity.From(item, _libraryManager.GetItemById) is not { } identity || !identity.MatchesEntry(entry, _cache)
                || entry.GetPrimarySource() is not { } source || source.ServerId != candidate.RemoteServerId
                || source.RemoteItemId != candidate.RemoteId || (height, bitrate) != (candidate.LocalHeight, candidate.LocalBitrate)) return false;
            var name = entry.MappingName;
            if (!config.LibraryMappings.Any(m => m.Enabled && m.LocalLibraryName == name && m.RemoteLibrarySources.Any(l => l.ServerId == source.ServerId))
                || config.RemoteServers.FirstOrDefault(s => s.Id == source.ServerId) is not { Enabled: true } server
                || LinkCatalog.IsHiddenLinkedSource(server)
                || FederationItemPersistenceService.AvailabilityOverride?.IsOffline(source.ServerId) == true) return false;

            // A refresh replaces the stream array. Even the same best height
            // and bitrate do not prove that a new snapshot is the one reviewed.
            var remote = BestVideoStream(source.MediaStreams);
            return HasQualityEvidence(entry, source, identity)
                && ExactNativeId(server, source) == candidate.RemoteNativeItemId
                && source.LinkedRevision == candidate.LinkedRevision
                && ReferenceEquals(source.MediaStreams, candidate.RemoteStreams)
                && remote == (candidate.RemoteHeight, candidate.RemoteBitrate)
                && IsUpgrade(height, bitrate, remote.Height, remote.Bitrate);
        }

        private static string? ExactNativeId(RemoteServer server, FederatedSource source)
            => server.Kind == ServerKind.Jellyfin ? source.RemoteItemId.ToString() : source.NativeId;

        private bool HasQualityEvidence(FederatedCacheEntry entry, FederatedSource source, WatchProgressIdentity identity)
            => ReferenceEquals(_cache.GetEntryByKey(entry.Key)?.GetPrimarySource(), source)
                && source.RemoteItemId != Guid.Empty && source.HasCurrentMediaStreams
                && IsOwnedRemoteCopy(source.ProviderIds) && identity.Ids.Matches(WatchProviders.From(source.ProviderIds));

        internal static long GetLocalFileSize(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return 0;
            }

            try
            {
                var info = new FileInfo(path);
                return info.Exists ? Math.Max(0, info.Length) : 0;
            }
            catch
            {
                return 0;
            }
        }

        internal static bool IsOwnedRemoteCopy(IReadOnlyDictionary<string, string>? providerIds)
            => !FederationLibraryManager.IsIneligibleForOutgoingShare(providerIds);

        internal static bool IsExactRemovableLocalFile(BaseItem? item, QualityUpgradeCandidate candidate)
        {
            return item != null
                && string.Equals(item.Id.ToString(), candidate.LocalItemId, StringComparison.OrdinalIgnoreCase)
                && FederationLibraryManager.GetFederationKey(item) == null
                && !string.IsNullOrWhiteSpace(item.Path)
                && File.Exists(item.Path);
        }

        /// <summary>
        /// True when the remote copy counts as a meaningful upgrade over the
        /// local one: strictly higher resolution always counts; at the same
        /// resolution, only a bitrate at least <see cref="BitrateUpgradeThreshold"/>
        /// times the local one does, so ordinary re-encode noise between two
        /// copies of the same resolution doesn't flag constantly for a
        /// difference nobody would notice watching it. Never an upgrade when
        /// either side's bitrate is unknown (0) - there is nothing to compare.
        /// Extracted as its own internal method (rather than inlined into
        /// <see cref="FindUpgrades"/>) so the decision itself is directly unit
        /// testable without needing a real <c>BaseItem</c>/library mock.
        /// </summary>
        internal static bool IsUpgrade(int localHeight, int localBitrate, int remoteHeight, int remoteBitrate)
        {
            if (remoteHeight > localHeight)
            {
                return true;
            }

            return remoteHeight == localHeight
                && localHeight > 0
                && remoteBitrate > 0
                && localBitrate > 0
                && remoteBitrate > localBitrate * BitrateUpgradeThreshold;
        }

        internal static (int Height, int Bitrate) BestVideoStream(IEnumerable<MediaStream>? streams)
        {
            if (streams == null)
            {
                return (0, 0);
            }

            var best = streams
                .Where(s => s.Type == MediaStreamType.Video)
                .OrderByDescending(s => s.Height ?? 0)
                .ThenByDescending(s => s.BitRate ?? 0)
                .FirstOrDefault();

            return best == null ? (0, 0) : (best.Height ?? 0, best.BitRate ?? 0);
        }
    }

    /// <summary>
    /// One local item where a federated friend holds a better copy, as offered
    /// to the admin on the config page's review list.
    /// </summary>
    public class QualityUpgradeCandidate
    {
        internal string CacheKey { get; init; } = string.Empty;
        internal Guid RemoteId { get; init; }
        internal string? LinkedRevision { get; init; }
        internal MediaStream[]? RemoteStreams { get; init; }
        internal string? LocalPath { get; init; }
        public string LocalItemId { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public int? Year { get; set; }

        public int LocalHeight { get; set; }

        public int LocalBitrate { get; set; }

        public int RemoteHeight { get; set; }

        public int RemoteBitrate { get; set; }

        public string RemoteServerId { get; set; } = string.Empty;

        public string RemoteServerName { get; set; } = string.Empty;

        public string RemoteNativeItemId { get; set; } = string.Empty;

        /// <summary>
        /// "Movie" or "Episode" - lets the config page group episode candidates
        /// under their show instead of listing every episode as its own flat
        /// unrelated row.
        /// </summary>
        public string ItemType { get; set; } = string.Empty;

        /// <summary>Set only for an Episode candidate - the local Series item id.</summary>
        public string? SeriesId { get; set; }

        /// <summary>Set only for an Episode candidate.</summary>
        public string? SeriesName { get; set; }

        /// <summary>Set only for an Episode candidate - the season number.</summary>
        public int? ParentIndexNumber { get; set; }

        /// <summary>Set only for an Episode candidate - the episode number.</summary>
        public int? IndexNumber { get; set; }

        public long LocalSizeBytes { get; set; }
    }

    public sealed class QualityCleanupBatchResult
    {
        public List<QualityCleanupItemResult> Items { get; } = new();

        public long ReclaimedBytes => Items.Where(i => i.Success).Sum(i => i.ReclaimedBytes);
    }

    public sealed record QualityCleanupItemResult(string ItemId, bool Success, long ReclaimedBytes, string Message);
}
