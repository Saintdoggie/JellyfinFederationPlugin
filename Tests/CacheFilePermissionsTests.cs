using System;
using System.IO;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class CacheFilePermissionsTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("fed-private-cache-");
    private string Catalog => Path.Combine(_dir.FullName, "custom catalog.json");
    private string Progress => Catalog + ".progress";
    public void Dispose() => _dir.Delete(true);

    private FederationItemCache Open()
    {
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        cache.Initialize(Catalog);
        return cache;
    }

    private static void Add(FederationItemCache cache, string? overview = null)
    {
        var id = Guid.NewGuid();
        cache.UpsertRaw("Movies", "friend", id, new BaseItemDto { Id = id, Name = "Movie", Overview = overview }, 0, "Movie");
    }

    private static void AssertPrivate(string path)
    {
        Assert.True(File.Exists(path));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Theory]
    [InlineData(FileAccess.ReadWrite)]
    [InlineData(FileAccess.Write)]
    public void TempIsPrivateBeforeFirstWrite(FileAccess access)
    {
        using var file = FederationItemCache.CreateCacheTemp(Catalog, access, 4096, out var path);
        Assert.Equal(0, file.Length);
        AssertPrivate(path);
        Assert.Equal(access == FileAccess.ReadWrite, file.CanRead);
    }

    [Fact]
    public async Task NewSnapshotAndCompressedCheckpointNeverReuseAnExistingTemp()
    {
        var cache = Open();
        var previous = Catalog + ".tmp";
        var previousCheckpoint = Progress + ".tmp";
        File.WriteAllText(previous, "earlier snapshot");
        File.WriteAllText(previousCheckpoint, "earlier checkpoint");
        var oldMode = OperatingSystem.IsWindows() ? default : File.GetUnixFileMode(previous);
        Add(cache);
        await cache.SaveAsync();
        AssertPrivate(Catalog);
        Assert.Equal("earlier snapshot", File.ReadAllText(previous));
        if (!OperatingSystem.IsWindows()) Assert.Equal(oldMode, File.GetUnixFileMode(previous));
        Add(cache);
        Assert.True(cache.SaveCheckpoint());
        AssertPrivate(Progress);
        Assert.Equal("earlier checkpoint", File.ReadAllText(previousCheckpoint));
        var resumed = Open();
        Assert.Equal(2, resumed.Count);
        await resumed.SaveAsync();
        AssertPrivate(Catalog);
        Assert.False(File.Exists(Progress));
        Assert.Equal(2, Directory.GetFiles(_dir.FullName, "*.tmp").Length);
    }

    [Fact]
    public async Task CommittedDeltaAndConsolidatedCatalogStayPrivate()
    {
        var cache = Open();
        var text = new string('m', 32768);
        for (int i = 0; i < 260; i++) Add(cache, text);
        await cache.SaveAsync();
        AssertPrivate(Catalog);
        Add(cache);
        await cache.SaveAsync();
        AssertPrivate(Progress);
        Assert.Equal(261, Open().Count);
        cache.ConsolidateForShutdown();
        Assert.False(File.Exists(Progress));
        AssertPrivate(Catalog);
        Assert.Empty(Directory.GetFiles(_dir.FullName, "*.tmp"));
        Assert.Equal(261, Open().Count);
    }

    [Fact]
    public async Task ReadingAnExistingCatalogDoesNotChangeItsModeOrRewriteItsContents()
    {
        var cache = Open();
        Add(cache);
        await cache.SaveAsync();
        var data = File.ReadAllBytes(Catalog);
        File.Delete(Catalog);
        // Model a previous release's ordinary default permissions.
        File.WriteAllBytes(Catalog, data);
        var before = File.GetLastWriteTimeUtc(Catalog);
        var mode = OperatingSystem.IsWindows() ? default : File.GetUnixFileMode(Catalog);
        var loaded = Open();
        Assert.Equal(1, loaded.Count);
        await loaded.SaveAsync();
        Assert.Equal(before, File.GetLastWriteTimeUtc(Catalog));
        Assert.Equal(data, File.ReadAllBytes(Catalog));
        if (!OperatingSystem.IsWindows()) Assert.Equal(mode, File.GetUnixFileMode(Catalog));
    }
}
