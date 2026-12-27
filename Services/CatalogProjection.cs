using System;
using System.Collections.Generic;
using Jellyfin.Plugin.Federation.Configuration;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>Build the browser's source labels from one availability snapshot per server.</summary>
internal static class CatalogProjection
{
    internal static (Dictionary<string, string> Items, List<string> UnavailableIds) Build(
        IEnumerable<FederatedCacheEntry> entries, IEnumerable<RemoteServer> servers,
        Func<string, ServerReachability> reach, Func<FederatedCacheEntry, Guid> localId)
    {
        var live = new Dictionary<string, (string Name, bool Online)>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in servers)
        {
            if (!server.Enabled || LinkCatalog.IsHiddenLinkedSource(server) || string.IsNullOrEmpty(server.Id)) continue;
            var state = reach(server.Id);
            if (state != ServerReachability.Offline)
                live[server.Id] = (server.Name ?? string.Empty, state == ServerReachability.Online);
        }

        var items = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var id = localId(entry).ToString("N");
            if (items.ContainsKey(id)) continue;
            string? name = null;
            foreach (var source in entry.GetSourcesSnapshot())
            {
                if (!live.TryGetValue(source.ServerId, out var server)) continue;
                // Keep the first unchecked host available while startup probes run.
                if (server.Online) { name = server.Name; break; }
                name ??= server.Name;
            }

            if (name == null) missing.Add(id);
            else
            {
                items[id] = name;
                missing.Remove(id);
            }
        }
        return (items, new List<string>(missing));
    }
}
