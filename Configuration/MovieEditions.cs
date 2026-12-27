using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Federation.Api;

public partial class FederationController
{
    // Editions link to their own local details pages. Never pass a movie's resume
    // point or its source selector to a different cut of the same feature.
    [Authorize]
    [HttpGet("Editions/{id:guid}")]
    public async Task<IActionResult> MovieEditions(Guid id)
    {
        Response.Headers.CacheControl = "private, no-store";
        var user = await ResolveActingUserAsync().ConfigureAwait(false);
        if (user == null) return Unauthorized();
        if (Plugin.Instance?.Configuration is not { EnableDedup: true } config
            || _libraryManager.GetItemById<BaseItem>(id, user) is not Movie current) return NoContent();

        bool Available(Movie movie)
        {
            if (FederationLibraryManager.GetFederationKey(movie) is not { } key) return !movie.IsVirtualItem;
            if (_cache.GetEntryByKey(key) is not { } entry || config.HiddenFederatedItemIds.Contains(key)
                || (entry.SplitFromKey != null && config.HiddenFederatedItemIds.Contains(entry.SplitFromKey))
                || _playbackAccess == null) return false;
            return entry.GetSourcesSnapshot().Any(source =>
                _federationManager.GetServer(source.ServerId) is { Enabled: true } server
                && !LinkCatalog.IsHiddenLinkedSource(server) && !_availability.IsOffline(server.Id)
                && _playbackAccess.IsAllowed(server, user.Id, entry.MappingName, source.RemoteItemId));
        }

        var providers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "Imdb", "Tmdb", "Tvdb" })
            if (config.DedupProviderIds.Contains(name, StringComparer.OrdinalIgnoreCase)
                && FederationLibraryManager.TryGetProviderId(current.ProviderIds, name, out var value)
                && !string.IsNullOrWhiteSpace(value)) providers[name] = value;
        if (providers.Count == 0 || !Available(current)) return NoContent();
        var title = EditionIdentity.LocalTitle(current);
        var editions = _libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            Recursive = true, IncludeItemTypes = [BaseItemKind.Movie], HasAnyProviderId = providers, Limit = 24
        }).OfType<Movie>().Where(movie => movie.Id != id && movie.Id != Guid.Empty
            && !EditionIdentity.Conflicts(current.ProviderIds, movie.ProviderIds)
            && !EditionIdentity.SameTimeline(title, current.RunTimeTicks, EditionIdentity.LocalTitle(movie), movie.RunTimeTicks)
            && Available(movie)).DistinctBy(movie => movie.Id).Select(movie => new
            {
                id = movie.Id.ToString("N"),
                label = EditionIdentity.SourceLabel(EditionIdentity.LocalTitle(movie)) ?? "Alternate edition",
                minutes = movie.RunTimeTicks is > 0 ? (int)Math.Round(TimeSpan.FromTicks(movie.RunTimeTicks.Value).TotalMinutes) : 0
            }).OrderBy(row => row.label, StringComparer.OrdinalIgnoreCase).ThenBy(row => row.minutes).ThenBy(row => row.id).ToArray();
        return Ok(editions);
    }
}
