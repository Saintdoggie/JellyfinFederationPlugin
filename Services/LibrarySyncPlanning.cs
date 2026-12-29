using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services;

public partial class FederationSyncService
{
    private sealed record FriendPlan(HashSet<string>? Shared,
        Dictionary<string, SourcePlan> Sources);

    // The sync lock still has a single owner. Peer I/O can overlap an unrelated
    // library's write, but two mappings never reconcile concurrently.
    private async IAsyncEnumerable<LibraryMapping> ReadyMappingsAsync(
        IEnumerable<LibraryMapping> mappings, PluginConfiguration config, string? onlyServerId,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var waiting = mappings.Select(mapping => (
            Mapping: mapping,
            Servers: (mapping.RemoteLibrarySources ?? new List<RemoteLibrarySource>())
                .Select(s => s.ServerId).Where(id => onlyServerId == null || id == onlyServerId)
                .ToHashSet(StringComparer.Ordinal))).ToList();
        var sources = waiting.SelectMany(w => (w.Mapping.RemoteLibrarySources ?? new List<RemoteLibrarySource>())
            .Where(s => w.Servers.Contains(s.ServerId)).Select(s => (w.Mapping, Source: s)))
            .ToLookup(x => x.Source.ServerId, StringComparer.Ordinal);
        var servers = (config.RemoteServers ?? new List<RemoteServer>())
            .Where(s => s.Enabled && !string.IsNullOrEmpty(s.Id) && (onlyServerId == null || s.Id == onlyServerId))
            .DistinctBy(s => s.Id, StringComparer.Ordinal).ToList();

        _currentPlans = new(StringComparer.OrdinalIgnoreCase);
        _sharedLibrariesThisRun = new(StringComparer.Ordinal);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var gate = new SemaphoreSlim(MaxParallelFriends);
        var pending = new Dictionary<string, Task<FriendPlan>>(StringComparer.Ordinal);
        try
        {
            foreach (var server in servers)
                pending.Add(server.Id, CheckFriendAsync(server, sources[server.Id], config, gate, stop.Token));

            while (waiting.Count != 0 || pending.Count != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var pair in pending.Where(p => p.Value.IsCompleted).ToArray())
                {
                    var result = await pair.Value.ConfigureAwait(false);
                    pending.Remove(pair.Key);
                    _sharedLibrariesThisRun[pair.Key] = result.Shared;
                    foreach (var plan in result.Sources) _currentPlans[plan.Key] = plan.Value;
                }

                // Don't reorder imports from the same server or write past
                // another mapping for the same local library. All siblings of
                // a merged library must be checked before any of it is pruned.
                var blocked = new HashSet<string>(StringComparer.Ordinal);
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool progressed = false;
                for (var i = 0; i < waiting.Count;)
                {
                    var (mapping, peers) = waiting[i];
                    if (peers.Any(pending.ContainsKey) || peers.Overlaps(blocked) || names.Contains(mapping.LocalLibraryName))
                    {
                        blocked.UnionWith(peers);
                        names.Add(mapping.LocalLibraryName);
                        i++;
                        continue;
                    }

                    waiting.RemoveAt(i);
                    progressed = true;
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return mapping;
                }
                if (!progressed && pending.Count != 0)
                    await Task.WhenAny(pending.Values).ConfigureAwait(false);
            }
        }
        finally
        {
            // Early return, cancellation and persistence failures must not let
            // a previous worker publish status or touch a later sync.
            if (pending.Count != 0)
            {
                await stop.CancelAsync().ConfigureAwait(false);
                try { await Task.WhenAll(pending.Values).ConfigureAwait(false); }
                catch (Exception) { /* preserve the original failure */ }
            }
        }
    }

    private async Task<FriendPlan> CheckFriendAsync(RemoteServer server,
        IEnumerable<(LibraryMapping Mapping, RemoteLibrarySource Source)> sources, PluginConfiguration config,
        SemaphoreSlim gate, CancellationToken token)
    {
        var work = sources.Where(x => _freshFlexSources?.Contains(StatusKey(x.Mapping, x.Source)) != true
            && !LinkCatalog.IsHiddenLinkedSource(server)).ToList();
        foreach (var row in work)
            Status.Update(StatusKey(row.Mapping, row.Source), s => s.State = FederationSyncStatus.Checking);

        try { await RefreshWanBandwidthAsync(new[] { server }, token).ConfigureAwait(false); }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "[Federation] Bandwidth measurement unavailable for {Server}", server.Name);
        }
        var check = new RemoteServerClient.PeerCheck();
        HashSet<string>? shared = null;
        if (server.Kind == ServerKind.Jellyfin && !string.IsNullOrEmpty(server.ApiKey))
        {
            var before = server.FriendUserAccessRules;
            PeerUserRulesResult? rules = null;
            RemoteServerClient? rulesClient = null;
            try
            {
                rulesClient = _clientFactory.GetClient(server);
                if (rulesClient != null) rules = await rulesClient.GetUserRulesAsync(token).ConfigureAwait(false);
                if (rules is { Supported: true } && rulesClient?.CurrentPairing == true)
                    check.ConfirmPeer(rulesClient);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "[Federation] Could not pull per-user rules from {Server}", server.Name);
            }

            // A newer rule push or a replaced server wins over a slow pull.
            // Don't delay enforcement until an unrelated index request finishes.
            token.ThrowIfCancellationRequested();
            if (rules is { Supported: true } && Plugin.Instance is { } plugin)
            {
                lock (plugin.SharingLock)
                {
                    if (rulesClient?.CurrentPairing == true && ReferenceEquals(server.FriendUserAccessRules, before)
                        && plugin.Configuration.RemoteServers?.Contains(server) == true
                        && ApplyFriendRules(server, rules))
                        plugin.SaveConfiguration();
                }
            }

            // Only a complete, explicit list is evidence of a revocation.
            try
            {
                var client = _clientFactory.GetClient(server);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                var libraries = client == null ? null : await client.GetLibrariesAsync(deadline.Token).ConfigureAwait(false);
                if (libraries != null && client?.CurrentPairing == true && !deadline.IsCancellationRequested)
                {
                    check.ConfirmPeer(client);
                    // Rows without a usable ID are never evidence of revocation.
                    if (libraries.All(l => l.Id != Guid.Empty))
                        shared = libraries.Select(l => NormalizeLibraryId(l.Id.ToString())).ToHashSet(StringComparer.OrdinalIgnoreCase);
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "[Federation] Could not read which libraries {Server} shares", server.Name);
            }
        }

        var plans = new Dictionary<string, SourcePlan>(StringComparer.OrdinalIgnoreCase);
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            foreach (var (mapping, source) in work)
            {
                token.ThrowIfCancellationRequested();
                var key = StatusKey(mapping, source);
                try
                {
                    plans[key] = await PlanSourceAsync(mapping, server, source, config, token, check).ConfigureAwait(false);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    // As with a failed detail request, never infer a deletion
                    // from a failed check or prevent other sources finishing.
                    _logger.LogWarning(ex, "[Federation] Could not plan {Library} from {Server}", source.RemoteLibraryName, server.Name);
                    plans[key] = new SourcePlan { Failed = true };
                    Status.Fail(key, "The library check failed. Existing titles were kept. Retry this friend when it is available.");
                }
            }
        }
        finally { gate.Release(); }
        return new(shared, plans);
    }

    private bool ApplyFriendRules(RemoteServer server, PeerUserRulesResult result)
    {
        var changed = server.PeerAllowsDownloads != result.AllowDownloads || server.PeerSharesFavorites != result.ShareFavorites;
        server.PeerAllowsDownloads = result.AllowDownloads;
        server.PeerSharesFavorites = result.ShareFavorites;
        if (SameRules(server.FriendUserAccessRules ?? new List<RemoteUserAccessRule>(), result.Rules)) return changed;
        server.FriendUserAccessRules = result.Rules.ToList();
        _logger.LogInformation("[Federation] Updated {Count} per-user rules from {Server}", server.FriendUserAccessRules.Count, server.Name);
        return true;
    }
}
