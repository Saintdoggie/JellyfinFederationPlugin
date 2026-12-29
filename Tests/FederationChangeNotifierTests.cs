using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

/// <summary>
/// Friends are told when this server's catalog changes, and a receiving
/// server syncs that friend soon after, at most once per spacing.
/// </summary>
[Collection("PluginInstance")]
public sealed class FederationChangeNotifierTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();

    public void Dispose() => _plugin.Dispose();

    [Fact]
    public async Task NewLocalMovieRechecksItsExistingCopyOnceEvenWithNoOutgoingShares()
    {
        _plugin.Configuration.EnableDedup = true;
        _plugin.Configuration.LibraryMappings = [
            new LibraryMapping { LocalLibraryName = "Movies", MediaType = "Movie", Enabled = true },
            new LibraryMapping { LocalLibraryName = "Disabled", MediaType = "Movie", Enabled = false }];
        var library = new Mock<ILibraryManager>();
        var factory = new Mock<IRemoteServerClientFactory>(MockBehavior.Strict);
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var providers = new Dictionary<string, string> { ["Imdb"] = "tt9912843" };
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Local film", ProviderIds = providers,
            Path = "/media/Local film.mkv", RunTimeTicks = TimeSpan.FromMinutes(12).Ticks };
        var dto = new MediaBrowser.Model.Dto.BaseItemDto
        {
            Id = Guid.NewGuid(), Name = movie.Name, RunTimeTicks = movie.RunTimeTicks, ProviderIds = providers
        };
        var copy = cache.UpsertByProviderId("Movies", "imdb", "tt9912843", dto, "a", dto.Id, 0, "Movie");
        cache.UpsertByProviderId("Disabled", "imdb", "tt9912843", dto, "a", dto.Id, 0, "Movie");
        var batches = new List<IReadOnlyCollection<LocalMovieChange>>();
        using var notifier = new FederationChangeNotifier(NullLogger<FederationChangeNotifier>.Instance,
            library.Object, factory.Object, new FederationPeerAccessService(library.Object))
        {
            LocalCatalog = cache,
            LocalMoviesReady = keys => { batches.Add(keys); return Task.FromResult<IReadOnlyList<LocalMovieChange>>([]); }
        };
        notifier.Record(movie, false);
        notifier.Record(movie, false);
        await notifier.FlushAsync(default);
        Assert.Equal(new LocalMovieChange(copy.Key, movie.Id), Assert.Single(Assert.Single(batches)));

        movie.Name = "Local film (Extended Cut)";
        notifier.Record(movie, false);
        movie.Name = "Local film";
        notifier.Record(movie, true);
        _plugin.Configuration.EnableDedup = false;
        notifier.Record(movie, false);
        await notifier.FlushAsync(default);
        Assert.Single(batches);
    }

    [Fact]
    public async Task ChangedTitle_TellsOnlyFriendsWhoCanSeeIt_RemovalTellsEveryone_FederatedItemsTellNoOne()
    {
        var movieLibrary = new CollectionFolder { Id = Guid.NewGuid() };
        var otherLibrary = new CollectionFolder { Id = Guid.NewGuid() };
        var movie = new Movie { Id = Guid.NewGuid(), Name = "New film" };
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(movie.Id)).Returns(movie);
        library.Setup(l => l.GetCollectionFolders(movie)).Returns(new List<Folder> { movieLibrary });

        var sees = new RemoteServer { Id = "sees", Name = "Sees", Url = "http://sees.local", ApiKey = "a", Enabled = true, Kind = ServerKind.Jellyfin, ShareAllLibraries = false, SharedLibraryFolderIds = new() { movieLibrary.Id.ToString("N") } };
        var other = new RemoteServer { Id = "other", Name = "Other", Url = "http://other.local", ApiKey = "b", Enabled = true, Kind = ServerKind.Jellyfin, ShareAllLibraries = false, SharedLibraryFolderIds = new() { otherLibrary.Id.ToString("N") } };
        _plugin.Configuration.RemoteServers.Add(sees);
        _plugin.Configuration.RemoteServers.Add(other);
        var notices = new Dictionary<string, int>();
        var factory = new Mock<IRemoteServerClientFactory>();
        foreach (var friend in new[] { sees, other })
        {
            var handler = new NoticeHandler(() => { lock (notices) { notices[friend.Id] = notices.GetValueOrDefault(friend.Id) + 1; } });
            factory.Setup(f => f.GetClient(It.Is<RemoteServer>(s => s.Id == friend.Id)))
                .Returns(new RemoteServerClient(friend, NullLogger.Instance, new HttpClient(handler) { BaseAddress = new Uri(friend.Url) }));
        }

        using var notifier = new FederationChangeNotifier(NullLogger<FederationChangeNotifier>.Instance, library.Object, factory.Object, new FederationPeerAccessService(library.Object))
        {
            QuietPeriod = TimeSpan.FromHours(1)
        };

        notifier.Record(movie, removed: false);
        Assert.Equal(1, await notifier.FlushAsync(CancellationToken.None));
        Assert.Equal(1, notices.GetValueOrDefault("sees"));
        Assert.Equal(0, notices.GetValueOrDefault("other"));

        notifier.Record(new Movie { Id = Guid.NewGuid() }, removed: true);
        Assert.Equal(2, await notifier.FlushAsync(CancellationToken.None));

        var federated = new Movie { Id = Guid.NewGuid(), ProviderIds = new() { ["FederationKey"] = "Movies/imdb:tt1" } };
        notifier.Record(federated, removed: false);
        notifier.Record(federated, removed: true);
        Assert.Equal(0, await notifier.FlushAsync(CancellationToken.None));
    }

    [Fact]
    public async Task BurstOfChanges_SendsOneNotice_AfterTheQuietPeriod()
    {
        var movie = new Movie { Id = Guid.NewGuid() };
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(It.IsAny<Guid>())).Returns(movie);
        var friend = new RemoteServer { Id = "f", Name = "F", Url = "http://f.local", ApiKey = "a", Enabled = true, Kind = ServerKind.Jellyfin, ShareAllLibraries = true };
        _plugin.Configuration.RemoteServers.Add(friend);
        var notices = 0;
        var factory = new Mock<IRemoteServerClientFactory>();
        factory.Setup(f => f.GetClient(It.IsAny<RemoteServer>()))
            .Returns(new RemoteServerClient(friend, NullLogger.Instance, new HttpClient(new NoticeHandler(() => Interlocked.Increment(ref notices))) { BaseAddress = new Uri(friend.Url) }));
        using var notifier = new FederationChangeNotifier(NullLogger<FederationChangeNotifier>.Instance, library.Object, factory.Object, new FederationPeerAccessService(library.Object))
        {
            QuietPeriod = TimeSpan.FromMilliseconds(200)
        };
        notifier.Start();

        for (var i = 0; i < 50; i++)
        {
            notifier.Record(new Movie { Id = Guid.NewGuid() }, removed: false);
        }

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref notices) == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        await Task.Delay(400);
        Assert.Equal(1, Volatile.Read(ref notices));
    }

    [Fact]
    public async Task Receiver_MergesNotices_AndWaitsOutARunningSync()
    {
        var sync = CreateSyncService();
        sync.NotifiedSyncSpacing = TimeSpan.Zero;
        sync.BusyRetryDelay = TimeSpan.FromMilliseconds(10);
        var calls = 0;
        var releaseBusy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sync.NotifiedSyncOverride = async (_, ct) =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                await releaseBusy.Task.WaitAsync(ct);
                return new SyncResult { Success = true, Message = "A sync is already in progress; skipped" };
            }

            if (call == 2) refreshed.TrySetResult();
            else nextRefresh.TrySetResult();
            return new SyncResult { Success = true, Message = "Refreshed 3 items from Friend" };
        };

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Assert.True(sync.OnFriendCatalogChanged("friend", stop.Token));
        Assert.False(sync.OnFriendCatalogChanged("friend", stop.Token));
        Assert.False(sync.OnFriendCatalogChanged("friend", stop.Token));
        releaseBusy.SetResult();
        await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, Volatile.Read(ref calls));

        // Each notice marks the catalog dirty even when a worker is finishing.
        // Submit exactly one change and observe its refresh, without polling
        // the mutating endpoint and perpetually scheduling another pass.
        sync.OnFriendCatalogChanged("friend", stop.Token);
        await nextRefresh.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task UrgentNoticeFlood_DoesNotContinuallyBypassSpacing()
    {
        using var stopping = new CancellationTokenSource();
        var sync = CreateSyncService();
        sync.NotifiedSyncSpacing = TimeSpan.FromHours(1);
        sync.UrgentNotifiedSyncSpacing = TimeSpan.FromHours(1);
        var calls = 0;
        var first = new TaskCompletionSource();
        sync.NotifiedSyncOverride = (_, _) =>
        {
            Interlocked.Increment(ref calls);
            first.TrySetResult();
            return Task.FromResult(new SyncResult { Success = true, Message = "Synced" });
        };

        Assert.True(sync.OnFriendCatalogChanged("friend", stopping.Token, urgent: true));
        await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (var i = 0; i < 10; i++)
        {
            sync.OnFriendCatalogChanged("friend", stopping.Token, urgent: true);
        }

        await Task.Delay(150);
        Assert.Equal(1, Volatile.Read(ref calls));
        stopping.Cancel();
    }

    [Fact]
    public async Task UrgentNoticeDuringRun_RefreshesLatestStateOnce()
    {
        using var stopping = new CancellationTokenSource();
        var sync = CreateSyncService();
        sync.NotifiedSyncSpacing = TimeSpan.FromHours(1);
        sync.UrgentNotifiedSyncSpacing = TimeSpan.Zero;
        var calls = 0;
        var first = new TaskCompletionSource();
        var second = new TaskCompletionSource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sync.NotifiedSyncOverride = async (_, ct) =>
        {
            var call = Interlocked.Increment(ref calls);
            if (call == 1)
            {
                // Stay "running" until every notice below has been posted; a
                // fixed delay let late notices land after this run and start a third.
                first.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            else if (call == 2)
            {
                second.TrySetResult();
            }

            return new SyncResult { Success = true, Message = "Synced" };
        };

        Assert.True(sync.OnFriendCatalogChanged("friend", stopping.Token, urgent: true));
        await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (var i = 0; i < 10; i++)
        {
            sync.OnFriendCatalogChanged("friend", stopping.Token, urgent: true);
        }

        release.TrySetResult();
        await second.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        Assert.Equal(2, Volatile.Read(ref calls));
        stopping.Cancel();
    }

    [Fact]
    public async Task OrdinaryChangesDuringImportGetOneTrailingPass()
    {
        using var stop = new CancellationTokenSource();
        var sync = CreateSyncService();
        sync.NotifiedSyncSpacing = TimeSpan.Zero;
        var calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var trailing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sync.NotifiedSyncOverride = async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                started.SetResult();
                await release.Task.WaitAsync(ct);
            }
            else trailing.TrySetResult();
            return new SyncResult { Success = true };
        };
        Assert.True(sync.OnFriendCatalogChanged("changed", stop.Token));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (var i = 0; i < 10; i++) Assert.False(sync.OnFriendCatalogChanged("changed", stop.Token));
        release.SetResult();
        await trailing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        stop.Cancel();
        Assert.Equal(2, calls);
    }

    private static FederationSyncService CreateSyncService()
    {
        var factory = new Mock<IRemoteServerClientFactory>();
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var lm = new Mock<ILibraryManager>();
        var bandwidth = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, factory.Object);
        var manager = new FederationLibraryManager(lm.Object, NullLogger<FederationLibraryManager>.Instance, factory.Object, cache, bandwidth, Mock.Of<MediaBrowser.Controller.Persistence.IMediaStreamRepository>());
        var persistence = new FederationItemPersistenceService(lm.Object, NullLogger<FederationItemPersistenceService>.Instance, manager, Mock.Of<MediaBrowser.Controller.Persistence.IItemPersistenceService>());
        return new FederationSyncService(NullLogger<FederationSyncService>.Instance, manager, factory.Object, cache, persistence, bandwidth, new Mock<IServiceProvider>().Object, new ExternalCatalogRegistry(Array.Empty<IExternalCatalogProvider>()));
    }

    [Fact]
    public async Task SilentFriendDoesNotDelayOtherNoticesAndHasABoundedWait()
    {
        var library = new Mock<ILibraryManager>();
        var factory = new Mock<IRemoteServerClientFactory>();
        var fast = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new SilentNotice();
        foreach (var name in new[] { "slow", "fast" })
        {
            var friend = new RemoteServer { Id = name, Name = name, Url = "http://" + name + ".invalid",
                ApiKey = "k", Enabled = true, Kind = ServerKind.Jellyfin, ShareAllLibraries = true };
            _plugin.Configuration.RemoteServers.Add(friend);
            HttpMessageHandler handler = name == "slow" ? slow : new NoticeHandler(() => fast.TrySetResult());
            factory.Setup(f => f.GetClient(friend)).Returns(new RemoteServerClient(friend, NullLogger.Instance,
                new HttpClient(handler) { BaseAddress = new Uri(friend.Url) }));
        }

        using var notifier = new FederationChangeNotifier(NullLogger<FederationChangeNotifier>.Instance,
            library.Object, factory.Object, new FederationPeerAccessService(library.Object))
            { NoticeTimeout = TimeSpan.FromMilliseconds(500) };
        notifier.Record(new Movie { Id = Guid.NewGuid() }, removed: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var sending = notifier.FlushAsync(timeout.Token);
        await fast.Task.WaitAsync(timeout.Token);
        Assert.False(slow.Stopped.Task.IsCompleted);
        Assert.Equal(1, await sending);
        Assert.True(slow.Stopped.Task.IsCompleted);
    }

    private sealed class SilentNotice : HttpMessageHandler
    {
        internal readonly TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { Stopped.TrySetResult(); }
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class NoticeHandler : HttpMessageHandler
    {
        private readonly Action _onNotice;

        public NoticeHandler(Action onNotice) => _onNotice = onNotice;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/Peer/CatalogChanged", StringComparison.Ordinal))
            {
                _onNotice();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
