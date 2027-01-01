using System;
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Proxies federated playback through this server (Proxy mode). The remote
    /// api_key is only used between this server and the remote server, so it is
    /// never exposed to clients. Preserves Range requests.
    /// </summary>
    public class FederationStreamHandler
    {
        // Shared for the app lifetime: streaming responses can run for hours.
        private static readonly HttpClient DefaultProxyHttpClient = new HttpClient(FederationHttp.Handler(useCookies: false))
        {
            Timeout = TimeSpan.FromHours(3)
        };

        /// <summary>
        /// Test-only seam: when set, used instead of <see cref="DefaultProxyHttpClient"/>.
        /// Tests must reset this to null afterwards.
        /// </summary>
        internal static HttpClient? HttpClientOverride { get; set; }

        internal static HttpClient ProxyHttpClient => HttpClientOverride ?? DefaultProxyHttpClient;

        // Ordinary requests, including resumes, use the same header budget as
        // Flex and cached originals. The owner's progressive MP4 encoder can
        // take longer to start on a busy server.
        private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan ConversionHeaderTimeout = TimeSpan.FromMinutes(5);

        // A single ReadAsync stalling this long (remote briefly saturated, tunnel
        // hiccup, etc.) is treated as a failed attempt and retried rather than
        // silently hanging for up to the 3-hour HttpClient timeout above.
        private static readonly TimeSpan IdleReadTimeout = TimeSpan.FromSeconds(20);

        // After progress on a versioned original, try one early range
        // recovery. The receiver gives an owner's local reader time to
        // recover first. A repeat stall gets the normal, longer allowance.
        internal TimeSpan OriginalReadTimeout { get; set; } = TimeSpan.FromSeconds(3);

        // One initial attempt plus up to two resumes for any given stall. This
        // budget resets every time a chunk is actually relayed (see
        // `consecutiveFailures` in RelayAsync) rather than being spent once for
        // the whole stream - a multi-hour federated relay (the common case for
        // FFmpeg reading a proxied stream as its transcode input, e.g. whenever
        // a client needs audio transcoding and the video is otherwise Direct
        // Streamed) would otherwise only tolerate 3 hiccups total across its
        // entire runtime before permanently dying, which for a home-hosted
        // friend server on an ordinary WAN link is often just a few minutes in -
        // FFmpeg's input then errors out with no further HLS segments ever
        // produced, and the player is left buffering forever with no way to
        // recover on its own. Resetting on progress means only *repeated*
        // stalls with no successful bytes in between exhaust the budget.
        private const int MaxAttempts = 3;

        private readonly ILogger<FederationStreamHandler> _logger;
        private readonly FederationLibraryManager _federationManager;
        private readonly RemoteAccessControlService _accessControl;
        private readonly IRemoteServerClientFactory _clientFactory;
        private readonly ExternalCatalogRegistry _externalCatalogs;
        private readonly WanBandwidthMonitor _bandwidthMonitor;
        private readonly AdaptiveSourceRanking _ranking;
        private readonly PlaybackCache? _playbackCache;
        private readonly IUserManager? _users;
        private readonly ILibraryManager? _library;
        private readonly TimeProvider _clock;

        internal void RefreshPlaybackCache() => _playbackCache?.Refresh();

        /// <summary>
        /// Initializes a new instance of the <see cref="FederationStreamHandler"/> class.
        /// </summary>
        public FederationStreamHandler(
            ILogger<FederationStreamHandler> logger,
            FederationLibraryManager federationManager,
            RemoteAccessControlService accessControl,
            IRemoteServerClientFactory clientFactory,
            ExternalCatalogRegistry externalCatalogs,
            WanBandwidthMonitor bandwidthMonitor, AdaptiveSourceRanking? ranking = null, PlaybackCache? playbackCache = null,
            IUserManager? users = null, ILibraryManager? library = null, TimeProvider? clock = null)
        {
            _logger = logger;
            _federationManager = federationManager;
            _clientFactory = clientFactory;
            _accessControl = accessControl;
            _externalCatalogs = externalCatalogs;
            _bandwidthMonitor = bandwidthMonitor;
            _ranking = ranking ?? new AdaptiveSourceRanking();
            _playbackCache = playbackCache;
            _users = users ?? playbackCache?.Users;
            _library = library ?? playbackCache?.Library;
            _clock = clock ?? playbackCache?.Clock ?? TimeProvider.System;
        }

        /// <summary>
        /// Builds the server-side direct stream URL used when proxying: mints a
        /// short-lived, single-item-scoped playback token from the remote (the
        /// same token-gated <c>DirectStream</c> gateway Direct-mode playback
        /// already uses - see <see cref="RemoteServerClient.GetPlaybackTokenAsync"/>)
        /// rather than embedding the remote's federation token directly. A
        /// federation token is not a real Jellyfin API key and would not
        /// authenticate against the remote's native streaming endpoint at all
        /// under the scoped-token model - never sent to clients or written to
        /// logs either way.
        /// </summary>
        /// <param name="serverId">The remote server to stream from.</param>
        /// <param name="remoteItemId">The item id on that server.</param>
        /// <param name="isAudio">
        /// True to use the remote's audio streaming endpoint. Songs do not stream
        /// reliably from /Videos, so the caller passes through which one it wants.
        /// </param>
        /// <param name="requestingUserId">
        /// The local user actually initiating this stream, when known - forwarded
        /// to <see cref="RemoteServerClient.GetPlaybackTokenAsync"/> so the
        /// remote's own per-remote-user rule about this user (if any) is checked
        /// at the moment it mints the token, not just by this side's own earlier
        /// (necessarily stale-tolerant) re-check against a cached copy of that
        /// rule.
        /// </param>
        public Task<string> BuildDirectStreamUrlAsync(string serverId, string remoteItemId, bool isAudio, CancellationToken cancellationToken, string? requestingUserId = null)
            => BuildDirectStreamUrlAsync(serverId, remoteItemId, isAudio, cancellationToken, requestingUserId, null);

        private sealed class LinkedRevisionChangedException : Exception { }

        private async Task<string> BuildDirectStreamUrlAsync(string serverId, string remoteItemId, bool isAudio, CancellationToken cancellationToken, string? requestingUserId, string? revision)
        {
            var server = _federationManager.GetServer(serverId);
            if (server == null)
            {
                throw new InvalidOperationException($"Server not found: {serverId}");
            }

            // Non-Jellyfin servers (Plex today) resolve their native id through
            // the cache rather than a token mint. A failed lookup here used to
            // be fatal ("no cached id - a library refresh is needed"), but the
            // stamped item.Path URLs survive across syncs while the cache is
            // re-keyed underneath them (a dedup merge re-keys an entry under a
            // different server's source id, or a refresh drops and re-adds the
            // entry), so a perfectly playable item could be left permanently
            // unplayable until the *next* successful refresh happened to fix
            // the index. Self-heal instead: fall back to scanning the cache
            // for any entry sourcing this remote item id, and if one is found
            // under a different local key, index it under this (server, item)
            // pair so every later lookup is O(1) again.
            var externalProvider = _externalCatalogs.For(server);
            if (externalProvider != null)
            {
                var nativeId = ResolveExternalNativeId(serverId, remoteItemId);

                if (string.IsNullOrEmpty(nativeId))
                {
                    throw new InvalidOperationException(
                        $"No cached {server.Kind} item id for {remoteItemId} on {server.Name}; a library refresh is needed before it can be streamed.");
                }

                var externalUrl = await externalProvider
                    .ResolveStreamUrlAsync(server, nativeId, cancellationToken)
                    .ConfigureAwait(false);

                return externalUrl ?? throw new InvalidOperationException(
                    $"{server.Name} did not return a playable file for item {nativeId}.");
            }

            if (server.Kind != ServerKind.Jellyfin)
            {
                throw new InvalidOperationException($"{server.Name} needs the optional {server.Kind} add-in to stream this item. Existing titles and settings were kept.");
            }

            var client = _clientFactory.GetClient(server);

            // The owner may serve this id from a linked library. A session
            // proves who the viewer is, not which file/link they selected.
            if (server.Paired && Pairing.PairingService.Current is { } paired)
            {
                await paired.WaitForReconnectAsync(server.Id, server.Url, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!client.CurrentPairing) throw new PlaybackCache.RevokedException();
            }
            var (token, _, linked, current) = await client.GetItemGrantAsync(remoteItemId, cancellationToken, requestingUserId, expectedRevision: revision).ConfigureAwait(false);
            if (!client.CurrentPairing) throw new PlaybackCache.RevokedException();

            // Compare with the signed path, even on cache misses, after restart,
            // and when the same catalog id now points at a different sibling.
            if (linked != !string.IsNullOrEmpty(revision) || (linked && current != revision))
                throw new LinkedRevisionChangedException();

            if (token == null)
            {
                throw new InvalidOperationException($"Could not obtain a playback token from {server.Name} for item {remoteItemId}.");
            }

            var audioFlag = isAudio ? "&audio=true" : string.Empty;
            // This URL feeds the item's static Path (including Auto/fallback).
            // Jellyfin advertises that source with the original container and
            // media streams. A WAN cap would make DirectStream return an MP4
            // H.264/AAC transcode instead, while local ffmpeg still opens it as
            // the original MKV/HEVC/HDR file. Keep the static relay raw; the
            // per-request provider source can advertise and request a capped
            // representation with matching metadata.
            return $"{RemoteServerClientFactory.EffectiveUrl(server)}/Plugins/Federation/DirectStream/{remoteItemId}?token={Uri.EscapeDataString(token)}{audioFlag}";
        }

        /// <summary>
        /// Looks up the source product's own id for a federated item, which the
        /// cache recorded at sync time (see
        /// <see cref="FederatedItemMetadata.RemoteNativeId"/>). Needed because the
        /// Guid used as a federated item's remote id is *derived* from that native
        /// id one-way, so it cannot simply be converted back. Returns null when
        /// the item isn't in the cache or predates this being recorded - in both
        /// cases the fix is a library refresh, which the caller says so.
        /// </summary>
        private string? ResolveExternalNativeId(string serverId, string remoteItemId)
        {
            if (!Guid.TryParse(remoteItemId, out var remoteGuid))
            {
                return null;
            }

            var entry = ResolveEntry(serverId, remoteGuid);
            var source = entry?.GetSourcesSnapshot().FirstOrDefault(s =>
                s.ServerId == serverId && s.RemoteItemId == remoteGuid);
            return entry == null || source == null ? null : entry.GetNativeId(source);
        }

        // Remote GUIDs are not unique across servers. Never borrow another
        // server's mapping, permissions or native id when rebuilding an index.
        private FederatedCacheEntry? ResolveEntry(string serverId, Guid remoteId)
        {
            var cache = _federationManager.Cache;
            var key = cache.TryGetLocalKeyForRemoteItem(serverId, remoteId);
            if (key == null)
            {
                var match = cache.GetAllEntries().FirstOrDefault(e => e.GetSourcesSnapshot()
                    .Any(s => s.ServerId == serverId && s.RemoteItemId == remoteId));
                if (match == null) return null;
                cache.IndexRemoteItem(serverId, remoteId, match.Key);
                key = cache.TryGetLocalKeyForRemoteItem(serverId, remoteId);
            }
            return key == null ? null : cache.GetEntryByKey(key);
        }

        /// <summary>
        /// Builds a playback URL from one of the same cache entry's OTHER
        /// sources, when the requested source itself cannot serve the item
        /// (token mint refused - typically the friend deleted or unshared the
        /// content after our last sync - or the server is unreachable). This
        /// is what turns a mid-transcode dead primary from "Playback Error"
        /// into "plays from the other server", which is exactly what dedup's
        /// redundancy exists for. Returns null when no sibling source can
        /// produce a URL either. The per-remote-user access check is re-run
        /// against each candidate server, since the rule that allowed the
        /// original source says nothing about a different one.
        /// </summary>
        private async Task<string?> BuildFallbackSiblingUrlAsync(
            string failedServerId,
            string remoteItemId,
            bool isAudio,
            CancellationToken cancellationToken,
            Guid? requestingUserGuid,
            string? mappingName,
            ProxyViewerGuard? viewer)
        {
            if (!Guid.TryParse(remoteItemId, out var remoteGuid))
            {
                return null;
            }

            var entry = ResolveEntry(failedServerId, remoteGuid);
            if (entry == null)
            {
                return null;
            }

            mappingName ??= entry.MappingName;
            var failedSource = entry.GetSourcesSnapshot().FirstOrDefault(source =>
                source.ServerId == failedServerId && source.RemoteItemId == remoteGuid);
            var advertisedContainer = failedSource?.Container ?? entry.Metadata.Container;
            foreach (var src in entry.GetSourcesSnapshot()
                .OrderBy(source => _federationManager.GetServer(source.ServerId)?.Kind == ServerKind.JellyfinAccount ? 1 : 0)
                .ThenBy(source => FederationLibraryManager.ContainersAreCompatible(advertisedContainer, source.Container) ? 0 : 1)
                .ThenBy(source => source.Priority))
            {
                if (src.ServerId == failedServerId)
                {
                    continue;
                }

                var server = _federationManager.GetServer(src.ServerId);
                if (server == null || !server.Enabled)
                {
                    continue;
                }

                var allowed = requestingUserGuid.HasValue
                    ? _accessControl.IsAllowed(server, requestingUserGuid, mappingName, src.RemoteItemId)
                    : RemoteAccessControlService.IsAllowedForEveryConfiguredUser(
                        server, mappingName, src.RemoteItemId, entry.Metadata.OfficialRating, _federationManager.Cache);
                if (!allowed)
                {
                    continue;
                }

                viewer?.Select(server, src.RemoteItemId, src.LinkedRevision);
                try
                {
                    return await BuildDirectStreamUrlAsync(src.ServerId, src.RemoteItemId.ToString("N"), isAudio, cancellationToken, requestingUserGuid?.ToString("N")).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not PlaybackCache.RevokedException)
                {
                    _logger.LogDebug(ex, "[Federation] Fallback source {ServerId} for item {ItemId} also failed", src.ServerId, remoteItemId);
                }
            }

            return null;
        }

        /// <summary>
        /// Resolves the best currently-live sibling for a shared Auto path. Every
        /// candidate is preflighted before response headers are committed. Sources
        /// that fit the measured/configured path are ordered by quality; when none
        /// fit, the least-over-budget source wins to minimize buffering.
        /// </summary>
        private async Task<(string Url, RemoteServer Server, FederatedSource Source)?> BuildAutoSourceUrlAsync(
            FederatedCacheEntry entry,
            bool isAudio,
            CancellationToken cancellationToken,
            Guid? requestingUserGuid,
            ProxyViewerGuard? viewer,
            string? advertisedContainer = null)
        {
            var candidates = entry.GetSourcesSnapshot()
                .Select(src => (Source: src, Server: _federationManager.GetServer(src.ServerId)))
                .Where(candidate => candidate.Server is { Enabled: true }
                    && FederationItemPersistenceService.AvailabilityOverride?.IsOffline(candidate.Source.ServerId) != true)
                .Select(candidate => (candidate.Source, Server: candidate.Server!))
                // ffmpeg already chose `-f` from the stamped Path's container.
                // Prefer a live sibling that demuxer can parse; only then a
                // different family (and only when Container was left unset so
                // ffmpeg will probe).
                .OrderBy(candidate => candidate.Server.Kind == ServerKind.JellyfinAccount ? 1 : 0)
                .ThenBy(candidate => FederationLibraryManager.ContainersAreCompatible(advertisedContainer, candidate.Source.Container) ? 0 : 1)
                .ThenBy(candidate => SourceFitGroup(candidate.Server, candidate.Source))
                .ThenBy(candidate => SourceOverageBitrate(candidate.Server, candidate.Source))
                .ThenByDescending(candidate => SourceHeight(candidate.Source))
                .ThenByDescending(candidate => SourceBitrate(candidate.Source))
                .ThenBy(candidate => candidate.Source.Priority)
                .ToArray();

            foreach (var candidate in candidates)
            {
                var source = candidate.Source;
                var server = candidate.Server;
                var allowed = requestingUserGuid.HasValue
                    ? _accessControl.IsAllowed(server, requestingUserGuid, entry.MappingName, source.RemoteItemId)
                    : RemoteAccessControlService.IsAllowedForEveryConfiguredUser(
                        server,
                        entry.MappingName,
                        source.RemoteItemId,
                        entry.Metadata.OfficialRating,
                        _federationManager.Cache);
                if (!allowed)
                {
                    continue;
                }

                viewer?.Select(server, source.RemoteItemId, source.LinkedRevision);
                try
                {
                    // External adapters validate the native item while resolving
                    // their internal URL in BuildDirectStreamUrlAsync. Jellyfin
                    // peers need an explicit live PlaybackInfo preflight: token
                    // minting alone can succeed for a stale/deleted cache entry.
                    if (server.Kind == ServerKind.Jellyfin)
                    {
                        var client = _clientFactory.GetClient(server);
                        var playback = await client.GetPlaybackInfoAsync(
                            source.RemoteItemId.ToString("N"),
                            cancellationToken: cancellationToken,
                            localActingUserId: requestingUserGuid?.ToString("N")).ConfigureAwait(false);
                        viewer?.Check();
                        if (playback?.MediaSources?.Count is not > 0)
                        {
                            _logger.LogWarning(
                                "[Federation] Auto skipped {ServerName} for item {ItemId}: live PlaybackInfo returned no media",
                                server.Name,
                                source.RemoteItemId);
                            continue;
                        }
                    }

                    var url = await BuildDirectStreamUrlAsync(
                        source.ServerId,
                        source.RemoteItemId.ToString("N"),
                        isAudio,
                        cancellationToken,
                        requestingUserGuid?.ToString("N")).ConfigureAwait(false);
                    return (url, server, source);
                }
                catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException)
                {
                    _logger.LogWarning(
                        "[Federation] Auto skipped {ServerName} for item {ItemId}: preflight failed ({ErrorType})",
                        server.Name,
                        source.RemoteItemId,
                        ex.GetType().Name);
                }
            }

            return null;
        }

        private int SourceFitGroup(RemoteServer server, FederatedSource source)
        {
            var bitrate = SourceBitrate(source);
            var cap = _bandwidthMonitor.GetEffectiveCapMbps(server);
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

        private long SourceOverageBitrate(RemoteServer server, FederatedSource source)
        {
            var bitrate = SourceBitrate(source);
            var cap = _bandwidthMonitor.GetEffectiveCapMbps(server);
            return cap.HasValue && bitrate > cap.Value * 1_000_000L ? bitrate : 0;
        }

        private static long SourceBitrate(FederatedSource source)
            => source.Bitrate.GetValueOrDefault() > 0
                ? source.Bitrate.GetValueOrDefault()
                : source.MediaStreams?.Where(stream => stream.BitRate.HasValue).Sum(stream => (long)stream.BitRate!.Value) ?? 0;

        private static int SourceHeight(FederatedSource source)
            => source.MediaStreams?
                .Where(stream => stream.Type == MediaBrowser.Model.Entities.MediaStreamType.Video)
                .Select(stream => stream.Height.GetValueOrDefault())
                .DefaultIfEmpty(0)
                .Max() ?? 0;

        /// <summary>
        /// Proxies the stream body through this server (Proxy mode). Preserves Range.
        /// </summary>
        public async Task HandleProxyAsync(
            string serverId,
            string remoteItemId,
            HttpRequest request,
            HttpResponse response,
            CancellationToken cancellationToken,
            bool isAudio = false,
            string? requestingUserId = null,
            bool autoSelect = false)
        {
            try
            {
                var server = _federationManager.GetServer(serverId);
                if (server == null)
                {
                    response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                Guid? requestingUserGuid = null;
                string? mappingName = null;
                FederatedCacheEntry? entry = null;
                if (!string.IsNullOrEmpty(requestingUserId) && Guid.TryParse(requestingUserId, out var parsedUserGuid))
                {
                    requestingUserGuid = parsedUserGuid;
                }

                var hasRemoteItemGuid = Guid.TryParse(remoteItemId, out var remoteItemGuid);
                if (hasRemoteItemGuid)
                {
                    entry = ResolveEntry(serverId, remoteItemGuid);
                    mappingName = entry?.MappingName;
                }

                // Static paths have no actor; the controller checks every configured
                // rule for those. Never downgrade an invalid or revoked actor to static.
                ProxyViewerGuard? viewer = null;
                if (!string.IsNullOrEmpty(requestingUserId))
                {
                    if (requestingUserGuid is not Guid actorId || actorId == Guid.Empty || !hasRemoteItemGuid || entry == null)
                        throw new PlaybackCache.RevokedException();
                    if (_users == null || _library == null) throw new PlaybackCache.RevokedException(503);
                    var download = bool.TryParse(request.Query["download"].FirstOrDefault(), out var save) && save;
                    viewer = new ProxyViewerGuard(_federationManager, _accessControl, _users, _library, _clock,
                        actorId, entry.Key, download);
                    viewer.Select(server, remoteItemGuid, request.Query["linkedRevision"].ToString());
                }

                using var playback = viewer?.CacheEligible == true && !autoSelect && !isAudio && requestingUserGuid.HasValue
                    ? _playbackCache?.Open(serverId, remoteItemGuid, requestingUserGuid.Value, request, cancellationToken) : null;
                if (playback != null) cancellationToken = playback.Token;
                var activeServerId = serverId;
                var activeItemId = remoteItemId;
                string url;
                if (autoSelect && entry != null && entry.GetSourcesSnapshot().Length > 1)
                {
                    var requestedSource = hasRemoteItemGuid
                        ? entry.GetSourcesSnapshot().FirstOrDefault(source =>
                            string.Equals(source.ServerId, serverId, StringComparison.OrdinalIgnoreCase)
                            && source.RemoteItemId == remoteItemGuid)
                        : null;
                    var selected = await BuildAutoSourceUrlAsync(
                        entry,
                        isAudio,
                        cancellationToken,
                        requestingUserGuid,
                        viewer,
                        requestedSource?.Container ?? entry.Metadata.Container).ConfigureAwait(false);
                    if (selected == null)
                    {
                        throw new InvalidOperationException($"No currently playable source for item {remoteItemId}.");
                    }

                    url = selected.Value.Url;
                    server = selected.Value.Server;
                    activeServerId = selected.Value.Source.ServerId;
                    activeItemId = selected.Value.Source.RemoteItemId.ToString("N");
                    _logger.LogInformation(
                        "[Federation] Auto selected {ServerName} for item {ItemId} ({Bitrate} bps, {Height}p)",
                        server.Name,
                        activeItemId,
                        SourceBitrate(selected.Value.Source),
                        SourceHeight(selected.Value.Source));
                }
                else
                {
                    // A source-bound URL must never silently deliver another file:
                    // identical containers can still have different track indexes,
                    // HDR formats and bitrates. Clients can select a fresh sibling.
                    if (FederationItemPersistenceService.AvailabilityOverride?.IsOffline(serverId) == true)
                    {
                        response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                        return;
                    }

                    var revision = request.Query["linkedRevision"].ToString();
                    url = playback?.PreparedUrl ?? await BuildDirectStreamUrlAsync(serverId, remoteItemId, isAudio, cancellationToken,
                        requestingUserId, revision.Length == 0 ? null : revision).ConfigureAwait(false);
                }

                _logger.LogInformation("[Federation] Proxying item {ItemId} from server {Server}", activeItemId, server.Name);
                FederationPlaybackRoutes.Record(RemoteMediaPath.QueryValue(request.Query, "PlaySessionId"), FederatedRoute.Relay);

                // Source selection and the native transcode request enforce the
                // bitrate ceiling. Pacing the original bytes here only starves
                // ffmpeg when the source needs conversion.
                // A receiver can absorb a short peer interruption while its
                // player is consuming queued data. Only long original media
                // transfers qualify. Local transcodes and downloads stay lean.
                var receiving = !bool.TryParse(request.Query["download"].FirstOrDefault(), out var downloading) || !downloading;
                var reserveKind = receiving ? (isAudio ? OriginalMediaKind.Audio : OriginalMediaKind.Video) : (OriginalMediaKind?)null;
                var selectedFile = entry?.GetSourcesSnapshot().FirstOrDefault(s => s.ServerId == activeServerId
                    && Guid.TryParse(activeItemId, out var id) && s.RemoteItemId == id);
                var rate = selectedFile == null ? 0 : (int)Math.Clamp(SourceBitrate(selectedFile), 0, int.MaxValue);
                var upstreamStatus = await RelayAsync(url, request, response, cancellationToken, capMbps: null,
                    observationServerId: activeServerId, playback: playback, viewer: viewer,
                    receiverMedia: reserveKind, mediaBitrate: rate).ConfigureAwait(false);

                // An ordinary friend may have lost an item grant on restart.
                // Never renew a rejected linked grant inside an existing stream:
                // the same catalog id could now refer to a different file.
                if (upstreamStatus is 401 or 403 && !response.HasStarted)
                {
                    viewer?.Check();
                    playback?.Check();
                    var actor = autoSelect ? requestingUserGuid?.ToString("N") : requestingUserId;
                    // The owner may reuse an existing viewer grant when preparing.
                    // Retire that exact rejected token from both places before retry.
                    var wasPrepared = playback?.RetirePreparation() == true;
                    if (server.Kind == ServerKind.Jellyfin
                        && !RemoteServerClient.RetireRejectedNativeGrant(activeServerId, activeItemId, actor, url) && !wasPrepared)
                    {
                        response.StatusCode = upstreamStatus.Value;
                        return;
                    }

                    try
                    {
                        url = await BuildDirectStreamUrlAsync(activeServerId, activeItemId, isAudio, cancellationToken, actor).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TaskCanceledException)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!autoSelect || request.Headers.ContainsKey("Range") || request.Headers.ContainsKey("If-Range"))
                        {
                            response.StatusCode = upstreamStatus.Value;
                            return;
                        }
                        var retryFallbackUrl = await BuildFallbackSiblingUrlAsync(activeServerId, activeItemId, isAudio, cancellationToken, requestingUserGuid, mappingName, viewer).ConfigureAwait(false);
                        if (retryFallbackUrl == null)
                        {
                            throw;
                        }

                        url = retryFallbackUrl;
                    }

                    _logger.LogInformation(
                        "[Federation] Remote rejected the streaming token for item {ItemId} on {Server}; re-minted and retrying once",
                        remoteItemId,
                        server.Name);
                    await RelayAsync(url, request, response, cancellationToken, capMbps: null,
                        observationServerId: activeServerId, playback: playback, viewer: viewer,
                        receiverMedia: reserveKind, mediaBitrate: rate).ConfigureAwait(false);
                }
            }
            catch (PlaybackCache.RevokedException revoked)
            {
                response.StatusCode = revoked.Status;
            }
            catch (LinkedRevisionChangedException)
            {
                response.StatusCode = StatusCodes.Status403Forbidden;
            }
            catch (Exception ex)
            {
                // An upstream exception may contain the private host or account URL.
                _logger.LogError("[Federation] Error proxying stream ({ErrorType})", ex.GetType().Name);
                if (!response.HasStarted)
                {
                    response.StatusCode = StatusCodes.Status500InternalServerError;
                }
                else
                {
                    response.HttpContext.Abort();
                }
            }
        }

        /// <summary>
        /// Relays the byte stream for an already-authorized Direct-mode gateway
        /// request (see <c>FederationController.DirectStream</c>): the controller has
        /// already validated the caller's playback token and built the loopback URL
        /// to this server's own native stream endpoint, so no server/access-control
        /// lookup happens here - just the shared relay loop.
        /// </summary>
        public async Task HandleDirectGatewayAsync(
            string loopbackUrl,
            HttpRequest request,
            HttpResponse response,
            CancellationToken cancellationToken,
            string? internalRelayKey = null, string? observationServerId = null)
        {
            await RelayAsync(loopbackUrl, request, response, cancellationToken, internalRelayKey: internalRelayKey).ConfigureAwait(false);
        }

        internal Task<int?> HandleOriginalMediaGatewayAsync(string url, HttpRequest request,
            HttpResponse response, CancellationToken token, string relayKey, int? mediaBitrate = null, OriginalMediaKind kind = OriginalMediaKind.Video,
            PlaybackCacheProtocol.Owner? owner = null, string? fileStamp = null, Func<string?>? currentStamp = null)
            => RelayAsync(url, request, response, token, internalRelayKey: relayKey, originalMedia: kind, mediaBitrate: mediaBitrate, owner: owner, fileStamp: fileStamp, currentStamp: currentStamp);

        /// <summary>
        /// Shared relay core used by both <see cref="HandleProxyAsync"/> (Proxy mode,
        /// fetching from a friend's remote server) and <see cref="HandleDirectGatewayAsync"/>
        /// (Direct mode's token-gated gateway, fetching from this server's own
        /// loopback). Streams <paramref name="url"/>'s body through to
        /// <paramref name="response"/>, preserving Range/resume semantics - see the
        /// inline comments below for the hard-won bugfix rationale (content-length
        /// mismatches, range-resume correctness, Kestrel abort semantics) this logic
        /// encodes.
        /// <para>
        /// Returns the upstream HTTP status code when the remote rejected the
        /// request outright (before anything was relayed), null otherwise
        /// (completed, aborted after headers, or retries exhausted). Callers use
        /// the status to distinguish "rejected" (e.g. a stale token after a remote
        /// restart - potentially recoverable with a re-minted token) from every
        /// other outcome.
        /// </para>
        /// </summary>
        /// <param name="capMbps">
        /// When set, paces writes to <paramref name="response"/>. Null (the normal
        /// playback case) relays at the available rate; WAN limits are applied to
        /// converted output, not by starving an original file being decoded.
        /// </param>
        // How long the friend's server took to answer, and to send the first byte, is the
        // first thing to check when a title is slow to start. Quiet unless it was slow:
        // ffmpeg opens many ranges per play, so every one would drown the log.
        private const long SlowStartLogThresholdMs = 2000;

        private void LogSlowStart(string upstreamLabel, long rangeStart, long headersMs, long firstByteMs)
        {
            if (headersMs >= SlowStartLogThresholdMs || firstByteMs >= SlowStartLogThresholdMs)
            {
                _logger.LogInformation(
                    "[Federation][timing] Slow upstream response from {UpstreamHost} at byte {Offset}: headers after {HeadersMs} ms, first data after {FirstByteMs} ms",
                    upstreamLabel,
                    rangeStart,
                    headersMs,
                    firstByteMs);
            }
            else
            {
                _logger.LogDebug(
                    "[Federation][timing] Upstream {UpstreamHost} at byte {Offset}: headers {HeadersMs} ms, first data {FirstByteMs} ms",
                    upstreamLabel,
                    rangeStart,
                    headersMs,
                    firstByteMs);
            }
        }

        private async Task<HttpResponseMessage> SendForHeadersAsync(HttpClient transport, HttpRequestMessage request,
            bool localGateway, CancellationToken cancellationToken, bool firstSeek = false)
        {
            // BuildDirectGatewayLoopbackUrl uses /stream.mp4 only for a capped
            // video conversion. A remote URL alone cannot select this budget.
            var converting = localGateway && request.RequestUri!.AbsolutePath.EndsWith("/stream.mp4", StringComparison.OrdinalIgnoreCase);
            // A nonzero original seek can hit a stale keep-alive connection.
            // Give only the first header attempt a short deadline. An encoder,
            // cold start or repeat attempt keeps its normal allowance.
            var timeout = converting ? ConversionHeaderTimeout
                : firstSeek ? TimeSpan.FromSeconds(localGateway ? 4 : 6) : HeaderTimeout;
            using var deadline = new CancellationTokenSource(timeout, _clock);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            var reply = await transport.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token).ConfigureAwait(false);
            if (stop.IsCancellationRequested)
            {
                reply.Dispose();
                stop.Token.ThrowIfCancellationRequested();
            }

            // Both timer and linked source are disposed before any body read.
            // The existing client cancellation and per-read idle limit continue.
            return reply;
        }

        // At most one continuation for the current HTTP response. Its body
        // stays unread until every preceding byte has reached the player.
        // A seek, disconnect or downstream error retires the unused response.
        private sealed class Continuation : IAsyncDisposable
        {
            private CancellationTokenSource? _stop;
            private Task<HttpResponseMessage>? _pending;
            private long _offset;
            internal bool Pending => _pending != null;

            internal void Start(long offset, Func<CancellationToken, Task<HttpResponseMessage>> open, CancellationToken token)
            {
                _offset = offset;
                _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
                _pending = open(_stop.Token);
            }

            internal async Task<HttpResponseMessage> TakeAsync(long position)
            {
                if (position != _offset) throw new PlaybackCache.RevokedException(502);
                try { return await _pending!.ConfigureAwait(false); }
                finally { _pending = null; _stop!.Dispose(); _stop = null; }
            }

            public async ValueTask DisposeAsync()
            {
                if (_pending == null) return;
                _stop!.Cancel();
                try { (await _pending.ConfigureAwait(false)).Dispose(); }
                catch (Exception) { /* The player has already left. */ }
                finally { _stop.Dispose(); }
            }
        }

        private async Task<int?> RelayAsync(
            string url,
            HttpRequest request,
            HttpResponse response,
            CancellationToken cancellationToken,
            int? capMbps = null,
            string? internalRelayKey = null, string? observationServerId = null, OriginalMediaKind? originalMedia = null, int? mediaBitrate = null,
            PlaybackCacheProtocol.Owner? owner = null, PlaybackCache.Scope? playback = null, ProxyViewerGuard? viewer = null, OriginalMediaKind? receiverMedia = null, string? fileStamp = null, Func<string?>? currentStamp = null)
        {
            var flex = FlexPrivacy.FindUpstream(url, Plugin.Instance?.Configuration?.RemoteServers);
            var privateFlex = flex != null;
            var upstreamLabel = privateFlex ? flex!.Name : GetSafeUpstreamHost(url);
            var rangeStart = 0L;
            byte[]? buffer = null;
            byte[]? lookaheadBuffer = null;
            var startupTimer = Stopwatch.StartNew();
            var firstByteWritten = false;
            var headersSent = false;
            try
            {
                var range = request.Headers["Range"].FirstOrDefault();
                if (privateFlex && range != null)
                {
                    // Only a standard byte range crosses the privacy boundary, not arbitrary client headers.
                    if (!System.Net.Http.Headers.RangeHeaderValue.TryParse(range, out var parsedRange)
                        || parsedRange.Unit != "bytes" || parsedRange.Ranges.Count != 1)
                    {
                        response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                        return response.StatusCode;
                    }
                    range = parsedRange.ToString();
                }
                var (rangeStartInit, rangeEnd) = ParseRange(range);
                rangeStart = rangeStartInit;

                // 256 KB: the relay is a pure copy loop, so a larger buffer means
                // proportionally fewer await/syscall round trips per byte on the
                // hot path of every federated stream - meaningful for 4K bitrates
                // and seek-heavy HLS segment fetching through the two-hop chain.
                const int bufferSize = 262144;

                // Consecutive failures with no successful byte relayed in between -
                // reset to 0 on every chunk actually written to the client, so a
                // long-running relay's retry budget doesn't get spent down over its
                // whole lifetime (see MaxAttempts).
                var consecutiveFailures = 0;

                // Mbps -> bytes/sec. A single Stopwatch spanning the whole relay
                // (including any mid-stream stall/retry) rather than per-attempt:
                // time spent stalled counts against nothing, since no bytes flowed
                // during it, which is exactly the "don't punish downtime" behavior
                // wanted - it naturally lets a resumed relay catch up to the target
                // average rate instead of adding an extra artificial delay on top
                // of a stall that already happened.
                var capBytesPerSecond = capMbps.HasValue ? capMbps.Value * 1_000_000L / 8 : (long?)null;
                var throttle = capBytesPerSecond.HasValue ? Stopwatch.StartNew() : null;
                long bytesRelayed = 0;
                long observedBytes = 0;
                var observedReadTime = TimeSpan.Zero;
                PlaybackCache.ResumeGuard? resumeGuard = null;
                var lastSlowReadLog = TimeSpan.MinValue;
                var continuity = new RelayContinuity();
                var recoverMedia = originalMedia.HasValue || receiverMedia.HasValue;
                await using var nextRange = new Continuation();
                var allowOverlap = recoverMedia && !privateFlex && !capMbps.HasValue && HttpMethods.IsGet(request.Method)
                    && !request.Headers.ContainsKey("If-Range") && !request.Headers.ContainsKey("If-None-Match")
                    && !request.Headers.ContainsKey("If-Modified-Since");

                while (true)
                {
                    try
                    {
                        using var remoteReq = new HttpRequestMessage(HttpMethods.IsHead(request.Method) ? HttpMethod.Head : HttpMethod.Get, url);
                        remoteReq.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
                        if (internalRelayKey != null)
                        {
                            remoteReq.Headers.Authorization = JellyfinAuthorization.Create(internalRelayKey);
                        }
                        if (flex != null)
                        {
                            // Only the saved account credential and a generic device identity go upstream.
                            // Never send the viewer's IP, cookies, authorization or validators.
                            JellyfinAccountCatalogProvider.Authorize(remoteReq, flex);
                        }
                        else
                        {
                            foreach (var header in new[] { "If-Range", "If-None-Match", "If-Modified-Since" })
                            {
                                if (request.Headers.TryGetValue(header, out var value)) remoteReq.Headers.TryAddWithoutValidation(header, value.ToArray());
                            }
                        }
                        var requestRange = !headersSent ? range : rangeStart > 0 || rangeEnd.HasValue
                            ? $"bytes={rangeStart}-{(rangeEnd.HasValue ? rangeEnd.Value.ToString() : string.Empty)}"
                            : null;
                        if (requestRange != null)
                        {
                            remoteReq.Headers.TryAddWithoutValidation("Range", requestRange);
                        }

                        viewer?.Check();
                        if (headersSent && recoverMedia) continuity.Prepare(remoteReq);
                        resumeGuard?.Prepare(remoteReq);
                        if (owner != null && !owner.Authorized()) throw new PlaybackCache.RevokedException();
                        playback?.Check();
                        await using var cache = !privateFlex && !headersSent && range != null ? playback?.Begin(remoteReq) : null;
                        if (!headersSent && playback?.Warm != null && cache == null) return 403;
                        var attemptWatch = Stopwatch.StartNew();
                        var transport = privateFlex ? HttpClientOverride ?? FlexTransport.Client : ProxyHttpClient;
                        using var remoteResp = nextRange.Pending
                            ? await nextRange.TakeAsync(rangeStart).ConfigureAwait(false)
                            : await SendForHeadersAsync(transport, remoteReq, internalRelayKey != null, cancellationToken,
                                firstSeek: allowOverlap && !headersSent && consecutiveFailures == 0
                                    && cache == null && playback?.Warm == null && remoteReq.Headers.Range is { Ranges.Count: 1 } firstRange
                                    && firstRange.Ranges.Single().From.HasValue).ConfigureAwait(false);
                        viewer?.Check();
                        var headersMs = attemptWatch.ElapsedMilliseconds;
                        var firstByteLogged = false;

                        if (privateFlex && ((int)remoteResp.StatusCode is >= 300 and < 400
                            || (remoteResp.IsSuccessStatusCode && !FlexPrivacy.IsRawMedia(remoteResp.Content.Headers.ContentType?.MediaType))))
                        {
                            // Do not forward redirects, fake media responses or a manifest with external URLs.
                            if (response.HasStarted) { response.HttpContext.Abort(); return null; }
                            response.StatusCode = StatusCodes.Status502BadGateway;
                            return response.StatusCode;
                        }

                        if (!remoteResp.IsSuccessStatusCode && remoteResp.StatusCode != System.Net.HttpStatusCode.PartialContent)
                        {
                            // A reconnecting peer may briefly report a gateway
                            // outage. Never retry explicit refusals, throttling,
                            // redirects or responses with a retry policy.
                            if (recoverMedia && firstByteWritten && consecutiveFailures < MaxAttempts - 1
                                && (int)remoteResp.StatusCode is 502 or 503 or 504
                                && !remoteResp.Headers.Contains("Retry-After")
                                && !remoteResp.Headers.Contains(FriendDataLimits.RefusalHeader))
                                throw new IOException("Temporary media gateway outage");

                            // "bytes=0-" asks for the whole file, so a plain request
                            // is an equivalent answer. ffprobe sends exactly that,
                            // and an upstream that refused it with 416 left a song
                            // with no audio stream, which Jellyfin's player then
                            // crashed on ("Value cannot be null (audioStream)").
                            if (remoteResp.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable
                                && !headersSent && range != null && rangeStart == 0 && !rangeEnd.HasValue)
                            {
                                _logger.LogWarning(
                                    "[Federation] Upstream stream at {UpstreamHost} refused the range \"{Range}\" (HTTP 416, {ContentRange}); asking for the whole file instead",
                                    upstreamLabel,
                                    range,
                                    remoteResp.Content.Headers.ContentRange?.ToString() ?? "no Content-Range");
                                range = null;
                                continue;
                            }

                            // The friend refused for one of its own per-friend limits:
                            // say so plainly (the viewer's player only sees a 429) and
                            // pass the reason on.
                            if (!privateFlex && (int)remoteResp.StatusCode == 429 && remoteResp.Headers.TryGetValues(FriendDataLimits.RefusalHeader, out var refusal))
                            {
                                var why = refusal.FirstOrDefault();
                                _logger.LogWarning(
                                    "[Federation] The friend at {UpstreamHost} refused this stream: {Reason}",
                                    upstreamLabel,
                                    FriendDataLimits.Describe(why));
                                if (!headersSent && why != null)
                                {
                                    response.Headers[FriendDataLimits.RefusalHeader] = why;
                                }
                            }
                            else if ((int)remoteResp.StatusCode >= 400 && (int)remoteResp.StatusCode < 500)
                            {
                                _logger.LogWarning(
                                    "[Federation] Upstream stream at {UpstreamHost} returned HTTP {StatusCode} for range {Range} ({ContentRange})",
                                    upstreamLabel,
                                    (int)remoteResp.StatusCode,
                                    range ?? "none",
                                    remoteResp.Content.Headers.ContentRange?.ToString() ?? "no Content-Range");
                            }

                            if ((int)remoteResp.StatusCode >= 500)
                            {
                                if (observationServerId != null) _ranking.ObserveStall(observationServerId);
                                _logger.LogWarning(
                                    "[Federation] Upstream stream at {UpstreamHost} returned HTTP {StatusCode}",
                                    upstreamLabel,
                                    (int)remoteResp.StatusCode);
                            }

                            if (!headersSent)
                            {
                                response.StatusCode = (int)remoteResp.StatusCode;
                                if (remoteResp.Content.Headers.ContentRange != null)
                                    response.Headers["Content-Range"] = remoteResp.Content.Headers.ContentRange.ToString();
                            }

                            // A retry cannot turn an already-started successful
                            // response into an upstream error page or a normally
                            // completed, truncated body. Before the first client
                            // body byte, however, return the status so the caller
                            // can still re-mint a rejected playback token.
                            if (firstByteWritten || response.HasStarted)
                            {
                                response.HttpContext.Abort();
                                return null;
                            }

                            return (int)remoteResp.StatusCode;
                        }

                        if (recoverMedia && !RelayContinuity.ValidPartial(remoteResp, remoteReq))
                        {
                            if (headersSent || response.HasStarted) response.HttpContext.Abort();
                            else response.StatusCode = cache == null ? StatusCodes.Status502BadGateway : StatusCodes.Status503ServiceUnavailable;
                            return null;
                        }
                        resumeGuard?.Confirm(remoteReq, remoteResp);
                        // This is a new file open even when it happened on the
                        // owner itself. Revalidate the original selection after
                        // upstream headers and before delivering another byte.
                        if (headersSent && fileStamp != null && currentStamp != null && currentStamp() != fileStamp)
                        {
                            response.HttpContext.Abort();
                            return null;
                        }
                        if (headersSent && recoverMedia && !continuity.Matches(remoteResp, rangeStart))
                        {
                            response.HttpContext.Abort();
                            return null;
                        }
                        if (headersSent && owner != null && !owner.Authorized()) throw new PlaybackCache.RevokedException();
                        // The first reply fixed the range advertised to the player.
                        // A bounded request can still be at byte zero after a failed
                        // first read. Never replace it with a whole file or a 206
                        // that would end at a different offset.
                        if (headersSent && (rangeStart > 0 || rangeEnd.HasValue)
                            && (remoteResp.StatusCode != System.Net.HttpStatusCode.PartialContent
                                || remoteResp.Content.Headers.ContentRange?.From != rangeStart
                                || (rangeEnd.HasValue && remoteResp.Content.Headers.ContentRange?.To != rangeEnd)))
                        {
                            response.HttpContext.Abort();
                            return null;
                        }

                        if (!headersSent)
                        {
                            if (playback?.Warm is { } warm && !cache!.Confirms(warm, remoteResp)) return 403;
                            if (cache != null && await cache.AcceptAsync(remoteResp, response, cancellationToken).ConfigureAwait(false))
                                return null;
                            resumeGuard = cache?.Pin(remoteReq);
                            if (owner != null && await PlaybackCacheProtocol.ConfirmAsync(owner, request, response, remoteResp, cancellationToken).ConfigureAwait(false))
                                return null;
                            response.StatusCode = (int)remoteResp.StatusCode;
                            if (remoteResp.Content.Headers.ContentType != null)
                            {
                                response.ContentType = privateFlex ? remoteResp.Content.Headers.ContentType.MediaType : remoteResp.Content.Headers.ContentType.ToString();
                            }

                            if (remoteResp.Content.Headers.ContentLength.HasValue)
                            {
                                // The number of bytes this response body will actually
                                // contain, full stop - not rangeStart plus that. A 206's
                                // Content-Length is already relative to the requested
                                // range (e.g. a 5,000,000-byte remaining length for a
                                // 6,000,000-byte file when the client asked for
                                // "bytes=1000000-"), so adding rangeStart on top
                                // overstated it by exactly the seek offset on every
                                // non-zero-start request - which is every seek, and every
                                // buffer-ahead read during normal playback. Clients then
                                // waited forever for bytes that were never coming: this is
                                // what "seeking is broken" and "playback stalls" actually
                                // were. A later retry never re-enters this block (guarded
                                // by headersSent below), so this value, captured once, is
                                // also the correct total across every subsequent resume -
                                // each resume's own remaining length keeps summing back to
                                // what was promised here.
                                response.ContentLength = remoteResp.Content.Headers.ContentLength.Value;
                            }

                            if (remoteResp.Headers.Contains("Accept-Ranges"))
                            {
                                response.Headers["Accept-Ranges"] = privateFlex ? "bytes" : remoteResp.Headers.GetValues("Accept-Ranges").FirstOrDefault() ?? "bytes";
                            }

                            if (remoteResp.Content.Headers.ContentRange != null)
                            {
                                response.Headers["Content-Range"] = remoteResp.Content.Headers.ContentRange.ToString();
                                rangeStart = remoteResp.Content.Headers.ContentRange.From ?? rangeStart;
                                // A suffix request has no absolute bounds until the
                                // source answers. Resume within that actual range.
                                rangeEnd = remoteResp.Content.Headers.ContentRange.To ?? rangeEnd;
                            }
                            else if (remoteResp.StatusCode == System.Net.HttpStatusCode.OK)
                            {
                                // The upstream ignored the requested range. Its full body
                                // starts at zero and is not bounded by the original seek.
                                rangeStart = 0;
                                rangeEnd = null;
                            }

                            if (recoverMedia) continuity.Capture(remoteResp);
                            if (originalMedia != null && RelayContinuity.Stamp(remoteResp, fileStamp) is { } stamp)
                                response.Headers[RelayContinuity.StampHeader] = stamp;
                            headersSent = true;
                        }

                        if (HttpMethods.IsHead(request.Method)) return null;

                        await using var remoteStream = await remoteResp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                        var expectedAttemptBytes = remoteResp.Content.Headers.ContentLength;
                        if (recoverMedia && remoteResp.Content.Headers.ContentRange is { From: long start, To: long end })
                            expectedAttemptBytes = end - start + 1;
                        var attemptStart = rangeStart;
                        var earlyRetry = allowOverlap && resumeGuard == null && cache == null
                            && consecutiveFailures == 0 && expectedAttemptBytes is > 1
                            && remoteResp.Content.Headers.ContentEncoding.Count == 0
                            && continuity.CanReopen(attemptStart + 1, fileStamp != null && currentStamp != null);
                        TimeSpan? upstreamSilence = earlyRetry ? TimeSpan.FromSeconds(receiverMedia.HasValue ? 2 : 1.5) : null;
                        await using var readAhead = originalMedia is { } kind
                            ? OriginalMediaReadAhead.TryStart(remoteStream, expectedAttemptBytes, cancellationToken, mediaBitrate, kind, upstreamSilence: upstreamSilence)
                            : receiverMedia is { } incoming && cache?.Reading != true && !capBytesPerSecond.HasValue
                                && remoteResp.Content.Headers.ContentEncoding.Count == 0
                                && remoteResp.Content.Headers.ContentType?.MediaType is { } type
                                && (type.StartsWith("video/", StringComparison.OrdinalIgnoreCase) || type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
                                ? OriginalMediaReadAhead.TryStart(remoteStream, expectedAttemptBytes, cancellationToken, mediaBitrate, incoming, receiving: true, upstreamSilence: upstreamSilence)
                                : null;
                        var input = readAhead?.Reader ?? remoteStream;
                        long attemptBytesRead = 0;
                        buffer ??= ArrayPool<byte>.Shared.Rent(bufferSize);
                        async Task<(int Read, TimeSpan Elapsed)> ReadChunkAsync(byte[] target, CancellationToken token)
                        {
                            using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                            // A fresh nonzero range is already a seek. Its very
                            // first read can stall before we have sent any bytes.
                            var seekStart = allowOverlap && !firstByteWritten && rangeStart > 0
                                && remoteResp.StatusCode == System.Net.HttpStatusCode.PartialContent
                                && cache == null && resumeGuard == null && remoteResp.Content.Headers.ContentEncoding.Count == 0;
                            var canResume = recoverMedia && !privateFlex && (firstByteWritten || seekStart) && consecutiveFailures == 0
                                && cache?.Reading != true && expectedAttemptBytes > attemptBytesRead
                                && continuity.CanReopen(rangeStart, fileStamp != null && currentStamp != null);
                            idleCts.CancelAfter(canResume
                                ? OriginalReadTimeout + (receiverMedia.HasValue ? TimeSpan.FromSeconds(1) : TimeSpan.Zero)
                                : IdleReadTimeout);
                            var beforeRead = Stopwatch.GetTimestamp();
                            try
                            {
                                var count = cache?.Reading == true
                                    ? await cache.ReadAsync(input, target.AsMemory(0, bufferSize), idleCts.Token).ConfigureAwait(false)
                                    : readAhead != null
                                        ? await readAhead.ReadAsync(target.AsMemory(0, bufferSize), idleCts.Token).ConfigureAwait(false)
                                        : await input.ReadAsync(target.AsMemory(0, bufferSize), idleCts.Token).ConfigureAwait(false);
                                return (count, Stopwatch.GetElapsedTime(beforeRead));
                            }
                            catch (Exception ex) when (ex is not PlaybackCache.RevokedException && !token.IsCancellationRequested)
                            {
                                if (observationServerId != null) _ranking.ObserveStall(observationServerId);
                                throw;
                            }
                        }

                        var nextChunk = await ReadChunkAsync(buffer, cancellationToken).ConfigureAwait(false);
                        while (true)
                        {
                            var (read, readTime) = nextChunk;
                            // Pipe delivery measures the player's consumption,
                            // not the network. Count only actual upstream reads.
                            if (readAhead == null) observedReadTime += readTime;
                            // A read can recover before the 20-second retry timer
                            // yet still drain a 4K player's buffer. Distinguish an
                            // upstream data gap from downstream backpressure; only
                            // log actual waits for bytes, rate-limited per request.
                            if (readTime.TotalMilliseconds >= SlowStartLogThresholdMs
                                && (lastSlowReadLog == TimeSpan.MinValue || startupTimer.Elapsed - lastSlowReadLog >= TimeSpan.FromSeconds(10)))
                            {
                                lastSlowReadLog = startupTimer.Elapsed;
                                _logger.LogInformation("[Federation][timing] Upstream data gap from {UpstreamHost} at byte {Offset}: {WaitMs} ms",
                                    upstreamLabel, rangeStart, (long)readTime.TotalMilliseconds);
                            }

                            if (!firstByteLogged)
                            {
                                firstByteLogged = true;
                                LogSlowStart(upstreamLabel, rangeStart, headersMs, attemptWatch.ElapsedMilliseconds);
                            }

                            if (read == 0)
                            {
                                if (expectedAttemptBytes.HasValue && attemptBytesRead < expectedAttemptBytes.Value)
                                {
                                    // A clean TCP/HTTP EOF is still a failed
                                    // attempt when the declared body is short.
                                    // Enter the same bounded resume path as a
                                    // dropped connection instead of completing a
                                    // truncated client response normally.
                                    throw new IOException("Upstream response ended before its declared Content-Length");
                                }

                                if (observationServerId != null && observedBytes > 0) _ranking.ObserveTransfer(observationServerId, observedBytes, observedReadTime);
                                return null;
                            }

                            // Check at consumption, after slow reads or downstream
                            // backpressure, even on ordinary and resumed responses.
                            viewer?.CheckIfDue();
                            if (recoverMedia && !continuity.CanWrite(rangeStart, read))
                            {
                                response.HttpContext.Abort();
                                return null;
                            }
                            // Reopen the exact remainder while the reserve is
                            // still draining. The normal retry loop validates
                            // the status, Content-Range, version and permission
                            // again before a single new byte is delivered.
                            if (earlyRetry && !nextRange.Pending && firstByteWritten && readAhead != null
                                && readAhead.InterruptedAfter is > 0 and var boundary
                                && boundary - attemptBytesRead >= bufferSize
                                && continuity.CanReopen(attemptStart + boundary, fileStamp != null && currentStamp != null))
                            {
                                viewer?.Check();
                                playback?.Check();
                                if ((owner != null && !owner.Authorized()) || (fileStamp != null && currentStamp != null && currentStamp() != fileStamp))
                                    throw new PlaybackCache.RevokedException();
                                var offset = checked(attemptStart + boundary);
                                var resumeEnd = rangeEnd;
                                nextRange.Start(offset, async stop =>
                                {
                                    await Task.Delay(125, stop).ConfigureAwait(false);
                                    using var retry = new HttpRequestMessage(HttpMethod.Get, url);
                                    retry.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
                                    if (internalRelayKey != null) retry.Headers.Authorization = JellyfinAuthorization.Create(internalRelayKey);
                                    retry.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(offset, resumeEnd);
                                    continuity.Prepare(retry);
                                    return await SendForHeadersAsync(transport, retry, internalRelayKey != null, stop).ConfigureAwait(false);
                                }, cancellationToken);
                            }
                            attemptBytesRead += read;
                            if (readAhead == null) observedBytes += read;
                            if (observedReadTime.TotalSeconds >= 5)
                            {
                                if (observationServerId != null && observedBytes > 0) _ranking.ObserveTransfer(observationServerId, observedBytes, observedReadTime);
                                observedBytes = 0; observedReadTime = TimeSpan.Zero;
                            }

                            // Keep the upstream read in flight while Kestrel is
                            // applying downstream backpressure. Serial reads/writes
                            // can make two individually fast hops alternate rather
                            // than run together, starving a high-bitrate player.
                            // At most one additional 256 KiB chunk is ever in flight;
                            // a fast downstream allocates no second buffer. No
                            // speculative read is performed on a paced response.
                            Task<(int Read, TimeSpan Elapsed)>? ahead = null;
                            CancellationTokenSource? aheadCancellation = null;
                            try
                            {
                                var write = response.Body.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                                if (!write.IsCompletedSuccessfully && readAhead == null && cache?.Reading != true && !capBytesPerSecond.HasValue)
                                {
                                    lookaheadBuffer ??= ArrayPool<byte>.Shared.Rent(bufferSize);
                                    aheadCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                                    ahead = ReadChunkAsync(lookaheadBuffer, aheadCancellation.Token);
                                }

                                await write.ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                // A downstream write can have transmitted a partial
                                // chunk before failing. Do not resume it or retry at
                                // an uncertain offset. Cancel and observe the
                                // upstream read before recycling either buffer.
                                if (ahead != null)
                                {
                                    aheadCancellation!.Cancel();
                                    try { await ahead.ConfigureAwait(false); } catch (Exception) { }
                                }

                                aheadCancellation?.Dispose();
                                if (cancellationToken.IsCancellationRequested)
                                {
                                    _logger.LogDebug("[Federation] Relayed stream cancelled during a downstream write");
                                }
                                else
                                {
                                    _logger.LogWarning("[Federation] Downstream stream write failed ({ErrorType}); closing without an unsafe retry", ex.GetType().Name);
                                }

                                response.HttpContext.Abort();
                                return null;
                            }
                            if (!firstByteWritten)
                            {
                                firstByteWritten = true;
                                _logger.LogDebug("[Federation] Relay first body write completed in {ElapsedMs} ms", startupTimer.Elapsed.TotalMilliseconds);
                            }
                            readAhead?.Uploaded(read);
                            owner?.Uploaded();
                            rangeStart += read;
                            consecutiveFailures = 0;

                            if (capBytesPerSecond.HasValue)
                            {
                                bytesRelayed += read;
                                var targetElapsed = TimeSpan.FromSeconds(bytesRelayed / (double)capBytesPerSecond.Value);
                                var actualElapsed = throttle!.Elapsed;
                                if (targetElapsed > actualElapsed)
                                {
                                    await Task.Delay(targetElapsed - actualElapsed, cancellationToken).ConfigureAwait(false);
                                }
                            }

                            // The cursor above advances only after the write
                            // completed, so an upstream read failure resumes from
                            // exactly the bytes the player actually received.
                            if (ahead != null)
                            {
                                try
                                {
                                    nextChunk = await ahead.ConfigureAwait(false);
                                    (buffer, lookaheadBuffer) = (lookaheadBuffer!, buffer);
                                }
                                finally
                                {
                                    aheadCancellation!.Dispose();
                                }
                            }
                            else
                            {
                                nextChunk = await ReadChunkAsync(buffer, cancellationToken).ConfigureAwait(false);
                            }
                        }
                    }
                    catch (PlaybackCache.RevokedException revoked)
                    {
                        if (firstByteWritten || response.HasStarted) response.HttpContext.Abort();
                        else
                        {
                            response.ContentLength = 0;
                            response.Headers.Remove("Content-Range");
                            response.StatusCode = revoked.Status;
                        }
                        return null;
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ++consecutiveFailures < MaxAttempts)
                    {
                        _logger.LogWarning(
                            "[Federation] Relayed stream from {UpstreamHost} stalled/dropped at byte {Offset} (consecutive failure {Attempt}/{Max}, {ErrorType}), retrying",
                            upstreamLabel,
                            rangeStart,
                            consecutiveFailures,
                            MaxAttempts,
                            ex.GetType().Name);
                        if (nextRange.Pending) continue;

                        // A disconnected paired link may reject all retries
                        // before the existing QUIC connector has time to recover.
                        // Wait once, and only for the selected paired original.
                        if (consecutiveFailures == 1 && receiverMedia.HasValue && observationServerId != null
                            && FederationHttp.IsPairUrl(url) && Pairing.PairingService.Current is { } pairs
                            && await pairs.WaitForReconnectAsync(observationServerId, url, cancellationToken).ConfigureAwait(false))
                            continue;

                        // Immediate retries can exhaust every attempt during a
                        // sub-second outage. Keep the original budget and only
                        // space fast failures once playback is underway.
                        if (recoverMedia && firstByteWritten && ex is IOException or HttpRequestException)
                            await Task.Delay(consecutiveFailures == 1 ? 125 : 625, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Aborting here (rather than just returning) matters whenever
                // headers were already sent: those already committed a
                // Content-Length covering the *entire* remaining file. Returning
                // normally would make ASP.NET think this response completed
                // successfully; Kestrel then discovers far fewer bytes were
                // actually written than promised and throws its own fatal
                // "Content-Length mismatch" InvalidOperationException while
                // flushing the response - which resets the TCP connection instead
                // of closing it cleanly. Video players constantly open and cancel
                // range requests as completely normal behavior (seeking,
                // prefetching, probing), so every single one of those was being
                // turned into what looked like a hard streaming error to the
                // player, forcing it into expensive recovery (re-fetching
                // PlaybackInfo, rebuilding the media source) instead of just
                // opening its next range request - this is what "3 minutes to
                // start, then stutters every ~20s" actually was. When nothing was
                // sent yet, aborting is still safe: the client is already gone
                // either way.
                // This also catches the case where the retry loop above gave up
                // after MaxAttempts consecutive idle-timeout stalls (its own
                // `when` guard stops matching once the attempt count is
                // exhausted, so that OperationCanceledException falls through to
                // here) - cancellationToken is the caller's own token, not the
                // per-read idle timeout's, so checking it tells the two apart
                // rather than blaming the client for what was actually the
                // remote server repeatedly stalling.
                if (cancellationToken.IsCancellationRequested)
                {
                    _logger.LogInformation("[Federation] Relayed stream cancelled by client");
                }
                else
                {
                    _logger.LogWarning("[Federation] Relayed stream from {UpstreamHost} gave up after {Max} consecutive stalls at byte {Offset}", upstreamLabel, MaxAttempts, rangeStart);
                    if (!headersSent && !response.HasStarted)
                    {
                        response.StatusCode = StatusCodes.Status504GatewayTimeout;
                        return null;
                    }
                }

                response.HttpContext.Abort();
                return null;
            }
            catch (Exception ex)
            {
                // HttpClient/stream exception messages can include their request
                // URI. This URI carries the playback credential, so keep only the
                // exception type and already-redacted host in persistent logs.
                _logger.LogError(
                    "[Federation] Error relaying stream from {UpstreamHost} ({ErrorType})",
                    upstreamLabel,
                    ex.GetType().Name);
                if (!firstByteWritten && !response.HasStarted)
                {
                    response.StatusCode = StatusCodes.Status500InternalServerError;
                }
                else
                {
                    // Same reasoning as the OperationCanceledException case above:
                    // retries exhausted after headers were already sent, so the
                    // promised Content-Length can never be fulfilled.
                    response.HttpContext.Abort();
                }

                return null;
            }
            finally
            {
                if (buffer != null)
                {
                    ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                }
                if (lookaheadBuffer != null)
                {
                    ArrayPool<byte>.Shared.Return(lookaheadBuffer, clearArray: true);
                }
            }
        }

        /// <summary>
        /// Returns the only part of an upstream stream URL that is safe to place
        /// in logs. Stream URLs carry short-lived federation or Plex credentials
        /// in their query string, and may also contain user-info or fragments.
        /// </summary>
        internal static string GetSafeUpstreamHost(string url)
        {
            if (FlexPrivacy.IsPrivateHost(url, Plugin.Instance?.Configuration?.RemoteServers)) return "Flex server";
            return Uri.TryCreate(url, UriKind.Absolute, out var uri)
                && !string.IsNullOrWhiteSpace(uri.Host)
                    ? uri.Host
                    : "remote server";
        }

        /// <summary>
        /// Parses a "bytes=start-end" Range header value. Missing/unparseable input
        /// is treated as "from the beginning, no upper bound".
        /// </summary>
        private static (long Start, long? End) ParseRange(string? range)
        {
            if (string.IsNullOrEmpty(range) || !range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            {
                return (0, null);
            }

            var spec = range.Substring("bytes=".Length);
            var parts = spec.Split('-');
            var start = parts.Length > 0 && long.TryParse(parts[0], out var s) ? s : 0;
            long? end = parts.Length > 1 && long.TryParse(parts[1], out var e) ? e : (long?)null;
            return (start, end);
        }
    }
}
