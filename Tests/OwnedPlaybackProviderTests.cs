using System;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using Xunit.Abstractions;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class OwnedPlaybackProviderTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly FederationItemCache _cache = new(NullLogger<FederationItemCache>.Instance);
    private readonly Mock<IRemoteServerClientFactory> _clients = new();
    private readonly Movie _movie = new() { Id = Guid.NewGuid(), Name = "Owned", Container = "mkv" };
    private readonly AuthorizationInfo _viewer = new()
    {
        User = new User("viewer", "auth", "reset") { Id = Guid.NewGuid() },
        Client = "Jellyfin Android TV", DeviceId = "tv"
    };
    private readonly FederationMediaSourceProvider _provider;
    private readonly FederationLibraryManager _manager;
    private readonly Mock<ILibraryManager> _library = new();
    private readonly Mock<IAuthorizationContext> _auth = new();
    private readonly ITestOutputHelper _output;
    private DefaultHttpContext _context = new();

    public OwnedPlaybackProviderTests(ITestOutputHelper output)
    {
        _output = output;
        _viewer.IsAuthenticated = true;
        _viewer.User!.AddDefaultPermissions();
        _plugin.Configuration.LocalTranscodeRestriction = LocalTranscodeRestriction.BlockAll;
        _plugin.Configuration.LibraryMappings.Add(new LibraryMapping { LocalLibraryName = "Movies", Enabled = true });
        _movie.ProviderIds["Imdb"] = "tt7700001";
        _library.Setup(l => l.GetItemById(_movie.Id)).Returns(_movie);
        _manager = new FederationLibraryManager(_library.Object, NullLogger<FederationLibraryManager>.Instance,
            _clients.Object, _cache, new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, _clients.Object),
            Mock.Of<IMediaStreamRepository>());
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.SetupGet(a => a.HttpContext).Returns(() => _context);
        _auth.Setup(a => a.GetAuthorizationInfo(It.IsAny<HttpContext>())).ReturnsAsync(_viewer);
        _provider = new FederationMediaSourceProvider(NullLogger<FederationMediaSourceProvider>.Instance, _manager,
            accessor.Object, _auth.Object, new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance, _cache))
        {
            OwnStreams = _ => [new MediaStream { Type = MediaStreamType.Video, Codec = "hevc", Height = 1080 },
                new MediaStream { Type = MediaStreamType.Audio, Codec = "aac", Channels = 2 }]
        };
    }

    public void Dispose()
    {
        ViewerCopyBinding.Shared.Forget(_viewer.UserId, _viewer.DeviceId, _movie.Id);
        OwnedTitleFriendCopies.Shared.Forget(_viewer.UserId, _viewer.DeviceId, _movie.Id);
        _plugin.Dispose();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task NamedLocalPlayOrSeek_DoesNotWaitForPreviouslyOfferedPeer(bool negotiation, bool route)
    {
        var slow = new Peer(500);
        var id = FederationMediaSourceProvider.BuildSourceId(AddPeer("slow", slow));
        OwnedTitleFriendCopies.Shared.Remember(_viewer.UserId, _viewer.DeviceId, _movie.Id, [id]);
        if (negotiation) SetProfile();
        if (route) _context.Request.RouteValues["mediaSourceId"] = _movie.Id.ToString("N");
        else _context.Request.QueryString = new QueryString($"?mediaSourceId={_movie.Id:N}");

        var watch = Stopwatch.StartNew();
        var sources = await _provider.GetMediaSources(_movie, CancellationToken.None);
        _output.WriteLine($"Provider: {watch.Elapsed.TotalMilliseconds:F2} ms; slow peer calls: {slow.Calls}");
        Assert.Equal(0, slow.Calls);
        Assert.Empty(sources);
        Assert.Contains(id, OwnedTitleFriendCopies.Shared.Offered(_viewer.UserId, _viewer.DeviceId, _movie.Id)!);
    }

    [Fact]
    public async Task UnnamedFollowUp_OnlyPreflightsThePreviouslyOfferedCopies()
    {
        var slow = new Peer(500);
        AddPeer("unavailable", slow);
        var first = FederationMediaSourceProvider.BuildSourceId(AddPeer("first", new Peer(0)));
        var second = FederationMediaSourceProvider.BuildSourceId(AddPeer("second", new Peer(0)));
        OwnedTitleFriendCopies.Shared.Remember(_viewer.UserId, _viewer.DeviceId, _movie.Id, [first, second]);

        var sources = await _provider.GetMediaSources(_movie, CancellationToken.None);
        Assert.Equal(0, slow.Calls);
        Assert.Equal(new[] { first, second }.Order(), sources.Select(s => s.Id).Order());
    }

    [Fact]
    public async Task NamedRemoteSeek_ResolvesOnlyTheOfferedServerOnNativeTv()
    {
        var slow = new Peer(500);
        AddPeer("slow", slow);
        var id = FederationMediaSourceProvider.BuildSourceId(AddPeer("chosen", new Peer(0)));
        OwnedTitleFriendCopies.Shared.Remember(_viewer.UserId, _viewer.DeviceId, _movie.Id, [id]);
        _context.Request.QueryString = new QueryString($"?MediaSourceId={id}");

        var watch = Stopwatch.StartNew();
        var source = Assert.Single(await _provider.GetMediaSources(_movie, CancellationToken.None));
        _output.WriteLine($"Provider: {watch.Elapsed.TotalMilliseconds:F2} ms; slow peer calls: {slow.Calls}");
        Assert.Equal(id, source.Id);
        Assert.True(source.SupportsDirectPlay);
        Assert.Contains("chosen.example", source.Path);
        Assert.Equal(0, slow.Calls);
    }

    [Fact]
    public async Task ManualTvPick_WaitsForChosenServerInsteadOfAnotherLinkedUpgrade()
    {
        var slow = new Peer(1100);
        AddPeer("slow", slow, linked: true);
        var id = FederationMediaSourceProvider.BuildSourceId(AddPeer("chosen", new Peer(700)));
        SetProfile("h264,hevc");
        // The filter diverts version-list picks to preserve Jellyfin's local fallback.
        _context.Items[OwnedTitleFriendCopies.PickKey] = id;
        _context.Request.QueryString = new QueryString($"?MediaSourceId={id}");

        var sources = await _provider.GetMediaSources(_movie, CancellationToken.None);
        Assert.Equal(0, slow.Calls);
        var picked = Assert.Single(sources);
        Assert.Equal(id, picked.Id);
        Assert.True(picked.SupportsDirectPlay);
        Assert.False(picked.SupportsTranscoding);
        Assert.Contains("chosen.example", picked.Path);
        Assert.True(picked.AnalyzeDurationMs is > 0 and <= FastStartTuning.MaxAnalyzeDurationMs);
        Assert.Contains("mediaSourceId=main", picked.Path);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FederatedVersionPick_ResolvesCatalogueAndExactIds(bool managerLookup, bool exact)
    {
        if (!managerLookup) AddPeer("primary", new Peer(0));
        var remote = AddPeer("versions", new Peer(0, multiple: true));
        _movie.ProviderIds["FederationKey"] = _cache.GetEntriesForMapping("Movies").Single().Key;
        var id = exact ? FederationMediaSourceProvider.BuildSourceId(remote, "alternate")
            : FederationMediaSourceNameFilter.BuildAlternate(remote, "versions", null).Id;
        var inner = new Mock<IMediaSourceManager>();
        inner.Setup(m => m.GetPlaybackMediaSources(_movie, null!, false, false, It.IsAny<CancellationToken>()))
            .Returns(async () => (await _provider.GetMediaSources(_movie, CancellationToken.None)).ToList());
        var manager = new FederationMediaSourceManager(inner.Object, Mock.Of<IHttpContextAccessor>(c => c.HttpContext == _context));
        MediaSourceInfo? chosen;
        if (managerLookup)
        {
            _plugin.Configuration.LocalTranscodeRestriction = LocalTranscodeRestriction.AlwaysAllow;
            chosen = await manager.GetMediaSource(_movie, id, null!, false, CancellationToken.None);
        }
        else
        {
            SetProfile();
            _context.Request.QueryString = new QueryString($"?MediaSourceId={id}");
            chosen = (await _provider.GetMediaSources(_movie, CancellationToken.None)).SingleOrDefault(s => s.Id == id);
        }
        Assert.NotNull(chosen);
        Assert.Equal(id, chosen.Id);
        Assert.Contains("versions.example", chosen.Path);
        Assert.Contains(exact ? "mediaSourceId=alternate" : "mediaSourceId=main", chosen.Path);
    }

    private async Task<MediaSourceInfo[]> VersionList(params MediaSourceInfo[] extras)
    {
        using var services = new ServiceCollection().AddSingleton(_auth.Object).AddSingleton(_library.Object)
            .AddSingleton(_manager).AddSingleton(new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance, _cache))
            .AddTransient<FederationMediaSourceNameFilter>().BuildServiceProvider();
        _context.RequestServices = services;
        var dto = new BaseItemDto { Id = _movie.Id, MediaSources = [new MediaSourceInfo { Id = _movie.Id.ToString("N"), Name = "Original" }, .. extras] };
        var action = new ActionContext(_context, new RouteData(), new ActionDescriptor());
        var result = new ObjectResult(new[] { dto });
        var executing = new ResultExecutingContext(action, [], result, this);
        await services.GetRequiredService<FederationMediaSourceNameFilter>().OnResultExecutionAsync(executing,
            () => Task.FromResult(new ResultExecutedContext(action, [], result, this)));
        return dto.MediaSources!.ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VersionList_OnlyShowsAvailableCopiesForThisViewer(bool federated)
    {
        var peer = new Peer(0);
        AddPeer("primary", peer);
        AddPeer("blocked", peer, linked: true);
        AddPeer("hidden", peer, linked: true);
        AddPeer("offline", peer);
        var visible = AddPeer("available", peer);
        if (federated) _movie.ProviderIds["FederationKey"] = _cache.GetEntriesForMapping("Movies").Single().Key;
        _manager.GetServer("blocked")!.FriendUserAccessRules.Add(new RemoteUserAccessRule
        {
            RemoteUserId = _viewer.UserId.ToString("N"), Mode = RemoteUserAccessMode.Blocked
        });
        _manager.GetServer("hidden")!.LinkCatalog = LinkCatalogDirection.OnlyMineGoes;
        var persistence = new FederationItemPersistenceService(_library.Object, NullLogger<FederationItemPersistenceService>.Instance,
            _manager, Mock.Of<IItemPersistenceService>());
        using var availability = new FederationAvailabilityService(NullLogger<FederationAvailabilityService>.Instance, _clients.Object,
            new ExternalCatalogRegistry([]), persistence);
        availability.RecordResult(_manager.GetServer("offline")!, false, "offline");
        availability.RecordResult(_manager.GetServer("offline")!, false, "offline");
        FederationItemPersistenceService.AvailabilityOverride = availability;
        try
        {
            var listed = await VersionList();
            Assert.Contains(listed, s => s.Id == FederationMediaSourceProvider.BuildSourceId(visible));
            Assert.Equal(3, listed.Length);
            if (federated) Assert.Equal("Auto", listed[0].Name);
            Assert.DoesNotContain(listed, s => s.Name.Contains("BLOCKED") || s.Name.Contains("HIDDEN") || s.Name.Contains("OFFLINE"));
            _viewer.User!.Id = Guid.NewGuid();
            Assert.Contains(await VersionList(), s => s.Name.Contains("BLOCKED"));
            Assert.Equal(0, peer.Calls);
        }
        finally { FederationItemPersistenceService.AvailabilityOverride = null; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeniedPrimary_NeverDescribesOrPlaysTheDeniedFile(bool hasFallback)
    {
        var blocked = new Peer(0);
        AddPeer("blocked", blocked);
        _manager.GetServer("blocked")!.FriendUserAccessRules.Add(new RemoteUserAccessRule
        {
            RemoteUserId = _viewer.UserId.ToString("N"), Mode = RemoteUserAccessMode.Blocked
        });
        if (hasFallback) AddPeer("allowed", new Peer(0));
        _movie.ProviderIds["FederationKey"] = _cache.GetEntriesForMapping("Movies").Single().Key;
        var listed = await VersionList();
        SetProfile();
        var playable = await _provider.GetMediaSources(_movie, CancellationToken.None);
        Assert.Equal(0, blocked.Calls);
        if (hasFallback)
        {
            var auto = Assert.Single(playable);
            Assert.Equal(_movie.Id.ToString("N"), auto.Id);
            Assert.Contains("allowed.example", auto.Path);
            Assert.Equal(auto.Id, Assert.Single(listed).Id);
            Assert.Contains("ALLOWED", listed[0].Name);
        }
        else
        {
            Assert.Empty(playable);
            Assert.Empty(listed);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OwnedCatalogueSelector_ResolvesOnlyNamedPeerEvenBeforeAnOffer(bool profile)
    {
        var unused = new Peer(0);
        AddPeer("unused", unused, linked: true);
        var remote = AddPeer("versions", new Peer(0, multiple: true));
        var id = (await VersionList()).Single(s => s.Name.Contains("VERSIONS")).Id;
        if (profile) SetProfile("h264,hevc");
        _context.Request.RouteValues["mediaSourceId"] = id;
        var selected = Assert.Single(await _provider.GetMediaSources(_movie, CancellationToken.None));
        Assert.Equal(id, selected.Id);
        Assert.Contains("versions.example", selected.Path);
        Assert.Contains("mediaSourceId=main", selected.Path);
        Assert.Equal(0, unused.Calls);

        _context = new DefaultHttpContext();
        _context.Request.QueryString = new QueryString($"?MediaSourceId={id}");
        Assert.Contains("mediaSourceId=main", Assert.Single(await _provider.GetMediaSources(_movie, CancellationToken.None)).Path);
        _manager.GetServer(remote.ServerId)!.FriendUserAccessRules.Add(new RemoteUserAccessRule
        {
            RemoteUserId = _viewer.UserId.ToString("N"), Mode = RemoteUserAccessMode.Blocked
        });
        Assert.Empty(await _provider.GetMediaSources(_movie, CancellationToken.None));
        Assert.Equal(0, unused.Calls);
    }

    [Fact]
    public async Task ManagerLookup_OtherLocalVersionDoesNotRefreshRemoteOffers()
    {
        var peer = new Peer(0);
        var remote = AddPeer("unused", peer);
        OwnedTitleFriendCopies.Shared.Remember(_viewer.UserId, _viewer.DeviceId, _movie.Id, [FederationMediaSourceProvider.BuildSourceId(remote)]);
        var localId = Guid.NewGuid().ToString("N");
        var inner = new Mock<IMediaSourceManager>();
        inner.Setup(m => m.GetMediaSource(_movie, localId, null!, false, It.IsAny<CancellationToken>()))
            .Returns(async () => (await _provider.GetMediaSources(_movie, CancellationToken.None)).SingleOrDefault(s => s.Id == localId));
        await new FederationMediaSourceManager(inner.Object).GetMediaSource(_movie, localId, null!, false, CancellationToken.None);
        Assert.Equal(0, peer.Calls);
    }

    [Fact]
    public async Task OwnedUntaggedCataloguePick_ResolvesWithoutProbingOnLocalPlayback()
    {
        var peer = new Peer(0, multiple: true);
        var remote = AddPeer("versions", peer);
        _movie.ProviderIds.Clear();
        _movie.ProductionYear = 2000;
        _movie.RunTimeTicks = TimeSpan.FromMinutes(95).Ticks;
        _cache.LocalMovies.Add(_movie);
        _cache.UpsertRaw("Movies", remote.ServerId, Guid.NewGuid(), new BaseItemDto
        {
            Name = _movie.Name, ProductionYear = _movie.ProductionYear, RunTimeTicks = _movie.RunTimeTicks
        }, 0, "Movie");
        var id = (await VersionList()).Single(s => s.Name.Contains("VERSIONS")).Id;
        SetProfile();
        Assert.Empty(await _provider.GetMediaSources(_movie, CancellationToken.None));
        Assert.Equal(0, peer.Calls);
        _context.Items[OwnedTitleFriendCopies.PickKey] = id;
        Assert.Contains(await _provider.GetMediaSources(_movie, CancellationToken.None),
            s => s.Id == id && s.Path.Contains("mediaSourceId=main"));
        _context = new DefaultHttpContext();
        _context.Request.QueryString = new QueryString($"?MediaSourceId={id}");
        Assert.Equal(id, Assert.Single(await _provider.GetMediaSources(_movie, CancellationToken.None)).Id);
    }

    [Fact]
    public async Task UnresolvedViewer_OnlyGetsUnrestrictedFederatedSources()
    {
        var restricted = new Peer(0);
        AddPeer("restricted", restricted);
        _manager.GetServer("restricted")!.FriendUserAccessRules.Add(new RemoteUserAccessRule
        {
            RemoteUserId = _viewer.UserId.ToString("N"), Mode = RemoteUserAccessMode.Blocked
        });
        AddPeer("available", new Peer(0));
        _movie.ProviderIds["FederationKey"] = _cache.GetEntriesForMapping("Movies").Single().Key;
        _auth.Setup(a => a.GetAuthorizationInfo(It.IsAny<HttpContext>())).ReturnsAsync(new AuthorizationInfo());
        Assert.Contains("AVAILABLE", Assert.Single(await VersionList()).Name);
        var playable = await _provider.GetMediaSources(_movie, CancellationToken.None);
        Assert.Equal(0, restricted.Calls);
        Assert.Contains("available.example", Assert.Single(playable).Path);
    }

    [Theory]
    [InlineData(false, true, "Jellyfin Web", "Federation prepared web playback", false)]
    [InlineData(true, false, "Jellyfin Android TV", "TV", true)]
    [InlineData(true, true, "Jellyfin Android TV", "TV", false)]
    [InlineData(true, true, "Findroid", null, false)]
    [InlineData(true, true, "Jellyfin Media Player", null, false)]
    [InlineData(true, true, "Jellyfin Web", "HTML Video Player", false)]
    [InlineData(true, true, "Jellyfin Web", "Federation prepared web playback", true)]
    [InlineData(true, true, "Federation adaptive web", null, true)]
    [InlineData(true, true, "Jellyfin Web", null, true)]
    [InlineData(true, true, "", null, true)]
    public async Task SingleUpgrade_OnlyPreparedWebNeedsSeparatePrimarySelector(
        bool adaptive, bool singleUpgrade, string client, string? profile, bool separate)
    {
        _plugin.Configuration.EnableAdaptivePlayback = adaptive;
        _plugin.Configuration.UseSingleUpgrade = singleUpgrade;
        _viewer.Client = client;
        if (profile != null) FederationPlaybackProfileFilter.Set(_context, new DeviceProfile { Name = profile });
        var remote = AddPeer("primary", new Peer(0));
        _movie.ProviderIds["FederationKey"] = _cache.GetEntriesForMapping("Movies").Single().Key;
        var selector = FederationMediaSourceProvider.BuildSourceId(remote);
        var primary = Assert.Single(await _provider.GetMediaSources(_movie, CancellationToken.None));
        Assert.Equal(separate ? selector : _movie.Id.ToString("N"), primary.Id);

        // An explicit file selection stays addressable under either policy.
        _context.Request.QueryString = new QueryString($"?MediaSourceId={selector}");
        var named = Assert.Single(await _provider.GetMediaSources(_movie, CancellationToken.None));
        Assert.Equal(selector, named.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FederatedAuto_StaysOnPlayableEncodingAfterExplicitMainPick(bool singleUpgrade)
    {
        _plugin.Configuration.EnableAdaptivePlayback = singleUpgrade;
        _plugin.Configuration.UseSingleUpgrade = singleUpgrade;
        var remote = AddPeer("versions", new Peer(0, multiple: true, hevcMain: true));
        _movie.ProviderIds["FederationKey"] = _cache.GetEntriesForMapping("Movies").Single().Key;
        var itemId = _movie.Id.ToString("N");
        var baseId = FederationMediaSourceProvider.BuildSourceId(remote);
        SetProfile();
        var initial = await _provider.GetMediaSources(_movie, CancellationToken.None);
        Assert.Contains("mediaSourceId=alternate", initial.Single(s => s.Id == itemId).Path);
        _context.Request.QueryString = new QueryString($"?MediaSourceId={baseId}");
        var named = await _provider.GetMediaSources(_movie, CancellationToken.None);
        Assert.Contains("mediaSourceId=main", named.Single(s => s.Id == baseId).Path);
        _context = new DefaultHttpContext();
        var followUp = await _provider.GetMediaSources(_movie, CancellationToken.None);
        Assert.Contains("mediaSourceId=alternate", followUp.Single(s => s.Id == itemId).Path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VersionList_DropsPreviouslyListedPeerAfterRevocation(bool federated)
    {
        if (federated) AddPeer("primary", new Peer(0));
        var remote = AddPeer("revoked", new Peer(0));
        if (federated) _movie.ProviderIds["FederationKey"] = _cache.GetEntriesForMapping("Movies").Single().Key;
        var previous = (await VersionList()).Single(s => s.Id == FederationMediaSourceProvider.BuildSourceId(remote));
        _manager.GetServer("revoked")!.FriendUserAccessRules.Add(new RemoteUserAccessRule
        {
            RemoteUserId = _viewer.UserId.ToString("N"), Mode = RemoteUserAccessMode.Blocked
        });
        var otherLocal = new MediaSourceInfo { Id = Guid.NewGuid().ToString("N") };
        // An already materialized copy may only retain the original selector id.
        var materialized = new MediaSourceInfo { Id = previous.Id };
        var refreshed = await VersionList(previous, otherLocal, materialized);
        Assert.DoesNotContain(previous.Id, refreshed.Select(s => s.Id));
        Assert.Contains(otherLocal, refreshed);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task VersionList_DropsSelectorAbsentFromSnapshotButKeepsNativeVersions(bool federated, bool hasEntry)
    {
        if (hasEntry) AddPeer("primary", new Peer(0));
        if (federated) _movie.ProviderIds["FederationKey"] = hasEntry ? _cache.GetEntriesForMapping("Movies").Single().Key : "removed";
        var removed = new FederatedSource { ServerId = "removed", RemoteItemId = Guid.NewGuid() };
        var stale = FederationMediaSourceNameFilter.BuildAlternate(removed, "Removed", null);
        var native = new MediaSourceInfo { Id = Guid.NewGuid().ToString("N"), Name = "Director's cut", Type = MediaSourceType.Grouping };

        var nativeHttp = new MediaSourceInfo
        {
            Id = Guid.NewGuid().ToString("N"), Type = MediaSourceType.Grouping,
            Protocol = MediaBrowser.Model.MediaInfo.MediaProtocol.Http,
            SupportsDirectPlay = false, SupportsTranscoding = true, SupportsProbing = true
        };
        // A DTO round trip loses the CLR subclass, and the originating peer
        // may already be absent from the current cache snapshot.
        var materialized = new MediaSourceInfo { Id = stale.Id };
        var refreshed = await VersionList(stale, native, nativeHttp, materialized);

        Assert.DoesNotContain(stale.Id, refreshed.Select(s => s.Id));
        Assert.Contains(nativeHttp, refreshed);
        Assert.Equal(_movie.Id.ToString("N"), refreshed[0].Id);
        Assert.Same(native, refreshed[1]);
        Assert.Equal("Director's cut", native.Name);
        if (!federated) Assert.Equal("Original", refreshed[0].Name);
    }

    [Fact]
    public async Task AutomaticFallback_WaitsForPlayableVersionAndSeeksByItsExactId()
    {
        var remote = AddPeer("versions", new Peer(700, multiple: true));
        SetProfile(); // The TV does not play the owned HEVC file, and conversion is blocked.
        var id = FederationMediaSourceProvider.BuildSourceId(remote, "alternate");
        var offered = await _provider.GetMediaSources(_movie, CancellationToken.None);
        Assert.Contains(offered, source => source.Id == id && source.SupportsDirectPlay);

        _context = new DefaultHttpContext();
        _context.Request.QueryString = new QueryString($"?MediaSourceId={id}");
        var sought = Assert.Single(await _provider.GetMediaSources(_movie, CancellationToken.None));
        Assert.Equal(id, sought.Id);
        Assert.Contains("mediaSourceId=alternate", sought.Path);
        Assert.True(sought.SupportsDirectPlay);
    }

    [Fact]
    public async Task DirectlyPlayableLocalFile_DoesNotWaitForSlowOptionalUpgrade()
    {
        var slow = new Peer(1500);
        AddPeer("slow", slow, linked: true);
        var fast = AddPeer("fast", new Peer(0), linked: true);
        SetProfile("h264,hevc");

        var watch = Stopwatch.StartNew();
        var sources = await _provider.GetMediaSources(_movie, CancellationToken.None);
        _output.WriteLine($"Provider: {watch.Elapsed.TotalMilliseconds:F2} ms; slow peer cancellations: {slow.Cancellations}");
        Assert.Equal(2, slow.Cancellations);
        Assert.Equal(FederationMediaSourceProvider.BuildSourceId(fast), Assert.Single(sources).Id);
    }

    private void SetProfile(string video = "h264") => FederationPlaybackProfileFilter.Set(_context, new DeviceProfile
    {
        DirectPlayProfiles = [new DirectPlayProfile { Type = DlnaProfileType.Video, Container = "mkv,mp4", VideoCodec = video, AudioCodec = "aac" }]
    });

    private FederatedSource AddPeer(string name, Peer peer, bool linked = false)
    {
        var server = new RemoteServer { Id = name, Name = name, Url = $"https://{name}.example", Enabled = true,
            StreamingMode = StreamingMode.Direct, WanCapMode = WanCapMode.Off, Linked = linked };
        _plugin.Configuration.RemoteServers.Add(server);
        var remoteId = Guid.NewGuid();
        var entry = _cache.UpsertByProviderId("Movies", "imdb", "tt7700001", new BaseItemDto
        {
            Id = remoteId, Name = "Owned", MediaStreams = [new MediaStream { Type = MediaStreamType.Video, Height = 2160 }]
        }, server.Id, remoteId, _plugin.Configuration.RemoteServers.Count, "Movie");
        _clients.Setup(f => f.GetClient(server.Id)).Returns(new RemoteServerClient(server, NullLogger.Instance,
            new HttpClient(peer) { BaseAddress = new Uri(server.Url) }));
        return entry.GetSourcesSnapshot().Single(s => s.ServerId == server.Id);
    }

    private sealed class Peer(int delayMs, bool multiple = false, bool hevcMain = false) : HttpMessageHandler
    {
        public int Calls;
        public int Cancellations;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            try
            {
                await Task.Delay(delayMs, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref Cancellations);
                throw;
            }
            const string Main = """{"Id":"main","Container":"mp4","MediaStreams":[{"Type":"Video","Codec":"h264"},{"Type":"Audio","Codec":"aac","Channels":2}]}""";
            var versions = hevcMain ? Main.Replace("h264", "hevc", StringComparison.Ordinal) : Main;
            if (multiple) versions += "," + Main.Replace("main", "alternate", StringComparison.Ordinal);
            var body = request.Method == HttpMethod.Post ? """{"Token":"test"}""" : "{\"MediaSources\":[" + versions + "]}";
            return new HttpResponseMessage { Content = new StringContent(body) };
        }
    }
}
