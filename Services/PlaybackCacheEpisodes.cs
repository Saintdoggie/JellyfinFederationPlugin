using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using static Jellyfin.Plugin.Federation.Services.PlaybackCacheProtocol;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Federation.Services;

public sealed record PlaybackCacheNextRequest(Guid Current, Guid Next, Guid Series, Guid Season, int SeasonNumber,
    int EpisodeNumber, string Revision, string Consent, string Nonce);

internal static class PlaybackCacheEpisodes
{
    internal const string Path = "/Plugins/Federation/Peer/PlaybackCache/Next";
    internal const string OfferHeader = "X-Federation-Next-Offer";
    internal const string CurrentHeader = "X-Federation-Current-Grant";
    internal const string GrantHeader = "X-Federation-Next-Grant";
    internal const string UseHeader = "X-Federation-Next-Revision";

    internal static bool Enabled => Plugin.Instance?.Configuration is
        { PlaybackCacheNextEpisode: true, PlaybackCacheMiB: 4 or 8 or 16 or 32 or 64 };

    internal static bool Eligible(RemoteServer? peer) => Enabled && DirectFriend(peer)
        && peer is { MonthlyDataCapGb: 0, MaxConcurrentStreams: 0 } && peer.WanCapMode != WanCapMode.Manual;

    internal static string Consent(string key, string revision)
    {
        var nonce = FederationTokenAuth.GenerateToken();
        return nonce + "." + Proof(key, $"next-offer-v1:{revision}:{nonce}", 0, 0, 0);
    }

    internal static bool HasConsent(string key, string revision, string? value)
        => value is { Length: 129 } && value[64] == '.' && Hex(value[..64])
            && FederationTokenAuth.FixedTimeEquals(value[65..], Proof(key, $"next-offer-v1:{revision}:{value[..64]}", 0, 0, 0));

    // The peer also knows the shared signing key. Require a one-use random
    // offer from a range we actually wrote for this revision, not just a
    // valid old grant or some other viewer on the same server. Hashes only.
    private static readonly Dictionary<string, Upload> Uploads = new();
    private static volatile int _epoch;
    internal static int ConsentEpoch => _epoch;
    internal sealed class Upload(string offer)
    {
        private readonly string _id = Digest(offer);
        private readonly int _issued = _epoch;
        private long? _lastWrite;
        private volatile bool _claimed;

        internal void Note(long now)
        {
            if (_claimed || _issued != _epoch || (_lastWrite is long last && Stopwatch.GetElapsedTime(last, now) < TimeSpan.FromSeconds(15))) return;
            lock (Uploads)
            {
                if (_claimed || _issued != _epoch || !Enabled) return;
                if (Uploads.Count >= 32 && !Uploads.ContainsKey(_id)) Uploads.Remove(Uploads.MinBy(p => p.Value._lastWrite).Key);
                _lastWrite = now;
                Uploads[_id] = this;
            }
        }

        internal bool Claim()
        {
            _claimed = true;
            return _issued == _epoch && _lastWrite is long at && Stopwatch.GetElapsedTime(at) < PlaybackCache.Lifetime;
        }
    }

    internal static bool ClaimUpload(string offer)
    {
        lock (Uploads) return Uploads.Remove(Digest(offer), out var upload) && upload.Claim();
    }

    internal static void ClearUploads()
    {
        lock (Uploads) { _epoch++; Uploads.Clear(); }
    }

    internal static string Receipt(string key, PlaybackCacheNextRequest ask, Guid viewer, string revision, string grant)
        => Proof(key, $"next-ready-v1:{ask.Nonce}:{ask.Current:N}:{ask.Next:N}:{ask.Series:N}:{ask.Season:N}:{viewer:N}:{ask.Revision}:{revision}:{grant}",
            ask.SeasonNumber, ask.EpisodeNumber, 0);

    // Resolve on both servers. Never infer the next item from a title, a
    // flattened list, a season boundary or the first of several alternatives.
    internal static Episode? Next(ILibraryManager library, Episode current)
    {
        if (current.Id == Guid.Empty || current.SeriesId == Guid.Empty || current.SeasonId == Guid.Empty
            || current.ParentIndexNumber is not > 0 || current.IndexNumber is not (> 0 and < int.MaxValue)
            || current.IndexNumberEnd != null) return null;

        Episode? Unique(int number)
        {
            var matches = library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.Episode], AncestorIds = [current.SeriesId], Recursive = true,
                ParentIndexNumber = current.ParentIndexNumber, IndexNumber = number, Limit = 2
            });
            return matches.Count == 1 && matches[0] is Episode e && e.Id != Guid.Empty && e.IndexNumber == number
                && e.IndexNumberEnd == null && e.SeriesId == current.SeriesId && e.SeasonId == current.SeasonId
                && e.ParentIndexNumber == current.ParentIndexNumber ? e : null;
        }

        var index = current.IndexNumber.Value;
        return Unique(index)?.Id == current.Id && Unique(index + 1) is { } next && next.Id != current.Id ? next : null;
    }
}
