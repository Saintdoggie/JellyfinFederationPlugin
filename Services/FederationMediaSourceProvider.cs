using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.MediaEncoding.Keyframes;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Provides multiple media sources for federated content: one per remote source
    /// so the user can pick which server to play from in the Jellyfin UI.
    /// Honors each server's <see cref="StreamingMode"/>: Direct sources point at a
    /// short-lived, single-item-scoped playback token minted from the remote (the
    /// remote's real api_key is never sent to a client - see
    /// <see cref="FederationLibraryManager.BuildPlaybackUrl"/> for the full
    /// rationale); Proxy sources route through this server so the remote key never
    /// leaves it either.
    /// </summary>
    public class FederationMediaSourceProvider : IMediaSourceProvider
    {
        private readonly ILogger<FederationMediaSourceProvider> _logger;
        private readonly FederationLibraryManager _federationManager;
        private readonly IHttpContextAccessor _httpContextAccessor;
        private readonly IAuthorizationContext _authorizationContext;
        private readonly RemoteAccessControlService _accessControl;
        private readonly ExternalCatalogRegistry _externalCatalogs;
        private readonly TranscodePlacementService? _placement;
        private readonly PlaybackRouteMetrics? _routeMetrics;
        private readonly AdaptiveSourceRanking? _ranking;
        private readonly PlaybackContinuity? _continuity;

        /// <summary>
        /// Initializes a new instance of the <see cref="FederationMediaSourceProvider"/> class.
        /// </summary>
        public FederationMediaSourceProvider(
            ILogger<FederationMediaSourceProvider> logger,
            FederationLibraryManager federationManager,
            IHttpContextAccessor httpContextAccessor,
            IAuthorizationContext authorizationContext,
            RemoteAccessControlService accessControl,
            ExternalCatalogRegistry? externalCatalogs = null,
            TranscodePlacementService? placement = null,
            PlaybackRouteMetrics? routeMetrics = null,
            AdaptiveSourceRanking? ranking = null,
            PlaybackContinuity? continuity = null)
        {
            _placement = placement;
            _routeMetrics = routeMetrics;
            _ranking = ranking;
            _continuity = continuity;
            _logger = logger;
            _federationManager = federationManager;
            _httpContextAccessor = httpContextAccessor;
            _authorizationContext = authorizationContext;
            _accessControl = accessControl;
            _externalCatalogs = externalCatalogs ?? new ExternalCatalogRegistry(Array.Empty<IExternalCatalogProvider>());
        }

        /// <summary>
        /// Resolves which of this server's own local users is asking, via
        /// Jellyfin's own <see cref="IAuthorizationContext"/> against the current
        /// inbound HTTP request - GetMediaSources always runs inside a real,
        /// authenticated PlaybackInfo request (see <see cref="ResolveLocalServerUrl"/>
        /// for the same assumption elsewhere in this class), so this is reliable
        /// without this plugin having to thread a user id through Jellyfin's own
        /// IMediaSourceProvider interface (which does not carry one). Returns null
        /// when it cannot be resolved (no request context, e.g. an internal call) -
        /// only copies allowed for every configured viewer can then be offered.
        /// </summary>
        private async Task<AuthorizationInfo?> ResolveAuthorizationInfo()
        {
            try
            {
                var context = _httpContextAccessor.HttpContext;
                return context == null ? null : await _authorizationContext.GetAuthorizationInfo(context).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Could not resolve the local acting user for an access-control check");
                return null;
            }
        }

        // A missing identity must not make a restricted version visible through
        // either the catalogue picker or the playback provider.
        internal static bool AllowedForViewer(RemoteAccessControlService accessControl, FederationItemCache cache,
            RemoteServer server, Guid? viewer, FederatedCacheEntry entry, FederatedSource source)
            => viewer.HasValue && viewer != Guid.Empty
                ? accessControl.IsAllowed(server, viewer, entry.MappingName, source.RemoteItemId)
                : RemoteAccessControlService.IsAllowedForEveryConfiguredUser(server, entry.MappingName, source.RemoteItemId, entry.Metadata.OfficialRating, cache);

        private static (string, string, string, string, string?, string?) VersionIdentity(RemoteServer server, FederatedSource src)
            => (server.Url, server.FederationId, server.UserId, server.ApiKey, src.LinkedRevision, src.TimelineName);

        private bool StillPermitted(RemoteServer server, FederatedSource src, FederatedCacheEntry entry, Guid? viewer)
            => server.Enabled && _federationManager.GetServer(src.ServerId) == server && !LinkCatalog.IsHiddenLinkedSource(server)
                && AllowedForViewer(_accessControl, _federationManager.Cache, server, viewer, entry, src);

        // The original preview always exposed the full source list. For a
        // single upgrade only the prepared Web player needs those selectors.
        // Discovery and HLS follow-ups may have no profile, so keep the full
        // list for Web and unidentified requests then. These hints affect
        // presentation and ranking only, never authorization.
        internal static bool UseAdaptiveSources(PluginConfiguration? config, string? client, string? profileName)
        {
            if (config?.EnableAdaptivePlayback != true) return false;
            if (!config.UseSingleUpgrade) return true;
            if (string.Equals(profileName, "Federation prepared web playback", StringComparison.OrdinalIgnoreCase)
                || string.Equals(client, "Federation adaptive web", StringComparison.OrdinalIgnoreCase)) return true;
            return string.IsNullOrWhiteSpace(profileName)
                && (string.IsNullOrWhiteSpace(client) || string.Equals(client, "Jellyfin Web", StringComparison.OrdinalIgnoreCase));
        }

        /// <inheritdoc />
        public async Task<IEnumerable<MediaSourceInfo>> GetMediaSources(BaseItem item, CancellationToken cancellationToken)
        {
            var timing = System.Diagnostics.Stopwatch.StartNew();
            if (item == null)
            {
                return Enumerable.Empty<MediaSourceInfo>();
            }

            if (!_federationManager.IsFederatedItem(item))
            {
                // Jellyfin already provides the local file. Only resolve eligible alternatives.
                return await FriendCopiesForOwnedTitleAsync(item, cancellationToken).ConfigureAwait(false);
            }

            var preparationTimer = Stopwatch.StartNew();
            try
            {
                var key = FederationLibraryManager.GetFederationKey(item);
                var entry = key == null ? null : _federationManager.Cache.GetEntryByKey(key);
                if (entry == null)
                {
                    _logger.LogWarning(
                        "[Federation] Debug GetMediaSources: {Name} ({Type}) has FederationKey={Key} but no matching cache entry",
                        item.Name,
                        item.GetType().Name,
                        key);
                    return Enumerable.Empty<MediaSourceInfo>();
                }

                var entrySources = entry.GetSourcesSnapshot();
                var selectedStaticSource = _federationManager.GetPlaybackSource(entry);
                var primaryIndex = Array.IndexOf(entrySources, selectedStaticSource);
                var authorization = await ResolveAuthorizationInfo().ConfigureAwait(false);
                var playbackViewer = new LocalPlaybackViewer(authorization);
                if (!playbackViewer.Allowed()) return [];
                var localUserId = authorization != null && authorization.UserId != Guid.Empty ? authorization.UserId : (Guid?)null;
                var nativeIdentity = NativeClientCapabilities.Identify(_httpContextAccessor.HttpContext?.Request, authorization);

                _logger.LogInformation(
                    "[Federation] Debug GetMediaSources: {Name} ({Type}) key={Key}, sources={SourceCount} [{Sources}]",
                    item.Name,
                    item.GetType().Name,
                    key,
                    entrySources.Length,
                    string.Join(" | ", entrySources.Select(s => $"{s.ServerId}:{s.RemoteItemId}")));

                // When the item carries its own stream URL on Path, Jellyfin already
                // builds a full static media source from it (the primary one), so
                // emitting the primary again here would show the same file twice in the
                // client's version picker. Additional servers hosting the same content
                // are still worth offering as alternates.
                //
                // Compared against a freshly built URL rather than just checking that
                // Path is non-empty: item.Path is stamped once at sync time and
                // reconciliation only ever creates or deletes items, never updates them,
                // so a server whose address or api_key has since changed (re-friending
                // mints a new key, for instance) leaves every item pointing at a URL
                // that no longer works. When that happens the freshly built URL differs,
                // and emitting the primary here puts a working source back in front of
                // the client instead of leaving only the stale one.
                var primarySource = primaryIndex >= 0 && primaryIndex < entrySources.Length
                    ? entrySources[primaryIndex]
                    : null;

                // What the primary source's stamped static Path *should* look like
                // right now. Both modes stamp the local proxy-gateway URL (see
                // FederationLibraryManager.BuildStaticPath) - for Proxy mode that
                // is exactly BuildPlaybackUrl's output; for Direct mode
                // BuildPlaybackUrl builds an internal-only token-bearing remote
                // URL instead, so the proxy form is built here directly (against
                // this request's actual port, same as BuildPlaybackPathAsync's
                // Proxy branch). A base/port mismatch between stamp time and
                // request time just resolves to "not covered" - the provider then
                // emits its own fresh source in addition, which is the safe
                // fallback, never a broken one.
                var currentPrimaryUrl = primarySource == null
                    ? null
                    : _federationManager.BuildStaticPath(entry, primarySource);
                var staticSourceCoversPrimary = _federationManager.IsStoredStaticPathCurrent(item.Path, currentPrimaryUrl, TimeSpan.Zero);

                if (!string.IsNullOrEmpty(item.Path) && !staticSourceCoversPrimary)
                {
                    _logger.LogWarning(
                        "[Federation] {Name} has a stored stream path that no longer matches current server credentials, address, or access rules; serving a freshly built source instead (a sync will refresh the stored one)",
                        item.Name);
                }

                // Each candidate source needs one remote HTTP round trip
                // (FetchRemoteSourceAsync) to describe the actual file, and - for a
                // Direct-mode source - a second one to mint its playback token
                // (BuildPlaybackPathAsync). Resolving every non-network field first
                // and firing all the remote calls together (instead of one `await`
                // per source in a sequential loop, and instead of minting tokens
                // before ever starting the metadata fetches) turns what would
                // otherwise be several serial round trips per play into roughly one
                // round trip's worth - the slowest of them, not the sum of all.
                var selectionConfig = Plugin.Instance?.Configuration;
                var context = _httpContextAccessor.HttpContext;
                var profile = FederationPlaybackProfileFilter.Get(context);
                var adaptive = UseAdaptiveSources(selectionConfig, nativeIdentity.Client, profile?.Name);

                // Which copy the title's own id plays can differ per device when the
                // smart choice is on, and always on a server that may not convert:
                // there, a copy the device cannot play as stored cannot play at all.
                var deviceAwarePossible = !adaptive && localUserId.HasValue
                    && (selectionConfig?.SmartSourceSelection == true || !TranscodePolicy.MayConvertForOwnViewers(selectionConfig));
                var deviceAwareWanted = deviceAwarePossible && entrySources.Length > 1;
                // A player negotiating playback may need the provider's
                // original-file capabilities even when a Proxy item's static
                // path is current. Jellyfin's static HTTP source is not tailored
                // to the device and can trigger an unnecessary remux.
                var proxyVariant = localUserId.HasValue && !adaptive && FederatedKeyframes.IsVariant(context, item.Id);
                var webOriginalWanted = !adaptive && item is Video && localUserId.HasValue && profile != null
                    && context != null && WebOriginalRequest(context.Request, nativeIdentity.Client);
                var nativeOriginalWanted = profile != null
                    && NativeClientCapabilities.SupportsRawHttpDirectPlay(_httpContextAccessor.HttpContext?.Request, nativeIdentity.Client, nativeIdentity.Device);
                var requestedId = RequestedMediaSourceId(item.Id);
                var automatic = string.IsNullOrEmpty(requestedId) || (Guid.TryParse(requestedId, out var requestedItem) && requestedItem == item.Id);
                // A manual server choice identifies the owner even on older
                // catalogs without recovery metadata. Authorize and resolve
                // just that source. Recovery evidence is still required to
                // switch between owners on Auto.
                // On a legacy server that cannot convert, leave the existing
                // device-compatible default available alongside the selection.
                var canConvert = TranscodePolicy.MayConvertForOwnViewers(selectionConfig);
                var named = automatic ? null : entrySources.FirstOrDefault(s =>
                    (s.RecoveryIdentity != null || canConvert)
                    && string.Equals(BuildSourceId(s), requestedId, StringComparison.OrdinalIgnoreCase));
                var anchor = entry.ItemType is "Movie" or "Episode" ? entry.GetPrimarySource() : null;
                var pin = automatic ? ViewerCopyBinding.Guard(context, item.Id) : null;
                var refreshBinding = automatic && profile != null && localUserId is Guid priorUser
                    && ViewerCopyBinding.Shared.Find(priorUser, authorization?.DeviceId, item.Id) != null;
                var primaryAvailable = false;
                var candidates = new List<(int Index, FederatedSource Src, RemoteServer Server, string SourceName)>();
                for (int i = 0; i < entrySources.Length; i++)
                {
                    var src = entrySources[i];
                    // Only the bound file can supply a byte offset. Do not
                    // wait for, or mint grants on, any alternative.
                    if (pin != null && SourceCandidateFactory.Key(src) != pin.Expected.Copy) continue;
                    if ((named != null && src != named) || (automatic && anchor != null && src != anchor
                        && !PlaybackRecoveryIdentity.CanStartTogether(anchor, src))) continue;
                    var server = _federationManager.GetServer(src.ServerId);
                    if (server == null || !server.Enabled || LinkCatalog.IsHiddenLinkedSource(server))
                    {
                        // Matches what FederationSyncService already does when
                        // refreshing: a server that is disabled is as unusable as one
                        // that has been removed. Without the Enabled check a disabled
                        // server still produced a source here, and playback failed
                        // later against a host the user had deliberately turned off.
                        _logger.LogWarning(
                            "[Federation] Debug GetMediaSources: {Name} source #{Index} references disabled/missing server {ServerId} - skipping",
                            item.Name,
                            i,
                            src.ServerId);
                        continue;
                    }

                    if (FederationItemPersistenceService.AvailabilityOverride?.IsOffline(src.ServerId) == true)
                    {
                        // The background pinger marked this server unreachable:
                        // its items are hidden from the library, but a client
                        // holding an older PlaybackInfo URL could still ask.
                        // Refuse here too so a dead server fails fast instead of
                        // hanging playback on timeouts.
                        _logger.LogDebug(
                            "[Federation] {Name} source #{Index} on {ServerName} skipped: server currently offline",
                            item.Name,
                            i,
                            server.Name);
                        continue;
                    }

                    if (!AllowedForViewer(_accessControl, _federationManager.Cache, server, localUserId, entry, src))
                    {
                        _logger.LogInformation(
                            "[Federation] {Name} source #{Index} on {ServerName} skipped for the current user by a per-remote-user access override",
                            item.Name,
                            i,
                            server.Name);
                        continue;
                    }

                    primaryAvailable |= i == primaryIndex;
                    var needsProxySource = server.Kind == ServerKind.Jellyfin && !server.IsThroughLink
                        && ((webOriginalWanted && IsMp4(src.Container ?? entry.Metadata.Container))
                            || (proxyVariant && FederationCueExtractor.Available && FederatedKeyframes.IsMatroska(src.Container ?? entry.Metadata.Container)));
                    if (pin == null && !refreshBinding && automatic && staticSourceCoversPrimary && i == primaryIndex && !adaptive && !deviceAwareWanted
                        && !nativeOriginalWanted && !needsProxySource && !IsPeerDirect(server))
                    {
                        // The item's own Path already IS this source (stamped once
                        // at materialization time, outside any request context - see
                        // ResolvePlaybackUrl), and Jellyfin builds a static media
                        // source from it directly without calling this provider. A
                        // path only counts as covering when every configured user
                        // currently remains allowed; a newly restrictive rule makes
                        // an older path stale immediately and emits a fresh,
                        // user-bound provider source below.
                        //
                        // Also keep the source for native and Web negotiation:
                        // the provider can describe the original file for that
                        // device and replace the static source under the same id.
                        //
                        // Never skipped for a Direct-mode peer: the stored Path is
                        // this server's loopback relay, so playing it sends every
                        // byte through this server's upload. The provider's own
                        // source points at the peer instead and replaces the
                        // stored one (see the Id assignment below).
                        continue;
                    }

                    var sourceName = i == primaryIndex
                        ? PrimarySourceName(server.Name, entrySources.Length)
                        : server.Name;

                    candidates.Add((i, src, server, sourceName));
                }

                // The remote's own view of each file. Without Container and
                // MediaStreams, MediaInfoHelper.SetDeviceSpecificData has nothing
                // to run StreamBuilder against, so it cannot certify direct play
                // or direct stream for any device profile and every source comes
                // back unplayable - which surfaces in clients as
                // PlaybackError.NO_MEDIA_ERROR ("Unable to find a valid media
                // source to play") even though a source was returned.
                // Bound the whole remote batch phase. The shared per-server
                // HttpClient allows 5 minutes for a legitimately slow library
                // sync, which is far too long for a user sitting on "press
                // play": one hung remote would otherwise stall PlaybackInfo -
                // and therefore playback start - for up to that long. Twenty
                // seconds is generous for the small JSON metadata GET and
                // token-mint POST made here; every callee swallows its own
                // exceptions (returning null = source skipped), so a timeout
                // degrades to "this source isn't playable right now" instead of
                // throwing out of the provider.
                using var playPathCts = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken, context?.RequestAborted ?? CancellationToken.None);
                playPathCts.CancelAfter(TimeSpan.FromSeconds(20));

                var cues = proxyVariant ? new ConcurrentDictionary<MediaSourceInfo, KeyframeData>() : null;
                var identities = candidates.Select(c => VersionIdentity(c.Server, c.Src)).ToArray();
                var snapshots = candidates.Select(c => (Issuer: PeerPlaybackGrants.Issuer.Capture(c.Server),
                    c.Src.RemoteItemId, c.Src.LinkedRevision, c.Src.RecoveryIdentity, c.Server.StreamingMode, c.Server.Kind)).ToArray();
                bool Current(int c, FederatedSource[]? current)
                {
                    var candidate = candidates[c];
                    return current?.Contains(candidate.Src) == true
                        && identities[c] == VersionIdentity(candidate.Server, candidate.Src)
                        && StillPermitted(candidate.Server, candidate.Src, entry, localUserId)
                        && _federationManager.GetServer(candidate.Src.ServerId) is { Enabled: true } peer
                        && !LinkCatalog.IsHiddenLinkedSource(peer) && PeerPlaybackGrants.Issuer.Capture(peer) == snapshots[c].Issuer
                        && peer.Kind == snapshots[c].Kind && peer.StreamingMode == snapshots[c].StreamingMode
                        && candidate.Src.RemoteItemId == snapshots[c].RemoteItemId && candidate.Src.LinkedRevision == snapshots[c].LinkedRevision
                        && candidate.Src.RecoveryIdentity == snapshots[c].RecoveryIdentity
                        && AllowedForViewer(_accessControl, _federationManager.Cache, peer, localUserId, entry, candidate.Src);
                }

                var fetchTasks = new Task<IReadOnlyList<MediaSourceInfo>>[candidates.Count];
                var pathTasks = new Task<string?>[candidates.Count];
                bool waitedForPeer = false;
                void Start(int c)
                {
                    var (_, src, server, _) = candidates[c];
                    pathTasks[c] = BuildPlaybackPathAsync(server, src, entry.ItemType, localUserId, playPathCts.Token, snapshots[c].Issuer);
                    // One additional read can rescue a stalled metadata connection
                    // after the exact same owner has granted this viewer the item.
                    bool Granted() => pathTasks[c].IsCompletedSuccessfully && pathTasks[c].Result is { } path
                        && PeerPlaybackGrants.TokenFromDirectPath(path) != null
                        && Current(c, _federationManager.Cache.GetEntryByKey(entry.Key)?.GetSourcesSnapshot());
                    var check = automatic && profile != null && pin == null && item is Video && localUserId.HasValue
                        && IsPeerDirect(server) && !server.IsThroughLink && !server.Paired && !server.Linked
                        && src.LinkedRevision == null && !adaptive && context != null
                        && HttpMethods.IsPost(context.Request.Method) && !context.Request.Headers.ContainsKey("Range");
                    fetchTasks[c] = FetchRemoteSourceAsync(server, src, localUserId, playPathCts.Token, cues, check ? Granted : null);
                    waitedForPeer |= !fetchTasks[c].IsCompleted || !pathTasks[c].IsCompleted;
                }

                // An exact lookup by Jellyfin's source manager only consumes one id.
                // Refresh the metadata and grant on the negotiated owner first.
                // An uncertain file or a slow owner rejoins the parallel lookup.
                var only = -1;
                MediaSourceInfo? onlyFile = null;
                if (!adaptive && candidates.Count > 1 && profile == null && localUserId is Guid viewer
                    && !string.IsNullOrWhiteSpace(authorization?.DeviceId)
                    && Guid.TryParse(FederationMediaSourceManager.RequestedSourceId(item.Id), out var exact) && exact == item.Id
                    && ViewerCopyBinding.Shared.Find(viewer, authorization.DeviceId, item.Id, out var expected) is { } boundCopy)
                {
                    // Without smart selection only the current primary can
                    // represent the item. A prior device choice cannot override it.
                    // Multi-file catalog entries intentionally lack cross-owner
                    // recovery evidence. Only the exact negotiated file qualifies.
                    var version = boundCopy.RemoteMediaSourceId;
                    var at = candidates.FindIndex(c => (version == null
                            ? (deviceAwareWanted || c.Index == primaryIndex) && c.Src.RecoveryIdentity != null
                            : deviceAwareWanted && anchor != null && !string.IsNullOrWhiteSpace(version)
                                && expected?.Version == version && (expected.Size > 0 || !string.IsNullOrWhiteSpace(expected.Tag)))
                        && c.Src.LinkedRevision == null && !c.Server.IsThroughLink
                        && IsPeerDirect(c.Server) && SourceCandidateFactory.Key(c.Src) == boundCopy.CopyKey);
                    if (at >= 0)
                    {
                        Start(at);
                        // Start both checks together. After metadata expiry a seek
                        // should still depend on this owner alone when it answers.
                        if ((!fetchTasks[at].IsCompleted || !pathTasks[at].IsCompleted)
                            && !(fetchTasks[at].IsCompletedSuccessfully && (version == null
                                ? fetchTasks[at].Result.Count != 1 : fetchTasks[at].Result.Count < 2))
                            && !(pathTasks[at].IsCompletedSuccessfully && pathTasks[at].Result == null))
                        {
                            try { await Task.WhenAll(fetchTasks[at], pathTasks[at]).WaitAsync(AlternateWait, playPathCts.Token).ConfigureAwait(false); }
                            catch (TimeoutException) { }
                            catch (OperationCanceledException) when (playPathCts.IsCancellationRequested) { return []; }
                        }
                        if (fetchTasks[at].IsCompletedSuccessfully && pathTasks[at].IsCompletedSuccessfully
                            && pathTasks[at].Result != null
                            && ExactBoundFile(candidates[at].Src, fetchTasks[at].Result, version, expected) is { } file
                            && Current(at, _federationManager.Cache.GetEntryByKey(entry.Key)?.GetSourcesSnapshot())
                            && ViewerCopyBinding.Shared.Find(viewer, authorization.DeviceId, item.Id, out var latest) == boundCopy
                            && latest == expected)
                        {
                            only = at;
                            onlyFile = file;
                        }
                    }
                }

                for (var c = 0; c < candidates.Count; c++)
                {
                    if (fetchTasks[c] != null) continue;
                    if (only < 0) Start(c);
                    else
                    {
                        fetchTasks[c] = Task.FromResult<IReadOnlyList<MediaSourceInfo>>([]);
                        pathTasks[c] = Task.FromResult<string?>(null);
                    }
                }

                var fetchWhenAll = Task.WhenAll(fetchTasks);
                var pathWhenAll = Task.WhenAll(pathTasks);
                var batch = Task.WhenAll(fetchWhenAll, pathWhenAll);
                bool[]? skipped = null;
                // Web streams still go through Jellyfin's Direct Stream checks.
                // A resume must also match a previously progressing play from
                // this device, including the exact file, cut and running time.
                var webAudio = webOriginalWanted ? FederationPlaybackProfileFilter.SingleAudioStart(context) : null;
                var webStart = webAudio.HasValue || (context != null && FederationPlaybackProfileFilter.AllowsDirectStream(context)
                    && string.Equals(nativeIdentity.Client, "Jellyfin Web", StringComparison.OrdinalIgnoreCase)
                    && context.Request.Headers.Origin.Count == 1 && context.Request.Host.HasValue
                    && string.Equals(context.Request.Headers.Origin.ToString(),
                        $"{context.Request.Scheme}://{context.Request.Host.Value}", StringComparison.OrdinalIgnoreCase));
                var failed = automatic && deviceAwareWanted && profile != null && localUserId is Guid retryViewer
                    && authorization?.DeviceId is { Length: > 0 and <= 128 } retryDevice
                    ? _continuity?.RecentFailure(new(retryViewer, retryDevice), item.Id) : null;
                var resume = FederationPlaybackProfileFilter.ResumeStart(context);
                var previous = resume != null && deviceAwareWanted && localUserId is Guid owner
                    && authorization?.DeviceId is { Length: > 0 and <= 128 } device
                    ? _continuity?.Find(new PlaybackContinuity.Viewer(owner, device), item, resume: true) : null;
                if (context != null && profile != null && localUserId is Guid viewerId && authorization?.IsAuthenticated == true)
                    HlsResume.MarkRequest(context, viewerId, authorization.DeviceId, item.Id, PlaybackContinuity.RequestedPosition(context));
                var native = NativePlaybackRequest.Get(context);
                var nativeStart = native?.Automatic == true && context != null
                    && authorization is { IsAuthenticated: true, DeviceId.Length: > 0 }
                    && !FederationRemoteTranscodeFilter.IsBrowser(context.Request, authorization)
                    && (nativeOriginalWanted || NativeClientCapabilities.UsesAndroidStaticVideo(context.Request, nativeIdentity.Client));
                var userCanConvert = authorization?.User?.HasPermission(PermissionKind.EnableVideoPlaybackTranscoding) == true;

                async Task<bool> FinishReadyAsync(int candidate, bool fitsPlayer = false)
                {
                    // A compatible original is already the best delivery mode.
                    // Give close rivals a short window. A conversion waits a bit
                    // longer in case another source can avoid encoding altogether.
                    var budget = fitsPlayer ? 180 : nativeStart ? 430 : 750;
                    var wait = AlternateWait > TimeSpan.FromMilliseconds(budget) ? TimeSpan.FromMilliseconds(budget) : AlternateWait;
                    try { await batch.WaitAsync(wait, playPathCts.Token).ConfigureAwait(false); }
                    catch (TimeoutException)
                    {
                        if (batch.IsCompleted || playPathCts.IsCancellationRequested) return true;
                        if (!Current(candidate, _federationManager.Cache.GetEntryByKey(entry.Key)?.GetSourcesSnapshot())) return false;
                        skipped = fetchTasks.Select((task, i) => !task.IsCompleted || !pathTasks[i].IsCompleted).ToArray();
                        if (candidates.FindIndex(c => c.Index == primaryIndex) is >= 0 and var primary && skipped[primary])
                            primaryAvailable = false;
                        playPathCts.Cancel();
                    }
                    catch (OperationCanceledException) when (playPathCts.IsCancellationRequested) { }
                    return true;
                }

                // Native players can advertise direct play AND HLS. Check the
                // actual file against the device before abandoning a duplicate.
                // For an over-budget file require a usable conversion grant.
                if (!batch.IsCompleted && candidates.Count > 1 && automatic && !adaptive
                    && failed == null && profile != null && localUserId.HasValue && item is Video
                    && context != null && (FederationPlaybackProfileFilter.ConversionStart(context)
                        || (nativeStart && anchor?.RecoveryIdentity != null))
                    && !FederationRemoteTranscodeFilter.IsBrowser(context.Request, authorization)
                    && profile.TranscodingProfiles?.Any(p => string.Equals(p.Protocol.ToString(), "hls", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(p.Type.ToString(), "Video", StringComparison.OrdinalIgnoreCase)) == true
                    && candidates.All(c => IsPeerDirect(c.Server) && c.Src.LinkedRevision == null && !c.Server.IsThroughLink))
                {
                    var remaining = Enumerable.Range(0, candidates.Count)
                        .Where(c => deviceAwareWanted || candidates[c].Index == primaryIndex)
                        .Select(c => (Index: c, Ready: Task.WhenAll(fetchTasks[c], pathTasks[c]))).ToList();
                    while (remaining.Count > 0 && !batch.IsCompleted && !playPathCts.IsCancellationRequested)
                    {
                        var ready = await Task.WhenAny(remaining.Select(x => x.Ready)).ConfigureAwait(false);
                        var at = remaining.FindIndex(x => x.Ready == ready);
                        var c = remaining[at].Index;
                        remaining.RemoveAt(at);
                        var (_, src, server, _) = candidates[c];
                        if (!ready.IsCompletedSuccessfully || pathTasks[c].Result is not { } path
                            || fetchTasks[c].Result is not [var file] || !EditionIdentity.Automatic(src, file, true)
                            || PeerPlaybackGrants.TokenFromDirectPath(path) == null
                            || file.MediaStreams?.Any(t => t.Type == MediaStreamType.Video && !string.IsNullOrEmpty(t.Codec)) != true
                            || !PlayerReach.PlayerCanOpen(path, context.Connection.RemoteIpAddress)) continue;
                        var fitsPlayer = false;
                        if (nativeStart)
                        {
                            if (anchor == null || !native!.Compatible(anchor, src, file)
                                || (native.Position > 0 && (pin != null || refreshBinding || previous != null))) continue;
                            fitsPlayer = !native.Forced && FitsDirectStart(server, file, path, profile, native.MaxBits ?? long.MaxValue,
                                authorization?.User?.AudioLanguagePreference);
                            if (!fitsPlayer && !native.Forced)
                            {
                                if (!userCanConvert || !native.Hls) continue;
                                var fit = DevicePlayFit.Evaluate(profile, file.Container, file.MediaStreams, authorization?.User?.AudioLanguagePreference);
                                if (!native.NeedsLowerRate(SourceBitrate(file)) && fit.Fit != PlayFit.Convert) continue;
                            }
                        }

                        if (!fitsPlayer && !UsesRemoteTranscode(server)) continue;
                        if (!await FinishReadyAsync(c, fitsPlayer).ConfigureAwait(false)) continue;
                        break;
                    }
                }

                if (skipped == null && failed == null && !batch.IsCompleted && candidates.Count > 1 && automatic && !adaptive
                    && (webStart || nativeOriginalWanted || (context != null && NativeClientCapabilities.UsesAndroidStaticVideo(context.Request, nativeIdentity.Client)))
                    && profile != null && localUserId.HasValue && item is Video && anchor?.RecoveryIdentity != null
                    && (webAudio?.Limit ?? FederationPlaybackProfileFilter.StartBitrateLimit(context) ?? (previous != null ? resume?.Limit : null)) is long limit
                    && candidates.All(c => c.Server.Kind == ServerKind.Jellyfin && c.Src.LinkedRevision == null && !c.Server.IsThroughLink))
                {
                    // Smart selection can bind a healthy sibling to the item id.
                    // Otherwise only the configured primary can answer that id.
                    var allDirect = candidates.All(c => IsPeerDirect(c.Server));
                    var remaining = Enumerable.Range(0, candidates.Count)
                        .Where(c => IsPeerDirect(candidates[c].Server)
                            && (previous == null || previous.Copy.Server == candidates[c].Server.Id)
                            && ((!webStart && deviceAwareWanted && allDirect) || candidates[c].Index == primaryIndex))
                        .Select(c => (Index: c, Ready: Task.WhenAll(fetchTasks[c], pathTasks[c]))).ToList();
                    while (!batch.IsCompleted && remaining.Count != 0 && !playPathCts.IsCancellationRequested)
                    {
                        var ready = await Task.WhenAny(remaining.Select(x => x.Ready)).ConfigureAwait(false);
                        var at = remaining.FindIndex(x => x.Ready == ready);
                        var candidate = remaining[at].Index;
                        remaining.RemoveAt(at);
                        var (_, src, server, _) = candidates[candidate];
                        if (!ready.IsCompletedSuccessfully || pathTasks[candidate].Result is not { } path
                            || fetchTasks[candidate].Result is not [var file]
                            || !EditionIdentity.Automatic(src, file, true)
                            || (previous != null && (previous.Copy != PlaybackContinuity.Identify(src, file)
                                || file.RunTimeTicks is not > 0 || resume!.Value.Position >= file.RunTimeTicks))
                            || (webAudio.HasValue && file.MediaStreams?.Any(t => t.Type == MediaStreamType.Audio && t.Index == webAudio.Value.Audio) != true)
                            || (webStart ? !FitsWebStream(context!.Request, server, file, snapshots[candidate].Issuer.PeerBase)
                                : !nativeOriginalWanted && !NativeClientPlaybackPath.AndroidOriginalSupported(context!.Request, nativeIdentity.Client, path))
                            || !PlayerReach.PlayerCanOpen(path, context?.Connection.RemoteIpAddress)
                            || !FitsDirectStart(server, file, path, profile, limit, authorization?.User?.AudioLanguagePreference))
                            continue;

                        if (!await FinishReadyAsync(candidate).ConfigureAwait(false)) continue;
                        break;
                    }
                }

                // Some HTTP handlers finish cancellation asynchronously.
                // Once a direct copy is confirmed, consume only the completed
                // snapshot. A late sibling may never re-enter this negotiation.
                if (skipped == null) await batch.ConfigureAwait(false);
                else _ = ObserveCanceledAlternatesAsync(batch);
                // A warm, all-local lookup used to rank a newly stalled route as
                // equal to a healthy one. Do one bounded comparison only for Auto
                // starts, never for an exact version, byte range or time-based seek.
                HashSet<string>? responsive = null;
                if (!waitedForPeer && skipped == null && automatic && deviceAwareWanted && nativeStart
                    && native is { Position: 0 } && profile != null && item is Video
                    && failed == null && pin == null && anchor?.RecoveryIdentity != null
                    && candidates.Count is >= 2 and <= CachedPlaybackRoutes.MaximumPeers
                    && context != null && !context.Request.Headers.ContainsKey("Range")
                    && candidates.All(c => IsPeerDirect(c.Server) && !c.Server.IsThroughLink && !c.Server.Linked
                        && !c.Server.Paired && c.Src.LinkedRevision == null))
                {
                    var checks = new Dictionary<string, Func<CancellationToken, Task<bool>>>(StringComparer.Ordinal);
                    for (var c = 0; c < candidates.Count; c++)
                    {
                        var (_, src, server, _) = candidates[c];
                        var issuer = snapshots[c].Issuer;
                        if (pathTasks[c].Result is not { } path || fetchTasks[c].Result is not [var file]
                            || !issuer.Current() || !EditionIdentity.Automatic(src, file, true)
                            || !HandoffStandby.MaySwitch(item.Id, requestedId, anchor, src)
                            || !native.Compatible(anchor, src, file) || !PlayerReach.PlayerCanOpen(path, context.Connection.RemoteIpAddress)
                            || PeerPlaybackGrants.TokenFromDirectPath(path) == null
                            || _federationManager.GetClient(server.Id) is not { } peer) continue;
                        checks.TryAdd(server.Id, token => peer.PlaybackRouteReadyAsync(issuer, token));
                    }
                    if (checks.Count == candidates.Count)
                    {
                        waitedForPeer = true;
                        responsive = await CachedPlaybackRoutes.CompareAsync(checks, playPathCts.Token).ConfigureAwait(false);
                    }
                }
                if (cancellationToken.IsCancellationRequested || context?.RequestAborted.IsCancellationRequested == true
                    || !playbackViewer.Allowed(waitedForPeer ? context : null)) return [];
                var remoteResults = skipped == null ? fetchWhenAll.Result
                    : fetchTasks.Select((fetch, i) => skipped[i] ? Array.Empty<MediaSourceInfo>() : fetch.Result).ToArray();
                var paths = skipped == null ? pathWhenAll.Result
                    : pathTasks.Select((task, i) => skipped[i] ? null : task.Result).ToArray();
                // Recheck every returned path after the last await, including the
                // first one. An interrupted probe never supplies cached fallback.
                var current = _federationManager.Cache.GetEntryByKey(entry.Key)?.GetSourcesSnapshot();
                for (var c = 0; c < candidates.Count; c++)
                {
                    if (skipped?[c] == true || !Current(c, current)) paths[c] = null;
                }

                // Proxy mode otherwise pays for this sequentially before the first
                // upstream byte (FederationStreamHandler.BuildDirectStreamUrlAsync).
                // Warm an item-specific grant while the player negotiates. A
                // linked original cannot be authorized by a generic session.
                if (localUserId.HasValue)
                {
                    var userId = localUserId.Value.ToString("N");
                    for (var c = 0; c < candidates.Count; c++)
                    {
                        var (_, src, server, _) = candidates[c];
                        if (paths[c] == null) continue;
                        if (server.Kind != ServerKind.Jellyfin || server.StreamingMode != StreamingMode.Proxy)
                        {
                            continue;
                        }

                        var client = _federationManager.GetClient(server.Id);
                        if (client == null)
                        {
                            continue;
                        }

                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await client.GetPlaybackTokenAsync(src.RemoteItemId.ToString("N"), CancellationToken.None, userId).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogDebug(ex, "[Federation] Early proxy token request with {Server} failed; the stream request retries", server.Name);
                            }
                        });
                    }
                }

                var playable = new List<(int Index, FederatedSource Src, RemoteServer Server, string SourceName, MediaSourceInfo Remote, string Path, string? RemoteMediaSourceId, bool Distinguish, string SourceId, bool Automatic, PeerPlaybackGrants.Issuer Issuer)>();
                for (int c = 0; c < candidates.Count; c++)
                {
                    var (i, src, server, sourceName) = candidates[c];
                    if (skipped?[c] == true || (only >= 0 && c != only)) continue;
                    var path = paths[c];
                    if (path == null)
                    {
                        _logger.LogWarning(
                            "[Federation] Debug GetMediaSources: {Name} source #{Index} on server {ServerName} ({StreamingMode}) produced a null playback path - skipping",
                            item.Name,
                            i,
                            server.Name,
                            server.StreamingMode);
                        continue;
                    }

                    var remotes = remoteResults[c];
                    if (remotes.Count == 0)
                    {
                        _logger.LogWarning(
                            "[Federation] GetMediaSources: {Name} source #{Index} on {ServerName} failed live preflight - skipping",
                            item.Name,
                            i,
                            server.Name);
                        continue;
                    }

                    var direct = server.StreamingMode == StreamingMode.Direct && server.Kind == ServerKind.Jellyfin;
                    // The owner resolves a version by ID. A second file with that
                    // ID makes a byte offset ambiguous even when only one size fits.
                    if (pin != null && remotes.Count > 1
                        && (string.IsNullOrWhiteSpace(pin.Expected.Version)
                            || remotes.Count(f => string.Equals(f.Id, pin.Expected.Version, StringComparison.OrdinalIgnoreCase)) != 1))
                        return [];
                    foreach (var remote in direct ? remotes : remotes.Take(1))
                    {
                        if (onlyFile != null && !ReferenceEquals(remote, onlyFile)) continue;
                        _logger.LogInformation(
                            "[Federation] GetMediaSources: {Name} source #{Index} on {ServerName} -> id={MediaSourceId}, container={Container}, streams={StreamCount}, bitrate={Bitrate}",
                            item.Name,
                            i,
                            server.Name,
                            remote.Id ?? "(none)",
                            remote.Container ?? "(none)",
                            remote.MediaStreams?.Count ?? 0,
                            remote.Bitrate);

                        // The catalogue describes the first remote file, before ranking.
                        // Answer its base selector only when requested; otherwise keep
                        // each encoding's exact id for auto playback and later seeks.
                        var distinguish = direct && remotes.Count > 1;
                        var eligibleForAuto = entry.ItemType is not ("Movie" or "Episode")
                            || EditionIdentity.Automatic(src, remote, ReferenceEquals(remote, remotes[0]));
                        var basePick = eligibleForAuto && distinguish && ReferenceEquals(remote, remotes[0])
                            && string.Equals(BuildSourceId(src), requestedId, StringComparison.OrdinalIgnoreCase);
                        var selector = BuildSourceId(src, distinguish && !basePick ? remote.Id : null);
                        playable.Add((i, src, server, sourceName, remote, direct && !RemoteServerClient.IsLinkedOriginal(src, localUserId) ? VersionPath(path, server, remote, entry.ItemType == "Audio") : path, remote.Id, distinguish, selector,
                            eligibleForAuto, snapshots[c].Issuer));
                    }
                }

                var hasLive = playable.Count > 0;
                if (!hasLive && named == null && pin == null)
                {
                    // Live preflight failed for every candidate. Skipping them all
                    // leaves PlaybackInfo empty and the Play button dead; the
                    // previous behavior still emitted a cached description so the
                    // static Path could be tried. Only used when nothing live
                    // remains - a healthy sibling still wins Auto ranking above.
                    for (int c = 0; c < candidates.Count; c++)
                    {
                        var path = paths[c];
                        if (path == null)
                        {
                            continue;
                        }

                        var (i, src, server, sourceName) = candidates[c];
                        var cachedStreams = src.MediaStreams?.ToList()
                            ?? entry.Metadata.MediaStreams?.ToList()
                            ?? new List<MediaStream>();
                        if (string.IsNullOrEmpty(src.Container)
                            && string.IsNullOrEmpty(entry.Metadata.Container)
                            && cachedStreams.Count == 0)
                        {
                            continue;
                        }

                        playable.Add((
                            i,
                            src,
                            server,
                            sourceName,
                            new MediaSourceInfo
                            {
                                Container = src.Container ?? entry.Metadata.Container,
                                Size = src.Size,
                                Bitrate = src.Bitrate,
                                RunTimeTicks = FirstPositiveRuntime(src.RunTimeTicks, entry.Metadata.RunTimeTicks, item.RunTimeTicks),
                                MediaStreams = cachedStreams
                            },
                            IsPeerDirect(server) && !UsesRemoteTranscode(server) && !RemoteServerClient.IsLinkedOriginal(src, localUserId)
                                ? path + _federationManager.BuildDirectStreamCapQuery(server, entry.ItemType == "Audio", src)
                                : path,
                            null,
                            false,
                            BuildSourceId(src), true, snapshots[c].Issuer));
                    }
                }

                if (pin != null)
                    playable.RemoveAll(p => ViewerCopyBinding.FileChoice.From(SourceCandidateFactory.Key(p.Src), p.Remote) != pin.Expected);

                // Never let the first remaining file become an implicit cross-cut
                // fallback. A different cut needs a real, exact version selector;
                // a stale catalogue id or the plain item id cannot select it.
                var hasDefault = playable.Any(p => p.Automatic);
                playable.RemoveAll(p => !p.Automatic && (!p.Distinguish || string.IsNullOrEmpty(p.RemoteMediaSourceId)
                    || RemoteServerClient.IsLinkedOriginal(p.Src, localUserId)
                    || (!hasDefault && !string.Equals(p.SourceId, requestedId, StringComparison.OrdinalIgnoreCase))));

                // Sources that would take longer than the start budget to begin go after
                // those that would not (and, when every source is slow, the quickest
                // goes first). A source whose speed is not measured yet is never demoted.
                // Also when one friend holds several versions of the title (a 4K
                // HEVC file beside a 1080p H.264 one): the device gets the version
                // it plays as stored, not the biggest one converted.
                var deviceAware = deviceAwarePossible && playable.Count > 1;
                var deviceProfile = deviceAware ? FederationPlaybackProfileFilter.Get(_httpContextAccessor.HttpContext) : null;
                var fits = deviceProfile == null
                    ? null
                    : playable.Select(p => DevicePlayFit.Evaluate(deviceProfile, p.Remote.Container, p.Remote.MediaStreams, authorization?.User?.AudioLanguagePreference)).ToList();
                var smart = (selectionConfig?.SmartSourceSelection == true || fits != null) && playable.Count > 1
                    ? RankForViewer(
                        playable.Select(p => (p.Server, p.Src.Priority, p.Remote)).ToList(),
                        localUserId,
                        authorization?.DeviceId,
                        SourceCandidateFactory.Device(nativeIdentity.Client, nativeIdentity.Device, IsBrowserRequest(authorization)),
                        fits)
                    : null;
                // A preference can only break a tie among live, authorized copies
                // of the same timeline. Never rewrite a named pick or a seek.
                var continuity = hasLive && deviceAwarePossible && entry.ItemType is ("Movie" or "Episode")
                    ? _continuity?.Begin(_httpContextAccessor.HttpContext, localUserId, authorization?.DeviceId, item, automatic)
                    : null;
                // A Flex preference may only influence a Flex-only automatic
                // choice. The original proxy path and all eligibility gates stay intact.
                var tier = playable.Any(p => p.Automatic && p.Server.Kind != ServerKind.JellyfinAccount)
                    ? ServerKind.Jellyfin : ServerKind.JellyfinAccount;
                if (smart != null)
                {
                    if (continuity?.Preference != null && fits != null)
                    {
                        var eligible = smart.Ranked.Where(score =>
                        {
                            var file = playable[int.Parse(score.Candidate.Key, System.Globalization.CultureInfo.InvariantCulture)];
                            return file.Automatic && file.Server.Kind == tier;
                        }).ToList();
                        var preferred = eligible.FirstOrDefault(score =>
                        {
                            var file = playable[int.Parse(score.Candidate.Key, System.Globalization.CultureInfo.InvariantCulture)];
                            return continuity.Matches(PlaybackContinuity.Identify(file.Src, file.Remote))
                                && PlaybackContinuity.Comparable(eligible[0], score);
                        });
                        if (preferred != null && preferred != eligible[0])
                            smart = new SourceSelection(smart.Ranked.OrderByDescending(s => s == preferred).ToList(), true,
                                "A comparable copy previously played on this device.");
                    }
                    _logger.LogInformation("[Federation] Source order for {Name}: {Reason}", item.Name, smart.Reason);
                }

                var ordered = smart != null
                    ? smart.Ranked.Select(r => playable[int.Parse(r.Candidate.Key, System.Globalization.CultureInfo.InvariantCulture)]).ToList()
                    : playable
                    .OrderBy(p => ProjectedStart(p.Server, p.Remote) is > StartEstimator.StartBudgetSeconds ? 1 : 0)
                    .ThenBy(p => ProjectedStart(p.Server, p.Remote) is > StartEstimator.StartBudgetSeconds and var slow ? slow : 0)
                    .ThenBy(p => SourceFitGroup(p.Server, p.Remote))
                    .ThenBy(p => SourceOverageBitrate(p.Server, p.Remote))
                    .ThenByDescending(p => SourceHeight(p.Remote))
                    .ThenByDescending(p => SourceBitrate(p.Remote))
                    .ThenBy(p => p.Src.Priority)
                    .ToList();

                // Preserve normal ranking within each tier; flex sources remain explicit copies and fallbacks.
                ordered = ordered.OrderBy(p => p.Server.Kind == ServerKind.JellyfinAccount ? 1 : 0).ToList();

                // The copy that answers to the title's own id for this viewer's device.
                // Chosen when the player sends its capabilities; every later request
                // of the play (which arrives without them) gets the same copy back.
                // A copy the viewer picked by name keeps its own id.
                ordered = ordered.OrderByDescending(p => p.Automatic).ToList();
                // Only on a fresh Auto retry. A session failure does not prove
                // another edition, track selection or profile is interchangeable.
                if (failed != null && hasLive && ordered.Count > 1 && ordered[0].Automatic
                    && ordered[0].Server.Kind == ServerKind.Jellyfin && !ordered[0].Distinguish
                    && !ordered[0].Server.IsThroughLink && PlaybackContinuity.Identify(ordered[0].Src, ordered[0].Remote) == failed)
                {
                    var original = ordered[0];
                    var next = ordered.FindIndex(p => p.Automatic && !p.Distinguish && !p.Server.IsThroughLink
                        && p.Server.Kind == ServerKind.Jellyfin && p.Server.Id != failed.Server
                        && HandoffStandby.MaySwitch(item.Id, requestedId, original.Src, p.Src)
                        && SameSingleSound(original.Remote, p.Remote)
                        && (p.Server.StreamingMode == StreamingMode.Proxy || PlayerReach.PlayerCanOpen(p.Path, context?.Connection.RemoteIpAddress))
                        && FitsDirectStart(p.Server, p.Remote, p.Path, profile!, long.MaxValue, authorization?.User?.AudioLanguagePreference)
                        && (FederationPlaybackProfileFilter.BitrateMbps(context) is not double rate || SourceBitrate(p.Remote) <= rate * 1_000_000));
                    if (next > 0)
                    {
                        var alternative = ordered[next];
                        ordered.RemoveAt(next);
                        ordered.Insert(0, alternative);
                    }
                }

                if (responsive != null && ordered.Count > 1 && ordered[0].Automatic && !ordered[0].Distinguish
                    && !responsive.Contains(ordered[0].Server.Id))
                {
                    var original = ordered[0];
                    var cachedLimit = native!.MaxBits ?? long.MaxValue;
                    var language = authorization?.User?.AudioLanguagePreference;
                    bool CanStart(RemoteServer peer, MediaSourceInfo file, string path)
                    {
                        if (!native.Forced && FitsDirectStart(peer, file, path, profile!, cachedLimit, language)) return true;
                        if (!userCanConvert || !native.Hls || !UsesRemoteTranscode(peer)) return false;
                        // The same over-budget source must have a live owner
                        // conversion grant before we let it replace the default.
                        return native.Forced || native.NeedsLowerRate(SourceBitrate(file))
                            || DevicePlayFit.Evaluate(profile!, file.Container, file.MediaStreams, language).Fit == PlayFit.Convert;
                    }
                    var next = ordered.FindIndex(p => p.Automatic && !p.Distinguish && responsive.Contains(p.Server.Id)
                        && HandoffStandby.MaySwitch(item.Id, requestedId, original.Src, p.Src)
                        && (SameSingleSound(original.Remote, p.Remote) || CachedPlaybackRoutes.SameTracks(original.Remote, p.Remote))
                        && CanStart(p.Server, p.Remote, p.Path));
                    if (next > 0)
                    {
                        var alternative = ordered[next];
                        ordered.RemoveAt(next);
                        ordered.Insert(0, alternative);
                        _logger.LogDebug("[Federation] Preferred a responsive equivalent for a cached Auto start.");
                    }
                }

                // A configured primary can disappear during live preflight.
                // Only a new, device-aware Auto negotiation may move the item ID
                // to its single surviving copy. Keep named picks and seeks exact.
                if (deviceAwareWanted && automatic && profile != null && hasLive && primaryAvailable
                    && ordered.Count == 1 && ordered[0].Index != primaryIndex && ordered[0].Automatic
                    && ordered[0].Src.RecoveryIdentity != null && ordered[0].Server.Kind == ServerKind.Jellyfin
                    && candidates.Any(c => c.Index == primaryIndex))
                    primaryAvailable = false;

                var itemIdPosition = only >= 0 ? 0 : -1;
                if (deviceAware && localUserId.HasValue)
                {
                    var explicitPick = !string.IsNullOrEmpty(requestedId) && !(Guid.TryParse(requestedId, out var requestedGuid) && requestedGuid == item.Id);
                    if (fits == null && ViewerCopyBinding.Shared.Find(localUserId.Value, authorization?.DeviceId, item.Id) is { } bound)
                    {
                        var at = ordered.FindIndex(p => p.Automatic && string.Equals(SourceCandidateFactory.Key(p.Src), bound.CopyKey, StringComparison.Ordinal)
                            && (bound.RemoteMediaSourceId == null || string.Equals(p.RemoteMediaSourceId, bound.RemoteMediaSourceId, StringComparison.OrdinalIgnoreCase)));
                        if (at > 0)
                        {
                            var kept = ordered[at];
                            ordered.RemoveAt(at);
                            ordered.Insert(0, kept);
                        }
                    }

                    itemIdPosition = explicitPick
                        ? ordered.FindIndex(p => !string.Equals(p.SourceId, requestedId, StringComparison.OrdinalIgnoreCase))
                        : 0;
                    if (fits != null && !explicitPick && itemIdPosition == 0 && ordered[0].Automatic)
                    {
                        ViewerCopyBinding.Shared.Bind(localUserId.Value, authorization?.DeviceId, item.Id, SourceCandidateFactory.Key(ordered[0].Src), ordered[0].Distinguish ? ordered[0].RemoteMediaSourceId : null, ordered[0].Remote);
                    }
                }
                else if (!primaryAvailable)
                {
                    // A denied/hidden primary cannot supply the static default.
                    // Even a single allowed sibling must answer the item's id.
                    itemIdPosition = ordered.FindIndex(p => !string.Equals(p.SourceId, requestedId, StringComparison.OrdinalIgnoreCase));
                }

                var sources = new List<MediaSourceInfo>(ordered.Count);
                var replacedStatic = false;
                for (int position = 0; position < ordered.Count; position++)
                {
                    var candidate = ordered[position];
                    if (IsPeerDirect(candidate.Server) && !candidate.Issuer.Current()) continue;
                    var remote = candidate.Remote;
                    var advertised = DescribeDeliveredSource(candidate.Server, candidate.Path, remote, entry.ItemType);

                    // Only one representation can take the item's own id; additional
                    // encodings on that same friend need distinct deterministic ids.
                    var replacesStatic = (!adaptive || !primaryAvailable) && !replacedStatic && candidate.Automatic
                        && !string.Equals(candidate.SourceId, requestedId, StringComparison.OrdinalIgnoreCase)
                        && (itemIdPosition >= 0 ? position == itemIdPosition : candidate.Index == primaryIndex);
                    replacedStatic |= replacesStatic;
                    var sourceId = replacesStatic
                        ? item.Id.ToString("N")
                        : candidate.SourceId;

                    if (continuity != null && candidate.Automatic && candidate.Server.Kind == tier
                        && Guid.TryParse(sourceId, out var selectorId))
                        continuity.Copies[selectorId] = PlaybackContinuity.Identify(candidate.Src, remote);

                    // A single survivor bypasses device scoring. Its item id must
                    // not retain the viewer's old binding to a failed sibling.
                    if (replacesStatic && automatic && !deviceAware && !adaptive && localUserId.HasValue
                        && (entrySources.Length > 1 || refreshBinding) && candidate.Src.RecoveryIdentity != null
                        && profile != null)
                    {
                        ViewerCopyBinding.Shared.Bind(localUserId.Value, authorization?.DeviceId, item.Id,
                            SourceCandidateFactory.Key(candidate.Src), candidate.Distinguish ? candidate.RemoteMediaSourceId : null, remote);
                    }

                    // Remote-transcode handoff: remember the friend token behind this
                    // source for this viewer, so FederationRemoteTranscodeFilter can
                    // send their transcode/subtitle requests to the friend. A source
                    // the WAN link can't carry as-is must be converted, and only the
                    // friend converts it (to the bitrate the player asked for).
                    var linkedOriginal = candidate.Src.LinkedRevision != null || RemoteServerClient.IsLinkedOriginal(candidate.Src, localUserId);
                    var handoff = !linkedOriginal && UsesRemoteTranscode(candidate.Server);
                    if (linkedOriginal && localUserId.HasValue)
                    {
                        PeerPlaybackGrants.Forget(localUserId.Value, item.Id, sourceId);
                        PeerPlaybackGrants.ForgetDirect(localUserId.Value, item.Id, sourceId);
                    }

                    // Hardware-based choice (off by default): when the friend's
                    // hardware falls short for this source and this server does
                    // better, convert here. Only when the link can carry the
                    // original; otherwise the friend must shrink it first.
                    if (handoff && _placement != null
                        && !_placement.Decide(candidate.Server, item.Id, remote.MediaStreams, SourceOverageBitrate(candidate.Server, remote) == 0).FriendConverts)
                    {
                        handoff = false;
                        if (localUserId.HasValue)
                        {
                            // A grant from an earlier play would still send conversions to the friend.
                            PeerPlaybackGrants.Forget(localUserId.Value, item.Id, sourceId);
                        }
                    }

                    if (handoff && localUserId.HasValue && PeerPlaybackGrants.TokenFromDirectPath(candidate.Path) is { } grantToken)
                    {
                        PeerPlaybackGrants.Record(localUserId.Value, item.Id, sourceId, candidate.Issuer, candidate.Src.RemoteItemId, grantToken, candidate.RemoteMediaSourceId);
                    }

                    // The title's subtitles and fonts, and a copy play (the file
                    // repackaged without re-encoding), come from the friend that
                    // has the file even when it converts nothing for us.
                    if (!linkedOriginal && localUserId.HasValue
                        && IsPeerDirect(candidate.Server)
                        && (PeerTranscodeCapability.ServesSubtitles(candidate.Server.Id) || PeerTranscodeCapability.ServesCopyPlay(candidate.Server.Id))
                        && PeerPlaybackGrants.TokenFromDirectPath(candidate.Path) is { } subtitleToken)
                    {
                        PeerPlaybackGrants.RecordDirect(localUserId.Value, item.Id, sourceId, candidate.Issuer, candidate.Src.RemoteItemId, subtitleToken, candidate.RemoteMediaSourceId);
                    }

                    // Jellyfin skips its normal bitrate check for IsRemote.
                    // Only suppress the original if this request explicitly
                    // allows HLS and has a conversion path for the viewer.
                    var exceedsDevice = !adaptive && !linkedOriginal && IsPeerDirect(candidate.Server)
                        && userCanConvert && (handoff || canConvert)
                        && native?.NeedsLowerRate(SourceBitrate(remote)) == true;
                    var mustConvert = exceedsDevice || (SourceOverageBitrate(candidate.Server, remote) > 0
                        && (linkedOriginal || handoff || candidate.Server.StreamingMode == StreamingMode.Proxy || candidate.Server.Kind != ServerKind.Jellyfin));
                    var canOpen = candidate.Server.StreamingMode != StreamingMode.Direct
                        || PlayerReach.PlayerCanOpen(candidate.Path, _httpContextAccessor.HttpContext?.Connection.RemoteIpAddress);
                    // Long-GOP files can leave holes between the advertised HLS
                    // timeline and the frames returned after a backward seek.
                    // Offer the seekable original to Jellyfin for final negotiation.
                    var webOriginal = webOriginalWanted && hasLive && canOpen && !mustConvert && !linkedOriginal
                        && candidate.Server.Kind == ServerKind.Jellyfin && !candidate.Server.IsThroughLink
                        && WebOriginalFits(context!, profile!, candidate.Server, remote, candidate.Path, candidate.Issuer.PeerBase);
                    if (webOriginal) NativeClientPlaybackPath.MarkWebOriginal(context!, sourceId, candidate.Path);
                    var androidOriginal = canOpen && !mustConvert && !linkedOriginal
                        && item is Video && localUserId.HasValue && IsPeerDirect(candidate.Server)
                        && _httpContextAccessor.HttpContext is { } phoneContext
                        && FederationPlaybackProfileFilter.Get(phoneContext) != null
                        && NativeClientPlaybackPath.TryAndroidOriginal(phoneContext, nativeIdentity.Client, sourceId, candidate.Path);
                    var staticFallback = !canOpen && !mustConvert && nativeOriginalWanted
                        // A fixed, capped progressive gateway produces new bytes
                        // on every encode, not the seekable original file.
                        && !candidate.Path.Contains("capMbps=", StringComparison.OrdinalIgnoreCase)
                        && item is Video && localUserId.HasValue
                        && NativeClientCapabilities.SupportsServerStaticFallback(nativeIdentity.Client);
                    if (staticFallback && _httpContextAccessor.HttpContext is { } playbackContext)
                    {
                        NativeClientPlaybackPath.MarkStaticFallback(playbackContext, sourceId);
                    }

                    var sourceName = candidate.Distinguish
                        ? $"{candidate.SourceName} ({SourceVariantName(remote)})"
                        : candidate.SourceName;

                    sourceName = EditionIdentity.Describe(sourceName, EditionIdentity.Key(remote.Name).Length > 0 ? remote.Name : candidate.Src.TimelineName);
                    sources.Add(new MediaSourceInfo
                    {
                        // Jellyfin round-trips MediaSourceId through playback URLs and
                        // expects a plain 32-char hex string; the old
                        // "{serverId}:{remoteItemId}" composite did not survive that.
                        Id = sourceId,
                        Name = automatic && position == 0 && candidate.Automatic ? $"{sourceName} (Auto)" : sourceName,
                        Path = candidate.Path,
                        Protocol = MediaProtocol.Http,

                        // Only true in Direct mode, where Path is a URL on a genuinely
                        // different host. In Proxy mode Path points back at this same
                        // server's own /Plugins/Federation/Stream endpoint, so from the
                        // client's perspective it is local. Getting this wrong matters:
                        // jellyfin-web's supportsDirectPlay() refuses IsRemote sources
                        // outright on clients that lack the RemoteVideo app feature
                        // (several smart-TV webviews), which would needlessly block
                        // Proxy-mode playback that this server is perfectly able to serve.
                        IsRemote = candidate.Server.StreamingMode == StreamingMode.Direct,
                        Container = advertised.Container,
                        Size = advertised.Size,
                        Bitrate = advertised.Bitrate,

                        // A copy carrying several sound tracks in the viewer's language
                        // is offered with one this device plays as the default, so a
                        // browser gets the AC-3 or AAC track instead of asking for the
                        // TrueHD one to be converted. The viewer's own pick still wins.
                        MediaStreams = DevicePlayFit.WithPlayableAudioFirst(
                            FederationPlaybackProfileFilter.Get(_httpContextAccessor.HttpContext),
                            advertised.MediaStreams ?? new List<MediaStream>(),
                            authorization?.User?.AudioLanguagePreference, advertised.Container).ToList(),
                        SupportsDirectPlay = webOriginal || androidOriginal || (!mustConvert
                            && NativeClientCapabilities.SupportsRawHttpDirectPlay(_httpContextAccessor.HttpContext?.Request, nativeIdentity.Client, nativeIdentity.Device)
                            && (canOpen || staticFallback)),
                        SupportsDirectStream = !mustConvert,

                        // Enabled so a client that cannot direct-play the remote's
                        // container still has a path: this server pulls the remote HTTP
                        // stream and transcodes it. That costs local bandwidth and CPU
                        // per federated stream, but with it false any incompatible
                        // container is simply unplayable. Under BlockAll this server
                        // only offers conversion when the friend is the one converting;
                        // otherwise the client direct-plays or picks another copy.
                        SupportsTranscoding = handoff || TranscodePolicy.MayConvertForOwnViewers(Plugin.Instance?.Configuration),

                        // Lets the transcoder/StreamBuilder verify details omitted by an
                        // otherwise-live remote source. Sources whose live lookup failed
                        // were removed above and are never exposed as probe candidates.
                        SupportsProbing = true,
                        RequiresOpening = false,
                        RequiresClosing = false,

                        RunTimeTicks = FirstPositiveRuntime(remote.RunTimeTicks, candidate.Src.RunTimeTicks, entry.Metadata.RunTimeTicks, item.RunTimeTicks),
                        Type = position == 0 || replacesStatic ? MediaSourceType.Default : MediaSourceType.Grouping
                    });
                    if (hasLive && replacesStatic && pin != null)
                        pin.Verified = sources[^1];
                    if (cues != null && cues.TryGetValue(remote, out var data)
                        && string.Equals(context!.Request.Query["MediaSourceId"].ToString(), sourceId, StringComparison.OrdinalIgnoreCase))
                        FederatedKeyframes.Select(context, sources[^1], data);
                }

                if (sources.Count == 0 && !staticSourceCoversPrimary)
                {
                    // Only a problem when the item's own path isn't already serving the
                    // primary source. When it is, returning nothing here is the normal
                    // single-server case, not a failure.
                    _logger.LogWarning("[Federation] No live sources for {Name}", item.Name);
                }

                _logger.LogInformation(
                    "[Federation][timing] Media sources for {Name} resolved in {Ms} ms ({Count} source(s))",
                    item.Name,
                    timing.ElapsedMilliseconds,
                    sources.Count);
                return sources;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Federation] Error getting media sources for {Name}", item.Name);
                return Enumerable.Empty<MediaSourceInfo>();
            }
            finally
            {
                _logger.LogDebug("[Federation] Playback source preparation finished in {ElapsedMs} ms", preparationTimer.Elapsed.TotalMilliseconds);
            }
        }

        private static MediaSourceInfo? ExactBoundFile(FederatedSource source, IReadOnlyList<MediaSourceInfo> files,
            string? version, ViewerCopyBinding.FileChoice? expected)
        {
            if (version == null)
                return files is [var single] && EditionIdentity.Automatic(source, single, true)
                    && (expected == null || ViewerCopyBinding.FileChoice.From(SourceCandidateFactory.Key(source), single) == expected)
                    ? single : null;

            if (files.Count < 2 || source.RunTimeTicks is not > 0 || string.IsNullOrWhiteSpace(source.TimelineName))
                return null;

            MediaSourceInfo? match = null;
            foreach (var file in files)
            {
                if (!string.Equals(file.Id, version, StringComparison.OrdinalIgnoreCase)) continue;
                if (match != null || file.RunTimeTicks is not > 0
                    || ViewerCopyBinding.FileChoice.From(SourceCandidateFactory.Key(source), file) != expected
                    || !EditionIdentity.Automatic(source, file, ReferenceEquals(file, files[0]))) return null;
                match = file;
            }
            return match;
        }

        private async Task ObserveCanceledAlternatesAsync(Task batch)
        {
            try { await batch.ConfigureAwait(false); }
            catch (Exception ex)
            {
                _logger.LogDebug("[Federation] Optional playback lookup ended after selection ({Type})", ex.GetType().Name);
            }
        }

        // Jellyfin Web can omit Origin on a same-site request. A different
        // origin must not opt in to the browser-specific original path.
        private static bool WebOriginalRequest(HttpRequest request, string client)
            => string.Equals(client, "Jellyfin Web", StringComparison.OrdinalIgnoreCase)
                && request.Host.HasValue && request.Scheme is "http" or "https"
                && (request.Headers.Origin.Count == 0 || string.Equals(request.Headers.Origin.ToString(),
                    $"{request.Scheme}://{request.Host.Value}", StringComparison.OrdinalIgnoreCase));

        private bool WebOriginalFits(HttpContext context, MediaBrowser.Model.Dlna.DeviceProfile profile,
            RemoteServer server, MediaSourceInfo file, string path, string peerBase)
        {
            if (!SimpleWebMp4(file) || SourceFitGroup(server, file) != 0
                || (FederationPlaybackProfileFilter.BitrateMbps(context) is double limit && SourceBitrate(file) > limit * 1_000_000)
                || path.Contains("capMbps=", StringComparison.OrdinalIgnoreCase)
                || DevicePlayFit.Evaluate(profile, "mp4", file.MediaStreams, null).Fit != PlayFit.Direct)
                return false;

            // Proxy originals use the existing viewer-bound signed relay.
            return server.StreamingMode == StreamingMode.Proxy
                || (PeerPlaybackGrants.TokenFromDirectPath(path) != null && WebOwnerReachable(context.Request, server, peerBase));
        }

        // FFprobe often reports the complete MOV/MP4 demuxer alias list.
        private static bool IsMp4(string? container)
            => container?.Split(',', StringSplitOptions.TrimEntries).Contains("mp4", StringComparer.OrdinalIgnoreCase) == true;

        private static bool SimpleWebMp4(MediaSourceInfo file)
            => IsMp4(file.Container)
                && file.MediaStreams is { Count: 2 } streams
                && streams.Any(s => s.Type == MediaStreamType.Video && string.Equals(s.Codec, "h264", StringComparison.OrdinalIgnoreCase))
                && streams.Any(s => s.Type == MediaStreamType.Audio && string.Equals(s.Codec, "aac", StringComparison.OrdinalIgnoreCase));

        private static bool WebOwnerReachable(HttpRequest request, RemoteServer server, string peerBase)
            => PlayerReach.CanOpenHandoff(peerBase, request.Scheme, request.HttpContext.Connection.RemoteIpAddress)
                && !BrowserPlaybackHeaders.KnownPlaybackProblem(server, peerBase, $"{request.Scheme}://{request.Host.Value}");

        private static bool FitsWebStream(HttpRequest request, RemoteServer server, MediaSourceInfo file, string peerBase)
            => SimpleWebMp4(file) && WebOwnerReachable(request, server, peerBase);

        private static bool SameSingleSound(MediaSourceInfo left, MediaSourceInfo right)
        {
            static MediaStream? Track(MediaSourceInfo file)
                => file.MediaStreams is { Count: 2 } streams && streams.Count(t => t.Type == MediaStreamType.Video) == 1
                    ? streams.FirstOrDefault(t => t.Type == MediaStreamType.Audio) : null;
            return Track(left) is { Language.Length: > 0 } a && Track(right) is { } b
                && a.Index == b.Index && a.IsHearingImpaired == b.IsHearingImpaired && a.IsForced == b.IsForced
                && string.Equals(a.Language, b.Language, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.Title ?? "", b.Title ?? "", StringComparison.OrdinalIgnoreCase);
        }

        private bool FitsDirectStart(RemoteServer server, MediaSourceInfo file, string path,
            MediaBrowser.Model.Dlna.DeviceProfile profile, long limit, string? language)
        {
            var bitrate = SourceBitrate(file);
            return bitrate > 0 && bitrate <= limit && (profile.MaxStreamingBitrate is not > 0 || bitrate <= profile.MaxStreamingBitrate)
                && SourceFitGroup(server, file) == 0 && !(ProjectedStart(server, file) > StartEstimator.StartBudgetSeconds)
                && !VersionPath(path, server, file, false).Contains("capMbps=", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(file.Container)
                && file.MediaStreams?.Any(t => t.Type == MediaStreamType.Audio && !string.IsNullOrEmpty(t.Codec)) == true
                && DevicePlayFit.Evaluate(profile, file.Container, file.MediaStreams, language)
                    is { Fit: PlayFit.Direct, HasPreferredLanguage: true };
        }

        // Upper bound for the optional wait after a verified direct or HLS candidate.
        internal TimeSpan AlternateWait { get; set; } = TimeSpan.FromMilliseconds(750);

        /// <summary>Test seam: the own file's tracks (Jellyfin reads them from its database).</summary>
        internal Func<BaseItem, IReadOnlyList<MediaStream>> OwnStreams { get; set; } = item => item.GetMediaStreams();

        /// <summary>
        /// Resolve manual picks, playable fallbacks and linked upgrades for a
        /// locally owned title (see <see cref="OwnedTitleFriendCopies"/>).
        /// Only the local file may be offered for conversion.
        /// </summary>
        private async Task<IEnumerable<MediaSourceInfo>> FriendCopiesForOwnedTitleAsync(BaseItem item, CancellationToken cancellationToken)
        {
            var config = Plugin.Instance?.Configuration;
            var context = _httpContextAccessor.HttpContext;
            if (!OwnedTitleFriendCopies.Listed(config)
                || context == null
                || item is not Video)
            {
                return Enumerable.Empty<MediaSourceInfo>();
            }

            var profile = FederationPlaybackProfileFilter.Get(context);
            var pick = context.Items.TryGetValue(OwnedTitleFriendCopies.PickKey, out var rawPick) ? rawPick as string : null;
            var named = pick == null ? RequestedMediaSourceId(item.Id) : null;
            // An untagged movie may have an unambiguous title match in the
            // picker. Only resolve it on an explicit choice, never a local play.
            if ((named == null && pick == null && item.ProviderIds is not { Count: > 0 })
                || (Guid.TryParse(named, out var namedId) && namedId == item.Id)
                || (named == null && profile == null && OwnedTitleFriendCopies.Shared.IsEmpty))
            {
                return Enumerable.Empty<MediaSourceInfo>();
            }

            try
            {
                var authorization = await ResolveAuthorizationInfo().ConfigureAwait(false);
                if (authorization == null || authorization.UserId == Guid.Empty)
                {
                    return Enumerable.Empty<MediaSourceInfo>();
                }

                var playbackViewer = new LocalPlaybackViewer(authorization);
                if (!playbackViewer.Allowed()) return [];
                var userId = authorization.UserId;
                var deviceId = authorization.DeviceId;
                var language = authorization.User?.AudioLanguagePreference;
                IReadOnlySet<string>? offered = OwnedTitleFriendCopies.Shared.Offered(userId, deviceId, item.Id);

                // Three reasons to offer another server's copy of an owned title:
                // the device cannot play the own file as stored (automatic choice),
                // the viewer picked that copy in the version list, or a linked
                // server holds a clearly better copy. Everything else returns
                // before any other server is asked.
                if (named == null && profile == null && (offered == null || offered.Count == 0))
                {
                    return Enumerable.Empty<MediaSourceInfo>();
                }

                var entry = OwnedTitleFriendCopies.FindEntry(_federationManager.Cache, config!, item);
                if (entry == null)
                {
                    if (profile != null)
                    {
                        OwnedTitleFriendCopies.Shared.Forget(userId, deviceId, item.Id);
                    }

                    return Enumerable.Empty<MediaSourceInfo>();
                }

                var snapshot = entry.GetSourcesSnapshot().Select(src => (Src: src, Id: BuildSourceId(src))).ToArray();
                // Some clients name a catalogue copy directly, without a prior
                // PlaybackInfo offer. Never probe peers for a local version id.
                if (named != null && offered?.Contains(named) != true
                    && !snapshot.Any(s => string.Equals(s.Id, named, StringComparison.OrdinalIgnoreCase)))
                {
                    return Enumerable.Empty<MediaSourceInfo>();
                }

                var ownStreams = profile == null ? null : OwnStreams(item);
                var ownFit = profile == null ? null : DevicePlayFit.Evaluate(profile, item.Container, ownStreams, language);
                var ownNeedsHelp = ownFit != null && OwnedTitleFriendCopies.Wanted(config)
                    && OwnedTitleFriendCopies.OwnFileNeedsHelp(ownFit);

                // A version-list pick still needs alternatives if the own file
                // might not play. Otherwise resolve only the selected peer, or
                // the previous offers for a follow-up without a source id.
                var selectedId = named ?? (ownFit?.Fit == PlayFit.Direct ? pick : null);
                var requested = selectedId != null
                    ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { selectedId }
                    : profile == null ? offered : null;
                // Version-specific hashes require live metadata. Only prune when
                // every requested id matches a plain catalogue source.
                var knownPeers = requested != null && requested.IsSubsetOf(snapshot.Select(s => s.Id)) ? requested : null;
                var better = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var candidates = new List<(FederatedSource Src, RemoteServer Server)>();
                foreach (var (src, baseId) in snapshot)
                {
                    if (knownPeers != null && !knownPeers.Contains(baseId))
                    {
                        continue;
                    }

                    var server = _federationManager.GetServer(src.ServerId);
                    if (server is not { Enabled: true, Kind: ServerKind.Jellyfin }
                        || LinkCatalog.IsHiddenLinkedSource(server)
                        || FederationItemPersistenceService.AvailabilityOverride?.IsOffline(src.ServerId) == true
                        || !_accessControl.IsAllowed(server, userId, entry.MappingName, src.RemoteItemId))
                    {
                        continue;
                    }

                    if (profile != null
                        && server.Linked
                        && OwnedTitleFriendCopies.IsBetterCopy(ownStreams, item.TotalBitrate, src.MediaStreams, src.Bitrate))
                    {
                        better.Add(baseId);
                    }

                    if (profile == null
                        || ownNeedsHelp
                        || named != null
                        || better.Contains(baseId)
                        || string.Equals(baseId, pick, StringComparison.OrdinalIgnoreCase))
                    {
                        candidates.Add((src, server));
                    }
                }

                if (candidates.Count == 0)
                {
                    if (profile != null)
                    {
                        OwnedTitleFriendCopies.Shared.Forget(userId, deviceId, item.Id);
                    }

                    return Enumerable.Empty<MediaSourceInfo>();
                }

                // When the local file already plays as stored, allow half a
                // second for an optional linked upgrade. Keep the full window
                // for explicit choices, follow-ups, and possible playback help.
                var upgradeOnly = ownFit?.Fit == PlayFit.Direct && pick == null && named == null;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(upgradeOnly ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(6));
                var identities = candidates.Select(c => VersionIdentity(c.Server, c.Src)).ToArray();
                var fetches = candidates.Select(c => FetchRemoteSourceAsync(c.Server, c.Src, userId, timeout.Token)).ToArray();
                var paths = candidates.Select(c => BuildPlaybackPathAsync(c.Server, c.Src, entry.ItemType, userId, timeout.Token)).ToArray();
                var pending = Task.WhenAll(Task.WhenAll(fetches), Task.WhenAll(paths));
                var waitedForPeer = !pending.IsCompleted;
                await pending.ConfigureAwait(false);
                if (!playbackViewer.Allowed(waitedForPeer ? context : null)) return [];

                var currentConfig = Plugin.Instance?.Configuration;
                var current = OwnedTitleFriendCopies.Listed(currentConfig)
                    ? OwnedTitleFriendCopies.FindEntry(_federationManager.Cache, currentConfig!, item)?.GetSourcesSnapshot() : null;
                var nativeIdentity = NativeClientCapabilities.Identify(context.Request, authorization);
                var sources = new List<MediaSourceInfo>();
                var preferred = new List<string>();
                for (var c = 0; c < candidates.Count; c++)
                {
                    var (src, server) = candidates[c];
                    var path = paths[c].Result;
                    var remotes = fetches[c].Result;
                    if (path == null || remotes.Count == 0 || current?.Contains(src) != true
                        || identities[c] != VersionIdentity(server, src) || !StillPermitted(server, src, entry, userId))
                    {
                        continue;
                    }

                    var direct = server.StreamingMode == StreamingMode.Direct;
                    var baseId = BuildSourceId(src);
                    var first = true;
                    foreach (var remote in direct ? remotes : remotes.Take(1))
                    {
                        var sourceId = BuildSourceId(src, direct && remotes.Count > 1 ? remote.Id : null);
                        if (!EditionIdentity.Automatic(src, remote, first))
                        {
                            first = false;
                            continue;
                        }

                        // The version list names a server's copy by its plain id; a
                        // server holding several versions answers that id with its first.
                        var isPick = first && string.Equals(baseId, pick, StringComparison.OrdinalIgnoreCase);
                        if (first && (isPick || string.Equals(baseId, named, StringComparison.OrdinalIgnoreCase)
                            || (named == null && profile == null && offered!.Contains(baseId) && !offered.Contains(sourceId))))
                        {
                            sourceId = baseId;
                        }

                        first = false;
                        bool wanted;
                        if (profile == null)
                        {
                            wanted = named != null ? string.Equals(sourceId, named, StringComparison.OrdinalIgnoreCase) : offered!.Contains(sourceId);
                        }
                        else if (isPick)
                        {
                            // Offered whatever the device makes of it: when it cannot
                            // play it as stored the own file plays instead (see Order).
                            wanted = true;
                        }
                        else
                        {
                            wanted = DevicePlayFit.Evaluate(profile, remote.Container, remote.MediaStreams, language).Fit == PlayFit.Direct
                                && (named != null
                                    ? string.Equals(sourceId, named, StringComparison.OrdinalIgnoreCase)
                                    : ownNeedsHelp || better.Contains(baseId));
                        }

                        if (!wanted || (!isPick && SourceOverageBitrate(server, remote) > 0))
                        {
                            // Would itself need converting, or the friend's link cannot carry it.
                            continue;
                        }

                        if (profile != null && (isPick || better.Contains(baseId)))
                        {
                            preferred.Add(sourceId);
                        }

                        var sourcePath = direct && !RemoteServerClient.IsLinkedOriginal(src, userId) ? VersionPath(path, server, remote, entry.ItemType == "Audio") : path;
                        var advertised = DescribeDeliveredSource(server, sourcePath, remote, entry.ItemType);
                        // The integrated Android player treats raw Http originals as
                        // HLS. A selected friend version of a local movie needs the
                        // same authenticated static route as an imported movie.
                        var reachable = !direct || PlayerReach.PlayerCanOpen(sourcePath, context.Connection.RemoteIpAddress);
                        var androidOriginal = profile != null && direct && reachable && isPick
                            && !RemoteServerClient.IsLinkedOriginal(src, userId)
                            && SourceOverageBitrate(server, remote) == 0
                            && DevicePlayFit.Evaluate(profile, remote.Container, remote.MediaStreams, language).Fit == PlayFit.Direct
                            && NativeClientPlaybackPath.TryAndroidOriginal(context, nativeIdentity.Client, sourceId, sourcePath);
                        sources.Add(new MediaSourceInfo
                        {
                            Id = sourceId,
                            Name = EditionIdentity.Describe(server.Name, src.TimelineName),
                            Path = sourcePath,
                            Protocol = MediaProtocol.Http,
                            IsRemote = direct,
                            Container = advertised.Container,
                            Size = advertised.Size,
                            Bitrate = advertised.Bitrate,
                            MediaStreams = DevicePlayFit.WithPlayableAudioFirst(
                                FederationPlaybackProfileFilter.Get(context),
                                advertised.MediaStreams ?? new List<MediaStream>(),
                                authorization?.User?.AudioLanguagePreference, advertised.Container).ToList(),
                            SupportsDirectPlay = androidOriginal || (reachable
                                && NativeClientCapabilities.SupportsRawHttpDirectPlay(context.Request, nativeIdentity.Client, nativeIdentity.Device)),
                            SupportsDirectStream = true,
                            SupportsTranscoding = false,
                            SupportsProbing = false,
                            RequiresOpening = false,
                            RequiresClosing = false,
                            RunTimeTicks = FirstPositiveRuntime(remote.RunTimeTicks, src.RunTimeTicks, entry.Metadata.RunTimeTicks, item.RunTimeTicks),
                            Type = MediaSourceType.Grouping
                        });
                    }
                }

                FastStartTuning.TuneSources(item, sources, federated: true);

                if (profile != null)
                {
                    if (sources.Count == 0)
                    {
                        OwnedTitleFriendCopies.Shared.Forget(userId, deviceId, item.Id);
                    }
                    else
                    {
                        OwnedTitleFriendCopies.Shared.Remember(userId, deviceId, item.Id, sources.Select(s => s.Id));
                        context.Items[OwnedTitleFriendCopies.OfferKey] = sources.Select(s => s.Id).ToList();
                        context.Items[OwnedTitleFriendCopies.PreferredKey] = preferred;
                        _logger.LogInformation(
                            "[Federation] {Name} is owned here; offering {Count} copy(ies) from other servers ({Servers}): {Reason}",
                            item.Name,
                            sources.Count,
                            string.Join(", ", sources.Select(s => s.Name).Distinct()),
                            pick != null ? "picked in the version list"
                                : ownNeedsHelp ? "this device cannot play the own file as stored"
                                : "a linked server holds a better copy");
                    }
                }

                return sources;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // The own file plays regardless.
                _logger.LogDebug(ex, "[Federation] Could not look for a friend's copy of {Name}", item.Name);
                return Enumerable.Empty<MediaSourceInfo>();
            }
        }

        /// <summary>
        /// Asks the remote server what the file actually is, via its own PlaybackInfo
        /// endpoint. External sources are resolved through their adapter and use
        /// the exact source-bound media snapshot captured during sync. Returns null
        /// when the source is not currently viable, which removes it from Auto.
        /// </summary>
        private async Task<IReadOnlyList<MediaSourceInfo>> FetchRemoteSourceAsync(RemoteServer server, FederatedSource src, Guid? localUserId, CancellationToken cancellationToken,
            ConcurrentDictionary<MediaSourceInfo, KeyframeData>? cues = null, Func<bool>? authorizedLookup = null)
        {
            var external = _externalCatalogs.For(server);
            if (server.Kind == ServerKind.JellyfinAccount && external != null)
            {
                var key = _federationManager.Cache.TryGetLocalKeyForRemoteItem(src.ServerId, src.RemoteItemId);
                var entry = key == null ? _federationManager.Cache.TryFindEntryByRemoteItemId(src.RemoteItemId) : _federationManager.Cache.GetEntryByKey(key);
                var nativeId = entry?.GetNativeId(src);
                if (string.IsNullOrEmpty(nativeId)) return Array.Empty<MediaSourceInfo>();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(4));
                try
                {
                    var source = await external.GetMediaSourceAsync(server, nativeId, deadline.Token).ConfigureAwait(false);
                    return source == null ? Array.Empty<MediaSourceInfo>() : new[] { source };
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                    return Array.Empty<MediaSourceInfo>();
                }
            }
            if (external != null)
            {
                var entryKey = _federationManager.Cache.TryGetLocalKeyForRemoteItem(src.ServerId, src.RemoteItemId);
                var entry = entryKey == null
                    ? _federationManager.Cache.TryFindEntryByRemoteItemId(src.RemoteItemId)
                    : _federationManager.Cache.GetEntryByKey(entryKey)
                        ?? _federationManager.Cache.TryFindEntryByRemoteItemId(src.RemoteItemId);
                var nativeId = entry?.GetNativeId(src);
                if (string.IsNullOrWhiteSpace(nativeId)) return [];
                if (external is IExternalPlaybackSource verified)
                {
                    var playable = await verified.GetPlayableSourceAsync(server, nativeId, cancellationToken).ConfigureAwait(false);
                    return playable == null ? [] : [playable];
                }

                if (await external.ResolveStreamUrlAsync(server, nativeId, cancellationToken).ConfigureAwait(false) == null)
                {
                    return Array.Empty<MediaSourceInfo>();
                }

                var currentSource = await external.GetMediaSourceAsync(server, nativeId, cancellationToken).ConfigureAwait(false);
                if (currentSource != null) return new[] { currentSource };

                return new[]
                {
                    new MediaSourceInfo
                    {
                        Container = src.Container,
                        Size = src.Size,
                        Bitrate = src.Bitrate,
                        RunTimeTicks = src.RunTimeTicks,
                        MediaStreams = src.MediaStreams?.ToList() ?? new List<MediaStream>()
                    }
                };
            }

            if (server.Kind != ServerKind.Jellyfin)
            {
                return Array.Empty<MediaSourceInfo>();
            }

            var client = _federationManager.GetClient(src.ServerId);
            if (client == null)
            {
                return Array.Empty<MediaSourceInfo>();
            }

            if (string.IsNullOrEmpty(server.UserId))
            {
                _logger.LogInformation(
                    "[Federation] Server {ServerName} has no UserId configured; relying on automatic playback-user resolution in GetPlaybackInfoAsync",
                    server.Name);
            }

            if (server.Paired && Pairing.PairingService.Current is { } paired
                && localUserId.HasValue && FederationPlaybackProfileFilter.Get(_httpContextAccessor.HttpContext) != null)
            {
                await paired.WaitForReconnectAsync(server.Id, server.Url, cancellationToken).ConfigureAwait(false);
                if (!client.CurrentPairing || cancellationToken.IsCancellationRequested) return [];
            }
            // Carry the cue table on the ordinary metadata request for a
            // Proxy MKV. A later variant lookup can reuse the same response.
            var requestCues = server.StreamingMode == StreamingMode.Proxy && !server.IsThroughLink
                && src.LinkedRevision == null && localUserId.HasValue && FederationCueExtractor.Available
                && (FederatedKeyframes.IsMatroska(src.Container) || (cues != null && src.Container == null));
            var info = await client.GetPlaybackWithCuesAsync(
                src.RemoteItemId.ToString("N"), requestCues, cancellationToken, localUserId?.ToString("N"),
                authorizedLookup: authorizedLookup).ConfigureAwait(false);

            var remotes = info?.MediaSources?.Where(source => source != null).ToArray() ?? Array.Empty<MediaSourceInfo>();
            if (cancellationToken.IsCancellationRequested) return [];
            if (remotes.Length == 0)
            {
                _logger.LogWarning(
                    "[Federation] No remote media source for item {RemoteItemId} on server {ServerId}; falling back to cached metadata (playback will likely fail)",
                    src.RemoteItemId,
                    src.ServerId);
                return Array.Empty<MediaSourceInfo>();
            }

            if (cues != null && info?.Keyframes is { } data && remotes is [var file])
                cues[file] = data;

            foreach (var remote in remotes)
            {
                if (remote.MediaStreams == null)
                {
                    continue;
                }

                foreach (var stream in remote.MediaStreams)
                {
                    FederationLibraryManager.RedactStreamPath(stream);
                }
            }

            return remotes;
        }

        /// <summary>
        /// True when conversion of this peer's titles is handed to the peer
        /// (remote-transcode handoff): Direct-mode Jellyfin friend, enabled here,
        /// and the friend's last token said its gateway is open to us.
        /// </summary>
        internal static bool UsesRemoteTranscode(RemoteServer? server)
            => IsPeerDirect(server)
                && Plugin.Instance?.Configuration?.UseFriendsTranscoders != false
                && PeerTranscodeCapability.IsAvailable(server!.Id);

        /// <summary>True for a Jellyfin peer whose bytes go straight from it to the viewer.</summary>
        internal static bool IsPeerDirect(RemoteServer? server)
            => server is { StreamingMode: StreamingMode.Direct, Kind: ServerKind.Jellyfin };

        private bool IsBrowserRequest(AuthorizationInfo? info)
            => _httpContextAccessor.HttpContext?.Request is { } request && FederationRemoteTranscodeFilter.IsBrowser(request, info);

        /// <summary>
        /// Ranks live sources for the viewer who asked: the same scorer as the
        /// default-copy choice, plus what is known about this device (phone or TV,
        /// its own measured route to each friend, recent stalls). Candidate keys are
        /// the positions in <paramref name="sources"/>.
        /// </summary>
        internal SourceSelection RankForViewer(
            IReadOnlyList<(RemoteServer Server, int Priority, MediaSourceInfo Remote)> sources,
            Guid? userId,
            string? deviceId,
            ViewerDevice device,
            IReadOnlyList<DevicePlayFitResult>? fits = null)
        {
            var config = Plugin.Instance?.Configuration;
            var monitor = FederationItemPersistenceService.BandwidthOverride;
            if (FederationPlaybackProfileFilter.BitrateMbps(_httpContextAccessor.HttpContext) is double cap)
                device = device with { MaxBitrateMbps = Math.Min(device.MaxBitrateMbps ?? cap, cap) };
            var candidates = new List<SourceCandidate>(sources.Count);
            for (var n = 0; n < sources.Count; n++)
            {
                var (server, priority, remote) = sources[n];
                var candidate = SourceCandidateFactory.FromLive(
                    n.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    server,
                    priority,
                    SourceBitrate(remote),
                    remote.MediaStreams,
                    monitor,
                    config);

                PlaybackRouteSnapshot? route = null;
                if (_routeMetrics != null && userId.HasValue)
                {
                    foreach (var name in new[] { FederatedRoute.Direct, FederatedRoute.FriendConverts, "direct-link", FederatedRoute.Relay })
                    {
                        var snapshot = _routeMetrics.Snapshot(userId.Value, deviceId, server.Id, name);
                        if (snapshot != null && (route == null || (route.MeasuredMbps == null && snapshot.MeasuredMbps != null)))
                        {
                            route = snapshot;
                        }
                    }
                }

                candidates.Add(candidate with
                {
                    RouteMbps = route?.MeasuredMbps,
                    RecentlyStalled = route?.RecentlyStalled == true,
                    Reliability = _ranking?.Reliability(server.Id),
                    Fit = fits?[n].Fit ?? PlayFit.Unknown,
                    HasPreferredLanguage = fits?[n].HasPreferredLanguage,

                    // With the device's answer in hand, "somebody may convert it"
                    // has to be exact: this friend really converts, or this server may.
                    ConversionAvailable = fits == null
                        ? candidate.ConversionAvailable
                        : UsesRemoteTranscode(server) || TranscodePolicy.MayConvertForOwnViewers(config)
                });
            }

            return SourceSelectionScorer.Rank(candidates, device);
        }

        // The media source a request names: in its query, its route, or (a play
        // request) its body, which the profile filter kept.
        private string? RequestedMediaSourceId(Guid itemId)
        {
            if (FederationMediaSourceManager.RequestedSourceId(itemId) is { Length: > 0 } lookup)
            {
                return lookup;
            }

            var context = _httpContextAccessor.HttpContext;
            if (context == null)
            {
                return null;
            }

            var fromQuery = RemoteMediaPath.QueryValue(context.Request.Query, "MediaSourceId");
            if (!string.IsNullOrEmpty(fromQuery))
            {
                return fromQuery;
            }

            if (context.Request.RouteValues.TryGetValue("mediaSourceId", out var routed) && routed is string fromRoute && fromRoute.Length > 0)
            {
                return fromRoute;
            }

            return FederationPlaybackProfileFilter.GetRequestedMediaSourceId(context);
        }

        private double? ProjectedStart(RemoteServer server, MediaSourceInfo source)
            => _federationManager.ProjectedStartSeconds(server, SourceBitrate(source) is > 0 and var bitrate ? bitrate : null);

        private int SourceFitGroup(RemoteServer server, MediaSourceInfo source)
        {
            var bitrate = SourceBitrate(source);
            var cap = _federationManager.GetEffectiveWanCapMbps(server);
            if (!cap.HasValue)
            {
                return bitrate > 0 ? 0 : 2;
            }

            if (bitrate <= 0)
            {
                return 2;
            }

            return bitrate <= cap.Value * 1_000_000L ? 0 : 1;
        }

        private long SourceOverageBitrate(RemoteServer server, MediaSourceInfo source)
        {
            var bitrate = SourceBitrate(source);
            var cap = _federationManager.GetEffectiveWanCapMbps(server);
            return cap.HasValue && bitrate > cap.Value * 1_000_000L ? bitrate : 0;
        }

        private static long SourceBitrate(MediaSourceInfo source)
            => source.Bitrate.GetValueOrDefault() > 0
                ? source.Bitrate.GetValueOrDefault()
                : source.MediaStreams?.Where(s => s.BitRate.HasValue).Sum(s => (long)s.BitRate!.Value) ?? 0;

        private static long? FirstPositiveRuntime(params long?[] values)
            => values.FirstOrDefault(value => value is > 0);

        private static int SourceHeight(MediaSourceInfo source)
            => source.MediaStreams?
                .Where(s => s.Type == MediaStreamType.Video)
                .Select(s => s.Height.GetValueOrDefault())
                .DefaultIfEmpty(0)
                .Max() ?? 0;

        /// <summary>
        /// Deterministic 32-char hex id for a federated source, stable across syncs so
        /// a resumed stream keeps pointing at the same remote.
        /// </summary>
        /// <summary>The label of the source that plays from the item's own path: just the server name, plus "(primary)" when other servers also offer the title.</summary>
        internal static string PrimarySourceName(string serverName, int sourceCount)
            => sourceCount > 1 ? $"{serverName} (primary)" : serverName;

        internal static string BuildSourceId(FederatedSource src, string? remoteMediaSourceId = null)
        {
            var suffix = string.IsNullOrWhiteSpace(remoteMediaSourceId) ? string.Empty : ":" + remoteMediaSourceId;
            var bytes = MD5.HashData(Encoding.UTF8.GetBytes($"{src.ServerId}:{src.RemoteItemId:N}{suffix}"));
            return new Guid(bytes).ToString("N");
        }

        private string VersionPath(string path, RemoteServer server, MediaSourceInfo version, bool isAudio)
        {
            // PlaybackInfo can return several files for one catalog item. Decide
            // whether to shrink the same file the gateway will actually serve.
            if (IsPeerDirect(server) && !UsesRemoteTranscode(server))
            {
                path += _federationManager.BuildDirectStreamCapQuery(server, isAudio, version.Bitrate, version.MediaStreams);
            }

            return string.IsNullOrWhiteSpace(version.Id)
                ? path
                : path + "&mediaSourceId=" + Uri.EscapeDataString(version.Id);
        }

        private static string SourceVariantName(MediaSourceInfo source)
        {
            var video = source.MediaStreams?.FirstOrDefault(stream => stream.Type == MediaStreamType.Video);
            var resolution = video?.Height is > 0 ? video.Height + "p" : null;
            if (video?.Width >= 3840 || video?.Height >= 2160)
                resolution = resolution == null ? "4K" : "4K " + resolution;
            var details = new[] { video?.Codec, resolution, source.Container }
                .Where(value => !string.IsNullOrWhiteSpace(value));
            return string.Join(" · ", details);
        }

        /// <summary>
        /// Describes what the built Path will actually deliver. Proxy mode and audio
        /// serve the original file, so the remote's live metadata stands. A capped
        /// Direct-mode path requests a fixed H.264/AAC MP4 transcode from the peer
        /// (see <see cref="FederationLibraryManager.BuildDirectGatewayLoopbackUrl"/>);
        /// advertising the original HEVC/AV1 MKV there made local StreamBuilder
        /// negotiate against bytes the client would never receive. Resolution, HDR
        /// and profile details of the original stream are unknowable after that
        /// transcode, so they are dropped rather than guessed; bitrate is the
        /// encoded budget, and Size is unknown because the transcode remuxes.
        /// </summary>
        private static MediaSourceInfo DescribeDeliveredSource(RemoteServer server, string path, MediaSourceInfo remote, string itemType)
        {
            var isAudio = string.Equals(itemType, "Audio", StringComparison.OrdinalIgnoreCase);
            if (isAudio || server.StreamingMode != StreamingMode.Direct)
            {
                return new MediaSourceInfo
                {
                    Container = remote.Container,
                    Size = remote.Size,
                    Bitrate = remote.Bitrate,
                    MediaStreams = remote.MediaStreams ?? new List<MediaStream>()
                };
            }

            int? capMbps = null;
            int? maxHeight = null;
            if (Uri.TryCreate(path, UriKind.Absolute, out var uri))
            {
                var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
                if (query.TryGetValue("capMbps", out var capValue) && int.TryParse(capValue.ToString(), out var parsedCap) && parsedCap > 0)
                {
                    capMbps = parsedCap;
                }

                if (query.TryGetValue("maxHeight", out var heightValue) && int.TryParse(heightValue.ToString(), out var parsedHeight) && parsedHeight > 0)
                {
                    maxHeight = parsedHeight;
                }
            }

            if (capMbps is not > 0)
            {
                return new MediaSourceInfo
                {
                    Container = remote.Container,
                    Size = remote.Size,
                    Bitrate = remote.Bitrate,
                    MediaStreams = remote.MediaStreams ?? new List<MediaStream>()
                };
            }

            var audioBitrate = 256_000;
            var videoBitrate = (int)Math.Min(int.MaxValue, Math.Max(1, (long)capMbps.Value * 950_000L - audioBitrate));
            var originalVideo = remote.MediaStreams?.FirstOrDefault(s => s.Type == MediaStreamType.Video);
            var originalAudio = remote.MediaStreams?.Where(s => s.Type == MediaStreamType.Audio).ToList() ?? new List<MediaStream>();
            var streams = new List<MediaStream>();
            if (originalVideo != null)
            {
                var downscale = maxHeight is > 0 && originalVideo.Height.GetValueOrDefault() > maxHeight.Value;
                streams.Add(new MediaStream
                {
                    Type = MediaStreamType.Video,
                    Index = originalVideo.Index,
                    Codec = "h264",
                    Language = originalVideo.Language,
                    IsDefault = originalVideo.IsDefault,
                    BitRate = videoBitrate,
                    AverageFrameRate = originalVideo.AverageFrameRate,
                    RealFrameRate = originalVideo.RealFrameRate,
                    Height = downscale ? maxHeight : originalVideo.Height,
                    Width = downscale && originalVideo.Width.HasValue
                        ? (int)Math.Round(originalVideo.Width.Value * (double)maxHeight!.Value / originalVideo.Height!.Value, MidpointRounding.AwayFromZero)
                        : originalVideo.Width
                });
            }

            if (originalAudio.Count == 0)
            {
                streams.Add(new MediaStream { Type = MediaStreamType.Audio, Codec = "aac", Channels = 2, BitRate = audioBitrate, IsDefault = true });
            }
            else
            {
                streams.AddRange(originalAudio.Select(audio => new MediaStream
                {
                    Type = audio.Type,
                    Index = audio.Index,
                    Codec = "aac",
                    Language = audio.Language,
                    IsDefault = audio.IsDefault,
                    BitRate = audioBitrate,
                    Channels = Math.Max(1, Math.Min(audio.Channels.GetValueOrDefault(2), 2)),
                    SampleRate = audio.SampleRate
                }));
            }

            streams.AddRange((remote.MediaStreams ?? new List<MediaStream>())
                .Where(stream => stream.Type == MediaStreamType.Subtitle && stream.IsTextSubtitleStream == true));

            return new MediaSourceInfo
            {
                Container = "mp4",
                Size = null,
                Bitrate = videoBitrate + audioBitrate,
                MediaStreams = streams
            };
        }

        /// <inheritdoc />
        public Task<ILiveStream> OpenMediaSource(string openToken, List<ILiveStream> currentLiveStreams, CancellationToken cancellationToken)
        {
            return Task.FromException<ILiveStream>(new NotSupportedException("Live stream opening is not supported for federated content"));
        }

        /// <summary>
        /// Builds the playback URL for one candidate source. The Proxy branch is
        /// unchanged and fully synchronous internally (just now awaited trivially).
        /// The Direct branch no longer embeds the remote server's real, long-lived
        /// api_key: instead it mints a short-lived, single-item-scoped playback
        /// token from the remote (one extra remote round trip, run concurrently
        /// with the remote metadata fetch by the caller - see the comment on
        /// `candidates` in <see cref="GetMediaSources"/>) and points at this
        /// server's own token-gated <c>DirectStream</c> gateway on the remote. See
        /// <see cref="FederationLibraryManager.BuildPlaybackUrl"/>'s doc comment for
        /// the full security rationale. Returns null (same "skip this source"
        /// degrade already used elsewhere in this method) when the server is
        /// unreachable or the remote refuses to mint a token - never falls back to
        /// embedding the raw key.
        /// </summary>
        /// <summary>
        /// Builds this server's proxy-gateway URL for a source, against the port
        /// this very request arrived on (see <see cref="ResolveLocalServerUrl"/>).
        /// Same shape <see cref="FederationLibraryManager.BuildStaticPath"/> stamps
        /// on item.Path at sync time; used to detect a stale/covering static source
        /// and as the actual Path of Proxy-mode provider sources.
        /// </summary>
        private string BuildProxyUrl(FederatedSource src, bool isAudio, Guid? localUserId = null)
        {
            var localUrl = ResolveLocalServerUrl();
            var audioFlag = isAudio ? "&audio=true" : string.Empty;
            var user = localUserId?.ToString("N");
            var requestingUserFlag = user == null ? string.Empty : $"&requestingUserId={user}";
            var revision = src.LinkedRevision;
            var revisionFlag = revision == null ? string.Empty : "&linkedRevision=" + Uri.EscapeDataString(revision);
            var signature = _federationManager.CreateProxySignature(src.ServerId, src.RemoteItemId, isAudio, user, DateTimeOffset.UtcNow, linkedRevision: revision);
            return $"{localUrl}/Plugins/Federation/Stream?serverId={Uri.EscapeDataString(src.ServerId)}&itemId={src.RemoteItemId:N}{audioFlag}{requestingUserFlag}{revisionFlag}&sig={signature}";
        }

        private async Task<string?> BuildPlaybackPathAsync(RemoteServer server, FederatedSource src, string itemType, Guid? localUserId, CancellationToken cancellationToken, PeerPlaybackGrants.Issuer? issuer = null)
        {
            // Non-Jellyfin servers are always proxied - see the matching guard in
            // FederationLibraryManager.BuildPlaybackUrl for why (the Direct branch
            // below mints a *federation* playback token, which only another
            // Jellyfin running this plugin can issue or honor).
            if (server.StreamingMode == StreamingMode.Proxy || server.Kind != ServerKind.Jellyfin)
            {
                // The remote api_key stays server-side; clients only see this server.
                // Redundant with the access check already applied in GetMediaSources
                // above (which decides whether to emit this source at all) - carried
                // along anyway so FederationController.Stream can re-check it itself
                // at the moment the bytes are actually requested, in case this URL
                // outlives the session it was minted for (bookmarked, cached by a
                // client, replayed later after the admin tightens the rule).
                return BuildProxyUrl(src, itemType == "Audio", localUserId);
            }

            issuer ??= PeerPlaybackGrants.Issuer.Capture(server);
            var client = _federationManager.GetClient(src.ServerId);
            if (client == null || !client.CurrentPairing || !issuer.Matches(client.ServerConfig) || !issuer.Current())
            {
                return null;
            }

            // Client-visible Direct-mode Path is handed to browsers/players, so
            // it must be an item-scoped playback token. A 6-hour session token
            // authorizes any currently visible item: putting one on this URL
            // lets anyone who can read Path swap itemId and fetch a different
            // title. Server-side relays also request an item grant, so the
            // serving peer can bind a linked original to its exact source.
            var grant = await client.GetItemGrantAsync(src.RemoteItemId.ToString("N"), cancellationToken,
                localUserId?.ToString("N"), expectedRevision: src.LinkedRevision).ConfigureAwait(false);
            if (!client.CurrentPairing || !issuer.Matches(client.ServerConfig) || !issuer.Current()) return null;
            if (cancellationToken.IsCancellationRequested) return null;
            var token = grant.Token;
            if (grant.Linked != (src.LinkedRevision != null) || (grant.Linked && grant.Revision != src.LinkedRevision)) return null;

            if (token == null)
            {
                _logger.LogWarning(
                    "[Federation] Could not obtain a playback token from server {ServerName} for item {RemoteItemId}; this source will be skipped",
                    server.Name,
                    src.RemoteItemId);
                return null;
            }

            var directAudioFlag = itemType == "Audio" ? "&audio=true" : string.Empty;

            return $"{issuer.PeerBase}/Plugins/Federation/DirectStream/{src.RemoteItemId:N}?token={Uri.EscapeDataString(token)}{directAudioFlag}";
        }

        /// <summary>
        /// Resolves the base URL that Jellyfin's own transcoder will fetch the
        /// proxied stream from. Always loopback (or the admin's InternalServerUrl
        /// override), never <see cref="FederationLibraryManager.GetLocalServerUrl"/>
        /// (the public URL configured for peer handshakes): virtually every
        /// production setup runs Jellyfin behind a public reverse proxy or VPS
        /// tunnel, so building the transcoder's ffmpeg input URL from the public
        /// host - or from the incoming request host, the even older behaviour -
        /// meant every byte of a federated Proxy-mode stream hairpinned out
        /// through DNS, the CDN, and back through the tunnel just to reach the
        /// same Jellyfin process that spawned ffmpeg. That's what a 4K stream
        /// taking minutes to start actually was, and it hit anyone with a
        /// ServerUrl configured - which peer handshakes require, so effectively
        /// everyone. Since the URL returned here goes into MediaSourceInfo.Path
        /// and is only consumed by the server-side transcoder (federated Proxy
        /// streams are never client-direct-played - clients always get HLS from
        /// Jellyfin), loopback is both correct and dramatically faster than any
        /// public route.
        ///
        /// When Configuration.InternalServerUrl isn't set (the default), uses the
        /// port Kestrel accepted this very request on (so a non-default port stays
        /// right) when available, otherwise Jellyfin's default 8096 - the same
        /// fallback FederationLibraryManager.GetInternalPlaybackBaseUrl() uses when
        /// it can't detect a live port (background sync, no request in flight).
        /// </summary>
        private string ResolveLocalServerUrl()
        {
            var configured = Plugin.Instance?.Configuration?.InternalServerUrl;
            if (!string.IsNullOrEmpty(configured))
            {
                return configured.TrimEnd('/');
            }

            var context = _httpContextAccessor.HttpContext;
            var localPort = context?.Connection?.LocalPort;
            var port = localPort.HasValue && localPort.Value > 0 ? localPort.Value : 8096;
            return $"http://127.0.0.1:{port}";
        }
    }
}
