using System;
using System.IO;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Federation.Api;

public partial class FederationController
{
    // Only inside DirectStream's existing playback authorization, stream lease and
    // data meter. The file path is never opened here or sent to the other side.
    internal int? CheckPlaybackCacheOwner(RemoteServer? friend, Guid item, string grant, string? viewer,
        out PlaybackCacheProtocol.Owner? owner)
    {
        owner = null;
        if (!Request.Headers.ContainsKey(PlaybackCacheProtocol.RequestHeader) || !HttpMethods.IsGet(Request.Method)) return null;
        if (_limits == null) return 503;
        if (!PlaybackCacheProtocol.DirectFriend(friend) || !Guid.TryParse(viewer, out var user) || user == Guid.Empty) return 403;

        var expected = Request.Headers[PlaybackCacheEpisodes.UseHeader].ToString();
        string? Revision(out bool authorized)
        {
            authorized = false;
            var current = FederationTokenAuth.ResolveCaller(Request);
            if (current == null || current.Id != friend!.Id || !PlaybackCacheProtocol.DirectFriend(current)
                || Request.Headers[RemoteServerClient.RemoteUserIdHeader].ToString() != user.ToString("N")
                || !_playbackTokens.TryValidate(grant, item.ToString("N"), out var federation, out var purpose, out var remoteUser)
                || purpose != FederationTokenPurpose.Playback || federation != current.FederationId
                || remoteUser != viewer || !_peerAccess.IsItemVisible(current, viewer, item)) return null;

            // Unsupported files and capped transfers continue through the normal
            // metered relay. A bad viewer, peer or grant must never fall through.
            authorized = true;
            if (current.MonthlyDataCapGb != 0) return null;
            if (expected.Length > 0 && !PlaybackCacheEpisodes.Eligible(current)) return null;
            return CacheNativeRevision(current, item, grant, user);
        }

        try
        {
            var initial = Revision(out var authorized);
            if (!authorized || (expected.Length > 0 && expected != initial)) return 403;
            if (initial != null)
            {
                var offer = PlaybackCacheEpisodes.Eligible(friend) && _libraryManager.GetItemById(item) is Episode
                    ? PlaybackCacheEpisodes.Consent(friend!.IssuedApiKey, initial) : null;
                owner = new(initial, () => Revision(out _) == initial, offer);
            }
            return null;
        }
        catch (Exception) { return 503; }
    }

    private string? CacheNativeRevision(RemoteServer current, Guid item, string grant, Guid user)
    {
        var source = _libraryManager.GetItemById(item);
        if (source is not (Movie or Episode) || source.Id != item
            || string.IsNullOrWhiteSpace(source.Path) || !Path.IsPathFullyQualified(source.Path)
            || source.Path.StartsWith(@"\\", StringComparison.Ordinal) || source.Path.StartsWith("//", StringComparison.Ordinal)
            || Path.GetExtension(source.Path).ToLowerInvariant() is not (".mp4" or ".mkv" or ".webm" or ".m4v")) return null;

        var episode = source is Episode ep
            ? FormattableString.Invariant($"\n{ep.SeriesId:N}:{ep.SeasonId:N}:{ep.ParentIndexNumber}:{ep.IndexNumber}:{ep.IndexNumberEnd}")
            : string.Empty;
        return PlaybackCacheProtocol.Digest($"{BorrowedViewer.Link(current)}\n{grant}\n{item:N}\n{user:N}\n{source.Path}\n{source.DateModified.Ticks}\n{source.Size}{episode}");
    }
}
