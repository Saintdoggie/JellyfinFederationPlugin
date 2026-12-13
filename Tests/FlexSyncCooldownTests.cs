using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Jellyfin.Plugin.Federation.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class FlexSyncCooldownTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
    private readonly RemoteServer _flex = new()
    {
        Id = "flex", Kind = ServerKind.JellyfinAccount, Enabled = true, WanCapMode = WanCapMode.Off,
        AllowedExternalLibraryIds = new() { "first", "second" }
    };
    private readonly LibraryMapping _mapping = new() { LocalLibraryName = "Movies" };
    private readonly List<string> _calls = new();
    private readonly HashSet<string> _empty = new();
    private readonly HashSet<string> _unavailable = new();
    private readonly Dictionary<string, Guid> _ids = new();
    private readonly Mock<ILibraryManager> _library = new();
    private readonly List<BaseItem> _folders = new();
    private FederationItemCache _cache = null!;
    private FederationSyncService _sync = null!;

    public FlexSyncCooldownTests()
    {
        _plugin.Configuration.AutoProvisionLibraries = false;
        _plugin.Configuration.RemoteServers.Add(_flex);
        _mapping.RemoteLibrarySources.Add(new() { ServerId = _flex.Id, RemoteLibraryId = "first" });
        _plugin.Configuration.LibraryMappings.Add(_mapping);
        var root = new Mock<Folder>();
        root.SetupGet(f => f.Children).Returns(_folders);
        _library.Setup(l => l.GetUserRootFolder()).Returns(root.Object);
        _library.Setup(l => l.GetNewItemId(It.IsAny<string>(), It.IsAny<Type>())).Returns(() => Guid.NewGuid());
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(Array.Empty<BaseItem>());
        Provision("Movies");
        Provision("More");
        Restart();
    }

    public void Dispose()
    {
        _plugin.Dispose();
        _dir.Delete(true);
    }

    private void Provision(string name)
    {
        var folder = new Mock<Folder> { CallBase = true };
        folder.Object.Name = name;
        folder.Object.Id = Guid.NewGuid();
        folder.SetupGet(f => f.Children).Returns(Array.Empty<BaseItem>());
        _folders.Add(folder.Object);
    }

    private void Restart()
    {
        _cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        _cache.Initialize(Path.Combine(_dir.FullName, "cache.json"));
        var factory = Mock.Of<IRemoteServerClientFactory>();
        var lm = _library.Object;
        var monitor = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, factory);
        var manager = new FederationLibraryManager(lm, NullLogger<FederationLibraryManager>.Instance, factory, _cache, monitor, Mock.Of<IMediaStreamRepository>());
        var persistence = new FederationItemPersistenceService(lm, NullLogger<FederationItemPersistenceService>.Instance, manager, Mock.Of<IItemPersistenceService>());
        _sync = new FederationSyncService(NullLogger<FederationSyncService>.Instance, manager, factory, _cache, persistence,
            monitor, Mock.Of<IServiceProvider>(), new ExternalCatalogRegistry(new[] { Provider(ServerKind.JellyfinAccount), Provider(ServerKind.Plex) }));
    }

    private IExternalCatalogProvider Provider(ServerKind kind)
    {
        var provider = new Mock<IExternalCatalogProvider>();
        provider.SetupGet(p => p.Kind).Returns(kind);
        provider.Setup(p => p.GetItemsAsync(It.IsAny<RemoteServer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RemoteServer server, string library, CancellationToken _) =>
            {
                _calls.Add(library);
                if (_unavailable.Contains(library) || server.AllowedExternalLibraryIds?.Contains(library, StringComparer.OrdinalIgnoreCase) == false) return null;
                if (_empty.Contains(library)) return Array.Empty<ExternalItem>();
                if (!_ids.TryGetValue(library, out var id)) _ids[library] = id = Guid.NewGuid();
                return new[] { new ExternalItem(new BaseItemDto { Id = id, Name = library, Type = BaseItemKind.Movie }, id.ToString("N")) };
            });
        return provider.Object;
    }

    [Fact]
    public async Task RecoveringCacheRefreshesAllGroupsTogetherEvenAfterRestart()
    {
        var other = new LibraryMapping { LocalLibraryName = "More" };
        other.RemoteLibrarySources.Add(new() { ServerId = _flex.Id, RemoteLibraryId = "second" });
        _plugin.Configuration.LibraryMappings.Add(other);
        File.WriteAllText(_cache.CacheFilePath, "{broken");
        Restart();
        _unavailable.Add("second");
        await ScheduledAsync();
        Assert.True(_cache.DestructiveReconcileBlocked);
        Restart();
        _unavailable.Clear();
        Assert.True(_cache.DestructiveReconcileBlocked);
        await ScheduledAsync();
        Assert.Equal(new[] { "first", "second", "first", "second" }, _calls);
        Assert.False(_cache.DestructiveReconcileBlocked);
        Restart();
        Assert.False(_cache.DestructiveReconcileBlocked);
        await ScheduledAsync();
        Assert.Equal(4, _calls.Count);
    }

    [Fact]
    public async Task MissingLibraryDoesNotStartCooldown()
    {
        _folders.Clear();
        await ScheduledAsync();
        Assert.False(_sync.LastSync!.Success);
        var failure = Assert.Single(_sync.Status.Snapshot());
        Assert.Equal(FederationSyncStatus.Failed, failure.State);
        Assert.Null(failure.LastSuccessUtc);
        Provision("Movies");
        Restart();
        await ScheduledAsync();
        Assert.Equal(new[] { "first", "first" }, _calls);
        Assert.True(_sync.LastSync!.Success);
    }

    [Fact]
    public async Task FailedSingleServerWritePreservesPriorSuccessButForcesRetry()
    {
        await ScheduledAsync();
        var saved = Assert.Single(_sync.Status.Snapshot()).LastSuccessUtc;
        Assert.NotNull(saved);
        _library.Setup(l => l.CreateItems(It.IsAny<IReadOnlyList<BaseItem>>(), It.IsAny<BaseItem>(), It.IsAny<CancellationToken>()))
            .Throws(new IOException("write failed"));
        var result = await _sync.SyncServerAsync(_flex.Id);
        Assert.False(result.Success);
        Assert.Equal(1, result.FailedSources);
        var failed = Assert.Single(_sync.Status.Snapshot());
        Assert.Equal(FederationSyncStatus.Failed, failed.State);
        Assert.Equal(saved, failed.LastSuccessUtc);
        _library.Setup(l => l.CreateItems(It.IsAny<IReadOnlyList<BaseItem>>(), It.IsAny<BaseItem>(), It.IsAny<CancellationToken>()));
        Restart();
        await ScheduledAsync();
        Assert.True(_sync.LastSync!.Success);
        Assert.Equal(3, _calls.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelledWriteDoesNotStartCooldown(bool throwOnWrite)
    {
        using var cts = new CancellationTokenSource();
        _library.Setup(l => l.CreateItems(It.IsAny<IReadOnlyList<BaseItem>>(), It.IsAny<BaseItem>(), cts.Token))
            .Callback(() =>
            {
                cts.Cancel();
                if (throwOnWrite) cts.Token.ThrowIfCancellationRequested();
            });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _sync.SyncAllAsync(cts.Token));
        var failed = Assert.Single(_sync.Status.Snapshot());
        Assert.Equal(FederationSyncStatus.Failed, failed.State);
        Assert.Null(failed.LastSuccessUtc);
        await ScheduledAsync();
        Assert.Equal(2, _calls.Count);
        Assert.True(_sync.LastSync!.Success);
    }

    [Fact]
    public async Task SameCountWithDifferentHeldIdsRequiresRefresh()
    {
        await ScheduledAsync();
        var wrong = Guid.NewGuid();
        _cache.UpsertRaw("Movies", _flex.Id, wrong, new BaseItemDto { Id = wrong, Name = "other", Type = BaseItemKind.Movie }, 1, "Movie");
        _cache.PruneServerSources("Movies", _flex.Id, new[] { wrong });
        Assert.Equal(wrong, Assert.Single(_cache.RemoteIdsHeldFor("Movies", _flex.Id)));
        await _cache.SaveAsync();
        Restart();
        await ScheduledAsync();
        Assert.Equal(2, _calls.Count);
        Assert.True(_cache.HoldsRemoteItem("Movies", _flex.Id, _ids["first"]));
        Assert.Equal(1, Assert.Single(_sync.Status.Snapshot()).WaitingRemovals);
    }

    [Fact]
    public async Task PersistedEmptyCatalogStaysWarmButClearedCacheDoesNot()
    {
        _empty.Add("first");
        await ScheduledAsync();
        Assert.True(_sync.LastSync!.Success);
        Assert.Equal(0, _cache.Count);
        Restart();
        await ScheduledAsync();
        Assert.Single(_calls);
        _cache.ClearMapping("Movies");
        await ScheduledAsync();
        Assert.Equal(2, _calls.Count);
    }

    [Fact]
    public async Task KnownDenialKeepsSiblingWarmWithoutPruningOrRenewingItsSuccess()
    {
        _mapping.RemoteLibrarySources.Add(new() { ServerId = _flex.Id, RemoteLibraryId = "second" });
        await ScheduledAsync();
        var deniedItem = _ids["second"];
        _flex.AllowedExternalLibraryIds = new() { "FIRST" };
        await ScheduledAsync(); // Changed consent requires a fresh import of the allowed subset.
        var healthy = _sync.Status.Snapshot().Single(s => s.RemoteLibraryId == "first");
        Assert.Equal(FederationSyncStatus.Done, healthy.State);
        Assert.Equal(2, _calls.Count(c => c == "first"));
        Restart();
        await ScheduledAsync();
        Assert.False(_sync.LastSync!.Success);
        Assert.Equal(1, _sync.LastSync.FailedSources);
        Assert.Equal(2, _calls.Count(c => c == "first"));
        Assert.Equal(healthy.LastSuccessUtc, _sync.Status.Snapshot().Single(s => s.RemoteLibraryId == "first").LastSuccessUtc);
        Assert.Equal(FederationSyncStatus.Failed, _sync.Status.Snapshot().Single(s => s.RemoteLibraryId == "second").State);
        Assert.True(_cache.HoldsRemoteItem("Movies", _flex.Id, deniedItem));
        Assert.Single(_calls, c => c == "second");
        Assert.Null(_cache.GetPendingRemoval(FederationItemCache.RemovalKey("Movies", _flex.Id)));
        Assert.Equal(new[] { "FIRST" }, _flex.AllowedExternalLibraryIds);
        _flex.AllowedExternalLibraryIds.Add("second");
        await ScheduledAsync();
        Assert.True(_sync.LastSync!.Success);
        Assert.Equal(new[] { "first", "second" }, _calls.TakeLast(2));
        Assert.Equal(3, _calls.Count(c => c == "first"));
    }

    [Fact]
    public async Task FailedAllowedSiblingIsNotMistakenForDenial()
    {
        _mapping.RemoteLibrarySources.Add(new() { ServerId = _flex.Id, RemoteLibraryId = "second" });
        _unavailable.Add("second");
        await ScheduledAsync();
        Assert.False(_sync.LastSync!.Success);
        _unavailable.Clear();
        await ScheduledAsync();
        Assert.True(_sync.LastSync!.Success);
        Assert.Equal(new[] { "first", "second", "first", "second" }, _calls);
    }

    [Fact]
    public async Task MissingLibraryAndDeniedSiblingFailTheGroupOnceWithoutMaskingDenial()
    {
        _mapping.RemoteLibrarySources.Add(new() { ServerId = _flex.Id, RemoteLibraryId = "denied" });
        _folders.Clear();
        await ScheduledAsync();
        Assert.Equal(1, _sync.LastSync!.FailedSources);
        Assert.All(_sync.Status.Snapshot(), state => Assert.Equal(FederationSyncStatus.Failed, state.State));
        Assert.Contains("not allowed", _sync.Status.Snapshot().Single(s => s.RemoteLibraryId == "denied").Error);
        Provision("Movies");
        await ScheduledAsync();
        Assert.Equal(new[] { "first", "first" }, _calls);
    }

    [Fact]
    public async Task ChangedGrantRechecksConsentAndFailureDoesNotStartCooldown()
    {
        await ScheduledAsync();
        var success = Assert.Single(_sync.Status.Snapshot()).LastSuccessUtc;
        _flex.AllowedExternalLibraryIds = new();
        await ScheduledAsync();
        Assert.False(_sync.LastSync!.Success);
        var failure = Assert.Single(_sync.Status.Snapshot());
        Assert.Equal(FederationSyncStatus.Failed, failure.State);
        Assert.Equal(success, failure.LastSuccessUtc);
        Assert.Equal(1, _cache.Count);
        _flex.AllowedExternalLibraryIds = new() { "first", "second" };
        Restart();
        await ScheduledAsync();
        Assert.Equal(new[] { "first", "first" }, _calls); // No provider call while denied.
        Assert.True(_sync.LastSync!.Success);
    }

    [Fact]
    public async Task ChangedSiblingLibrariesRefreshTogetherAndSkipsDoNotConfirmPendingPrunes()
    {
        await ScheduledAsync();
        _mapping.RemoteLibrarySources.Add(new() { ServerId = _flex.Id, RemoteLibraryId = "second" });
        await ScheduledAsync();
        Assert.Equal(2, _cache.Count);
        _mapping.RemoteLibrarySources.RemoveAt(1);
        _sync.ForgetUnconfiguredLibraries(_plugin.Configuration);
        await ScheduledAsync();
        Assert.Equal(new[] { "first", "first", "second", "first" }, _calls);
        Assert.Equal(1, Assert.Single(_sync.Status.Snapshot()).WaitingRemovals);
        await ScheduledAsync();
        Assert.Equal(4, _calls.Count);
        Assert.Equal(2, _cache.Count);
        Assert.Equal(1, Assert.Single(_sync.Status.Snapshot()).WaitingRemovals);
        Assert.True((await _sync.SyncServerAsync(_flex.Id)).Success);
        Assert.Equal(1, _cache.Count);
    }

    [Fact]
    public async Task SameKeyButChangedAccountOrImportSettingsRequiresNewFetch()
    {
        await ScheduledAsync();
        _flex.UserId = "new-user";
        await ScheduledAsync();
        _mapping.MediaType = "Series";
        await ScheduledAsync();
        _plugin.Configuration.EnableDedup = !_plugin.Configuration.EnableDedup;
        await ScheduledAsync();
        _flex.ApiKey = "different-token";
        await ScheduledAsync();
        _flex.AllowedExternalLibraryIds = null;
        await ScheduledAsync();
        Assert.Equal(6, _calls.Count);
        foreach (var file in _dir.GetFiles("*.json"))
        {
            var json = File.ReadAllText(file.FullName);
            Assert.DoesNotContain("different-token", json);
            Assert.DoesNotContain("new-user", json);
        }
    }

    [Fact]
    public async Task PartialCacheIsColdEvenWhenSiblingLibraryStillHasTitles()
    {
        _mapping.RemoteLibrarySources.Add(new() { ServerId = _flex.Id, RemoteLibraryId = "second" });
        await ScheduledAsync();
        _cache.PruneServerSources("Movies", "flex", new[] { _ids["first"] });
        Assert.Equal(1, _cache.Count);
        await ScheduledAsync();
        Assert.Equal(2, _cache.Count);
        Assert.Equal(new[] { "first", "second", "first", "second" }, _calls);
    }

    [Fact]
    public async Task RestoredOldItemCacheDoesNotBorrowSuccessFromNewerStatusFile()
    {
        await ScheduledAsync();
        var path = _cache.CacheFilePath;
        var oldCache = File.ReadAllBytes(path);
        await _sync.SyncAllAsync();
        File.WriteAllBytes(path, oldCache);
        Restart();
        await ScheduledAsync();
        Assert.Equal(3, _calls.Count);
    }

    [Theory]
    [InlineData(359, 1)]
    [InlineData(360, 2)]
    [InlineData(-1, 2)]
    public async Task OnlySuccessWithinPreviousSixHoursIsFresh(int minutesAgo, int expectedCalls)
    {
        Assert.True((await _sync.SyncAllAsync()).Success);
        var timestamp = DateTime.UtcNow.AddMinutes(-minutesAgo);
        var state = Assert.Single(_sync.Status.Snapshot());
        _sync.Status.Update(state.Key, s => s.LastAttemptUtc = s.LastSuccessUtc = timestamp);
        _cache.GetSyncIndex("Movies|flex|Flex")!.FullRefreshUtc = timestamp;
        await ScheduledAsync();
        Assert.Equal(expectedCalls, _calls.Count);
    }

    [Fact]
    public async Task MixedMappingRefreshesPlexAndColdFlexWithoutRefetchingWarmFlex()
    {
        _plugin.Configuration.RemoteServers.Add(new() { Id = "plex", Kind = ServerKind.Plex, Enabled = true, WanCapMode = WanCapMode.Off });
        _mapping.RemoteLibrarySources.Add(new() { ServerId = "plex", RemoteLibraryId = "third" });
        await ScheduledAsync();
        var other = new LibraryMapping { LocalLibraryName = "More" };
        other.RemoteLibrarySources.Add(new() { ServerId = _flex.Id, RemoteLibraryId = "second" });
        _plugin.Configuration.LibraryMappings.Add(other);
        await ScheduledAsync();
        Assert.Equal(new[] { "first", "third", "third", "second" }, _calls);
        Assert.Equal(2, _sync.LastSync!.ItemCount);
        Assert.All(_sync.Status.Snapshot(), s => Assert.Equal(FederationSyncStatus.Done, s.State));
        _cache.ClearMapping("Movies");
        await ScheduledAsync();
        Assert.Equal(new[] { "first", "third" }, _calls.Skip(4));
    }

    [Fact]
    public async Task ExplicitFullAndSingleServerRefreshBypassCooldown()
    {
        await ScheduledAsync();
        Assert.True((await _sync.SyncAllAsync()).Success);
        Assert.True((await _sync.SyncServerAsync(_flex.Id)).Success);
        Assert.Equal(3, _calls.Count);
        await ScheduledAsync();
        Assert.Equal(3, _calls.Count);
    }

    [Fact]
    public async Task DisabledServerStillShowsDisabledAndMustRefreshOnReenable()
    {
        await ScheduledAsync();
        _flex.Enabled = false;
        await ScheduledAsync();
        Assert.Single(_calls);
        Assert.Equal(FederationSyncStatus.Failed, Assert.Single(_sync.Status.Snapshot()).State);
        _flex.Enabled = true;
        await ScheduledAsync();
        Assert.Equal(2, _calls.Count);
    }

    private Task ScheduledAsync() => new FederationRefreshTask(NullLogger<FederationRefreshTask>.Instance,
        _sync, null!, new NoopFederationPostSyncExport()).ExecuteAsync(null!, CancellationToken.None);

    [Fact]
    public async Task ScheduledRefreshKeepsWarmFlexCatalogAndLastOutcomeAcrossRestart()
    {
        await ScheduledAsync();
        var before = Assert.Single(_sync.Status.Snapshot());
        Assert.NotNull(before.LastSuccessUtc);
        _library.Verify(l => l.CreateItems(It.Is<IReadOnlyList<BaseItem>>(items => items.Count == 1 && items[0].Name == "first"),
            _folders[0], It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(1, _cache.Count);
        Restart();
        await ScheduledAsync();
        Assert.Equal(new[] { "first" }, _calls);
        var after = Assert.Single(_sync.Status.Snapshot());
        Assert.Equal(FederationSyncStatus.Done, after.State);
        Assert.Equal(before.LastSuccessUtc, after.LastSuccessUtc);
        Assert.Equal(before.LastAttemptUtc, after.LastAttemptUtc);
        Assert.Equal(before.LastTotal, after.LastTotal);
        Assert.False(_sync.Status.Running);
        Assert.True(_sync.LastSync!.Success);
        Assert.Equal(0, _sync.LastSync.ItemCount);
        Assert.Contains("skipped 1 fresh Flex", _sync.LastSync.Message);
        Assert.True(_cache.HoldsRemoteItem("Movies", "flex", _ids["first"]));
    }
}
