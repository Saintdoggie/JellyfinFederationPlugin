using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Dto;
using JellyfinPlaybackInfo = MediaBrowser.Model.MediaInfo.PlaybackInfoResponse;
using Microsoft.AspNetCore.Http;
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
    public class FederationMediaSourceNameFilter : IAsyncResultFilter, IAsyncActionFilter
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

        // Web 12 refreshes track details by asking for the version as a
        // library item. Only an issued selector can refer back to its visible
        // parent. Jellyfin still runs its normal item action and user checks.
        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var route = context.ActionDescriptor.RouteValues;
            if (!HttpMethods.IsGet(context.HttpContext.Request.Method)
                || !route.TryGetValue("controller", out var controller) || controller != "UserLibrary"
                || !route.TryGetValue("action", out var action) || action is not ("GetItem" or "GetItemLegacy")
                || !context.ActionArguments.TryGetValue("itemId", out var raw) || raw is not Guid selector
                || ParentOf(selector) is not { } parent || _libraryManager.GetItemById(selector) != null)
            {
                await next().ConfigureAwait(false);
                return;
            }

            context.HttpContext.Response.Headers.CacheControl = "private, no-store";
            var info = await _authorization.GetAuthorizationInfo(context.HttpContext).ConfigureAwait(false);
            if (info is not { IsAuthenticated: true, User: { } user } || user.Id == Guid.Empty
                || (context.ActionArguments.TryGetValue("userId", out var target) && target != null && !user.Id.Equals(target))
                || _libraryManager.GetItemById<BaseItem>(parent, user) is not { } item
                || FederationLibraryManager.GetFederationKey(item) is not { } key
                || !_libraryManager.GetItemList(new InternalItemsQuery(user)
                    { ItemIds = [parent], Recursive = true, Limit = 1 }).Any(i => i.Id == parent)
                || !VisibleSelector(key, selector, user.Id))
            {
                context.Result = new NotFoundResult();
                return;
            }

            context.ActionArguments["itemId"] = parent;
            var executed = await next().ConfigureAwait(false);
            if (executed.Result is ObjectResult { Value: BaseItemDto dto })
            {
                if (dto.Id != parent || !VisibleSelector(key, selector, user.Id))
                {
                    executed.Result = new NotFoundResult();
                    return;
                }

                // The selector is for display only. No playable paths, stream
                // grants or headers are needed to refresh the track controls.
                dto.Path = null;
                dto.MediaStreams = [];
                dto.MediaSources = [new MediaSourceInfo { Id = parent.ToString("N"), Name = "Auto" }];
            }
        }

        private bool VisibleSelector(string key, Guid selector, Guid viewer)
            => _federation.Cache.GetEntryByKey(key) is { } entry
                && AvailableCopies(entry, viewer).Any(c => FederationMediaSourceProvider.BuildSourceId(c.Source) == selector.ToString("N"));

        /// <inheritdoc />
        public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
        {
            try
            {
                if (context.Result is ObjectResult { Value: { } value }
                    && value is not string
                    && (value is BaseItemDto or JellyfinPlaybackInfo or IEnumerable || value.GetType().GetProperty("Items") != null))
                {
                    var info = await _authorization.GetAuthorizationInfo(context.HttpContext).ConfigureAwait(false);
                    var viewer = info is { IsAuthenticated: true } ? info.UserId : Guid.Empty;
                    var standard = viewer != Guid.Empty && Plugin.Instance?.Configuration.UseJellyfinLayout == true
                        && info?.User != null && !info.User.HasPermission(PermissionKind.IsAdministrator);
                    if (value is JellyfinPlaybackInfo playback)
                    {
                        LabelPlayback(context, playback, viewer, info?.DeviceId);
                    }
                    else if (value is BaseItemDto dto)
                    {
                        var hasSource = HasOwnSource(dto);
                        var route = context.ActionDescriptor.RouteValues;
                        var detail = viewer != Guid.Empty && info?.User?.Id == viewer
                            && HttpMethods.IsGet(context.HttpContext.Request.Method)
                            && route.TryGetValue("controller", out var controller) && controller == "UserLibrary"
                            && route.TryGetValue("action", out var action) && action is "GetItem" or "GetItemLegacy"
                            && Guid.TryParse(context.RouteData.Values["itemId"]?.ToString(), out var requested)
                            && requested == dto.Id && dto.Type is BaseItemKind.Movie or BaseItemKind.Episode;
                        if (detail || hasSource || standard && HasDisplayTag(dto))
                        {
                            var item = _libraryManager.GetItemById(dto.Id);
                            if (standard) HideDisplayTags(dto, item);
                            if (hasSource) Visit(dto, item, viewer);
                            if (detail && FederationLibraryManager.GetFederationKey(item) is { } key
                                && _federation.Cache.GetEntryByKey(key) is { SourceCount: 1 } entry
                                && AvailableCopies(entry, viewer).SingleOrDefault() is { Source: { } source, Server: { Kind: ServerKind.Jellyfin, IsThroughLink: false } })
                                ApplyChapters(dto, entry, source);
                        }
                    }
                    else if (Page(value) is { } items)
                    {
                        VisitPage(context, items, viewer, standard);
                    }
                }
            }
            catch (Exception)
            {
                // Labelling must never break an item or playback response.
            }

            await next().ConfigureAwait(false);
        }

        internal static void ApplyChapters(BaseItemDto dto, FederatedCacheEntry entry, FederatedSource source)
        {
            if (dto.Chapters?.Any() == true || dto.MediaSources is { Length: > 1 } || dto.MediaSourceCount > 1
                || source.LinkedRevision != null || source.RunTimeTicks is not > 0
                || dto.RunTimeTicks != source.RunTimeTicks || entry.Metadata.RunTimeTicks != dto.RunTimeTicks
                || source.OriginalChapters is not { Points: { Length: > 0 and <= FederationChapters.MaxPerItem } chapters } timeline
                || timeline.Copy != SourceCandidateFactory.Key(source) || timeline.Duration != source.RunTimeTicks
                || timeline.Bytes <= 0 || timeline.Bytes != source.Size
                || WatchProgressIdentity.Edition(entry.Metadata.Name, entry.Metadata.OriginalTitle, source.TimelineName) != timeline.Cut
                || entry.SingleSource() != source) return;

            if (dto.MediaSources is [var file] && (file == null
                || file.Size is > 0 && file.Size != timeline.Bytes
                || file.RunTimeTicks is > 0 && file.RunTimeTicks != timeline.Duration)) return;

            long prior = -1;
            var clean = new List<MediaBrowser.Model.Entities.ChapterInfo>(chapters.Length);
            foreach (var chapter in chapters)
            {
                if (chapter == null || chapter.Start <= prior || chapter.Start >= timeline.Duration) return;
                prior = chapter.Start;
                clean.Add(new() { Name = FederationChapters.CleanName(chapter.Name) ?? $"Chapter {clean.Count + 1}", StartPositionTicks = prior });
            }
            dto.Chapters = clean;
        }

        private static IEnumerable<BaseItemDto>? Page(object value)
        {
            if (value is IEnumerable<BaseItemDto> row) return row;
            if (value is MediaBrowser.Model.Querying.QueryResult<BaseItemDto> page) return page.Items;
            var collection = value as IEnumerable ?? value.GetType().GetProperty("Items")?.GetValue(value) as IEnumerable;
            return collection?.OfType<BaseItemDto>();
        }

        private static bool HasOwnSource(BaseItemDto dto)
            => dto.Id != Guid.Empty && dto.MediaSources?.Any(s => Guid.TryParse(s.Id, out var id) && id == dto.Id) == true;

        private static bool HasDisplayTag(BaseItemDto dto) => dto.Id != Guid.Empty
            && dto.Tags?.Contains(FederationLibraryManager.FederationTagName) == true;

        // Keep the tags in the database for visibility and source queries.
        // Do not remove them from an administrator's metadata edit form.
        private static void HideDisplayTags(BaseItemDto dto, BaseItem? item)
        {
            if (dto.Tags is not { Length: > 0 } tags || FederationLibraryManager.GetFederationKey(item) == null) return;
            dto.Tags = tags.Where(t => t != FederationLibraryManager.FederationTagName
                && !t.StartsWith(FederationLibraryManager.ServerTagPrefix, StringComparison.Ordinal)
                && !FederationVisibilityService.IsHiddenTag(t)).ToArray();
        }

        private void VisitPage(ResultExecutingContext context, IEnumerable<BaseItemDto> items, Guid viewer, bool standard)
        {
            var config = Plugin.Instance?.Configuration;
            // Do not add a full-library query when a client requests a lightweight
            // export. Source-bearing rows can still be labelled in bounded batches.
            var countVersions = viewer != Guid.Empty && OwnedTitleFriendCopies.Listed(config) && _federation.Cache.Count != 0
                && items.TryGetNonEnumeratedCount(out var size) && size <= FederationBrowseItems.BatchSize;
            bool NeedsCount(BaseItemDto dto) => countVersions && dto.Type is BaseItemKind.Movie or BaseItemKind.Episode
                && dto.MediaSources is not { Length: > 0 };
            var cards = items.Where(dto => dto != null && dto.Id != Guid.Empty
                && (HasOwnSource(dto) || NeedsCount(dto) || standard && HasDisplayTag(dto)));
            foreach (var (dto, item) in FederationBrowseItems.Resolve(context, _libraryManager, cards))
            {
                if (standard) HideDisplayTags(dto, item);
                if (dto.MediaSources is { Length: > 0 })
                {
                    if (HasOwnSource(dto)) Visit(dto, item, viewer);
                    continue;
                }

                if (item == null || !NeedsCount(dto)) continue;
                var key = FederationLibraryManager.GetFederationKey(item);
                var entry = key == null ? OwnedTitleFriendCopies.FindEntry(_federation.Cache, config!, item)
                    : _federation.Cache.GetEntryByKey(key);
                if (entry == null) continue;
                var count = AvailableCopies(entry, viewer)
                    .Where(c => key != null || c.Server.Kind == ServerKind.Jellyfin)
                    .Select(c => (c.Source.ServerId, c.Source.RemoteItemId)).Distinct().Count();
                if (key != null) dto.MediaSourceCount = count;
                else if (count != 0) dto.MediaSourceCount = count + Math.Max(1, dto.MediaSourceCount ?? 1);
            }
        }

        private void Visit(BaseItemDto dto, BaseItem? item, Guid viewer)
        {
            if (CatalogueVersions(dto.Id, dto.MediaSources, viewer, item, out var hasAuto) is { } versions)
            {
                dto.MediaSources = versions.ToArray();
                // The automatic option is a choice, not another file.
                dto.MediaSourceCount = versions.Count - (hasAuto ? 1 : 0);
            }
        }

        private void LabelPlayback(ResultExecutingContext context, JellyfinPlaybackInfo playback, Guid viewer, string? device)
        {
            if (viewer == Guid.Empty || string.IsNullOrWhiteSpace(device) || playback.MediaSources is not { Count: > 0 } sources) return;
            // The first source can be a named version with its own GUID.
            // Prefer the route's actual item ID. Never add selectors to a
            // negotiated response or replace the provider's playable URLs.
            if (!Guid.TryParse(context.RouteData.Values["itemId"]?.ToString(), out var id)
                && !Guid.TryParse(sources[0].Id, out id)) return;
            if (id == Guid.Empty || ViewerCopyBinding.Shared.Find(viewer, device, id) is not { } bound) return;
            var auto = sources.FirstOrDefault(s => Guid.TryParse(s.Id, out var source) && source == id);
            if (auto == null || FederationLibraryManager.GetFederationKey(_libraryManager.GetItemById(id)) is not { } key
                || _federation.Cache.GetEntryByKey(key) is not { } entry) return;
            var match = AvailableCopies(entry, viewer).FirstOrDefault(c => SourceCandidateFactory.Key(c.Source) == bound.CopyKey);
            if (match.Server != null)
                auto.Name = "Auto · " + EditionIdentity.Describe(CopyLabel(auto.MediaStreams, auto.Bitrate, match.Server.Name), match.Source.TimelineName);
        }

        // Details use stable selectors rather than live playback grants. Auto
        // retains the item ID and every authorized owner gets its own choice,
        // including the owner that happened to be primary during the sync.
        private List<MediaSourceInfo>? CatalogueVersions(Guid itemId, IEnumerable<MediaSourceInfo>? sources,
            Guid viewer, BaseItem? item, out bool hasAuto)
        {
            hasAuto = false;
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
            var cleaned = list.Count > 1 && list.RemoveAll(s =>
                !ReferenceEquals(s, own) && (s is CatalogueCopy { Type: MediaSourceType.Grouping }
                    || WasCatalogueSelector(s.Id))) > 0 ? list : null;
            var key = FederationLibraryManager.GetFederationKey(item);
            if (key == null)
            {
                var owned = item != null ? WithOtherServersCopies(item, own, list, viewer) : null;
                return owned ?? cleaned;
            }

            var entry = _federation.Cache.GetEntryByKey(key);
            if (entry == null)
            {
                return cleaned;
            }

            RemoveCatalogueCopies(list, entry);
            var available = AvailableCopies(entry, viewer).DistinctBy(c => (c.Source.ServerId, c.Source.RemoteItemId)).ToList();
            if (available.Count == 0) return [];

            var primary = _federation.GetPlaybackSource(entry);
            var server = available.FirstOrDefault(c => ReferenceEquals(c.Source, primary)).Server;
            if (server == null)
            {
                // Never describe an excluded primary with its stored path or tracks.
                (primary, server) = available[0];
                var fallback = DescribeCopy(primary, server, entry.Metadata.RunTimeTicks);
                fallback.Id = own.Id;
                fallback.Type = MediaSourceType.Default;
                list[list.IndexOf(own)] = own = fallback;
            }

            // A title can have multiple owners even if only one is currently
            // permitted. Keep that remaining source identifiable on a fallback.
            hasAuto = available.Count > 1;
            own.Name = hasAuto ? "Auto"
                : EditionIdentity.Describe(CopyLabel(own.MediaStreams, own.Bitrate, server.Name,
                    showServer: Plugin.Instance?.Configuration.UseJellyfinLayout != true || list.Count > 1 || entry.SourceCount > 1), primary?.TimelineName);
            if (hasAuto)
            {
                var labels = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { own.Name };
                foreach (var (source, other) in available)
                {
                    var alternate = DescribeCopy(source, other, entry.Metadata.RunTimeTicks);
                    lock (IssuedSelectors)
                    {
                        var selector = Guid.ParseExact(alternate.Id, "N");
                        if (IssuedSelectors.ContainsKey(selector)) IssuedSelectors[selector] = itemId;
                    }
                    var label = alternate.Name;
                    for (var number = 2; !labels.Add(alternate.Name); number++)
                        alternate.Name = label + " · " + number;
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
        private static readonly Dictionary<Guid, Guid> IssuedSelectors = new();
        private static readonly Queue<Guid> SelectorOrder = new();

        private static string CatalogueSelector(FederatedSource source)
        {
            var value = FederationMediaSourceProvider.BuildSourceId(source);
            var id = Guid.ParseExact(value, "N");
            lock (IssuedSelectors)
            {
                if (IssuedSelectors.TryAdd(id, Guid.Empty))
                {
                    SelectorOrder.Enqueue(id);
                    if (SelectorOrder.Count > 131_072) IssuedSelectors.Remove(SelectorOrder.Dequeue());
                }
            }
            return value;
        }

        private static Guid? ParentOf(Guid selector)
        {
            lock (IssuedSelectors)
                return IssuedSelectors.TryGetValue(selector, out var parent) && parent != Guid.Empty ? parent : null;
        }

        private static bool WasCatalogueSelector(string? value)
        {
            if (!Guid.TryParse(value, out var id)) return false;
            lock (IssuedSelectors) return IssuedSelectors.ContainsKey(id);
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
            var copy = BuildAlternate(source, server.Name, runtime, fitsBandwidth: fits);
            // Short initials alone can make two home servers indistinguishable.
            var name = server.Name?.Trim();
            if (name is { Length: > 0 and <= 40 } && !name.Equals(ServerAbbreviation(name), StringComparison.OrdinalIgnoreCase)
                && name.All(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_'))
                copy.Name += " (" + name + ")";
            return copy;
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
        internal static string CopyLabel(IEnumerable<MediaBrowser.Model.Entities.MediaStream>? streams, long? fileBitrate, string serverName, bool showServer = true)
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

            if (showServer) parts.Add(ServerAbbreviation(serverName));
            return parts.Count == 0 ? "Original" : string.Join(" · ", parts);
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
