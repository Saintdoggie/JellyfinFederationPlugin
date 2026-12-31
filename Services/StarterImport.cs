using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services;

internal sealed record StarterSelection(string Server, string Library, string Destination, Guid Series, Guid Episode)
{
    internal static RemoteServer? Resolve(string serverId, string libraryId, string destination)
    {
        var config = Plugin.Instance?.Configuration;
        var server = config?.RemoteServers?.Find(s => s.Id == serverId);
        if (server is not { Enabled: true, Kind: ServerKind.Jellyfin, IsThroughLink: false }
            || !FriendPrivacyPolicy.Active(server) || LinkCatalog.IsHiddenLinkedSource(server)
            || string.IsNullOrWhiteSpace(server.ApiKey) || string.IsNullOrWhiteSpace(libraryId)
            || string.IsNullOrWhiteSpace(destination)) return null;
        return config!.LibraryMappings?.Any(m => m.Enabled && m.LocalLibraryName == destination
            && m.MediaType == "Series" && m.RemoteLibrarySources?.Any(s =>
                s.ServerId == serverId && s.RemoteLibraryId == libraryId) == true) == true ? server : null;
    }

    internal static BaseItemDto? FirstEpisode(IEnumerable<BaseItemDto> rows, Guid series)
        => rows.Where(x => x.Type == BaseItemKind.Episode && x.SeriesId == series
                && x.Id != Guid.Empty && x.Id != series && x.ParentIndexNumber > 0
                && x.IndexNumber > 0 && PeerCatalogPage.IsOwned(x))
            .OrderBy(x => x.ParentIndexNumber).ThenBy(x => x.IndexNumber).FirstOrDefault();

    // Keep in-flight work intact, never enqueue a second copy and retain the
    // full index's original order for checkpoints and future page comparisons.
    internal static bool Promote(List<Guid> pending, int position, Guid episode)
    {
        var index = pending.IndexOf(episode, position);
        if (index <= position) return false;
        pending.RemoveAt(index);
        pending.Insert(position, episode);
        return true;
    }
}

public partial class FederationSyncService
{
    // One small early reconciliation per run. Never keep a priority request
    // across a restart or let repeated clicks starve other libraries.
    private readonly object _starterGate = new();
    private (Guid Run, StarterSelection Pick)? _starter;

    internal bool QueueStarter(StarterSelection pick, CancellationToken stoppingToken)
    {
        lock (_starterGate)
        {
            if (stoppingToken.IsCancellationRequested
                || StarterSelection.Resolve(pick.Server, pick.Library, pick.Destination) == null) return false;
            var run = Status.ReadRun();
            if (!run.Running)
            {
                if (!TryStartBackgroundSync(pick.Server, stoppingToken)) return false;
                run = Status.ReadRun();
            }
            else if (!run.Libraries.Any(row => row.RunId == run.RunId && row.ServerId == pick.Server
                && row.LocalLibraryName == pick.Destination && row.RemoteLibraryId == pick.Library
                && row.Mode != "legacy" && row.State is FederationSyncStatus.Waiting
                    or FederationSyncStatus.Checking or FederationSyncStatus.Ready or FederationSyncStatus.Downloading))
                return false;
            if (!run.Running || run.RunId is not Guid id) return false;
            if (_starter is { } existing && existing.Run == id) return existing.Pick == pick;
            _starter = (id, pick);
            return true;
        }
    }

    private void PromoteStarter(IndexPlan plan, RemoteLibrarySource source, string destination, int position)
    {
        if (plan.MediaType != "Episode" || plan.Starter != null) return;
        lock (_starterGate)
        {
            if (_starter is not { } request || request.Pick.Server != source.ServerId
                || request.Pick.Library != source.RemoteLibraryId || request.Pick.Destination != destination
                || !plan.Index.ContainsKey(request.Pick.Episode)) return;
            if (Status.ReadRun().RunId != request.Run)
            {
                _starter = null;
                return;
            }
            plan.Starter = request.Pick;
            plan.Reordered = StarterSelection.Promote(plan.ToFetch, position, request.Pick.Episode);
        }
    }

    // When the request arrived during the index read there can still be
    // thousands of unrelated series ahead of this episode. Import the pair
    // in dependency order before opening the normal parallel download window.
    // Later requests can still promote an unissued episode within that window.
    private async Task<bool> ImportStarterPairAsync(SourcePlan plan, LibraryMapping mapping, RemoteServer server,
        RemoteLibrarySource source, PluginConfiguration config, RemoteServerClient client, HashSet<Guid> seen,
        CancellationToken token)
    {
        if (plan.ByType is not [{ MediaType: "Series" } shows, { MediaType: "Episode" } episodes]) return true;
        PromoteStarter(episodes, source, mapping.LocalLibraryName, 0);
        if (episodes.Starter is not { } pick || episodes.ToFetch.Count == 0 || episodes.ToFetch[0] != pick.Episode
            || !client.CurrentPairing || StarterSelection.Resolve(pick.Server, pick.Library, pick.Destination) == null)
            return true;

        async Task<bool> ImportOne(IndexPlan full, Guid id)
        {
            // Reusable parents count as seen, but a skipped or absent parent
            // must never give an episode a shortcut through the incoming filter.
            if ((full.Unchanged ?? full.Next).Items.TryGetValue(id, out var known))
            {
                if (!known.Skip) seen.Add(id);
                return true;
            }
            if (!full.Index.TryGetValue(id, out var hash)) return true;

            // Reuse all ordinary validation, accounting and ancestry checks.
            // The one-row pass may publish its index, so do not let later
            // batches mutate that snapshot through a shared dictionary.
            var one = new IndexPlan
            {
                Key = full.Key, MediaType = full.MediaType, Next = CopyOf(full.Next),
                Starter = pick, StarterHandled = true
            };
            one.Index.Add(id, hash);
            one.ToFetch.Add(id);
            one.Changed.Add(id);
            if (await ApplyIndexPlanAsync(one, mapping, server, source, config, client, seen, token).ConfigureAwait(false) == null)
                return false;

            if (one.Next.Items.TryGetValue(id, out var imported))
            {
                full.ToFetch.Remove(id);
                full.Changed.Remove(id);
                full.Reordered = true;
                full.Next.Items[id] = imported;
                if (!imported.Skip) full.Keep.Add((id, imported.Season));
            }
            return true;
        }

        if (!await ImportOne(shows, pick.Series).ConfigureAwait(false)) return false;
        if (!seen.Contains(pick.Series)) return true;
        if (!await ImportOne(episodes, pick.Episode).ConfigureAwait(false)) return false;
        await PublishStarterAsync(episodes, mapping, client, config, seen, token).ConfigureAwait(false);
        return true;
    }

    private async Task PublishStarterAsync(IndexPlan plan, LibraryMapping mapping, RemoteServerClient client,
        PluginConfiguration config, HashSet<Guid> seen, CancellationToken token)
    {
        if (plan.Starter is not { } pick || plan.StarterHandled
            || !plan.Next.Items.TryGetValue(pick.Episode, out var episode)) return;
        plan.StarterHandled = true;
        if (episode.Skip || episode.Series != pick.Series || episode.Season is not Guid seasonId
            || !seen.Contains(pick.Series) || !seen.Contains(seasonId) || !seen.Contains(pick.Episode)) return;

        bool Current() => client.CurrentPairing && ReferenceEquals(Plugin.Instance?.Configuration, config)
            && StarterSelection.Resolve(pick.Server, pick.Library, pick.Destination) != null
            && plan.Next.Context == SyncContext(mapping, config.RemoteServers.First(s => s.Id == pick.Server), config, plan.MediaType);
        try
        {
            if (!Current()) return;
            var series = _cache.TryGetLocalKeyForRemoteItem(pick.Server, pick.Series);
            var season = _cache.TryGetLocalKeyForRemoteItem(pick.Server, seasonId);
            var child = _cache.TryGetLocalKeyForRemoteItem(pick.Server, pick.Episode);
            if (series == null || season == null || child == null
                || _cache.GetEntryByKey(series) is not { ItemType: "Series" } show || show.MappingName != pick.Destination
                || _cache.GetEntryByKey(season) is not { ItemType: "Season" } parent || parent.ParentKey != series
                || _cache.GetEntryByKey(child) is not { ItemType: "Episode" } item || item.ParentKey != season
                || parent.MappingName != pick.Destination || item.MappingName != pick.Destination) return;

            // Keep the partial catalogue durable before exposing these three
            // rows to Jellyfin. No pruning, migration, restamp or artwork pass.
            token.ThrowIfCancellationRequested();
            _cache.SetSyncIndex(plan.Key, CopyOf(plan.Next));
            if (!_cache.SavePublishedCheckpoint()) return;
            Status.Update(FederationSyncStatus.KeyFor(pick.Destination, pick.Server, pick.Library), s => s.Checkpointed = s.Downloaded);
            await ApplyVisibilityPoliciesAsync(config, token).ConfigureAwait(false);
            if (!Current()) return;
            var keys = new HashSet<string>(StringComparer.Ordinal) { series, season, child };
            if (await _persistence.TryReconcileMappingAsync(mapping, token, false, false, false, keys).ConfigureAwait(false))
                FederationLocalOnlyItemsFilter.ResetMemo();
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            _logger.LogWarning("[Federation] Early episode addition deferred to the normal library update ({Error})", ex.GetType().Name);
        }
    }
}
