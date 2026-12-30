using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Providers;

namespace Jellyfin.Plugin.Federation.Services;

// An explicit, artwork-only search. The provider never sees the real item,
// path, peer, account, API keys, local provider IDs or raw release label.
internal readonly record struct TmdbCoverLookup(string? Tmdb, string? Imdb, CoverTitle? Title, int? Year)
{
    internal static TmdbCoverLookup? For(FederatedCacheEntry entry)
    {
        if (entry.ItemType != "Movie" || entry.SplitFromKey != null) return null;
        var sources = entry.GetSourcesSnapshot();
        var meta = entry.Metadata;
        var ids = WatchProviders.From(meta.ProviderIds);
        if (sources.Length == 0 || sources.Any(s => s.LinkedRevision != null
            || EditionIdentity.Conflicts(meta.ProviderIds, s.ProviderIds))) return null;
        if (sources.Length > 1 && (ids == null || sources.Any(s => !ids.Matches(WatchProviders.From(s.ProviderIds))
            || !EditionIdentity.Compatible(meta.Name, s.TimelineName)))) return null;
        if (ids?.Tmdb != null || ids?.Imdb != null)
            return new(ids.Tmdb, ids.Imdb, null, meta.ProductionYear is > 0 ? meta.ProductionYear : null);
        if (sources.Length != 1 || !MovieIdentity.Untagged(entry) || sources[0].ProviderIds?.Values.Any(v => !string.IsNullOrWhiteSpace(v)) == true
            || CoverTitle.Parse(meta.Name, meta.ProductionYear) is not { } title
            || title.HasReleaseTokens || title.Cut.Length != 0 || title.Name.Length is < 3 or > 100 || !title.Name.Any(char.IsLetter)
            || title.Name.Any(c => !char.IsLetterOrDigit(c) && c is not (' ' or ',' or '!'))) return null;
        return new(null, null, title, title.Year);
    }

    internal string Marker(FederatedSource source)
    {
        var key = $"{source.ServerId}:{source.RemoteItemId:N}:{Tmdb}:{Imdb}:{Title?.Name}:{Year}";
        return "tmdb:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    internal MovieInfo Search()
    {
        var info = new MovieInfo { IsAutomated = true, Name = Title?.Name ?? string.Empty, Year = Year };
        if (Tmdb != null) info.ProviderIds["Tmdb"] = Tmdb;
        else if (Imdb != null) info.ProviderIds["Imdb"] = Imdb;
        return info;
    }

    internal string? Select(IEnumerable<RemoteSearchResult> results)
    {
        RemoteSearchResult? found = null;
        foreach (var result in results)
        {
            if (WatchProviders.From(result.ProviderIds) is not { Tmdb: not null } ids) continue;
            if (Year.HasValue && result.ProductionYear is > 0 && result.ProductionYear != Year) continue;
            if (Title is { } title)
            {
                if (result.ProductionYear != Year || CoverTitle.Parse(result.Name, Year) is not { } candidate
                    || !title.SameName(candidate)) continue;
            }
            else if (Tmdb != null && ids.Tmdb != Tmdb || Imdb != null && ids.Imdb != Imdb) continue;
            // Do not choose the first search hit, even if only one has an image.
            if (found != null) return null;
            found = result;
        }

        if (found == null || !Uri.TryCreate(found.ImageUrl, UriKind.Absolute, out var target)
            || target.Scheme != Uri.UriSchemeHttps || !target.IsDefaultPort || target.Host != "image.tmdb.org"
            || target.UserInfo.Length != 0 || target.Query.Length != 0 || target.Fragment.Length != 0
            || !target.AbsolutePath.StartsWith("/t/p/", StringComparison.Ordinal)) return null;
        return target.AbsoluteUri;
    }

    internal async Task<HttpResponseMessage?> FetchAsync(IProviderManager providers, Func<bool> current, CancellationToken token)
    {
        // Separate, explicit options for this single lookup. Do not enable
        // identification or refresh metadata on the actual Jellyfin library.
        var options = new LibraryOptions
        {
            TypeOptions = [new TypeOptions { Type = "Movie", MetadataFetchers = ["TheMovieDb"] }]
        };
        var provider = providers.GetMetadataProviders<Movie>(new Movie(), options, false)
            .OfType<IRemoteMetadataProvider<Movie, MovieInfo>>().FirstOrDefault(p => p.Name == "TheMovieDb");
        if (provider == null || !current()) return null;
        var results = await provider.GetSearchResults(Search(), token).ConfigureAwait(false);
        // Jellyfin can return only a TMDb ID for an IMDb lookup. Read that
        // exact record to verify the IMDb ID before accepting its artwork.
        var expected = this;
        if (Imdb != null && Tmdb == null)
        {
            var hits = results.Take(2).ToArray();
            if (hits.Length != 1 || Year.HasValue && hits[0].ProductionYear > 0 && hits[0].ProductionYear != Year
                || WatchProviders.From(hits[0].ProviderIds) is not { Tmdb: { } movieId } match) return null;
            expected = this with { Tmdb = movieId };
            if (match.Imdb == null && current())
                results = await provider.GetSearchResults(expected.Search(), token).ConfigureAwait(false);
            else results = hits;
        }
        if (expected.Select(results) is not { } url || !current()) return null;
        return await provider.GetImageResponse(url, token).ConfigureAwait(false);
    }
}
