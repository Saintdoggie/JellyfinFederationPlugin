using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.Federation.Services;

internal sealed record WatchState(bool Played, long Position, int Count, DateTime? LastPlayed)
{
    internal bool Empty => !Played && Position == 0 && Count == 0 && LastPlayed == null;
    internal bool ValidFor(long runtime) => Position >= 0 && Position < runtime && Count >= 0;
    internal static WatchState Read(UserItemData data)
        => new(data.Played, data.PlaybackPositionTicks, data.PlayCount, data.LastPlayedDate);

    // Never modify the manager's possibly cached object. Keys, ratings, likes,
    // favourites and track indices belong to the destination, not the source.
    internal UserItemData ApplyTo(UserItemData destination) => new()
    {
        Key = destination.Key, IsFavorite = destination.IsFavorite, Rating = destination.Rating,
        AudioStreamIndex = destination.AudioStreamIndex,
        SubtitleStreamIndex = destination.SubtitleStreamIndex,
        Played = Played, PlaybackPositionTicks = Position, PlayCount = Count, LastPlayedDate = LastPlayed
    };
}

internal sealed record WatchRecord(Guid User, Guid Item, bool Federated, WatchProgressIdentity Identity,
    WatchState State, DateTime Observed, bool Detached)
{
    // Only a verified save on the repaired timeline can attest to this split.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? SplitUtc { get; init; }

    // A concurrently running scan can still see the original between a
    // checkpoint and deletion. That is not proof the row was recreated.
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool CheckpointInThisRun { get; init; }
}

// Accessed under the service gate. Never evict a reset to make room for an
// older resume point. A corrupt or full store blocks destructive checkpoints.
internal sealed class WatchProgressJournal(string? filePath)
{
    // Hosted services may be constructed before Jellyfin loads the plugin.
    // Never fall back to the process working directory; retry after startup.
    private string JournalPath => filePath ??= Plugin.Instance?.DataFolderPath is { Length: > 0 } folder
        ? Path.Combine(folder, "watch-progress.json") : throw new IOException();
    internal const int MaxRecords = 50000;
    private const int MaxBytes = 32 * 1024 * 1024;
    private Dictionary<(Guid User, Guid Item), WatchRecord>? _records;
    private bool _dirty;
    private Dictionary<Guid, DateTime> _splits = new();
    private Dictionary<Guid, Guid> _refreshIds = new();
    private Dictionary<Guid, long> _refreshCounts = new();
    private Dictionary<Guid, ReplayProof> _proofs = new();
    private sealed record ReplayProof(Guid? Prunes, long Count, Guid Survivors);
    // Recomputed from the two snapshots; never erase the durable row just
    // because a partial replay might contain a new incompatible departure.
    private readonly HashSet<Guid> _pendingReplay = new();
    private sealed record Snapshot(int Version, WatchRecord[] Rows, Dictionary<Guid, DateTime>? Splits = null,
        Dictionary<Guid, Guid>? RefreshIds = null, Dictionary<Guid, long>? RefreshCounts = null,
        Dictionary<Guid, ReplayProof>? Proofs = null);

    private Dictionary<(Guid User, Guid Item), WatchRecord> Records => _records ??= Load();
    // Keep pre-split rows on disk but never offer them as evidence, even if
    // the original item was removed and the cache rebuilt under the same id.
    internal IEnumerable<WatchRecord> Rows => Records.Values.Where(Trusted);
    internal WatchRecord? Get(Guid user, Guid item)
        => Records.TryGetValue((user, item), out var row) && Trusted(row) ? row : null;
    private bool Trusted(WatchRecord row) => row.SplitUtc == SplitUtc(row.Item) && !_pendingReplay.Contains(row.Item);

    // Keys point to records, not saved positions. Rechecking trust on
    // each read keeps split and replay fences effective without a rebuild.
    private Dictionary<(string, string), List<(Guid User, Guid Item)>>? _byProvider;

    private Dictionary<(string, string), List<(Guid User, Guid Item)>> ProviderIndex
    {
        get
        {
            if (_byProvider != null) return _byProvider;
            var index = new Dictionary<(string, string), List<(Guid, Guid)>>();
            foreach (var row in Records.Values) Index(index, row);
            return _byProvider = index;
        }
    }

    private static void Index(Dictionary<(string, string), List<(Guid, Guid)>> index, WatchRecord row)
    {
        foreach (var key in row.Identity.Ids.Keys())
        {
            if (!index.TryGetValue(key, out var rows)) index[key] = rows = new(1);
            rows.Add((row.User, row.Item));
        }
    }

    internal bool HasTrustedRow((string, string) key)
    {
        if (ProviderIndex.TryGetValue(key, out var entries))
            foreach (var entry in entries)
                if (Trusted(Records[entry])) return true;
        return false;
    }

    internal IEnumerable<WatchRecord> RelatedRows(WatchProviders ids, Guid? viewer = null)
    {
        var index = ProviderIndex;
        // With a single ID each row occurs once. Only multi-ID titles
        // can need a set to collapse the same row found via another ID.
        HashSet<(Guid, Guid)>? seen = (ids.Tmdb != null && (ids.Tvdb != null || ids.Imdb != null))
            || (ids.Tvdb != null && ids.Imdb != null) ? new() : null;
        foreach (var key in ids.Keys())
        {
            if (!index.TryGetValue(key, out var entries)) continue;
            foreach (var entry in entries)
            {
                if ((viewer.HasValue && viewer != entry.User) || seen?.Add(entry) == false) continue;
                var row = Records[entry];
                if (Trusted(row)) yield return row;
            }
        }
    }

    internal DateTime? SplitUtc(Guid item)
    {
        _ = Records; // load the split index together with the rows
        return _splits.TryGetValue(item, out var since) ? since : null;
    }

    // Compare the full set of removals AND the remaining copies. The two
    // kinds of removal can interleave, including ordinary prunes before the
    // split. Neither a singleton nor a count alone establishes provenance.
    private static ReplayProof? Proof(FederatedCacheEntry snapshot)
    {
        if (snapshot.Sources.Count == 0) return null;
        var survivors = new FederationItemCache.ProgressSplit(snapshot.ItemType, default);
        foreach (var source in snapshot.Sources)
        {
            if (source.RemoteItemId == Guid.Empty || string.IsNullOrWhiteSpace(source.ServerId)) return null;
            survivors = survivors.Depart(source.ServerId, source.RemoteItemId);
        }
        return new(snapshot.ProgressPrunes?.RefreshId, snapshot.ProgressPrunes?.Count ?? 0, survivors.RefreshId!.Value);
    }

    // A false result means this cache entry is behind the journal. Do not
    // attest a native row, checkpoint a blank or import onto that card yet.
    internal bool RememberSplit(Guid item, FederationItemCache cache, string key, out DateTime? fence)
    {
        var split = cache.ProgressSplits.GetValueOrDefault(key);
        var prior = SplitUtc(item);
        fence = split?.Since;
        if (prior != null)
        {
            // The cache can be replaying a different prefix of the same repair.
            // Its wall clock is newer even though its evidence is incomplete.
            var count = _refreshIds.TryGetValue(item, out var id) ? _refreshCounts.GetValueOrDefault(item, 1L) : 0;
            if ((split?.Count ?? 0) < count && _proofs.TryGetValue(item, out var expected)
                && cache.GetEntryByKey(key)?.Snapshot() is { ProgressPrunes: { } prunes } snapshot
                && prunes.Since > prior && Proof(snapshot)?.Survivors == expected.Survivors)
            {
                var all = split?.Combine(prunes) ?? prunes;
                var confirmed = new FederationItemCache.ProgressSplit(snapshot.ItemType, all.Since, id, count);
                var ordinary = expected.Prunes.HasValue
                    ? new FederationItemCache.ProgressSplit(snapshot.ItemType, prior.Value, expected.Prunes, expected.Count) : null;
                var original = ordinary == null ? confirmed : confirmed.Combine(ordinary);
                if (all.Count == original.Count && all.RefreshId == original.RefreshId
                    && cache.ConfirmPruneReplay(snapshot, split, confirmed, ordinary))
                {
                    fence = confirmed.Since;
                    _pendingReplay.Remove(item);
                    return true;
                }
            }
            if (split == null) return false;
            var same = split.Count == count && (count == 0 || split.RefreshId == id);
            if (!same && (split.Count < count || split.Since <= prior))
            {
                _pendingReplay.Add(item);
                return false;
            }
            _pendingReplay.Remove(item);
            if (same) return true;
        }
        else if (split == null) return true;
        else if (_splits.Count >= MaxRecords) throw new InvalidDataException();
        if (split.RefreshId != null && cache.GetEntryByKey(key) is { } entry && Proof(entry.Snapshot()) is { } proof) _proofs[item] = proof;
        else _proofs.Remove(item);
        if (split.RefreshId is { } token) _refreshIds[item] = token;
        if (split.Count > 1) _refreshCounts[item] = split.Count;
        _splits[item] = split.Since;
        _dirty = true;
        return true;
    }

    internal void Put(WatchRecord record)
    {
        var previous = Records.GetValueOrDefault((record.User, record.Item));
        if (previous == record) return;
        if (previous == null && Records.Count >= MaxRecords) throw new InvalidDataException();
        if (_byProvider != null && previous?.Identity.Ids != record.Identity.Ids)
        {
            if (previous != null)
            {
                foreach (var key in previous.Identity.Ids.Keys())
                {
                    var rows = _byProvider[key];
                    rows.Remove((record.User, record.Item));
                    if (rows.Count == 0) _byProvider.Remove(key);
                }
            }
            Index(_byProvider, record);
        }
        Records[(record.User, record.Item)] = record;
        _dirty = true;
    }

    // Only publish an entire checkpoint after all readers succeeded and the
    // atomic replacement reached disk. Preserve concurrent real activity.
    internal void Commit(List<(WatchRecord? Before, WatchRecord After)> changes)
    {
        if (changes.Count == 0) { Flush(); return; }
        var original = Records;
        var wasDirty = _dirty;
        _records = new(original);
        try
        {
            foreach (var (before, after) in changes)
            {
                var current = Get(after.User, after.Item);
                var next = current == before || current == null ? after : current with { Detached = true };
                Put(next with { CheckpointInThisRun = true });
            }
            Flush();
        }
        catch
        {
            _records = original;
            _byProvider = null;
            _dirty = wasDirty;
            throw;
        }
    }

    private Dictionary<(Guid, Guid), WatchRecord> Load()
    {
        try
        {
            using var stream = File.OpenRead(JournalPath);
            if (stream.Length > MaxBytes || JsonSerializer.Deserialize<Snapshot>(stream) is not { Version: 1 } data
                || data.RefreshIds?.Keys.Any(id => data.Splits?.ContainsKey(id) != true) == true
                || data.RefreshCounts?.Any(p => p.Value < 1 || data.RefreshIds?.ContainsKey(p.Key) != true) == true
                || data.Proofs?.Any(p => p.Value is not { Count: >= 0 } || p.Value.Prunes.HasValue != (p.Value.Count > 0)
                    || data.RefreshIds?.ContainsKey(p.Key) != true) == true
                || data.Splits?.Count > MaxRecords || data.Splits?.ContainsKey(Guid.Empty) == true
                || data.Rows.Length > MaxRecords || data.Rows.Any(r => r.User == Guid.Empty || r.Item == Guid.Empty
                    || r.Identity.Ids == null || r.Identity.Cut == null || !r.State.ValidFor(r.Identity.Runtime)))
                throw new InvalidDataException();
            _splits = data.Splits ?? new();
            _refreshIds = data.RefreshIds ?? new();
            _refreshCounts = data.RefreshCounts ?? new();
            _proofs = data.Proofs ?? new();
            return data.Rows.ToDictionary(r => (r.User, r.Item));
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    internal void Flush()
    {
        if (!_dirty) return;
        var path = JournalPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var output = new FileStream(temp, options))
            {
                JsonSerializer.Serialize(output, new Snapshot(1, Records.Values.ToArray(), _splits, _refreshIds, _refreshCounts, _proofs));
                if (output.Length > MaxBytes) throw new InvalidDataException();
                output.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
            _dirty = false;
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
