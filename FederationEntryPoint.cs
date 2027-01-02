using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation
{
    /// <summary>
    /// Hosted service that initializes federation services on server startup:
    /// loads the persisted cache, defaults the local server URL, auto-provisions
    /// virtual libraries when enabled, and kicks off a background sync so items
    /// appear without waiting for the first scheduled task run.
    /// </summary>
    public class FederationEntryPoint : IHostedService
    {
        private readonly ILogger<FederationEntryPoint> _logger;
        private readonly FederationLibraryManager _federationManager;
        private readonly LibraryProvisioningService _provisioning;
        private readonly FederationSyncService _syncService;
        private readonly FederationItemPersistenceService _persistence;
        private readonly FederationDownloadService _downloads;
        private readonly WebClientInjector _webClientInjector;
        private readonly FederationAvailabilityService _availability;
        private readonly IHostApplicationLifetime _appLifetime;
        private readonly FederationChangeNotifier _changeNotifier;
        private readonly IMediaSourceManager _mediaSources;
        private readonly WanBandwidthMonitor _bandwidthMonitor;
        private readonly FederationLogBuffer _logBuffer;
        private readonly AvailabilityScheduleStore _availabilitySchedule;
        private readonly SemaphoreSlim _reachabilityRescanGate = new(1, 1);
        private int _reachabilityRescanEpoch;
        private volatile bool _startupAvailabilityReady;
        private CancellationTokenSource? _flexStop;
        private Task? _flexWatch;

        /// <summary>
        /// Initializes a new instance of the <see cref="FederationEntryPoint"/> class.
        /// </summary>
        public FederationEntryPoint(
            ILogger<FederationEntryPoint> logger,
            FederationLibraryManager federationManager,
            LibraryProvisioningService provisioning,
            FederationSyncService syncService,
            FederationItemPersistenceService persistence,
            FederationDownloadService downloads,
            WebClientInjector webClientInjector,
            FederationAvailabilityService availability,
            IHostApplicationLifetime appLifetime,
            IMediaSourceManager mediaSources,
            WanBandwidthMonitor bandwidthMonitor,
            FederationLogBuffer logBuffer,
            AvailabilityScheduleStore availabilitySchedule,
            FederationChangeNotifier changeNotifier,
            TranscodePlacementService? placement = null)
        {
            // Taking the service is what matters: creating it arms the automatic
            // "this server cannot convert" check before the first play.
            _placement = placement;
            _changeNotifier = changeNotifier;
            _logger = logger;
            _federationManager = federationManager;
            _provisioning = provisioning;
            _syncService = syncService;
            _persistence = persistence;
            _downloads = downloads;
            _webClientInjector = webClientInjector;
            _availability = availability;
            _appLifetime = appLifetime;
            _mediaSources = mediaSources;
            _bandwidthMonitor = bandwidthMonitor;
            _logBuffer = logBuffer;
            _availabilitySchedule = availabilitySchedule;
            FederationItemPersistenceService.AvailabilityOverride = availability;
            FederationItemPersistenceService.BandwidthOverride = bandwidthMonitor;
        }

        private readonly TranscodePlacementService? _placement;

        /// <inheritdoc />
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            // Friends are told about changes to this server's own catalog.
            _changeNotifier.LocalCatalog = _federationManager.Cache;
            _changeNotifier.LocalMoviesReady = keys => _syncService.RecheckLocalMoviesAsync(keys, _appLifetime.ApplicationStopping);
            _changeNotifier.Start();
            IncomingContentFilterService.UnknownCeilingLogger = msg => _logger.LogWarning("{Message}", msg);
            _logger.LogInformation("Federation Plugin Entry Point started");
            _logger.LogInformation(
                "[Federation] Fast-start probing: {State}",
                _mediaSources is FederationMediaSourceManager
                    ? (Plugin.Instance?.Configuration?.FastStartProbing == false ? "installed but disabled in settings" : "active")
                    : "not installed (unexpected host service layout; playback unaffected)");
            try
            {
                // Says once, at startup, whether this server converts video and why,
                // so the automatic weak-hardware rule can be checked from the log.
                var hardware = _placement?.Local();
                _logger.LogInformation(
                    "[Federation] Video conversion on this server: {State}",
                    TranscodePolicy.Describe(Plugin.Instance?.Configuration, TranscodeHardware.TooWeakToConvert(hardware), hardware?.CpuThreads ?? 0));
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Could not describe the conversion rule");
            }

            try
            {
                var config = Plugin.Instance?.Configuration;
                if (config == null)
                {
                    _logger.LogWarning("[Federation] Plugin configuration not available");
                    return;
                }

                // One-time cleanup for DedupProviderIds bloat: repeated saves with the
                // default "imdb,tmdb,tvdb" value grew to 84 entries (28×) on at least
                // one live install because the list was never de-duplicated before
                // saving (see FederationPluginController.UpdateConfiguration). Clean
                // it here on startup so the next sync doesn't carry the bloat, and
                // the config page shows the correct 3 values without requiring a
                // manual save. Also normalises to lowercase/trimmed form.
                try
                {
                    var dedup = config.DedupProviderIds;
                    if (dedup != null)
                    {
                        var cleaned = dedup
                            .Where(s => !string.IsNullOrWhiteSpace(s))
                            .Select(s => s.Trim().ToLowerInvariant())
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();
                        if (cleaned.Count == 0)
                        {
                            cleaned = new List<string> { "imdb", "tmdb", "tvdb" };
                        }

                        if (cleaned.Count != dedup.Count || !cleaned.SequenceEqual(dedup, StringComparer.OrdinalIgnoreCase))
                        {
                            _logger.LogInformation("[Federation] Cleaning DedupProviderIds: {Old} -> {New} ({OldRaw} -> {NewRaw})", dedup.Count, cleaned.Count, string.Join(",", dedup), string.Join(",", cleaned));
                            config.DedupProviderIds = cleaned;
                            Plugin.Instance?.SaveConfiguration();
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Federation] Failed to clean DedupProviderIds on startup");
                }

                // The local server URL is intentionally left blank when unconfigured:
                // blank means "auto-detect from the incoming request" (see
                // FederationMediaSourceProvider). It is only needed for Proxy
                // streaming mode and can still be overridden on the config page.
                var cachePath = !string.IsNullOrEmpty(config.CachePath)
                    ? config.CachePath
                    : Plugin.Instance?.GetDefaultCachePath() ?? Path.Combine(Path.GetTempPath(), "federation-cache.json");

                _federationManager.Initialize(cachePath);
                var schedulePath = Path.Combine(Plugin.Instance?.DataFolderPath ?? Path.GetDirectoryName(cachePath) ?? Path.GetTempPath(), "federation-availability.json");
                _availabilitySchedule.Initialize(schedulePath);
                _bandwidthMonitor.Startup.Begin();
                _bandwidthMonitor.InitializeHistory(Path.Combine(Path.GetDirectoryName(schedulePath) ?? Path.GetTempPath(), "federation-link-speeds.json"));
                _availability.RestorePersistedReachability();

                try
                {
                    var folders = _federationManager.GetVirtualFolders();
                    var retired = FederationLibraryTargets.Collapse(config, folders, _federationManager.Cache);
                    var remapped = FederationLibraryTargets.RemapStaleCacheEntries(config, folders, _federationManager.Cache);
                    if (retired.Count > 0)
                    {
                        Plugin.Instance?.SaveConfiguration();
                        foreach (var name in retired)
                        {
                            try
                            {
                                await _persistence.CheckpointMappingAsync(name, cancellationToken).ConfigureAwait(false);
                                await _provisioning.RemoveLibraryAsync(name).ConfigureAwait(false);
                                _logger.LogInformation("[Federation] Removed leftover split library {Name}; content now merges into Movies/Shows", name);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex, "[Federation] Could not remove leftover library {Name}", name);
                            }
                        }
                    }

                    if (retired.Count > 0 || remapped > 0)
                    {
                        await _federationManager.Cache.SaveAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Federation] Failed to collapse split Federated Movies/Shows mappings");
                }

                if (config.AutoProvisionLibraries)
                {
                    await _provisioning.EnsureLibrariesAsync(cancellationToken).ConfigureAwait(false);
                }

                // Runs synchronously, before the delayed background sync below, so any
                // items left over from an earlier plugin version under CLR types that
                // no longer exist are gone before anything else - a native library
                // scan, the web UI, another plugin - gets a chance to enumerate the
                // same folder and hit the same crash outside this plugin's control.
                // See the comment on PurgeUndeserializableItemsAtStartup.
                _persistence.PurgeUndeserializableItemsAtStartup(config.LibraryMappings ?? new List<LibraryMapping>());

                try
                {
                    await _downloads.StampExistingDownloadedItemsAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Federation] Could not stamp previously downloaded federated files");
                }

                _webClientInjector.EnsureBadgeScriptInjected();

                _logger.LogInformation("Federation Plugin services initialized successfully");

                _downloads.HydrateProgressFromQueue();

                // Wire reachability flips to a hide/unhide rescan: when the
                // background pinger marks a server offline (or back online),
                // re-reconcile every mapping so its items disappear (or
                // reappear) without touching the cache. Sync itself keeps
                // preserving cached data on failure exactly as before.
                // Several friends can flip in one probe round; coalesce so we
                // do not run overlapping full-library reconciles.
                _availability.OnReachabilityChangedAsync = async (serverId, online, ct) =>
                {
                    // The initial sync reconciles once all startup probes finish.
                    // An early Online callback must not resurrect another friend's
                    // cached titles while that friend's first failure is unconfirmed.
                    if (!_startupAvailabilityReady) return;
                    if (online)
                    {
                        _downloads.ResumePausedForServer(serverId);

                        // A server that just came back may be on a different connection
                        // than the one last measured, so refresh the reading the
                        // loading-time estimate uses.
                        _bandwidthMonitor.InvalidateMeasurement(serverId);
                        if (_federationManager.GetServer(serverId) is { } recovered)
                        {
                            _ = _bandwidthMonitor.MeasureLinkIfDueAsync(recovered, ct);
                        }
                    }
                    else
                    {
                        _downloads.PauseForServer(serverId, "Paused — the source server is unreachable");
                    }

                    await ApplyReachabilityRescanAsync(serverId, online, ct).ConfigureAwait(false);
                };

                _flexStop = CancellationTokenSource.CreateLinkedTokenSource(_appLifetime.ApplicationStopping);
                _flexWatch = _syncService.WatchFlexAsync(_flexStop.Token);

                // Kick off a background sync so federation items appear without
                // waiting for the first scheduled task run. Fire-and-forget so
                // server startup is not blocked by remote server round-trips.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        // Brief delay to let Jellyfin finish its own startup sequence
                        // before we start hitting remote servers. Tied to
                        // ApplicationStopping so a fast shutdown/restart cancels
                        // this task instead of letting it run past host teardown
                        // and touch disposed DI-scoped services.
                        var shutdownToken = _appLifetime.ApplicationStopping;
                        await Task.Delay(TimeSpan.FromSeconds(5), shutdownToken).ConfigureAwait(false);
                        try
                        {
                            await _availability.EnsureProbedAsync(shutdownToken).ConfigureAwait(false);
                        }
                        finally
                        {
                            _startupAvailabilityReady = true;
                        }
                        await _downloads.ResumeIncompleteDownloadsAsync(shutdownToken).ConfigureAwait(false);
                        _logger.LogInformation("[Federation] Starting background startup sync");
                        var result = await _syncService.SyncAutomaticallyAsync(shutdownToken).ConfigureAwait(false);
                        if (result.Success)
                        {
                            _logger.LogInformation("[Federation] Startup sync complete: {Message}", result.Message);
                        }
                        else
                        {
                            _logger.LogWarning("[Federation] Startup sync completed with issues: {Message}", result.Message);
                        }
                        await _bandwidthMonitor.ResumeStartupMeasurementsAsync(
                            id => _federationManager.GetServer(id), shutdownToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        _logger.LogInformation("[Federation] Background startup sync canceled due to server shutdown");
                    }
                    catch (ObjectDisposedException)
                    {
                        _logger.LogInformation("[Federation] Background startup sync stopped: server is shutting down");
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "[Federation] Background startup sync failed");
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error initializing Federation Plugin services");
            }
        }

        /// <inheritdoc />
        public async Task StopAsync(CancellationToken cancellationToken)
        {
            try
            {
                _changeNotifier.Dispose();
                if (Interlocked.Exchange(ref _flexStop, null) is { } stop)
                {
                    using (stop)
                    {
                        stop.Cancel();
                        try { if (_flexWatch != null) await _flexWatch.WaitAsync(cancellationToken).ConfigureAwait(false); }
                        catch (OperationCanceledException) { }
                    }
                }
            }
            finally
            {
                _federationManager.Cache.ConsolidateForShutdown();
            }
        }

        private async Task ApplyReachabilityRescanAsync(string serverId, bool online, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _reachabilityRescanEpoch);
            await DrainReachabilityRescanAsync(serverId, online, cancellationToken).ConfigureAwait(false);
        }

        private async Task DrainReachabilityRescanAsync(string serverId, bool online, CancellationToken cancellationToken)
        {
            if (!await _reachabilityRescanGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            try
            {
                do
                {
                    Interlocked.Exchange(ref _reachabilityRescanEpoch, 0);
                    var mappings = Plugin.Instance?.Configuration?.LibraryMappings ?? new List<LibraryMapping>();
                    foreach (var mapping in mappings)
                    {
                        await _persistence.ReconcileMappingAsync(mapping, cancellationToken).ConfigureAwait(false);
                    }

                    _logger.LogInformation(
                        "[Federation] Reachability change applied for {ServerId}: items {Visibility}",
                        serverId,
                        online ? "re-shown" : "hidden until the server returns");
                }
                while (Volatile.Read(ref _reachabilityRescanEpoch) != 0);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Reachability-change rescan failed for {ServerId}", serverId);
            }
            finally
            {
                _reachabilityRescanGate.Release();
            }

            if (Volatile.Read(ref _reachabilityRescanEpoch) != 0)
            {
                await DrainReachabilityRescanAsync(serverId, online, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
