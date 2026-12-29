using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Refreshes the federation cache by walking each mapping and pulling items
    /// from remote servers. A failed server never destroys cached data: stale
    /// entries are only pruned for sources that synced successfully.
    /// </summary>
    public partial class FederationSyncService
    {
        private readonly ILogger<FederationSyncService> _logger;
        private readonly FederationLibraryManager _federationManager;
        private readonly IRemoteServerClientFactory _clientFactory;
        private readonly FederationItemCache _cache;
        private readonly FederationItemPersistenceService _persistence;
        private readonly WanBandwidthMonitor _bandwidthMonitor;
        private readonly IServiceProvider _serviceProvider;
        private readonly ExternalCatalogRegistry _externalCatalogs;

        // Guards SyncAllAsync/SyncServerAsync against running concurrently with each
        // other (e.g. the 5s-after-startup sync overlapping the hourly scheduled
        // task). Overlapping runs raced to delete-then-recreate the same items during
        // the tiered-creation migration, hit SQLite "database table is locked" errors,
        // and left the library in a half-migrated state - not just wasted work, but
        // destructive when a sync deletes items before recreating them.
        private readonly SemaphoreSlim _syncLock = new(1, 1);

        // The check phase's result for every library of the running sync, so the
        // download phase never asks a friend for its title list twice.
        private Dictionary<string, SourcePlan>? _currentPlans;

        // A skipped server must stay out of both planning and pruning.
        private HashSet<string>? _freshFlexSources;
        private int _statusLoaded;

        /// <summary>Per friend library sync state shown on the settings page.</summary>
        public FederationSyncStatus Status { get; } = new FederationSyncStatus();

        // Tests lower these to exercise the 1000-page safety cap without 200k upserts.
        internal int CatalogPageSize { get; set; } = 200;

        internal int MaxCatalogPages { get; set; } = 1000;

        // Tests lower these to exercise index paging and id batching.
        internal int IndexPageSize { get; set; } = 2000;

        // A removal larger than both of these waits for the admin (see PruneSafely).
        internal const int LargeRemovalMinimum = 25;

        internal const double LargeRemovalShare = 0.10;

        // Waits before retrying a failed title-list page or download batch. Tests
        // set these to zero.
        internal TimeSpan[] RetryDelays { get; set; } = { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10) };

        // At each interval, save the first chunk, then at least every five
        // chunks or on the first boundary after ten seconds on slower links.
        internal static bool CheckpointDue(int imported, int saved, int interval, TimeSpan elapsed)
            => saved == 0 || imported / interval - saved / interval >= 5 || elapsed >= TimeSpan.FromSeconds(10);

        internal int SaveEveryBatches { get; set; } = 20;

        // A friend's change notice starts a sync of that friend at most this often.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _pendingVisibilityRefresh = new(StringComparer.Ordinal);

        internal TimeSpan NotifiedSyncSpacing { get; set; } = TimeSpan.FromSeconds(45);

        internal TimeSpan UrgentNotifiedSyncSpacing { get; set; } = TimeSpan.FromSeconds(5);

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _lastUrgentNotifiedSync = new(StringComparer.Ordinal);

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _pendingUrgentNotifiedSync = new(StringComparer.Ordinal);

        // How long to wait before retrying when another sync is running.
        internal TimeSpan BusyRetryDelay { get; set; } = TimeSpan.FromSeconds(30);

        // Test seam for the sync a change notice starts.
        internal Func<string, CancellationToken, Task<SyncResult>>? NotifiedSyncOverride { get; set; }

        /// <summary>When each friend last told us that what it shares with us changed (see <see cref="IsRemovalAuthoritative"/>).</summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _sharingChangedUtc = new(StringComparer.Ordinal);

        /// <summary>
        /// Each friend's shared library ids for the sync running now (null entry:
        /// unknown, the request failed). Filled before any library is synced.
        /// </summary>
        private System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<string>?>? _sharedLibrariesThisRun;

        /// <summary>How long after a sharing notice missing titles from that friend are removed at once.</summary>
        internal static readonly TimeSpan SharingNoticeWindow = TimeSpan.FromMinutes(15);

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource> _spacingWaits = new(StringComparer.Ordinal);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _lastNotifiedSync = new(StringComparer.Ordinal);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _dirtyFriends = new(StringComparer.Ordinal);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _pendingNotifiedSync = new(StringComparer.Ordinal);

        // How many friends the check phase talks to at once.
        internal int MaxParallelFriends { get; set; } = 4;

        // 200 compact GUIDs occupy 6.6 KB. Keep the existing 100-ID path
        // available for narrower proxies, active playback and smaller hosts.
        internal int IdsBatchSize { get; set; } = PeerCatalogWire.MaxIdsPerRequest;
        internal Func<bool>? BusyForTests { get; set; }

        private bool BusyForImport()
        {
            if (BusyForTests != null) return BusyForTests();
            var memory = GC.GetGCMemoryInfo();
            if (memory.TotalAvailableMemoryBytes is > 0 and < 2_147_483_648L
                || (memory.HighMemoryLoadThresholdBytes > 0 && memory.MemoryLoadBytes >= memory.HighMemoryLoadThresholdBytes))
                return true;
            var sessions = _serviceProvider.GetService<MediaBrowser.Controller.Session.ISessionManager>();
            return sessions?.Sessions.Any(s => s.NowPlayingItem != null) == true;
        }

        /// <summary>
        /// Every sync checks the entire visible index. At 24 hours re-fetch
        /// anything whose local metadata we cannot verify, and at seven days
        /// rebuild every detail even when the peer's hashes still agree.
        /// </summary>
        internal static readonly TimeSpan IndexReviewInterval = TimeSpan.FromDays(1);
        internal static readonly TimeSpan IndexFullRefreshInterval = TimeSpan.FromDays(7);
        internal TimeProvider IndexClock { get; set; } = TimeProvider.System;

        /// <summary>
        /// Gets the outcome of the most recent sync, or null if none has finished
        /// since startup. Exists so the config page can show whether federation is
        /// actually working: until now the only record of a sync failing - a remote
        /// that could not be reached, a source skipped, content preserved rather than
        /// refreshed - was a line in the server log, so a library that had quietly
        /// stopped updating looked identical to one that was fine.
        /// </summary>
        public SyncHealth? LastSync { get; private set; }

        /// <summary>Loads the last saved per-library outcomes once the cache location is known.</summary>
        public void EnsureStatusLoaded()
        {
            var path = _cache.CacheFilePath;
            if (!string.IsNullOrEmpty(path) && Interlocked.Exchange(ref _statusLoaded, 1) == 0)
            {
                Status.Initialize(path);
            }
        }

        /// <summary>
        /// Starts a full sync without waiting for it, so the settings page can poll
        /// its progress instead of holding one request open for the whole sync.
        /// False when a sync is already running.
        /// </summary>
        public bool TryStartSyncAll(CancellationToken stoppingToken)
            => TryStartBackgroundSync(null, stoppingToken);

        internal bool TryStartBackgroundSync(string? serverId, CancellationToken stoppingToken)
        {
            if (_syncLock.CurrentCount == 0 || !Status.TryMarkPending())
            {
                return false;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    if (serverId == null) await SyncAllAsync(stoppingToken).ConfigureAwait(false);
                    else await SyncServerAsync(serverId, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Jellyfin is shutting down.
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[Federation] Background sync failed");
                }
                finally
                {
                    // Skipped (another sync was already running) or ended before any
                    // library was listed, e.g. with no libraries configured.
                    Status.ClearPending();
                }
            });
            return true;
        }

        /// <summary>
        /// Full resync of one library, for the settings page: everything the plugin
        /// put into it is deleted, <paramref name="rebuildLibrary"/> removes and
        /// recreates the Jellyfin library itself (so a changed library type takes
        /// effect), and a sync then downloads every title again. Runs in the
        /// background under the sync lock, so no sync can write into the library
        /// while it is emptied. False when a sync is already running.
        /// </summary>
        public bool TryStartFullResync(LibraryMapping mapping, Func<CancellationToken, Task> rebuildLibrary, CancellationToken stoppingToken)
        {
            if (Status.Running || !_syncLock.Wait(0))
            {
                return false;
            }

            Status.MarkPending();
            _ = Task.Run(async () =>
            {
                var cleared = false;
                try
                {
                    try
                    {
                        await ClearLibraryForResyncAsync(mapping, rebuildLibrary, stoppingToken).ConfigureAwait(false);
                        cleared = true;
                    }
                    finally
                    {
                        _syncLock.Release();
                    }

                    // Another sync that starts in this gap downloads the titles too.
                    await SyncAllAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Jellyfin is shutting down.
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[Federation] Full resync of {Name} failed{When}", mapping.LocalLibraryName, cleared ? " while downloading" : " while clearing the library");
                }
                finally
                {
                    Status.ClearPending();
                }
            });
            return true;
        }

        /// <summary>The clearing half of <see cref="TryStartFullResync"/>; the caller holds the sync lock.</summary>
        internal async Task ClearLibraryForResyncAsync(LibraryMapping mapping, Func<CancellationToken, Task> rebuildLibrary, CancellationToken cancellationToken)
        {
            var name = mapping.LocalLibraryName;
            var count = _cache.GetEntriesForMapping(name).Count();
            _logger.LogInformation("[Federation] Full resync of {Name}: deleting its {Count} federated items", name, count);

            // Cached titles, their stored hashes and any held removal go first, so
            // the sync afterwards downloads everything again; reconciling against
            // the empty cache then deletes every item the plugin created here.
            await _persistence.CheckpointMappingAsync(name, cancellationToken).ConfigureAwait(false);
            _cache.ClearMapping(name);
            await _cache.SaveAsync(cancellationToken).ConfigureAwait(false);
            await _persistence.ReconcileBeforeRemovalAsync(mapping, cancellationToken).ConfigureAwait(false);
            try
            {
                await rebuildLibrary(cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("[Federation] Full resync of {Name}: library recreated, downloading again", name);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // The titles are gone at this point; downloading them again into the
                // existing library beats leaving it empty.
                _logger.LogWarning(ex, "[Federation] Full resync of {Name}: the library could not be recreated, so its titles are downloaded into the existing one", name);
            }
        }

        /// <summary>
        /// A friend reported that its catalog changed (see
        /// <see cref="FederationChangeNotifier"/>): sync just that friend in the
        /// background, so its new titles appear within minutes instead of at the
        /// next scheduled sync. At most one ordinary sync per friend per
        /// <see cref="NotifiedSyncSpacing"/>, and one urgent sync per
        /// <see cref="UrgentNotifiedSyncSpacing"/>. A notice arriving during a
        /// sync leaves one trailing urgent sync when needed, so the latest
        /// sharing state is observed. Returns false when a worker is scheduled.
        /// </summary>
        public bool OnFriendCatalogChanged(string serverId, CancellationToken stoppingToken, bool urgent = false)
        {
            if (urgent)
            {
                var now = DateTime.UtcNow;
                _pendingUrgentNotifiedSync[serverId] = 0;
                if (!_sharingChangedUtc.TryGetValue(serverId, out var noticed) || now - noticed >= SharingNoticeWindow)
                {
                    _sharingChangedUtc[serverId] = now;
                }

                if (_spacingWaits.TryGetValue(serverId, out var waiting))
                {
                    try
                    {
                        waiting.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // It just finished waiting.
                    }
                }
            }

            // An ordinary addition can arrive while we are already importing
            // the preceding list. Keep one trailing check for the entire burst.
            if (!urgent) _dirtyFriends[serverId] = 0;
            if (!_pendingNotifiedSync.TryAdd(serverId, 0))
            {
                return false;
            }

            _ = Task.Run(() => RunNotifiedSyncAsync(serverId, stoppingToken));
            return true;
        }

        private async Task RunNotifiedSyncAsync(string serverId, CancellationToken stoppingToken)
        {
            try
            {
                if (_pendingUrgentNotifiedSync.TryRemove(serverId, out _))
                {
                    var since = DateTime.UtcNow - _lastUrgentNotifiedSync.GetValueOrDefault(serverId, DateTime.MinValue);
                    if (since < UrgentNotifiedSyncSpacing)
                    {
                        await Task.Delay(UrgentNotifiedSyncSpacing - since, stoppingToken).ConfigureAwait(false);
                    }

                    _lastUrgentNotifiedSync[serverId] = DateTime.UtcNow;
                    _lastNotifiedSync.TryRemove(serverId, out _);
                }
                else
                {
                    var since = DateTime.UtcNow - _lastNotifiedSync.GetValueOrDefault(serverId, DateTime.MinValue);
                    if (since < NotifiedSyncSpacing)
                    {
                        using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                        _spacingWaits[serverId] = wait;
                        try
                        {
                            await Task.Delay(NotifiedSyncSpacing - since, wait.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                        {
                            // An urgent (sharing) notice ended the wait early.
                        }
                        finally
                        {
                            _spacingWaits.TryRemove(serverId, out _);
                        }
                    }
                }

                // Waits out a running sync instead of dropping the notice.
                for (var attempt = 0; attempt < 60; attempt++)
                {
                    _dirtyFriends.TryRemove(serverId, out _);
                    var result = NotifiedSyncOverride != null
                        ? await NotifiedSyncOverride(serverId, stoppingToken).ConfigureAwait(false)
                        : await SyncServerAsync(serverId, stoppingToken).ConfigureAwait(false);
                    if (!string.Equals(result.Message, "A sync is already in progress; skipped", StringComparison.Ordinal))
                    {
                        _logger.LogInformation("[Federation] Synced a friend after its change notice: {Message}", result.Message);
                        break;
                    }

                    await Task.Delay(BusyRetryDelay, stoppingToken).ConfigureAwait(false);
                }

                _lastNotifiedSync[serverId] = DateTime.UtcNow;
            }
            catch (OperationCanceledException)
            {
                // Jellyfin is shutting down.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Federation] Sync after a friend's change notice failed");
            }
            finally
            {
                _pendingNotifiedSync.TryRemove(serverId, out _);
                if (!stoppingToken.IsCancellationRequested)
                {
                    if (_pendingUrgentNotifiedSync.ContainsKey(serverId))
                        OnFriendCatalogChanged(serverId, stoppingToken, urgent: true);
                    else if (_dirtyFriends.TryRemove(serverId, out _))
                        OnFriendCatalogChanged(serverId, stoppingToken);
                }
            }
        }

        private void BeginStatusRun(IEnumerable<LibraryMapping> mappings, PluginConfiguration config, string? onlyServerId)
        {
            EnsureStatusLoaded();
            _persistence.ResetLocalMatchCache();
            var states = new List<LibrarySyncState>();
            foreach (var mapping in mappings)
            {
                foreach (var source in mapping.RemoteLibrarySources ?? new List<RemoteLibrarySource>())
                {
                    if (onlyServerId != null && source.ServerId != onlyServerId)
                    {
                        continue;
                    }

                    var server = config.RemoteServers?.Find(s => s.Id == source.ServerId);
                    states.Add(new LibrarySyncState
                    {
                        Key = StatusKey(mapping, source),
                        ServerId = source.ServerId,
                        ServerName = server?.Name ?? source.ServerName ?? "Removed friend",
                        RemoteLibraryId = source.RemoteLibraryId,
                        RemoteLibraryName = source.RemoteLibraryName ?? source.RemoteLibraryId,
                        LocalLibraryName = mapping.LocalLibraryName
                    });
                }
            }

            Status.BeginRun(states, replaceAll: onlyServerId == null, skipped: _freshFlexSources);
        }

        private static string FlexIndexKey(LibraryMapping mapping, string serverId)
            => $"{mapping.LocalLibraryName}|{serverId}|Flex";

        // Keep the digest with the item cache, not the public status. Never store the account
        // details. Removing one sibling library (even after its status row is forgotten),
        // changing consent or changing import filters invalidates the whole prune group.
        private static string FlexContext(LibraryMapping mapping, RemoteServer server, IEnumerable<RemoteLibrarySource> sources, PluginConfiguration config)
        {
            var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
            {
                Import = SyncContext(mapping, server, config, "Flex"),
                mapping.LocalLibraryName,
                server.Id,
                server.Url,
                server.UserId,
                server.ApiKey,
                Grants = server.AllowedExternalLibraryIds?.Order(StringComparer.Ordinal),
                Libraries = sources.Select(s => s.RemoteLibraryId).Order(StringComparer.Ordinal)
            });
            return Convert.ToHexString(SHA256.HashData(bytes));
        }

        private static string FlexFingerprint(string context, HashSet<Guid> held)
        {
            // Fixed-width IDs in canonical order: a replacement can't hide behind
            // an unchanged count. Even an empty set needs a matching saved stamp.
            var ids = held.Order().ToArray();
            var digest = SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(ids.AsSpan()));
            return $"{context}:{Convert.ToHexString(digest)}";
        }

        // Match JellyfinAccountCatalogProvider's allow-list semantics. A failed
        // request to a granted library is never evidence that consent was denied.
        private static bool FlexDenied(RemoteServer server, RemoteLibrarySource source)
            => server.AllowedExternalLibraryIds?.Contains(source.RemoteLibraryId, StringComparer.OrdinalIgnoreCase) == false;

        private HashSet<string> FreshFlexSources(IEnumerable<LibraryMapping> mappings, PluginConfiguration config)
        {
            EnsureStatusLoaded();
            var previous = Status.Snapshot().ToDictionary(s => s.Key, StringComparer.OrdinalIgnoreCase);
            var now = DateTime.UtcNow;
            var fresh = new HashSet<string>(StringComparer.Ordinal);
            foreach (var mapping in mappings)
            {
                // All granted siblings must be fresh together. Denied siblings still
                // participate in the context and block pruning, never in success.
                foreach (var group in (mapping.RemoteLibrarySources ?? new List<RemoteLibrarySource>()).GroupBy(s => s.ServerId))
                {
                    var server = config.RemoteServers?.Find(s => s.Id == group.Key);
                    if (server is not { Enabled: true, Kind: ServerKind.JellyfinAccount }
                        || LinkCatalog.IsHiddenLinkedSource(server) || _externalCatalogs.For(server) == null)
                    {
                        continue;
                    }

                    var keys = group.Where(s => !FlexDenied(server, s)).Select(s => StatusKey(mapping, s)).ToList();
                    var stamp = _cache.GetSyncIndex(FlexIndexKey(mapping, server.Id));
                    if (keys.Count == 0 || stamp == null || !keys.All(key => previous.TryGetValue(key, out var state)
                        && state.State == FederationSyncStatus.Done && state.Mode == "external"
                        && state.LastSuccessUtc is DateTime success && success == state.LastAttemptUtc
                        && success == stamp.FullRefreshUtc && success <= now && now - success < TimeSpan.FromHours(6)))
                    {
                        continue;
                    }

                    var held = _cache.RemoteIdsHeldFor(mapping.LocalLibraryName, server.Id);
                    if (stamp.Context == FlexFingerprint(FlexContext(mapping, server, group, config), held))
                    {
                        fresh.UnionWith(keys);
                    }
                }
            }

            return fresh;
        }

        /// <summary>
        /// Check phase: reads every enabled friend library's title list before
        /// anything is downloaded, so each library's status shows what it will
        /// transfer from the start.
        /// </summary>
        private async Task PlanAllAsync(IEnumerable<LibraryMapping> mappings, PluginConfiguration config, string? onlyServerId, CancellationToken cancellationToken)
        {
            var work = new List<(LibraryMapping Mapping, RemoteLibrarySource Source, RemoteServer Server)>();
            foreach (var mapping in mappings)
            {
                foreach (var source in mapping.RemoteLibrarySources ?? new List<RemoteLibrarySource>())
                {
                    if (onlyServerId != null && source.ServerId != onlyServerId)
                    {
                        continue;
                    }

                    var server = config.RemoteServers?.Find(s => s.Id == source.ServerId);
                    if (server != null && server.Enabled && !LinkCatalog.IsHiddenLinkedSource(server)
                        && _freshFlexSources?.Contains(StatusKey(mapping, source)) != true)
                    {
                        work.Add((mapping, source, server));
                    }
                }
            }

            // Friends are checked at the same time, each friend's own libraries one
            // after another: a friend never gets more than one request at once from
            // this server, and a slow friend no longer holds up the others.
            var plans = new System.Collections.Concurrent.ConcurrentDictionary<string, SourcePlan>(StringComparer.OrdinalIgnoreCase);
            using var gate = new SemaphoreSlim(MaxParallelFriends);
            await Task.WhenAll(work.GroupBy(w => w.Server.Id).Select(async friend =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    foreach (var (mapping, source, server) in friend)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        plans[StatusKey(mapping, source)] = await PlanSourceAsync(mapping, server, source, config, cancellationToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    gate.Release();
                }
            })).ConfigureAwait(false);

            _currentPlans = new Dictionary<string, SourcePlan>(plans, StringComparer.OrdinalIgnoreCase);
        }

        private int FinishMappingPersistence(LibraryMapping mapping, bool saved, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (saved)
            {
                MarkMappingSaved(mapping);
                return 0;
            }

            // Only fail sources that were awaiting this write (or reused a warm
            // catalog). Keep specific fetch errors and unrelated servers' history.
            var states = Status.Snapshot();
            var saving = states.Where(s => s.State == FederationSyncStatus.Saving)
                .Select(s => s.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var failed = new HashSet<string>();
            foreach (var source in mapping.RemoteLibrarySources ?? new List<RemoteLibrarySource>())
            {
                var key = StatusKey(mapping, source);
                if (saving.Contains(key) || _freshFlexSources?.Contains(key) == true)
                {
                    Status.Fail(key, "Jellyfin couldn't save this library. Check the library folder and the server log.");
                    _cache.RemoveSyncIndex(FlexIndexKey(mapping, source.ServerId));
                    failed.Add(source.ServerId);
                }
            }

            // RefreshMappingAsync already counted groups with a failed sibling.
            failed.ExceptWith(states.Where(s => s.LocalLibraryName == mapping.LocalLibraryName && s.State == FederationSyncStatus.Failed)
                .Select(s => s.ServerId));
            return failed.Count;
        }

        /// <summary>A library counts as synced once Jellyfin has stored its titles.</summary>
        private void MarkMappingSaved(LibraryMapping mapping)
        {
            // A page requested while import was in progress may have seen the old posters.
            FederationLocalOnlyItemsFilter.ResetMemo();
            var savedUtc = DateTime.UtcNow;
            foreach (var source in mapping.RemoteLibrarySources ?? new List<RemoteLibrarySource>())
            {
                var key = StatusKey(mapping, source);
                if (Status.Snapshot().FirstOrDefault(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase))?.State == FederationSyncStatus.Saving)
                {
                    // Match the two files exactly: a partial cache save or a restored older
                    // cache cannot borrow a newer success from the status history.
                    var stamp = _cache.GetSyncIndex(FlexIndexKey(mapping, source.ServerId));
                    if (stamp != null && stamp.FullRefreshUtc == default)
                    {
                        stamp.FullRefreshUtc = savedUtc;
                        _cache.SetSyncIndex(FlexIndexKey(mapping, source.ServerId), stamp);
                    }

                    Status.Succeed(key, savedUtc);
                }
            }
        }

        private void RecordSyncOutcome(bool success, string message, int itemCount, int failedSources)
        {
            LastSync = new SyncHealth
            {
                FinishedUtc = DateTime.UtcNow,
                Success = success,
                Message = message,
                ItemCount = itemCount,
                FailedSources = failedSources
            };
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="FederationSyncService"/> class.
        /// </summary>
        public FederationSyncService(
            ILogger<FederationSyncService> logger,
            FederationLibraryManager federationManager,
            IRemoteServerClientFactory clientFactory,
            FederationItemCache cache,
            FederationItemPersistenceService persistence,
            WanBandwidthMonitor bandwidthMonitor,
            IServiceProvider serviceProvider,
            ExternalCatalogRegistry externalCatalogs)
        {
            _logger = logger;
            _federationManager = federationManager;
            _clientFactory = clientFactory;
            _cache = cache;
            _persistence = persistence;
            _bandwidthMonitor = bandwidthMonitor;
            _serviceProvider = serviceProvider;
            _externalCatalogs = externalCatalogs;
        }

        /// <summary>
        /// Refreshes WAN network classification/bandwidth measurement (see
        /// <see cref="WanBandwidthMonitor"/>) for every enabled server, best-effort.
        /// Internally rate-limited and never throws, so it is safe to call at the top
        /// of every sync cycle.
        /// </summary>
        private async Task RefreshWanBandwidthAsync(IEnumerable<RemoteServer> servers, CancellationToken cancellationToken)
        {
            // First, so the measurements below already go to the https address of
            // a peer that redirects there.
            await Task.WhenAll(servers.Where(s => s.Enabled)
                .Select(server => _clientFactory.ProbeHttpsUpgradeAsync(server, cancellationToken) ?? Task.FromResult(false)))
                .ConfigureAwait(false);

            // Parallel rather than sequential: each server's check is now
            // individually bounded (~28s worst case - see MeasureBandwidthMbpsAsync
            // and WanBandwidthMonitor.ClassifyAsync's own timeouts), but a sequential
            // loop still multiplies that by however many servers are actually due for
            // a recheck this cycle. WanBandwidthMonitor's cache is a
            // ConcurrentDictionary keyed per server, so concurrent refreshes for
            // different servers cannot race each other.
            await Task.WhenAll(servers.Where(s => s.Enabled).Select(async server =>
            {
                // Refresh records the same sample used by the link estimate. Let it
                // finish first so the link check can reuse it instead of downloading
                // a second 10 MB sample while the first is still in flight.
                await _bandwidthMonitor.RefreshIfDueAsync(server, cancellationToken).ConfigureAwait(false);
                await _bandwidthMonitor.MeasureLinkIfDueAsync(server, cancellationToken).ConfigureAwait(false);
            })).ConfigureAwait(false);
        }

        /// <summary>
        /// Pulls each Jellyfin friend's current per-user rules for this server's
        /// users (see <c>Peer/UserRules</c>). A push that was lost - the friend
        /// changed a rule while this server was down or unreachable - used to leave
        /// the old copy enforced forever; this makes every sync self-correcting.
        /// A failed or unsupported request keeps the stored rules. Never throws.
        /// </summary>
        private async Task PullFriendUserRulesAsync(IEnumerable<RemoteServer> servers, CancellationToken cancellationToken)
        {
            var friends = servers
                .Where(s => s.Enabled && s.Kind == ServerKind.Jellyfin && !string.IsNullOrEmpty(s.ApiKey))
                .ToList();
            var results = await Task.WhenAll(friends.Select(async server =>
            {
                try
                {
                    var client = _clientFactory.GetClient(server);
                    return (Server: server, Result: client == null ? null : await client.GetUserRulesAsync(cancellationToken).ConfigureAwait(false));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "[Federation] Could not pull per-user rules from {Server}", server.Name);
                    return (Server: server, Result: (PeerUserRulesResult?)null);
                }
            })).ConfigureAwait(false);

            var changed = false;
            foreach (var (server, result) in results)
            {
                if (result is not { Supported: true })
                {
                    continue;
                }

                if (server.PeerAllowsDownloads != result.AllowDownloads || server.PeerSharesFavorites != result.ShareFavorites)
                {
                    server.PeerAllowsDownloads = result.AllowDownloads;
                    server.PeerSharesFavorites = result.ShareFavorites;
                    changed = true;
                }

                var current = server.FriendUserAccessRules ?? new List<RemoteUserAccessRule>();
                if (SameRules(current, result.Rules))
                {
                    continue;
                }

                server.FriendUserAccessRules = result.Rules.ToList();
                changed = true;
                _logger.LogInformation(
                    "[Federation] {Server} has {Count} per-user rule(s) for this server's users (updated from their server)",
                    server.Name,
                    server.FriendUserAccessRules.Count);
            }

            if (changed)
            {
                Plugin.Instance?.SaveConfiguration();
            }
        }

        /// <summary>
        /// Re-applies friends' per-user rules to the library without contacting
        /// anyone: restamps the hide tags on every mapping that uses
        /// <paramref name="serverId"/> (all mappings when null) and updates user
        /// policies. Runs in the background as soon as the sync lock is free, so a
        /// rule change hides titles within seconds. Returns false when one is
        /// already queued.
        /// </summary>
        public bool QueueVisibilityRefresh(string? serverId, CancellationToken stoppingToken)
        {
            if (!_pendingVisibilityRefresh.TryAdd(serverId ?? string.Empty, 0))
            {
                return false;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    for (var attempt = 0; attempt < 120; attempt++)
                    {
                        if (await _syncLock.WaitAsync(0, stoppingToken).ConfigureAwait(false))
                        {
                            try
                            {
                                _pendingVisibilityRefresh.TryRemove(serverId ?? string.Empty, out _);
                                var config = Plugin.Instance?.Configuration;
                                if (config == null)
                                {
                                    return;
                                }

                                var mappings = (config.LibraryMappings ?? new List<LibraryMapping>())
                                    .Where(m => m.Enabled && (serverId == null
                                        || m.RemoteLibrarySources?.Any(src => src.ServerId == serverId) == true
                                        || m.RemoteServerIds.Contains(serverId)))
                                    .ToList();
                                foreach (var mapping in mappings)
                                {
                                    await _persistence.ReconcileMappingAsync(mapping, stoppingToken).ConfigureAwait(false);
                                }

                                await ApplyVisibilityPoliciesAsync(config, stoppingToken).ConfigureAwait(false);
                                _logger.LogInformation("[Federation] Re-applied friends' per-user rules to {Count} librar(ies)", mappings.Count);
                                return;
                            }
                            finally
                            {
                                _syncLock.Release();
                            }
                        }

                        // A sync is running; it applies the rules itself, but may have
                        // read them before this change arrived. Wait it out.
                        await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Jellyfin is shutting down.
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Federation] Re-applying friends' per-user rules failed");
                }
                finally
                {
                    _pendingVisibilityRefresh.TryRemove(serverId ?? string.Empty, out _);
                }
            });
            return true;
        }

        /// <summary>
        /// Asks each Jellyfin friend which of its libraries it shares with us right
        /// now (<c>Peer/Libraries</c>), for <see cref="IsRemovalAuthoritative"/>.
        /// A failed request leaves that friend unknown; it never counts as "nothing
        /// shared". Never throws.
        /// </summary>
        private async Task FetchSharedLibrariesAsync(IEnumerable<RemoteServer> servers, CancellationToken cancellationToken)
        {
            var run = new System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<string>?>(StringComparer.Ordinal);
            await Task.WhenAll(servers
                .Where(s => s.Enabled && s.Kind == ServerKind.Jellyfin && !string.IsNullOrEmpty(s.ApiKey) && !string.IsNullOrEmpty(s.Id))
                .Select(async server =>
                {
                    try
                    {
                        var client = _clientFactory.GetClient(server);
                        var libraries = client == null ? null : await client.GetLibrariesAsync(cancellationToken).ConfigureAwait(false);
                        run[server.Id] = libraries?
                            .Select(l => NormalizeLibraryId(l.Id.ToString()))
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "[Federation] Could not read which libraries {Server} shares", server.Name);
                        run[server.Id] = null;
                    }
                })).ConfigureAwait(false);
            _sharedLibrariesThisRun = run;
        }

        private static string NormalizeLibraryId(string? id)
            => Guid.TryParse(id, out var g) ? g.ToString("N") : (id ?? string.Empty).ToLowerInvariant();

        /// <summary>
        /// True when titles this friend no longer lists in <paramref name="mapping"/>
        /// were taken away on purpose, so they go now instead of after the usual
        /// two-sync confirmation and large-removal hold (those brakes exist for
        /// glitches, and made a revoked library linger, listed but unplayable).
        /// On purpose means: the friend told us its sharing changed a moment ago,
        /// or it answered that one of this mapping's libraries is no longer shared.
        /// </summary>
        internal bool IsRemovalAuthoritative(LibraryMapping mapping, RemoteServer server)
        {
            if (_sharingChangedUtc.TryGetValue(server.Id, out var noticed) && DateTime.UtcNow - noticed < SharingNoticeWindow)
            {
                return true;
            }

            var run = _sharedLibrariesThisRun;
            if (run == null || !run.TryGetValue(server.Id, out var shared) || shared == null)
            {
                return false;
            }

            return (mapping.RemoteLibrarySources ?? new List<RemoteLibrarySource>())
                .Where(s => s.ServerId == server.Id && !string.IsNullOrEmpty(s.RemoteLibraryId))
                .Any(s => !shared.Contains(NormalizeLibraryId(s.RemoteLibraryId)));
        }

        internal static bool SameRules(IReadOnlyList<RemoteUserAccessRule> a, IReadOnlyList<RemoteUserAccessRule> b)
            => System.Text.Json.JsonSerializer.Serialize(a) == System.Text.Json.JsonSerializer.Serialize(b);

        /// <summary>
        /// After items were restamped with hide tags, makes sure each restricted
        /// user's policy actually blocks their tag (and nobody else's does).
        /// </summary>
        private async Task ApplyVisibilityPoliciesAsync(PluginConfiguration config, CancellationToken cancellationToken)
        {
            if (_serviceProvider.GetService(typeof(FederationVisibilityService)) is FederationVisibilityService visibility)
            {
                await visibility.ApplyUserPoliciesAsync(config, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Refreshes all mappings from all configured remote servers.
        /// Failed servers leave their existing cache entries intact.
        /// </summary>
        public Task<SyncResult> SyncAllAsync(CancellationToken cancellationToken = default)
            => SyncAllCoreAsync(cancellationToken, automatic: false);

        /// <summary>Startup and scheduled refreshes can reuse recent Flex imports. Explicit refreshes never do.</summary>
        internal Task<SyncResult> SyncAutomaticallyAsync(CancellationToken cancellationToken)
            => SyncAllCoreAsync(cancellationToken, automatic: true);

        private async Task<SyncResult> SyncAllCoreAsync(CancellationToken cancellationToken, bool automatic)
        {
            if (!await _syncLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                _logger.LogInformation("[Federation] Sync already in progress; skipping this trigger");
                return new SyncResult { Success = true, Message = "A sync is already in progress; skipped", ItemCount = 0 };
            }

            var operationId = Guid.NewGuid().ToString();
            SyncProgressTracker.Start(operationId);

            try
            {
                var config = Plugin.Instance?.Configuration;
                if (config == null)
                {
                    return Failed("Plugin not initialized", operationId);
                }

                var mappings = config.LibraryMappings?.Where(m => m.Enabled).ToList() ?? new List<LibraryMapping>();
                if (mappings.Count == 0)
                {
                    BeginStatusRun(mappings, config, null);
                    SyncProgressTracker.Complete(operationId, true, "No mappings configured");
                    return new SyncResult { Success = true, Message = "No mappings configured", OperationId = operationId };
                }

                PruneOrphanedServerSources(mappings, config.RemoteServers ?? new List<RemoteServer>());
                PruneUnselectedServerSources();

                // A corrupt cache needs one complete pass: staggered partial
                // successes must not keep skipping one another indefinitely.
                _freshFlexSources = automatic && !_cache.DestructiveReconcileBlocked
                    ? FreshFlexSources(mappings, config) : null;
                BeginStatusRun(mappings, config, null);
                await RefreshWanBandwidthAsync(config.RemoteServers ?? new List<RemoteServer>(), cancellationToken).ConfigureAwait(false);
                await PullFriendUserRulesAsync(config.RemoteServers ?? new List<RemoteServer>(), cancellationToken).ConfigureAwait(false);
                await FetchSharedLibrariesAsync(config.RemoteServers ?? new List<RemoteServer>(), cancellationToken).ConfigureAwait(false);
                SyncProgressTracker.Update(operationId, 0, "Checking what each friend has");
                await PlanAllAsync(mappings, config, null, cancellationToken).ConfigureAwait(false);

                // One-time migration: items created before 0.0.16 never had
                // SeriesPresentationUniqueKey set (see FederationLibraryManager.
                // MaterializeItem), which is what the Shows/{id}/Seasons and
                // Shows/{id}/Episodes endpoints actually filter by - so they existed
                // in the database but were undiscoverable from the show page. Runs
                // across every mapping in this sync, then the flag is saved so it
                // never runs again. Note this deletes and recreates affected items
                // with the same deterministic id. Reconciliation checkpoints eligible
                // playback timelines before deleting the old rows.
                var needsNestedMigration = !config.MigratedTieredCreationV4;

                // V5 rebuilds items so they pick up IsVirtualItem = false and
                // Season.IndexNumber, and sweeps the duplicate seasons Jellyfin
                // created while those seasons had no index (see MigratedSeasonIndexV5).
                var needsSeasonIndexMigration = !config.MigratedSeasonIndexV5;

                // V6 rebuilds every federated item under the remapped CLR types
                // (FederatedEpisode, FederatedMovie, ...) that report LocationType =
                // Remote, so the web client stops painting them "Missing" (it keys that
                // off Type == Episode && LocationType == Virtual). Because ids derive
                // from the CLR type, a one-time recreate is required.
                var needsRemoteLocationMigration = !config.MigratedRemoteLocationV6;

                // V7 rebuilds every federated item so it picks up the remote stream URL
                // on item.Path. Without a path the static media source Jellyfin builds
                // is a placeholder, which is both unplayable itself and suppresses the
                // remote-content probe that would have filled in the codecs (see
                // MigratedRemotePathV7). Reconciliation only creates and deletes items,
                // never updates them in place, so a rebuild is the only way to apply it.
                var needsRemotePathMigration = !config.MigratedRemotePathV7;

                // V8 rebuilds every federated item back under Jellyfin's own CLR types.
                // The plugin subclasses V6 introduced made BaseItem.GetBaseItemKind()
                // throw (it parses the class name into the BaseItemKind enum), which
                // took down every API response and folder enumeration touching a
                // federated item. See MigratedStockTypesV8.
                var needsStockTypeMigration = !config.MigratedStockTypesV8;

                // V9 rebuilds every federated item once more so the IsShortcut/
                // ShortcutPath persisted on it by 0.0.26-0.0.29 gets cleared. Those
                // properties make Jellyfin's ProbeProvider try to read item.Path as a
                // local .strm file - which it isn't - throwing on every metadata
                // refresh (not just once) until the item is recreated. See
                // MigratedRemoveShortcutV9.
                var needsRemoveShortcutMigration = !config.MigratedRemoveShortcutV9;

                // V10 rebuilds every federated item on a Direct-mode WAN-capped server
                // so it picks up the always-stamped item.Path from 0.0.38 (see
                // MigratedPlaceholderPathV10) - without it, those items keep the
                // null-Path/Placeholder condition that hid their Play button forever.
                var needsPlaceholderPathMigration = !config.MigratedPlaceholderPathV10;

                // V11 rebuilds every streamable federated item so it picks up the
                // remote's real container instead of a stale "mp4" forced by an
                // older version of MaterializeItem (see MigratedContainerV11) - a
                // wrong container makes Jellyfin's transcoder demux the wrong
                // format entirely, which fails almost instantly and is why
                // federated playback was looping forever on some items.
                var needsContainerMigration = !config.MigratedContainerV11;

                int totalItems = 0;
                int failedSources = 0;
                for (int i = 0; i < mappings.Count; i++)
                {
                    var mapping = mappings[i];
                    cancellationToken.ThrowIfCancellationRequested();
                    SyncProgressTracker.Update(operationId, totalItems, $"Processing mapping {i + 1}/{mappings.Count}: {mapping.LocalLibraryName}");

                    if (RemovedSinceSyncStarted(mapping, config))
                    {
                        continue;
                    }

                    var result = await RefreshMappingAsync(mapping, config, cancellationToken).ConfigureAwait(false);
                    totalItems += result.ItemCount;
                    failedSources += result.FailedSources;
                    if (RemovedSinceSyncStarted(mapping, config))
                    {
                        continue;
                    }

                    var saved = await _persistence.TryReconcileMappingAsync(
                        mapping,
                        cancellationToken,
                        forceRecreateNested: needsNestedMigration || needsSeasonIndexMigration,
                        sweepSyntheticSeasons: needsSeasonIndexMigration,
                        forceRecreateAll: needsRemoteLocationMigration || needsRemotePathMigration || needsStockTypeMigration || needsRemoveShortcutMigration || needsPlaceholderPathMigration || needsContainerMigration).ConfigureAwait(false);
                    failedSources += FinishMappingPersistence(mapping, saved, cancellationToken);
                }

                if (needsNestedMigration || needsSeasonIndexMigration)
                {
                    config.MigratedTieredCreationV4 = true;
                    config.MigratedSeasonIndexV5 = true;
                    _logger.LogInformation("[Federation] One-time tiered-creation migration complete");
                }

                if (needsRemoteLocationMigration)
                {
                    config.MigratedRemoteLocationV6 = true;
                    _logger.LogInformation("[Federation] One-time remote-location (LocationType=Remote) migration complete");
                }

                if (needsRemotePathMigration)
                {
                    config.MigratedRemotePathV7 = true;
                    _logger.LogInformation("[Federation] One-time remote-path (streamable item.Path) migration complete");
                }

                if (needsStockTypeMigration)
                {
                    config.MigratedStockTypesV8 = true;
                    _logger.LogInformation("[Federation] One-time stock-CLR-type migration complete");
                }

                if (needsRemoveShortcutMigration)
                {
                    config.MigratedRemoveShortcutV9 = true;
                    _logger.LogInformation("[Federation] One-time IsShortcut-removal migration complete");
                }

                if (needsPlaceholderPathMigration)
                {
                    config.MigratedPlaceholderPathV10 = true;
                    _logger.LogInformation("[Federation] One-time WAN-capped Placeholder-path migration complete");
                }

                if (needsContainerMigration)
                {
                    config.MigratedContainerV11 = true;
                    _logger.LogInformation("[Federation] One-time container-fix (real remote container, not a stale forced \"mp4\") migration complete");
                }

                if (needsNestedMigration || needsSeasonIndexMigration || needsRemoteLocationMigration
                    || needsRemotePathMigration || needsStockTypeMigration || needsRemoveShortcutMigration
                    || needsPlaceholderPathMigration || needsContainerMigration)
                {
                    Plugin.Instance?.SaveConfiguration();
                }

                await ApplyVisibilityPoliciesAsync(config, cancellationToken).ConfigureAwait(false);
                await DiscoverFriendsOfFriendsAsync(cancellationToken).ConfigureAwait(false);

                await _cache.SaveAfterFullSyncAsync(
                    Status,
                    allowRecovery: failedSources == 0
                        && _freshFlexSources is not { Count: > 0 }
                        && ReferenceEquals(config, Plugin.Instance?.Configuration),
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                var success = failedSources == 0;
                var message = success
                    ? $"Refreshed {totalItems} items across {mappings.Count} mapping(s)"
                    : $"Refreshed {totalItems} items across {mappings.Count} mapping(s); {failedSources} source(s) failed (cached data preserved)";
                if (_freshFlexSources is { Count: > 0 })
                {
                    message += $"; skipped {_freshFlexSources.Count} fresh Flex source(s)";
                }

                SyncProgressTracker.Complete(operationId, success, message);
                RecordSyncOutcome(success, message, totalItems, failedSources);
                return new SyncResult
                {
                    Success = success,
                    ItemCount = totalItems,
                    FailedSources = failedSources,
                    Message = message,
                    OperationId = operationId
                };
            }
            catch (OperationCanceledException)
            {
                SyncProgressTracker.Complete(operationId, false, "Cancelled");
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Federation] Error during refresh");
                SyncProgressTracker.Complete(operationId, false, ex.Message);
                RecordSyncOutcome(false, ex.Message, 0, 0);
                return Failed(ex.Message, operationId);
            }
            finally
            {
                _freshFlexSources = null;
                _currentPlans = null;
                _sharedLibrariesThisRun = null;
                if (Status.Running)
                {
                    Status.EndRun();
                }

                _syncLock.Release();
            }
        }

        /// <summary>
        /// Sweeps cache entries whose server id no longer appears in
        /// <paramref name="remoteServers"/> at all - not merely disabled, but
        /// entirely absent from config. Every other prune in this file only ever
        /// runs as part of actively syncing a specific server (see
        /// <see cref="RefreshMappingAsync"/>) or an explicit admin delete (see
        /// <c>FederationController.DeleteServer</c>'s own call to
        /// <see cref="FederationItemCache.PruneServerSources"/>); once a server is
        /// removed from config by any other means, nothing ever revisits its
        /// now-orphaned cache entries again, since the main sync loop below only
        /// ever iterates <em>currently configured</em> servers - confirmed live as
        /// a real bug: thousands of items from a friend removed hours earlier were
        /// still sitting in the library because their source server was gone from
        /// config but never gone from the cache. Reusing the existing
        /// per-source-empty-set prune (same call <c>DeleteServer</c> already makes)
        /// means the reconciliation pass immediately after this in
        /// <see cref="SyncAllAsync"/> picks up the pruned cache state and deletes
        /// the now-unbacked materialized items the same way any other stale item
        /// already gets cleaned up - no separate deletion path needed.
        /// </summary>
        private void PruneOrphanedServerSources(IReadOnlyList<LibraryMapping> mappings, IReadOnlyList<RemoteServer> remoteServers)
        {
            var configuredServerIds = new HashSet<string>(remoteServers.Select(s => s.Id), StringComparer.OrdinalIgnoreCase);
            var emptySeen = new HashSet<Guid>();

            var heldByMapping = _cache.SourceServersByMapping();
            foreach (var mapping in mappings)
            {
                if (!heldByMapping.TryGetValue(mapping.LocalLibraryName, out var held)) continue;
                var orphanedServerIds = held.Where(id => !configuredServerIds.Contains(id));

                foreach (var orphanedServerId in orphanedServerIds)
                {
                    var removed = _cache.PruneServerSources(mapping.LocalLibraryName, orphanedServerId, emptySeen);
                    if (removed > 0)
                    {
                        _logger.LogInformation(
                            "[Federation] Swept {Count} cache entr{Suffix} in {Name} left behind by server {ServerId}, which is no longer in config",
                            removed,
                            removed == 1 ? "y" : "ies",
                            mapping.LocalLibraryName,
                            orphanedServerId);
                    }
                }
            }
        }

        /// <summary>
        /// Removes cached items whose server is still configured but has been
        /// unticked from a mapping (e.g. the admin unchecked the last library
        /// they were receiving from that friend). <see cref="RefreshMappingAsync"/>
        /// only visits servers that still have a source in the mapping, so without
        /// this sweep nothing ever prunes a server that was dropped entirely and
        /// its items stayed in the library forever. A library unticked while
        /// others from the same server remain is already handled by that
        /// server's own prune, so only whole servers are swept here. Mappings
        /// with no sources at all are left alone: they sync nothing either way
        /// and are not evidence of a deliberate deselection.
        /// </summary>
        /// <returns>The names of the mappings that lost entries.</returns>
        public IReadOnlyList<string> PruneUnselectedServerSources()
        {
            var config = Plugin.Instance?.Configuration;
            var affected = new List<string>();
            if (config?.LibraryMappings == null)
            {
                return affected;
            }

            var emptySeen = new HashSet<Guid>();

            // A linked server whose titles are set not to come here
            // (LinkCatalog) is swept like an unticked one - a deliberate choice,
            // never a network blip, so nothing is kept for it.
            var hidden = LinkCatalog.HiddenServerIds(config);
            var heldByMapping = _cache.SourceServersByMapping();
            foreach (var mapping in config.LibraryMappings.Where(m => m.Enabled))
            {
                var sources = mapping.RemoteLibrarySources ?? new List<RemoteLibrarySource>();
                if (sources.Count == 0 && hidden.Count == 0)
                {
                    continue;
                }

                var selectedServerIds = new HashSet<string>(sources.Select(s => s.ServerId).Where(id => !hidden.Contains(id)), StringComparer.OrdinalIgnoreCase);
                if (!heldByMapping.TryGetValue(mapping.LocalLibraryName, out var held)) continue;
                var dropped = held.Where(id => !selectedServerIds.Contains(id) && (sources.Count > 0 || hidden.Contains(id)));

                foreach (var serverId in dropped)
                {
                    var removed = _cache.PruneServerSources(mapping.LocalLibraryName, serverId, emptySeen);
                    if (removed > 0)
                    {
                        _logger.LogInformation(
                            "[Federation] Removed {Count} item(s) from {Name} that came from server {ServerId}, which is no longer selected for it",
                            removed,
                            mapping.LocalLibraryName,
                            serverId);
                        if (!affected.Contains(mapping.LocalLibraryName, StringComparer.OrdinalIgnoreCase))
                        {
                            affected.Add(mapping.LocalLibraryName);
                        }
                    }
                }
            }

            return affected;
        }

        /// <summary>
        /// Refreshes a specific server by its ID (refreshes all mappings that use it).
        /// </summary>
        public Task<SyncResult> SyncServerAsync(string serverId, CancellationToken cancellationToken = default)
            => SyncSelectedAsync(serverId, null, cancellationToken);

        // Keep all siblings of a changed Flex library together. The prune key is
        // (server, mapping), so a single changed folder cannot be synced alone.
        private async Task<SyncResult> SyncSelectedAsync(string serverId, HashSet<LibraryMapping>? selected, CancellationToken cancellationToken)
        {
            if (!await _syncLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                _logger.LogInformation("[Federation] Sync already in progress; skipping this trigger");
                return new SyncResult { Success = true, Message = "A sync is already in progress; skipped", ItemCount = 0 };
            }

            try
            {
                var config = Plugin.Instance?.Configuration;
                var server = config?.RemoteServers?.Find(s => s.Id == serverId);
                if (server == null)
                {
                    return Failed("Server not found");
                }

                var mappings = config!.LibraryMappings?
                    .Where(m => m.Enabled && (selected == null || selected.Contains(m))
                        && (m.RemoteLibrarySources?.Any(s => s.ServerId == serverId) == true || m.RemoteServerIds.Contains(serverId)))
                    .ToList();

                if (mappings == null || mappings.Count == 0)
                {
                    return Failed("No mappings use this server");
                }

                BeginStatusRun(mappings, config!, serverId);
                await RefreshWanBandwidthAsync(new[] { server }, cancellationToken).ConfigureAwait(false);
                await PullFriendUserRulesAsync(new[] { server }, cancellationToken).ConfigureAwait(false);
                await FetchSharedLibrariesAsync(new[] { server }, cancellationToken).ConfigureAwait(false);
                await PlanAllAsync(mappings, config!, serverId, cancellationToken).ConfigureAwait(false);

                // Same one-time migrations as SyncAllAsync (see there for details). The
                // global flags are only ever set by SyncAllAsync, since this only covers
                // mappings tied to one server - setting them here could skip mappings on
                // other servers that haven't had a full sync yet.
                var needsNestedMigration = !config!.MigratedTieredCreationV4;
                var needsSeasonIndexMigration = !config!.MigratedSeasonIndexV5;
                var needsRemoteLocationMigration = !config!.MigratedRemoteLocationV6;
                var needsRemotePathMigration = !config!.MigratedRemotePathV7;
                var needsStockTypeMigration = !config!.MigratedStockTypesV8;
                var needsRemoveShortcutMigration = !config!.MigratedRemoveShortcutV9;
                var needsPlaceholderPathMigration = !config!.MigratedPlaceholderPathV10;
                var needsContainerMigration = !config!.MigratedContainerV11;

                int total = 0;
                int failedSources = 0;
                foreach (var mapping in mappings)
                {
                    if (RemovedSinceSyncStarted(mapping, config!))
                    {
                        continue;
                    }

                    var result = await RefreshMappingAsync(mapping, config!, cancellationToken, onlyServerId: serverId).ConfigureAwait(false);
                    total += result.ItemCount;
                    failedSources += result.FailedSources;
                    if (RemovedSinceSyncStarted(mapping, config!))
                    {
                        continue;
                    }

                    var saved = await _persistence.TryReconcileMappingAsync(
                        mapping,
                        cancellationToken,
                        forceRecreateNested: needsNestedMigration || needsSeasonIndexMigration,
                        sweepSyntheticSeasons: needsSeasonIndexMigration,
                        forceRecreateAll: needsRemoteLocationMigration || needsRemotePathMigration || needsStockTypeMigration || needsRemoveShortcutMigration || needsPlaceholderPathMigration || needsContainerMigration).ConfigureAwait(false);
                    failedSources += FinishMappingPersistence(mapping, saved, cancellationToken);
                }

                await ApplyVisibilityPoliciesAsync(config!, cancellationToken).ConfigureAwait(false);
                await _cache.SaveAfterSelectedSyncAsync().ConfigureAwait(false);
                var success = failedSources == 0;
                var serverMessage = success
                    ? $"Refreshed {total} items from {server.Name}"
                    : $"Refreshed {total} items from {server.Name}; {failedSources} source(s) failed (cached data preserved)";
                RecordSyncOutcome(success, serverMessage, total, failedSources);
                return new SyncResult
                {
                    Success = success,
                    ItemCount = total,
                    FailedSources = failedSources,
                    Message = serverMessage
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Federation] Error syncing server {ServerId}", serverId);

                // Mirrors SyncAllAsync's catch. Without this the health banner keeps
                // reporting the previous run's success after a per-server refresh
                // throws - the precise "stopped working but looks fine" state the
                // banner exists to eliminate.
                RecordSyncOutcome(false, ex.Message, 0, 0);
                return Failed(ex.Message);
            }
            finally
            {
                _currentPlans = null;
                _sharedLibrariesThisRun = null;
                if (Status.Running)
                {
                    Status.EndRun();
                }

                _syncLock.Release();
            }
        }

        /// <summary>
        /// Runs friends-of-friends discovery as part of the normal sync cycle (a
        /// no-op unless AllowFriendsOfFriends is on - see
        /// FederationFriendService.DiscoverFriendsOfFriendsAsync). Best-effort: a
        /// failure here must never fail the sync that items actually depend on.
        /// FederationFriendService is DI-scoped (it needs IAuthenticationManager,
        /// which Jellyfin registers scoped), but this service is a singleton, so a
        /// short-lived scope is created here rather than injecting it directly -
        /// the standard pattern for a singleton that needs a scoped dependency.
        /// </summary>
        private async Task DiscoverFriendsOfFriendsAsync(CancellationToken cancellationToken)
        {
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var friends = scope.ServiceProvider.GetRequiredService<FederationFriendService>();
                var discovered = await friends.DiscoverFriendsOfFriendsAsync(cancellationToken).ConfigureAwait(false);
                if (discovered > 0)
                {
                    _logger.LogInformation("[Federation] Friends-of-friends discovery sent {Count} new friend request(s)", discovered);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Federation] Friends-of-friends discovery failed (non-fatal)");
            }
        }

        private async Task<MappingSyncResult> RefreshMappingAsync(
            LibraryMapping mapping,
            PluginConfiguration config,
            CancellationToken cancellationToken,
            string? onlyServerId = null)
        {
            _logger.LogInformation("[Federation] Refreshing mapping {Name}", mapping.LocalLibraryName);

            int total = 0;
            int failedSources = 0;

            // Grouped by server, not iterated source-by-source: PruneServerSources
            // only scopes by (mapping, serverId), not by which specific
            // RemoteLibrarySource an item came from. Pruning after each individual
            // source - the old shape of this loop - meant a mapping with more than
            // one source from the same friend (e.g. two of their folders both
            // feeding this one local library, or one shared and one since declined)
            // would wipe out whatever the OTHER source for that same server had
            // just synced moments earlier in the same cycle, since it isn't in the
            // "just synced" source's own seen set - and the next cycle would
            // flip the deletion the other way. Grouping and pruning once per
            // server, after every one of its sources for this mapping has been
            // attempted, is what actually lets two sources from the same server
            // coexist without erasing each other.
            var sourcesByServer = (mapping.RemoteLibrarySources ?? new List<RemoteLibrarySource>())
                .Where(s => onlyServerId == null || s.ServerId == onlyServerId)
                .GroupBy(s => s.ServerId);

            foreach (var serverSources in sourcesByServer)
            {
                var server = config.RemoteServers?.Find(s => s.Id == serverSources.Key);
                if (server == null || !server.Enabled)
                {
                    _logger.LogWarning("[Federation] Skipping disabled/missing server {ServerId}", serverSources.Key);
                    foreach (var skipped in serverSources)
                    {
                        Status.Fail(StatusKey(mapping, skipped), server == null
                            ? "This friend was removed. Remove the library on the Libraries tab, or add the friend again."
                            : "This friend is turned off on the Friends tab, so it wasn't synced.");
                    }
                    continue;
                }

                if (LinkCatalog.IsHiddenLinkedSource(server))
                {
                    // Set on the link not to bring its titles here: nothing is
                    // fetched, and what came before goes (deliberately, not as
                    // a failure), so the library loses them now.
                    var hiddenRemoved = _cache.PruneServerSources(mapping.LocalLibraryName, server.Id, new HashSet<Guid>());
                    if (hiddenRemoved > 0)
                    {
                        _logger.LogInformation("[Federation] Removed {Count} title(s) of linked server {Name} from {Mapping}: the link is set not to bring its titles here", hiddenRemoved, server.Name, mapping.LocalLibraryName);
                    }

                    foreach (var skipped in serverSources)
                    {
                        Status.Succeed(StatusKey(mapping, skipped));
                    }

                    continue;
                }

                var flexContext = server.Kind == ServerKind.JellyfinAccount ? FlexContext(mapping, server, serverSources, config) : null;
                var anyDenied = false;
                var anySkipped = false;
                HashSet<Guid>? seenAcrossServer = null;
                var anyFailed = false;
                var pluginMissing = false;

                foreach (var source in serverSources)
                {
                    if (flexContext != null && FlexDenied(server, source))
                    {
                        Status.Fail(StatusKey(mapping, source), "This Flex library is not allowed. Its cached titles were kept.");
                        anyDenied = true;
                        continue;
                    }

                    if (_freshFlexSources?.Contains(StatusKey(mapping, source)) == true)
                    {
                        anySkipped = true;
                        continue;
                    }

                    SourceSyncResult result;
                    try
                    {
                        result = await RefreshSourceAsync(mapping, server, source, config, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "[Federation] Error refreshing source {Source} on {Server}", source.RemoteLibraryName, server.Name);
                        Status.Fail(StatusKey(mapping, source), $"Unexpected error while syncing from {server.Name}: {ex.Message}");
                        anyFailed = true;
                        continue;
                    }

                    if (result.PluginMissing)
                    {
                        // Only ever set for a server that answered as a live
                        // Jellyfin without Federation installed - never for an
                        // unreachable one (see GetFederationPeerStatusAsync,
                        // which reports anything it cannot verify as Unknown,
                        // handled as an ordinary failure below). The same for
                        // every source on this server within one cycle, so
                        // there's no need to keep checking its other sources.
                        pluginMissing = true;
                        break;
                    }

                    if (result.Failed)
                    {
                        anyFailed = true;
                        continue;
                    }

                    total += result.Count;
                    // Each source hands off its private set. Most mappings have
                    // one source per friend, so there is no second copy to build.
                    if (seenAcrossServer == null) seenAcrossServer = result.SeenRemoteItemIds;
                    else seenAcrossServer.UnionWith(result.SeenRemoteItemIds);
                }

                if (pluginMissing)
                {
                    // A confirmed absence means "this server is no longer a
                    // federation peer", so its items are actively removed rather
                    // than left stale, same as if the server had been deleted
                    // outright (see DeleteServer) - regardless of what its other
                    // sources for this mapping reported.
                    var removedForMissingPlugin = PruneSafely(mapping, server, new HashSet<Guid>());
                    if (removedForMissingPlugin > 0)
                    {
                        _logger.LogInformation(
                            "[Federation] Removed {Count} item(s) from {Mapping} sourced from {Server} (Federation plugin no longer detected there)",
                            removedForMissingPlugin,
                            mapping.LocalLibraryName,
                            server.Name);
                    }

                    continue;
                }

                if (anyFailed || anyDenied)
                {
                    failedSources++;
                }

                // Never prune or renew a stamp from an incomplete fetch. A known
                // denial is different: all granted libraries can still be stamped,
                // but the server-wide seen set cannot authorize any removals.
                if (anyFailed || anySkipped || seenAcrossServer == null)
                {
                    continue;
                }

                var pruned = anyDenied ? 0 : PruneSafely(mapping, server, seenAcrossServer, IsRemovalAuthoritative(mapping, server));
                if (flexContext != null)
                {
                    var groupKey = FederationItemCache.RemovalKey(mapping.LocalLibraryName, server.Id);
                    if (anyDenied)
                    {
                        seenAcrossServer.UnionWith(_cache.RemoteIdsHeldFor(mapping.LocalLibraryName, server.Id));
                    }
                    else if (_cache.GetPendingRemoval(groupKey) is { } pending)
                    {
                        seenAcrossServer.UnionWith(pending.Missing);
                    }

                    _cache.SetSyncIndex(FlexIndexKey(mapping, server.Id), new SyncIndexSnapshot
                    {
                        Context = FlexFingerprint(flexContext, seenAcrossServer)
                    });
                }

                if (pruned > 0)
                {
                    _logger.LogInformation("[Federation] Pruned {Count} stale entries for {Server} in {Mapping}", pruned, server.Name, mapping.LocalLibraryName);
                }
            }

            return new MappingSyncResult(total, failedSources);
        }

        /// <summary>
        /// Removes this friend's titles that its complete list no longer contains,
        /// with two brakes. A title goes only when it was also missing from the
        /// previous complete sync, so a friend that is briefly half-scanned or
        /// misreports once costs nothing. And a large removal (more than
        /// <see cref="LargeRemovalMinimum"/> titles and more than
        /// <see cref="LargeRemovalShare"/> of what this friend has here) waits until
        /// the admin confirms it: every mass deletion so far came from a bug or a
        /// misreading, not from a friend really deleting a tenth of a library.
        /// Returns how many entries were removed.
        /// </summary>
        private int PruneSafely(LibraryMapping mapping, RemoteServer server, HashSet<Guid> seen, bool authoritative = false)
        {
            var key = FederationItemCache.RemovalKey(mapping.LocalLibraryName, server.Id);
            if (authoritative)
            {
                var revoked = _cache.PruneServerSources(mapping.LocalLibraryName, server.Id, seen);
                _cache.SetPendingRemoval(key, new PendingRemoval());
                if (revoked > 0)
                {
                    _logger.LogInformation(
                        "[Federation] {Server} no longer shares {Count} title(s) in {Mapping}; removed them now",
                        server.Name,
                        revoked,
                        mapping.LocalLibraryName);
                }

                foreach (var source in (mapping.RemoteLibrarySources ?? new List<RemoteLibrarySource>()).Where(s => s.ServerId == server.Id))
                {
                    Status.Update(StatusKey(mapping, source), s =>
                    {
                        s.Removed = revoked;
                        s.WaitingRemovals = 0;
                        s.HeldRemovals = 0;
                    });
                }

                return revoked;
            }

            var missingNow = _cache.CollectHeldIds(mapping.LocalLibraryName, server.Id, seen);
            var pending = _cache.GetPendingRemoval(key) ?? new PendingRemoval();
            var confirmed = missingNow.Where(pending.Missing.Contains).ToHashSet();
            var firstTime = missingNow.Count - confirmed.Count;
            var held = confirmed.Count > LargeRemovalMinimum
                ? _cache.RemoteIdsHeldFor(mapping.LocalLibraryName, server.Id) : null;
            var large = held != null && confirmed.Count > held.Count * LargeRemovalShare;

            int removed;
            if (large && !pending.Approved)
            {
                removed = _cache.PruneServerSources(mapping.LocalLibraryName, server.Id, held!);
                if (pending.HeldCount == 0)
                {
                    _logger.LogWarning(
                        "[Federation] {Server} no longer lists {Count} of {Total} title(s) in {Mapping}; holding the removal until it is confirmed on the Libraries tab",
                        server.Name,
                        confirmed.Count,
                        held!.Count,
                        mapping.LocalLibraryName);
                }

                _cache.SetPendingRemoval(key, new PendingRemoval
                {
                    Missing = missingNow,
                    HeldCount = confirmed.Count,
                    HeldSinceUtc = pending.HeldSinceUtc ?? DateTime.UtcNow
                });
            }
            else
            {
                missingNow.ExceptWith(confirmed);
                var keep = seen;
                if (missingNow.Count != 0)
                {
                    keep = new HashSet<Guid>(seen);
                    keep.UnionWith(missingNow);
                }
                removed = _cache.PruneServerSources(mapping.LocalLibraryName, server.Id, keep);
                _cache.SetPendingRemoval(key, missingNow.Count == 0 ? null : new PendingRemoval { Missing = missingNow });
                if (firstTime > 0)
                {
                    _logger.LogInformation(
                        "[Federation] {Server} no longer lists {Count} title(s) in {Mapping}; they are removed if still missing at the next sync",
                        server.Name,
                        firstTime,
                        mapping.LocalLibraryName);
                }
            }

            var heldCount = large && !pending.Approved ? confirmed.Count : 0;
            var waiting = large && !pending.Approved ? 0 : firstTime;
            foreach (var source in (mapping.RemoteLibrarySources ?? new List<RemoteLibrarySource>()).Where(s => s.ServerId == server.Id))
            {
                Status.Update(StatusKey(mapping, source), s =>
                {
                    s.Removed = removed;
                    s.WaitingRemovals = waiting;
                    s.HeldRemovals = heldCount;
                });
            }

            return removed;
        }

        private async Task<SourceSyncResult> RefreshSourceAsync(
            LibraryMapping mapping,
            RemoteServer server,
            RemoteLibrarySource source,
            PluginConfiguration config,
            CancellationToken cancellationToken)
        {
            var statusKey = StatusKey(mapping, source);

            // A full sync checks every library before downloading anything (see
            // SyncAllAsync); anything else plans its own library here.
            var plan = _currentPlans != null && _currentPlans.TryGetValue(statusKey, out var planned)
                ? planned
                : await PlanSourceAsync(mapping, server, source, config, cancellationToken).ConfigureAwait(false);

            // A server that isn't another Jellyfin federation peer (Plex today,
            // see IExternalCatalogProvider) speaks its own protocol and has no
            // federation plugin to probe for, so it takes a separate path
            // entirely - it still lands in the same cache through the same
            // UpsertRemoteItem below.
            var externalProvider = _externalCatalogs.For(server);
            if (plan.External && externalProvider != null)
            {
                Status.Update(statusKey, s => s.State = FederationSyncStatus.Downloading);
                var external = await RefreshExternalSourceAsync(mapping, server, source, config, externalProvider, cancellationToken).ConfigureAwait(false);
                if (external.Failed)
                {
                    Status.Fail(statusKey, externalProvider.Kind == ServerKind.JellyfinAccount
                        ? "Flex couldn't import a complete catalog. Cached titles were kept. Check account access and retry after the source finishes scanning."
                        : $"{server.Name} didn't return this library. Titles already here were kept; the Log tab has details.");
                }
                else
                {
                    Status.Update(statusKey, s =>
                    {
                        s.Total = external.Count;
                        s.Downloaded = external.Count;
                        s.State = FederationSyncStatus.Saving;
                    });
                }

                return external;
            }

            if (plan.PluginMissing)
            {
                return SourceSyncResult.PluginMissingResult();
            }

            if (plan.Failed || plan.Client == null)
            {
                return SourceSyncResult.Failure();
            }

            var client = plan.Client;
            var seen = new HashSet<Guid>();
            int total = 0;
            Status.Update(statusKey, s => s.State = FederationSyncStatus.Downloading);
            if (plan.Legacy)
            {
                foreach (var mediaType in MediaTypesFor(mapping))
                {
                    var count = await FetchAndUpsertPagesAsync(mapping, server, source, config, client, mediaType, seen, cancellationToken, statusKey).ConfigureAwait(false);
                    if (count == null)
                    {
                        Status.Fail(statusKey, $"Downloading {source.RemoteLibraryName} from {server.Name} failed part-way. Nothing was removed; the Log tab has details.");
                        return SourceSyncResult.Failure();
                    }

                    total += count.Value;
                }
            }
            else
            {
                foreach (var indexPlan in plan.ByType)
                {
                    var count = await ApplyIndexPlanAsync(indexPlan, mapping, server, source, config, client, seen, cancellationToken).ConfigureAwait(false);
                    if (count == null)
                    {
                        return SourceSyncResult.Failure();
                    }

                    total += count.Value;
                }
            }

            Status.Update(statusKey, s =>
            {
                s.Total ??= total;
                s.State = FederationSyncStatus.Saving;
            });
            _logger.LogInformation("[Federation] Refreshed {Count} items from {Server}/{Library}", total, server.Name, source.RemoteLibraryName);
            return new SourceSyncResult(total, false, false, seen);
        }

        /// <summary>
        /// Sync path for a non-Jellyfin server (see
        /// <see cref="IExternalCatalogProvider"/>). The provider handles paging
        /// and protocol and hands back items already translated into
        /// <see cref="MediaBrowser.Model.Dto.BaseItemDto"/>, so from here on this
        /// is the same upsert - dedup, episode/season nesting, incoming filter -
        /// that a Jellyfin peer's items go through.
        /// </summary>
        private async Task<SourceSyncResult> RefreshExternalSourceAsync(
            LibraryMapping mapping,
            RemoteServer server,
            RemoteLibrarySource source,
            PluginConfiguration config,
            IExternalCatalogProvider provider,
            CancellationToken cancellationToken)
        {
            IReadOnlyList<ExternalItem>? items;
            var flex = provider.Kind == ServerKind.JellyfinAccount;
            var flexKey = flex ? StatusKey(mapping, source) : null;
            bool CurrentFlexSource() => server.Enabled && server.Kind == ServerKind.JellyfinAccount && !FlexDenied(server, source)
                && Plugin.Instance?.Configuration is { } current && current.RemoteServers?.Contains(server) == true
                && current.LibraryMappings?.Contains(mapping) == true && mapping.Enabled
                && mapping.RemoteLibrarySources?.Contains(source) == true && flexKey == StatusKey(mapping, source);
            try
            {
                if (flex && !CurrentFlexSource()) return SourceSyncResult.Failure();
                items = await provider.GetItemsAsync(server, source.RemoteLibraryId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (flex) _logger.LogWarning("[Federation] Flex catalog fetch failed");
                else _logger.LogWarning(ex, "[Federation] Failed to fetch items from {Kind} server {Server}", server.Kind, server.Name);
                return SourceSyncResult.Failure();
            }

            if (items == null || (flex && !CurrentFlexSource()))
            {
                // Distinct from an empty library: a failed fetch preserves the
                // cache instead of pruning this server's whole catalog.
                return SourceSyncResult.Failure();
            }

            var seen = new HashSet<Guid>();
            var total = 0;
            var flexParents = flex ? new Dictionary<Guid, string>() : null;
            var flexCollisions = flex ? FlexCatalogSnapshot.CollidingChildIds(items, cancellationToken) : null;

            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    if (!IncomingContentFilterService.IsAllowedByIncomingFilter(config.IncomingFilter, item.Dto, FederationRating.Resolve(_cache, server.Id, item.Dto.Id, item.Dto.OfficialRating)))
                    {
                        continue;
                    }

                    // Flex returns a validated, parent-first tree. Never resurrect a
                    // filtered parent from the cache or synthesize over a real season.
                    string? flexParentKey = null;
                    if (flexParents != null && item.Dto.Type is Jellyfin.Data.Enums.BaseItemKind.Season or Jellyfin.Data.Enums.BaseItemKind.Episode)
                    {
                        if (item.Dto.ParentId is not Guid parent) return SourceSyncResult.Failure();
                        if (!flexParents.TryGetValue(parent, out flexParentKey)) continue;
                    }

                    FederatedCacheEntry? entry;
                    if (flexParentKey != null && flexCollisions!.Contains(item.Dto.Id))
                        entry = _cache.UpsertDistinctChild(mapping.LocalLibraryName, server.Id, item.Dto, server.Priority, flexParentKey);
                    else if (flexParentKey != null && item.Dto.Type == Jellyfin.Data.Enums.BaseItemKind.Season)
                    {
                        // Use the same parent-scoped key as a friend's inferred season,
                        // but retain the real Flex season DTO (including poster and overview).
                        entry = item.Dto.IndexNumber is >= 0
                            ? _cache.UpsertByProviderId(mapping.LocalLibraryName, "federation-season",
                                $"{HashKey(flexParentKey)}:{item.Dto.IndexNumber.Value}", item.Dto, server.Id, item.Dto.Id,
                                server.Priority, "Season", flexParentKey)
                            : _cache.UpsertRaw(mapping.LocalLibraryName, server.Id, item.Dto.Id, item.Dto, server.Priority, "Season", flexParentKey);
                    }
                    else entry = UpsertRemoteItem(mapping, item.Dto, server, config, seen, flexParentKey);
                    if (entry == null)
                    {
                        if (flexParents != null) return SourceSyncResult.Failure();
                        // Orphaned episode (its series wasn't synced this cycle) -
                        // deliberately not marked seen, same as the Jellyfin path.
                        continue;
                    }

                    // The provider's own id for this item, which the stream path
                    // needs because the Guid above is derived from it one-way.
                    if (flexParents != null && item.Dto.Type is Jellyfin.Data.Enums.BaseItemKind.Series or Jellyfin.Data.Enums.BaseItemKind.Season)
                        flexParents.Add(item.Dto.Id, entry.Key);
                    entry.SetNativeId(server.Id, item.Dto.Id, item.NativeId);
                    seen.Add(item.Dto.Id);
                    total++;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (flex) _logger.LogWarning("[Federation] Flex catalog import failed");
                    else _logger.LogWarning(ex, "[Federation] Failed to upsert {Kind} item {Name}", server.Kind, item.Dto.Name);
                    return SourceSyncResult.Failure();
                }
            }

            _logger.LogInformation(
                "[Federation] Refreshed {Count} items from {Kind} server {Server}/{Library}",
                total,
                server.Kind,
                server.Name,
                source.RemoteLibraryName);
            return new SourceSyncResult(total, false, false, seen);
        }

        private async Task<int?> FetchAndUpsertPagesAsync(
            LibraryMapping mapping,
            RemoteServer server,
            RemoteLibrarySource source,
            PluginConfiguration config,
            RemoteServerClient client,
            string mediaType,
            HashSet<Guid> seen,
            CancellationToken cancellationToken,
            string? statusKey = null)
        {
            int total = 0;
            int pageSize = CatalogPageSize;
            int startIndex = 0;
            int pageNumber = 1;
            int? cursor = null;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = await client.GetItemsAsync(
                    userId: server.UserId,
                    mediaType: mediaType,
                    parentId: source.RemoteLibraryId,
                    startIndex: startIndex,
                    limit: pageSize,
                    cancellationToken: cancellationToken,
                    cursor: cursor).ConfigureAwait(false);

                if (page == null)
                {
                    return null;
                }

                // Null for an older peer, which then keeps paging by startIndex.
                cursor = (page as PeerCatalogPage.RemoteItemPage)?.NextCursor;
                if (statusKey != null)
                {
                    Status.Update(statusKey, st => st.Downloaded += page.Count);
                }

                var totalRecordCount = (page as PeerCatalogPage.RemoteItemPage)?.TotalRecordCount;

                foreach (var remoteItem in page)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        // A remote server running this same plugin stamps a
                        // FederationKey provider id on every item it federated in
                        // from somewhere else. Re-importing those would boomerang
                        // content back to servers that already have it (or already
                        // gave it away) as a second, episode-less "federation-like"
                        // copy sitting next to the real one - and in a topology
                        // where two servers federate from each other, would loop
                        // forever. Only pull in content the remote server actually
                        // owns.
                        if (!PeerCatalogPage.IsOwned(remoteItem))
                        {
                            continue;
                        }

                        // Receiving-side incoming filter (types, rating ceiling, blocked
                        // tags/genres). Blocks before upsert so the item never lands
                        // in the cache at all — cheaper than materializing then hiding.
                        if (!IncomingContentFilterService.IsAllowedByIncomingFilter(config.IncomingFilter, remoteItem, FederationRating.Resolve(_cache, server.Id, remoteItem.Id, remoteItem.OfficialRating)))
                        {
                            continue;
                        }

                        if (UpsertRemoteItem(mapping, remoteItem, server, config, seen) != null)
                        {
                            seen.Add(remoteItem.Id);
                            total++;
                        }

                        // else: skipped as an orphaned episode (its series wasn't
                        // synced this cycle) - deliberately not added to `seen`, so
                        // PruneServerSources does not treat a correctly parented copy
                        // already persisted from an earlier, successful sync as
                        // vanished and delete it.
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[Federation] Failed to upsert item {Name}", remoteItem.Name);
                        return null;
                    }
                }

                if (page.Count < pageSize)
                {
                    var hasMore = (page as PeerCatalogPage.RemoteItemPage)?.HasMore;
                    if (hasMore == false)
                    {
                        // New peer: it already proved exhaustion server-side, so
                        // no probe fetch is needed - this is the common EOF path
                        // going forward.
                        break;
                    }

                    if (PeerCatalogPage.RemoteItemPage.HasMoreRecords(startIndex, page.Count, totalRecordCount))
                    {
                        _logger.LogWarning(
                            "[Federation] Catalog page for {Source} was truncated ({Count} of {PageSize} at {Start}; total {Total}); keeping cached items",
                            source.RemoteLibraryName,
                            page.Count,
                            pageSize,
                            startIndex,
                            totalRecordCount);
                        return null;
                    }

                    // Empty last page: the remote is exhausted. A short non-empty
                    // page is only EOF when TotalRecordCount is a real catalog total
                    // (larger than this page). Peer/Items reports the page length as
                    // TotalRecordCount, so that case needs a follow-up fetch.
                    if (page.Count > 0
                        && (totalRecordCount is not int knownTotal || knownTotal == page.Count))
                    {
                        var next = await client.GetItemsAsync(
                            userId: server.UserId,
                            mediaType: mediaType,
                            parentId: source.RemoteLibraryId,
                            startIndex: startIndex + page.Count,
                            limit: 1,
                            cancellationToken: cancellationToken,
                            cursor: cursor).ConfigureAwait(false);
                        if (next == null)
                        {
                            return null;
                        }

                        var nextTotal = (next as PeerCatalogPage.RemoteItemPage)?.TotalRecordCount;
                        if (next.Count > 0 || PeerCatalogPage.RemoteItemPage.HasMoreRecords(startIndex + page.Count, next.Count, nextTotal))
                        {
                            _logger.LogWarning(
                                "[Federation] Catalog page for {Source} was truncated ({Count} of {PageSize} at {Start}); keeping cached items",
                                source.RemoteLibraryName,
                                page.Count,
                                pageSize,
                                startIndex);
                            return null;
                        }
                    }

                    break;
                }

                startIndex += pageSize;
                pageNumber++;
                if (pageNumber > MaxCatalogPages)
                {
                    _logger.LogWarning(
                        "[Federation] Safety cap reached at {MaxPages} pages for {Source}; keeping cached items",
                        MaxCatalogPages,
                        source.RemoteLibraryName);
                    return null;
                }
            }

            return total;
        }

        /// <summary>
        /// What the check phase found for one friend library, before anything
        /// is downloaded. Built for every library at the start of a sync so the
        /// settings page can show how much each will transfer.
        /// </summary>
        private sealed class SourcePlan
        {
            public RemoteServerClient? Client { get; set; }

            public bool External { get; set; }

            public bool PluginMissing { get; set; }

            /// <summary>An older friend without the title list: page through everything.</summary>
            public bool Legacy { get; set; }

            public bool Failed { get; set; }

            public List<IndexPlan> ByType { get; } = new();
        }

        /// <summary>One item type of one friend library: the friend's title list against what is stored here.</summary>
        private sealed class IndexPlan
        {
            public string Key { get; init; } = string.Empty;

            public string MediaType { get; init; } = string.Empty;

            public Dictionary<Guid, string> Index { get; init; } = new();

            public SyncIndexSnapshot? Unchanged { get; init; }
            public int Count => Unchanged?.Items.Count ?? Index.Count;

            public SyncIndexSnapshot Next { get; init; } = new();

            public bool Full { get; init; }

            public List<(Guid Id, Guid? Season)> Keep { get; } = new();

            public List<Guid> ToFetch { get; } = new();

            public HashSet<Guid> Changed { get; } = new();

            public int Removed { get; set; }
        }

        /// <summary>
        /// Runs a friend request, retrying a failed one (null) after each of
        /// <see cref="RetryDelays"/>, so one network hiccup does not fail a whole
        /// library.
        /// </summary>
        private async Task<T?> WithRetriesAsync<T>(Func<Task<T?>> attempt, string what, RemoteServer server, CancellationToken cancellationToken)
            where T : class
        {
            for (var i = 0; ; i++)
            {
                var result = await attempt().ConfigureAwait(false);
                if (result != null || i >= RetryDelays.Length)
                {
                    return result;
                }

                _logger.LogInformation("[Federation] {What} from {Server} failed; retrying in {Seconds:0} s", what, server.Name, RetryDelays[i].TotalSeconds);
                await Task.Delay(RetryDelays[i], cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// A sync works on the library list from when it started. A library removed
        /// or switched off in the settings meanwhile used to be downloaded and
        /// written anyway - into a library that was being deleted, which failed and
        /// left its titles in the cache. Its downloaded titles are dropped instead.
        /// </summary>
        private bool RemovedSinceSyncStarted(LibraryMapping mapping, PluginConfiguration syncConfig)
        {
            var current = Plugin.Instance?.Configuration;
            if (current == null || ReferenceEquals(current, syncConfig))
            {
                return false;
            }

            var stillThere = current.LibraryMappings?.Any(m => m.Enabled
                && string.Equals(m.LocalLibraryName, mapping.LocalLibraryName, StringComparison.OrdinalIgnoreCase)) == true;
            if (stillThere)
            {
                return false;
            }

            _cache.ClearMapping(mapping.LocalLibraryName);
            _logger.LogInformation("[Federation] Skipped {Name}: it was removed or switched off while this sync was running", mapping.LocalLibraryName);
            return true;
        }

        /// <summary>Removes status rows of libraries that are no longer configured.</summary>
        public void ForgetUnconfiguredLibraries(PluginConfiguration? config)
        {
            EnsureStatusLoaded();
            var keys = new HashSet<string>(
                (config?.LibraryMappings ?? new List<LibraryMapping>())
                    .Where(m => m.Enabled)
                    .SelectMany(m => (m.RemoteLibrarySources ?? new List<RemoteLibrarySource>()).Select(s => StatusKey(m, s))),
                StringComparer.OrdinalIgnoreCase);
            Status.Forget(keys);
        }

        private static string StatusKey(LibraryMapping mapping, RemoteLibrarySource source)
            => FederationSyncStatus.KeyFor(mapping.LocalLibraryName, source.ServerId, source.RemoteLibraryId);

        /// <summary>
        /// Check phase for one friend library: confirms the friend runs Federation
        /// and reads its complete title list for every item type, without
        /// downloading any title. The download phase then works from this plan.
        /// </summary>
        private async Task<SourcePlan> PlanSourceAsync(
            LibraryMapping mapping,
            RemoteServer server,
            RemoteLibrarySource source,
            PluginConfiguration config,
            CancellationToken cancellationToken)
        {
            var key = StatusKey(mapping, source);
            var plan = new SourcePlan();
            Status.Update(key, s => s.State = FederationSyncStatus.Checking);

            if (_externalCatalogs.For(server) != null)
            {
                plan.External = true;
                Status.Update(key, s =>
                {
                    s.Mode = "external";
                    s.State = FederationSyncStatus.Ready;
                });
                return plan;
            }

            if (server.Kind != ServerKind.Jellyfin)
            {
                plan.Failed = true;
                Status.Fail(key, $"{server.Name} needs the optional {server.Kind} add-in. Existing titles and settings were kept; install the add-in to refresh or play them.");
                return plan;
            }

            var client = _clientFactory.GetClient(server);
            if (client == null)
            {
                plan.Failed = true;
                Status.Fail(key, $"Couldn't set up a connection to {server.Name}. Check its address on the Friends tab.");
                return plan;
            }

            // Federation only ever talks to the remote's stock Jellyfin API (Items,
            // Users, PlaybackInfo, ...), so nothing above this point actually proves
            // the remote is a federation peer rather than just any reachable Jellyfin
            // server. Checked per source so it stays current; the client caches the
            // probe briefly, so this is one round trip per server per cycle.
            var peerStatus = await client.GetFederationPeerStatusAsync(cancellationToken).ConfigureAwait(false);
            if (peerStatus == FederationPeerStatus.NotInstalled)
            {
                _logger.LogWarning(
                    "[Federation] {Server} does not have the Federation plugin installed; its items in {Mapping} will be removed",
                    server.Name,
                    mapping.LocalLibraryName);
                plan.PluginMissing = true;
                Status.Fail(key, $"{server.Name} answered, but Federation isn't installed there any more, so its titles were removed from this library.");
                return plan;
            }

            if (peerStatus == FederationPeerStatus.Unknown)
            {
                // Unreachable, or answered from something that isn't the remote's
                // Jellyfin (a tunnel 502, a proxy error page, an access gate). An
                // ordinary failure: the cache is preserved untouched. Reporting it as
                // "plugin missing" would delete this server's library over a blip.
                _logger.LogWarning(
                    "[Federation] Could not confirm whether {Server} is running Federation; skipping it this cycle and keeping its cached content",
                    server.Name);
                plan.Failed = true;
                Status.Fail(key, $"Couldn't reach {server.Name}, or it didn't answer as a Federation server. Titles already here were kept.");
                return plan;
            }

            plan.Client = client;
            var bytesBefore = client.CatalogBytesReceived;
            IReadOnlySet<Guid> changedSeries = new HashSet<Guid>();
            foreach (var mediaType in MediaTypesFor(mapping))
            {
                var indexPlan = await PlanIndexAsync(mapping, server, source, config, client, mediaType, changedSeries, cancellationToken).ConfigureAwait(false);
                if (indexPlan == null)
                {
                    plan.Failed = true;
                    Status.Fail(key, (client.LastCatalogFailure ?? $"{server.Name} didn't send its complete title list for {source.RemoteLibraryName}.") + " Titles already here were kept.");
                    return plan;
                }

                if (!indexPlan.Supported)
                {
                    plan.Legacy = true;
                    plan.ByType.Clear();
                    break;
                }

                plan.ByType.Add(indexPlan.Plan!);
                if (string.Equals(mediaType, "Series", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(mediaType, "MusicAlbum", StringComparison.OrdinalIgnoreCase))
                {
                    // Episodes of a changed series and songs of a changed album are
                    // fetched again: their parent links are rebuilt from it.
                    changedSeries = indexPlan.Plan!.Changed;
                }
            }

            var received = client.CatalogBytesReceived - bytesBefore;
            Status.Update(key, s =>
            {
                s.BytesReceived += received;
                s.State = FederationSyncStatus.Ready;
                if (plan.Legacy)
                {
                    s.Mode = "legacy";
                    return;
                }

                s.Mode = plan.ByType.Any(p => p.Full) ? "full" : "changes";
                s.Total = plan.ByType.Sum(p => p.Count);
                s.ToDownload = plan.ByType.Sum(p => p.ToFetch.Count);
                s.ToRemove = plan.ByType.Sum(p => p.Removed);
            });
            return plan;
        }

        private static List<string> MediaTypesFor(LibraryMapping mapping)
        {
            // The /Items API only returns the item type it's asked for. A "Series"
            // mapping otherwise syncs nothing but empty show shells - Episodes are
            // a distinct item type that has to be requested explicitly, after the
            // series so episodes can look their series back up by remote id.
            // Music works the same way: a "MusicAlbum" mapping synced empty albums,
            // because songs (Audio) were never requested.
            // A library set to "Audio" (songs) is music too: without the albums its
            // songs belonged to no album, and Jellyfin's album view stayed empty.
            if (string.Equals(mapping.MediaType, "Audio", StringComparison.OrdinalIgnoreCase))
            {
                return new List<string> { "MusicAlbum", "Audio" };
            }

            var types = new List<string> { mapping.MediaType };
            if (string.Equals(mapping.MediaType, "Series", StringComparison.OrdinalIgnoreCase))
            {
                types.Add("Episode");
            }
            else if (string.Equals(mapping.MediaType, "MusicAlbum", StringComparison.OrdinalIgnoreCase))
            {
                types.Add("Audio");
            }

            return types;
        }

        private sealed record IndexPlanResult(bool Supported, IndexPlan? Plan)
        {
            public static IndexPlanResult Unsupported { get; } = new(false, null);
        }

        /// <summary>
        /// Reads the friend's complete [id, hash] list for one item type and
        /// decides, without downloading, which titles are unchanged, which must be
        /// fetched, and how many disappeared. Null when the list could not be read
        /// completely. A title is kept only when its hash matches what was last
        /// imported and this mapping still holds it; episodes of a series that
        /// changed this cycle are always fetched again, since their season and
        /// parent links are rebuilt from the series entry.
        /// </summary>
        private async Task<IndexPlanResult?> PlanIndexAsync(
            LibraryMapping mapping,
            RemoteServer server,
            RemoteLibrarySource source,
            PluginConfiguration config,
            RemoteServerClient client,
            string mediaType,
            IReadOnlySet<Guid> changedSeries,
            CancellationToken cancellationToken)
        {
            var key = $"{mapping.LocalLibraryName}|{server.Id}|{source.RemoteLibraryId}|{mediaType}";

            var stored = _cache.GetSyncIndex(key);
            // A matching ordered prefix already lives in the trusted dictionary.
            // Only allocate another index on divergence or if a repair is due.
            Dictionary<Guid, string>? index = null;
            int matched = 0;
            // The remote cursor includes hidden records. Choose the local slice
            // by visible count instead, and keep using the remote cursor on wire.
            var previous = stored?.Items.Select(p => (p.Key, p.Value.H)).ToArray();
            Dictionary<Guid, string> MaterializePrefix()
            {
                var copy = new Dictionary<Guid, string>(previous?.Length ?? 0);
                for (int i = 0; i < matched; i++) copy.Add(previous![i].Key, previous[i].H);
                return copy;
            }

            // A large, known index is normally served from the peer's hash
            // cache. Retry a rejected or stalled page at its original cursor.
            bool largePage = IndexPageSize == 2000 && stored?.Items.Count > IndexPageSize && !BusyForImport();
            int? cursor = null;
            for (var page = 0; ; page++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (page >= MaxCatalogPages)
                {
                    _logger.LogWarning("[Federation] Catalog index for {Source} exceeded {MaxPages} pages; keeping cached items", source.RemoteLibraryName, MaxCatalogPages);
                    return null;
                }

                // Probe unfamiliar peers cheaply. A saved index already establishes
                // support, so the common incremental pass starts with a full page.
                var requestCursor = cursor;
                var requestSize = page == 0 && stored == null ? 1 : IndexPageSize;
                var indexPage = await WithRetriesAsync(
                    async () =>
                    {
                        if (largePage && BusyForImport()) largePage = false;
                        var size = largePage ? 8000 : requestSize;
                        var start = System.Diagnostics.Stopwatch.GetTimestamp();
                        IReadOnlyList<(Guid Id, string Hash)>? known = null;
                        var offset = index?.Count ?? matched;
                        if (previous != null && offset < previous.Length)
                            known = new ArraySegment<(Guid, string)>(previous, offset, Math.Min(size, previous.Length - offset));
                        var result = await client.GetCatalogIndexPageAsync(mediaType, source.RemoteLibraryId, requestCursor, size, cancellationToken, known).ConfigureAwait(false);
                        if (result == null || System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalSeconds > 2) largePage = false;
                        return result;
                    },
                    "A title-list page",
                    server,
                    cancellationToken).ConfigureAwait(false);
                if (indexPage == null)
                {
                    return null;
                }

                if (!indexPage.Supported)
                {
                    _cache.RemoveSyncIndex(key);
                    return IndexPlanResult.Unsupported;
                }

                foreach (var (id, hash) in indexPage.Entries)
                {
                    if (index == null && previous != null && matched < previous.Length
                        && id != Guid.Empty && previous[matched] == (id, hash))
                    {
                        matched++;
                        continue;
                    }
                    index ??= MaterializePrefix();
                    if (id == Guid.Empty || !index.TryAdd(id, hash))
                    {
                        _logger.LogWarning("[Federation] Inconsistent title list from {Server}; keeping cached items", server.Name);
                        return null;
                    }
                }

                if (!indexPage.HasMore)
                {
                    break;
                }

                if (indexPage.NextCursor <= (cursor ?? 0))
                {
                    _logger.LogWarning("[Federation] Catalog index for {Source} stopped advancing; keeping cached items", source.RemoteLibraryName);
                    return null;
                }

                cursor = indexPage.NextCursor;
            }

            var context = SyncContext(mapping, server, config, mediaType);
            var now = IndexClock.GetUtcNow().UtcDateTime;
            var reviewed = stored?.ReviewedUtc ?? stored?.FullRefreshUtc ?? DateTime.MinValue;
            var filter = config.IncomingFilter;
            // Preserve the daily full pass wherever local filtering or recovery
            // can affect eligibility independently of the incoming title hash.
            var dailyFull = _cache.DestructiveReconcileBlocked || server.IsThroughLink
                || !string.IsNullOrWhiteSpace(filter?.MaxAllowedRating)
                || filter?.AllowedItemTypes?.Count > 0 || filter?.BlockedTags?.Count > 0 || filter?.BlockedGenres?.Count > 0;
            var trusted = stored != null && stored.FullRefreshUtc != default
                && string.Equals(stored.Context, context, StringComparison.Ordinal)
                && now - stored.FullRefreshUtc < (dailyFull ? IndexReviewInterval : IndexFullRefreshInterval)
                && now >= reviewed && reviewed >= stored.FullRefreshUtc;
            var review = trusted && now - reviewed >= IndexReviewInterval;
            bool CanKeep(Guid id, SyncIndexItem known) =>
                !(known.Series is Guid series && changedSeries.Contains(series))
                && (known.Skip ? !review
                    : (review ? _cache.MatchesImport(mapping.LocalLibraryName, mediaType, server.Id, id, known.ImportTicks)
                              : _cache.HoldsRemoteItem(mapping.LocalLibraryName, server.Id, id))
                        && (known.Season is not Guid season || _cache.HoldsRemoteItem(mapping.LocalLibraryName, server.Id, season))
                        && (!review || known.Series is not Guid parent || _cache.HoldsRemoteItem(mapping.LocalLibraryName, server.Id, parent)));

            if (trusted && index == null && matched == stored!.Items.Count)
            {
                // Even an identical wire page must validate local source
                // membership, parents, skip decisions and the daily review.
                bool intact = true;
                foreach (var (id, item) in stored.Items)
                {
                    if (!CanKeep(id, item)) { intact = false; break; }
                }
                if (intact)
                    return new IndexPlanResult(true, new IndexPlan { Key = key, MediaType = mediaType, Unchanged = stored });
            }

            index ??= MaterializePrefix();
            var plan = new IndexPlan
            {
                Key = key,
                MediaType = mediaType,
                Index = index,
                Full = !trusted,
                Next = new SyncIndexSnapshot
                {
                    Context = context,
                    FullRefreshUtc = trusted ? stored!.FullRefreshUtc : now,
                    ReviewedUtc = trusted ? stored!.ReviewedUtc : null
                }
            };

            if (trusted)
            {
                var retained = Math.Min(index.Count, stored!.Items.Count);
                plan.Next.Items.EnsureCapacity(retained);
                plan.Keep.EnsureCapacity(retained);
            }
            else
            {
                plan.ToFetch.EnsureCapacity(index.Count);
                plan.Changed.EnsureCapacity(index.Count);
            }

            foreach (var (id, hash) in index)
            {
                if (trusted
                    && stored!.Items.TryGetValue(id, out var known)
                    && string.Equals(known.H, hash, StringComparison.Ordinal)
                    && CanKeep(id, known))
                {
                    plan.Next.Items[id] = known;
                    if (!known.Skip)
                    {
                        plan.Keep.Add((id, known.Season));
                    }

                    continue;
                }

                plan.ToFetch.Add(id);
                plan.Changed.Add(id);
            }

            // Equal cardinality plus a proven match for each incoming ID
            // implies no deletions. Equal counts alone are never sufficient.
            if (stored != null && (plan.ToFetch.Count > 0 || index.Count != stored.Items.Count))
            {
                foreach (var pair in stored.Items)
                {
                    if (index.ContainsKey(pair.Key)) continue;
                    plan.Changed.Add(pair.Key);
                    if (!pair.Value.Skip) plan.Removed++;
                }
            }

            // A review with no work must not dirty the entire JSON cache just
            // to record a timestamp. Rechecking local stamps is cheap.
            if (review && plan.ToFetch.Count > 0) plan.Next.ReviewedUtc = now;
            return new IndexPlanResult(true, plan);
        }

        // Only explicit ID batches are independent. Cursor pages, media types and
        // cache writes must stay ordered (series before episodes, albums before songs).
        private async IAsyncEnumerable<List<BaseItemDto>?> DownloadBatchesAsync(
            IndexPlan plan, RemoteServer server, RemoteLibrarySource source, RemoteServerClient client,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var pending = new Queue<Task<List<BaseItemDto>?>>();
            var slow = 0;
            var busy = BusyForImport();
            var target = Math.Clamp(IdsBatchSize, 1, PeerCatalogWire.MaxIdsPerRequest);
            var checkedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            async Task<List<BaseItemDto>?> Read(Guid[] ids)
            {
                if (ids.Length > 100 && client.SmallBatches)
                {
                    var first = await Read(ids[..100]).ConfigureAwait(false);
                    if (first == null) return null;
                    var rest = await Read(ids[100..]).ConfigureAwait(false);
                    if (rest == null) return null;
                    first.AddRange(rest);
                    return first;
                }

                var start = System.Diagnostics.Stopwatch.GetTimestamp();
                var items = await client.GetItemsAsync(mediaType: plan.MediaType, parentId: source.RemoteLibraryId,
                    ids: ids, limit: ids.Length, cancellationToken: stop.Token).ConfigureAwait(false);
                if (items == null || System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds > 750)
                    System.Threading.Volatile.Write(ref slow, 1);
                if (items == null && ids.Length > 100 && client.SmallBatches)
                    return await Read(ids).ConfigureAwait(false);
                if (items == null || items.Count != ids.Length) return null;
                var expected = ids.ToHashSet();
                return items.All(item => expected.Remove(item.Id)) ? items : null;
            }

            try
            {
                // Start with two in flight. Only ramp up after a successful
                // batch. Drop back to two without abandoning pending results.
                var position = 0;
                var ramp = false;
                while (position < plan.ToFetch.Count || pending.Count > 0)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    if (System.Diagnostics.Stopwatch.GetElapsedTime(checkedAt).TotalSeconds >= 1)
                    {
                        busy = BusyForImport();
                        checkedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    }
                    var limited = busy || client.SmallBatches || System.Threading.Volatile.Read(ref slow) != 0;
                    var width = !limited && ramp && target > 100 ? 4 : 2;
                    var size = limited ? Math.Min(100, target) : target;
                    while (position < plan.ToFetch.Count && pending.Count < width)
                    {
                        var ids = new Guid[Math.Min(size, plan.ToFetch.Count - position)];
                        plan.ToFetch.CopyTo(position, ids, 0, ids.Length);
                        position += ids.Length;
                        pending.Enqueue(WithRetriesAsync(() => Read(ids), "A download batch", server, stop.Token));
                    }
                    var items = await pending.Dequeue().ConfigureAwait(false);
                    yield return items;
                    if (items == null) yield break;
                    ramp = true;
                }
            }
            finally
            {
                // Never leave a speculative request or its retries running after
                // a failure, cancellation or a consumer that stopped early.
                if (pending.Count > 0)
                {
                    stop.Cancel();
                    try { await Task.WhenAll(pending).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                }
            }
        }

        /// <summary>
        /// Download phase for one planned item type: marks unchanged titles seen and
        /// fetches the rest by id. Titles missing from the complete list are simply
        /// not marked seen, so the caller's normal prune removes them; a failed batch
        /// returns null and nothing is pruned.
        /// </summary>
        private async Task<int?> ApplyIndexPlanAsync(
            IndexPlan plan,
            LibraryMapping mapping,
            RemoteServer server,
            RemoteLibrarySource source,
            PluginConfiguration config,
            RemoteServerClient client,
            HashSet<Guid> seen,
            CancellationToken cancellationToken)
        {
            var statusKey = StatusKey(mapping, source);
            if (plan.Unchanged != null)
            {
                int kept = 0;
                if (seen.Count == 0) seen.EnsureCapacity(plan.Unchanged.Items.Count);
                foreach (var (id, item) in plan.Unchanged.Items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (item.Skip) continue;
                    seen.Add(id);
                    if (item.Season is Guid seasonId) seen.Add(seasonId);
                    kept++;
                }
                return kept;
            }
            foreach (var (id, season) in plan.Keep)
            {
                seen.Add(id);
                if (season is Guid knownSeason)
                {
                    seen.Add(knownSeason);
                }
            }

            var total = plan.Keep.Count;
            var imported = 0;
            var saved = 0;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var checkpoint = Math.Max(1, SaveEveryBatches) * Math.Clamp(IdsBatchSize, 1, 100);
            try
            {
                var bytesBefore = client.CatalogBytesReceived;
                await foreach (var items in DownloadBatchesAsync(plan, server, source, client, cancellationToken).ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Both in-flight requests share a byte counter. Charge its delta once.
                    var bytesNow = client.CatalogBytesReceived;
                    var received = bytesNow - bytesBefore;
                    bytesBefore = bytesNow;
                    Status.Update(statusKey, s => s.BytesReceived += received);
                    if (items == null)
                    {
                        Status.Fail(statusKey, $"Downloading titles from {server.Name} failed part-way" + (client.LastCatalogFailure != null ? $" ({client.LastCatalogFailure})" : ".") + " Nothing was removed; the next sync continues.");
                        return null;
                    }

                    foreach (var remoteItem in items)
                    {
                        if (!plan.Index.TryGetValue(remoteItem.Id, out var hash))
                        {
                            continue;
                        }

                        try
                        {
                            if (!PeerCatalogPage.IsOwned(remoteItem)
                                || !IncomingContentFilterService.IsAllowedByIncomingFilter(config.IncomingFilter, remoteItem, FederationRating.Resolve(_cache, server.Id, remoteItem.Id, remoteItem.OfficialRating)))
                            {
                                plan.Next.Items[remoteItem.Id] = new SyncIndexItem { H = hash, Skip = true };
                                continue;
                            }

                            if (UpsertRemoteItem(mapping, remoteItem, server, config, seen) is { } importedEntry)
                            {
                                seen.Add(remoteItem.Id);
                                total++;
                                var isEpisode = remoteItem.Type == Jellyfin.Data.Enums.BaseItemKind.Episode;
                                var isSong = remoteItem.Type == Jellyfin.Data.Enums.BaseItemKind.Audio;
                                plan.Next.Items[remoteItem.Id] = new SyncIndexItem
                                {
                                    H = hash,
                                    ImportTicks = importedEntry.ImportStamp(server.Id, remoteItem.Id),
                                    Season = isEpisode ? remoteItem.SeasonId : null,
                                    Series = isEpisode ? remoteItem.SeriesId : isSong ? remoteItem.AlbumId : null
                                };
                            }

                            // else: an orphaned episode. Left out of the index so it is
                            // fetched again next cycle, once its series may be present.
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "[Federation] Failed to upsert item {Name}", remoteItem.Name);
                            Status.Fail(statusKey, $"\"{remoteItem.Name}\" from {server.Name} couldn't be stored. Nothing was removed; the Log tab has details.");
                            return null;
                        }
                    }

                    Status.Update(statusKey, s => s.Downloaded += items.Count);

                    // Only publish immutable snapshots. A full dictionary copy per
                    // batch grows quadratically. Copy at disk checkpoints instead.
                    var previous = imported;
                    imported += items.Count;
                    if (imported / checkpoint != previous / checkpoint
                        && CheckpointDue(imported, saved, checkpoint, clock.Elapsed))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        _cache.SetSyncIndex(plan.Key, CopyOf(plan.Next));
                        if (_cache.SaveCheckpoint())
                        {
                            saved = imported;
                            clock.Restart();
                            Status.Update(statusKey, s => s.Checkpointed = s.Downloaded);
                        }
                    }
                }
            }
            finally
            {
                // An interrupted run can resume with every successfully imported
                // item. This plan is no longer mutated after this point.
                if (imported > 0 || plan.ToFetch.Count == 0)
                {
                    // Kept items were inserted first and changed items last.
                    // Restore peer order so the next unchanged pass has identical
                    // page boundaries and an identical on-disk fingerprint.
                    if (imported > 0 && plan.Index.Count > plan.ToFetch.Count)
                    {
                        var ordered = new Dictionary<Guid, SyncIndexItem>(plan.Next.Items.Count);
                        foreach (var id in plan.Index.Keys)
                            if (plan.Next.Items.TryGetValue(id, out var item)) ordered.Add(id, item);
                        plan.Next.Items = ordered;
                    }
                    _cache.SetSyncIndex(plan.Key, plan.Next);
                }
            }

            if (plan.ToFetch.Count > 0)
            {
                _logger.LogInformation(
                    "[Federation] {Server}/{Library}: {Changed} of {Total} {Type} item(s) new or changed",
                    server.Name,
                    source.RemoteLibraryName,
                    plan.ToFetch.Count,
                    plan.Index.Count,
                    plan.MediaType);
            }

            return total;
        }

        private static SyncIndexSnapshot CopyOf(SyncIndexSnapshot snapshot) => new()
        {
            Context = snapshot.Context,
            FullRefreshUtc = snapshot.FullRefreshUtc,
            ReviewedUtc = snapshot.ReviewedUtc,
            Items = new Dictionary<Guid, SyncIndexItem>(snapshot.Items)
        };

        /// <summary>
        /// Everything on this side that shapes how a fetched title is stored.
        /// Stored hashes are only trusted while this is unchanged.
        /// </summary>
        private static string SyncContext(LibraryMapping mapping, RemoteServer server, PluginConfiguration config, string mediaType)
        {
            var context = System.Text.Json.JsonSerializer.Serialize(new
            {
                // Import format, independent of dashboard and playback releases.
                // Bump when the way we materialize catalog metadata changes.
                Version = "1.3.0.0",
                mapping.MediaType,
                ItemType = mediaType,
                server.Priority,
                config.EnableDedup,
                Dedup = config.EnableDedup ? config.DedupProviderIds : null,
                config.IncomingFilter
            });
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(context)));
        }

        /// <summary>
        /// Upserts a single remote item into the cache, returning the resulting
        /// cache entry. Returns null without upserting anything when this is an
        /// Episode whose series has not been synced yet this cycle (see
        /// <see cref="UpsertEpisodeSeason"/>) - skipped rather than materialized
        /// as a loose item at the library root with no SeriesId/SeasonId, which
        /// nothing afterward would ever notice or repair.
        /// </summary>
        private FederatedCacheEntry? UpsertRemoteItem(
            LibraryMapping mapping,
            MediaBrowser.Model.Dto.BaseItemDto remoteItem,
            RemoteServer server,
            PluginConfiguration config,
            HashSet<Guid> seen,
            string? flexParentKey = null)
        {
            var itemType = remoteItem.Type.ToString();
            var isEpisode = string.Equals(itemType, "Episode", StringComparison.OrdinalIgnoreCase);
            var parentKey = flexParentKey ?? (isEpisode ? UpsertEpisodeSeason(mapping, remoteItem, server, seen) : null);

            // A song sits inside its album when the album was synced (the album pass
            // runs first); a song without one (a single) stays a loose song.
            if (remoteItem.Type == Jellyfin.Data.Enums.BaseItemKind.Audio && remoteItem.AlbumId is Guid albumId)
            {
                var albumKey = _cache.TryGetLocalKeyForRemoteItem(server.Id, albumId);
                if (albumKey != null && _cache.HoldsRemoteItem(mapping.LocalLibraryName, server.Id, albumId))
                {
                    parentKey = albumKey;
                }
            }

            if (isEpisode)
            {
                if (parentKey == null)
                {
                    return null;
                }

                // Merges across servers by (season, episode number) rather than
                // each source getting its own raw-keyed episode - otherwise the
                // same real episode synced from two servers (the same show
                // available from two federated friends) shows up twice. Safe
                // unlike matching episodes by provider id independently (the
                // risk an earlier version of this comment warned about, where
                // two unrelated shows could share a provider id scheme): this is
                // scoped to a season key that is itself only ever produced by
                // UpsertEpisodeSeason once the episode's *series* already
                // matched via its own confirmed provider id, so there is no
                // arbitrary cross-show collision risk.
                //
                // Only when a real episode number is reported. Falling back to a
                // shared placeholder (e.g. 0) for every episode missing one was
                // tried and is exactly what production was showing: every
                // episode in a season lacking numbering (multi-part specials,
                // some sources' metadata gaps - confirmed live on several shows)
                // collided onto the identical key, silently merging dozens of
                // genuinely distinct episodes into one and deleting the rest as
                // "superseded". Without a number to key on, each source's copy
                // stays its own raw-keyed entry instead - occasionally still
                // duplicated across servers, but never destructive.
                if (remoteItem.IndexNumber is > 0 && remoteItem.ParentIndexNumber is >= 0)
                {
                    return _cache.UpsertByProviderId(
                        mappingName: mapping.LocalLibraryName,
                        providerName: "federation-episode",
                        providerId: $"{HashKey(parentKey)}:{remoteItem.IndexNumber.Value}",
                        remoteItem: remoteItem,
                        serverId: server.Id,
                        remoteItemId: remoteItem.Id,
                        serverPriority: server.Priority,
                        itemType: itemType,
                        parentKey: parentKey);
                }

                return _cache.UpsertRaw(
                    mappingName: mapping.LocalLibraryName,
                    serverId: server.Id,
                    remoteItemId: remoteItem.Id,
                    remoteItem: remoteItem,
                    serverPriority: server.Priority,
                    itemType: itemType,
                    parentKey: parentKey);
            }

            var providerIds = remoteItem.ProviderIds;
            var dedupKeys = config.EnableDedup ? (config.DedupProviderIds ?? new List<string>()) : new List<string>();

            if (itemType is "Series" or "Movie" && dedupKeys.Count > 0)
                return _cache.UpsertIdentified(mapping.LocalLibraryName, itemType, remoteItem, server.Id, server.Priority, dedupKeys);

            string? matchedProvider = null;
            string? matchedId = null;

            if (providerIds != null && dedupKeys.Count > 0)
            {
                foreach (var key in dedupKeys)
                {
                    if (FederationLibraryManager.TryGetProviderId(providerIds, key, out var val))
                    {
                        matchedProvider = key;
                        matchedId = val;
                        break;
                    }
                }
            }

            if (matchedProvider != null && matchedId != null)
            {
                return _cache.UpsertByProviderId(
                    mappingName: mapping.LocalLibraryName,
                    providerName: matchedProvider,
                    providerId: matchedId,
                    remoteItem: remoteItem,
                    serverId: server.Id,
                    remoteItemId: remoteItem.Id,
                    serverPriority: server.Priority,
                    itemType: itemType,
                    parentKey: parentKey);
            }

            return _cache.UpsertRaw(
                mappingName: mapping.LocalLibraryName,
                serverId: server.Id,
                remoteItemId: remoteItem.Id,
                remoteItem: remoteItem,
                serverPriority: server.Priority,
                itemType: itemType,
                parentKey: parentKey);
        }

        /// <summary>
        /// Ensures a Season cache entry exists for the episode's (Series, Season
        /// number) pair, synthesized from fields on the episode itself since the
        /// remote API is never asked for Seasons directly. Returns the season's
        /// local cache key to use as the episode's ParentKey, or null if the
        /// episode's series hasn't been synced (so the episode should be skipped
        /// rather than orphaned).
        /// </summary>
        private string? UpsertEpisodeSeason(LibraryMapping mapping, MediaBrowser.Model.Dto.BaseItemDto remoteItem, RemoteServer server, HashSet<Guid> seen)
        {
            if (!remoteItem.SeriesId.HasValue || !remoteItem.SeasonId.HasValue)
            {
                return null;
            }

            var seriesKey = _cache.TryGetLocalKeyForRemoteItem(server.Id, remoteItem.SeriesId.Value);
            if (seriesKey == null || !seen.Contains(remoteItem.SeriesId.Value)
                || !_cache.HoldsRemoteItem(mapping.LocalLibraryName, server.Id, remoteItem.SeriesId.Value)
                || _cache.GetEntryByKey(seriesKey)?.ItemType != "Series"
                || remoteItem.SeasonId == Guid.Empty || remoteItem.SeasonId == remoteItem.SeriesId
                || remoteItem.Id == remoteItem.SeriesId || remoteItem.Id == remoteItem.SeasonId)
            {
                return null;
            }

            // A season id already used by this friend for another show is
            // conflicting evidence, not permission to move the entire season.
            var seasonKey = _cache.TryGetLocalKeyForRemoteItem(server.Id, remoteItem.SeasonId.Value);
            if (seasonKey != null && _cache.GetEntryByKey(seasonKey) is { } known
                && (known.ItemType != "Season" || known.ParentKey != seriesKey
                    || known.Metadata.IndexNumber != remoteItem.ParentIndexNumber)) return null;

            var seasonDto = new MediaBrowser.Model.Dto.BaseItemDto
            {
                Id = remoteItem.SeasonId.Value,
                Name = !string.IsNullOrEmpty(remoteItem.SeasonName) ? remoteItem.SeasonName : $"Season {remoteItem.ParentIndexNumber ?? 0}",
                IndexNumber = remoteItem.ParentIndexNumber
            };

            // Merges across servers by (series, season number) rather than each
            // source getting its own raw-keyed season under the one (already
            // provider-id-deduped) series - otherwise the same real show synced
            // from two servers ends up with two parallel season/episode trees,
            // showing every episode twice. Scoped to a series key that has
            // already independently been confirmed to match (via its own real
            // provider id), so this carries none of the "two unrelated shows
            // could share an id scheme" risk that keeps episode/series matching
            // itself restricted to real provider ids.
            //
            // Only when a real season number is reported - see the matching
            // guard in UpsertRemoteItem's episode branch for why a shared
            // placeholder number is not safe to merge on.
            var seasonEntry = remoteItem.ParentIndexNumber.HasValue
                ? _cache.UpsertByProviderId(
                    mappingName: mapping.LocalLibraryName,
                    providerName: "federation-season",
                    providerId: $"{HashKey(seriesKey)}:{remoteItem.ParentIndexNumber.Value}",
                    remoteItem: seasonDto,
                    serverId: server.Id,
                    remoteItemId: remoteItem.SeasonId.Value,
                    serverPriority: server.Priority,
                    itemType: "Season",
                    parentKey: seriesKey)
                : _cache.UpsertRaw(
                    mappingName: mapping.LocalLibraryName,
                    serverId: server.Id,
                    remoteItemId: remoteItem.SeasonId.Value,
                    remoteItem: seasonDto,
                    serverPriority: server.Priority,
                    itemType: "Season",
                    parentKey: seriesKey);

            // The season is synthesized from fields on episodes, not returned as
            // its own item from GetItemsAsync, so nothing else ever marks its
            // remote id as seen this sync. Without this, PruneServerSources treats
            // every season as stale and deletes it in the same pass it was just
            // created in - which is exactly what was happening (a whole "Pruned N
            // stale entries" is really N synthesized seasons getting immediately
            // deleted, orphaning every episode's ParentKey).
            seen.Add(remoteItem.SeasonId.Value);

            return seasonEntry.Key;
        }

        /// <summary>
        /// Deterministic, fixed-format token for a cache key, used to embed one
        /// key inside another (season-within-series, episode-within-season)
        /// without risking a false match in <c>FederationItemCache</c>'s raw-key
        /// substring check - an embedded key can itself be raw-shaped (e.g. a
        /// series with no real provider id still gets a valid raw key), which
        /// would otherwise make the composite key look like a raw key too.
        /// </summary>
        private static string HashKey(string key)
            => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(key)));

        private static SyncResult Failed(string message, string? operationId = null)
        {
            return new SyncResult { Success = false, Message = message, OperationId = operationId };
        }

        private sealed record MappingSyncResult(int ItemCount, int FailedSources);

        private sealed record SourceSyncResult(int Count, bool Failed, bool PluginMissing, HashSet<Guid> SeenRemoteItemIds)
        {
            public static SourceSyncResult Failure() => new SourceSyncResult(0, true, false, new HashSet<Guid>());

            public static SourceSyncResult PluginMissingResult() => new SourceSyncResult(0, true, true, new HashSet<Guid>());
        }
    }

    /// <summary>
    /// The outcome of the most recently completed sync, kept in memory so the
    /// config page can report whether federation is actually working rather than
    /// leaving that information only in the server log.
    /// </summary>
    public class SyncHealth
    {
        /// <summary>Gets or sets when the sync finished (UTC).</summary>
        public DateTime FinishedUtc { get; set; }

        /// <summary>Gets or sets a value indicating whether every source synced cleanly.</summary>
        public bool Success { get; set; }

        /// <summary>Gets or sets the human-readable outcome.</summary>
        public string Message { get; set; } = string.Empty;

        /// <summary>Gets or sets how many items were refreshed.</summary>
        public int ItemCount { get; set; }

        /// <summary>Gets or sets how many sources failed (their cached content was preserved).</summary>
        public int FailedSources { get; set; }
    }

    /// <summary>
    /// Result of a sync operation.
    /// </summary>
    public class SyncResult
    {
        /// <summary>
        /// Gets or sets a value indicating whether the sync was successful.
        /// </summary>
        public bool Success { get; set; }

        /// <summary>
        /// Gets or sets the number of items synced.
        /// </summary>
        public int ItemCount { get; set; }

        /// <summary>
        /// Gets or sets the number of sources that failed to sync (cached data preserved).
        /// </summary>
        public int FailedSources { get; set; }

        /// <summary>
        /// Gets or sets a message describing the result.
        /// </summary>
        public string Message { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the operation ID for progress tracking.
        /// </summary>
        public string? OperationId { get; set; }
    }
}
