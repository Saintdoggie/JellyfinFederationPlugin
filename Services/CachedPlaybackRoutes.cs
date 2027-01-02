using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>
/// A cached file description and item grant say nothing about the route right now.
/// For a fresh Auto play only, compare already authorized, interchangeable copies.
/// No title, viewer, playback URL or item grant is sent to the status route.
/// </summary>
internal static class CachedPlaybackRoutes
{
    internal const int MaximumPeers = 4;
    private static readonly SemaphoreSlim Groups = new(8, 8);
    // A fresh route can still have a queued response from the last play.
    // Wait longer only while no owner has answered. As soon as one works,
    // give close alternatives a small grace period, then finish immediately.
    internal static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(3500);
    internal static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(120);

    // Track numbers are local to a file. Be conservative when a title has
    // several languages, subtitles or an alternate video track.
    internal static bool SameTracks(MediaSourceInfo primary, MediaSourceInfo other)
    {
        if (primary.MediaStreams is not { Count: >= 2 and <= 256 } left
            || other.MediaStreams is not { } right || left.Count != right.Count
            || primary.Size is not > 0 || primary.Size != other.Size
            || primary.RunTimeTicks is not > 0 || primary.RunTimeTicks != other.RunTimeTicks
            || string.IsNullOrWhiteSpace(primary.Container)
            || !string.Equals(primary.Container, other.Container, StringComparison.OrdinalIgnoreCase)
            || left.Count(s => s.Type == MediaStreamType.Video) != 1
            || !left.Any(s => s.Type == MediaStreamType.Audio)
            || left.Select(s => s.Index).Distinct().Count() != left.Count) return false;

        foreach (var (a, b) in left.Zip(right))
        {
            if (a.Index < 0 || a.Index != b.Index || a.Type != b.Type || a.IsExternal || b.IsExternal
                || a.Type is not (MediaStreamType.Video or MediaStreamType.Audio or MediaStreamType.Subtitle)
                || a.IsDefault != b.IsDefault || a.IsForced != b.IsForced
                || a.IsHearingImpaired != b.IsHearingImpaired || a.Channels != b.Channels
                || a.Width != b.Width || a.Height != b.Height || a.BitRate != b.BitRate
                || a.SampleRate != b.SampleRate || a.Title != b.Title || a.Profile != b.Profile
                || (a.Type != MediaStreamType.Video && string.IsNullOrWhiteSpace(a.Language))
                || !string.Equals(a.Language, b.Language, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(a.Codec)
                || !string.Equals(a.Codec, b.Codec, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    internal static async Task<HashSet<string>?> CompareAsync(
        IReadOnlyDictionary<string, Func<CancellationToken, Task<bool>>> routes,
        CancellationToken token, TimeSpan? budget = null, TimeSpan? grace = null)
    {
        if (routes.Count is < 2 or > MaximumPeers || token.IsCancellationRequested || !Groups.Wait(0)) return null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var probes = new Dictionary<string, Task<bool>>(StringComparer.Ordinal);
        try
        {
            stop.CancelAfter(budget ?? Budget);
            foreach (var route in routes)
                probes.Add(route.Key, CheckAsync(route.Value, stop.Token));
            var pending = probes.Values.ToList();
            while (pending.Count > 0)
            {
                var next = await Task.WhenAny(pending).WaitAsync(stop.Token).ConfigureAwait(false);
                pending.Remove(next);
                if (next.Result)
                {
                    // Don't extend the overall deadline when the first reply is late.
                    var rest = Task.WhenAll(pending);
                    try { await rest.WaitAsync(grace ?? Grace, stop.Token).ConfigureAwait(false); }
                    catch (TimeoutException) { }
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            // Snapshot only completed replies below. A late HTTP handler can never
            // enter a returned set or consume unbounded concurrent group slots.
            try { stop.Cancel(); }
            catch (AggregateException) { /* A transport cannot block the normal route. */ }
            _ = ReleaseAfterAsync(probes.Values);
        }
        if (token.IsCancellationRequested) return null;
        var ready = probes.Where(p => p.Value.IsCompletedSuccessfully && p.Value.Result)
            .Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        return ready.Count == 0 || ready.Count == probes.Count ? null : ready;
    }

    private static async Task<bool> CheckAsync(Func<CancellationToken, Task<bool>> check, CancellationToken token)
    {
        try
        {
            var started = Environment.TickCount64;
            if (!await check(token).ConfigureAwait(false) || token.IsCancellationRequested) return false;
            // A delayed response can be an old packet draining from a queue.
            // When no quick route won, one small confirmation distinguishes a
            // recovered route from one still taking seconds per request.
            if (Environment.TickCount64 - started < 650) return true;
            return await check(token).ConfigureAwait(false) && !token.IsCancellationRequested;
        }
        catch (Exception) { return false; }
    }

    private static async Task ReleaseAfterAsync(IEnumerable<Task<bool>> probes)
    {
        try { await Task.WhenAll(probes).ConfigureAwait(false); }
        finally { Groups.Release(); }
    }
}

public partial class RemoteServerClient
{
    internal async Task<bool> PlaybackRouteReadyAsync(PeerPlaybackGrants.Issuer issuer, CancellationToken token)
    {
        if (!CurrentPairing || !issuer.Matches(_server) || !issuer.Current()) return false;
        using var response = await _httpClient.GetAsync("/Plugins/Federation/Peer/SystemInfo", token).ConfigureAwait(false);
        return response.StatusCode == HttpStatusCode.OK && CurrentPairing && issuer.Matches(_server) && issuer.Current();
    }
}
