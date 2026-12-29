using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;

namespace Jellyfin.Plugin.Federation.Services;

internal readonly record struct LocalMovieChange(string Key, Guid LocalId);

public partial class FederationItemPersistenceService
{
    private readonly ISessionManager? _sessions;

    // An import event can arrive before the local file has a runtime.
    // Check both live rows again after the scan has settled. Only the
    // matching virtual card may be retired, never either media file.
    private Movie? Duplicate(LocalMovieChange change)
    {
        var config = Plugin.Instance?.Configuration;
        if (config?.EnableDedup != true || config.DedupProviderIds == null
            || _federationManager.Cache.DestructiveReconcileBlocked
            || _federationManager.Cache.GetEntryByKey(change.Key) is not { ItemType: "Movie" } entry
            || !config.LibraryMappings.Any(m => m.Enabled && m.MediaType == "Movie"
                && m.LocalLibraryName.Equals(entry.MappingName, StringComparison.OrdinalIgnoreCase))
            || _libraryManager.GetItemById(change.LocalId) is not Movie local
            || local.Id != change.LocalId || local.IsVirtualItem || local.RunTimeTicks is not > 0
            || string.IsNullOrWhiteSpace(local.Path) || FederationLibraryManager.IsIneligibleForOutgoingShare(local)
            || FederationDownloadService.IsDownloadedFilePath(local.Path)
            || _libraryManager.GetItemById(_federationManager.ComputeItemId(entry)) is not Movie imported
            || imported.Id == local.Id || FederationLibraryManager.GetFederationKey(imported) != change.Key)
            return null;

        var index = new IdentifiedMovieMatches();
        foreach (var provider in config.DedupProviderIds)
            if (FederationLibraryManager.TryGetProviderId(local.ProviderIds, provider, out var value))
                index.Add($"{provider}:{value}", local);
        return index.Matches(entry, config.DedupProviderIds) ? imported : null;
    }

    internal async Task<IReadOnlyList<LocalMovieChange>> MergeLocalMoviesAsync(
        IReadOnlyCollection<LocalMovieChange> changes, CancellationToken token)
    {
        if (_sessions == null || _progress == null) return [];
        var deferred = new List<LocalMovieChange>();
        await _reconcileGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            bool Playing(Guid id) => _sessions.Sessions.Any(s => s.NowPlayingItem?.Id == id);
            ResetLocalMatchCache();
            foreach (var batch in changes.Chunk(128))
            {
                token.ThrowIfCancellationRequested();
                var pending = new Dictionary<Guid, (LocalMovieChange Change, Movie Imported)>();
                foreach (var change in batch)
                {
                    if (Duplicate(change) is not { } movie) continue;
                    if (Playing(movie.Id)) deferred.Add(change);
                    else pending.TryAdd(movie.Id, (change, movie));
                }
                if (pending.Count == 0 || !_progress.Checkpoint(pending.Values.Select(p => p.Imported), token)) continue;
                foreach (var (id, pair) in pending)
                {
                    token.ThrowIfCancellationRequested();
                    if (Duplicate(pair.Change) is not { } current || current.Id != id) continue;
                    if (Playing(id)) { deferred.Add(pair.Change); continue; }
                    _libraryManager.DeleteItem(current, new DeleteOptions { DeleteFileLocation = false });
                }
                _progress.Schedule();
                FederationLocalOnlyItemsFilter.ResetMemo();
            }
            return deferred;
        }
        finally { _reconcileGate.Release(); }
    }
}
