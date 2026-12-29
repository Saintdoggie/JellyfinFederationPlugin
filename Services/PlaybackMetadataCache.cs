using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Jellyfin.Plugin.Federation.Services;

// A published response and a pending request occupy the same slot. Removing
// the slot retires both. A later request gets its own gate immediately, even
// when an older, slow owner request hasn't returned yet.
internal sealed class PlaybackMetadataCache
{
    internal readonly record struct Key(string Server, string Item, string Identity);
    private readonly Dictionary<Key, Slot> _slots = new();
    private DateTime _nextSweepUtc;

    internal sealed class Slot(Key key)
    {
        internal readonly Key CacheKey = key;
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal PlaybackInfoResponse? Response;
        internal DateTime Expires;
        internal int Users;
        internal volatile bool Retired;
    }

    internal Slot Acquire(string server, string item, string identity)
    {
        var key = MakeKey(server, item, identity);
        lock (_slots)
        {
            var now = DateTime.UtcNow;
            if (now >= _nextSweepUtc)
            {
                _nextSweepUtc = now.AddMinutes(1);
                foreach (var pair in _slots)
                    if (pair.Value.Users == 0 && pair.Value.Expires <= now)
                    {
                        _slots.Remove(pair.Key);
                        pair.Value.Gate.Dispose();
                    }
            }
            if (!_slots.TryGetValue(key, out var slot)) _slots.Add(key, slot = new Slot(key));
            slot.Users++;
            return slot;
        }
    }

    internal void Release(Slot slot)
    {
        lock (_slots)
        {
            // Failure or cancellation never allocates a permanent negative entry.
            if (--slot.Users != 0) return;
            if (!slot.Retired && slot.Expires > DateTime.UtcNow) return;
            if (!slot.Retired) _slots.Remove(slot.CacheKey);
            slot.Gate.Dispose();
        }
    }

    private static Key MakeKey(string server, string item, string identity)
        => new(server, Guid.TryParse(item, out var id) ? id.ToString("N") : item, identity);

    internal void Invalidate(string server, IEnumerable<Guid>? ids = null)
    {
        // Sync passes a HashSet. Walk the much smaller set of recently played
        // items once, rather than allocating keys for every title on a full scan.
        var selected = ids as IReadOnlySet<Guid> ?? ids?.ToHashSet();
        if (selected?.Count == 0) return;
        lock (_slots)
        {
            foreach (var pair in _slots)
            {
                if (pair.Key.Server != server || (selected != null &&
                    (!Guid.TryParse(pair.Key.Item, out var id) || !selected.Contains(id)))) continue;
                pair.Value.Retired = true;
                _slots.Remove(pair.Key);
                if (pair.Value.Users == 0) pair.Value.Gate.Dispose();
            }
        }
    }
}
