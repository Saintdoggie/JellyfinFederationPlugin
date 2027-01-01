using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using PlaybackResponse = MediaBrowser.Model.MediaInfo.PlaybackInfoResponse;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>
/// Local preferences from successful playback. Only the source provider can
/// apply a hint, after rebuilding and authorizing the live candidates.
/// </summary>
public sealed class PlaybackContinuity(ISessionManager sessions, RemoteTranscodeHandoffs handoffs) : IHostedService
{
    private readonly object _gate = new();
    private static readonly object NegotiationKey = new();
    private static readonly object ResumeKey = new();
    private readonly Dictionary<(Viewer Viewer, string Play), Offer> _offers = new();
    private readonly Dictionary<(Viewer Viewer, Guid Title), Hint> _history = new();
    private readonly Dictionary<(Viewer Viewer, Guid Item), (Copy File, DateTime Until)> _failed = new();
    internal Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    internal readonly record struct Viewer(Guid User, string Device);
    internal sealed record Track(MediaStreamType Type, string Language, string Codec, bool Forced, bool HearingImpaired);
    internal sealed record Copy(string Server, string Version, string Cut, long? Duration);
    internal sealed record Hint(Guid Item, Guid Series, int? Season, int? Episode, Copy Copy, Track? Audio, Track? Subtitle, DateTime Until);
    private sealed record Offer(Guid Item, Dictionary<Guid, Copy> Copies, DateTime Until)
    {
        internal Guid? Started;
        internal bool Automatic;
        internal DateTime ActiveUntil;
        internal long StartTicks;
        internal required Dictionary<Guid, Dictionary<int, Track>> Options;
    }

    // A positive resume offset must come from this PlaybackInfo call. A
    // subsequent segment or seek without a profile uses ViewerCopyBinding.
    internal static void MarkResume(HttpContext context, object body)
    {
        if (body.GetType().GetProperty("StartTimeTicks")?.GetValue(body) is long ticks && ticks > 0)
            context.Items[ResumeKey] = ticks;
    }

    internal static long RequestedPosition(HttpContext context)
    {
        var query = context.Request.Query["StartTimeTicks"].ToString();
        if (query.Length > 0) return long.TryParse(query, out var ticks) && ticks > 0 ? ticks : 0;
        return context.Items[ResumeKey] is long position ? position : 0;
    }

    internal static Copy Identify(FederatedSource source, MediaSourceInfo remote)
        => new(source.ServerId, FederationMediaSourceProvider.BuildSourceId(source, remote.Id),
            EditionIdentity.Key(remote.Name), remote.RunTimeTicks ?? source.RunTimeTicks);

    internal Negotiation? Begin(HttpContext? context, Guid? user, string? device, BaseItem item, bool automatic)
    {
        if (context == null || FederationPlaybackProfileFilter.Get(context) == null || user is not Guid id
            || id == Guid.Empty || string.IsNullOrWhiteSpace(device) || device.Length > 128 || item.Id == Guid.Empty) return null;
        var viewer = new Viewer(id, device);
        var resume = context.Items.ContainsKey(ResumeKey)
            || (long.TryParse(RemoteMediaPath.QueryValue(context.Request.Query, "StartTimeTicks"), out var offset) && offset > 0);
        var hint = automatic ? Find(viewer, item, resume) : null;
        var negotiation = new Negotiation(this, viewer, item.Id, hint, automatic);
        context.Items[NegotiationKey] = negotiation;
        return negotiation;
    }

    internal Hint? Find(Viewer viewer, BaseItem item, bool resume)
    {
        lock (_gate)
        {
            if (resume)
                return _history.TryGetValue((viewer, item.Id), out var exact) && exact.Until > Now() && exact.Item == item.Id ? exact : null;

            // Do not infer adjacency from names or a library's presentation order.
            if (item is not Episode ep || ep.SeriesId == Guid.Empty || ep.IndexNumber is not > 1
                || ep.ParentIndexNumber is not > 0 || ep.IndexNumberEnd != null
                || !_history.TryGetValue((viewer, ep.SeriesId), out var previous) || previous.Until <= Now()) return null;
            return previous.Series == ep.SeriesId && previous.Item != item.Id && previous.Season == ep.ParentIndexNumber
                && previous.Episode == ep.IndexNumber - 1 ? previous : null;
        }
    }

    internal sealed class Negotiation(PlaybackContinuity owner, Viewer viewer, Guid item, Hint? hint, bool automatic)
    {
        internal readonly Dictionary<Guid, Copy> Copies = new();
        internal Hint? Preference => hint;
        internal Guid ViewerId => viewer.User;
        internal Guid ItemId => item;

        internal bool Matches(Copy copy) => hint != null && copy.Server == hint.Copy.Server
            && (item != hint.Item || (copy.Version == hint.Copy.Version && copy.Cut == hint.Copy.Cut
                && copy.Duration is > 0 && copy.Duration == hint.Copy.Duration));

        internal void Publish(PlaybackResponse response)
        {
            if (response.PlaySessionId is not { Length: > 0 and <= 128 } play || response.MediaSources == null || Copies.Count == 0) return;
            var visible = new Dictionary<Guid, Copy>();
            var tracks = new Dictionary<Guid, Dictionary<int, Track>>();
            foreach (var source in response.MediaSources)
            {
                if (!Guid.TryParse(source.Id, out var id) || !Copies.TryGetValue(id, out var copy)) continue;
                if (!visible.TryAdd(id, copy) || visible.Count > 16) return;
                var map = tracks[id] = new();
                foreach (var stream in (source.MediaStreams ?? []).Take(48))
                    if (Describe(stream) is { } descriptor) map.TryAdd(stream.Index, descriptor);
            }
            if (visible.Count == 0) return;
            lock (owner._gate)
            {
                if (owner._offers.Count >= 512) owner._offers.Remove(owner._offers.MinBy(p => p.Value.Until).Key);
                owner._offers[(viewer, play)] = new Offer(item, visible, owner.Now().AddMinutes(10)) { Options = tracks, Automatic = automatic };
            }
        }
    }

    internal static void Publish(HttpContext context, PlaybackResponse response)
    {
        if (context.Items.TryGetValue(NegotiationKey, out var value) && value is Negotiation request)
            request.Publish(response);
    }

    internal static bool Comparable(SourceScore best, SourceScore other)
        => best.Candidate.IsFlex == other.Candidate.IsFlex && !other.WillStruggle && !other.Candidate.RecentlyStalled
            && best.Candidate.Fit == other.Candidate.Fit && best.NeedsConversion == other.NeedsConversion
            && (best.Candidate.HasPreferredLanguage != true || other.Candidate.HasPreferredLanguage == true)
            && other.DeliveredHeight >= best.DeliveredHeight && best.Total - other.Total <= SourceSelectionScorer.TieMargin;

    private static Track? Describe(MediaStream stream)
    {
        if (stream.Type is not (MediaStreamType.Audio or MediaStreamType.Subtitle)
            || stream.Language is not { Length: 2 or 3 } lang || !lang.All(char.IsAsciiLetter)
            || lang.Equals("und", StringComparison.OrdinalIgnoreCase) || stream.Codec is not { Length: > 0 and <= 24 } codec
            || !codec.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
            || (stream.Title ?? "").Contains("comment", StringComparison.OrdinalIgnoreCase)
            || (stream.DisplayTitle ?? "").Contains("comment", StringComparison.OrdinalIgnoreCase)) return null;
        return new Track(stream.Type, lang.ToLowerInvariant(), codec.ToLowerInvariant(), stream.IsForced, stream.IsHearingImpaired);
    }

    // Re-match metadata on this file. Stream numbers are never transferred
    // between files. Explicit indexes are applied later by Jellyfin itself.
    internal static void ApplyTracks(HttpContext? context, User? user, Guid item, IEnumerable<MediaSourceInfo> sources)
    {
        if (context == null || user == null || !context.Items.TryGetValue(NegotiationKey, out var value)
            || value is not Negotiation request || request.ItemId != item || request.ViewerId != user.Id
            || request.Preference is not { } hint || !request.Copies.TryGetValue(item, out var copy)
            || !request.Matches(copy) || FederationPlaybackProfileFilter.Get(context) is not { } profile) return;
        var source = sources.FirstOrDefault(s => Guid.TryParse(s.Id, out var id) && id == item);
        if (source?.MediaStreams == null) return;
        MediaStream? Unique(Track track)
        {
            var matches = source.MediaStreams.Where(s => Describe(s) == track).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }
        if (user.RememberAudioSelections && hint.Audio != null && Unique(hint.Audio) is { } audio
            && source.MediaStreams.FirstOrDefault(s => s.Type == MediaStreamType.Video) is { } video
            && DevicePlayFit.Evaluate(profile, source.Container, [video, audio], audio.Language).Fit == PlayFit.Direct)
            source.DefaultAudioStreamIndex = audio.Index;

        if (user.RememberSubtitleSelections && user.SubtitleMode is (SubtitlePlaybackMode.Default or SubtitlePlaybackMode.Always or SubtitlePlaybackMode.Smart)
            && hint.Subtitle != null && Unique(hint.Subtitle) is { IsExternal: false } sub
            && profile.SubtitleProfiles?.Any(p => p.Method == SubtitleDeliveryMethod.Embed
                && string.Equals(p.Format, sub.Codec, StringComparison.OrdinalIgnoreCase) && p.SupportsLanguage(sub.Language)
                && (string.IsNullOrEmpty(p.Container) || string.Equals(p.Container, source.Container, StringComparison.OrdinalIgnoreCase))) == true)
            source.DefaultSubtitleStreamIndex = sub.Index;
    }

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
        lock (_gate) { _offers.Clear(); _history.Clear(); _failed.Clear(); }
        return Task.CompletedTask;
    }

    // Jellyfin drops the client's Failed flag before raising PlaybackStopped.
    // Retain only a short-lived choice hint for the next fresh Auto negotiation.
    internal void FailedStop(Viewer viewer, MediaBrowser.Model.Session.PlaybackStopInfo stop)
    {
        if (!stop.Failed || stop.PlaySessionId is not { Length: > 0 and <= 128 } play
            || !Guid.TryParse(stop.MediaSourceId, out var id) || id != stop.ItemId) return;
        lock (_gate)
        {
            if (!_offers.TryGetValue((viewer, play), out var offer) || !offer.Automatic
                || offer.Item != id || offer.Started != id || offer.ActiveUntil <= Now()
                || !offer.Copies.TryGetValue(id, out var file)
                || handoffs.HandedOffTo(play) is { } host && host != file.Server) return;
            if (_failed.Count >= 512) _failed.Remove(_failed.MinBy(e => e.Value.Until).Key);
            _failed[(viewer, id)] = (file, Now().AddSeconds(90));
            offer.Started = null;
        }
    }

    internal Copy? RecentFailure(Viewer viewer, Guid item)
    {
        lock (_gate)
            return _failed.TryGetValue((viewer, item), out var failed) && failed.Until > Now() ? failed.File : null;
    }

    private void Stop(object? sender, PlaybackStopEventArgs e)
    {
        if (e.Session is { } s && e.PlaySessionId != null)
            lock (_gate) _offers.Remove((new Viewer(s.UserId, s.DeviceId), e.PlaySessionId));
    }

    private void Start(object? sender, PlaybackProgressEventArgs e) => Observe(e, true);
    private void Progress(object? sender, PlaybackProgressEventArgs e) => Observe(e, false);

    private void Observe(PlaybackProgressEventArgs e, bool start)
    {
        if (e.Session is not { } session || e.PlaySessionId == null || e.Item == null || !Guid.TryParse(e.MediaSourceId, out var id)) return;
        var viewer = new Viewer(session.UserId, session.DeviceId);
        var key = (viewer, e.PlaySessionId);
        lock (_gate)
        {
            if (!_offers.TryGetValue(key, out var offer) || (start ? offer.Until : offer.ActiveUntil) <= Now() || offer.Item != e.Item.Id
                || !offer.Copies.TryGetValue(id, out var copy)) return;
            if (start)
            {
                foreach (var prior in _offers)
                    if (prior.Key.Viewer == viewer && prior.Value.Item == offer.Item) prior.Value.Started = null;
                offer.ActiveUntil = Now().AddMinutes(10);
                offer.Started = id;
                offer.StartTicks = e.PlaybackPositionTicks ?? 0;
                return;
            }
            if (offer.Started != id || e.IsAutomated || e.IsPaused || e.PlaybackPositionTicks is not long ticks
                || ticks <= offer.StartTicks || handoffs.HandedOffTo(e.PlaySessionId) is { } host && host != copy.Server) return;
            offer.ActiveUntil = Now().AddMinutes(10);
            if (_failed.TryGetValue((viewer, offer.Item), out var failed) && failed.File == copy)
                _failed.Remove((viewer, offer.Item));
            Track? Selected(int? index) => index is int n && offer.Options[id].TryGetValue(n, out var track) ? track : null;
            var episode = e.Item as Episode;
            var hint = new Hint(e.Item.Id, episode?.SeriesId ?? Guid.Empty, episode?.ParentIndexNumber,
                episode?.IndexNumberEnd ?? episode?.IndexNumber, copy, Selected(session.PlayState?.AudioStreamIndex),
                Selected(session.PlayState?.SubtitleStreamIndex), Now().AddHours(24));
            if (_history.Count >= 2048)
                foreach (var remove in _history.OrderBy(p => p.Value.Until).Take(256).ToArray()) _history.Remove(remove.Key);
            _history[(viewer, e.Item.Id)] = hint;
            if (hint.Series != Guid.Empty) _history[(viewer, hint.Series)] = hint;
        }
    }
}
