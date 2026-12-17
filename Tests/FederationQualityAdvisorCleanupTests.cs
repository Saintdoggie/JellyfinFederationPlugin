using System;
using System.IO;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class FederationQualityAdvisorCleanupTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly FederationItemCache _cache = new(NullLogger<FederationItemCache>.Instance);
    private readonly Mock<ILibraryManager> _library = new();
    private readonly Mock<IMediaSourceManager> _streams = new();
    private readonly IMediaSourceManager? _previous = BaseItem.MediaSourceManager;
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("quality-cleanup-");
    private readonly Movie _local = new() { Id = Guid.NewGuid(), Name = "Sample", ProviderIds = new() { ["Tmdb"] = "12" },
        RunTimeTicks = TimeSpan.FromMinutes(90).Ticks };
    private readonly WatchProgressService _progress;
    private readonly FederationQualityAdvisorService _advisor;

    public FederationQualityAdvisorCleanupTests()
    {
        var config = _plugin.Configuration;
        config.EnableDedup = config.PreferHigherQualityRemotes = true;
        config.DedupProviderIds = ["Tmdb"];
        config.RemoteServers = [new RemoteServer { Id = "peer", Enabled = true }];
        config.LibraryMappings = [new LibraryMapping { LocalLibraryName = "Movies", RemoteLibrarySources =
            [new RemoteLibrarySource { ServerId = "peer", RemoteLibraryId = "films" }] }];
        _local.Path = Path.Combine(_folder.FullName, "Sample.mkv");
        File.WriteAllBytes(_local.Path, [1, 2]);
        _streams.Setup(m => m.GetMediaStreams(It.IsAny<MediaStreamQuery>())).Returns(Video(1080));
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(new BaseItem[] { _local });
        _library.Setup(l => l.GetItemById(_local.Id)).Returns(_local);
        var root = new Mock<Folder>();
        root.SetupGet(f => f.Children).Returns(new BaseItem[] { new Folder { Name = "Movies", Id = Guid.NewGuid() } });
        _library.Setup(l => l.GetUserRootFolder()).Returns(root.Object);
        var factory = Mock.Of<IRemoteServerClientFactory>();
        var manager = new FederationLibraryManager(_library.Object, NullLogger<FederationLibraryManager>.Instance,
            factory, _cache, new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, factory), Mock.Of<IMediaStreamRepository>());
        _progress = new WatchProgressService(_library.Object, Mock.Of<IUserManager>(), Mock.Of<IUserDataManager>(),
            _cache, NullLogger<WatchProgressService>.Instance, Path.Combine(_folder.FullName, "journal.json"));
        var persistence = new FederationItemPersistenceService(_library.Object, NullLogger<FederationItemPersistenceService>.Instance,
            manager, Mock.Of<IItemPersistenceService>(), progress: _progress);
        _advisor = new FederationQualityAdvisorService(_library.Object, manager, NullLogger<FederationQualityAdvisorService>.Instance,
            _progress, persistence);
        BaseItem.MediaSourceManager = _streams.Object;
    }

    private static MediaStream[] Video(int height) => [new MediaStream { Type = MediaStreamType.Video, Height = height }];

    private FederatedCacheEntry Add(string server, int? height, int priority = 0) =>
        _cache.UpsertByProviderId("Movies", "Tmdb", "12", new BaseItemDto { Name = _local.Name, RunTimeTicks = _local.RunTimeTicks,
            ProviderIds = new() { ["Tmdb"] = "12" }, MediaStreams = height.HasValue ? Video(height.Value) : null },
            server, Guid.NewGuid(), priority, "Movie");

    [Theory]
    [InlineData(720)]
    [InlineData(null)]
    public async Task PrunedPrimaryCannotLendIts4KStreamsToTheSurvivor(int? survivorHeight)
    {
        var entry = Add("departed", 2160);
        Assert.Same(entry, Add("peer", survivorHeight, 1));
        _cache.PruneServerSources("Movies", "departed", Array.Empty<Guid>());
        Assert.Equal("peer", Assert.Single(entry.GetSourcesSnapshot()).ServerId);
        Assert.Equal(1080, FederationQualityAdvisorService.BestVideoStream(_local.GetMediaStreams()).Height);
        Assert.Equal(survivorHeight ?? 0, FederationQualityAdvisorService.BestVideoStream(entry.GetPrimarySource()!.MediaStreams).Height);
        var candidates = _advisor.FindUpgrades();
        await AssertKept();
        Assert.Empty(candidates);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Exact4KOwnerQualifiesEvenIfRowPreviouslyDescribed720p(bool prune)
    {
        if (prune) Add("departed", 720);
        var entry = Add("peer", 2160, 1);
        if (prune) _cache.PruneServerSources("Movies", "departed", Array.Empty<Guid>());
        var candidate = Assert.Single(_advisor.FindUpgrades());
        Assert.Equal(Assert.Single(entry.GetSourcesSnapshot()).RemoteItemId, candidate.RemoteId);
        Assert.Equal(1080, candidate.LocalHeight);
        Assert.Equal(2160, candidate.RemoteHeight);
        var result = await _advisor.RemoveLocalCopiesAsync([_local.Id.ToString()], default);
        Assert.True(Assert.Single(result.Items).Success);
        _library.Verify(l => l.DeleteItem(_local, It.Is<DeleteOptions>(o => o.DeleteFileLocation)), Times.Once);
    }

    [Theory]
    [InlineData("downgrade")]
    [InlineData("still-better")]
    [InlineData("no-streams")]
    [InlineData("revision")]
    [InlineData("ownership")]
    [InlineData("swap")]
    [InlineData("changed-tracks")]
    [InlineData("native-id")]
    [InlineData("local-change")]
    public async Task ChangeDuringFinalLibraryLookupKeepsLocalFile(string change)
    {
        var entry = Add("peer", 2160);
        var source = Assert.Single(entry.GetSourcesSnapshot());
        if (change == "native-id")
        {
            _plugin.Configuration.RemoteServers[0].Kind = ServerKind.Plex;
            entry.SetNativeId("peer", source.RemoteItemId, "12");
        }
        Assert.Single(_advisor.FindUpgrades());
        var reads = 0;
        _streams.Setup(m => m.GetMediaStreams(It.IsAny<MediaStreamQuery>())).Returns(() =>
        {
            if (++reads == 2)
            {
                switch (change)
                {
                    case "downgrade": source.MediaStreams = Video(720); break;
                    case "still-better": source.MediaStreams = Video(1440); break;
                    case "no-streams": source.MediaStreams = null; break;
                    case "revision": source.LinkedRevision = new string('A', 64); break;
                    case "ownership": source.ProviderIds = null; break;
                    case "changed-tracks": source.MediaStreams = [.. Video(2160), new MediaStream { Type = MediaStreamType.Audio }]; break;
                    case "native-id": entry.SetNativeId("peer", source.RemoteItemId, "34"); break;
                    case "swap":
                        _cache.PruneServerSources("Movies", "peer", Array.Empty<Guid>());
                        Add("peer", 2160);
                        break;
                    case "local-change": return Video(720);
                }
            }
            return Video(1080);
        });
        await AssertKept();
        Assert.Equal(2, reads);
    }

    [Theory]
    [InlineData("no-local-video")]
    [InlineData("missing-provider")]
    [InlineData("conflicting-provider")]
    [InlineData("re-export")]
    [InlineData("missing-on-refresh")]
    [InlineData("wrong-item")]
    public async Task UncertainEvidenceIsNotAnUpgrade(string problem)
    {
        var entry = Add("peer", 2160);
        var source = Assert.Single(entry.GetSourcesSnapshot());
        switch (problem)
        {
            case "no-local-video":
                _streams.Setup(m => m.GetMediaStreams(It.IsAny<MediaStreamQuery>())).Returns(Array.Empty<MediaStream>());
                break;
            case "missing-provider": source.ProviderIds = null; break;
            case "conflicting-provider": source.ProviderIds = new() { ["Tmdb"] = "13" }; break;
            case "re-export": source.ProviderIds = new() { ["Tmdb"] = "12", ["FederationKey"] = "remote" }; break;
            case "wrong-item":
            case "missing-on-refresh":
                entry.UpdateFromRemote(new BaseItemDto { Name = _local.Name, RunTimeTicks = _local.RunTimeTicks,
                    Id = problem == "wrong-item" ? Guid.NewGuid() : source.RemoteItemId,
                    ProviderIds = new() { ["Tmdb"] = "12" }, MediaStreams = problem == "wrong-item" ? Video(2160) : null },
                    "peer", source.RemoteItemId, 0);
                break;
        }
        Assert.Empty(_advisor.FindUpgrades());
        await AssertKept();
    }

    [Fact]
    public async Task MergedNativeIdIsNotProofOfTheSurvivingExternalCopy()
    {
        _plugin.Configuration.RemoteServers[0].Kind = ServerKind.Plex;
        var entry = Add("departed", 2160);
        entry.SetNativeId("departed", entry.GetPrimarySource()!.RemoteItemId, "12");
        Add("peer", 2160, 1);
        _cache.PruneServerSources("Movies", "departed", Array.Empty<Guid>());
        Assert.Empty(_advisor.FindUpgrades());
        await AssertKept();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyConfirmedSingleCopyEvidenceSurvivesCacheReload(bool singleCopy)
    {
        var path = Path.Combine(_folder.FullName, "cache.json");
        _cache.Initialize(path);
        var entry = Add("peer", 2160);
        if (!singleCopy)
            entry.UpdateFromRemote(new BaseItemDto { Name = _local.Name, RunTimeTicks = _local.RunTimeTicks,
                ProviderIds = new() { ["Tmdb"] = "12" }, MediaStreams = Video(2160), MediaSources = [new(), new()] },
                "peer", entry.GetPrimarySource()!.RemoteItemId, 0);
        await _cache.SaveAsync();
        _cache.ClearMapping("Movies");
        _cache.Initialize(path);
        Assert.NotNull(_cache.GetEntryByKey(entry.Key));
        Assert.Equal(singleCopy, _advisor.FindUpgradeFor(_local.Id.ToString()) != null);
    }

    [Fact]
    public void RemovalWhileReadingLocalStreamsInvalidatesTheReview()
    {
        Add("peer", 2160);
        _streams.Setup(m => m.GetMediaStreams(It.IsAny<MediaStreamQuery>())).Returns(() =>
        {
            _cache.ClearMapping("Movies");
            return Video(1080);
        });
        Assert.Empty(_advisor.FindUpgrades());
    }

    private async Task AssertKept()
    {
        var result = await _advisor.RemoveLocalCopiesAsync([_local.Id.ToString()], default);
        _library.Verify(l => l.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
        Assert.False(Assert.Single(result.Items).Success);
        Assert.Equal(0, result.ReclaimedBytes);
    }

    public void Dispose()
    {
        BaseItem.MediaSourceManager = _previous!;
        _progress.Dispose();
        _plugin.Dispose();
        _folder.Delete(true);
    }
}
