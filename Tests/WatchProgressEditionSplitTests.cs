using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class WatchProgressEditionSplitTests : IDisposable
{
    private const string Theatrical = "Sample Theatrical", Workprint = "Sample Workprint";
    private static readonly long Runtime = TimeSpan.FromMinutes(90).Ticks;
    private readonly string _dir = Directory.CreateTempSubdirectory("fed-split-").FullName;
    private readonly Mock<ILibraryManager> _library = new();
    private readonly Mock<IUserManager> _users = new();
    private readonly Mock<IUserDataManager> _data = new();
    private readonly User _first = Viewer("First"), _second = Viewer("Second");
    private readonly Movie _card = Copy(Theatrical), _local = Copy(Theatrical), _other = Copy(Workprint);
    private readonly Dictionary<(Guid, Guid), UserItemData> _states = new();
    private readonly Guid _original = Guid.NewGuid();
    private string CachePath => Path.Combine(_dir, "cache.json");
    private string Journal => Path.Combine(_dir, "progress.json");

    private static User Viewer(string name)
    {
        var user = new User(name, "auth", "reset") { Id = Guid.NewGuid() };
        user.AddDefaultPermissions();
        user.SetPermission(PermissionKind.EnableMediaPlayback, true);
        return user;
    }

    private static Movie Copy(string title) => new() { Id = Guid.NewGuid(), Name = title,
        RunTimeTicks = Runtime, ProviderIds = new() { ["Tmdb"] = "12" } };

    public WatchProgressEditionSplitTests()
    {
        var viewers = new[] { _first, _second };
        var targets = new List<BaseItem> { _local, _other };
        _users.Setup(u => u.GetUsers()).Returns(viewers);
        _users.Setup(u => u.GetUserById(It.IsAny<Guid>())).Returns((Guid id) => viewers.Single(u => u.Id == id));
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(targets);
        _library.Setup(l => l.GetItemById<BaseItem>(It.IsAny<Guid>(), It.IsAny<User>()))
            .Returns((Guid id, User _) => targets.Single(i => i.Id == id));
        _data.Setup(d => d.GetUserData(It.IsAny<User>(), It.IsAny<BaseItem>())).Returns((User u, BaseItem i) => State(u, i));
        _data.Setup(d => d.GetUserDataBatch(It.IsAny<IReadOnlyList<BaseItem>>(), It.IsAny<User>()))
            .Returns((IReadOnlyList<BaseItem> items, User u) => items.ToDictionary(i => i.Id, i => State(u, i)));
        _data.Setup(d => d.SaveUserData(It.IsAny<User>(), It.IsAny<BaseItem>(), It.IsAny<UserItemData>(),
            UserDataSaveReason.Import, It.IsAny<CancellationToken>()))
            .Callback((User u, BaseItem i, UserItemData data, UserDataSaveReason _, CancellationToken _) => _states[(u.Id, i.Id)] = data);
    }

    private UserItemData State(User user, BaseItem item)
    {
        if (!_states.TryGetValue((user.Id, item.Id), out var data))
            _states[(user.Id, item.Id)] = data = new UserItemData { Key = item.Id.ToString("N") };
        return data;
    }

    private FederationItemCache Load()
    {
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        cache.Initialize(CachePath);
        return cache;
    }

    private WatchProgressService Service(FederationItemCache cache) => new(_library.Object, _users.Object, _data.Object,
        cache, NullLogger<WatchProgressService>.Instance, Journal);

    private FederatedCacheEntry AddOriginal(FederationItemCache cache) => cache.UpsertByProviderId("Movies", "Tmdb", "12",
        new BaseItemDto { Name = Theatrical, ProviderIds = new() { ["Tmdb"] = "12" }, RunTimeTicks = Runtime }, "a", _original, 0, "Movie");

    private static FederatedCacheEntry Refresh(FederationItemCache cache, string server, Guid id, string title = "Sample")
        => cache.UpsertByProviderId("Movies", "Tmdb", "12", new BaseItemDto
            { Id = id, Name = title, ProviderIds = new() { ["Tmdb"] = "12" }, RunTimeTicks = Runtime },
            server, id, server == "a" ? 0 : 1, "Movie");

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    public async Task RefreshRevealingCutQuarantinesOnlyTheOldCardAcrossRestart(
        bool markedFirst, bool markedPrimary, bool previouslyJournaled)
    {
        _card.Name = _local.Name = "Sample";
        _other.Name = "Sample DirectorsCut";
        var cache = Load();
        var second = Guid.NewGuid();
        var card = Refresh(cache, "a", _original);
        Assert.Same(card, Refresh(cache, "b", second));
        _card.ProviderIds["FederationKey"] = card.Key;
        _library.Setup(l => l.GetNewItemId(card.FederationPath, typeof(Movie))).Returns(_card.Id);
        State(_first, _card).PlaybackPositionTicks = 111;
        State(_second, _card).Played = true;
        if (previouslyJournaled)
        {
            using var before = Service(cache);
            Assert.True(before.Checkpoint([_card], default));
        }
        foreach (var source in card.Sources) source.TimelineName = null; // pre-edition cache
        await cache.SaveAsync();
        cache = Load();
        var marked = markedPrimary ? (Server: "a", Id: _original) : (Server: "b", Id: second);
        var plain = markedPrimary ? (Server: "b", Id: second) : (Server: "a", Id: _original);
        if (!markedFirst) Refresh(cache, plain.Server, plain.Id);
        var cut = Refresh(cache, marked.Server, marked.Id, _other.Name);
        Assert.NotNull(cache.GetEntryByKey(card.Key)!.ProgressSplitUtc);
        if (markedFirst) Refresh(cache, plain.Server, plain.Id);
        Assert.NotEqual(card.Key, cut.Key);
        Assert.Equal(plain.Id, Assert.Single(cache.GetEntryByKey(card.Key)!.Sources).RemoteItemId);
        cache.PruneServerSources("Movies", marked.Server, []);
        await cache.SaveAsync();

        cache = Load();
        using (var progress = Service(cache))
        {
            progress.Recover(default); // stale journal, even before a new checkpoint
            Assert.Equal(0, State(_first, _local).PlaybackPositionTicks);
            Assert.True(progress.Checkpoint([_card], default));
            progress.Recover(default);
            Assert.Equal(0, State(_first, _local).PlaybackPositionTicks);
            Assert.False(State(_second, _local).Played);
        }
        cache.ClearMapping("Movies");
        Assert.Equal(card.Key, Refresh(cache, plain.Server, plain.Id).Key);
        await cache.SaveAsync();
        using (var progress = Service(Load()))
        {
            await progress.StartAsync(default);
            Assert.True(progress.Checkpoint([_card], default));
            var state = State(_first, _card);
            state.PlaybackPositionTicks = 222;
            state.LastPlayedDate = DateTime.UtcNow;
            _data.Raise(d => d.UserDataSaved += null, new UserDataSaveEventArgs { Item = _card, UserId = _first.Id,
                UserData = state, SaveReason = UserDataSaveReason.PlaybackProgress });
            await progress.StopAsync(default);
        }
        using var final = Service(Load());
        final.Recover(default);
        Assert.Equal(222, State(_first, _local).PlaybackPositionTicks);
        Assert.Equal(0, State(_first, _other).PlaybackPositionTicks);
        Assert.False(State(_second, _local).Played);
        Assert.True(State(_second, _card).Played);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshDistinguishesAnotherMixedCardFromReplayingTheSameRepair(bool anotherSplit)
    {
        _card.Name = _local.Name = "Sample";
        var cache = Load();
        var card = Refresh(cache, "a", _original);
        _card.ProviderIds["FederationKey"] = card.Key;
        _library.Setup(l => l.GetNewItemId(card.FederationPath, typeof(Movie))).Returns(_card.Id);
        var second = Guid.NewGuid();
        Refresh(cache, "b", second);
        await cache.SaveAsync();
        Refresh(cache, "b", second, "Sample DirectorsCut");
        if (anotherSplit)
        {
            second = Guid.NewGuid();
            Assert.Same(card, Refresh(cache, "b", second));
            await cache.SaveAsync();
        }
        using (var progress = Service(cache))
        {
            await progress.StartAsync(default);
            var state = State(_first, _card);
            state.PlaybackPositionTicks = 333;
            state.LastPlayedDate = DateTime.UtcNow;
            _data.Raise(d => d.UserDataSaved += null, new UserDataSaveEventArgs { Item = _card, UserId = _first.Id,
                UserData = state, SaveReason = UserDataSaveReason.PlaybackFinished });
            await progress.StopAsync(default);
        }
        cache = Load();
        Refresh(cache, "b", second, "Sample DirectorsCut");
        await cache.SaveAsync();
        using var restarted = Service(Load());
        restarted.Recover(default);
        Assert.Equal(anotherSplit ? 0 : 333, State(_first, _local).PlaybackPositionTicks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepairReviewJournalAheadOfCache(bool reverse)
    {
        _card.Name = _local.Name = "Sample";
        var cache = Load();
        var card = Refresh(cache, "a", _original);
        _card.ProviderIds["FederationKey"] = card.Key;
        _library.Setup(l => l.GetNewItemId(card.FederationPath, typeof(Movie))).Returns(_card.Id);
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        Assert.Same(card, Refresh(cache, "b", b));
        if (reverse) Assert.Same(card, Refresh(cache, "c", c));
        await cache.SaveAsync();
        Refresh(cache, "b", b, "Sample DirectorsCut");
        if (reverse) Refresh(cache, "c", c, "Sample Workprint");
        Assert.Single(cache.GetEntryByKey(card.Key)!.Sources);
        async Task Observe(long position)
        {
            using var progress = Service(cache);
            await progress.StartAsync(default);
            var state = State(_first, _card);
            state.PlaybackPositionTicks = position;
            state.LastPlayedDate = DateTime.UtcNow;
            _data.Raise(d => d.UserDataSaved += null, new UserDataSaveEventArgs { Item = _card, UserId = _first.Id,
                UserData = state, SaveReason = UserDataSaveReason.PlaybackFinished });
            await progress.StopAsync(default);
        }
        await Observe(333);
        Assert.Equal(0, State(_first, _local).PlaybackPositionTicks);
        cache = Load();
        Assert.Equal(reverse ? 3 : 2, cache.GetEntryByKey(card.Key)!.Sources.Count);
        if (reverse) Refresh(cache, "c", c, "Sample Workprint");
        else await Observe(777);
        Refresh(cache, "b", b, "Sample DirectorsCut");
        Assert.Single(cache.GetEntryByKey(card.Key)!.Sources);
        await cache.SaveAsync();
        using var restarted = Service(Load());
        restarted.Recover(default);
        Assert.Equal(333, State(_first, _local).PlaybackPositionTicks);
    }

    private async Task SaveCard(FederationItemCache cache, long position, DateTime? played = null)
    {
        using var progress = Service(cache);
        await progress.StartAsync(default);
        var state = State(_first, _card);
        state.PlaybackPositionTicks = position;
        state.LastPlayedDate = position == 0 ? null : played ?? DateTime.UtcNow;
        _data.Raise(d => d.UserDataSaved += null, new UserDataSaveEventArgs { Item = _card, UserId = _first.Id,
            UserData = state, SaveReason = position == 0 ? UserDataSaveReason.TogglePlayed : UserDataSaveReason.PlaybackFinished });
        await progress.StopAsync(default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JournalAheadRejectsInterimResetsAndImportsUntilReplayCompletes(bool partialReplay)
    {
        using var plugin = new RealPluginInstance();
        plugin.Configuration.RemoteServers = [new() { Id = "a", Enabled = true }];
        plugin.Configuration.LibraryMappings = [new() { LocalLibraryName = "Movies",
            RemoteLibrarySources = [new() { ServerId = "a", RemoteLibraryId = "films" }] }];
        _card.Name = _local.Name = "Sample";
        var cache = Load();
        var card = Refresh(cache, "a", _original);
        _card.ProviderIds["FederationKey"] = card.Key;
        _library.Setup(l => l.GetNewItemId(card.FederationPath, typeof(Movie))).Returns(_card.Id);
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        Refresh(cache, "b", b);
        Refresh(cache, "c", c);
        await cache.SaveAsync();
        Refresh(cache, "b", b, Workprint);
        Refresh(cache, "c", c, Theatrical);

        await SaveCard(cache, 333);
        State(_second, _local).PlaybackPositionTicks = 555;
        State(_second, _local).LastPlayedDate = DateTime.UtcNow;
        using (var progress = Service(cache)) Assert.True(progress.Checkpoint([_local], default));
        cache = Load();
        if (partialReplay) Refresh(cache, "c", c, Theatrical);
        await cache.SaveAsync();
        cache = Load();
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(new List<BaseItem> { _card, _local });
        _library.Setup(l => l.GetItemById<BaseItem>(_card.Id, It.IsAny<User>())).Returns(_card);
        await SaveCard(cache, 0);
        using (var progress = Service(cache))
        {
            Assert.True(progress.Checkpoint([_card], default));
            progress.Recover(default);
            Assert.Equal(0, State(_second, _card).PlaybackPositionTicks);
        }
        if (!partialReplay) Refresh(cache, "c", c, Theatrical);
        Refresh(cache, "b", b, Workprint);
        // A stale native blank must not become a new unwatch during a later rebuild.
        using (var checkpoint = Service(cache)) Assert.True(checkpoint.Checkpoint([_card], default));
        using (var progress = Service(cache)) progress.Recover(default);
        Assert.Equal(333, State(_first, _local).PlaybackPositionTicks);
        Assert.Equal(555, State(_second, _card).PlaybackPositionTicks);
        await SaveCard(cache, 888);
        using (var progress = Service(cache)) progress.Recover(default);
        Assert.Equal(888, State(_first, _local).PlaybackPositionTicks);
        var json = File.ReadAllText(Journal);
        foreach (var id in new[] { _original, b, c })
        {
            Assert.DoesNotContain(id.ToString("N"), json);
            Assert.DoesNotContain(id.ToString(), json);
        }
        Assert.DoesNotContain(card.Key, json);
        Assert.DoesNotContain(card.FederationPath, json);
        await cache.SaveAsync();
        await SaveCard(Load(), 0); // genuine unwatch, delivered on the repaired card
        using (var progress = Service(Load())) progress.Recover(default);
        Assert.Equal(0, State(_first, _local).PlaybackPositionTicks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AVerifiedSurvivorCanRecordAfterPruningInsteadOfRefreshingTheDepartedCut(bool pruneOriginal)
    {
        _card.Name = _local.Name = "Sample";
        var cache = Load();
        var card = Refresh(cache, "a", _original);
        _card.ProviderIds["FederationKey"] = card.Key;
        _library.Setup(l => l.GetNewItemId(card.FederationPath, typeof(Movie))).Returns(_card.Id);
        var b = Guid.NewGuid();
        Refresh(cache, "b", b);
        await cache.SaveAsync();
        Refresh(cache, "b", b, Workprint);
        await SaveCard(cache, 333);
        cache = Load();
        var beforePrune = DateTime.UtcNow;
        cache.PruneServerSources("Movies", pruneOriginal ? "a" : "b", []);
        await cache.SaveAsync();
        cache = Load();
        Assert.Single(cache.GetEntryByKey(card.Key)!.Sources);
        await SaveCard(cache, 777, beforePrune);
        using (var stale = Service(Load())) stale.Recover(default);
        Assert.NotEqual(777, State(_first, _local).PlaybackPositionTicks);
        await SaveCard(cache, 888);
        using var progress = Service(Load());
        progress.Recover(default);
        if (pruneOriginal)
        {
            Assert.NotEqual(888, State(_first, _local).PlaybackPositionTicks);
            Assert.NotEqual(777, State(_first, _local).PlaybackPositionTicks);
        }
        else Assert.Equal(888, State(_first, _local).PlaybackPositionTicks);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CompletedPruneReplaySurvivesOrdinaryCatalogChanges(bool removeAnother, bool crashAfterConfirmation)
    {
        _card.Name = _local.Name = "Sample";
        var cache = Load();
        var card = Refresh(cache, "a", _original);
        _card.ProviderIds["FederationKey"] = card.Key;
        _library.Setup(l => l.GetNewItemId(card.FederationPath, typeof(Movie))).Returns(_card.Id);
        var b = Guid.NewGuid();
        Refresh(cache, "b", b);
        if (removeAnother) Refresh(cache, "c", Guid.NewGuid());
        await cache.SaveAsync();
        Refresh(cache, "b", b, Workprint);
        await SaveCard(cache, 333);
        cache = Load();
        cache.PruneServerSources("Movies", "b", []);
        if (crashAfterConfirmation) await cache.SaveAsync();
        await SaveCard(cache, 444);
        if (!crashAfterConfirmation) await cache.SaveAsync();
        using (var verified = Service(Load())) verified.Recover(default);
        Assert.Equal(444, State(_first, _local).PlaybackPositionTicks);
        cache = Load();
        if (removeAnother) cache.PruneServerSources("Movies", "c", []);
        else Assert.Equal(card.Key, Refresh(cache, "c", Guid.NewGuid()).Key);
        await cache.SaveAsync();
        await SaveCard(Load(), 555);
        using var restored = Service(Load());
        restored.Recover(default);
        Assert.Equal(555, State(_first, _local).PlaybackPositionTicks);
        Assert.Equal(0, State(_first, _other).PlaybackPositionTicks);
    }

    [Fact]
    public async Task PruneReceiptIsPrivateBoundToItsExactSnapshotAndRetiredByTheNextSave()
    {
        _card.Name = _local.Name = "Sample";
        var cache = Load();
        var card = Refresh(cache, "a", _original);
        _card.ProviderIds["FederationKey"] = card.Key;
        _library.Setup(l => l.GetNewItemId(card.FederationPath, typeof(Movie))).Returns(_card.Id);
        var b = Guid.NewGuid();
        const string server = "private-peer-alias";
        Refresh(cache, server, b);
        await cache.SaveAsync();
        var before = File.ReadAllBytes(CachePath);
        Refresh(cache, server, b, Workprint);
        await SaveCard(cache, 333);
        cache = Load();
        cache.PruneServerSources("Movies", server, []);
        await cache.SaveAsync();
        var pruned = File.ReadAllBytes(CachePath);
        await SaveCard(cache, 444);
        var receipt = CachePath + ".replay";
        var text = File.ReadAllText(receipt);
        Assert.DoesNotContain(card.Key, text);
        Assert.DoesNotContain(server, text);
        foreach (var id in new[] { b, _original, _first.Id })
        {
            Assert.DoesNotContain(id.ToString("N"), text);
            Assert.DoesNotContain(id.ToString(), text);
        }
        // A stale receipt must not bless an older, still merged catalogue.
        File.WriteAllBytes(CachePath, before);
        var merged = Load();
        Assert.Empty(merged.ProgressSplits);
        await SaveCard(merged, 999);
        File.WriteAllBytes(CachePath, pruned);
        File.AppendAllText(receipt, "{\"Digest\":"); // another append was torn
        var recovered = Load();
        Assert.Single(recovered.ProgressSplits);
        Assert.False(recovered.DestructiveReconcileBlocked);
        using (var service = Service(recovered)) service.Recover(default);
        Assert.Equal(444, State(_first, _local).PlaybackPositionTicks);
        await recovered.SaveAsync();
        Assert.False(File.Exists(receipt));
        Assert.Single(Load().ProgressSplits);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOrdinaryPrunePreservesProgressWithoutRequiringANewSave(bool previouslySplit)
    {
        _card.Name = _local.Name = "Sample";
        var cache = Load();
        var card = Refresh(cache, "a", _original);
        _card.ProviderIds["FederationKey"] = card.Key;
        _library.Setup(l => l.GetNewItemId(card.FederationPath, typeof(Movie))).Returns(_card.Id);
        Refresh(cache, "b", Guid.NewGuid());
        if (previouslySplit)
        {
            var c = Guid.NewGuid();
            Refresh(cache, "c", c);
            Refresh(cache, "c", c, Workprint);
        }
        await SaveCard(cache, 333);
        cache.PruneServerSources("Movies", "b", []);
        await cache.SaveAsync();
        using var progress = Service(Load());
        progress.Recover(default);
        Assert.Equal(333, State(_first, _local).PlaybackPositionTicks);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task PruneReplayRequiresBothDeparturesAndTheExactSurvivors(bool pruneFirst, bool ambiguous)
    {
        _card.Name = _local.Name = "Sample";
        var cache = Load();
        var card = Refresh(cache, "a", _original);
        _card.ProviderIds["FederationKey"] = card.Key;
        _library.Setup(l => l.GetNewItemId(card.FederationPath, typeof(Movie))).Returns(_card.Id);
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        Refresh(cache, "b", b);
        Refresh(cache, "c", c);
        Refresh(cache, "d", Guid.NewGuid());
        Refresh(cache, "ordinary", Guid.NewGuid());
        cache.PruneServerSources("Movies", "ordinary", []);
        await cache.SaveAsync();
        Refresh(cache, "b", b, Workprint);
        Refresh(cache, "c", c, Theatrical);
        await SaveCard(cache, 333);

        cache = Load();
        if (pruneFirst) cache.PruneServerSources("Movies", "b", []);
        else Refresh(cache, "c", c, Theatrical);
        await SaveCard(cache, 444);
        await cache.SaveAsync();
        cache = Load();
        if (ambiguous) Refresh(cache, "e", Guid.NewGuid()); // indistinguishable metadata, unverified copy
        var beforeCompletion = DateTime.UtcNow;
        if (pruneFirst) Refresh(cache, "c", c, Theatrical);
        else cache.PruneServerSources("Movies", "b", []);
        await cache.SaveAsync();
        await SaveCard(Load(), 777, beforeCompletion);
        using (var progress = Service(Load())) progress.Recover(default);
        Assert.Equal(ambiguous ? 0 : 333, State(_first, _local).PlaybackPositionTicks);
        await SaveCard(Load(), 888);
        using (var progress = Service(Load())) progress.Recover(default);
        if (ambiguous) Assert.NotEqual(888, State(_first, _local).PlaybackPositionTicks);
        else Assert.Equal(888, State(_first, _local).PlaybackPositionTicks);
    }

    [Fact]
    public async Task ReplayedFenceRejectsLateMixedStopButAcceptsFreshPlaybackOnMultipleSurvivors()
    {
        _card.Name = _local.Name = "Sample";
        var cache = Load();
        var card = Refresh(cache, "a", _original);
        _card.ProviderIds["FederationKey"] = card.Key;
        _library.Setup(l => l.GetNewItemId(card.FederationPath, typeof(Movie))).Returns(_card.Id);
        var b = Guid.NewGuid();
        Refresh(cache, "b", b);
        Refresh(cache, "c", Guid.NewGuid());
        await cache.SaveAsync();
        Refresh(cache, "b", b, Workprint);
        await SaveCard(cache, 333);
        cache = Load();
        var mixedSession = DateTime.UtcNow;
        Refresh(cache, "b", b, Workprint);
        await SaveCard(cache, 777, mixedSession);
        using (var progress = Service(cache)) progress.Recover(default);
        Assert.Equal(333, State(_first, _local).PlaybackPositionTicks);
        await SaveCard(cache, 888);
        using (var progress = Service(cache)) progress.Recover(default);
        Assert.Equal(888, State(_first, _local).PlaybackPositionTicks);
    }

    [Fact]
    public async Task ShorterReplayWithANewDepartureCannotExportTheOldRow()
    {
        _card.Name = _local.Name = "Sample";
        var cache = Load();
        var card = Refresh(cache, "a", _original);
        _card.ProviderIds["FederationKey"] = card.Key;
        _library.Setup(l => l.GetNewItemId(card.FederationPath, typeof(Movie))).Returns(_card.Id);
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var d = Guid.NewGuid();
        Refresh(cache, "b", b);
        Refresh(cache, "c", c);
        Refresh(cache, "d", d);
        await cache.SaveAsync();
        Refresh(cache, "b", b, Workprint);
        Refresh(cache, "c", c, Theatrical);
        await SaveCard(cache, 333);
        cache = Load();
        Refresh(cache, "d", d, Workprint); // the verified card itself was mixed
        using (var progress = Service(cache)) progress.Recover(default);
        Assert.Equal(0, State(_first, _local).PlaybackPositionTicks);
        Refresh(cache, "b", b, Workprint);
        Refresh(cache, "c", c, Theatrical);
        using (var progress = Service(cache)) progress.Recover(default);
        Assert.Equal(0, State(_first, _local).PlaybackPositionTicks);
        await SaveCard(cache, 888);
        using (var progress = Service(cache)) progress.Recover(default);
        Assert.Equal(888, State(_first, _local).PlaybackPositionTicks);
    }

    [Fact]
    public async Task RefreshThenRebuildBeforeProgressWorkerRunsStillQuarantinesTheOldId()
    {
        _card.Name = _local.Name = "Sample";
        var cache = Load();
        var card = Refresh(cache, "a", _original);
        _card.ProviderIds["FederationKey"] = card.Key;
        var second = Guid.NewGuid();
        Refresh(cache, "b", second);
        State(_first, _card).PlaybackPositionTicks = 111;
        Refresh(cache, "b", second, "Sample DirectorsCut");
        cache.ClearMapping("Movies");
        await cache.SaveAsync();
        cache = Load();
        Assert.Equal(card.Key, Refresh(cache, "a", _original).Key);
        using var progress = Service(cache);
        Assert.True(progress.Checkpoint([_card], default));
        progress.Recover(default);
        Assert.Equal(0, State(_first, _local).PlaybackPositionTicks);
    }

    [Fact]
    public void RefreshDuringRecoveryQuarantinesOnlyTheMixedSourceBeforeImport()
    {
        _card.Name = _local.Name = "Sample";
        var cache = Load();
        var card = Refresh(cache, "a", _original);
        _card.ProviderIds["FederationKey"] = card.Key;
        _library.Setup(l => l.GetNewItemId(card.FederationPath, typeof(Movie))).Returns(_card.Id);
        var second = Guid.NewGuid();
        Refresh(cache, "b", second);
        State(_first, _card).PlaybackPositionTicks = 111;
        var unrelated = Copy(Workprint);
        unrelated.ProviderIds["FederationKey"] = Refresh(cache, "c", Guid.NewGuid(), Workprint).Key;
        State(_first, unrelated).PlaybackPositionTicks = 444;
        using var progress = Service(cache);
        Assert.True(progress.Checkpoint([_card, unrelated], default));
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Callback(() => Refresh(cache, "b", second, "Sample DirectorsCut"))
            .Returns(new List<BaseItem> { _local, _other });
        progress.Recover(default);
        Assert.Equal(0, State(_first, _local).PlaybackPositionTicks);
        Assert.Equal(444, State(_first, _other).PlaybackPositionTicks);
    }

    [Fact]
    public async Task UpgradeRecognizesPreviouslyRepairedSnapshotWithOnlySiblingLink()
    {
        var legacy = Load();
        var card = AddOriginal(legacy);
        _card.ProviderIds["FederationKey"] = card.Key;
        var sibling = legacy.UpsertByProviderId("Movies", "Tmdb", "12", new BaseItemDto
            { Name = Workprint, ProviderIds = new() { ["Tmdb"] = "12" }, RunTimeTicks = Runtime }, "b", Guid.NewGuid(), 1, "Movie");
        sibling.SplitFromKey = card.Key;
        await legacy.SaveAsync();
        State(_first, _card).PlaybackPositionTicks = 111;
        using var progress = Service(Load());
        Assert.True(progress.Checkpoint([_card], default));
        progress.Recover(default);
        Assert.Equal(0, State(_first, _local).PlaybackPositionTicks);
    }

    [Fact]
    public async Task RepeatingRepairBeforeCacheSaveDoesNotDiscardVerifiedPlayback()
    {
        var legacy = Load();
        var card = AddOriginal(legacy);
        _card.ProviderIds["FederationKey"] = card.Key;
        _library.Setup(l => l.GetNewItemId(card.FederationPath, typeof(Movie))).Returns(_card.Id);
        card.AddSource("b", Guid.NewGuid(), 1);
        card.Sources[1].TimelineName = Workprint;
        card.Sources[1].RunTimeTicks = Runtime;
        await legacy.SaveAsync();
        using (var progress = Service(Load()))
        {
            await progress.StartAsync(default);
            var state = State(_first, _card);
            state.PlaybackPositionTicks = 222;
            state.LastPlayedDate = DateTime.UtcNow;
            _data.Raise(d => d.UserDataSaved += null, new UserDataSaveEventArgs { Item = _card, UserId = _first.Id,
                UserData = state, SaveReason = UserDataSaveReason.PlaybackFinished });
            await progress.StopAsync(default);
        }
        using var restarted = Service(Load());
        restarted.Recover(default);
        Assert.Equal(222, State(_first, _local).PlaybackPositionTicks);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SurvivingCardRequiresFreshPerViewerEvidenceAcrossRepairAndRebuild(bool previouslyJournaled, bool missingAtRebuild)
    {
        var legacy = Load();
        var card = AddOriginal(legacy);
        _card.ProviderIds["FederationKey"] = card.Key;
        _library.Setup(l => l.GetNewItemId(card.FederationPath, typeof(Movie))).Returns(_card.Id);
        State(_first, _card).PlaybackPositionTicks = 111;
        State(_first, _card).LastPlayedDate = DateTime.UtcNow.AddDays(-1);
        State(_second, _card).Played = true;
        if (previouslyJournaled)
        {
            using var old = Service(legacy);
            Assert.True(old.Checkpoint([_card], default));
        }
        card.AddSource("b", Guid.NewGuid(), 1);
        card.Sources[1].TimelineName = Workprint;
        card.Sources[1].RunTimeTicks = Runtime;
        await legacy.SaveAsync();

        var repaired = Load();
        Assert.Equal(Theatrical, Assert.Single(repaired.GetEntryByKey(card.Key)!.Sources).TimelineName);
        Assert.Equal(Workprint, repaired.GetAllEntries().Single(e => e.Key != card.Key).Metadata.Name);
        repaired.PruneServerSources("Movies", "b", []);
        await repaired.SaveAsync(); // no sibling remains to infer the split from
        var restarted = Load();
        if (missingAtRebuild)
        {
            using var progress = Service(restarted);
            Assert.True(progress.Checkpoint([], default));
        }
        else
        {
            using var progress = Service(restarted);
            progress.Recover(default);
            Assert.Equal(0, State(_first, _local).PlaybackPositionTicks);
            Assert.True(progress.Checkpoint([_card], default));
            progress.Recover(default);
            Assert.Equal(0, State(_first, _local).PlaybackPositionTicks);
            Assert.False(State(_second, _local).Played);
            Assert.Equal(111, State(_first, _card).PlaybackPositionTicks);
            Assert.True(State(_second, _card).Played);
        }

        restarted.ClearMapping("Movies");
        Assert.Equal(card.Key, AddOriginal(restarted).Key);
        await restarted.SaveAsync(); // Jellyfin kept the native user rows under the same id
        using (var rebuilt = Service(Load()))
        {
            await rebuilt.StartAsync(default);
            void Signal(UserDataSaveReason reason) => _data.Raise(d => d.UserDataSaved += null, new UserDataSaveEventArgs
                { Item = _card, UserId = _first.Id, UserData = State(_first, _card), SaveReason = reason });
            Assert.True(rebuilt.Checkpoint([_card], default));
            Signal(UserDataSaveReason.PlaybackFinished); // late pre-split stop
            State(_first, _card).Played = true;
            Signal(UserDataSaveReason.TogglePlayed); // a watched toggle cannot vouch for an old position
            State(_first, _card).Played = false;
            State(_first, _card).LastPlayedDate = DateTime.UtcNow;
            Signal(UserDataSaveReason.PlaybackStart); // still the inherited position
            rebuilt.Recover(default);
            Assert.Equal(0, State(_first, _local).PlaybackPositionTicks);
            State(_first, _card).PlaybackPositionTicks = 222;
            Signal(UserDataSaveReason.PlaybackProgress);
            Assert.True(rebuilt.Checkpoint([_card], default));
            await rebuilt.StopAsync(default);
        }
        using var final = Service(Load());
        final.Recover(default);
        Assert.Equal(222, State(_first, _local).PlaybackPositionTicks);
        Assert.Equal(0, State(_first, _other).PlaybackPositionTicks);
        Assert.False(State(_second, _local).Played);
        Assert.True(State(_second, _card).Played);
    }

    public void Dispose() => Directory.Delete(_dir, true);
}
