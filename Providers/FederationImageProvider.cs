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
    /// Provides peer image URLs and local references to external artwork.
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
            Configuration.ServerKind Kind, Guid RemoteItemId, string NativeId, ImageType Type);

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
                && _federationManager.Cache.GetEntryByKey(key) is { } entry
                && entry.GetSourcesSnapshot().Any(IsRemoteImageSource);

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
            if (!_federationManager.IsFederatedItem(item))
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
                    .OrderBy(source => ReferenceEquals(source, preferred) ? 0 : 1)
                    .ThenBy(source => source.Priority)
                    .ToList();

                var all = new List<RemoteImageInfo>();
                foreach (var source in usable)
                {
                    try
                    {
                        all.AddRange(await GetImagesForSourceAsync(item, entry, source, cancellationToken).ConfigureAwait(false));
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[Federation] Images from server {ServerId} unavailable for {Name}", source.ServerId, item.Name);
                    }
                }

                return all;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Federation] Error getting images for {Name}", item.Name);
                return Enumerable.Empty<RemoteImageInfo>();
            }
        }

        private async Task<IEnumerable<RemoteImageInfo>> GetImagesForSourceAsync(
            BaseItem item,
            Services.FederatedCacheEntry entry,
            Services.FederatedSource source,
            CancellationToken cancellationToken)
        {
            {
                var server = ImageServer(source.ServerId);
                if (server == null)
                {
                    return Enumerable.Empty<RemoteImageInfo>();
                }

                // A non-Jellyfin source (Plex today) has no "Peer" gateway of its
                // own to hotlink through - it's a different product entirely -
                // so its images are resolved directly against its own native API
                // via the external-provider abstraction instead.
                var externalProvider = _externalCatalogs.For(server);

                if (externalProvider != null)
                {
                    var nativeId = entry.GetNativeId(source);
                    if (string.IsNullOrWhiteSpace(nativeId))
                    {
                        return Enumerable.Empty<RemoteImageInfo>();
                    }

                    var externalImages = await externalProvider.GetImagesAsync(server, nativeId, cancellationToken).ConfigureAwait(false);
                    if (externalImages == null)
                    {
                        return Enumerable.Empty<RemoteImageInfo>();
                    }

                    var externalResult = new List<RemoteImageInfo>();
                    lock (ArtworkWriteLock)
                    {
                        // MemoryCache rejects new entries at capacity rather than evicting
                        // synchronously. Make room for both images before publishing either.
                        if (Artwork.Count > ArtworkCapacity - 2) Artwork.Compact(0.05);
                        AddArtwork(externalImages.PrimaryUrl, ImageType.Primary);
                        AddArtwork(externalImages.BackdropUrl, ImageType.Backdrop);
                    }
                    return externalResult;

                    void AddArtwork(string? upstream, ImageType type)
                    {
                        if (string.IsNullOrWhiteSpace(upstream)) return;

                        var url = ArtworkScheme + Guid.NewGuid().ToString("N");
                        var reference = new ArtworkReference(entry.Key, server.Id, server.Url, server.Kind,
                            source.RemoteItemId, nativeId, type);
                        Artwork.Set(url, reference, new MemoryCacheEntryOptions()
                            .SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(15)));
                        if (Artwork.TryGetValue(url, out var stored) && ReferenceEquals(stored, reference))
                        {
                            externalResult.Add(new RemoteImageInfo { Url = url, Type = type, ProviderName = Name });
                        }
                    }
                }

                if (server.Kind != Configuration.ServerKind.Jellyfin)
                {
                    return Enumerable.Empty<RemoteImageInfo>();
                }

                var client = _federationManager.GetClient(source.ServerId);
                if (client == null)
                {
                    return Enumerable.Empty<RemoteImageInfo>();
                }

                var actingUserId = await ResolveLocalUserId().ConfigureAwait(false);
                var actingUser = actingUserId?.ToString("N");
                var remoteItem = await client.GetItemAsync(
                    source.RemoteItemId.ToString(),
                    cancellationToken: cancellationToken,
                    localActingUserId: actingUser).ConfigureAwait(false);
                if (remoteItem == null)
                {
                    return Enumerable.Empty<RemoteImageInfo>();
                }

                // Images used to hotlink straight to the remote's native
                // /Items/{id}/Images/{type} endpoint, optionally with server.ApiKey
                // appended as a raw api_key (RemoteServer.RequireApiKeyForImages).
                // Under the federation-token model that key is no longer a real
                // Jellyfin credential - it would just 401 for anyone with that
                // option on, and was an unauthenticated hotlink to the friend's
                // own native API for anyone without it. Every image now goes
                // through the token-gated Peer/Images gateway with an
                // Image-purpose token DirectStream will not honor for video/audio:
                // mint one short-lived, single-item-scoped token and reuse it
                // across every image URL for this item, rather than minting one
                // per image. The acting user is forwarded so per-remote-user
                // visibility rules apply at mint time.
                var itemId = source.RemoteItemId.ToString();
                var (imageToken, _) = await client.GetImageTokenAsync(itemId, cancellationToken, localActingUserId: actingUser).ConfigureAwait(false);
                if (imageToken == null)
                {
                    _logger.LogWarning("[Federation] Could not obtain an image token from {ServerName} for {Name}; no images will be shown", server.Name, item.Name);
                    return Enumerable.Empty<RemoteImageInfo>();
                }

                var images = new List<RemoteImageInfo>();
                var baseUrl = server.Url.TrimEnd('/');
                var tokenParam = $"token={Uri.EscapeDataString(imageToken)}";

                if (remoteItem.ImageTags?.ContainsKey(ImageType.Primary) == true)
                {
                    images.Add(new RemoteImageInfo
                    {
                        Url = $"{baseUrl}/Plugins/Federation/Peer/Images/{itemId}/{ImageType.Primary}?{tokenParam}&tag={Uri.EscapeDataString(remoteItem.ImageTags[ImageType.Primary])}",
                        Type = ImageType.Primary,
                        ProviderName = Name
                    });
                }

                if (remoteItem.BackdropImageTags != null)
                {
                    for (int i = 0; i < remoteItem.BackdropImageTags.Length; i++)
                    {
                        images.Add(new RemoteImageInfo
                        {
                            Url = $"{baseUrl}/Plugins/Federation/Peer/Images/{itemId}/Backdrop/{i}?{tokenParam}&tag={Uri.EscapeDataString(remoteItem.BackdropImageTags[i])}",
                            Type = ImageType.Backdrop,
                            ProviderName = Name
                        });
                    }
                }

                foreach (var imageType in new[] { ImageType.Banner, ImageType.Thumb, ImageType.Logo, ImageType.Art })
                {
                    if (remoteItem.ImageTags?.ContainsKey(imageType) == true)
                    {
                        images.Add(new RemoteImageInfo
                        {
                            Url = $"{baseUrl}/Plugins/Federation/Peer/Images/{itemId}/{imageType}?{tokenParam}&tag={Uri.EscapeDataString(remoteItem.ImageTags[imageType])}",
                            Type = imageType,
                            ProviderName = Name
                        });
                    }
                }

                return images;
            }
        }

        /// <inheritdoc />
        public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken cancellationToken)
        {
            if (url.StartsWith(ArtworkScheme, StringComparison.OrdinalIgnoreCase))
            {
                return GetExternalImageResponse(url, cancellationToken);
            }

            // Do not buffer an unbounded friend-controlled image before Jellyfin
            // sees the response. The caller consumes and disposes the stream.
            return ImageClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }

        private Configuration.RemoteServer? ResolveArtworkServer(ArtworkReference reference)
        {
            var server = ImageServer(reference.ServerId);
            if (server == null || server.Kind != reference.Kind || server.Url != reference.ServerUrl
                || _federationManager.Cache.GetEntryByKey(reference.Key) is not { } entry)
            {
                return null;
            }

            return entry.GetSourcesSnapshot().Any(s => s.ServerId == reference.ServerId
                && s.RemoteItemId == reference.RemoteItemId && entry.GetNativeId(s) == reference.NativeId)
                ? server : null;
        }

        private async Task<HttpResponseMessage> GetExternalImageResponse(string url, CancellationToken cancellationToken)
        {
            if (!Artwork.TryGetValue<ArtworkReference>(url, out var reference) || reference == null
                || ResolveArtworkServer(reference) is not { } server
                || _externalCatalogs.For(server) is not { } provider)
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            var images = await provider.GetImagesAsync(server, reference.NativeId, cancellationToken).ConfigureAwait(false);
            var upstream = reference.Type == ImageType.Primary ? images?.PrimaryUrl : images?.BackdropUrl;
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
            if (!response.IsSuccessStatusCode)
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
