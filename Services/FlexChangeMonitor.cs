using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services;

public partial class FederationSyncService
{
    // Kept only in memory. The full, validated sync is still authoritative.
    private readonly Dictionary<(string Server, string Library), Guid[]> _recentFlex = new();

    internal async Task WatchFlexAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(2));
        try
        {
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false))
            {
                try { await CheckFlexAsync(stop).ConfigureAwait(false); }
                catch (Exception) when (!stop.IsCancellationRequested)
                {
                    // Exceptions from an account client can include its address.
                    _logger.LogDebug("[Federation] Recent Flex check unavailable. Keeping the current library.");
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    internal async Task CheckFlexAsync(CancellationToken stop)
    {
        if (Status.Running || Plugin.Instance?.Configuration is not { } config
            || _externalCatalogs.Get(ServerKind.JellyfinAccount) is not JellyfinAccountCatalogProvider provider) return;

        var live = new HashSet<(string, string)>();
        foreach (var server in config.RemoteServers.Where(s => s.Enabled && FlexPrivacy.IsFlex(s)).ToArray())
        {
            stop.ThrowIfCancellationRequested();
            var groups = config.LibraryMappings.Where(m => m.Enabled)
                .SelectMany(m => m.RemoteLibrarySources.Where(src => src.ServerId == server.Id && !FlexDenied(server, src))
                    .Select(src => (Mapping: m, Library: src.RemoteLibraryId)))
                .GroupBy(x => x.Library, StringComparer.OrdinalIgnoreCase).ToArray();
            var changed = new HashSet<LibraryMapping>();
            var pending = new Dictionary<(string, string), Guid[]>();
            foreach (var group in groups)
            {
                var key = (server.Id, group.Key);
                live.Add(key);
                if (FederationItemPersistenceService.AvailabilityOverride?.IsOffline(server.Id) == true) continue;
                if (Status.Running || Plugin.Instance?.Configuration != config) return;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                Guid[]? ids;
                try { ids = await provider.RecentIdsAsync(server, group.Key, timeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested) { continue; }
                if (ids == null || Plugin.Instance?.Configuration != config) continue;
                var dirty = _recentFlex.TryGetValue(key, out var old)
                    ? !ids.SequenceEqual(old)
                    : group.Any(x => ids.Any(id => !_cache.HoldsRemoteItem(x.Mapping.LocalLibraryName, server.Id, id)));
                if (!dirty) { _recentFlex[key] = ids; continue; }
                pending[key] = ids;
                changed.UnionWith(group.Select(x => x.Mapping));
            }
            if (changed.Count == 0 || Plugin.Instance?.Configuration != config || !server.Enabled
                || !config.RemoteServers.Contains(server)) continue;
            var outcome = await SyncSelectedAsync(server.Id, changed, stop).ConfigureAwait(false);
            if (outcome.Success && outcome.Message != "A sync is already in progress; skipped")
                foreach (var pair in pending) _recentFlex[pair.Key] = pair.Value;
        }

        foreach (var key in _recentFlex.Keys.Where(k => !live.Contains(k)).ToList()) _recentFlex.Remove(key);
    }
}
