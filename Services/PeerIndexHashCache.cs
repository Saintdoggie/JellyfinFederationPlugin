using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>
/// Bounded cache for the unrestricted owner's compact item hashes. The caller
/// still checks all sharing rules. Never evict the entire working set on overflow:
/// a sequential scan one item larger than capacity would miss on every pass.
/// </summary>
internal sealed class PeerIndexHashCache
{
    private readonly record struct Entry(string Etag, string Hash, DateTime Computed, bool WithChapters);
    private readonly ConcurrentDictionary<Guid, Entry> _values = new();
    // One node per admitted ID. Replacements keep the old, earlier deadline
    // until that node reaches the head, so repeated edits cannot grow the queue.
    private readonly PriorityQueue<Guid, DateTime> _deadlines = new();
    private readonly int _capacity;
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(6);

    internal PeerIndexHashCache(int capacity = 500_000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
    }

    internal bool TryGet(Guid id, string etag, DateTime now, [NotNullWhen(true)] out string? hash, bool withChapters = false)
    {
        if (_values.TryGetValue(id, out var entry) && entry.Etag == etag && entry.WithChapters == withChapters
            && now >= entry.Computed && now - entry.Computed < Lifetime)
        {
            hash = entry.Hash;
            return true;
        }
        hash = null;
        return false;
    }

    internal void Remember(Guid id, string etag, string hash, DateTime now, bool withChapters = false)
    {
        lock (_deadlines)
        {
            if (_values.TryGetValue(id, out var existing))
            {
                if (existing.Computed <= now) _values[id] = new(etag, hash, now, withChapters);
                return;
            }

            // Bound maintenance per insert. Overflow items are still returned
            // normally, just not memoized until an expired slot is available.
            for (int i = 0; i < 8 && _deadlines.Count >= _capacity; i++)
            {
                _deadlines.TryPeek(out var oldest, out var recorded);
                if (now >= recorded && now - recorded < Lifetime) return;
                _deadlines.Dequeue();
                var current = _values[oldest].Computed;
                if (current > recorded && current <= now && now - current < Lifetime)
                    _deadlines.Enqueue(oldest, current);
                else _values.TryRemove(oldest, out _);
            }
            if (_deadlines.Count >= _capacity) return;
            _values[id] = new(etag, hash, now, withChapters);
            _deadlines.Enqueue(id, now);
        }
    }
}
