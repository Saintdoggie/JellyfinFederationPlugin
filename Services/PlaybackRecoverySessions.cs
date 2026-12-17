using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.Federation.Services;

internal static class PlaybackRecoveryRegistration
{
    internal static void AddPlaybackRecovery(this IServiceCollection services)
    {
        services.AddSingleton<PlaybackRecoverySessions>();
        services.AddHostedService(sp => sp.GetRequiredService<PlaybackRecoverySessions>());
    }
}

/// <summary>Short-lived proof of the original play. No URI, secret, viewer name or
/// inferred position. Never look up the origin by today's copy ranking.</summary>
public sealed class PlaybackRecoverySessions(ISessionManager sessions, FederationLibraryManager manager,
    RemoteTranscodeHandoffs handoffs) : IHostedService
{
    private readonly Dictionary<(Guid Viewer, string Device), Play> _playing = new();
    private readonly object _gate = new();
    internal Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    internal sealed record Offer(PlaybackRecoveryRequest Request, PlaybackRecoveryPlan Plan,
        string Pairing, PlaybackRecoveryIdentity Identity, DateTime Until);

    internal sealed record Play(Guid Item, string Session, string Key, string Copy, string Pairing,
        PlaybackRecoveryIdentity Identity, string Tracks, string? PlaylistOwner)
    {
        public DateTime Until;
        public DateTime Next;
        public bool Pending;
        public Offer? Offered;
    }

    internal static string TrackStamp(FederatedSource source) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        System.Text.Json.JsonSerializer.Serialize(source.MediaStreams?.Select(s => new
            { s.Type, s.Index, s.Title, s.Language, s.IsForced, s.IsHearingImpaired, s.IsDefault })))));

    internal static string Pairing(RemoteServer server) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        System.Text.Json.JsonSerializer.Serialize(new[] { server.Id, server.FederationId, server.Url, server.ApiKey, server.IssuedApiKey }))));

    public Task StartAsync(CancellationToken cancellationToken)
    {
        sessions.PlaybackStart += Start;
        sessions.PlaybackProgress += Progress;
        sessions.PlaybackStopped += Stop;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        sessions.PlaybackStart -= Start;
        sessions.PlaybackProgress -= Progress;
        sessions.PlaybackStopped -= Stop;
        lock (_gate) _playing.Clear();
        return Task.CompletedTask;
    }

    private void Start(object? sender, PlaybackProgressEventArgs e)
    {
        try
        {
            var session = e.Session;
            if (session == null || session.UserId == Guid.Empty || string.IsNullOrEmpty(session.DeviceId)) return;
            var scope = (session.UserId, session.DeviceId);
            lock (_gate) _playing.Remove(scope);
            if (e.Item == null || e.PlaySessionId is not { Length: > 0 and <= 128 }
                || !Guid.TryParse(e.MediaSourceId, out var selector) || selector != e.Item.Id
                || FederationLibraryManager.GetFederationKey(e.Item) is not { } key
                || manager.Cache.GetEntryByKey(key) is not { } entry) return;
            var sources = entry.GetSourcesSnapshot();
            if (sources.Length < 2) return;
            var bound = ViewerCopyBinding.Shared.Find(session.UserId, session.DeviceId, e.Item.Id);
            var source = bound.HasValue
                ? sources.FirstOrDefault(s => SourceCandidateFactory.Key(s) == bound.Value.CopyKey && bound.Value.RemoteMediaSourceId == null)
                : sources.FirstOrDefault(s => !string.IsNullOrEmpty(e.Item.Path)
                    && manager.IsStoredStaticPathCurrent(e.Item.Path, manager.BuildStaticPath(entry, s), TimeSpan.Zero));
            if (source?.RecoveryIdentity == null || source.LinkedRevision != null
                || manager.GetServer(source.ServerId) is not { Kind: ServerKind.Jellyfin, Enabled: true, IsThroughLink: false } peer) return;
            // Stock Web can package an otherwise playable HTTP original as
            // HLS. Only a handoff already observed for this exact automatic
            // device binding can be offered a manual restart. Never infer the
            // owner from an unbound/static path or chase a moving standby.
            var owner = handoffs.HandedOffTo(e.PlaySessionId);
            if (owner != null && (!bound.HasValue || owner != source.ServerId
                || FederationPlaybackRoutes.Get(e.PlaySessionId) != FederatedRoute.FriendConverts)) return;
            var play = new Play(e.Item.Id, e.PlaySessionId, key, SourceCandidateFactory.Key(source), Pairing(peer), source.RecoveryIdentity, TrackStamp(source), owner)
                { Until = Now().AddMinutes(2) };
            lock (_gate)
            {
                if (_playing.Count >= 1024) _playing.Remove(_playing.MinBy(p => p.Value.Until).Key);
                _playing[scope] = play;
            }
        }
        catch (Exception) { /* Recovery is optional. Never break a Jellyfin event or disclose its payload. */ }
    }

    private void Progress(object? sender, PlaybackProgressEventArgs e)
    {
        if (e.Session == null || e.IsAutomated) return;
        var scope = (e.Session.UserId, e.Session.DeviceId);
        lock (_gate)
        {
            if (!_playing.TryGetValue(scope, out var play) || play.Session != e.PlaySessionId) return;
            if (e.Item?.Id != play.Item || !Guid.TryParse(e.MediaSourceId, out var id) || id != play.Item
                || !SameRoute(play)) _playing.Remove(scope);
            else play.Until = Now().AddMinutes(2);
        }
    }

    // HTMLMediaElement error teardown can report Stopped before the viewer clicks.
    // Never replace the last rendered position with a stopped/estimated timestamp.
    private void Stop(object? sender, PlaybackStopEventArgs e)
    {
        if (e.Session == null) return;
        lock (_gate)
        {
            if (_playing.TryGetValue((e.Session.UserId, e.Session.DeviceId), out var play) && play.Session == e.PlaySessionId)
                play.Until = Now().AddSeconds(60);
        }
    }

    private bool SameRoute(Play play)
        => handoffs.HandedOffTo(play.Session) == play.PlaylistOwner
            && (play.PlaylistOwner == null || FederationPlaybackRoutes.Get(play.Session) == FederatedRoute.FriendConverts);

    internal Play? Find(Guid viewer, string device, PlaybackRecoveryRequest request)
    {
        lock (_gate)
        {
            return _playing.TryGetValue((viewer, device), out var play) && play.Until > Now()
                && play.Session == request.PlaySessionId && play.Item == request.ItemId && SameRoute(play)
                && (request.WebPlaylist
                    ? !request.Slow && ViewerCopyBinding.Shared.Find(viewer, device, play.Item) is { } bound
                        && bound.CopyKey == play.Copy && bound.RemoteMediaSourceId == null
                    : play.PlaylistOwner == null)
                ? play : null;
        }
    }

    internal bool Enter(Play play, PlaybackRecoveryRequest request, out Offer? offer)
    {
        lock (_gate)
        {
            offer = null;
            if (play.Pending) return false;
            if (request.OfferId.HasValue)
            {
                offer = play.Offered;
                if (offer == null || offer.Until <= Now() || offer.Request != request) return false;
                play.Offered = null;
            }
            else if (play.Next > Now()) return false;
            play.Pending = true;
            return true;
        }
    }

    internal void OfferOnce(Play play, PlaybackRecoveryRequest request, PlaybackRecoveryPlan plan,
        string pairing, PlaybackRecoveryIdentity identity)
    {
        lock (_gate)
        {
            play.Offered = new Offer(request with { OfferId = plan.OfferId }, plan, pairing, identity, Now().AddSeconds(60));
        }
    }

    internal void Exit(Play play)
    {
        lock (_gate)
        {
            play.Next = Now().AddSeconds(5);
            play.Pending = false;
        }
    }
}
