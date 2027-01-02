using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Jellyfin.Plugin.Federation.Tasks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Api
{
    /// <summary>
    /// API controller for federation plugin: servers, mappings, refresh, streaming, diagnostics.
    /// All data and mutating endpoints require an elevated (admin) session. The only
    /// anonymous endpoints are the static config page markup and capability-bounded stream
    /// proxy (clients fetch media source URLs without Jellyfin auth headers).
    /// </summary>
    [ApiController]
    [Route("Plugins/Federation")]
    public partial class FederationController : ControllerBase
    {
        /// <summary>
        /// The first plugin version whose Peer/* endpoints accept a scoped
        /// federation token instead of a real Jellyfin API key (see
        /// <see cref="Services.FederationTokenAuth"/>). Used only to turn a
        /// remote's reported plugin version into a human-readable reason in
        /// <see cref="TestServer"/> - not part of the actual compatibility gate
        /// itself, which is the <c>SupportsFederationToken</c> flag exchanged
        /// live during the friend-request handshake
        /// (see <see cref="Services.FederationFriendService"/>).
        /// </summary>
        private static readonly Version MinimumFederationTokenVersion = new(0, 0, 70);

        /// <summary>
        /// Upper bound for one internal page fetch while filling a single
        /// <see cref="GetPeerItems"/> response. The response is filled through as
        /// many of these as filtering requires, so a caller's page never comes
        /// back short just because some raw items were filtered out of it.
        /// </summary>
        private const int InternalPeerItemPageSize = 500;

        // Item ids per internal Ids= query. 100 ids keep the request line well
        // under Kestrel's 8 KB limit together with the long Fields list.
        private const int InternalIdsPerFetch = 100;

        // How long a library's id-sorted order is reused across the pages of
        // one sync, so items added mid-sync do not shift later pages.
        private static readonly TimeSpan StableOrderLifetime = TimeSpan.FromMinutes(10);

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Created, StableOrder Order)> StableOrders = new();
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> RemoteUserPolicyVersions = new(StringComparer.Ordinal);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> RemoteUserPolicyWorkers = new(StringComparer.Ordinal);

        // Title-list hashes remembered per item with the Etag (a fingerprint of the
        // item's last-saved time) they were computed for, so an unchanged sync
        // does not rebuild every item's full details. Recomputed after
        // six hours even when Jellyfin saves a change without touching it.
        private static readonly PeerIndexHashCache IndexHashes = new();

        /// <summary>Every item id a sync query matches, sorted, with each item's Etag when Jellyfin reported one.</summary>
        private sealed record StableOrder(IReadOnlyList<Guid> Ids, IReadOnlyDictionary<Guid, string> Etags);

        private readonly ILogger<FederationController> _logger;
        private readonly FederationSyncService _syncService;
        private readonly FederationLibraryManager _federationManager;
        private readonly LibraryProvisioningService _provisioning;
        private readonly FederationStreamHandler _streamHandler;
        private readonly IRemoteServerClientFactory _clientFactory;
        private readonly FederationItemCache _cache;
        private readonly FederationItemPersistenceService _persistence;
        private readonly WanBandwidthMonitor _bandwidthMonitor;
        private readonly FederationFriendService _friends;
        private readonly ILibraryManager _libraryManager;
        private readonly IUserManager _userManager;
        private readonly FederationDownloadService _downloadService;
        private readonly FederationPlaybackTokenService _playbackTokens;
        private readonly FederationUserSessionTokenService _userSessionTokens;
        private readonly FederationPeerAccessService _peerAccess;
        private readonly IServerApplicationHost _applicationHost;
        private readonly FederationNowWatchingService _nowWatching;
        private readonly ExternalCatalogRegistry _externalCatalogs;
        private readonly TailscaleService _tailscale;
        private readonly ITaskManager _taskManager;
        private readonly FederationQualityAdvisorService _qualityAdvisor;
        private readonly FederationAvailabilityService _availability;
        private readonly IAuthorizationContext _authorizationContext;
        private readonly FederationLogBuffer _logBuffer;
        private readonly FederationRemoteTranscodeGateway _remoteTranscodeGateway;
        private readonly RemoteTranscodeSessionRegistry _remoteTranscodeSessions;
        private readonly FriendDataLimits? _limits;
        private readonly FederationDeviceDownloadService? _deviceDownloads;
        private readonly FederationFriendFavoritesService? _friendFavorites;
        private readonly FederationFriendPopularService? _friendPopular;
        private readonly FederatedPartyService? _parties;
        private readonly FederationRemoteViewerService? _remoteViewers;
        private readonly TranscodePlacementService? _placement;
        private readonly RemoteTranscodeHandoffs? _handoffs;
        private readonly AdaptiveSourceRanking? _ranking;
        private readonly FederationViewerReporter? _viewerReporter;
        private readonly MediaBrowser.Controller.Session.ISessionManager? _sessionManager;
        private readonly PlaybackRouteMetrics? _routeMetrics;
        private readonly RemoteAccessControlService? _playbackAccess;

        public FederationController(
            ILogger<FederationController> logger,
            FederationSyncService syncService,
            FederationLibraryManager federationManager,
            LibraryProvisioningService provisioning,
            FederationStreamHandler streamHandler,
            IRemoteServerClientFactory clientFactory,
            FederationItemCache cache,
            FederationItemPersistenceService persistence,
            WanBandwidthMonitor bandwidthMonitor,
            FederationFriendService friends,
            ILibraryManager libraryManager,
            IUserManager userManager,
            FederationDownloadService downloadService,
            FederationPlaybackTokenService playbackTokens,
            FederationUserSessionTokenService userSessionTokens,
            FederationPeerAccessService peerAccess,
            IServerApplicationHost applicationHost,
            FederationNowWatchingService nowWatching,
            ExternalCatalogRegistry externalCatalogs,
            TailscaleService tailscale,
            ITaskManager taskManager,
            FederationQualityAdvisorService qualityAdvisor,
            FederationAvailabilityService availability,
            IAuthorizationContext authorizationContext,
            FederationLogBuffer logBuffer,
            FederationRemoteTranscodeGateway? remoteTranscodeGateway = null,
            RemoteTranscodeSessionRegistry? remoteTranscodeSessions = null,
            FederationDeviceDownloadService? deviceDownloads = null,
            FederationFriendFavoritesService? friendFavorites = null,
            FederationFriendPopularService? friendPopular = null,
            FederatedPartyService? parties = null,
            FederationRemoteViewerService? remoteViewers = null,
            TranscodePlacementService? placement = null,
            RemoteTranscodeHandoffs? handoffs = null,
            AdaptiveSourceRanking? ranking = null,
            FederationViewerReporter? viewerReporter = null,
            MediaBrowser.Controller.Session.ISessionManager? sessionManager = null,
            FriendDataLimits? limits = null,
            PlaybackRouteMetrics? routeMetrics = null,
            RemoteAccessControlService? playbackAccess = null)
        {
            _playbackAccess = playbackAccess;
            _routeMetrics = routeMetrics;
            _limits = limits;
            _viewerReporter = viewerReporter;
            _sessionManager = sessionManager;
            _remoteViewers = remoteViewers;
            _placement = placement;
            _handoffs = handoffs;
            _ranking = ranking;
            _logger = logger;
            _syncService = syncService;
            _federationManager = federationManager;
            _provisioning = provisioning;
            _streamHandler = streamHandler;
            _clientFactory = clientFactory;
            _cache = cache;
            _persistence = persistence;
            _bandwidthMonitor = bandwidthMonitor;
            _userManager = userManager;
            _friends = friends;
            _libraryManager = libraryManager;
            _downloadService = downloadService;
            _playbackTokens = playbackTokens;
            _userSessionTokens = userSessionTokens;
            _peerAccess = peerAccess;
            _applicationHost = applicationHost;
            _nowWatching = nowWatching;
            _externalCatalogs = externalCatalogs;
            _tailscale = tailscale;
            _taskManager = taskManager;
            _qualityAdvisor = qualityAdvisor;
            _availability = availability;
            _authorizationContext = authorizationContext;
            _logBuffer = logBuffer;
            _remoteTranscodeGateway = remoteTranscodeGateway ?? new FederationRemoteTranscodeGateway(Microsoft.Extensions.Logging.Abstractions.NullLogger<FederationRemoteTranscodeGateway>.Instance);
            _remoteTranscodeSessions = remoteTranscodeSessions ?? new RemoteTranscodeSessionRegistry();
            _deviceDownloads = deviceDownloads;
            _friendFavorites = friendFavorites;
            _friendPopular = friendPopular;
            _parties = parties;
        }

        /// <summary>
        /// Pushes this plugin's own scheduled task's trigger back in sync with
        /// whatever RefreshIntervalHours was just saved. IScheduledTaskWorker.
        /// Triggers is only ever seeded from GetDefaultTriggers() the very first
        /// time a task is registered - every save afterward is otherwise
        /// invisible to Jellyfin's task scheduler, since it treats a task's live
        /// trigger set as admin-owned state from then on, not something to keep
        /// re-deriving. Without this, changing "Refresh interval" in this
        /// plugin's own Advanced settings silently did nothing after first
        /// install; the admin had to go find "Refresh Federation Cache" under
        /// Jellyfin's own Dashboard - Scheduled Tasks and edit its trigger by
        /// hand to actually change the cadence. Best-effort: a failure here just
        /// means the interval takes until a server restart to apply, same as
        /// before this existed, so it never blocks the save itself.
        /// </summary>
        private void SyncRefreshTaskTrigger()
        {
            try
            {
                var worker = _taskManager.ScheduledTasks.FirstOrDefault(w => w.ScheduledTask is FederationRefreshTask);
                if (worker?.ScheduledTask is not FederationRefreshTask task)
                {
                    return;
                }

                worker.Triggers = task.GetDefaultTriggers().ToList();
                worker.ReloadTriggerEvents();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Federation] Could not refresh the live schedule for the refresh task after a config change");
            }
        }

        /// <summary>
        /// Reads <see cref="RemoteServerClient.RemoteUserIdHeader"/> from the
        /// current request - which of the calling friend's own local users
        /// triggered this call, if they sent it. Used by every Peer/* endpoint
        /// (and <see cref="IssuePlaybackToken"/>) to evaluate a
        /// <see cref="RemoteUserAccessRule"/> via <see cref="_peerAccess"/>; null
        /// (evaluated as "no per-user rule applies, fall back to the caller's
        /// whole-relationship scope") when the caller doesn't send it.
        /// </summary>
        private string? RequestingRemoteUserId()
        {
            return Request.Headers.TryGetValue(RemoteServerClient.RemoteUserIdHeader, out var values)
                ? values.ToString()
                : null;
        }

        #region Configuration

        /// <summary>
        /// Serves the static configuration page markup (contains no secrets).
        /// </summary>
        [HttpGet("Config")]
        [AllowAnonymous]
        [Produces("text/html")]
        public IActionResult GetConfigPage()
        {
            try
            {
                var assembly = System.Reflection.Assembly.GetExecutingAssembly();
                var resourceName = "Jellyfin.Plugin.Federation.Web.admin.configPage.html";
                using var stream = assembly.GetManifestResourceStream(resourceName);
                if (stream == null)
                {
                    return NotFound("Configuration page resource not found");
                }

                using var reader = new System.IO.StreamReader(stream, System.Text.Encoding.UTF8);
                var html = reader.ReadToEnd();

                // No caching headers were set here before, which left it up to each
                // browser's own heuristics whether a re-visit re-fetched this page or
                // served a stale copy from its HTTP cache - a real, previously-hit
                // source of "I shipped a fix but it doesn't look like it's there"
                // confusion (see WebClientInjector's own permission-bug history).
                // Explicit no-store removes that ambiguity entirely: this page is
                // small, admin-only, and always current when reloaded.
                Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
                Response.Headers.Pragma = "no-cache";
                return Content(html, "text/html; charset=utf-8");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Federation] Error serving config page");
                return StatusCode(500, $"Error: {ex.Message}");
            }
        }

        /// <summary>
        /// Returns the plugin configuration with API keys stripped (HasApiKey flags instead).
        /// </summary>
        [HttpGet("Configuration")]
        [Authorize(Policy = "RequiresElevation")]
        public ActionResult<object> GetConfiguration()
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            return Ok(Sanitize(config, _limits));
        }

        [HttpPost("Configuration")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> UpdateConfiguration([FromBody] System.Text.Json.Nodes.JsonObject? body, CancellationToken cancellationToken)
        {
            if (body == null)
            {
                return BadRequest(new { error = "Configuration is required" });
            }

            InvalidateQualityUpgradeCache();

            try
            {
                var plugin = Plugin.Instance!;
                PluginConfiguration existing;
                (RemoteServer Row, string Binding, bool Linked)[] endpoints;
                static (RemoteServer, string, bool) Snapshot(RemoteServer row)
                    => (row, BorrowedViewer.Link(row), row.Linked);
                PluginConfiguration config;
                lock (plugin.SharingLock)
                {
                    existing = plugin.Configuration;
                    endpoints = existing.RemoteServers.Select(Snapshot).ToArray();
                    config = ConfigurationUpdate.Merge(body, existing);
                }
                // Preserve existing API keys: the GET endpoint never serializes them,
                // so an empty key in the POST body means "unchanged".
                foreach (var server in config.RemoteServers ?? new List<RemoteServer>())
                {
                    if (string.IsNullOrEmpty(server.ApiKey))
                    {
                        var old = existing?.RemoteServers?.FirstOrDefault(s => s.Id == server.Id);
                        if (old != null)
                        {
                            server.ApiKey = old.ApiKey;
                        }
                    }

                    // The config page's main Save form (see saveConfiguration() in
                    // configPage.html) only ever POSTs the explicit field list it
                    // knows how to edit - every other per-server field managed
                    // exclusively through its own dedicated endpoint (sharing via
                    // Friends/{id}/Sharing, per-remote-user overrides via
                    // Friends/{id}/RemoteUserRule, friendship identity via the
                    // Friends/* handshake) would otherwise silently reset to its C#
                    // default on every unrelated main Save, same class of bug the
                    // top-level-field preservation block below this loop already
                    // guards against.
                    var oldServer = existing?.RemoteServers?.FirstOrDefault(s => s.Id == server.Id);
                    if (oldServer == null)
                    {
                        if (server.Kind == ServerKind.JellyfinAccount)
                            return BadRequest(new { error = "Add account servers through the sign-in form." });
                        server.Linked = false;
                        server.LinkedAtUtc = null;
                        server.LinkKey = string.Empty;
                        server.IssuedLinkKey = string.Empty;
                        server.ViaLinkedServerId = string.Empty;
                        server.LinkCatalog = LinkCatalogDirection.BothWays;
                        server.LinkCatalogPeer = null;
                    }

                    // Pairing is made and changed only by the pairing service: a paired
                    // friend keeps its link address and keys, and nothing posted here can
                    // create a pairing or point a friend at a link.
                    CopyPairing(oldServer != null && oldServer.Paired ? oldServer : new RemoteServer(), server);
                    if (oldServer != null && oldServer.Paired)
                    {
                        // Its address and token come from the link and the hello only.
                        server.Url = oldServer.Url;
                        server.ApiKey = oldServer.ApiKey;
                    }

                    if (oldServer != null)
                    {
                        FederationServerPresentation.PreserveConnectionMetadata(oldServer, server);
                        server.FederationId = oldServer.FederationId;
                        server.ShareAllLibraries = oldServer.ShareAllLibraries;
                        server.SharedLibraryFolderIds = oldServer.SharedLibraryFolderIds;
                        server.RemoteUserAccessRules = oldServer.RemoteUserAccessRules;
                        server.FriendUserAccessRules = oldServer.FriendUserAccessRules;
                        server.ExcludedItemIds = oldServer.ExcludedItemIds;
                        server.AllowDownloads = oldServer.AllowDownloads;
                        server.AllowBulkDownloads = oldServer.AllowBulkDownloads;
                        server.AllowRemoteTranscode = oldServer.AllowRemoteTranscode;
                        server.MonthlyDataCapGb = oldServer.MonthlyDataCapGb;
                        server.MaxConcurrentStreams = oldServer.MaxConcurrentStreams;
                        server.DirectLinkMode = oldServer.DirectLinkMode;
                        server.PeerAllowsDownloads = oldServer.PeerAllowsDownloads;
                        server.PeerSharesFavorites = oldServer.PeerSharesFavorites;

                        // IssuedApiKey (the federation token this server minted for the
                        // friend, added alongside the token-rewrite) was missing from
                        // this list entirely - same "silently reset on every unrelated
                        // save" class of bug this whole block exists to guard against,
                        // except for a field where losing it is actively dangerous
                        // rather than just annoying: once wiped, FederationTokenAuth.
                        // ResolveCaller can never match this friend's incoming requests
                        // again (it skips any entry with an empty IssuedApiKey), so every
                        // Peer/* call and PlaybackToken/RegisterUserSession request they
                        // ever make comes back 401 - indistinguishable from a genuinely
                        // revoked/incompatible-version friend - until the whole
                        // friendship is torn down and re-established from scratch.
                        // Confirmed live: a single config save broke an otherwise-working
                        // fresh handshake this same session.
                        server.IssuedApiKey = oldServer.IssuedApiKey;

                        // The link and friends used through it are made only by
                        // LinkedServerService; nothing posted here can create or
                        // change them.
                        server.Linked = oldServer.Linked;
                        server.LinkedAtUtc = oldServer.LinkedAtUtc;
                        server.LinkKey = oldServer.LinkKey;
                        server.IssuedLinkKey = oldServer.IssuedLinkKey;
                        server.ViaLinkedServerId = oldServer.ViaLinkedServerId;
                        server.LinkCatalog = oldServer.LinkCatalog;
                        server.LinkCatalogPeer = oldServer.LinkCatalogPeer;
                        if (oldServer.IsThroughLink)
                        {
                            server.Url = oldServer.Url;
                            server.FederationId = oldServer.FederationId;
                        }

                        // Kind is set once at creation (Servers POST) and has no field
                        // in the main Save form - same class of bug as the rest of this
                        // block. Without this, every unrelated config save silently
                        // reset every Plex (or other non-Jellyfin) server back to
                        // ServerKind.Jellyfin, since that's the property's C# default
                        // when the incoming JSON has no Kind at all. Confirmed live:
                        // this happened to a freshly-added Plex server within the same
                        // session it was created in.
                        server.Kind = oldServer.Kind;
                        if (oldServer.Kind == ServerKind.JellyfinAccount)
                        {
                            server.Url = oldServer.Url;
                            server.UserId = oldServer.UserId;
                            server.ApiKey = oldServer.ApiKey;
                            server.Priority = int.MaxValue;
                        }

                        // Same class of bug as Kind immediately above, for the same
                        // reason: no field in the main Save form, so without this an
                        // already-recorded allow-list would silently reset to null
                        // (meaning "allow everything") on every unrelated save -
                        // exactly the sharing-consent regression this field exists
                        // to prevent, just triggered by Save instead of never being
                        // enforced at all.
                        server.AllowedExternalLibraryIds = oldServer.AllowedExternalLibraryIds;
                    }
                }

                // Preserve server-internal state the config page's UI has no field
                // for and never sends: the config page builds its POST body from an
                // explicit field list (see saveConfiguration() in configPage.html),
                // so anything added to PluginConfiguration since then silently reset
                // to its C# default on every save - including mid-migration, which
                // made the tiered-creation migration re-trigger (deleting and
                // recreating every federated item again) on the very next sync after
                // any unrelated config save.
                if (existing != null)
                {
                    config.MigratedTieredCreationV4 = existing.MigratedTieredCreationV4;
                    config.MigratedSeasonIndexV5 = existing.MigratedSeasonIndexV5;
                    config.MigratedRemoteLocationV6 = existing.MigratedRemoteLocationV6;
                    config.MigratedRemotePathV7 = existing.MigratedRemotePathV7;
                    config.MigratedStockTypesV8 = existing.MigratedStockTypesV8;

                    // These two migration flags were added after the block above and
                    // never wired into it (found while restoring the friend system
                    // below, same "silently reset" class of bug the comment above
                    // describes) - without this, every config save from the UI would
                    // re-trigger a full item rebuild of every WAN-capped/shortcut-
                    // affected federated item on the very next sync.
                    config.MigratedRemoveShortcutV9 = existing.MigratedRemoveShortcutV9;
                    config.MigratedPlaceholderPathV10 = existing.MigratedPlaceholderPathV10;
                    config.MigratedContainerV11 = existing.MigratedContainerV11;

                    // Friend state and this server's identity are likewise server-
                    // internal - the config page never sends them, so without this
                    // every save would wipe pending friend requests and mint a new
                    // federation identity out from under any friend who already has
                    // the old one recorded.
                    config.LocalFederationId = existing.LocalFederationId;
                    config.IncomingFriendRequests = existing.IncomingFriendRequests;
                    config.OutgoingFriendRequests = existing.OutgoingFriendRequests;
                    config.IncomingPlexOffers = existing.IncomingPlexOffers;
                    config.PlexMetadataSource = existing.PlexMetadataSource;

                    // Pools are managed through their own Pools/* endpoints (create,
                    // invite, leave), never sent by the config page's main Save form -
                    // same class of field as the friend-request lists above.
                    config.Pools = existing.Pools;

                    // Same class of field again, found while adding the two above:
                    // pending pool invites were never preserved, so any unrelated
                    // config save silently dropped every invite a friend was still
                    // deciding on (and every invite this server itself had sent and
                    // was still waiting on) with no way to get it back.
                    config.OutgoingPoolInvites = existing.OutgoingPoolInvites;
                    config.DeclinedDiscoveryCandidates = existing.DeclinedDiscoveryCandidates ?? new();
                    config.IncomingPoolInvites = existing.IncomingPoolInvites;

                    // Set through its own Setup/Connectivity endpoint, not the main
                    // Save form - same class of field as Pools above.
                    config.ConnectivityMode = existing.ConnectivityMode;

                    // The native relay key is process-memory only; always keep the
                    // legacy persisted field empty on ordinary configuration saves.
                    config.InternalRelayApiKey = string.Empty;

                    config.IncomingFilter = existing.IncomingFilter ?? new IncomingContentFilter();
                    config.MigratedIncomingFilterV12 = existing.MigratedIncomingFilterV12;

                    // Same class of field again, the sending-side counterpart to
                    // HiddenFederatedItemIds above: managed exclusively through
                    // the Sharing/Disable, Sharing/Enable and Sharing/Excluded
                    // endpoints (see the "Outgoing sharing" region below), never
                    // sent by the main Save form. Without this, an item an admin
                    // explicitly stopped sharing with every friend would silently
                    // become visible to all of them again on the next unrelated
                    // config save - enforced in FederationPeerAccessService.IsItemVisible.
                    config.GloballyExcludedItemIds = existing.GloballyExcludedItemIds;
                    config.EnableRemoteTranscodeForFriends = existing.EnableRemoteTranscodeForFriends;
                    config.LocalTranscodeRestriction = existing.LocalTranscodeRestriction;
                    config.AllowSoundOnlyConversion = existing.AllowSoundOnlyConversion;
                    config.AllowPlayWithoutBurnedSubtitle = existing.AllowPlayWithoutBurnedSubtitle;
                    config.DirectLinkOptIn = existing.DirectLinkOptIn;
                    config.PairingOptIn = existing.PairingOptIn;
                    config.HybridPairingOptIn = existing.HybridPairingOptIn;
                    config.PairingPortFirst = existing.PairingPortFirst;
                    config.PairingPortLast = existing.PairingPortLast;
                    config.DirectLinkStunServers = existing.DirectLinkStunServers;
                    config.MaxRemoteTranscodesPerFriend = existing.MaxRemoteTranscodesPerFriend;
                    config.UseFriendsTranscoders = existing.UseFriendsTranscoders;
                    config.ShareConversionLogsWithFriends = existing.ShareConversionLogsWithFriends;
                    config.ShareFavoritesWithFriends = existing.ShareFavoritesWithFriends;
                    config.ShowFriendsFavorites = existing.ShowFriendsFavorites;
                    config.SharePopularWithFriends = existing.SharePopularWithFriends;
                    config.ShowFriendsPopular = existing.ShowFriendsPopular;
                    config.HostWatchPartiesWithFriends = existing.HostWatchPartiesWithFriends;
                    config.JoinFriendsWatchParties = existing.JoinFriendsWatchParties;
                    config.DownloadDestination = existing.DownloadDestination;
                    config.ShareViewersWithFriends = existing.ShareViewersWithFriends;
                    config.ShowFriendsViewers = existing.ShowFriendsViewers;
                    config.ShareTranscodeHardware = existing.ShareTranscodeHardware;
                    config.SmartTranscodePlacement = existing.SmartTranscodePlacement;
                    config.TranscodeHardwareMode = existing.TranscodeHardwareMode;
                    config.TranscodeHardwareOffloaded = existing.TranscodeHardwareOffloaded;
                    config.ManualTranscodeGpu = existing.ManualTranscodeGpu;
                    config.ManualTranscodeCpu = existing.ManualTranscodeCpu;
                    config.ManualTranscodeCpuThreads = existing.ManualTranscodeCpuThreads;
                    config.ManualHardwareDecodeCodecs = existing.ManualHardwareDecodeCodecs;
                    config.ManualHardwareEncodeCodecs = existing.ManualHardwareEncodeCodecs;
                    config.PlacementMinimum4k = existing.PlacementMinimum4k;
                    config.PlacementMinimumHd = existing.PlacementMinimumHd;
                    config.PlacementCpuThreadsCountAsEncode = existing.PlacementCpuThreadsCountAsEncode;

                    // Managed by the dedicated QualityUpgrades/Exclude endpoints,
                    // not serialized back by the main settings form.
                    config.QualityUpgradeExcludedItemIds = existing.QualityUpgradeExcludedItemIds;
                }

                // DedupProviderIds is a free-form comma-separated text field on the
                // Advanced tab. Without normalisation, repeated saves with the default
                // "imdb,tmdb,tvdb" value grew to 84 entries (28× the default) on at
                // least one live install, because the list was never de-duplicated and
                // the raw user input was saved verbatim each time. Normalise here so
                // any existing bloat is cleaned on the very next save, and future
                // saves cannot re-introduce it.
                if (config.DedupProviderIds != null)
                {
                    config.DedupProviderIds = config.DedupProviderIds
                        .Where(s => !string.IsNullOrWhiteSpace(s))
                        .Select(s => s.Trim().ToLowerInvariant())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    if (config.DedupProviderIds.Count == 0)
                    {
                        config.DedupProviderIds = new List<string> { "imdb", "tmdb", "tvdb" };
                    }
                }

                var errors = ConfigValidator.Validate(config);
                if (errors.Count > 0)
                {
                    return BadRequest(new { error = "Invalid configuration", details = errors });
                }

                var folders = _libraryManager.GetVirtualFolders();
                List<string> retired;
                lock (plugin.SharingLock)
                {
                    // Reject a stale merge before any cache remapping: mixing old
                    // endpoint fields with a newly issued credential is not safe.
                    if (!ReferenceEquals(plugin.Configuration, existing) || !endpoints.SequenceEqual(existing.RemoteServers.Select(Snapshot)))
                        return Conflict();
                    // A new address must get its own bilateral approval, even
                    // when the edit was made through the full settings form.
                    if (config.RemoteServers?.Any(row => endpoints.Any(e => e.Linked && e.Row.Id == row.Id
                        && (e.Row.Url != row.Url || e.Row.ApiKey != row.ApiKey))) == true) return Conflict();
                    retired = FederationLibraryTargets.Collapse(config, folders, _cache);
                    _logger.LogInformation("[Federation] Updating configuration with {ServerCount} servers", config.RemoteServers?.Count ?? 0);
                    plugin.UpdateConfigurationPreservingHiddenItems(config);
                }
                _clientFactory.InvalidateAll();
                SyncRefreshTaskTrigger();

                // A mapping deleted from config used to orphan everything it ever
                // created, forever: its library folder, every virtual item in it,
                // and all its cache entries - nothing ever looked at names that
                // were no longer in the config (ClearMapping had no production
                // caller at all). Clean them up here instead: clear the cache
                // entries, reconcile (which deletes every persisted item whose
                // cache entry is gone - see FederationItemPersistenceService),
                // then remove/detach the provisioned library itself.
                // Collapse remaps cache keys first, so retired split libraries
                // must not go through ClearMapping or those entries are wiped.
                var retiredSet = new HashSet<string>(retired, StringComparer.OrdinalIgnoreCase);
                var removedMappingNames = (existing?.LibraryMappings ?? new List<LibraryMapping>())
                    .Select(m => m.LocalLibraryName)
                    .Except((config.LibraryMappings ?? new List<LibraryMapping>()).Select(m => m.LocalLibraryName), StringComparer.OrdinalIgnoreCase)
                    .ToList();

                foreach (var removedName in removedMappingNames)
                {
                    try
                    {
                        await _persistence.CheckpointMappingAsync(removedName, cancellationToken).ConfigureAwait(false);
                        if (retiredSet.Contains(removedName))
                        {
                            await _provisioning.RemoveLibraryAsync(removedName).ConfigureAwait(false);
                            _logger.LogInformation("[Federation] Removed leftover split library {Name}; content now merges into Movies/Shows", removedName);
                            continue;
                        }

                        _cache.ClearMapping(removedName);
                        await _persistence.ReconcileBeforeRemovalAsync(new LibraryMapping { LocalLibraryName = removedName }, cancellationToken).ConfigureAwait(false);
                        await _provisioning.RemoveLibraryAsync(removedName).ConfigureAwait(false);
                        _logger.LogInformation("[Federation] Removed library mapping {Name}: deleted its federated items and library", removedName);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[Federation] Cleanup after removing mapping {Name} failed; leftovers will be retried on the next sync", removedName);
                    }
                }

                // Unticking a friend's library must remove what it brought in right
                // away, not at the next scheduled sync: sweep servers that no longer
                // feed a mapping and reconcile so their items leave the library now.
                var unselected = _syncService.PruneUnselectedServerSources();
                foreach (var mappingName in unselected)
                {
                    try
                    {
                        await _persistence.ReconcileMappingAsync(
                            config.LibraryMappings!.First(m => string.Equals(m.LocalLibraryName, mappingName, StringComparison.OrdinalIgnoreCase)),
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[Federation] Cleanup after unticking a source in {Name} failed; it will be retried on the next sync", mappingName);
                    }
                }

                var remapped = FederationLibraryTargets.RemapStaleCacheEntries(config, folders, _cache);
                if (removedMappingNames.Count > 0 || remapped > 0 || unselected.Count > 0)
                {
                    await _cache.SaveAsync(cancellationToken).ConfigureAwait(false);
                }

                if (config.AutoProvisionLibraries)
                {
                    await _provisioning.EnsureLibrariesAsync(cancellationToken).ConfigureAwait(false);
                }

                return Ok(new { success = true, message = "Configuration updated successfully" });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Federation] Error updating configuration");
                return StatusCode(500, new { error = "Failed to update configuration", message = ex.Message });
            }
        }

        #endregion

        #region Web client badge

        /// <summary>
        /// Serves the client-side script that draws a small icon next to federated
        /// items' titles in jellyfin-web, injected into index.html by
        /// <see cref="Services.WebClientInjector"/>. Static asset containing no
        /// secrets, so anonymous like the config page above.
        /// </summary>
        [HttpGet("ClientScript")]
        [AllowAnonymous]
        [Produces("application/javascript")]
        public IActionResult GetClientScript()
        {
            try
            {
                var assembly = System.Reflection.Assembly.GetExecutingAssembly();
                var resourceName = "Jellyfin.Plugin.Federation.Web.client.federation-badge.js";
                using var stream = assembly.GetManifestResourceStream(resourceName);
                if (stream == null)
                {
                    return NotFound("Client script resource not found");
                }

                using var reader = new System.IO.StreamReader(stream, System.Text.Encoding.UTF8);
                var js = "(function(){function startFederationBadge(){\n" + reader.ReadToEnd()
                    + "\n}if(document.readyState === 'loading'){document.addEventListener('DOMContentLoaded',startFederationBadge,{once:true});}else{startFederationBadge();}}());";
                using var adaptive = assembly.GetManifestResourceStream("Jellyfin.Plugin.Federation.Web.client.federation-adaptive.js");
                if (adaptive != null)
                {
                    using var adaptiveReader = new System.IO.StreamReader(adaptive);
                    js += "\n" + adaptiveReader.ReadToEnd();
                }

                // Same reasoning as GetConfigPage's no-store: this is loaded into
                // every page of jellyfin-web via a plain <script src> with no
                // cache-busting query param, so a browser is otherwise free to keep
                // serving an old cached copy indefinitely after an upgrade.
                Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
                Response.Headers.Pragma = "no-cache";
                return Content(js, "application/javascript; charset=utf-8");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Federation] Error serving client script");
                return StatusCode(500, $"Error: {ex.Message}");
            }
        }

        /// <summary>
        /// Returns the local item ids (format "N") of every currently federated
        /// item, for <see cref="GetClientScript"/> to badge in the UI. Requires a
        /// logged-in Jellyfin session, not elevation: ordinary viewers need this
        /// map for badges. Ids plus friend display names only; no secrets.
        /// </summary>
        [HttpGet("FederatedIds")]
        [Authorize]
        [Produces("application/json")]
        public ActionResult<object> GetFederatedIds()
            => Ok(BuildClientCatalog().Items);

        [HttpGet("ClientCatalog")]
        [Authorize]
        [Produces("application/json")]
        public ActionResult<object> GetClientCatalog([FromQuery] bool compact = false)
        {
            var catalog = BuildClientCatalog();
            var tag = compact ? catalog.GroupedTag : catalog.Tag;
            Response.Headers.CacheControl = "private, no-store";
            Response.Headers.ETag = tag;
            if (Request.GetTypedHeaders().IfNoneMatch?.Any(candidate => candidate.ToString() == tag) == true)
                return StatusCode(StatusCodes.Status304NotModified);
            if (compact)
                return Ok(new { groups = catalog.Groups(HttpContext.RequestAborted),
                    idCount = catalog.Items.Count + catalog.UnavailableIds.Count,
                    unavailableIds = catalog.UnavailableIds, hasFriends = catalog.HasFriends,
                    hasFlex = catalog.HasFlex, offlineSources = catalog.OfflineSources, recentImports = true });
            return Ok(new { items = catalog.Items, unavailableIds = catalog.UnavailableIds,
                hasFriends = catalog.HasFriends, hasFlex = catalog.HasFlex,
                offlineSources = catalog.OfflineSources, recentImports = true });
        }

        private CatalogProjection.Snapshot BuildClientCatalog()
        {
            var config = Plugin.Instance?.Configuration;
            var cache = _federationManager.Cache;
            return CatalogProjection.For(cache).Read(cache.GetEntriesForAvailability(),
                config?.RemoteServers ?? [],
                id => _availability.GetAvailability(id)?.Reachability ?? ServerReachability.Unknown,
                _federationManager.ComputeItemId,
                config?.HiddenFederatedItemIds is { Count: > 0 } hidden ? new(hidden, StringComparer.OrdinalIgnoreCase) : null,
                HttpContext.RequestAborted);
        }

        /// <summary>
        /// Non-sensitive presentation preferences consumed by the injected
        /// jellyfin-web client. Anonymous read is safe because this returns only
        /// cosmetic preferences and no server/item/user data; changing it still
        /// requires the elevated configuration endpoint.
        /// </summary>
        [HttpGet("ClientSettings")]
        [AllowAnonymous]
        public IActionResult GetClientSettings()
        {
            var config = Plugin.Instance?.Configuration;
            CheckBrowserPlaybackHeaders(config);
            return Ok(new
            {
                useJellyfinLayout = config?.UseJellyfinLayout == true,
                showFederatedCloudBadges = config?.ShowFederatedCloudBadges == true,
                loadingOverlay = config?.LoadingOverlay != false,
                playbackServerLabel = config?.ShowPlaybackServerLabel != false
            });
        }

        /// <summary>
        /// Every web client loads <see cref="GetClientSettings"/> first: a good
        /// moment to (re)check, in the background, the web-server headers that
        /// decide whether a browser can play friends' video at all. Results are
        /// cached per friend, so this costs a few requests per friend per half hour.
        /// </summary>
        private void CheckBrowserPlaybackHeaders(PluginConfiguration? config)
        {
            var origin = Services.BrowserPlaybackHeaders.OwnOrigin();
            if (origin == null || config?.RemoteServers == null || !Services.FederationRemoteTranscodeFilter.IsBrowser(Request))
            {
                return;
            }

            foreach (var server in config.RemoteServers.Where(s => s is { Enabled: true, Kind: ServerKind.Jellyfin, StreamingMode: StreamingMode.Direct }))
            {
                _ = Services.BrowserPlaybackHeaders.CheckAsync(server, RemoteServerClientFactory.EffectiveUrl(server).TrimEnd('/'), origin, _logger);
            }
        }

        #endregion

        #region System Info

        [HttpGet("SystemInfo")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetSystemInfo()
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();

            return Ok(new
            {
                detectedUrl = config.ServerUrl,
                requestUrl = $"{Request.Scheme}://{Request.Host}",
                cachePath = !string.IsNullOrEmpty(config.CachePath)
                    ? config.CachePath
                    : Plugin.Instance?.GetDefaultCachePath(),
                // Never refreshed comes back as DateTime.MinValue, not null - see the
                // matching comment in GetStatus() above.
                lastRefresh = _federationManager.Cache.LastRefresh == DateTime.MinValue
                    ? (DateTime?)null
                    : _federationManager.Cache.LastRefresh,
                cacheEntries = _federationManager.Cache.Count,
                autoProvisionLibraries = config.AutoProvisionLibraries,
                enableDedup = config.EnableDedup,
                dedupProviderIds = config.DedupProviderIds,
                refreshIntervalHours = config.RefreshIntervalHours,
                // Assembly version (the csproj Version, same one shipped in
                // meta.json) for the config page's footer - the runtime source
                // of truth for "what am I actually running", rather than the
                // page guessing from a hardcoded string that would drift. The
                // plugin auto-updates through Jellyfin's own plugin catalog
                // whenever the manifest ships a newer version, so the footer
                // doubles as the "did my update land yet?" check.
                pluginVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString()
            });
        }

        /// <summary>
        /// Returns the plugin's own current assembly version, for the config
        /// page's footer ("plugin vX.Y.Z" line + releases link). Separate tiny
        /// endpoint rather than overloading <see cref="GetSystemInfo"/> with
        /// it: that shape is mirrored in tests and consumed piecemeal, and a
        /// version-only route can also be added to the config page's initial
        /// load without pulling the whole diagnostics payload.
        /// </summary>
        [HttpGet("PluginVersion")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetPluginVersion()
        {
            return Ok(new
            {
                version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown"
            });
        }

        #endregion

        #region Server Management

        /// <summary>
        /// Tests reachability and credential validity for a configured server.
        /// A Jellyfin friend goes through the full Peer/SystemInfo path below;
        /// a non-Jellyfin server (Plex) is routed through its
        /// <see cref="IExternalCatalogProvider"/> instead, since it has no
        /// Peer/* endpoints to ask - previously a Plex server here could only
        /// ever report "Failed to connect".
        /// </summary>
        [HttpPost("TestServer")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> TestServer([FromBody] RemoteServer server, CancellationToken cancellationToken)
        {
            if (server == null)
                return BadRequest(new { success = false, message = "Server is required" });
            var savedAccount = Plugin.Instance?.Configuration?.RemoteServers?.FirstOrDefault(s => s.Id == server.Id && FlexPrivacy.IsFlex(s));
            if (savedAccount != null)
            {
                // Flex addresses and account IDs never go to the dashboard. Probe the saved source only.
                var provider = _externalCatalogs.For(savedAccount);
                var connected = provider != null && await provider.TestConnectionAsync(savedAccount, cancellationToken).ConfigureAwait(false) != null;
                if (!connected) return Ok(new { success = false, message = "The Flex server is unavailable or the login expired." });
                return Ok(new { success = true, message = "Connection successful", serverInfo = new { name = savedAccount.Name, version = "Account", operatingSystem = "Jellyfin", serverId = savedAccount.Id } });
            }
            if (string.IsNullOrWhiteSpace(server.Url))
                return BadRequest(new { success = false, message = "Server URL is required" });

            // The config page never holds saved federation tokens; when testing
            // an existing server with a blank one, fall back to the stored one.
            var configured = Plugin.Instance?.Configuration?.RemoteServers?.FirstOrDefault(s => s.Id == server.Id);
            if (string.IsNullOrEmpty(server.ApiKey) && configured != null)
            {
                if (!string.Equals(server.Url, configured.Url, StringComparison.Ordinal))
                {
                    return BadRequest(new { success = false, message = "Use the saved address when testing with the saved token." });
                }

                server.ApiKey = configured.ApiKey;
            }

            if (string.IsNullOrWhiteSpace(server.ApiKey))
            {
                // Never something an admin types in - a federation token is only
                // ever minted automatically during the friend-request handshake.
                // Reaching this means the handshake for this entry never actually
                // completed (or its token was since revoked) - send/accept a
                // friend request rather than editing this field by hand. For a
                // non-Jellyfin server (Plex) the same field holds that server's
                // own token instead, which IS pasted by hand from the Plex card,
                // so it gets its own wording rather than friend-handshake advice.
                return BadRequest(new
                {
                    success = false,
                    message = configured?.Kind != ServerKind.Jellyfin
                        ? "No token on file for this server yet - paste one into the Plex servers card, or re-add the server there."
                        : "No federation token on file for this friend yet - send or accept a friend request first, it's minted automatically."
                });
            }

            if (!(configured?.Paired == true && string.Equals(server.Url, configured.Url, StringComparison.Ordinal) && Services.FederationHttp.IsPairUrl(server.Url))
                && !ConfigValidator.IsValidServerUrl(server.Url))
            {
                return BadRequest(new { success = false, message = "Server URL must be an absolute http(s) URL" });
            }

            // A non-Jellyfin server (Plex today) doesn't speak this plugin's own
            // Peer/* protocol at all, so the RemoteServerClient path below can
            // only ever fail against it - route through the same external-
            // catalog abstraction sync/streaming already use instead, so the
            // Test button (both the People row's and the Plex card's) gives a
            // real reachable/token-valid answer for a Plex server too.
            if (configured != null && configured.Kind != ServerKind.Jellyfin)
            {
                var externalProvider = _externalCatalogs.For(configured);
                if (externalProvider == null)
                {
                    return Ok(new { success = false, message = $"This server kind ({configured.Kind}) isn't supported." });
                }

                var friendlyName = await externalProvider.TestConnectionAsync(server, cancellationToken).ConfigureAwait(false);
                if (friendlyName == null)
                {
                    return Ok(new { success = false, message = $"Could not reach {server.Name}, or its token was rejected. Check the address is reachable from this server and the token is still valid." });
                }

                var companionVersion = configured.Kind == ServerKind.Plex
                    ? await _friends.TryGetPlexCompanionVersionAsync(configured, cancellationToken).ConfigureAwait(false)
                    : null;
                if (!string.IsNullOrEmpty(companionVersion))
                {
                    configured.FederationPluginVersion = companionVersion;
                    Plugin.Instance?.SaveConfiguration();
                }

                return Ok(new
                {
                    success = true,
                    message = "Connection successful",
                    serverInfo = new
                    {
                        name = friendlyName,
                        version = companionVersion ?? (configured.Kind == ServerKind.JellyfinAccount ? "Account" : "Companion"),
                        operatingSystem = configured.Kind == ServerKind.JellyfinAccount ? "Jellyfin" : "Plex Companion",
                        serverId = configured.Id,
                        suggestedUserId = (string?)null,
                        federationPluginVersion = companionVersion
                    }
                });
            }

            try
            {
                using var client = new RemoteServerClient(server, _logger);
                if (!await client.TestConnectionAsync(cancellationToken).ConfigureAwait(false))
                {
                    return Ok(new { success = false, message = "Failed to connect to server" });
                }

                var (systemInfo, systemInfoError) = await client.GetSystemInfoDetailedAsync(cancellationToken).ConfigureAwait(false);
                if (systemInfo == null)
                {
                    // A friend still on a pre-federation-token plugin version has
                    // no Peer/SystemInfo route at all - but Jellyfin's own routing
                    // returns 401 for that (not 404, which GetSystemInfoDetailedAsync's
                    // own reason-mapping assumed), so this looked identical to a
                    // genuinely invalid/revoked token, confirmed live against a
                    // real old-version friend. GetRemoteFederationPluginVersionAsync
                    // uses a route that has existed since well before the
                    // federation-token rewrite and works regardless of version or
                    // token state, so it can tell the two apart here - the one
                    // place a person setting up or diagnosing a connection
                    // actually needs that distinction, not just success/failure.
                    var remoteVersion = await client.GetRemoteFederationPluginVersionAsync(cancellationToken).ConfigureAwait(false);
                    string message;
                    if (!string.IsNullOrEmpty(remoteVersion)
                        && Version.TryParse(remoteVersion, out var parsedVersion)
                        && parsedVersion < MinimumFederationTokenVersion)
                    {
                        message = $"{server.Name} is running Federation v{remoteVersion}, which predates the federation-token security update in v{MinimumFederationTokenVersion} - both sides need to be on a compatible version to connect. Ask them to update the plugin.";
                    }
                    else
                    {
                        message = systemInfoError != null
                            ? $"Connected, but failed to get system info: {systemInfoError}"
                            : "Connected but failed to get system info";
                    }

                    return Ok(new { success = false, message });
                }

                string? userId = server.UserId;
                if (string.IsNullOrEmpty(userId))
                {
                    // Prefer an administrator: a non-admin account can be restricted to
                    // specific libraries or have playback disabled entirely, which lets
                    // items sync/browse fine but breaks playback later. Suggesting an
                    // admin by default avoids steering users into that trap.
                    var users = await client.GetUsersAsync(cancellationToken).ConfigureAwait(false);
                    userId = (users?.FirstOrDefault(u => u.IsAdministrator) ?? users?.FirstOrDefault())?.Id;
                }

                // Surfaced so a version mismatch between friends (e.g. one side
                // stuck on an old release with a since-fixed sync bug) is visible
                // right on the test-connection result, instead of only showing up
                // later as a confusing "sync isn't working" report.
                var federationPluginVersion = await client.GetRemoteFederationPluginVersionAsync(cancellationToken).ConfigureAwait(false);

                return Ok(new
                {
                    success = true,
                    message = "Connection successful",
                    serverInfo = new
                    {
                        name = systemInfo.ServerName,
                        version = systemInfo.Version,
                        operatingSystem = systemInfo.OperatingSystem,
                        serverId = systemInfo.Id,
                        suggestedUserId = userId,
                        federationPluginVersion
                    }
                });
            }
            catch (Exception ex)
            {
                return Ok(new { success = false, message = $"Error: {ex.Message}" });
            }
        }

        /// <summary>
        /// Fetches the live list of user accounts from a remote server, so the config
        /// page can offer a picker instead of the admin having to paste a raw user
        /// GUID from the remote's dashboard. Mirrors <see cref="TestServer"/>'s
        /// handling of an unsaved-but-filled-in server form (blank ApiKey + known Id
        /// falls back to the stored key) so it works both while adding a server and
        /// while editing one already saved.
        /// </summary>
        [HttpPost("GetRemoteUsers")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> GetRemoteUsers([FromBody] RemoteServer server, CancellationToken cancellationToken)
        {
            if (server == null || string.IsNullOrWhiteSpace(server.Url))
            {
                return BadRequest(new { success = false, message = "Server URL is required" });
            }

            if (string.IsNullOrEmpty(server.ApiKey) && !string.IsNullOrEmpty(server.Id))
            {
                var configured = Plugin.Instance?.Configuration?.RemoteServers?.FirstOrDefault(s => s.Id == server.Id);
                if (configured != null)
                {
                    server.ApiKey = configured.ApiKey;
                }
            }

            // Per-remote-user overrides are pushed to the friend's own server
            // through this plugin's Peer/* endpoints (see SetRemoteUserAccessRule)
            // - a non-Jellyfin server (Plex) has none, so asking it for a user
            // list can only ever produce a confusing "failed to connect" a
            // moment later. Say what's actually wrong instead.
            var kindOnFile = Plugin.Instance?.Configuration?.RemoteServers?.FirstOrDefault(s => s.Id == server.Id);
            if (kindOnFile != null && kindOnFile.Kind != ServerKind.Jellyfin)
            {
                return Ok(new { success = false, message = "Per-user permissions only apply to Jellyfin friends - a Plex server's own logins aren't visible through this plugin." });
            }

            if (string.IsNullOrWhiteSpace(server.ApiKey))
            {
                // Same reasoning as TestServer's Plex-aware wording above: for a
                // non-Jellyfin server the "token" is pasted by hand from that
                // server's own card, not minted by the friend handshake.
                var configuredKind = Plugin.Instance?.Configuration?.RemoteServers?.FirstOrDefault(s => s.Id == server.Id)?.Kind;
                return BadRequest(new
                {
                    success = false,
                    message = configuredKind != ServerKind.Jellyfin
                        ? "No token on file for this server yet - paste one into the Plex servers card, or re-add the server there."
                        : "No federation token on file for this friend yet - send or accept a friend request first, it's minted automatically."
                });
            }

            try
            {
                using var client = new RemoteServerClient(server, _logger);
                var users = await client.GetUsersAsync(cancellationToken).ConfigureAwait(false);
                if (users == null)
                {
                    return Ok(new { success = false, message = "Failed to fetch users from server" });
                }

                return Ok(new
                {
                    success = true,
                    users = users.Select(u => new { id = u.Id, name = u.Name, isAdministrator = u.IsAdministrator }).ToList()
                });
            }
            catch (Exception ex)
            {
                return Ok(new { success = false, message = $"Error: {ex.Message}" });
            }
        }

        /// <summary>
        /// Returns configured servers with API keys stripped (HasApiKey flags instead).
        /// </summary>
        [HttpGet("Servers")]
        [Authorize(Policy = "RequiresElevation")]
        public ActionResult<IEnumerable<object>> GetServers()
        {
            var servers = Plugin.Instance?.Configuration?.RemoteServers ?? new List<RemoteServer>();
            return Ok(servers.Select(x => SanitizeServerWithUsage(x, _limits)));
        }

        [HttpPost("Servers")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult AddServer([FromBody] RemoteServer server)
        {
            if (server == null)
            {
                return BadRequest(new { error = "Server configuration is required" });
            }

            if (!ConfigValidator.IsValidServerUrl(server.Url))
            {
                return BadRequest(new { error = "Server URL must be an absolute http(s) URL" });
            }

            var config = Plugin.Instance?.Configuration;
            if (config == null)
            {
                return BadRequest(new { error = "Plugin not initialized" });
            }

            if (server.Kind == ServerKind.JellyfinAccount)
                return BadRequest(new { error = "Add account servers through the sign-in form." });
            // Only the pairing service makes paired friends.
            CopyPairing(new RemoteServer(), server);
            server.Id = Guid.NewGuid().ToString();
            config.RemoteServers ??= new List<RemoteServer>();
            config.RemoteServers.Add(server);
            Plugin.Instance?.SaveConfiguration();
            _clientFactory.InvalidateAll();
            return Ok(new { success = true, server = SanitizeServerWithUsage(server, _limits) });
        }

        [HttpPut("Servers/{id}")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> UpdateServer(string id, [FromBody] RemoteServer server, CancellationToken cancellationToken)
        {
            var config = Plugin.Instance?.Configuration;
            var existing = config?.RemoteServers?.FirstOrDefault(s => s.Id == id);
            if (existing == null)
            {
                return NotFound(new { error = "Server not found" });
            }

            if (!Enum.IsDefined(server.StreamingMode) || !Enum.IsDefined(server.WanCapMode)
                || server.WanMaxBitrateMbps < 0 || server.WanMaxHeight < 0)
            {
                return BadRequest(new { error = "Invalid streaming mode or WAN cap settings" });
            }

            if (FlexPrivacy.IsFlex(existing))
            {
                if ((!string.IsNullOrEmpty(server.Url) && server.Url != existing.Url)
                    || (!string.IsNullOrEmpty(server.UserId) && server.UserId != existing.UserId) || !string.IsNullOrEmpty(server.ApiKey))
                    return BadRequest(new { error = "Remove and sign in again to change an account connection." });
                server.Url = existing.Url;
                server.UserId = existing.UserId;
                server.Priority = int.MaxValue;
            }

            if (!(existing.Paired && string.Equals(server.Url, existing.Url, StringComparison.Ordinal) && Services.FederationHttp.IsPairUrl(server.Url))
                && !ConfigValidator.IsValidServerUrl(server.Url))
            {
                return BadRequest(new { error = "Server URL must be an absolute http(s) URL" });
            }

            // A paired friend's address and token come from its link and its hello; a
            // new address would send the token somewhere else.
            if (existing.Paired && (!string.Equals(server.Url, existing.Url, StringComparison.Ordinal) || (!string.IsNullOrEmpty(server.ApiKey) && server.ApiKey != existing.ApiKey)))
            {
                return BadRequest(new { error = "A paired friend's address and token can't be changed; remove and pair again instead." });
            }

            if (existing.IsThroughLink && (!SameAddress(server.Url, existing.Url) || (!string.IsNullOrEmpty(server.ApiKey) && server.ApiKey != existing.ApiKey)))
            {
                return BadRequest(new { error = "This friend comes from your linked server; its address and key come from there." });
            }

            var plugin = Plugin.Instance!;
            bool enabledChanged;
            lock (plugin.SharingLock)
            {
                var index = config!.RemoteServers.IndexOf(existing);
                if (index < 0 || !ReferenceEquals(config, plugin.Configuration)) return Conflict();

                // A client holding an old row stays bound to the whole old endpoint.
                // Never publish the new URL with the previous key in between writes.
                var key = string.IsNullOrEmpty(server.ApiKey) ? existing.ApiKey : server.ApiKey;
                // Only the lending server may change a borrowed endpoint, including the path's case.
                var url = existing.IsThroughLink ? existing.Url : server.Url;
                if (existing.Linked && (existing.Url != url || existing.ApiKey != key)) return Conflict();
                var next = existing.Url == url && existing.ApiKey == key
                    ? existing : existing.WithEndpoint(url, key);
                next.Name = server.Name;
                next.UserId = server.UserId;
                // Autosaves can contain a stale Enabled checkbox. Only an explicit toggle applies.
                enabledChanged = bool.TryParse(Request.Query["setEnabled"], out var enabled) && existing.Enabled != enabled;
                if (enabledChanged) next.Enabled = enabled;
                next.StreamingMode = server.StreamingMode;
                next.Priority = server.Priority;
                next.RequireApiKeyForImages = server.RequireApiKeyForImages;
                next.WanCapMode = server.WanCapMode;
                next.WanMaxBitrateMbps = server.WanMaxBitrateMbps;
                next.WanMaxHeight = server.WanMaxHeight;
                if (next != existing) config.RemoteServers[index] = next;
                plugin.SaveConfiguration();
            }
            _clientFactory.Invalidate(existing.Id);

            // Toggling Enabled has to take effect now, not whenever the next
            // scheduled sync happens to run (up to RefreshIntervalHours later).
            // Switching a server off is meant to stop its titles playing, which
            // depends on reconciliation clearing the stream URL stamped on each of
            // its items; switching it back on has to restore those URLs. Leaving
            // that to the next cycle makes the switch look broken for an hour.
            // Same inline reconcile DeleteServer already does, for the same reason.
            if (enabledChanged)
            {
                foreach (var mapping in (config!.LibraryMappings ?? new List<LibraryMapping>()).Where(m => m.Enabled))
                {
                    try
                    {
                        await _persistence.ReconcileMappingAsync(mapping, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[Federation] Post-toggle reconciliation failed for {Name}; it will be retried on the next sync", mapping.LocalLibraryName);
                    }
                }
            }

            return Ok(new { success = true });
        }

        [HttpDelete("Servers/{id}")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> DeleteServer(string id, CancellationToken cancellationToken)
        {
            var config = Plugin.Instance?.Configuration;
            var server = config?.RemoteServers?.FirstOrDefault(s => s.Id == id);
            if (server == null)
            {
                return NotFound(new { error = "Server not found" });
            }

            if (server.IsThroughLink)
            {
                // It would come straight back with the linked server's next list.
                var via = config!.RemoteServers.FirstOrDefault(s => s.Id == server.ViaLinkedServerId);
                return Conflict(new { error = $"{server.Name} comes from your linked server {via?.Name ?? "(unknown)"}. Switch it off here, or remove it on that server." });
            }

            // Tell them first, while server.Url/ApiKey/IssuedApiKey are still
            // whatever was configured - best-effort and never blocks the local
            // removal below (see NotifyAndRevokeOnUnfriendAsync's own doc comment
            // for why this exists: previously unfriending was entirely one-sided,
            // and the other side kept pulling this server's content until an
            // admin noticed and separately removed it themselves).
            var binding = BorrowedViewer.Link(server);
            using var notice = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            notice.CancelAfter(TimeSpan.FromSeconds(3));
            await _friends.NotifyAndRevokeOnUnfriendAsync(server, notice.Token).ConfigureAwait(false);

            return await RemoveServerLocallyAsync(server, config!, cancellationToken, binding).ConfigureAwait(false);
        }

        /// <summary>
        /// Server-to-server: a friend telling us they removed this friendship on
        /// their side (see <see cref="FederationFriendService.NotifyAndRevokeOnUnfriendAsync"/>).
        /// Removes the matching local server entry the same way an admin-triggered
        /// <see cref="DeleteServer"/> does, so a one-sided unfriend on either side
        /// now actually disconnects both.
        /// </summary>
        [HttpPost("Friends/Unfriend")]
        [AllowAnonymous]
        public async Task<IActionResult> ReceiveUnfriend([FromBody] UnfriendPayload? payload, CancellationToken cancellationToken)
        {
            // Authenticated (and identified) purely by the federation token
            // itself, not by trusting payload.FromFederationId - a token only
            // ever resolves to the RemoteServer entry it was actually issued to,
            // so there is no way to unfriend anyone but the caller's own
            // relationship with this server.
            var server = FederationTokenAuth.ResolveCaller(Request);
            if (server == null)
            {
                return Unauthorized();
            }

            var config = Plugin.Instance!.Configuration;
            return await RemoveServerLocallyAsync(server, config, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Shared local-cleanup body for both an admin-triggered
        /// <see cref="DeleteServer"/> and a friend-triggered
        /// <see cref="ReceiveUnfriend"/>: drops this server from config, prunes its
        /// library sources/cached entries and bandwidth-monitor state, and
        /// reconciles every affected mapping immediately so its federated items
        /// don't sit around pointing at a server no longer in config until
        /// whatever sync happens to run next.
        /// </summary>
        internal async Task<IActionResult> RemoveServerLocallyAsync(RemoteServer server, PluginConfiguration config,
            CancellationToken cancellationToken, string? expectedBinding = null)
        {
            var id = server.Id;
            var plugin = Plugin.Instance!;
            HashSet<string> affected;
            lock (plugin.SharingLock)
            {
                // Keep the roster, mapping references and reconnect invitations
                // in one save. A replacement connection must survive an old reply.
                if (!ReferenceEquals(config, plugin.Configuration) || !config.RemoteServers.Contains(server)
                    || (expectedBinding != null && BorrowedViewer.Link(server) != expectedBinding))
                    return Conflict();

                config.RemoteServers = config.RemoteServers.Where(s => !ReferenceEquals(s, server)).ToList();
                affected = FederationSyncService.DetachMappings(config, id);
                foreach (var pool in config.Pools ?? [])
                    pool.Members.RemoveAll(m =>
                        (!string.IsNullOrEmpty(server.FederationId) && string.Equals(m.FederationId, server.FederationId, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrEmpty(server.Url) && string.Equals(m.Url, server.Url, StringComparison.OrdinalIgnoreCase)));
                plugin.SaveConfiguration();
            }

            RemoteServerClient.InvalidateServerCaches(id);
            _clientFactory.Invalidate(id);
            _bandwidthMonitor.RemoveServer(id);
            var services = HttpContext?.RequestServices;
            var lifetime = services?.GetService(typeof(Microsoft.Extensions.Hosting.IHostApplicationLifetime))
                as Microsoft.Extensions.Hosting.IHostApplicationLifetime;
            var stopping = lifetime?.ApplicationStopping ?? CancellationToken.None;
            var cleanup = _syncService.FinishRemovalAsync(id, affected, stopping);
            if (services?.GetService(typeof(LinkedServerService)) is LinkedServerService links)
            {
                try { await links.OnServerRemovedAsync(server, stopping).ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogWarning(ex, "[Federation] Could not update linked servers after removing {Name}", server.Name); }
            }

            // The relationship has already been revoked. A long scan should
            // not leave a destructive button looking idle for the whole scan.
            var complete = await Task.WhenAny(cleanup, Task.Delay(350, cancellationToken)).ConfigureAwait(false) == cleanup;
            var retry = complete && !await cleanup.ConfigureAwait(false);
            return Ok(new { success = true, cleanupPending = !complete, refreshNeeded = retry });
        }

        #endregion

        #region Friends

        /// <summary>
        /// Admin-triggered: send a friend request to a server running Federation.
        /// </summary>
        [HttpPost("Friends/Send")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> SendFriendRequest([FromBody] SendFriendRequestBody body, CancellationToken cancellationToken)
        {
            var (success, message) = await _friends.SendFriendRequestAsync(body?.Url ?? string.Empty, cancellationToken, sharing: SharingFrom(body?.ShareAll, body?.FolderIds)).ConfigureAwait(false);
            return Ok(new { success, message });
        }

        /// <summary>
        /// The sharing chosen in a friend request or accept dialog, limited to this
        /// server's own libraries. Null when the caller chose nothing (older
        /// pages and scripts), which keeps the old default.
        /// </summary>
        private FriendSharing? SharingFrom(bool? shareAll, List<string>? folderIds)
        {
            if (shareAll == null && folderIds == null)
            {
                return null;
            }

            var own = _libraryManager.GetVirtualFolders()
                .Where(f => !LibraryProvisioningService.IsEntirelyFederatedFolder(f, LibraryProvisioningService.GetFederationRoot()))
                .Select(f => f.ItemId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return new FriendSharing(
                shareAll == true,
                (folderIds ?? new List<string>()).Where(id => !string.IsNullOrWhiteSpace(id) && own.Contains(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        }

        /// <summary>
        /// Admin-triggered: list this server's pending incoming and outgoing friend requests.
        /// </summary>
        [HttpGet("Friends")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetFriendRequests()
        {
            var plugin = Plugin.Instance!;
            lock (plugin.SharingLock)
            {
                var config = plugin.Configuration;
                return Ok(new
                {
                    connectedIds = config.RemoteServers.Select(s => s.Id).ToArray(),
                    incoming = config.IncomingFriendRequests.Select(r => new { r.Id, r.RemoteServerUrl, r.RemoteServerName, r.CreatedUtc, r.Verified, Reconnect = !string.IsNullOrEmpty(r.ReplacesServerId), r.IdentityChanged }).ToArray(),
                    outgoing = config.OutgoingFriendRequests.Select(r => new { r.Id, r.RemoteServerUrl, r.RemoteServerName, r.CreatedUtc, Reconnect = !string.IsNullOrEmpty(r.ReplacesServerId) }).ToArray()
                });
            }
        }

        /// <summary>
        /// Admin-triggered: accept an incoming friend request.
        /// </summary>
        [HttpPost("Friends/{id}/Accept")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> AcceptFriendRequest(
            string id,
            CancellationToken cancellationToken,
            [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] AcceptFriendBody? body = null)
        {
            var (success, message) = await _friends.AcceptFriendRequestAsync(id, cancellationToken, SharingFrom(body?.ShareAll, body?.FolderIds)).ConfigureAwait(false);
            return Ok(new { success, message });
        }

        /// <summary>
        /// Admin-triggered: reject an incoming friend request.
        /// </summary>
        [HttpPost("Friends/{id}/Reject")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> RejectFriendRequest(string id, CancellationToken cancellationToken)
        {
            var (success, message) = await _friends.RejectFriendRequestAsync(id, cancellationToken).ConfigureAwait(false);
            return Ok(new { success, message });
        }

        /// <summary>
        /// Admin-triggered: cancel a friend request this server sent before the other
        /// side responded.
        /// </summary>
        [HttpDelete("Friends/Outgoing/{id}")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> CancelFriendRequest(string id, CancellationToken cancellationToken)
        {
            var (success, message) = await _friends.CancelOutgoingFriendRequestAsync(id, cancellationToken).ConfigureAwait(false);
            return Ok(new { success, message });
        }

        /// <summary>Withdraw only the handshake authenticated by its pending credential.</summary>
        [HttpPost("Friends/Withdraw")]
        [AllowAnonymous]
        public IActionResult WithdrawInvitation([FromBody] FriendRejectPayload? payload)
            => _friends.WithdrawIncoming(payload?.RequestId, Request.Headers[FederationTokenAuth.Header].ToString())
                ? Ok() : BadRequest();

        /// <summary>
        /// Server-to-server, anonymous: receives a friend request from another
        /// Federation install. Anonymous is required - the sender has no API key for
        /// us yet, since issuing one is the point of accepting.
        /// </summary>
        [HttpPost("Friends/Request")]
        [AllowAnonymous]
        public async Task<IActionResult> ReceiveFriendRequest([FromBody] FriendRequestPayload payload, CancellationToken cancellationToken)
        {
            var result = await _friends.ReceiveFriendRequestAsync(payload, cancellationToken, HttpContext.Connection.RemoteIpAddress?.ToString()).ConfigureAwait(false);
            return result.Success ? Ok(result) : BadRequest(result);
        }

        /// <summary>
        /// Server-to-server: a friend asking (using the federation token we gave
        /// them) who our other friends are, for friends-of-friends discovery.
        /// Gated on AllowFriendsOfFriends and a valid federation token - see
        /// <see cref="FederationTokenAuth"/>.
        /// </summary>
        [HttpGet("Friends/List")]
        [AllowAnonymous]
        public IActionResult GetFriendsList()
        {
            Response.Headers.CacheControl = "private, no-store";
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            if (!FriendPrivacyPolicy.Introductions(caller, config))
            {
                return Ok(new { allowsIntroductions = false, friends = Array.Empty<object>() });
            }

            var friends = (config.RemoteServers ?? new List<RemoteServer>())
                .Where(s => FriendPrivacyPolicy.MayIntroduce(caller, s))
                .Select(s => new { name = s.Name, url = s.Url }).ToArray();
            return Ok(new { allowsIntroductions = true, friends });
        }

        /// <summary>
        /// Server-to-server, anonymous: lets a server we sent a request to confirm
        /// that request genuinely originated from us, by checking it exists in our
        /// own outgoing list. Reveals only existence, keyed by an unguessable
        /// request id known solely to the two servers involved.
        /// </summary>
        [HttpGet("Friends/Outgoing/{id}")]
        [AllowAnonymous]
        public IActionResult VerifyOutgoingRequest(string id)
        {
            return _friends.HasOutgoingRequest(id) ? Ok() : NotFound();
        }

        /// <summary>
        /// Server-to-server: the other server has accepted our earlier friend
        /// request and is handing us a token to use pulling from them. The pending
        /// request credential authenticates the callback. Returns 400 when
        /// <see cref="FederationFriendService.HandleAcceptCallback"/> rejects it;
        /// the accepting side's own
        /// <see cref="FederationFriendService.AcceptFriendRequestAsync"/> already
        /// surfaces a clear error to its admin on anything but a 2xx response.
        /// </summary>
        /// <summary>
        /// Admin-triggered: ask an existing friend to renew this friendship's keys
        /// (see <see cref="FederationFriendService.ReconnectFriendAsync"/>).
        /// </summary>
        [HttpPost("Friends/{id}/Reconnect")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> ReconnectFriend(string id, CancellationToken cancellationToken)
        {
            var (success, message) = await _friends.ReconnectFriendAsync(id, cancellationToken).ConfigureAwait(false);
            return Ok(new { success, message });
        }

        [HttpPost("Friends/Accept")]
        [AllowAnonymous]
        public IActionResult ReceiveFriendAccept([FromBody] FriendRequestPayload payload)
        {
            return _friends.HandleAcceptCallback(payload, Request.Headers[FederationTokenAuth.Header].ToString()) ? Ok() : BadRequest();
        }

        /// <summary>
        /// Server-to-server: the requested server declined using the credential
        /// issued specifically for this pending handshake.
        /// </summary>
        [HttpPost("Friends/Reject")]
        [AllowAnonymous]
        public IActionResult ReceiveFriendReject([FromBody] FriendRejectPayload payload)
        {
            return _friends.HandleRejectCallbackAsync(payload?.RequestId ?? string.Empty, Request.Headers[FederationTokenAuth.Header].ToString())
                ? Ok()
                : BadRequest();
        }

        /// <summary>
        /// Admin-triggered: sets which of this server's own libraries a specific
        /// friend can see. Purely local state - <see cref="FederationPeerAccessService"/>
        /// enforces it server-side on every <c>Peer/*</c> request, so there is
        /// nothing to notify the friend of - see
        /// <see cref="FederationFriendService.UpdateFriendSharingAsync"/>.
        /// </summary>
        [HttpPost("Friends/{id}/Sharing")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult UpdateFriendSharing(string id, [FromBody] UpdateSharingBody? body)
        {
            if (body?.ShareAll == null)
            {
                return BadRequest(new { success = false, message = "ShareAll is required." });
            }

            var server = Plugin.Instance?.Configuration?.RemoteServers?.FirstOrDefault(s => s.Id == id);
            if (server == null)
            {
                return NotFound(new { success = false, message = "Friend not found." });
            }

            // Partial legacy grants may set the library scope but not overwrite
            // exclusions. Older Manage autosaves always echoed both lists.
            if (body.ExcludedItemIds != null && body.SharingRevision == null)
                return Conflict(new { success = false, message = "Reload before editing sharing." });
            (bool success, string message, Guid sharingRevision) result;
            try
            {
                result = _friends.ApplyFriendSharing(id, body.ShareAll.Value, body.FolderIds, body.ExcludedItemIds, body.SharingRevision);
            }
            catch (Exception) { return StatusCode(503); }
            if (!result.success) return Conflict(new { result.success, result.message });
            NotifyFriendOfSharingChange(id);
            return Ok(new { result.success, result.message, sharingRevision = result.sharingRevision.ToString("D") });
        }

        /// <summary>
        /// Admin: whether this friend may convert our titles on this server for its
        /// viewers (owner side of the remote-transcode handoff).
        /// </summary>
        [HttpPost("Friends/{id}/RemoteTranscode")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult SetFriendRemoteTranscode(string id, [FromBody] RemoteTranscodeFriendBody? body)
        {
            lock (Plugin.Instance!.SharingLock)
            {
                var server = Plugin.Instance?.Configuration?.RemoteServers?.FirstOrDefault(s => s.Id == id);
                if (server == null || body == null)
                {
                    return Ok(new { success = false, message = "Friend not found." });
                }

                server.AllowRemoteTranscode = body.Allow;
                Plugin.Instance!.SaveConfiguration();
                return Ok(new { success = true, message = body.Allow ? "They can play your titles converted here." : "They convert your titles on their own server." });
            }
        }

        /// <summary>
        /// Admin: this friend's monthly data cap and limit on streams at once
        /// (owner side; 0 = no limit). Enforced in <see cref="FriendDataLimits"/>.
        /// </summary>
        [HttpPost("Friends/{id}/Limits")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult SetFriendLimits(string id, [FromBody] FriendLimitsBody? body)
        {
            lock (Plugin.Instance!.SharingLock)
            {
                var server = Plugin.Instance?.Configuration?.RemoteServers?.FirstOrDefault(s => s.Id == id);
                if (server == null)
                {
                    return NotFound(new { success = false, message = "Friend not found." });
                }

                if (body == null || body.MaxConcurrentStreams is < 0 or > 100 || body.MonthlyDataCapGb is < 0 or > 1_000_000)
                {
                    return BadRequest(new { success = false, message = "Use 0 (no limit) to 100 streams and 0 (no limit) to 1,000,000 GB." });
                }

                if (body.MaxConcurrentStreams.HasValue)
                {
                    server.MaxConcurrentStreams = body.MaxConcurrentStreams.Value;
                }

                if (body.MonthlyDataCapGb.HasValue)
                {
                    server.MonthlyDataCapGb = body.MonthlyDataCapGb.Value;
                }
                Plugin.Instance!.SaveConfiguration();
                return Ok(new { success = true, message = "Limits saved." });
            }
        }

        /// <summary>Admin: the remote-transcode handoff settings, both directions.</summary>
        [HttpGet("Settings/RemoteTranscode")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetRemoteTranscodeSettings()
        {
            var config = Plugin.Instance!.Configuration;
            return Ok(new
            {
                config.EnableRemoteTranscodeForFriends,
                config.LocalTranscodeRestriction,
                config.AllowSoundOnlyConversion,
                config.AllowPlayWithoutBurnedSubtitle,
                ConversionBlockedByHardware = TranscodePolicy.BlockedByHardware(config),
                config.MaxRemoteTranscodesPerFriend,
                config.UseFriendsTranscoders,
                config.ShareConversionLogsWithFriends,
                Friends = (config.RemoteServers ?? new List<RemoteServer>())
                    .Where(s => s.Kind == ServerKind.Jellyfin)
                    .Select(s => new
                    {
                        s.Id,
                        s.Name,
                        s.AllowRemoteTranscode,
                        TheyConvertForUs = PeerTranscodeCapability.IsAvailable(s.Id),
                        ActiveHere = string.IsNullOrEmpty(s.FederationId) ? 0 : _remoteTranscodeSessions.ActiveCount(s.FederationId)
                    })
            });
        }

        /// <summary>Admin: saves the remote-transcode handoff settings.</summary>
        [HttpPost("Settings/RemoteTranscode")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult SetRemoteTranscodeSettings([FromBody] RemoteTranscodeSettingsBody? body)
        {
            if (body == null)
            {
                return BadRequest();
            }

            var config = Plugin.Instance!.Configuration;
            if (body.EnableRemoteTranscodeForFriends.HasValue)
            {
                config.EnableRemoteTranscodeForFriends = body.EnableRemoteTranscodeForFriends.Value;
            }

            if (body.MaxRemoteTranscodesPerFriend.HasValue)
            {
                config.MaxRemoteTranscodesPerFriend = Math.Clamp(body.MaxRemoteTranscodesPerFriend.Value, 0, 100);
            }

            if (body.LocalTranscodeRestriction.HasValue)
            {
                if (!Enum.IsDefined(body.LocalTranscodeRestriction.Value))
                {
                    return BadRequest(new { success = false, message = "Unknown conversion restriction." });
                }

                config.LocalTranscodeRestriction = body.LocalTranscodeRestriction.Value;
            }

            if (body.AllowSoundOnlyConversion.HasValue)
            {
                config.AllowSoundOnlyConversion = body.AllowSoundOnlyConversion.Value;
            }

            if (body.AllowPlayWithoutBurnedSubtitle.HasValue)
            {
                config.AllowPlayWithoutBurnedSubtitle = body.AllowPlayWithoutBurnedSubtitle.Value;
            }

            if (body.UseFriendsTranscoders.HasValue)
            {
                config.UseFriendsTranscoders = body.UseFriendsTranscoders.Value;
            }

            if (body.ShareConversionLogsWithFriends.HasValue)
            {
                config.ShareConversionLogsWithFriends = body.ShareConversionLogsWithFriends.Value;
            }

            Plugin.Instance.SaveConfiguration();
            return Ok(new { success = true, message = "Saved." });
        }

        /// <summary>
        /// The signed-in viewer's "Favorites on (friend)" sections for the Favorites
        /// tab: per friend, this server's ids for the titles that friend's users
        /// favorited, limited to what this viewer can see here.
        /// </summary>
        [HttpGet("FriendFavorites")]
        [Authorize]
        public async Task<IActionResult> GetFriendFavorites(CancellationToken cancellationToken)
        {
            var user = await ResolveActingUserAsync().ConfigureAwait(false);
            if (user == null)
            {
                return Unauthorized();
            }

            var enabled = Plugin.Instance?.Configuration?.ShowFriendsFavorites != false && _friendFavorites != null;
            var sections = enabled
                ? await _friendFavorites!.GetSectionsAsync(user, cancellationToken).ConfigureAwait(false)
                : Array.Empty<FriendFavoritesSection>();
            Response.Headers.CacheControl = "private, no-store";
            return Ok(new
            {
                enabled,
                sections = sections.Select(section => new
                {
                    serverId = section.ServerId,
                    name = section.ServerName,
                    itemIds = section.ItemIds.Select(id => id.ToString("N"))
                })
            });
        }

        /// <summary>
        /// The signed-in viewer starts a SyncPlay group shared with friends ("New group
        /// with friends" in the group menu). Their app is told it joined the group the
        /// same way as for a normal new group.
        /// </summary>
        [HttpPost("Party")]
        [Authorize]
        public async Task<IActionResult> CreateParty([FromBody] PartyCreateBody? body)
        {
            var info = await _authorizationContext.GetAuthorizationInfo(HttpContext).ConfigureAwait(false);
            var user = await ResolveActingUserAsync().ConfigureAwait(false);
            if (user == null || info == null)
            {
                return Unauthorized();
            }

            if (_parties == null)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { success = false, message = "Watch parties are unavailable." });
            }

            var result = await _parties.CreateAsync(user, info, RemoteIp(), body?.Name).ConfigureAwait(false);
            return PartyAnswer(result);
        }

        /// <summary>The signed-in viewer shares the group they're in with friends ("Invite friends").</summary>
        [HttpPost("Party/Share")]
        [Authorize]
        public async Task<IActionResult> ShareParty([FromBody] PartyShareBody? body)
        {
            var user = await ResolveActingUserAsync().ConfigureAwait(false);
            if (user == null)
            {
                return Unauthorized();
            }

            if (_parties == null || body == null || body.GroupId == Guid.Empty)
            {
                return BadRequest(new { success = false, message = "No group given." });
            }

            return PartyAnswer(await _parties.ShareAsync(user, body.GroupId).ConfigureAwait(false));
        }

        /// <summary>Whether a group is shared with friends, for the group menu.</summary>
        [HttpGet("Party/Status/{groupId}")]
        [Authorize]
        public async Task<IActionResult> GetPartyStatus(Guid groupId)
        {
            if (_parties == null)
            {
                return Ok(new { shared = false, hostedHere = false, friends = Array.Empty<string>(), canHost = false });
            }

            var user = await ResolveActingUserAsync().ConfigureAwait(false);
            var (shared, hostedHere, friends) = await _parties.StatusAsync(groupId).ConfigureAwait(false);
            var canHost = Plugin.Instance?.Configuration?.HostWatchPartiesWithFriends != false
                && user?.SyncPlayAccess == Jellyfin.Database.Implementations.Enums.SyncPlayUserAccessType.CreateAndJoinGroups;
            return Ok(new { shared, hostedHere, friends, canHost });
        }

        /// <summary>Admin: the watch-party settings, both directions.</summary>
        [HttpGet("Settings/WatchParties")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetWatchPartySettings()
        {
            var config = Plugin.Instance!.Configuration;
            return Ok(new { config.HostWatchPartiesWithFriends, config.JoinFriendsWatchParties });
        }

        /// <summary>Admin: saves the watch-party settings.</summary>
        [HttpPost("Settings/WatchParties")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult SetWatchPartySettings([FromBody] WatchPartySettingsBody? body)
        {
            if (body == null)
            {
                return BadRequest();
            }

            var config = Plugin.Instance!.Configuration;
            if (body.HostWatchPartiesWithFriends.HasValue)
            {
                config.HostWatchPartiesWithFriends = body.HostWatchPartiesWithFriends.Value;
            }

            if (body.JoinFriendsWatchParties.HasValue)
            {
                config.JoinFriendsWatchParties = body.JoinFriendsWatchParties.Value;
            }

            Plugin.Instance.SaveConfiguration();
            return Ok(new { success = true, message = "Saved." });
        }

        /// <summary>Server-to-server: a friend says what one of its viewers is watching of ours.</summary>
        [HttpPost("Peer/Viewers")]
        [AllowAnonymous]
        public async Task<IActionResult> PeerViewers([FromBody] PeerViewerReport? body)
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            if (_remoteViewers == null || body == null)
            {
                return NotFound();
            }

            // A sibling's original is served through here, but the live card
            // belongs only to the server holding the file. Never fan it out.
            if (FederationLibraryManager.GetFederationKey(_libraryManager.GetItemById(body.ItemId)) != null)
            {
                return await RouteLinkedViewerAsync(caller, body, HttpContext.RequestAborted).ConfigureAwait(false);
            }

            return StatusCode(await _remoteViewers.ReceiveAsync(caller, body, RemoteIp()).ConfigureAwait(false));
        }

        /// <summary>Server-to-server: what this server converts video with, when the admin shares it.</summary>
        [HttpGet("Peer/Hardware")]
        [AllowAnonymous]
        public IActionResult PeerHardware()
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            if (_placement == null || Plugin.Instance?.Configuration?.ShareTranscodeHardware == false)
            {
                return NoContent();
            }

            return Ok(_placement.Local());
        }

        /// <summary>
        /// Player-facing, anonymous like the media it leads to: a playlist from a
        /// friend that is converting one of its titles for a viewer here, fetched
        /// and passed on with the friend's addresses put on the address this server
        /// uses for it (see <see cref="HandoffPlaylistLinks"/>). Only an enabled
        /// friend's own gateway playlist URL is fetched; the item-scoped token in
        /// that URL is what authorizes it, and the friend re-checks it.
        /// </summary>
        [HttpGet("HandoffPlaylist")]
        [AllowAnonymous]
        public async Task<IActionResult> GetHandoffPlaylist([FromQuery] string? u, CancellationToken cancellationToken)
        {
            var friend = HandoffPlaylistLinks.FindRelayTarget(u, Plugin.Instance?.Configuration?.RemoteServers ?? new List<RemoteServer>());
            if (friend == null)
            {
                return NotFound();
            }

            Response.Headers.CacheControl = "private, no-store";
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            if (_handoffs?.Activate(HandoffStandby.PlaySessionOf(u), friend.Id) == true)
            {
                // The player asked the standby friend for its playlist: it is
                // moving there, so that friend now gets this play's pause pings.
                _logger.LogInformation("[Federation] A player moved a running play to {Friend}, its standby server", friend.Name);
            }

            var relayPrefix = HandoffPlaylistLinks.RelayPrefix(Request.PathBase.Value);
            var issuer = PeerPlaybackGrants.Issuer.Capture(friend);
            IActionResult Deliver(string text)
            {
                if (!issuer.Current()) return NotFound();
                var rewritten = HandoffPlaylistLinks.Rewrite(text, issuer.PeerBase, relayPrefix);
                return File(HlsPlaylistTransfer.Encode(HttpContext, rewritten), "application/vnd.apple.mpegurl");
            }

            try
            {
                if (await HandoffPlaylistLinks.TakeOrWaitAsync(u!, cancellationToken).ConfigureAwait(false) is { } ready)
                    return Deliver(ready.Text);
                if (!issuer.Current()) return NotFound();

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                using var request = HlsPlaylistTransfer.Request(u!);
                using var response = await HandoffPlaylistLinks.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return StatusCode((int)response.StatusCode);
                }

                return Deliver(await HlsPlaylistTransfer.ReadAsync(response, timeout.Token).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // The URL carries a token: log the friend, never the URL.
                _logger.LogInformation("[Federation] Could not fetch a handoff playlist from {Friend}: {Error}", friend.Name, ex.GetType().Name);
                return StatusCode(StatusCodes.Status502BadGateway);
            }
        }

        /// <summary>
        /// For the player's Playback Info panel: how a friend's title reaches
        /// this viewer (which friend, the route, who converts and why, the link
        /// and both servers' hardware). <c>federated = false</c> for this
        /// server's own titles. Without an item id it describes what the
        /// calling device is playing now (players don't expose their play
        /// session id, so this is how the panel asks).
        /// </summary>
        [HttpGet("Playback/Connection")]
        [Authorize]
        public async Task<IActionResult> GetPlaybackConnection(
            [FromQuery] Guid itemId,
            [FromQuery] string? mediaSourceId,
            [FromQuery] string? playSessionId,
            [FromQuery] string? playMethod)
        {
            var user = await ResolveActingUserAsync().ConfigureAwait(false);
            if (user == null)
            {
                return Unauthorized();
            }

            MediaBrowser.Controller.Session.SessionInfo? activeSession = null;
            if (itemId == Guid.Empty && _sessionManager != null)
            {
                var info = await _authorizationContext.GetAuthorizationInfo(HttpContext).ConfigureAwait(false);
                activeSession = _sessionManager.Sessions.FirstOrDefault(s =>
                    s.UserId == user.Id
                    && s.NowPlayingItem != null
                    && string.Equals(s.DeviceId, info?.DeviceId, StringComparison.Ordinal));
                if (activeSession == null)
                {
                    return Ok(new { federated = false });
                }

                itemId = activeSession.NowPlayingItem!.Id;
                mediaSourceId ??= activeSession.PlayState?.MediaSourceId;
                playMethod ??= activeSession.PlayState?.PlayMethod?.ToString();
                playSessionId ??= _viewerReporter?.PlaySessionFor(activeSession.Id);
            }

            var item = itemId == Guid.Empty ? null : _libraryManager.GetItemById(itemId);
            if (item == null || !item.IsVisibleStandalone(user))
            {
                return NotFound();
            }

            var key = FederationLibraryManager.GetFederationKey(item);
            var entry = key == null ? null : _cache.GetEntryByKey(key);
            var connectionDeviceId = activeSession?.DeviceId ?? (await _authorizationContext.GetAuthorizationInfo(HttpContext).ConfigureAwait(false))?.DeviceId;
            var source = entry == null ? null : FederationViewerReporter.PlayedSource(
                entry,
                item.Id,
                mediaSourceId,
                FederationViewerReporter.BoundSource(entry, item.Id, user.Id, connectionDeviceId) ?? _federationManager.GetPlaybackSource(entry));
            if (entry != null && source != null
                && _handoffs?.HandedOffTo(playSessionId) is { } convertingServer
                && !string.Equals(source.ServerId, convertingServer, StringComparison.OrdinalIgnoreCase))
            {
                // The play started on, or moved to, another friend than the copy
                // the request names: report the server actually converting it.
                source = entry.GetSourcesSnapshot().FirstOrDefault(s => string.Equals(s.ServerId, convertingServer, StringComparison.OrdinalIgnoreCase)) ?? source;
            }

            var server = source == null ? null : _federationManager.GetServer(source.ServerId);
            if (entry == null || source == null || server == null)
            {
                return Ok(new { federated = false });
            }

            var method = Enum.TryParse<MediaBrowser.Model.Session.PlayMethod>(playMethod, true, out var parsedMethod)
                ? parsedMethod
                : (MediaBrowser.Model.Session.PlayMethod?)null;
            var handedOff = _handoffs?.HandedOffTo(playSessionId) != null;
            var route = FederatedRoute.Classify(server, method, handedOff, FederationPlaybackRoutes.Get(playSessionId));
            var copyPlay = route == FederatedRoute.FriendConverts && FederationPlaybackRoutes.IsCopyPlay(playSessionId);
            var viaHomeLink = route == FederatedRoute.FriendConverts && FederationPlaybackRoutes.UsesHomeLink(playSessionId);
            var routeText = route switch
            {
                FederatedRoute.FriendConverts when viaHomeLink => server.Name + (copyPlay ? " repackages" : " converts")
                    + " the stream. This server delivers it over the home network.",
                FederatedRoute.FriendConverts when copyPlay => server.Name + " sends its file as it is, repackaged for streaming, straight to this player",
                FederatedRoute.Direct => "Straight from " + server.Name + " to this player",
                FederatedRoute.Relay => "From " + server.Name + ", passed through this server unchanged",
                FederatedRoute.FriendConverts => server.Name + " converts it and sends it straight to this player",
                FederatedRoute.ConvertedHere => "This server reads the original from " + server.Name + " and converts it",
                _ => "Transport route not confirmed yet"
            };

            TranscodeHardwareInfo? friendHardware = null;
            if (_placement != null && server.Kind == ServerKind.Jellyfin)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                try
                {
                    friendHardware = await _placement.Friends.GetFreshAsync(server, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }

            var others = entry.GetSourcesSnapshot()
                .Where(s => !string.Equals(s.ServerId, source.ServerId, StringComparison.OrdinalIgnoreCase))
                .Select(s => _federationManager.GetServer(s.ServerId)?.Name)
                .Where(n => !string.IsNullOrEmpty(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var originalVideo = source.MediaStreams?.FirstOrDefault(s => s.Type == MediaBrowser.Model.Entities.MediaStreamType.Video);
            var originalAudio = source.MediaStreams?.FirstOrDefault(s => s.Type == MediaBrowser.Model.Entities.MediaStreamType.Audio && s.IsDefault == true)
                ?? source.MediaStreams?.FirstOrDefault(s => s.Type == MediaBrowser.Model.Entities.MediaStreamType.Audio);
            var transcoding = activeSession?.TranscodingInfo;
            var measurementDeviceId = activeSession?.DeviceId ?? (await _authorizationContext.GetAuthorizationInfo(HttpContext).ConfigureAwait(false))?.DeviceId;
            var metricRoute = route == FederatedRoute.ConvertedHere ? FederatedRoute.Relay : route;
            var routeMeasurement = _routeMetrics?.Snapshot(user.Id, measurementDeviceId, server.Id, metricRoute);
            var conversion = route switch
            {
                FederatedRoute.FriendConverts when copyPlay => "None (picture and sound are the original)",
                FederatedRoute.FriendConverts => server.Name,
                FederatedRoute.ConvertedHere => "This server",
                _ when method == MediaBrowser.Model.Session.PlayMethod.DirectPlay => "None",
                _ => "Unknown"
            };
            return Ok(new
            {
                federated = true,
                itemId = item.Id.ToString("N"),
                serverId = server.Id,
                remoteItemId = source.RemoteItemId.ToString("N"),
                playSessionId,
                friend = server.Name,
                route,
                routeText,
                viaHomeLink,
                copyPlay,
                playMethod = method?.ToString() ?? "Unknown",
                conversion,
                originalContainer = source.Container,
                originalBitrate = source.Bitrate,
                originalVideoCodec = originalVideo?.Codec,
                originalAudioCodec = originalAudio?.Codec,
                deliveredContainer = transcoding?.Container,
                deliveredBitrate = transcoding?.Bitrate,
                deliveredVideoCodec = transcoding?.VideoCodec,
                deliveredAudioCodec = transcoding?.AudioCodec,
                videoCopied = transcoding?.IsVideoDirect,
                audioCopied = transcoding?.IsAudioDirect,
                transcodeReasons = transcoding == null ? null : transcoding.TranscodeReasons.ToString(),
                streaming = server.StreamingMode.ToString(),
                placement = !copyPlay && route is FederatedRoute.FriendConverts or FederatedRoute.ConvertedHere
                    ? _placement?.Last(server.Id, item.Id)?.Reason
                    : null,
                latencyMs = _ranking?.LatencyMs(server.Id) is double ms ? Math.Round(ms) : (double?)null,
                linkMbps = _bandwidthMonitor.GetMeasuredLinkMbps(server.Id),
                routeMbps = routeMeasurement?.MeasuredMbps,
                routeMeasurementAgeSeconds = routeMeasurement?.MeasurementAgeSeconds,
                routeBufferedSeconds = routeMeasurement?.BufferedSeconds,
                routeDroppedFrames = routeMeasurement?.DroppedFrames,
                routeTotalFrames = routeMeasurement?.TotalFrames,
                capMbps = _federationManager.GetEffectiveWanCapMbps(server),
                speedNote = _bandwidthMonitor.GetWanNote(server),
                directLink = DirectLinkNote(server.Id),
                friendHardware = friendHardware?.Describe(),
                thisServerHardware = route == FederatedRoute.ConvertedHere ? _placement?.Local().Describe() : null,
                alsoOn = others,
                selection = Services.SourceCandidateFactory.ExplainPlayed(
                    entry,
                    source,
                    id => _federationManager.GetServer(id),
                    id => FederationItemPersistenceService.AvailabilityOverride?.IsOffline(id) == true,
                    _bandwidthMonitor,
                    Plugin.Instance?.Configuration,
                    Services.SourceCandidateFactory.Device(activeSession?.Client, activeSession?.DeviceName, FederationRemoteTranscodeFilter.IsBrowser(Request)))
            });
        }

        /// <summary>Receives numeric, URL-free measurements of the route this device is actually using.</summary>
        [HttpPost("Playback/Metrics")]
        [Authorize]
        [RequestSizeLimit(4096)]
        public async Task<IActionResult> RecordPlaybackMetrics([FromBody] PlaybackMetricsBody? body)
        {
            if (body == null || _routeMetrics == null || body.ItemId == Guid.Empty || string.IsNullOrWhiteSpace(body.ServerId))
            {
                return BadRequest();
            }

            var route = body.Route?.Trim().ToLowerInvariant();
            if (route is not (FederatedRoute.Direct or FederatedRoute.Relay or FederatedRoute.FriendConverts or "direct-link"))
            {
                return BadRequest();
            }

            var user = await ResolveActingUserAsync().ConfigureAwait(false);
            if (user == null)
            {
                return Unauthorized();
            }

            var server = _federationManager.GetServer(body.ServerId);
            var item = _libraryManager.GetItemById(body.ItemId);
            var key = FederationLibraryManager.GetFederationKey(item);
            var entry = key == null ? null : _cache.GetEntryByKey(key);
            var source = entry?.GetSourcesSnapshot().FirstOrDefault(s => string.Equals(s.ServerId, body.ServerId, StringComparison.OrdinalIgnoreCase));
            if (server is not { Enabled: true } || item == null || entry == null || source == null || !item.IsVisibleStandalone(user)
                || _playbackAccess?.IsAllowed(server, user.Id, entry.MappingName, source.RemoteItemId) == false)
            {
                return NotFound();
            }

            var info = await _authorizationContext.GetAuthorizationInfo(HttpContext).ConfigureAwait(false);
            var deviceId = info?.DeviceId ?? string.Empty;
            if (!_routeMetrics.AcceptTelemetry(user.Id, deviceId, server.Id, route))
            {
                return StatusCode(StatusCodes.Status429TooManyRequests);
            }

            if (body.Bytes.HasValue && body.DurationMs.HasValue)
            {
                _routeMetrics.ObserveTransfer(user.Id, deviceId, server.Id, route, body.Bytes.Value, body.DurationMs.Value);
            }

            _routeMetrics.ObserveHealth(user.Id, deviceId, server.Id, route, body.Stalled, body.BufferedSeconds, body.DroppedFrames, body.TotalFrames);
            return NoContent();
        }

        // For Playback Info: whether this friend's video can come over the direct link.
        private static string? DirectLinkNote(string serverId)
        {
            var status = Services.DirectLink.DirectLinkManager.Current?.GetStatus().Friends.FirstOrDefault(f => f.ServerId == serverId);
            return status?.State switch
            {
                "connected" => "Connected" + (status.Mbps > 0 ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $" ({status.Mbps:F0} Mbps)") : string.Empty) + " · available for fallback",
                "failed" => "Not connected",
                _ => null
            };
        }

        /// <summary>Settings for showing viewers across friends.</summary>
        [HttpGet("Settings/Viewers")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetViewerSettings()
        {
            var config = Plugin.Instance!.Configuration;
            return Ok(new { config.ShareViewersWithFriends, config.ShowFriendsViewers });
        }

        /// <summary>Saves the viewer-sharing settings.</summary>
        [HttpPost("Settings/Viewers")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult SetViewerSettings([FromBody] ViewerSettingsBody? body)
        {
            if (body == null)
            {
                return BadRequest();
            }

            var config = Plugin.Instance!.Configuration;
            if (body.ShareViewersWithFriends.HasValue)
            {
                config.ShareViewersWithFriends = body.ShareViewersWithFriends.Value;
            }

            if (body.ShowFriendsViewers.HasValue)
            {
                config.ShowFriendsViewers = body.ShowFriendsViewers.Value;
            }

            Plugin.Instance.SaveConfiguration();
            return Ok(new { success = true, message = "Saved." });
        }

        /// <summary>
        /// Conversion hardware: this server's (as friends see it), each friend's,
        /// and the settings that pick who converts.
        /// </summary>
        [HttpGet("Settings/Hardware")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> GetHardwareSettings()
        {
            var config = Plugin.Instance!.Configuration;
            var friends = new List<object>();
            if (_placement != null)
            {
                foreach (var server in (config.RemoteServers ?? new List<RemoteServer>()).Where(s => s.Enabled && s.Kind == ServerKind.Jellyfin))
                {
                    TranscodeHardwareInfo? info = null;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
                    timeout.CancelAfter(TimeSpan.FromSeconds(4));
                    try
                    {
                        info = await _placement.Friends.GetFreshAsync(server, timeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }

                    friends.Add(new { name = server.Name, hardware = info?.Describe() });
                }
            }

            return Ok(new
            {
                config.ShareTranscodeHardware,
                config.SmartTranscodePlacement,
                config.TranscodeHardwareMode,
                config.TranscodeHardwareOffloaded,
                config.ManualTranscodeGpu,
                config.ManualTranscodeCpu,
                config.ManualTranscodeCpuThreads,
                config.ManualHardwareDecodeCodecs,
                config.ManualHardwareEncodeCodecs,
                config.PlacementMinimum4k,
                config.PlacementMinimumHd,
                config.PlacementCpuThreadsCountAsEncode,
                local = _placement?.Local().Describe(),
                friends
            });
        }

        /// <summary>Saves the conversion hardware settings.</summary>
        [HttpPost("Settings/Hardware")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult SetHardwareSettings([FromBody] HardwareSettingsBody? body)
        {
            if (body == null)
            {
                return BadRequest();
            }

            static string Level(string? value, string fallback)
                => value?.Trim().ToLowerInvariant() is "full" or "encode" or "any" ? value.Trim().ToLowerInvariant() : fallback;

            var config = Plugin.Instance!.Configuration;
            if (body.ShareTranscodeHardware.HasValue)
            {
                config.ShareTranscodeHardware = body.ShareTranscodeHardware.Value;
            }

            if (body.SmartTranscodePlacement.HasValue)
            {
                config.SmartTranscodePlacement = body.SmartTranscodePlacement.Value;
            }

            if (body.TranscodeHardwareMode != null)
            {
                config.TranscodeHardwareMode = string.Equals(body.TranscodeHardwareMode, "manual", StringComparison.OrdinalIgnoreCase) ? "manual" : "auto";
            }

            if (body.TranscodeHardwareOffloaded.HasValue)
            {
                config.TranscodeHardwareOffloaded = body.TranscodeHardwareOffloaded.Value;
            }

            if (body.ManualTranscodeGpu != null)
            {
                config.ManualTranscodeGpu = string.IsNullOrWhiteSpace(body.ManualTranscodeGpu) ? null : body.ManualTranscodeGpu.Trim();
            }

            if (body.ManualTranscodeCpu != null)
            {
                config.ManualTranscodeCpu = string.IsNullOrWhiteSpace(body.ManualTranscodeCpu) ? null : body.ManualTranscodeCpu.Trim();
            }

            if (body.ManualTranscodeCpuThreads.HasValue)
            {
                config.ManualTranscodeCpuThreads = Math.Clamp(body.ManualTranscodeCpuThreads.Value, 0, 1024);
            }

            if (body.ManualHardwareDecodeCodecs != null)
            {
                config.ManualHardwareDecodeCodecs = body.ManualHardwareDecodeCodecs.Select(c => c?.Trim().ToLowerInvariant() ?? string.Empty).Where(c => TranscodeHardware.Codecs.Contains(c)).Distinct().ToList();
            }

            if (body.ManualHardwareEncodeCodecs != null)
            {
                config.ManualHardwareEncodeCodecs = body.ManualHardwareEncodeCodecs.Select(c => c?.Trim().ToLowerInvariant() ?? string.Empty).Where(c => c is "h264" or "hevc" or "av1").Distinct().ToList();
            }

            if (body.PlacementMinimum4k != null)
            {
                config.PlacementMinimum4k = Level(body.PlacementMinimum4k, "full");
            }

            if (body.PlacementMinimumHd != null)
            {
                config.PlacementMinimumHd = Level(body.PlacementMinimumHd, "encode");
            }

            if (body.PlacementCpuThreadsCountAsEncode.HasValue)
            {
                config.PlacementCpuThreadsCountAsEncode = Math.Clamp(body.PlacementCpuThreadsCountAsEncode.Value, 0, 1024);
            }
            Plugin.Instance.SaveConfiguration();
            return Ok(new { success = true, message = "Saved.", local = _placement?.Local().Describe() });
        }

        /// <summary>Server-to-server: a friend announces a watch party (or that it ended).</summary>
        [HttpPost("Peer/Party/Announce")]
        [AllowAnonymous]
        public async Task<IActionResult> PeerPartyAnnounce([FromBody] PartyAnnouncement? body)
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            if (_parties == null || body == null)
            {
                return NotFound();
            }

            return StatusCode(await _parties.ReceiveAnnouncementAsync(caller, body).ConfigureAwait(false));
        }

        /// <summary>Server-to-server: a friend's server joins a party this server hosts.</summary>
        [HttpPost("Peer/Party/{partyId}/Join")]
        [AllowAnonymous]
        public async Task<IActionResult> PeerPartyJoin(Guid partyId, [FromBody] PartyMembership? body)
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            if (_parties == null)
            {
                return NotFound();
            }

            return StatusCode(await _parties.ReceiveJoinAsync(caller, partyId, body ?? new PartyMembership()).ConfigureAwait(false));
        }

        /// <summary>Server-to-server: a friend's server leaves a party this server hosts.</summary>
        [HttpPost("Peer/Party/{partyId}/Leave")]
        [AllowAnonymous]
        public async Task<IActionResult> PeerPartyLeave(Guid partyId)
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            if (_parties == null)
            {
                return NotFound();
            }

            return StatusCode(await _parties.ReceiveLeaveAsync(caller, partyId).ConfigureAwait(false));
        }

        /// <summary>Server-to-server: play/pause/seek/queue between two linked party groups.</summary>
        [HttpPost("Peer/Party/{partyId}/Event")]
        [AllowAnonymous]
        public async Task<IActionResult> PeerPartyEvent(Guid partyId, [FromBody] PartyEvent? body)
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            if (_parties == null || body == null)
            {
                return NotFound();
            }

            return StatusCode(await _parties.ReceiveEventAsync(caller, partyId, body).ConfigureAwait(false));
        }

        /// <summary>
        /// The signed-in viewer's "Popular on (friend)" sections for the Home tab:
        /// per friend, this server's ids for the titles most played there in the
        /// last 30 days, limited to what this viewer can see here.
        /// </summary>
        [HttpGet("FriendPopular")]
        [Authorize]
        public async Task<IActionResult> GetFriendPopular(CancellationToken cancellationToken)
        {
            var user = await ResolveActingUserAsync().ConfigureAwait(false);
            if (user == null)
            {
                return Unauthorized();
            }

            var enabled = Plugin.Instance?.Configuration?.ShowFriendsPopular != false && _friendPopular != null;
            var sections = enabled
                ? await _friendPopular!.GetSectionsAsync(user, cancellationToken).ConfigureAwait(false)
                : Array.Empty<FriendPopularSection>();
            Response.Headers.CacheControl = "private, no-store";
            return Ok(new
            {
                enabled,
                sections = sections.Select(section => new
                {
                    serverId = section.ServerId,
                    name = section.ServerName,
                    itemIds = section.ItemIds.Select(id => id.ToString("N"))
                })
            });
        }

        private IActionResult PartyAnswer(PartyResult result)
            => StatusCode(result.Status, new { success = result.Status == 200, message = result.Message, groupId = result.GroupId?.ToString("N") });

        // Over a paired link the connection is loopback; the friend's address is the link's.
        private string RemoteIp() => (Services.Pairing.PairedLinkContext.PeerAddress(Request) ?? HttpContext.Connection.RemoteIpAddress)?.ToString() ?? string.Empty;

        /// <summary>Admin: the friends' favorites settings, both directions.</summary>
        [HttpGet("Settings/Favorites")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetFavoritesSettings()
        {
            var config = Plugin.Instance!.Configuration;
            return Ok(new
            {
                config.ShareFavoritesWithFriends,
                config.ShowFriendsFavorites,
                config.SharePopularWithFriends,
                config.ShowFriendsPopular,
                Friends = (config.RemoteServers ?? new List<RemoteServer>())
                    .Where(s => s.Kind == ServerKind.Jellyfin)
                    .Select(s => new { s.Id, s.Name, SharesFavorites = s.PeerSharesFavorites, AllowsDownloads = s.PeerAllowsDownloads })
            });
        }

        /// <summary>Admin: saves the friends' favorites settings.</summary>
        [HttpPost("Settings/Favorites")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult SetFavoritesSettings([FromBody] FavoritesSettingsBody? body)
        {
            if (body == null)
            {
                return BadRequest();
            }

            var config = Plugin.Instance!.Configuration;
            var sharingChanged = body.ShareFavoritesWithFriends.HasValue
                && config.ShareFavoritesWithFriends != body.ShareFavoritesWithFriends.Value;
            if (body.ShareFavoritesWithFriends.HasValue)
            {
                config.ShareFavoritesWithFriends = body.ShareFavoritesWithFriends.Value;
            }

            if (body.ShowFriendsFavorites.HasValue)
            {
                config.ShowFriendsFavorites = body.ShowFriendsFavorites.Value;
            }

            if (body.SharePopularWithFriends.HasValue)
            {
                config.SharePopularWithFriends = body.SharePopularWithFriends.Value;
            }

            if (body.ShowFriendsPopular.HasValue)
            {
                config.ShowFriendsPopular = body.ShowFriendsPopular.Value;
            }
            Plugin.Instance.SaveConfiguration();
            return Ok(new
            {
                success = true,
                message = sharingChanged
                    ? "Saved. Friends see the change on their next sync."
                    : "Saved."
            });
        }

        /// <summary>
        /// Tells a friend that what we share with it changed, so it syncs now and
        /// drops titles it may no longer see instead of listing them (unplayable)
        /// until its next scheduled sync. Fire-and-forget: an unreachable friend
        /// catches up on its own next sync.
        /// </summary>
        private void NotifyFriendOfSharingChange(string serverId)
        {
            var server = Plugin.Instance?.Configuration?.RemoteServers?.FirstOrDefault(s => s.Id == serverId);
            if (server is not { Enabled: true, Kind: ServerKind.Jellyfin } || string.IsNullOrEmpty(server.ApiKey))
            {
                return;
            }

            var client = _federationManager.GetClient(serverId);
            if (client == null)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                if (!await client.NotifyCatalogChangedAsync(CancellationToken.None, sharingChanged: true).ConfigureAwait(false))
                {
                    _logger.LogInformation("[Federation] Could not tell {Server} that sharing changed; it will catch up on its next sync", server.Name);
                }
            });
        }

        /// <summary>
        /// Admin-triggered: sets (mode AllLibraries clears) a per-remote-user
        /// override for one of this friend's own local users - block them entirely,
        /// narrow them to specific already-shared libraries, or narrow them all the
        /// way to specific items. Pushed to the friend so their plugin can enforce
        /// it against their own users - see
        /// <see cref="FederationFriendService.SetRemoteUserAccessRuleAsync"/>.
        /// </summary>
        [HttpPost("Friends/{id}/RemoteUserRule")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> SetRemoteUserAccessRule(string id, [FromBody] RemoteUserAccessRule rule, CancellationToken cancellationToken)
        {
            var (success, message) = await _friends.SetRemoteUserAccessRuleAsync(id, rule, cancellationToken).ConfigureAwait(false);
            return Ok(new { success, message });
        }

        /// <summary>
        /// Server-to-server: a friend telling us the complete, current list of
        /// per-remote-user overrides they've configured for our own local users.
        /// Requires a valid federation token - see <see cref="FederationTokenAuth"/>.
        /// Identity is the authenticated caller, not <c>payload.FromFederationId</c>
        /// (a token for friend A must not write friend B's rules).
        /// </summary>
        [HttpPost("Friends/RemoteUserRules")]
        [AllowAnonymous]
        public IActionResult ReceiveRemoteUserAccessRules([FromBody] RemoteUserAccessRulesPayload payload)
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            var update = _friends.ReceiveRemoteUserAccessRules(caller, payload);
            if (update == RemoteUserRulesUpdateResult.Invalid)
            {
                return BadRequest(new { error = "Invalid remote-user rules or caller identity." });
            }

            if (update == RemoteUserRulesUpdateResult.TooLarge)
            {
                return StatusCode(StatusCodes.Status413RequestEntityTooLarge, new { error = "The remote-user rule set exceeds the count or field-size limits." });
            }

            if (update == RemoteUserRulesUpdateResult.Changed)
            {
                var lifetime = HttpContext.RequestServices.GetService(typeof(Microsoft.Extensions.Hosting.IHostApplicationLifetime)) as Microsoft.Extensions.Hosting.IHostApplicationLifetime;
                var stopping = lifetime?.ApplicationStopping ?? CancellationToken.None;
                if (HttpContext.RequestServices.GetService(typeof(FederationVisibilityService)) is FederationVisibilityService visibility)
                {
                    QueueRemoteUserPolicyRefresh(caller.Id, visibility, stopping);
                }

                if (!string.IsNullOrEmpty(caller.Id))
                {
                    _syncService.QueueVisibilityRefresh(caller.Id, stopping);
                }
            }

            return Ok(new { changed = update == RemoteUserRulesUpdateResult.Changed });
        }

        private void QueueRemoteUserPolicyRefresh(string friendId, FederationVisibilityService visibility, CancellationToken stopping)
        {
            RemoteUserPolicyVersions.AddOrUpdate(friendId, 1, (_, version) => version + 1);
            if (!RemoteUserPolicyWorkers.TryAdd(friendId, 0))
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                var completedVersion = 0;
                try
                {
                    while (true)
                    {
                        completedVersion = RemoteUserPolicyVersions[friendId];
                        await visibility.ApplyUserPoliciesAsync(Plugin.Instance?.Configuration, stopping).ConfigureAwait(false);
                        await Task.Delay(TimeSpan.FromSeconds(1), stopping).ConfigureAwait(false);
                        if (RemoteUserPolicyVersions[friendId] == completedVersion)
                        {
                            break;
                        }
                    }
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Federation] Could not apply a friend's latest per-user rules");
                }
                finally
                {
                    RemoteUserPolicyWorkers.TryRemove(friendId, out _);
                    if (RemoteUserPolicyVersions[friendId] != completedVersion)
                    {
                        QueueRemoteUserPolicyRefresh(friendId, visibility, stopping);
                    }
                }
            }, CancellationToken.None);
        }

        /// <summary>
        /// Admin-triggered: lists this server's own top-level libraries, for the
        /// per-friend sharing picker. Deliberately not filtered down to "real,
        /// non-federated" libraries - a library the plugin auto-provisions from
        /// federated content shares the same name (and merges into) an admin's own
        /// real library just as often as it stands alone, and there is no reliable
        /// signal in config to tell those two cases apart. It doesn't need to be:
        /// FederationSyncService already refuses to pull in any item carrying a
        /// FederationKey provider id regardless of which library grants access to
        /// it, so a friend seeing a library that happens to contain re-shared
        /// content can still never relay that content onward through their own
        /// server - the non-transitive guarantee holds at the content layer, not
        /// this picker.
        /// </summary>
        [HttpGet("LocalLibraries")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetLocalLibraries()
        {
            var folders = _libraryManager.GetVirtualFolders()
                .Select(f => new
                {
                    id = f.ItemId,
                    name = f.Name,
                    collectionType = f.CollectionType?.ToString()
                })
                .ToList();

            return Ok(folders);
        }

        /// <summary>
        /// Admin-triggered: searches this server's own local items by name, for the
        /// per-remote-user "certain items" override picker (see
        /// <see cref="SetRemoteUserAccessRule"/>) - there was no existing item
        /// search/browse endpoint on this page to reuse, so this is a minimal one
        /// purpose-built for that picker. Deliberately name-only and capped: this is
        /// a quick "find the thing you're about to restrict", not a general browse
        /// API.
        /// </summary>
        [HttpGet("SearchLocalItems")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult SearchLocalItems([FromQuery] string? query, [FromQuery] int limit = 25)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                return Ok(Array.Empty<object>());
            }

            var boundedLimit = Math.Clamp(limit, 1, 100);
            var results = _libraryManager.GetItemList(new MediaBrowser.Controller.Entities.InternalItemsQuery
            {
                SearchTerm = query,
                Limit = boundedLimit,
                Recursive = true,
                IsVirtualItem = false
            });

            var items = results
                .Select(i => new { id = i.Id.ToString("N"), name = i.Name, type = i.GetType().Name, year = i.ProductionYear })
                .ToList();

            return Ok(items);
        }

        /// <summary>
        /// Incoming mode lists only federated items for local hiding. By default,
        /// pages through this server's own local, non-federated
        /// catalog with cover art, for the settings page's "Catalog" picker - the
        /// one place an admin can browse everything they own by cover art and pick
        /// what to stop sharing, rather than knowing an exact name to type into
        /// <see cref="SearchLocalItems"/>. Federated items (anything carrying a
        /// <c>FederationKey</c> provider id - already someone else's content
        /// passing through this server) are excluded: this picker is about what
        /// *this server* shares out, and federated content can never be re-shared
        /// onward anyway (see <see cref="FederationPeerAccessService"/>'s remarks
        /// on the non-transitive guarantee).
        /// </summary>
        [HttpGet("BrowseLocalItems")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult BrowseLocalItems([FromQuery] string? query, [FromQuery] string? type, [FromQuery] int startIndex = 0,
            [FromQuery] int limit = 60, [FromQuery] bool incoming = false, [FromQuery] bool selectionOnly = false)
        {
            try
            {
                var boundedLimit = Math.Clamp(limit, 1, 200);
                var boundedStart = Math.Max(0, startIndex);
                var requestedKind = string.Equals(type, "Series", StringComparison.OrdinalIgnoreCase)
                    ? Jellyfin.Data.Enums.BaseItemKind.Series
                    : Jellyfin.Data.Enums.BaseItemKind.Movie;

                var itemQuery = new MediaBrowser.Controller.Entities.InternalItemsQuery
                {
                    Recursive = true,
                    IsVirtualItem = false,
                    IncludeItemTypes = new[] { requestedKind }
                };

                if (!string.IsNullOrWhiteSpace(query))
                {
                    itemQuery.SearchTerm = query;
                }

                // FederationKey isn't a Jellyfin query predicate. Walk bounded
                // native pages before applying our scope; never truncate a selection
                // at the first 5,000 mixed records or keep full media objects alive.
                var catalog = new List<CatalogPick>();
                int? expected = null;
                var offset = 0;
                var seen = new HashSet<Guid>();
                itemQuery.Limit = 1000;
                itemQuery.OrderBy = [(Jellyfin.Data.Enums.ItemSortBy.DateCreated, Jellyfin.Database.Implementations.Enums.SortOrder.Descending),
                    (Jellyfin.Data.Enums.ItemSortBy.SortName, Jellyfin.Database.Implementations.Enums.SortOrder.Ascending)];
                do
                {
                    if (HttpContext.RequestAborted.IsCancellationRequested) return StatusCode(499);
                    itemQuery.StartIndex = offset;
                    var result = _libraryManager.GetItemsResult(itemQuery);
                    expected ??= result.TotalRecordCount;
                    if (expected != result.TotalRecordCount || (result.Items.Count == 0 && offset < expected))
                        return Conflict(new { message = "The library changed. Search again to refresh the selection." });
                    foreach (var item in result.Items)
                    {
                        if (item.Id == Guid.Empty || !seen.Add(item.Id))
                            return Conflict(new { message = "The library changed. Search again to refresh the selection." });
                        if (!InCatalogScope(item, incoming)) continue;
                        catalog.Add(new CatalogPick(item.Id, item.Name, item.GetType().Name, item.ProductionYear,
                            item.DateCreated, incoming ? FederationLibraryManager.GetServerNameFromTags(item.Tags) : null));
                    }
                    offset += result.Items.Count;
                } while (offset < expected);

                var localOnly = catalog.OrderByDescending(i => i.DateCreated)
                    .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.Id);
                if (selectionOnly)
                {
                    // One read-only snapshot: posters and per-friend states stay on
                    // the visible page. Selecting never writes or executes a query later.
                    var picks = localOnly.Select(i => new { id = i.Id.ToString("N"), name = i.Name, year = i.Year, type = i.Type, sourceName = i.Source });
                    return Ok(new { totalRecordCount = catalog.Count, items = picks });
                }

                var config = Plugin.Instance?.Configuration;
                var globallyExcluded = config?.GloballyExcludedItemIds ?? new List<string>();
                var page = localOnly.Skip(boundedStart).Take(boundedLimit).Select(i =>
                {
                    var idString = i.Id.ToString("N");
                    var excludedFriends = (config?.RemoteServers ?? new List<RemoteServer>())
                        .Where(s => (s.ExcludedItemIds ?? new List<string>()).Any(x => string.Equals(x, idString, StringComparison.OrdinalIgnoreCase)))
                        .Select(s => s.Name)
                        .ToList();

                    return new
                    {
                        id = idString,
                        name = i.Name,
                        type = i.Type,
                        year = i.Year,
                        dateCreated = i.DateCreated,
                        sourceName = i.Source,
                        hiddenFromEveryone = !incoming && globallyExcluded.Any(x => string.Equals(x, idString, StringComparison.OrdinalIgnoreCase)),
                        excludedFriendNames = excludedFriends
                    };
                }).ToList();

                return Ok(new { totalRecordCount = catalog.Count, items = page });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Federation] Error browsing local catalog");
                return StatusCode(500, new { error = "Could not load all titles. Try again." });
            }
        }

        /// <summary>
        /// Lists Jellyfin's own local users, entirely through reflection rather
        /// than a direct <c>_userManager.Users</c>/<c>GetUsers()</c> call. The
        /// member exposing this changed shape between the <c>Jellyfin.Controller</c>
        /// NuGet version this plugin compiles against (10.11.6, a <c>Users</c>
        /// property) and at least one real server build it runs on (10.11.11, a
        /// <c>GetUsers()</c> method, no property) - binding to either one directly
        /// throws <see cref="MissingMethodException"/> on whichever server doesn't
        /// have it. The element type (User) is itself defined in a versioned
        /// assembly that differs the same way, so every caller reads results back
        /// through reflection too rather than casting to a compile-time type,
        /// which could throw its own cross-version identity mismatch.
        /// </summary>
        private IEnumerable<object> EnumerateLocalUsers()
        {
            var type = _userManager.GetType();
            var iface = typeof(IUserManager);

            var prop = iface.GetProperty("Users") ?? type.GetProperty("Users");
            if (prop?.GetValue(_userManager) is System.Collections.IEnumerable propResult)
            {
                foreach (var u in propResult)
                {
                    yield return u;
                }

                yield break;
            }

            var method = iface.GetMethod("GetUsers", Type.EmptyTypes) ?? type.GetMethod("GetUsers", Type.EmptyTypes);
            if (method?.Invoke(_userManager, null) is System.Collections.IEnumerable methodResult)
            {
                foreach (var u in methodResult)
                {
                    yield return u;
                }

                yield break;
            }

            _logger.LogWarning("[Federation] Could not find a Users property or GetUsers() method on IUserManager for this server build");
        }

        #endregion

        #region Pools

        /// <summary>
        /// Gets this server's own connectivity mode - see
        /// <see cref="PluginConfiguration.ConnectivityMode"/>.
        /// </summary>
        [HttpGet("Setup/Connectivity")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetConnectivityMode()
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            return Ok(new { mode = config.ConnectivityMode.ToString() });
        }

        /// <summary>
        /// Admin-triggered: records how this server is reachable from the
        /// internet. Self-saves immediately, same as the other Setup/Pools
        /// actions - not part of the main Save form.
        /// </summary>
        [HttpPost("Setup/Connectivity")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult SetConnectivityMode([FromBody] SetConnectivityModeBody body)
        {
            // Enum.TryParse alone isn't enough validation here: C# enums accept
            // any underlying integer ("99", "-5") and even comma-combined names
            // ("PublicFacing, Tailscale") as "successfully parsed" even though
            // none of those are valid members - Enum.IsDefined only rules out the
            // numeric case, so the two real choices are checked explicitly
            // instead. Unset is deliberately not settable here either: it is
            // this field's un-migrated default, not something an admin should be
            // able to choose back into once they've made a real choice.
            if (!Enum.TryParse<ServerConnectivityMode>(body?.Mode, ignoreCase: true, out var mode)
                || (mode != ServerConnectivityMode.PublicFacing && mode != ServerConnectivityMode.Tailscale))
            {
                return BadRequest(new { error = "Mode must be one of: PublicFacing, Tailscale" });
            }

            var config = Plugin.Instance!.Configuration;
            config.ConnectivityMode = mode;
            Plugin.Instance.SaveConfiguration();
            return Ok(new { success = true, mode = config.ConnectivityMode.ToString() });
        }

        /// <summary>
        /// Checks whether this process can plausibly install/drive Tailscale
        /// itself - see <see cref="TailscaleService.CheckEnvironmentAsync"/>.
        /// </summary>
        [HttpGet("Setup/Tailscale/Environment")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> GetTailscaleEnvironment(CancellationToken cancellationToken)
        {
            var check = await _tailscale.CheckEnvironmentAsync(cancellationToken).ConfigureAwait(false);
            return Ok(new { canAutoInstall = check.CanAutoInstall, reason = check.Reason, command = check.Command });
        }

        /// <summary>Reads Tailscale's current login/connection state.</summary>
        [HttpGet("Setup/Tailscale/Status")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> GetTailscaleStatus(CancellationToken cancellationToken)
        {
            var status = await _tailscale.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            return Ok(new { state = status.State.ToString(), dnsName = status.DnsName, message = status.Message });
        }

        /// <summary>
        /// Admin-triggered, explicit consent point: runs Tailscale's official
        /// install script on this host.
        /// </summary>
        [HttpPost("Setup/Tailscale/Install")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> InstallTailscale(CancellationToken cancellationToken)
        {
            // InstallAsync's own doc comment says it must only be called once
            // CheckEnvironmentAsync reports true - it runs no environment checks
            // of its own. The only caller was this action, and it never actually
            // did that check: the config page's Install button is disabled based
            // on it client-side, but starts enabled by default until that async
            // fetch resolves, and a direct API call skips the UI entirely - so
            // nothing server-side ever stopped curl|sh from running on a host
            // that can't actually use the result (non-root, no /dev/net/tun, a
            // non-Linux OS).
            var check = await _tailscale.CheckEnvironmentAsync(cancellationToken).ConfigureAwait(false);
            if (!check.CanAutoInstall)
            {
                return Ok(new { success = false, message = check.Reason ?? "Auto-install is not available on this host." });
            }

            var (success, message) = await _tailscale.InstallAsync(cancellationToken).ConfigureAwait(false);
            return Ok(new { success, message });
        }

        /// <summary>
        /// Admin-triggered: starts <c>tailscale up</c> and returns the login link
        /// for the admin to open, if one was needed.
        /// </summary>
        [HttpPost("Setup/Tailscale/Login")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> StartTailscaleLogin(CancellationToken cancellationToken)
        {
            var result = await _tailscale.StartLoginAsync(cancellationToken).ConfigureAwait(false);
            return Ok(new { success = result.Success, loginUrl = result.LoginUrl, message = result.Message });
        }

        /// <summary>
        /// Admin-triggered: turns on Funnel for this server's own local Jellyfin
        /// port, so it is reachable at an https://*.ts.net address without any
        /// port-forwarding.
        /// </summary>
        [HttpPost("Setup/Tailscale/Funnel")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> SetUpTailscaleFunnel(CancellationToken cancellationToken)
        {
            var baseUrl = _federationManager.GetInternalPlaybackBaseUrl();
            var port = Uri.TryCreate(baseUrl, UriKind.Absolute, out var parsed) ? parsed.Port : 8096;

            var result = await _tailscale.SetUpFunnelAsync(port, cancellationToken).ConfigureAwait(false);
            return Ok(new { success = result.Success, funnelUrl = result.FunnelUrl, message = result.Message });
        }

        /// <summary>
        /// Admin-triggered: lists the multi-server pools this server owns or belongs to.
        /// </summary>
        [HttpGet("Pools")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetPools()
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var pools = config.Pools.Select(p => new
            {
                p.Id,
                p.Name,
                p.IsOwner,
                p.OwnerFederationId,
                p.OwnerName,
                p.IconBase64,
                Members = p.Members.Select(m => new { m.FederationId, m.Name, m.Url })
            });
            return Ok(pools);
        }

        /// <summary>
        /// Admin-triggered: creates a new pool owned by this server.
        /// </summary>
        [HttpPost("Pools/Create")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult CreatePool([FromBody] CreatePoolBody body)
        {
            if (string.IsNullOrWhiteSpace(body?.Name))
            {
                return BadRequest(new { error = "Pool name is required" });
            }

            // A pool only works if the other members can actually reach this
            // server to connect - see PluginConfiguration.ConnectivityMode. Unset
            // (every install predating this setting) is refused rather than
            // allowed, the same conservative default the field's own doc comment
            // describes.
            var config = Plugin.Instance?.Configuration;
            if (config?.ConnectivityMode != ServerConnectivityMode.PublicFacing)
            {
                return BadRequest(new { error = "Only a public-facing server can create a pool - set it under Settings → Connection first." });
            }

            if (config.Pools.Count >= FederationFriendService.MaxPools)
            {
                return BadRequest(new { error = $"This server already has the maximum of {FederationFriendService.MaxPools} pools." });
            }

            var pool = _friends.CreatePool(body.Name);
            return Ok(new { success = true, poolId = pool.Id });
        }

        /// <summary>
        /// Admin-triggered: invites a server into a pool this server belongs to.
        /// Rides the ordinary friend-request handshake - the recipient's admin still
        /// has to accept, same as a direct friend request.
        /// </summary>
        [HttpPost("Pools/{poolId}/Invite")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> InviteToPool(string poolId, [FromBody] SendFriendRequestBody body, CancellationToken cancellationToken)
        {
            var (success, message) = await _friends.SendPoolInviteAsync(poolId, body?.Url ?? string.Empty, cancellationToken).ConfigureAwait(false);
            return Ok(new { success, message });
        }

        /// <summary>
        /// Admin-triggered: invites a friend this server is already connected to
        /// into a pool, without re-typing their URL or repeating the friend
        /// handshake. Still requires their admin to accept - see
        /// <see cref="GetPoolInvites"/>/<see cref="AcceptPoolInvite"/>.
        /// </summary>
        [HttpPost("Pools/{poolId}/AddFriend")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> AddFriendToPool(string poolId, [FromBody] AddFriendToPoolBody body, CancellationToken cancellationToken)
        {
            var (success, message) = await _friends.AddFriendToPoolAsync(poolId, body?.RemoteServerId ?? string.Empty, cancellationToken).ConfigureAwait(false);
            return Ok(new { success, message });
        }

        /// <summary>
        /// Admin-triggered: removes this server's own membership record for a pool.
        /// Does not unfriend servers already connected through it.
        /// </summary>
        [HttpDelete("Pools/{poolId}")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult LeavePool(string poolId)
        {
            var removed = _friends.LeavePool(poolId);
            return removed ? Ok(new { success = true }) : NotFound(new { error = "Pool not found" });
        }

        /// <summary>
        /// Admin-triggered: sets or clears a pool's icon, and best-effort spreads it
        /// to every other current member.
        /// </summary>
        [HttpPost("Pools/{poolId}/Icon")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> SetPoolIcon(string poolId, [FromBody] SetPoolIconBody body, CancellationToken cancellationToken)
        {
            var (success, message) = await _friends.SetPoolIconAsync(poolId, body?.IconBase64, cancellationToken).ConfigureAwait(false);
            return Ok(new { success, message });
        }

        /// <summary>
        /// Admin-triggered: lists this server's pending incoming and outgoing pool invites.
        /// </summary>
        [HttpGet("Pools/Invites")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetPoolInvites()
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            return Ok(new
            {
                incoming = config.IncomingPoolInvites.Select(i => new { i.Id, i.PoolId, i.PoolName, i.RemoteServerName, i.CreatedUtc }),
                outgoing = config.OutgoingPoolInvites.Select(i => new { i.Id, i.PoolId, i.PoolName, i.RemoteServerName, i.CreatedUtc })
            });
        }

        /// <summary>
        /// Admin-triggered: accepts a pending pool invite from an already-known friend.
        /// </summary>
        [HttpPost("Pools/Invites/{id}/Accept")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> AcceptPoolInvite(string id, CancellationToken cancellationToken)
        {
            var (success, message) = await _friends.AcceptPoolInviteAsync(id, cancellationToken).ConfigureAwait(false);
            return Ok(new { success, message });
        }

        /// <summary>
        /// Admin-triggered: rejects a pending pool invite from an already-known friend.
        /// </summary>
        [HttpPost("Pools/Invites/{id}/Reject")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> RejectPoolInvite(string id, CancellationToken cancellationToken)
        {
            var (success, message) = await _friends.RejectPoolInviteAsync(id, cancellationToken).ConfigureAwait(false);
            return Ok(new { success, message });
        }

        /// <summary>
        /// Admin-triggered: cancels a pool invite this server sent before the other
        /// side responded.
        /// </summary>
        [HttpDelete("Pools/Invites/Outgoing/{id}")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> CancelPoolInvite(string id)
        {
            var (success, message) = await _friends.CancelOutgoingPoolInviteAsync(id).ConfigureAwait(false);
            return Ok(new { success, message });
        }

        /// <summary>
        /// Server-to-server, anonymous: an already-known friend is inviting us into
        /// a pool. Anonymous at the ASP.NET layer like every genuine peer endpoint -
        /// authenticated instead via the federation token, which never satisfies
        /// RequiresElevation (it isn't registered with Jellyfin's own auth manager).
        /// Identity is the authenticated caller, not <c>payload.FromFederationId</c>.
        /// </summary>
        [HttpPost("Pools/InviteNotice")]
        [AllowAnonymous]
        public async Task<IActionResult> ReceivePoolInviteNotice([FromBody] PoolInviteNoticePayload payload, CancellationToken cancellationToken)
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            await _friends.ReceivePoolInviteNotice(caller, payload, cancellationToken).ConfigureAwait(false);
            return Ok();
        }

        /// <summary>
        /// Server-to-server, anonymous: the friend we invited into a pool accepted.
        /// </summary>
        [HttpPost("Pools/AcceptNotice")]
        [AllowAnonymous]
        public IActionResult ReceivePoolAcceptNotice([FromBody] PoolInviteResponsePayload payload)
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            return _friends.HandlePoolAcceptNotice(caller, payload) ? Ok() : BadRequest();
        }

        /// <summary>
        /// Server-to-server, anonymous: the friend we invited into a pool declined.
        /// </summary>
        [HttpPost("Pools/RejectNotice")]
        [AllowAnonymous]
        public IActionResult ReceivePoolRejectNotice([FromBody] PoolInviteResponsePayload payload)
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            return _friends.HandlePoolRejectNotice(caller, payload?.InviteId ?? string.Empty) ? Ok() : BadRequest();
        }

        /// <summary>
        /// Server-to-server, anonymous: an already-known member of a pool we're
        /// already in is syncing its current roster/icon. Not a new introduction -
        /// see <see cref="ReceivePoolInviteNotice"/> for that. Anonymous at the
        /// ASP.NET layer like every genuine peer endpoint - authenticated instead
        /// via the federation token, which never satisfies RequiresElevation (it
        /// isn't registered with Jellyfin's own auth manager). Identity is the
        /// authenticated caller, not <c>payload.FromFederationId</c>.
        /// </summary>
        [HttpPost("Pools/Notice")]
        [AllowAnonymous]
        public async Task<IActionResult> ReceivePoolNotice([FromBody] PoolNoticePayload payload, CancellationToken cancellationToken)
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            await _friends.ReceivePoolNotice(caller, payload, cancellationToken).ConfigureAwait(false);
            return Ok();
        }

        #endregion

        #region Discovery

        /// <summary>
        /// Admin-triggered: asks every current friend who their other friends are
        /// and caches the results for the settings page's Discovery dashboard.
        /// Never adds anyone as a friend by itself - see <see cref="SearchDiscovery"/>
        /// for the results and <see cref="SendFriendRequest"/> for actually adding
        /// one. Requires the asked friend to have friends-of-friends sharing
        /// enabled on their own side.
        /// </summary>
        [HttpPost("Discovery/Refresh")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> RefreshDiscovery(CancellationToken cancellationToken)
        {
            var count = await _friends.RefreshDiscoveredServersAsync(cancellationToken).ConfigureAwait(false);
            return Ok(new { success = true, count });
        }

        /// <summary>
        /// Admin-triggered: searches the in-memory discovery cache built by
        /// <see cref="RefreshDiscovery"/>, flagging servers already friended or
        /// with a pending request so the dashboard can grey those out.
        /// </summary>
        [HttpGet("Discovery/Search")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult SearchDiscovery([FromQuery] string? query)
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var results = _friends.SearchDiscoveredServers(query).Select(s =>
            {
                var normalized = s.Url.TrimEnd('/');
                var alreadyFriend = config.RemoteServers.Any(r => string.Equals(r.Url.TrimEnd('/'), normalized, StringComparison.OrdinalIgnoreCase));
                var pending = config.OutgoingFriendRequests.Any(r => string.Equals(r.RemoteServerUrl.TrimEnd('/'), normalized, StringComparison.OrdinalIgnoreCase))
                    || config.IncomingFriendRequests.Any(r => string.Equals(r.RemoteServerUrl.TrimEnd('/'), normalized, StringComparison.OrdinalIgnoreCase));
                return new
                {
                    name = s.Name,
                    url = s.Url,
                    discoveredVia = s.DiscoveredViaFriendName,
                    lastSeenUtc = s.LastSeenUtc,
                    alreadyFriend,
                    pending
                };
            });
            return Ok(results);
        }

        #endregion

        #region Remote Library Browsing

        [HttpGet("GetRemoteLibraries")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> GetRemoteLibraries(CancellationToken cancellationToken, [FromQuery] string? serverId = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A retry for one peer must never turn into a request to everyone.
            if ((serverId != null || HttpContext?.Request.Query.ContainsKey("serverId") == true)
                && string.IsNullOrWhiteSpace(serverId))
                return BadRequest(new { error = "Choose a connected server to retry." });

            var config = Plugin.Instance?.Configuration;
            var servers = (config?.RemoteServers ?? []).Where(s => s.Enabled
                && (serverId == null || s.Id == serverId)).ToArray();
            if (serverId != null && servers.Length != 1)
                return NotFound(new { error = "That server is no longer enabled. Refresh the library list." });
            if (servers.Length == 0)
                return Ok(new { success = false, message = "No enabled servers." });

            // Bound simultaneous reads and total waiting time, even on large
            // installations. A slow or failed peer always gets its own error row.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            using var slots = new SemaphoreSlim(8);
            var results = await Task.WhenAll(servers.Select(ReadAsync)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            for (var i = 0; i < servers.Length; i++)
            {
                if (!Current(servers[i])) results[i] = Failed(servers[i], "Connection changed. Refresh the library list.");
            }
            return Ok(new { success = true, servers = results });

            static bool Current(RemoteServer server) => server.Enabled
                && Plugin.Instance?.Configuration.RemoteServers?.Contains(server) == true;

            static object Failed(RemoteServer server, string message) => new
            {
                serverId = server.Id, serverName = server.Name, error = message, libraries = Array.Empty<object>()
            };

            async Task<object> ReadAsync(RemoteServer server)
            {
                var acquired = false;
                var token = deadline.Token;
                try
                {
                    await slots.WaitAsync(token).ConfigureAwait(false);
                    acquired = true;
                    if (!Current(server)) return Failed(server, "Connection changed. Refresh the library list.");
                    if (_externalCatalogs.For(server) is { } provider)
                    {
                        var external = provider is JellyfinAccountCatalogProvider account
                            ? await account.TryGetLibrariesAsync(server, token).ConfigureAwait(false)
                            : await provider.GetLibrariesAsync(server, token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        if (external == null)
                            return Failed(server, "Flex server is unavailable or the login expired.");
                        _syncService.EnsureStatusLoaded();
                        var imported = _syncService.Status.Snapshot()
                            .Where(s => s.ServerId == server.Id && s.LastSuccessUtc.HasValue)
                            .OrderByDescending(s => s.LastSuccessUtc).ToLookup(s => s.RemoteLibraryId);
                        return new
                        {
                            serverId = server.Id, serverName = server.Name,
                            libraries = external.Select(lib => new
                            {
                                id = lib.Id, name = lib.Name, collectionType = lib.MediaType,
                                itemCount = imported[lib.Id].FirstOrDefault()?.LastTotal
                            }).ToList()
                        };
                    }
                    if (server.Kind != ServerKind.Jellyfin)
                        return Failed(server, "Install the optional Plex add-in to refresh this server's libraries.");

                    var client = _clientFactory.GetClient(server);
                    var libraries = await client.GetLibrariesAsync(token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (libraries == null || !client.CurrentPairing || libraries.Any(lib => string.IsNullOrWhiteSpace(lib.Name)))
                        return Failed(server, "Could not confirm the shared libraries. Saved choices are kept.");
                    return new
                    {
                        serverId = server.Id, serverName = server.Name,
                        libraries = libraries.Select(lib => new
                        {
                            id = lib.Id, name = lib.Name, collectionType = lib.CollectionType?.ToString() ?? "unknown",
                            itemCount = lib.ChildCount
                        }).ToList()
                    };
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return Failed(server, "No reply within 10 seconds. Try again when the server is online.");
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    return Failed(server, "Could not load libraries. Check the connection and try again.");
                }
                finally
                {
                    if (acquired) slots.Release();
                }
            }
        }

        /// <summary>
        /// Replaces a non-Jellyfin (Plex) server's pasted token in place. Kind,
        /// name and every other field survive untouched - this is the "the token
        // expired, here's the new one" path, not a re-add.
        /// </summary>
        [HttpPost("ExternalServers/{id}/Token")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult SetExternalServerToken(string id, [FromBody] SetExternalServerTokenBody body)
        {
            var config = Plugin.Instance?.Configuration;
            var server = config?.RemoteServers?.FirstOrDefault(s => s.Id == id);
            if (server == null)
            {
                return NotFound(new { error = "Server not found" });
            }

            if (server.Kind == ServerKind.JellyfinAccount)
                return BadRequest(new { error = "Sign in again to renew the account token." });
            if (server.Kind == ServerKind.Jellyfin)
            {
                return BadRequest(new { error = "A Jellyfin friend's token is minted by the friend handshake - use Send friend request instead." });
            }

            if (string.IsNullOrWhiteSpace(body?.Token))
            {
                return BadRequest(new { error = "Token is required" });
            }

            server.ApiKey = body.Token;
            Plugin.Instance?.SaveConfiguration();
            _clientFactory.Invalidate(server.Id);
            return Ok(new { success = true });
        }

        /// <summary>
        /// Admin-triggered: fetches the live library/section list from a
        /// non-Jellyfin (Plex) server, merged with this side's recorded
        /// sharing consent (see <see cref="RemoteServer.AllowedExternalLibraryIds"/>),
        /// for the Plex management card's library-visibility picker. Sections
        /// the admin already declined are still returned (flagged), so consent
        /// can be revised rather than only ever granted.
        /// </summary>
        [HttpGet("ExternalServers/{id}/Libraries")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> GetExternalServerLibraries(string id, CancellationToken cancellationToken)
        {
            var config = Plugin.Instance?.Configuration;
            var server = config?.RemoteServers?.FirstOrDefault(s => s.Id == id);
            if (server == null)
            {
                return NotFound(new { error = "Server not found" });
            }

            if (server.Kind == ServerKind.Jellyfin)
            {
                return BadRequest(new { error = "A Jellyfin friend's sharing is controlled by their own server - see Friends/{id}/Sharing instead." });
            }

            var provider = _externalCatalogs.For(server);
            if (provider == null)
            {
                return BadRequest(new { error = $"This server kind ({server.Kind}) isn't supported." });
            }

            var libraries = await provider.GetAllLibrariesAsync(server, cancellationToken).ConfigureAwait(false);
            var allowed = server.AllowedExternalLibraryIds;
            var result = libraries.Select(lib => new
            {
                id = lib.Id,
                name = lib.Name,
                mediaType = lib.MediaType,
                // Null allow-list means "no restriction on record" (a server
                // configured before this existed) - see the field's doc comment.
                allowed = allowed == null || allowed.Contains(lib.Id)
            }).ToList();

            return Ok(result);
        }

        [HttpPost("Servers/{id}/AllowedLibraries")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult SetAllowedLibraries(string id, [FromBody] SetAllowedLibrariesBody body)
        {
            var config = Plugin.Instance?.Configuration;
            var server = config?.RemoteServers?.FirstOrDefault(s => s.Id == id);
            if (server == null)
            {
                return NotFound(new { error = "Server not found" });
            }

            if (server.Kind == ServerKind.Jellyfin)
            {
                return BadRequest(new { error = "A Jellyfin friend's sharing is controlled by their own server - see Friends/{id}/Sharing instead." });
            }

            server.AllowedExternalLibraryIds = body?.LibraryIds ?? new List<string>();
            Plugin.Instance?.SaveConfiguration();
            return Ok(new { success = true, allowedLibraryIds = server.AllowedExternalLibraryIds });
        }

        /// <summary>
        /// Admin-triggered: lists EVERY library/section a non-Jellyfin (Plex)
        /// server currently exposes - deliberately NOT filtered through this
        /// server's allow list, unlike <see cref="GetRemoteLibraries"/> (which
        /// routes through IExternalCatalogProvider.GetLibrariesAsync and only
        /// ever returns already-allowed libraries). Backs the Plex management
        /// card's library-visibility picker, which by definition needs to offer
        /// the currently-disallowed sections too - otherwise a library declined
        /// once could never be re-allowed from the UI.
        /// </summary>
        [HttpGet("Servers/{id}/ExternalLibraries")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> GetExternalLibraries(string id, CancellationToken cancellationToken)
        {
            var config = Plugin.Instance?.Configuration;
            var server = config?.RemoteServers?.FirstOrDefault(s => s.Id == id);
            if (server == null)
            {
                return NotFound(new { error = "Server not found" });
            }

            if (server.Kind == ServerKind.Jellyfin)
            {
                return BadRequest(new { error = "A Jellyfin friend's sharing is controlled by their own server - see Friends/{id}/Sharing instead." });
            }

            var provider = _externalCatalogs.For(server);
            if (provider == null)
            {
                return BadRequest(new { error = $"Unsupported server kind ({server.Kind})." });
            }

            var libraries = await provider.GetAllLibrariesAsync(server, cancellationToken).ConfigureAwait(false);
            return Ok(new
            {
                libraries = libraries.Select(l => new { id = l.Id, name = l.Name, mediaType = l.MediaType }),
                allowed = server.AllowedExternalLibraryIds ?? new List<string>()
            });
        }

        #endregion

        #region Streaming

        /// <summary>
        /// Proxy stream endpoint (Proxy mode). Streams the body through this server so
        /// the remote api_key never reaches clients. Anonymous because media players
        /// fetch media source URLs without Jellyfin auth headers; bounded by a
        /// cryptographic signature to one configured server, item, media kind,
        /// download purpose, and (for per-request paths) local user.
        /// </summary>
        [HttpGet("Stream")]
        [HttpHead("Stream")]
        [AllowAnonymous]
        public async Task<IActionResult> Stream(
            [FromQuery] string serverId,
            [FromQuery] string itemId,
            CancellationToken cancellationToken,
            [FromQuery] bool audio = false,
            [FromQuery] string? requestingUserId = null,
            [FromQuery] bool download = false,
            [FromQuery] bool auto = false,
            [FromQuery] string? fileName = null,
            [FromQuery] string? sig = null)
        {
            Response.Headers.CacheControl = "private, no-store";
            Response.Headers["Referrer-Policy"] = "no-referrer";
            if (!Guid.TryParse(itemId, out var itemGuid))
            {
                return BadRequest("Invalid item id");
            }

            // This endpoint has to remain anonymous because Jellyfin's ffmpeg
            // fetch does not forward the viewer's auth header. The URL itself is
            // therefore an item/user-scoped capability: changing the server, item,
            // media kind, download purpose, Auto-selection authority, or claimed
            // user invalidates it. A play signature must not authorize downloads
            // or switching to a sibling source.
            var revision = Request.Query["linkedRevision"].ToString();
            if ((revision.Length != 0 && (!ValidDigest(revision) || auto || download))
                || !_federationManager.ValidateProxySignature(serverId, itemGuid, audio, requestingUserId, sig, DateTimeOffset.UtcNow, download, auto, revision))
            {
                return StatusCode(StatusCodes.Status403Forbidden);
            }

            // Only disclose configured-server/cache membership after the caller
            // has demonstrated possession of a valid item capability.
            var server = Plugin.Instance?.Configuration?.RemoteServers?.FirstOrDefault(s => s.Id == serverId);
            if (server == null || !server.Enabled)
            {
                return StatusCode(StatusCodes.Status403Forbidden);
            }

            var cacheKey = _federationManager.Cache.TryGetLocalKeyForRemoteItem(serverId, itemGuid);
            var entry = cacheKey == null ? null : _federationManager.Cache.GetEntryByKey(cacheKey);
            if (entry == null || !entry.GetSourcesSnapshot().Any(source =>
                string.Equals(source.ServerId, serverId, StringComparison.OrdinalIgnoreCase)
                && source.RemoteItemId == itemGuid && (source.LinkedRevision ?? string.Empty) == revision))
            {
                return NotFound();
            }

            // A static item.Path cannot identify which local user Jellyfin's
            // transcoder is fetching for. It is only valid when every configured
            // user rule allows this exact item. Per-request provider URLs carry a
            // signed user id and are checked again by the stream handler below.
            if (string.IsNullOrEmpty(requestingUserId)
                && !RemoteAccessControlService.IsAllowedForEveryConfiguredUser(
                    server,
                    entry.MappingName,
                    itemGuid,
                    entry.Metadata.OfficialRating,
                    _cache))
            {
                return StatusCode(StatusCodes.Status403Forbidden);
            }

            // download=true is HMAC-bound (see ValidateProxySignature above). A
            // Content-Disposition header makes the browser save the file instead
            // of playing it inline. Header value is untrusted input, so strip
            // anything that could inject an extra header/response-split.
            if (download)
            {
                var safeName = string.IsNullOrWhiteSpace(fileName) ? "download" : fileName;
                safeName = safeName.Replace("\r", string.Empty).Replace("\n", string.Empty).Replace("\"", string.Empty);
                Response.Headers["Content-Disposition"] = $"attachment; filename=\"{safeName}\"";
            }

            await _streamHandler.HandleProxyAsync(serverId, itemId, Request, Response, cancellationToken, audio, requestingUserId, auto).ConfigureAwait(false);
            return new EmptyResult();
        }

        /// <summary>
        /// Where a viewer saves a friend's title to their device: Jellyfin's own
        /// <c>/Items/{id}/Download</c>, which <see cref="FederationDeviceDownloadFilter"/>
        /// answers for federated titles (straight from the friend when it can).
        /// The path is origin-relative and carries no credential; the caller adds
        /// its own Jellyfin auth as with any native download. Kept for older
        /// injected web clients. Honors the acting user's
        /// <c>EnableContentDownloading</c> policy, resolved from the session,
        /// never from a query string.
        /// </summary>
        [HttpGet("DownloadUrl/{localItemId}")]
        [Authorize]
        public async Task<IActionResult> GetDownloadUrl(string localItemId)
        {
            var user = await ResolveActingUserAsync().ConfigureAwait(false);
            if (user == null)
            {
                return Unauthorized();
            }

            if (!user.HasPermission(PermissionKind.EnableContentDownloading))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { success = false, message = "Downloading is turned off for your account." });
            }

            if (!Guid.TryParse(localItemId, out var itemGuid)
                || _libraryManager.GetItemById<MediaBrowser.Controller.Entities.BaseItem>(itemGuid, user) is not { } item
                || FederationLibraryManager.GetFederationKey(item) == null)
            {
                return BadRequest(new { success = false, message = "This item isn't streamed from a friend's server." });
            }

            if (_deviceDownloads == null || !_deviceDownloads.CanOffer(user, item))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { success = false, message = "This friend doesn't allow downloading this title." });
            }

            return Ok(new { success = true, message = "OK", url = $"/Items/{itemGuid:N}/Download", fileName = (string?)null });
        }

        /// <summary>
        /// Resolves the logged-in Jellyfin user from the current request session.
        /// Never reads a user id from the query string.
        /// </summary>
        private async Task<Jellyfin.Database.Implementations.Entities.User?> ResolveActingUserAsync()
        {
            var info = await _authorizationContext.GetAuthorizationInfo(HttpContext).ConfigureAwait(false);
            if (info?.User != null)
            {
                return info.User;
            }

            if (info == null || info.UserId == Guid.Empty)
            {
                return null;
            }

            return _userManager.GetUserById(info.UserId);
        }

        /// <summary>
        /// Server-to-server: a friend server asking us to mint a short-lived,
        /// single-item-scoped playback token, so its own users can Direct-mode-play
        /// an item of ours without ever seeing this server's own real api_key.
        /// Requires a valid federation token (see <see cref="FederationTokenAuth"/>)
        /// - a friend server calling on its own users' behalf, not this server's
        /// own admin. Also enforced here, not just in the Peer/* listing
        /// endpoints: sharing scope/excludes/per-remote-user rules could change
        /// between when a friend last synced this item and when it actually
        /// presses play, and a token, once minted, is usable on its own without
        /// going through those endpoints again.
        /// </summary>
        [HttpPost("PlaybackToken")]
        [AllowAnonymous]
        public async Task<IActionResult> IssuePlaybackToken([FromBody] IssuePlaybackTokenRequest? request)
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            // An entry whose FederationId was never captured (Companion friends
            // from 0.0.116, older friendships) otherwise minted every playback
            // token bound to an empty id - unresolvable at stream time, so the
            // friend browsed fine but every stream 403'd. Heal the entry here so
            // the token minted just below binds to something resolvable.
            _friends.EnsureFederationId(caller);

            // The batch form carries only ItemIds, so it must be handled before the
            // single ItemId is validated.
            var remoteUserId = RequestingRemoteUserId();
            if (request?.ItemIds is List<string> batchIds && batchIds.Count > 0)
            {
                return IssueImageTokenBatch(caller, remoteUserId, batchIds);
            }

            if (!Guid.TryParse(request?.ItemId, out var itemGuid))
            {
                return BadRequest(new { error = "Invalid item id" });
            }

            var lease = new FriendPrivacyLease(caller);
            LinkedCopy? linked = null;
            if (!_peerAccess.IsItemVisible(caller, remoteUserId, itemGuid) && (request?.Purpose is "Download" or "BulkDownload"
                || (linked = await ConfirmLinkedAsync(caller, remoteUserId, itemGuid, HttpContext.RequestAborted).ConfigureAwait(false)) == null))
            {
                return StatusCode(StatusCodes.Status403Forbidden);
            }

            if (!lease.Current()) return StatusCode(403);
            var purposeText = request?.Purpose;
            if (!string.IsNullOrEmpty(purposeText)
                && !string.Equals(purposeText, "Playback", StringComparison.Ordinal)
                && !string.Equals(purposeText, "Download", StringComparison.Ordinal)
                && !string.Equals(purposeText, "BulkDownload", StringComparison.Ordinal)
                && !string.Equals(purposeText, "Image", StringComparison.Ordinal))
            {
                return BadRequest(new { error = "Unknown token purpose." });
            }

            var purpose = purposeText switch
            {
                "Download" => FederationTokenPurpose.Download,
                "BulkDownload" => FederationTokenPurpose.BulkDownload,
                "Image" => FederationTokenPurpose.Image,
                _ => FederationTokenPurpose.Playback
            };

            if (purpose != FederationTokenPurpose.Playback
                && purpose != FederationTokenPurpose.Image
                && !_peerAccess.IsDownloadAllowedForRemoteUser(caller, remoteUserId))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    error = caller.AllowDownloads
                        ? "Downloading from this server is turned off for your account."
                        : "Downloads are not allowed for this friend."
                });
            }

            if (purpose == FederationTokenPurpose.BulkDownload
                && !_peerAccess.IsBulkDownloadAllowedForRemoteUser(caller, remoteUserId))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "Bulk downloads are not enabled for this friend." });
            }

            // A named viewer saving a title to their own device gets a personal
            // allowance; a download with no viewer is the friend's server
            // copying a title and keeps the small friend-wide limit.
            var viewerBound = !string.IsNullOrWhiteSpace(remoteUserId);
            if (purpose == FederationTokenPurpose.Download
                && !caller.AllowBulkDownloads
                && !(viewerBound
                    ? _playbackTokens.TryReserveViewerDownload(caller.FederationId, remoteUserId!, itemGuid.ToString("N"), out var retryAfter)
                    : _playbackTokens.TryReserveOrdinaryDownload(caller.FederationId, itemGuid.ToString("N"), out retryAfter)))
            {
                var retrySeconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
                Response.Headers.RetryAfter = retrySeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return StatusCode(StatusCodes.Status429TooManyRequests, new
                {
                    error = viewerBound
                        ? "You've reached this friend's download limit for the hour. Try again later."
                        : "This friend has reached the small-download limit. Enable bulk downloads to allow a larger pull, or try again later.",
                    retryAfterSeconds = retrySeconds
                });
            }

            if (!_playbackTokens.TryIssueWithExpiry(itemGuid.ToString("N"), caller.FederationId, purpose, remoteUserId, out var token, out var mintRetryAfter, out var expiresUtc, linked?.Scope))
            {
                var retrySeconds = Math.Max(1, (int)Math.Ceiling(mintRetryAfter.TotalSeconds));
                Response.Headers.RetryAfter = retrySeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return StatusCode(StatusCodes.Status429TooManyRequests, new { error = "Too many new playback tokens. Try again later.", retryAfterSeconds = retrySeconds });
            }

            if (linked != null)
            {
                // This capability opens only the checked original or artwork,
                // never the native conversion gateway or the download routes.
                return Ok(new { token, expiresUtc,
                    purpose = purpose.ToString(), linkedOriginal = true, linkedRevision = linked.Revision, remoteTranscode = false });
            }

            // Peer/Play requires a reciprocal Jellyfin friend, even for copy or sound-only plays.
            var peerPlay = purpose == FederationTokenPurpose.Playback && caller.Kind == ServerKind.Jellyfin && !string.IsNullOrEmpty(caller.ApiKey);
            return Ok(new
            {
                token,
                expiresUtc,
                purpose = purpose.ToString(),

                // Tells the friend DirectStream?download=true names the file
                // itself (Content-Disposition), so a viewer can be sent here
                // directly. Older friends ignore it.
                deviceDownload = purpose == FederationTokenPurpose.Download,

                // Tells the friend this token also opens Peer/Play (remote
                // transcode) for this item. Older friends ignore it.
                remoteTranscode = peerPlay
                    && caller.AllowRemoteTranscode
                    && Services.TranscodePolicy.FriendsMayConvertHere(Plugin.Instance?.Configuration),

                // Tells the friend a repeated segment request joins the running
                // one here instead of restarting the conversion, so it may ask
                // for the first segment early to start conversion sooner.
                sharedSegments = peerPlay,

                // Tells the friend this gateway gives each quality level its own
                // conversion (Services.HlsQualityLadder), so it may add lower levels
                // to the playlist. Older friends ignore it.
                qualityLadder = peerPlay,

                // Tells the friend this token opens Peer/Play for the title's
                // subtitles and subtitle fonts whether or not this server converts
                // video for them: a separate subtitle file exists only here.
                subtitles = peerPlay,

                // Tells the friend this token opens Peer/Play for a copy play
                // (Services.CopyPlay): the title as a streaming playlist with
                // picture and sound copied, whether or not this server converts.
                copyPlay = peerPlay,

                // Tells the friend this server also re-encodes just the sound of a
                // copy play when its device plays none of the file's tracks (the
                // picture stays a copy). Only when the admin allowed it.
                soundOnly = peerPlay
                    && Plugin.Instance?.Configuration?.AllowSoundOnlyConversion == true
            });
        }

        /// <summary>
        /// Batch half of <see cref="IssuePlaybackToken"/> for the Browse grid's
        /// cover art: mints one Image-purpose token per requested item in a
        /// single WAN round trip instead of one round trip per poster. Only
        /// Image purpose is honored here - playback/download tokens are never
        /// batch-minted, and every id is visibility-checked exactly as the
        /// single-item path checks it. Unknown/invisible ids come back with a
        /// null token rather than failing the whole batch, so one unshared
        /// item never blocks the other 59 posters.
        /// </summary>
        private IActionResult IssueImageTokenBatch(RemoteServer caller, string? remoteUserId, List<string> itemIds)
        {
            var distinct = itemIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(200)
                .ToList();
            if (distinct.Count == 0)
            {
                return BadRequest(new { error = "Invalid item id" });
            }

            DateTime? expiresUtc = null;
            var lease = new FriendPrivacyLease(caller);
            var tokens = new List<object>(distinct.Count);
            foreach (var rawId in distinct)
            {
                LinkedCopy? linked = null;
                if (!Guid.TryParse(rawId, out var itemGuid)
                    || (!_peerAccess.IsItemVisible(caller, remoteUserId, itemGuid) && (linked = LinkedSource(caller, remoteUserId, itemGuid)) == null))
                {
                    tokens.Add(new { itemId = rawId, token = (string?)null });
                    continue;
                }

                if (!_playbackTokens.TryIssueWithExpiry(itemGuid.ToString("N"), caller.FederationId, FederationTokenPurpose.Image, remoteUserId, out var token, out _, out var expiry, linked?.Scope))
                {
                    return StatusCode(StatusCodes.Status429TooManyRequests, new { error = "Too many new image tokens. Try again later." });
                }

                // Older clients use one expiry for the entire page, including
                // grants already issued during an earlier visit.
                if (expiresUtc == null || expiry < expiresUtc) expiresUtc = expiry;
                tokens.Add(new { itemId = itemGuid.ToString("N"), token });
            }

            if (!lease.Current()) return StatusCode(403);
            return Ok(new { tokens, expiresUtc, purpose = FederationTokenPurpose.Image.ToString() });
        }

        /// <summary>
        /// Server-to-server: a friend server registering one of its own local
        /// users the moment that user actually starts playing something, in
        /// exchange for a per-user streaming session token (see
        /// <see cref="FederationUserSessionTokenService"/>). This is the second
        /// credential tier alongside the federation token
        /// (<see cref="FederationTokenAuth"/>): the federation token proves "this
        /// is friend X" and is used for browsing/admin-ish calls, but is never
        /// itself accepted by <see cref="DirectStream"/> or <see cref="DirectImage"/>.
        /// Client-visible Direct-mode Paths use item-scoped playback tokens;
        /// session tokens minted here may still be used on server-side DirectStream
        /// relays that never reach a browser. Requires a valid federation token
        /// to call (a friend registering on its own users' behalf), same as
        /// <see cref="IssuePlaybackToken"/>. A user this friend's admin has fully
        /// blocked via a <see cref="RemoteUserAccessRule"/> is rejected at
        /// registration time, before any session token is ever handed out for
        /// them - later, per-item visibility is still re-checked at every actual
        /// stream request, since a rule can change during a session's lifetime.
        /// </summary>
        [HttpPost("RegisterUserSession")]
        [AllowAnonymous]
        public IActionResult RegisterUserSession([FromBody] RegisterUserSessionRequest? request)
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            if (string.IsNullOrWhiteSpace(request?.RemoteUserId) || request.RemoteUserId.Length > 128)
            {
                return BadRequest(new { error = "A valid remote user id is required" });
            }

            // Same missing-FederationId heal as IssuePlaybackToken: a session
            // token bound to an empty id could never be re-resolved at stream
            // time, leaving every user of such a friend unable to play anything.
            _friends.EnsureFederationId(caller);

            // Registration has no real item to evaluate. Only the item-independent
            // Blocked rule belongs here; narrower rules are checked at stream time.
            if (IsRemoteUserBlocked(caller, request.RemoteUserId))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "This user is blocked by the server admin" });
            }

            var token = _userSessionTokens.Issue(caller.FederationId, request.RemoteUserId);
            return Ok(new { token, expiresUtc = DateTime.UtcNow.AddHours(6) });
        }

        internal static bool IsRemoteUserBlocked(RemoteServer caller, string remoteUserId)
            => caller.RemoteUserAccessRules?.Any(r =>
                string.Equals(r.RemoteUserId, remoteUserId, StringComparison.OrdinalIgnoreCase)
                && r.Mode == RemoteUserAccessMode.Blocked) == true;

        /// <summary>
        /// Whether <paramref name="token"/> authorizes streaming <paramref name="itemGuid"/>
        /// right now - either an item-scoped <see cref="FederationPlaybackTokenService"/>
        /// token (the original, still-supported mechanism: mint-then-play, one
        /// token per item), or a <see cref="FederationUserSessionTokenService"/>
        /// per-user session token, re-checked against
        /// <see cref="FederationPeerAccessService.IsItemVisible(Configuration.RemoteServer, string?, Guid)"/>
        /// for this specific item at this specific moment - a session token only
        /// proves "this user wasn't blocked when they started watching", not that
        /// every item they might request with it stays visible for the session's
        /// whole 6-hour lifetime.
        /// </summary>
        private bool IsStreamTokenAuthorized(string? token, Guid itemGuid, bool download, string? mediaSourceId, bool conversion)
        {
            // Companion's inbound-only grant covers originals, not conversions.
            // Capped video requires the same mutual access as Peer/Play for either token tier.
            bool AuthorizePlayback(RemoteServer friend, string? viewer) => conversion
                ? _peerAccess.AuthorizeNative(friend, viewer, itemGuid, FriendAccessPurpose.Playback, mediaSourceId)
                : _peerAccess.AuthorizeIssuedMedia(friend, viewer, itemGuid, mediaSourceId);

            if (_playbackTokens.TryValidate(token, itemGuid.ToString("N"), out var ownerFederationId, out var purpose, out var remoteUserId))
            {
                // The friendship that minted this token must still exist. An
                // item-scoped token used to keep working for up to 24 hours after
                // an unfriend/server removal because nothing here ever re-resolved
                // which friend the mint came from - binding the federation id at
                // mint time (see IssuePlaybackToken) makes removal revoke it
                // instantly instead.
                var owner = _friends.FindByFederationId(ownerFederationId);
                if (owner == null || !IsLinkFriendOrNotLinked(owner))
                {
                    return false;
                }

                if (!FederationPlaybackTokenService.AllowsDirectStream(purpose, download))
                {
                    return false;
                }

                if (!download) return AuthorizePlayback(owner, remoteUserId);

                var use = purpose == FederationTokenPurpose.BulkDownload ? FriendAccessPurpose.Replica : FriendAccessPurpose.Download;
                return _peerAccess.AuthorizeNative(owner, remoteUserId, itemGuid, use, mediaSourceId);
            }

            if (!download && _userSessionTokens.TryValidate(token, out var federationId, out var sessionRemoteUserId))
            {
                var server = _friends.FindByFederationId(federationId);
                if (server != null && IsLinkFriendOrNotLinked(server) && AuthorizePlayback(server, sessionRemoteUserId))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Image counterpart of <see cref="IsStreamTokenAuthorized"/>: only an
        /// item-scoped Image-purpose token is accepted. Playback and session
        /// tokens are rejected so a poster URL cannot fetch the media file, and
        /// a stream URL cannot be reused as artwork.
        /// </summary>
        private bool IsImageTokenAuthorized(string? token, Guid itemGuid)
        {
            if (!_playbackTokens.TryValidate(token, itemGuid.ToString("N"), out var ownerFederationId, out var purpose, out var remoteUserId))
            {
                return false;
            }

            if (!FederationPlaybackTokenService.AllowsDirectImage(purpose))
            {
                return false;
            }

            var owner = _friends.FindByFederationId(ownerFederationId);
            return owner != null && IsLinkFriendOrNotLinked(owner) && _peerAccess.AuthorizeIssuedMedia(owner, remoteUserId, itemGuid);
        }

        /// <summary>
        /// Over a paired friend's link, an item token must belong to that friend (the
        /// forwarder vouches for which link a request came over).
        /// </summary>
        private bool IsLinkFriendOrNotLinked(RemoteServer owner)
        {
            var linked = Services.Pairing.PairedLinkContext.FriendId(Request);
            return owner.Enabled && (linked == null || string.Equals(owner.Id, linked, StringComparison.Ordinal));
        }

        /// <summary>
        /// Direct-mode's token-gated relay gateway: a friend's client fetches media
        /// straight from here rather than being handed this server's real api_key
        /// (see <see cref="FederationPlaybackTokenService"/> and
        /// <see cref="Services.FederationMediaSourceProvider"/> for the full
        /// rationale). Anonymous for the same reason as <see cref="Stream"/> - media
        /// players fetch media URLs without Jellyfin auth headers - but bounded to a
        /// short-lived token minted for exactly this item, not a standing credential.
        /// Optional <c>capMbps</c>/<c>maxHeight</c> come from the viewing peer's
        /// <see cref="Services.WanBandwidthMonitor.GetEffectiveCapMbps"/> so a WAN
        /// link requests a lower-bitrate transcode; LAN/uncapped stays Static=true.
        /// </summary>
        [HttpGet("DirectStream/{itemId}")]
        [HttpHead("DirectStream/{itemId}")]
        [AllowAnonymous]
        public async Task<IActionResult> DirectStream(
            string itemId,
            [FromQuery] string token,
            CancellationToken cancellationToken,
            [FromQuery] bool audio = false,
            [FromQuery] bool download = false,
            [FromQuery] int? capMbps = null,
            [FromQuery] int maxHeight = 0,
            [FromQuery] string? mediaSourceId = null)
        {
            Response.Headers.CacheControl = "private, no-store";
            Response.Headers["Referrer-Policy"] = "no-referrer";
            if (!Guid.TryParse(itemId, out var itemGuid))
            {
                return BadRequest("Invalid item id");
            }

            var appliedCap = audio || download ? null : capMbps;
            bool Authorized() => IsStreamTokenAuthorized(token, itemGuid, download, mediaSourceId, conversion: appliedCap is > 0);
            LinkedCopy? linked = null;
            if (!Authorized())
            {
                if (download || !IsLinkedPlaybackToken(token, itemGuid, out var scope)
                    || ResolveStreamFriend(token, itemGuid, out var user) is not { } recipient
                    || (linked = await ConfirmLinkedAsync(recipient, user, itemGuid, cancellationToken).ConfigureAwait(false)) == null
                    || linked.Scope != scope)
                {
                    return StatusCode(StatusCodes.Status403Forbidden);
                }
            }

            if (download)
            {
                // A viewer's app or browser may be sent here directly to save the
                // file; name it like Jellyfin's own download does.
                Response.Headers.ContentDisposition = DeviceDownload.AttachmentHeader(
                    DeviceDownload.OwnerFileName(_libraryManager.GetItemById(itemGuid)));
                Response.Headers.CacheControl = "private, no-store";
            }

            // Per-friend limits (owner side): the stream count (a download is not a
            // stream) and the monthly data cap, which every byte below is booked to.
            var limited = ResolveStreamFriend(token, itemGuid, out var limitRemoteUserId);
            using var streamLease = limited == null || download || _limits == null
                ? null
                : _limits.TryOpenStream(limited.FederationId, "d:" + itemGuid.ToString("N") + ":" + limitRemoteUserId, limited.MaxConcurrentStreams);
            if (limited != null && _limits != null)
            {
                if (!download && streamLease == null)
                {
                    return await RefuseForLimitAsync(limited, FriendDataLimits.StreamLimitReason).ConfigureAwait(false);
                }

                if (_limits.IsOverCap(limited.FederationId, FriendDataLimits.CapBytes(limited.MonthlyDataCapGb)))
                {
                    return await RefuseForLimitAsync(limited, FriendDataLimits.DataLimitReason).ConfigureAwait(false);
                }
            }

            if (linked != null)
            {
                if (limited == null || !StillLinked(limited, limitRemoteUserId, linked)) return StatusCode(403);
                if (capMbps is > 0 || (!string.IsNullOrEmpty(mediaSourceId) && (!Guid.TryParse(mediaSourceId, out var selected) || selected != itemGuid)))
                    return Conflict("A linked original must be requested as stored.");
                var url = await LinkedUrlAsync(limited, limitRemoteUserId, linked, false, cancellationToken).ConfigureAwait(false);
                if (url == null) return StatusCode(403);
                if (HttpMethods.IsGet(Request.Method) && Guid.TryParse(limitRemoteUserId, out var viewer))
                {
                    Response.OnStarting(() =>
                    {
                        if (Response.StatusCode is 200 or 206 && Response.ContentLength != 0)
                            ViewerPins.Opened(limited.Id, viewer, itemGuid, linked.Scope);
                        return Task.CompletedTask;
                    });
                }
                await RelayWithDataLimitAsync(limited, cancellationToken, ct => _streamHandler.HandleDirectGatewayAsync(
                    url + (audio ? "&audio=true" : string.Empty), Request, Response, ct),
                    () => IsLinkedPlaybackToken(token, itemGuid, out var live) && live == linked.Scope
                        && StillLinked(limited, limitRemoteUserId, linked), linkedOrigin: linked.Owner).ConfigureAwait(false);
                return new EmptyResult();
            }

            if (appliedCap is > 0 && (limited?.AllowRemoteTranscode != true
                || !Services.TranscodePolicy.FriendsMayConvertHere(Plugin.Instance?.Configuration)))
            {
                // An older receiver may still expect a capped H.264 representation.
                // Serving the original under that description can break its player.
                return Conflict("Conversion is disabled for this friend. Request the original file.");
            }

            PlaybackCacheProtocol.Owner? cacheOwner = null;
            if (!download && !audio && appliedCap is not > 0 && mediaSourceId == null
                && CheckPlaybackCacheOwner(limited, itemGuid, token, limitRemoteUserId, out cacheOwner) is int failure)
                return StatusCode(failure);
            if (!download && !audio && cacheOwner == null && !string.IsNullOrEmpty(limitRemoteUserId))
                _bandwidthMonitor?.Playback.Playing();
            // Only an admin-installed node can opt in. All existing grants,
            // limits and edition checks run first. Keep every linked route
            // and all conversion, download and proxy traffic on its normal path.
            if (Plugin.Instance?.Configuration.UseOriginalVideoNode == true
                && !download && !audio && appliedCap is not > 0 && maxHeight == 0 && cacheOwner == null
                && limited != null && _limits != null && OriginalDelivery.Allowed(limited)
                && (string.IsNullOrEmpty(mediaSourceId) || (Guid.TryParse(mediaSourceId, out var selectedFile) && selectedFile == itemGuid))
                && Guid.TryParse(limitRemoteUserId, out var directViewer) && directViewer != Guid.Empty
                && OriginalDelivery.Resolve(HttpContext) is { } node
                && OriginalDelivery.PlayerRequest(Request)
                && _libraryManager.GetItemById(itemGuid) is MediaBrowser.Controller.Entities.Video video
                && video.Id == itemGuid && video.Path is { Length: > 0 } originalPath
                && video.Size is > 0 && FederationLibraryManager.GetFederationKey(video) == null)
            {
                var proof = new FriendPrivacyLease(limited);
                var size = video.Size.Value;
                var fileDate = video.DateModified;
                var announced = false;
                var pairing = BorrowedViewer.Link(limited);
                bool Current() => Plugin.Instance?.Configuration.UseOriginalVideoNode == true
                    && proof.Current() && OriginalDelivery.Allowed(limited) && Authorized()
                    && _libraryManager.GetItemById(itemGuid) is { } file && file.Id == itemGuid
                    && file.Path == originalPath && file.Size == size && file.DateModified == fileDate;
                void Count(long bytes)
                {
                    _limits.Reserve(limited.FederationId, bytes, 0);
                    if (!announced && _remoteViewers != null && Plugin.Instance?.Configuration.ShowFriendsViewers == true)
                    {
                        announced = true;
                        _remoteViewers.OriginalOpened(pairing, BorrowedViewer.Proof(token, itemGuid, directViewer), itemGuid, directViewer);
                    }
                }

                if (await OriginalDelivery.TryAsync(HttpContext, node, originalPath, size, Current, Count, _logger).ConfigureAwait(false))
                    return new EmptyResult();
                if (!Current()) return StatusCode(StatusCodes.Status403Forbidden);
            }

            var internalRelayKey = await _friends.GetOrCreateInternalRelayApiKeyAsync().ConfigureAwait(false);
            try { if (cacheOwner != null && !cacheOwner.Authorized()) return StatusCode(403); }
            catch (PlaybackCache.RevokedException revoked) { return StatusCode(revoked.Status); }
            var localUrl = _federationManager.GetInternalPlaybackBaseUrl();
            var loopbackUrl = FederationLibraryManager.BuildDirectGatewayLoopbackUrl(localUrl, itemGuid, audio, appliedCap, maxHeight, mediaSourceId);
            ObserveBorrowedOriginal(limited, itemGuid, token, limitRemoteUserId, download, appliedCap, mediaSourceId);

            var original = !download && appliedCap is not > 0 ? OriginalFileInfo(itemGuid, mediaSourceId, token) : default;
            await RelayWithDataLimitAsync(limited, cancellationToken, ct =>
                !download && appliedCap is not > 0
                    ? _streamHandler.HandleOriginalMediaGatewayAsync(loopbackUrl, Request, Response, ct, internalRelayKey,
                        original.Bitrate, audio ? OriginalMediaKind.Audio : OriginalMediaKind.Video, cacheOwner, original.Stamp,
                        () => OriginalFileInfo(itemGuid, mediaSourceId, token).Stamp)
                    : _streamHandler.HandleDirectGatewayAsync(loopbackUrl, Request, Response, ct, internalRelayKey),
                Authorized).ConfigureAwait(false);
            return new EmptyResult();
        }

        private (int? Bitrate, string? Stamp) OriginalFileInfo(Guid itemId, string? mediaSourceId, string grant)
        {
            // A selected alternate edition has its own Jellyfin item and bitrate.
            // Non-library media-source IDs use the upload-only estimate.
            if (!string.IsNullOrWhiteSpace(mediaSourceId) && !Guid.TryParse(mediaSourceId, out itemId))
                return default;

            var file = _libraryManager.GetItemById(itemId);
            if (file == null || file.Id != itemId) return default;
            // Scope the opaque change signal to this grant and the exact
            // selected file. No filename, grant or persistent ID is disclosed.
            var stamp = file.DateModified == default || file.Size is not > 0 ? null
                : PlaybackCacheProtocol.Digest(FormattableString.Invariant($"{grant}\n{itemId:N}\n{file.Path}\n{file.Size}\n{file.DateModified.Ticks}"));
            return (file.TotalBitrate, stamp);
        }

        /// <summary>
        /// The friend a DirectStream token was minted for (already validated by
        /// <see cref="IsStreamTokenAuthorized"/>), or null when it can't be told.
        /// </summary>
        private RemoteServer? ResolveStreamFriend(string? token, Guid itemGuid, out string? remoteUserId)
        {
            remoteUserId = null;
            RemoteServer? friend = null;
            if (_playbackTokens.TryReadScope(token, itemGuid.ToString("N"), out var ownerId, out _, out remoteUserId, out _))
            {
                friend = _friends.FindByFederationId(ownerId);
            }
            else if (_userSessionTokens.TryValidate(token, out var sessionOwnerId, out var sessionUser))
            {
                remoteUserId = sessionUser;
                friend = _friends.FindByFederationId(sessionOwnerId);
            }

            return friend != null && IsLinkFriendOrNotLinked(friend) ? friend : null;
        }

        /// <summary>Answers 429 with the machine-readable reason, and logs it for the admin.</summary>
        private async Task<IActionResult> RefuseForLimitAsync(RemoteServer friend, string reason)
        {
            _logger.LogInformation(
                "[Federation] Refused {Friend}: {Reason} (data {UsedGb:F1} of {CapGb} GB this month, streams {Streams} of {MaxStreams})",
                friend.Name,
                reason,
                (_limits?.UsedThisMonth(friend.FederationId) ?? 0) / (double)FriendDataLimits.BytesPerGb,
                friend.MonthlyDataCapGb,
                _limits?.ActiveStreams(friend.FederationId) ?? 0,
                friend.MaxConcurrentStreams);
            Services.FederationRemoteTranscodeGateway.ApplyCors(HttpContext);
            await FriendDataLimits.WriteRefusalAsync(Response, reason, DateTime.UtcNow).ConfigureAwait(false);
            return new EmptyResult();
        }

        /// <summary>
        /// Runs a relay that writes media to <see cref="Response"/> with every byte
        /// booked against the friend's monthly cap. Hitting the cap mid-stream
        /// stops the relay (it is cancelled, not retried) and drops the connection,
        /// so what the friend received never exceeds the cap.
        /// </summary>
        internal async Task RelayWithDataLimitAsync(RemoteServer? friend, CancellationToken cancellationToken,
            Func<CancellationToken, Task> relay, Func<bool> authorized, bool image = false, RemoteServer? linkedOrigin = null)
        {
            if (friend == null || _limits == null || !authorized())
            {
                Response.StatusCode = 403;
                return;
            }

            // Check the first downstream write after fetching upstream, every
            // policy change and deadline, and periodically during long transfers.
            // Do not query the library database on every video buffer.
            var revoked = false;
            var next = DateTime.MinValue;
            FriendPrivacyLease? lease = null;
            var originLease = linkedOrigin == null ? null : new FriendPrivacyLease(linkedOrigin);
            bool CheckWrite()
            {
                var now = DateTime.UtcNow;
                if (originLease?.Current() == false)
                {
                    revoked = true;
                    return false;
                }
                if (now < next && lease?.Current() == true) return true;
                var current = Plugin.Instance?.Configuration.RemoteServers.FirstOrDefault(s => s.Id == friend.Id);
                if (current != null && FriendPrivacyPolicy.Active(current))
                {
                    lease = new FriendPrivacyLease(current);
                    next = now.AddSeconds(2);
                    if (authorized() && lease.Current()) return true;
                }

                revoked = true;
                return false;
            }

            using var limitReached = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var original = Response.Body;
            Response.Body = image ? FriendDataLimits.GuardImage(original, limitReached, CheckWrite)
                : _limits.Meter(original, friend.FederationId, FriendDataLimits.CapBytes(friend.MonthlyDataCapGb), limitReached, CheckWrite);
            try
            {
                await relay(limitReached.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (limitReached.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
            }
            finally
            {
                Response.Body = original;
            }

            if (revoked)
            {
                if (Response.HasStarted) HttpContext.Abort();
                else { Response.Clear(); Response.StatusCode = 403; }
                return;
            }

            if (limitReached.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogInformation("[Federation] Stopped a transfer to {Friend}: their monthly data limit of {CapGb} GB is reached", friend.Name, friend.MonthlyDataCapGb);
                if (Response.HasStarted)
                {
                    HttpContext.Abort();
                }
                else
                {
                    await FriendDataLimits.WriteRefusalAsync(Response, FriendDataLimits.DataLimitReason, DateTime.UtcNow).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Remote-transcode gateway (owner side): a friend's player fetches the
        /// native HLS playlist/segments, progressive stream, subtitles or fonts of
        /// one of our items from here, so conversion runs on this server (its GPU,
        /// its copy of the file) and the bytes skip the friend's server entirely.
        /// The friend's server negotiated the request and the viewer stays signed
        /// in there. <paramref name="token"/> is the item-scoped Playback token the
        /// friend already holds for Direct play; every request re-checks it, the
        /// friendship, this friend's transcode permission and current sharing for
        /// that viewer, and only <see cref="RemoteMediaPath"/> shapes for exactly
        /// that item are served.
        /// </summary>
        [HttpGet("Peer/Play/{token}/{**nativePath}")]
        [HttpHead("Peer/Play/{token}/{**nativePath}")]
        [AllowAnonymous]
        public async Task<IActionResult> RemoteTranscodeGateway(string token, string nativePath, CancellationToken cancellationToken)
        {
            if (!RemoteMediaPath.TryParse(nativePath, out var path) || path == null)
            {
                return NotFound();
            }

            var config = Plugin.Instance?.Configuration;
            // A playlist is served to anyone who may play the title. Where this
            // server does not convert for that friend, it is answered as a copy
            // play: the request is rewritten so no encoder can start.
            string? viewer;
            var selected = Request.Query["MediaSourceId"];
            var selectedSource = path.MediaSourceId?.ToString("N") ?? selected.FirstOrDefault();
            RemoteServer? ResolveSource()
            {
                var friend = ResolveRemoteTranscodeFriend(token, path.ItemId, out viewer, path.IsSubtitleOrFont || path.IsPlaylistOrSegment);
                if (friend == null || selected.Count > 1 || (selected.Count == 1
                    && (!Guid.TryParse(selected[0], out var queryId) || (path.MediaSourceId.HasValue && path.MediaSourceId != queryId)))) return null;
                return _peerAccess.SourceVisible(friend, viewer, path.ItemId, selectedSource) ? friend : null;
            }

            var owner = ResolveSource();
            var copyOnly = owner != null
                && path.IsPlaylistOrSegment
                && !(owner.AllowRemoteTranscode && Services.TranscodePolicy.FriendsMayConvertHere(config));
            // Where this server may re-encode sound alone, a copy play whose device
            // plays none of the file's sound tracks is answered with the picture
            // copied and only the sound encoded. The picture is never encoded.
            var soundOnly = copyOnly && config?.AllowSoundOnlyConversion == true;
            if (copyOnly && !Services.CopyPlay.OwnerAccepts(Request.Query, _libraryManager.GetItemById(path.MediaSourceId ?? path.ItemId)?.GetMediaStreams(), soundOnly))
            {
                // It needs an encoder and this server runs none for this friend:
                // refused as it always was, so the friend's server deals with it.
                owner = null;
            }

            if (owner == null)
            {
                Services.FederationRemoteTranscodeGateway.ApplyCors(HttpContext);
                return StatusCode(StatusCodes.Status403Forbidden);
            }

            // Per-friend limits first (a play is one stream however many segment or
            // range requests it makes: keyed by its PlaySessionId), then the global
            // per-friend conversion limit below. A request without a PlaySessionId is
            // counted under item + device, so leaving it out can't slip past either.
            var limit = config?.MaxRemoteTranscodesPerFriend ?? 0;
            var deviceId = RemoteMediaPath.QueryValue(Request.Query, "DeviceId");
            var anyLimit = limit > 0 || owner.MaxConcurrentStreams > 0 ? 1 : 0;
            var playSessionId = RemoteMediaPath.SessionKeyForLimit(RemoteMediaPath.QueryValue(Request.Query, "PlaySessionId"), deviceId, path.ItemId, anyLimit);
            using var streamLease = _limits == null || string.IsNullOrEmpty(playSessionId)
                ? null
                : _limits.TryOpenStream(owner.FederationId, "p:" + playSessionId, owner.MaxConcurrentStreams, enforce: path.StartsWork && path.Kind != RemoteMediaKind.HlsSegment);
            if (_limits != null)
            {
                if (!string.IsNullOrEmpty(playSessionId) && streamLease == null)
                {
                    return await RefuseForLimitAsync(owner, FriendDataLimits.StreamLimitReason).ConfigureAwait(false);
                }

                if (_limits.IsOverCap(owner.FederationId, FriendDataLimits.CapBytes(owner.MonthlyDataCapGb)))
                {
                    if (streamLease is { Created: true })
                    {
                        _limits.ForgetStream(owner.FederationId, "p:" + playSessionId);
                    }

                    return await RefuseForLimitAsync(owner, FriendDataLimits.DataLimitReason).ConfigureAwait(false);
                }
            }

            if (path.StartsWork)
            {
                if (!string.IsNullOrEmpty(playSessionId)
                    && !_remoteTranscodeSessions.TryTouch(owner.FederationId, playSessionId, deviceId, copyOnly ? 0 : limit, path.ItemId, viewer, selectedSource))
                {
                    if (streamLease is { Created: true })
                    {
                        _limits?.ForgetStream(owner.FederationId, "p:" + playSessionId);
                    }

                    _logger.LogInformation("[Federation] Remote transcode for {Friend} refused: their limit of {Limit} at once is reached", owner.Name, config?.MaxRemoteTranscodesPerFriend);
                    Services.FederationRemoteTranscodeGateway.ApplyCors(HttpContext);
                    return StatusCode(StatusCodes.Status429TooManyRequests);
                }
            }

            var internalRelayKey = await _friends.GetOrCreateInternalRelayApiKeyAsync().ConfigureAwait(false);
            var internalUserId = path.Kind == RemoteMediaKind.UniversalAudio ? ResolveInternalQueryUserId() : null;
            if (path.Kind == RemoteMediaKind.UniversalAudio && internalUserId == null)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "No local user available to serve this request" });
            }

            await RelayWithDataLimitAsync(owner, cancellationToken, ct => _remoteTranscodeGateway.RelayAsync(HttpContext, path, token, internalRelayKey, _federationManager.GetInternalPlaybackBaseUrl(), internalUserId, ct, copyOnly, soundOnly),
                () => ResolveSource() != null).ConfigureAwait(false);
            return new EmptyResult();
        }

        /// <summary>
        /// Server-to-server: the conversion (ffmpeg) log of a play this server is
        /// converting, or converted, for the calling friend's viewer, so the
        /// friend's admin sees it in their own logs like a conversion done there.
        /// Only sessions that friend started through the gateway; keys and tokens
        /// are blanked. 204 while there is no log yet; 404 when this server's
        /// admin turned sharing logs off (or an older friend asks something else).
        /// </summary>
        [HttpGet("Peer/PlayLog")]
        [AllowAnonymous]
        public IActionResult GetRemoteTranscodeLog([FromQuery] string? playSessionId)
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            if (Plugin.Instance?.Configuration?.ShareConversionLogsWithFriends == false
                || string.IsNullOrWhiteSpace(playSessionId)
                || playSessionId.Length > 128
                || !_remoteTranscodeSessions.TryGetForLog(caller.FederationId, playSessionId, out var itemId, out var startedUtc, out var viewer, out var source)
                || !_peerAccess.AuthorizeNative(caller, viewer, itemId, FriendAccessPurpose.Playback, source))
            {
                return NotFound();
            }

            var paths = HttpContext.RequestServices.GetService(typeof(MediaBrowser.Common.Configuration.IApplicationPaths)) as MediaBrowser.Common.Configuration.IApplicationPaths;
            var lease = new FriendPrivacyLease(caller);
            var text = FriendConversionLogs.Collect(paths?.LogDirectoryPath ?? string.Empty, itemId, startedUtc);
            Response.Headers.CacheControl = "private, no-store";
            if (!lease.Current() || Plugin.Instance?.Configuration.ShareConversionLogsWithFriends != true) return NotFound();
            return text == null ? NoContent() : Content(text, "text/plain; charset=utf-8");
        }

        /// <summary>CORS preflight for <see cref="RemoteTranscodeGateway"/>.</summary>
        [HttpOptions("Peer/Play/{token}/{**nativePath}")]
        [AllowAnonymous]
        public IActionResult RemoteTranscodeGatewayPreflight(string token, string nativePath)
        {
            Services.FederationRemoteTranscodeGateway.ApplyCors(HttpContext);
            return NoContent();
        }

        /// <summary>
        /// Server-to-server: the friend's server relays its viewer's pause pings and
        /// stop for a session converted here. Pings keep a paused HLS job alive (it
        /// is killed 60 s after the last request otherwise, and resume would restart
        /// it); stop frees the GPU immediately instead of after that timeout. Only
        /// sessions this friend started through the gateway are touched.
        /// </summary>
        [HttpPost("Peer/PlayControl")]
        [AllowAnonymous]
        public async Task<IActionResult> RemoteTranscodeControl([FromBody] RemoteTranscodeControlRequest? request)
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            if (string.IsNullOrWhiteSpace(request?.PlaySessionId) || request.PlaySessionId.Length > 128)
            {
                return BadRequest();
            }

            var transcodes = HttpContext.RequestServices.GetService(typeof(MediaBrowser.Controller.MediaEncoding.ITranscodeManager)) as MediaBrowser.Controller.MediaEncoding.ITranscodeManager;
            if (string.Equals(request.Action, "stop", StringComparison.OrdinalIgnoreCase))
            {
                _limits?.ForgetStream(caller.FederationId, "p:" + request.PlaySessionId);
                if (!_remoteTranscodeSessions.TryEnd(caller.FederationId, request.PlaySessionId, out var deviceId))
                {
                    return NoContent();
                }

                if (transcodes != null)
                {
                    await transcodes.KillTranscodingJobs(deviceId ?? string.Empty, request.PlaySessionId, _ => true).ConfigureAwait(false);
                }

                return NoContent();
            }

            _limits?.TouchStream(caller.FederationId, "p:" + request.PlaySessionId);
            if (_remoteTranscodeSessions.TryPing(caller.FederationId, request.PlaySessionId))
            {
                transcodes?.PingTranscodingJob(request.PlaySessionId, request.IsPaused);
            }

            return NoContent();
        }

        /// <summary>
        /// The friend a remote-transcode request is made for, or null when it must
        /// be refused: the token must be a Playback token for exactly this item,
        /// the friendship must still exist, remote transcoding must be on for this
        /// server and that friend, and the viewer must still be allowed the item.
        /// </summary>
        // subtitleOrFont (the name predates copy plays): a request this server
        // answers without converting, for a title the friend may already play from
        // here: a subtitle track, a font, or a playlist the caller then serves as
        // a copy play. Allowed whether or not this server converts for friends.
        private RemoteServer? ResolveRemoteTranscodeFriend(string? token, Guid itemGuid, out string? remoteUserId, bool subtitleOrFont = false)
        {
            remoteUserId = null;
            var config = Plugin.Instance?.Configuration;
            if ((!subtitleOrFont && !Services.TranscodePolicy.FriendsMayConvertHere(config))
                || !_playbackTokens.TryValidate(token, itemGuid.ToString("N"), out var federationId, out var purpose, out remoteUserId)
                || purpose != FederationTokenPurpose.Playback)
            {
                return null;
            }

            var owner = _friends.FindByFederationId(federationId);
            if (owner != null && !IsLinkFriendOrNotLinked(owner))
            {
                return null;
            }

            // Not owner.Enabled: that switch is whether we pull from this friend,
            // not whether we share with them (DirectStream doesn't check it either);
            // sharing is IsItemVisible's job.
            return owner != null && (subtitleOrFont || owner.AllowRemoteTranscode) && _peerAccess.AuthorizeNative(owner, remoteUserId, itemGuid, FriendAccessPurpose.Playback)
                ? owner
                : null;
        }

        /// <summary>
        /// Image counterpart to <see cref="DirectStream"/>: a federated item's
        /// images used to be hotlinked straight to a friend's native
        /// <c>/Items/{id}/Images/{type}</c> endpoint (see
        /// <see cref="Providers.FederationImageProvider"/>), with
        /// <c>RemoteServer.RequireApiKeyForImages</c> optionally appending
        /// <c>server.ApiKey</c> as a raw query-string api_key. Under the
        /// federation-token model that key is no longer a real Jellyfin
        /// credential at all, so that URL would just 401 for anyone with the
        /// option on, and was an unnecessary leak for anyone without it (an
        /// unauthenticated hotlink to a friend's own native API). Uses a
        /// short-lived, single-item-scoped Image-purpose token
        /// <see cref="FederationPlaybackTokenService"/> mints separately from
        /// Direct-mode video/audio - a browser &lt;img&gt; tag can't send a
        /// custom header, so this has to be a query-string token, not
        /// <see cref="FederationTokenAuth"/>'s header. Image tokens are not
        /// accepted by <see cref="DirectStream"/>.
        /// </summary>
        [HttpGet("Peer/Images/{itemId}/{imageType}/{index?}")]
        [AllowAnonymous]
        public async Task<IActionResult> DirectImage(
            string itemId,
            string imageType,
            int? index,
            [FromQuery] string token,
            [FromQuery] string? tag,
            CancellationToken cancellationToken,
            [FromQuery] int? maxWidth = null)
        {
            Response.Headers.CacheControl = "private, no-store";
            Response.Headers["Referrer-Policy"] = "no-referrer";
            if (!Guid.TryParse(itemId, out var itemGuid))
            {
                return BadRequest("Invalid item id");
            }

            if (!IsImageTokenAuthorized(token, itemGuid))
            {
                if (!_playbackTokens.TryReadScope(token, itemGuid.ToString("N"), out var ownerId, out var purpose, out var user, out var scope)
                    || !FederationPlaybackTokenService.AllowsDirectImage(purpose)
                    || _friends.FindByFederationId(ownerId) is not { } recipient || !IsLinkFriendOrNotLinked(recipient)
                    || await ConfirmLinkedAsync(recipient, user, itemGuid, cancellationToken).ConfigureAwait(false) is not { } linked
                    || scope != linked.Scope || !Enum.TryParse<MediaBrowser.Model.Entities.ImageType>(imageType, true, out var type) || !Enum.IsDefined(type)) return StatusCode(403);
                var url = await LinkedUrlAsync(recipient, user, linked, true, cancellationToken, type.ToString(), index).ConfigureAwait(false);
                if (url == null) return StatusCode(403);
                if (maxWidth is > 0) url += $"&maxWidth={Math.Clamp(maxWidth.Value, 64, 4096)}";
                await RelayWithDataLimitAsync(recipient, cancellationToken,
                    ct => _streamHandler.HandleDirectGatewayAsync(url, Request, Response, ct),
                    () => _playbackTokens.TryReadScope(token, itemGuid.ToString("N"), out _, out _, out _, out var current)
                        && current == linked.Scope && StillLinked(recipient, user, linked), image: true, linkedOrigin: linked.Owner).ConfigureAwait(false);
                return new EmptyResult();
            }

            var internalRelayKey = await _friends.GetOrCreateInternalRelayApiKeyAsync().ConfigureAwait(false);
            var localUrl = _federationManager.GetInternalPlaybackBaseUrl();
            var indexSegment = index.HasValue ? $"/{index.Value}" : string.Empty;
            var query = new List<string>();
            if (!string.IsNullOrEmpty(tag))
            {
                query.Add($"tag={Uri.EscapeDataString(tag)}");
            }

            // A friend asking for a display-sized copy gets one scaled here by
            // Jellyfin's own image API instead of the full original.
            if (maxWidth is > 0)
            {
                query.Add($"maxWidth={Math.Clamp(maxWidth.Value, 64, 4096)}");
                query.Add("quality=85");
            }

            var loopbackUrl = $"{localUrl}/Items/{itemGuid:N}/Images/{Uri.EscapeDataString(imageType)}{indexSegment}{(query.Count > 0 ? "?" + string.Join("&", query) : string.Empty)}";

            await RelayWithDataLimitAsync(ResolveStreamFriend(token, itemGuid, out _), cancellationToken,
                ct => _streamHandler.HandleDirectGatewayAsync(loopbackUrl, Request, Response, ct, internalRelayKey),
                () => IsImageTokenAuthorized(token, itemGuid), image: true).ConfigureAwait(false);
            return new EmptyResult();
        }

        #endregion

        #region Peer data (replaces a friend calling Jellyfin's own native REST API)

        // Used only for internal loopback JSON fetches below - separate from
        // FederationStreamHandler's own byte-streaming client, which is tuned for
        // relaying large media bodies, not small JSON responses.
        private static readonly System.Net.Http.HttpClient InternalJsonHttpClient = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        // The full list of a library's ids can take minutes on a large library and a busy disk.
        private static readonly System.Net.Http.HttpClient InternalListHttpClient = new System.Net.Http.HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<StableOrder?>>> StableOrderLoads = new(StringComparer.Ordinal);

        /// <summary>How long a friend's request waits for the list before it is told to try again.</summary>
        internal static TimeSpan StableOrderWait { get; set; } = TimeSpan.FromSeconds(20);

        private static readonly TimeSpan StableOrderReadLimit = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan StableOrderMinimumAge = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan StableOrderStaleLimit = TimeSpan.FromHours(6);

        /// <summary>
        /// Resolves which local user id this server's own internal loopback
        /// fetches (below) should query as - preferring an administrator, so a
        /// restricted account's own <c>EnabledFolders</c> never silently narrows
        /// what this plugin considers "everything that exists" before its own
        /// sharing-scope filtering ever runs. Reflection-based for the same
        /// version-skew reason as <see cref="EnumerateLocalUsers"/>.
        /// </summary>
        private Guid? ResolveInternalQueryUserId()
        {
            object? admin = null;
            object? first = null;
            foreach (var u in EnumerateLocalUsers())
            {
                first ??= u;
                if (IsAdministratorUser(u))
                {
                    admin = u;
                    break;
                }
            }

            var chosen = admin ?? first;
            return chosen?.GetType().GetProperty("Id")?.GetValue(chosen) as Guid?;
        }

        internal static bool IsAdministratorUser(object user)
        {
            var type = user.GetType();
            if (type.GetProperty("IsAdministrator")?.GetValue(user) is true)
            {
                return true;
            }

            var policy = type.GetProperty("Policy")?.GetValue(user);
            if (policy?.GetType().GetProperty("IsAdministrator")?.GetValue(policy) is true)
            {
                return true;
            }

            if (type.GetProperty("Permissions")?.GetValue(user) is System.Collections.IEnumerable permissions)
            {
                foreach (var permission in permissions)
                {
                    var permissionType = permission.GetType();
                    if (string.Equals(permissionType.GetProperty("Kind")?.GetValue(permission)?.ToString(), "IsAdministrator", StringComparison.Ordinal)
                        && permissionType.GetProperty("Value")?.GetValue(permission) is true)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Every item id a sync query matches, sorted by id: a total order that
        /// cannot tie, unlike Jellyfin's default SortName order. Reused for a few
        /// minutes so all pages of one sync see one snapshot; a request starting
        /// at the beginning takes a fresh one. Null when the catalog could not
        /// be read.
        /// </summary>
        private async Task<StableOrder?> GetStableItemOrderAsync(Guid userId, string? mediaType, string? parentId, bool fresh, CancellationToken cancellationToken)
        {
            var key = $"{userId:N}|{mediaType}|{parentId}";
            var now = DateTime.UtcNow;
            var hasCached = StableOrders.TryGetValue(key, out var cached);
            if (hasCached && now - cached.Created < (fresh ? StableOrderMinimumAge : StableOrderLifetime))
            {
                return cached.Order;
            }

            var query = new List<string> { "Recursive=true", "Fields=Etag", "EnableImages=false", "EnableUserData=false", "EnableTotalRecordCount=false" };
            if (!string.IsNullOrEmpty(mediaType))
            {
                query.Add($"IncludeItemTypes={Uri.EscapeDataString(mediaType)}");
            }

            if (!string.IsNullOrEmpty(parentId))
            {
                query.Add($"ParentId={Uri.EscapeDataString(parentId)}");
            }

            // One read per list at a time, with its own time limit, and not tied to
            // the request that started it. A big library on a busy disk can take
            // longer than a friend waits; the read used to be cut off at 30 seconds
            // and started from nothing on every retry, so it never finished and the
            // friend could not sync at all. Now it finishes in the background and
            // the friend's next try finds the list ready.
            var path = $"/Users/{userId:N}/Items?{string.Join("&", query)}";
            var load = StableOrderLoads.GetOrAdd(key, _ => new Lazy<Task<StableOrder?>>(() => LoadStableOrderAsync(key, path))).Value;
            var finished = await Task.WhenAny(load, Task.Delay(StableOrderWait, cancellationToken)).ConfigureAwait(false);
            if (finished == load)
            {
                var loaded = await load.ConfigureAwait(false);
                if (loaded != null)
                {
                    return loaded;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Still reading (or the read failed): the last complete list is better
            // than no answer. It is always the newest one ever served, so it can
            // only lack the newest titles, never make a friend drop one.
            return hasCached && now - cached.Created < StableOrderStaleLimit ? cached.Order : null;
        }

        private async Task<StableOrder?> LoadStableOrderAsync(string key, string path)
        {
            // Off the asking request's thread and lifetime.
            await Task.Yield();
            try
            {
                using var limit = new CancellationTokenSource(StableOrderReadLimit);
                var started = DateTime.UtcNow;
                var json = await FetchInternalJsonAsync(path, limit.Token, InternalListHttpClient).ConfigureAwait(false);
                if (json?["Items"] is not System.Text.Json.Nodes.JsonArray items)
                {
                    return null;
                }

                var etags = new Dictionary<Guid, string>(items.Count);
                foreach (var node in items)
                {
                    if (node != null && Guid.TryParse(node["Id"]?.GetValue<string>(), out var id))
                    {
                        etags[id] = node["Etag"]?.GetValue<string>() ?? string.Empty;
                    }
                }

                var order = new StableOrder(
                    etags.Keys.OrderBy(id => id).ToList(),
                    etags.Where(pair => pair.Value.Length > 0).ToDictionary(pair => pair.Key, pair => pair.Value));
                var now = DateTime.UtcNow;
                foreach (var stale in StableOrders.Where(pair => now - pair.Value.Created >= StableOrderStaleLimit).Select(pair => pair.Key).ToList())
                {
                    StableOrders.TryRemove(stale, out _);
                }

                StableOrders[key] = (now, order);
                var took = now - started;
                if (took > StableOrderWait)
                {
                    _logger.LogInformation("[Federation] Listing {Count} titles for friends took {Seconds:F0} s; friends that asked meanwhile were told to try again", order.Ids.Count, took.TotalSeconds);
                }

                return order;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[Federation] Could not list this server's titles for friends: {Reason}", ex is OperationCanceledException ? "reading the library took too long" : ex.Message);
                return null;
            }
            finally
            {
                StableOrderLoads.TryRemove(key, out _);
            }
        }

        /// <summary>
        /// Fetches JSON from this server's own native REST API over loopback,
        /// authenticated with <see cref="FederationFriendService.GetOrCreateInternalRelayApiKeyAsync"/> -
        /// never exposed beyond this call. This plugin's own Peer/* endpoints use
        /// this to get at the real, unfiltered data (exactly like
        /// <c>DirectStream</c> already does for media bytes), then apply
        /// <see cref="FederationPeerAccessService"/>'s filtering themselves before
        /// anything reaches a friend - Jellyfin's native per-user permission
        /// system plays no role in what a friend can see under this model.
        /// </summary>
        private async Task<System.Text.Json.Nodes.JsonObject?> FetchInternalJsonAsync(string path, CancellationToken cancellationToken, System.Net.Http.HttpClient? client = null)
        {
            var localUrl = _federationManager.GetInternalPlaybackBaseUrl();
            client ??= InternalJsonHttpClient;
            System.Net.Http.HttpResponseMessage? response = null;
            try
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    // A rejected key is checked against Jellyfin at once and
                    // replaced if it no longer exists, then the read is retried.
                    var internalRelayKey = await _friends.GetOrCreateInternalRelayApiKeyAsync(forceCheck: attempt > 0).ConfigureAwait(false);
                    using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, $"{localUrl}{path}");
                    request.Headers.Authorization = JellyfinAuthorization.Create(internalRelayKey);
                    response?.Dispose();
                    response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                    if (response.StatusCode != System.Net.HttpStatusCode.Unauthorized)
                    {
                        break;
                    }
                }

                if (!response!.IsSuccessStatusCode)
                {
                    _logger.LogWarning("[Federation] Reading this server's own library failed with HTTP {Status}", (int)response.StatusCode);
                    return null;
                }

                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                return System.Text.Json.Nodes.JsonNode.Parse(body) as System.Text.Json.Nodes.JsonObject;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The client's own time limit, not the caller going away: this
                // server's library answered too slowly. Callers answer "try again"
                // instead of an unhandled error in the log for every friend request.
                _logger.LogWarning("[Federation] Reading this server's own library timed out after {Seconds} s", (int)client.Timeout.TotalSeconds);
                return null;
            }
            finally
            {
                response?.Dispose();
            }
        }

        /// <summary>
        /// Token-authenticated counterpart to Jellyfin's native
        /// <c>/Playback/BitrateTest</c>: a friend measures its real download
        /// throughput from this server so its <see cref="WanBandwidthMonitor"/> can
        /// size a WAN bitrate cap from a measurement instead of a guess. The native
        /// endpoint requires real Jellyfin auth (which a scoped federation token
        /// cannot satisfy), so before this route existed the measurement always
        /// failed post-token-rewrite and WAN caps silently stopped applying -
        /// clients then attempted to direct-play bitrates the link couldn't carry
        /// (constant buffering). Serves <paramref name="size"/> bytes of zeros from
        /// a small reused buffer; the content is irrelevant, only the timing
        /// matters.
        /// </summary>
        [HttpGet("Peer/BitrateTest")]
        [AllowAnonymous]
        public async Task<IActionResult> PeerBitrateTest([FromQuery] int size, CancellationToken cancellationToken)
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            var clamped = Math.Clamp(size, 1, 50_000_000);
            Response.StatusCode = StatusCodes.Status200OK;
            Response.ContentType = "application/octet-stream";
            Response.ContentLength = clamped;

            var chunk = new byte[64 * 1024];
            var remaining = clamped;
            while (remaining > 0)
            {
                var take = Math.Min(chunk.Length, remaining);
                await Response.Body.WriteAsync(chunk.AsMemory(0, take), cancellationToken).ConfigureAwait(false);
                remaining -= take;
            }

            return new EmptyResult();
        }

        /// <summary>
        /// Replaces a friend's old native <c>/Users/{id}/Views</c> call
        /// (<see cref="Services.RemoteServerClient.GetLibrariesAsync"/>): this
        /// server's own top-level library folders, filtered to what
        /// <paramref name="caller"/> (and, if sent, one of their own users) is
        /// actually allowed to see. Same response shape as native Jellyfin's
        /// Views endpoint so the client-side parser needs no changes.
        /// </summary>
        [HttpGet("Peer/Libraries")]
        [AllowAnonymous]
        public IActionResult GetPeerLibraries()
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            var remoteUserId = RequestingRemoteUserId();
            var lease = new FriendPrivacyLease(caller);
            var items = _libraryManager.GetVirtualFolders()
                .Where(f => !LibraryProvisioningService.IsEntirelyFederatedFolder(f, LibraryProvisioningService.GetFederationRoot())
                    || (MayReadLinkedTitles(caller) && HasLinkedMapping(f.Name, caller)))
                .Where(f => _peerAccess.IsLibraryVisible(caller, remoteUserId, f.ItemId))
                .Select(f => new
                {
                    Id = f.ItemId,
                    f.Name,
                    CollectionType = f.CollectionType?.ToString()
                })
                .ToList();

            if (!lease.Current()) return StatusCode(403);
            return Ok(new { Items = items, TotalRecordCount = items.Count });
        }

        /// <summary>
        /// Replaces a friend's old native <c>/Users/{id}/Items</c> call
        /// (<see cref="Services.RemoteServerClient.GetItemsAsync"/>). Fetches the
        /// real, unfiltered response from this server's own loopback, then drops
        /// every item <paramref name="caller"/> is not allowed to see - excluded
        /// items, anything outside their (or their specific remote user's) shared
        /// scope - before returning it. Resolve each item's top library for
        /// authorization: parentId can also be a series or season, and is not
        /// itself proof of library membership.
        /// <para>
        /// Filtering happens AFTER the internal page is fetched, which previously
        /// broke every client's paging contract: they page until a response comes
        /// back with fewer than <c>limit</c> items, but a filtered page comes
        /// back short even when more content remained - so a friend whose caller
        /// had anything excluded (hidden items, per-user rules, library scope)
        /// silently stopped importing at the first partially-filtered page,
        /// dropping every later item from their sync entirely. Pages here are
        /// therefore filled by over-fetching internally until <c>limit</c>
        /// visible items have accumulated or the source is exhausted, restoring
        /// "a short page means there is genuinely nothing left".
        /// </para>
        /// </summary>
        [HttpGet("Peer/Items")]
        [AllowAnonymous]
        public async Task<IActionResult> GetPeerItems(
            [FromQuery] string? mediaType,
            [FromQuery] string? parentId,
            [FromQuery] int? startIndex,
            [FromQuery] int? limit,
            [FromQuery] string? sortBy,
            [FromQuery] string? sortOrder,
            CancellationToken cancellationToken,
            [FromQuery] bool includeMediaSources = false,
            [FromQuery] bool slim = false,
            [FromQuery] int? cursor = null,
            [FromQuery] bool compact = false,
            [FromQuery] bool index = false,
            [FromQuery] string? ids = null,
            [FromQuery] bool includeChapters = false)
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            // An unreadable local guard must not look like an authoritative
            // empty library and cause friends to remove their existing rows.
            if (!DownloadedFileRegistry.Available) return StatusCode(503);

            // index=true answers with [id, hash] pairs instead of items, so a
            // friend can download only what changed; ids= then fetches those
            // titles. Both always use the compact form the hash describes.
            compact |= index;
            var withChapters = includeChapters && includeMediaSources && compact && !slim;
            List<Guid>? requestedIds = null;
            if (!string.IsNullOrEmpty(ids))
            {
                requestedIds = PeerCatalogWire.ParseIds(ids);
                if (requestedIds == null || index)
                {
                    return BadRequest(new { error = $"ids must be 1-{PeerCatalogWire.MaxIdsPerRequest} item ids and cannot be combined with index" });
                }

                limit = requestedIds.Count;
                startIndex = null;
                cursor = null;
            }

            var userId = ResolveInternalQueryUserId();
            if (userId == null)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "No local user available to serve this request" });
            }

            var queryParams = new List<string>
            {
                "Recursive=true",
                // Full sync callers request MediaSources to retain the container:
                // Jellyfin 12 does not always emit it at the DTO's top level.
                // Keep this collection optional for older and slim callers.
                // Slim mode (the Browse/Downloads grid) goes further and drops every
                // heavy field outright: card rendering only needs identity, card
                // text, dedup provider ids, and image tags. Slim payloads stay the
                // same shape as full ones - just with the dropped fields absent -
                // so RemoteServerClient.ParseItem keeps working unchanged and old
                // callers that never send slim=true see byte-identical behavior.
                (includeMediaSources ? "Fields=MediaSources," : "Fields=") + (slim
                    ? "ProviderIds,ProductionYear,DateCreated,ImageTags"
                    : "BasicSyncInfo,Path,MediaStreams,Overview,Genres,Tags,Studios,People,ProviderIds,OriginalTitle,OfficialRating,CommunityRating,PremiereDate,ProductionYear,DateCreated,ImageTags,BackdropImageTags,PrimaryImageAspectRatio"),
                "EnableImageTypes=" + (slim ? "Primary" : "Primary,Backdrop,Banner,Thumb")
            };
            if (string.Equals(sortBy, "DateCreated", StringComparison.OrdinalIgnoreCase))
            {
                queryParams.Add("SortBy=DateCreated");
                queryParams.Add(string.Equals(sortOrder, "Ascending", StringComparison.OrdinalIgnoreCase)
                    ? "SortOrder=Ascending"
                    : "SortOrder=Descending");
            }
            else if (string.Equals(sortBy, "EpisodeOrder", StringComparison.OrdinalIgnoreCase))
            {
                // Season/episode order for BrowseSeriesEpisodes - browsing one
                // show's own episode list needs watch order, not date added,
                // which is what every other caller of this endpoint sorts by.
                // A fixed literal, not sortBy forwarded as-is, so this endpoint
                // never passes caller-supplied text straight into the internal
                // Items API's SortBy query param.
                queryParams.Add("SortBy=ParentIndexNumber,IndexNumber,SortName");
                queryParams.Add("SortOrder=Ascending");
            }
            if (!string.IsNullOrEmpty(mediaType))
            {
                queryParams.Add($"IncludeItemTypes={Uri.EscapeDataString(mediaType)}");
            }

            if (!string.IsNullOrEmpty(parentId))
            {
                queryParams.Add($"ParentId={Uri.EscapeDataString(parentId)}");
            }

            if (requestedIds != null)
            {
                queryParams.Add("Ids=" + string.Join(",", requestedIds.Select(id => id.ToString("N"))));
            }

            // No limit in the request means "everything", exactly as before: an
            // effectively-unbounded target keeps the loop running until the
            // internal source is exhausted.
            var target = limit.HasValue && limit.Value > 0 ? limit.Value : int.MaxValue;

            var remoteUserId = RequestingRemoteUserId();
            var lease = new FriendPrivacyLease(caller);
            var pageItems = new System.Text.Json.Nodes.JsonArray();
            // Avoid a pair of JSON values, a nested array and a GUID string for
            // every index row, especially for a page we won't send on a match.
            var indexItems = index ? new List<(Guid Id, string Hash)>(Math.Min(target, 8000)) : null;
            int VisibleCount() => indexItems?.Count ?? pageItems.Count;
            // StartIndex counts visible items, not raw rows. Starting the raw
            // query at this offset repeats items whenever earlier rows were
            // filtered out (and can keep imports paging forever).
            // A caller that sends back the previous page's NextCursor resumes
            // at that raw row instead. Re-reading and skipping every earlier
            // row made each sync request cost more than the last, so a large
            // library took quadratic time and its late pages timed out.
            var remainingSkip = cursor.HasValue ? 0 : Math.Max(0, startIndex ?? 0);
            var rawCursor = Math.Max(0, cursor ?? 0);

            // Sync pages (no explicit sort) walk an id-sorted list of every
            // matching item instead of Jellyfin's own paging. Without a sort,
            // Jellyfin orders by SortName alone, and episodes share sort names
            // across shows ("001 - 0001 - Pilot"); ties may come back in a
            // different order for each offset, so whole runs of episodes were
            // never sent and the friend pruned them as deleted. ids= requests
            // use the same path, in the order asked for.
            StableOrder? stable = requestedIds == null ? null : new StableOrder(requestedIds, new Dictionary<Guid, string>());
            if (stable == null && string.IsNullOrEmpty(sortBy))
            {
                stable = await GetStableItemOrderAsync(userId.Value, mediaType, parentId, rawCursor == 0 && remainingSkip == 0, cancellationToken).ConfigureAwait(false);
                if (stable == null)
                {
                    // Usually still being read (see GetStableItemOrderAsync): ready on the next try.
                    Response.Headers.RetryAfter = "30";
                    return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The local catalog could not be read. Retry the sync." });
                }
            }

            var stableOrder = stable?.Ids;
            // Hashes are shared across peers. Never reuse or seed them for a
            // source list narrowed by this caller's library or viewer policy.
            var useRememberedHashes = index && includeMediaSources && stable != null && caller.ShareAllLibraries
                && caller.Privacy.LibraryExpirations.Count == 0 && caller.ExcludedItemIds.Count == 0
                && caller.RemoteUserAccessRules.Count == 0 && Plugin.Instance!.Configuration.GloballyExcludedItemIds.Count == 0;
            var now = DateTime.UtcNow;
            var safetyPage = 0;
            var exhausted = false;

            while (VisibleCount() < target)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (++safetyPage > 10_000)
                {
                    _logger.LogWarning("[Federation] Peer/Items hit the internal paging safety cap for {Caller} (library {Library}); refusing incomplete catalog", caller.Name, parentId ?? "(none)");
                    return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "Catalog paging did not complete. Retry the sync." });
                }

                // Internal pages are bounded independently of the caller's limit:
                // fewer visible items than asked for just means another internal
                // round, not an unbounded single query against our own API.
                var requestCount = (int)Math.Min((long)target - VisibleCount() + remainingSkip, stableOrder != null ? InternalIdsPerFetch : InternalPeerItemPageSize);

                System.Text.Json.Nodes.JsonArray items;
                List<(Guid Id, System.Text.Json.Nodes.JsonNode? Node, string? Hash)> rows;
                if (stableOrder != null)
                {
                    var length = Math.Min(requestCount, stableOrder.Count - rawCursor);
                    if (length <= 0)
                    {
                        exhausted = true;
                        break;
                    }

                    // The cache-hit path needs only one ordered list. Even a
                    // remembered row runs through the normal sharing checks below.
                    rows = new(length);
                    List<Guid>? toFetch = null;
                    for (var offset = 0; offset < length; offset++)
                    {
                        var id = stableOrder[rawCursor + offset];
                        if (useRememberedHashes && stable!.Etags.TryGetValue(id, out var etag)
                            && IndexHashes.TryGet(id, etag, now, out var known, withChapters))
                        {
                            rows.Add((id, null, known));
                        }
                        else
                        {
                            (toFetch ??= new()).Add(id);
                            rows.Add((id, null, null));
                        }
                    }

                    items = new System.Text.Json.Nodes.JsonArray();
                    if (toFetch != null)
                    {
                        // The library and type filters stay on: a query without an item
                        // type makes Jellyfin group results by PresentationUniqueKey,
                        // which music items without online metadata share, so fetching
                        // 70 albums by id returned one or two.
                        var sliceParams = queryParams
                            .Where(p => !p.StartsWith("Ids=", StringComparison.Ordinal))
                            .Append("Ids=" + string.Join(",", toFetch.Select(id => id.ToString("N"))));
                        var sliceJson = await FetchInternalJsonAsync($"/Users/{userId:N}/Items?{string.Join("&", sliceParams)}", cancellationToken).ConfigureAwait(false);
                        if (sliceJson?["Items"] is not System.Text.Json.Nodes.JsonArray sliceItems)
                        {
                            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The local catalog could not be read. Retry the sync." });
                        }

                        items = sliceItems;
                        if (!PeerCatalogWire.MatchDetails(rows, items, toFetch.Count, index))
                            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                                new { error = "Invalid catalog detail response. Retry the sync." });
                    }
                }
                else
                {
                    var pageParams = new List<string>(queryParams)
                    {
                        $"StartIndex={rawCursor}",
                        $"Limit={requestCount}"
                    };

                    var json = await FetchInternalJsonAsync($"/Users/{userId:N}/Items?{string.Join("&", pageParams)}", cancellationToken).ConfigureAwait(false);
                    if (json?["Items"] is not System.Text.Json.Nodes.JsonArray pageArray)
                    {
                        return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The local catalog could not be read. Retry the sync." });
                    }

                    items = pageArray;
                    if (items.Count == 0)
                    {
                        exhausted = true;
                        break;
                    }

                    rows = items.Select(node => (Guid.Empty, node, (string?)null)).ToList();
                }

                var rawCount = rows.Count;
                var linked = await ReadLinkedRowsAsync(caller, remoteUserId, rows.Select(row => row.Node), cancellationToken).ConfigureAwait(false);
                if (linked == null)
                {
                    return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "A linked catalog is unavailable. Retry the sync." });
                }

                // Removing each kept node detaches it from the fetched page's
                // array, so it can be re-parented into the response array below
                // (a JsonNode may only ever have one parent).
                var chapterPage = withChapters ? new FederationChapters() : null;
                List<(int Position, System.Text.Json.Nodes.JsonObject Item)>? deferred = null;
                var consumed = 0;
                foreach (var (rowId, item, rememberedHash) in rows)
                {
                    consumed++;
                    var itemGuid = rowId;
                    if (rememberedHash == null)
                    {
                        if (item == null && stableOrder != null) continue; // deleted since the order was captured
                        if (stableOrder == null && !PeerCatalogWire.TryReadItemId(item, out itemGuid))
                        {
                            if (index) return StatusCode(StatusCodes.Status503ServiceUnavailable,
                                new { error = "Invalid catalog item ID. Retry the sync." });
                            continue;
                        }
                    }

                    var fromLink = linked.TryGetValue(itemGuid, out var native);
                    if (fromLink || _peerAccess.IsItemVisible(caller, remoteUserId, itemGuid))
                    {
                        if (remainingSkip > 0)
                        {
                            remainingSkip--;
                            continue;
                        }

                        if (rememberedHash != null)
                        {
                            indexItems!.Add((itemGuid, rememberedHash));
                            if (VisibleCount() >= target)
                            {
                                break;
                            }

                            continue;
                        }

                        if (!index) items.Remove(item);
                        var outgoing = fromLink ? native : item;
                        if (!fromLink && outgoing is System.Text.Json.Nodes.JsonObject original)
                            chapterPage?.Consider(itemGuid, original);
                        if (!fromLink && outgoing is System.Text.Json.Nodes.JsonObject detail)
                            _peerAccess.FilterSources(caller, remoteUserId, itemGuid, detail);
                        if (compact && outgoing is System.Text.Json.Nodes.JsonObject compactable)
                        {
                            PeerCatalogWire.CompactItem(compactable);
                            if (index)
                            {
                                // Calculate chapter-aware hashes after the one batched
                                // chapter read. Keep the original positions alongside
                                // cache hits even if this is a partial internal page.
                                if (chapterPage != null && !fromLink)
                                {
                                    (deferred ??= new()).Add((indexItems!.Count, compactable));
                                    indexItems.Add((itemGuid, string.Empty));
                                    if (VisibleCount() >= target) break;
                                    continue;
                                }
                                var hash = PeerCatalogWire.ItemHash(compactable);
                                if (!fromLink && useRememberedHashes && stable!.Etags.TryGetValue(itemGuid, out var etag))
                                {
                                    IndexHashes.Remember(itemGuid, etag, hash, now, withChapters);
                                }

                                indexItems!.Add((itemGuid, hash));
                                if (VisibleCount() >= target)
                                {
                                    break;
                                }

                                continue;
                            }
                        }

                        if (index) return StatusCode(StatusCodes.Status503ServiceUnavailable,
                            new { error = "Incomplete catalog item. Retry the sync." });
                        pageItems.Add(outgoing);
                        if (VisibleCount() >= target)
                        {
                            break;
                        }
                    }
                }

                if (chapterPage != null)
                {
                    if (!lease.Current()) return StatusCode(403);
                    await chapterPage.AttachAsync(HttpContext.RequestServices, cancellationToken).ConfigureAwait(false);
                    if (!lease.Current()) return StatusCode(403);
                    if (deferred != null)
                    {
                        foreach (var (position, detail) in deferred)
                        {
                            var id = indexItems![position].Id;
                            var hash = PeerCatalogWire.ItemHash(detail);
                            indexItems[position] = (id, hash);
                            if (useRememberedHashes && stable!.Etags.TryGetValue(id, out var etag))
                                IndexHashes.Remember(id, etag, hash, now, withChapters);
                        }
                    }
                }
                rawCursor += consumed;
                if (stableOrder != null && rawCursor >= stableOrder.Count)
                {
                    exhausted = true;
                    break;
                }

                if (VisibleCount() >= target)
                {
                    exhausted = stableOrder == null && consumed == rawCount && rawCount < requestCount;
                    break;
                }

                if (rawCount < requestCount)
                {
                    // The internal source returned fewer raw items than asked -
                    // there is nothing further to fill the page from.
                    exhausted = true;
                    break;
                }
            }

            while (pageItems.Count > target)
            {
                pageItems.RemoveAt(pageItems.Count - 1);
            }

            // HasMore answers "is there another visible item after this page",
            // which is what the Browse grid pages on. When the page filled
            // exactly, one more raw row may still exist past it - but peeking
            // costs an extra internal query on every full page, so report
            // HasMore=true and let the caller's next page come back empty
            // instead. When the page came back short, the loop above already
            // proved exhaustion (a short internal read), so HasMore=false lets
            // that caller stop after exactly one WAN round trip on the last
            // page. TotalRecordCount stays a page-length echo for old callers;
            // only new callers that read HasMore change behavior.
            var accepted = Request.Headers.AcceptEncoding.ToString();
            var (body, contentEncoding) = indexItems != null
                ? PeerCatalogWire.EncodeIndexReply(indexItems, !exhausted, rawCursor,
                    Request.Headers[PeerCatalogWire.IndexTagHeader].ToString(), accepted,
                    Request.Headers[PeerCatalogWire.BlockHeader].ToString())
                : PeerCatalogWire.Encode(new System.Text.Json.Nodes.JsonObject
                {
                    ["Items"] = pageItems,
                    ["TotalRecordCount"] = pageItems.Count,
                    ["HasMore"] = !exhausted,
                    ["NextCursor"] = rawCursor
                }.ToJsonString(), accepted);
            if (!lease.Current()) return StatusCode(403);
            Response.Headers.CacheControl = "private, no-store";
            Response.Headers.Vary = index ? "Accept-Encoding, " + PeerCatalogWire.IndexTagHeader + ", " + PeerCatalogWire.BlockHeader : "Accept-Encoding";
            if (contentEncoding != null)
            {
                // Jellyfin's own response compression is off for HTTPS, which is
                // how friends usually connect. It skips an already-encoded body.
                Response.Headers.ContentEncoding = contentEncoding;
            }

            return File(body, "application/json");
        }

        /// <summary>
        /// Replaces a friend's old native <c>/Users/{id}/Items/{itemId}</c> call
        /// (<see cref="Services.RemoteServerClient.GetItemAsync"/>). Same
        /// filtering as <see cref="GetPeerItems"/>, for exactly one item -
        /// resolves the item's own top library folder itself since, unlike a
        /// listing call, there is no already-known <c>parentId</c> to reuse.
        /// </summary>
        [HttpGet("Peer/Items/{itemId}")]
        [AllowAnonymous]
        public async Task<IActionResult> GetPeerItem(string itemId, CancellationToken cancellationToken)
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            if (!Guid.TryParse(itemId, out var itemGuid))
            {
                return BadRequest();
            }

            if (!_peerAccess.IsItemVisible(caller, RequestingRemoteUserId(), itemGuid))
            {
                return await LinkedItemAsync(caller, RequestingRemoteUserId(), itemGuid, false, cancellationToken).ConfigureAwait(false);
            }

            var userId = ResolveInternalQueryUserId();
            if (userId == null)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "No local user available to serve this request" });
            }

            var json = await FetchInternalJsonAsync($"/Users/{userId:N}/Items/{itemGuid:N}", cancellationToken).ConfigureAwait(false);
            if (json == null || FederationTokenAuth.ResolveCaller(Request) != caller
                || !_peerAccess.IsItemVisible(caller, RequestingRemoteUserId(), itemGuid))
            {
                return NotFound();
            }

            _peerAccess.FilterSources(caller, RequestingRemoteUserId(), itemGuid, json);
            return new ContentResult
            {
                Content = json.ToJsonString(),
                ContentType = "application/json",
                StatusCode = StatusCodes.Status200OK
            };
        }

        /// <summary>
        /// Replaces a friend's old native <c>/Items/{id}/PlaybackInfo</c> call
        /// (<see cref="Services.RemoteServerClient.GetPlaybackInfoAsync"/>).
        /// Access is re-checked here even though a friend would normally have
        /// already been filtered out of <see cref="GetPeerItems"/>/<see cref="GetPeerItem"/> -
        /// sharing scope/excludes/rules can change between when a friend last
        /// synced and when it actually asks how to play something.
        /// </summary>
        [HttpGet("Peer/PlaybackInfo/{itemId}")]
        [AllowAnonymous]
        public async Task<IActionResult> GetPeerPlaybackInfo(string itemId, CancellationToken cancellationToken)
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            if (!Guid.TryParse(itemId, out var itemGuid))
            {
                return BadRequest();
            }

            if (!_peerAccess.IsItemVisible(caller, RequestingRemoteUserId(), itemGuid))
            {
                return await LinkedItemAsync(caller, RequestingRemoteUserId(), itemGuid, true, cancellationToken).ConfigureAwait(false);
            }

            if (!string.IsNullOrEmpty(RequestingRemoteUserId())) _bandwidthMonitor?.Playback.Playing();
            var userId = ResolveInternalQueryUserId();
            if (userId == null)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "No local user available to serve this request" });
            }

            var json = await FetchInternalJsonAsync($"/Items/{itemGuid:N}/PlaybackInfo?UserId={userId:N}", cancellationToken).ConfigureAwait(false);
            if (json == null || FederationTokenAuth.ResolveCaller(Request) != caller
                || !_peerAccess.IsItemVisible(caller, RequestingRemoteUserId(), itemGuid))
            {
                return NotFound();
            }

            _peerAccess.FilterSources(caller, RequestingRemoteUserId(), itemGuid, json);
            if (Request.Query["mkvCues"] == "1")
            {
                await FederatedKeyframes.AttachAsync(HttpContext, _libraryManager, itemGuid, json).ConfigureAwait(false);
                if (FederationTokenAuth.ResolveCaller(Request) != caller
                    || !_peerAccess.IsItemVisible(caller, RequestingRemoteUserId(), itemGuid)) return NotFound();
            }
            return new ContentResult
            {
                Content = json.ToJsonString(),
                ContentType = "application/json",
                StatusCode = StatusCodes.Status200OK
            };
        }

        /// <summary>
        /// Server-to-server: the rules this server's admin set for the caller's own
        /// users (block, narrow to libraries/items, rating ceiling, per-item hide).
        /// The caller pulls this on every sync, so a lost
        /// <c>Friends/RemoteUserRules</c> push can't leave it enforcing an old copy.
        /// Only the caller's own rules are returned.
        /// </summary>
        [HttpGet("Peer/UserRules")]
        [AllowAnonymous]
        public IActionResult GetPeerUserRules()
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            return Ok(new PeerUserRulesBody
            {
                Rules = caller.RemoteUserAccessRules ?? new List<RemoteUserAccessRule>(),
                AllowDownloads = FriendPrivacyPolicy.HasScope(caller) && caller.AllowDownloads,
                ShareFavorites = FriendPrivacyPolicy.Favorites(caller)
            });
        }

        /// <summary>
        /// Server-to-server: which of this server's own titles its users favorited,
        /// for the calling friend's "Favorites on (this server)" section. Titles
        /// only, never who; only titles the named viewer on the friend may already
        /// see; empty with <c>shared = false</c> when the admin turned it off.
        /// </summary>
        [HttpGet("Peer/Favorites")]
        [AllowAnonymous]
        public IActionResult GetPeerFavorites()
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            if (_friendFavorites == null)
            {
                return Ok(new PeerFavoritesBody { Shared = false, Items = new List<PeerFavorite>() });
            }

            Response.Headers.CacheControl = "private, no-store";
            var lease = new FriendPrivacyLease(caller);
            var body = _friendFavorites.GetSharedFavorites(caller, RequestingRemoteUserId());
            return lease.Current() ? Ok(body) : StatusCode(403);
        }

        /// <summary>
        /// Server-to-server: which of this server's own titles were most played here
        /// in the last 30 days, for the calling friend's "Popular on (this server)"
        /// row. Counts of distinct users only, never who; only titles the named
        /// viewer on the friend may already see; empty with <c>shared = false</c>
        /// when the admin turned it off.
        /// </summary>
        [HttpGet("Peer/Popular")]
        [AllowAnonymous]
        public IActionResult GetPeerPopular()
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            if (_friendPopular == null)
            {
                return Ok(new PeerPopularBody { Shared = false, Items = new List<PeerPopular>() });
            }

            Response.Headers.CacheControl = "private, no-store";
            var lease = new FriendPrivacyLease(caller);
            var body = _friendPopular.GetSharedPopular(caller, RequestingRemoteUserId());
            return lease.Current() ? Ok(body) : StatusCode(403);
        }

        /// <summary>
        /// Replaces a friend's old native <c>/Users</c> call
        /// (<see cref="Services.RemoteServerClient.GetUsersAsync"/>): this
        /// server's own local user accounts, so a friend's admin can pick one for
        /// a <see cref="RemoteUserAccessRule"/> (see <c>GetRemoteUsers</c>) - the
        /// only remaining reason anything needs this list under the new model,
        /// since sync/playback no longer impersonates any of this server's users.
        /// Same shape as native <c>/Users</c> (Id, Name, Policy.IsAdministrator)
        /// so <see cref="Services.UserDto"/>'s existing deserialization needs no
        /// changes.
        /// </summary>
        [HttpGet("Peer/Users")]
        [AllowAnonymous]
        public IActionResult GetPeerUsers()
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null)
            {
                return Unauthorized();
            }

            Response.Headers.CacheControl = "private, no-store";
            var lease = new FriendPrivacyLease(caller);
            if (!PrivacyRosterActive(caller))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new { error = "User enumeration requires an active sharing scope." });
            }

            var users = new List<object>();
            foreach (var u in _userManager.GetUsers())
            {
                if (!u.HasPermission(PermissionKind.IsDisabled) && FriendPrivacyPolicy.ShowsUser(caller, u.Id))
                {
                    users.Add(new { Id = u.Id.ToString("N"), Name = u.Username, Policy = new { IsAdministrator = IsAdministratorUser(u) } });
                }
            }

            return lease.Current() ? Ok(users) : StatusCode(403);
        }

        /// <summary>
        /// Replaces a friend's old native <c>/System/Info</c> call
        /// (<see cref="Services.RemoteServerClient.GetSystemInfoDetailedAsync"/>),
        /// used by the config page's "Test" button. <c>/System/Info/Public</c>
        /// (already anonymous and harmless) still covers basic reachability
        /// checks; this one needs a valid federation token instead of a real
        /// admin-equivalent key, matching everything else under the new model.
        /// </summary>
        [HttpGet("Peer/SystemInfo")]
        [AllowAnonymous]
        public IActionResult GetPeerSystemInfo()
        {
            if (FederationTokenAuth.ResolveCaller(Request) == null)
            {
                return Unauthorized();
            }

            var hostType = _applicationHost.GetType();
            var version = hostType.GetProperty("ApplicationVersionString")?.GetValue(_applicationHost) as string
                ?? hostType.GetProperty("ApplicationVersion")?.GetValue(_applicationHost)?.ToString()
                ?? string.Empty;
            var systemId = hostType.GetProperty("SystemId")?.GetValue(_applicationHost) as string ?? string.Empty;

            return Ok(new
            {
                ServerName = _applicationHost.FriendlyName,
                Version = version,
                OperatingSystem = string.Empty,
                Id = systemId,
                FederationPluginVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(),
                DirectLinkVersion = Services.DirectLink.DirectLinkManager.AdvertisedVersion()
            });
        }

        /// <summary>
        /// Exchange this server's compact self-uptime blob for the caller's.
        /// Token-gated; no URLs or credentials in the payload.
        /// </summary>
        /// <summary>
        /// Server-to-server: a friend tells this server that its catalog changed,
        /// so this server syncs that friend soon instead of at the next scheduled
        /// sync. Authenticated with the friend's federation token; the notice
        /// carries no data and only ever triggers this server's own normal sync.
        /// </summary>
        [HttpPost("Peer/CatalogChanged")]
        [AllowAnonymous]
        public IActionResult PeerCatalogChanged([FromQuery] bool sharing = false)
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null || string.IsNullOrEmpty(caller.Id))
            {
                return Unauthorized();
            }

            var lifetime = HttpContext.RequestServices.GetService(typeof(Microsoft.Extensions.Hosting.IHostApplicationLifetime)) as Microsoft.Extensions.Hosting.IHostApplicationLifetime;
            var scheduled = caller.Enabled && _syncService.OnFriendCatalogChanged(caller.Id, lifetime?.ApplicationStopping ?? CancellationToken.None, urgent: sharing);
            return Accepted(new { scheduled });
        }

        [HttpPost("Peer/AvailabilitySchedule")]
        [AllowAnonymous]
        public IActionResult ExchangeAvailabilitySchedule([FromBody] AvailabilityScheduleBlob? body)
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null || string.IsNullOrEmpty(caller.Id))
            {
                return Unauthorized();
            }

            if (body != null && ((body.Probabilities?.Length ?? 0) > 224 || (body.Id?.Length ?? 0) > 128))
            {
                return StatusCode(StatusCodes.Status413RequestEntityTooLarge);
            }

            if (!AvailabilitySchedule.IsValidSelfBlob(body))
            {
                return BadRequest(new { error = "A valid version-1, 168-bucket availability schedule is required." });
            }

            _availability.Schedule.AcceptReceivedSelf(caller.Id, caller.FederationId, body!);
            var selfId = Plugin.Instance?.Configuration?.LocalFederationId ?? string.Empty;
            return Ok(_availability.Schedule.EncodeSelf(selfId, DateTime.UtcNow));
        }

        #endregion

        #region Incoming content filters (Catalog)

        [HttpGet("IncomingFilter")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetIncomingFilter()
        {
            var f = Plugin.Instance?.Configuration?.IncomingFilter ?? new IncomingContentFilter();
            return Ok(f);
        }

        [HttpPost("IncomingFilter")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult SetIncomingFilter([FromBody] IncomingContentFilter body)
        {
            var config = Plugin.Instance!.Configuration;
            config.IncomingFilter = body ?? new IncomingContentFilter();
            // Normalise lists to trimmed, non-empty entries
            config.IncomingFilter.AllowedItemTypes = (config.IncomingFilter.AllowedItemTypes ?? new List<string>())
                .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
            config.IncomingFilter.BlockedTags = (config.IncomingFilter.BlockedTags ?? new List<string>())
                .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
            config.IncomingFilter.BlockedGenres = (config.IncomingFilter.BlockedGenres ?? new List<string>())
                .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
            config.IncomingFilter.MaxAllowedRating = (config.IncomingFilter.MaxAllowedRating ?? string.Empty).Trim();
            Plugin.Instance.SaveConfiguration();
            return Ok(new { success = true, message = "Incoming filters saved." });
        }

        [HttpPost("Friends/{id}/DownloadAccess")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult SetFriendDownloadAccess(string id, [FromBody] DownloadAccessBody body)
        {
            lock (Plugin.Instance!.SharingLock)
            {
                var config = Plugin.Instance!.Configuration;
                var server = config.RemoteServers.FirstOrDefault(s => s.Id == id);
                if (server == null)
                {
                    return NotFound(new { success = false, message = "Friend not found." });
                }

                if (server.Kind == ServerKind.JellyfinAccount)
                    return BadRequest(new { success = false, message = "Flex connections are playback only." });
                if (server.IsThroughLink || body == null || (!body.AllowDownloads.HasValue && !body.AllowBulkDownloads.HasValue)) return BadRequest();
                server.AllowDownloads = body.AllowDownloads ?? server.AllowDownloads;
                server.AllowBulkDownloads = body.AllowBulkDownloads ?? server.AllowBulkDownloads;
                Plugin.Instance.SaveConfiguration();
                return Ok(new { success = true, message = "Download access updated." });
            }
        }

        #endregion

        #region Hidden Items (local suppression)
        //
        // A purely local, receiving-side "don't show me this" list - the opposite
        // direction from per-friend sharing permissions (which gate what a friend can
        // see of *this* server's own content). Hiding a federated item here never
        // touches the cache and is never communicated to the friend server; they keep
        // thinking they're sharing it normally. See
        // Configuration.PluginConfiguration.HiddenFederatedItemIds and
        // Services.FederationItemPersistenceService.ReconcileMappingAsync (the
        // enforcement point) for the rest of the mechanism.

        /// <summary>
        /// Hides a federated item from this server's own local browsing/search/home.
        /// Resolves the local item id (as shown on its detail page) to the stable
        /// <see cref="Services.FederatedCacheEntry.Key"/> stamped on it as the
        /// <c>FederationKey</c> provider id, records that key so the next
        /// reconciliation pass never recreates it, and also deletes the item right
        /// now rather than waiting for that pass - hiding something should feel
        /// immediate, not "eventually, next sync". Only the local virtual item is
        /// deleted; the underlying cache entry (and the friend's own copy) is
        /// untouched, so unhiding it later just needs a fresh reconciliation pass to
        /// bring it back.
        /// </summary>
        [HttpPost("HiddenItems/Hide")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult HideItem([FromBody] HideItemBody body)
        {
            if (!Guid.TryParse(body?.ItemId, out var itemGuid))
            {
                return BadRequest(new { success = false, message = "Invalid item id" });
            }

            var item = _libraryManager.GetItemById(itemGuid);
            var key = FederationLibraryManager.GetFederationKey(item);
            if (item == null || key == null)
            {
                return NotFound(new { success = false, message = "Not a federated item" });
            }

            if (Plugin.Instance is not { } plugin)
            {
                return StatusCode(503, new { success = false, message = "Federation is unavailable" });
            }

            plugin.UpdateHiddenItems(new[] { key });
            RemoveHiddenListing(item, key);
            return Ok(new { success = true });
        }

        /// <summary>
        /// Hides up to 200 exact incoming movie or series IDs in a single save.
        /// Only receiver-side listings are removed; no media files or sources are changed.
        /// </summary>
        [HttpPost("HiddenItems/HideBatch")]
        [Authorize(Policy = "RequiresElevation")]
        public ActionResult<HideItemsResult> HideItems([FromBody] HideItemsBody body)
        {
            if (body?.ItemIds is not { Length: > 0 and <= 200 } rawIds
                || rawIds.Any(id => !Guid.TryParse(id, out var parsed) || parsed == Guid.Empty))
            {
                return BadRequest(new { message = "Supply 1–200 valid item IDs" });
            }

            if (Plugin.Instance is not { } plugin)
            {
                return StatusCode(503, new { message = "Federation is unavailable" });
            }

            var listings = new List<(MediaBrowser.Controller.Entities.BaseItem Item, string Key)>();
            var missing = new List<Guid>();
            var unavailable = new List<Guid>();
            foreach (var id in rawIds.Select(Guid.Parse).Distinct())
            {
                var item = _libraryManager.GetItemById(id);
                if (item == null)
                {
                    missing.Add(id);
                }
                else if (item is MediaBrowser.Controller.Entities.Movies.Movie or MediaBrowser.Controller.Entities.TV.Series
                    && FederationLibraryManager.GetFederationKey(item) is { } key)
                {
                    listings.Add((item, key));
                }
                else
                {
                    unavailable.Add(id);
                }
            }

            // A retry after a lost response should still confirm IDs that were already hidden.
            var alreadyHidden = missing.Count == 0 ? new HashSet<Guid>()
                : (plugin.Configuration.HiddenFederatedItemIds ?? new List<string>())
                    .Select(_cache.GetEntryByKey).OfType<FederatedCacheEntry>()
                    .Where(entry => entry.ItemType is "Movie" or "Series")
                    .Select(_federationManager.ComputeItemId).ToHashSet();

            plugin.UpdateHiddenItems(listings.Select(entry => entry.Key));
            foreach (var (item, key) in listings)
            {
                RemoveHiddenListing(item, key);
            }

            return Ok(new HideItemsResult(
                listings.Select(entry => entry.Item.Id).Concat(missing.Where(alreadyHidden.Contains)).Select(id => id.ToString("N")).ToArray(),
                unavailable.Concat(missing.Where(id => !alreadyHidden.Contains(id))).Select(id => id.ToString("N")).ToArray()));
        }

        private void RemoveHiddenListing(MediaBrowser.Controller.Entities.BaseItem item, string key)
        {
            try
            {
                _libraryManager.DeleteItem(item, new DeleteOptions { DeleteFileLocation = false });
            }
            catch (Exception ex)
            {
                // The saved key also removes the listing on the next reconciliation pass.
                _logger.LogWarning(ex, "[Federation] Hid {Key} but could not delete the local item immediately; it will be removed on the next sync", key);
            }
        }

        /// <summary>
        /// Lists items currently on the local hide list, resolving each key back to a
        /// display name/type from the cache (the underlying materialized item is
        /// usually already deleted at this point) so the config page can show an
        /// admin what they hid, not just an opaque key.
        /// </summary>
        [HttpGet("HiddenItems")]
        [Authorize(Policy = "RequiresElevation")]
        public ActionResult<object> GetHiddenItems()
        {
            var config = Plugin.Instance?.Configuration;
            var keys = config?.HiddenFederatedItemIds ?? new List<string>();

            var items = keys.Select(key =>
            {
                var entry = _cache.GetEntryByKey(key);
                return new
                {
                    key,
                    name = entry?.Metadata.Name ?? "(no longer in cache)",
                    itemType = entry?.ItemType,
                    mappingName = entry?.MappingName
                };
            }).ToList();

            return Ok(items);
        }

        /// <summary>
        /// Removes an item from the local hide list. Does not recreate it directly -
        /// that happens on the next reconciliation pass (a scheduled sync, or the
        /// "Provision libraries"/"Refresh" actions already on this page), the same
        /// way any other newly-visible entry would be picked up.
        /// </summary>
        [HttpPost("HiddenItems/Unhide")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult UnhideItem([FromBody] UnhideItemBody body)
        {
            if (!string.IsNullOrEmpty(body?.Key))
            {
                Plugin.Instance?.UpdateHiddenItems(Array.Empty<string>(), remove: body.Key);
            }

            return Ok(new { success = true });
        }

        #endregion

        #region Outgoing sharing (stop sharing this item with anyone)
        //
        // The opposite direction from Hidden Items above: this is a sending-side
        // "never share this" toggle on one of *this server's* own items, not a
        // receiving-side suppression of a friend's. See
        // Configuration.PluginConfiguration.GloballyExcludedItemIds and
        // Services.FederationPeerAccessService.IsItemVisible (the enforcement
        // point) for the rest of the mechanism. Per-friend/per-user exclusion
        // already existed via Friends/{id}/Sharing and Friends/{id}/RemoteUserRule;
        // these three endpoints are the "everyone" case, plus the ids list the
        // item detail page's own button/badge (Web/client/federation-badge.js) and the
        // settings page's Catalog picker both read to know current state.

        /// <summary>
        /// Stops sharing an explicit batch of local titles with all friends, in one save.
        /// </summary>
        [HttpPost("Sharing/DisableBatch")]
        [Authorize(Policy = "RequiresElevation")]
        public ActionResult<HideItemsResult> DisableSharingBatch([FromBody] HideItemsBody body)
        {
            if (body?.ItemIds is not { Length: > 0 and <= 200 } ids
                || ids.Any(id => !Guid.TryParse(id, out var parsed) || parsed == Guid.Empty))
                return BadRequest(new { message = "Supply 1–200 valid item IDs" });
            if (Plugin.Instance is not { } plugin) return StatusCode(503);

            var hidden = new List<string>();
            var unavailable = new List<string>();
            foreach (var id in ids.Select(Guid.Parse).Distinct())
            {
                var item = _libraryManager.GetItemById(id);
                var eligible = item is MediaBrowser.Controller.Entities.Movies.Movie or MediaBrowser.Controller.Entities.TV.Series
                    && InCatalogScope(item, incoming: false);
                (eligible ? hidden : unavailable).Add(id.ToString("N"));
            }
            SetGlobalExclusions(plugin, hidden, exclude: true);
            return Ok(new HideItemsResult(hidden.ToArray(), unavailable.ToArray()));
        }

        /// <summary>Stop sharing one item from its detail page.</summary>
        [HttpPost("Sharing/Disable")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult DisableSharing([FromBody] HideItemBody body)
        {
            if (!Guid.TryParse(body?.ItemId, out var itemGuid))
            {
                return BadRequest(new { success = false, message = "Invalid item id" });
            }

            if (Plugin.Instance is not { } plugin) return StatusCode(503);
            SetGlobalExclusions(plugin, [itemGuid.ToString("N")], exclude: true);
            return Ok(new { success = true });
        }

        /// <summary>
        /// Resumes sharing a previously globally-disabled item, subject to
        /// whatever per-friend/per-user scope already applied before it was
        /// disabled (this only removes the "everyone" override, it does not touch
        /// <see cref="RemoteServer.ExcludedItemIds"/> or any
        /// <see cref="RemoteUserAccessRule.BlockedItemIds"/>).
        /// </summary>
        [HttpPost("Sharing/Enable")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult EnableSharing([FromBody] HideItemBody body)
        {
            if (!Guid.TryParse(body?.ItemId, out var itemGuid))
            {
                return BadRequest(new { success = false, message = "Invalid item id" });
            }

            if (Plugin.Instance is not { } plugin) return StatusCode(503);
            SetGlobalExclusions(plugin, [itemGuid.ToString("N")], exclude: false);
            return Ok(new { success = true });
        }

        // Single-title and batch changes share a publication boundary with
        // settings saves. Replace the list so active privacy leases detect
        // changes even when the number of exclusions ends up unchanged.
        private static void SetGlobalExclusions(Plugin plugin, IEnumerable<string> ids, bool exclude)
        {
            lock (plugin.SharingLock)
            {
                var config = plugin.Configuration;
                var previous = config.GloballyExcludedItemIds ?? [];
                var changed = ids.ToHashSet(StringComparer.OrdinalIgnoreCase);
                List<string> next;
                if (exclude)
                {
                    changed.ExceptWith(previous);
                    if (changed.Count == 0) return;
                    next = [.. previous, .. changed];
                }
                else
                {
                    next = previous.Where(id => !changed.Contains(id)).ToList();
                    if (next.Count == previous.Count) return;
                }

                config.GloballyExcludedItemIds = next;
                try { plugin.SaveConfiguration(); }
                catch { config.GloballyExcludedItemIds = previous; throw; }
            }
        }

        /// <summary>
        /// Returns the local item ids (format "N") currently excluded from sharing
        /// with everyone, for <see cref="GetClientScript"/> to badge in the UI.
        /// Admin-only: the injected script fetches this solely for elevated users
        /// (eye-off on locally owned items). Ids only; no secrets.
        /// </summary>
        [HttpGet("Sharing/DisabledIds")]
        [Authorize(Policy = "RequiresElevation")]
        [Produces("application/json")]
        public ActionResult<object> GetGloballyDisabledIds()
        {
            var ids = Plugin.Instance?.Configuration?.GloballyExcludedItemIds ?? new List<string>();
            return Ok(ids);
        }

        #endregion

        #region Refresh / Library Provisioning

        [HttpPost("Refresh")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> TriggerRefresh(CancellationToken cancellationToken, [FromQuery] bool background = false)
        {
            if (background)
            {
                // The settings page polls Sync/Status instead of holding this
                // request open for the whole sync, which a large library or a
                // reverse proxy timeout used to cut off.
                var lifetime = HttpContext.RequestServices.GetService(typeof(Microsoft.Extensions.Hosting.IHostApplicationLifetime)) as Microsoft.Extensions.Hosting.IHostApplicationLifetime;
                var started = _syncService.TryStartSyncAll(lifetime?.ApplicationStopping ?? CancellationToken.None);
                return Ok(new { success = true, started, message = started ? "Sync started" : "A sync is already running" });
            }

            var result = await _syncService.SyncAllAsync(cancellationToken).ConfigureAwait(false);
            return Ok(new { result.Success, result.Message, result.ItemCount, result.FailedSources, result.OperationId });
        }

        [HttpPost("RefreshServer")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> RefreshServer([FromBody] RefreshServerRequest request, CancellationToken cancellationToken, [FromQuery] bool background = false)
        {
            if (string.IsNullOrEmpty(request?.ServerId))
            {
                return BadRequest(new { success = false, message = "serverId is required" });
            }

            if (background)
            {
                if (Plugin.Instance?.Configuration?.RemoteServers?.Any(s => s.Id == request.ServerId && s.Enabled) != true)
                    return BadRequest(new { success = false, message = "This friend is unavailable or disabled. Check Friends and try again." });
                var lifetime = HttpContext.RequestServices.GetService(typeof(Microsoft.Extensions.Hosting.IHostApplicationLifetime)) as Microsoft.Extensions.Hosting.IHostApplicationLifetime;
                var started = _syncService.TryStartBackgroundSync(request.ServerId, lifetime?.ApplicationStopping ?? CancellationToken.None);
                return Ok(new { success = true, started, message = started ? "Retrying this friend’s libraries" : "A sync is already running" });
            }

            var result = await _syncService.SyncServerAsync(request.ServerId, cancellationToken).ConfigureAwait(false);
            return Ok(new { result.Success, result.Message, result.ItemCount, result.FailedSources });
        }

        [HttpPost("ProvisionLibraries")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> ProvisionLibraries(CancellationToken cancellationToken)
        {
            await _provisioning.EnsureLibrariesAsync(cancellationToken).ConfigureAwait(false);
            return Ok(new { success = true, message = "Libraries provisioned" });
        }

        #endregion

        #region Mappings

        [HttpGet("Mappings")]
        [Authorize(Policy = "RequiresElevation")]
        public ActionResult<List<LibraryMapping>> GetMappings()
            => Ok(Plugin.Instance?.Configuration?.LibraryMappings ?? new List<LibraryMapping>());

        #endregion

        #region Status / Progress

        [HttpGet("FriendLibrary")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetFriendLibrary(CancellationToken cancellationToken)
        {
            Response.Headers.CacheControl = "private, no-store";
            var config = Plugin.Instance?.Configuration;
            if (config == null) return StatusCode(503);
            return Ok(FriendLibrary.Count(config, _cache, _libraryManager, _federationManager.ComputeItemId, cancellationToken));
        }

        [HttpGet("Status")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetStatus()
        {
            var config = Plugin.Instance?.Configuration;

            // Assembly version, not meta.json - meta is the repository's release
            // manifest (never shipped inside the plugin), while the assembly
            // version is what's actually running, set from the same number in the
            // .csproj on every build. GetPeerSystemInfo already uses this exact
            // pattern for the remote-side version it reports on Test.
            var pluginVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString();

            return Ok(new
            {
                totalServers = config?.RemoteServers?.Count ?? 0,
                activeServers = config?.RemoteServers?.Count(s => s.Enabled) ?? 0,
                federatedItems = _federationManager.Cache.Count,
                downloadRecordsAvailable = DownloadedFileRegistry.Available,
                pluginVersion,

                // Never refreshed comes back as DateTime.MinValue, not null - null it
                // here so the config page's "d.lastRefresh ? ... : 'Never'" check
                // actually works instead of formatting 0001-01-01 into something like
                // "12/31/1" (year 1, off by a day from the UTC->local conversion).
                lastRefresh = _federationManager.Cache.LastRefresh == DateTime.MinValue
                    ? (DateTime?)null
                    : _federationManager.Cache.LastRefresh,

                // Whether the last sync actually worked. Without this the page can
                // only show counts, which look identical whether federation is
                // healthy or has been failing every cycle for hours.
                lastSync = _syncService.LastSync == null ? null : new
                {
                    finishedUtc = _syncService.LastSync.FinishedUtc,
                    success = _syncService.LastSync.Success,
                    message = _syncService.LastSync.Message,
                    itemCount = _syncService.LastSync.ItemCount,
                    failedSources = _syncService.LastSync.FailedSources
                },
                servers = (config?.RemoteServers ?? new List<RemoteServer>()).Select(s => new
                {
                    id = s.Id,
                    name = s.Name,
                    enabled = s.Enabled,
                    streamingMode = s.StreamingMode.ToString(),
                    reachability = (_availability.GetAvailability(s.Id)?.Reachability ?? ServerReachability.Unknown).ToString(),
                    lastCheckedUtc = _availability.GetAvailability(s.Id)?.LastCheckedUtc,
                    lastOnlineUtc = _availability.GetAvailability(s.Id)?.LastOnlineUtc,
                    lastError = _availability.GetAvailability(s.Id)?.LastError,
                    forecast = _availability.GetForecast(s.Id).Forecast.ToString(),
                    forecastConfidence = _availability.GetForecast(s.Id).Confidence
                }).ToList()
            });
        }

        /// <summary>
        /// Recent plugin log lines for the dashboard Log tab. Information,
        /// warnings, and errors from this plugin only — not the whole Jellyfin
        /// server log.
        /// </summary>
        [HttpGet("Logs")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetLogs(
            [FromQuery] string? minLevel,
            [FromQuery] long afterId = 0,
            [FromQuery] int limit = 200)
        {
            var entries = _logBuffer.Snapshot(minLevel, afterId, limit);
            return Ok(new
            {
                entries = entries.Select(e => new
                {
                    id = e.Id,
                    timestampUtc = e.TimestampUtc,
                    level = e.Level,
                    category = e.Category,
                    message = e.Message,
                    detail = e.Detail
                }).ToList()
            });
        }

        [HttpPost("Logs/Clear")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult ClearLogs()
        {
            _logBuffer.Clear();
            return Ok(new { success = true });
        }

        /// <summary>
        /// Current reachability for every friend server, as last observed by the
        /// background availability pinger (see
        /// <see cref="FederationAvailabilityService"/>). Backs the Friends list
        /// online/offline badges. Never triggers a probe itself - use
        /// <see cref="RescanAvailability"/> for an on-demand round.
        /// </summary>
        [HttpGet("Availability")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetAvailability()
        {
            var config = Plugin.Instance?.Configuration;
            return Ok((config?.RemoteServers ?? new List<RemoteServer>()).Select(s =>
            {
                var snapshot = _availability.GetAvailability(s.Id);
                return new
                {
                    serverId = s.Id,
                    serverName = s.Name,
                    enabled = s.Enabled,
                    reachability = (snapshot?.Reachability ?? ServerReachability.Unknown).ToString(),
                    lastCheckedUtc = snapshot?.LastCheckedUtc,
                    lastOnlineUtc = snapshot?.LastOnlineUtc,
                    lastError = snapshot?.LastError
                };
            }).ToList());
        }

        /// <summary>
        /// Runs one availability probe round on demand and re-reconciles every
        /// mapping so newly-offline servers hide and returned servers re-show
        /// immediately, without waiting for the next background round or sync.
        /// Nothing is deleted from the cache or the database either way.
        /// </summary>
        [HttpPost("Availability/Rescan")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> RescanAvailability(CancellationToken cancellationToken)
        {
            await _availability.EnsureProbedAsync(cancellationToken).ConfigureAwait(false);
            var config = Plugin.Instance?.Configuration;
            foreach (var mapping in config?.LibraryMappings ?? new List<LibraryMapping>())
            {
                await _persistence.ReconcileMappingAsync(mapping, cancellationToken).ConfigureAwait(false);
            }

            return await Task.FromResult(Ok(new { success = true })).ConfigureAwait(false);
        }

        /// <summary>
        /// Per friend library sync state for the settings page: what each library
        /// will transfer (known before downloading), progress while a sync runs,
        /// and how the last attempt ended.
        /// </summary>
        [HttpGet("Sync/Status")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetSyncStatus()
        {
            _syncService.ForgetUnconfiguredLibraries(Plugin.Instance?.Configuration);
            var status = _syncService.Status.ReadRun();
            return Ok(new
            {
                runId = status.RunId,
                running = status.Running,
                startedUtc = status.StartedUtc,
                finishedUtc = status.FinishedUtc,
                covers = _persistence.CoverReports(Plugin.Instance?.Configuration).Select(c => new
                {
                    library = c.Library, total = c.Checked, matched = c.Matched, online = c.Online, wide = c.Wide, missing = c.Missing
                }),
                libraries = status.Libraries.Select(s => new
                {
                    runId = s.RunId,
                    key = s.Key,
                    serverId = s.ServerId,
                    serverName = s.ServerName,
                    remoteLibraryName = s.RemoteLibraryName,
                    localLibraryName = s.LocalLibraryName,
                    state = s.State,
                    reused = s.Reused,
                    mode = s.Mode,
                    total = s.Total,
                    toDownload = s.ToDownload,
                    downloaded = s.Downloaded,
                    checkpointed = s.Checkpointed,
                    toRemove = s.ToRemove,
                    bytesReceived = s.BytesReceived,
                    removed = s.Removed,
                    waitingRemovals = s.WaitingRemovals,
                    heldRemovals = s.HeldRemovals,
                    error = s.Error,
                    lastAttemptUtc = s.LastAttemptUtc,
                    lastSuccessUtc = s.LastSuccessUtc,
                    lastTotal = s.LastTotal
                })
            });
        }

        /// <summary>
        /// The admin confirms a large removal that a sync held back (see
        /// FederationSyncService.PruneSafely); a sync starts and carries it out.
        /// </summary>
        [HttpPost("Sync/ConfirmRemoval")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult ConfirmRemoval([FromBody] ConfirmRemovalBody? body)
        {
            _syncService.EnsureStatusLoaded();
            var library = _syncService.Status.Snapshot().FirstOrDefault(s => string.Equals(s.Key, body?.Key, StringComparison.OrdinalIgnoreCase));
            if (library == null || !_cache.ApprovePendingRemoval(FederationItemCache.RemovalKey(library.LocalLibraryName, library.ServerId)))
            {
                return BadRequest(new { success = false, message = "There is no held removal for this library any more." });
            }

            var lifetime = HttpContext.RequestServices.GetService(typeof(Microsoft.Extensions.Hosting.IHostApplicationLifetime)) as Microsoft.Extensions.Hosting.IHostApplicationLifetime;
            var started = _syncService.TryStartSyncAll(lifetime?.ApplicationStopping ?? CancellationToken.None);
            return Ok(new
            {
                success = true,
                started,
                message = started ? "Confirmed. The titles are removed by the sync that just started." : "Confirmed. The titles are removed by the next sync."
            });
        }

        /// <summary>
        /// Deletes everything in one friend library, recreates the library, and
        /// downloads it again (see FederationSyncService.TryStartFullResync).
        /// </summary>
        [HttpPost("Sync/FullResync")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult FullResync([FromBody] FullResyncBody? body)
        {
            var mapping = Plugin.Instance?.Configuration?.LibraryMappings?
                .FirstOrDefault(m => string.Equals(m.LocalLibraryName, body?.LocalLibraryName, StringComparison.OrdinalIgnoreCase));
            if (mapping == null || string.IsNullOrWhiteSpace(mapping.LocalLibraryName))
            {
                return BadRequest(new { success = false, message = "This library is not configured any more." });
            }

            _syncService.EnsureStatusLoaded();
            var provisioning = _provisioning;
            var lifetime = HttpContext.RequestServices.GetService(typeof(Microsoft.Extensions.Hosting.IHostApplicationLifetime)) as Microsoft.Extensions.Hosting.IHostApplicationLifetime;
            var started = _syncService.TryStartFullResync(
                mapping,
                async ct =>
                {
                    // Only plugin-owned libraries are deleted; from a library of your
                    // own only the plugin's folder is detached and attached again.
                    await provisioning.RemoveLibraryAsync(mapping.LocalLibraryName).ConfigureAwait(false);

                    // Use the settings as they are now: the library may have been
                    // removed or changed while it was being emptied.
                    var current = Plugin.Instance?.Configuration?.LibraryMappings?
                        .FirstOrDefault(m => string.Equals(m.LocalLibraryName, mapping.LocalLibraryName, StringComparison.OrdinalIgnoreCase));
                    if (current != null && current.Enabled && current.AutoProvision)
                    {
                        await provisioning.EnsureLibraryAsync(current, ct).ConfigureAwait(false);
                    }
                },
                lifetime?.ApplicationStopping ?? CancellationToken.None);
            return Ok(new
            {
                success = started,
                started,
                message = started
                    ? "Full resync started: " + mapping.LocalLibraryName + " is emptied, recreated and downloaded again."
                    : "A sync is running. Try again when it has finished."
            });
        }

        [HttpGet("Progress/{operationId}")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetProgress(string operationId)
        {
            var progress = SyncProgressTracker.Get(operationId);
            if (progress == null)
            {
                return NotFound(new { error = "Operation not found" });
            }

            return Ok(new
            {
                operationId = progress.OperationId,
                processedItems = progress.ProcessedItems,
                status = progress.Status,
                isComplete = progress.IsComplete,
                success = progress.Success,
                elapsedSeconds = progress.ElapsedTime.TotalSeconds
            });
        }

        /// <summary>
        /// Admin-triggered: downloads a federated item's media file to this server so
        /// it becomes a normal local item, no longer dependent on the friend's server.
        /// Starts a background job and returns immediately; poll
        /// <see cref="GetDownloadProgress"/> for status.
        /// </summary>
        [HttpPost("Download")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult StartDownload([FromBody] DownloadItemBody body)
        {
            var (success, message, operationId) = _downloadService.StartDownload(body?.ItemId ?? string.Empty, body?.Destination);
            return success
                ? Ok(new { success, message, operationId })
                : BadRequest(new { success, message });
        }

        /// <summary>
        /// Where "download to this server" can put files: each library with a
        /// folder of its own, plus the configured default. A new folder is given
        /// as "folder:&lt;name or /full/path&gt;".
        /// </summary>
        [HttpGet("Download/Destinations")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetDownloadDestinations()
        {
            var options = DownloadDestinations.List(_libraryManager.GetVirtualFolders(), Plugin.Instance?.DataFolderPath);
            return Ok(new
            {
                defaultDestination = Plugin.Instance?.Configuration?.DownloadDestination ?? DownloadDestinations.Auto,
                options = options.Select(o => new { id = o.Id, name = o.Name, path = o.Path, collectionType = o.CollectionType })
            });
        }

        /// <summary>Sets where downloads go when the admin doesn't pick.</summary>
        [HttpPost("Settings/DownloadDestination")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult SetDownloadDestination([FromBody] DownloadDestinationBody body)
        {
            var config = Plugin.Instance?.Configuration;
            if (config == null)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { success = false, message = "Plugin not ready." });
            }

            var value = string.IsNullOrWhiteSpace(body?.Destination) ? DownloadDestinations.Auto : body.Destination.Trim();
            var check = DownloadDestinations.Resolve(value, "Movie", _libraryManager.GetVirtualFolders(), Plugin.Instance?.DataFolderPath, FederationDownloadService.GetDownloadsRoot());
            if (!check.Ok)
            {
                return BadRequest(new { success = false, message = check.Error });
            }

            config.DownloadDestination = value;
            Plugin.Instance!.SaveConfiguration();
            return Ok(new { success = true, message = "Download destination saved.", destination = value });
        }

        /// <summary>
        /// Polls the progress of a "download to server" job started via
        /// <see cref="StartDownload"/>.
        /// </summary>
        [HttpGet("Download/Progress/{operationId}")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetDownloadProgress(string operationId)
        {
            var progress = DownloadProgressTracker.Get(operationId);
            if (progress == null)
            {
                return NotFound(new { error = "Operation not found" });
            }

            return Ok(new
            {
                operationId = progress.OperationId,
                itemName = progress.ItemName,
                percentComplete = progress.PercentComplete,
                status = progress.Status,
                isComplete = progress.IsComplete,
                paused = progress.Paused,
                success = progress.Success,
                bytesDownloaded = progress.BytesDownloaded,
                totalBytes = progress.TotalBytes,
                bytesPerSecond = progress.BytesPerSecond,
                destinationPath = progress.DestinationPath
            });
        }

        /// <summary>
        /// Admin-triggered: lists every tracked download (active or recently
        /// finished) - backs the dashboard's Downloads section and the
        /// cover-art progress ring shown on cards site-wide via the client
        /// badge script.
        /// </summary>
        [HttpGet("Downloads")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetDownloads()
        {
            var downloads = DownloadProgressTracker.GetAll().Select(d => new
            {
                operationId = d.OperationId,
                localItemId = d.LocalItemId,
                itemName = d.ItemName,
                percentComplete = d.PercentComplete,
                status = d.Status,
                isComplete = d.IsComplete,
                paused = d.Paused,
                success = d.Success,
                bytesDownloaded = d.BytesDownloaded,
                totalBytes = d.TotalBytes,
                bytesPerSecond = d.BytesPerSecond,
                destinationPath = d.DestinationPath,
                startTime = d.StartTime
            });

            return Ok(downloads);
        }

        #region Browse & Selective Download

        // A Plex/external source that is offline throws from its client. Answer
        // with a readable 503 instead of Jellyfin's bare 500 so the Downloads tab
        // can say which server is unreachable rather than breaking.
        // Plex has no paged "all items" call, so every Browse page used to refetch
        // the whole library. Scrolling a big library now reuses one fetch for a
        // minute. Failures are never cached; the map is small and self-bounding.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime FetchedUtc, IReadOnlyList<ExternalItem> Items)> BrowseExternalItemsCache = new(StringComparer.Ordinal);
        internal static readonly TimeSpan BrowseExternalItemsTtl = TimeSpan.FromSeconds(60);
        private static readonly PlaybackRequestGate BrowseFetches = new();

        // A saved server can be reconnected to a different account under the same id.
        // Scope both completed snapshots and concurrent fetches to the actual account.
        private static string BrowseKey(RemoteServer server, string libraryId) => Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                server.Kind, server.Id, server.Url, server.UserId, server.ApiKey, libraryId
            })));

        internal static async Task<IReadOnlyList<ExternalItem>?> GetBrowseExternalItemsAsync(
            IExternalCatalogProvider provider, RemoteServer server, string libraryId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = BrowseKey(server, libraryId);
            var ttl = FlexPrivacy.IsFlex(server) ? TimeSpan.FromMinutes(10) : BrowseExternalItemsTtl;
            using (await BrowseFetches.EnterAsync(key, cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (key != BrowseKey(server, libraryId)) return null;
                if (BrowseExternalItemsCache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.FetchedUtc < ttl)
                {
                    return hit.Items;
                }
                var items = await provider.GetAllItemsAsync(server, libraryId, cancellationToken).ConfigureAwait(false);
                if (items == null || key != BrowseKey(server, libraryId)) return null;
                lock (BrowseExternalItemsCache)
                {
                    if (BrowseExternalItemsCache.Count >= 32 && !BrowseExternalItemsCache.ContainsKey(key))
                    {
                        var oldest = BrowseExternalItemsCache.ToArray().MinBy(p => p.Value.FetchedUtc);
                        if (oldest.Key != null) BrowseExternalItemsCache.TryRemove(oldest.Key, out _);
                    }
                    BrowseExternalItemsCache[key] = (DateTime.UtcNow, items);
                }
                return items;
            }

        }

        internal static void ClearBrowseExternalItemsCache() => BrowseExternalItemsCache.Clear();

        internal static bool IsExternalSourceFailure(Exception ex, CancellationToken cancellationToken)
            => !cancellationToken.IsCancellationRequested
                && ex is InvalidOperationException or HttpRequestException or TaskCanceledException or System.IO.IOException;

        internal static ObjectResult ExternalSourceUnavailable(RemoteServer server)
            => new ObjectResult(new
            {
                success = false,
                message = $"{server.Name} can't be reached right now, so its catalog can't be browsed. Downloads you queue from it wait until it is back online."
            })
            { StatusCode = StatusCodes.Status503ServiceUnavailable };

        /// <summary>
        /// Lists the libraries a connected server exposes, for the Browse tab's
        /// server picker. Works for a Jellyfin peer (native <c>Peer/Libraries</c>)
        /// and an external kind (Plex today, via its <see cref="IExternalCatalogProvider"/>)
        /// alike - the same duality <see cref="TestServer"/> already routes on.
        /// </summary>
        [HttpGet("Browse/{serverId}/Libraries")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> BrowseLibraries(string serverId, CancellationToken cancellationToken)
        {
            var server = Plugin.Instance?.Configuration?.RemoteServers?.FirstOrDefault(s => s.Id == serverId);
            if (server == null)
            {
                return NotFound(new { success = false, message = "Server not found." });
            }

            if (server.Kind != ServerKind.Jellyfin)
            {
                var provider = _externalCatalogs.For(server);
                List<ExternalLibrary> libs;
                try
                {
                    libs = provider == null
                        ? new List<ExternalLibrary>()
                        : (await provider.GetAllLibrariesAsync(server, cancellationToken).ConfigureAwait(false)).ToList();
                }
                catch (Exception ex) when (IsExternalSourceFailure(ex, cancellationToken))
                {
                    return ExternalSourceUnavailable(server);
                }

                return Ok(libs.Select(l => new { id = l.Id, name = l.Name }).ToList());
            }

            var client = _clientFactory.GetClient(server);
            var views = await client.GetLibrariesAsync(cancellationToken).ConfigureAwait(false);
            return Ok((views ?? new List<MediaBrowser.Model.Dto.BaseItemDto>()).Select(v => new { id = v.Id.ToString(), name = v.Name }).ToList());
        }

        /// <summary>
        /// Lists the items under one library on a connected server, paginated -
        /// backs the Browse tab's item grid. Native ids only: the returned
        /// <c>id</c> is directly what <see cref="BrowseDownload"/> expects back,
        /// whether that is a Jellyfin peer's own item Guid or a Plex
        /// <see cref="ExternalItem.NativeId"/> rating key.
        /// </summary>
        [HttpGet("Browse/{serverId}/Items")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> BrowseItems(
            string serverId,
            [FromQuery] string libraryId,
            [FromQuery] string? type,
            [FromQuery] string? sort,
            [FromQuery] int startIndex,
            [FromQuery] int? limit,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(libraryId))
            {
                return BadRequest(new { success = false, message = "libraryId is required." });
            }

            var server = Plugin.Instance?.Configuration?.RemoteServers?.FirstOrDefault(s => s.Id == serverId);
            if (server == null)
            {
                return NotFound(new { success = false, message = "Server not found." });
            }

            // Capped well below what a client could ask for - a friend's library
            // can run into the tens of thousands of items, and this is a synchronous
            // per-request fetch (unlike the paged background sync), not something
            // to let balloon into a multi-minute remote call.
            var pageSize = Math.Clamp(limit ?? 60, 1, 200);

            // TV browsing lists Series here, not Episode - a flat page of the
            // most-recently-added episodes across every show reads as random to
            // an admin looking for "the episodes of this show". Episode is still
            // accepted for callers that genuinely want a flat episode list (none
            // currently do), and one show's own episodes are fetched in order via
            // BrowseSeriesEpisodes once its card is opened.
            var requestedKind = type switch
            {
                _ when string.Equals(type, "Episode", StringComparison.OrdinalIgnoreCase) => Jellyfin.Data.Enums.BaseItemKind.Episode,
                _ when string.Equals(type, "Series", StringComparison.OrdinalIgnoreCase) => Jellyfin.Data.Enums.BaseItemKind.Series,
                _ => Jellyfin.Data.Enums.BaseItemKind.Movie
            };

            // Local duplicate index used only for the "!" badge. The old code
            // loaded every local movie/series row plus full provider-id maps on
            // every Browse page turn - on a large local library that DB read
            // alone dwarfed the WAN fetch, and the per-item scan below was
            // O(local x page x keys). Now: only the dedup provider-id values,
            // built once and cached for a minute (see BuildLocalDedupIndex).
            var dedupIndex = BuildLocalDedupIndex(requestedKind);

            bool HasLocalCopy(MediaBrowser.Model.Dto.BaseItemDto remote)
                => HasEquivalentLocalCopy(
                    remote,
                    dedupIndex,
                    Plugin.Instance?.Configuration?.DedupProviderIds ?? new List<string> { "imdb", "tmdb", "tvdb" });

            if (server.Kind != ServerKind.Jellyfin)
            {
                // GetAllItemsAsync, not GetItemsAsync - Browse is ad-hoc exploration
                // independent of AllowedExternalLibraryIds sync consent (see that
                // interface method's own doc comment). Using the sync-gated variant
                // here made Browse come back empty for any library not yet allowed
                // for auto-sync, even though nothing about looking at it or
                // downloading one item requires that consent.
                var provider = _externalCatalogs.For(server);
                IReadOnlyList<ExternalItem>? items;
                try
                {
                    items = provider == null
                        ? null
                        : await GetBrowseExternalItemsAsync(provider, server, libraryId, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsExternalSourceFailure(ex, cancellationToken))
                {
                    return ExternalSourceUnavailable(server);
                }
                var page = (items ?? new List<ExternalItem>())
                    .Where(i => i.Dto.Type == requestedKind)
                    .OrderByDescending(i => i.Dto.DateCreated)
                    .ThenBy(i => i.Dto.Name, StringComparer.OrdinalIgnoreCase)
                    .Skip(Math.Max(0, startIndex))
                    .Take(pageSize);
                return Ok(page.Select(i => new
                {
                    sourceServerId = server.Id,
                    id = i.NativeId,
                    name = i.Dto.Name,
                    type = i.Dto.Type.ToString(),
                    year = i.Dto.ProductionYear,
                    dateCreated = i.Dto.DateCreated,
                    hasLocalCopy = HasLocalCopy(i.Dto),
                    seriesName = i.Dto.SeriesName,
                    parentIndexNumber = i.Dto.ParentIndexNumber,
                    indexNumber = i.Dto.IndexNumber,
                    overview = i.Dto.Overview,
                    genres = i.Dto.Genres,
                    officialRating = i.Dto.OfficialRating,
                    communityRating = i.Dto.CommunityRating
                }).ToList());
            }

            var client = _clientFactory.GetClient(server);
            var ownedPage = await PeerCatalogPage.ReadAsync(
                (offset, count) => client.GetItemsAsync(
                    mediaType: requestedKind.ToString(), parentId: libraryId,
                    startIndex: offset, limit: count, sortBy: "DateCreated", sortOrder: "Descending",
                    cancellationToken: cancellationToken, slim: true), startIndex, pageSize, cancellationToken).ConfigureAwait(false);
            if (ownedPage == null) return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The selected server's catalog could not be read. Retry without changing the source." });
            Response.Headers["X-Federation-Next-Start"] = ownedPage.NextStartIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var jfItems = ownedPage.Items;
            return Ok((jfItems ?? new List<MediaBrowser.Model.Dto.BaseItemDto>()).Select(i => new
            {
                sourceServerId = server.Id,
                id = i.Id.ToString(),
                name = i.Name,
                type = i.Type.ToString(),
                year = i.ProductionYear,
                dateCreated = i.DateCreated,
                hasLocalCopy = HasLocalCopy(i),
                seriesName = i.SeriesName,
                parentIndexNumber = i.ParentIndexNumber,
                indexNumber = i.IndexNumber,
                overview = i.Overview,
                genres = i.Genres,
                officialRating = i.OfficialRating,
                communityRating = i.CommunityRating
            }).ToList());
        }

        /// <summary>
        /// Lists one TV show's episodes, across every season, in watch order -
        /// backs the drill-down from a show card in <see cref="BrowseItems"/>'s
        /// Series listing. Deliberately a separate endpoint rather than folding
        /// "parentId=seriesId" into <see cref="BrowseItems"/>: that endpoint's
        /// paging/sort story (newest-added-first, page size capped well below a
        /// full show) is for browsing a whole library, not for showing one
        /// show's episode list, which needs season/episode order instead and is
        /// small enough that it is not worth paginating.
        /// </summary>
        [HttpGet("Browse/{serverId}/Series/{seriesId}/Episodes")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> BrowseSeriesEpisodes(
            string serverId,
            string seriesId,
            [FromQuery] string? libraryId,
            CancellationToken cancellationToken)
        {
            var server = Plugin.Instance?.Configuration?.RemoteServers?.FirstOrDefault(s => s.Id == serverId);
            if (server == null)
            {
                return NotFound(new { success = false, message = "Server not found." });
            }

            var dedupIndex = BuildLocalDedupIndex(Jellyfin.Data.Enums.BaseItemKind.Episode);

            bool HasLocalCopy(MediaBrowser.Model.Dto.BaseItemDto remote)
                => HasEquivalentLocalCopy(
                    remote,
                    dedupIndex,
                    Plugin.Instance?.Configuration?.DedupProviderIds ?? new List<string> { "imdb", "tmdb", "tvdb" });

            List<(string Id, MediaBrowser.Model.Dto.BaseItemDto Dto)> episodes;

            if (server.Kind != ServerKind.Jellyfin)
            {
                if (string.IsNullOrWhiteSpace(libraryId))
                {
                    return BadRequest(new { success = false, message = "libraryId is required." });
                }

                var provider = _externalCatalogs.For(server);
                IReadOnlyList<ExternalItem>? items;
                try
                {
                    items = provider == null
                        ? null
                        : await GetBrowseExternalItemsAsync(provider, server, libraryId, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsExternalSourceFailure(ex, cancellationToken))
                {
                    return ExternalSourceUnavailable(server);
                }
                if (items == null)
                {
                    return Ok(new List<object>());
                }

                var series = items.FirstOrDefault(i => i.NativeId == seriesId && i.Dto.Type == Jellyfin.Data.Enums.BaseItemKind.Series);
                if (series == null)
                {
                    return Ok(new List<object>());
                }

                episodes = items
                    .Where(i => i.Dto.Type == Jellyfin.Data.Enums.BaseItemKind.Episode && i.Dto.SeriesId == series.Dto.Id)
                    .OrderBy(i => i.Dto.ParentIndexNumber ?? 0)
                    .ThenBy(i => i.Dto.IndexNumber ?? 0)
                    .Select(i => (i.NativeId, i.Dto))
                    .ToList();
            }
            else
            {
                var client = _clientFactory.GetClient(server);

                // Recursive on the receiving side (see Peer/Items) means ParentId
                // matches every descendant, not just direct children, so this
                // reaches episodes through their season without needing to
                // enumerate seasons here at all.
                var ownedPage = await PeerCatalogPage.ReadAsync(
                    (offset, count) => client.GetItemsAsync(mediaType: "Episode", parentId: seriesId,
                        startIndex: offset, limit: count, sortBy: "EpisodeOrder", sortOrder: "Ascending",
                        cancellationToken: cancellationToken, slim: true), 0, 20000, cancellationToken).ConfigureAwait(false);
                if (ownedPage == null) return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "The selected server's episodes could not be read completely. Retry." });
                var jfItems = ownedPage.Items;
                episodes = (jfItems ?? new List<MediaBrowser.Model.Dto.BaseItemDto>())
                    .Select(i => (i.Id.ToString(), i))
                    .ToList();
            }

            return Ok(episodes.Select(e => new
            {
                sourceServerId = server.Id,
                id = e.Id,
                name = e.Dto.Name,
                type = e.Dto.Type.ToString(),
                seriesName = e.Dto.SeriesName,
                parentIndexNumber = e.Dto.ParentIndexNumber,
                indexNumber = e.Dto.IndexNumber,
                dateCreated = e.Dto.DateCreated,
                hasLocalCopy = HasLocalCopy(e.Dto),
                overview = e.Dto.Overview,
                communityRating = e.Dto.CommunityRating
            }).ToList());
        }

        // Dedicated, short-timeout client for the browse-time image proxy below -
        // a cover image is small and should fail fast rather than hang a page
        // load; the long-timeout DownloadHttpClient equivalents elsewhere exist
        // for whole media files, which this is not.
        private static readonly HttpClient BrowseImageHttpClient = new HttpClient(FederationHttp.Handler(useCookies: false)) { Timeout = TimeSpan.FromSeconds(15) };

        /// <summary>
        /// Cover art for a whole Browse grid page, proxied through this server
        /// so neither kind of remote credential ever reaches the admin's
        /// browser: a Jellyfin peer uses short-lived, item-scoped Image tokens
        /// and Plex uses an internal whole-server token. One call covers up to
        /// 60 items in a single WAN round trip per source kind, instead of one
        /// round trip per poster plus one per image fetch. Items whose artwork
        /// is already mirrored locally (see BrowseImage) are skipped without
        /// any remote call; invisible/unknown ids come back as null entries.
        /// The single-item <see cref="BrowseImage"/> route stays for the info
        /// modal and episode rows.
        /// </summary>
        [HttpPost("Browse/{serverId}/Images")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> BrowseImages(string serverId, [FromBody] BrowseImagesBody body, CancellationToken cancellationToken)
        {
            var server = Plugin.Instance?.Configuration?.RemoteServers?.FirstOrDefault(s => s.Id == serverId);
            if (server == null)
            {
                return NotFound();
            }

            var ids = (body?.ItemIds ?? new List<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(60)
                .ToList();
            if (ids.Count == 0)
            {
                return Ok(new List<object>());
            }

            // Locally mirrored artwork first (same rule as BrowseImage): no
            // remote call at all for items reconciliation already mirrored.
            // Resolved through the existing remote-to-local index
            // (TryGetLocalKeyForRemoteItem) rather than the uncommitted
            // GetEntryForRemoteItem helper, so this file stands alone.
            var pending = new List<string>(ids.Count);
            var localHits = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawId in ids)
            {
                Guid remoteGuid;
                var hasRemoteGuid = server.Kind == ServerKind.Plex
                    ? (remoteGuid = ExternalItemIds.PlexRatingKeyToGuid(rawId)) != Guid.Empty
                    : Guid.TryParse(rawId, out remoteGuid);
                if (hasRemoteGuid)
                {
                    var localKey = _cache.TryGetLocalKeyForRemoteItem(server.Id, remoteGuid);
                    var cachedEntry = localKey == null ? null : _cache.GetEntryByKey(localKey);
                    var primary = cachedEntry?.GetPrimarySource();
                    if (cachedEntry != null
                        && primary?.ServerId == server.Id
                        && primary.RemoteItemId == remoteGuid)
                    {
                        var localItem = _libraryManager.GetItemById(_federationManager.ComputeItemId(cachedEntry));
                        if (localItem?.HasImage(MediaBrowser.Model.Entities.ImageType.Primary, 0) == true)
                        {
                            localHits[rawId] = "local";
                            continue;
                        }
                    }
                }

                pending.Add(rawId);
            }

            var remoteImages = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            // Never turn a Flex grid into a per-card metadata + image burst.
            // A deliberate single-title detail request can still fetch its artwork.
            if (pending.Count > 0 && !FlexPrivacy.IsFlex(server))
            {
                if (server.Kind != ServerKind.Jellyfin)
                {
                    var provider = _externalCatalogs.For(server);
                    if (provider != null)
                    {
                        // Bound: one slow Plex metadata lookup must not hold the
                        // whole page. 8 at a time keeps a 60-poster grid to a
                        // handful of sequential batches instead of 60 serial
                        // calls or a 60-wide burst against the friend's server.
                        using var gate = new SemaphoreSlim(8);
                        var tasks = pending.Select(async rawId =>
                        {
                            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                            try
                            {
                                var images = await provider.GetImagesAsync(server, rawId, cancellationToken).ConfigureAwait(false);
                                return (rawId, images?.PrimaryUrl);
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                _logger.LogDebug(ex, "[Federation] Browse batch image lookup failed for {Server}/{Item}", server.Name, rawId);
                                return (rawId, (string?)null);
                            }
                            finally
                            {
                                gate.Release();
                            }
                        });
                        foreach (var (rawId, url) in await Task.WhenAll(tasks).ConfigureAwait(false))
                        {
                            remoteImages[rawId] = url;
                        }
                    }
                }
                else
                {
                    var client = _clientFactory.GetClient(server);
                    var tokens = await client.GetImageTokensAsync(pending, cancellationToken).ConfigureAwait(false);
                    foreach (var rawId in pending)
                    {
                        tokens.TryGetValue(rawId, out var token);
                        remoteImages[rawId] = token == null
                            ? null
                            : $"{server.Url.TrimEnd('/')}/Plugins/Federation/Peer/Images/{rawId}/Primary?token={Uri.EscapeDataString(token)}&maxWidth={BrowseImagePolicy.GridPosterMaxWidth}";
                    }
                }
            }

            // Fetch bytes here (never hand credential-bearing URLs to the
            // browser), 8 at a time for the same reason as above. Responses are
            // data URLs keyed by item id, so the grid can paint posters without
            // 60 separate authenticated fetches from the admin's browser.
            using var fetchGate = new SemaphoreSlim(8);
            var fetches = ids.Select(async rawId =>
            {
                if (localHits.ContainsKey(rawId))
                {
                    return (rawId, (string?)null, true);
                }

                if (!remoteImages.TryGetValue(rawId, out var url) || string.IsNullOrEmpty(url))
                {
                    return (rawId, (string?)null, false);
                }

                await fetchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    if (FlexPrivacy.IsFlex(server)) JellyfinAccountCatalogProvider.Authorize(request, server);
                    using var imageDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    imageDeadline.CancelAfter(TimeSpan.FromSeconds(15));
                    using var response = await (FlexPrivacy.IsFlex(server) ? FlexTransport.Client : BrowseImageHttpClient).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, imageDeadline.Token).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode
                        || !BrowseImagePolicy.TryGetContentType(response.Content.Headers.ContentType?.MediaType, out var contentType))
                    {
                        return (rawId, (string?)null, false);
                    }

                    var bytes = await HttpContentReader.ReadBytesAsync(response.Content, BrowseImagePolicy.MaximumBytes, imageDeadline.Token).ConfigureAwait(false);
                    if (bytes.Length == 0)
                    {
                        return (rawId, (string?)null, false);
                    }

                    return (rawId, (string?)$"data:{contentType};base64,{Convert.ToBase64String(bytes)}", false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "[Federation] Browse batch image fetch failed for {Server}/{Item}", server.Name, rawId);
                    return (rawId, (string?)null, false);
                }
                finally
                {
                    fetchGate.Release();
                }
            });

            var results = (await Task.WhenAll(fetches).ConfigureAwait(false))
                .Select(r => new { itemId = r.rawId, dataUrl = r.Item2, local = r.Item3 })
                .ToList();
            return Ok(results);
        }

        /// <summary>
        /// Cover art for one item in the Browse tab's catalog grid. Same proxy
        /// rules as <see cref="BrowseImages"/> - kept for the info modal and
        /// episode rows, which need one poster outside the batch path.
        /// responses. Locally mirrored artwork is served first; otherwise the
        /// image is proxied through this server so neither kind of remote
        /// credential ever reaches the admin's browser.
        /// </summary>
        [HttpGet("Browse/{serverId}/Image")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> BrowseImage(string serverId, [FromQuery] string itemId, CancellationToken cancellationToken)
        {
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            if (string.IsNullOrWhiteSpace(itemId))
            {
                return NotFound();
            }

            var server = Plugin.Instance?.Configuration?.RemoteServers?.FirstOrDefault(s => s.Id == serverId);
            if (server == null)
            {
                return NotFound();
            }

            // Reconciliation mirrors indexed source artwork into Jellyfin's own
            // image store. Prefer that copy so opening Downloads/search grids is
            // instant and still looks complete while a friend is temporarily
            // offline. Only reuse it when this server is the entry's primary
            // source; a deduplicated fallback server may have different custom
            // artwork and must not be mislabeled as the selected server's copy.
            // Resolved through the existing remote-to-local index
            // (TryGetLocalKeyForRemoteItem), not the uncommitted
            // GetEntryForRemoteItem helper, so this file stands alone.
            Guid remoteGuid;
            var hasRemoteGuid = server.Kind == ServerKind.Plex
                ? (remoteGuid = ExternalItemIds.PlexRatingKeyToGuid(itemId)) != Guid.Empty
                : Guid.TryParse(itemId, out remoteGuid);
            if (hasRemoteGuid)
            {
                var localKey = _cache.TryGetLocalKeyForRemoteItem(server.Id, remoteGuid);
                var cachedEntry = localKey == null ? null : _cache.GetEntryByKey(localKey);
                var primary = cachedEntry?.GetPrimarySource();
                if (cachedEntry != null
                    && primary?.ServerId == server.Id
                    && primary.RemoteItemId == remoteGuid)
                {
                    var localItem = _libraryManager.GetItemById(_federationManager.ComputeItemId(cachedEntry));
                    if (localItem?.HasImage(MediaBrowser.Model.Entities.ImageType.Primary, 0) == true)
                    {
                        var imagePath = localItem.GetImagePath(MediaBrowser.Model.Entities.ImageType.Primary, 0);
                        if (!string.IsNullOrEmpty(imagePath)
                            && System.IO.File.Exists(imagePath)
                            && BrowseImagePolicy.TryGetContentType(MediaBrowser.Model.Net.MimeTypes.GetMimeType(imagePath, string.Empty), out var localContentType))
                        {
                            return PhysicalFile(imagePath, localContentType);
                        }
                    }
                }
            }

            string? imageUrl;
            if (server.Kind != ServerKind.Jellyfin)
            {
                var provider = _externalCatalogs.For(server);
                var images = provider == null
                    ? null
                    : await provider.GetImagesAsync(server, itemId, cancellationToken).ConfigureAwait(false);
                imageUrl = images?.PrimaryUrl;
            }
            else
            {
                var client = _clientFactory.GetClient(server);
                var (token, _) = await client.GetImageTokenAsync(itemId, cancellationToken).ConfigureAwait(false);
                imageUrl = token == null
                    ? null
                    : $"{server.Url.TrimEnd('/')}/Plugins/Federation/Peer/Images/{itemId}/Primary?token={Uri.EscapeDataString(token)}&maxWidth={BrowseImagePolicy.DetailPosterMaxWidth}";
            }

            if (imageUrl == null)
            {
                return NotFound();
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, imageUrl);
                if (FlexPrivacy.IsFlex(server)) JellyfinAccountCatalogProvider.Authorize(request, server);
                using var imageDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                imageDeadline.CancelAfter(TimeSpan.FromSeconds(15));
                using var response = await (FlexPrivacy.IsFlex(server) ? FlexTransport.Client : BrowseImageHttpClient).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, imageDeadline.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode
                    || !BrowseImagePolicy.TryGetContentType(response.Content.Headers.ContentType?.MediaType, out var contentType))
                {
                    return NotFound();
                }

                var bytes = await HttpContentReader.ReadBytesAsync(response.Content, BrowseImagePolicy.MaximumBytes, imageDeadline.Token).ConfigureAwait(false);
                return bytes.Length == 0 ? NotFound() : File(bytes, contentType);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Browse image fetch failed for {Server}/{Item}", server.Name, itemId);
                return NotFound();
            }
        }

        /// <summary>
        /// Downloads one item straight off a server's browsed catalog to this
        /// server's disk - does not require the item to already be federated into
        /// a mapped library first. Runs in the background; poll
        /// <see cref="GetDownloadProgress"/> (same tracker <see cref="GetDownloads"/>
        /// already lists) with the returned operation id.
        /// </summary>
        [HttpPost("Browse/Download")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult BrowseDownload([FromBody] BrowseDownloadBody body)
        {
            var (success, message, operationId) = _downloadService.StartBrowseDownload(
                body?.ServerId ?? string.Empty,
                body?.ItemId ?? string.Empty,
                body?.Name ?? "Federated item",
                details: new DownloadDetails(body?.Destination, body?.Type, body?.Year, body?.SeriesName, body?.Season, body?.Episode));
            return success
                ? Ok(new { success, message, operationId })
                : BadRequest(new { success, message });
        }

        /// <summary>
        /// Starts a reviewed group of selective downloads. Up to three items is
        /// treated as a small intentional batch; anything larger is marked as a
        /// bulk pull, causing every Jellyfin source authorization to require the
        /// content owner's explicit AllowBulkDownloads consent.
        /// </summary>
        [HttpPost("Browse/DownloadBatch")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult BrowseDownloadBatch([FromBody] BrowseDownloadBatchBody body)
        {
            var items = (body?.Items ?? new List<BrowseDownloadSelection>())
                .Where(i => !string.IsNullOrWhiteSpace(i.ItemId))
                .GroupBy(i => i.ItemId!, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
            if (string.IsNullOrWhiteSpace(body?.ServerId) || items.Count == 0)
            {
                return BadRequest(new { success = false, message = "Select at least one item." });
            }

            if (items.Count > 100)
            {
                return BadRequest(new { success = false, message = "A single batch is limited to 100 items." });
            }

            var bulk = items.Count > 3;
            var operations = items.Select(item =>
            {
                var result = _downloadService.StartBrowseDownload(
                    body.ServerId!,
                    item.ItemId!,
                    string.IsNullOrWhiteSpace(item.Name) ? "Federated item" : item.Name!,
                    bulk,
                    new DownloadDetails(body.Destination, item.Type, item.Year, item.SeriesName, item.Season, item.Episode));
                return new
                {
                    itemId = item.ItemId,
                    success = result.Success,
                    message = result.Message,
                    operationId = result.OperationId
                };
            }).ToList();

            return Ok(new
            {
                success = operations.Any(o => o.success),
                bulk,
                operations,
                message = bulk
                    ? "Bulk transfer requests were queued; the source server will enforce its bulk-download permission."
                    : "Selected downloads were queued."
            });
        }

        #endregion

        #region Prefer Higher Quality

        /// <summary>
        /// Lists locally-owned items where a friend's server holds a meaningfully
        /// better copy (see <see cref="FederationQualityAdvisorService"/>) - backs
        /// the review list shown on the config page. Always empty when
        /// <see cref="PluginConfiguration.PreferHigherQualityRemotes"/> is off,
        /// regardless of what a caller asks for - this is never computed, let
        /// alone acted on, without the admin having opted in first.
        /// </summary>
        [HttpGet("QualityUpgrades")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> GetQualityUpgrades(CancellationToken cancellationToken)
        {
            var config = Plugin.Instance?.Configuration;
            if (config?.PreferHigherQualityRemotes != true)
            {
                return Ok(new List<object>());
            }

            // The scan walks every local movie and episode and takes many seconds on a
            // large library, so it runs off the request thread, one at a time, and its
            // result is reused for a few minutes (any change that could alter it clears it).
            if (_qualityUpgradeCache is { } cached && DateTime.UtcNow - cached.At < QualityUpgradeCacheLifetime)
            {
                return Ok(cached.Rows);
            }

            await QualityUpgradeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_qualityUpgradeCache is { } fresh && DateTime.UtcNow - fresh.At < QualityUpgradeCacheLifetime)
                {
                    return Ok(fresh.Rows);
                }

                var rows = await Task.Run(() => _qualityAdvisor.FindUpgrades().Select(c => (object)new
                {
                    localItemId = c.LocalItemId,
                    name = c.Name,
                    year = c.Year,
                    localHeight = c.LocalHeight,
                    localBitrate = c.LocalBitrate,
                    remoteHeight = c.RemoteHeight,
                    remoteBitrate = c.RemoteBitrate,
                    remoteServerName = c.RemoteServerName,
                    itemType = c.ItemType,
                    seriesId = c.SeriesId,
                    seriesName = c.SeriesName,
                    parentIndexNumber = c.ParentIndexNumber,
                    indexNumber = c.IndexNumber,
                    localSizeBytes = c.LocalSizeBytes
                }).ToList(), cancellationToken).ConfigureAwait(false);
                _qualityUpgradeCache = (DateTime.UtcNow, rows);
                return Ok(rows);
            }
            finally
            {
                QualityUpgradeLock.Release();
            }
        }

        private static readonly TimeSpan QualityUpgradeCacheLifetime = TimeSpan.FromMinutes(5);
        private static readonly SemaphoreSlim QualityUpgradeLock = new(1, 1);
        private static (DateTime At, List<object> Rows)? _qualityUpgradeCache;

        private static void InvalidateQualityUpgradeCache() => _qualityUpgradeCache = null;

        /// <summary>
        /// Compatibility endpoint retained for older settings pages. Replacement
        /// downloads are retired and always fail closed; current clients use the
        /// separate delete-only Storage cleanup endpoint below.
        /// </summary>
        [HttpPost("QualityUpgrades/Apply")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult ApplyQualityUpgrades([FromBody] QualityUpgradeApplyBody body)
        {
            return BadRequest(new
            {
                success = false,
                message = "Quality replacement downloads were retired. Use Storage cleanup to remove only the exact local copies you approve."
            });
        }

        /// <summary>
        /// Destructively removes exact approved local files from the better-copy
        /// review. Every id is re-matched against the current advisor result before
        /// deletion and no remote download is started.
        /// </summary>
        [HttpPost("QualityUpgrades/RemoveLocal")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> RemoveLocalQualityCopies([FromBody] QualityCleanupRemoveBody body, CancellationToken cancellationToken)
        {
            var ids = (body?.ItemIds ?? new List<string>())
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (body?.Confirm != true || ids.Count == 0)
            {
                return BadRequest(new { success = false, message = "Explicit confirmation and at least one exact item id are required." });
            }

            if (ids.Count > 500)
            {
                return BadRequest(new { success = false, message = "A single cleanup is limited to 500 files." });
            }

            var result = await _qualityAdvisor.RemoveLocalCopiesAsync(ids, cancellationToken).ConfigureAwait(false);
            InvalidateQualityUpgradeCache();
            return Ok(new
            {
                success = result.Items.Any(i => i.Success),
                reclaimedBytes = result.ReclaimedBytes,
                items = result.Items.Select(i => new
                {
                    itemId = i.ItemId,
                    success = i.Success,
                    reclaimedBytes = i.ReclaimedBytes,
                    message = i.Message
                })
            });
        }

        /// <summary>
        /// Admin's per-title override to <see cref="PluginConfiguration.PreferHigherQualityRemotes"/>:
        /// stop suggesting this exact local item, even if a friend's copy still
        /// qualifies as an upgrade. Purely a "stop asking" list - never touches
        /// anything already on disk.
        /// </summary>
        [HttpPost("QualityUpgrades/Exclude")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult ExcludeQualityUpgrade([FromBody] QualityUpgradeExcludeBody body)
        {
            if (string.IsNullOrWhiteSpace(body?.ItemId))
            {
                return BadRequest(new { success = false, message = "ItemId is required." });
            }

            var config = Plugin.Instance!.Configuration;
            config.QualityUpgradeExcludedItemIds ??= new List<string>();
            if (!config.QualityUpgradeExcludedItemIds.Contains(body.ItemId, StringComparer.OrdinalIgnoreCase))
            {
                config.QualityUpgradeExcludedItemIds.Add(body.ItemId);
                Plugin.Instance.SaveConfiguration();
                InvalidateQualityUpgradeCache();
            }

            return Ok(new { success = true });
        }

        /// <summary>
        /// Reverses <see cref="ExcludeQualityUpgrade"/> - this title is eligible
        /// to be suggested again next time it qualifies.
        /// </summary>
        [HttpDelete("QualityUpgrades/Exclude/{itemId}")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult UnexcludeQualityUpgrade(string itemId)
        {
            var config = Plugin.Instance!.Configuration;
            config.QualityUpgradeExcludedItemIds?.RemoveAll(id => string.Equals(id, itemId, StringComparison.OrdinalIgnoreCase));
            Plugin.Instance.SaveConfiguration();
            InvalidateQualityUpgradeCache();
            return Ok(new { success = true });
        }

        /// <summary>
        /// Lists the current per-title exclusions, with names resolved for
        /// display where the local item still exists - backs the "manage
        /// exceptions" list on the config page.
        /// </summary>
        [HttpGet("QualityUpgrades/Excluded")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetExcludedQualityUpgrades()
        {
            var ids = Plugin.Instance?.Configuration?.QualityUpgradeExcludedItemIds ?? new List<string>();
            var results = new List<object>();
            foreach (var id in ids)
            {
                string name = id;
                if (Guid.TryParse(id, out var guid))
                {
                    var item = _libraryManager.GetItemById(guid);
                    if (item != null)
                    {
                        name = item.Name;
                    }
                }

                results.Add(new { itemId = id, name });
            }

            return Ok(results);
        }

        #endregion

        /// <summary>
        /// Admin-triggered: lists every active session currently playing a federated
        /// item - backs the dashboard's "Now watching" indicator.
        /// </summary>
        [HttpGet("NowWatching")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult GetNowWatching()
        {
            var sessions = _nowWatching.GetNowWatching().Select(s => new
            {
                sessionId = s.SessionId,
                userName = s.UserName,
                itemName = s.ItemName,
                serverName = s.ServerName,
                deviceName = s.DeviceName,
                client = s.Client,
                isPaused = s.IsPaused,
                playMethod = s.PlayMethod,
                positionTicks = s.PositionTicks,
                runtimeTicks = s.RuntimeTicks
            });

            return Ok(sessions);
        }

        /// <summary>
        /// Admin-triggered: cancels an in-progress download started via
        /// <see cref="StartDownload"/>. Deletes whatever was written so far.
        /// </summary>
        [HttpPost("Download/Cancel/{operationId}")]
        [Authorize(Policy = "RequiresElevation")]
        public IActionResult CancelDownload(string operationId)
        {
            var (success, message) = _downloadService.CancelDownload(operationId);
            if (!success)
            {
                return NotFound(new { success, message });
            }

            return Ok(new { success, message });
        }

        [HttpPost("TestAllServers")]
        [Authorize(Policy = "RequiresElevation")]
        public async Task<IActionResult> TestAllServers(CancellationToken cancellationToken)
        {
            var config = Plugin.Instance?.Configuration;
            if (config?.RemoteServers == null || config.RemoteServers.Count == 0)
            {
                return Ok(new { success = false, message = "No servers configured" });
            }

            // Bound both fan-out and each probe. One sleeping friend must not
            // hold the whole roster for the sync client's five-minute timeout.
            using var concurrency = new SemaphoreSlim(4);
            var tasks = config.RemoteServers.ToArray().Select(async server =>
            {
                var status = !server.Enabled ? "disabled"
                    : server.Kind == ServerKind.Companion ? "receiver" : "unreachable";
                if (server.Enabled && server.Kind != ServerKind.Companion)
                {
                    await concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        probe.CancelAfter(TimeSpan.FromSeconds(8));
                        bool online;
                        if (server.Kind != ServerKind.Jellyfin)
                        {
                            var provider = _externalCatalogs.For(server);
                            online = provider != null && await provider.TestConnectionAsync(server, probe.Token).ConfigureAwait(false) != null;
                        }
                        else
                        {
                            // A public ping cannot establish that this friendship
                            // still works. Check the authenticated peer endpoint.
                            var (info, _) = await _clientFactory.GetClient(server).GetSystemInfoDetailedAsync(probe.Token).ConfigureAwait(false);
                            online = info != null;
                        }

                        status = online ? "online" : "unreachable";
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        status = "unreachable";
                    }
                    catch (Exception) when (!cancellationToken.IsCancellationRequested)
                    {
                        // Never return exception text or credential-bearing URLs.
                        status = "unreachable";
                    }
                    finally
                    {
                        concurrency.Release();
                    }
                }

                return new { serverId = server.Id, serverName = server.Name, online = status == "online", status, checkedAtUtc = DateTime.UtcNow };
            });
            var results = await Task.WhenAll(tasks).ConfigureAwait(false);

            return Ok(new { success = true, results });
        }

        #endregion

        private sealed record CatalogPick(Guid Id, string Name, string Type, int? Year, DateTime DateCreated, string? Source);

        private static bool InCatalogScope(MediaBrowser.Controller.Entities.BaseItem item, bool incoming)
            => incoming ? FederationLibraryManager.GetFederationKey(item) != null
                : !FederationLibraryManager.IsIneligibleForOutgoingShare(item);

        internal static List<MediaBrowser.Controller.Entities.BaseItem> PrepareLocalCatalog(
            IEnumerable<MediaBrowser.Controller.Entities.BaseItem> items, bool incoming = false)
            => items
                .Where(i => InCatalogScope(i, incoming))
                .OrderByDescending(i => i.DateCreated)
                .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(i => i.Id)
                .ToList();

        internal static bool HasEquivalentLocalCopy(
            MediaBrowser.Model.Dto.BaseItemDto remote,
            IEnumerable<MediaBrowser.Controller.Entities.BaseItem> localItems,
            IEnumerable<string> dedupKeys)
        {
            foreach (var local in localItems)
            {
                foreach (var key in dedupKeys)
                {
                    if (FederationLibraryManager.TryGetProviderId(local.ProviderIds, key, out var localValue)
                        && FederationLibraryManager.TryGetProviderId(remote.ProviderIds, key, out var remoteValue)
                        && string.Equals(localValue, remoteValue, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }

                // A warning may use the conservative title/year fallback when
                // either catalog lacks provider ids. It does not authorize a
                // replacement; that path requires a provider-id match in the
                // quality advisor and a fresh per-title confirmation.
                if (string.Equals(local.Name, remote.Name, StringComparison.OrdinalIgnoreCase)
                    && local.ProductionYear == remote.ProductionYear)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Pre-indexed local duplicate lookup for the Browse grid's "!" badge.
        /// Carries only the dedup provider-id values and title/year pairs, so a
        /// Browse page turn checks 60 remote cards against hash sets instead of
        /// re-scanning the whole local library row-by-row per card.
        /// </summary>
        internal sealed class LocalDedupIndex
        {
            public Dictionary<string, HashSet<string>> ProviderIds { get; } = new(StringComparer.OrdinalIgnoreCase);

            public HashSet<string> TitleYear { get; } = new(StringComparer.OrdinalIgnoreCase);

            public bool IsEmpty => ProviderIds.Count == 0 && TitleYear.Count == 0;
        }

        internal static bool HasEquivalentLocalCopy(
            MediaBrowser.Model.Dto.BaseItemDto remote,
            LocalDedupIndex index,
            IEnumerable<string> dedupKeys)
        {
            if (index == null || index.IsEmpty)
            {
                return false;
            }

            if (remote.ProviderIds != null)
            {
                foreach (var key in dedupKeys)
                {
                    if (FederationLibraryManager.TryGetProviderId(remote.ProviderIds, key, out var remoteValue)
                        && !string.IsNullOrWhiteSpace(remoteValue)
                        && index.ProviderIds.TryGetValue(key, out var locals)
                        && locals.Contains(remoteValue))
                    {
                        return true;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(remote.Name))
            {
                return index.TitleYear.Contains(TitleYearKey(remote.Name!, remote.ProductionYear));
            }

            return false;
        }

        internal static string TitleYearKey(string name, int? year)
            => name.Trim().ToUpperInvariant() + "\n" + (year?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);

        // Cached per item kind for a short window so paging through a Browse
        // grid ("Load more", switching pages) reuses one index instead of
        // re-reading the local library on every single page turn. Keyed by
        // item kind only - the index deliberately ignores which friend/library
        // is being browsed, so browsing server B right after server A is a
        // cache hit, not another full scan.
        private static readonly object LocalDedupIndexLock = new();
        private static readonly Dictionary<string, (DateTime ExpiresUtc, LocalDedupIndex Index)> LocalDedupIndexCache = new(StringComparer.Ordinal);
        private static readonly TimeSpan LocalDedupIndexTtl = TimeSpan.FromMinutes(1);

        private LocalDedupIndex BuildLocalDedupIndex(Jellyfin.Data.Enums.BaseItemKind kind)
        {
            var cacheKey = kind.ToString();
            lock (LocalDedupIndexLock)
            {
                if (LocalDedupIndexCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresUtc > DateTime.UtcNow)
                {
                    return cached.Index;
                }
            }

            var index = new LocalDedupIndex();
            try
            {
                var localOwned = _libraryManager.GetItemList(new MediaBrowser.Controller.Entities.InternalItemsQuery
                {
                    Recursive = true,
                    IsVirtualItem = false,
                    IncludeItemTypes = new[] { kind }
                })
                .Where(i => FederationLibraryManager.GetFederationKey(i) == null);
                foreach (var local in localOwned)
                {
                    try
                    {
                        if (local.ProviderIds != null)
                        {
                            foreach (var pair in local.ProviderIds)
                            {
                                if (string.IsNullOrWhiteSpace(pair.Value))
                                {
                                    continue;
                                }

                                if (!index.ProviderIds.TryGetValue(pair.Key, out var set))
                                {
                                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                    index.ProviderIds[pair.Key] = set;
                                }

                                set.Add(pair.Value);
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(local.Name))
                        {
                            index.TitleYear.Add(TitleYearKey(local.Name, local.ProductionYear));
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "[Federation] Skipping local item in duplicate index");
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Federation] Could not build local duplicate index for Downloads");
                return new LocalDedupIndex();
            }

            lock (LocalDedupIndexLock)
            {
                LocalDedupIndexCache[cacheKey] = (DateTime.UtcNow + LocalDedupIndexTtl, index);
            }

            return index;
        }

        private static bool SameAddress(string? a, string? b)
            => string.Equals((a ?? string.Empty).TrimEnd('/'), (b ?? string.Empty).TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

        private static void CopyPairing(RemoteServer from, RemoteServer to)
        {
            to.Paired = from.Paired;
            to.PairingVersion = from.PairingVersion;
            to.PairingId = from.PairingId;
            to.PairPeerFingerprint = from.PairPeerFingerprint;
            to.PairKey = from.PairKey;
            to.PairRole = from.PairRole;
            to.PairLastEndpoints = from.PairLastEndpoints;
            to.PairSafetyNumber = from.PairSafetyNumber;
            to.PairSafetyConfirmed = from.PairSafetyConfirmed;
            to.PairPeerConfirmed = from.PairPeerConfirmed;
            to.PairHelperIds = from.PairHelperIds;
            to.PairMailCounterOut = from.PairMailCounterOut;
            to.PairMailCounterIn = from.PairMailCounterIn;
            to.PairedAtUtc = from.PairedAtUtc;
            to.PairLocalPort = from.PairLocalPort;
            to.PairLastConnectedUtc = from.PairLastConnectedUtc;
            to.PairClaimedName = from.PairClaimedName;
        }

        internal static object Sanitize(PluginConfiguration config, FriendDataLimits? limits = null)
        {
            return new
            {
                config.ServerUrl,
                config.InternalServerUrl,
                config.CachePath,
                config.EnableDedup,
                config.DedupProviderIds,
                config.UseJellyfinLayout,
                config.EnableTmdbCovers,
                config.ShowFederatedCloudBadges,
                config.LoadingOverlay,
                config.LoadingFunFacts,
                config.ShowPlaybackServerLabel,
                config.SmartSourceSelection,
                config.AdaptiveQualityLadder,
                config.FastStartProbing,
                config.ShortVideoProbes,
                config.ShortHlsSegments,
                config.LimitH264Conversions,
                config.UseOriginalVideoNode,
                config.EnableAdaptivePlayback,
                config.UseSingleUpgrade,
                config.PreferHigherQualityRemotes,
                config.EnableQualityReplacementActions,
                config.AutoProvisionLibraries,
                config.AllowFriendsOfFriends,
                config.RefreshIntervalHours,
                config.EnablePlexStrmExport,
                config.PlexStrmExportPath,
                config.IncomingFilter,
                config.MigratedIncomingFilterV12,
                RemoteServers = (config.RemoteServers ?? new List<RemoteServer>()).Select(x => SanitizeServerWithUsage(x, limits)).ToList(),
                config.LibraryMappings
            };
        }

        private static object SanitizeServer(RemoteServer s) => SanitizeServerWithUsage(s, null);

        private static object SanitizeServerWithUsage(RemoteServer s, FriendDataLimits? limits)
            => FederationServerPresentation.Sanitize(s, limits);
    }

    public class RefreshServerRequest
    {
        public string? ServerId { get; set; }
    }

    /// <summary>Body of <c>Friends/{id}/Limits</c>.</summary>
    public class FriendLimitsBody
    {
        public int? MonthlyDataCapGb { get; set; }

        public int? MaxConcurrentStreams { get; set; }
    }

    public class SetAllowedLibrariesBody
    {
        public List<string>? LibraryIds { get; set; }
    }

    public class SetExternalServerTokenBody
    {
        public string? Token { get; set; }
    }

    public class SendFriendRequestBody
    {
        public string? Url { get; set; }

        /// <summary>Share every library, including ones added later. Null keeps the old default.</summary>
        public bool? ShareAll { get; set; }

        /// <summary>Libraries to share when <see cref="ShareAll"/> is false; empty shares nothing.</summary>
        public List<string>? FolderIds { get; set; }
    }

    public class AcceptFriendBody
    {
        public bool? ShareAll { get; set; }

        public List<string>? FolderIds { get; set; }
    }

    public class CreatePoolBody
    {
        public string? Name { get; set; }
    }

    public class SetConnectivityModeBody
    {
        public string? Mode { get; set; }
    }

    public class AddFriendToPoolBody
    {
        public string? RemoteServerId { get; set; }
    }

    public class SetPoolIconBody
    {
        public string? IconBase64 { get; set; }
    }

    public class DownloadItemBody
    {
        public string? ItemId { get; set; }

        /// <summary>Gets or sets where the file goes (see <see cref="DownloadDestinations"/>); empty uses the default.</summary>
        public string? Destination { get; set; }
    }

    public class DownloadDestinationBody
    {
        public string? Destination { get; set; }
    }

    public class BrowseDownloadBody
    {
        public string? ServerId { get; set; }

        public string? ItemId { get; set; }

        public string? Name { get; set; }

        public string? Destination { get; set; }

        public string? Type { get; set; }

        public int? Year { get; set; }

        public string? SeriesName { get; set; }

        public int? Season { get; set; }

        public int? Episode { get; set; }
    }

    public class BrowseImagesBody
    {
        public List<string>? ItemIds { get; set; }
    }

    public class BrowseDownloadBatchBody
    {
        public string? ServerId { get; set; }

        public string? Destination { get; set; }

        public List<BrowseDownloadSelection>? Items { get; set; }
    }

    public class BrowseDownloadSelection
    {
        public string? ItemId { get; set; }

        public string? Name { get; set; }

        public string? Type { get; set; }

        public int? Year { get; set; }

        public string? SeriesName { get; set; }

        public int? Season { get; set; }

        public int? Episode { get; set; }
    }

    public class QualityUpgradeApplyBody
    {
        public List<string>? ItemIds { get; set; }
    }

    public class QualityCleanupRemoveBody
    {
        public List<string>? ItemIds { get; set; }

        public bool Confirm { get; set; }
    }

    public class QualityUpgradeExcludeBody
    {
        public string? ItemId { get; set; }
    }

    /// <summary>Body of <c>Friends/{id}/RemoteTranscode</c>.</summary>
    public class RemoteTranscodeFriendBody
    {
        /// <summary>Gets or sets whether the friend may convert our titles here.</summary>
        public bool Allow { get; set; }
    }

    /// <summary>Body of <c>Settings/RemoteTranscode</c>.</summary>
    public class RemoteTranscodeSettingsBody
    {
        /// <summary>Gets or sets whether friends may convert our titles here.</summary>
        public bool? EnableRemoteTranscodeForFriends { get; set; }

        /// <summary>Gets or sets the per-friend concurrent session limit (0 = none).</summary>
        public int? MaxRemoteTranscodesPerFriend { get; set; }

        /// <summary>Gets or sets how much conversion this server itself may do (null = unchanged).</summary>
        public LocalTranscodeRestriction? LocalTranscodeRestriction { get; set; }

        /// <summary>Gets or sets whether this server re-encodes only the sound for a device that plays none of a file's tracks (null = unchanged).</summary>
        public bool? AllowSoundOnlyConversion { get; set; }

        /// <summary>Gets or sets whether a picture subtitle that would need burning in is left out so the film plays (null = unchanged).</summary>
        public bool? AllowPlayWithoutBurnedSubtitle { get; set; }

        /// <summary>Gets or sets whether we hand conversion of friends' titles to them.</summary>
        public bool? UseFriendsTranscoders { get; set; }

        /// <summary>Gets or sets whether friends may fetch the conversion logs of plays converted here for them (null = unchanged).</summary>
        public bool? ShareConversionLogsWithFriends { get; set; }
    }

    /// <summary>Body of <c>Party</c>.</summary>
    public class PartyCreateBody
    {
        /// <summary>Gets or sets the group name (optional).</summary>
        public string? Name { get; set; }
    }

    /// <summary>Body of <c>Party/Share</c>.</summary>
    public class PartyShareBody
    {
        /// <summary>Gets or sets the SyncPlay group to share.</summary>
        public Guid GroupId { get; set; }
    }

    /// <summary>Body of <c>Settings/WatchParties</c>.</summary>
    public class ViewerSettingsBody
    {
        /// <summary>Gets or sets whether friends are told what this server's viewers watch of theirs.</summary>
        public bool? ShareViewersWithFriends { get; set; }

        /// <summary>Gets or sets whether friends' viewers show on this dashboard.</summary>
        public bool? ShowFriendsViewers { get; set; }
    }

    public class HardwareSettingsBody
    {
        public bool? ShareTranscodeHardware { get; set; }

        public bool? SmartTranscodePlacement { get; set; }

        public string? TranscodeHardwareMode { get; set; }

        public bool? TranscodeHardwareOffloaded { get; set; }

        public string? ManualTranscodeGpu { get; set; }

        public string? ManualTranscodeCpu { get; set; }

        public int? ManualTranscodeCpuThreads { get; set; }

        public List<string>? ManualHardwareDecodeCodecs { get; set; }

        public List<string>? ManualHardwareEncodeCodecs { get; set; }

        public string? PlacementMinimum4k { get; set; }

        public string? PlacementMinimumHd { get; set; }

        public int? PlacementCpuThreadsCountAsEncode { get; set; }
    }

    public class WatchPartySettingsBody
    {
        /// <summary>Gets or sets whether viewers here can start parties with friends.</summary>
        public bool? HostWatchPartiesWithFriends { get; set; }

        /// <summary>Gets or sets whether friends' parties appear in the group list here.</summary>
        public bool? JoinFriendsWatchParties { get; set; }
    }

    /// <summary>Body of <c>Settings/Favorites</c>.</summary>
    public class FavoritesSettingsBody
    {
        /// <summary>Gets or sets whether friends may see which of our titles our users favorited.</summary>
        public bool? ShareFavoritesWithFriends { get; set; }

        /// <summary>Gets or sets whether our Favorites tab shows friends' favorites.</summary>
        public bool? ShowFriendsFavorites { get; set; }

        /// <summary>Gets or sets whether friends may see what is most played on our server.</summary>
        public bool? SharePopularWithFriends { get; set; }

        /// <summary>Gets or sets whether our Home tab shows what is popular on friends' servers.</summary>
        public bool? ShowFriendsPopular { get; set; }
    }

    /// <summary>Body of <c>Peer/PlayControl</c>.</summary>
    public class RemoteTranscodeControlRequest
    {
        /// <summary>Gets or sets the playback session converted on the owner.</summary>
        public string? PlaySessionId { get; set; }

        /// <summary>Gets or sets "ping" (default) or "stop".</summary>
        public string? Action { get; set; }

        /// <summary>Gets or sets whether the viewer paused (lets the owner throttle the encode).</summary>
        public bool? IsPaused { get; set; }
    }

    public class PlaybackMetricsBody
    {
        public Guid ItemId { get; set; }
        public string? ServerId { get; set; }
        public string? Route { get; set; }
        public long? Bytes { get; set; }
        public double? DurationMs { get; set; }
        public bool Stalled { get; set; }
        public double? BufferedSeconds { get; set; }
        public long? DroppedFrames { get; set; }
        public long? TotalFrames { get; set; }
    }

    public class IssuePlaybackTokenRequest
    {
        public string? ItemId { get; set; }

        public string? Purpose { get; set; }

        /// <summary>
        /// Batch cover-art mint: when set (Image purpose only), one token per
        /// id is returned in a single response instead of one request per
        /// poster. Capped server-side; unknown/invisible ids yield null tokens.
        /// </summary>
        public List<string>? ItemIds { get; set; }
    }

    /// <summary>
    /// Request body for <see cref="FederationController.RegisterUserSession"/>.
    /// </summary>
    public class RegisterUserSessionRequest
    {
        /// <summary>Gets or sets the calling friend's own local user id starting to play.</summary>
        public string? RemoteUserId { get; set; }

        /// <summary>Gets or sets the user's display name, for logging only.</summary>
        public string? RemoteUserName { get; set; }
    }

    public record HideItemsBody(string[] ItemIds);

    public record HideItemsResult(
        [property: JsonPropertyName("hiddenItemIds")] string[] HiddenItemIds,
        [property: JsonPropertyName("unavailableItemIds")] string[] UnavailableItemIds);

    public class HideItemBody
    {
        public string? ItemId { get; set; }
    }

    public class UnhideItemBody
    {
        public string? Key { get; set; }
    }

    public class ConfirmRemovalBody
    {
        public string? Key { get; set; }
    }

    public class FullResyncBody
    {
        public string? LocalLibraryName { get; set; }
    }

    public class UpdateSharingBody
    {
        public Guid? SharingRevision { get; set; }

        public bool? ShareAll { get; set; }

        public List<string>? FolderIds { get; set; }

        public List<string>? ExcludedItemIds { get; set; }
    }

    public class DownloadAccessBody
    {
        public bool? AllowDownloads { get; set; }

        public bool? AllowBulkDownloads { get; set; }
    }
}
