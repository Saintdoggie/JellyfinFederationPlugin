using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Makes the library "This server" tab filter on the server again.
    /// </summary>
    /// <remarks>
    /// The tab (see <c>Web/client/federation-badge.js</c>) asks for
    /// <c>ExcludeItemTags=Federated</c>, but Jellyfin 12's items endpoint no longer
    /// has that parameter and silently ignores it. Every page of results then came
    /// back mostly federated and the browser hid those cards, so the tab showed a
    /// few titles, an empty page, or "No titles" depending on what each page held.
    /// When an items query carries that marker, this adds every federated item to
    /// the query's own <c>excludeItemIds</c>, so paging and counts are right.
    /// Any other request is untouched, and a failure leaves the request as it was.
    /// <para>
    /// A server's own tab asks with <c>federationOrigin=&lt;server name&gt;</c>. The
    /// query is then held to the titles that server has: its titles shown here,
    /// and titles this server owns that it also holds (those have one card, the
    /// own one, so no tag could find them). The list is put in the query's own
    /// <c>ids</c>, so every page is full and the total is that server's total.
    /// </para>
    /// </remarks>
    public sealed class FederationLocalOnlyItemsFilter : IAsyncActionFilter
    {
        internal const string Marker = "Federated";

        /// <summary>Query parameter naming the server whose titles a library page wants.</summary>
        internal const string OriginParameter = "federationOrigin";

        /// <summary>An id no item has: what "this server has none of these" is asked as.</summary>
        internal static readonly Guid NoMatch = new("fedfedfe-0000-4000-8000-00000000fed0");

        private static readonly BaseItemKind[] DefaultKinds = { BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.MusicAlbum };
        private static readonly TimeSpan MemoLife = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan UnavailableLife = TimeSpan.FromSeconds(10);
        private static readonly ConcurrentDictionary<string, (DateTime AtUtc, Guid[] Ids)> Memo = new(StringComparer.OrdinalIgnoreCase);

        private readonly ILibraryManager _library;
        private readonly ILogger<FederationLocalOnlyItemsFilter> _logger;
        private readonly FederationLibraryManager? _federation;

        /// <summary>
        /// Initializes a new instance of the <see cref="FederationLocalOnlyItemsFilter"/> class.
        /// </summary>
        public FederationLocalOnlyItemsFilter(ILibraryManager library, ILogger<FederationLocalOnlyItemsFilter> logger, FederationLibraryManager? federation = null)
        {
            _library = library;
            _logger = logger;
            _federation = federation;
        }

        /// <summary>Test seam: the settings the server tab is answered from.</summary>
        internal Func<Configuration.PluginConfiguration?> Settings { get; set; } = () => Plugin.Instance?.Configuration;

        /// <summary>Test seam: the catalogue, when no federation manager is given.</summary>
        internal FederationItemCache? CacheOverride { get; set; }

        internal static void ResetMemo()
        {
            Memo.Clear();
            Volatile.Write(ref _unavailableMemo, new UnavailableSnapshot());
            lock (CoverGate) _coverMemo = null;
        }

        /// <inheritdoc />
        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var origin = context.HttpContext.Request.Query[OriginParameter].FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
            // Separate flag so a friend can have any display name.
            var includeFlex = context.HttpContext.Request.Query["federationFriends"] == "imports";
            var friendsOnly = includeFlex || context.HttpContext.Request.Query["federationFriends"] == "1";
            if (IsHomeRow(context))
            {
                await AnswerHomeRowAsync(context, next, origin?.Trim(), friendsOnly, includeFlex).ConfigureAwait(false);
                return;
            }

            var args = context.ActionArguments;
            var originalIds = args.TryGetValue("ids", out var idsArg) ? idsArg as Guid[] : null;
            var originalExclusions = args.TryGetValue("excludeItemIds", out var excludedArg) ? excludedArg as Guid[] : null;
            if ((friendsOnly || origin != null) && IsItemsQuery(context) && context.ActionArguments.ContainsKey("ids"))
            {
                try
                {
                    var onServer = ItemIdsOnServer(
                        origin?.Trim(),
                        context.ActionArguments.TryGetValue("parentId", out var parent) ? parent as Guid? : null,
                        context.ActionArguments.TryGetValue("includeItemTypes", out var kinds) ? kinds as BaseItemKind[] : null, friendsOnly, includeFlex);
                    var ids = NarrowTo(context.ActionArguments["ids"] as Guid[], onServer);
                    context.ActionArguments["ids"] = ids;

                    // A page number kept from a longer list would show nothing.
                    if (context.ActionArguments.TryGetValue("startIndex", out var start) && start is int index && index >= ids.Length)
                    {
                        context.ActionArguments["startIndex"] = 0;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "[Federation] Could not apply the server tab's library filter");
                }
            }
            else if (IsItemsQuery(context) && context.ActionArguments.ContainsKey("excludeItemIds") && AsksForLocalOnly(context.HttpContext.Request.Query["ExcludeItemTags"]))
            {
                try
                {
                    var federated = _library.GetItemIds(new InternalItemsQuery
                    {
                        Tags = new[] { Marker },
                        Recursive = true
                    });
                    context.ActionArguments["excludeItemIds"] = MergeExcluded(
                        context.ActionArguments.TryGetValue("excludeItemIds", out var existing) ? existing as Guid[] : null,
                        federated);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "[Federation] Could not apply the local-only library filter");
                }
            }

            // Titles whose every server is offline are left out by the server, so a
            // page is full and the count is right. The browser used to hide their
            // cards after the page had been filled, which left short pages.
            HashSet<Guid>? coverless = null;
            UnavailableIndex? offline = null;
            IReadOnlySet<Guid>? oversizedOffline = null;
            if (IsItemsQuery(context) && context.ActionArguments.ContainsKey("excludeItemIds"))
            {
                try
                {
                    coverless = CanContainPosters(context) ? CoverlessFlexIds() : new();
                    offline = UnavailableItems();
                    var unavailable = offline.ForQuery(args);
                    // A predicate larger than the database budget will be
                    // replaced by its complement or checked in the response.
                    // Reuse the index instead of rebuilding it twice per page.
                    if (unavailable == null)
                    {
                        oversizedOffline = offline.All;
                        unavailable = Array.Empty<Guid>();
                    }
                    if (coverless.Count > 0 || unavailable.Any())
                    {
                        context.ActionArguments["excludeItemIds"] = MergeExcluded(
                            context.ActionArguments.TryGetValue("excludeItemIds", out var existing) ? existing as Guid[] : null,
                            unavailable.Concat(coverless));
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "[Federation] Could not leave offline servers' titles out of a library query");
                }
            }

            var residual = IsItemsQuery(context) ? BoundLibraryFilter(args, originalIds, originalExclusions, oversizedOffline) : null;
            var executed = await next().ConfigureAwait(false);

            // Check the authorized response against the complete set as well:
            // a search index can return a hit outside the requested ids or kinds.
            if ((residual != null || coverless?.Count > 0 || offline?.All.Count > 0) && executed.Result is Microsoft.AspNetCore.Mvc.ObjectResult
                { Value: MediaBrowser.Model.Querying.QueryResult<BaseItemDto> page } filtered)
            {
                var kept = page.Items.Where(i => (residual == null || residual(i.Id))
                    && coverless?.Contains(i.Id) != true && offline?.All.Contains(i.Id) != true).ToList();
                if (kept.Count != page.Items.Count)
                    filtered.Value = new MediaBrowser.Model.Querying.QueryResult<BaseItemDto>(
                        page.StartIndex, FilteredTotal(page, kept.Count), kept);
            }

            // A search does not honour the id list (Jellyfin answers it from the
            // search index), so a server tab's search is narrowed in the answer.
            if ((friendsOnly || origin != null) && IsItemsQuery(context)
                && context.HttpContext.Request.Query.Any(q => string.Equals(q.Key, "searchTerm", StringComparison.OrdinalIgnoreCase) && q.Value.Any(v => !string.IsNullOrWhiteSpace(v)))
                && executed.Result is Microsoft.AspNetCore.Mvc.ObjectResult { Value: MediaBrowser.Model.Querying.QueryResult<BaseItemDto> found } answer)
            {
                try
                {
                    if (HomeRowRule(origin?.Trim(), false, friendsOnly: friendsOnly, includeFlex: includeFlex) is { } keep)
                    {
                        var items = NarrowRow(found.Items, keep, null);
                        answer.Value = new MediaBrowser.Model.Querying.QueryResult<BaseItemDto>(found.StartIndex, FilteredTotal(found, items.Count), items);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "[Federation] Could not narrow a search for the server tab");
                }
            }
        }

        // Jellyfin 12 binds one SQLite variable per ID, with padding. Leave
        // room for Jellyfin's own permissions, parent IDs and other predicates.
        private const int FilterBudget = 12000;

        internal Func<Guid, bool>? BoundLibraryFilter(IDictionary<string, object?> args, Guid[]? originalIds, Guid[]? originalExclusions,
            IReadOnlySet<Guid>? oversizedOffline = null)
        {
            var ids = args.TryGetValue("ids", out var include) ? include as Guid[] : null;
            var excluded = args.TryGetValue("excludeItemIds", out var exclude) ? exclude as Guid[] : null;
            if (oversizedOffline == null && ((long)(ids?.Length ?? 0) + (excluded?.Length ?? 0) <= FilterBudget
                || (ReferenceEquals(ids, originalIds) && ReferenceEquals(excluded, originalExclusions)))) return null;

            // Never pass an oversized plugin predicate through on a failed lookup.
            if (args.ContainsKey("ids")) args["ids"] = originalIds ?? Array.Empty<Guid>();
            if (args.ContainsKey("excludeItemIds")) args["excludeItemIds"] = originalExclusions ?? Array.Empty<Guid>();
            var deny = (excluded ?? Array.Empty<Guid>()).ToHashSet();
            var allow = ids is { Length: > 0 } ? ids.ToHashSet() : null;
            bool Keep(Guid id) => (allow == null || allow.Contains(id)) && !deny.Contains(id) && oversizedOffline?.Contains(id) != true;
            var remaining = FilterBudget - (originalExclusions?.Length ?? 0);
            if (remaining <= 0) return Keep;
            if (allow != null)
            {
                allow.ExceptWith(deny);
                if (oversizedOffline != null) allow.RemoveWhere(oversizedOffline.Contains);
                if (allow.Count <= remaining)
                {
                    args["ids"] = allow.Count == 0 ? new[] { NoMatch } : allow.ToArray();
                    return Keep;
                }
            }

            try
            {
                var kinds = args.TryGetValue("includeItemTypes", out var types) ? types as BaseItemKind[] : null;
                var scope = _library.GetItemIds(new InternalItemsQuery
                {
                    Recursive = true, IncludeItemTypes = kinds ?? Array.Empty<BaseItemKind>()
                });
                // Unlike the inclusion branch, this branch retains the caller's IDs.
                var remainingForExclusions = remaining - (originalIds?.Length ?? 0);
                if (remainingForExclusions > 0 && args.ContainsKey("excludeItemIds"))
                {
                    var rejected = scope.Where(id => !Keep(id)).Take(remainingForExclusions + 1).ToArray();
                    if (rejected.Length <= remainingForExclusions)
                    {
                        args["excludeItemIds"] = MergeExcluded(originalExclusions, rejected);
                        // A new item outside the snapshot must not leak into an origin tab.
                        return Keep;
                    }
                }
                var accepted = scope.Where(Keep).Take(remaining + 1).ToArray();
                if (args.ContainsKey("ids") && accepted.Length <= remaining)
                {
                    args["ids"] = accepted.Length == 0 ? new[] { NoMatch } : accepted;
                    return Keep;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Falling back to response filtering for a large library");
            }
            return Keep;
        }

        /// <summary>Test seam: whether a server is known to be offline.</summary>
        internal Func<string, bool> IsOffline { get; set; } = id => FederationItemPersistenceService.AvailabilityOverride?.IsOffline(id) == true;

        /// <summary>Test seam: the library id of a catalogue entry.</summary>
        internal Func<FederatedCacheEntry, Guid>? ItemIdOf { get; set; }

        private sealed record UnavailableSnapshot(FederationItemCache? Cache = null, DateTime Until = default,
            HashSet<string>? Live = null, Lazy<UnavailableIndex>? Index = null)
        {
            public bool Matches(FederationItemCache cache, HashSet<string> live, DateTime now)
                => Cache == cache && Until > now && live.SetEquals(Live!);
        }

        private static UnavailableSnapshot _unavailableMemo = new();

        // A native home screen asks for several short rows at once. Share the
        // membership set, never a viewer's response or a mutable action argument.
        // Keep the type buckets separate so, for example, thousands of offline
        // episodes cannot force a database-wide complement scan for a movie grid.
        private sealed class UnavailableIndex
        {
            public static readonly UnavailableIndex Empty = new();
            private readonly Type? _onlyType;
            // A null bucket has exceeded the SQLite budget. Its IDs are
            // already in All, so no second copy of a huge season is needed.
            private readonly Dictionary<Type, List<Guid>?> _byType = new();
            public IReadOnlySet<Guid> All { get; }

            private UnavailableIndex() => All = new HashSet<Guid>();

            public UnavailableIndex(FederationItemCache cache, HashSet<string> live, Func<FederatedCacheEntry, Guid> idOf)
            {
                var rows = cache.GetEntriesForAvailability();
                var all = new HashSet<Guid>();
                string? lastKind = null;
                Type? lastType = null;
                List<Guid>? bucket = null;
                int scanned = 0;
                foreach (var entry in rows)
                {
                    scanned++;
                    if (HasSourceOn(entry, live)) continue;

                    // Materialize separate buckets only when a second kind
                    // appears. Consecutive episodes reuse the last lookup.
                    if (lastType == null || lastKind != entry.ItemType)
                    {
                        lastKind = entry.ItemType;
                        var type = FederationLibraryManager.GetClrType(lastKind);
                        if (type != lastType && lastType != null)
                        {
                            if (_byType.Count == 0)
                                _byType[lastType] = all.Count > FilterBudget ? null : new List<Guid>(all);
                            if (!_byType.TryGetValue(type, out bucket)) _byType[type] = bucket = new();
                        }
                        lastType = type;
                    }
                    var id = idOf(entry);
                    if (!all.Add(id)) continue;

                    // Estimate the initial capacity once from observed offline
                    // density. Avoid a catalog-sized reservation for a small
                    // outage, and cap the estimate when the sample is skewed.
                    const int sample = 256;
                    if (all.Count == sample && rows.TryGetNonEnumeratedCount(out var total))
                        all.EnsureCapacity((int)Math.Min(131072L, (long)total * sample / scanned));
                    if (bucket != null)
                    {
                        if (bucket.Count == FilterBudget) _byType[lastType] = bucket = null;
                        else bucket.Add(id);
                    }
                }
                if (_byType.Count == 0) _onlyType = lastType;
                All = all;
            }

            // Null requests the bounded complement path. An empty sequence
            // means this query can skip all offline exclusions.
            public IEnumerable<Guid>? ForQuery(IDictionary<string, object?> args)
            {
                if (All.Count == 0) return All;
                if (args.TryGetValue("ids", out var selected) && selected is Guid[] { Length: > 0 and <= FilterBudget } ids && ids.Length < All.Count)
                    return ids.Where(All.Contains);

                var include = args.TryGetValue("includeItemTypes", out var kinds) ? kinds as BaseItemKind[] : null;
                var exclude = args.TryGetValue("excludeItemTypes", out var omitted) ? omitted as BaseItemKind[] : null;
                if (include is not { Length: > 0 } && exclude is not { Length: > 0 })
                    return All.Count > FilterBudget ? null : All;
                bool Matches(Type type)
                {
                    // Match the CLR type Jellyfin actually materializes, including
                    // the fallback for an unknown external provider's type.
                    if (!Enum.TryParse<BaseItemKind>(type.Name, out var kind)) return true;
                    return (include is not { Length: > 0 } || include.Contains(kind)) && exclude?.Contains(kind) != true;
                }
                if (_onlyType != null)
                {
                    if (!Matches(_onlyType)) return Array.Empty<Guid>();
                    return All.Count > FilterBudget ? null : All;
                }
                IEnumerable<Guid>? result = null;
                int count = 0;
                foreach (var (type, bucket) in _byType)
                {
                    if (!Matches(type)) continue;
                    if (bucket == null || (count += bucket.Count) > FilterBudget) return null;
                    result = result == null ? bucket : result.Concat(bucket);
                }
                return result ?? Array.Empty<Guid>();
            }
        }

        // Only look at this Jellyfin's image store. A primary tag from upstream
        // can mean a video still or an image that failed to download. Never fetch
        // artwork while building a library page or delete an item for missing art.
        private static readonly object CoverGate = new();
        private static (FederationItemCache Cache, DateTime Until, HashSet<Guid> Ids)? _coverMemo;

        private static bool CanContainPosters(ActionExecutingContext context)
        {
            if (context.ActionDescriptor.RouteValues.TryGetValue("action", out var action) && action == "GetNextUp") return false;
            return !context.ActionArguments.TryGetValue("includeItemTypes", out var types)
                || types is not BaseItemKind[] { Length: > 0 } kinds
                || kinds.Any(k => k is BaseItemKind.Movie or BaseItemKind.Series);
        }

        private HashSet<Guid> CoverlessFlexIds()
        {
            try { return ReadCoverlessFlexIds(); }
            catch (Exception ex)
            {
                // An unavailable image index must not remove the offline or server-tab rules.
                _logger.LogDebug(ex, "[Federation] Could not read local poster information");
                return new();
            }
        }

        private HashSet<Guid> ReadCoverlessFlexIds()
        {
            var cache = CacheOverride ?? _federation?.Cache;
            var idOf = ItemIdOf ?? (_federation == null ? null : new Func<FederatedCacheEntry, Guid>(_federation.ComputeItemId));
            var flex = Settings()?.RemoteServers?.Where(FlexPrivacy.IsFlex).Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (cache == null || idOf == null || flex == null || flex.Count == 0) return new();
            lock (CoverGate)
            {
                if (_coverMemo is { } memo && memo.Cache == cache && memo.Until > DateTime.UtcNow) return memo.Ids;
                var kinds = new[] { BaseItemKind.Movie, BaseItemKind.Series };
                var primary = _library.GetItemIds(new InternalItemsQuery
                {
                    Recursive = true, IncludeItemTypes = kinds, ImageTypes = new[] { MediaBrowser.Model.Entities.ImageType.Primary }
                }).ToHashSet();
                primary.ExceptWith(_library.GetItemIds(new InternalItemsQuery
                {
                    Recursive = true, IncludeItemTypes = kinds,
                    HasAnyProviderId = new Dictionary<string, string> { [FederationArtworkService.PrimaryImageTagProviderId] = "placeholder:1" }
                }));
                var ids = new HashSet<Guid>();
                foreach (var entry in cache.GetEntriesForAvailability())
                {
                    if (entry.ItemType is not ("Movie" or "Series")) continue;
                    if (entry.SingleSource() is { } only)
                    {
                        if (!flex.Contains(only.ServerId)) continue;
                    }
                    else
                    {
                        var sources = entry.GetSourcesSnapshot();
                        if (sources.Length == 0 || !sources.All(s => flex.Contains(s.ServerId))) continue;
                    }
                    var id = idOf(entry);
                    if (!primary.Contains(id)) ids.Add(id);
                }
                _coverMemo = (cache, DateTime.UtcNow.AddMinutes(2), ids);
                return ids;
            }
        }

        /// <summary>
        /// Library ids of the titles nobody can play right now: every server that
        /// holds one is switched off or known to be offline (a server not checked
        /// yet hides nothing). Remembered for a few seconds.
        /// </summary>
        internal IReadOnlySet<Guid> UnavailableItemIds() => UnavailableItems().All;

        private UnavailableIndex UnavailableItems()
        {
            var memo = Volatile.Read(ref _unavailableMemo);
            var config = Settings();
            var cache = CacheOverride ?? _federation?.Cache;
            if (cache == null || config?.RemoteServers is not { Count: > 0 } servers)
                return UnavailableIndex.Empty;

            // Recheck availability before reusing a list. In the common all-live
            // case no ID sets, closures or catalog snapshots are needed.
            HashSet<string>? live = null, seen = null;
            for (int i = 0; i < servers.Count; i++)
            {
                var server = servers[i];
                if (string.IsNullOrEmpty(server.Id)) continue;
                if (live == null)
                {
                    if (server.Enabled && !IsOffline(server.Id)) continue;
                    live = new(StringComparer.OrdinalIgnoreCase);
                    for (int n = 0; n < i; n++)
                        if (!string.IsNullOrEmpty(servers[n].Id)) live.Add(servers[n].Id);
                    seen = new(live, StringComparer.OrdinalIgnoreCase) { server.Id };
                    continue;
                }
                if (seen!.Add(server.Id) && server.Enabled && !IsOffline(server.Id)) live.Add(server.Id);
            }

            if (live == null || live.Count == seen!.Count)
            {
                if (memo.Cache == cache) Interlocked.CompareExchange(ref _unavailableMemo, new UnavailableSnapshot(), memo);
                return UnavailableIndex.Empty;
            }

            var now = DateTime.UtcNow;
            if (!memo.Matches(cache, live, now))
            {
                var idOf = ItemIdOf ?? (_federation == null ? null : new Func<FederatedCacheEntry, Guid>(_federation.ComputeItemId));
                if (idOf == null) return UnavailableIndex.Empty;
                // Publish the lazy scan before reading the catalogue. A reset or
                // host change can retire it mid-read without waiting for the scan.
                var next = new UnavailableSnapshot(cache, now + UnavailableLife, live,
                    new Lazy<UnavailableIndex>(() => new UnavailableIndex(cache, live, idOf)));
                var current = Interlocked.CompareExchange(ref _unavailableMemo, next, memo);
                memo = current.Matches(cache, live, now) ? current : next;
            }

            try { return memo.Index!.Value; }
            catch
            {
                // Lazy caches exceptions. Let the next request retry, without
                // retiring a newer successful scan.
                Interlocked.CompareExchange(ref _unavailableMemo, new UnavailableSnapshot(), memo);
                throw;
            }
        }

        private static bool HasSourceOn(FederatedCacheEntry entry, HashSet<string> servers)
        {
            if (servers.Count == 0) return false;
            if (entry.SingleSource() is { } only) return servers.Contains(only.ServerId);
            foreach (var source in entry.GetSourcesSnapshot())
                if (servers.Contains(source.ServerId)) return true;
            return false;
        }

        /// <summary>True when an ExcludeItemTags value (comma or pipe separated) names the federated tag.</summary>
        internal static bool AsksForLocalOnly(IEnumerable<string?> values)
            => values.Any(value => !string.IsNullOrEmpty(value)
                && value.Split(new[] { ',', '|' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Any(tag => string.Equals(tag, Marker, StringComparison.OrdinalIgnoreCase)));

        /// <summary>The query's own exclusions plus every federated item, without duplicates.</summary>
        internal static Guid[] MergeExcluded(Guid[]? existing, IEnumerable<Guid> federated)
            => (existing ?? Array.Empty<Guid>()).Concat(federated).Distinct().ToArray();

        /// <summary>The query's own ids held to <paramref name="onServer"/>; never empty, because an empty list means "no filter".</summary>
        internal static Guid[] NarrowTo(Guid[]? existing, IReadOnlyCollection<Guid> onServer)
        {
            var ids = existing is { Length: > 0 } ? existing.Intersect(onServer).ToArray() : onServer.ToArray();
            return ids.Length == 0 ? new[] { NoMatch } : ids;
        }

        /// <summary>
        /// Every title of the asked kinds, under the asked library, that the named
        /// server has: shown from it, or owned here and also held there.
        /// </summary>
        internal Guid[] ItemIdsOnServer(string? serverName, Guid? parentId, BaseItemKind[]? kinds, bool friendsOnly = false, bool includeFlex = false)
        {
            var config = Settings();
            var cache = CacheOverride ?? _federation?.Cache;
            if (config == null || cache == null)
            {
                return Array.Empty<Guid>();
            }

            var serverIds = (config.RemoteServers ?? new List<Configuration.RemoteServer>())
                .Where(s => friendsOnly
                    ? (FriendLibrary.Direct(s) || (includeFlex && s.Enabled && FlexPrivacy.IsFlex(s))) && !IsOffline(s.Id)
                    : s.Enabled && !LinkCatalog.IsHiddenLinkedSource(s)
                        && string.Equals((s.Name ?? string.Empty).Trim(), serverName, StringComparison.OrdinalIgnoreCase))
                .Select(s => s.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (serverIds.Count == 0)
            {
                return Array.Empty<Guid>();
            }

            var wantedKinds = kinds is { Length: > 0 } ? kinds : DefaultKinds;
            var memoKey = (friendsOnly ? "friends/" : "server/") + string.Join("|", serverIds.OrderBy(id => id, StringComparer.OrdinalIgnoreCase))
                + "/" + (parentId?.ToString("N") ?? string.Empty)
                + "/" + string.Join(",", wantedKinds.OrderBy(k => k));
            var now = DateTime.UtcNow;
            if (Memo.TryGetValue(memoKey, out var memo) && now - memo.AtUtc < MemoLife)
            {
                return memo.Ids;
            }

            var query = new InternalItemsQuery { Recursive = true, IncludeItemTypes = wantedKinds };
            if (friendsOnly) query.Tags = [Marker];
            if (parentId is { } parentValue && parentValue != Guid.Empty)
            {
                query.ParentId = parentValue;
            }

            var result = new List<Guid>();
            foreach (var item in _library.GetItemList(query))
            {
                var key = FederationLibraryManager.GetFederationKey(item);
                if (friendsOnly && key == null) continue;
                var entry = key != null
                    ? cache.GetEntryByKey(key)
                    : OwnedTitleFriendCopies.Listed(config) ? OwnedTitleFriendCopies.FindEntry(cache, config, item) : null;
                if (entry != null && HasSourceOn(entry, serverIds))
                {
                    result.Add(item.Id);
                }
            }

            var found = result.ToArray();
            if (Memo.Count > 64)
            {
                Memo.Clear();
            }

            Memo[memoKey] = (now, found);
            return found;
        }

        /// <summary>
        /// The home page's rows (Recently Added, Continue Watching, Next Up). Their
        /// endpoints take no list of ids to hold the answer to, so the answer itself
        /// is narrowed: more is asked for, what does not belong is taken out, and the
        /// row is cut back to the length the page wanted. The browser used to hide
        /// those cards, which left short rows and showed apps the unfiltered list.
        /// </summary>
        private async Task AnswerHomeRowAsync(ActionExecutingContext context, ActionExecutionDelegate next, string? origin, bool friendsOnly, bool includeFlex)
        {
            Func<BaseItemDto, bool>? keep = null;
            int? wanted = null;
            try
            {
                var localOnly = AsksForLocalOnly(context.HttpContext.Request.Query["ExcludeItemTags"]);
                keep = HomeRowRule(origin, localOnly, CanContainPosters(context), friendsOnly, includeFlex);
                // Only Latest is unpaged. Pulling matches from the next window
                // of Next Up or Resume repeats them when the client advances.
                var widen = context.ActionDescriptor.RouteValues["controller"] == "UserLibrary";
                if (keep != null && widen && context.ActionArguments.TryGetValue("limit", out var limit) && limit is int asked && asked > 0)
                {
                    wanted = asked;
                    context.ActionArguments["limit"] = WidenedLimit(asked);
                }
            }
            catch (Exception ex)
            {
                keep = null;
                _logger.LogDebug(ex, "[Federation] Could not prepare a home row for the server tab");
            }

            var executed = await next().ConfigureAwait(false);
            if (keep == null || executed.Result is not Microsoft.AspNetCore.Mvc.ObjectResult answer)
            {
                return;
            }

            try
            {
                if (answer.Value is MediaBrowser.Model.Querying.QueryResult<BaseItemDto> page)
                {
                    var matches = page.Items.Where(keep).ToList();
                    var removed = page.Items.Count - matches.Count;
                    if (removed == 0 && (wanted == null || matches.Count <= wanted)) return;
                    var items = wanted is { } count ? matches.Take(count).ToList() : matches;
                    var total = FilteredTotal(page, matches.Count);
                    answer.Value = new MediaBrowser.Model.Querying.QueryResult<BaseItemDto>(page.StartIndex, total, items);
                }
                else if (answer.Value is IEnumerable<BaseItemDto> list)
                {
                    answer.Value = NarrowRow(list, keep, wanted);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Could not narrow a home row for the server tab");
            }
        }

        // Partial results use Jellyfin's original offsets. Subtracting hidden
        // hits on one page can make the next page unreachable.
        private static int FilteredTotal(MediaBrowser.Model.Querying.QueryResult<BaseItemDto> page, int kept)
            => page.StartIndex == 0 && page.Items.Count == page.TotalRecordCount ? kept : page.TotalRecordCount;

        /// <summary>How many to ask Jellyfin for so a narrowed row can still be full.</summary>
        internal static int WidenedLimit(int asked) => asked >= 300 ? asked : Math.Clamp(asked * 5, 60, 300);

        /// <summary>The titles of <paramref name="items"/> that pass, cut to the asked length.</summary>
        internal static List<BaseItemDto> NarrowRow(IEnumerable<BaseItemDto> items, Func<BaseItemDto, bool> keep, int? wanted)
        {
            var kept = items.Where(keep);
            return (wanted is { } count ? kept.Take(count) : kept).ToList();
        }

        /// <summary>
        /// What a home row keeps: under a server's tab the titles that server has,
        /// under "This server" everything not shown from another server, and always
        /// nothing whose every server is offline. An episode or a track goes by its
        /// show or album. Null when there is nothing to take out.
        /// </summary>
        internal Func<BaseItemDto, bool>? HomeRowRule(string? origin, bool localOnly, bool checkPosters = true, bool friendsOnly = false, bool includeFlex = false)
        {
            var offline = UnavailableItemIds();
            var coverless = checkPosters ? CoverlessFlexIds() : new HashSet<Guid>();
            HashSet<Guid>? onServer = null;
            HashSet<Guid>? shownFromElsewhere = null;
            if (friendsOnly || !string.IsNullOrEmpty(origin))
            {
                onServer = ItemIdsOnServer(origin, null, null, friendsOnly, includeFlex).ToHashSet();
            }
            else if (localOnly)
            {
                shownFromElsewhere = _library.GetItemIds(new InternalItemsQuery { Tags = new[] { Marker }, Recursive = true }).ToHashSet();
            }

            if (onServer == null && shownFromElsewhere == null && offline.Count == 0 && coverless.Count == 0)
            {
                return null;
            }

            bool In(IReadOnlySet<Guid> set, BaseItemDto dto)
                => set.Contains(dto.Id)
                    || (dto.SeriesId is { } series && set.Contains(series))
                    || (dto.AlbumId is { } album && set.Contains(album));

            return dto => dto != null
                && !coverless.Contains(dto.Id)
                && !In(offline, dto)
                && (onServer == null || In(onServer, dto))
                && (shownFromElsewhere == null || !In(shownFromElsewhere, dto));
        }

        private static bool IsHomeRow(ActionExecutingContext context)
        {
            var values = context.ActionDescriptor.RouteValues;
            if (!values.TryGetValue("controller", out var controller) || !values.TryGetValue("action", out var action))
            {
                return false;
            }

            return (string.Equals(controller, "UserLibrary", StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(action, "GetLatestMedia", StringComparison.Ordinal) || string.Equals(action, "GetLatestMediaLegacy", StringComparison.Ordinal)))
                || (string.Equals(controller, "Items", StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(action, "GetResumeItems", StringComparison.Ordinal) || string.Equals(action, "GetResumeItemsLegacy", StringComparison.Ordinal)))
                || (string.Equals(controller, "TvShows", StringComparison.OrdinalIgnoreCase) && string.Equals(action, "GetNextUp", StringComparison.Ordinal));
        }

        private static bool IsItemsQuery(ActionExecutingContext context)
        {
            var values = context.ActionDescriptor.RouteValues;
            return values.TryGetValue("controller", out var controller)
                && string.Equals(controller, "Items", StringComparison.OrdinalIgnoreCase)
                && values.TryGetValue("action", out var action)
                && (string.Equals(action, "GetItems", StringComparison.Ordinal)
                    || string.Equals(action, "GetItemsByUserIdLegacy", StringComparison.Ordinal));
        }
    }
}
