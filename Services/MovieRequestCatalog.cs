using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Dto;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Federation.Services;

public sealed record MovieTitle(string Title, int Year)
{
    internal static MovieTitle Require(MovieTitle? film)
    {
        if (film?.Title is not { Length: > 0 and <= 120 } || film.Year < 1888 || film.Year > DateTime.UtcNow.Year + 5)
            throw new MovieRequestFailure(400);
        var title = Clean(film.Title);
        if (!title.Any(char.IsLetterOrDigit) || !Regex.IsMatch(title, @"\A[\p{L}\p{N}\p{M} '’“”&!?,.:()–—+\-]+\z")
            || Regex.IsMatch(title, @"\.[\p{L}\p{N}]{2}|\d\.\d+\.") || title.Contains("..", StringComparison.Ordinal))
            throw new MovieRequestFailure(400);
        return new(title, film.Year);
    }

    internal bool Matches(string? name, int? year) => Year == year && name != null
        && string.Equals(Title, Clean(name), StringComparison.OrdinalIgnoreCase);

    internal static string Clean(string name) => string.Join(' ', name.Normalize().Split(' ', StringSplitOptions.RemoveEmptyEntries));
}

public sealed class MovieRequestCatalog(ILibraryManager library, FederationItemCache cache, IUserManager users, MovieRequestPeer peer)
{
    internal User? Viewer(Guid id) => id != Guid.Empty && users.GetUserById(id) is { } user && user.Id == id
        && !user.HasPermission(PermissionKind.IsDisabled) && user.HasPermission(PermissionKind.EnableMediaPlayback) ? user : null;

    internal sealed record Match(Guid Id, Func<bool> StillVisible);

    internal async Task<Guid?> FindAsync(Guid id, MovieTitle title, CancellationToken token)
        => (await MatchAsync(id, title, token).ConfigureAwait(false))?.Id;

    internal async Task<Match?> MatchAsync(Guid id, MovieTitle title, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var candidates = Candidates(id, title);
        var local = candidates.FirstOrDefault(m => FederationLibraryManager.GetFederationKey(m) == null && Present(m));
        if (local != null)
        {
            var localId = local.Id;
            return new(localId, () => Candidates(id, title).Any(m => m.Id == localId
                && FederationLibraryManager.GetFederationKey(m) == null && Present(m)));
        }
        foreach (var movie in candidates)
        {
            var key = FederationLibraryManager.GetFederationKey(movie);
            if (key == null || cache.GetEntryByKey(key) is not { ItemType: "Movie" } entry) continue;
            foreach (var source in entry.GetSourcesSnapshot())
            {
                token.ThrowIfCancellationRequested();
                var pair = MovieFriend.Get(source.ServerId);
                if (pair == null || !Eligible(id, movie.Id, key, source, pair)) continue;
                try
                {
                    // Send only an already-synced id, never a viewer's search string.
                    var answer = await peer.AskAsync(pair, id, "Visible", token, id: source.RemoteItemId).ConfigureAwait(false);
                    var localId = movie.Id;
                    bool StillVisible() => Candidates(id, title).Any(m => m.Id == localId && FederationLibraryManager.GetFederationKey(m) == key)
                        && Eligible(id, localId, key, source, pair);
                    if (answer.State == Fingerprint(pair.Server.IssuedApiKey, source.RemoteItemId, title.Title, title.Year)
                        && StillVisible()) return new(localId, StillVisible);
                }
                catch (MovieRequestFailure) { /* A stale or unreachable copy is not a hit. */ }
            }
        }
        return null;
    }

    private bool Eligible(Guid viewer, Guid item, string key, FederatedSource source, MovieFriend pair)
    {
        var config = Plugin.Instance!.Configuration;
        if (source.RemoteItemId == Guid.Empty || !string.IsNullOrEmpty(source.LinkedRevision) || !pair.CanSend(viewer)
            || FederationItemPersistenceService.AvailabilityOverride?.IsOffline(source.ServerId) == true
            || config.HiddenFederatedItemIds.Contains(key, StringComparer.OrdinalIgnoreCase)
            || cache.GetEntryByKey(key) is not { ItemType: "Movie" } entry
            || library.GetNewItemId(entry.FederationPath, typeof(Movie)) != item
            || !entry.GetSourcesSnapshot().Any(s => s.ServerId == source.ServerId && s.RemoteItemId == source.RemoteItemId
                && string.IsNullOrEmpty(s.LinkedRevision))
            || !config.LibraryMappings.Any(m => m.Enabled && m.LocalLibraryName == entry.MappingName
                && (m.RemoteServerIds.Contains(source.ServerId) || m.RemoteLibrarySources.Any(s => s.ServerId == source.ServerId)))) return false;
        var meta = entry.Metadata;
        return IncomingContentFilterService.IsAllowedByIncomingFilter(config.IncomingFilter, new BaseItemDto
        {
            Type = BaseItemKind.Movie, OfficialRating = meta.OfficialRating, Tags = meta.Tags, Genres = meta.Genres
        }) && MovieFriend.Get(source.ServerId) is { } current && current.Binding == pair.Binding
            && RemoteAccessControlService.Evaluate(current.Server, viewer,
            entry.MappingName, source.RemoteItemId, cache, out _);
    }

    private static string Fingerprint(string key, Guid id, string title, int year) => MovieRequestPeer.Mac(key, "visible",
        new { id, title = MovieTitle.Clean(title).ToUpperInvariant(), year });

    // This is a discovery check under the existing sharing policy, not a
    // request or play. No details for missing, excluded or unplayable titles.
    internal MovieRequestReply Visible(MovieFriend pair, MovieRequestMessage message, FederationPeerAccessService access)
    {
        var id = message.Id;
        if (id == Guid.Empty || message.Film != null || library.GetItemById(id) is not Movie movie
            || movie.ProductionYear is not int year || string.IsNullOrWhiteSpace(movie.Name)
            || !access.IsItemVisible(pair.Server, message.Viewer.ToString("N"), id) || !Present(movie)
            || MovieFriend.Get(pair.Server.Id) is not { } current || current.Binding != pair.Binding
            || !access.IsItemVisible(current.Server, message.Viewer.ToString("N"), id))
            throw new MovieRequestFailure(404);
        var key = pair.Server.ApiKey;
        return new MovieRequestReply(message.Nonce, Guid.Empty, Fingerprint(key, id, movie.Name, year)).Sign(key);
    }

    private Movie[] Candidates(Guid id, MovieTitle title)
    {
        var user = Viewer(id);
        if (user == null) return [];
        return library.GetItemList(new InternalItemsQuery(user)
        {
            Recursive = true,
            IncludeItemTypes = [BaseItemKind.Movie],
            SearchTerm = title.Title,
            Years = [title.Year],
            Limit = 64
        }).OfType<Movie>().Where(m => m.Id != Guid.Empty && !m.IsVirtualItem && title.Matches(m.Name, m.ProductionYear)
            && m.IsVisible(user, false)).ToArray();
    }

    internal static bool Present(Movie item)
    {
        var path = item.Path;
        return !item.IsVirtualItem && !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path)
            && !path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) && new FileInfo(path) is { Exists: true, Length: > 0 };
    }
}
