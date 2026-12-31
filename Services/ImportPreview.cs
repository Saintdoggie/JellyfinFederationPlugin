using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Federation.Services;

internal sealed class ImportPreviewBucket
{
    public int Count { get; private set; }
    public List<string> Samples { get; } = new();

    internal void Add(string? name)
    {
        Count++;
        if (Samples.Count < 5 && BackupCatalog.Label(name, "") is { Length: > 0 } label) Samples.Add(label);
    }
}

internal sealed class ImportPreview
{
    public bool Complete { get; set; }
    public string Message { get; set; } = "";
    public ImportPreviewBucket Added { get; } = new();
    public ImportPreviewBucket Updated { get; } = new();
    public ImportPreviewBucket Existing { get; } = new();
    public ImportPreviewBucket Merged { get; } = new();
    public ImportPreviewBucket Conflicts { get; } = new();
    public ImportPreviewBucket Unmatched { get; } = new();
    public ImportPreviewBucket Filtered { get; } = new();
    public ImportPreviewBucket Removals { get; } = new();
}

public partial class FederationItemCache
{
    internal long PreviewRevision => Interlocked.Read(ref _catalogRevision);

    // Snapshot() alone shares mutable source and metadata objects with the live cache.
    // Project only the inputs used by the planner, rating resolver and edition matcher.
    internal FederationItemCache? PreviewCopy(string mapping, CancellationToken token)
    {
        var copy = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var remaining = 100000;
        foreach (var pair in _entries)
        {
            token.ThrowIfCancellationRequested();
            if (!pair.Value.MappingName.Equals(mapping, StringComparison.OrdinalIgnoreCase)) continue;
            var row = pair.Value.Snapshot();
            remaining -= Math.Max(1, row.Sources.Count);
            if (remaining < 0) return null;
            var meta = row.Metadata;
            row.Metadata = new FederatedItemMetadata
            {
                Name = meta.Name, OfficialRating = meta.OfficialRating,
                ProviderIds = meta.ProviderIds is { } providers ? new(providers, providers.Comparer) : null,
                IndexNumber = meta.IndexNumber, ParentIndexNumber = meta.ParentIndexNumber,
                IndexNumberEnd = meta.IndexNumberEnd, RunTimeTicks = meta.RunTimeTicks
            };
            row.Sources = row.Sources.Select(s => new FederatedSource
            {
                ServerId = s.ServerId, RemoteItemId = s.RemoteItemId, Priority = s.Priority,
                ProviderIds = s.ProviderIds is { } ids ? new(ids, ids.Comparer) : null,
                TimelineName = s.TimelineName, RunTimeTicks = s.RunTimeTicks,
                OfficialRating = s.OfficialRating, LinkedRevision = s.LinkedRevision
            }).ToList();
            copy._entries[row.Key] = row;
            foreach (var source in row.Sources)
            {
                var id = (source.ServerId, source.RemoteItemId);
                if (_remoteIndex.TryGetValue(id, out var key) && key == row.Key) copy._remoteIndex[id] = key;
            }
        }
        foreach (var pair in _aliases)
            if (copy._entries.ContainsKey(pair.Value)) copy._aliases[pair.Key] = pair.Value;
        // The published index snapshots are immutable. The planner can discard
        // an unsupported index in its own dictionary without affecting the original.
        foreach (var pair in _syncIndexes)
            if (pair.Key.StartsWith(mapping + "|", StringComparison.OrdinalIgnoreCase)) copy._syncIndexes[pair.Key] = pair.Value;
        return copy;
    }
}

public partial class FederationSyncService
{
    private sealed class PreviewIndexLimitException : Exception { }
    private const int PreviewIndexLimit = 100_000;
    private int _previewBusy;

    internal async Task<ImportPreview> PreviewImportAsync(LibraryMapping mapping, PluginConfiguration config, CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _previewBusy, 1) != 0)
            return new() { Message = "Another preview is running. Try again when it finishes." };

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            if (Status.Running || _cache.DestructiveReconcileBlocked)
                return new() { Message = "Wait for the current sync or catalog recovery to finish." };
            if (!mapping.Enabled || mapping.RemoteLibrarySources is not { Count: > 0 and <= 16 })
                return new() { Message = "Choose an enabled library with one to sixteen saved sources." };

            var revision = _cache.PreviewRevision;
            string SettingsStamp() => string.Join("|", mapping.RemoteLibrarySources.Select(s =>
                StatusKey(mapping, s) + ":" + SyncContext(mapping, config.RemoteServers.First(r => r.Id == s.ServerId), config, mapping.MediaType)));
            var settings = SettingsStamp();
            var copy = _cache.PreviewCopy(mapping.LocalLibraryName, timeout.Token);
            if (copy == null) return new() { Message = "This mapping exceeds the preview limit of 100,000 cached copies." };
            var sandbox = new FederationSyncService(NullLogger<FederationSyncService>.Instance, _federationManager,
                _clientFactory, copy, _persistence, _bandwidthMonitor, _serviceProvider, _externalCatalogs)
            {
                MaxCatalogPages = 52, IdsBatchSize = 100, RetryDelays = [], IndexClock = IndexClock
            };
            var result = await sandbox.AssessImportAsync(mapping, config, timeout.Token).ConfigureAwait(false);
            timeout.Token.ThrowIfCancellationRequested();
            if (!mapping.Enabled || settings != SettingsStamp() || Status.Running || _cache.PreviewRevision != revision
                || (Plugin.Instance?.Configuration is { } current && !ReferenceEquals(current, config)))
                return new() { Message = "Settings or the catalog changed. Run the preview again." };
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return new() { Message = "The 30-second preview timed out. Try again later." }; }
        catch (PreviewIndexLimitException) { return new() { Message = "The preview covers up to 100,000 index records." }; }
        catch (Exception) { return new() { Message = "Could not verify the complete library. Check the connection and retry." }; }
        finally { Volatile.Write(ref _previewBusy, 0); }
    }

    private async Task<ImportPreview> AssessImportAsync(LibraryMapping mapping, PluginConfiguration config, CancellationToken token)
    {
        // Use the same source plans as sync. Never call ApplyIndexPlanAsync,
        // which also invalidates playback metadata and writes checkpoints.
        var plans = new List<(RemoteServer Server, RemoteServerBinding Binding, RemoteLibrarySource Source, SourcePlan Plan)>();
        var total = 0;
        foreach (var group in mapping.RemoteLibrarySources.GroupBy(s => s.ServerId))
        {
            var server = config.RemoteServers.Find(s => s.Id == group.Key);
            if (server is not { Kind: ServerKind.Jellyfin, Enabled: true } || LinkCatalog.IsHiddenLinkedSource(server))
                return new() { Message = "Preview requires enabled Federation friends sharing to this server." };
            var binding = new RemoteServerBinding(server);
            foreach (var source in group)
            {
                if (!binding.Current(server)) return new() { Message = "The connection changed. Check the friend and retry." };
                var plan = await PlanSourceAsync(mapping, server, source, config, token, previewLimit: PreviewIndexLimit - total).ConfigureAwait(false);
                if (plan.Failed || plan.PluginMissing || plan.Legacy || plan.External || plan.Client == null)
                    return new() { Message = "A friend did not return a complete Federation index. Check connectivity and plugin versions." };
                total += plan.ByType.Sum(p => p.Count);
                plans.Add((server, binding, source, plan));
            }
        }

        var result = new ImportPreview();
        var checkedIds = new Dictionary<string, HashSet<Guid>>();
        var remaining = 2000;
        foreach (var (server, binding, source, plan) in plans)
        {
            if (!checkedIds.TryGetValue(server.Id, out var union)) checkedIds[server.Id] = union = new();
            var seen = new HashSet<Guid>();
            foreach (var part in plan.ByType)
            {
                foreach (var (id, known) in (part.Unchanged ?? part.Next).Items)
                {
                    token.ThrowIfCancellationRequested();
                    if (known.Skip) { result.Filtered.Add(null); continue; }
                    seen.Add(id);
                    if (known.Season is Guid season) seen.Add(season);
                    var key = _cache.TryGetLocalKeyForRemoteItem(server.Id, id);
                    result.Existing.Add(key == null ? null : _cache.GetEntryByKey(key)?.Metadata.Name);
                }

                var truncated = part.ToFetch.Count > remaining;
                if (truncated) part.ToFetch.RemoveRange(remaining, part.ToFetch.Count - remaining);
                remaining -= part.ToFetch.Count;
                await foreach (var items in DownloadBatchesAsync(part, server, source, plan.Client!, mapping.LocalLibraryName, token).ConfigureAwait(false))
                {
                    if (items == null || !binding.Current(server))
                        return new() { Message = "A batch was incomplete or access changed. Retry the preview." };
                    foreach (var item in items)
                    {
                        token.ThrowIfCancellationRequested();
                        if (item.Type.ToString() != part.MediaType)
                            return new() { Message = "The friend returned inconsistent title types. Retry the preview." };
                        if (!PeerCatalogPage.IsOwned(item)) { result.Filtered.Add(null); continue; }
                        if (!IncomingContentFilterService.IsAllowedByIncomingFilter(config.IncomingFilter, item,
                            FederationRating.Resolve(_cache, server.Id, item.Id, item.OfficialRating)))
                        {
                            result.Filtered.Add(item.Name);
                            continue;
                        }
                        var previous = _cache.TryGetLocalKeyForRemoteItem(server.Id, item.Id);
                        var entry = UpsertRemoteItem(mapping, item, server, config, seen);
                        if (entry == null) { result.Unmatched.Add(item.Name); continue; }
                        seen.Add(item.Id);
                        var split = item.Type is BaseItemKind.Movie or BaseItemKind.Episode
                            && (entry.Key.Contains(":duration:", StringComparison.Ordinal)
                                || entry.Key.Contains(":split:", StringComparison.Ordinal)
                                || (previous != null && previous != entry.Key && entry.SourceCount == 1)
                                || (entry.Key.Contains(":edition:", StringComparison.Ordinal)
                                    && _cache.GetEntryByKey(entry.Key.Split(":edition:", 2)[0]) != null));
                        var bucket = previous == entry.Key ? result.Updated : entry.SourceCount > 1 ? result.Merged
                            : split ? result.Conflicts : result.Added;
                        bucket.Add(item.Name);
                    }
                }
                if (truncated)
                {
                    if (plans.Any(p => !p.Binding.Current(p.Server))) return new() { Message = "A connection changed. Retry the preview." };
                    result.Message = "Partial counts after checking 2,000 changed records. Removals are unknown.";
                    return result;
                }
            }
            union.UnionWith(seen);
        }

        if (plans.Any(p => !p.Binding.Current(p.Server))) return new() { Message = "A connection changed. Retry the preview." };
        // A friend's whole mapping must be covered before any removal can be inferred.
        foreach (var entry in _cache.GetAllEntries())
        {
            token.ThrowIfCancellationRequested();
            if (entry.ItemType == "Season") continue;
            foreach (var copy in entry.GetSourcesSnapshot())
                if (checkedIds.TryGetValue(copy.ServerId, out var seen) && !seen.Contains(copy.RemoteItemId))
                    result.Removals.Add(entry.Metadata.Name);
        }
        result.Complete = true;
        result.Message = "Source records only. Sync checks again and may hold missing copies for review.";
        return result;
    }
}
