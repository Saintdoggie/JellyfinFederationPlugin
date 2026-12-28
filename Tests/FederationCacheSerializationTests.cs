using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Text.Json;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public class FederationCacheSerializationTests
{
    private static FederationItemCache CreateCache(string path)
    {
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        cache.Initialize(path);
        return cache;
    }

    [Fact]
    public async Task SaveAndLoad_RoundtripsEntries()
    {
        var path = Path.Combine(Path.GetTempPath(), "federation-cache-test-" + Guid.NewGuid() + ".json");
        try
        {
            var cache = CreateCache(path);
            cache.UpsertByProviderId("Movies", "imdb", "tt100", MakeItem("Test Movie", "tt100"), "srvA", Guid.NewGuid(), 0, "Movie");
            cache.UpsertRaw("TV", "srvB", Guid.NewGuid(), MakeItem("Test Show"), 0, "Series");
            await cache.SaveAsync();

            var cache2 = CreateCache(path);
            var all = cache2.GetAllEntries().ToList();
            Assert.Equal(2, all.Count);
            Assert.Contains(all, e => e.MappingName == "Movies" && e.Sources.Count == 1);
            Assert.Contains(all, e => e.MappingName == "TV");
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task Restart_RestoresEveryExactPlaybackSourceWithoutASync()
    {
        var path = Path.Combine(Path.GetTempPath(), "federation-cache-test-" + Guid.NewGuid() + ".json");
        try
        {
            var cache = CreateCache(path);
            var remoteA = Guid.NewGuid();
            var remoteB = Guid.NewGuid();
            var episode = cache.UpsertByProviderId("TV", "tvdb", "episode-1", MakeItem("Pilot"), "a", remoteA, 0, "Episode");
            cache.UpsertByProviderId("TV", "tvdb", "episode-1", MakeItem("Pilot"), "b", remoteB, 1, "Episode");
            await cache.SaveAsync();

            var restarted = CreateCache(path);
            Assert.Equal(episode.Key, restarted.TryGetLocalKeyForRemoteItem("a", remoteA));
            Assert.Equal(episode.Key, restarted.TryGetLocalKeyForRemoteItem("b", remoteB));
            Assert.Null(restarted.TryGetLocalKeyForRemoteItem("a", remoteB));
            Assert.Null(restarted.TryGetLocalKeyForRemoteItem("stranger", remoteA));

            restarted.PruneServerSources("TV", "a", Array.Empty<Guid>());
            Assert.Null(restarted.TryGetLocalKeyForRemoteItem("a", remoteA));
            Assert.Equal(episode.Key, restarted.TryGetLocalKeyForRemoteItem("b", remoteB));
            restarted.ClearMapping("TV");
            Assert.Null(restarted.TryGetLocalKeyForRemoteItem("b", remoteB));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConflictingSourcesRestoreNewestOwnerThenOrdinalKeyRegardlessOfFileOrder(bool sameTime)
    {
        var directory = Directory.CreateTempSubdirectory("fed-owner-");
        try
        {
            var path = Path.Combine(directory.FullName, "cache.json");
            var shared = Guid.NewGuid();
            var time = DateTime.UtcNow;
            FederatedCacheEntry Entry(string key, DateTime refreshed) => new()
            {
                MappingName = "Movies", Key = key, LastRefreshedUtc = refreshed,
                Sources = [new() { ServerId = "A", RemoteItemId = shared }]
            };

            var a = Entry("Movies/imdb:a", time);
            var b = Entry("Movies/imdb:b", sameTime ? time : time.AddMinutes(-1));
            var expected = sameTime ? b.Key : a.Key;
            foreach (var rows in new[] { new[] { a, b }, new[] { b, a } })
            {
                File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(new { Entries = rows }));
                var cache = CreateCache(path);
                Assert.False(cache.DestructiveReconcileBlocked);
                Assert.Equal(expected, cache.TryGetLocalKeyForRemoteItem("A", shared));
                Assert.True(cache.HoldsRemoteItem("movies", "A", shared));
                Assert.False(cache.HoldsRemoteItem("TV", "A", shared));
                Assert.False(cache.HoldsRemoteItem("Movies", "a", shared));
                Assert.Equal(1, cache.PruneServerSources("Movies", "A", [shared]));
                Assert.Equal(expected, Assert.Single(cache.GetAllEntries()).Key);
            }
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task LargeStreamingRestoreKeepsFingerprintSourcesAndExactNames()
    {
        var directory = Directory.CreateTempSubdirectory("fed-stream-");
        try
        {
            var path = Path.Combine(directory.FullName, "cache.json");
            var cache = CreateCache(path);
            var ids = Enumerable.Range(0, 80).Select(_ => Guid.NewGuid()).ToArray();
            var label = new string('λ', 18000);
            foreach (var id in ids)
                cache.UpsertRaw("Movies", "A", id, MakeItem(id == ids[0] ? label : "Movie"), 0, "Movie");
            cache.UpsertRaw("Movies", "a", Guid.NewGuid(), MakeItem("Other"), 1, "Movie");
            await cache.SaveAsync();

            var written = File.GetLastWriteTimeUtc(path).AddMinutes(-5);
            File.SetLastWriteTimeUtc(path, written);
            var restored = CreateCache(path);
            Assert.False(restored.DestructiveReconcileBlocked);
            Assert.Equal(label, restored.TryFindEntryByRemoteItemId(ids[0])?.Metadata.Name);
            Assert.True(restored.RemoteIdsHeldFor("movies", "A").SetEquals(ids));
            Assert.Single(restored.RemoteIdsHeldFor("Movies", "a"));
            Assert.Equal(0, restored.PruneServerSources("Movies", "A", ids));
            await restored.SaveAsync();
            Assert.Equal(written, File.GetLastWriteTimeUtc(path));
            Assert.Equal(1, restored.PruneServerSources("Movies", "A", ids.Skip(1).ToList()));
            Assert.Null(restored.TryFindEntryByRemoteItemId(ids[0]));
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task SaveAsync_NoPath_DoesNotThrow()
    {
        var cache = CreateCache(string.Empty);
        cache.UpsertByProviderId("Movies", "imdb", "tt1", MakeItem("A", "tt1"), "s1", Guid.NewGuid(), 0, "Movie");
        await cache.SaveAsync();
    }

    private static BaseItemDto MakeItem(string name, string? imdb = null)
    {
        var dto = new BaseItemDto { Name = name, Type = Jellyfin.Data.Enums.BaseItemKind.Movie };
        if (imdb != null)
        {
            dto.ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["imdb"] = imdb };
        }
        return dto;
    }
}
