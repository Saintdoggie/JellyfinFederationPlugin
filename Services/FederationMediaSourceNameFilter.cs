using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Jellyfin builds a federated item's own (primary) media source from its stamped path and
    /// names it after the movie, while this plugin's extra sources are named after their server.
    /// The version picker then reads "Civil War" next to "plex-source" and you cannot tell which server is
    /// which. This renames the item's own source after the server it plays from, in every item and
    /// playback-info response, so every client (web, Android, TV) shows one label per server.
    /// </summary>
    public class FederationMediaSourceNameFilter : IAsyncResultFilter
    {
        private readonly ILibraryManager _libraryManager;
        private readonly FederationLibraryManager _federation;
        private readonly IAuthorizationContext _authorization;
        private readonly RemoteAccessControlService _accessControl;

        /// <summary>Initializes a new instance of the <see cref="FederationMediaSourceNameFilter"/> class.</summary>
        public FederationMediaSourceNameFilter(ILibraryManager libraryManager, FederationLibraryManager federation,
            IAuthorizationContext authorization, RemoteAccessControlService accessControl)
        {
            _libraryManager = libraryManager;
            _federation = federation;
            _authorization = authorization;
            _accessControl = accessControl;
        }

        /// <inheritdoc />
        public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
        {
            try
            {
                if (context.Result is ObjectResult { Value: { } value }
                    && value is not string
                    && (value is BaseItemDto or PlaybackInfoResponse or IEnumerable || value.GetType().GetProperty("Items") != null))
                {
                    var info = await _authorization.GetAuthorizationInfo(context.HttpContext).ConfigureAwait(false);
                    var viewer = info?.UserId ?? Guid.Empty;
                    Visit(value, viewer);
                    if (viewer != Guid.Empty && value is MediaBrowser.Model.Querying.QueryResult<BaseItemDto> page)
                        CountVideoVersions(page.Items, viewer);
                    else if (viewer != Guid.Empty && value is IEnumerable<BaseItemDto> row)
                        CountVideoVersions(row, viewer);
                }
            }
            catch (Exception)
            {
                // Labelling must never break an item or playback response.
            }

            await next().ConfigureAwait(false);
        }

        // Only count copies for the videos on this authorized page. One bounded
        // local lookup for lightweight grid DTOs. Never ask peers or expose URLs.
        private void CountVideoVersions(IEnumerable<BaseItemDto> items, Guid viewer)
        {
            var config = Plugin.Instance?.Configuration;
            if (!OwnedTitleFriendCopies.Listed(config) || _federation.Cache.Count == 0) return;
            var cards = items.Where(i => i.Type is (BaseItemKind.Movie or BaseItemKind.Episode)
                && i.MediaSources is not { Length: > 0 } && i.Id != Guid.Empty).Take(501).ToArray();
            if (cards.Length == 0 || cards.Length > 500) return;
            var videos = _libraryManager.GetItemList(new MediaBrowser.Controller.Entities.InternalItemsQuery
            {
                ItemIds = cards.Select(i => i.Id).Distinct().ToArray(),
                IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
                Recursive = true
            }).ToLookup(movie => movie.Id);
            foreach (var dto in cards)
            {
                if (videos[dto.Id].FirstOrDefault() is not { } item) continue;
                var key = FederationLibraryManager.GetFederationKey(item);
                var entry = key == null ? OwnedTitleFriendCopies.FindEntry(_federation.Cache, config!, item)
                    : _federation.Cache.GetEntryByKey(key);
                if (entry == null) continue;
                var count = AvailableCopies(entry, viewer)
                    .Where(c => key != null || c.Server.Kind == ServerKind.Jellyfin)
                    .Select(c => (c.Source.ServerId, c.Source.RemoteItemId)).Distinct().Count();
                if (count == 0) continue;
                if (key == null) count += Math.Max(1, dto.MediaSourceCount ?? 1);
                if (count > 1) dto.MediaSourceCount = count;
            }
        }

        private void Visit(object value, Guid viewer)
        {
            switch (value)
            {
                case BaseItemDto dto:
                    if (Rename(dto.Id, dto.MediaSources, viewer, addAlternates: true) is { } withAlternates)
                    {
                        dto.MediaSources = withAlternates.ToArray();
                        dto.MediaSourceCount = withAlternates.Count;
                    }

                    break;
                case PlaybackInfoResponse playback:
                    // The response does not carry the item id; the item's own source's Id *is* the item id.
                    foreach (var source in playback.MediaSources ?? new List<MediaSourceInfo>())
                    {
                        if (Guid.TryParse(source.Id, out var id))
                        {
                            if (Rename(id, playback.MediaSources, viewer, addAlternates: false) is { } filtered)
                            {
                                playback.MediaSources = filtered;
                            }

                            break;
                        }
                    }

                    break;
                case string:
                    break;
                case IEnumerable sequence:
                    foreach (var element in sequence)
                    {
                        if (element is BaseItemDto)
                        {
                            Visit(element, viewer);
                        }
                    }

                    break;
                default:
                    // QueryResult<BaseItemDto> and similar: look for an Items collection.
                    var items = value.GetType().GetProperty("Items")?.GetValue(value);
                    if (items is IEnumerable list && items is not string)
                    {
                        foreach (var element in list)
                        {
                            if (element is BaseItemDto)
                            {
                                Visit(element, viewer);
                            }
                        }
                    }

                    break;
            }
        }

        /// <summary>
        /// Names the item's own source after its server. With <paramref name="addAlternates"/>, also returns the
        /// source list extended with one entry per other server that has the title: the details page builds its
        /// version dropdown from the item's own sources, and the plugin's extra sources otherwise only appear once
        /// playback starts, so the dropdown never showed the other copies.
        /// </summary>
        private List<MediaSourceInfo>? Rename(Guid itemId, IEnumerable<MediaSourceInfo>? sources, Guid viewer, bool addAlternates)
        {
            var list = sources?.ToList();
            if (list == null || list.Count == 0)
            {
                return null;
            }

            var own = list.FirstOrDefault(s => Guid.TryParse(s.Id, out var id) && id == itemId);
            if (own == null)
            {
                return null;
            }

            // A previous response may still contain selectors for peers (or even
            // titles) that no longer exist in the current catalogue.
            var cleaned = addAlternates && list.Count > 1 && list.RemoveAll(s =>
                !ReferenceEquals(s, own) && (s is CatalogueCopy { Type: MediaSourceType.Grouping }
                    || WasCatalogueSelector(s.Id))) > 0 ? list : null;
            var item = _libraryManager.GetItemById(itemId);
            var key = FederationLibraryManager.GetFederationKey(item);
            if (key == null)
            {
                var owned = addAlternates && item != null ? WithOtherServersCopies(item, own, list, viewer) : null;
                return owned ?? cleaned;
            }

            var entry = _federation.Cache.GetEntryByKey(key);
            if (entry == null)
            {
                return cleaned;
            }

            if (addAlternates)
            {
                RemoveCatalogueCopies(list, entry);
            }

            var available = AvailableCopies(entry, viewer).ToList();
            if (available.Count == 0)
            {
                return new List<MediaSourceInfo>();
            }

            var primary = _federation.GetPlaybackSource(entry);
            var server = available.FirstOrDefault(c => ReferenceEquals(c.Source, primary)).Server;
            if (server != null)
            {
                own.Name = EditionIdentity.Describe(CopyLabel(own.MediaStreams, own.Bitrate, server.Name), primary?.TimelineName);
            }
            else if (addAlternates)
            {
                // The stored file belongs to a server this viewer cannot use.
                // Describe the available fallback, never the stored path or tracks.
                (primary, server) = available[0];
                var fallback = DescribeCopy(primary, server, entry.Metadata.RunTimeTicks);
                fallback.Id = own.Id;
                fallback.Type = MediaSourceType.Default;
                list[list.IndexOf(own)] = fallback;
            }

            if (!addAlternates)
            {
                // PlaybackInfo already has the provider's live, ranked fallback.
                return null;
            }

            foreach (var (source, other) in available)
            {
                if (ReferenceEquals(source, primary))
                {
                    continue;
                }

                var alternate = DescribeCopy(source, other, entry.Metadata.RunTimeTicks);
                if (list.All(existing => existing.Id != alternate.Id))
                {
                    list.Add(alternate);
                }
            }

            return list;
        }

        // Mark only the DTOs we create. Native Jellyfin versions can also be
        // pathless HTTP groupings with GUID ids, so their shape isn't enough.
        private sealed class CatalogueCopy : MediaSourceInfo { }

        // Jellyfin can rematerialize a DTO as plain MediaSourceInfo retaining
        // only its id. Remember ids actually issued by this process, not a
        // guess based on the shape of native multi-version sources. No URLs,
        // user identities or access decisions are retained here.
        private static readonly HashSet<Guid> IssuedSelectors = new();
        private static readonly Queue<Guid> SelectorOrder = new();

        private static string CatalogueSelector(FederatedSource source)
        {
            var value = FederationMediaSourceProvider.BuildSourceId(source);
            var id = Guid.ParseExact(value, "N");
            lock (IssuedSelectors)
            {
                if (IssuedSelectors.Add(id))
                {
                    SelectorOrder.Enqueue(id);
                    if (SelectorOrder.Count > 131_072) IssuedSelectors.Remove(SelectorOrder.Dequeue());
                }
            }
            return value;
        }

        private static bool WasCatalogueSelector(string? value)
        {
            if (!Guid.TryParse(value, out var id)) return false;
            lock (IssuedSelectors) return IssuedSelectors.Contains(id);
        }

        // Also match selectors materialized as plain MediaSourceInfo by id.
        private static void RemoveCatalogueCopies(List<MediaSourceInfo> list, FederatedCacheEntry entry)
        {
            if (list.Count > 1)
            {
                var ids = entry.GetSourcesSnapshot().Select(s => FederationMediaSourceProvider.BuildSourceId(s)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                list.RemoveAll(s => ids.Contains(s.Id));
            }
        }

        // Match provider eligibility using only local catalogue and availability data.
        private IEnumerable<(FederatedSource Source, RemoteServer Server)> AvailableCopies(FederatedCacheEntry entry, Guid viewer)
        {
            foreach (var source in entry.GetSourcesSnapshot())
            {
                var server = _federation.GetServer(source.ServerId);
                if (server is { Enabled: true } && !LinkCatalog.IsHiddenLinkedSource(server)
                    && FederationItemPersistenceService.AvailabilityOverride?.IsOffline(source.ServerId) != true
                    && FederationMediaSourceProvider.AllowedForViewer(_accessControl, _federation.Cache, server, viewer, entry, source))
                {
                    yield return (source, server);
                }
            }
        }

        private MediaSourceInfo DescribeCopy(FederatedSource source, RemoteServer server, long? runtime)
        {
            var cap = _federation.GetEffectiveWanCapMbps(server);
            var fits = source.Bitrate is > 0 && (!cap.HasValue || source.Bitrate.Value <= cap.Value * 1_000_000L);
            return BuildAlternate(source, server.Name, runtime, fitsBandwidth: fits);
        }

        /// <summary>
        /// A title this server owns that other servers also hold: their copies are added to the version list, so
        /// one card stands for the title everywhere and the copy is chosen on its page. The own file stays first
        /// unless a linked server's copy is clearly better (see <see cref="OwnedTitleFriendCopies.IsBetterCopy"/>);
        /// then that copy leads, and with it the player's default. Costs no call to another server.
        /// </summary>
        private List<MediaSourceInfo>? WithOtherServersCopies(MediaBrowser.Controller.Entities.BaseItem item, MediaSourceInfo own, List<MediaSourceInfo> list, Guid viewer)
        {
            var config = Plugin.Instance?.Configuration;
            if (!OwnedTitleFriendCopies.Listed(config) || item is not MediaBrowser.Controller.Entities.Video)
            {
                return null;
            }

            var entry = OwnedTitleFriendCopies.FindEntry(_federation.Cache, config!, item);
            if (entry == null)
            {
                return null;
            }

            RemoveCatalogueCopies(list, entry);
            if (viewer == Guid.Empty)
            {
                return list;
            }

            var copies = AvailableCopies(entry, viewer).Where(c => c.Server.Kind == ServerKind.Jellyfin).ToList();
            if (copies.Count == 0)
            {
                return list;
            }

            var ownCount = list.Count;
            var leading = new List<MediaSourceInfo>();
            foreach (var (source, server) in copies)
            {
                var alternate = DescribeCopy(source, server, entry.Metadata.RunTimeTicks);
                if (list.Any(existing => existing.Id == alternate.Id) || leading.Any(existing => existing.Id == alternate.Id))
                {
                    continue;
                }

                if (server.Linked && OwnedTitleFriendCopies.IsBetterCopy(own.MediaStreams, own.Bitrate, source.MediaStreams, source.Bitrate))
                {
                    leading.Add(alternate);
                }
                else
                {
                    list.Add(alternate);
                }
            }

            if (ownCount == 1)
            {
                own.Name = EditionIdentity.Describe(CopyLabel(own.MediaStreams, own.Bitrate, OwnCopyName), EditionIdentity.LocalTitle(item));
            }

            list.InsertRange(0, leading
                .OrderByDescending(s => s.MediaStreams?.Where(m => m.Type == MediaBrowser.Model.Entities.MediaStreamType.Video).Max(m => m.Width) ?? 0)
                .ThenByDescending(s => s.MediaStreams?.Where(m => m.Type == MediaBrowser.Model.Entities.MediaStreamType.Video).Max(m => m.BitRate) ?? s.Bitrate ?? 0));
            return list;
        }

        /// <summary>The server abbreviation of the own file in a list with other servers' copies.</summary>
        internal const string OwnCopyName = "LOCAL";

        /// <summary>
        /// A description of another server's copy built from what the catalog already knows about it. Its id is the same
        /// one the playback path uses, so choosing it in the dropdown plays exactly that server's copy.
        /// </summary>
        internal static MediaSourceInfo BuildAlternate(FederatedSource source, string serverName, long? fallbackRuntime, bool offline = false, bool needsDetail = false, bool fitsBandwidth = true)
            => new CatalogueCopy
            {
                Id = CatalogueSelector(source),
                Name = AlternateName(source, serverName, offline, needsDetail),
                Protocol = MediaBrowser.Model.MediaInfo.MediaProtocol.Http,
                Type = MediaBrowser.Model.Dto.MediaSourceType.Grouping,
                Container = source.Container,
                Size = source.Size,
                Bitrate = source.Bitrate,
                RunTimeTicks = source.RunTimeTicks ?? fallbackRuntime,
                MediaStreams = source.MediaStreams?.ToList() ?? new List<MediaBrowser.Model.Entities.MediaStream>(),
                SupportsDirectPlay = false,
                SupportsDirectStream = fitsBandwidth,
                SupportsTranscoding = true,
                SupportsProbing = true,
            };

        /// <summary>
        /// The same complete quality label for every copy: resolution, bitrate, video codec, then a short server
        /// name. <paramref name="needsDetail"/> remains for callers compiled against the older helper; details are
        /// no longer confined to duplicate copies on one server because every choice must be comparable.
        /// </summary>
        internal static string AlternateName(FederatedSource source, string serverName, bool offline, bool needsDetail)
        {
            var name = EditionIdentity.Describe(CopyLabel(source.MediaStreams, source.Bitrate, serverName), source.TimelineName);
            return offline ? name + " · offline" : name;
        }

        /// <summary>Formats a source without exposing its path, address, credential, or raw server metadata.</summary>
        internal static string CopyLabel(IEnumerable<MediaBrowser.Model.Entities.MediaStream>? streams, long? fileBitrate, string serverName)
        {
            var video = streams?
                .Where(m => m.Type == MediaBrowser.Model.Entities.MediaStreamType.Video)
                .OrderByDescending(m => m.Height ?? 0)
                .ThenByDescending(m => m.Width ?? 0)
                .FirstOrDefault();
            var parts = new List<string>();
            if (video?.Height is > 0)
            {
                parts.Add(video.Height.Value + "p");
            }

            if (video?.Width >= 3840 && video.Height is > 0 and < 2160)
            {
                parts.Add("4K");
            }

            if (video != null && video.VideoRangeType is not (VideoRangeType.SDR or VideoRangeType.Unknown))
            {
                var range = video.VideoRangeType.ToString();
                parts.Add(range.StartsWith("DOVI", StringComparison.Ordinal) ? "Dolby Vision" : range);
            }

            var bitrate = video?.BitRate is > 0 ? video.BitRate.Value : fileBitrate;
            if (bitrate is > 0)
            {
                parts.Add((bitrate.Value / 1_000_000d).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " Mbps");
            }

            if (!string.IsNullOrWhiteSpace(video?.Codec))
            {
                parts.Add(video.Codec.Trim().ToUpperInvariant());
            }

            parts.Add(ServerAbbreviation(serverName));
            return string.Join(" · ", parts);
        }

        /// <summary>Multi-word names become initials; useful one-word names such as VPS stay intact.</summary>
        internal static string ServerAbbreviation(string serverName)
        {
            var words = (serverName ?? string.Empty).Trim().Split(new[] { ' ', '-', '_', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                return "SERVER";
            }

            if (words.Length == 1)
            {
                return words[0].ToUpperInvariant();
            }

            return string.Concat(words.Select(word => word.FirstOrDefault(char.IsLetterOrDigit)).Where(initial => initial != '\0')).ToUpperInvariant();
        }
    }
}
