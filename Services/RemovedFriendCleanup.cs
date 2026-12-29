using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services;

public partial class FederationItemCache
{
    // One pass, including orphaned cache rows from renamed/deleted mappings.
    // A surviving card retains the other owners' exact file records.
    internal void PruneRemovedFriend(string id, HashSet<string> affected)
    {
        foreach (var pair in _entries)
        {
            var entry = pair.Value;
            if (entry.PruneSources(id, static _ => true) == 0) continue;
            affected.Add(entry.MappingName);
            if (entry.SourceCount == 0) _entries.TryRemove(pair);
            EntryChanged(pair.Key);
        }
        RemoveStaleIndexEntries();
        foreach (var name in affected)
        {
            var prefix = RemovalKey(name, id);
            SetPendingRemoval(prefix, null);
            foreach (var key in _syncIndexes.Keys.Where(k => k.StartsWith(prefix + "|", StringComparison.OrdinalIgnoreCase)))
                RemoveSyncIndex(key);
        }
    }
}

public partial class FederationSyncService
{
    // Apply only to the disconnected row. A new friend at the same address
    // has a different ID and may already have its own library mappings.
    internal static HashSet<string> DetachMappings(PluginConfiguration config, string serverId)
    {
        var affected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mapping in config.LibraryMappings ?? [])
        {
            if (mapping.RemoteLibrarySources?.Any(s => s.ServerId == serverId) == true)
            {
                mapping.RemoteLibrarySources = mapping.RemoteLibrarySources.Where(s => s.ServerId != serverId).ToList();
                affected.Add(mapping.LocalLibraryName);
            }
            if (mapping.RemoteServerIds?.Contains(serverId) == true)
            {
                mapping.RemoteServerIds = mapping.RemoteServerIds.Where(id => id != serverId).ToList();
                affected.Add(mapping.LocalLibraryName);
            }
        }
        config.OutgoingFriendRequests.RemoveAll(r => r.ReplacesServerId == serverId);
        config.IncomingFriendRequests.RemoveAll(r => r.ReplacesServerId == serverId);
        return affected;
    }

    // An already running sync can still publish its previous snapshot. Drain
    // it before pruning, then use the latest configuration to reconcile.
    internal Task<bool> FinishRemovalAsync(string id, HashSet<string> affected, CancellationToken stopping)
        => Task.Run(async () =>
        {
            try
            {
                await _syncLock.WaitAsync(stopping).ConfigureAwait(false);
                try
                {
                    var config = Plugin.Instance?.Configuration;
                    if (config == null || config.RemoteServers.Any(s => s.Id == id)) return false;
                    _cache.PruneRemovedFriend(id, affected);
                    var ok = await _cache.SaveAfterSelectedSyncAsync().ConfigureAwait(false);
                    foreach (var mapping in (config.LibraryMappings ?? []).Where(m => m.Enabled && affected.Contains(m.LocalLibraryName)).ToArray())
                    {
                        if (!await _persistence.TryReconcileMappingAsync(mapping, stopping, false, false, false).ConfigureAwait(false))
                            ok = false;
                    }
                    if (!ok) _logger.LogWarning("[Federation] A library refresh is needed to finish removing a friend");
                    return ok;
                }
                finally { _syncLock.Release(); }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return false; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Federation] Could not finish removal. Refresh the affected libraries");
                return false;
            }
        });
}
