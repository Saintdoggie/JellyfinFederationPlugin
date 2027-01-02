using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// One viewer's playback of a friend's title, as this server tells that
    /// friend (<c>Peer/Viewers</c>), so it shows on the friend's dashboard like
    /// a viewer connected to it directly.
    /// </summary>
    public sealed class PeerViewerReport
    {
        /// <summary>Start, progress or stop.</summary>
        public string Event { get; set; } = ViewerEvents.Progress;

        /// <summary>Gets or sets an opaque id for this playback on the reporting server.</summary>
        public string Key { get; set; } = string.Empty;

        /// <summary>Gets or sets the owner's item id.</summary>
        public Guid ItemId { get; set; }

        public long? PositionTicks { get; set; }

        public bool IsPaused { get; set; }

        /// <summary>Gets or sets the play method as the owner sees it (DirectPlay, DirectStream, Transcode).</summary>
        public string? PlayMethod { get; set; }

        /// <summary>Gets or sets how the stream travels (see <see cref="FederatedRoute"/>).</summary>
        public string? Route { get; set; }

        /// <summary>Gets or sets the viewer's user id on the reporting server (the remote user id per-user rules use).</summary>
        public string? ViewerId { get; set; }

        public string? AnonymousProof { get; set; }

        public string? SubjectProof { get; set; }

        public string? ViewerName { get; set; }

        public string? Client { get; set; }

        public string? ClientVersion { get; set; }

        public string? DeviceName { get; set; }

        public string? DeviceId { get; set; }

        public string? PlaySessionId { get; set; }
    }

    /// <summary>Event names in <see cref="PeerViewerReport.Event"/>.</summary>
    public static class ViewerEvents
    {
        public const string Start = "start";
        public const string Progress = "progress";
        public const string Stop = "stop";
    }

    /// <summary>
    /// How a federated stream travels, from the viewer's server's point of view.
    /// </summary>
    public static class FederatedRoute
    {
        /// <summary>The player fetches the friend's file straight from the friend.</summary>
        public const string Direct = "direct";

        /// <summary>The file passes through this server unchanged.</summary>
        public const string Relay = "relay";

        /// <summary>The friend converts it and the player fetches the result from the friend.</summary>
        public const string FriendConverts = "friend-converts";

        /// <summary>This server reads the friend's file and converts it.</summary>
        public const string ConvertedHere = "converted-here";

        /// <summary>The transport route has not been observed yet.</summary>
        public const string Unknown = "unknown";

        /// <summary>Classifies a playback. <paramref name="handedOff"/>: the friend runs this session's conversion.</summary>
        public static string Classify(RemoteServer server, PlayMethod? playMethod, bool handedOff, string? observedRoute = null)
        {
            if (playMethod == MediaBrowser.Model.Session.PlayMethod.Transcode)
            {
                return handedOff ? FriendConverts : ConvertedHere;
            }

            return observedRoute is Direct or Relay ? observedRoute : Unknown;
        }

        /// <summary>The play method the friend (owner) sees: when this server converts, the friend only serves the original.</summary>
        /// <remarks>A copy play is the owner repackaging its file, not converting it: DirectStream too.</remarks>
        public static string OwnerPlayMethod(string route, PlayMethod? viewerMethod, bool copyPlay = false)
            => route == ConvertedHere || (copyPlay && route == FriendConverts)
                ? nameof(MediaBrowser.Model.Session.PlayMethod.DirectStream)
                : viewerMethod?.ToString() ?? "Unknown";
    }

    /// <summary>
    /// Viewer side: tells each friend what this server's viewers are watching of
    /// theirs. Start and stop go out at once; progress every 15 s, or sooner on
    /// pause, resume or a seek. Ordered queues never block playback; anonymous
    /// borrowed receipts travel separately from direct friend reports.
    /// </summary>
    public sealed partial class FederationViewerReporter : IHostedService
    {
        internal static readonly TimeSpan ProgressSpacing = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan UnsupportedBackoff = TimeSpan.FromMinutes(10);
        private const int MaxActiveReports = 4096;

        private readonly ISessionManager _sessions;
        private readonly FederationLibraryManager _federationManager;
        private readonly RemoteTranscodeHandoffs _handoffs;
        private readonly ILogger<FederationViewerReporter> _logger;
        private readonly Dictionary<string, Sent> _sent = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, (string Binding, DateTime Until)> _unsupported = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, string> _playSessions = new(StringComparer.Ordinal);
        private Channel<(Destination Server, PeerViewerReport Report)>? _queue;
        private CancellationTokenSource? _stopping;
        private Task? _worker;

        /// <summary>
        /// Initializes a new instance of the <see cref="FederationViewerReporter"/> class.
        /// </summary>
        public FederationViewerReporter(
            ISessionManager sessions,
            FederationLibraryManager federationManager,
            RemoteTranscodeHandoffs handoffs,
            ILogger<FederationViewerReporter> logger)
        {
            _sessions = sessions;
            _federationManager = federationManager;
            _handoffs = handoffs;
            _logger = logger;
        }

        /// <summary>Clock, replaceable in tests.</summary>
        internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

        /// <inheritdoc />
        public Task StartAsync(CancellationToken cancellationToken)
        {
            _stopping = new CancellationTokenSource();
            _queue = Channel.CreateBounded<(Destination, PeerViewerReport)>(new BoundedChannelOptions(500) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
            _borrowedQueue = Channel.CreateBounded<BorrowedSend>(new BoundedChannelOptions(100) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
            _worker = Task.WhenAll(Task.Run(() => SendLoopAsync(_queue.Reader, _stopping.Token)),
                Task.Run(() => SendBorrowedAsync(_borrowedQueue.Reader, _stopping.Token)));
            _sessions.PlaybackStart += OnStart;
            _sessions.PlaybackProgress += OnProgress;
            _sessions.PlaybackStopped += OnStopped;
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public async Task StopAsync(CancellationToken cancellationToken)
        {
            _sessions.PlaybackStart -= OnStart;
            _sessions.PlaybackProgress -= OnProgress;
            _sessions.PlaybackStopped -= OnStopped;
            _queue?.Writer.TryComplete();
            _borrowedQueue?.Writer.TryComplete();
            _stopping?.Cancel();
            if (_worker != null)
            {
                try
                {
                    await _worker.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }

            lock (_sent) _sent.Clear();
            _playSessions.Clear();
            _proofs.Clear();
            _stopping?.Dispose();
            _stopping = null;
        }

        private void OnStart(object? sender, PlaybackProgressEventArgs e)
            => Handle(ViewerEvents.Start, e.Session, e.Item, e.MediaSourceId, e.PlaySessionId, e.PlaybackPositionTicks, e.IsPaused);

        private void OnProgress(object? sender, PlaybackProgressEventArgs e)
            => Handle(ViewerEvents.Progress, e.Session, e.Item, e.MediaSourceId, e.PlaySessionId, e.PlaybackPositionTicks, e.IsPaused);

        private void OnStopped(object? sender, PlaybackStopEventArgs e)
            => Handle(ViewerEvents.Stop, e.Session, e.Item, e.MediaSourceId, e.PlaySessionId, e.PlaybackPositionTicks, false);

        private void Handle(string kind, SessionInfo? session, BaseItem? item, string? mediaSourceId, string? playSessionId, long? positionTicks, bool isPaused)
        {
            try
            {
                if (session != null)
                {
                    if (kind != ViewerEvents.Stop && !isPaused && item != null)
                        _federationManager.BandwidthMonitor?.Playback.Playing();
                    // Players don't expose their play session id; the Playback
                    // Info panel asks by session, so remember it here.
                    if (kind == ViewerEvents.Stop)
                    {
                        _playSessions.TryRemove(session.Id, out _);
                    }
                    else if (!string.IsNullOrEmpty(playSessionId))
                    {
                        _playSessions[session.Id] = playSessionId;
                    }
                }

                // A live card created for a friend is not a second local viewer.
                if (session == null) return;
                var key = ReportKey(session.Id, playSessionId);
                if (session.UserId == Guid.Empty || Plugin.Instance?.Configuration?.ShareViewersWithFriends != true)
                {
                    lock (_sent) _sent.Remove(key);
                    return;
                }

                var handoff = _handoffs.HandedOffTo(playSessionId);
                PeerPlaybackGrants.Issuer? issuer = null;
                var source = kind == ViewerEvents.Stop || item == null ? null : ResolveSource(item, session, mediaSourceId, handoff, out issuer);
                var server = source == null ? null : _federationManager.GetServer(source.ServerId);
                if (issuer != null && !issuer.Matches(server)) server = null;
                BorrowedSend? borrowed = null;
                if (server is { IsThroughLink: true } && source != null && item != null && handoff == null)
                {
                    borrowed = BorrowedGrant(server, source, session.UserId, item.Id, mediaSourceId);
                    if (borrowed == null) server = null;
                }
                else if (server is not { Enabled: true, Kind: ServerKind.Jellyfin, IsThroughLink: false }
                    || LinkCatalog.IsHiddenLinkedSource(server) || FriendPrivacyPolicy.Reports(server) == ViewerReporting.Off
                    || IsUnsupported(new Destination(server.Id, AnonymousViewer.Binding(server))))
                {
                    server = null;
                }

                // Serialize changes of owner with the ordered queue. A change of
                // server matters even when two copies have identical Jellyfin ids.
                lock (_sent)
                {
                    // Only a start can open a play. A live play can still hand off
                    // below, but losing its pairing or source closes it permanently
                    // to progress (including late events after stop or eviction).
                    if (!_sent.TryGetValue(key, out var previous) && kind != ViewerEvents.Start) return;

                    // Compare and retain the same snapshot: a mutable row can be
                    // edited even between checking progress and queuing a report.
                    var now = UtcNow();
                    var sent = server == null || source == null ? null : new Sent(server, source.RemoteItemId, now, positionTicks, isPaused,
                        FederatedRoute.Classify(server, session.PlayState?.PlayMethod, handoff != null, FederationPlaybackRoutes.Get(playSessionId)), borrowed);
                    if (previous != null && sent != null && sent.ServerId == previous.ServerId && previous.Pairing != sent.Pairing)
                    {
                        // A progress event cannot move an existing play to a reused row.
                        _sent.Remove(key);
                        if (kind != ViewerEvents.Start) return;
                        previous = null;
                    }

                    if (previous != null && (sent == null || sent.ServerId != previous.ServerId || sent.ItemId != previous.ItemId || previous.Borrowed != borrowed))
                    {
                        _sent.Remove(key);
                        if (previous.Borrowed is { } old)
                        {
                            // The owner keeps one anonymous card per grant. The same
                            // viewer may be playing that grant on several devices.
                            if (!_sent.Values.Any(s => s.Borrowed == old && now - s.SentUtc <= FederationRemoteViewerService.Silence))
                                _borrowedQueue?.Writer.TryWrite(old with { Pulse = old.Pulse with { Stopped = true } });
                        }
                        else
                        {
                            Enqueue(previous, new PeerViewerReport
                            {
                                Event = ViewerEvents.Stop, Key = key, ItemId = previous.ItemId,
                                PositionTicks = kind == ViewerEvents.Stop ? positionTicks : previous.PositionTicks
                            });
                        }

                        previous = null;
                    }

                    if (sent == null) return;
                    if (sent.ServerId != source?.ServerId || (issuer != null && sent.Pairing != issuer.Binding))
                    {
                        _sent.Remove(key);
                        return;
                    }

                    if (kind == ViewerEvents.Progress && previous != null && !IsDue(previous, now, positionTicks, isPaused, sent.Route)) return;

                    // Some clients vanish without stopping. Eviction fails closed:
                    // progress alone cannot recreate a forgotten play.
                    if (previous == null && _sent.Count >= MaxActiveReports)
                        _sent.Remove(_sent.MinBy(pair => pair.Value.SentUtc).Key);
                    _sent[key] = sent;
                    if (borrowed != null)
                    {
                        _borrowedQueue?.Writer.TryWrite(borrowed);
                        return;
                    }

                    Enqueue(sent, Build(previous == null ? ViewerEvents.Start : ViewerEvents.Progress, key, sent.ItemId, session, playSessionId, positionTicks, isPaused, sent.Route, sent.Server));
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Could not prepare a viewer report");
            }
        }

        /// <summary>The play session id a session is playing under, as last reported.</summary>
        public string? PlaySessionFor(string sessionId)
            => _playSessions.TryGetValue(sessionId, out var id) ? id : null;

        /// <summary>
        /// Whether a progress report is due: spacing elapsed, pause changed, the
        /// route changed, or the position jumped (a seek) by more than 10 s.
        /// </summary>
        internal static bool IsDue(Sent previous, DateTime now, long? positionTicks, bool isPaused, string route)
        {
            if (previous.IsPaused != isPaused || previous.Route != route || now - previous.SentUtc >= ProgressSpacing)
            {
                return true;
            }

            if (positionTicks is not long position || previous.PositionTicks is not long before)
            {
                return false;
            }

            var expected = before + (previous.IsPaused ? 0 : (now - previous.SentUtc).Ticks);
            return Math.Abs(position - expected) > TimeSpan.FromSeconds(10).Ticks;
        }

        private FederatedSource? ResolveSource(BaseItem item, SessionInfo session, string? mediaSourceId, string? handoff, out PeerPlaybackGrants.Issuer? issuer)
        {
            issuer = null;
            var key = FederationLibraryManager.GetFederationKey(item);
            var entry = key == null ? null : _federationManager.Cache.GetEntryByKey(key);
            if (entry == null) return null;
            var sources = entry.GetSourcesSnapshot();
            if (handoff != null)
            {
                return sources.FirstOrDefault(s => s.ServerId == handoff);
            }

            // A selector is a hint for the UI, not evidence of where to send a
            // viewer's name. Never substitute the highest-ranked friend here.
            if (!string.IsNullOrEmpty(mediaSourceId) && !(Guid.TryParse(mediaSourceId, out var id) && id == item.Id))
            {
                var named = sources.FirstOrDefault(s => string.Equals(FederationMediaSourceProvider.BuildSourceId(s), mediaSourceId, StringComparison.OrdinalIgnoreCase));
                if (named != null) return named;
                var grant = PeerPlaybackGrants.FindDirect(session.UserId, item.Id, mediaSourceId)
                    ?? PeerPlaybackGrants.Find(session.UserId, item.Id, mediaSourceId);
                issuer = grant?.Origin;
                return grant == null ? null : sources.FirstOrDefault(s => s.ServerId == grant.ServerId && s.RemoteItemId == grant.RemoteItemId);
            }

            if (ViewerCopyBinding.Shared.Find(session.UserId, session.DeviceId, item.Id) is { } bound)
            {
                return sources.FirstOrDefault(s => SourceCandidateFactory.Key(s) == bound.CopyKey);
            }

            // Non-smart playback may use the signed static path instead of a
            // device binding. Check the actual persisted path, not today's rank.
            if (sources.Length == 1) return sources[0];
            return string.IsNullOrEmpty(item.Path) ? null : sources.FirstOrDefault(s =>
                _federationManager.IsStoredStaticPathCurrent(item.Path, _federationManager.BuildStaticPath(entry, s), TimeSpan.Zero));
        }

        /// <summary>
        /// The copy the title's own id plays for this viewer's device, when the
        /// device-aware choice bound one (see <see cref="ViewerCopyBinding"/>); null otherwise.
        /// </summary>
        internal static FederatedSource? BoundSource(FederatedCacheEntry entry, Guid itemId, Guid? userId, string? deviceId)
        {
            if (userId is not { } user || ViewerCopyBinding.Shared.Find(user, deviceId, itemId) is not { } bound)
            {
                return null;
            }

            return entry.GetSourcesSnapshot().FirstOrDefault(s => string.Equals(SourceCandidateFactory.Key(s), bound.CopyKey, StringComparison.Ordinal));
        }

        internal static FederatedSource? PlayedSource(FederatedCacheEntry entry, Guid itemId, string? mediaSourceId, FederatedSource? defaultSource = null)
        {
            var sources = entry.GetSourcesSnapshot();
            if (!string.IsNullOrEmpty(mediaSourceId) && !string.Equals(mediaSourceId, itemId.ToString("N"), StringComparison.OrdinalIgnoreCase))
            {
                var played = sources.FirstOrDefault(s => string.Equals(FederationMediaSourceProvider.BuildSourceId(s), mediaSourceId, StringComparison.OrdinalIgnoreCase));
                if (played != null)
                {
                    return played;
                }
            }

            return defaultSource ?? entry.GetPrimarySource();
        }

        private PeerViewerReport Build(string kind, string key, Guid itemId, SessionInfo session, string? playSessionId, long? positionTicks, bool isPaused, string route, RemoteServer server)
            => new()
            {
                Event = kind,
                Key = key,
                ItemId = itemId,
                PositionTicks = positionTicks,
                IsPaused = isPaused,
                Route = route,
                PlayMethod = FederatedRoute.OwnerPlayMethod(route, session.PlayState?.PlayMethod, FederationPlaybackRoutes.IsCopyPlay(playSessionId)),
                ViewerId = session.UserId == Guid.Empty ? null : session.UserId.ToString("N"),
                ViewerName = session.UserName,
                Client = session.Client,
                ClientVersion = session.ApplicationVersion,
                DeviceName = session.DeviceName,
                DeviceId = session.DeviceId,
                PlaySessionId = playSessionId
            };

        /// <summary>An opaque, stable id for one playback: friends never see this server's own session ids.</summary>
        internal static string ReportKey(string sessionId, string? playSessionId)
            => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId + "|" + (playSessionId ?? string.Empty)))).Substring(0, 24).ToLowerInvariant();

        // RemoteServer objects may be edited in place while a report waits.
        private readonly record struct Destination(string Id, string Binding);

        private void Enqueue(Sent sent, PeerViewerReport report)
        {
            var server = sent.Server;
            var destination = new Destination(sent.ServerId, AnonymousViewer.Binding(server));
            if (sent.Pairing != BorrowedViewer.Link(server) || FriendPrivacyPolicy.Reports(server) == ViewerReporting.Off) return;
            _queue?.Writer.TryWrite((destination, report));
        }

        private bool IsUnsupported(Destination destination)
            => _unsupported.TryGetValue(destination.Id, out var prior)
                && prior.Binding == destination.Binding && prior.Until > UtcNow();

        private async Task SendLoopAsync(ChannelReader<(Destination Server, PeerViewerReport Report)> reader, CancellationToken token)
        {
            await foreach (var (server, report) in reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                try
                {
                    var current = _federationManager.GetServer(server.Id);
                    if (current is not { Enabled: true, Kind: ServerKind.Jellyfin, IsThroughLink: false }
                        || !FriendPrivacyPolicy.Active(current) || AnonymousViewer.Binding(current) != server.Binding
                        || Plugin.Instance?.Configuration?.ShareViewersWithFriends != true || IsUnsupported(server)) continue;

                    var client = _federationManager.GetClient(server.Id);
                    if (client == null || !client.CurrentPairing || AnonymousViewer.Binding(client.ServerConfig) != server.Binding) continue;
                    var outgoing = PrepareReport(current, report);
                    if (outgoing == null) continue;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    var status = await client.PostPeerAsync("Viewers", outgoing, timeout.Token).ConfigureAwait(false);
                    if (status is 404 or 405)
                    {
                        // A late response belongs to the queued destination, never its replacement.
                        var now = UtcNow();
                        if (_unsupported.Count >= MaxActiveReports)
                        {
                            foreach (var old in _unsupported.Where(entry => entry.Value.Until <= now))
                                _unsupported.TryRemove(old.Key, out _);
                        }
                        if (_unsupported.Count < MaxActiveReports || _unsupported.ContainsKey(server.Id))
                            _unsupported[server.Id] = (server.Binding, now + UnsupportedBackoff);
                    }
                    else if (status is not (>= 200 and < 300) and not 0)
                    {
                        _logger.LogDebug("[Federation] {Friend} did not accept a viewer report (HTTP {Status})", current.Name, status);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    // Resolving a changing pairing can fail before any HTTP request.
                    // Drop just this event. Do not re-route it or log request details.
                    _logger.LogDebug("[Federation] Viewer report skipped ({Reason})", ex.GetType().Name);
                }
            }
        }

        /// <summary>The last report sent for one playback.</summary>
        internal sealed record Sent(RemoteServer Server, Guid ItemId, DateTime SentUtc, long? PositionTicks, bool IsPaused, string Route, BorrowedSend? Borrowed = null)
        {
            internal string ServerId { get; } = Server.Id;
            internal string Pairing { get; } = BorrowedViewer.Link(Server);
        }
    }

    /// <summary>
    /// Owner side: friends' viewers watching this server's titles, shown as
    /// sessions on the dashboard (title, position, paused, play method) under
    /// "bob (friend-a)". The sessions have no local user, so nothing is
    /// recorded against anyone's watch history here. A viewer that goes quiet
    /// for 90 s is stopped.
    /// </summary>
    public sealed partial class FederationRemoteViewerService : IHostedService
    {
        internal static readonly TimeSpan Silence = TimeSpan.FromSeconds(90);
        internal const string DeviceIdPrefix = "federation-viewer-";

        private readonly ISessionManager _sessions;
        private readonly ILibraryManager _libraryManager;
        private readonly FederationPeerAccessService _peerAccess;
        private readonly ILogger<FederationRemoteViewerService> _logger;
        private readonly IRemoteServerClientFactory? _clientFactory;
        private readonly Dictionary<string, Viewer> _viewers = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim _gate = new(1, 1);
        private Timer? _sweep;

        /// <summary>
        /// Initializes a new instance of the <see cref="FederationRemoteViewerService"/> class.
        /// </summary>
        public FederationRemoteViewerService(
            ISessionManager sessions,
            ILibraryManager libraryManager,
            FederationPeerAccessService peerAccess,
            ILogger<FederationRemoteViewerService> logger,
            IRemoteServerClientFactory? clientFactory = null)
        {
            _sessions = sessions;
            _libraryManager = libraryManager;
            _peerAccess = peerAccess;
            _logger = logger;
            _clientFactory = clientFactory;
        }

        /// <summary>Clock, replaceable in tests.</summary>
        internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

        /// <inheritdoc />
        public Task StartAsync(CancellationToken cancellationToken)
        {
            _sweep = new Timer(_ => _ = SweepAsync(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public async Task StopAsync(CancellationToken cancellationToken)
        {
            _sweep?.Dispose();
            _sweep = null;
            _openedOriginals.Clear();
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                foreach (var key in _viewers.Keys.ToList())
                {
                    await EndAsync(key).ConfigureAwait(false);
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Friends' viewers currently shown, for the plugin's own dashboard card.</summary>
        public IReadOnlyList<(string Friend, string Viewer, Guid ItemId, string? Route)> Current()
        {
            _gate.Wait();
            try
            {
                return _viewers.Values.Where(v => v.Visible).Select(v => (v.Friend, v.ViewerName, v.ItemId, v.Route)).ToList();
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>
        /// Applies one report from <paramref name="caller"/>. Returns the HTTP
        /// status for the friend.
        /// </summary>
        public Task<int> ReceiveAsync(RemoteServer caller, PeerViewerReport report, string? remoteAddress)
            => ReceiveAsync(caller, report, remoteAddress, caller);

        // For a linked original, verify the viewer against their own server,
        // but check file permissions on the authenticated owner-to-owner link.
        internal async Task<int> ReceiveAsync(RemoteServer caller, PeerViewerReport report, string? remoteAddress, RemoteServer sharingWith)
        {
            if (Plugin.Instance?.Configuration?.ShowFriendsViewers == false)
            {
                return 204;
            }

            if (string.IsNullOrWhiteSpace(report.Key) || report.Key.Length > 64 || report.ItemId == Guid.Empty)
            {
                return 400;
            }

            var lease = new FriendPrivacyLease(sharingWith);
            var recipient = caller == sharingWith ? null : new FriendPrivacyLease(caller);
            var subject = caller == sharingWith ? AnonymousViewer.RuleSubject(caller, report) : null;
            bool Allowed(Guid id) => lease.Current() && Plugin.Instance?.Configuration.ShowFriendsViewers == true
                && recipient?.Current() != false
                && _peerAccess.IsItemVisible(sharingWith, subject, id)
                && (caller == sharingWith || (sharingWith.Linked && LinkCatalog.SendsThere(sharingWith)
                    && caller.ViaLinkedServerId == sharingWith.Id
                    && sharingWith.RemoteUserAccessRules.All(rule => _peerAccess.IsItemVisible(sharingWith, rule.RemoteUserId, id))));
            if (report.Event != ViewerEvents.Stop && !await IsVerifiedViewer(report.AnonymousProof == null ? caller : sharingWith, report).ConfigureAwait(false))
            {
                return 403;
            }

            var key = caller.Id + "|" + report.Key;
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (report.Event == ViewerEvents.Stop)
                {
                    if (_viewers.ContainsKey(key))
                    {
                        await EndAsync(key, report.PositionTicks).ConfigureAwait(false);
                    }

                    return 204;
                }

                var item = _libraryManager.GetItemById(report.ItemId);
                if (item == null)
                {
                    return 404;
                }

                if (!Allowed(item.Id))
                {
                    return 403;
                }

                _viewers.TryGetValue(key, out var viewer);
                var name = Label(report.AnonymousProof == null ? report.ViewerName : "Anonymous viewer", caller.Name);
                if (viewer?.Session.UserId is Guid local && local != Guid.Empty)
                {
                    _viewers.Remove(key);
                    return 403;
                }
                if (viewer != null && viewer.ViewerName != name)
                {
                    await EndAsync(key).ConfigureAwait(false);
                    viewer = null;
                }

                if (viewer != null && viewer.ItemId != item.Id)
                {
                    await StopPlaybackAsync(viewer, null).ConfigureAwait(false);
                    viewer.Started = false;
                }

                if (viewer == null)
                {
                    var callerPrefix = caller.Id + "|";
                    if (_viewers.Keys.Count(k => k.StartsWith(callerPrefix, StringComparison.Ordinal)) >= MaxViewersPerFriend)
                    {
                        return 429;
                    }

                    var session = await _sessions.LogSessionActivity(
                        Clean(report.Client, 64) ?? "Jellyfin",
                        Clean(report.ClientVersion, 32) ?? "0",
                        DeviceIdFor(caller, report),
                        DeviceLabel(report.DeviceName, caller.Name),
                        report.AnonymousProof != null || string.IsNullOrEmpty(remoteAddress) ? "0.0.0.0" : remoteAddress,
                        null!).ConfigureAwait(false);
                    if (session.UserId != Guid.Empty) return 403;
                    if (!Allowed(item.Id))
                    {
                        await _sessions.ReportSessionEnded(session.Id).ConfigureAwait(false);
                        return 403;
                    }
                    viewer = new Viewer(session, caller.Name, name);
                    _viewers[key] = viewer;
                }

                viewer.Permission = lease;
                viewer.Recipient = recipient;
                if (!viewer.Visible)
                {
                    await EndAsync(key).ConfigureAwait(false);
                    return 403;
                }

                viewer.Session.UserName = viewer.ViewerName;
                viewer.ItemId = item.Id;
                viewer.Route = report.Route;
                viewer.PlaySessionId = Clean(report.PlaySessionId, 64);
                viewer.LastReportUtc = UtcNow();
                if (Enum.TryParse<PlayMethod>(report.PlayMethod, true, out var method))
                {
                    if (!viewer.Started)
                    {
                        await _sessions.OnPlaybackStart(new PlaybackStartInfo
                        {
                            ItemId = item.Id,
                            SessionId = viewer.Session.Id,
                            MediaSourceId = item.Id.ToString("N"),
                            PositionTicks = report.PositionTicks,
                            IsPaused = report.IsPaused,
                            PlayMethod = method,
                            PlaySessionId = viewer.PlaySessionId,
                            CanSeek = true
                        }).ConfigureAwait(false);
                        viewer.Started = true;
                    }
                    else
                    {
                        await _sessions.OnPlaybackProgress(new PlaybackProgressInfo
                        {
                            ItemId = item.Id,
                            SessionId = viewer.Session.Id,
                            MediaSourceId = item.Id.ToString("N"),
                            PositionTicks = report.PositionTicks,
                            IsPaused = report.IsPaused,
                            PlayMethod = method,
                            PlaySessionId = viewer.PlaySessionId,
                            CanSeek = true
                        }).ConfigureAwait(false);
                    }
                }

                return 204;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Federation] Could not show a viewer from {Friend}", caller.Name);
                return 500;
            }
            finally
            {
                _gate.Release();
            }
        }

        internal async Task<bool> IsVerifiedViewer(RemoteServer caller, PeerViewerReport report)
        {
            if (report.AnonymousProof != null || report.SubjectProof != null) return await ConfirmAnonymous(caller, report).ConfigureAwait(false);
            if (_clientFactory == null || !Guid.TryParse(report.ViewerId, out var viewerId) || viewerId == Guid.Empty || string.IsNullOrWhiteSpace(report.ViewerName))
            {
                return false;
            }

            // A cached roster can outlive a revocation or a new pairing.
            var users = await _clientFactory.GetClient(caller).GetUsersAsync().ConfigureAwait(false);
            return users != null && users.Any(u => Guid.TryParse(u.Id, out var id) && id == viewerId && string.Equals(u.Name, report.ViewerName, StringComparison.Ordinal));
        }

        /// <summary>How a friend's viewer is named on the dashboard: "bob (friend-a)".</summary>
        internal static string Label(string? viewerName, string friendName)
            => (Clean(viewerName, 64) ?? "Someone") + " (" + friendName + ")";

        /// <summary>The device line: "Chrome · via friend-a".</summary>
        internal static string DeviceLabel(string? deviceName, string friendName)
            => (Clean(deviceName, 64) ?? "Device") + " · via " + friendName;

        /// <summary>How many viewer sessions one friend can have open here at once.</summary>
        private const int MaxViewersPerFriend = 20;

        /// <summary>
        /// The viewer's own device id, so a conversion this server runs for them
        /// (the handoff asks with that device id) shows its details on the same
        /// session. The caller namespace prevents one friend from attaching its
        /// report to another friend's or a local device session.
        /// </summary>
        internal static string DeviceIdFor(RemoteServer caller, PeerViewerReport report)
            => DeviceIdPrefix + caller.Id + "-" + (Clean(report.DeviceId, 96) ?? report.Key);

        private async Task SweepAsync()
        {
            if (!await _gate.WaitAsync(0).ConfigureAwait(false))
            {
                return;
            }

            try
            {
                var now = UtcNow();
                foreach (var (key, viewer) in _viewers.ToList())
                {
                    if (!viewer.Visible || now - viewer.LastReportUtc > Silence)
                    {
                        await EndAsync(key).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Viewer sweep failed");
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task EndAsync(string key, long? positionTicks = null)
        {
            if (!_viewers.Remove(key, out var viewer) || viewer.Session.UserId != Guid.Empty)
            {
                return;
            }

            await StopPlaybackAsync(viewer, positionTicks).ConfigureAwait(false);
            try
            {
                await _sessions.ReportSessionEnded(viewer.Session.Id).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Could not end a friend viewer's session");
            }
        }

        private async Task StopPlaybackAsync(Viewer viewer, long? positionTicks)
        {
            if (!viewer.Started)
            {
                return;
            }

            try
            {
                await _sessions.OnPlaybackStopped(new PlaybackStopInfo
                {
                    ItemId = viewer.ItemId,
                    SessionId = viewer.Session.Id,
                    MediaSourceId = viewer.ItemId.ToString("N"),
                    PositionTicks = positionTicks ?? viewer.Session.PlayState?.PositionTicks,
                    PlaySessionId = viewer.PlaySessionId
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Could not stop a friend viewer's playback");
            }

            viewer.Started = false;
        }

        private static string? Clean(string? value, int max)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            var cleaned = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (cleaned.Length == 0)
            {
                return null;
            }

            return cleaned.Length <= max ? cleaned : cleaned.Substring(0, max);
        }

        private sealed class Viewer
        {
            public Viewer(SessionInfo session, string friend, string viewerName)
            {
                Session = session;
                Friend = friend;
                ViewerName = viewerName;
            }

            public FriendPrivacyLease? Permission { get; set; }

            public FriendPrivacyLease? Recipient { get; set; }

            public bool Visible => Session.UserId == Guid.Empty && Plugin.Instance?.Configuration.ShowFriendsViewers == true
                && Permission?.Current() == true && Recipient?.Current() != false;

            public SessionInfo Session { get; }

            public string Friend { get; }

            public string ViewerName { get; }

            public Guid ItemId { get; set; }

            public string? Route { get; set; }

            public string? PlaySessionId { get; set; }

            public bool Started { get; set; }

            public DateTime LastReportUtc { get; set; }
        }
    }
}
