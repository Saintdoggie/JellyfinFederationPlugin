using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Persistence;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class WatchProgressTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly string _folder = Directory.CreateTempSubdirectory("fed-progress-").FullName;
    private readonly Mock<ILibraryManager> _library = new();
    private readonly Mock<IUserManager> _users = new();
    private readonly Mock<IUserDataManager> _data = new();
    private readonly Dictionary<(Guid User, Guid Item), UserItemData> _states = new();
    private readonly List<BaseItem> _items = new();
    private readonly FederationItemCache _cache = new(NullLogger<FederationItemCache>.Instance);
    private readonly RemoteServer _peer = new() { Id = "peer", Enabled = true };
    private readonly User _one = Viewer("First"), _two = Viewer("Second");
    private readonly Movie _local = MovieCopy(), _friend = MovieCopy();
    private readonly DateTime _yesterday = DateTime.UtcNow.AddDays(-1);
    private readonly FederatedCacheEntry _entry;
    private string Journal => Path.Combine(_folder, "progress.json");
    private int _writes;

    private static User Viewer(string name)
    {
        var user = new User(name, "auth", "reset") { Id = Guid.NewGuid() };
        user.AddDefaultPermissions();
        user.SetPermission(PermissionKind.EnableMediaPlayback, true);
        return user;
    }

    private static Movie MovieCopy() => new() { Name = "Synthetic Movie", ProviderIds = new() { ["Tmdb"] = "12" },
        Id = Guid.NewGuid(), RunTimeTicks = TimeSpan.FromMinutes(90).Ticks };

    public WatchProgressTests()
    {
        _plugin.Configuration.RemoteServers = new() { _peer };
        _plugin.Configuration.LibraryMappings = new() { new LibraryMapping { LocalLibraryName = "Movies", RemoteLibrarySources = new()
            { new RemoteLibrarySource { ServerId = _peer.Id, RemoteLibraryId = "films" } } } };
        _entry = _cache.UpsertByProviderId("Movies", "Tmdb", "12", new BaseItemDto { Name = _friend.Name,
            ProviderIds = new() { ["Tmdb"] = "12" }, RunTimeTicks = _friend.RunTimeTicks }, _peer.Id, Guid.NewGuid(), 0, "Movie");
        _friend.ProviderIds["FederationKey"] = _entry.Key;
        _items.Add(_local);
        var viewers = new[] { _one, _two };
        _users.Setup(u => u.GetUsers()).Returns(viewers);
        _users.Setup(u => u.GetUserById(It.IsAny<Guid>())).Returns((Guid id) => viewers.SingleOrDefault(x => x.Id == id));
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(() => _items.ToList());
        _library.Setup(l => l.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => _items.SingleOrDefault(x => x.Id == id));
        _library.Setup(l => l.GetItemById<BaseItem>(It.IsAny<Guid>(), It.IsAny<User>()))
            .Returns((Guid id, User _) => _items.SingleOrDefault(x => x.Id == id));
        _data.Setup(d => d.GetUserData(It.IsAny<User>(), It.IsAny<BaseItem>())).Returns((User u, BaseItem i) => State(u, i));
        _data.Setup(d => d.GetUserDataBatch(It.IsAny<IReadOnlyList<BaseItem>>(), It.IsAny<User>()))
            .Returns((IReadOnlyList<BaseItem> items, User u) => items.ToDictionary(i => i.Id, i => State(u, i)));
        _data.Setup(d => d.SaveUserData(It.IsAny<User>(), It.IsAny<BaseItem>(), It.IsAny<UserItemData>(),
            It.IsAny<UserDataSaveReason>(), It.IsAny<CancellationToken>()))
            .Callback((User u, BaseItem item, UserItemData data, UserDataSaveReason reason, CancellationToken _) =>
            {
                _states[(u.Id, item.Id)] = data;
                _writes++;
                _data.Raise(d => d.UserDataSaved += null, new UserDataSaveEventArgs { Item = item, UserId = u.Id, UserData = data, SaveReason = reason });
            });
    }

    private UserItemData State(User user, BaseItem item)
    {
        if (!_states.TryGetValue((user.Id, item.Id), out var data))
            _states[(user.Id, item.Id)] = data = new UserItemData { Key = item.Id.ToString("N") };
        return data;
    }

    private WatchProgressService Service() => new(_library.Object, _users.Object, _data.Object, _cache,
        NullLogger<WatchProgressService>.Instance, Journal);

    [Fact]
    public void TitleIndexDeduplicatesProvidersMovesRowsAndRollsBackFailedCommits()
    {
        var journal = new WatchProgressJournal(Journal);
        var ids = new WatchProviders("12", null, "tt0123456");
        var newer = new WatchProviders("13", null, null);
        var row = new WatchRecord(_one.Id, _local.Id, true, new(ids, TimeSpan.TicksPerHour, ""),
            new(false, 101, 1, _yesterday), _yesterday, false);
        journal.Put(row);
        Assert.Equal(row, Assert.Single(journal.RelatedRows(ids)));
        journal.Put(row with { User = _two.Id });
        Assert.Equal(2, journal.RelatedRows(ids).Count());
        var next = row with { Identity = row.Identity with { Ids = newer } };
        journal.Put(next);
        Assert.Empty(journal.RelatedRows(ids, _one.Id));
        Assert.Equal(next, Assert.Single(journal.RelatedRows(newer)));
        Assert.Equal(_two.Id, Assert.Single(journal.RelatedRows(ids)).User);
        Directory.CreateDirectory(Journal);
        Assert.ThrowsAny<Exception>(() => journal.Commit([(next, row)]));
        Assert.Equal(next, Assert.Single(journal.RelatedRows(newer)));
        Assert.Empty(journal.RelatedRows(ids, _one.Id));
        Directory.Delete(Journal);
        journal.Flush();
        Assert.Equal(next, Assert.Single(new WatchProgressJournal(Journal).RelatedRows(newer)));
    }

    [Fact]
    public void RecreatedCopyAfterRestartRestoresEachViewerNotTheirPreferences()
    {
        var first = State(_one, _local);
        first.PlaybackPositionTicks = 123456789;
        first.LastPlayedDate = _yesterday;
        first.AudioStreamIndex = 5;
        var second = State(_two, _local);
        second.Played = true;
        second.PlayCount = 2;
        second.LastPlayedDate = _yesterday;
        using (var progress = Service()) Assert.True(progress.Checkpoint([_local], default));
        Assert.DoesNotContain(_local.Name, File.ReadAllText(Journal));
        _items.Clear();
        using var restarted = Service();
        restarted.Recover(default);
        Assert.Equal(0, _writes);
        _items.Add(_friend);
        State(_one, _friend).IsFavorite = true;
        State(_one, _friend).Rating = 6;
        restarted.Recover(default);
        var resumed = State(_one, _friend);
        Assert.True(resumed.IsFavorite);
        Assert.Equal(6, resumed.Rating);
        Assert.Equal(_friend.Id.ToString("N"), resumed.Key);
        Assert.Null(resumed.AudioStreamIndex);
        Assert.Equal(first.PlaybackPositionTicks, resumed.PlaybackPositionTicks);
        Assert.Equal(_yesterday, resumed.LastPlayedDate);
        Assert.False(resumed.Played);
        Assert.True(State(_two, _friend).Played);
        Assert.Equal(2, State(_two, _friend).PlayCount);
        Assert.Equal(0, State(_two, _friend).PlaybackPositionTicks);
        restarted.Recover(default);
        Assert.Equal(2, _writes);
    }

    private void Save(User user, BaseItem item, UserDataSaveReason reason, bool played = false, long position = 0)
    {
        var data = new UserItemData { Key = item.Id.ToString("N"), Played = played, PlaybackPositionTicks = position,
            LastPlayedDate = played || position != 0 ? DateTime.UtcNow : null, PlayCount = played ? 1 : 0 };
        _states[(user.Id, item.Id)] = data;
        _data.Raise(d => d.UserDataSaved += null, new UserDataSaveEventArgs
            { Item = item, UserId = user.Id, UserData = data, SaveReason = reason });
    }

    [Fact]
    public async System.Threading.Tasks.Task LaterUnwatchSurvivesOutageRestartAndStaleRecaptureThenReplayCanMoveBackwards()
    {
        _items.Add(_friend);
        State(_one, _local).Played = true;
        State(_one, _local).LastPlayedDate = _yesterday;
        using (var progress = Service())
        {
            await progress.StartAsync(default);
            Assert.True(progress.Checkpoint([_local], default));
            progress.Recover(default);
            Assert.True(State(_one, _friend).Played);
            Save(_one, _friend, UserDataSaveReason.TogglePlayed);
            _items.Remove(_friend);
            Assert.True(progress.Checkpoint([_local], default));
            await progress.StopAsync(default);
        }

        using var restarted = Service();
        await restarted.StartAsync(default);
        restarted.Recover(default);
        Assert.False(State(_one, _local).Played);
        Assert.Null(State(_one, _local).LastPlayedDate);
        _items.Add(_friend);
        restarted.Recover(default);
        Assert.False(State(_one, _friend).Played);
        Save(_one, _local, UserDataSaveReason.PlaybackFinished, position: 999);
        restarted.Recover(default);
        Assert.Equal(999, State(_one, _friend).PlaybackPositionTicks);
        Save(_one, _friend, UserDataSaveReason.PlaybackProgress, position: 111);
        restarted.Recover(default);
        Assert.Equal(111, State(_one, _local).PlaybackPositionTicks);
        await restarted.StopAsync(default);
    }

    [Fact]
    public async System.Threading.Tasks.Task UserActivityWhileRestoringDefeatsTheSnapshotEvenWithoutALastPlayedDate()
    {
        using var progress = Service();
        await progress.StartAsync(default);
        State(_one, _local).PlaybackPositionTicks = 900;
        State(_one, _local).LastPlayedDate = _yesterday;
        Assert.True(progress.Checkpoint([_local], default));
        _items.Clear();
        _items.Add(_friend);
        var fired = false;
        _data.Setup(d => d.GetUserData(_one, _friend)).Returns(() =>
        {
            var before = State(_one, _friend);
            if (!fired)
            {
                fired = true;
                Save(_one, _friend, UserDataSaveReason.TogglePlayed);
            }
            return before;
        });
        progress.Recover(default);
        progress.Recover(default);
        Assert.True(fired);
        Assert.Equal(0, _writes);
        await progress.StopAsync(default);
    }

    [Fact]
    public void DeniedAndMixedCutCopiesWaitUntilAuthorizedAndUnambiguous()
    {
        using var progress = Service();
        State(_one, _local).PlaybackPositionTicks = 42;
        State(_one, _local).LastPlayedDate = _yesterday;
        Assert.True(progress.Checkpoint([_local], default));
        _items.Clear();
        _items.Add(_friend);
        _peer.FriendUserAccessRules.Add(new() { RemoteUserId = _one.Id.ToString(), Mode = RemoteUserAccessMode.Blocked });
        progress.Recover(default);
        _peer.FriendUserAccessRules.Clear();
        _peer.Enabled = false;
        progress.Recover(default);
        _peer.Enabled = true;
        _entry.Sources[0].TimelineName = "Synthetic Movie - Workprint";
        progress.Recover(default);
        _entry.Sources[0].TimelineName = _friend.Name;
        _entry.Sources[0].RunTimeTicks = null;
        progress.Recover(default);
        _entry.Sources[0].RunTimeTicks = _friend.RunTimeTicks;
        _entry.Metadata.ProviderIds!["Tmdb"] = "321";
        progress.Recover(default);
        Assert.Equal(0, _writes);
        _entry.Metadata.ProviderIds["Tmdb"] = "12";
        progress.Recover(default);
        Assert.Equal(42, State(_one, _friend).PlaybackPositionTicks);
    }

    [Fact]
    public void RestoringRechecksNewerTargetActivityAndPermissionAfterReading()
    {
        using var progress = Service();
        State(_one, _local).PlaybackPositionTicks = 42;
        State(_two, _local).Played = true;
        Assert.True(progress.Checkpoint([_local], default));
        _items.Clear();
        _items.Add(_friend);
        var first = false;
        _data.Setup(d => d.GetUserData(_one, _friend)).Returns(() =>
        {
            if (!first)
            {
                first = true;
                State(_one, _friend).LastPlayedDate = DateTime.UtcNow;
                State(_one, _friend).PlaybackPositionTicks = 12;
                return new UserItemData { Key = "before" };
            }
            return State(_one, _friend);
        });
        _data.Setup(d => d.GetUserData(_two, _friend)).Returns(() =>
        {
            _peer.FriendUserAccessRules.Add(new() { RemoteUserId = _two.Id.ToString(), Mode = RemoteUserAccessMode.Blocked });
            return State(_two, _friend);
        });
        progress.Recover(default);
        Assert.True(first);
        Assert.Equal(0, _writes);
        Assert.Equal(12, State(_one, _friend).PlaybackPositionTicks);
    }

    [Fact]
    public void OneBadWriteDoesNotStarveOtherViewersOrLoseTheRetry()
    {
        using var progress = Service();
        State(_one, _local).Played = true;
        State(_two, _local).PlaybackPositionTicks = 567;
        Assert.True(progress.Checkpoint([_local], default));
        _items.Clear();
        _items.Add(_friend);
        var fail = true;
        _data.Setup(d => d.SaveUserData(_one, _friend, It.IsAny<UserItemData>(), UserDataSaveReason.Import, It.IsAny<CancellationToken>()))
            .Callback((User u, BaseItem i, UserItemData s, UserDataSaveReason _, CancellationToken _) =>
            {
                if (fail) throw new IOException();
                _states[(u.Id, i.Id)] = s;
            });
        progress.Recover(default);
        Assert.Equal(567, State(_two, _friend).PlaybackPositionTicks);
        Assert.False(State(_one, _friend).Played);
        fail = false;
        progress.Recover(default);
        Assert.True(State(_one, _friend).Played);
    }

    private (FederationItemPersistenceService Persistence, FederationSyncService Sync, FederationLibraryManager Manager) Pipeline(WatchProgressService progress, MediaBrowser.Controller.Session.ISessionManager? sessions = null)
    {
        var root = new Mock<Folder>();
        var folder = new Mock<Folder> { CallBase = true };
        folder.Object.Name = "Movies";
        folder.Object.Id = Guid.NewGuid();
        folder.SetupGet(f => f.Children).Returns(() => _items.ToArray());
        root.SetupGet(f => f.Children).Returns(new BaseItem[] { folder.Object });
        _library.Setup(l => l.GetUserRootFolder()).Returns(root.Object);
        _library.Setup(l => l.GetNewItemId(It.IsAny<string>(), It.IsAny<Type>())).Returns(_friend.Id);
        var factory = Mock.Of<IRemoteServerClientFactory>();
        var monitor = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, factory);
        var manager = new FederationLibraryManager(_library.Object, NullLogger<FederationLibraryManager>.Instance,
            factory, _cache, monitor, Mock.Of<IMediaStreamRepository>());
        var persistence = new FederationItemPersistenceService(_library.Object, NullLogger<FederationItemPersistenceService>.Instance,
            manager, Mock.Of<IItemPersistenceService>(), progress: progress, sessions: sessions);
        var sync = new FederationSyncService(NullLogger<FederationSyncService>.Instance, manager, factory, _cache,
            persistence, monitor, Mock.Of<IServiceProvider>(), new ExternalCatalogRegistry([]));
        return (persistence, sync, manager);
    }

    [Fact]
    public async Task FailedCheckpointBlocksFullResyncBeforeCacheClearOrDeletion()
    {
        using var progress = Service();
        var (persistence, sync, _) = Pipeline(progress);
        _items.Clear();
        _items.Add(_friend);
        State(_one, _friend).Played = true;
        File.WriteAllText(Journal, "broken");
        var mapping = _plugin.Configuration.LibraryMappings.Single();
        var rebuilt = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.ClearLibraryForResyncAsync(mapping,
            _ => { rebuilt = true; return Task.CompletedTask; }, default));
        Assert.NotNull(_cache.GetEntryByKey(_entry.Key));
        Assert.False(rebuilt);
        Assert.False(await persistence.TryReconcileMappingAsync(mapping, default, false, false, true));
        _library.Verify(l => l.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
        Assert.Equal("broken", File.ReadAllText(Journal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalScanDefersActiveMovieAndNeverReconcilesTheWholeLibrary(bool changeCut)
    {
        using var progress = Service();
        var sessions = new Mock<MediaBrowser.Controller.Session.ISessionManager>();
        var session = new MediaBrowser.Controller.Session.SessionInfo(sessions.Object, NullLogger.Instance)
            { UserId = _one.Id, NowPlayingItem = new BaseItemDto { Id = _friend.Id } };
        sessions.SetupGet(s => s.Sessions).Returns(new[] { session });
        var (_, sync, _) = Pipeline(progress, sessions.Object);
        _plugin.Configuration.EnableDedup = true;
        _plugin.Configuration.DedupProviderIds = ["Tmdb"];
        _local.Path = Path.Combine(_folder, "movie.mkv");
        _items.Add(_friend);
        State(_one, _friend).PlaybackPositionTicks = 456;
        var pending = await sync.RecheckLocalMoviesAsync([new(_entry.Key, _local.Id)], default);
        Assert.Single(pending);
        _library.Verify(l => l.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
        session.NowPlayingItem = null;
        if (changeCut) _local.Name = "Synthetic Movie (Extended Cut)";
        else State(_one, _friend).PlaybackPositionTicks = 789;
        _library.Setup(l => l.DeleteItem(_friend, It.Is<DeleteOptions>(o => !o.DeleteFileLocation))).Callback(() =>
        {
            Assert.True(File.Exists(Journal));
            _items.Remove(_friend);
        });
        Assert.Empty(await sync.RecheckLocalMoviesAsync(pending, default));
        _library.Verify(l => l.GetUserRootFolder(), Times.Never);
        _library.Verify(l => l.GetItemList(It.IsAny<InternalItemsQuery>()), Times.Never);
        _library.Verify(l => l.DeleteItem(_friend, It.Is<DeleteOptions>(o => !o.DeleteFileLocation)), changeCut ? Times.Never : Times.Once);
        _library.Verify(l => l.DeleteItem(_local, It.IsAny<DeleteOptions>()), Times.Never);
        if (!changeCut)
        {
            progress.Recover(default);
            Assert.Equal(789, State(_one, _local).PlaybackPositionTicks);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PlaybackStartingDuringCheckpointDefersOnlyDuplicates(bool removeForAccess)
    {
        using var progress = Service();
        var sessions = new Mock<MediaBrowser.Controller.Session.ISessionManager>();
        var session = new MediaBrowser.Controller.Session.SessionInfo(sessions.Object, NullLogger.Instance) { UserId = _one.Id };
        sessions.SetupGet(s => s.Sessions).Returns(new[] { session });
        var (persistence, _, _) = Pipeline(progress, sessions.Object);
        _plugin.Configuration.EnableDedup = true;
        _plugin.Configuration.DedupProviderIds = ["Tmdb"];
        _local.Path = Path.Combine(_folder, "movie.mkv");
        _items.Add(_friend);
        if (removeForAccess) _plugin.Configuration.HiddenFederatedItemIds.Add(_entry.Key);
        _data.Setup(d => d.GetUserDataBatch(It.IsAny<IReadOnlyList<BaseItem>>(), It.IsAny<User>()))
            .Returns((IReadOnlyList<BaseItem> items, User u) =>
            {
                session.NowPlayingItem = new BaseItemDto { Id = _friend.Id };
                return items.ToDictionary(i => i.Id, i => State(u, i));
            });
        var previous = BaseItem.MediaSourceManager;
        try
        {
            var streams = new Mock<IMediaSourceManager>();
            streams.Setup(m => m.GetMediaStreams(It.IsAny<Guid>())).Returns(Array.Empty<MediaStream>());
            BaseItem.MediaSourceManager = streams.Object;
            Assert.True(await persistence.TryReconcileMappingAsync(_plugin.Configuration.LibraryMappings.Single(), default, false, false, false));
        }
        finally { BaseItem.MediaSourceManager = previous; }
        Assert.NotNull(session.NowPlayingItem);
        _library.Verify(l => l.DeleteItem(_friend, It.Is<DeleteOptions>(o => !o.DeleteFileLocation)),
            removeForAccess ? Times.Once : Times.Never);
    }

    [Fact]
    public async Task ReconcileCheckpointsBeforeDeleteAndReplaysToNewLocalCopy()
    {
        using var progress = Service();
        var (persistence, _, _) = Pipeline(progress);
        _items.Add(_friend);
        State(_one, _friend).PlaybackPositionTicks = 42;
        var savedBeforeDeletion = false;
        _library.Setup(l => l.DeleteItem(_friend, It.Is<DeleteOptions>(o => !o.DeleteFileLocation))).Callback(() =>
        {
            savedBeforeDeletion = File.Exists(Journal);
            _items.Remove(_friend);
            _states.Clear();
        });
        _cache.ClearMapping("Movies");
        Assert.True(await persistence.TryReconcileMappingAsync(_plugin.Configuration.LibraryMappings.Single(), default, false, false, false));
        Assert.True(savedBeforeDeletion);
        using var restarted = Service();
        restarted.Recover(default);
        Assert.Equal(42, State(_one, _local).PlaybackPositionTicks);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("changed-cut")]
    [InlineData("disabled")]
    [InlineData("failed-read")]
    [InlineData("invalid-position")]
    [InlineData("missing-folder")]
    [InlineData("failed-write")]
    [InlineData("revoked")]
    public async Task FreeUpSpaceCheckpointsBeforeApprovedDeleteAndOnlyAddsTheMatchingTitle(string scenario)
    {
        using var progress = Service();
        var (persistence, _, manager) = Pipeline(progress);
        var streams = new Mock<IMediaSourceManager>();
        streams.Setup(m => m.GetMediaStreams(It.IsAny<MediaStreamQuery>())).Returns(new[] { new MediaStream { Type = MediaStreamType.Video, Height = 720 } });
        _entry.UpdateFromRemote(new BaseItemDto { Name = _friend.Name, ProviderIds = new() { ["Tmdb"] = "12" },
            RunTimeTicks = _friend.RunTimeTicks, MediaStreams = [new MediaStream { Type = MediaStreamType.Video, Height = 1080 }] },
            _peer.Id, _entry.Sources[0].RemoteItemId, 0);
        var advisor = new FederationQualityAdvisorService(_library.Object, manager, NullLogger<FederationQualityAdvisorService>.Instance,
            progress, persistence);
        _plugin.Configuration.EnableDedup = true;
        _plugin.Configuration.PreferHigherQualityRemotes = scenario != "disabled";
        _plugin.Configuration.DedupProviderIds = new() { "Tmdb" };
        _local.Path = Path.Combine(_folder, "Synthetic Movie.mkv");
        File.WriteAllBytes(_local.Path, [1, 2]);
        State(_one, _local).PlaybackPositionTicks = 987;
        var stale = MovieCopy();
        stale.ProviderIds = new() { ["FederationKey"] = "old", ["Tmdb"] = "996" };
        _items.Add(stale);
        if (scenario == "changed-cut") _entry.Sources[0].TimelineName = "Sample alternate ending";
        if (scenario == "invalid-position") State(_one, _local).PlaybackPositionTicks = _local.RunTimeTicks!.Value + 1;
        if (scenario == "missing-folder")
        {
            var empty = new Mock<Folder>();
            empty.SetupGet(f => f.Children).Returns(Array.Empty<BaseItem>());
            _library.Setup(l => l.GetUserRootFolder()).Returns(empty.Object);
        }
        if (scenario == "failed-write") Directory.CreateDirectory(Journal);
        if (scenario == "failed-read") _data.Setup(d => d.GetUserDataBatch(It.IsAny<IReadOnlyList<BaseItem>>(), _two)).Throws<IOException>();
        if (scenario == "revoked") _data.Setup(d => d.GetUserDataBatch(It.IsAny<IReadOnlyList<BaseItem>>(), _two))
            .Returns(() => { _peer.Enabled = false; return new(); });
        var saved = false;
        _library.Setup(l => l.DeleteItem(_local, It.Is<DeleteOptions>(o => o.DeleteFileLocation))).Callback(() =>
        {
            saved = File.Exists(Journal);
            _states.Clear();
            _items.Remove(_local);
        });
        _library.Setup(l => l.CreateItems(It.IsAny<IReadOnlyList<BaseItem>>(), It.IsAny<BaseItem>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyList<BaseItem> added, BaseItem _, CancellationToken _) => _items.AddRange(added));
        var previous = BaseItem.MediaSourceManager;
        QualityCleanupBatchResult result;
        try
        {
            BaseItem.MediaSourceManager = streams.Object;
            result = await advisor.RemoveLocalCopiesAsync([_local.Id.ToString()], default);
        }
        finally { BaseItem.MediaSourceManager = previous; }
        var expected = scenario == "success";
        Assert.Equal(expected, Assert.Single(result.Items).Success);
        Assert.Equal(expected, saved);
        _library.Verify(l => l.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), expected ? Times.Once : Times.Never);
        if (expected)
        {
            Assert.Contains(_items, i => i.Id == _friend.Id && FederationLibraryManager.GetFederationKey(i) == _entry.Key);
            progress.Recover(default);
            Assert.Equal(987, State(_one, _friend).PlaybackPositionTicks);
        }
    }

    [Fact]
    public async Task DefaultLowercaseDedupAndExplicitResetsSurviveBeforeFirstRebuild()
    {
        using var progress = Service();
        _cache.ClearMapping("Movies");
        var entry = _cache.UpsertByProviderId("Movies", "tmdb", "12", new BaseItemDto { Name = _friend.Name,
            ProviderIds = new() { ["Tmdb"] = "12" }, RunTimeTicks = _friend.RunTimeTicks }, _peer.Id, Guid.NewGuid(), 0, "Movie");
        _friend.ProviderIds["FederationKey"] = entry.Key;
        await progress.StartAsync(default);
        Save(_one, _local, UserDataSaveReason.TogglePlayed);
        _items.Remove(_local);
        _items.Add(_friend);
        State(_one, _friend).Played = true;
        State(_one, _friend).LastPlayedDate = _yesterday;
        progress.Recover(default);
        Assert.False(State(_one, _friend).Played);
        await progress.StopAsync(default);
    }

    [Fact]
    public void MixedSourceTimelineCannotBecomeEvidenceForALocalResume()
    {
        _items.Add(_friend);
        State(_one, _friend).PlaybackPositionTicks = 42;
        _entry.Sources[0].TimelineName = "Extended";
        using var progress = Service();
        Assert.True(progress.Checkpoint([_friend], default));
        _items.Remove(_friend);
        progress.Recover(default);
        Assert.Equal(0, _writes);
    }

    [Fact]
    public async Task AResetRacingTheCheckpointBatchBeatsItsStaleReturnValue()
    {
        using var progress = Service();
        await progress.StartAsync(default);
        State(_one, _local).Played = true;
        State(_one, _local).LastPlayedDate = _yesterday;
        _data.Setup(d => d.GetUserDataBatch(It.IsAny<IReadOnlyList<BaseItem>>(), _one)).Returns(() =>
        {
            var stale = State(_one, _local);
            Save(_one, _local, UserDataSaveReason.TogglePlayed);
            return new() { [_local.Id] = stale };
        });
        Assert.True(progress.Checkpoint([_local], default));
        _items.Clear();
        _items.Add(_friend);
        progress.Recover(default);
        Assert.False(State(_one, _friend).Played);
        Assert.Equal(0, _writes);
        await progress.StopAsync(default);
    }

    [Fact]
    public async Task AManualUnwatchOverridesTheEarlierImportedUndatedPlayedFlag()
    {
        using var progress = Service();
        await progress.StartAsync(default);
        _items.Add(_friend);
        State(_one, _local).Played = true;
        Assert.True(progress.Checkpoint([_local], default));
        progress.Recover(default);
        Assert.True(State(_one, _friend).Played);
        Save(_one, _local, UserDataSaveReason.TogglePlayed);
        progress.Recover(default);
        Assert.False(State(_one, _friend).Played);
        await progress.StopAsync(default);
    }

    [Fact]
    public async Task FullResyncRestoresSameGuidAfterOfflineAndRestartWithoutAUserDataRow()
    {
        _items.Clear();
        _items.Add(_friend);
        _cache.Initialize(Path.Combine(_folder, "cache.json"));
        State(_one, _friend).PlaybackPositionTicks = 211;
        using var progress = Service();
        var (persistence, sync, _) = Pipeline(progress);
        _library.Setup(l => l.DeleteItem(_friend, It.IsAny<DeleteOptions>())).Callback(() =>
        {
            _items.Clear();
            _states.Clear();
        });
        var mapping = _plugin.Configuration.LibraryMappings.Single();
        await sync.ClearLibraryForResyncAsync(mapping, _ => Task.CompletedTask, default);
        Assert.Empty(_items);
        _items.Add(_friend);
        _cache.UpsertByProviderId("Movies", "Tmdb", "12", new BaseItemDto { Name = _friend.Name,
            ProviderIds = new() { ["Tmdb"] = "12" }, RunTimeTicks = _friend.RunTimeTicks }, _peer.Id, Guid.NewGuid(), 0, "Movie");
        _data.Setup(d => d.GetUserData(_one, _friend)).Returns(() => _states.GetValueOrDefault((_one.Id, _friend.Id)));
        using var availability = new FederationAvailabilityService(NullLogger<FederationAvailabilityService>.Instance,
            Mock.Of<IRemoteServerClientFactory>(), new ExternalCatalogRegistry([]), persistence);
        using var restarted = Service();
        var recordings = Video.RecordingsManager;
        var previous = FederationItemPersistenceService.AvailabilityOverride;
        FederationItemPersistenceService.AvailabilityOverride = availability;
        try
        {
            availability.RecordResult(_peer, false, "down");
            availability.RecordResult(_peer, false, "down");
            restarted.Recover(default);
            Assert.Equal(0, _writes);
            availability.RecordResult(_peer, true, null);
            Assert.False(availability.IsOffline(_peer.Id));
            Assert.Contains("211", File.ReadAllText(Journal));
            Video.RecordingsManager = Mock.Of<MediaBrowser.Controller.LiveTv.IRecordingsManager>();
            restarted.Recover(default);
            _data.Verify(d => d.GetUserData(_one, _friend), Times.AtLeast(2));
            Assert.Equal(211, State(_one, _friend).PlaybackPositionTicks);
        }
        finally
        {
            Video.RecordingsManager = recordings;
            FederationItemPersistenceService.AvailabilityOverride = previous;
        }
    }

    [Fact]
    public void EpisodeProgressOnlyFollowsTheSameSeriesEpisodeAndUserWithLibraryAccess()
    {
        var series = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["Tvdb"] = "100" } };
        var local = new Episode { Id = Guid.NewGuid(), Name = "Pilot", IndexNumber = 1, ParentIndexNumber = 1,
            SeriesId = series.Id, ProviderIds = new() { ["Tvdb"] = "101" }, RunTimeTicks = _local.RunTimeTicks };
        var show = _cache.UpsertRaw("Movies", _peer.Id, Guid.NewGuid(), new BaseItemDto { Name = "Show",
            ProviderIds = new() { ["Tvdb"] = "100" } }, 0, "Series");
        var season = _cache.UpsertRaw("Movies", _peer.Id, Guid.NewGuid(), new BaseItemDto { Name = "Season One" }, 0, "Season", show.Key);
        var episode = _cache.UpsertRaw("Movies", _peer.Id, Guid.NewGuid(), new BaseItemDto { Name = "Pilot", IndexNumber = 1,
            ParentIndexNumber = 1, ProviderIds = new() { ["Tvdb"] = "101" }, RunTimeTicks = _local.RunTimeTicks }, 0, "Episode", season.Key);
        var remote = new Episode { Id = Guid.NewGuid(), Name = "Pilot", IndexNumber = 1, ParentIndexNumber = 1,
            SeriesId = series.Id, ProviderIds = new() { ["Tvdb"] = "101", ["FederationKey"] = episode.Key }, RunTimeTicks = _local.RunTimeTicks };
        _items.AddRange([series, local]);
        State(_one, local).PlaybackPositionTicks = 200;
        State(_two, local).Played = true;
        _library.Setup(l => l.GetItemById<BaseItem>(remote.Id, _two)).Returns((BaseItem?)null);
        using var progress = Service();
        Assert.True(progress.Checkpoint([series, local], default));
        _items.Remove(local);
        _items.Add(remote);
        episode.Metadata.IndexNumber = 2;
        progress.Recover(default);
        Assert.Equal(0, _writes);
        episode.Metadata.IndexNumber = 1;
        _plugin.Configuration.HiddenFederatedItemIds.Add(show.Key);
        progress.Recover(default);
        Assert.Equal(0, _writes);
        _plugin.Configuration.HiddenFederatedItemIds.Clear();
        progress.Recover(default);
        Assert.Equal(200, State(_one, remote).PlaybackPositionTicks);
        Assert.False(State(_two, remote).Played);
    }

    [Fact]
    public async Task LateDuplicatePlaybackFromAnOlderCopyCannotUndoAnUnwatch()
    {
        _items.Add(_friend);
        using var progress = Service();
        await progress.StartAsync(default);
        Save(_one, _local, UserDataSaveReason.PlaybackProgress, position: 44);
        Save(_one, _friend, UserDataSaveReason.TogglePlayed);
        _data.Raise(d => d.UserDataSaved += null, new UserDataSaveEventArgs
        {
            Item = _local, UserId = _one.Id, UserData = State(_one, _local), SaveReason = UserDataSaveReason.PlaybackProgress
        });
        progress.Recover(default);
        Assert.Equal(0, State(_one, _friend).PlaybackPositionTicks);
        Assert.Equal(0, State(_one, _local).PlaybackPositionTicks);
        await progress.StopAsync(default);
    }

    [Fact]
    public void FailedBatchDoesNotPublishHalfACheckpoint()
    {
        State(_one, _local).Played = true;
        _data.Setup(d => d.GetUserDataBatch(It.IsAny<IReadOnlyList<BaseItem>>(), _two)).Throws<IOException>();
        using (var progress = Service())
        {
            Assert.False(progress.Checkpoint([_local], default));
            _items.Add(_friend);
            progress.Recover(default);
        }
        Assert.Equal(0, _writes);
        Assert.False(File.Exists(Journal));
    }

    [Fact]
    public async Task EmptyLiveStateAtCheckpointCannotResurrectAnEarlierPosition()
    {
        using var progress = Service();
        await progress.StartAsync(default);
        Save(_one, _local, UserDataSaveReason.PlaybackFinished, position: 200);
        await progress.StopAsync(default);
        _states.Clear(); // e.g. a reset while the plugin is stopped
        using var restarted = Service();
        Assert.True(restarted.Checkpoint([_local], default));
        _items.Clear();
        _items.Add(_friend);
        restarted.Recover(default);
        Assert.Equal(0, _writes);
    }

    [Fact]
    public async Task FullResyncMustNotReinterpretAnAmbiguousCacheEntryAfterClear()
    {
        _items.Add(_friend);
        _entry.Sources[0].TimelineName = "Different Workprint";
        State(_one, _friend).PlaybackPositionTicks = 42;
        using var progress = Service();
        var (_, sync, _) = Pipeline(progress);
        await sync.ClearLibraryForResyncAsync(_plugin.Configuration.LibraryMappings.Single(), _ => Task.CompletedTask, default);
        _items.Remove(_friend);
        progress.Recover(default);
        Assert.Equal(0, _writes);
    }

    [Fact]
    public async Task HostedWorkerRetriesAddedItemsAndStopsListeningOnShutdown()
    {
        using var progress = Service();
        await progress.StartAsync(default);
        Save(_one, _local, UserDataSaveReason.PlaybackProgress, position: 124);
        _items.Clear();
        _items.Add(_friend);
        _library.Raise(l => l.ItemAdded += null, _library.Object, new ItemChangeEventArgs { Item = _friend });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (Volatile.Read(ref _writes) == 0) await Task.Delay(50, timeout.Token);
        await progress.StopAsync(default);
        Assert.Equal(124, State(_one, _friend).PlaybackPositionTicks);
        var saved = File.ReadAllText(Journal);
        Save(_one, _friend, UserDataSaveReason.TogglePlayed);
        Assert.Equal(saved, File.ReadAllText(Journal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OrdinaryDownloadOnlyRemovesTheVirtualRowAfterCheckpoint(bool writable)
    {
        using var progress = Service();
        var (_, _, manager) = Pipeline(progress);
        _items.Add(_friend);
        State(_one, _friend).PlaybackPositionTicks = 42;
        if (!writable) File.WriteAllText(Journal, "bad");
        _library.Setup(l => l.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>
            { new() { Name = "Federation Downloads" } });
        var bytes = new byte[4096];
        new byte[] { 0x1a, 0x45, 0xdf, 0xa3 }.CopyTo(bytes, 0);
        var download = new FederationDownloadService(_library.Object, manager, Mock.Of<IRemoteServerClientFactory>(),
            new ExternalCatalogRegistry([]), NullLogger<FederationDownloadService>.Instance,
            (_, _, path, _, token) => File.WriteAllBytesAsync(path, bytes, token), (_, _, _) => true, progress);
        var (ok, message, operation) = download.StartDownload(_friend.Id.ToString());
        Assert.True(ok, message);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (DownloadProgressTracker.Get(operation!)?.IsComplete != true) await Task.Delay(50, timeout.Token);
        Assert.True(DownloadProgressTracker.Get(operation!)!.Success);
        _library.Verify(l => l.DeleteItem(_friend, It.Is<DeleteOptions>(o => !o.DeleteFileLocation)), writable ? Times.Once : Times.Never);
        if (writable)
        {
            _items.Remove(_friend);
            using var restarted = Service();
            restarted.Recover(default);
            Assert.Equal(42, State(_one, _local).PlaybackPositionTicks);
        }
    }

    [Fact]
    public void ANoOpSaveDoesNotConsumeThePendingRestore()
    {
        State(_one, _local).PlaybackPositionTicks = 444;
        using var progress = Service();
        Assert.True(progress.Checkpoint([_local], default));
        _items.Clear();
        _items.Add(_friend);
        int calls = 0;
        _data.Setup(d => d.SaveUserData(_one, _friend, It.IsAny<UserItemData>(), UserDataSaveReason.Import, It.IsAny<CancellationToken>()))
            .Callback((User u, BaseItem i, UserItemData s, UserDataSaveReason _, CancellationToken _) =>
            {
                if (++calls > 1) _states[(u.Id, i.Id)] = s;
            });
        progress.Recover(default);
        Assert.Equal(0, State(_one, _friend).PlaybackPositionTicks);
        progress.Recover(default);
        Assert.Equal(444, State(_one, _friend).PlaybackPositionTicks);
    }

    [Fact]
    public async Task AnotherViewerSavingDuringRecoveryCannotStarveThisViewer()
    {
        State(_one, _local).PlaybackPositionTicks = 72;
        using var progress = Service();
        await progress.StartAsync(default);
        Assert.True(progress.Checkpoint([_local], default));
        _items.Clear();
        _items.Add(_friend);
        _data.Setup(d => d.GetUserData(_one, _friend)).Returns(() =>
        {
            Save(_two, _friend, UserDataSaveReason.PlaybackProgress, position: 900);
            return State(_one, _friend);
        });
        progress.Recover(default);
        Assert.Equal(72, State(_one, _friend).PlaybackPositionTicks);
        Assert.Equal(900, State(_two, _friend).PlaybackPositionTicks);
        await progress.StopAsync(default);
    }

    [Fact]
    public async Task DelayedFinishFromBeforeUnwatchIsNotAReplay()
    {
        using var progress = Service();
        _items.Add(_friend);
        await progress.StartAsync(default);
        Save(_one, _friend, UserDataSaveReason.TogglePlayed);
        var late = State(_one, _local);
        late.PlaybackPositionTicks = 600;
        late.LastPlayedDate = _yesterday;
        _data.Raise(d => d.UserDataSaved += null, new UserDataSaveEventArgs
        {
            Item = _local, UserId = _one.Id, UserData = late, SaveReason = UserDataSaveReason.PlaybackFinished
        });
        Assert.True(progress.Checkpoint([_local], default));
        progress.Recover(default);
        Assert.Equal(0, State(_one, _friend).PlaybackPositionTicks);
        await progress.StopAsync(default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApprovedDownloadReplacementPreservesStateOrKeepsTheOriginal(bool writable)
    {
        using var progress = Service();
        var (_, _, manager) = Pipeline(progress);
        _plugin.Configuration.PreferHigherQualityRemotes = true;
        _plugin.Configuration.EnableQualityReplacementActions = true;
        _peer.AllowDownloads = true;
        _local.Path = Path.Combine(_folder, "Synthetic Movie.mkv");
        File.WriteAllBytes(_local.Path, [1]);
        State(_one, _local).PlaybackPositionTicks = 57;
        if (!writable) File.WriteAllText(Journal, "bad");
        _library.Setup(l => l.GetVirtualFolders()).Returns(new List<VirtualFolderInfo>
            { new() { Name = "Federation Downloads" } });
        var bytes = new byte[4096];
        new byte[] { 0x1a, 0x45, 0xdf, 0xa3 }.CopyTo(bytes, 0);
        var download = new FederationDownloadService(_library.Object, manager, Mock.Of<IRemoteServerClientFactory>(),
            new ExternalCatalogRegistry([]), NullLogger<FederationDownloadService>.Instance,
            (_, _, path, _, token) => File.WriteAllBytesAsync(path, bytes, token), (_, _, _) => true, progress);
        var (ok, message, operation) = download.StartQualityReplace(_local.Id.ToString(), _peer.Id,
            _entry.Sources.Single().RemoteItemId.ToString(), _local.Name);
        Assert.True(ok, message);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (DownloadProgressTracker.Get(operation!)?.IsComplete != true) await Task.Delay(50, timeout.Token);
        Assert.Equal(writable, DownloadProgressTracker.Get(operation!)!.Success);
        _library.Verify(l => l.DeleteItem(_local, It.Is<DeleteOptions>(o => o.DeleteFileLocation)), writable ? Times.Once : Times.Never);
        if (writable)
        {
            _items.Clear();
            var replacement = MovieCopy();
            FederationLibraryManager.TryStampDownloadedCopy(replacement, _peer.Id);
            _items.Add(replacement);
            using var restarted = Service();
            restarted.Recover(default);
            Assert.Equal(57, State(_one, replacement).PlaybackPositionTicks);
        }
    }

    [Fact]
    public async Task AStalePlaybackTimestampCannotOverwriteANewerDestination()
    {
        using var progress = Service();
        await progress.StartAsync(default);
        _items.Add(_friend);
        var older = State(_one, _friend);
        older.LastPlayedDate = _yesterday;
        older.PlaybackPositionTicks = 500;
        var newer = State(_one, _local);
        newer.LastPlayedDate = _yesterday.AddHours(1);
        newer.PlaybackPositionTicks = 22;
        _data.Raise(d => d.UserDataSaved += null, new UserDataSaveEventArgs
        {
            Item = _friend, UserId = _one.Id, UserData = older, SaveReason = UserDataSaveReason.PlaybackFinished
        });
        progress.Recover(default);
        Assert.Equal(22, State(_one, _local).PlaybackPositionTicks);
        Assert.Equal(0, _writes);
        await progress.StopAsync(default);
    }

    [Fact]
    public void ACopyWithFewerProviderIdsMustNotBridgeConflictingTitlesAfterRestart()
    {
        _local.ProviderIds["Imdb"] = "tt0123456";
        State(_one, _local).PlaybackPositionTicks = 99;
        using (var progress = Service())
        {
            Assert.True(progress.Checkpoint([_local], default));
            _items.Clear();
            _items.Add(_friend);
            progress.Recover(default);
            Assert.Equal(99, State(_one, _friend).PlaybackPositionTicks);
            Assert.True(progress.Checkpoint([_friend], default));
        }
        var other = MovieCopy();
        other.ProviderIds["Imdb"] = "tt1234567";
        _items.Clear();
        _items.Add(other);
        using var restarted = Service();
        restarted.Recover(default);
        Assert.Equal(0, State(_one, other).PlaybackPositionTicks);
    }

    [Fact]
    public void APartialUserDataBatchDoesNotDropAViewer()
    {
        State(_one, _local).PlaybackPositionTicks = 46;
        _data.Setup(d => d.GetUserDataBatch(It.IsAny<IReadOnlyList<BaseItem>>(), _one)).Returns(() => new());
        using var progress = Service();
        Assert.True(progress.Checkpoint([_local], default));
        _items.Clear();
        _items.Add(_friend);
        progress.Recover(default);
        Assert.Equal(46, State(_one, _friend).PlaybackPositionTicks);
    }

    [Fact]
    public async Task FreeUpSpaceCannotRemoveEpisodeWhenItsSeriesWouldBeSuppressed()
    {
        using var progress = Service();
        var (persistence, _, manager) = Pipeline(progress);
        _plugin.Configuration.EnableDedup = _plugin.Configuration.PreferHigherQualityRemotes = true;
        _plugin.Configuration.DedupProviderIds = ["Tvdb"];
        var series = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["Tvdb"] = "100" } };
        var local = new Episode { Id = Guid.NewGuid(), Name = "Pilot", IndexNumber = 1, ParentIndexNumber = 1,
            SeriesId = series.Id, ProviderIds = new() { ["Tvdb"] = "101" }, RunTimeTicks = _local.RunTimeTicks,
            Path = Path.Combine(_folder, "Pilot.mkv") };
        File.WriteAllBytes(local.Path, [1, 2]);
        _items.AddRange([series, local]);
        var show = _cache.UpsertRaw("Movies", _peer.Id, Guid.NewGuid(), new BaseItemDto { Name = "Show",
            ProviderIds = new() { ["Tvdb"] = "100" } }, 0, "Series");
        var season = _cache.UpsertRaw("Movies", _peer.Id, Guid.NewGuid(), new BaseItemDto { Name = "Season One" }, 0, "Season", show.Key);
        _cache.UpsertRaw("Movies", _peer.Id, Guid.NewGuid(), new BaseItemDto { Name = "Pilot", IndexNumber = 1,
            ParentIndexNumber = 1, ProviderIds = new() { ["Tvdb"] = "101" }, RunTimeTicks = _local.RunTimeTicks,
            MediaStreams = [new MediaStream { Type = MediaStreamType.Video, Height = 1080 }] }, 0, "Episode", season.Key);
        var streams = new Mock<IMediaSourceManager>();
        streams.Setup(m => m.GetMediaStreams(It.IsAny<MediaStreamQuery>())).Returns(new[] { new MediaStream { Type = MediaStreamType.Video, Height = 720 } });
        var advisor = new FederationQualityAdvisorService(_library.Object, manager, NullLogger<FederationQualityAdvisorService>.Instance,
            progress, persistence);
        var previous = BaseItem.MediaSourceManager;
        try
        {
            BaseItem.MediaSourceManager = streams.Object;
            var result = await advisor.RemoveLocalCopiesAsync([local.Id.ToString()], default);
            Assert.False(Assert.Single(result.Items).Success);
            _library.Verify(l => l.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
        }
        finally { BaseItem.MediaSourceManager = previous; }
    }

    [Fact]
    public void HostingCanConstructTheServiceBeforeThePluginDataDirectoryExists()
    {
        var field = typeof(Plugin).GetField("<Instance>k__BackingField",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var original = Plugin.Instance;
        try
        {
            field.SetValue(null, null);
            using var service = new WatchProgressService(_library.Object, _users.Object, _data.Object, _cache,
                NullLogger<WatchProgressService>.Instance);
            State(_one, _local).Played = true;
            Assert.False(service.Checkpoint([_local], default));
            using var loaded = new PluginInstanceRestorer(_folder);
            Assert.True(service.Checkpoint([_local], default));
            Assert.True(File.Exists(Path.Combine(_folder, "watch-progress.json")));
        }
        finally { field.SetValue(null, original); }
    }

    [Fact]
    public void AReattachedNativeRowCannotResurrectAnUnwatchWhileStopped()
    {
        _items.Clear();
        _items.Add(_friend);
        State(_one, _friend).Played = true;
        State(_one, _friend).LastPlayedDate = _yesterday;
        using (var progress = Service()) Assert.True(progress.Checkpoint([_friend], default));
        // Native key matching kept the state without the plugin needing to import.
        using (var restarted = Service()) restarted.Recover(default);
        Assert.Equal(0, _writes);
        _states.Clear();
        using var afterReset = Service();
        afterReset.Recover(default);
        Assert.False(State(_one, _friend).Played);
        Assert.Equal(0, _writes);
    }

    [Fact]
    public async Task AResetOnTheLocalCopyAlsoProtectsItsSuccessorWhileTheFriendIsOffline()
    {
        using var progress = Service();
        await progress.StartAsync(default);
        _items.Add(_friend);
        Save(_one, _friend, UserDataSaveReason.PlaybackFinished, position: 55);
        progress.Recover(default);
        Assert.Equal(55, State(_one, _local).PlaybackPositionTicks);
        _items.Remove(_friend);
        Save(_one, _local, UserDataSaveReason.TogglePlayed);
        _items.Clear();
        var next = MovieCopy();
        _items.Add(next);
        progress.Recover(default);
        Assert.Equal(0, State(_one, next).PlaybackPositionTicks);
        await progress.StopAsync(default);
    }

    [Fact]
    public async Task ASelectiveRefreshCannotIgnoreAResetRecordedUnderAnotherProvider()
    {
        using var progress = Service();
        await progress.StartAsync(default);
        _local.ProviderIds = new() { ["Imdb"] = "tt0123456" };
        State(_one, _local).Played = true;
        Assert.True(progress.Checkpoint([_local], default));
        _items.Add(_friend);
        Save(_one, _friend, UserDataSaveReason.PlaybackProgress, position: 81);
        Save(_one, _local, UserDataSaveReason.TogglePlayed);
        _items.Clear();
        var joined = MovieCopy();
        joined.ProviderIds["Imdb"] = "tt0123456";
        _items.Add(joined);
        progress.Recover(default, new HashSet<(string, string)> { ("Tmdb", "12") });
        Assert.Equal(0, State(_one, joined).PlaybackPositionTicks);
        await progress.StopAsync(default);
    }

    public void Dispose()
    {
        _plugin.Dispose();
        Directory.Delete(_folder, true);
    }
}
