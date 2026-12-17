using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using static Jellyfin.Plugin.Federation.Services.PlaybackCacheEpisodes;
using static Jellyfin.Plugin.Federation.Services.PlaybackCacheProtocol;

namespace Jellyfin.Plugin.Federation.Services;

public sealed partial class PlaybackCache
{
    // A completed, signed proxy block, never a progress event by itself, is
    // evidence of the chosen owner, viewer and original. No HTTP context kept.
    internal sealed record Origin(string Server, string Pair, string Url, Guid Viewer, Guid Item, string Local,
        string Signature, string Grant, int Epoch, string Play, string Consent = "");
    internal sealed record Prepared(Origin Origin, PlaybackCacheNextRequest Ask, string Local, string Grant, string Revision, long Created);
    private sealed record Playing(SessionInfo Session, string Play, string Source, Guid Item, Guid Viewer, long Runtime);
    private ISessionManager? _sessions;
    private CancellationTokenSource? _preparing;
    private Playing? _playing;
    private Prepared? _prepared;
    private long? _lastAttempt;
    private int _epoch;
    private bool _enabled;
    private Task _preparation = Task.CompletedTask;
    internal Task Preparation { get { lock (_gate) return _preparation; } }

    private void Attach(ISessionManager? sessions)
    {
        if (sessions == null) return;
        _sessions = sessions;
        sessions.PlaybackProgress += OnProgress;
        sessions.PlaybackStart += OnStart;
        sessions.PlaybackStopped += OnStop;
    }

    private void Detach()
    {
        if (_sessions == null) return;
        _sessions.PlaybackProgress -= OnProgress;
        _sessions.PlaybackStart -= OnStart;
        _sessions.PlaybackStopped -= OnStop;
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await Preparation.ConfigureAwait(false);
    }

    private void RefreshNext(bool clear)
    {
        if (clear || _enabled != Enabled)
        {
            _enabled = Enabled;
            _epoch++;
            _prepared = null;
            _ = _preparing?.CancelAsync();
        }
        if (_prepared != null && _clock.GetElapsedTime(_prepared.Created) >= Lifetime) _prepared = null;
    }

    private void CancelSession(SessionInfo? session)
    {
        lock (_gate)
            if (_playing != null && _playing.Session.Id == session?.Id) _ = _preparing?.CancelAsync();
    }

    private void OnStart(object? sender, PlaybackProgressEventArgs e) => CancelSession(e.Session);
    private void OnStop(object? sender, PlaybackStopEventArgs e) => CancelSession(e.Session);

    private static bool NearEnd(long? position, long length) => length >= TimeSpan.FromMinutes(3).Ticks
        && position is > 0 && position < length && length - position <= Math.Min(length / 20, TimeSpan.FromSeconds(35).Ticks);

    private bool Active(Playing play)
    {
        var session = play.Session;
        if (session.UserId != play.Viewer || session.NowPlayingItem?.Id != play.Item || session.NowPlayingItem.RunTimeTicks != play.Runtime
            || string.IsNullOrWhiteSpace(session.DeviceId) || session.DeviceId.StartsWith(FederationRemoteViewerService.DeviceIdPrefix, StringComparison.Ordinal)
            || session.PlayState is not { IsPaused: false } state || state.MediaSourceId != play.Source
            || state.PlayMethod == MediaBrowser.Model.Session.PlayMethod.Transcode || !NearEnd(state.PositionTicks, play.Runtime)
            || FederationPlaybackRoutes.Get(play.Play) is not (null or FederatedRoute.Relay)) return false;

        // Jellyfin's inner proxy request need not carry a play-session id.
        // Never attribute a block to one of several possible devices.
        var matching = _sessions!.Sessions.Where(s => s.UserId == play.Viewer && s.NowPlayingItem?.Id == play.Item).Take(2).ToArray();
        return matching.Length == 1 && ReferenceEquals(matching[0], session);
    }

    private void OnProgress(object? sender, PlaybackProgressEventArgs e)
    {
        try
        {
            if (!Enabled || e.Session == null) return;
            if (e.IsPaused || e.Session.UserId == Guid.Empty || string.IsNullOrEmpty(e.Session.Id)
                || string.IsNullOrWhiteSpace(e.PlaySessionId) || e.PlaySessionId.Length > 128 || !Guid.TryParse(e.MediaSourceId, out _)
                || e.Item is not Episode item || item.RunTimeTicks is not long length || !NearEnd(e.PlaybackPositionTicks, length)
                || FederationLibraryManager.GetFederationKey(item) is not { } key)
            { CancelSession(e.Session); return; }
            var play = new Playing(e.Session, e.PlaySessionId, e.MediaSourceId, item.Id, e.Session.UserId, length);
            if (!Active(play)) { CancelSession(e.Session); return; }
            lock (_gate)
            {
                if (_playing != null && _playing.Session.Id == play.Session.Id && _playing != play) _ = _preparing?.CancelAsync();
                if (_disposed || _active >= 2 || _preparing != null || _prepared != null
                    || (_lastAttempt is long last && _clock.GetElapsedTime(last) < Lifetime)) return;
                var recent = _ready.LastOrDefault(b => b.Origin is { } o && o.Local == key && o.Viewer == play.Viewer && !Expired(b));
                if (recent?.Origin is not { } origin || origin.Epoch != _epoch || (origin.Play.Length != 0 && origin.Play != play.Play)) return;
                _lastAttempt = _clock.GetTimestamp();
                var stop = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                stop.CancelAfter(TimeSpan.FromSeconds(3));
                _preparing = stop;
                _playing = play;
                var revision = recent.Revision;
                _preparation = Task.Run(() => PrepareAsync(play, origin, revision, stop));
            }
        }
        catch (Exception) { /* A failed optional hint never fails a progress event. */ }
    }

    private RemoteServer? Peer(Origin origin)
    {
        var peer = _manager.GetServer(origin.Server);
        if (origin.Epoch != Volatile.Read(ref _epoch) || !Eligible(peer) || peer!.StreamingMode != StreamingMode.Proxy || BorrowedViewer.Link(peer) != origin.Pair
            || RemoteServerClientFactory.EffectiveUrl(peer) != origin.Url || !origin.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || FlexPrivacy.IsPrivateHost(origin.Url, Plugin.Instance?.Configuration.RemoteServers)
            || (peer.WanCapMode != WanCapMode.Off && !_network.IsConfirmedLocalNetwork(peer)) || _network.GetEffectiveCapMbps(peer) != null
            || FederationItemPersistenceService.AvailabilityOverride?.IsOffline(origin.Server) == true
            || !_manager.ValidateProxySignature(origin.Server, origin.Item, false, origin.Viewer.ToString("N"), origin.Signature)) return null;
        return peer;
    }

    private static FederatedSource? Only(FederatedCacheEntry? entry, string kind, string server)
        => entry?.ItemType == kind && entry.GetSourcesSnapshot() is [{ LinkedRevision: null } source]
            && source.ServerId == server && source.RemoteItemId != Guid.Empty && entry.GetNativeId(source) == null ? source : null;

    private static bool HasLinkedGrant(Origin origin, Guid next)
    {
        var viewer = origin.Viewer.ToString("N");
        return RemoteServerClient.IsLinkedOriginal(origin.Server, origin.Item.ToString("N"), viewer)
            || RemoteServerClient.IsLinkedOriginal(origin.Server, next.ToString("N"), viewer);
    }

    private (PlaybackCacheNextRequest Request, string Local)? Resolve(Playing play, Origin origin, string revision, string nonce)
    {
        var peer = Peer(origin);
        if (peer == null || !Active(play)) return null;
        Jellyfin.Database.Implementations.Entities.User? AuthorizedViewer() =>
            _users.GetUserById(play.Viewer) is { } viewer && viewer.Id == play.Viewer
            && !viewer.HasPermission(PermissionKind.IsDisabled) && viewer.HasPermission(PermissionKind.EnableMediaPlayback) ? viewer : null;
        if (AuthorizedViewer() is not { } user) return null;
        var catalog = _manager.Cache;
        var now = catalog.GetEntryByKey(origin.Local);
        if (now?.ParentKey == null || _manager.ComputeItemId(now) != play.Item
            || Only(now, "Episode", origin.Server) is not { } source || source.RemoteItemId != origin.Item
            || catalog.TryGetLocalKeyForRemoteItem(origin.Server, origin.Item) != now.Key
            || (play.Source != play.Item.ToString("N") && play.Source != FederationMediaSourceProvider.BuildSourceId(source))
            || (ViewerCopyBinding.Shared.Find(play.Viewer, play.Session.DeviceId, play.Item) is { } bound
                && (bound.CopyKey != SourceCandidateFactory.Key(source) || bound.RemoteMediaSourceId != null))
            || !_access.IsAllowed(peer, play.Viewer, now.MappingName, origin.Item)
            || _library.GetItemById<BaseItem>(play.Item, user) is not Episode item || item.Id != play.Item
            || item.RunTimeTicks != play.Runtime || FederationLibraryManager.GetFederationKey(item) != now.Key
            || item.IndexNumber != now.Metadata.IndexNumber || item.ParentIndexNumber != now.Metadata.ParentIndexNumber) return null;
        var season = catalog.GetEntryByKey(now.ParentKey);
        if (season?.ParentKey == null || Only(season, "Season", origin.Server) is not { } seasonSource
            || _manager.ComputeItemId(season) != item.SeasonId || season.Metadata.IndexNumber != item.ParentIndexNumber) return null;
        var series = catalog.GetEntryByKey(season.ParentKey);
        if (series == null || Only(series, "Series", origin.Server) is not { } show || _manager.ComputeItemId(series) != item.SeriesId
            || Next(_library, item) is not { } next || FederationLibraryManager.GetFederationKey(next) is not { } key
            || catalog.GetEntryByKey(key) is not { } entry || entry.ParentKey != now.ParentKey || entry.MappingName != now.MappingName
            || entry.Metadata.IndexNumber != next.IndexNumber || entry.Metadata.ParentIndexNumber != next.ParentIndexNumber
            || Only(entry, "Episode", origin.Server) is not { } target || target.RemoteItemId == origin.Item
            || catalog.TryGetLocalKeyForRemoteItem(origin.Server, target.RemoteItemId) != key || _manager.ComputeItemId(entry) != next.Id
            || !_access.IsAllowed(peer, play.Viewer, entry.MappingName, target.RemoteItemId)
            || FederationLibraryManager.GetFederationKey(_library.GetItemById<BaseItem>(next.Id, user)) != key) return null;
        if (HasLinkedGrant(origin, target.RemoteItemId) || AuthorizedViewer() == null || Peer(origin) is not { } current
            || !_access.IsAllowed(current, play.Viewer, now.MappingName, origin.Item)
            || !_access.IsAllowed(current, play.Viewer, entry.MappingName, target.RemoteItemId)) return null;
        return (new(origin.Item, target.RemoteItemId, show.RemoteItemId, seasonSource.RemoteItemId,
            item.ParentIndexNumber!.Value, item.IndexNumber!.Value, revision, origin.Consent, nonce), key);
    }

    private async Task PrepareAsync(Playing play, Origin origin, string revision, CancellationTokenSource stop)
    {
        try
        {
            var nonce = FederationTokenAuth.GenerateToken();
            if (stop.IsCancellationRequested || Resolve(play, origin, revision, nonce) is not { } plan
                || Peer(origin) is not { } peer || !Active(play)) return;
            var key = peer.ApiKey;
            using var req = new HttpRequestMessage(HttpMethod.Post, origin.Url + PlaybackCacheEpisodes.Path)
            {
                Content = JsonContent.Create(plan.Request)
            };
            req.Headers.Add(FederationTokenAuth.Header, key);
            req.Headers.Add(RemoteServerClient.RemoteUserIdHeader, play.Viewer.ToString("N"));
            req.Headers.Add(CurrentHeader, origin.Grant);
            req.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true, NoCache = true };
            stop.Token.ThrowIfCancellationRequested();
            using var answer = await FederationStreamHandler.ProxyHttpClient.SendAsync(req,
                HttpCompletionOption.ResponseHeadersRead, stop.Token).ConfigureAwait(false);
            string Header(string name) => answer.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : string.Empty;
            var grant = Header(GrantHeader);
            var next = Header(RevisionHeader);
            if (answer.StatusCode != HttpStatusCode.NoContent || !Hex(next) || grant.Length is not (48 or 64)
                || !grant.All(char.IsAsciiHexDigitUpper) || !FederationTokenAuth.FixedTimeEquals(Header(ProofHeader),
                    Receipt(key, plan.Request, play.Viewer, next, grant)) || stop.IsCancellationRequested
                || Resolve(play, origin, revision, nonce) != plan || !Active(play) || Peer(origin) == null) return;
            lock (_gate)
            {
                if (!_disposed && _active < 2 && !stop.IsCancellationRequested && Enabled)
                    _prepared = new(origin, plan.Request, plan.Local, grant, next, _clock.GetTimestamp());
            }
        }
        catch (Exception) { /* Never retry speculation or log a peer URL, response or credential. */ }
        finally
        {
            lock (_gate) { _preparing = null; _playing = null; }
            stop.Dispose();
        }
    }

    private Prepared? TakePrepared(string server, string pair, string url, Guid viewer, Guid item, string local)
    {
        Prepared held;
        lock (_gate)
        {
            if (_prepared is not { } candidate || _active >= 2 || candidate.Origin.Viewer != viewer || candidate.Origin.Server != server
                || candidate.Origin.Pair != pair || candidate.Origin.Url != url || candidate.Ask.Next != item || candidate.Local != local) return null;
            held = candidate;
            _prepared = null;
        }
        try
        {
            var catalog = _manager.Cache;
            var entry = catalog.GetEntryByKey(local);
            var previous = catalog.GetEntryByKey(held.Origin.Local);
            if (HasLinkedGrant(held.Origin, item) || entry?.ParentKey == null || previous?.ParentKey != entry.ParentKey
                || Only(entry, "Episode", server)?.RemoteItemId != item || Only(previous, "Episode", server)?.RemoteItemId != held.Ask.Current
                || entry.Metadata.IndexNumber != held.Ask.EpisodeNumber + 1 || entry.Metadata.ParentIndexNumber != held.Ask.SeasonNumber
                || catalog.GetEntryByKey(entry.ParentKey) is not { ParentKey: { } series } season
                || Only(season, "Season", server)?.RemoteItemId != held.Ask.Season
                || Only(catalog.GetEntryByKey(series), "Series", server)?.RemoteItemId != held.Ask.Series || Peer(held.Origin) == null) return null;
            return held;
        }
        catch (Exception) { return null; } // Discard the hint; normal grant authorization still applies.
    }
}
