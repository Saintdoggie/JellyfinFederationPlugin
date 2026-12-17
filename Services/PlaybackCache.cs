using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using static Jellyfin.Plugin.Federation.Services.PlaybackCacheProtocol;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>
/// Short-lived receiver-side playback memory. A block is charged one full MiB
/// even for a short range. Checked-out and filling blocks stay charged until
/// returned, including during cancellation, eviction and concurrent seeks.
/// </summary>
public sealed partial class PlaybackCache : IDisposable, IAsyncDisposable
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(45);
    private readonly FederationLibraryManager _manager;
    private readonly RemoteAccessControlService _access;
    private readonly WanBandwidthMonitor _network;
    private readonly IUserManager _users;
    private readonly ILibraryManager _library;
    private readonly TimeProvider _clock;
    internal IUserManager Users => _users;
    internal ILibraryManager Library => _library;
    internal TimeProvider Clock => _clock;
    private readonly ITimer _timer;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _gate = new();
    private readonly List<Block> _ready = new();
    private int _active, _allocated, _budget, _generation;
    private bool _disposed;

    public PlaybackCache(FederationLibraryManager manager, RemoteAccessControlService access, WanBandwidthMonitor network,
        IUserManager users, ILibraryManager library, TimeProvider? clock = null, MediaBrowser.Controller.Session.ISessionManager? sessions = null)
    {
        _manager = manager;
        _access = access;
        _network = network;
        _users = users;
        _library = library;
        _clock = clock ?? TimeProvider.System;
        Attach(sessions);
        var interval = TimeSpan.FromSeconds(5);
        _timer = _clock.CreateTimer(_ => Refresh(), null, interval, interval);
    }

    internal sealed record Block(string Key, string Revision, long Start, long Total, string Type, byte[] Bytes, long Created, Origin? Origin = null);

    private bool Expired(Block block) => _clock.GetElapsedTime(block.Created) >= Lifetime;

    private void Drop(Block block)
    {
        CryptographicOperations.ZeroMemory(block.Bytes);
        _allocated--;
    }

    internal void Refresh()
    {
        lock (_gate)
        {
            var budget = _disposed ? 0 : Plugin.Instance?.Configuration.PlaybackCacheMiB ?? 0;
            if (budget is not (4 or 8 or 16 or 32 or 64)) budget = 0;
            RefreshNext(budget != _budget || _disposed);
            if (budget != _budget)
            {
                _generation++;
                _budget = budget;
                foreach (var block in _ready) Drop(block);
                _ready.Clear();
            }
            for (var i = _ready.Count - 1; i >= 0; --i)
            {
                if (!Expired(_ready[i])) continue;
                Drop(_ready[i]);
                _ready.RemoveAt(i);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Refresh();
        }
        Detach();
        _timer.Dispose();
        _shutdown.Cancel();
        _shutdown.Dispose();
    }

    // Pin the caller and friend before the first grant lookup, not after a
    // slow mint. The same lifetime covers owner checks, reissues and writes.
    internal sealed class Scope(CancellationTokenSource lifetime, Func<bool> current, Func<HttpRequestMessage, Prepared?, Session?> begin) : IDisposable
    {
        internal Prepared? Warm { get; set; }
        internal string? PreparedUrl => Warm is { } w
            ? $"{w.Origin.Url}/Plugins/Federation/DirectStream/{w.Ask.Next:N}?token={w.Grant}" : null;
        internal bool RetirePreparation()
        {
            if (Warm == null) return false;
            Warm = null;
            return true;
        }
        internal CancellationToken Token => lifetime.Token;
        internal void Check()
        {
            Token.ThrowIfCancellationRequested();
            if (!current()) throw new RevokedException();
        }
        internal Session? Begin(HttpRequestMessage upstream) => begin(upstream, Warm);
        public void Dispose() => lifetime.Dispose();
    }

    internal Scope? Open(string serverId, Guid item, Guid viewer, HttpRequest request, CancellationToken token)
    {
        if (Plugin.Instance?.Configuration.PlaybackCacheMiB is not > 0 || viewer == Guid.Empty
            || request.Query.ContainsKey("linkedRevision") || request.Query.ContainsKey("mediaSourceId")
            || request.Query.ContainsKey("download") || request.Query.ContainsKey("auto")
            || PlaybackCacheProtocol.Range(request) is not { } range) return null;
        var server = _manager.GetServer(serverId);
        if (server == null || !DirectFriend(server)) return null;
        var url = RemoteServerClientFactory.EffectiveUrl(server);
        var credential = server.ApiKey;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var origin) || origin.Scheme is not ("https" or "http")
            || origin.UserInfo.Length != 0 || origin.Query.Length != 0 || origin.Fragment.Length != 0
            || FederationHttp.IsPairUrl(url)) return null;
        var pairing = BorrowedViewer.Link(server);
        var sig = request.Query["sig"].ToString();
        var viewerId = viewer.ToString("N");
        bool Supported(RemoteServer current) => current.StreamingMode == StreamingMode.Proxy
            && (current.WanCapMode == WanCapMode.Off || _network.IsConfirmedLocalNetwork(current))
            && (origin.Scheme == "https" || _network.IsConfirmedLocalNetwork(current))
            && _network.GetEffectiveCapMbps(current) == null;
        if (!Supported(server) || sig.Length == 0) return null;
        var local = _manager.Cache.TryGetLocalKeyForRemoteItem(serverId, item);
        if (local == null || _manager.Cache.GetEntryByKey(local)?.ItemType is not ("Movie" or "Episode")) return null;

        bool Current()
        {
            // Keep cache-specific checks in addition to the relay's viewer
            // guard. Lookup failures are not retryable transport stalls.
            try { return AllowedNow(); }
            catch (Exception) { throw new RevokedException(503); }
        }

        bool AllowedNow()
        {
            var current = _manager.GetServer(serverId);
            if (current == null || !DirectFriend(current) || !Supported(current) || credential != current.ApiKey
                || pairing != BorrowedViewer.Link(current) || url != RemoteServerClientFactory.EffectiveUrl(current)
                || !_manager.ValidateProxySignature(serverId, item, false, viewerId, sig)
                || FederationItemPersistenceService.AvailabilityOverride?.IsOffline(serverId) == true) return false;
            if (_manager.Cache.TryGetLocalKeyForRemoteItem(serverId, item) != local) return false;
            var entry = _manager.Cache.GetEntryByKey(local);
            if (entry == null || entry.ItemType is not ("Movie" or "Episode")
                || !entry.GetSourcesSnapshot().Any(s => s.ServerId == serverId && s.RemoteItemId == item && s.LinkedRevision == null)
                || !_access.IsAllowed(current, viewer, entry.MappingName, item)) return false;
            var user = _users.GetUserById(viewer);
            return user != null && user.Id == viewer && !user.HasPermission(PermissionKind.IsDisabled)
                && user.HasPermission(PermissionKind.EnableMediaPlayback)
                && FederationLibraryManager.GetFederationKey(_library.GetItemById<BaseItem>(_manager.ComputeItemId(entry), user)) == local;
        }

        if (!Current()) throw new RevokedException();
        CancellationTokenSource lifetime;
        lock (_gate)
        {
            Refresh();
            if (_budget == 0) return null;
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, request.HttpContext.RequestAborted, _shutdown.Token);
        }

        var scope = new Scope(lifetime, Current, Begin);
        if (PlaybackCacheEpisodes.Eligible(server) && origin.Scheme == "https")
            scope.Warm = TakePrepared(serverId, pairing, url, viewer, item, local);

        Session? Begin(HttpRequestMessage upstream, Prepared? prepared)
        {
            var grant = PeerPlaybackGrants.TokenFromDirectPath(upstream.RequestUri?.OriginalString);
            if (string.IsNullOrEmpty(grant) || grant.Length > 256 || upstream.RequestUri is not { } target
                || target.OriginalString != $"{url}/Plugins/Federation/DirectStream/{item:N}?token={Uri.EscapeDataString(grant)}"
                || !target.AbsolutePath.EndsWith($"/Plugins/Federation/DirectStream/{item:N}", StringComparison.Ordinal)) return null;
            var key = Digest($"{pairing}\n{url}\n{viewerId}\n{item:N}\n{grant}");
            lock (_gate)
            {
                Refresh();
                if (prepared is { } warm)
                {
                    if (_budget == 0 || _active >= 2 || !PlaybackCacheEpisodes.Eligible(server) || warm.Grant != grant
                        || warm.Origin.Epoch != _epoch || HasLinkedGrant(warm.Origin, item) || _clock.GetElapsedTime(warm.Created) >= Lifetime) return null;
                    upstream.Headers.Add(PlaybackCacheEpisodes.UseHeader, warm.Revision);
                }
                if (_budget == 0 || _active >= 2) return null;
                var block = _ready.LastOrDefault(b => b.Key == key && range.From >= b.Start && range.From < b.Total
                    && (range.To ?? b.Total - 1) < b.Start + b.Bytes.Length);
                upstream.Headers.Add(RemoteServerClient.RemoteUserIdHeader, viewerId);
                var session = new Session(this, key, range, Current, block, upstream, credential, lifetime.Token);
                if (origin.Scheme == "https" && PlaybackCacheEpisodes.Eligible(server)
                    && request.Query["PlaySessionId"].ToString() is { Length: <= 128 } play)
                    session.PlayingOrigin = new(serverId, pairing, url, viewer, item, local, sig, grant, _epoch, play);
                if (block != null) _ready.Remove(block);
                _active++;
                if (_active >= 2) _ = _preparing?.CancelAsync();
                return session;
            }
        }

        return scope;
    }

    internal sealed class RevokedException(int status = 403) : Exception
    {
        internal int Status { get; } = status;
    }

    // A short read may restart only on the same authorized representation.
    // Retain the scope for this request, not the previous block or producer.
    internal sealed class ResumeGuard(string revision, string type, long total, string viewer, string credential, Func<bool> current)
    {
        internal void Prepare(HttpRequestMessage request)
        {
            if (!current()) throw new RevokedException();
            request.Headers.Add(RemoteServerClient.RemoteUserIdHeader, viewer);
            request.Headers.Add(FederationTokenAuth.Header, credential);
            request.Headers.Add(RequestHeader, "1");
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        }

        internal void Confirm(HttpRequestMessage request, HttpResponseMessage answer)
        {
            if (!current()) throw new RevokedException();
            if (!ExactResponse(request.Headers.Range?.Ranges.SingleOrDefault(), answer)
                || answer.Content.Headers.ContentType?.MediaType != type || answer.Content.Headers.ContentRange?.Length != total
                || !answer.Headers.TryGetValues(RevisionHeader, out var values) || string.Join(",", values) != revision)
                throw new RevokedException(503);
        }
    }

    internal sealed class Session : IAsyncDisposable
    {
        internal Origin? PlayingOrigin { get; set; }
        private readonly PlaybackCache _cache;
        private readonly string _key;
        private readonly int _generation;
        private readonly RangeItemHeaderValue _range;
        private readonly Func<bool> _current;
        private readonly CancellationTokenSource _stop;
        private readonly string? _proof;
        private Block? _candidate;
        private ReadOnlyMemory<byte> _slice;
        private string? _revision, _type;
        private long _position, _end, _total, _lastCheck;
        private Block? _filling;
        private int _consumed, _available;
        private bool _finished;
        private Task? _producer;
        private readonly Channel<bool> _ready = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true, SingleWriter = true
        });

        internal Session(PlaybackCache cache, string key, RangeItemHeaderValue range, Func<bool> current,
            Block? candidate, HttpRequestMessage request, string credential, CancellationToken token)
        {
            _cache = cache;
            _generation = cache._generation;
            _key = key;
            _range = range;
            _current = current;
            _candidate = candidate;
            var offer = "1";
            if (candidate != null)
            {
                var start = range.From!.Value;
                var end = range.To ?? candidate.Total - 1;
                _slice = candidate.Bytes.AsMemory((int)(start - candidate.Start), (int)(end - start + 1));
                offer = Challenge(candidate.Revision, _slice.Span);
                _proof = Proof(credential, offer, start, end, candidate.Total);
            }
            request.Headers.Add(FederationTokenAuth.Header, credential);
            request.Headers.Add(RequestHeader, offer);
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        }

        private bool Live => _generation == _cache._generation && !_stop.IsCancellationRequested;

        private void Return(Block block, bool keep)
        {
            lock (_cache._gate)
            {
                _cache.Refresh();
                if (keep && Live && !_cache.Expired(block)) _cache._ready.Add(block);
                else _cache.Drop(block);
            }
        }

        // A stale optimization must fall back before committing player headers.
        internal bool Confirms(Prepared warm, HttpResponseMessage reply)
        {
            if (!PlaybackCacheEpisodes.Enabled || warm.Origin.Epoch != Volatile.Read(ref _cache._epoch)
                || _cache._clock.GetElapsedTime(warm.Created) >= Lifetime) return false;
            if (reply.StatusCode == HttpStatusCode.NoContent) return _candidate?.Revision == warm.Revision;
            return ExactResponse(_range, reply) && reply.Headers.TryGetValues(RevisionHeader, out var values)
                && string.Join(",", values) == warm.Revision;
        }

        // A 200/206 is a normal new play, never merged with held data. A 204
        // must answer this exact random challenge, not merely be a successful HEAD.
        internal async Task<bool> AcceptAsync(HttpResponseMessage upstream, HttpResponse response, CancellationToken token)
        {
            if (upstream.StatusCode == HttpStatusCode.NoContent)
            {
                if (_candidate == null || !upstream.Headers.TryGetValues(ProofHeader, out var headers)
                    || !FederationTokenAuth.FixedTimeEquals(string.Join(",", headers), _proof!))
                { response.StatusCode = 503; return true; }
                if (!_current()) { response.StatusCode = 403; return true; }
                lock (_cache._gate)
                {
                    _cache.Refresh();
                    if (!Live || _cache.Expired(_candidate)) { response.StatusCode = 503; return true; }
                }
                token.ThrowIfCancellationRequested();
                await WriteAsync(response, _slice, _range.From!.Value, _candidate.Total, _candidate.Type, token).ConfigureAwait(false);
                _slice = default;
                Return(_candidate, true);
                _candidate = null;
                return true;
            }
            _slice = default;
            if (_candidate != null) { Return(_candidate, false); _candidate = null; }
            if (!_current()) { response.StatusCode = 403; return true; }
            // Older peers do not negotiate a revision and use the ordinary relay.
            // An explicit offer, however, must describe exactly the requested bytes.
            if (!upstream.Headers.TryGetValues(RevisionHeader, out var values)) return false;
            var revision = string.Join(",", values);
            if (!Hex(revision) || !ExactResponse(_range, upstream)) throw new RevokedException(503);
            var bounds = upstream.Content.Headers.ContentRange!;
            _lastCheck = _cache._clock.GetTimestamp();
            if (PlayingOrigin is { } playing)
            {
                var consent = upstream.Headers.TryGetValues(PlaybackCacheEpisodes.OfferHeader, out var offers) ? string.Join(",", offers) : null;
                PlayingOrigin = _cache._manager.GetServer(playing.Server) is { } peer
                    && PlaybackCacheEpisodes.HasConsent(peer.ApiKey, revision, consent) ? playing with { Consent = consent! } : null;
            }
            _revision = revision;
            _type = upstream.Content.Headers.ContentType!.MediaType!;
            _position = bounds.From!.Value;
            _end = bounds.To!.Value;
            _total = bounds.Length!.Value;
            return false;
        }

        internal ResumeGuard? Pin(HttpRequestMessage request) => _revision == null ? null : new(_revision, _type!, _total,
            request.Headers.GetValues(RemoteServerClient.RemoteUserIdHeader).Single(),
            request.Headers.GetValues(FederationTokenAuth.Header).Single(), _current);

        internal bool Reading => _revision != null;

        private bool Reserve()
        {
            lock (_cache._gate)
            {
                _cache.Refresh();
                if (!Live) return false;
                var size = Math.Min(BlockSize, _end - _position + 1);
                byte[]? reuse = null;
                if (_cache._allocated >= _cache._budget && _cache._ready.Count > 0)
                {
                    // Recycle only an unpinned, cleared victim. Never let a pool
                    // round up the charge or retain unused media after expiry.
                    var victim = _cache._ready[0];
                    _cache._ready.RemoveAt(0);
                    _cache.Drop(victim);
                    if (victim.Bytes.Length == size) reuse = victim.Bytes;
                }
                if (_cache._allocated >= _cache._budget) return false;
                _filling = new Block(_key, _revision!, _position, _total, _type!,
                    reuse ?? new byte[size], _cache._clock.GetTimestamp(), PlayingOrigin);
                _cache._allocated++;
                _consumed = _available = 0;
                _finished = false;
                return true;
            }
        }

        // Only ever read the already-authorized response, never open a second
        // stream. The producer fills at most one charged block ahead of the
        // consumer and publishes even a short first read immediately.
        private async Task FillAsync(Stream input, byte[] bytes)
        {
            try
            {
                var filled = 0;
                while (filled < bytes.Length && _generation == Volatile.Read(ref _cache._generation))
                {
                    _stop.CancelAfter(TimeSpan.FromSeconds(20));
                    var count = await input.ReadAsync(bytes.AsMemory(filled, Math.Min(65536, bytes.Length - filled)), _stop.Token).ConfigureAwait(false);
                    _stop.CancelAfter(Timeout.InfiniteTimeSpan);
                    if (count == 0) break;
                    filled += count;
                    Volatile.Write(ref _available, filled);
                    _ready.Writer.TryWrite(true);
                }
            }
            finally
            {
                Volatile.Write(ref _finished, true);
                _ready.Writer.TryWrite(true);
            }
        }

        internal async Task<int> ReadAsync(Stream input, Memory<byte> output, CancellationToken token)
        {
            if (_position > _end) return 0;
            if (_producer == null)
            {
                if (!Reserve()) return await ReadRemainingAsync(input, output, token).ConfigureAwait(false);
                _producer = Task.Run(() => FillAsync(input, _filling!.Bytes));
            }
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var finished = Volatile.Read(ref _finished);
                var count = Math.Min(output.Length, Volatile.Read(ref _available) - _consumed);
                if (count > 0)
                {
                    // Re-read account, mapping and peer policy after slow reads
                    // without a library query for every packet of a long movie.
                    if (_cache._clock.GetElapsedTime(_lastCheck) >= TimeSpan.FromSeconds(5))
                    {
                        if (!_current()) throw new RevokedException();
                        _lastCheck = _cache._clock.GetTimestamp();
                    }
                    _filling!.Bytes.AsMemory(_consumed, count).CopyTo(output);
                    _consumed += count;
                    _position += count;
                    if (_consumed == _filling.Bytes.Length)
                    {
                        await _producer.ConfigureAwait(false);
                        Return(_filling, true);
                        _producer = null;
                        _filling = null;
                    }
                    return count;
                }
                if (finished)
                {
                    // Preserve upstream failures for the ordinary relay's bounded
                    // retry. A settings change instead drains into normal playback.
                    await _producer.ConfigureAwait(false);
                    Return(_filling!, false);
                    _filling = null;
                    _producer = null;
                    return Live ? 0 : await ReadRemainingAsync(input, output, token).ConfigureAwait(false);
                }
                await _ready.Reader.ReadAsync(token).ConfigureAwait(false);
            }
        }

        // Opting out stops the producer, not the active play or its range bound.
        private async Task<int> ReadRemainingAsync(Stream input, Memory<byte> output, CancellationToken token)
        {
            var length = (int)Math.Min(output.Length, _end - _position + 1);
            var read = await input.ReadAsync(output[..length], token).ConfigureAwait(false);
            _position += read;
            return read;
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            if (_producer != null)
            {
                try { await _producer.ConfigureAwait(false); } catch (Exception) { }
            }
            if (_candidate != null) Return(_candidate, false);
            if (_filling != null) Return(_filling, false);
            _stop.Dispose();
            lock (_cache._gate) _cache._active--;
        }
    }
}
