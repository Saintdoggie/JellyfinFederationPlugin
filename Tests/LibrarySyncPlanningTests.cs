using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class LibrarySyncPlanningTests : IDisposable
{
    private readonly System.IO.DirectoryInfo _data = System.IO.Directory.CreateTempSubdirectory("fed-planning-");
    private readonly RealPluginInstance _plugin = new();
    private readonly Mock<IRemoteServerClientFactory> _factory = new();
    private readonly Mock<ILibraryManager> _library = new();
    private readonly FederationItemCache _cache = new(NullLogger<FederationItemCache>.Instance);
    private readonly List<BaseItem> _folders = new();
    private readonly FederationSyncService _sync;
    private readonly List<HttpClient> _clients = new();

    public LibrarySyncPlanningTests()
    {
        _cache.Initialize(System.IO.Path.Combine(_data.FullName, "catalog.json"));
        _plugin.Configuration.AutoProvisionLibraries = false;
        var root = new Mock<Folder>();
        root.SetupGet(f => f.Children).Returns(_folders);
        _library.Setup(l => l.GetUserRootFolder()).Returns(root.Object);
        _library.Setup(l => l.GetNewItemId(It.IsAny<string>(), It.IsAny<Type>())).Returns(() => Guid.NewGuid());
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(Array.Empty<BaseItem>());
        _factory.Setup(f => f.ProbeHttpsUpgradeAsync(It.IsAny<RemoteServer>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var monitor = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, _factory.Object);
        var manager = new FederationLibraryManager(_library.Object, NullLogger<FederationLibraryManager>.Instance, _factory.Object,
            _cache, monitor, Mock.Of<IMediaStreamRepository>());
        var persistence = new FederationItemPersistenceService(_library.Object, NullLogger<FederationItemPersistenceService>.Instance,
            manager, Mock.Of<IItemPersistenceService>());
        _sync = new FederationSyncService(NullLogger<FederationSyncService>.Instance, manager, _factory.Object,
            _cache, persistence, monitor, Mock.Of<IServiceProvider>(), new ExternalCatalogRegistry([]));
        _sync.RetryDelays = [];
    }

    public void Dispose()
    {
        foreach (var client in _clients) client.Dispose();
        _plugin.Dispose();
        _data.Delete(true);
    }

    private sealed class Peer(string block) : HttpMessageHandler
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly Guid Movie = Guid.NewGuid();
        internal int IndexRequests;
        internal int DetailRequests;
        internal bool Offline;
        internal Guid? SharedLibrary;
        internal int ConfigChecks;
        internal bool MissingLibraryList;
        internal bool MissingRules;

        internal async Task WaitAsync(CancellationToken token)
        {
            Started.TrySetResult();
            try { await Release.Task.WaitAsync(token); }
            finally { Stopped.TrySetResult(); }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var url = request.RequestUri!;
            var index = url.Query.Contains("index=true", StringComparison.Ordinal);
            if (index) Interlocked.Increment(ref IndexRequests);
            if (url.AbsolutePath.EndsWith("/" + block, StringComparison.Ordinal) || (index && block == "Index"))
                await WaitAsync(token);

            if (SharedLibrary.HasValue)
            {
                if (MissingRules && url.AbsolutePath.EndsWith("/UserRules", StringComparison.Ordinal))
                    return new(HttpStatusCode.NotFound);
                if (url.AbsolutePath.EndsWith("/Libraries", StringComparison.Ordinal))
                    return MissingLibraryList ? new(HttpStatusCode.ServiceUnavailable) : Ok(new { Items = new[] { new { Id = SharedLibrary, Name = "Library" } } });
                if (url.AbsolutePath.EndsWith("/Config", StringComparison.Ordinal))
                {
                    ConfigChecks++;
                    return new(HttpStatusCode.NotFound);
                }
                if (url.AbsolutePath.EndsWith("/Public", StringComparison.Ordinal))
                    return Ok(new { ServerName = "Alive", Version = "12.4.0", Id = Guid.NewGuid() });
            }
            if (Offline && index) return new(HttpStatusCode.ServiceUnavailable);
            if (url.AbsolutePath.EndsWith("/UserRules", StringComparison.Ordinal))
                return Ok(new { Rules = Array.Empty<object>() });
            if (index) return Ok(new { Items = new[] { new[] { Movie.ToString("N"), "same" } }, HasMore = false, NextCursor = 1 });
            if (url.Query.Contains("ids=", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref DetailRequests);
                return Ok(new { Items = new[] { new { Id = Movie, Name = "Movie", Type = "Movie" } }, HasMore = false, NextCursor = 1 });
            }
            return Ok(new { });
        }

        private static HttpResponseMessage Ok(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body, options: System.Text.Json.JsonSerializerOptions.Default) };
    }

    private RemoteServer AddPeer(Peer handler, string name, bool blockProbe = false)
    {
        var server = new RemoteServer { Id = Guid.NewGuid().ToString("N"), Enabled = true, Name = name,
            Url = "http://" + name + ".invalid", ApiKey = FederationTokenAuth.GenerateToken(), WanCapMode = WanCapMode.Off };
        var http = new HttpClient(handler) { BaseAddress = new Uri(server.Url) };
        _clients.Add(http);
        var client = new RemoteServerClient(server, NullLogger.Instance, http);
        _factory.Setup(f => f.GetClient(server)).Returns(client);
        if (blockProbe)
            _factory.Setup(f => f.ProbeHttpsUpgradeAsync(server, It.IsAny<CancellationToken>()))
                .Returns(async (RemoteServer _, CancellationToken ct) => { await handler.WaitAsync(ct); return false; });
        _plugin.Configuration.RemoteServers.Add(server);
        return server;
    }

    private void Map(string name, params RemoteServer[] servers)
    {
        var folder = new Mock<Folder> { CallBase = true };
        folder.Object.Name = name;
        folder.Object.Id = Guid.NewGuid();
        folder.SetupGet(f => f.Children).Returns(Array.Empty<BaseItem>());
        _folders.Add(folder.Object);
        var map = new LibraryMapping { LocalLibraryName = name, MediaType = "Movie" };
        foreach (var server in servers)
            map.RemoteLibrarySources.Add(new() { ServerId = server.Id, RemoteLibraryId = "library", RemoteLibraryName = name });
        _plugin.Configuration.LibraryMappings.Add(map);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnsavedCatalogIsVisibleInSyncHealthAndCanBeRetried(bool selected)
    {
        var peer = new Peer("none");
        var server = AddPeer(peer, "disk");
        Map("Movies", server);
        var block = System.IO.Directory.CreateDirectory(_cache.CacheFilePath + ".tmp");
        Task<SyncResult> Run() => selected ? _sync.SyncServerAsync(server.Id, default) : _sync.SyncAllAsync(default);
        var failed = await Run();
        Assert.False(failed.Success);
        Assert.False(_sync.LastSync!.Success);
        Assert.Contains("could not be saved", failed.Message);
        block.Delete();
        var retried = await Run();
        Assert.True(retried.Success, retried.Message);
        Assert.True(System.IO.File.Exists(_cache.CacheFilePath));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task AuthenticatedPeerRepliesTakePrecedenceOverHiddenAdminRoutes(bool noList, bool noRules)
    {
        var peer = new Peer("none") { SharedLibrary = Guid.NewGuid(), MissingLibraryList = noList, MissingRules = noRules };
        var server = AddPeer(peer, "hidden-admin");
        Map("Movies", server);
        _plugin.Configuration.LibraryMappings.Single().RemoteLibrarySources.Single().RemoteLibraryId = peer.SharedLibrary.Value.ToString("N");
        for (var i = 0; i < 3; i++)
        {
            var result = await _sync.SyncAllAsync(default);
            Assert.True(result.Success, result.Message);
            Assert.True(_cache.HoldsRemoteItem("Movies", server.Id, peer.Movie));
        }
        Assert.Equal(0, peer.ConfigChecks);
        Assert.Equal(3, peer.IndexRequests);
        Assert.Equal(1, peer.DetailRequests);
    }

    [Fact]
    public async Task MissingPluginCountsOncePerGroupAndReportsActualRemovalOutcome()
    {
        var peer = new Peer("none") { SharedLibrary = Guid.NewGuid(), MissingLibraryList = true, MissingRules = true };
        var server = AddPeer(peer, "missing");
        Map("Movies", server);
        _plugin.Configuration.LibraryMappings.Single().RemoteLibrarySources.Add(
            new() { ServerId = server.Id, RemoteLibraryId = "two", RemoteLibraryName = "Two" });
        _cache.UpsertRaw("Movies", server.Id, peer.Movie, new BaseItemDto { Id = peer.Movie, Name = "Old" }, 0, "Movie");
        for (int round = 0; round < 2; round++)
        {
            var result = await _sync.SyncAllAsync(default);
            Assert.False(result.Success);
            Assert.Equal(1, result.FailedSources);
            Assert.Equal(round == 0, _cache.HoldsRemoteItem("Movies", server.Id, peer.Movie));
            Assert.All(_sync.Status.Snapshot(), s =>
            {
                Assert.Equal(FederationSyncStatus.Failed, s.State);
                Assert.Contains(round == 0 ? "kept for another check" : "Removed 1 listing", s.Error);
            });
        }
        Assert.Equal(2, peer.ConfigChecks);
    }

    [Theory]
    [InlineData("Probe")]
    [InlineData("UserRules")]
    [InlineData("Libraries")]
    [InlineData("Index")]
    public async Task HealthyLibraryFinishesBeforeStalledFriendAndFailedLibraryIsKept(string stage)
    {
        var slow = new Peer(stage) { Offline = true };
        var fast = new Peer("none");
        var a = AddPeer(slow, "slow", stage == "Probe");
        var b = AddPeer(fast, "fast");
        Map("First", a);
        Map("Second", b);
        _cache.UpsertRaw("First", a.Id, slow.Movie, new BaseItemDto { Id = slow.Movie, Name = "Kept", Type = BaseItemKind.Movie }, 0, "Movie");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var run = _sync.SyncAllAsync(stop.Token);
        try
        {
            await slow.Started.Task.WaitAsync(stop.Token);
            while (!_sync.Status.Snapshot().Any(s => s.ServerId == b.Id && s.State == FederationSyncStatus.Done))
            {
                var state = _sync.Status.Snapshot().Single(s => s.ServerId == b.Id);
                Assert.False(state.State == FederationSyncStatus.Failed || run.IsCompleted,
                    $"Healthy mapping state {state.State}: {state.Error}, index calls {fast.IndexRequests}, details {fast.DetailRequests}");
                await Task.Delay(10, stop.Token);
            }
            Assert.False(run.IsCompleted);
            Assert.True(_cache.HoldsRemoteItem("Second", b.Id, fast.Movie));
            Assert.True(_cache.HoldsRemoteItem("First", a.Id, slow.Movie));
        }
        finally { slow.Release.TrySetResult(); }
        var result = await run;
        Assert.False(result.Success);
        Assert.Equal(1, result.FailedSources);
        Assert.True(_cache.HoldsRemoteItem("First", a.Id, slow.Movie));
        Assert.Equal(1, fast.IndexRequests);
        Assert.Equal(1, fast.DetailRequests);
    }

    [Fact]
    public async Task SharedDestinationWaitsForAllContributorsAndDoesNotRepeatPlanning()
    {
        var slow = new Peer("Index");
        var fast = new Peer("none");
        var a = AddPeer(slow, "slow");
        var b = AddPeer(fast, "fast");
        Map("Movies", b, a);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = _sync.SyncAllAsync(stop.Token);
        try
        {
            await slow.Started.Task.WaitAsync(stop.Token);
            while (!_sync.Status.Snapshot().Any(s => s.ServerId == b.Id && s.State == FederationSyncStatus.Ready))
                await Task.Delay(10, stop.Token);
            Assert.Equal(0, fast.DetailRequests);
            Assert.Equal(0, _cache.Count);
        }
        finally { slow.Release.TrySetResult(); }
        Assert.True((await run).Success);
        Assert.Equal(1, fast.IndexRequests);
        Assert.Equal(1, slow.IndexRequests);
        Assert.Equal(2, _cache.Count);
    }

    [Fact]
    public async Task CancellationDrainsOutstandingChecksAndNextRunCanStart()
    {
        var slow = new Peer("Index");
        var server = AddPeer(slow, "slow");
        Map("Movies", server);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = _sync.SyncAllAsync(stop.Token);
        await slow.Started.Task.WaitAsync(stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(slow.Stopped.Task.IsCompleted);
        Assert.False(_sync.Status.Running);
        slow.Release.TrySetResult();
        Assert.True((await _sync.SyncAllAsync()).Success);
    }

    [Fact]
    public async Task NewerRulePushWinsWhileTheOldRuleResponseIsInFlight()
    {
        var slow = new Peer("UserRules");
        var server = AddPeer(slow, "slow");
        Map("Movies", server);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = _sync.SyncAllAsync(stop.Token);
        await slow.Started.Task.WaitAsync(stop.Token);
        server.FriendUserAccessRules = [new RemoteUserAccessRule { RemoteUserId = "later" }];
        slow.Release.TrySetResult();
        Assert.True((await run).Success);
        Assert.Equal("later", Assert.Single(server.FriendUserAccessRules).RemoteUserId);
    }

    [Fact]
    public void RunSnapshotSeparatesSelectedRetryFromOtherLibraries()
    {
        var status = new FederationSyncStatus();
        var one = new LibrarySyncState { Key = "one" };
        var two = new LibrarySyncState { Key = "two" };
        status.BeginRun([one, two], true);
        status.Fail("one", "Offline");
        status.Succeed("two");
        status.EndRun();
        var old = status.ReadRun();
        Assert.True(status.TryMarkPending());
        var scheduled = status.ReadRun();
        Assert.NotNull(scheduled.RunId);
        Assert.NotEqual(old.RunId, scheduled.RunId);
        Assert.Null(scheduled.FinishedUtc);
        status.BeginRun([two], false);
        var current = status.ReadRun();
        Assert.Equal(scheduled.RunId, current.RunId);
        Assert.Equal("two", Assert.Single(current.Libraries.Where(l => l.RunId == current.RunId)).Key);
        status.Succeed("two");
        status.EndRun();
        var final = status.ReadRun();
        Assert.Equal(current.RunId, final.RunId);
        Assert.NotNull(final.FinishedUtc);
        Assert.Equal(FederationSyncStatus.Waiting, current.Libraries.Single(l => l.Key == "two").State);
        Assert.Equal(FederationSyncStatus.Failed, final.Libraries.Single(l => l.Key == "one").State);
    }
}
