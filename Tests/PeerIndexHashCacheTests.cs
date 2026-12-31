using System;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Services;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class PeerIndexHashCacheTests
{
    [Fact]
    public void ChapterAwareHashesDoNotLeakAcrossWireFormats()
    {
        var cache = new PeerIndexHashCache(1);
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        cache.Remember(id, "same", "plain", now);
        Assert.False(cache.TryGet(id, "same", now, out _, withChapters: true));
        cache.Remember(id, "same", "chapters", now, withChapters: true);
        Assert.False(cache.TryGet(id, "same", now, out _));
        Assert.True(cache.TryGet(id, "same", now, out var current, withChapters: true));
        Assert.Equal("chapters", current);
    }

    [Fact]
    public void SequentialScanOverCapacityOnlyRefetchesTheOverflow()
    {
        var cache = new PeerIndexHashCache(1000);
        var ids = Enumerable.Range(0, 1001).Select(_ => Guid.NewGuid()).ToArray();
        var now = DateTime.UtcNow;
        int Scan()
        {
            int misses = 0;
            foreach (var id in ids)
            {
                if (cache.TryGet(id, "e", now, out _)) continue;
                cache.Remember(id, "e", "h", now);
                misses++;
            }
            return misses;
        }
        Assert.Equal(1001, Scan());
        Assert.Equal(1, Scan());
        Assert.Equal(1, Scan());
    }

    [Fact]
    public void ExpiryReclaimsOldEntriesWithoutDroppingNewerEdits()
    {
        var cache = new PeerIndexHashCache(2);
        var now = DateTime.UtcNow;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        cache.Remember(a, "a", "old", now);
        cache.Remember(b, "b", "second", now.AddSeconds(1));
        Assert.False(cache.TryGet(a, "other", now, out _));
        Assert.False(cache.TryGet(a, "a", now.AddMinutes(-1), out _));
        Assert.False(cache.TryGet(a, "a", now.AddHours(6), out _));
        cache.Remember(a, "updated", "new", now.AddHours(5));
        cache.Remember(a, "a", "old", now.AddHours(4));
        var later = now.AddHours(7);
        cache.Remember(c, "c", "third", later);
        Assert.True(cache.TryGet(a, "updated", later, out var fresh));
        Assert.Equal("new", fresh);
        Assert.False(cache.TryGet(b, "b", later, out _));
        Assert.True(cache.TryGet(c, "c", later, out _));
    }

    [Fact]
    public void ConcurrentEditsAndAdmissionsStayBoundedAndKeepExactPairs()
    {
        var cache = new PeerIndexHashCache(32);
        var ids = Enumerable.Range(0, 200).Select(_ => Guid.NewGuid()).ToArray();
        var now = DateTime.UtcNow;
        Parallel.For(0, 2000, i =>
        {
            var id = ids[i % ids.Length];
            cache.Remember(id, "tag", id.ToString(), now);
            if (cache.TryGet(id, "tag", now, out var hash)) Assert.Equal(id.ToString(), hash);
        });
        Assert.Equal(32, ids.Count(id => cache.TryGet(id, "tag", now, out _)));
    }
}
