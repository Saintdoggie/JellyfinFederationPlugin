using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Owner side of the remote-transcode handoff: serves a friend's player the
    /// native Jellyfin HLS/stream/subtitle response for one of this server's
    /// items, by asking this server's own Jellyfin over loopback.
    /// </summary>
    /// <remarks>
    /// The friend's server still decides how to play (device profile, bitrate,
    /// tracks) and produces the native request; this server runs it, on its own
    /// GPU and its own copy of the file, and the bytes go straight to the player.
    /// Authorization (playback token, friend, item, current sharing) is checked by
    /// the caller on every request; this class only relays.
    /// <list type="bullet">
    /// <item>The internal relay key goes in the Authorization header only. Jellyfin
    /// copies the request <em>query</em> into playlist URIs, so a key there would
    /// end up in the player's hands.</item>
    /// <item>Playlists are rewritten so every URI is an absolute gateway URL on the
    /// same token (see <see cref="HlsPlaylistRewriter"/>), independent of how a
    /// player resolves relative URIs after a redirect.</item>
    /// <item>No retries: a transcode's bytes are not resumable the way a file's are,
    /// and splicing a retried response into a sent one corrupts the stream.</item>
    /// </list>
    /// </remarks>
    public sealed class FederationRemoteTranscodeGateway
    {
        private const int MaxPlaylistBytes = 8 * 1024 * 1024;

        /// <summary>Largest segment held in memory to share between a request and its retries.</summary>
        private static readonly int MaxSharedSegmentBytes = SegmentBudget(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
        private const int MaxSharedSegments = 2;
        private static readonly long MaxSharedSegmentTotalBytes = (long)MaxSharedSegments * MaxSharedSegmentBytes;

        // The runtime accounts for the container limit. Retain at most 1/64
        // per slot and leave space for temporary reads and the rest of Jellyfin.
        internal static int SegmentBudget(long availableBytes)
            => availableBytes <= 0 ? 4 * 1024 * 1024 : (int)Math.Min(96L * 1024 * 1024, availableBytes / 64);

        /// <summary>How long a delivered segment is kept for a player's retry of it.</summary>
        private static readonly TimeSpan SharedSegmentKeep = TimeSpan.FromMinutes(1);

        // Test seam for deterministic retention checks; production uses the real UTC clock.
        internal static Func<DateTime> SharedSegmentUtcNow { get; set; } = () => DateTime.UtcNow;

        /// <summary>How long a shared segment request may take (a slow 4K start included).</summary>
        private static readonly TimeSpan SharedSegmentTimeout = TimeSpan.FromMinutes(5);

        private static readonly ConcurrentDictionary<string, SharedFetch> SharedSegments = new(StringComparer.Ordinal);

        private static readonly HttpClient Loopback = new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = System.Net.DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            UseCookies = false
        })
        {
            // Segment requests legitimately wait for ffmpeg; cancellation (the
            // player going away) is what ends a request, not a clock.
            Timeout = Timeout.InfiniteTimeSpan
        };

        private static readonly string[] PassedRequestHeaders = { "Range", "If-Range", "If-None-Match", "If-Modified-Since" };

        private static readonly string[] PassedResponseHeaders =
        {
            "Content-Type", "Content-Length", "Content-Range", "Accept-Ranges", "ETag", "Last-Modified", "Content-Disposition"
        };

        // Jellyfin can leave the last partially written segment of a
        // stopped level on disk. When a viewer returns to a level, give
        // its encoder fresh output names without creating a new play session.
        private readonly System.Collections.Generic.Dictionary<(Guid Item, Guid? User, string Session),
            (int Level, string? Agent, DateTime Seen)> _levels = new();

        internal string? SegmentAgent(Guid item, Guid? user, string? session, int? rung)
        {
            var normal = rung.HasValue ? HlsQualityLadder.RungUserAgent(null, rung.Value) : null;
            if (session is not { Length: > 0 and <= 128 }) return normal;
            var key = (item, user, session);
            var now = DateTime.UtcNow;
            lock (_levels)
            {
                var level = rung ?? 0;
                if (_levels.TryGetValue(key, out var prior))
                {
                    if (prior.Level == level) normal = prior.Agent;
                    else normal = HlsQualityLadder.RungUserAgent("FederationSwitch/" + Guid.NewGuid().ToString("N"), level);
                }
                else if (_levels.Count >= 1024)
                {
                    foreach (var stale in _levels.OrderBy(kv => kv.Value.Seen).Take(128).ToArray())
                        _levels.Remove(stale.Key);
                }
                _levels[key] = (level, normal, now);
                return normal;
            }
        }

        private readonly ILogger<FederationRemoteTranscodeGateway> _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="FederationRemoteTranscodeGateway"/> class.
        /// </summary>
        public FederationRemoteTranscodeGateway(ILogger<FederationRemoteTranscodeGateway> logger)
        {
            _logger = logger;
        }

        /// <summary>
        /// The configured public base, or a hostless path when no public address is
        /// configured. Receivers put gateway paths on the friend's known address;
        /// request Host and forwarded headers are deliberately never trusted.
        /// </summary>
        public static string PublicGatewayBase(HttpRequest request)
        {
            var configured = PublicGatewayBase(Plugin.Instance?.Configuration?.ServerUrl);
            return configured.Length > 0 ? configured : HostlessGatewayBase(request.PathBase.Value);
        }

        internal static string HostlessGatewayBase(string? pathBase)
            => (pathBase ?? string.Empty).TrimEnd('/') + "/Plugins/Federation/Peer/Play/";

        internal static string PublicGatewayBase(string? configured)
        {
            return Uri.TryCreate(configured, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                && string.IsNullOrEmpty(uri.UserInfo)
                ? configured!.TrimEnd('/') + "/Plugins/Federation/Peer/Play/"
                : string.Empty;
        }

        /// <summary>Adds CORS headers: players fetch playlists/segments with XHR from another origin.</summary>
        public static void ApplyCors(HttpContext context)
        {
            var origin = context.Request.Headers["Origin"].ToString();
            var headers = context.Response.Headers;
            if (!string.IsNullOrEmpty(origin))
            {
                // Echoed (not "*") so a client configured to send credentials still
                // works; there are no cookies here, the token is in the path.
                headers["Access-Control-Allow-Origin"] = origin;
                headers["Access-Control-Allow-Credentials"] = "true";
                headers["Vary"] = "Origin";
            }
            else
            {
                headers["Access-Control-Allow-Origin"] = "*";
            }

            headers["Access-Control-Allow-Methods"] = "GET, HEAD, OPTIONS";
            headers["Access-Control-Allow-Headers"] = "Range, If-Range, Content-Type";
            headers["Access-Control-Expose-Headers"] = "Content-Length, Content-Range, Accept-Ranges";
            headers["Access-Control-Max-Age"] = "600";
        }

        internal static string NativeUrl(string loopbackBase, RemoteMediaPath path, string filteredQuery, Guid? internalUserId)
        {
            if (path.Kind == RemoteMediaKind.UniversalAudio && internalUserId.HasValue)
            {
                filteredQuery += (filteredQuery.Length == 0 ? "?" : "&") + $"UserId={internalUserId.Value:N}";
            }

            return $"{loopbackBase.TrimEnd('/')}/{path.ToNativePath(path.ItemId, path.MediaSourceId)}{filteredQuery}";
        }

        /// <summary>
        /// Relays one allowed native request to this server's Jellyfin and writes
        /// the (rewritten, for playlists) response.
        /// </summary>
        /// <param name="context">The friend's player request.</param>
        /// <param name="path">The parsed, allowed native path (ids of this server).</param>
        /// <param name="token">The playback token the URL carries, reused in rewritten URIs.</param>
        /// <param name="internalRelayKey">This server's internal relay key.</param>
        /// <param name="loopbackBase">This server's own loopback base URL.</param>
        /// <param name="cancellationToken">The player's request cancellation.</param>
        public async Task RelayAsync(
            HttpContext context,
            RemoteMediaPath path,
            string token,
            string internalRelayKey,
            string loopbackBase,
            Guid? internalUserId,
            CancellationToken cancellationToken,
            bool copyOnly = false,
            bool soundOnly = false)
        {
            var request = context.Request;
            var response = context.Response;

            // copyOnly: this server does not convert for the caller. The playlist
            // is still served, as a copy play that cannot start an encoder.
            var url = NativeUrl(loopbackBase, path, copyOnly ? CopyPlay.ForceCopy(request.Query, soundOnly) : RemoteMediaPath.FilterQuery(request.Query), internalUserId);
            var isHead = HttpMethods.IsHead(request.Method);

            // A lower quality level: Jellyfin hashes the User-Agent into the
            // conversion's output path, so this keeps each level in its own files.
            var rung = HlsQualityLadder.RungOf(request.Query);
            var rungAgent = path.Kind == RemoteMediaKind.HlsSegment && !isHead && !copyOnly
                ? SegmentAgent(path.ItemId, internalUserId, RemoteMediaPath.QueryValue(request.Query, "PlaySessionId"), rung)
                : rung.HasValue ? HlsQualityLadder.RungUserAgent(null, rung.Value) : null;

            if (path.Kind == RemoteMediaKind.HlsSegment && !isHead && !request.Headers.ContainsKey("Range"))
            {
                SharedSegment? shared;
                try
                {
                    shared = await GetSharedSegmentAsync(url, internalRelayKey, rungAgent).WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The player gave up waiting; the fetch carries on for its retry.
                    return;
                }

                if (shared != null)
                {
                    ApplyCors(context);
                    response.StatusCode = shared.Status;
                    if (shared.ContentType != null)
                    {
                        response.ContentType = shared.ContentType;
                    }

                    response.Headers.CacheControl = "private, no-store";
                    if (shared.Status >= 200 && shared.Status < 300)
                    {
                        response.ContentLength = shared.Body.Length;
                        await response.Body.WriteAsync(shared.Body, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        _logger.LogInformation("[Federation] Remote transcode: {Kind} for a friend answered HTTP {Status}", path.Kind, shared.Status);
                    }

                    return;
                }

                // Too large to share: relayed as a plain stream below (the
                // segment exists by now, so this does not restart anything).
            }

            using var upstreamRequest = new HttpRequestMessage(isHead ? HttpMethod.Head : HttpMethod.Get, url);
            upstreamRequest.Headers.Authorization = JellyfinAuthorization.Create(internalRelayKey);
            upstreamRequest.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            if (rungAgent != null)
            {
                upstreamRequest.Headers.TryAddWithoutValidation("User-Agent", rungAgent);
            }

            foreach (var header in PassedRequestHeaders)
            {
                if (request.Headers.TryGetValue(header, out var value))
                {
                    upstreamRequest.Headers.TryAddWithoutValidation(header, value.ToArray());
                }
            }

            HttpResponseMessage upstream;
            try
            {
                upstream = await Loopback.SendAsync(upstreamRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Federation] Remote transcode: this server's Jellyfin did not answer {Kind}", path.Kind);
                if (!response.HasStarted)
                {
                    response.StatusCode = StatusCodes.Status502BadGateway;
                }

                return;
            }

            using (upstream)
            {
                ApplyCors(context);
                response.StatusCode = (int)upstream.StatusCode;
                var contentType = upstream.Content.Headers.ContentType?.MediaType ?? string.Empty;
                var isPlaylist = upstream.IsSuccessStatusCode
                    && !isHead
                    && (path.Kind is RemoteMediaKind.HlsMaster or RemoteMediaKind.HlsVariant or RemoteMediaKind.SubtitlePlaylist
                        || contentType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase));

                if (!upstream.IsSuccessStatusCode)
                {
                    _logger.LogInformation(
                        "[Federation] Remote transcode: {Kind} for a friend answered HTTP {Status}",
                        path.Kind,
                        (int)upstream.StatusCode);
                }

                if (isPlaylist)
                {
                    var text = await ReadLimitedAsync(upstream, cancellationToken).ConfigureAwait(false);
                    if (text == null)
                    {
                        _logger.LogWarning("[Federation] Remote transcode: this server's {Kind} for a friend was too large to pass on", path.Kind);
                        response.StatusCode = StatusCodes.Status502BadGateway;
                        return;
                    }

                    var publicBase = PublicGatewayBase(request);
                    var gatewayBase = publicBase + Uri.EscapeDataString(token) + "/";
                    var rewritten = HlsPlaylistRewriter.Rewrite(text, "/" + path.ToNativePath(path.ItemId, path.MediaSourceId), (target, query) =>
                        target.ItemId == path.ItemId
                            ? gatewayBase + target.ToNativePath(target.ItemId, target.MediaSourceId) + RemoteMediaPath.FilterQuery(RemoteMediaPath.ParseQuery(query))
                            : null);
                    var bytes = HlsPlaylistTransfer.Encode(context, rewritten);
                    response.ContentType = string.IsNullOrEmpty(contentType) ? "application/vnd.apple.mpegurl" : contentType;
                    response.ContentLength = bytes.Length;
                    response.Headers.CacheControl = "private, no-store";
                    await response.Body.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                    return;
                }

                foreach (var header in PassedResponseHeaders)
                {
                    if (upstream.Headers.TryGetValues(header, out var values) || upstream.Content.Headers.TryGetValues(header, out values))
                    {
                        response.Headers[header] = values.ToArray();
                    }
                }

                response.Headers.CacheControl = "private, no-store";
                if (isHead)
                {
                    return;
                }

                try
                {
                    await using var body = await upstream.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    await body.CopyToAsync(response.Body, 256 * 1024, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The player went away (seek, stop): normal.
                }
                catch (IOException) when (cancellationToken.IsCancellationRequested)
                {
                    // Same, surfaced as a write failure.
                }
            }
        }

        /// <summary>
        /// One segment request to this server's Jellyfin, shared by every player
        /// request for the same URL while it runs (and for a minute after).
        /// Jellyfin restarts its converter whenever a segment is asked for before
        /// the converter has written any (a start, or a seek); a player that gives
        /// up after 20 s and asks again would restart it again, forever, whenever
        /// the first segment takes longer than that. Here the retry waits for the
        /// running request instead, and a player giving up does not cancel it.
        /// Null when the segment is too large to hold in memory.
        /// </summary>
        private Task<SharedSegment?> GetSharedSegmentAsync(string url, string internalRelayKey, string? userAgent)
        {
            var key = userAgent == null ? url : url + "\n" + userAgent;
            return ShareSegment(key, owner => FetchSegmentAsync(url, internalRelayKey, userAgent, key, owner));
        }

        internal Task<SharedSegment?> GetSharedSegmentAsync(string url, Func<Task<SharedSegment?>> fetch)
            => ShareSegment(url, _ => fetch());

        private static Task<SharedSegment?> ShareSegment(string url, Func<SharedFetch?, Task<SharedSegment?>> fetch)
        {
            SharedFetch? entry;
            lock (SegmentGate)
            {
                TrimSharedSegments();
                if (!SharedSegments.TryGetValue(url, out entry))
                {
                    // A TV retry must share the active conversion even after
                    // the previous two segments have filled the cache.
                    if (SharedSegments.Count >= MaxSharedSegments)
                    {
                        var oldest = SharedSegments.Where(pair => pair.Value.CompletedUtc.HasValue)
                            .OrderBy(pair => pair.Value.CompletedUtc).FirstOrDefault();
                        if (oldest.Key != null) SharedSegments.TryRemove(oldest);
                    }

                    if (SharedSegments.Count < MaxSharedSegments)
                    {
                        entry = new SharedFetch(self => new Lazy<Task<SharedSegment?>>(async () =>
                        {
                            try { return await fetch(self).ConfigureAwait(false); }
                            finally
                            {
                                lock (SegmentGate) self.CompletedUtc = SharedSegmentUtcNow();
                            }
                        }));
                        SharedSegments[url] = entry;
                    }
                }
            }

            // Never start network work inside the admission lock. When both
            // slots are active, preserve the existing uncached fallback.
            return entry == null ? fetch(null) : entry.Fetch.Value;
        }

        private static readonly object SegmentGate = new();

        private static void TrimSharedSegments()
        {
            var now = SharedSegmentUtcNow();
            foreach (var kv in SharedSegments)
            {
                if (kv.Value.CompletedUtc is { } completedUtc && now - completedUtc > SharedSegmentKeep)
                {
                    SharedSegments.TryRemove(kv);
                }
            }

            while (SharedSegments.Count > MaxSharedSegments || SharedSegments.Values.Sum(BytesOf) > MaxSharedSegmentTotalBytes)
            {
                var oldest = SharedSegments
                    .Where(kv => kv.Value.CompletedUtc != null)
                    .OrderBy(kv => kv.Value.CompletedUtc)
                    .FirstOrDefault();
                if (oldest.Key == null)
                {
                    return;
                }

                SharedSegments.TryRemove(oldest);
            }
        }

        private static long BytesOf(SharedFetch entry)
            => entry.Fetch.IsValueCreated && entry.Fetch.Value.Status == TaskStatus.RanToCompletion
                ? entry.Fetch.Value.Result?.Body.LongLength ?? 0
                : 0;

        private async Task<SharedSegment?> FetchSegmentAsync(string url, string internalRelayKey, string? userAgent, string cacheKey, SharedFetch? owner)
        {
            // With both slots busy, let the caller stream the response once.
            // Do not allocate additional full-segment buffers under load.
            if (owner == null) return null;
            await Task.Yield();
            try
            {
                using var timeout = new CancellationTokenSource(SharedSegmentTimeout);
                using var upstreamRequest = new HttpRequestMessage(HttpMethod.Get, url);
                upstreamRequest.Headers.Authorization = JellyfinAuthorization.Create(internalRelayKey);
                upstreamRequest.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
                if (userAgent != null)
                {
                    upstreamRequest.Headers.TryAddWithoutValidation("User-Agent", userAgent);
                }

                using var upstream = await Loopback.SendAsync(upstreamRequest, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                var contentType = upstream.Content.Headers.ContentType?.ToString();
                if (!upstream.IsSuccessStatusCode)
                {
                    Forget(cacheKey);
                    return new SharedSegment((int)upstream.StatusCode, contentType, Array.Empty<byte>());
                }

                if (upstream.Content.Headers.ContentLength > MaxSharedSegmentBytes)
                {
                    Forget(cacheKey);
                    return null;
                }

                await using var stream = await upstream.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var buffer = new MemoryStream();
                var chunk = new byte[256 * 1024];
                int read;
                while ((read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + read > MaxSharedSegmentBytes)
                    {
                        Forget(cacheKey);
                        return null;
                    }

                    buffer.Write(chunk, 0, read);
                }

                return new SharedSegment((int)upstream.StatusCode, contentType, buffer.ToArray());
            }
            catch (Exception ex)
            {
                Forget(cacheKey);
                _logger.LogWarning("[Federation] Remote transcode: this server's Jellyfin did not deliver a segment for a friend: {Error}", ex.GetType().Name);
                return new SharedSegment(StatusCodes.Status502BadGateway, null, Array.Empty<byte>());
            }

            // A failed attempt is not reused: the next request tries again.
            void Forget(string key)
            {
                if (owner != null) _ = ExpireAsync(key, owner);
            }

            static async Task ExpireAsync(string key, SharedFetch failed)
            {
                await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                lock (SegmentGate)
                {
                    if (SharedSegments.TryGetValue(key, out var current) && ReferenceEquals(current, failed))
                        SharedSegments.TryRemove(key, out _);
                }
            }
        }

        private static async Task<string?> ReadLimitedAsync(HttpResponseMessage upstream, CancellationToken cancellationToken)
        {
            if (upstream.Content.Headers.ContentLength > MaxPlaylistBytes)
            {
                return null;
            }

            await using var stream = await upstream.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxPlaylistBytes)
                {
                    return null;
                }

                buffer.Write(chunk, 0, read);
            }

            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }

        private sealed class SharedFetch
        {
            public SharedFetch(Func<SharedFetch, Lazy<Task<SharedSegment?>>> fetchFactory)
            {
                Fetch = fetchFactory(this);
            }

            public Lazy<Task<SharedSegment?>> Fetch { get; }

            public DateTime? CompletedUtc { get; set; }
        }

        internal sealed record SharedSegment(int Status, string? ContentType, byte[] Body);
    }
}
