using System;
using System.IO;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

/// <summary>An unchanged cache is not rewritten after every sync; a changed one always is.</summary>
public sealed class CacheSaveTests
{
    [Fact]
    public void UnchangedCache_IsNotRewritten_ButChangesAndRestartsAreHandled()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fed-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "federation-cache.json");
            var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
            cache.Initialize(path);
            var id = Guid.NewGuid();
            cache.UpsertRaw("Movies", "s", id, new BaseItemDto { Id = id, Name = "One" }, 0, "Movie");
            cache.SaveAsync().GetAwaiter().GetResult();
            var written = File.GetLastWriteTimeUtc(path);

            File.SetLastWriteTimeUtc(path, written.AddMinutes(-5));
            cache.SaveAsync().GetAwaiter().GetResult();
            Assert.Equal(written.AddMinutes(-5), File.GetLastWriteTimeUtc(path));

            var id2 = Guid.NewGuid();
            cache.UpsertRaw("Movies", "s", id2, new BaseItemDto { Id = id2, Name = "Two" }, 0, "Movie");
            cache.SaveAsync().GetAwaiter().GetResult();
            Assert.NotEqual(written.AddMinutes(-5), File.GetLastWriteTimeUtc(path));

            // After a restart the file just read counts as already saved.
            var restarted = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
            restarted.Initialize(path);
            Assert.Equal(2, restarted.Count);
            File.SetLastWriteTimeUtc(path, written.AddMinutes(-10));
            restarted.SaveAsync().GetAwaiter().GetResult();
            Assert.Equal(written.AddMinutes(-10), File.GetLastWriteTimeUtc(path));

            // A deleted file is always written again.
            File.Delete(path);
            restarted.SaveAsync().GetAwaiter().GetResult();
            Assert.True(File.Exists(path));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

public sealed class CacheLoadFailureTests
{
    private static FederationItemCache Load(string path)
    {
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        cache.Initialize(path);
        return cache;
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"Entries\":null}")]
    [InlineData("{\"Entries\":[{}]}")]
    [InlineData("{\"Entries\":[{\"Key\":\"Movies/imdb:one\"},{\"Key\":\"Movies/imdb:two\",\"Sources\":null}]}")]
    public async Task CorruptCache_IsMovedAside_AndPartialRecoveryStaysBlockedAcrossRestart(string corrupt)
    {
        var dir = Path.Combine(Path.GetTempPath(), "fed-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "federation-cache.json");
            File.WriteAllText(path, corrupt);
            var cache = Load(path);

            Assert.True(cache.DestructiveReconcileBlocked);
            Assert.Equal(0, cache.Count);
            Assert.False(File.Exists(path));
            Assert.Single(Directory.GetFiles(dir, "federation-cache.json.corrupt-*"));

            var id = Guid.NewGuid();
            cache.UpsertRaw("Movies", "s", id, new BaseItemDto { Id = id, Name = "One" }, 0, "Movie");
            Assert.True(cache.DestructiveReconcileBlocked);
            await cache.SaveAsync();

            var restarted = Load(path);
            Assert.True(restarted.HoldsRemoteItem("Movies", "s", id));
            Assert.True(restarted.DestructiveReconcileBlocked);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task RestartAfterQuarantine_BlocksEvenBeforeFirstSaveAndAfterEmptySave()
    {
        var dir = Directory.CreateTempSubdirectory("fed-cache-");
        try
        {
            var path = Path.Combine(dir.FullName, "federation-cache.json");
            File.WriteAllText(path, "{ not json");
            Assert.True(Load(path).DestructiveReconcileBlocked);
            var restarted = Load(path);
            Assert.True(restarted.DestructiveReconcileBlocked);
            await restarted.SaveAsync();
            Assert.True(File.Exists(path));
            Assert.True(Load(path).DestructiveReconcileBlocked);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public async Task OnlyCommittedFullSyncWithEverySourceSuccessful_ReleasesGuard()
    {
        var dir = Directory.CreateTempSubdirectory("fed-cache-");
        try
        {
            var path = Path.Combine(dir.FullName, "federation-cache.json");
            File.WriteAllText(path, "{ not json");
            var cache = Load(path);
            var status = new FederationSyncStatus();
            var sources = new[]
            {
                new LibrarySyncState { Key = "Movies|a|1" },
                new LibrarySyncState { Key = "Movies|b|2" }
            };
            status.BeginRun(sources, replaceAll: true);
            cache.UpsertRaw("Movies", "a", Guid.NewGuid(), new BaseItemDto(), 0, "Movie");
            status.Succeed(sources[0].Key);
            // Missing/disabled peers can fail in status without incrementing failedSources.
            status.Fail(sources[1].Key, "Disabled");
            await cache.SaveAfterFullSyncAsync(status, allowRecovery: true);
            Assert.True(cache.DestructiveReconcileBlocked);
            Assert.True(Load(path).DestructiveReconcileBlocked);

            status.EndRun();
            status.BeginRun(sources, replaceAll: true);
            cache.UpsertRaw("Movies", "b", Guid.NewGuid(), new BaseItemDto(), 0, "Movie");
            status.Succeed(sources[1].Key);
            await cache.SaveAfterFullSyncAsync(status, allowRecovery: true);
            Assert.True(cache.DestructiveReconcileBlocked); // A is still waiting this run.

            status.Succeed(sources[0].Key);
            await cache.SaveAfterFullSyncAsync(status, allowRecovery: false);
            Assert.True(cache.DestructiveReconcileBlocked);
            Directory.CreateDirectory(path + ".tmp"); // Force the atomic save to fail.
            await cache.SaveAfterFullSyncAsync(status, allowRecovery: true);
            Assert.True(cache.DestructiveReconcileBlocked);
            Assert.True(Load(path).DestructiveReconcileBlocked);

            Directory.Delete(path + ".tmp");
            await cache.SaveAfterFullSyncAsync(status, allowRecovery: true);
            Assert.False(cache.DestructiveReconcileBlocked);
            var recovered = Load(path);
            Assert.Equal(2, recovered.Count);
            Assert.False(recovered.DestructiveReconcileBlocked);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public async Task EmptyCacheOrNoCurrentSourceSuccessCannotConfirmRecovery()
    {
        var dir = Directory.CreateTempSubdirectory("fed-cache-");
        try
        {
            var path = Path.Combine(dir.FullName, "federation-cache.json");
            File.WriteAllText(path, "{ not json");
            var cache = Load(path);
            var status = new FederationSyncStatus();
            var source = new LibrarySyncState { Key = "Movies|a|1" };
            status.BeginRun([source], replaceAll: true);
            status.Succeed(source.Key);
            await cache.SaveAfterFullSyncAsync(status, allowRecovery: true);
            Assert.True(cache.DestructiveReconcileBlocked);

            cache.UpsertRaw("Movies", "a", Guid.NewGuid(), new BaseItemDto(), 0, "Movie");
            status.Succeed(source.Key, DateTime.UtcNow.AddDays(-1));
            await cache.SaveAfterFullSyncAsync(status, allowRecovery: true);
            Assert.True(cache.DestructiveReconcileBlocked);

            status.BeginRun([], replaceAll: true);
            await cache.SaveAfterFullSyncAsync(status, allowRecovery: true);
            Assert.True(Load(path).DestructiveReconcileBlocked);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void MissingCache_DoesNotBlockReconcile()
    {
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        cache.Initialize(Path.Combine(Path.GetTempPath(), "nope-" + Guid.NewGuid().ToString("N") + ".json"));
        Assert.False(cache.DestructiveReconcileBlocked);
    }
}
