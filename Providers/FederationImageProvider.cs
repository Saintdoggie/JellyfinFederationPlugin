using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Providers
{
    /// <summary>
    /// Publishes opaque, short-lived artwork references. Fetches stay server-side.
    /// </summary>
    public class FederationImageProvider : IRemoteImageProvider, IHasOrder
    {
        // Shared for the app lifetime; image responses are disposed by the caller.
        private static readonly HttpClient SharedHttpClient = new HttpClient(Services.FederationHttp.Handler());

        // Image chooser metadata is public. Keep only the lookup identity, never
        // a credential-bearing URL, even in the short-lived server-side cache.
        private const string ArtworkScheme = "federation-art://";
        internal const int ArtworkCapacity = 16_384;
        private static readonly MemoryCache Artwork = new(new MemoryCacheOptions { SizeLimit = ArtworkCapacity });
        private static readonly Lock ArtworkWriteLock = new();
        private sealed record ArtworkReference(string Key, string ServerId, string ServerUrl,
            Configuration.ServerKind Kind, Guid RemoteItemId, string? NativeId, ImageType Type,
            string? Revision, string Account, string FederationId, Guid? Viewer, int? Index = null);

        internal HttpClient ImageClient { get; init; } = SharedHttpClient;

        private readonly ILogger<FederationImageProvider> _logger;
        private readonly Services.FederationLibraryManager _federationManager;
        private readonly Services.ExternalCatalogRegistry _externalCatalogs;
        private readonly IHttpContextAccessor? _httpContextAccessor;
        private readonly IAuthorizationContext? _authorizationContext;

        /// <summary>
        /// Initializes a new instance of the <see cref="FederationImageProvider"/> class.
        /// </summary>
        public FederationImageProvider(
            ILogger<FederationImageProvider> logger,
            Services.FederationLibraryManager federationManager,
            Services.ExternalCatalogRegistry externalCatalogs,
            IHttpContextAccessor? httpContextAccessor = null,
            IAuthorizationContext? authorizationContext = null)
        {
            _logger = logger;
            _federationManager = federationManager;
            _externalCatalogs = externalCatalogs;
            _httpContextAccessor = httpContextAccessor;
            _authorizationContext = authorizationContext;
        }

        /// <summary>
        /// Resolves the local user whose request triggered this image lookup, when
        /// one is available. Same source as
        /// <see cref="Services.FederationMediaSourceProvider"/> so per-remote-user
        /// rules are applied at image-token mint time instead of minting a
        /// userless token that skips those rules.
        /// </summary>
        private async Task<Guid?> ResolveLocalUserId()
        {
            try
            {
                var context = _httpContextAccessor?.HttpContext;
                if (context == null || _authorizationContext == null)
                {
                    return null;
                }

                var info = await _authorizationContext.GetAuthorizationInfo(context).ConfigureAwait(false);
                return info != null && info.UserId != Guid.Empty ? info.UserId : null;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Could not resolve the local acting user for an image-token mint");
                return null;
            }
        }

        /// <inheritdoc />
        public string Name => "Federation";

        /// <inheritdoc />
        public int Order => 0;

        /// <inheritdoc />
        public bool Supports(BaseItem item)
            => Services.FederationLibraryManager.GetFederationKey(item) is { } key
                && !Services.FederationArtworkService.PersonalArt(item)
                && _federationManager.Cache.GetEntryByKey(key) is { } entry
                && entry.GetSourcesSnapshot().Any(s => IsRemoteImageSource(s) && Services.FederationArtworkService.Permitted(_federationManager, entry, s));

        // Flex artwork is mirrored locally; a Jellyfin scan (or image chooser)
        // must not probe the account or expose its upstream image URLs.
        private bool IsRemoteImageSource(Services.FederatedSource source) => ImageServer(source.ServerId) != null;

        private Configuration.RemoteServer? ImageServer(string serverId)
            => _federationManager.GetServer(serverId) is { Enabled: true } server
                && !Services.FlexPrivacy.IsFlex(server)
                && Services.FederationItemPersistenceService.AvailabilityOverride?.IsOffline(serverId) != true
                ? server : null;

        /// <inheritdoc />
        public IEnumerable<ImageType> GetSupportedImages(BaseItem item)
        {
            return new[]
            {
                ImageType.Primary,
                ImageType.Backdrop,
                ImageType.Banner,
                ImageType.Thumb,
                ImageType.Logo,
                ImageType.Art
            };
        }

        /// <inheritdoc />
        public async Task<IEnumerable<RemoteImageInfo>> GetImages(BaseItem item, CancellationToken cancellationToken)
        {
            if (!_federationManager.IsFederatedItem(item) || Services.FederationArtworkService.PersonalArt(item))
            {
                return Enumerable.Empty<RemoteImageInfo>();
            }

            try
            {
                var key = Services.FederationLibraryManager.GetFederationKey(item);
                var entry = key == null ? null : _federationManager.Cache.GetEntryByKey(key);
                if (entry == null)
                {
                    return Enumerable.Empty<RemoteImageInfo>();
                }

                // Every eligible peer for this title contributes its own cover art,
                // not just one: the preferred source's art comes first (Jellyfin takes
                // the first image of a type as the default) and every other server's
                // art follows, so it can be picked from the image chooser.
                var preferred = _federationManager.GetPlaybackSource(entry);
                var usable = entry.GetSourcesSnapshot()
                    .Where(IsRemoteImageSource)
                    .Where(source => Services.FederationArtworkService.Permitted(_federationManager, entry, source))
                    .OrderBy(source => Services.FederationArtworkService.Rank(entry, source))
                    .ThenBy(source => ReferenceEquals(source, preferred) ? 0 : 1)
                    .ThenBy(source => source.Priority)
                    .ToList();

                var all = new List<RemoteImageInfo>();
                foreach (var source in usable)
                {
                    try
                    {
                        all.AddRange(await GetImagesForSourceAsync(entry, source, cancellationToken).ConfigureAwait(false));
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        _logger.LogWarning("[Federation] Source artwork unavailable for {ItemId}", item.Id);
                    }
                }

                return Services.FederationArtworkService.PersonalArt(item) ? [] : all;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError("[Federation] Error getting images for {ItemId}", item.Id);
                return Enumerable.Empty<RemoteImageInfo>();
            }
        }

        private async Task<IEnumerable<RemoteImageInfo>> GetImagesForSourceAsync(
            Services.FederatedCacheEntry entry,
            Services.FederatedSource source,
            CancellationToken cancellationToken)
        {
            var viewer = await ResolveLocalUserId().ConfigureAwait(false);
            var server = ImageServer(source.ServerId);
            if (server == null || !Services.FederationArtworkService.Permitted(_federationManager, entry, source)) return [];

            var nativeId = server.Kind == Configuration.ServerKind.Jellyfin ? null : entry.GetNativeId(source);
            var identity = new ArtworkReference(entry.Key, server.Id, server.Url, server.Kind, source.RemoteItemId,
                nativeId, ImageType.Primary, source.LinkedRevision, server.UserId, server.FederationId, viewer);
            var choices = new List<(ImageType Type, int? Index)>();
            if (server.Kind == Configuration.ServerKind.Jellyfin)
            {
                if (_federationManager.GetClient(source.ServerId) is not { } client) return [];
                var remote = await client.GetItemAsync(source.RemoteItemId.ToString(), cancellationToken: cancellationToken,
                    localActingUserId: viewer?.ToString("N")).ConfigureAwait(false);
                if (remote == null) return [];
                if (remote.ImageTags?.ContainsKey(ImageType.Primary) == true) choices.Add((ImageType.Primary, null));
                for (int i = 0; i < Math.Min(32, remote.BackdropImageTags?.Length ?? 0); i++) choices.Add((ImageType.Backdrop, i));
                foreach (var type in new[] { ImageType.Banner, ImageType.Thumb, ImageType.Logo, ImageType.Art })
                    if (remote.ImageTags?.ContainsKey(type) == true) choices.Add((type, null));
            }
            else
            {
                if (string.IsNullOrWhiteSpace(nativeId) || _externalCatalogs.For(server) is not { } provider) return [];
                var external = await provider.GetImagesAsync(server, nativeId, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(external?.PrimaryUrl)) choices.Add((ImageType.Primary, null));
                if (!string.IsNullOrWhiteSpace(external?.BackdropUrl)) choices.Add((ImageType.Backdrop, null));
            }

            if (ResolveArtworkServer(identity) != server) return [];
            var images = new List<RemoteImageInfo>();
            lock (ArtworkWriteLock)
            {
                // MemoryCache rejects inserts at capacity. Publish only resolvable references.
                if (Artwork.Count > ArtworkCapacity - choices.Count) Artwork.Compact(0.05);
                foreach (var (type, index) in choices)
                {
                    var reference = identity with { Type = type, Index = index };
                    var url = ArtworkScheme + Guid.NewGuid().ToString("N");
                    Artwork.Set(url, reference, new MemoryCacheEntryOptions()
                        .SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(15)));
                    if (Artwork.TryGetValue(url, out var stored) && ReferenceEquals(stored, reference))
                        images.Add(new RemoteImageInfo { Url = url, Type = type, ProviderName = Name });
                }
            }
            return images;
        }

        private Configuration.RemoteServer? ResolveArtworkServer(ArtworkReference reference)
        {
            var server = ImageServer(reference.ServerId);
            if (server == null || server.Kind != reference.Kind || server.Url != reference.ServerUrl
                || server.UserId != reference.Account || server.FederationId != reference.FederationId
                || _federationManager.Cache.GetEntryByKey(reference.Key) is not { } entry)
            {
                return null;
            }

            return entry.GetSourcesSnapshot().Any(s => s.ServerId == reference.ServerId
                && s.RemoteItemId == reference.RemoteItemId && s.LinkedRevision == reference.Revision
                && (server.Kind == Configuration.ServerKind.Jellyfin || entry.GetNativeId(s) == reference.NativeId)
                && Services.FederationArtworkService.Permitted(_federationManager, entry, s))
                ? server : null;
        }

        public async Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken cancellationToken)
        {
            if (!Artwork.TryGetValue<ArtworkReference>(url, out var reference) || reference == null
                || ResolveArtworkServer(reference) is not { } server) return new(HttpStatusCode.NotFound);

            var viewer = await ResolveLocalUserId().ConfigureAwait(false);
            if (viewer != reference.Viewer || ResolveArtworkServer(reference) != server) return new(HttpStatusCode.NotFound);
            string? upstream;
            if (server.Kind == Configuration.ServerKind.Jellyfin)
            {
                // Bind the image-purpose token to the acting viewer at use, not
                // to the last person who happened to open an image chooser.
                if (_federationManager.GetClient(server.Id) is not { } client) return new(HttpStatusCode.NotFound);
                var id = reference.RemoteItemId.ToString("N");
                var (token, _) = await client.GetImageTokenAsync(id, cancellationToken, localActingUserId: viewer?.ToString("N")).ConfigureAwait(false);
                if (string.IsNullOrEmpty(token)) return new(HttpStatusCode.NotFound);
                var suffix = reference.Index.HasValue ? "/" + reference.Index.Value : string.Empty;
                upstream = $"{reference.ServerUrl.TrimEnd('/')}/Plugins/Federation/Peer/Images/{id}/{reference.Type}{suffix}?token={Uri.EscapeDataString(token)}";
            }
            else
            {
                if (_externalCatalogs.For(server) is not { } provider || reference.NativeId == null) return new(HttpStatusCode.NotFound);
                var images = await provider.GetImagesAsync(server, reference.NativeId, cancellationToken).ConfigureAwait(false);
                upstream = reference.Type == ImageType.Primary ? images?.PrimaryUrl : images?.BackdropUrl;
            }
            // The source may have changed during lookup. Only use the current
            // catalog's URL under the original configured server and base path.
            if (ResolveArtworkServer(reference) != server
                || !Uri.TryCreate(reference.ServerUrl.TrimEnd('/') + "/", UriKind.Absolute, out var origin)
                || !Uri.TryCreate(upstream, UriKind.Absolute, out var target)
                || target.Scheme is not ("https" or "http") || target.UserInfo.Length != 0 || !origin.IsBaseOf(target))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            var response = await ImageClient.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || ResolveArtworkServer(reference) != server)
            {
                response.Dispose();
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            // Don't return the authenticated request or upstream locations to Jellyfin.
            response.RequestMessage = null;
            response.Headers.Location = null;
            response.Content.Headers.ContentLocation = null;
            return response;
        }
    }
}
