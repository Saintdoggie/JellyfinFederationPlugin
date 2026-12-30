using System;
using System.Buffers;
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
using Microsoft.Extensions.Caching.Memory;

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
        private readonly SemaphoreSlim _lookupGate = new(2, 2);
        private readonly MemoryCache _recentLookups = new(new MemoryCacheOptions { SizeLimit = 16_384 });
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

        internal Task<bool> SyncPrimaryImageAsync(BaseItem item, FederatedCacheEntry entry,
            MoviePosterIndex? covers, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Unchanged single-source covers need neither an ordered copy of
            // the sources nor a checksum of the local path. Nothing is written.
            // Recheck permission even on a hit, so revoked artwork is retired.
            if (entry.SingleSource() is { } only && !IsStill(entry, only)
                && SourceTag(entry, only) is { Length: > 0 } tag
                && item.HasImage(ImageType.Primary, 0)
                && SamePoster(item.GetProviderId(PrimaryImageTagProviderId), only, tag)
                && Permitted(_federationManager, entry, only, requireOnline: false))
                return Task.FromResult(false);
            return RefreshAsync(item, entry, covers, cancellationToken);
        }

        private static bool SamePoster(string? marker, FederatedSource source, string tag)
        {
            var n = source.ServerId.Length;
            return marker != null && marker.Length == n + 34 + tag.Length
                && marker[n] == ':' && marker[n + 33] == ':'
                && marker.StartsWith(source.ServerId, StringComparison.Ordinal)
                && marker.EndsWith(tag, StringComparison.Ordinal)
                && Guid.TryParseExact(marker.AsSpan(n + 1, 32), "N", out var id) && id == source.RemoteItemId;
        }

        private static bool IsStill(FederatedCacheEntry entry, FederatedSource source) =>
            entry.ItemType is "Movie" or "Series" && source.PrimaryImageAspectRatio >= 1;

        // Keep the online budget fair even when a library is much larger
        // than the miss cache or the sync interval exceeds the retry delay.
        internal IEnumerable<(BaseItem Item, FederatedCacheEntry Entry)> InRefreshOrder(
            List<(BaseItem Item, FederatedCacheEntry Entry)> candidates)
        {
            if (candidates.Count < 2 || Plugin.Instance?.Configuration.EnableTmdbCovers != true
                || !_recentLookups.TryGetValue<string>(("cursor", candidates[0].Entry.MappingName), out var key))
                return candidates;
            var offset = candidates.FindIndex(c => c.Entry.Key == key) + 1;
            return offset == 0 || offset == candidates.Count ? candidates : candidates.Skip(offset).Concat(candidates.Take(offset));
        }

        // Warm the existing image-only grant cache for a bounded window of
        // new covers. The download still checks the exact file, live pairing,
        // permissions and local poster before using a grant. Existing artwork
        // takes the old path so an unchanged library never asks for tokens.
        internal async IAsyncEnumerable<(BaseItem Item, FederatedCacheEntry Entry)> PreparePostersAsync(
            List<(BaseItem Item, FederatedCacheEntry Entry)> candidates,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var individual = new HashSet<string>(StringComparer.Ordinal);
            foreach (var page in InRefreshOrder(candidates).Chunk(64))
            {
                cancellationToken.ThrowIfCancellationRequested();
                Dictionary<string, List<string>>? requests = null;
                foreach (var (item, entry) in page)
                {
                    if (item.HasImage(ImageType.Primary, 0)
                        || entry.SingleSource() is not { LinkedRevision: null } source
                        || source.RemoteItemId == Guid.Empty || individual.Contains(source.ServerId)
                        || IsStill(entry, source) || string.IsNullOrWhiteSpace(SourceTag(entry, source))
                        || _federationManager.GetServer(source.ServerId) is not { Kind: ServerKind.Jellyfin, IsThroughLink: false }
                        || !Permitted(_federationManager, entry, source)) continue;

                    requests ??= new(StringComparer.Ordinal);
                    if (!requests.TryGetValue(source.ServerId, out var ids)) requests[source.ServerId] = ids = [];
                    ids.Add(source.RemoteItemId.ToString("N"));
                }

                if (requests != null)
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    budget.CancelAfter(TimeSpan.FromSeconds(3));
                    foreach (var (server, ids) in requests)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (ids.Count < 2 || budget.IsCancellationRequested) continue;
                        try
                        {
                            var client = _federationManager.GetClient(server);
                            if (client == null) continue;
                            var tokens = await client.GetImageTokensAsync(ids, budget.Token).ConfigureAwait(false);
                            if (tokens.Values.Any(token => !string.IsNullOrEmpty(token))) continue;
                        }
                        catch (Exception) when (!cancellationToken.IsCancellationRequested)
                        {
                            // Optional optimization. Older servers understand only individual requests.
                        }
                        individual.Add(server);
                    }
                }
                foreach (var candidate in page)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return candidate;
                }
            }
        }

        private static bool CanLend(FederatedCacheEntry donor, FederatedSource source, bool replacingFrame)
            => source.LinkedRevision == null && !string.IsNullOrWhiteSpace(SourceTag(donor, source))
                && !IsStill(donor, source) && (!replacingFrame || source.PrimaryImageAspectRatio is > 0 and < 1)
                && !EditionIdentity.Conflicts(donor.Metadata.ProviderIds, source.ProviderIds);

        private bool CanLookUp(FederatedCacheEntry entry, bool requireOnline)
        {
            var sources = entry.GetSourcesSnapshot();
            return sources.Length > 0 && sources.All(s => Permitted(_federationManager, entry, s, requireOnline));
        }

        private async Task<bool> RefreshAsync(BaseItem item, FederatedCacheEntry entry,
            MoviePosterIndex? covers, CancellationToken cancellationToken)
        {
            if (PersonalArt(item))
            {
                // Jellyfin keeps provider IDs when an admin uploads a new
                // poster. A stale placeholder marker hides Flex cards forever.
                if (item.GetProviderId(PrimaryImageTagProviderId) != "placeholder:1") return false;
                item.ProviderIds.Remove(PrimaryImageTagProviderId);
                item.ProviderIds.Remove(ImageStamp);
                return true;
            }
            // A movie's "Primary" can be a frame automatically extracted by
            // Jellyfin. Try the item's own posters first, then a confirmed cover,
            // then its original frame. Leave episode thumbnails alone.
            List<FederatedSource>? stills = null;
            foreach (var source in ArtworkSources(entry))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (covers != null && IsStill(entry, source))
                {
                    (stills ??= []).Add(source);
                    continue;
                }
                var result = await TryPosterAsync(item, entry, source, cancellationToken).ConfigureAwait(false);
                if (result.HasValue) return result.Value;
            }

            var marker = item.GetProviderId(PrimaryImageTagProviderId);
            var borrowed = marker?.StartsWith("matched:", StringComparison.Ordinal) == true;
            var searched = marker?.StartsWith("tmdb:", StringComparison.Ordinal) == true;
            var repair = borrowed || searched || marker == "placeholder:1" || !item.HasImage(ImageType.Primary, 0)
                || stills?.Any(s => marker?.StartsWith($"{s.ServerId}:{s.RemoteItemId:N}:", StringComparison.Ordinal) == true) == true;
            if (covers != null && repair && covers.Match(entry) is { } donor && entry.SingleSource() is { } original)
            {
                bool TargetCurrent() => entry.SingleSource() == original && covers.Match(entry) == donor
                    && Permitted(_federationManager, entry, original, false);
                if (TargetCurrent())
                {
                    foreach (var source in ArtworkSources(donor))
                    {
                        if (!CanLend(donor, source, stills != null)) continue;
                        var result = await TryPosterAsync(item, donor, source, cancellationToken, TargetCurrent).ConfigureAwait(false);
                        if (result.HasValue) return result.Value;
                    }
                    // Keep a valid cached poster if a refreshed tag could
                    // not be downloaded from the same permitted donor.
                    if (borrowed && TargetCurrent() && donor.GetSourcesSnapshot().Any(s => CanLend(donor, s, stills != null)
                        && marker!.StartsWith($"matched:{s.ServerId}:{s.RemoteItemId:N}:", StringComparison.Ordinal)
                        && Permitted(_federationManager, donor, s, false))) return false;
                }
            }

            if (repair && (searched || Plugin.Instance?.Configuration.EnableTmdbCovers == true)
                && entry.GetPrimarySource() is { } target && TmdbCoverLookup.For(entry) is { } lookup
                && CanLookUp(entry, false))
            {
                var signature = lookup.Marker(target);
                if (marker == signature && item.HasImage(ImageType.Primary, 0)) return false;
                if (covers != null && Plugin.Instance?.Configuration.EnableTmdbCovers == true
                    && !_recentLookups.TryGetValue(signature, out _) && CanLookUp(entry, true) && covers.TryReserveLookup()
                    && await TryLookupAsync(item, entry, target, lookup, signature, covers, cancellationToken).ConfigureAwait(false))
                    return true;
            }

            if (stills != null)
            {
                foreach (var still in stills)
                {
                    if (!Permitted(_federationManager, entry, still)) continue;
                    var result = await TryPosterAsync(item, entry, still, cancellationToken).ConfigureAwait(false);
                    if (result.HasValue) return result.Value;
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

        private async Task<bool> TryLookupAsync(BaseItem item, FederatedCacheEntry entry, FederatedSource source,
            TmdbCoverLookup lookup, string signature, MoviePosterIndex covers, CancellationToken cancellationToken)
        {
            bool Current() => Plugin.Instance?.Configuration.EnableTmdbCovers == true
                && entry.GetPrimarySource() == source && CanLookUp(entry, true)
                && TmdbCoverLookup.For(entry) == lookup && !PersonalArt(item);
            await _lookupGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var timeLeft = covers.RemainingLookupTime;
                if (timeLeft <= TimeSpan.Zero || !Current()) return false;
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                budget.CancelAfter(timeLeft < TimeSpan.FromSeconds(6) ? timeLeft : TimeSpan.FromSeconds(6));
                _recentLookups.Set(("cursor", entry.MappingName), entry.Key, new MemoryCacheEntryOptions().SetSize(1)
                    .SetSlidingExpiration(TimeSpan.FromDays(30)));
                using var response = await lookup.FetchAsync(_providerManager, Current, budget.Token).ConfigureAwait(false);
                using var bytes = new MemoryStream();
                var mime = await ReadPosterAsync(response, bytes, budget.Token).ConfigureAwait(false);
                budget.Token.ThrowIfCancellationRequested();
                if (!Current()) return false;
                if (mime == null)
                {
                    _recentLookups.Set(signature, true, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromHours(12)));
                    return false;
                }
                bytes.Position = 0;
                await _providerManager.SaveImage(item, bytes, mime, ImageType.Primary, null, budget.Token).ConfigureAwait(false);
                MarkPoster(item, signature);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                _recentLookups.Set(signature, true, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(15)));
                _logger.LogDebug("[Federation] Optional cover lookup unavailable for {ItemId}", item.Id);
                return false;
            }
            finally { _lookupGate.Release(); }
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
        {
            if (manager.GetServer(source.ServerId) is not { Enabled: true } server || LinkCatalog.IsHiddenLinkedSource(server)
                || requireOnline && FederationItemPersistenceService.AvailabilityOverride?.IsOffline(server.Id) == true
                || manager.Cache.GetEntryByKey(entry.Key)?.ContainsSource(source) != true) return false;
            if (Plugin.Instance?.Configuration.HiddenFederatedItemIds is { Count: > 0 } hidden)
            {
                var owner = manager.Cache.TryGetLocalKeyForRemoteItem(source.ServerId, source.RemoteItemId);
                if (hidden.Contains(entry.Key, StringComparer.OrdinalIgnoreCase)
                    || entry.SplitFromKey != null && hidden.Contains(entry.SplitFromKey, StringComparer.OrdinalIgnoreCase)
                    || owner != null && owner != entry.Key && hidden.Contains(owner, StringComparer.OrdinalIgnoreCase)) return false;
            }
            return RemoteAccessControlService.IsAllowedForEveryConfiguredUser(server, entry.MappingName,
                source.RemoteItemId, entry.Metadata.OfficialRating, manager.Cache);
        }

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
            var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                int read;
                while ((read = await body.ReadAsync(buffer.AsMemory(0, 64 * 1024), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    if (stream.Length + read > MaxPosterBytes) return null;
                    stream.Write(buffer, 0, read);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }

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
                // The account adapter rejects known landscape covers after a
                // separate network detail read. Avoid the request and its pacing
                // delay altogether when the catalog already tells us the shape.
                if (FlexPrivacy.IsFlex(server) && (entry.ItemType == "Episode"
                    || entry.ItemType is "Movie" or "Series" or "Season" && source.PrimaryImageAspectRatio >= 1)) continue;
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
