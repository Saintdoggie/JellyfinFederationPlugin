using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Client for communicating with remote Jellyfin servers. Uses a shared HttpClient
    /// supplied by <see cref="IRemoteServerClientFactory"/> so sockets are reused.
    /// </summary>
    public partial class RemoteServerClient : IDisposable
    {
        // A new RemoteServerClient is constructed per call (see
        // RemoteServerClientFactory), so this cache is static/shared rather than an
        // instance field - otherwise it would never survive between calls. Every
        // play of a federated item calls GetPlaybackInfoAsync, which is a live HTTP
        // round trip to the remote (plus the remote's own internal loopback hop to
        // its native PlaybackInfo endpoint - see Peer/PlaybackInfo on the receiving
        // side). A short TTL meant nearly every press of "play" paid that full WAN
        // round trip again, even though the container/codec/stream metadata it
        // returns only changes when the remote rescans its library. Fifteen
        // minutes removes that round trip from the common case (browse-then-play,
        // resume, player re-requesting PlaybackInfo seconds apart, seeking back
        // into the same session) while staying short enough that a remote-side
        // library rescan or sharing-scope change is picked up within minutes.
        private static readonly PlaybackMetadataCache PlaybackInfoCache = new();
        private static readonly TimeSpan PlaybackInfoCacheTtl = TimeSpan.FromMinutes(15);

        // Same rationale as PlaybackInfoCache above (a client is constructed per
        // call, so this has to be static to survive between them). Keeps one sync
        // cycle from probing the same server once per mapping/source.
        private static readonly ConcurrentDictionary<string, (DateTime Expires, FederationPeerStatus Status, string Pairing)> PeerStatusCache = new();
        private static readonly TimeSpan PeerStatusCacheTtl = TimeSpan.FromSeconds(30);

        // Per-user streaming session tokens (see FederationUserSessionTokenService
        // on the remote), keyed by "{serverId}:{localUserId}" so this client (which
        // is constructed fresh per call - see IRemoteServerClientFactory) reuses an
        // already-registered session instead of re-registering on every single
        // play. Cached for less than the remote's own 6-hour token lifetime so a
        // cached-but-about-to-expire entry is never handed out only to fail moments
        // later.
        private static readonly ConcurrentDictionary<string, (DateTime Expires, string Token, string Pairing)> UserSessionTokenCache = new();
        private static readonly TimeSpan UserSessionTokenCacheTtl = TimeSpan.FromHours(5);

        // A 404 from RegisterUserSession means the remote runs an older plugin
        // version that simply doesn't have that endpoint. Remember it briefly so
        // every subsequent play doesn't burn a full WAN round trip on the doomed
        // call before falling back to the item-scoped token - without this, a
        // version-skewed friend cost one wasted round trip per play, serially in
        // front of the fallback token mint. Short TTL so a remote that upgrades
        // picks the faster path again within the hour.
        private static readonly ConcurrentDictionary<string, (DateTime Until, string Pairing)> SessionEndpointUnsupportedCache = new();
        private static readonly TimeSpan SessionEndpointUnsupportedTtl = TimeSpan.FromHours(1);

        // Item-scoped playback tokens (see FederationPlaybackTokenService on the
        // remote): minted once per (server, item, acting user) and honored by the
        // remote for ~24 hours, but previously re-minted via a full WAN round trip
        // on EVERY relay request. That cost once per play at worst in Direct-mode
        // PlaybackInfo, but the local proxy gateway (the stamped static item.Path
        // and therefore this server's own transcoder input URL) carries no
        // requestingUserId - so the ffmpeg-driven seek/probe storm against a
        // federated mp4 re-opened the input ~3x/second, paying a token-mint POST
        // plus a range GET (two WAN round trips) per re-open. On a ~300ms-RTT
        // remote that starved ffmpeg's input until it died with exit code 183 -
        // "playback keeps failing". The token never leaves this server in that
        // path, so caching it is as safe as the session-token cache above. Keyed
        // including the acting user id because the remote applies its
        // per-remote-user access rules at MINT time: a token minted under user
        // A's rule check must not silently authorize user B.
        private static readonly ConcurrentDictionary<string, (DateTime Expires, string Token, bool LinkedOriginal, string? Revision, string Pairing)> ItemPlaybackTokenCache = new();

        // Sweep lazily so an idle Jellyfin host needs no timer. Remove the
        // observed value only: a fresh grant can replace an expired one while
        // another request walks the cache.
        private static long _nextGrantSweep;
        private static void SweepExpiredGrants()
        {
            var now = DateTime.UtcNow;
            var next = Volatile.Read(ref _nextGrantSweep);
            if (next > now.Ticks || Interlocked.CompareExchange(ref _nextGrantSweep,
                now.AddMinutes(5).Ticks, next) != next) return;
            foreach (var pair in ItemPlaybackTokenCache)
                if (pair.Value.Expires <= now) ItemPlaybackTokenCache.TryRemove(pair);
            foreach (var pair in UserSessionTokenCache)
                if (pair.Value.Expires <= now) UserSessionTokenCache.TryRemove(pair);
            foreach (var pair in SessionEndpointUnsupportedCache)
                if (pair.Value.Until <= now) SessionEndpointUnsupportedCache.TryRemove(pair);
        }

        // An original relayed from a sibling is not evidence about the host's
        // own encoders. Keep that restriction with this viewer's exact grant.
        internal static bool IsLinkedOriginal(FederatedSource source, Guid? viewer)
            => IsLinkedOriginal(source.ServerId, source.RemoteItemId.ToString("N"), viewer?.ToString("N"));

        internal static bool IsLinkedOriginal(string serverId, string item, string? viewer)
            => ItemPlaybackTokenCache.TryGetValue($"{serverId}:{item}:{viewer}", out var grant)
                && grant.LinkedOriginal && grant.Expires > DateTime.UtcNow;

        // How much earlier than the remote's stated expiry a cached item token is
        // dropped, so a token about to expire is never handed out only to fail
        // moments later. Tokens without a usable expiry get a conservative
        // default window.
        private static readonly TimeSpan ItemTokenExpirySkew = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan ItemTokenDefaultTtl = TimeSpan.FromMinutes(30);

        private readonly BoundedHttpClient _httpClient;
        private readonly ILogger _logger;
        private readonly RemoteServerBinding _binding;
        private readonly RemoteServer _server;
        private bool _ownsHttpClient;

        /// <summary>
        /// Initializes a new instance of the <see cref="RemoteServerClient"/> class with its own HttpClient.
        /// Prefer using <see cref="IRemoteServerClientFactory"/> to share HttpClients across requests.
        /// </summary>
        /// <param name="server">The remote server configuration.</param>
        /// <param name="logger">Logger instance.</param>
        public RemoteServerClient(RemoteServer server, ILogger logger)
            : this(server, logger, new RemoteServerBinding(server), null)
        {
            _ownsHttpClient = true;
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="RemoteServerClient"/> class using a shared HttpClient.
        /// </summary>
        /// <param name="server">The remote server configuration.</param>
        /// <param name="logger">Logger instance.</param>
        /// <param name="httpClient">A shared HttpClient configured with the remote server's base address and auth header.</param>
        public RemoteServerClient(RemoteServer server, ILogger logger, HttpClient httpClient)
            : this(server, logger, new RemoteServerBinding(server), httpClient ?? throw new ArgumentNullException(nameof(httpClient)))
        {
        }

        internal RemoteServerClient(RemoteServer server, ILogger logger, RemoteServerBinding binding, HttpClient? httpClient)
        {
            _server = server;
            _binding = binding;
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _httpClient = new BoundedHttpClient(httpClient ?? CreateDefaultHttpClient(binding));
        }

        /// <summary>
        /// Uncached, viewer-bound check for a direct native item. For request
        /// approvals, cache reads and replica checkpoints, not a media grant.
        /// Never send a probe to a borrowed, Flex or replaced destination.
        /// </summary>
        internal async Task<bool> RecheckNativeAccessAsync(Guid viewer, Guid itemId, FriendAccessPurpose purpose,
            Guid? mediaSourceId, CancellationToken cancellationToken)
        {
            if (viewer == Guid.Empty || itemId == Guid.Empty || mediaSourceId == Guid.Empty || !Enum.IsDefined(purpose)
                || IsThroughLink || _server.Kind != ServerKind.Jellyfin || string.IsNullOrWhiteSpace(_server.ApiKey)
                || string.IsNullOrWhiteSpace(_server.IssuedApiKey) || !CurrentPairing) return false;
            var current = Plugin.Instance?.Configuration.RemoteServers.FirstOrDefault(s => s.Id == _binding.ServerId);
            if (current is not { IsThroughLink: false, Kind: ServerKind.Jellyfin } || !FriendPrivacyPolicy.Active(current)
                || !_binding.Matches(current)) return false;
            var lease = new FriendPrivacyLease(current);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/Plugins/Federation/Peer/NativeAccess")
                {
                    Content = new StringContent(JsonSerializer.Serialize(new NativeAccessCheck(itemId, mediaSourceId, purpose.ToString()), PartyJson),
                        System.Text.Encoding.UTF8, "application/json")
                };
                request.Headers.TryAddWithoutValidation(RemoteUserIdHeader, viewer.ToString("N"));
                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                return response.StatusCode == System.Net.HttpStatusCode.NoContent && !timeout.IsCancellationRequested && lease.Current() && CurrentPairing;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception) { return false; }
        }

        // Editing a row in place cannot turn a borrowed header into a direct one.
        private bool IsThroughLink => _binding.Borrowed || _server.IsThroughLink;

        private bool MaySendName(string? localUserId)
            => CurrentPairing && FriendPrivacyPolicy.MaySendName(_server, localUserId);

        /// <summary>Gets the server configuration.</summary>
        public RemoteServer ServerConfig => _server;

        private long _catalogBytesReceived;
        // Per-client and monotonic. Concurrent successful replies must not
        // erase a reverse proxy's signal to switch back to short request lines.
        private volatile bool _smallBatches;
        internal bool SmallBatches => _smallBatches;

        /// <summary>
        /// Why the last catalog request to this friend failed, in words, or null.
        /// A 401 means the friend no longer accepts this server's key; anything
        /// else carries the friend's own error message when it sent one.
        /// </summary>
        public string? LastCatalogFailure { get; private set; }

        private async Task<bool> RecordCatalogFailureAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        {
            if (response.IsSuccessStatusCode)
            {
                LastCatalogFailure = null;
                return false;
            }

            string? detail = null;
            try
            {
                var body = await HttpContentReader.ReadTextAsync(response.Content, HttpContentReader.CatalogJsonLimit, cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                {
                    detail = error.GetString();
                }
            }
            catch (Exception)
            {
                // Not every failure has a JSON body.
            }

            var code = (int)response.StatusCode;
            LastCatalogFailure = response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden
                ? $"{_server.Name} no longer accepts this server's key. Use Reconnect on the Friends tab; their admin has to accept."
                : $"{_server.Name} answered HTTP {code}" + (string.IsNullOrWhiteSpace(detail) ? "." : $": {detail}");
            _logger.LogWarning("[Federation] Catalog request to {ServerName} failed: {Failure}", _server.Name, LastCatalogFailure);
            return true;
        }

        /// <summary>Bytes received for catalog pages and title lists, as sent over the wire.</summary>
        public long CatalogBytesReceived => Interlocked.Read(ref _catalogBytesReceived);

        private void CountCatalogBytes(HttpResponseMessage response, string body)
            => Interlocked.Add(ref _catalogBytesReceived, response.Content.Headers.ContentLength ?? System.Text.Encoding.UTF8.GetByteCount(body));

        /// <summary>
        /// Gets items from the remote server, including ProviderIds and People.
        /// Returns null when the request fails (callers must treat null as
        /// "sync failed" and preserve any existing cached data).
        /// Set <paramref name="slim"/> for the Browse tab's ad-hoc grid: the
        /// peer then returns only the card fields (id/name/type/year/created/
        /// series/season/episode/provider ids/image tags), which is an order of
        /// magnitude less JSON over a WAN link than the full sync payload.
        /// </summary>
        public async Task<List<BaseItemDto>?> GetItemsAsync(
            string? userId = null,
            string? mediaType = null,
            string? parentId = null,
            int? startIndex = null,
            int? limit = null,
            string? sortBy = null,
            string? sortOrder = null,
            CancellationToken cancellationToken = default,
            string? localActingUserId = null,
            string? localActingUserName = null,
            bool slim = false,
            int? cursor = null,
            IReadOnlyCollection<Guid>? ids = null)
        {
            try
            {
                // userId is unused under the scoped-federation-token model: this
                // server-to-server call no longer impersonates any of the
                // remote's own users (see Peer/Items on the receiving side) -
                // kept as a parameter only so existing call sites don't need
                // updating, not because anything here still reads it.
                var queryParams = new List<string>();

                if (cursor.HasValue)
                {
                    queryParams.Add($"cursor={cursor.Value}");
                }

                if (ids != null && ids.Count > 0)
                {
                    queryParams.Add("ids=" + string.Join(",", ids.Select(id => id.ToString("N"))));
                }

                if (!string.IsNullOrEmpty(mediaType))
                {
                    queryParams.Add($"mediaType={Uri.EscapeDataString(mediaType)}");
                }

                if (!string.IsNullOrEmpty(parentId))
                {
                    queryParams.Add($"parentId={Uri.EscapeDataString(parentId)}");
                }

                if (startIndex.HasValue)
                {
                    queryParams.Add($"startIndex={startIndex.Value}");
                }

                if (limit.HasValue)
                {
                    queryParams.Add($"limit={limit.Value}");
                }

                if (!string.IsNullOrEmpty(sortBy))
                {
                    queryParams.Add($"sortBy={Uri.EscapeDataString(sortBy)}");
                }

                if (!string.IsNullOrEmpty(sortOrder))
                {
                    queryParams.Add($"sortOrder={Uri.EscapeDataString(sortOrder)}");
                }

                var includeChapters = !slim && _server.Kind == ServerKind.Jellyfin && !IsThroughLink;
                if (slim)
                {
                    queryParams.Add("slim=true");
                }
                else
                {
                    // Jellyfin 12 exposes the file container on MediaSources,
                    // not necessarily on the catalog item's top-level DTO.
                    queryParams.Add("includeMediaSources=true");
                    // Only the fields ParseItem reads (see PeerCatalogWire).
                    queryParams.Add("compact=true");
                    if (includeChapters) queryParams.Add("includeChapters=true");
                }

                var url = "/Plugins/Federation/Peer/Items" + (queryParams.Count > 0 ? $"?{string.Join("&", queryParams)}" : string.Empty);

                _logger.LogDebug("[Federation] Requesting items from {ServerName}: {Url}", _server.Name, url);

                using var response = await SendGetAsync(url, localActingUserId, localActingUserName, cancellationToken, acceptGzip: true).ConfigureAwait(false);
                if (ids is { Count: > 100 } && (int)response.StatusCode is 400 or 413 or 414 or 431)
                    _smallBatches = true;
                if (await RecordCatalogFailureAsync(response, cancellationToken).ConfigureAwait(false))
                {
                    return null;
                }


                var content = await PeerCatalogWire.ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
                CountCatalogBytes(response, content);
                using var doc = JsonDocument.Parse(content);
                var root = doc.RootElement;

                int? totalRecordCount = null;
                if (root.TryGetProperty("TotalRecordCount", out var totalProp) && totalProp.TryGetInt32(out var totalCount))
                {
                    totalRecordCount = totalCount;
                    _logger.LogDebug("[Federation] TotalRecordCount from API: {Count}", totalCount);
                }

                bool? hasMore = null;
                if (root.TryGetProperty("HasMore", out var hasMoreProp)
                    && (hasMoreProp.ValueKind == System.Text.Json.JsonValueKind.True || hasMoreProp.ValueKind == System.Text.Json.JsonValueKind.False))
                {
                    hasMore = hasMoreProp.GetBoolean();
                }

                if (!root.TryGetProperty("Items", out var itemsElement))
                {
                    _logger.LogWarning("[Federation] No Items property in response from {ServerName}", _server.Name);
                    return null;
                }

                var items = new List<BaseItemDto>();
                foreach (var itemElement in itemsElement.EnumerateArray())
                {
                    try
                    {
                        var item = ParseItem(itemElement);
                        if (includeChapters && !IsThroughLink) ReadChapters(itemElement, item);
                        if (item.Id == Guid.Empty)
                        {
                            throw new FormatException("Remote catalog item has no usable Id.");
                        }

                        items.Add(item);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[Federation] Error parsing item from {ServerName}", _server.Name);
                        // A legacy sync prunes from the rows on this page. Never
                        // turn an unreadable row into a missing title at EOF.
                        if (!slim) return null;
                    }
                }

                int? nextCursor = null;
                if (root.TryGetProperty("NextCursor", out var cursorProp) && cursorProp.TryGetInt32(out var cursorValue))
                {
                    nextCursor = cursorValue;
                }

                _logger.LogDebug("[Federation] Retrieved {Count} items from remote server {ServerName}", items.Count, _server.Name);
                return new PeerCatalogPage.RemoteItemPage(items, totalRecordCount, hasMore, nextCursor);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting items from remote server {ServerName}", _server.Name);
                return null;
            }
        }

        /// <summary>
        /// Tells this friend that this server's catalog changed (see
        /// FederationChangeNotifier). False when the friend did not take it,
        /// including a friend whose version has no such endpoint.
        /// </summary>
        public async Task<bool> NotifyCatalogChangedAsync(CancellationToken cancellationToken = default, bool sharingChanged = false)
        {
            if (IsThroughLink)
            {
                // The friend never shares anything with us through a link; nothing to tell it.
                return false;
            }

            try
            {
                // sharing=true: what we share with them changed, so they must sync
                // now (no notice spacing) to drop titles they may no longer see.
                // Older versions ignore the parameter and treat it as a catalog change.
                var path = sharingChanged ? "/Plugins/Federation/Peer/CatalogChanged?sharing=true" : "/Plugins/Federation/Peer/CatalogChanged";
                using var response = await _httpClient.PostAsync(path, new StringContent(string.Empty), cancellationToken).ConfigureAwait(false);
                return response.IsSuccessStatusCode;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Could not send a change notice to {ServerName}", _server.Name);
                return false;
            }
        }

        /// <summary>
        /// The conversion log of a play this friend converts for one of our
        /// viewers (<c>Peer/PlayLog</c>), or null when there is none yet, the
        /// friend doesn't share it, or runs a version without it.
        /// </summary>
        public async Task<string?> GetPlayLogAsync(string playSessionId, CancellationToken cancellationToken = default)
        {
            try
            {
                using var response = await _httpClient.GetAsync("/Plugins/Federation/Peer/PlayLog?playSessionId=" + Uri.EscapeDataString(playSessionId), cancellationToken).ConfigureAwait(false);
                if (response.StatusCode != System.Net.HttpStatusCode.OK)
                {
                    return null;
                }

                return await HttpContentReader.ReadTextAsync(response.Content, FriendConversionLogs.MaxBytes, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Could not get a conversion log from {ServerName}", _server.Name);
                return null;
            }
        }

        /// <summary>
        /// Relays a viewer's pause ping ("ping") or stop ("stop") for a session the
        /// friend is converting (remote-transcode handoff; see <c>Peer/PlayControl</c>).
        /// Best effort: false on any failure.
        /// </summary>
        public async Task<bool> SendPlayControlAsync(string playSessionId, string action, bool? isPaused, CancellationToken cancellationToken = default)
        {
            try
            {
                using var content = new StringContent(
                    JsonSerializer.Serialize(new { PlaySessionId = playSessionId, Action = action, IsPaused = isPaused }),
                    System.Text.Encoding.UTF8,
                    "application/json");
                using var response = await _httpClient.PostAsync("/Plugins/Federation/Peer/PlayControl", content, cancellationToken).ConfigureAwait(false);
                return response.IsSuccessStatusCode;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Could not send a playback {Action} to {ServerName}", action, _server.Name);
                return false;
            }
        }

        /// <summary>
        /// The friend's current per-user rules for this server's own users (see
        /// <c>Peer/UserRules</c>). Pulled on every sync so a rule push that was
        /// lost (friend offline, restart, older version at the time) can never
        /// leave this server enforcing a stale copy. Returns
        /// <see cref="PeerUserRulesResult.Unsupported"/> for a friend running a
        /// version without the endpoint and null when the request failed; neither
        /// may clear the rules already stored.
        /// </summary>
        public Task<PeerUserRulesResult?> GetUserRulesAsync(CancellationToken cancellationToken = default)
            => GetUserRulesAsync(cancellationToken, TimeSpan.FromSeconds(15));

        internal async Task<PeerUserRulesResult?> GetUserRulesAsync(CancellationToken cancellationToken, TimeSpan budget)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            stop.CancelAfter(budget);
            try
            {
                using var response = await _httpClient.GetAsync("/Plugins/Federation/Peer/UserRules", stop.Token).ConfigureAwait(false);
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    return PeerUserRulesResult.Unsupported;
                }

                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                var content = await HttpContentReader.ReadTextAsync(response.Content, HttpContentReader.CatalogJsonLimit, stop.Token).ConfigureAwait(false);
                var body = JsonSerializer.Deserialize<PeerUserRulesBody>(content, JsonOpts);
                stop.Token.ThrowIfCancellationRequested();
                return body?.Rules == null ? null : new PeerUserRulesResult(true, body.Rules, body.AllowDownloads, body.ShareFavorites);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Could not read {ServerName}'s per-user rules", _server.Name);
                return null;
            }
        }

        /// <summary>
        /// Sends one watch-party message to the friend (<c>Peer/Party/...</c>). Returns
        /// the HTTP status, or 0 when the friend couldn't be reached. Never throws
        /// except on cancellation.
        /// </summary>
        public Task<int> PostPartyAsync(string relativePath, object body, CancellationToken cancellationToken = default)
            => PostPeerAsync("Party/" + relativePath.TrimStart('/'), body, cancellationToken);

        /// <summary>
        /// Reads a small JSON document from the friend's <c>Peer/{relativePath}</c>.
        /// Returns the HTTP status (0 when unreachable) and the body on 200.
        /// </summary>
        public async Task<(int Status, T? Body)> GetPeerJsonAsync<T>(string relativePath, CancellationToken cancellationToken = default)
            where T : class
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "/Plugins/Federation/Peer/" + relativePath.TrimStart('/'));
                using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                var status = (int)response.StatusCode;
                if (status != 200)
                {
                    return (status, null);
                }

                var json = await HttpContentReader.ReadTextAsync(response.Content, HttpContentReader.ControlJsonLimit, cancellationToken).ConfigureAwait(false);
                var body = JsonSerializer.Deserialize<T>(json, PartyJson);
                return (status, body);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Could not read Peer/{Path} from {ServerName}", relativePath, _server.Name);
                return (0, null);
            }
        }

        /// <summary>The header carrying a link key (<see cref="RemoteServer.LinkKey"/>) on link-only calls.</summary>
        internal const string OwnerKeyHeader = "X-Federation-Owner-Key";

        /// <summary>
        /// The only peer messages sent to a friend used through a linked server
        /// (<see cref="RemoteServer.IsThroughLink"/>): stopping or keeping alive a
        /// conversion this server started. Anything else posted to the friend -
        /// viewers, watch parties, direct links - would act for the linked server
        /// in ways its admin never chose, so it is not sent.
        /// </summary>
        internal static bool AllowedThroughLink(string relativePath)
            => relativePath.TrimStart('/').StartsWith("PlayControl", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Sends one piece of a sound track to this linked server's
        /// <c>Peer/Linked/Sound/{relativePath}</c> and returns the converted sound
        /// it has ready (<see cref="SoundHelpService"/>). Status 0 when it couldn't
        /// be reached.
        /// </summary>
        internal async Task<(int Status, byte[]? Body)> SendLinkSoundAsync(string relativePath, byte[] body, string? ownerKey, CancellationToken cancellationToken = default)
        {
            if (IsThroughLink)
            {
                return (0, null);
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/Plugins/Federation/Peer/Linked/Sound/" + relativePath.TrimStart('/'));
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                if (!string.IsNullOrEmpty(ownerKey))
                {
                    request.Headers.TryAddWithoutValidation(OwnerKeyHeader, ownerKey);
                }

                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return ((int)response.StatusCode, null);
                }

                var bytes = await HttpContentReader.ReadBytesAsync(response.Content, SoundHelpEncoder.MaxReplyBytes, cancellationToken).ConfigureAwait(false);
                return ((int)response.StatusCode, bytes);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Could not reach {ServerName} for sound conversion", _server.Name);
                return (0, null);
            }
        }

        /// <summary>
        /// Sends a link call (<see cref="LinkedServerService"/>) to this friend's
        /// <c>Peer/Linked/{relativePath}</c>, with the link key when one is given.
        /// Status 0 when the friend couldn't be reached; the body is null unless
        /// the friend answered 2xx with readable JSON.
        /// </summary>
        internal async Task<(int Status, T? Body)> SendLinkAsync<T>(HttpMethod method, string relativePath, object? body, string? ownerKey, CancellationToken cancellationToken = default)
            where T : class
        {
            if (IsThroughLink)
            {
                return (0, null);
            }

            try
            {
                using var request = new HttpRequestMessage(method, "/Plugins/Federation/Peer/Linked/" + relativePath.TrimStart('/'));
                if (body != null)
                {
                    request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), System.Text.Encoding.UTF8, "application/json");
                }

                if (!string.IsNullOrEmpty(ownerKey))
                {
                    request.Headers.TryAddWithoutValidation(OwnerKeyHeader, ownerKey);
                }

                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                var text = await HttpContentReader.ReadTextAsync(response.Content, HttpContentReader.CatalogJsonLimit, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode && (int)response.StatusCode != 409)
                {
                    return ((int)response.StatusCode, null);
                }

                try
                {
                    return ((int)response.StatusCode, string.IsNullOrWhiteSpace(text) ? null : JsonSerializer.Deserialize<T>(text, JsonOpts));
                }
                catch (JsonException)
                {
                    return ((int)response.StatusCode, null);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Could not reach {ServerName} at Peer/Linked/{Path}", _server.Name, relativePath);
                return (0, null);
            }
        }

        /// <summary>
        /// Posts a small JSON message to the friend's <c>Peer/{relativePath}</c>.
        /// Returns the HTTP status, or 0 when the friend couldn't be reached.
        /// </summary>
        public async Task<int> PostPeerAsync(string relativePath, object body, CancellationToken cancellationToken = default)
        {
            try
            {
                if (IsThroughLink && !AllowedThroughLink(relativePath))
                {
                    return 0;
                }

                using var request = new HttpRequestMessage(HttpMethod.Post, "/Plugins/Federation/Peer/" + relativePath.TrimStart('/'))
                {
                    Content = new StringContent(JsonSerializer.Serialize(body, PartyJson), System.Text.Encoding.UTF8, "application/json")
                };
                using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                return (int)response.StatusCode;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Could not reach {ServerName} at Peer/{Path}", _server.Name, relativePath);
                return 0;
            }
        }

        /// <summary>
        /// Posts JSON to the friend's <c>Peer/{relativePath}</c> and reads a JSON
        /// answer. Status 0 when the friend couldn't be reached; the body is null
        /// unless the friend answered 2xx with readable JSON.
        /// </summary>
        public async Task<(int Status, T? Body)> PostPeerForJsonAsync<T>(string relativePath, object body, CancellationToken cancellationToken = default)
            where T : class
        {
            if (IsThroughLink && !AllowedThroughLink(relativePath))
            {
                return (0, null);
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/Plugins/Federation/Peer/" + relativePath.TrimStart('/'))
                {
                    Content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), System.Text.Encoding.UTF8, "application/json")
                };
                using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return ((int)response.StatusCode, null);
                }

                var text = await HttpContentReader.ReadTextAsync(response.Content, HttpContentReader.CatalogJsonLimit, cancellationToken).ConfigureAwait(false);
                try
                {
                    return ((int)response.StatusCode, JsonSerializer.Deserialize<T>(text, JsonOpts));
                }
                catch (JsonException)
                {
                    return ((int)response.StatusCode, null);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Could not reach {ServerName} at Peer/{Path}", _server.Name, relativePath);
                return (0, null);
            }
        }

        /// <summary>
        /// The titles the friend's users favorited that this server's viewer
        /// <paramref name="localUserId"/> may see (see <c>Peer/Favorites</c>). Null
        /// when the request failed; <c>Shared = false</c> with null items for a
        /// friend running a version without the endpoint.
        /// </summary>
        public async Task<PeerFavoritesBody?> GetFavoritesAsync(string localUserId, string? localUserName, CancellationToken cancellationToken = default)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "/Plugins/Federation/Peer/Favorites");
                request.Headers.TryAddWithoutValidation(RemoteUserIdHeader, localUserId);
                if (!string.IsNullOrEmpty(localUserName) && MaySendName(localUserId))
                {
                    request.Headers.TryAddWithoutValidation(RemoteUserNameHeader, localUserName);
                }

                using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    return new PeerFavoritesBody { Shared = false, Items = null };
                }

                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                var content = await HttpContentReader.ReadTextAsync(response.Content, HttpContentReader.CatalogJsonLimit, cancellationToken).ConfigureAwait(false);
                var body = JsonSerializer.Deserialize<PeerFavoritesBody>(content, JsonOpts);
                if (body == null)
                {
                    return null;
                }

                body.Items ??= new List<PeerFavorite>();
                return body;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Could not read {ServerName}'s favorites", _server.Name);
                return null;
            }
        }

        /// <summary>
        /// The friend's most played titles of the last 30 days that this server's
        /// viewer <paramref name="localUserId"/> may see (see <c>Peer/Popular</c>).
        /// Null when the request failed; <c>Shared = false</c> with null items for a
        /// friend running a version without the endpoint.
        /// </summary>
        public async Task<PeerPopularBody?> GetPopularAsync(string localUserId, string? localUserName, CancellationToken cancellationToken = default)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "/Plugins/Federation/Peer/Popular");
                request.Headers.TryAddWithoutValidation(RemoteUserIdHeader, localUserId);
                if (!string.IsNullOrEmpty(localUserName) && MaySendName(localUserId))
                {
                    request.Headers.TryAddWithoutValidation(RemoteUserNameHeader, localUserName);
                }

                using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    return new PeerPopularBody { Shared = false, Items = null };
                }

                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                var content = await HttpContentReader.ReadTextAsync(response.Content, HttpContentReader.CatalogJsonLimit, cancellationToken).ConfigureAwait(false);
                var body = JsonSerializer.Deserialize<PeerPopularBody>(content, JsonOpts);
                if (body == null)
                {
                    return null;
                }

                body.Items ??= new List<PeerPopular>();
                return body;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Could not read {ServerName}'s popular titles", _server.Name);
                return null;
            }
        }

        /// <summary>
        /// One page of a friend's catalog index: [id, hash] per title it shares
        /// with us (see PeerCatalogWire.ItemHash). Null when the request failed;
        /// <see cref="PeerCatalogIndexPage.Supported"/> is false for a friend
        /// running a version without the index, which answers with full items.
        /// </summary>
        public Task<PeerCatalogIndexPage?> GetCatalogIndexPageAsync(
            string? mediaType,
            string? parentId,
            int? cursor,
            int limit,
            CancellationToken cancellationToken = default)
            => GetCatalogIndexPageAsync(mediaType, parentId, cursor, limit, cancellationToken, null);

        internal async Task<PeerCatalogIndexPage?> GetCatalogIndexPageAsync(
            string? mediaType, string? parentId, int? cursor, int limit, CancellationToken cancellationToken,
            IReadOnlyList<(Guid Id, string Hash)>? known)
        {
            try
            {
                var queryParams = new List<string> { "index=true", "includeMediaSources=true", $"limit={limit}" };
                // Ask for the same hash as the full import. Index replies
                // remain [id, hash] pairs, even when the timeline changed.
                if (_server.Kind == ServerKind.Jellyfin && !IsThroughLink) queryParams.Add("includeChapters=true");
                if (cursor.HasValue)
                {
                    queryParams.Add($"cursor={cursor.Value}");
                }

                if (!string.IsNullOrEmpty(mediaType))
                {
                    queryParams.Add($"mediaType={Uri.EscapeDataString(mediaType)}");
                }

                if (!string.IsNullOrEmpty(parentId))
                {
                    queryParams.Add($"parentId={Uri.EscapeDataString(parentId)}");
                }

                var tag = known is { Count: > 0 } ? PeerCatalogWire.IndexTag(known) : null;
                var blocks = PeerCatalogWire.SupportsBlocks(limit) ? PeerCatalogWire.BlockProtocol : null;
                using var response = await SendGetAsync("/Plugins/Federation/Peer/Items?" + string.Join("&", queryParams), null, null, cancellationToken, acceptGzip: true, indexTag: tag, indexBlocks: blocks).ConfigureAwait(false);
                if (await RecordCatalogFailureAsync(response, cancellationToken).ConfigureAwait(false))
                {
                    return null;
                }

                var content = await PeerCatalogWire.ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
                CountCatalogBytes(response, content);
                using var doc = JsonDocument.Parse(content);
                var root = doc.RootElement;
                if (root.TryGetProperty("ChangedBlocks", out _) || root.TryGetProperty("BaseIndex", out _)
                    || root.TryGetProperty("UpdatedIndex", out _))
                    return known != null && tag != null && blocks != null
                        ? PeerCatalogWire.ApplyBlocks(root, known, tag, cursor ?? 0) : null;

                if (root.TryGetProperty("UnchangedIndex", out var unchanged))
                {
                    // Fail closed on mixed or incomplete replies. A mismatch must
                    // never be interpreted as an empty page or a successful prune.
                    if (known == null || tag == null || unchanged.GetString() != tag
                        || root.TryGetProperty("Items", out _)
                        || root.GetProperty("TotalRecordCount").GetInt32() != known.Count
                        || !root.GetProperty("NextCursor").TryGetInt32(out var next)
                        || (long)next - (cursor ?? 0) < known.Count)
                        return null;
                    return new PeerCatalogIndexPage(true, known, root.GetProperty("HasMore").GetBoolean(), next);
                }
                if (!root.TryGetProperty("Items", out var itemsElement) || itemsElement.ValueKind != JsonValueKind.Array)
                    return null;

                // Older friends ignore index=true and send full objects, or an
                // empty list without paging fields. Once index rows arrive,
                // inconsistent replies must fail the sync, not erase its index.
                var count = itemsElement.GetArrayLength();
                if (count > 0 && itemsElement[0].ValueKind == JsonValueKind.Object)
                    return !cursor.HasValue && itemsElement.EnumerateArray().All(row => row.ValueKind == JsonValueKind.Object)
                        ? PeerCatalogIndexPage.Unsupported : null;

                if (!root.TryGetProperty("HasMore", out var hasMoreProp) || hasMoreProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                    || !root.TryGetProperty("NextCursor", out var cursorProp) || !cursorProp.TryGetInt32(out var nextCursor))
                    return count == 0 && !cursor.HasValue ? PeerCatalogIndexPage.Unsupported : null;

                // The count echoes visible rows. The raw cursor may also skip
                // hidden rows, but cannot advance less than the visible count.
                var advance = (long)nextCursor - (cursor ?? 0);
                if (advance < count || (advance == 0 && hasMoreProp.GetBoolean())
                    || (root.TryGetProperty("TotalRecordCount", out var total) && (!total.TryGetInt32(out var advertised) || advertised != count)))
                {
                    _logger.LogWarning("[Federation] Inconsistent catalog index page from {ServerName}", _server.Name);
                    return null;
                }

                var entries = new List<(Guid Id, string Hash)>(count);
                foreach (var entry in itemsElement.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Array || entry.GetArrayLength() != 2
                        || !Guid.TryParse(entry[0].GetString(), out var id) || id == Guid.Empty
                        || entry[1].GetString() is not { Length: > 0 } hash)
                    {
                        _logger.LogWarning("[Federation] Malformed catalog index entry from {ServerName}", _server.Name);
                        return null;
                    }

                    entries.Add((id, hash));
                }

                return new PeerCatalogIndexPage(true, entries, hasMoreProp.GetBoolean(), nextCursor);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Federation] Error getting the catalog index from {ServerName}", _server.Name);
                return null;
            }
        }

        /// <summary>
        /// Gets a specific item by ID from the remote server.
        /// </summary>
        public async Task<BaseItemDto?> GetItemAsync(
            string itemId,
            string? userId = null,
            CancellationToken cancellationToken = default,
            string? localActingUserId = null,
            string? localActingUserName = null)
        {
            try
            {
                return await FetchItemAsync(itemId, localActingUserId, localActingUserName, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting item {ItemId} from remote server {ServerName}", itemId, _server.Name);
                return null;
            }
        }

        // Browse callers want null on failure. Transfers need the original status
        // or transport exception so they can pause without discarding a partial.
        private async Task<BaseItemDto> FetchItemAsync(string itemId, string? localActingUserId, string? localActingUserName, CancellationToken cancellationToken)
        {
            var url = $"/Plugins/Federation/Peer/Items/{itemId}";
            _logger.LogDebug("Getting item {ItemId} from {ServerName}", itemId, _server.Name);
            using var response = await SendGetAsync(url, localActingUserId, localActingUserName, cancellationToken).ConfigureAwait(false);
            ThrowIfDataLimit(response);
            response.EnsureSuccessStatusCode();
            var content = await HttpContentReader.ReadTextAsync(response.Content, HttpContentReader.CatalogJsonLimit, cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(content);
            return ParseItem(doc.RootElement);
        }

        private static void ThrowIfDataLimit(HttpResponseMessage response)
        {
            if ((int)response.StatusCode == 429 && response.Headers.TryGetValues(FriendDataLimits.RefusalHeader, out var reasons)
                && reasons.Contains(FriendDataLimits.DataLimitReason))
            {
                throw new DownloadRefusedException("The friend's server refused the download: " + FriendDataLimits.Describe(FriendDataLimits.DataLimitReason));
            }
        }

        /// <summary>
        /// Gets playback information for a specific item.
        /// </summary>
        public Task<PlaybackInfoResponse?> GetPlaybackInfoAsync(
            string itemId,
            string? userId = null,
            CancellationToken cancellationToken = default,
            string? localActingUserId = null,
            string? localActingUserName = null)
            => GetPlaybackWithCuesAsync(itemId, false, cancellationToken, localActingUserId, localActingUserName);

        internal async Task<PlaybackInfoResponse?> GetPlaybackWithCuesAsync(
            string itemId, bool mkvCues, CancellationToken cancellationToken, string? localActingUserId,
            string? localActingUserName = null, Func<bool>? authorizedLookup = null)
        {
            PlaybackMetadataCache.Slot? slot = null;
            bool entered = false;
            try
            {
                // userId is unused under the scoped-federation-token model - kept
                // as a parameter only for call-site compatibility. Peer/PlaybackInfo
                // on the receiving side resolves its own internal user id itself.
                // Metadata is authorized per viewer. Keep credentials/addresses in
                // the identity too so reconfiguration cannot reuse an old response.
                // Hash structured values; never put a raw credential in a cache key.
                var identity = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                    new[] { _binding.Fingerprint, localActingUserId ?? string.Empty, mkvCues ? "cues" : "" })));
                slot = PlaybackInfoCache.Acquire(_binding.ServerId, itemId, identity);
                await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                entered = true;
                if (slot.Retired) return null;
                // A standalone client can still probe the peer without a plugin
                // configuration, but it must not reuse a detached grant's metadata.
                var current = CurrentPairing;
                if (!current && Plugin.Instance != null) return null;
                if (current && slot.Response != null && slot.Expires > DateTime.UtcNow)
                {
                    _logger.LogDebug("[Federation] Using cached playback info for item {ItemId} from {ServerName}", itemId, _server.Name);
                    return slot.Retired ? null : slot.Response;
                }

                var url = $"/Plugins/Federation/Peer/PlaybackInfo/{itemId}" + (mkvCues ? "?mkvCues=1" : "");
                _logger.LogDebug("[Federation] Getting playback info for item {ItemId} from {ServerName}", itemId, _server.Name);

                var metadataTimer = Stopwatch.StartNew();
                bool StillGranted() => CurrentPairing && !slot.Retired && authorizedLookup?.Invoke() == true;
                using var response = await PlaybackMetadataRequest.ReadAsync(
                    token => SendGetAsync(url, localActingUserId, localActingUserName, token),
                    !mkvCues && authorizedLookup != null && !IsThroughLink && !_binding.Paired ? StillGranted : null,
                    cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                var content = await HttpContentReader.ReadTextAsync(response.Content, HttpContentReader.CatalogJsonLimit, cancellationToken).ConfigureAwait(false);
                var playbackInfo = JsonSerializer.Deserialize<PlaybackInfoResponse>(content, JsonOpts);
                if (playbackInfo != null)
                {
                    if (mkvCues && Guid.TryParse(itemId, out var remoteId) && playbackInfo.MediaSources is [var file] && file != null)
                        playbackInfo.Keyframes = FederatedKeyframes.Parse(playbackInfo.FederationCues, file, remoteId);
                    // Never retain arbitrary peer JSON in the metadata cache.
                    playbackInfo.FederationCues = default;
                }
                _logger.LogDebug("[Federation] Playback metadata lookup completed in {ElapsedMs} ms", metadataTimer.Elapsed.TotalMilliseconds);
                _logger.LogInformation(
                    "[Federation] Playback info for item {ItemId} on {ServerName}: {SourceCount} source(s)",
                    itemId,
                    _server.Name,
                    playbackInfo?.MediaSources?.Count ?? 0);

                if (cancellationToken.IsCancellationRequested || !CurrentPairing || slot.Retired) return null;
                if (playbackInfo != null && (playbackInfo.MediaSources?.Count ?? 0) > 0)
                {
                    slot.Expires = DateTime.UtcNow + PlaybackInfoCacheTtl;
                    slot.Response = playbackInfo;
                }

                if ((playbackInfo?.MediaSources?.Count ?? 0) == 0)
                {
                    // The remote accepted the request but had nothing to offer for
                    // this item - usually a sharing-scope problem (excluded, not in
                    // a shared library, blocked by a per-remote-user rule) rather
                    // than a network or plugin failure. ErrorCode, when present,
                    // says why.
                    _logger.LogWarning(
                        "[Federation] Server {ServerName} returned zero media sources for item {ItemId}; ErrorCode={ErrorCode}",
                        _server.Name,
                        itemId,
                        playbackInfo?.ErrorCode ?? "(none)");
                }

                return slot.Retired ? null : playbackInfo;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting playback info for item {ItemId} from remote server {ServerName}", itemId, _server.Name);
                return null;
            }
            finally
            {
                if (entered) slot!.Gate.Release();
                if (slot != null) PlaybackInfoCache.Release(slot);
            }
        }

        internal static void InvalidatePlaybackInfo(string serverId, IEnumerable<Guid> remoteItemIds)
            => PlaybackInfoCache.Invalidate(serverId, remoteItemIds);

        /// <summary>
        /// Gets system information from the remote server.
        /// </summary>
        public async Task<SystemInfo?> GetSystemInfoAsync(CancellationToken cancellationToken = default)
        {
            var (info, _) = await GetSystemInfoDetailedAsync(cancellationToken).ConfigureAwait(false);
            return info;
        }

        /// <summary>
        /// Same request as <see cref="GetSystemInfoAsync"/>, but also returns a
        /// human-readable reason on failure. Calls this plugin's own
        /// <c>Peer/SystemInfo</c> - not Jellyfin's native <c>/System/Info</c>,
        /// which required a real, sufficiently-privileged Jellyfin API key and
        /// therefore rejects the scoped federation token this now sends - so
        /// "connected fine, then this fails" now means a missing/invalid/revoked
        /// federation token, or an old plugin version without this route, rather
        /// than a Jellyfin permissions problem. Only
        /// <see cref="Api.FederationController.TestServer"/> needs that
        /// distinction surfaced to the person setting up the connection; every
        /// other caller of <see cref="GetSystemInfoAsync"/> only needs
        /// success/failure.
        /// </summary>
        public async Task<(SystemInfo? Info, string? Error)> GetSystemInfoDetailedAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                using var response = await _httpClient.GetAsync("/Plugins/Federation/Peer/SystemInfo", cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    var reason = response.StatusCode switch
                    {
                        System.Net.HttpStatusCode.Unauthorized => "the federation token is invalid, missing, or was revoked (this friendship may have been removed on their side)",
                        System.Net.HttpStatusCode.NotFound => "the server is running a Federation plugin version too old to support this - both sides need to be upgraded",
                        _ => $"the server returned {(int)response.StatusCode} {response.StatusCode}"
                    };
                    _logger.LogError("Error getting system info from remote server {ServerName}: {Reason}", _server.Name, reason);
                    return (null, reason);
                }

                var content = await HttpContentReader.ReadTextAsync(response.Content, HttpContentReader.ControlJsonLimit, cancellationToken).ConfigureAwait(false);
                return (JsonSerializer.Deserialize<SystemInfo>(content, JsonOpts), null);
            }
            catch (Exception ex)
            {
                _logger.LogDebug("Federation connection check failed for {ServerName} ({FailureType})", _server.Name, ex.GetType().Name);
                return (null, "The peer could not be reached. Check its address and connection, then retry.");
            }
        }

        /// <summary>
        /// Gets the version of the Federation plugin installed on the remote
        /// server, via <c>/Plugins/Federation/Config</c> - an anonymous, Federation-
        /// owned route (not Jellyfin's native <c>/Plugins</c>, which - like
        /// <c>/System/Info</c> - requires a real Jellyfin API key the scoped
        /// federation token this plugin now uses cannot satisfy) that works even
        /// against a remote running a version too old to have any other
        /// diagnostic route, or with no federation token exchanged yet at all.
        /// Null if the version can't be determined - most usefully surfaced by
        /// <see cref="Api.FederationController.TestServer"/> so a version
        /// mismatch (e.g. one side stuck on an old release with a since-fixed
        /// sync bug) is visible before it turns into a confusing support report.
        /// </summary>
        public async Task<string?> GetRemoteFederationPluginVersionAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                var response = await _httpClient.GetAsync("/Plugins/Federation/Peer/SystemInfo", cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                var content = await HttpContentReader.ReadTextAsync(response.Content, HttpContentReader.ControlJsonLimit, cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(content);
                return doc.RootElement.TryGetProperty("FederationPluginVersion", out var versionProp)
                    ? versionProp.GetString()
                    : null;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error getting Federation plugin version from remote server {ServerName}", _server.Name);
                return null;
            }
        }

        /// <summary>
        /// Gets this server's own local user accounts, via this plugin's
        /// <c>Peer/Users</c> - not Jellyfin's native <c>/Users</c>, which the
        /// scoped federation token cannot satisfy. The only remaining reason
        /// anything needs this list under the new model is
        /// <see cref="Api.FederationController.GetRemoteUsers"/>'s per-remote-user
        /// rule picker; sync/browsing/playback no longer impersonate any of a
        /// remote's users.
        /// </summary>
        public async Task<List<UserDto>?> GetUsersAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                var response = await _httpClient.GetAsync("/Plugins/Federation/Peer/Users", cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                var content = await HttpContentReader.ReadTextAsync(response.Content, HttpContentReader.CatalogJsonLimit, cancellationToken).ConfigureAwait(false);
                return JsonSerializer.Deserialize<List<UserDto>>(content, JsonOpts);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting users from remote server {ServerName}", _server.Name);
                return null;
            }
        }

        /// <summary>
        /// Gets libraries (shared with this server, per its sharing scope) from
        /// the remote server, via this plugin's <c>Peer/Libraries</c> - not
        /// Jellyfin's native <c>/Users/{id}/Views</c>, which the scoped
        /// federation token cannot satisfy, and which would have needed a remote
        /// user to impersonate under the old model anyway.
        /// </summary>
        public async Task<List<BaseItemDto>?> GetLibrariesAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                using var response = await _httpClient.GetAsync("/Plugins/Federation/Peer/Libraries",
                    HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var content = await HttpContentReader.ReadBytesAsync(response.Content, HttpContentReader.CatalogJsonLimit, cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(content);
                var root = doc.RootElement;

                // Sync uses the absence of a library as evidence that sharing
                // ended. Never make that decision from a partial or invalid list.
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Array
                    || root.TryGetProperty("TotalRecordCount", out var total)
                        && (!total.TryGetInt32(out var count) || count != items.GetArrayLength())
                    || root.TryGetProperty("StartIndex", out var start)
                        && (!start.TryGetInt32(out var offset) || offset != 0)
                    || root.TryGetProperty("HasMore", out var more) && more.ValueKind != JsonValueKind.False)
                    return null;

                var libraries = new List<BaseItemDto>();
                var seen = new HashSet<Guid>();
                foreach (var item in items.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!item.TryGetProperty("Id", out var idProp)
                        || !Guid.TryParse(idProp.GetString(), out var id) || id == Guid.Empty || !seen.Add(id))
                        return null;
                    var library = new BaseItemDto { Id = id };
                    if (item.TryGetProperty("Name", out var nameProp))
                        library.Name = nameProp.GetString();

                    if (item.TryGetProperty("CollectionType", out var typeProp) && typeProp.ValueKind != JsonValueKind.Null
                        && Enum.TryParse<Jellyfin.Data.Enums.CollectionType>(typeProp.GetString(), true, out var collectionType))
                        library.CollectionType = collectionType;

                    if (item.TryGetProperty("ChildCount", out var children) && children.ValueKind != JsonValueKind.Null
                        && children.TryGetInt32(out var childCount) && childCount >= 0)
                        library.ChildCount = childCount;
                    libraries.Add(library);
                }
                return libraries;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                _logger.LogWarning("[Federation] Could not read a complete library list for {ServerId}", _server.Id);
                return null;
            }
        }

        /// <summary>
        /// Gets this server's friends-of-friends list. Empty when the remote answered
        /// that it shares none (feature off, or an empty list); null when it is
        /// unreachable, doesn't run Federation, or the reply is unreadable - callers
        /// should treat null as "could not ask," not as an error worth surfacing.
        /// </summary>
        public async Task<List<FriendListEntry>?> GetFriendsListAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                using var response = await _httpClient.GetAsync("/Plugins/Federation/Friends/List", HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                var content = await HttpContentReader.ReadTextAsync(response.Content, HttpContentReader.ControlJsonLimit, cancellationToken).ConfigureAwait(false);
                var result = JsonSerializer.Deserialize<FriendsListResponse>(content, JsonOpts);
                // Only an explicit "no" or a real list means "nothing here"; a reply
                // missing both fields is garbled, not an answer.
                if (result?.AllowsIntroductions == false)
                {
                    return new List<FriendListEntry>();
                }

                return result?.AllowsIntroductions == true ? result.Friends : null;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Could not get friends-of-friends list from {ServerName}", _server.Name);
                return null;
            }
        }

        /// <summary>
        /// Requests a short-lived, single-item-scoped playback token from this remote
        /// server, via its own <c>Plugins/Federation/PlaybackToken</c> endpoint -
        /// the Direct-mode replacement for embedding the remote's real, long-lived
        /// api_key directly in a URL handed to a browser client (see
        /// <see cref="FederationMediaSourceProvider"/> and
        /// <c>Api.FederationController.DirectStream</c>). Returns
        /// <c>(null, null)</c> on any failure - network error, non-success status, or
        /// a malformed response - matching the defensive pattern already used by
        /// sibling methods like <see cref="GetSystemInfoAsync"/>/<see cref="TestConnectionAsync"/>;
        /// never throws.
        /// </summary>
        /// <param name="remoteItemId">The item id on the remote server, formatted the same way callers already use elsewhere (e.g. <c>src.RemoteItemId:N</c>).</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <param name="localActingUserId">
        /// The local user whose own action (browsing/playback) triggered this
        /// request, when known - attached as <see cref="RemoteUserIdHeader"/> so
        /// the remote's <c>IssuePlaybackToken</c> can apply a per-remote-user
        /// <see cref="RemoteUserAccessRule"/> at the moment it actually grants
        /// access, not just when listing/browsing earlier. Without this, that
        /// check always evaluated with no user identity at all and never
        /// actually restricted anything at play time - the per-remote-user
        /// re-check in <see cref="FederationStreamHandler.HandleProxyAsync"/> and
        /// <see cref="FederationMediaSourceProvider.GetMediaSources"/> (against a
        /// locally-cached copy of the *other* side's rule) is what has been doing
        /// the real work; this closes the same gap on the token-minting side too.
        /// </param>
        /// <param name="localActingUserName">Cosmetic companion to <paramref name="localActingUserId"/>, see <see cref="RemoteUserNameHeader"/>.</param>
        public async Task<(string? Token, DateTime? ExpiresUtc)> GetPlaybackTokenAsync(
            string remoteItemId,
            CancellationToken cancellationToken = default,
            string? localActingUserId = null,
            string? localActingUserName = null,
            FederationTokenPurpose purpose = FederationTokenPurpose.Playback)
        {
            var grant = await GetItemGrantAsync(remoteItemId, cancellationToken, localActingUserId, localActingUserName, purpose).ConfigureAwait(false);
            return (grant.Token, grant.ExpiresUtc);
        }

        // Return the token and its source together. A second cache lookup can
        // race another viewer request, re-pair, or expiry between two ranges.
        internal async Task<(string? Token, DateTime? ExpiresUtc, bool Linked, string? Revision)> GetItemGrantAsync(
            string remoteItemId, CancellationToken cancellationToken, string? localActingUserId,
            string? localActingUserName = null, FederationTokenPurpose purpose = FederationTokenPurpose.Playback,
            string? expectedRevision = null)
        {
            if (!CurrentPairing) return default;
            var result = await GetItemGrantCoreAsync(remoteItemId, cancellationToken, localActingUserId, localActingUserName,
                purpose, expectedRevision).ConfigureAwait(false);
            return CurrentPairing ? result : default;
        }

        internal bool CurrentPairing => _binding.Current(_server);

        private async Task<(string? Token, DateTime? ExpiresUtc, bool Linked, string? Revision)> GetItemGrantCoreAsync(
            string remoteItemId, CancellationToken cancellationToken, string? localActingUserId,
            string? localActingUserName, FederationTokenPurpose purpose, string? expectedRevision, PendingGrant? pending = null)
        {
            try
            {
                // Cache check first - see ItemPlaybackTokenCache's doc comment for
                // why this is the single biggest playback-start/throughput win for
                // proxied federated streams (one mint per item per ~half hour
                // instead of one per relay request, i.e. per player seek).
                // The owner retires outstanding grants when its link changes.
                // A stable server/item id is not enough to reuse the old grant.
                var cacheKey = purpose == FederationTokenPurpose.Playback
                    ? $"{_binding.ServerId}:{remoteItemId}:{localActingUserId ?? string.Empty}"
                    : $"{_binding.ServerId}:{remoteItemId}:{localActingUserId ?? string.Empty}:{purpose}";
                if (ItemPlaybackTokenCache.TryGetValue(cacheKey, out var cached) && cached.Expires > DateTime.UtcNow
                    && cached.Pairing == _binding.Fingerprint
                    && (expectedRevision == null || cached.Revision == expectedRevision)
                    && (purpose != FederationTokenPurpose.Playback || cached.LinkedOriginal || !PeerTranscodeCapability.NeedsRefresh(_binding.ServerId)))
                {
                    return (cached.Token, null, cached.LinkedOriginal, cached.Revision);
                }

                if (purpose == FederationTokenPurpose.Playback && pending == null)
                {
                    var key = new GrantKey(_binding.ServerId, _binding.Fingerprint, remoteItemId,
                        localActingUserId, localActingUserName, expectedRevision);
                    return await SharedPlaybackGrantAsync(key, cancellationToken).ConfigureAwait(false);
                }

                object payload = purpose == FederationTokenPurpose.Playback
                    ? new { ItemId = remoteItemId }
                    : new { ItemId = remoteItemId, Purpose = purpose.ToString() };

                using var request = new HttpRequestMessage(HttpMethod.Post, "/Plugins/Federation/PlaybackToken")
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(payload),
                        System.Text.Encoding.UTF8,
                        "application/json")
                };

                if (!string.IsNullOrEmpty(localActingUserId))
                {
                    request.Headers.TryAddWithoutValidation(RemoteUserIdHeader, localActingUserId);
                    if (!string.IsNullOrEmpty(localActingUserName) && MaySendName(localActingUserId))
                    {
                        request.Headers.TryAddWithoutValidation(RemoteUserNameHeader, localActingUserName);
                    }
                }

                using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning(
                        "[Federation] Could not obtain a {Purpose} token for item {ItemId} from {ServerName}: HTTP {StatusCode}",
                        purpose,
                        remoteItemId,
                        _server.Name,
                        (int)response.StatusCode);
                    return default;
                }

                var body = await HttpContentReader.ReadTextAsync(response.Content, HttpContentReader.CatalogJsonLimit, cancellationToken).ConfigureAwait(false);
                var result = JsonSerializer.Deserialize<PlaybackTokenResponse>(body, JsonOpts);
                if (string.IsNullOrEmpty(result?.Token) || !CurrentPairing)
                {
                    return default;
                }

                if (result.ExpiresUtc <= DateTime.UtcNow) return default;
                SweepExpiredGrants();
                if (pending == null) return PublishGrant();
                lock (PendingGrants)
                {
                    if (pending.Retired) return default;
                    return PublishGrant();
                }

                (string?, DateTime?, bool, string?) PublishGrant()
                {
                    if (purpose == FederationTokenPurpose.Playback && !result.LinkedOriginal)
                    {
                        PeerTranscodeCapability.RecordPlaybackToken(_binding.ServerId, result.RemoteTranscode);
                        PeerTranscodeCapability.RecordSharedSegments(_binding.ServerId, result.SharedSegments == true);
                        PeerTranscodeCapability.RecordQualityLadder(_binding.ServerId, result.QualityLadder == true);
                        PeerTranscodeCapability.RecordSubtitles(_binding.ServerId, result.Subtitles == true);
                        PeerTranscodeCapability.RecordCopyPlay(_binding.ServerId, result.CopyPlay == true);
                        PeerTranscodeCapability.RecordSoundOnly(_binding.ServerId, result.SoundOnly == true);
                    }

                    if (purpose != FederationTokenPurpose.Playback
                        && !string.Equals(result.Purpose, purpose.ToString(), StringComparison.Ordinal))
                    {
                        _logger.LogWarning(
                            "[Federation] {ServerName} did not confirm a {Purpose} token for item {ItemId}; refusing to reuse a playback-capable token",
                            _server.Name,
                            purpose,
                            remoteItemId);
                        return default;
                    }

                    // Expire the cached entry a little before the remote's own expiry
                    // for the token (24h when stated); fall back to a conservative
                    // default when the remote didn't say. Rejected tokens are dropped
                    // eagerly by InvalidateItemPlaybackToken from the relay's 401/403
                    // recovery path, so a stale entry never outlives its first real
                    // failure.
                    var cachedUntil = result.ExpiresUtc.HasValue
                        ? result.ExpiresUtc.Value - ItemTokenExpirySkew
                        : DateTime.UtcNow + ItemTokenDefaultTtl;
                    // An explicitly short-lived token is still usable for this request,
                    // but must not acquire a new 30-minute lifetime in our cache.
                    if (result.LinkedOriginal && cachedUntil > DateTime.UtcNow.AddMinutes(1))
                    {
                        cachedUntil = DateTime.UtcNow.AddMinutes(1);
                    }
                    if (cachedUntil > DateTime.UtcNow && CurrentPairing)
                    {
                        ItemPlaybackTokenCache[cacheKey] = (cachedUntil, result.Token, result.LinkedOriginal, result.LinkedRevision, _binding.Fingerprint);
                    }
                    return (result.Token, result.ExpiresUtc, result.LinkedOriginal, result.LinkedRevision);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return default;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting {Purpose} token for item {ItemId} from remote server {ServerName}", purpose, remoteItemId, _server.Name);
                return default;
            }
        }

        /// <summary>
        /// Mints image tokens for a whole Browse grid page in one WAN round
        /// trip instead of one per poster. Falls back gracefully: an old peer
        /// without the batch shape answers 400 (unknown ItemIds field is
        /// ignored, ItemId missing), and the Browse image path then mints
        /// per-item exactly as before. Results are also written into the same
        /// <c>ItemPlaybackTokenCache</c> single-item path so a later modal open
        /// for the same poster reuses the token with no extra call.
        /// </summary>
        public async Task<Dictionary<string, string?>> GetImageTokensAsync(
            IReadOnlyList<string> remoteItemIds,
            CancellationToken cancellationToken = default,
            string? localActingUserId = null,
            string? localActingUserName = null)
        {
            if (!CurrentPairing) return new(StringComparer.OrdinalIgnoreCase);
            // Check after the response has been disposed, even for a failed
            // request: a partial hit can still contain the previous link's grants.
            var result = await GetImageTokensCoreAsync(remoteItemIds, cancellationToken, localActingUserId, localActingUserName).ConfigureAwait(false);
            if (!CurrentPairing) result.Clear();
            return result;
        }

        private async Task<Dictionary<string, string?>> GetImageTokensCoreAsync(IReadOnlyList<string> remoteItemIds,
            CancellationToken cancellationToken, string? localActingUserId, string? localActingUserName)
        {
            var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            if (remoteItemIds == null || remoteItemIds.Count == 0)
            {
                return result;
            }

            var distinct = remoteItemIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(200)
                .ToList();
            var uncached = new List<string>(distinct.Count);
            foreach (var id in distinct)
            {
                var cacheKey = $"{_binding.ServerId}:{id}:{localActingUserId ?? string.Empty}:{FederationTokenPurpose.Image}";
                if (ItemPlaybackTokenCache.TryGetValue(cacheKey, out var cached) && cached.Expires > DateTime.UtcNow && cached.Pairing == _binding.Fingerprint)
                {
                    result[id] = cached.Token;
                }
                else
                {
                    uncached.Add(id);
                }
            }

            if (uncached.Count == 0)
            {
                return result;
            }

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/Plugins/Federation/PlaybackToken")
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new { ItemIds = uncached, Purpose = FederationTokenPurpose.Image.ToString() }),
                        System.Text.Encoding.UTF8,
                        "application/json")
                };

                if (!string.IsNullOrEmpty(localActingUserId))
                {
                    request.Headers.TryAddWithoutValidation(RemoteUserIdHeader, localActingUserId);
                    if (!string.IsNullOrEmpty(localActingUserName) && MaySendName(localActingUserId))
                    {
                        request.Headers.TryAddWithoutValidation(RemoteUserNameHeader, localActingUserName);
                    }
                }

                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    foreach (var id in uncached)
                    {
                        result[id] = null;
                    }

                    return result;
                }

                var body = await HttpContentReader.ReadTextAsync(response.Content, 1024 * 1024, cancellationToken).ConfigureAwait(false);
                var batch = JsonSerializer.Deserialize<PlaybackTokenBatchResponse>(body, JsonOpts);
                if (batch?.Tokens == null || !CurrentPairing || batch.Tokens.Count > uncached.Count
                    || !string.Equals(batch.Purpose, nameof(FederationTokenPurpose.Image), StringComparison.OrdinalIgnoreCase)
                    || batch.ExpiresUtc <= DateTime.UtcNow)
                {
                    foreach (var id in uncached)
                    {
                        result[id] = null;
                    }

                    return result;
                }

                SweepExpiredGrants();
                var cachedUntil = batch.ExpiresUtc.HasValue
                    ? batch.ExpiresUtc.Value - ItemTokenExpirySkew
                    : DateTime.UtcNow + ItemTokenDefaultTtl;
                // Owners return normalized GUIDs. Keep the caller's spelling
                // for the result as well as for a later single-poster lookup.
                static string Canonical(string id) => Guid.TryParse(id, out var guid) ? guid.ToString("N") : id;
                var requested = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var raw in uncached) requested.TryAdd(Canonical(raw), raw);
                foreach (var entry in batch.Tokens)
                {
                    if (string.IsNullOrWhiteSpace(entry?.ItemId) || !requested.Remove(Canonical(entry.ItemId), out var id)) continue;

                    result[id] = entry.Token;
                    if (!string.IsNullOrEmpty(entry.Token) && cachedUntil > DateTime.UtcNow)
                    {
                        var cacheKey = $"{_binding.ServerId}:{id}:{localActingUserId ?? string.Empty}:{FederationTokenPurpose.Image}";
                        ItemPlaybackTokenCache[cacheKey] = (cachedUntil, entry.Token!, false, null, _binding.Fingerprint);
                    }
                }

                foreach (var id in uncached)
                {
                    if (!result.ContainsKey(id))
                    {
                        result[id] = null;
                    }
                }

                return result;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Batch image token mint failed for {ServerName}; Browse images fall back to per-item mint", _server.Name);
                foreach (var id in uncached)
                {
                    result[id] = null;
                }

                return result;
            }
        }

        /// <summary>
        /// Mints an item-scoped image token. Distinct from
        /// <see cref="GetPlaybackTokenAsync"/> so a poster URL cannot be reused
        /// against DirectStream for the full media file. Fails closed when the
        /// remote is too old to echo <see cref="FederationTokenPurpose.Image"/>.
        /// </summary>
        public Task<(string? Token, DateTime? ExpiresUtc)> GetImageTokenAsync(
            string remoteItemId,
            CancellationToken cancellationToken = default,
            string? localActingUserId = null,
            string? localActingUserName = null)
            => GetPlaybackTokenAsync(
                remoteItemId,
                cancellationToken,
                localActingUserId,
                localActingUserName,
                FederationTokenPurpose.Image);

        /// <summary>
        /// Requests an uncached, item-scoped token for a server-side file transfer.
        /// Download tokens are deliberately distinct from playback tokens so the
        /// content-owning server can apply its download and bulk-download consent
        /// before any media bytes leave it.
        /// </summary>
        public Task<(string? Token, string? Error)> GetDownloadTokenAsync(
            string remoteItemId,
            bool bulk,
            CancellationToken cancellationToken = default)
            => RequestDownloadTokenAsync(remoteItemId, bulk, cancellationToken, forTransfer: false);

        internal async Task<(string? Token, string? Error)> RequestDownloadTokenAsync(
            string remoteItemId, bool bulk, CancellationToken cancellationToken, bool forTransfer, Guid? backupAdmin = null)
        {
            const string changed = "The source pairing changed. Please retry the download.";
            if (!CurrentPairing) return (null, changed);
            var result = await RequestDownloadTokenCoreAsync(remoteItemId, bulk, cancellationToken, forTransfer, backupAdmin).ConfigureAwait(false);
            return CurrentPairing ? result : (null, changed);
        }

        private async Task<(string? Token, string? Error)> RequestDownloadTokenCoreAsync(
            string remoteItemId, bool bulk, CancellationToken cancellationToken, bool forTransfer, Guid? backupAdmin)
        {
            try
            {
                // Backup uses a dedicated client whose BaseAddress includes the Jellyfin base path.
                const string route = "Plugins/Federation/PlaybackToken";
                using var request = new HttpRequestMessage(HttpMethod.Post, backupAdmin.HasValue ? route : "/" + route)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new
                        {
                            ItemId = remoteItemId,
                            Purpose = bulk ? "BulkDownload" : "Download"
                        }),
                        System.Text.Encoding.UTF8,
                        "application/json")
                };

                if (backupAdmin.HasValue) request.Headers.Add(RemoteUserIdHeader, backupAdmin.Value.ToString("N"));
                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    var fallback = $"The source server denied this {(bulk ? "bulk " : string.Empty)}download.";
                    if (forTransfer)
                    {
                        ThrowIfDataLimit(response);
                        if (FederationDownloadService.IsRetryableStatus(response.StatusCode))
                        {
                            response.EnsureSuccessStatusCode();
                        }

                        // A stalled error body must not turn a refusal into a paused transfer.
                        return (null, fallback);
                    }

                    // Interactive callers can still display the friend's explanation.
                    string? error = null;
                    try
                    {
                        var denial = await HttpContentReader.ReadTextAsync(response.Content, HttpContentReader.CatalogJsonLimit, cancellationToken).ConfigureAwait(false);
                        error = JsonSerializer.Deserialize<DownloadTokenErrorResponse>(denial, JsonOpts)?.Error;
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                        && ex is JsonException or IOException or HttpRequestException or OperationCanceledException or TimeoutException)
                    {
                        // Keep the stable fallback below; never surface a remote
                        // HTML/proxy response directly to the administrator.
                    }

                    return (null, error ?? fallback);
                }

                var body = await HttpContentReader.ReadTextAsync(response.Content, backupAdmin.HasValue ? HttpContentReader.ControlJsonLimit : HttpContentReader.CatalogJsonLimit, cancellationToken).ConfigureAwait(false);
                var result = JsonSerializer.Deserialize<PlaybackTokenResponse>(body, JsonOpts);
                var expectedPurpose = bulk ? "BulkDownload" : "Download";
                if (string.IsNullOrEmpty(result?.Token)
                    || !string.Equals(result.Purpose, expectedPurpose, StringComparison.Ordinal))
                {
                    return (null, "The source server is too old to confirm purpose-scoped download permission. Update its Federation plugin first.");
                }

                return (result.Token, null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (JsonException ex) when (forTransfer)
            {
                throw new HttpRequestException("The source returned an incomplete download authorization.", ex);
            }
            catch (Exception ex) when (!forTransfer)
            {
                _logger.LogWarning(ex, "Could not authorize a download for item {ItemId} from {ServerName}", remoteItemId, _server.Name);
                return (null, "The source server could not be reached to authorize this download.");
            }
        }

        /// <summary>
        /// Asks the friend for a Download token bound to one of this server's
        /// viewers, for saving a title to their own device. The friend applies its
        /// download consent and its per-viewer rules to that viewer. Never throws
        /// except on cancellation; a refusal carries the friend's own reason.
        /// </summary>
        public async Task<DeviceDownloadToken> GetDeviceDownloadTokenAsync(
            string remoteItemId,
            string localUserId,
            string? localUserName,
            CancellationToken cancellationToken = default)
        {
            if (CurrentPairing)
            {
                var result = await GetDeviceDownloadTokenCoreAsync(remoteItemId, localUserId, localUserName, cancellationToken).ConfigureAwait(false);
                if (CurrentPairing) return result;
            }

            return DeviceDownloadToken.Refused(403, "The source pairing changed. Please retry the download.", null);
        }

        private async Task<DeviceDownloadToken> GetDeviceDownloadTokenCoreAsync(
            string remoteItemId, string localUserId, string? localUserName, CancellationToken cancellationToken)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/Plugins/Federation/PlaybackToken")
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new { ItemId = remoteItemId, Purpose = "Download" }),
                        System.Text.Encoding.UTF8,
                        "application/json")
                };
                request.Headers.TryAddWithoutValidation(RemoteUserIdHeader, localUserId);
                if (!string.IsNullOrEmpty(localUserName) && MaySendName(localUserId))
                {
                    request.Headers.TryAddWithoutValidation(RemoteUserNameHeader, localUserName);
                }

                using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                var body = await HttpContentReader.ReadTextAsync(response.Content, HttpContentReader.CatalogJsonLimit, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    string? error = null;
                    int? retryAfter = null;
                    try
                    {
                        var parsed = JsonSerializer.Deserialize<DownloadTokenErrorResponse>(body, JsonOpts);
                        error = parsed?.Error;
                        retryAfter = parsed?.RetryAfterSeconds;
                    }
                    catch (JsonException)
                    {
                        // A proxy's HTML error page; the stable message below is used.
                    }

                    var status = (int)response.StatusCode;
                    return DeviceDownloadToken.Refused(
                        status is 403 or 404 or 429 ? status : 502,
                        error ?? (status == 403 || status == 404
                            ? $"{_server.Name} doesn't allow downloading this title."
                            : $"{_server.Name} couldn't authorize this download right now."),
                        retryAfter);
                }

                var result = JsonSerializer.Deserialize<PlaybackTokenResponse>(body, JsonOpts);
                if (string.IsNullOrEmpty(result?.Token)
                    || !string.Equals(result.Purpose, "Download", StringComparison.Ordinal))
                {
                    return DeviceDownloadToken.Refused(
                        502,
                        $"{_server.Name} runs an older Federation plugin that can't confirm download permission. Ask them to update.",
                        null);
                }

                return new DeviceDownloadToken(
                    result.Token,
                    result.ExpiresUtc ?? DateTime.UtcNow.AddMinutes(15),
                    result.DeviceDownload == true,
                    200,
                    null,
                    null);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Federation] Could not authorize a device download of {ItemId} from {ServerName}", remoteItemId, _server.Name);
                return DeviceDownloadToken.Refused(502, $"{_server.Name} couldn't be reached to authorize this download.", null);
            }
        }

        /// <summary>
        /// Gets a cached per-user streaming session token (see
        /// <see cref="Api.FederationController.RegisterUserSession"/>), registering
        /// a fresh one if none is cached or the cached one is close to expiry.
        /// Preferred over <see cref="GetPlaybackTokenAsync"/> for anything actually
        /// initiated by a known local user: a session token is tied to that
        /// specific, named user at registration time and re-checked per item at
        /// stream time, rather than the federation token's shared,
        /// whole-relationship scope. Falls back to null on any failure - callers
        /// already know how to fall back to <see cref="GetPlaybackTokenAsync"/>'s
        /// item-scoped mechanism when this returns null (an old-version friend
        /// without this endpoint, a rejected/blocked user, or a transient error).
        /// </summary>
        public async Task<string?> GetOrRegisterUserSessionTokenAsync(string localUserId, string? localUserName, CancellationToken cancellationToken = default)
        {
            if (!CurrentPairing) return null;
            var result = await GetSessionCoreAsync(localUserId, localUserName, cancellationToken).ConfigureAwait(false);
            return CurrentPairing ? result : null;
        }

        private async Task<string?> GetSessionCoreAsync(string localUserId, string? localUserName, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(localUserId))
            {
                return null;
            }

            var cacheKey = $"{_binding.ServerId}:{localUserId}";
            if (UserSessionTokenCache.TryGetValue(cacheKey, out var cached) && cached.Expires > DateTime.UtcNow && cached.Pairing == _binding.Fingerprint)
            {
                return cached.Token;
            }

            // Known-old-version remote (a previous 404): skip straight to the
            // caller's item-scoped fallback instead of paying a doomed round trip.
            if (SessionEndpointUnsupportedCache.TryGetValue(_binding.ServerId, out var unsupported)
                && unsupported.Until > DateTime.UtcNow && unsupported.Pairing == _binding.Fingerprint)
            {
                return null;
            }

            try
            {
                using var content = new StringContent(
                    JsonSerializer.Serialize(new { RemoteUserId = localUserId, RemoteUserName = MaySendName(localUserId) ? localUserName : null }),
                    System.Text.Encoding.UTF8,
                    "application/json");

                using var response = await _httpClient.PostAsync("/Plugins/Federation/RegisterUserSession", content, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                    {
                        SessionEndpointUnsupportedCache[_binding.ServerId] = (DateTime.UtcNow + SessionEndpointUnsupportedTtl, _binding.Fingerprint);
                    }

                    _logger.LogDebug(
                        "[Federation] Could not register a streaming session for user {UserId} with {ServerName}: HTTP {StatusCode}",
                        localUserId,
                        _server.Name,
                        (int)response.StatusCode);
                    return null;
                }

                var body = await HttpContentReader.ReadTextAsync(response.Content, HttpContentReader.CatalogJsonLimit, cancellationToken).ConfigureAwait(false);
                var result = JsonSerializer.Deserialize<PlaybackTokenResponse>(body, JsonOpts);
                if (string.IsNullOrEmpty(result?.Token))
                {
                    return null;
                }

                if (!CurrentPairing) return null;
                UserSessionTokenCache[cacheKey] = (DateTime.UtcNow + UserSessionTokenCacheTtl, result.Token, _binding.Fingerprint);
                return result.Token;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Error registering a streaming session for user {UserId} with {ServerName}", localUserId, _server.Name);
                return null;
            }
        }

        /// <summary>
        /// Drops any cached streaming session token for the given server+user so
        /// the next call re-registers. Called when a relayed stream is rejected
        /// with 401/403 - the most common cause by far is the remote restarting
        /// (its in-memory token stores were wiped) while this side's 5-hour cache
        /// still hands out the dead token; without this, every stream attempt for
        /// that window reuses the exact token the remote just rejected.
        /// </summary>
        public static void InvalidateUserSessionToken(string serverId, string? localUserId)
        {
            if (string.IsNullOrEmpty(localUserId))
            {
                return;
            }

            UserSessionTokenCache.TryRemove($"{serverId}:{localUserId}", out _);
        }

        // Only a known native grant may be renewed mid-request. If a concurrent
        // seek removed or replaced it, the new grant may point to another owner.
        internal static bool RetireRejectedNativeGrant(string serverId, string item, string? viewer, string url)
        {
            var key = $"{serverId}:{item}:{viewer}";
            if (!ItemPlaybackTokenCache.TryGetValue(key, out var grant)
                || grant.Token != PeerPlaybackGrants.TokenFromDirectPath(url)) return false;
            lock (PendingGrants)
            {
                if (!ItemPlaybackTokenCache.TryRemove(new(key, grant))) return false;
                RetirePendingGrants(serverId, item, viewer);
                return !grant.LinkedOriginal;
            }
        }

        /// <summary>
        /// Drops the cached item-scoped playback token for the given server+item
        /// (+acting user, matching <see cref="GetPlaybackTokenAsync"/>'s cache key)
        /// so the next call re-mints.
        /// </summary>
        public static void InvalidateItemPlaybackToken(string serverId, string remoteItemId, string? localUserId)
        {
            if (string.IsNullOrEmpty(serverId) || string.IsNullOrEmpty(remoteItemId))
            {
                return;
            }

            lock (PendingGrants)
            {
                ItemPlaybackTokenCache.TryRemove($"{serverId}:{remoteItemId}:{localUserId ?? string.Empty}", out _);
                RetirePendingGrants(serverId, remoteItemId, localUserId);
            }
        }

        /// <summary>
        /// Drops every token this server holds from <paramref name="serverId"/>
        /// (item playback tokens and viewer session tokens). Used when the friend
        /// refuses one: after a restart a friend before 0.0.193 forgets every token
        /// it gave out, and reusing cached ones would refuse every play until they
        /// ran out.
        /// </summary>
        public static void InvalidatePlaybackTokens(string serverId)
        {
            if (string.IsNullOrEmpty(serverId))
            {
                return;
            }

            var prefix = serverId + ":";
            lock (PendingGrants)
            {
                RetirePendingGrants(serverId);
                foreach (var key in ItemPlaybackTokenCache.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                {
                    ItemPlaybackTokenCache.TryRemove(key, out _);
                }
            }

            foreach (var key in UserSessionTokenCache.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            {
                UserSessionTokenCache.TryRemove(key, out _);
            }
        }

        /// <summary>
        /// Drops every static cache entry keyed to a server id (playback info,
        /// peer status, session tokens, capability probes). Called when the server
        /// is removed from configuration so removal - and any later re-friend with
        /// a fresh identity - never reuses or accumulates stale entries.
        /// </summary>
        public static void InvalidateServerCaches(string serverId)
        {
            if (string.IsNullOrEmpty(serverId))
            {
                return;
            }

            var prefix = serverId + ":";
            PlaybackInfoCache.Invalidate(serverId);

            foreach (var key in UserSessionTokenCache.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            {
                UserSessionTokenCache.TryRemove(key, out _);
            }

            lock (PendingGrants)
            {
                RetirePendingGrants(serverId);
                foreach (var key in ItemPlaybackTokenCache.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
                {
                    ItemPlaybackTokenCache.TryRemove(key, out _);
                }
            }

            PeerStatusCache.TryRemove(serverId, out _);
            SessionEndpointUnsupportedCache.TryRemove(serverId, out _);
        }

        // The shared per-server _httpClient (see RemoteServerClientFactory) has a
        // 5-minute Timeout, sized for metadata/PlaybackInfo calls - far too short for
        // downloading a whole movie over a typical home upload link. A dedicated,
        // long-lived client (mirroring FederationStreamHandler's DefaultProxyHttpClient)
        // avoids either lengthening the shared client's timeout (which would let a
        // hung metadata call block for hours) or timing out large downloads.
        private static readonly HttpClient DownloadHttpClient = new HttpClient(FederationHttp.Handler()) { Timeout = TimeSpan.FromHours(6) };

        /// <summary>
        /// Downloads a remote item's whole media file straight to local disk. Separate
        /// from Proxy-mode streaming (<see cref="FederationStreamHandler"/>) - this is a
        /// one-shot server-side fetch-and-save, not a live client-facing relay.
        /// Pass <paramref name="resumeFrom"/> to continue a partial file via HTTP Range.
        /// </summary>
        /// <param name="itemId">The item id on the remote server.</param>
        /// <param name="destinationPath">Local file path to write to.</param>
        /// <param name="progress">
        /// Receives (bytes written so far, total bytes if the remote reported
        /// Content-Length) after every chunk - byte counts rather than a bare
        /// percentage so a caller can also derive transfer speed from consecutive
        /// reports.
        /// </param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <param name="bulk">Whether this is part of a bulk download grant.</param>
        /// <param name="resumeFrom">Existing byte count on disk to resume from.</param>
        public Task DownloadToFileAsync(
            string itemId,
            string destinationPath,
            IProgress<(long BytesRead, long? TotalBytes)>? progress,
            CancellationToken cancellationToken,
            bool bulk = false,
            long resumeFrom = 0)
            => DownloadToFileAsync(itemId, destinationPath, progress, cancellationToken, bulk, resumeFrom, null);

        internal async Task DownloadToFileAsync(
            string itemId,
            string destinationPath,
            IProgress<(long BytesRead, long? TotalBytes)>? progress,
            CancellationToken cancellationToken,
            bool bulk,
            long resumeFrom,
            long? expectedTotal)
        {
            BaseItemDto item;
            try
            {
                item = await FetchItemAsync(itemId, null, null, cancellationToken).ConfigureAwait(false);
            }
            catch (JsonException ex)
            {
                throw new HttpRequestException("The source returned incomplete item metadata.", ex);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!Guid.TryParse(itemId, out var requestedId) || requestedId == Guid.Empty
                || item.Id != requestedId || !PeerCatalogPage.IsOwned(item))
            {
                throw new InvalidOperationException("This item is not directly owned and shared by the selected server. Refresh its catalog; forwarded items cannot be downloaded through another friend.");
            }

            // Same token-gated DirectStream gateway playback already uses
            // (GetPlaybackTokenAsync) rather than a raw native /Videos/.../stream
            // URL with server.ApiKey embedded - that URL used to carry a real,
            // long-lived Jellyfin API key; under the federation-token model
            // server.ApiKey no longer satisfies Jellyfin's own native auth at
            // all, so this must go through the same short-lived, single-item-
            // scoped token every other Direct-mode fetch uses.
            var (token, error) = await RequestDownloadTokenAsync(itemId, bulk, cancellationToken, forTransfer: true).ConfigureAwait(false);
            if (token == null)
            {
                throw new InvalidOperationException(error ?? $"Could not obtain download authorization from {_server.Name}.");
            }

            var url = $"{_binding.BaseUrl}/Plugins/Federation/DirectStream/{itemId}?token={Uri.EscapeDataString(token)}&download=true";

            // Over the direct link when it's up: a friend behind a slow tunnel
            // sends the file at its home speed. A resumed download may switch
            // between the two; both serve the same bytes.
            HttpClient? link = null;
            var viaLink = DirectLink.DirectLinkManager.Current is { } links && links.TryGetClient(_binding.ServerId, out link);
            await DownloadTransfer.CopyUrlToFileAsync(
                viaLink ? link! : DownloadHttpClient,
                viaLink ? DirectLink.DirectLinkRelay.ToLinkUri(url).ToString() : url,
                destinationPath,
                resumeFrom,
                progress,
                cancellationToken,
                expectedTotal).ConfigureAwait(false);
        }

        /// <summary>
        /// Tests the connection to the remote server.
        /// </summary>
        public async Task<bool> TestConnectionAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                // A paired friend's link carries only Federation's own friend routes.
                var path = _binding.Paired ? "/Plugins/Federation/Peer/SystemInfo" : "/System/Info/Public";
                var response = await _httpClient.GetAsync(path, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to connect to remote server {ServerName}", _server.Name);
                return false;
            }
        }

        /// <summary>
        /// Determines whether the remote server is itself running the Federation
        /// plugin, by requesting its <c>Plugins/Federation/Config</c> route -
        /// registered only by this plugin's own controller, served
        /// <see cref="Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute"/> so
        /// no API key is needed to probe it. A remote that isn't running Federation
        /// 404s here even though ordinary item/library endpoints (which this plugin
        /// also depends on) work fine against any stock Jellyfin server - this is what
        /// actually distinguishes "a Jellyfin server" from "a federation peer."
        /// <para>
        /// Deliberately tri-state rather than a bool. The caller deletes a server's
        /// entire federated library when told the plugin is gone, so "I could not
        /// reach the remote" must never be reported as "the plugin is not installed" -
        /// that is the difference between riding out a transient outage and wiping a
        /// library because a tunnel returned 502 for a minute. Only a 404 from a
        /// server that is provably alive counts as absence; everything else
        /// (timeouts, refused connections, 5xx from a proxy, an auth layer answering
        /// 401/403) is <see cref="FederationPeerStatus.Unknown"/>.
        /// </para>
        /// </summary>
        public Task<FederationPeerStatus> GetFederationPeerStatusAsync(CancellationToken cancellationToken = default)
            => GetFederationPeerStatusAsync(cancellationToken, TimeSpan.FromSeconds(10));

        // The timeout covers headers AND the small public identity body.
        // ResponseHeadersRead otherwise ends HttpClient's timeout at headers.
        internal async Task<FederationPeerStatus> GetFederationPeerStatusAsync(CancellationToken cancellationToken, TimeSpan budget)
        {
            var cacheKey = _binding.ServerId ?? _server.Url;
            cancellationToken.ThrowIfCancellationRequested();
            if (!CurrentPairing) return FederationPeerStatus.Unknown;
            if (PeerStatusCache.TryGetValue(cacheKey, out var cached) && cached.Pairing == _binding.Fingerprint
                && cached.Expires > DateTime.UtcNow)
            {
                return cached.Status;
            }

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            stop.CancelAfter(budget);
            var status = await ProbeFederationPeerStatusAsync(stop.Token).ConfigureAwait(false);

            // Cached briefly so a sync covering several mappings/sources on the same
            // server does not re-probe once per source. Short enough that a plugin
            // installed or removed mid-session is still noticed on the next cycle.
            cancellationToken.ThrowIfCancellationRequested();
            if (stop.IsCancellationRequested || !CurrentPairing) return FederationPeerStatus.Unknown;
            // A second removal check must have fresh evidence. Likewise a
            // manual retry after an outage should get another chance right away.
            if (status == FederationPeerStatus.Installed)
                PeerStatusCache[cacheKey] = (DateTime.UtcNow.Add(PeerStatusCacheTtl), status, _binding.Fingerprint);
            return status;
        }

        // Used by a single, sequential friend plan only. Failures and
        // negative evidence must be checked afresh on the next run.
        internal sealed class PeerCheck
        {
            private string? _binding;
            private FederationPeerStatus _result;

            internal void ConfirmPeer(RemoteServerClient client)
            {
                if (!client.CurrentPairing) return;
                // An authenticated rules or library reply demonstrated that
                // the plugin is installed, even behind a hidden admin route.
                _binding = client._binding.Fingerprint;
                _result = FederationPeerStatus.Installed;
            }

            internal async Task<FederationPeerStatus> ReadAsync(RemoteServerClient client, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (!client.CurrentPairing) return FederationPeerStatus.Unknown;
                if (_binding != null && _binding != client._binding.Fingerprint) return FederationPeerStatus.Unknown;
                if (_binding == null)
                {
                    _result = await client.GetFederationPeerStatusAsync(token).ConfigureAwait(false);
                    _binding = client._binding.Fingerprint;
                }
                return client.CurrentPairing ? _result : FederationPeerStatus.Unknown;
            }
        }

        private async Task<FederationPeerStatus> ProbeFederationPeerStatusAsync(CancellationToken cancellationToken)
        {
            // Pairing only works between two Federation servers, and the link carries
            // only Federation's friend routes (not the admin page this probe uses).
            if (_binding.Paired)
            {
                return FederationPeerStatus.Installed;
            }

            System.Net.HttpStatusCode statusCode;
            try
            {
                using var response = await _httpClient.GetAsync("/Plugins/Federation/Config", cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return FederationPeerStatus.Installed;
                }

                statusCode = response.StatusCode;
            }
            catch (Exception ex)
            {
                // Timeout, DNS failure, connection refused, TLS error, ... - says
                // nothing about whether the plugin is installed.
                _logger.LogDebug(ex, "[Federation] Could not reach {ServerName} to check whether it runs Federation; treating as unknown", _server.Name);
                return FederationPeerStatus.Unknown;
            }

            if (statusCode != System.Net.HttpStatusCode.NotFound)
            {
                // 502/503 from a tunnel or reverse proxy, 500 from a struggling
                // remote, 401/403 from an access layer in front of it. None of these
                // mean "no Federation here".
                _logger.LogDebug(
                    "[Federation] {ServerName} answered {StatusCode} for the Federation plugin probe; treating as unknown rather than uninstalled",
                    _server.Name,
                    (int)statusCode);
                return FederationPeerStatus.Unknown;
            }

            // A 404 alone is not proof either: a misrouted tunnel or a reverse proxy
            // pointed at the wrong origin will 404 every path, including this one.
            // Confirm the address really is serving a live Jellyfin before reporting
            // an absence the caller will delete content over.
            try
            {
                using var alive = await _httpClient.GetAsync("/System/Info/Public", cancellationToken).ConfigureAwait(false);
                if (alive.IsSuccessStatusCode)
                {
                    // A proxy login page can return HTTP 200 for every path.
                    // Only a real public Jellyfin identity can confirm absence.
                    var body = await HttpContentReader.ReadBytesAsync(alive.Content, HttpContentReader.ControlJsonLimit, cancellationToken).ConfigureAwait(false);
                    var info = JsonSerializer.Deserialize<SystemInfo>(body, JsonOpts);
                    return Guid.TryParse(info?.Id, out var id) && id != Guid.Empty
                        && Version.TryParse(info!.Version, out _) && !string.IsNullOrWhiteSpace(info.ServerName)
                        ? FederationPeerStatus.NotInstalled : FederationPeerStatus.Unknown;
                }

                _logger.LogDebug(
                    "[Federation] {ServerName} 404s the Federation probe and is not serving Jellyfin either ({StatusCode}); treating as unknown",
                    _server.Name,
                    (int)alive.StatusCode);
                return FederationPeerStatus.Unknown;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Could not confirm {ServerName} is a live Jellyfin server; treating as unknown", _server.Name);
                return FederationPeerStatus.Unknown;
            }
        }

        /// <summary>
        /// Measures download throughput from this remote server with repeated
        /// steady-state transfers and returns their median. Used by
        /// <see cref="WanBandwidthMonitor"/> to size a WAN cap from real capacity.
        /// Returns null when every sample fails; callers must keep their last
        /// known-good measurement rather than treat null as "no bandwidth".
        /// </summary>
        /// <param name="cancellationToken">Cancellation.</param>
        /// <param name="sampleItemId">
        /// A title this peer shares with us. When given, the sample is a range of that
        /// real file over the same DirectStream route playback uses, which is what
        /// actually matters. A peer's BitrateTest endpoint measured 23 Mbps on a link
        /// that delivered its media files at 120+ Mbps, so it is only a fallback.
        /// </param>
        public async Task<double?> MeasureBandwidthMbpsAsync(CancellationToken cancellationToken = default, Guid? sampleItemId = null)
        {
            const int sampleBytes = 10_000_000;
            const int sampleCount = 3;
            var samples = new List<double>(sampleCount);
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            for (var attempt = 0; attempt < sampleCount && !linkedCts.IsCancellationRequested; attempt++)
            {
                try
                {
                    double? measured = null;
                    if (sampleItemId is { } itemId)
                    {
                        measured = await MeasureOnMediaAsync(itemId, sampleBytes, linkedCts.Token).ConfigureAwait(false);
                    }

                    measured ??= await MeasureBitrateTestAsync(sampleBytes, linkedCts.Token).ConfigureAwait(false);
                    if (measured is > 0)
                    {
                        samples.Add(measured.Value);
                    }
                }
                catch (OperationCanceledException) when (linkedCts.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Bandwidth sample {Attempt} failed for remote server {ServerName}", attempt + 1, _server.Name);
                }
            }

            if (samples.Count == 0)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning("Bandwidth probe failed for remote server {ServerName}", _server.Name);
                }

                return null;
            }

            return Median(samples);
        }

        private async Task<double?> MeasureBitrateTestAsync(int sampleBytes, CancellationToken cancellationToken)
        {
            var response = await _httpClient.GetAsync($"/Plugins/Federation/Peer/BitrateTest?Size={sampleBytes}", HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                response.Dispose();
                response = await _httpClient.GetAsync($"/Playback/BitrateTest?Size={sampleBytes}", HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            }

            using (response)
            {
                response.EnsureSuccessStatusCode();
                var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                var clock = Stopwatch.StartNew();
                return await MeasureSteadyThroughputMbpsAsync(body, () => clock.Elapsed.TotalSeconds, cancellationToken, sampleBytes).ConfigureAwait(false);
            }
        }

        internal static double Median(IEnumerable<double> values)
        {
            var ordered = values.OrderBy(value => value).ToArray();
            var middle = ordered.Length / 2;
            return ordered.Length % 2 == 0
                ? (ordered[middle - 1] + ordered[middle]) / 2.0
                : ordered[middle];
        }

        // Times a byte range of a real shared file through DirectStream (uncapped,
        // so the peer serves the original bytes). Null when the token, the request
        // or the body falls short; the caller then uses the BitrateTest endpoint.
        private async Task<double?> MeasureOnMediaAsync(Guid itemId, int sampleBytes, CancellationToken cancellationToken)
        {
            try
            {
                var (token, _) = await GetPlaybackTokenAsync(itemId.ToString("N"), cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrEmpty(token))
                {
                    return null;
                }

                using var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"{_binding.BaseUrl}/Plugins/Federation/DirectStream/{itemId:N}?token={Uri.EscapeDataString(token)}");
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, sampleBytes - 1);
                using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode != System.Net.HttpStatusCode.PartialContent
                    || response.Content.Headers.ContentLength != sampleBytes)
                {
                    return null;
                }

                var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                var clock = Stopwatch.StartNew();
                return await MeasureSteadyThroughputMbpsAsync(body, () => clock.Elapsed.TotalSeconds, cancellationToken, sampleBytes).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Media-based bandwidth sample failed for {ServerName}; falling back to BitrateTest", _server.Name);
                return null;
            }
        }

        /// <summary>
        /// Reads a bitrate-test body and returns the throughput of its steady part in
        /// Mbps. Timing the whole request (as this used to) also counted DNS, the
        /// TCP/TLS handshakes, an http-to-https redirect, the time to first byte and
        /// TCP slow-start; on a fast link with ~300 ms of latency that made an
        /// 80-120 Mbps peer read as 15-25 Mbps and put a needless transcode cap on it.
        /// The first <c>warmupBytes</c> are therefore read untimed, and timing then
        /// runs until the body ends or <c>maxMeasureSeconds</c> have passed (so a
        /// slow link still finishes inside the caller's timeout). Null when too
        /// little was read after the warm-up to say anything.
        /// </summary>
        /// <param name="body">The response body.</param>
        /// <param name="nowSeconds">Monotonic clock in seconds; a seam for tests.</param>
        /// <param name="cancellationToken">Cancellation.</param>
        /// <param name="expectedBytes">Expected complete body size; an early EOF below this is rejected.</param>
        /// <returns>Megabits per second, or null.</returns>
        internal static async Task<double?> MeasureSteadyThroughputMbpsAsync(Stream body, Func<double> nowSeconds, CancellationToken cancellationToken, long? expectedBytes = null)
        {
            const int warmupBytes = 1_000_000;
            const int minMeasuredBytes = 256_000;
            const double maxMeasureSeconds = 8.0;

            var buffer = new byte[64 * 1024];
            long warmedUp = 0;
            while (warmedUp < warmupBytes)
            {
                var read = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return null;
                }

                warmedUp += read;
            }

            var start = nowSeconds();
            long measured = 0;
            double elapsed = 0;
            var bodyEnded = false;
            while (elapsed < maxMeasureSeconds)
            {
                int read;
                try
                {
                    read = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (measured >= 1_000_000 && nowSeconds() - start > 0)
                {
                    // The caller's deadline hit on a very slow link: keep what was
                    // timed so far rather than throw a usable reading away.
                    elapsed = nowSeconds() - start;
                    break;
                }

                if (read == 0)
                {
                    bodyEnded = true;
                    break;
                }

                measured += read;
                elapsed = nowSeconds() - start;
            }

            if (measured < minMeasuredBytes || elapsed <= 0
                || (bodyEnded && warmedUp + measured < expectedBytes))
            {
                return null;
            }

            return measured * 8.0 / elapsed / 1_000_000.0;
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (_ownsHttpClient)
            {
                _httpClient.Dispose();
            }
        }

        // Treat chapters as optional metadata. A malformed timeline must never
        // invalidate a complete catalog page, or attach a path to a local item.
        internal static void ReadChapters(JsonElement row, BaseItemDto item)
        {
            if (!row.TryGetProperty("Chapters", out var chapters) || chapters.ValueKind != JsonValueKind.Array
                || chapters.GetArrayLength() is 0 or > FederationChapters.MaxPerItem
                || item.Type is not (Jellyfin.Data.Enums.BaseItemKind.Movie or Jellyfin.Data.Enums.BaseItemKind.Episode)
                || item.Id == Guid.Empty || item.Etag != null || row.TryGetProperty("LinkedRevision", out _)
                || item.RunTimeTicks is not > 0
                || item.MediaSources is not [var file] || file.RunTimeTicks != item.RunTimeTicks
                || !row.TryGetProperty("ChapterSourceId", out var evidence) || evidence.ValueKind != JsonValueKind.String
                || !Guid.TryParseExact(evidence.GetString(), "N", out var original) || original != item.Id)
                return;

            // Compact pages omit the ordinary source ID. An owner sending both
            // must agree on the original. Never copy an opaque selector or URL.
            if (row.TryGetProperty("MediaSources", out var files)
                && (files.ValueKind != JsonValueKind.Array || files.GetArrayLength() != 1
                    || files[0].ValueKind != JsonValueKind.Object
                    || (files[0].TryGetProperty("Id", out var id) && (id.ValueKind != JsonValueKind.String
                        || !Guid.TryParse(id.GetString(), out var version) || version != original))))
                return;

            var result = new List<ChapterInfo>(chapters.GetArrayLength());
            long previous = -1;
            foreach (var chapter in chapters.EnumerateArray())
            {
                if (chapter.ValueKind != JsonValueKind.Object
                    || !chapter.TryGetProperty("StartPositionTicks", out var start)
                    || start.ValueKind != JsonValueKind.Number || !start.TryGetInt64(out var ticks)
                    || ticks <= previous || ticks >= item.RunTimeTicks) return;
                var name = chapter.TryGetProperty("Name", out var label) && label.ValueKind == JsonValueKind.String
                    ? FederationChapters.CleanName(label.GetString()) : null;
                result.Add(new ChapterInfo { Name = name, StartPositionTicks = ticks });
                previous = ticks;
            }
            file.Id = original.ToString("N");
            item.Chapters = result;
        }

        private BaseItemDto ParseItem(JsonElement itemElement)
        {
            var item = new BaseItemDto();
            // Carry a linked copy's revision through the same DTO as the rest
            // of the catalog. Never treat the remote's ordinary Etag as a link.
            if (itemElement.TryGetProperty("LinkedRevision", out var revision) && revision.ValueKind == JsonValueKind.String
                && revision.GetString() is { Length: 64 } stamp && stamp.All(char.IsAsciiHexDigitUpper))
                item.Etag = "linked:" + stamp;

            if (itemElement.TryGetProperty("Id", out var idProp))
            {
                var idStr = idProp.GetString();
                if (!Guid.TryParse(idStr, out var guid))
                {
                    // A random fallback id would produce unstable cache keys and
                    // duplicate entries on every refresh; reject the item instead.
                    throw new FormatException($"Remote item has an unparseable Id: '{idStr}'");
                }

                item.Id = guid;
            }

            if (itemElement.TryGetProperty("Name", out var nameProp))
            {
                item.Name = nameProp.GetString();
            }

            if (itemElement.TryGetProperty("OriginalTitle", out var originalTitleProp) && originalTitleProp.ValueKind != JsonValueKind.Null)
            {
                item.OriginalTitle = originalTitleProp.GetString();
            }

            if (itemElement.TryGetProperty("Type", out var typeProp))
            {
                var typeStr = typeProp.GetString();
                if (!string.IsNullOrEmpty(typeStr) &&
                    Enum.TryParse<Jellyfin.Data.Enums.BaseItemKind>(typeStr, true, out var itemKind))
                {
                    item.Type = itemKind;
                }
            }

            if (itemElement.TryGetProperty("Overview", out var overviewProp) && overviewProp.ValueKind != JsonValueKind.Null)
            {
                item.Overview = overviewProp.GetString();
            }

            if (itemElement.TryGetProperty("PrimaryImageAspectRatio", out var aspect) && aspect.ValueKind == JsonValueKind.Number
                && aspect.TryGetDouble(out var ratio) && ratio is > 0 and < 100) item.PrimaryImageAspectRatio = ratio;

            if (itemElement.TryGetProperty("CommunityRating", out var ratingProp) && ratingProp.ValueKind == JsonValueKind.Number)
            {
                item.CommunityRating = (float?)ratingProp.GetDouble();
            }

            if (itemElement.TryGetProperty("OfficialRating", out var officialRatingProp) && officialRatingProp.ValueKind != JsonValueKind.Null)
            {
                item.OfficialRating = officialRatingProp.GetString();
            }

            if (itemElement.TryGetProperty("PremiereDate", out var premiereProp) && premiereProp.ValueKind != JsonValueKind.Null)
            {
                if (DateTime.TryParse(premiereProp.GetString(), out var premiereDate))
                {
                    item.PremiereDate = premiereDate;
                }
            }

            if (itemElement.TryGetProperty("DateCreated", out var createdProp) && createdProp.ValueKind == JsonValueKind.String
                && DateTime.TryParse(createdProp.GetString(), out var dateCreated))
            {
                item.DateCreated = dateCreated;
            }

            if (itemElement.TryGetProperty("ProductionYear", out var yearProp) && yearProp.ValueKind != JsonValueKind.Null && yearProp.TryGetInt32(out var year))
            {
                item.ProductionYear = year;
            }

            if (itemElement.TryGetProperty("RunTimeTicks", out var runtimeProp) && runtimeProp.ValueKind != JsonValueKind.Null && runtimeProp.TryGetInt64(out var runtime))
            {
                item.RunTimeTicks = runtime;
            }

            // Needed so the materialized item can advertise its container without a
            // probe round-trip; already present in the same response, since the sync
            // query asks for the MediaSources field.
            if (itemElement.TryGetProperty("Container", out var containerProp) && containerProp.ValueKind == JsonValueKind.String)
            {
                item.Container = containerProp.GetString();
            }
            if (string.IsNullOrWhiteSpace(item.Container)
                && itemElement.TryGetProperty("MediaSources", out var sourceArray)
                && sourceArray.ValueKind == JsonValueKind.Array
                && sourceArray.GetArrayLength() > 0
                && sourceArray[0].TryGetProperty("Container", out var sourceContainer)
                && sourceContainer.ValueKind == JsonValueKind.String)
            {
                item.Container = sourceContainer.GetString();
            }

            if (itemElement.TryGetProperty("MediaSources", out var mediaSources)
                && mediaSources.ValueKind == JsonValueKind.Array)
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<List<MediaSourceInfo>>(mediaSources.GetRawText(), JsonOpts);
                    if (parsed is [{ MediaStreams.Count: > 0 } single]
                        && (!itemElement.TryGetProperty("MediaStreams", out var top) || top.ValueKind != JsonValueKind.Array || top.GetArrayLength() == 0))
                    {
                        item.MediaStreams = single.MediaStreams.Where(stream => stream != null).ToArray();
                        foreach (var stream in item.MediaStreams)
                        {
                            FederationLibraryManager.RedactStreamPath(stream);
                            stream.DeliveryUrl = null;
                        }
                    }
                    // Only retain file information. Upstream paths, required HTTP
                    // headers and playback URLs can contain a friend's credentials.
                    item.MediaSources = parsed?.Select(source => new MediaSourceInfo
                    {
                        Name = EditionIdentity.SourceLabel(source.Name),
                        Container = source.Container,
                        Size = source.Size,
                        Bitrate = source.Bitrate,
                        RunTimeTicks = source.RunTimeTicks
                    }).ToArray();
                }
                catch (JsonException ex)
                {
                    _logger.LogDebug(ex, "[Federation] Could not parse media source information for {ItemName}", item.Name);
                }
            }

            // The single biggest lever for federated playback actually direct-playing
            // instead of always transcoding: without real per-stream codec/resolution/
            // audio data, Jellyfin's own client-compatibility check has nothing to
            // compare against and falls back to EnableRemoteContentProbe - a live
            // ffprobe/ffmpeg probe against the remote through the WAN link, on every
            // single play, before anything can start. This is already present in the
            // same response (Fields=MediaStreams is requested alongside MediaSources
            // above) - persisting it here (see FederationLibraryManager.MaterializeItem)
            // removes the probe from the hot path entirely for the common case.
            if (itemElement.TryGetProperty("MediaStreams", out var streamsProp) && streamsProp.ValueKind == JsonValueKind.Array
                && (streamsProp.GetArrayLength() > 0 || item.MediaStreams == null))
            {
                try
                {
                    var streams = JsonSerializer.Deserialize<List<MediaStream>>(streamsProp.GetRawText(), JsonOpts);
                    if (streams != null)
                    {
                        foreach (var stream in streams)
                        {
                            // Same reasoning as FederationMediaSourceProvider.FetchRemoteSourceAsync:
                            // the remote's per-stream Path is a path on *its* filesystem,
                            // meaningless (and needlessly disclosing) here.
                            FederationLibraryManager.RedactStreamPath(stream);
                        }

                        item.MediaStreams = streams.ToArray();
                    }
                }
                catch (JsonException ex)
                {
                    // Non-fatal: the item still syncs, just without pre-populated
                    // stream info - the existing EnableRemoteContentProbe fallback
                    // still covers it, just slower.
                    _logger.LogDebug(ex, "[Federation] Could not parse MediaStreams for {ItemName}; playback will fall back to a live probe", item.Name);
                }
            }

            if (itemElement.TryGetProperty("Genres", out var genresProp) && genresProp.ValueKind == JsonValueKind.Array)
            {
                item.Genres = genresProp.EnumerateArray()
                    .Where(g => g.ValueKind == JsonValueKind.String)
                    .Select(g => g.GetString() ?? string.Empty)
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToArray();
            }

            if (itemElement.TryGetProperty("Tags", out var tagsProp) && tagsProp.ValueKind == JsonValueKind.Array)
            {
                item.Tags = tagsProp.EnumerateArray()
                    .Where(t => t.ValueKind == JsonValueKind.String)
                    .Select(t => t.GetString() ?? string.Empty)
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToArray();
            }

            if (itemElement.TryGetProperty("SeriesName", out var seriesNameProp) && seriesNameProp.ValueKind != JsonValueKind.Null)
            {
                item.SeriesName = seriesNameProp.GetString();
            }

            if (itemElement.TryGetProperty("SeriesId", out var seriesIdProp) && seriesIdProp.ValueKind != JsonValueKind.Null
                && Guid.TryParse(seriesIdProp.GetString(), out var seriesGuid))
            {
                item.SeriesId = seriesGuid;
            }

            if (itemElement.TryGetProperty("SeasonId", out var seasonIdProp) && seasonIdProp.ValueKind != JsonValueKind.Null
                && Guid.TryParse(seasonIdProp.GetString(), out var seasonGuid))
            {
                item.SeasonId = seasonGuid;
            }

            if (itemElement.TryGetProperty("SeasonName", out var seasonNameProp) && seasonNameProp.ValueKind != JsonValueKind.Null)
            {
                item.SeasonName = seasonNameProp.GetString();
            }

            if (itemElement.TryGetProperty("ParentIndexNumber", out var parentIndexProp) && parentIndexProp.ValueKind != JsonValueKind.Null && parentIndexProp.TryGetInt32(out var parentIndex))
            {
                item.ParentIndexNumber = parentIndex;
            }

            if (itemElement.TryGetProperty("IndexNumberEnd", out var end) && end.ValueKind == JsonValueKind.Number
                && end.TryGetInt32(out var endIndex)) item.IndexNumberEnd = endIndex;

            if (itemElement.TryGetProperty("IndexNumber", out var indexProp) && indexProp.ValueKind != JsonValueKind.Null && indexProp.TryGetInt32(out var indexNum))
            {
                item.IndexNumber = indexNum;
            }

            if (itemElement.TryGetProperty("Album", out var albumProp) && albumProp.ValueKind != JsonValueKind.Null)
            {
                item.Album = albumProp.GetString();
            }

            // A song's album on the friend, so it can be placed inside that album here.
            if (itemElement.TryGetProperty("AlbumId", out var albumIdProp) && albumIdProp.ValueKind == JsonValueKind.String
                && Guid.TryParse(albumIdProp.GetString(), out var albumId))
            {
                item.AlbumId = albumId;
            }

            if (itemElement.TryGetProperty("AlbumArtist", out var albumArtistProp) && albumArtistProp.ValueKind != JsonValueKind.Null)
            {
                item.AlbumArtist = albumArtistProp.GetString();
            }

            if (itemElement.TryGetProperty("Artists", out var artistsProp) && artistsProp.ValueKind == JsonValueKind.Array)
            {
                item.Artists = artistsProp.EnumerateArray()
                    .Where(a => a.ValueKind == JsonValueKind.String)
                    .Select(a => a.GetString() ?? string.Empty)
                    .Where(s => !string.IsNullOrEmpty(s))
                    .ToArray();
            }

            if (itemElement.TryGetProperty("Studios", out var studiosProp) && studiosProp.ValueKind == JsonValueKind.Array)
            {
                item.Studios = studiosProp.EnumerateArray()
                    .Where(s => s.ValueKind == JsonValueKind.Object && s.TryGetProperty("Name", out var n) && n.ValueKind == JsonValueKind.String)
                    .Select(s => new NameGuidPair { Name = s.GetProperty("Name").GetString() ?? string.Empty })
                    .ToArray();
            }

            if (itemElement.TryGetProperty("ProviderIds", out var providerIdsProp) && providerIdsProp.ValueKind == JsonValueKind.Object)
            {
                var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in providerIdsProp.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var val = prop.Value.GetString();
                        if (!string.IsNullOrEmpty(val))
                        {
                            dict[prop.Name] = val;
                        }
                    }
                }

                item.ProviderIds = dict;
            }

            if (itemElement.TryGetProperty("People", out var peopleProp) && peopleProp.ValueKind == JsonValueKind.Array)
            {
                item.People = peopleProp.EnumerateArray()
                    .Where(p => p.ValueKind == JsonValueKind.Object)
                    .Select(p =>
                    {
                        var person = new BaseItemPerson();
                        if (p.TryGetProperty("Name", out var n) && n.ValueKind == JsonValueKind.String)
                        {
                            person.Name = n.GetString() ?? string.Empty;
                        }

                        if (p.TryGetProperty("Role", out var r) && r.ValueKind == JsonValueKind.String)
                        {
                            person.Role = r.GetString();
                        }

                        if (p.TryGetProperty("Type", out var tp) && tp.ValueKind == JsonValueKind.String)
                        {
                            if (Enum.TryParse<Jellyfin.Data.Enums.PersonKind>(tp.GetString(), true, out var kind))
                            {
                                person.Type = kind;
                            }
                        }

                        return person;
                    })
                    .Where(p => !string.IsNullOrEmpty(p.Name))
                    .ToArray();
            }

            if (itemElement.TryGetProperty("ImageTags", out var imageTagsProp) && imageTagsProp.ValueKind == JsonValueKind.Object)
            {
                var dict = new Dictionary<MediaBrowser.Model.Entities.ImageType, string>();
                foreach (var prop in imageTagsProp.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String &&
                        Enum.TryParse<MediaBrowser.Model.Entities.ImageType>(prop.Name, true, out var imgType))
                    {
                        dict[imgType] = prop.Value.GetString() ?? string.Empty;
                    }
                }

                item.ImageTags = dict;
            }

            if (itemElement.TryGetProperty("BackdropImageTags", out var backdropProp) && backdropProp.ValueKind == JsonValueKind.Array)
            {
                item.BackdropImageTags = backdropProp.EnumerateArray()
                    .Where(b => b.ValueKind == JsonValueKind.String)
                    .Select(b => b.GetString() ?? string.Empty)
                    .ToArray();
            }

            return item;
        }

        /// <summary>
        /// Header carrying the id of whichever local Jellyfin user's own action
        /// (browsing, initiating playback) triggered this outbound call, so the
        /// remote's <see cref="RemoteAccessControlService"/> can apply any
        /// per-remote-user override its admin configured for us specifically -
        /// see <see cref="RemoteUserAccessRule"/>. This plugin only ever talks to
        /// itself (same codebase on both ends), so the shared <c>X-Emby-Token</c>
        /// API key remains the real trust boundary; this header is routing
        /// information within that trust, not an additional credential - a remote
        /// that omits or ignores it (an older plugin version, or no override
        /// configured) simply keeps behaving exactly as before.
        /// </summary>
        public const string RemoteUserIdHeader = "X-Federation-Remote-User-Id";

        /// <summary>
        /// Cosmetic companion to <see cref="RemoteUserIdHeader"/> - the acting
        /// user's display name, never used for matching (only the id is), purely
        /// so a remote admin's logs/UI can show a human-readable name without a
        /// second round trip.
        /// </summary>
        public const string RemoteUserNameHeader = "X-Federation-Remote-User-Name";

        /// <summary>
        /// Issues a GET, attaching <see cref="RemoteUserIdHeader"/>/
        /// <see cref="RemoteUserNameHeader"/> when the caller knows which local
        /// user's action triggered it. Per-request rather than a default header on
        /// <see cref="_httpClient"/>, since a shared/pooled HttpClient (see
        /// <see cref="IRemoteServerClientFactory"/>) outlives any single request
        /// and is reused across different local users.
        /// </summary>
        private Task<HttpResponseMessage> SendGetAsync(string url, string? localActingUserId, string? localActingUserName, CancellationToken cancellationToken, bool acceptGzip = false, string? indexTag = null, string? indexBlocks = null)
        {
            if (string.IsNullOrEmpty(localActingUserId) && !acceptGzip && indexTag == null)
            {
                return _httpClient.GetAsync(url, cancellationToken);
            }

            var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (IsThroughLink)
            {
                request.Headers.TryAddWithoutValidation("X-Federation-Native-Only", "1");
            }

            if (indexTag != null) request.Headers.Add(PeerCatalogWire.IndexTagHeader, indexTag);
            if (indexBlocks != null) request.Headers.Add(PeerCatalogWire.BlockHeader, indexBlocks);

            if (acceptGzip)
            {
                // Per request rather than on the shared client: the same client
                // relays media, whose byte ranges must never be re-encoded.
                request.Headers.AcceptEncoding.Add(new System.Net.Http.Headers.StringWithQualityHeaderValue("br"));
                request.Headers.AcceptEncoding.Add(new System.Net.Http.Headers.StringWithQualityHeaderValue("gzip"));
            }

            if (!string.IsNullOrEmpty(localActingUserId))
            {
                request.Headers.TryAddWithoutValidation(RemoteUserIdHeader, localActingUserId);
            }

            if (!string.IsNullOrEmpty(localActingUserName) && MaySendName(localActingUserId))
            {
                request.Headers.TryAddWithoutValidation(RemoteUserNameHeader, localActingUserName);
            }

            return _httpClient.SendAsync(request, cancellationToken);
        }

        internal static HttpClient CreateDefaultHttpClient(RemoteServerBinding binding, Action<Uri, Uri>? onBlocked = null)
        {
            // The token rides as a default header, so stock redirect following would
            // resend it to whatever host an answer names. TokenRedirect.FollowHandler
            // follows only same-site hops.
            var client = new HttpClient(new TokenRedirect.FollowHandler(onBlocked))
            {
                BaseAddress = new Uri(binding.BaseUrl),
                Timeout = TimeSpan.FromMinutes(5)
            };

            // server.ApiKey is a scoped federation token now, not a real Jellyfin
            // API key - sent as X-Federation-Token, which only this plugin's own
            // Peer/* endpoints (and the other server-to-server ones) understand.
            // It deliberately does not satisfy Jellyfin's native X-Emby-Token
            // auth at all - see FederationTokenAuth's own doc comment for why
            // that is the entire point.
            client.DefaultRequestHeaders.Add(FederationTokenAuth.Header, binding.ApiKey);
            return client;
        }

        // Without a string-enum converter, System.Text.Json's default enum handling
        // expects the underlying numeric value, not a name - but every modern
        // Jellyfin server (including every remote this plugin talks to) serializes
        // enums as their string name (e.g. "Protocol": "File"). That mismatch meant
        // deserializing *any* PlaybackInfo response threw on its very first enum
        // field (Protocol) - not an occasional or item-specific failure, every
        // single call, for every item, on every server, always fell back to the
        // catch block in GetPlaybackInfoAsync and returned null. Confirmed live:
        // querying a remote directly showed a perfectly ordinary "Protocol":"File",
        // yet the plugin's own deserialization of that exact response threw
        // JsonException every time. This is very likely the single biggest
        // contributor to "sometimes takes a long time to load" - every play
        // wasted a full remote round trip that could never succeed, then fell back
        // to local ffprobe discovery instead of the fast, accurate codec info the
        // remote had been correctly sending back the whole time.
        private static readonly JsonSerializerOptions PartyJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() }
        };
    }

    /// <summary>
    /// Whether a remote server is a Federation peer, as far as this server can
    /// tell. See <see cref="RemoteServerClient.GetFederationPeerStatusAsync"/> for
    /// why an unreachable remote must be reported as <see cref="Unknown"/> rather
    /// than <see cref="NotInstalled"/>.
    /// </summary>
    public enum FederationPeerStatus
    {
        /// <summary>
        /// Could not be determined: the remote was unreachable, answered from a
        /// proxy/error page, or otherwise gave no trustworthy answer. Callers must
        /// treat this as a transient failure and leave cached content alone.
        /// </summary>
        Unknown = 0,

        /// <summary>
        /// The remote answered this plugin's own route: it is running Federation.
        /// </summary>
        Installed = 1,

        /// <summary>
        /// The remote is demonstrably a live Jellyfin server that does not have
        /// Federation installed. Only this value justifies removing content.
        /// </summary>
        NotInstalled = 2
    }

    /// <summary>
    /// Playback information response.
    /// </summary>
    public class PlaybackInfoResponse
    {
        [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        internal JsonElement FederationCues { get; set; }

        internal Jellyfin.MediaEncoding.Keyframes.KeyframeData? Keyframes { get; set; }

        /// <summary>
        /// Gets or sets the media sources.
        /// </summary>
        public List<MediaSourceInfo>? MediaSources { get; set; }

        /// <summary>
        /// Gets or sets the play session ID.
        /// </summary>
        public string? PlaySessionId { get; set; }

        /// <summary>
        /// Gets or sets error code.
        /// </summary>
        public string? ErrorCode { get; set; }
    }

    /// <summary>
    /// Response to a <c>POST /Plugins/Federation/PlaybackToken</c> request. See
    /// <see cref="RemoteServerClient.GetPlaybackTokenAsync"/>.
    /// </summary>
    public class PlaybackTokenResponse
    {
        /// <summary>Only the original file is available for this linked item.</summary>
        public bool LinkedOriginal { get; set; }

        public string? LinkedRevision { get; set; }

        /// <summary>Gets or sets the minted token.</summary>
        public string? Token { get; set; }

        /// <summary>Gets or sets when the token expires.</summary>
        public DateTime? ExpiresUtc { get; set; }

        /// <summary>Purpose echoed by newer peers for download-consent verification.</summary>
        public string? Purpose { get; set; }

        /// <summary>
        /// Whether this Playback token also opens the friend's remote-transcode
        /// gateway (<c>Peer/Play</c>). Absent (null) from older friends.
        /// </summary>
        public bool? RemoteTranscode { get; set; }

        /// <summary>
        /// Whether the friend's <c>DirectStream?download=true</c> names the file
        /// itself, so a viewer can be sent there directly. Absent from older friends.
        /// </summary>
        public bool? DeviceDownload { get; set; }

        /// <summary>
        /// Whether the friend's gateway shares a repeated segment request with the
        /// running one (0.0.193+), so starting its conversion early is safe.
        /// </summary>
        public bool? SharedSegments { get; set; }

        /// <summary>
        /// Whether the friend's gateway keeps each quality level of a converted
        /// title in its own conversion (0.0.208+), so this server may offer lower
        /// levels in the playlist. Older friends leave it unset: no levels are added.
        /// </summary>
        public bool? QualityLadder { get; set; }

        /// <summary>
        /// Whether this Playback token opens the friend's gateway for the title's
        /// subtitles and subtitle fonts even when the friend converts no video
        /// for us (0.0.219+). Older friends leave it unset.
        /// </summary>
        public bool? Subtitles { get; set; }

        /// <summary>
        /// Whether this Playback token opens the friend's gateway for a copy play
        /// (<see cref="Services.CopyPlay"/>): the title as a streaming playlist with
        /// picture and sound copied, served even when the friend converts nothing
        /// for us (0.0.223+). Older friends leave it unset.
        /// </summary>
        public bool? CopyPlay { get; set; }

        /// <summary>
        /// Whether the friend also re-encodes just the sound of a copy play when the
        /// device plays none of the file's tracks, copying the picture (set only when
        /// its admin allowed it). Older friends leave it unset.
        /// </summary>
        public bool? SoundOnly { get; set; }
    }

    internal sealed class DownloadTokenErrorResponse
    {
        public string? Error { get; set; }

        public int? RetryAfterSeconds { get; set; }
    }

    /// <summary>
    /// A friend's answer to a device-download request (see
    /// <see cref="RemoteServerClient.GetDeviceDownloadTokenAsync"/>).
    /// </summary>
    /// <param name="Token">The item- and viewer-scoped Download token; null when refused.</param>
    /// <param name="ExpiresUtc">When the token stops working.</param>
    /// <param name="FriendNamesFile">The friend names the file itself, so the viewer can go there directly.</param>
    /// <param name="Status">200, or the HTTP status to answer the viewer with.</param>
    /// <param name="Error">The friend's reason for refusing, safe to show the viewer.</param>
    /// <param name="RetryAfterSeconds">When the friend's download limit frees up.</param>
    public sealed record DeviceDownloadToken(
        string? Token,
        DateTime ExpiresUtc,
        bool FriendNamesFile,
        int Status,
        string? Error,
        int? RetryAfterSeconds)
    {
        /// <summary>A refusal.</summary>
        public static DeviceDownloadToken Refused(int status, string error, int? retryAfterSeconds)
            => new(null, DateTime.MinValue, false, status, error, retryAfterSeconds);
    }

    /// <summary>
    /// Response to a batched <c>POST /Plugins/Federation/PlaybackToken</c>
    /// cover-art mint (see <see cref="RemoteServerClient.GetImageTokensAsync"/>).
    /// </summary>
    public sealed class PlaybackTokenBatchResponse
    {
        /// <summary>Gets or sets the per-item tokens.</summary>
        public List<PlaybackTokenBatchEntry>? Tokens { get; set; }

        /// <summary>Gets or sets when the tokens expire.</summary>
        public DateTime? ExpiresUtc { get; set; }

        /// <summary>Purpose echoed by the peer (always Image for this shape).</summary>
        public string? Purpose { get; set; }
    }

    /// <summary>
    /// One entry in a <see cref="PlaybackTokenBatchResponse"/>.
    /// </summary>
    public sealed class PlaybackTokenBatchEntry
    {
        /// <summary>Gets or sets the requested item id.</summary>
        public string? ItemId { get; set; }

        /// <summary>Gets or sets the minted token (null when not visible).</summary>
        public string? Token { get; set; }
    }

    /// <summary>
    /// Response to a <c>GET /Plugins/Federation/Friends/List</c> request.
    /// </summary>
    public class FriendsListResponse
    {
        /// <summary>Gets or sets a value indicating whether the responding server allows friends-of-friends discovery.</summary>
        public bool? AllowsIntroductions { get; set; }

        /// <summary>Gets or sets the responding server's own friends.</summary>
        public List<FriendListEntry>? Friends { get; set; }
    }

    /// <summary>
    /// One entry in a <see cref="FriendsListResponse"/>.
    /// </summary>
    public class FriendListEntry
    {
        /// <summary>Gets or sets the friend's display name.</summary>
        public string? Name { get; set; }

        /// <summary>Gets or sets the friend's server address.</summary>
        public string? Url { get; set; }
    }

    /// <summary>
    /// System information.
    /// </summary>
    public class SystemInfo
    {
        /// <summary>
        /// Gets or sets the server name.
        /// </summary>
        public string? ServerName { get; set; }

        /// <summary>
        /// Gets or sets the version.
        /// </summary>
        public string? Version { get; set; }

        /// <summary>
        /// Gets or sets the operating system.
        /// </summary>
        public string? OperatingSystem { get; set; }

        /// <summary>
        /// Gets or sets the ID.
        /// </summary>
        public string? Id { get; set; }

        /// <summary>
        /// Gets or sets the friend's Federation plugin version (null before 0.0.150-ish).
        /// </summary>
        public string? FederationPluginVersion { get; set; }

        /// <summary>
        /// Gets or sets the direct link protocol the friend accepts (0 = none:
        /// older plugin, switched off, or no QUIC on that server).
        /// </summary>
        public int DirectLinkVersion { get; set; }
    }

    /// <summary>
    /// User DTO.
    /// </summary>
    public class UserDto
    {
        /// <summary>
        /// Gets or sets the user ID.
        /// </summary>
        public string? Id { get; set; }

        /// <summary>
        /// Gets or sets the user name.
        /// </summary>
        public string? Name { get; set; }

        /// <summary>
        /// Gets or sets whether the user has password.
        /// </summary>
        public bool HasPassword { get; set; }

        /// <summary>
        /// Gets or sets whether the user has configured password.
        /// </summary>
        public bool HasConfiguredPassword { get; set; }

        /// <summary>
        /// Gets or sets the user's access policy (library/playback restrictions).
        /// </summary>
        public UserPolicyDto? Policy { get; set; }

        /// <summary>
        /// Gets whether this user is an administrator on the remote server.
        /// </summary>
        public bool IsAdministrator => Policy?.IsAdministrator ?? false;
    }

    /// <summary>
    /// The subset of a remote user's policy federation cares about.
    /// </summary>
    public class UserPolicyDto
    {
        /// <summary>
        /// Gets or sets whether the user is an administrator.
        /// </summary>
        public bool IsAdministrator { get; set; }

        /// <summary>
        /// Gets or sets whether the user is allowed to play media at all. A user can
        /// have full browse access (so items sync fine) yet have this set to false,
        /// which fails only at playback time - "shows up but can't stream".
        /// </summary>
        public bool EnableMediaPlayback { get; set; } = true;
    }
}
