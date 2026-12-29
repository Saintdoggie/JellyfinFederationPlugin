using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Copies source-controlled artwork into Jellyfin's local image store.
    /// Remote-image providers alone are not enough for programmatically-created
    /// items: Jellyfin does not automatically run an image refresh after
    /// <c>CreateItems</c>.
    /// </summary>
    public class FederationArtworkService
    {
        private static readonly HttpClient ImageHttpClient = new(FederationHttp.Handler()) { Timeout = TimeSpan.FromSeconds(20) };
        private static readonly TimeSpan FlexPosterSpacing = TimeSpan.FromMilliseconds(250);
        private static readonly TimeSpan FailedFlexPosterCooldown = TimeSpan.FromHours(6);
        private static readonly TimeSpan PosterBudget = TimeSpan.FromSeconds(30);
        // Larger than the number of attempts the pacing gate permits in six hours.
        private const int MaxFailedFlexPosters = 100_000;
        private readonly SemaphoreSlim _flexPosterGate = new(1, 1);
        private readonly Lock _failedFlexPostersLock = new();
        private readonly Dictionary<string, long> _failedFlexPosters = new(StringComparer.Ordinal);
        private readonly Queue<string> _failedFlexPosterOrder = new();
        private long? _lastFlexPosterFinished;

        internal TimeProvider Clock { get; init; } = TimeProvider.System;
        internal const string PrimaryImageTagProviderId = "FederationPrimaryImageTag";

        private readonly ILogger<FederationArtworkService> _logger;
        private readonly FederationLibraryManager _federationManager;
        private readonly ExternalCatalogRegistry _externalCatalogs;
        private readonly IProviderManager _providerManager;

        public FederationArtworkService(
            ILogger<FederationArtworkService> logger,
            FederationLibraryManager federationManager,
            ExternalCatalogRegistry externalCatalogs,
            IProviderManager providerManager)
        {
            _logger = logger;
            _federationManager = federationManager;
            _externalCatalogs = externalCatalogs;
            _providerManager = providerManager;
        }

        /// <summary>
        /// Saves the exact current external-source poster when it is missing or
        /// its source tag changed. Returns true when the item's private marker
        /// provider id changed and therefore needs persisting.
        /// </summary>
        public Task<bool> SyncPrimaryImageAsync(
            BaseItem item,
            FederatedCacheEntry entry,
            CancellationToken cancellationToken)
            => SyncPrimaryImageAsync(item, entry, null, cancellationToken);

        internal async Task<bool> SyncPrimaryImageAsync(BaseItem item, FederatedCacheEntry entry,
            MoviePosterIndex? covers, CancellationToken cancellationToken)
        {
            if (PersonalArt(item)) return false;
            foreach (var source in ArtworkSources(entry))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await TryPosterAsync(item, entry, source, cancellationToken).ConfigureAwait(false);
                if (result.HasValue) return result.Value;
            }

            // Use a unique, permitted catalog poster only when this movie
            // has no usable art of its own. Both entries must stay eligible.
            var marker = item.GetProviderId(PrimaryImageTagProviderId);
            var borrowed = marker?.StartsWith("matched:", StringComparison.Ordinal) == true;
            if (covers != null && (borrowed || marker == "placeholder:1" || !item.HasImage(ImageType.Primary, 0))
                && covers.Match(entry) is { } donor)
            {
                bool TargetCurrent() => covers.Match(entry) == donor
                    && entry.GetSourcesSnapshot() is [var original] && Permitted(_federationManager, entry, original, false);
                if (TargetCurrent())
                {
                    foreach (var source in ArtworkSources(donor))
                    {
                        if (string.IsNullOrEmpty(source.PrimaryImageTag) || source.LinkedRevision != null) continue;
                        var result = await TryPosterAsync(item, donor, source, cancellationToken, TargetCurrent).ConfigureAwait(false);
                        if (result.HasValue) return result.Value;
                    }
                    if (borrowed && donor.GetSourcesSnapshot().Any(s =>
                        marker == $"matched:{s.ServerId}:{s.RemoteItemId:N}:{s.PrimaryImageTag}"
                        && Permitted(_federationManager, donor, s, false))) return false;
                }
            }

            // A primary prevents the host from extracting an arbitrary video frame.
            // Never replace existing artwork on a failed fetch. A real poster on a
            // later sync has a different marker and supersedes this fallback.
            var denied = item.GetProviderId(PrimaryImageTagProviderId) is { } oldTag
                && oldTag != "placeholder:1" && item.GetProviderId(ImageStamp) != null
                && !entry.GetSourcesSnapshot().Any(s => oldTag.StartsWith($"{s.ServerId}:{s.RemoteItemId:N}:", StringComparison.Ordinal)
                    && Permitted(_federationManager, entry, s, requireOnline: false));
            if (!denied && (entry.ItemType is not ("Movie" or "Series" or "Season") || item.HasImage(ImageType.Primary, 0))) return false;
            try
            {
                using var resource = typeof(FederationArtworkService).Assembly.GetManifestResourceStream("Federation.CoverUnavailable.png");
                if (resource == null) return false;
                using var png = new MemoryStream();
                await resource.CopyToAsync(png, cancellationToken).ConfigureAwait(false);
                if (PersonalArt(item)) return false;
                png.Position = 0;
                await _providerManager.SaveImage(item, png, "image/png", ImageType.Primary, null, cancellationToken).ConfigureAwait(false);
                MarkPoster(item, "placeholder:1");
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("[Federation] Could not save the local cover placeholder for {ItemId}", item.Id);
                return false;
            }
        }

        private const string ImageStamp = "FederationPosterStamp";

        // A user can replace a mirrored poster without clearing its provider id.
        // Remember only a digest of the image Jellyfin actually saved, not its path.
        private static string? Stamp(BaseItem item) => item.GetImageInfo(ImageType.Primary, 0) is { } image
            ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes($"{image.Path}|{image.DateModified.Ticks}"))) : null;

        private static void MarkPoster(BaseItem item, string tag)
        {
            item.SetProviderId(PrimaryImageTagProviderId, tag);
            if (Stamp(item) is { } stamp) item.SetProviderId(ImageStamp, stamp);
        }

        internal static bool PersonalArt(BaseItem item) => item.HasImage(ImageType.Primary, 0)
            && (string.IsNullOrWhiteSpace(item.GetProviderId(PrimaryImageTagProviderId))
                || (item.GetProviderId(ImageStamp) is { Length: > 0 } stamp && stamp != Stamp(item)));

        // A poster imported by Jellyfin is shared, not private to the person
        // initiating a refresh. Never import viewer-restricted artwork.
        internal static bool Permitted(FederationLibraryManager manager, FederatedCacheEntry entry, FederatedSource source, bool requireOnline = true)
            => manager.GetServer(source.ServerId) is { Enabled: true } server && !LinkCatalog.IsHiddenLinkedSource(server)
                && (!requireOnline || FederationItemPersistenceService.AvailabilityOverride?.IsOffline(server.Id) != true)
                && !Hidden(entry.Key) && !Hidden(entry.SplitFromKey)
                && !Hidden(manager.Cache.TryGetLocalKeyForRemoteItem(source.ServerId, source.RemoteItemId))
                && manager.Cache.GetEntryByKey(entry.Key)?.GetSourcesSnapshot().Contains(source) == true
                && RemoteAccessControlService.IsAllowedForEveryConfiguredUser(server, entry.MappingName,
                    source.RemoteItemId, entry.Metadata.OfficialRating, manager.Cache);

        private static bool Hidden(string? key) => key != null &&
            Plugin.Instance?.Configuration.HiddenFederatedItemIds?.Contains(key, StringComparer.OrdinalIgnoreCase) == true;

        // Prefer actual tagged artwork of the correct shape over an unknown
        // thumbnail or frame. Keep configured source priority as the tiebreaker.
        internal static int Rank(FederatedCacheEntry entry, FederatedSource source)
        {
            if (string.IsNullOrWhiteSpace(SourceTag(entry, source))) return 3000;
            if (source.PrimaryImageAspectRatio is not > 0 or >= 100) return 1000;
            var ratio = source.PrimaryImageAspectRatio.Value;
            if (!double.IsFinite(ratio)) return 1000;
            var goal = entry.ItemType switch
            {
                "Episode" => 16d / 9,
                "Movie" or "Season" or "Series" => 2d / 3,
                "MusicAlbum" or "Audio" => 1d,
                _ => 0d
            };
            if (goal == 0) return 1000;
            if ((goal > 1 && ratio <= 1) || (goal < 1 && ratio >= 1)) return 2000;
            // Compare relative shape, independent of which side needs cropping.
            // Near-identical artwork keeps the existing priority tiebreaker.
            return (int)Math.Round(100 * (1 - Math.Min(goal, ratio) / Math.Max(goal, ratio)));
        }

        // null = no usable poster here; false = the current cached poster is correct.
        private async Task<bool?> TryPosterAsync(BaseItem item, FederatedCacheEntry entry, FederatedSource source, CancellationToken cancellationToken,
            Func<bool>? targetCurrent = null)
        {
            var server = _federationManager.GetServer(source.ServerId);
            var provider = server == null ? null : _externalCatalogs.For(server);
            var nativeId = entry.GetNativeId(source);
            if (server == null || !server.Enabled
                || provider == null && server.Kind != ServerKind.Jellyfin
                || provider != null && string.IsNullOrWhiteSpace(nativeId))
            {
                return null;
            }

            var original = (server.Url, server.UserId, server.FederationId, server.Kind, server.ApiKey, source.LinkedRevision);
            var sourceTag = SourceTag(entry, source);
            bool Current() => (targetCurrent == null || targetCurrent()) && Permitted(_federationManager, entry, source)
                && _federationManager.GetServer(source.ServerId) is { } current
                && original == (current.Url, current.UserId, current.FederationId, current.Kind, current.ApiKey, source.LinkedRevision)
                && entry.GetNativeId(source) == nativeId && SourceTag(entry, source) == sourceTag;
            var tag = $"{source.ServerId}:{source.RemoteItemId:N}:{sourceTag ?? $"native:{nativeId}"}";
            if (targetCurrent != null) tag = "matched:" + tag;
            var savedTag = item.GetProviderId(PrimaryImageTagProviderId);
            if (item.HasImage(ImageType.Primary, 0)
                && !string.IsNullOrWhiteSpace(sourceTag)
                && string.Equals(savedTag, tag, StringComparison.Ordinal))
            {
                return false;
            }

            // A known failure can fall back immediately, even during an unrelated download.
            var isFlex = FlexPrivacy.IsFlex(server);
            if (isFlex && IsFlexPosterCoolingDown(tag)) return null;

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var stream = new MemoryStream();
            try
            {
                string? mimeType;
                if (isFlex)
                {
                    var poster = new FlexPoster(entry.Key, server.Id, server.Url, server.UserId, source.RemoteItemId, nativeId!, sourceTag);
                    mimeType = await DownloadFlexPosterAsync(poster, tag, stream, budget, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    budget.CancelAfter(PosterBudget);
                    using var response = provider != null
                        ? await provider.GetPrimaryImageResponseAsync(server, nativeId!, budget.Token).ConfigureAwait(false)
                        : await GetJellyfinPosterAsync(source, server.Url, MaxWidthFor(entry.ItemType), Current, budget.Token).ConfigureAwait(false);
                    mimeType = await ReadPosterAsync(response, stream, budget.Token).ConfigureAwait(false);
                }

                if (mimeType == null || !Current()) return null;
                if (PersonalArt(item)) return false;
                stream.Position = 0;
                // The Flex gate is already released. Only image bytes, not
                // upstream credentials or URLs, enter Jellyfin's local cache.
                await _providerManager.SaveImage(
                    item,
                    stream,
                    mimeType,
                    ImageType.Primary,
                    null,
                    budget.Token).ConfigureAwait(false);

                MarkPoster(item, tag);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                _logger.LogWarning(
                    "[Federation] Could not refresh source poster for {ItemName} from {ServerName}",
                    item.Name,
                    isFlex ? FlexPrivacy.Alias(server.Id) : server.Name);
                return null;
            }
        }

        private static string? SourceTag(FederatedCacheEntry entry, FederatedSource source)
            => source.PrimaryImageTag ?? (ReferenceEquals(source, entry.GetPrimarySource()) ? entry.Metadata.PrimaryImageTag : null);

        private readonly record struct FlexPoster(string Key, string ServerId, string Url, string UserId,
            Guid RemoteItemId, string NativeId, string? ImageTag);

        private async Task<string?> DownloadFlexPosterAsync(
            FlexPoster poster, string tag, MemoryStream stream,
            CancellationTokenSource budget, CancellationToken cancellationToken)
        {
            await _flexPosterGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Another caller may have failed this same tag while we waited for the gate.
                if (IsFlexPosterCoolingDown(tag)) return null;
                if (_lastFlexPosterFinished is { } last)
                {
                    var delay = FlexPosterSpacing - Clock.GetElapsedTime(last);
                    if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
                // The queue and spacing delay can outlive a configuration or catalog change.
                // Resolve fresh credentials only for the same account and exact poster.
                var server = _federationManager.GetServer(poster.ServerId);
                if (server is not { Enabled: true, Kind: ServerKind.JellyfinAccount }
                    || server.Url != poster.Url || server.UserId != poster.UserId
                    || FederationItemPersistenceService.AvailabilityOverride?.IsOffline(poster.ServerId) == true
                    || _externalCatalogs.For(server) is not { } provider
                    || _federationManager.Cache.GetEntryByKey(poster.Key) is not { } entry
                    || entry.ItemType == "Episode" || string.IsNullOrWhiteSpace(poster.ImageTag)
                    || !entry.GetSourcesSnapshot().Any(s => s.ServerId == poster.ServerId && s.RemoteItemId == poster.RemoteItemId
                        && entry.GetNativeId(s) == poster.NativeId && SourceTag(entry, s) == poster.ImageTag && Permitted(_federationManager, entry, s)))
                {
                    return null;
                }

                budget.CancelAfter(PosterBudget);
                var downloaded = false;
                try
                {
                    using var response = await provider.GetPrimaryImageResponseAsync(server, poster.NativeId, budget.Token).ConfigureAwait(false);
                    var mimeType = await ReadPosterAsync(response, stream, budget.Token).ConfigureAwait(false);
                    budget.Token.ThrowIfCancellationRequested();
                    downloaded = mimeType != null;
                    return mimeType;
                }
                finally
                {
                    var finishedAt = Clock.GetTimestamp();
                    _lastFlexPosterFinished = finishedAt;
                    if (!downloaded && !cancellationToken.IsCancellationRequested)
                    {
                        RecordFailedFlexPoster(tag, finishedAt);
                    }
                }
            }
            finally
            {
                _flexPosterGate.Release();
            }
        }

        private bool IsFlexPosterCoolingDown(string tag)
        {
            lock (_failedFlexPostersLock)
            {
                return _failedFlexPosters.TryGetValue(tag, out var failedAt)
                    && Clock.GetElapsedTime(failedAt) < FailedFlexPosterCooldown;
            }
        }

        private void RecordFailedFlexPoster(string tag, long failedAt)
        {
            lock (_failedFlexPostersLock)
            {
                while (_failedFlexPosterOrder.TryPeek(out var oldest) && (_failedFlexPosters.Count >= MaxFailedFlexPosters
                    || Clock.GetElapsedTime(_failedFlexPosters[oldest], failedAt) >= FailedFlexPosterCooldown))
                {
                    _failedFlexPosters.Remove(_failedFlexPosterOrder.Dequeue());
                }

                _failedFlexPosters.Add(tag, failedAt);
                _failedFlexPosterOrder.Enqueue(tag);
            }
        }

        private static async Task<string?> ReadPosterAsync(HttpResponseMessage? response, MemoryStream stream, CancellationToken cancellationToken)
        {
            if (response == null || !response.IsSuccessStatusCode) return null;

            var mimeType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            if (mimeType.ToLowerInvariant() is not ("image/jpeg" or "image/png" or "image/webp" or "image/jpg" or "image/avif")
                || response.Content.Headers.ContentLength > MaxPosterBytes) return null;

            // Read at most the cap, so a friend can't stream an endless body into memory.
            using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[81920];
            int read;
            while ((read = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (stream.Length + read > MaxPosterBytes) return null;
                stream.Write(buffer, 0, read);
            }

            return stream.Length > 0 ? mimeType : null;
        }

        /// <summary>
        /// Width an image is fetched at, or null when the item has no useful
        /// artwork size. Jellyfin cannot load a library item's image lazily:
        /// saving the item fetches it into the local image store at once. Keep
        /// posters sharp on high-DPI/TV layouts without downloading multi-thousand
        /// pixel originals for every movie, series and season during a first sync.
        /// </summary>
        internal static int? MaxWidthFor(string? itemType)
        {
            if (string.Equals(itemType, "Episode", StringComparison.OrdinalIgnoreCase))
            {
                return EpisodeImageMaxWidth;
            }

            return itemType is "Movie" or "Series" or "Season" ? PrimaryImageMaxWidth : null;
        }

        internal const int EpisodeImageMaxWidth = 640;
        internal const int PrimaryImageMaxWidth = 1000;

        /// <summary>Largest poster accepted from a friend's server.</summary>
        internal const int MaxPosterBytes = 20 * 1024 * 1024;

        internal static string BuildPosterUrl(string serverUrl, Guid remoteItemId, string token, int? maxWidth)
            => $"{serverUrl.TrimEnd('/')}/Plugins/Federation/Peer/Images/{remoteItemId:N}/Primary?token={Uri.EscapeDataString(token)}"
                + (maxWidth.HasValue ? $"&maxWidth={maxWidth.Value}" : string.Empty);

        private async Task<HttpResponseMessage?> GetJellyfinPosterAsync(
            FederatedSource source, string serverUrl, int? maxWidth, Func<bool> current, CancellationToken cancellationToken)
        {
            var client = _federationManager.GetClient(source.ServerId);
            if (client == null) return null;
            var (token, _) = await client.GetImageTokenAsync(source.RemoteItemId.ToString("N"), cancellationToken).ConfigureAwait(false);
            if (token == null || !current()) return null;
            var url = BuildPosterUrl(serverUrl, source.RemoteItemId, token, maxWidth);
            var response = await ImageHttpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return response;
            response.Dispose();
            return null;
        }

        private IEnumerable<FederatedSource> ArtworkSources(FederatedCacheEntry entry)
        {
            foreach (var source in entry.GetSourcesSnapshot().OrderBy(s => Rank(entry, s)).ThenBy(s => s.Priority))
            {
                var server = _federationManager.GetServer(source.ServerId);
                if (server == null || !Permitted(_federationManager, entry, source)) continue;
                if (FlexPrivacy.IsFlex(server) && entry.ItemType == "Episode") continue;
                var tagged = !string.IsNullOrWhiteSpace(source.PrimaryImageTag)
                    || (ReferenceEquals(source, entry.GetPrimarySource()) && !string.IsNullOrWhiteSpace(entry.Metadata.PrimaryImageTag));
                if (_externalCatalogs.For(server) != null
                    ? !string.IsNullOrWhiteSpace(entry.GetNativeId(source)) && (!FlexPrivacy.IsFlex(server) || tagged)
                    : tagged)
                {
                    yield return source;
                }
            }
        }
    }
}
