using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Reachability state for one friend server, as last observed by the
    /// background availability pinger (see <see cref="FederationAvailabilityService"/>).
    /// </summary>
    public enum ServerReachability
    {
        /// <summary>Never probed yet (e.g. just added, or plugin just started).</summary>
        Unknown = 0,

        /// <summary>Last probe succeeded.</summary>
        Online = 1,

        /// <summary>Last probe failed; the server may be down or unreachable.</summary>
        Offline = 2
    }

    /// <summary>
    /// One server's current availability snapshot, served to the config page and
    /// consulted by reconciliation when deciding whether to hide items.
    /// </summary>
    public sealed class ServerAvailability
    {
        public ServerReachability Reachability { get; set; } = ServerReachability.Unknown;

        public DateTime LastCheckedUtc { get; set; }

        public DateTime? LastOnlineUtc { get; set; }

        public string? LastError { get; set; }

        internal FederationHealthProbe? Health { get; set; }
    }

    /// <summary>
    /// Background availability pinger: probes every enabled friend server on a
    /// short cadence and records online/offline state in memory. When a server
    /// flips state, its federated items are hidden (offline) or re-shown
    /// (back online) via reconciliation - nothing is ever deleted from the
    /// cache or the database, so a transient outage can never wipe a library.
    /// <para>
    /// Probes are cheap and silent: a single short-timeout GET against the
    /// plugin's own anonymous <c>Peer/SystemInfo</c> route (Jellyfin peers) or
    /// the provider's own connection test (Plex). Consecutive failures are
    /// required before a server is marked offline so one slow response never
    /// hides a whole library; a single success marks it online again
    /// immediately so recovery is fast.
    /// </para>
    /// </summary>
    public class FederationAvailabilityService : IHostedService, IDisposable
    {
        internal static readonly TimeSpan ProbeInterval = TimeSpan.FromMinutes(2);
        internal static readonly TimeSpan ConfirmInterval = TimeSpan.FromSeconds(15);
        internal static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);
        internal const int OfflineThreshold = 2;
        internal static readonly TimeSpan ExpectedOfflineInterval = TimeSpan.FromMinutes(10);

        // The probe carries the friend's federation token, so redirects are never
        // followed automatically (see TokenRedirect for the one same-host hop).
        internal static readonly SocketsHttpHandler ProbeHandler = FederationHttp.Sockets(allowAutoRedirect: false);

        private static readonly HttpClient ProbeHttpClient = new HttpClient(FederationHttp.Stamp(ProbeHandler), disposeHandler: false)
        {
            Timeout = ProbeTimeout
        };

        private readonly ILogger<FederationAvailabilityService> _logger;
        private readonly IRemoteServerClientFactory _clientFactory;
        private readonly ExternalCatalogRegistry _externalCatalogs;
        private readonly FederationItemPersistenceService _persistence;
        private readonly AvailabilityScheduleStore _schedule;
        private readonly ConcurrentDictionary<string, ServerAvailability> _states = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, int> _consecutiveFailures = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, string> _redirectWarned = new(StringComparer.OrdinalIgnoreCase);
        private readonly AdaptiveSourceRanking _ranking;
        private readonly ConcurrentDictionary<string, DateTime> _nextProbe = new(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim _probeGate = new(1, 1);
        // A newly authenticated pair should not wait behind a full round
        // of unrelated offline hosts. Keep this path independently bounded.
        private readonly SemaphoreSlim _reconnectGate = new(2, 2);
        private sealed class ProbeOrder { internal long Generation; }
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<RemoteServer, ProbeOrder> _order = new();
        private CancellationTokenSource? _cts;
        private Task? _loop;
        private readonly object _notificationGate = new();
        private Task _notifications = Task.CompletedTask;

        /// <summary>
        /// Fires after a server's reachability flips (online to offline or back).
        /// The handler triggers reconciliation for that server's mappings.
        /// </summary>
        internal Func<string, bool, CancellationToken, Task>? OnReachabilityChangedAsync { get; set; }

        public FederationAvailabilityService(
            ILogger<FederationAvailabilityService> logger,
            IRemoteServerClientFactory clientFactory,
            ExternalCatalogRegistry externalCatalogs,
            FederationItemPersistenceService persistence,
            AvailabilityScheduleStore? schedule = null,
            AdaptiveSourceRanking? ranking = null)
        {
            _logger = logger;
            _clientFactory = clientFactory;
            _externalCatalogs = externalCatalogs;
            _persistence = persistence;
            _schedule = schedule ?? new AvailabilityScheduleStore();
            _ranking = ranking ?? new AdaptiveSourceRanking();
        }

        /// <summary>
        /// Current availability snapshot for a server, or null when never probed.
        /// </summary>
        public ServerAvailability? GetAvailability(string serverId)
            => string.IsNullOrEmpty(serverId) ? null
                : _states.TryGetValue(serverId, out var state) ? state : null;

        /// <summary>
        /// Whether a server's items should currently be hidden from the local
        /// library. Unknown (never probed) and Online both mean visible - only
        /// a confirmed Offline hides. Disabled servers are handled by the
        /// existing enabled-state path, not here.
        /// </summary>
        public bool IsOffline(string serverId)
            => _states.TryGetValue(serverId, out var state)
                && state.Reachability == ServerReachability.Offline;

        /// <summary>
        /// All current snapshots, keyed by server id. Backs the status endpoint.
        /// </summary>
        public IReadOnlyDictionary<string, ServerAvailability> GetAll()
            => _states;

        /// <inheritdoc />
        public Task StartAsync(CancellationToken cancellationToken)
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _loop = Task.Run(() => LoopAsync(_cts.Token));
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public async Task StopAsync(CancellationToken cancellationToken)
        {
            try
            {
                _cts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            if (_loop != null)
            {
                try
                {
                    await _loop.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "[Federation] Availability pinger stopped with an error");
                }
            }

            _schedule.SaveIfDue(force: true);
            await _notifications.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public void Dispose()
        {
            try
            {
                _cts?.Cancel();
                _cts?.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }

            _probeGate.Dispose();
            _reconnectGate.Dispose();
        }

        private async Task LoopAsync(CancellationToken cancellationToken)
        {
            // Let Jellyfin finish startup before the first probe round so an
            // early failure burst never hides libraries on a fresh boot.
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await ProbeAllAsync(cancellationToken, force: false).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "[Federation] Availability probe round failed");
                }

                try
                {
                    await Task.Delay(DelayAfterRound(_consecutiveFailures.Values, ShouldStretchIdle()), cancellationToken).ConfigureAwait(false);
                    _schedule.RecordSelf(DateTime.UtcNow);
                    _schedule.SaveIfDue();
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        /// <summary>
        /// Classifies initially unknown friends before cached items are reconciled.
        /// A first failure gets a confirmation round after the normal grace period.
        /// </summary>
        public Task EnsureProbedAsync(CancellationToken cancellationToken)
            => EnsureProbedAsync(cancellationToken, ConfirmInterval);

        internal async Task EnsureProbedAsync(CancellationToken cancellationToken, TimeSpan confirmationDelay)
        {
            await ProbeAllAsync(cancellationToken, waitForCurrentRound: true).ConfigureAwait(false);
            if (Plugin.Instance?.Configuration?.RemoteServers?.Any(server => server.Enabled
                && GetAvailability(server.Id)?.Reachability == ServerReachability.Unknown) == true)
            {
                await Task.Delay(confirmationDelay, cancellationToken).ConfigureAwait(false);
                // Only a failed, unclassified peer needs confirmation. Do not
                // reauthenticate every healthy Flex account and friend as well.
                await ProbeRoundAsync(cancellationToken, force: true, waitForCurrentRound: true, confirmOnly: true).ConfigureAwait(false);
            }
        }

        /// <summary>Probes every enabled server once (only those due unless <paramref name="force"/>), optionally waiting for an ongoing round.</summary>
        public Task ProbeAllAsync(CancellationToken cancellationToken = default, bool force = true, bool waitForCurrentRound = false)
            => ProbeRoundAsync(cancellationToken, force, waitForCurrentRound, confirmOnly: false);

        // A new authenticated QUIC connection can arrive while this friend
        // is on an eight-minute backoff. Recheck just that peer, through the
        // normal authorization and freshness checks, before reporting it up.
        internal Task RecheckPairAsync(RemoteServer server, CancellationToken token)
            => ProbeRoundAsync(token, force: true, waitForCurrentRound: true, confirmOnly: false, reconnected: server);

        private async Task ProbeRoundAsync(CancellationToken cancellationToken, bool force, bool waitForCurrentRound, bool confirmOnly,
            RemoteServer? reconnected = null)
        {
            var round = reconnected == null ? _probeGate : _reconnectGate;
            if (waitForCurrentRound)
            {
                await round.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (!await round.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                _logger.LogDebug("[Federation] Availability probe already running; skipping this round");
                return;
            }

            try
            {
                var servers = Plugin.Instance?.Configuration?.RemoteServers
                    ?.Where(s => s.Enabled && (reconnected == null || ReferenceEquals(s, reconnected))
                        && (force || !_nextProbe.TryGetValue(s.Id, out var due) || due <= DateTime.UtcNow)
                        && (!confirmOnly || GetAvailability(s.Id)?.Reachability == ServerReachability.Unknown))
                    .ToList() ?? new List<RemoteServer>();
                if (servers.Count == 0)
                {
                    return;
                }

                // Bounded fan-out: one wedged server must not hold the round for
                // the rest, and a 60-server roster must not open 60 sockets at
                // once either.
                using var gate = new SemaphoreSlim(4);
                var tasks = servers.Select(async server =>
                {
                    var stamp = BorrowedViewer.Link(server);
                    var kind = server.Kind;
                    bool Current() => server.Kind == kind && server.Enabled
                        && ReferenceEquals(server, Plugin.Instance?.Configuration?.RemoteServers?.Find(s => s.Id == server.Id))
                        && stamp == BorrowedViewer.Link(server);
                    // Assign before waiting for a batch slot. A slow result from
                    // before a reconnect must not mark the recovered peer down.
                    var order = _order.GetValue(server, static _ => new ProbeOrder());
                    long generation;
                    lock (order) generation = ++order.Generation;
                    void Publish(bool online, string? error, double? latency, string? version, string? pairing)
                    {
                        lock (order)
                        {
                            if (generation == order.Generation && Current() && !cancellationToken.IsCancellationRequested)
                                RecordResult(server, online, error, latency, version, pairing);
                        }
                    }

                    await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        if (Current() && generation == Volatile.Read(ref order.Generation))
                            await ProbeOneAsync(server, Publish, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "[Federation] Availability probe failed for {ServerName}", server.Name);
                        cancellationToken.ThrowIfCancellationRequested();
                        Publish(false, "Probe error", null, null, null);
                    }
                    finally
                    {
                        gate.Release();
                    }
                });

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            finally
            {
                round.Release();
            }
        }

        private async Task ProbeOneAsync(RemoteServer server, Action<bool, string?, double?, string?, string?> publish, CancellationToken cancellationToken)
        {
            var probeTime = Stopwatch.StartNew();
            using var timeoutCts = new CancellationTokenSource(ProbeTimeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            string? error = null;
            string? pluginVersion = null;
            var pairing = server.Kind == ServerKind.Jellyfin && !server.IsThroughLink ? FederationHealthProbe.Stamp(server) : null;
            bool online;
            if (server.Kind != ServerKind.Jellyfin)
            {
                var provider = _externalCatalogs.For(server);
                if (provider == null)
                {
                    return;
                }

                try
                {
                    var name = await provider.TestConnectionAsync(server, linkedCts.Token).ConfigureAwait(false);
                    online = name != null;
                    if (!online)
                    {
                        error = "The server did not answer.";
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    online = false;
                    error = "The server did not answer in time.";
                }
            }
            else
            {
                try
                {
                    var probeUrl = server.Url.TrimEnd('/') + "/Plugins/Federation/Peer/SystemInfo";
                    using var response = await TokenRedirect.SendAsync(
                        ProbeHttpClient,
                        () =>
                        {
                            var request = new HttpRequestMessage(HttpMethod.Get, probeUrl);
                            request.Headers.TryAddWithoutValidation(FederationTokenAuth.Header, server.ApiKey ?? string.Empty);
                            return request;
                        },
                        linkedCts.Token).ConfigureAwait(false);
                    online = response.IsSuccessStatusCode;
                    if (online)
                    {
                        probeTime.Stop();
                        if (pairing != null) pluginVersion = await FederationHealthProbe.VersionAsync(response.Content, linkedCts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        error = $"HTTP {(int)response.StatusCode}";
                        var redirectHost = Uri.TryCreate(probeUrl, UriKind.Absolute, out var probed)
                            ? TokenRedirect.CrossHostRedirectTarget(response, probed)
                            : null;
                        if (redirectHost != null)
                        {
                            // The token is deliberately not sent to a different host, so this
                            // friend looks offline until its address is updated; say so plainly.
                            error = $"{server.Name} redirects to {redirectHost}; update its address";
                            if (!_redirectWarned.TryGetValue(server.Id, out var warned) || warned != redirectHost)
                            {
                                _redirectWarned[server.Id] = redirectHost;
                                _logger.LogWarning("[Federation] {Error}", error);
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    online = false;
                    error = "The server did not answer in time.";
                }
                catch (Exception ex)
                {
                    online = false;
                    error = ex.GetType().Name;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            publish(online, error, online ? probeTime.Elapsed.TotalMilliseconds : null, pluginVersion, pairing);
        }

        internal void RecordResult(RemoteServer server, bool online, string? error, double? latencyMs = null, string? pluginVersion = null, string? pairing = null)
        {
            _ranking.ObserveProbe(server.Id, online, latencyMs);
            var state = _states.GetOrAdd(server.Id, _ => new ServerAvailability());
            var previous = state.Reachability;
            state.LastCheckedUtc = DateTime.UtcNow;
            state.LastError = online ? null : error;

            if (online)
            {
                _consecutiveFailures[server.Id] = 0;
                state.LastOnlineUtc = DateTime.UtcNow;
                state.Reachability = ServerReachability.Online;
            }
            else
            {
                var failures = _consecutiveFailures.AddOrUpdate(server.Id, 1, (_, count) => count + 1);
                if (failures >= OfflineThreshold)
                {
                    state.Reachability = ServerReachability.Offline;
                }
                else if (previous == ServerReachability.Unknown)
                {
                    // Stay Unknown until the threshold is reached: a single
                    // failed first probe (server added while the friend is
                    // rebooting) must not hide anything yet.
                    state.Reachability = ServerReachability.Unknown;
                }
            }

            if (server.Kind == ServerKind.Jellyfin && !server.IsThroughLink)
            {
                state.Health = FederationHealthProbe.Record(state, pairing ?? FederationHealthProbe.Stamp(server), online, latencyMs, pluginVersion);
            }

            _schedule.RecordObservation(server.Id, online, DateTime.UtcNow);
            _schedule.RememberReachability(server.Id, state);

            var failuresNow = _consecutiveFailures.GetValueOrDefault(server.Id);
            var healthyInterval = FlexPrivacy.IsFlex(server) ? TimeSpan.FromMinutes(10) : ProbeInterval;
            var seconds = online ? healthyInterval.TotalSeconds : failuresNow == 1 ? ConfirmInterval.TotalSeconds
                : Math.Min(480, ProbeInterval.TotalSeconds * Math.Pow(2, Math.Min(failuresNow - 2, 2)));
            // Do not jitter a confirmation past the next scheduled wake-up.
            var jitter = !online && failuresNow == 1 ? 1 : 0.9 + Random.Shared.NextDouble() * 0.2;
            _nextProbe[server.Id] = DateTime.UtcNow.AddSeconds(seconds * jitter);

            if (previous != state.Reachability
                && (state.Reachability == ServerReachability.Offline || state.Reachability == ServerReachability.Online))
            {
                var (forecast, _) = _schedule.Forecast(server.Id, DateTime.UtcNow);
                if (state.Reachability == ServerReachability.Offline && forecast == AvailabilityForecast.LikelyOnline)
                {
                    _logger.LogInformation(
                        "[Federation] Server {ServerName} went offline unexpectedly (usually up at this hour); cached items are preserved",
                        server.Name);
                }
                else
                {
                    _logger.LogInformation(
                        "[Federation] Server {ServerName} is now {State} (previous: {Previous}); cached items are preserved, library visibility will update on rescan",
                        server.Name,
                        state.Reachability,
                        previous);
                }
                var handler = OnReachabilityChangedAsync;
                if (handler != null)
                {
                    // Capture the transition now. Reading the mutable state in a
                    // background task can turn an offline notification into online
                    // if the server recovers before the task starts. Dispatch in
                    // order so an older pause cannot run after the recovery resume.
                    var becameOnline = state.Reachability == ServerReachability.Online;
                    lock (_notificationGate)
                    {
                        _notifications = _notifications.ContinueWith(async _ =>
                        {
                            try
                            {
                                await handler(server.Id, becameOnline, _cts?.Token ?? CancellationToken.None).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogDebug(ex, "[Federation] Reachability-change rescan failed for {ServerName}", server.Name);
                            }
                        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
                    }
                }
            }
        }

        /// <summary>
        /// After a probe round: confirm a first failure in 15s instead of
        /// waiting the full two-minute idle interval, so hide/unhide is not
        /// delayed by a whole extra cycle.
        /// </summary>
        internal static TimeSpan DelayAfterRound(IEnumerable<int> consecutiveFailures, bool stretchIdle = false)
        {
            var confirming = consecutiveFailures.Any(count => count > 0 && count < OfflineThreshold);
            if (confirming)
            {
                return ConfirmInterval;
            }

            return stretchIdle ? ExpectedOfflineInterval : ProbeInterval;
        }

        /// <summary>
        /// Reloads last live Offline snapshots when the hour-of-week forecast
        /// also says the friend is usually down, so a restart does not flash
        /// those libraries back as Unknown.
        /// </summary>
        public void RestorePersistedReachability()
        {
            foreach (var (id, row) in _schedule.Snapshot().Friends)
            {
                if (row.LastReachability != ServerReachability.Offline)
                {
                    continue;
                }

                var (forecast, _) = _schedule.Forecast(id, DateTime.UtcNow);
                if (forecast != AvailabilityForecast.LikelyOffline)
                {
                    continue;
                }

                _states[id] = new ServerAvailability
                {
                    Reachability = ServerReachability.Offline,
                    LastCheckedUtc = row.LastCheckedUtc,
                    LastOnlineUtc = row.LastOnlineUtc
                };
                _consecutiveFailures[id] = OfflineThreshold;
            }
        }

        public (AvailabilityForecast Forecast, int Confidence) GetForecast(string serverId)
            => _schedule.Forecast(serverId, DateTime.UtcNow);

        public AvailabilityScheduleStore Schedule => _schedule;

        private bool ShouldStretchIdle()
        {
            // A predictable outage on one machine must not delay the
            // two-minute health checks of unrelated online friends.
            if (Plugin.Instance?.Configuration?.RemoteServers?.Any(s => s.Enabled && !IsOffline(s.Id)) == true)
                return false;
            var offline = false;
            foreach (var pair in _states)
            {
                if (pair.Value.Reachability != ServerReachability.Offline)
                {
                    continue;
                }

                offline = true;
                if (_schedule.Forecast(pair.Key, DateTime.UtcNow).Forecast != AvailabilityForecast.LikelyOffline)
                {
                    return false;
                }
            }

            return offline;
        }

        /// <summary>
        /// Drops state for servers no longer configured so the status endpoint
        /// never reports stale ids.
        /// </summary>
        public void Forget(string serverId)
        {
            if (string.IsNullOrEmpty(serverId))
            {
                return;
            }

            _states.TryRemove(serverId, out _);
            _consecutiveFailures.TryRemove(serverId, out _);
            _nextProbe.TryRemove(serverId, out _);
            _redirectWarned.TryRemove(serverId, out _);
            _ranking.Forget(serverId);
            _schedule.Forget(serverId);
        }
    }
}
