using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>Local continuity only. No peer calls, playback reports or synthetic sessions.</summary>
public sealed class WatchProgressService : BackgroundService
{
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly IUserDataManager _data;
    private readonly FederationItemCache _cache;
    private readonly ILogger<WatchProgressService> _logger;
    private readonly object _gate = new();
    private readonly WatchProgressJournal _journal;
    private long _observedSplitRevision;

    public WatchProgressService(ILibraryManager library, IUserManager users, IUserDataManager data,
        FederationItemCache cache, ILogger<WatchProgressService> logger)
        : this(library, users, data, cache, logger, null) { }

    internal WatchProgressService(ILibraryManager library, IUserManager users, IUserDataManager data,
        FederationItemCache cache, ILogger<WatchProgressService> logger, string? path)
    {
        _library = library;
        _users = users;
        _data = data;
        _cache = cache;
        _logger = logger;
        _journal = new(path);
    }

    // Coalesce events and library scans. A single worker owns recovery. Local
    // playback never waits on a remote probe, scan or user-data import.
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly HashSet<(string Name, string Value)> _changed = new();
    private bool _fullScan;
    private readonly ConcurrentDictionary<Guid, long> _generations = new();

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _data.UserDataSaved += OnSaved;
        _library.ItemAdded += OnChanged;
        _library.ItemUpdated += OnChanged;
        Schedule();
        return base.StartAsync(cancellationToken);
    }

    private void Unsubscribe()
    {
        _data.UserDataSaved -= OnSaved;
        _library.ItemAdded -= OnChanged;
        _library.ItemUpdated -= OnChanged;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        Unsubscribe();
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        TryFlush();
    }

    public override void Dispose()
    {
        Unsubscribe();
        base.Dispose();
        TryFlush();
    }

    private void TryFlush()
    {
        try { lock (_gate) _journal.Flush(); }
        catch (Exception) { _logger.LogWarning("[Federation] Could not save local watch progress"); }
    }

    private void OnChanged(object? sender, ItemChangeEventArgs e)
    {
        if (e.Item is not Video video) return;
        // Ignore unrelated scans. Only a video with usable provider IDs
        // can take part in recovery. Full startup and periodic repair remain.
        WatchProviders? ids;
        try { ids = WatchProviders.From(video.ProviderIds); }
        catch (InvalidOperationException)
        {
            // Metadata changed during enumeration. Let the worker re-read it.
            Schedule();
            return;
        }
        if (ids == null) return;
        lock (_gate)
        {
            if (_fullScan) return;
            _changed.UnionWith(ids.Keys());
            if (_changed.Count > 4096) _fullScan = true;
        }
        Signal();
    }

    internal void Schedule()
    {
        lock (_gate) _fullScan = true;
        Signal();
    }

    private void Signal()
    {
        if (_wake.CurrentCount != 0) return;
        try { _wake.Release(); }
        catch (SemaphoreFullException) { } // another signal won
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var signalled = await _wake.WaitAsync(TimeSpan.FromMinutes(15), stoppingToken).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
            HashSet<(string, string)>? changed;
            lock (_gate)
            {
                changed = signalled && !_fullScan ? new(_changed) : null;
                _fullScan = false;
                _changed.Clear();
            }
            TryFlush();
            try { Recover(stoppingToken, changed); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception) { _logger.LogWarning("[Federation] Local progress recovery deferred"); }
        }
    }

    // A start can echo the inherited position. A watched toggle only proves
    // the mark itself, not any resume point retained alongside it.
    private static bool FreshAfterSplit(UserDataSaveReason reason, WatchState state, DateTime since) => reason switch
    {
        UserDataSaveReason.TogglePlayed => state.Position == 0,
        UserDataSaveReason.PlaybackProgress or UserDataSaveReason.PlaybackFinished => state.LastPlayed > since,
        _ => false
    };

    private void OnSaved(object? sender, UserDataSaveEventArgs e)
    {
        if (e.UserId == Guid.Empty || e.Item is not Video item || item.Id == Guid.Empty || e.UserData == null
            || e.SaveReason is UserDataSaveReason.Import or UserDataSaveReason.UpdateUserRating) return;
        _generations.AddOrUpdate(e.UserId, 1, static (_, n) => n + 1);
        try
        {
            var now = DateTime.UtcNow;
            var state = WatchState.Read(e.UserData);
            if (Identify(item) is not { } identity || !state.ValidFor(identity.Runtime)) return;
            var key = FederationLibraryManager.GetFederationKey(item);
            var remote = key != null;
            lock (_gate)
            {
                DateTime? fence = null;
                if (key != null && !RememberSplit(item.Id, key, out fence)) return;
                var split = _journal.SplitUtc(item.Id);
                // Replaying the repair keeps the trusted row's original fence,
                // but a late stop must also postdate this cache's actual repair.
                if (split is { } since && (key == null || fence == null
                    || !FreshAfterSplit(e.SaveReason, state, fence > since ? fence.Value : since)
                    || _cache.GetEntryByKey(key) is not { } entry || !identity.MatchesEntry(entry, _cache))) return;
                // Do not collect unrelated local viewing history. Continue following
                // a previously matched timeline even after its friend disappears.
                if (!remote && !Related(identity, e.UserId)) return;
                var prior = _journal.Get(e.UserId, item.Id);
                if (prior != null && (prior.Observed > now || prior.State == state && e.SaveReason != UserDataSaveReason.TogglePlayed)) return;
                // A stop/progress event may arrive after the user has started a
                // different session or marked the title unplayed on another copy.
                if (e.SaveReason is UserDataSaveReason.PlaybackStart or UserDataSaveReason.PlaybackProgress or UserDataSaveReason.PlaybackFinished
                    && !state.Empty && _journal.RelatedRows(identity.Ids, e.UserId).Any(r => identity.Matches(r.Identity)
                        && (r.State.Empty ? r.Observed >= (state.LastPlayed ?? DateTime.MinValue) : r.State.LastPlayed > state.LastPlayed))) return;
                // Jellyfin does not timestamp an unwatch. Retain the empty state as
                // an explicit event, not as absence of a record. Ignore late signals.
                if (_users.GetUserById(e.UserId) is not { } viewer || viewer.Id != e.UserId) return;
                var actual = _data.GetUserData(viewer, item);
                if (actual == null ? !state.Empty : WatchState.Read(actual) != state) return;
                _journal.Put(new(e.UserId, item.Id, remote, identity, state, now, false) { SplitUtc = split });
                // Only look up the affected titles for ordinary playback, not
                // the entire history of everyone on this server each heartbeat.
                if (_changed.Count >= 128) _fullScan = true;
                if (!_fullScan) _changed.UnionWith(identity.Ids.Keys());
                Signal();
                if (state.Empty || e.SaveReason is UserDataSaveReason.TogglePlayed or UserDataSaveReason.PlaybackFinished)
                    _journal.Flush();
            }
        }
        catch (Exception) { _logger.LogWarning("[Federation] Could not record a local watch update"); }
    }

    private bool Related(WatchProgressIdentity identity, Guid user)
    {
        if (_journal.RelatedRows(identity.Ids, user).Any(r => identity.Matches(r.Identity))) return true;
        var config = Plugin.Instance?.Configuration;
        // Sync keys use the spelling in DedupProviderIds (lower-case by
        // default); episodes use a season hash, so also look up the series.
        var ids = identity.SeriesIds ?? identity.Ids;
        return config != null && config.LibraryMappings.Any(m => m.Enabled && ids.Keys().Any(k =>
            config.DedupProviderIds.Append(k.Name).Any(name => name.Equals(k.Name, StringComparison.OrdinalIgnoreCase)
                && _cache.GetEntryByKey(FederationItemCache.BuildProviderKey(m.LocalLibraryName, name, k.Value)) != null)));
    }

    private WatchProgressIdentity? Identify(BaseItem item)
    {
        var identity = WatchProgressIdentity.From(item, _library.GetItemById);
        // A pruned item has only its persisted identity left. While the cache
        // still exists, reject ambiguous source timelines on capture as well.
        if (FederationLibraryManager.GetFederationKey(item) is { } key)
        {
            lock (_gate)
            {
                if (!RememberSplit(item.Id, key, out _)) return null;
            }
            if (identity != null && _cache.GetEntryByKey(key) is { } entry && !identity.MatchesEntry(entry, _cache)) return null;
        }
        return identity;
    }

    // Read every viewer BEFORE deleting any parent: deleting a series can
    // cascade through episodes before the loop reaches the individual files.
    internal bool Checkpoint(IEnumerable<BaseItem> items, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            RememberSplits(token);
            var eligible = items.DistinctBy(i => i.Id).Where(i => i.Id != Guid.Empty)
                .Select(i => (Item: i, Identity: Identify(i))).Where(x => x.Identity != null).ToArray();
            if (eligible.Length == 0)
            {
                lock (_gate) _journal.Flush();
                return true;
            }
            var changes = new List<(WatchRecord? Before, WatchRecord After)>();
            foreach (var user in _users.GetUsers().Where(u => u.Id != Guid.Empty))
            {
                foreach (var chunk in eligible.Chunk(256))
                {
                    token.ThrowIfCancellationRequested();
                    var generation = _generations.GetValueOrDefault(user.Id);
                    var states = _data.GetUserDataBatch(chunk.Select(x => x.Item).ToArray(), user);
                    // A partial batch isn't proof of an unwatch. Fall back to a
                    // supported single read, outside the lock used by live saves.
                    var snapshot = chunk.Select(x =>
                    {
                        token.ThrowIfCancellationRequested();
                        return (x.Item, x.Identity, Data: states.GetValueOrDefault(x.Item.Id) ?? _data.GetUserData(user, x.Item));
                    }).ToArray();
                    lock (_gate)
                    {
                        foreach (var (item, identity, captured) in snapshot)
                        {
                            var prior = _journal.Get(user.Id, item.Id);
                            var data = generation == _generations.GetValueOrDefault(user.Id) ? captured : _data.GetUserData(user, item);
                            if (data == null && prior == null) continue;
                            var state = WatchState.Read(data ?? new UserItemData { Key = string.Empty });
                            if (!state.ValidFor(identity!.Runtime) || (prior != null && !identity.Matches(prior.Identity)))
                            {
                                // Never approve removing an actual file on a skipped checkpoint.
                                if (FederationLibraryManager.GetFederationKey(item) == null) return false;
                                continue;
                            }
                            // A native row can outlive both the cache and the card.
                            // A scan must never promote it to fresh viewer evidence.
                            if (_journal.SplitUtc(item.Id) != null)
                            {
                                if (FederationLibraryManager.GetFederationKey(item) is not { } key
                                    || !RememberSplit(item.Id, key, out var fence) || prior == null
                                    || prior.SplitUtc != _journal.SplitUtc(item.Id)) continue;
                                // An undated blank can be a rejected interim reset.
                                // Only a live toggle can clear a pre-replay record.
                                if (state != prior.State && (!state.Empty || prior.Observed <= fence)) continue;
                            }
                            WatchRecord next;
                            if (prior is { State.Empty: true } && !state.Empty && (state.LastPlayed ?? DateTime.MinValue) <= prior.Observed)
                            {
                                next = prior with { Detached = true };
                            }
                            else if (state.Empty || prior?.State == state)
                            {
                                if (prior == null) continue;
                                // Blank on a live item can be a missed unwatch; blank
                                // after a rebuild is expected until recovery runs.
                                next = prior with { Detached = true, State = prior.Detached ? prior.State : state };
                            }
                            else
                            {
                                next = new(user.Id, item.Id, FederationLibraryManager.GetFederationKey(item) != null,
                                    identity, state, state.LastPlayed ?? DateTime.MinValue, true);
                            }
                            if (next != prior || !next.CheckpointInThisRun) changes.Add((prior, next));
                            if (changes.Count > WatchProgressJournal.MaxRecords) throw new InvalidDataException();
                        }
                    }
                }
            }

            token.ThrowIfCancellationRequested();
            lock (_gate) _journal.Commit(changes);
            token.ThrowIfCancellationRequested();
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            _logger.LogWarning("[Federation] Could not checkpoint local watch progress; removal stopped");
            return false;
        }
    }

    private bool RememberSplit(Guid item, string key, out DateTime? fence)
        => _journal.RememberSplit(item, _cache, key, out fence);

    // The old card may no longer be in the library. Before a mapping clear
    // or replay, quarantine its rows by the stable id used to materialize it.
    private void RememberSplits(CancellationToken token)
    {
        var revision = _cache.SplitRevision;
        foreach (var (key, split) in _cache.ProgressSplits)
        {
            token.ThrowIfCancellationRequested();
            var id = _library.GetNewItemId("federation://" + key, split.Kind == "Movie" ? typeof(Movie) : typeof(Episode));
            if (id == Guid.Empty) continue;
            lock (_gate) RememberSplit(id, key, out _);
        }
        Volatile.Write(ref _observedSplitRevision, revision);
    }

    internal void Recover(CancellationToken token, IReadOnlySet<(string, string)>? changed = null)
    {
        RememberSplits(token);
        var generations = _generations.ToArray().ToDictionary();
        // A full repair takes one immutable snapshot. Heartbeats and item
        // changes query only the relevant keys, then look up every provider
        // on each returned title so a newer reset on another ID still wins.
        ILookup<(string, string), WatchRecord>? index = null;
        IEnumerable<(string Name, string Value)> keys;
        if (changed == null)
        {
            WatchRecord[] rows;
            lock (_gate) rows = _journal.Rows.ToArray();
            index = rows.SelectMany(r => r.Identity.Ids.Keys().Select(k => (Key: k, Row: r))).ToLookup(x => x.Key, x => x.Row);
            keys = index.Select(group => group.Key);
        }
        else
        {
            lock (_gate) keys = changed.Where(_journal.HasTrustedRow).ToArray();
        }
        var seen = new HashSet<Guid>();
        foreach (var group in keys.Chunk(128))
        {
            token.ThrowIfCancellationRequested();
            var candidates = _library.GetItemList(new InternalItemsQuery
            {
                Recursive = true, IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
                HasAnyProviderIds = group.GroupBy(p => p.Name).ToDictionary(g => g.Key, g => g.Select(p => p.Value).ToArray())
            });
            foreach (var item in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (!seen.Add(item.Id) || Identify(item) is not { } identity) continue;
                var friendCopy = FederationLibraryManager.GetFederationKey(item) != null
                    || FederationLibraryManager.GetFederationDownloadedFrom(item) != null;
                IEnumerable<WatchRecord> related;
                if (index == null)
                {
                    lock (_gate) related = _journal.RelatedRows(identity.Ids).ToArray();
                }
                else related = identity.Ids.Keys().SelectMany(k => index[k]).Distinct();
                var matches = related.Where(r => identity.Matches(r.Identity));
                foreach (var viewer in matches.GroupBy(r => r.User))
                {
                    // Require a federation link, but compare ALL that viewer's
                    // copies before choosing: a newer local reset must win even
                    // if the local id changed while the friend was offline.
                    if (!friendCopy && !viewer.Any(r => r.Federated || r.Item == item.Id)) continue;
                    var latest = viewer.MaxBy(r => r.Observed)!;
                    if (latest.Item == item.Id && !latest.Detached) continue;
                    // Incomparable histories are not resolved by max(position) or played wins.
                    if (viewer.Any(r => !latest.Identity.Matches(r.Identity) || r.Observed == latest.Observed && r.State != latest.State)) continue;
                    try { Restore(item, identity, latest, generations.GetValueOrDefault(viewer.Key), token); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception) { _logger.LogWarning("[Federation] One local watch update deferred"); }
                }
            }
        }

        lock (_gate) _journal.Flush();
    }

    private void Restore(BaseItem item, WatchProgressIdentity identity, WatchRecord source, long generation, CancellationToken token)
    {
        var viewer = _users.GetUserById(source.User);
        if (viewer == null || viewer.Id != source.User || viewer.HasPermission(PermissionKind.IsDisabled)
            || !viewer.HasPermission(PermissionKind.EnableMediaPlayback) || !source.State.ValidFor(identity.Runtime)
            || _library.GetItemById<BaseItem>(item.Id, viewer) is not { } target || target.Id != item.Id) return;
        var key = FederationLibraryManager.GetFederationKey(target);
        if (key != FederationLibraryManager.GetFederationKey(item) || Identify(target) is not { } targetIdentity
            || !identity.Matches(targetIdentity) || !source.Identity.Matches(targetIdentity)
            || key != null && !Allowed(key, source.User, source.Identity)) return;
        var state = WatchState.Read(_data.GetUserData(viewer, target) ?? new UserItemData { Key = string.Empty });
        if (state == source.State)
        {
            // Jellyfin can preserve a matching native row by itself. Retire
            // the recovery marker so a subsequent clear is not a missing row.
            lock (_gate)
            {
                var matching = _journal.Get(source.User, item.Id);
                if (matching is { Detached: true, CheckpointInThisRun: false } && matching.State == state
                    && matching.Identity.Matches(identity) && generation == _generations.GetValueOrDefault(source.User))
                    _journal.Put(matching with { Detached = false });
            }
            return;
        }
        // Delivery time orders local events, not two different playback
        // sessions. A delayed stop must not replace a more recent session.
        if (!state.Empty && (state.LastPlayed >= source.Observed || state.LastPlayed > source.State.LastPlayed)) return;

        // Re-resolve both permissions and data after potentially slow lookups.
        // IUserDataManager has no conditional write; narrow the race to SaveUserData.
        viewer = _users.GetUserById(source.User);
        if (viewer == null || viewer.Id != source.User || viewer.HasPermission(PermissionKind.IsDisabled)
            || !viewer.HasPermission(PermissionKind.EnableMediaPlayback)
            || _library.GetItemById<BaseItem>(item.Id, viewer) is not { } fresh || fresh.Id != item.Id
            || FederationLibraryManager.GetFederationKey(fresh) != key || Identify(fresh) != targetIdentity) return;
        var current = _data.GetUserData(viewer, fresh) ?? new UserItemData { Key = fresh.GetUserDataKeys().First() };
        if (WatchState.Read(current) != state || key != null && !Allowed(key, source.User, source.Identity)) return;
        // A refresh during the library lookup can invalidate the source even
        // when the target is local. Recheck before the final journal comparison.
        if (Volatile.Read(ref _observedSplitRevision) != _cache.SplitRevision) RememberSplits(token);
        lock (_gate)
        {
            var prior = _journal.Get(source.User, target.Id);
            var split = _journal.SplitUtc(target.Id);
            if (split >= source.Observed) return;
            // Do not replace an undated mark unless we observed that exact
            // mark earlier, e.g. an imported watched flag followed by unwatch.
            if (!state.Empty && state.LastPlayed == null && (prior?.State != state || prior.Observed >= source.Observed)) return;
            if (prior != null && (!prior.Identity.Matches(identity) || prior.Observed > source.Observed
                || state.Empty && !prior.Detached && !prior.State.Empty)) return;
            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _observedSplitRevision) != _cache.SplitRevision
                || generation != _generations.GetValueOrDefault(source.User) || _journal.Get(source.User, source.Item) != source) return;
            _data.SaveUserData(viewer, fresh, source.State.ApplyTo(current), UserDataSaveReason.Import, token);
            var saved = _data.GetUserData(viewer, fresh);
            if (saved == null ? !source.State.Empty : WatchState.Read(saved) != source.State) return;
            // An import is not fresh evidence. Keep the originating timeline,
            // or a chain of copies can shed a conflicting id or drift in runtime.
            if (generation == _generations.GetValueOrDefault(source.User))
                _journal.Put(new(source.User, item.Id, key != null, source.Identity, source.State, source.Observed, false)
                    { SplitUtc = split });
        }
    }

    private bool Allowed(string key, Guid viewer, WatchProgressIdentity identity)
    {
        var config = Plugin.Instance?.Configuration;
        var entry = _cache.GetEntryByKey(key);
        if (config == null || entry == null || !identity.MatchesEntry(entry, _cache)) return false;
        var ancestor = entry;
        for (var depth = 0; ; depth++)
        {
            if (ancestor == null || depth > 16 || config.HiddenFederatedItemIds.Contains(ancestor.Key, StringComparer.OrdinalIgnoreCase)) return false;
            if (ancestor.ParentKey == null) break;
            ancestor = _cache.GetEntryByKey(ancestor.ParentKey);
        }
        return entry.GetSourcesSnapshot().Any(s => s.RemoteItemId != Guid.Empty
            && config.LibraryMappings.Any(m => m.Enabled && string.Equals(m.LocalLibraryName, entry.MappingName, StringComparison.OrdinalIgnoreCase)
                && m.RemoteLibrarySources.Any(l => l.ServerId == s.ServerId))
            && config.RemoteServers.FirstOrDefault(server => server.Id == s.ServerId) is { Enabled: true } server
            && !LinkCatalog.IsHiddenLinkedSource(server)
            && FederationItemPersistenceService.AvailabilityOverride?.IsOffline(s.ServerId) != true
            && RemoteAccessControlService.Evaluate(server, viewer, entry.MappingName, s.RemoteItemId, _cache, out _));
    }
}
