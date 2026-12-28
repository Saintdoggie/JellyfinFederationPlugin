using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class CacheCheckpointTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("federation-checkpoint-");
    private string FileName => Path.Combine(_dir.FullName, "cache.json");

    public void Dispose() => _dir.Delete(true);

    private FederationItemCache Load()
    {
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        cache.Initialize(FileName);
        return cache;
    }

    private static Guid Add(FederationItemCache cache, string name)
    {
        var id = Guid.NewGuid();
        cache.UpsertRaw("Movies", "s", id, new BaseItemDto { Id = id, Name = name }, 0, "Movie");
        return id;
    }

    [Fact]
    public async Task MultiBlockProgressSurvivesRestartAndFinalSaveRetiresIt()
    {
        var cache = Load();
        Add(cache, "First");
        Assert.True(cache.SaveCheckpoint());
        var before = File.ReadAllBytes(FileName);
        var ids = Enumerable.Range(0, 500).Select(i => Add(cache, $"片 🎬 {i} " + new string('a', 900))).ToArray();
        Assert.True(cache.SaveCheckpoint());
        if (Environment.GetEnvironmentVariable("FEDERATION_TEST_BLOOD") == "1")
            Assert.True(cache.BloodCheckpointUsed);
        Assert.Equal(before, File.ReadAllBytes(FileName));
        var progress = File.ReadAllBytes(FileName + ".progress");
        Assert.True(progress.Length < 400000);
        var resumed = Load();
        Assert.Equal(501, resumed.Count);
        Assert.All(ids, id => Assert.True(resumed.HoldsRemoteItem("Movies", "s", id)));
        await resumed.SaveAsync();
        Assert.False(File.Exists(FileName + ".progress"));
        Assert.Equal(501, Load().Count);
        Add(resumed, "Newer");
        await resumed.SaveAsync();
        File.WriteAllBytes(FileName + ".progress", progress);
        Assert.Equal(502, Load().Count);
    }

    [Fact]
    public void UnwritableProgressFallsBackToPlainSnapshot()
    {
        var cache = Load();
        Add(cache, "First");
        Assert.True(cache.SaveCheckpoint());
        Directory.CreateDirectory(FileName + ".progress.tmp");
        Add(cache, "Second");
        Assert.True(cache.SaveCheckpoint());
        Assert.Equal(2, Load().Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BadProgressNeverQuarantinesTheGoodLibrary(bool truncate)
    {
        var cache = Load();
        Add(cache, "Kept");
        Assert.True(cache.SaveCheckpoint());
        Add(cache, "In progress");
        Assert.True(cache.SaveCheckpoint());
        var name = FileName + ".progress";
        var data = File.ReadAllBytes(name);
        if (truncate) Array.Resize(ref data, data.Length / 2);
        else data[37] ^= 1; // uncompressed digest
        File.WriteAllBytes(name, data);
        var resumed = Load();
        Assert.Equal(1, resumed.Count);
        Assert.False(resumed.DestructiveReconcileBlocked);
        Assert.True(File.Exists(FileName));
    }

    [Fact]
    public void CheckpointsBoundWorkOnFastAndSlowConnections()
    {
        Assert.True(FederationSyncService.CheckpointDue(2000, 0, 2000, TimeSpan.Zero));
        Assert.False(FederationSyncService.CheckpointDue(10000, 2000, 2000, TimeSpan.FromSeconds(9)));
        Assert.True(FederationSyncService.CheckpointDue(12000, 2000, 2000, TimeSpan.FromSeconds(2)));
        Assert.True(FederationSyncService.CheckpointDue(4000, 2000, 2000, TimeSpan.FromSeconds(10)));
    }
}

public partial class FederationSyncServiceTests
{
    [Fact]
    public async Task InterruptedImportAfterRestartFetchesOnlyMissingTitles()
    {
        var dir = Directory.CreateTempSubdirectory("fed-resume-");
        try
        {
            var file = Path.Combine(dir.FullName, "cache.json");
            var peer = new IndexedPeerHandler { FailIdsAfter = 7 };
            var ids = Enumerable.Range(0, 20).Select(i => peer.Add("Movie", "Movie " + i)).ToList();
            var (sync, cache, mapping, config, _) = CreateMovieSync(peer);
            cache.Initialize(file);
            sync.SaveEveryBatches = 1;
            sync.IdsBatchSize = 2;
            var failed = await RunWithStatusAsync(sync, mapping, config);
            Assert.Equal(FederationSyncStatus.Failed, failed.State);
            Assert.Equal(12, failed.Checkpointed);
            Assert.True(File.Exists(file + ".progress"));

            peer.FailIdsAfter = null;
            peer.Fetched.Clear();
            // Keep the configured server ID across the restart.
            var (other, loaded, _, _, _) = CreateMovieSync(peer);
            loaded.Initialize(file);
            Assert.Equal(12, loaded.Count);
            var done = await RunWithStatusAsync(other, mapping, config);
            Assert.Equal(FederationSyncStatus.Done, done.State);
            Assert.Equal(8, peer.Fetched.Count);
            Assert.All(ids, id => Assert.True(CacheHasRemoteId(loaded, mapping.LocalLibraryName, id)));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void OverlappingBackgroundRetriesAreRejected()
    {
        var (sync, _, _, _, server) = CreateMovieSync(new IndexedPeerHandler());
        Assert.True(sync.Status.TryMarkPending());
        Assert.False(sync.TryStartBackgroundSync(server.Id, default));
        Assert.False(sync.TryStartSyncAll(default));
        sync.Status.ClearPending();
        Assert.False(sync.Status.Running);
    }
}
