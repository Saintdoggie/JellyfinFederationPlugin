using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

/// <summary>
/// Regression tests for the "federated items show up but won't play" bug.
///
/// Federated items used to be created with Path left null. Jellyfin builds an item's
/// static media source from Path in BaseItem.GetVersionInfo, and with no path it
/// stamps that source Type = MediaSourceType.Placeholder with no path, container or
/// streams. Two things then go wrong at once: the client is handed a source that is
/// by definition unplayable, and MediaSourceManager.GetPlaybackMediaSources skips its
/// EnableRemoteContentProbe pass - the guard is literally
/// `mediaSources[0].Type != MediaSourceType.Placeholder` - so the codecs that would
/// have made it playable are never discovered either.
///
/// Stamping the remote stream URL on Path is what makes the static source come out as
/// a real Http source instead, so these assertions are the fix.
/// </summary>
[Collection("PluginInstance")]
public class FederationStreamPathTests : IDisposable
{
    private readonly RealPluginInstance _plugin;
    private readonly FederationItemCache _cache;
    private readonly FederationLibraryManager _manager;
    private readonly WanBandwidthMonitor _bandwidthMonitor;
    private readonly Mock<MediaBrowser.Controller.Persistence.IMediaStreamRepository> _mediaStreamRepository;

    public FederationStreamPathTests()
    {
        _plugin = new RealPluginInstance();
        _cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);

        // BaseItem.LocationType calls the static BaseItem.FileSystem, which only the
        // real server populates. Mirrors Jellyfin's own IsPathFile: anything carrying a
        // non-file:// URI scheme is not a file.
        var fileSystem = new Mock<MediaBrowser.Model.IO.IFileSystem>();
        fileSystem.Setup(f => f.IsPathFile(It.IsAny<string>()))
            .Returns((string p) => !(p.Contains("://", StringComparison.OrdinalIgnoreCase)
                && !p.StartsWith("file://", StringComparison.OrdinalIgnoreCase)));
        MediaBrowser.Controller.Entities.BaseItem.FileSystem = fileSystem.Object;

        var lm = new Mock<ILibraryManager>();
        lm.Setup(x => x.GetNewItemId(It.IsAny<string>(), It.IsAny<Type>()))
            .Returns((string path, Type type) => new Guid(MD5.HashData(Encoding.UTF8.GetBytes(path + "|" + type.FullName))));

        _bandwidthMonitor = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, Mock.Of<IRemoteServerClientFactory>());
        _mediaStreamRepository = new Mock<MediaBrowser.Controller.Persistence.IMediaStreamRepository>();
        _manager = new FederationLibraryManager(
            lm.Object,
            NullLogger<FederationLibraryManager>.Instance,
            Mock.Of<IRemoteServerClientFactory>(),
            _cache,
            _bandwidthMonitor,
            _mediaStreamRepository.Object);
    }

    public void Dispose() => _plugin.Dispose();

    [Fact]
    public void MaterializedSize_DescribesExactSelectedFile_IncludingAfterFailover()
    {
        var server = AddServer();
        var sibling = new RemoteServer { Id = "size-b", Name = "B", Enabled = true, Url = "http://b.example", ApiKey = "key" };
        _plugin.Configuration.RemoteServers.Add(sibling);
        var entry = _cache.UpsertByProviderId("Movies", "imdb", "tt-size", new BaseItemDto
        {
            Name = "Movie", MediaSources = new[] { new MediaSourceInfo { Size = 9_000_000_000L } }
        }, server.Id, Guid.NewGuid(), 0, "Movie");
        _cache.UpsertByProviderId("Movies", "imdb", "tt-size", new BaseItemDto
        {
            Name = "Movie", MediaSources = new[] { new MediaSourceInfo { Size = 123 } }
        }, sibling.Id, Guid.NewGuid(), 1, "Movie");
        Assert.Equal(9_000_000_000L, _manager.MaterializeItem(entry).Size);
        server.Enabled = false;
        Assert.Equal(123, _manager.MaterializeItem(entry).Size);
    }

    [Fact]
    public void LinkedSourceRevision_ChangesTheSignedProxyPathEvenForTheSameItem()
    {
        var server = AddServer();
        var remote = Guid.NewGuid();
        string PathFor(char revision)
        {
            var dto = new BaseItemDto { Name = "Movie", Etag = "linked:" + new string(revision, 64) };
            var entry = _cache.UpsertByProviderId("Movies", "imdb", "tt-revision", dto, server.Id, remote, 0, "Movie");
            return _manager.BuildStaticPath(entry, entry.GetPrimarySource()!)!;
        }
        var first = PathFor('A');
        var other = PathFor('B');
        Assert.Contains("&linkedRevision=" + new string('A', 64), first);
        Assert.NotEqual(first.Split("&sig=")[1], other.Split("&sig=")[1]);
        Assert.False(_manager.IsStoredStaticPathCurrent(first, other, TimeSpan.Zero));
        Assert.False(_manager.IsStoredStaticPathCurrent(first.Replace(new string('A', 64), new string('B', 64)), other, TimeSpan.Zero));
    }

    [Fact]
    public void OfflinePrimary_BindsStaticTracksAndLabelToOnlineSibling_AndRestoresOnRecovery()
    {
        var primary = AddServer();
        var sibling = new RemoteServer { Id = "serverB", Name = "Online copy", Url = "https://online.example", ApiKey = "key", Enabled = true };
        _plugin.Configuration.RemoteServers.Add(sibling);
        var oldId = Guid.NewGuid();
        var liveId = Guid.NewGuid();
        var oldStreams = new[] { new MediaStream { Type = MediaStreamType.Audio, Index = 6, Codec = "truehd" } };
        var liveStreams = new[] { new MediaStream { Type = MediaStreamType.Audio, Index = 1, Codec = "aac" } };
        var entry = _cache.UpsertByProviderId("Movies", "imdb", "tt-offline", new BaseItemDto { Name = "Movie", Container = "mkv", MediaStreams = oldStreams, RunTimeTicks = 100 }, primary.Id, oldId, 0, "Movie");
        _cache.UpsertByProviderId("Movies", "imdb", "tt-offline", new BaseItemDto { Name = "Movie", Container = "mkv", MediaStreams = liveStreams, RunTimeTicks = 200 }, sibling.Id, liveId, 1, "Movie");
        var persistence = new FederationItemPersistenceService(Mock.Of<ILibraryManager>(), NullLogger<FederationItemPersistenceService>.Instance, _manager, Mock.Of<MediaBrowser.Controller.Persistence.IItemPersistenceService>());
        using var availability = new FederationAvailabilityService(NullLogger<FederationAvailabilityService>.Instance, Mock.Of<IRemoteServerClientFactory>(), new ExternalCatalogRegistry(Array.Empty<IExternalCatalogProvider>()), persistence);
        availability.RecordResult(primary, false, "offline");
        availability.RecordResult(primary, false, "offline");
        FederationItemPersistenceService.AvailabilityOverride = availability;
        try
        {
            var item = _manager.MaterializeItem(entry);
            // The first owner's availability can change while Jellyfin
            // creates the database tier, before its streams can be saved.
            availability.RecordResult(primary, true, null);
            _manager.TryPersistMediaStreams(item, entry);
            Assert.Contains($"serverId=serverB&itemId={liveId:N}", item.Path);
            Assert.DoesNotContain("auto=true", item.Path);
            Assert.Equal(200, item.RunTimeTicks);
            Assert.Equal("serverB", item.GetProviderId("FederationSource"));
            Assert.Equal("Online copy", FederationLibraryManager.GetServerNameFromTags(item.Tags));
            _mediaStreamRepository.Verify(r => r.SaveMediaStreams(item.Id, It.Is<IReadOnlyList<MediaStream>>(streams => streams.Single().Index == 1 && streams.Single().Codec == "aac"), It.IsAny<CancellationToken>()), Times.Once);
            var recovered = _manager.MaterializeItem(entry);
            Assert.Contains($"serverId=serverA&itemId={oldId:N}", recovered.Path);
            Assert.Equal(100, recovered.RunTimeTicks);
        }
        finally { FederationItemPersistenceService.AvailabilityOverride = null; }
    }

    [Fact]
    public void TracksFollowTheExactStampedFileWhenOneServerHasTwoCopies()
    {
        var owner = AddServer();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var entry = _cache.UpsertByProviderId("Movies", "imdb", "tt-two", new BaseItemDto
        {
            Name = "Movie", Container = "mp4", MediaStreams = [new MediaStream { Index = 3, Codec = "aac" }]
        }, owner.Id, first, 0, "Movie");
        var item = _manager.MaterializeItem(entry);
        var updated = _cache.UpsertByProviderId("Movies", "imdb", "tt-two", new BaseItemDto
        {
            Name = "Movie", Container = "mkv", MediaStreams = [new MediaStream { Index = 5, Codec = "truehd" }]
        }, owner.Id, second, -1, "Movie");

        Assert.Same(entry, updated);
        Assert.Equal(second, entry.GetPrimarySource()!.RemoteItemId);
        Assert.Contains($"itemId={first:N}", item.Path);
        Assert.True(_manager.TryPersistMediaStreams(item, entry));
        _mediaStreamRepository.Verify(r => r.SaveMediaStreams(item.Id,
            It.Is<IReadOnlyList<MediaStream>>(rows => rows.Single().Index == 3 && rows.Single().Codec == "aac"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SparseFallbackCannotInheritAnotherFilesFormatDurationOrTracks(bool prune)
    {
        var owner = AddServer();
        var fallback = new RemoteServer { Id = "sibling", Name = "Sibling", Enabled = true, ApiKey = "key", Url = "https://sibling.example" };
        _plugin.Configuration.RemoteServers.Add(fallback);
        var entry = _cache.UpsertByProviderId("Movies", "imdb", "tt-sparse", new BaseItemDto
        {
            Name = "Movie", Container = "mkv", RunTimeTicks = 200,
            MediaStreams = [new MediaStream { Index = 1, Codec = "truehd" }]
        }, owner.Id, Guid.NewGuid(), 0, "Movie");
        var live = Guid.NewGuid();
        _cache.UpsertByProviderId("Movies", "imdb", "tt-sparse", new BaseItemDto { Name = "Movie" },
            fallback.Id, live, 1, "Movie");
        if (prune) _cache.PruneServerSources("Movies", owner.Id, []);
        else owner.Enabled = false;

        var item = _manager.MaterializeItem(entry);
        Assert.Contains($"serverId=sibling&itemId={live:N}", item.Path);
        Assert.True(string.IsNullOrEmpty(item.Container));
        Assert.Null(item.RunTimeTicks);
        _manager.TryPersistMediaStreams(item, entry);
        _mediaStreamRepository.Verify(r => r.SaveMediaStreams(item.Id,
            It.Is<IReadOnlyList<MediaStream>>(rows => rows.Count == 0), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void LegacyPrimaryStillUsesTheCachedMediaFieldsWhenPerFileFieldsAreAbsent()
    {
        AddServer();
        var entry = AddEntry("Movie", Guid.NewGuid());
        entry.GetPrimarySource()!.OfficialRating = null;
        entry.Metadata.Container = "mp4";
        entry.Metadata.RunTimeTicks = 300;
        entry.Metadata.MediaStreams = [new MediaStream { Index = 0, Codec = "h264" }];
        var item = _manager.MaterializeItem(entry);
        Assert.Equal("mp4", item.Container);
        Assert.Equal(300, item.RunTimeTicks);
        Assert.True(_manager.TryPersistMediaStreams(item, entry));
        _mediaStreamRepository.Verify(r => r.SaveMediaStreams(item.Id,
            It.Is<IReadOnlyList<MediaStream>>(rows => rows.Single().Codec == "h264"), It.IsAny<CancellationToken>()), Times.Once);
    }

    private RemoteServer AddServer(StreamingMode mode = StreamingMode.Direct)
    {
        var server = new RemoteServer
        {
            Id = "serverA",
            Name = "Friend",
            Url = "http://friend.example:8096",
            ApiKey = "secret-key",
            Enabled = true,
            StreamingMode = mode
        };
        _plugin.Configuration.RemoteServers.Add(server);
        return server;
    }

    private FederatedCacheEntry AddEntry(string itemType, Guid remoteId, string? container = null, MediaStream[]? mediaStreams = null)
    {
        _cache.UpsertRaw(
            "Movies",
            "serverA",
            remoteId,
            new BaseItemDto
            {
                Id = remoteId,
                Name = "Gran Turismo",
                Type = Jellyfin.Data.Enums.BaseItemKind.Movie,
                Container = container,
                MediaStreams = mediaStreams
            },
            0,
            itemType);

        return _cache.GetEntriesForMapping("Movies").First();
    }

    [Fact]
    public void Movie_DirectMode_GetsTheSecretFreeProxyUrlAsPath_SoThePlayButtonShowsAndNoCredentialLeaks()
    {
        // jellyfin-web's canPlay() hides the Play button for any non-Program item
        // with LocationType 'Virtual' - which is exactly what an empty item.Path
        // resolves to. Direct mode used to stamp no Path at all (token-security:
        // the only URL it could build carried the remote's credential), leaving
        // every Direct-mode item permanently without a Play button. The fix: the
        // static Path is now this server's own /Plugins/Federation/Stream proxy
        // gateway - anonymous, credential-free, and valid for any streaming mode -
        // so the button shows AND no credential ever reaches a client.
        var server = AddServer();
        server.WanCapMode = Configuration.WanCapMode.Off;
        var remoteId = Guid.NewGuid();
        var item = _manager.MaterializeItem(AddEntry("Movie", remoteId));

        Assert.Equal(
            $"http://127.0.0.1:8096/Plugins/Federation/Stream?serverId=serverA&itemId={remoteId:N}&sig={_manager.CreateProxySignature("serverA", remoteId, false, null)}",
            item.Path);
        Assert.DoesNotContain("secret-key", item.Path);
        Assert.Equal(LocationType.Remote, item.LocationType);
        Assert.False(item.IsShortcut);
    }

    [Fact]
    public void Movie_DirectMode_WithUniversallyPermissiveUserRule_KeepsStaticPath()
    {
        // Merely having a rule must not remove the Play button for every user.
        // AllLibraries without a rating/item restriction allows this exact item
        // for configured and unconfigured users alike, so one shared path is safe.
        var server = AddServer();
        server.FriendUserAccessRules = new List<Configuration.RemoteUserAccessRule>
        {
            new() { RemoteUserId = Guid.NewGuid().ToString("N"), Mode = Configuration.RemoteUserAccessMode.AllLibraries }
        };
        var remoteId = Guid.NewGuid();
        var item = _manager.MaterializeItem(AddEntry("Movie", remoteId));

        Assert.False(string.IsNullOrEmpty(item.Path));
        Assert.Equal(LocationType.Remote, item.LocationType);
    }

    [Fact]
    public void Movie_DirectMode_WithRuleAllowingThisMappedLibrary_KeepsStaticPathForAllUsers()
    {
        var server = AddServer();
        server.FriendUserAccessRules = new List<Configuration.RemoteUserAccessRule>
        {
            new()
            {
                RemoteUserId = Guid.NewGuid().ToString("N"),
                Mode = Configuration.RemoteUserAccessMode.CertainLibraries,
                LibraryFolderIds = new List<string> { "remote-movies" }
            }
        };
        _plugin.Configuration.LibraryMappings.Add(new Configuration.LibraryMapping
        {
            LocalLibraryName = "Movies",
            RemoteLibrarySources = new List<Configuration.RemoteLibrarySource>
            {
                new() { ServerId = "serverA", RemoteLibraryId = "remote-movies" }
            }
        });

        var item = _manager.MaterializeItem(AddEntry("Movie", Guid.NewGuid()));

        Assert.False(string.IsNullOrEmpty(item.Path));
        Assert.Equal(LocationType.Remote, item.LocationType);
    }

    [Fact]
    public void Movie_DirectMode_WithBlockedUserRule_GetsNoStaticPath()
    {
        var server = AddServer();
        server.FriendUserAccessRules = new List<Configuration.RemoteUserAccessRule>
        {
            new() { RemoteUserId = Guid.NewGuid().ToString("N"), Mode = Configuration.RemoteUserAccessMode.Blocked }
        };
        var item = _manager.MaterializeItem(AddEntry("Movie", Guid.NewGuid()));

        Assert.True(string.IsNullOrEmpty(item.Path));
    }

    [Fact]
    public void Episode_DirectMode_WithSeriesBlockedForAUser_GetsNoStaticPath()
    {
        var server = AddServer();
        var seriesId = Guid.NewGuid();
        var seasonId = Guid.NewGuid();
        var episodeId = Guid.NewGuid();
        var otherSeriesId = Guid.NewGuid();
        var otherEpisodeId = Guid.NewGuid();

        var series = _cache.UpsertRaw("TV", "serverA", seriesId, new BaseItemDto { Id = seriesId, Name = "Show" }, 0, "Series");
        var season = _cache.UpsertRaw("TV", "serverA", seasonId, new BaseItemDto { Id = seasonId, Name = "Season 1" }, 0, "Season", parentKey: series.Key);
        var episode = _cache.UpsertRaw("TV", "serverA", episodeId, new BaseItemDto { Id = episodeId, Name = "Pilot" }, 0, "Episode", parentKey: season.Key);
        var otherSeries = _cache.UpsertRaw("TV", "serverA", otherSeriesId, new BaseItemDto { Id = otherSeriesId, Name = "Other Show" }, 0, "Series");
        var otherEpisode = _cache.UpsertRaw("TV", "serverA", otherEpisodeId, new BaseItemDto { Id = otherEpisodeId, Name = "Other Pilot" }, 0, "Episode", parentKey: otherSeries.Key);

        server.FriendUserAccessRules = new List<Configuration.RemoteUserAccessRule>
        {
            new()
            {
                RemoteUserId = Guid.NewGuid().ToString("N"),
                Mode = Configuration.RemoteUserAccessMode.AllLibraries,
                BlockedItemIds = new List<string> { seriesId.ToString("N") }
            }
        };

        Assert.True(string.IsNullOrEmpty(_manager.MaterializeItem(episode).Path));
        Assert.False(string.IsNullOrEmpty(_manager.MaterializeItem(otherEpisode).Path));
    }

    [Fact]
    public void Movie_ProxyMode_WithPath_ResolvesLocationTypeRemote()
    {
        var server = AddServer(StreamingMode.Proxy);
        _plugin.Configuration.ServerUrl = "https://my-server.example";
        var item = _manager.MaterializeItem(AddEntry("Movie", Guid.NewGuid()));

        // An http path resolves to Remote from BaseItem's own logic. A null path
        // resolves to Virtual instead, which is what made the web client paint
        // federated episodes as "Missing".
        Assert.Equal(LocationType.Remote, item.LocationType);
    }

    [Fact]
    public void Movie_ProxyMode_PointsAtThisServersOwnLoopbackProxyEndpoint_AndIsNotMarkedAShortcut()
    {
        AddServer(StreamingMode.Proxy);
        _plugin.Configuration.ServerUrl = "https://my-server.example";

        var remoteId = Guid.NewGuid();
        var item = _manager.MaterializeItem(AddEntry("Movie", remoteId));

        // Proxy-mode streams are fetched by this server's own transcoder, never by a
        // client directly, so the URL stamped here deliberately stays on loopback
        // rather than the public ServerUrl - going out through a public host/VPS
        // tunnel and back in to reach the same process is pure wasted latency.
        Assert.Equal(
            $"http://127.0.0.1:8096/Plugins/Federation/Stream?serverId=serverA&itemId={remoteId:N}&sig={_manager.CreateProxySignature("serverA", remoteId, false, null)}",
            item.Path);

        // The remote api_key must never reach a client in Proxy mode.
        Assert.DoesNotContain("secret-key", item.Path);

        // Proxy URLs point back at this very server, so the source must not claim to
        // be remote - clients without remote-video support would refuse it.
        Assert.False(item.IsShortcut);
    }

    [Fact]
    public void Movie_ProxyModeWithNoConfiguredServerUrl_StillGetsALoopbackPath()
    {
        AddServer(StreamingMode.Proxy);
        _plugin.Configuration.ServerUrl = string.Empty;

        var remoteId = Guid.NewGuid();
        var item = _manager.MaterializeItem(AddEntry("Movie", remoteId));

        // The internal transcoder-facing URL never depended on the public ServerUrl
        // being configured, so an unconfigured ServerUrl (which still blocks peer
        // handshakes) should no longer block Proxy playback from working.
        Assert.Equal(
            $"http://127.0.0.1:8096/Plugins/Federation/Stream?serverId=serverA&itemId={remoteId:N}&sig={_manager.CreateProxySignature("serverA", remoteId, false, null)}",
            item.Path);
    }

    [Fact]
    public void ProxySignature_IsScopedToServerItemMediaKindAndUser()
    {
        AddServer(StreamingMode.Proxy);
        var itemId = Guid.NewGuid();
        var otherItemId = Guid.NewGuid();
        var userId = Guid.NewGuid().ToString("N");
        var signature = _manager.CreateProxySignature("serverA", itemId, false, userId);

        Assert.True(_manager.ValidateProxySignature("serverA", itemId, false, userId, signature));
        Assert.False(_manager.ValidateProxySignature("serverA", itemId, false, userId, null));
        Assert.False(_manager.ValidateProxySignature("serverA", itemId, false, userId, string.Empty));
        Assert.False(_manager.ValidateProxySignature("missing-server", itemId, false, userId, signature));
        Assert.False(_manager.ValidateProxySignature("serverA", otherItemId, false, userId, signature));
        Assert.False(_manager.ValidateProxySignature("serverA", itemId, true, userId, signature));
        Assert.False(_manager.ValidateProxySignature("serverA", itemId, false, Guid.NewGuid().ToString("N"), signature));
        Assert.False(_manager.ValidateProxySignature("serverA", itemId, false, "not-a-user-id", signature));
        Assert.False(_manager.ValidateProxySignature("serverA", itemId, false, userId, new string('z', 64)));
        Assert.False(_manager.ValidateProxySignature("serverA", itemId, false, userId, signature + "00"));
        Assert.False(_manager.ValidateProxySignature("serverA", itemId, false, userId, signature, download: true));
    }

    [Fact]
    public void ProxySignature_AutoSelectionCannotBeAddedOrRemoved()
    {
        AddServer(StreamingMode.Proxy);
        var itemId = Guid.NewGuid();
        var ordinary = _manager.CreateProxySignature("serverA", itemId, false, null);
        var automatic = _manager.CreateProxySignature("serverA", itemId, false, null, autoSelect: true);

        Assert.True(_manager.ValidateProxySignature("serverA", itemId, false, null, automatic, autoSelect: true));
        Assert.False(_manager.ValidateProxySignature("serverA", itemId, false, null, ordinary, autoSelect: true));
        Assert.False(_manager.ValidateProxySignature("serverA", itemId, false, null, automatic));
    }

    [Fact]
    public void ProxySignature_IsRevokedWhenServerCredentialChangesOrServerIsDisabled()
    {
        var server = AddServer(StreamingMode.Proxy);
        var itemId = Guid.NewGuid();
        var signature = _manager.CreateProxySignature("serverA", itemId, false, null);

        server.ApiKey = "rotated-key";
        Assert.False(_manager.ValidateProxySignature("serverA", itemId, false, null, signature));

        var rotatedSignature = _manager.CreateProxySignature("serverA", itemId, false, null);
        server.Enabled = false;
        Assert.False(_manager.ValidateProxySignature("serverA", itemId, false, null, rotatedSignature));
    }

    [Fact]
    public void ProxySignature_ValidV2_SucceedsWithinLifetime()
    {
        AddServer(StreamingMode.Proxy);
        var itemId = Guid.NewGuid();
        var userId = Guid.NewGuid().ToString("N");
        var mintedAt = new DateTimeOffset(2026, 9, 8, 15, 30, 0, TimeSpan.Zero);
        var signature = _manager.CreateProxySignature("serverA", itemId, false, userId, mintedAt);
        var expUnixHour = (mintedAt.ToUnixTimeSeconds() / 3600) + FederationLibraryManager.ProxySignatureLifetimeHours;
        var payload = $"v2\nserverA\n{itemId:N}\n0\n{userId}\n{expUnixHour}\n0";
        var mac = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes("secret-key"), Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();

        Assert.Equal($"{mac}.{expUnixHour}", signature);
        Assert.True(_manager.ValidateProxySignature("serverA", itemId, false, userId, signature, mintedAt));
        Assert.True(_manager.ValidateProxySignature("serverA", itemId, false, userId, signature, mintedAt.AddHours(23)));
    }

    [Fact]
    public void ProxySignature_ExpiredV2_Fails()
    {
        AddServer(StreamingMode.Proxy);
        var itemId = Guid.NewGuid();
        var mintedAt = new DateTimeOffset(2026, 9, 8, 15, 30, 0, TimeSpan.Zero);
        var signature = _manager.CreateProxySignature("serverA", itemId, false, null, mintedAt);

        Assert.False(_manager.ValidateProxySignature("serverA", itemId, false, null, signature, mintedAt.AddHours(24)));
        Assert.False(_manager.ValidateProxySignature("serverA", itemId, false, null, signature, mintedAt.AddHours(48)));
    }

    [Fact]
    public void ProxySignature_TamperedExpiry_Fails()
    {
        AddServer(StreamingMode.Proxy);
        var itemId = Guid.NewGuid();
        var mintedAt = new DateTimeOffset(2026, 9, 8, 15, 30, 0, TimeSpan.Zero);
        var signature = _manager.CreateProxySignature("serverA", itemId, false, null, mintedAt);
        var separator = signature.LastIndexOf('.');
        var mac = signature.Substring(0, separator);
        var expUnixHour = long.Parse(signature.Substring(separator + 1), System.Globalization.CultureInfo.InvariantCulture);
        var tampered = $"{mac}.{expUnixHour + 48}";

        Assert.False(_manager.ValidateProxySignature("serverA", itemId, false, null, tampered, mintedAt));
        Assert.False(_manager.ValidateProxySignature("serverA", itemId, false, null, tampered, mintedAt.AddHours(23)));
    }

    [Fact]
    public void ProxySignature_ItemMismatch_StillFails()
    {
        AddServer(StreamingMode.Proxy);
        var itemId = Guid.NewGuid();
        var otherItemId = Guid.NewGuid();
        var mintedAt = new DateTimeOffset(2026, 9, 8, 15, 30, 0, TimeSpan.Zero);
        var signature = _manager.CreateProxySignature("serverA", itemId, false, null, mintedAt);

        Assert.False(_manager.ValidateProxySignature("serverA", otherItemId, false, null, signature, mintedAt));
    }

    [Fact]
    public void ProxySignature_LegacyV1WithoutExpiry_IsRefused()
    {
        AddServer(StreamingMode.Proxy);
        var itemId = Guid.NewGuid();
        var userId = Guid.NewGuid().ToString("N");
        var payload = $"v1\nserverA\n{itemId:N}\n0\n{userId}";
        var v1 = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes("secret-key"), Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();

        Assert.Equal(64, v1.Length);
        Assert.False(_manager.ValidateProxySignature("serverA", itemId, false, userId, v1));
        Assert.False(_manager.ValidateProxySignature("serverA", itemId, false, userId, v1, download: true));
    }

    [Fact]
    public void ProxySignature_PlayDoesNotAuthorizeDownload_AndDownloadDoesNotAuthorizePlay()
    {
        AddServer(StreamingMode.Proxy);
        var itemId = Guid.NewGuid();
        var play = _manager.CreateProxySignature("serverA", itemId, false, null);
        var download = _manager.CreateProxySignature("serverA", itemId, false, null, download: true);

        Assert.True(_manager.ValidateProxySignature("serverA", itemId, false, null, play));
        Assert.False(_manager.ValidateProxySignature("serverA", itemId, false, null, play, download: true));
        Assert.True(_manager.ValidateProxySignature("serverA", itemId, false, null, download, download: true));
        Assert.False(_manager.ValidateProxySignature("serverA", itemId, false, null, download));
        Assert.NotEqual(play, download);
    }

    [Fact]
    public void Audio_UsesTheAudioStreamEndpoint_NotTheVideoOne()
    {
        AddServer();
        var remoteId = Guid.NewGuid();
        var entry = AddEntry("Audio", remoteId);
        _manager.MaterializeItem(entry);

        // Direct mode never persists item.Path (see the security test above), so
        // the endpoint-selection logic is exercised against the live URL builder
        // instead - the decision itself is unrelated to the security fix.
        var liveUrl = _manager.BuildPlaybackUrl(entry.ItemType, entry.GetPrimarySource()!);
        Assert.Contains($"/Audio/{remoteId:N}/stream", liveUrl);
    }

    [Theory]
    [InlineData("Series")]
    [InlineData("Season")]
    [InlineData("BoxSet")]
    public void ContainerTypes_NeverGetAStreamPath(string itemType)
    {
        AddServer();
        var item = _manager.MaterializeItem(AddEntry(itemType, Guid.NewGuid()));

        // These are folders, not playable media; giving them a stream URL would make
        // Jellyfin treat a browsable container as a media file.
        Assert.True(string.IsNullOrEmpty(item.Path));
        Assert.False(item.IsShortcut);
    }

    [Fact]
    public void Container_ReportedByTheRemote_IsStampedOnTheItem()
    {
        var server = AddServer();
        server.WanCapMode = Configuration.WanCapMode.Off; // needs a stamped Path/Container - see the comment on the Off test above
        var item = _manager.MaterializeItem(AddEntry("Movie", Guid.NewGuid(), container: "mkv"));

        // Lets Jellyfin certify direct play immediately instead of waiting on a probe.
        Assert.Equal("mkv", item.Container);
    }

    [Theory]
    [InlineData("mkv", "mkv")]
    [InlineData("matroska,webm", "mkv")]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", "mp4")]
    [InlineData("mp4", "mp4")]
    [InlineData("mpegts", "mpegts")]
    [InlineData("ts", "mpegts")]
    [InlineData(null, null)]
    [InlineData("", null)]
    public void NormalizeContainerFamily_MapsFfprobeAliasesOntoADemuxerFamily(string? container, string? expected)
    {
        Assert.Equal(expected, FederationLibraryManager.NormalizeContainerFamily(container));
    }

    [Fact]
    public void MixedContainerSiblings_BindStaticPathToItsOwnContainer()
    {
        var mkv = new RemoteServer
        {
            Id = "mkv-friend",
            Name = "Mkv",
            Url = "http://mkv.example",
            ApiKey = "mkv-key",
            Enabled = true
        };
        var mp4 = new RemoteServer
        {
            Id = "mp4-friend",
            Name = "Mp4",
            Url = "http://mp4.example",
            ApiKey = "mp4-key",
            Enabled = true
        };
        _plugin.Configuration.RemoteServers.Add(mkv);
        _plugin.Configuration.RemoteServers.Add(mp4);

        var mkvId = Guid.NewGuid();
        var mp4Id = Guid.NewGuid();
        var entry = _cache.UpsertByProviderId(
            "Movies",
            "imdb",
            "tt-mixed-container",
            new BaseItemDto { Id = mkvId, Name = "Mixed", Container = "mkv" },
            mkv.Id,
            mkvId,
            0,
            "Movie");
        _cache.UpsertByProviderId(
            "Movies",
            "imdb",
            "tt-mixed-container",
            new BaseItemDto { Id = mp4Id, Name = "Mixed", Container = "mov,mp4,m4a,3gp,3g2,mj2" },
            mp4.Id,
            mp4Id,
            1,
            "Movie");

        Assert.True(FederationLibraryManager.SourcesHaveMixedContainerFamilies(entry.GetSourcesSnapshot()));
        var item = _manager.MaterializeItem(entry);
        Assert.Equal("mkv", item.Container);
        Assert.Contains("serverId=mkv-friend", item.Path);
        Assert.DoesNotContain("&auto=true", item.Path);
    }

    [Fact]
    public void WanCapMode_DefaultsToAuto_AndUnclassifiedMeansNoCap_SoTheStampedPathIsUncapped()
    {
        // The default for every server, and the state of a brand-new one before the
        // background classifier has had a chance to run even once. Unclassified means
        // "no evidence a cap is needed" (WanBandwidthMonitor.GetEffectiveCapMbps
        // returns null for it, same as confirmed-local), so this is a plain,
        // never-changes-later URL - safe to stamp statically like Off, unlike the
        // confirmed-WAN/Manual cases below whose cap value can genuinely still move.
        var server = AddServer();
        var entry = AddEntry("Movie", Guid.NewGuid(), container: "mkv");
        var item = _manager.MaterializeItem(entry);

        Assert.Equal(Configuration.WanCapMode.Auto, server.WanCapMode);
        // Direct mode now stamps the secret-free proxy-gateway URL (see the Play
        // button test above); the raw-vs-capped decision is exercised via the live
        // URL builder below.
        Assert.Contains("/Plugins/Federation/Stream", item.Path);
        Assert.Equal("mkv", item.Container);

        var liveUrl = _manager.BuildPlaybackUrl(entry.ItemType, entry.GetPrimarySource()!);
        Assert.Contains("Static=true", liveUrl);
        Assert.DoesNotContain("VideoBitrate", liveUrl);
    }

    [Fact]
    public void WanCapMode_Off_StreamsRawSourceUnchanged()
    {
        var server = AddServer();
        server.WanCapMode = Configuration.WanCapMode.Off;
        server.WanMaxBitrateMbps = 12; // ignored in Off mode

        var entry = AddEntry("Movie", Guid.NewGuid(), container: "mkv");
        var item = _manager.MaterializeItem(entry);

        // Direct mode now stamps the proxy-gateway URL (Play button fix), so the
        // raw-vs-capped decision is exercised via the live URL builder instead.
        Assert.Contains("/Plugins/Federation/Stream", item.Path);
        Assert.Equal("mkv", item.Container);

        var liveUrl = _manager.BuildPlaybackUrl(entry.ItemType, entry.GetPrimarySource()!);
        Assert.Contains("Static=true", liveUrl);
        Assert.DoesNotContain("VideoBitrate", liveUrl);
    }

    [Fact]
    public void WanCapMode_Manual_RequestsATranscodedStreamFromTheRemoteInstead_OfTheRawFile()
    {
        var server = AddServer();
        server.WanCapMode = Configuration.WanCapMode.Manual;
        server.WanMaxBitrateMbps = 12;
        server.WanMaxHeight = 1080;

        var remoteId = Guid.NewGuid();
        var entry = AddEntry("Movie", remoteId, container: "mkv");
        var item = _manager.MaterializeItem(entry);

        // Manual is a fixed number an admin can edit at any time - one reason the
        // *stamped* Path is now the mode-independent, secret-free proxy gateway
        // rather than this capped URL: FederationMediaSourceProvider builds a
        // fresh, short-lived, single-item-scoped URL live on every request, so
        // neither staleness nor credential exposure can happen. And regardless,
        // this capped URL carries the remote's federation token in its query
        // string - it must never be written to item.Path, which Jellyfin
        // serializes straight into a client-facing static media source.
        var expectedUrl =
            $"http://friend.example:8096/Videos/{remoteId:N}/stream.mp4"
                + "?api_key=secret-key&VideoCodec=h264&AudioCodec=aac&VideoBitrate=11144000&AudioBitrate=256000&MaxHeight=1080";
        Assert.Contains("/Plugins/Federation/Stream", item.Path);
        Assert.DoesNotContain("secret-key", item.Path);
        // Every client-facing URL (stamped proxy path and provider token URL
        // alike) serves the raw source file - the capped transcode URL below is
        // internal-only - so Container matches the remote's original file, not a
        // forced mp4.
        Assert.Equal("mkv", item.Container);

        var liveUrl = _manager.BuildPlaybackUrl(entry.ItemType, entry.GetPrimarySource()!);
        Assert.Equal(expectedUrl, liveUrl);
    }

    [Fact]
    public void WanCapMode_Manual_ButHeightUnset_OmitsTheHeightParamRatherThanCappingResolution()
    {
        var server = AddServer();
        server.WanCapMode = Configuration.WanCapMode.Manual;
        server.WanMaxBitrateMbps = 12;
        server.WanMaxHeight = 0;

        var entry = AddEntry("Movie", Guid.NewGuid());
        var liveUrl = _manager.BuildPlaybackUrl(entry.ItemType, entry.GetPrimarySource()!);

        Assert.DoesNotContain("MaxHeight", liveUrl);
    }

    [Fact]
    public void WanCapMode_DoesNotApplyToAudio()
    {
        var server = AddServer();
        server.WanCapMode = Configuration.WanCapMode.Manual;
        server.WanMaxBitrateMbps = 12;

        var remoteId = Guid.NewGuid();
        var entry = AddEntry("Audio", remoteId);
        var item = _manager.MaterializeItem(entry);

        // Direct mode now stamps the proxy-gateway URL (Play button fix); the "cap
        // never applies to audio" decision is exercised via the live URL builder.
        Assert.Contains("/Plugins/Federation/Stream", item.Path);
        Assert.Contains("audio=true", item.Path);

        var liveUrl = _manager.BuildPlaybackUrl(entry.ItemType, entry.GetPrimarySource()!);
        Assert.Contains("Static=true", liveUrl);
        Assert.DoesNotContain("VideoBitrate", liveUrl);
    }

    [Fact]
    public void WanCapMode_DoesNotApplyInProxyMode()
    {
        var server = AddServer(StreamingMode.Proxy);
        server.WanCapMode = Configuration.WanCapMode.Manual;
        server.WanMaxBitrateMbps = 12;
        _plugin.Configuration.ServerUrl = "https://my-server.example";

        var remoteId = Guid.NewGuid();
        var item = _manager.MaterializeItem(AddEntry("Movie", remoteId));

        // Proxy mode already routes through this server; the WAN cap only concerns
        // Direct mode's own remote-to-remote fetch.
        Assert.Contains("/Plugins/Federation/Stream", item.Path);
        Assert.DoesNotContain("VideoBitrate", item.Path);
    }

    [Fact]
    public void WanCapMode_Auto_ConfirmedSameNetwork_StreamsRawSourceUnchanged()
    {
        var server = AddServer();
        _bandwidthMonitor.SeedForTests(server.Id, isLocalNetwork: true, measuredMbps: null);

        var entry = AddEntry("Movie", Guid.NewGuid());
        var item = _manager.MaterializeItem(entry);

        // Direct mode now stamps the proxy-gateway URL (Play button fix); the
        // decision is exercised via the live URL builder instead.
        Assert.Contains("/Plugins/Federation/Stream", item.Path);

        var liveUrl = _manager.BuildPlaybackUrl(entry.ItemType, entry.GetPrimarySource()!);
        Assert.Contains("Static=true", liveUrl);
    }

    [Fact]
    public void WanCapMode_Auto_ConfirmedWan_ButNotYetMeasured_UsesTheConservativePlaceholderCap()
    {
        var server = AddServer();
        _bandwidthMonitor.SeedForTests(server.Id, isLocalNetwork: false, measuredMbps: null);

        var entry = AddEntry("Movie", Guid.NewGuid());
        var item = _manager.MaterializeItem(entry);

        // Direct mode now stamps the proxy-gateway URL (Play button fix); the
        // WAN-cap decision is still exercised via the live URL builder below.
        Assert.Contains("/Plugins/Federation/Stream", item.Path);

        var liveUrl = _manager.BuildPlaybackUrl(entry.ItemType, entry.GetPrimarySource()!);
        Assert.Contains("VideoBitrate=9244000", liveUrl);
    }

    [Fact]
    public void WanCapMode_Auto_ConfirmedWan_MeasuredFast_UsesMeasuredCapacityWithoutCutoff()
    {
        var server = AddServer();
        _bandwidthMonitor.SeedForTests(server.Id, isLocalNetwork: false, measuredMbps: 80.0);

        var entry = AddEntry("Movie", Guid.NewGuid());
        var liveUrl = _manager.BuildPlaybackUrl(entry.ItemType, entry.GetPrimarySource()!);

        Assert.Contains("VideoBitrate=64344000", liveUrl);
        Assert.DoesNotContain("Static=true", liveUrl);
    }

    [Fact]
    public void WanCapMode_Auto_ConfirmedWan_MeasuredSlow_CapsToTheLargestBitrateThatFits()
    {
        var server = AddServer();
        _bandwidthMonitor.SeedForTests(server.Id, isLocalNetwork: false, measuredMbps: 20.0);

        var remoteId = Guid.NewGuid();
        var entry = AddEntry("Movie", remoteId);
        var liveUrl = _manager.BuildPlaybackUrl(entry.ItemType, entry.GetPrimarySource()!);

        // 20 Mbps measured * 0.85 safety margin = 17 Mbps.
        Assert.Contains("VideoBitrate=15894000", liveUrl);
    }

    [Fact]
    public void WanCapMode_Auto_ConfirmedWan_MeasuredVerySlow_NeverCapsAboveWhatWasMeasured()
    {
        // The 10 Mbps floor used to push a 2 Mbps link up to a 10 Mbps request;
        // the cap may never exceed what was measured.
        var server = AddServer();
        _bandwidthMonitor.SeedForTests(server.Id, isLocalNetwork: false, measuredMbps: 2.0);

        var entry = AddEntry("Movie", Guid.NewGuid());
        var liveUrl = _manager.BuildPlaybackUrl(entry.ItemType, entry.GetPrimarySource()!);

        Assert.DoesNotContain("VideoBitrate=9244000", liveUrl);
    }

    [Fact]
    public void BuildDirectStreamCapQuery_LanOrUncapped_IsEmpty()
    {
        var server = AddServer();
        Assert.Equal(string.Empty, _manager.BuildDirectStreamCapQuery(server, isAudio: false));
    }

    [Fact]
    public void BuildDirectStreamCapQuery_ConfirmedLocalNetwork_IsEmpty()
    {
        var server = AddServer();
        _bandwidthMonitor.SeedForTests(server.Id, isLocalNetwork: true, measuredMbps: null);

        Assert.Equal(string.Empty, _manager.BuildDirectStreamCapQuery(server, isAudio: false));
    }

    [Fact]
    public void BuildDirectStreamCapQuery_ManualWan_RequestsCapAndHeight()
    {
        var server = AddServer();
        server.WanCapMode = Configuration.WanCapMode.Manual;
        server.WanMaxBitrateMbps = 12;
        server.WanMaxHeight = 1080;

        Assert.Equal("&capMbps=12&maxHeight=1080", _manager.BuildDirectStreamCapQuery(server, isAudio: false));
        Assert.Equal(string.Empty, _manager.BuildDirectStreamCapQuery(server, isAudio: true));
    }

    [Fact]
    public void BuildDirectStreamCapQuery_AutoConfirmedWan_UsesEffectiveCap()
    {
        var server = AddServer();
        server.WanMaxHeight = 0;
        _bandwidthMonitor.SeedForTests(server.Id, isLocalNetwork: false, measuredMbps: 20.0);

        Assert.Equal("&capMbps=17", _manager.BuildDirectStreamCapQuery(server, isAudio: false));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(12)]
    public void DirectGatewayLoopback_PreservesExactMediaSource(int? capMbps)
    {
        var itemId = Guid.NewGuid();
        var sourceId = Guid.NewGuid().ToString("N");

        var url = FederationLibraryManager.BuildDirectGatewayLoopbackUrl("http://127.0.0.1:8096", itemId, false, capMbps, 1080, sourceId);

        Assert.Contains("/Videos/" + itemId.ToString("N") + "/stream", url);
        Assert.Contains("MediaSourceId=" + sourceId, url);
        Assert.Equal(capMbps.HasValue, url.Contains("VideoCodec=h264", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildDirectStreamCapQuery_SourceAlreadyUnderCapAndHeight_IsEmpty()
    {
        // Capping a 10 Mbps 1080p file at 20 Mbps/1080p only made the peer
        // re-encode it on its CPU and lose byte-range seeking.
        var server = AddServer();
        server.WanCapMode = Configuration.WanCapMode.Manual;
        server.WanMaxBitrateMbps = 20;
        server.WanMaxHeight = 1080;
        var source = new FederatedSource
        {
            ServerId = "serverA",
            Bitrate = 10_000_000,
            MediaStreams = new[] { new MediaStream { Type = MediaStreamType.Video, Height = 1080 } }
        };

        Assert.Equal(string.Empty, _manager.BuildDirectStreamCapQuery(server, isAudio: false, source));
    }

    [Fact]
    public void BuildDirectStreamCapQuery_SourceOverCapOrTooTallOrUnknown_KeepsCap()
    {
        var server = AddServer();
        server.WanCapMode = Configuration.WanCapMode.Manual;
        server.WanMaxBitrateMbps = 20;
        server.WanMaxHeight = 1080;
        var video4k = new[] { new MediaStream { Type = MediaStreamType.Video, Height = 2160 } };
        var video1080 = new[] { new MediaStream { Type = MediaStreamType.Video, Height = 1080 } };

        Assert.Equal("&capMbps=20&maxHeight=1080", _manager.BuildDirectStreamCapQuery(server, false, new FederatedSource { Bitrate = 59_000_000, MediaStreams = video1080 }));
        Assert.Equal("&capMbps=20&maxHeight=1080", _manager.BuildDirectStreamCapQuery(server, false, new FederatedSource { Bitrate = 15_000_000, MediaStreams = video4k }));
        Assert.Equal("&capMbps=20&maxHeight=1080", _manager.BuildDirectStreamCapQuery(server, false, new FederatedSource { Bitrate = null, MediaStreams = video1080 }));
        Assert.Equal("&capMbps=20&maxHeight=1080", _manager.BuildDirectStreamCapQuery(server, false, new FederatedSource { Bitrate = 10_000_000 }));
    }

    [Fact]
    public void StoredStaticPath_AfterHourTicks_StillCurrent_UntilHalfLifetimeLeft()
    {
        // Every signature carries an expiry hour, so a fresh URL differs from the
        // stored one after each clock hour. That used to rewrite every item on
        // every hourly sync and log a stale-path warning on most plays.
        AddServer();
        var remoteId = Guid.NewGuid();
        var mintedAt = new DateTimeOffset(2026, 10, 14, 9, 5, 0, TimeSpan.Zero);
        string Url(DateTimeOffset at) => $"http://127.0.0.1:8096/Plugins/Federation/Stream?serverId=serverA&itemId={remoteId:N}&sig={_manager.CreateProxySignature("serverA", remoteId, false, null, at)}";
        var stored = Url(mintedAt);

        Assert.NotEqual(stored, Url(mintedAt.AddHours(3)));
        Assert.True(_manager.IsStoredStaticPathCurrent(stored, Url(mintedAt.AddHours(3)), mintedAt.AddHours(3), FederationLibraryManager.StaticPathRefreshMargin));
        Assert.False(_manager.IsStoredStaticPathCurrent(stored, Url(mintedAt.AddHours(13)), mintedAt.AddHours(13), FederationLibraryManager.StaticPathRefreshMargin));

        // Playback only needs it valid right now.
        Assert.True(_manager.IsStoredStaticPathCurrent(stored, Url(mintedAt.AddHours(20)), mintedAt.AddHours(20), TimeSpan.Zero));
        Assert.False(_manager.IsStoredStaticPathCurrent(stored, Url(mintedAt.AddHours(25)), mintedAt.AddHours(25), TimeSpan.Zero));
    }

    [Fact]
    public void StoredStaticPath_DifferentItemServerFlagsOrCredential_IsNotCurrent()
    {
        var server = AddServer();
        var remoteId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 10, 14, 9, 5, 0, TimeSpan.Zero);
        var sig = _manager.CreateProxySignature("serverA", remoteId, false, null, now);
        var stored = $"http://127.0.0.1:8096/Plugins/Federation/Stream?serverId=serverA&itemId={remoteId:N}&sig={sig}";
        var expected = $"http://127.0.0.1:8096/Plugins/Federation/Stream?serverId=serverA&itemId={remoteId:N}&sig={_manager.CreateProxySignature("serverA", remoteId, false, null, now.AddHours(1))}";

        // Anything but the signature differs: not current.
        var otherItem = Guid.NewGuid();
        Assert.False(_manager.IsStoredStaticPathCurrent(stored, $"http://127.0.0.1:8096/Plugins/Federation/Stream?serverId=serverA&itemId={otherItem:N}&sig=x.1", now, TimeSpan.Zero));
        Assert.False(_manager.IsStoredStaticPathCurrent(stored, $"http://127.0.0.1:9000/Plugins/Federation/Stream?serverId=serverA&itemId={remoteId:N}&sig=x.1", now, TimeSpan.Zero));
        Assert.False(_manager.IsStoredStaticPathCurrent(stored.Replace("&sig=", "&audio=true&sig="), expected.Replace("&sig=", "&audio=true&sig="), now, TimeSpan.Zero));

        // Same shape but a forged or legacy signature: not current.
        Assert.False(_manager.IsStoredStaticPathCurrent(stored.Replace(sig, new string('a', 64) + sig.Substring(64)), expected, now, TimeSpan.Zero));
        Assert.False(_manager.IsStoredStaticPathCurrent(stored.Replace(sig, new string('a', 64)), expected, now, TimeSpan.Zero));

        // Rotating the credential revokes it, so it must be restamped.
        Assert.True(_manager.IsStoredStaticPathCurrent(stored, expected, now, TimeSpan.Zero));
        server.ApiKey = "rotated-key";
        Assert.False(_manager.IsStoredStaticPathCurrent(stored, expected, now, TimeSpan.Zero));
        Assert.False(_manager.IsStoredStaticPathCurrent(null, expected, now, TimeSpan.Zero));
    }

    [Fact]
    public void BuildDirectGatewayLoopbackUrl_Lan_UsesStaticTrue()
    {
        var itemId = Guid.NewGuid();
        var url = FederationLibraryManager.BuildDirectGatewayLoopbackUrl("http://127.0.0.1:8096", itemId, audio: false, capMbps: null);

        Assert.Equal($"http://127.0.0.1:8096/Videos/{itemId:N}/stream?Static=true", url);
        Assert.DoesNotContain("VideoBitrate", url);
    }

    [Fact]
    public void BuildDirectGatewayLoopbackUrl_WanCap_RequestsLowerBitrateTranscode()
    {
        var itemId = Guid.NewGuid();
        var url = FederationLibraryManager.BuildDirectGatewayLoopbackUrl(
            "http://127.0.0.1:8096",
            itemId,
            audio: false,
            capMbps: 12,
            maxHeight: 1080);

        Assert.Equal(
            $"http://127.0.0.1:8096/Videos/{itemId:N}/stream.mp4?VideoCodec=h264&AudioCodec=aac&VideoBitrate=11144000&AudioBitrate=256000&MaxHeight=1080",
            url);
        Assert.DoesNotContain("Static=true", url);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(10)]
    [InlineData(12)]
    [InlineData(17)]
    [InlineData(100)]
    [InlineData(int.MaxValue)]
    public void CappedTranscodeBuilders_ReserveAudioAndMuxHeadroomWithinRelayBudget(int capMbps)
    {
        var server = AddServer();
        server.WanCapMode = Configuration.WanCapMode.Manual;
        server.WanMaxBitrateMbps = capMbps;
        var remoteId = Guid.NewGuid();
        var entry = AddEntry("Movie", remoteId);
        var urls = new[]
        {
            _manager.BuildPlaybackUrl(entry.ItemType, entry.GetPrimarySource()!)!,
            FederationLibraryManager.BuildDirectGatewayLoopbackUrl(
                "http://127.0.0.1:8096", remoteId, audio: false, capMbps: capMbps)
        };

        foreach (var url in urls)
        {
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(url).Query);
            var video = long.Parse(query["VideoBitrate"].ToString(), System.Globalization.CultureInfo.InvariantCulture);
            var audio = long.Parse(query["AudioBitrate"].ToString(), System.Globalization.CultureInfo.InvariantCulture);
            var budget = capMbps * 1_000_000L;
            Assert.True(video > 0);
            Assert.Equal(256_000L, audio);
            Assert.True(video + audio <= budget * 95 / 100,
                $"Video {video} + audio {audio} must leave 5% of {budget} bps for muxing and rate variation.");
        }
    }

    [Fact]
    public void BuildDirectGatewayLoopbackUrl_Audio_StaysStaticEvenWhenCapped()
    {
        var itemId = Guid.NewGuid();
        var url = FederationLibraryManager.BuildDirectGatewayLoopbackUrl(
            "http://127.0.0.1:8096",
            itemId,
            audio: true,
            capMbps: 12,
            maxHeight: 1080);

        Assert.Equal($"http://127.0.0.1:8096/Audio/{itemId:N}/stream?Static=true", url);
        Assert.DoesNotContain("VideoBitrate", url);
    }

    [Fact]
    public void MaterializeItem_DoesNotSaveMediaStreamsItself_BecauseTheItemDoesNotExistInTheDbYet()
    {
        // MediaStreamInfos has a foreign key on the item's own BaseItems row, which for
        // a brand-new item is only persisted later by ILibraryManager.CreateItems (see
        // FederationItemPersistenceService) - never inside MaterializeItem itself.
        // Saving here used to throw a FOREIGN KEY constraint failure on every new
        // item's first sync, every time, silently swallowed into a "fall back to a
        // live probe" warning.
        var server = AddServer();
        server.WanCapMode = Configuration.WanCapMode.Off;
        var streams = new[] { new MediaStream { Type = MediaStreamType.Video, Codec = "h264", Index = 0 } };

        _manager.MaterializeItem(AddEntry("Movie", Guid.NewGuid(), container: "mp4", mediaStreams: streams));

        _mediaStreamRepository.Verify(
            r => r.SaveMediaStreams(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<MediaStream>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public void RemoteMediaStreams_ArePersistedOnTheItem_SoPlaybackCanCertifyDirectPlayWithoutALiveProbe()
    {
        var server = AddServer();
        server.WanCapMode = Configuration.WanCapMode.Off;
        var remoteId = Guid.NewGuid();
        var streams = new[]
        {
            new MediaStream { Type = MediaStreamType.Video, Codec = "h264", Index = 0 },
            new MediaStream { Type = MediaStreamType.Audio, Codec = "aac", Index = 1 }
        };

        var entry = AddEntry("Movie", remoteId, container: "mp4", mediaStreams: streams);
        var item = _manager.MaterializeItem(entry);

        // Mirrors what FederationItemPersistenceService actually does: persist media
        // streams only once ILibraryManager.CreateItems has saved the item for real.
        var persisted = _manager.TryPersistMediaStreams(item, entry);

        Assert.True(persisted);
        _mediaStreamRepository.Verify(
            r => r.SaveMediaStreams(
                item.Id,
                It.Is<IReadOnlyList<MediaStream>>(s => s.Count == 2 && s[0].Codec == "h264" && s[1].Codec == "aac"),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public void RemoteMediaStreams_WithDuplicateIndexes_StillPersist_KeepingTheFirstOfEach()
    {
        // Jellyfin's database layer rejects two streams with one (item, index) key, which
        // used to fail the whole save and send the item's first play through Jellyfin's
        // slow remote probe. The first stream per index is kept so the rest persist.
        var server = AddServer();
        server.WanCapMode = Configuration.WanCapMode.Off;
        var streams = new[]
        {
            new MediaStream { Type = MediaStreamType.Video, Codec = "h264", Index = 0 },
            new MediaStream { Type = MediaStreamType.Audio, Codec = "aac", Index = 1 },
            new MediaStream { Type = MediaStreamType.Subtitle, Codec = "srt", Index = 2 },
            new MediaStream { Type = MediaStreamType.Subtitle, Codec = "ass", Index = 2 }
        };

        var entry = AddEntry("Movie", Guid.NewGuid(), container: "mkv", mediaStreams: streams);
        var item = _manager.MaterializeItem(entry);

        Assert.True(_manager.TryPersistMediaStreams(item, entry));

        _mediaStreamRepository.Verify(
            r => r.SaveMediaStreams(
                item.Id,
                It.Is<IReadOnlyList<MediaStream>>(s => s.Select(x => x.Index).SequenceEqual(new[] { 0, 1, 2 })
                    && s[2].Codec == "srt"),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public void RemoteMediaStreams_ArePersistedEvenWhenWanCapped_BecauseStaticPathServesTheRawFile()
    {
        // The static Path serves the original file, even if a WAN cap is
        // configured. Provider sources can separately advertise a capped
        // H.264/AAC representation. Persisted streams describe the static Path.
        var server = AddServer();
        server.WanCapMode = Configuration.WanCapMode.Manual;
        server.WanMaxBitrateMbps = 12;
        var streams = new[] { new MediaStream { Type = MediaStreamType.Video, Codec = "hevc", Index = 0 } };

        var entry = AddEntry("Movie", Guid.NewGuid(), container: "mkv", mediaStreams: streams);
        var item = _manager.MaterializeItem(entry);
        _manager.TryPersistMediaStreams(item, entry);

        _mediaStreamRepository.Verify(
            r => r.SaveMediaStreams(It.IsAny<Guid>(), It.Is<IReadOnlyList<MediaStream>>(s => s.Count == 1 && s[0].Codec == "hevc"), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public void DisabledServer_ProducesNoPath()
    {
        var server = AddServer();
        server.Enabled = false;

        var item = _manager.MaterializeItem(AddEntry("Movie", Guid.NewGuid()));

        Assert.True(string.IsNullOrEmpty(item.Path));
    }

    /// <summary>
    /// Regression test: without this, a local metadata provider (TMDb, OMDb, ...)
    /// was free to run its own "identify" search against a federated item and
    /// overwrite fields this plugin already populated from the remote's own
    /// canonical data - confirmed live as dozens of Plex-sourced movies with weak
    /// source metadata all ending up mislabeled with the exact same wrong,
    /// unrelated title from one bad shared search match.
    /// </summary>
    [Fact]
    public void MaterializeItem_LocksFieldsThisPluginPopulates_SoLocalMetadataProvidersCannotOverwriteThem()
    {
        AddServer();

        var item = _manager.MaterializeItem(AddEntry("Movie", Guid.NewGuid()));

        Assert.Equal(
            FederationLibraryManager.LockedMetadataFields.OrderBy(f => f),
            item.LockedFields.OrderBy(f => f));
    }

    [Theory]
    [InlineData("Jellyfin for Android", false)]
    [InlineData("Findroid", true)]
    public async Task GetMediaSources_DirectMode_RawHttpUsesScopedTokenAndNativeTransportCapability(string client, bool expectedDirectPlay)
    {
        // Direct-mode Path is client-visible. A session token authorizes any
        // currently visible item, so swapping itemId on that URL would fetch a
        // different title. Raw HTTP must also stay out of Android's HLS-only
        // direct-play path while retaining original-file streaming and conversion.
        var serverId = "direct-client-path-" + Guid.NewGuid().ToString("N");
        var remoteId = Guid.NewGuid();
        var localUserId = Guid.NewGuid();
        var server = new RemoteServer
        {
            Id = serverId,
            Name = "Friend",
            Url = "http://friend.example:8096",
            ApiKey = "secret-key",
            Enabled = true,
            StreamingMode = StreamingMode.Direct
        };
        _plugin.Configuration.RemoteServers.Add(server);

        _cache.UpsertRaw(
            "Movies",
            serverId,
            remoteId,
            new BaseItemDto { Id = remoteId, Name = "Gran Turismo", Type = Jellyfin.Data.Enums.BaseItemKind.Movie, Container = "mkv" },
            0,
            "Movie");
        var entry = _cache.GetEntriesForMapping("Movies").First(e => e.GetPrimarySource()?.ServerId == serverId);
        var item = _manager.MaterializeItem(entry);
        item.Path = "stale-so-provider-emits-direct-path";

        var handler = new DirectPathTokenHandler();
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://friend.example:8096") };
        var remoteClient = new RemoteServerClient(server, NullLogger.Instance, httpClient);
        var clientFactory = new Mock<IRemoteServerClientFactory>();
        clientFactory.Setup(f => f.GetClient(It.IsAny<RemoteServer>())).Returns(remoteClient);
        clientFactory.Setup(f => f.GetClient(It.IsAny<string>())).Returns(remoteClient);

        var manager = new FederationLibraryManager(
            Mock.Of<ILibraryManager>(),
            NullLogger<FederationLibraryManager>.Instance,
            clientFactory.Object,
            _cache,
            _bandwidthMonitor,
            _mediaStreamRepository.Object);

        var httpContextAccessor = new Mock<IHttpContextAccessor>();
        httpContextAccessor.SetupGet(a => a.HttpContext).Returns(new DefaultHttpContext());
        var authorization = new Mock<IAuthorizationContext>();
        var authInfo = new AuthorizationInfo { IsAuthenticated = true, Client = client, Device = "Test device" };
        authInfo.User = new Jellyfin.Database.Implementations.Entities.User("alice", "auth", "reset") { Id = localUserId };
        Jellyfin.Data.UserEntityExtensions.AddDefaultPermissions(authInfo.User);
        authorization.Setup(a => a.GetAuthorizationInfo(It.IsAny<HttpContext>())).ReturnsAsync(authInfo);

        var provider = new FederationMediaSourceProvider(
            NullLogger<FederationMediaSourceProvider>.Instance,
            manager,
            httpContextAccessor.Object,
            authorization.Object,
            new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance));

        var sources = (await provider.GetMediaSources(item, CancellationToken.None)).ToList();

        Assert.Equal(0, handler.RegisterUserSessionCalls);
        Assert.True(handler.PlaybackTokenCalls >= 1);
        Assert.DoesNotContain("\"Purpose\":\"Image\"", handler.LastPlaybackTokenBody);
        var source = Assert.Single(sources);
        Assert.Equal(MediaProtocol.Http, source.Protocol);
        Assert.Equal("mkv", source.Container);
        Assert.Equal(expectedDirectPlay, source.SupportsDirectPlay);
        Assert.True(source.SupportsDirectStream);
        Assert.True(source.SupportsTranscoding);
        Assert.Contains($"/Plugins/Federation/DirectStream/{remoteId:N}?token=item-tok-123", source.Path);
        Assert.DoesNotContain("session-tok-123", source.Path);
        Assert.Equal(localUserId.ToString("N"), handler.LastRemoteUserId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false, true)]
    [InlineData(false, false, true, true)]
    [InlineData(false, false, false, false, "revoke")]
    [InlineData(false, false, false, false, "replace")]
    public async Task GetMediaSources_DirectMode_EmitsEveryRemoteEncodingWithExactIdsAndPaths(
        bool limited, bool ownerDeclinesConversion, bool workprint = false, bool allChanged = false, string? duringLookup = null)
    {
        var serverId = "direct-multiple-" + Guid.NewGuid().ToString("N");
        var remoteId = Guid.NewGuid();
        var hevcId = Guid.NewGuid().ToString("N");
        var h264Id = Guid.NewGuid().ToString("N");
        var server = new RemoteServer
        {
            Id = serverId,
            Name = "Friend",
            Url = "http://friend.example:8096",
            ApiKey = "secret-key",
            Enabled = true,
            StreamingMode = StreamingMode.Direct,
            WanCapMode = limited ? WanCapMode.Manual : WanCapMode.Off,
            WanMaxBitrateMbps = 20,
            WanMaxHeight = 2160
        };
        _plugin.Configuration.RemoteServers.Add(server);
        _cache.UpsertRaw(
            "Movies",
            serverId,
            remoteId,
            new BaseItemDto { Id = remoteId, Name = "Two encodings", Type = Jellyfin.Data.Enums.BaseItemKind.Movie, Container = "mkv" },
            0,
            "Movie");
        var entry = _cache.GetEntriesForMapping("Movies").First(e => e.GetPrimarySource()?.ServerId == serverId);
        var item = _manager.MaterializeItem(entry);
        item.Path = "stale-so-provider-emits-direct-path";

        var handler = new DirectPathTokenHandler
        {
            DeclineConversion = ownerDeclinesConversion,
            DuringLookup = () =>
            {
                if (duringLookup == "revoke") server.FriendUserAccessRules.Add(new() { Mode = RemoteUserAccessMode.Blocked });
                if (duringLookup == "replace") entry.GetPrimarySource()!.LinkedRevision = new string('F', 64);
            },
            PlaybackInfoJson = "{\"MediaSources\":[" +
                "{\"Id\":\"" + hevcId + "\",\"Name\":\"" + (workprint ? "private.Workprint.mkv" : "2160p") + "\",\"Container\":\"mkv\",\"Bitrate\":59000000,\"MediaStreams\":[{\"Type\":1,\"Index\":0,\"Codec\":\"hevc\",\"Height\":2160}]}," +
                "{\"Id\":\"" + h264Id + "\",\"Name\":\"" + (allChanged ? "Extended Cut" : "1080p") + "\",\"Container\":\"mp4\",\"Bitrate\":8000000,\"MediaStreams\":[{\"Type\":1,\"Index\":0,\"Codec\":\"h264\",\"Height\":1080}]}]}"
        };
        var remoteClient = new RemoteServerClient(server, NullLogger.Instance, new HttpClient(handler) { BaseAddress = new Uri(server.Url) });
        var clientFactory = new Mock<IRemoteServerClientFactory>();
        clientFactory.Setup(f => f.GetClient(It.IsAny<RemoteServer>())).Returns(remoteClient);
        clientFactory.Setup(f => f.GetClient(It.IsAny<string>())).Returns(remoteClient);
        var manager = new FederationLibraryManager(
            Mock.Of<ILibraryManager>(), NullLogger<FederationLibraryManager>.Instance, clientFactory.Object,
            _cache, _bandwidthMonitor, _mediaStreamRepository.Object);
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.SetupGet(a => a.HttpContext).Returns(new DefaultHttpContext());
        var provider = new FederationMediaSourceProvider(
            NullLogger<FederationMediaSourceProvider>.Instance, manager, accessor.Object,
            Mock.Of<IAuthorizationContext>(), new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance));

        var sources = (await provider.GetMediaSources(item, CancellationToken.None)).ToList();

        if (allChanged || duringLookup != null)
        {
            // Without a compatible version, first-in-list is not a safe default.
            Assert.Empty(sources);
            if (allChanged)
            {
                var exact = FederationMediaSourceProvider.BuildSourceId(entry.GetPrimarySource()!, hevcId);
                accessor.Object.HttpContext!.Request.QueryString = new QueryString("?MediaSourceId=" + exact);
                var selected = Assert.Single(await provider.GetMediaSources(item, CancellationToken.None));
                Assert.Equal(exact, selected.Id);
                Assert.Contains("mediaSourceId=" + hevcId, selected.Path);
                Assert.Contains("Workprint", selected.Name);
            }
            return;
        }
        Assert.Equal(2, sources.Count);
        Assert.Equal(2, sources.Select(source => source.Id).Distinct().Count());
        Assert.Single(sources, source => source.Id == item.Id.ToString("N"));
        var big = sources.Single(source => source.Path.Contains("mediaSourceId=" + hevcId, StringComparison.Ordinal));
        var small = sources.Single(source => source.Path.Contains("mediaSourceId=" + h264Id, StringComparison.Ordinal));
        if (workprint)
        {
            Assert.Equal(item.Id.ToString("N"), small.Id);
            Assert.Contains("Workprint", big.Name);
            Assert.DoesNotContain("private", big.Name);
        }
        Assert.DoesNotContain("capMbps=", small.Path);
        Assert.Equal("h264", small.MediaStreams[0].Codec);
        var capped = limited && !ownerDeclinesConversion;
        Assert.Equal(capped, big.Path.Contains("capMbps=20", StringComparison.Ordinal));
        Assert.Equal(capped ? "h264" : "hevc", big.MediaStreams[0].Codec);
        var alternate = sources.Single(source => source.Id != item.Id.ToString("N"));
        Assert.Equal(FederationMediaSourceProvider.BuildSourceId(entry.GetPrimarySource()!, alternate == big ? hevcId : h264Id), alternate.Id);
        Assert.All(sources, source => Assert.Contains("p", source.Name, StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetMediaSources_DirectMode_CurrentStoredPath_StillEmitsPeerSourceUnderItemId()
    {
        // The stored Path is this server's loopback relay. Jellyfin 12 matches
        // MediaSourceId exactly and sorts the item's own id first, so the peer
        // source has to be emitted - and under the item's own id - even while the
        // stored path is current, or playback always went through this server.
        var serverId = "direct-current-" + Guid.NewGuid().ToString("N");
        var remoteId = Guid.NewGuid();
        var server = new RemoteServer
        {
            Id = serverId,
            Name = "Friend",
            Url = "http://friend.example:8096",
            ApiKey = "secret-key",
            Enabled = true,
            StreamingMode = StreamingMode.Direct
        };
        _plugin.Configuration.RemoteServers.Add(server);
        _cache.UpsertRaw(
            "Movies",
            serverId,
            remoteId,
            new BaseItemDto { Id = remoteId, Name = "F1", Type = Jellyfin.Data.Enums.BaseItemKind.Movie, Container = "mkv" },
            0,
            "Movie");
        var entry = _cache.GetEntriesForMapping("Movies").First(e => e.GetPrimarySource()?.ServerId == serverId);
        var item = _manager.MaterializeItem(entry);
        Assert.Contains("/Plugins/Federation/Stream?", item.Path);

        var handler = new DirectPathTokenHandler();
        var remoteClient = new RemoteServerClient(server, NullLogger.Instance, new HttpClient(handler) { BaseAddress = new Uri(server.Url) });
        var clientFactory = new Mock<IRemoteServerClientFactory>();
        clientFactory.Setup(f => f.GetClient(It.IsAny<RemoteServer>())).Returns(remoteClient);
        clientFactory.Setup(f => f.GetClient(It.IsAny<string>())).Returns(remoteClient);
        var manager = new FederationLibraryManager(
            Mock.Of<ILibraryManager>(),
            NullLogger<FederationLibraryManager>.Instance,
            clientFactory.Object,
            _cache,
            _bandwidthMonitor,
            _mediaStreamRepository.Object);
        Assert.True(manager.IsStoredStaticPathCurrent(item.Path, manager.BuildStaticPath(entry, entry.GetPrimarySource()!), TimeSpan.Zero));
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.SetupGet(a => a.HttpContext).Returns(new DefaultHttpContext());
        var provider = new FederationMediaSourceProvider(
            NullLogger<FederationMediaSourceProvider>.Instance,
            manager,
            accessor.Object,
            Mock.Of<IAuthorizationContext>(),
            new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance));

        var source = Assert.Single(await provider.GetMediaSources(item, CancellationToken.None));

        Assert.Equal(item.Id.ToString("N"), source.Id);
        Assert.Equal(MediaSourceType.Default, source.Type);
        Assert.True(source.IsRemote);
        Assert.StartsWith($"http://friend.example:8096/Plugins/Federation/DirectStream/{remoteId:N}?token=", source.Path);
    }

    [Fact]
    public void GetInternalPlaybackBaseUrl_PrefersInternalServerUrl_OverLivePort()
    {
        _plugin.Configuration.InternalServerUrl = "http://10.0.0.5:8097/";
        var context = new DefaultHttpContext();
        context.Connection.LocalPort = 18096;
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.SetupGet(a => a.HttpContext).Returns(context);
        var host = new Mock<IServerApplicationHost>();
        host.SetupGet(h => h.HttpPort).Returns(12345);
        var manager = new FederationLibraryManager(
            Mock.Of<ILibraryManager>(),
            NullLogger<FederationLibraryManager>.Instance,
            Mock.Of<IRemoteServerClientFactory>(),
            _cache,
            _bandwidthMonitor,
            _mediaStreamRepository.Object,
            accessor.Object,
            host.Object);

        Assert.Equal("http://10.0.0.5:8097", manager.GetInternalPlaybackBaseUrl());
    }

    [Fact]
    public void GetInternalPlaybackBaseUrl_UsesLiveKestrelPort_WhenInternalServerUrlIsBlank()
    {
        var context = new DefaultHttpContext();
        context.Connection.LocalPort = 18096;
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.SetupGet(a => a.HttpContext).Returns(context);
        var manager = new FederationLibraryManager(
            Mock.Of<ILibraryManager>(),
            NullLogger<FederationLibraryManager>.Instance,
            Mock.Of<IRemoteServerClientFactory>(),
            _cache,
            _bandwidthMonitor,
            _mediaStreamRepository.Object,
            accessor.Object);

        Assert.Equal("http://127.0.0.1:18096", manager.GetInternalPlaybackBaseUrl());
    }

    [Fact]
    public void GetInternalPlaybackBaseUrl_UsesConfiguredHttpPort_WhenNoLiveRequest()
    {
        var host = new Mock<IServerApplicationHost>();
        host.SetupGet(h => h.HttpPort).Returns(12345);
        var manager = new FederationLibraryManager(
            Mock.Of<ILibraryManager>(),
            NullLogger<FederationLibraryManager>.Instance,
            Mock.Of<IRemoteServerClientFactory>(),
            _cache,
            _bandwidthMonitor,
            _mediaStreamRepository.Object,
            applicationHost: host.Object);

        Assert.Equal("http://127.0.0.1:12345", manager.GetInternalPlaybackBaseUrl());
    }

    [Fact]
    public void Movie_StampsInternalServerUrl_NotDefault8096()
    {
        AddServer(StreamingMode.Proxy);
        _plugin.Configuration.InternalServerUrl = "http://127.0.0.1:18096";
        var remoteId = Guid.NewGuid();
        var item = _manager.MaterializeItem(AddEntry("Movie", remoteId));

        Assert.StartsWith($"http://127.0.0.1:18096/Plugins/Federation/Stream?serverId=serverA&itemId={remoteId:N}", item.Path);
        Assert.DoesNotContain("127.0.0.1:8096", item.Path);
    }

    [Fact]
    public async Task GetMediaSources_StampedDefault8096_OnLiveNonDefaultPort_EmitsLiveUrl()
    {
        var server = AddServer(StreamingMode.Proxy);
        var remoteId = Guid.NewGuid();
        var item = _manager.MaterializeItem(AddEntry("Movie", remoteId));
        Assert.Contains("http://127.0.0.1:8096/Plugins/Federation/Stream", item.Path);

        var context = new DefaultHttpContext();
        context.Connection.LocalPort = 18096;
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.SetupGet(a => a.HttpContext).Returns(context);
        var remoteClient = new RemoteServerClient(
            server,
            NullLogger.Instance,
            new HttpClient(new PlaybackPreflightHandler(HttpStatusCode.OK)) { BaseAddress = new Uri(server.Url) });
        var clientFactory = new Mock<IRemoteServerClientFactory>();
        clientFactory.Setup(f => f.GetClient(server.Id)).Returns(remoteClient);
        var manager = new FederationLibraryManager(
            Mock.Of<ILibraryManager>(),
            NullLogger<FederationLibraryManager>.Instance,
            clientFactory.Object,
            _cache,
            _bandwidthMonitor,
            _mediaStreamRepository.Object,
            accessor.Object);
        var provider = new FederationMediaSourceProvider(
            NullLogger<FederationMediaSourceProvider>.Instance,
            manager,
            accessor.Object,
            Mock.Of<IAuthorizationContext>(),
            new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance));

        var sources = (await provider.GetMediaSources(item, CancellationToken.None)).ToList();

        var path = Assert.Single(sources).Path;
        Assert.Contains("http://127.0.0.1:18096/Plugins/Federation/Stream", path);
        Assert.DoesNotContain("http://127.0.0.1:8096/", path);
        Assert.True(FederationLibraryManager.IsDeadDefaultLoopbackUrl(item.Path, "http://127.0.0.1:18096"));
    }

    [Fact]
    public async Task GetMediaSources_ZeroLiveRuntime_UsesTheSourceDurationForTheTimeline()
    {
        var server = AddServer(StreamingMode.Proxy);
        var remoteId = Guid.NewGuid();
        var entry = _cache.UpsertRaw("Movies", server.Id, remoteId,
            new BaseItemDto
            {
                Id = remoteId,
                Name = "Movie",
                Type = Jellyfin.Data.Enums.BaseItemKind.Movie,
                Container = "mkv",
                RunTimeTicks = 72_000_000_000
            }, 0, "Movie");
        var item = _manager.MaterializeItem(entry);
        item.Path = "stale-path-so-provider-emits-source";

        var remoteClient = new RemoteServerClient(server, NullLogger.Instance,
            new HttpClient(new PlaybackPreflightHandler(HttpStatusCode.OK,
                "{\"MediaSources\":[{\"Id\":\"movie\",\"Container\":\"mkv\",\"RunTimeTicks\":0}]}"))
            { BaseAddress = new Uri(server.Url) });
        var factory = new Mock<IRemoteServerClientFactory>();
        factory.Setup(f => f.GetClient(server.Id)).Returns(remoteClient);
        var manager = new FederationLibraryManager(Mock.Of<ILibraryManager>(),
            NullLogger<FederationLibraryManager>.Instance, factory.Object, _cache,
            _bandwidthMonitor, _mediaStreamRepository.Object);
        var provider = new FederationMediaSourceProvider(
            NullLogger<FederationMediaSourceProvider>.Instance, manager,
            Mock.Of<IHttpContextAccessor>(), Mock.Of<IAuthorizationContext>(),
            new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance));

        var source = Assert.Single(await provider.GetMediaSources(item, CancellationToken.None));
        Assert.Equal(72_000_000_000, source.RunTimeTicks);
    }

    [Fact]
    public async Task GetMediaSources_FailedPrimary_IsRemovedAndHealthySiblingBecomesAutoWithoutChangingItem()
    {
        var failedId = Guid.NewGuid();
        var healthyId = Guid.NewGuid();
        var failed = new RemoteServer
        {
            Id = "failed-primary",
            Name = "Failed primary",
            Url = "http://failed.example",
            ApiKey = "failed-key",
            Enabled = true,
            StreamingMode = StreamingMode.Proxy
        };
        var healthy = new RemoteServer
        {
            Id = "healthy-sibling",
            Name = "Healthy sibling",
            Url = "http://healthy.example",
            ApiKey = "healthy-key",
            Enabled = true,
            StreamingMode = StreamingMode.Proxy
        };
        _plugin.Configuration.RemoteServers.Add(failed);
        _plugin.Configuration.RemoteServers.Add(healthy);

        var entry = _cache.UpsertByProviderId(
            "Movies",
            "imdb",
            "tt0816692",
            new BaseItemDto { Id = failedId, Name = "Interstellar", Container = "mkv" },
            failed.Id,
            failedId,
            0,
            "Movie");
        _cache.UpsertByProviderId(
            "Movies",
            "imdb",
            "tt0816692",
            new BaseItemDto
            {
                Id = healthyId,
                Name = "Interstellar",
                Container = "mkv",
                MediaStreams = new[]
                {
                    new MediaStream { Type = MediaStreamType.Video, Codec = "hevc", Height = 2160, BitRate = 59_000_000 }
                }
            },
            healthy.Id,
            healthyId,
            1,
            "Movie");

        var item = _manager.MaterializeItem(entry);
        var stableItemId = item.Id;
        Assert.DoesNotContain("&auto=true", item.Path);
        item.Path = "stale-path-so-both-live-sources-are-preflighted";

        var failedClient = new RemoteServerClient(
            failed,
            NullLogger.Instance,
            new HttpClient(new PlaybackPreflightHandler(HttpStatusCode.NotFound)) { BaseAddress = new Uri(failed.Url) });
        var healthyClient = new RemoteServerClient(
            healthy,
            NullLogger.Instance,
            new HttpClient(new PlaybackPreflightHandler(HttpStatusCode.OK)) { BaseAddress = new Uri(healthy.Url) });
        var factory = new Mock<IRemoteServerClientFactory>();
        factory.Setup(f => f.GetClient(failed.Id)).Returns(failedClient);
        factory.Setup(f => f.GetClient(healthy.Id)).Returns(healthyClient);

        var manager = new FederationLibraryManager(
            Mock.Of<ILibraryManager>(),
            NullLogger<FederationLibraryManager>.Instance,
            factory.Object,
            _cache,
            _bandwidthMonitor,
            _mediaStreamRepository.Object);
        var provider = new FederationMediaSourceProvider(
            NullLogger<FederationMediaSourceProvider>.Instance,
            manager,
            Mock.Of<IHttpContextAccessor>(),
            Mock.Of<IAuthorizationContext>(),
            new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance));

        var sources = (await provider.GetMediaSources(item, CancellationToken.None)).ToList();

        var selected = Assert.Single(sources);
        Assert.Contains("Healthy sibling", selected.Name);
        Assert.Contains("(Auto)", selected.Name);
        Assert.Equal(MediaSourceType.Default, selected.Type);
        Assert.Contains($"itemId={healthyId:N}", selected.Path);
        Assert.Equal(stableItemId, item.Id);
    }

    [Fact]
    public async Task GetMediaSources_AllLivePreflightsFailed_StillEmitsCachedSource()
    {
        var remoteId = Guid.NewGuid();
        var server = new RemoteServer
        {
            Id = "only-friend",
            Name = "Only friend",
            Url = "http://only.example",
            ApiKey = "only-key",
            Enabled = true,
            StreamingMode = StreamingMode.Proxy
        };
        _plugin.Configuration.RemoteServers.Add(server);
        var entry = _cache.UpsertRaw(
            "Movies",
            server.Id,
            remoteId,
            new BaseItemDto
            {
                Id = remoteId,
                Name = "Solo",
                Container = "mkv",
                MediaStreams = new[]
                {
                    new MediaStream { Type = MediaStreamType.Video, Codec = "hevc", Height = 1080, BitRate = 8_000_000 }
                }
            },
            0,
            "Movie");
        var item = _manager.MaterializeItem(entry);
        item.Path = "stale-so-provider-emits";

        var client = new RemoteServerClient(
            server,
            NullLogger.Instance,
            new HttpClient(new PlaybackPreflightHandler(HttpStatusCode.NotFound)) { BaseAddress = new Uri(server.Url) });
        var factory = new Mock<IRemoteServerClientFactory>();
        factory.Setup(f => f.GetClient(server.Id)).Returns(client);
        var manager = new FederationLibraryManager(
            Mock.Of<ILibraryManager>(),
            NullLogger<FederationLibraryManager>.Instance,
            factory.Object,
            _cache,
            _bandwidthMonitor,
            _mediaStreamRepository.Object);
        var provider = new FederationMediaSourceProvider(
            NullLogger<FederationMediaSourceProvider>.Instance,
            manager,
            Mock.Of<IHttpContextAccessor>(),
            Mock.Of<IAuthorizationContext>(),
            new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance));

        var sources = (await provider.GetMediaSources(item, CancellationToken.None)).ToList();

        var source = Assert.Single(sources);
        Assert.Equal("mkv", source.Container);
        Assert.Contains($"itemId={remoteId:N}", source.Path);
    }

    [Fact]
    public async Task GetMediaSources_CappedWan_MatchesAdvertisedMetadataToTheCappedRepresentation()
    {
        var server = AddServer();
        server.WanCapMode = Configuration.WanCapMode.Manual;
        server.WanMaxBitrateMbps = 12;
        server.WanMaxHeight = 1080;
        var remoteId = Guid.NewGuid();
        var entry = AddEntry("Movie", remoteId, container: "mkv");
        var item = _manager.MaterializeItem(entry);
        item.Path = "stale-so-provider-emits-live-sources";

        var remoteClient = new RemoteServerClient(
            server,
            NullLogger.Instance,
            new HttpClient(new CappedRepresentationHandler()) { BaseAddress = new Uri(server.Url) });
        var clientFactory = new Mock<IRemoteServerClientFactory>();
        clientFactory.Setup(f => f.GetClient(server.Id)).Returns(remoteClient);
        var manager = new FederationLibraryManager(
            Mock.Of<ILibraryManager>(),
            NullLogger<FederationLibraryManager>.Instance,
            clientFactory.Object,
            _cache,
            _bandwidthMonitor,
            _mediaStreamRepository.Object);
        var provider = new FederationMediaSourceProvider(
            NullLogger<FederationMediaSourceProvider>.Instance,
            manager,
            Mock.Of<IHttpContextAccessor>(),
            Mock.Of<IAuthorizationContext>(),
            new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance));

        var sources = (await provider.GetMediaSources(item, CancellationToken.None)).ToList();

        var source = Assert.Single(sources);
        Assert.Contains("/Plugins/Federation/DirectStream/", source.Path);
        Assert.Contains("capMbps=12", source.Path);
        Assert.Equal("mp4", source.Container);
        Assert.True(source.Bitrate!.Value <= 12_256_000,
            $"Advertised bitrate {source.Bitrate.Value} must describe the capped representation, not the original.");
        var video = Assert.Single(source.MediaStreams, s => s.Type == MediaStreamType.Video);
        Assert.Equal("h264", video.Codec);
        Assert.Null(source.Size);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8096/Plugins/Federation/Stream", "http://127.0.0.1:18096", true)]
    [InlineData("http://localhost:8096/Plugins/Federation/Stream", "http://127.0.0.1:12345", true)]
    [InlineData("http://127.0.0.1:8096/Plugins/Federation/Stream", "http://127.0.0.1:8096", false)]
    [InlineData("http://127.0.0.1:18096/Plugins/Federation/Stream", "http://127.0.0.1:18096", false)]
    public void IsDeadDefaultLoopbackUrl_OnlyWhenStamped8096DisagreesWithLivePort(string stamped, string live, bool expected)
    {
        Assert.Equal(expected, FederationLibraryManager.IsDeadDefaultLoopbackUrl(stamped, live));
    }

    private sealed class CappedRepresentationHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.Equals("/Plugins/Federation/PlaybackToken", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"token\":\"item-tok-123\",\"purpose\":\"Playback\"}", Encoding.UTF8, "application/json")
                });
            }

            if (path.Contains("/Peer/PlaybackInfo", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"MediaSources\":[{\"Id\":\"capped-src\",\"Container\":\"mkv\",\"Size\":90000000000,\"Bitrate\":59460000," +
                        "\"MediaStreams\":[" +
                        "{\"Type\":\"Video\",\"Codec\":\"hevc\",\"Index\":0,\"Profile\":\"Main 10\",\"BitDepth\":10,\"Height\":2160,\"Width\":3840,\"BitRate\":59000000,\"ColorTransfer\":\"smpte2084\",\"ColorPrimaries\":\"bt2020\",\"ColorSpace\":\"bt2020nc\",\"VideoRange\":\"HDR\",\"VideoRangeType\":\"HDR10\"}," +
                        "{\"Type\":\"Audio\",\"Codec\":\"eac3\",\"Index\":1,\"Channels\":6,\"BitRate\":256000,\"IsDefault\":true}]}]}",
                        Encoding.UTF8,
                        "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class DirectPathTokenHandler : HttpMessageHandler
    {
        public Action? DuringLookup { get; init; }

        public bool DeclineConversion { get; init; }

        public int PlaybackTokenCalls { get; private set; }

        public int RegisterUserSessionCalls { get; private set; }

        public string LastPlaybackTokenBody { get; private set; } = string.Empty;

        public string? LastRemoteUserId { get; private set; }

        public string PlaybackInfoJson { get; set; } = "{\"MediaSources\":[{\"Id\":\"src1\",\"Container\":\"mkv\",\"Size\":1}]}";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            LastRemoteUserId = request.Headers.TryGetValues(RemoteServerClient.RemoteUserIdHeader, out var values)
                ? values.FirstOrDefault()
                : LastRemoteUserId;

            if (path.Equals("/Plugins/Federation/PlaybackToken", StringComparison.OrdinalIgnoreCase))
            {
                PlaybackTokenCalls++;
                LastPlaybackTokenBody = request.Content == null
                    ? string.Empty
                    : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                return Json(DeclineConversion
                    ? "{\"token\":\"item-tok-123\",\"purpose\":\"Playback\",\"remoteTranscode\":false}"
                    : "{\"token\":\"item-tok-123\",\"purpose\":\"Playback\"}");
            }

            if (path.Equals("/Plugins/Federation/RegisterUserSession", StringComparison.OrdinalIgnoreCase))
            {
                RegisterUserSessionCalls++;
                return Json("{\"token\":\"session-tok-123\"}");
            }

            if (path.Contains("/Peer/PlaybackInfo", StringComparison.OrdinalIgnoreCase))
            {
                DuringLookup?.Invoke();
                return Json(PlaybackInfoJson);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string body)
            => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
    }

    [Fact]
    public async Task GetMediaSources_ServerMayNotConvert_ItemIdPlaysTheCopyThisDevicePlaysAsStored()
    {
        ViewerCopyBinding.Shared.Reset();
        _plugin.Configuration.LocalTranscodeRestriction = LocalTranscodeRestriction.BlockAll;
        var bigId = Guid.NewGuid();
        var smallId = Guid.NewGuid();
        var big = new RemoteServer { Id = "big-friend", Name = "Big", Url = "http://big.example", ApiKey = "big-key", Enabled = true, StreamingMode = StreamingMode.Proxy, WanCapMode = WanCapMode.Off };
        var small = new RemoteServer { Id = "small-friend", Name = "Small", Url = "http://small.example", ApiKey = "small-key", Enabled = true, StreamingMode = StreamingMode.Proxy, WanCapMode = WanCapMode.Off };
        _plugin.Configuration.RemoteServers.Add(big);
        _plugin.Configuration.RemoteServers.Add(small);

        var entry = _cache.UpsertByProviderId("Movies", "imdb", "tt0133093", new BaseItemDto { Id = bigId, Name = "The Matrix", Container = "mkv" }, big.Id, bigId, 0, "Movie");
        _cache.UpsertByProviderId("Movies", "imdb", "tt0133093", new BaseItemDto { Id = smallId, Name = "The Matrix", Container = "mp4" }, small.Id, smallId, 1, "Movie");
        var item = _manager.MaterializeItem(entry);
        item.Path = "stale-so-both-copies-are-offered";

        const string BigBody = "{\"MediaSources\":[{\"Id\":\"b\",\"Container\":\"mkv\",\"Bitrate\":40000000,\"MediaStreams\":[{\"Type\":\"Video\",\"Codec\":\"hevc\",\"Height\":2160,\"BitRate\":40000000},{\"Type\":\"Audio\",\"Codec\":\"dts\",\"Language\":\"eng\",\"Channels\":6}]}]}";
        const string SmallBody = "{\"MediaSources\":[{\"Id\":\"s\",\"Container\":\"mp4\",\"Bitrate\":6000000,\"MediaStreams\":[{\"Type\":\"Video\",\"Codec\":\"h264\",\"Height\":1080,\"BitRate\":6000000},{\"Type\":\"Audio\",\"Codec\":\"aac\",\"Language\":\"eng\",\"Channels\":2}]}]}";
        var factory = new Mock<IRemoteServerClientFactory>();
        factory.Setup(f => f.GetClient(big.Id)).Returns(new RemoteServerClient(big, NullLogger.Instance, new HttpClient(new PlaybackPreflightHandler(HttpStatusCode.OK, BigBody)) { BaseAddress = new Uri(big.Url) }));
        factory.Setup(f => f.GetClient(small.Id)).Returns(new RemoteServerClient(small, NullLogger.Instance, new HttpClient(new PlaybackPreflightHandler(HttpStatusCode.OK, SmallBody)) { BaseAddress = new Uri(small.Url) }));
        var manager = new FederationLibraryManager(Mock.Of<ILibraryManager>(), NullLogger<FederationLibraryManager>.Instance, factory.Object, _cache, _bandwidthMonitor, _mediaStreamRepository.Object);

        var userId = Guid.NewGuid();
        var deviceId = "browser-1";
        HttpContext? context = null;
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.SetupGet(a => a.HttpContext).Returns(() => context);
        var authorization = new Mock<IAuthorizationContext>();
        authorization.Setup(a => a.GetAuthorizationInfo(It.IsAny<HttpContext>())).ReturnsAsync(() =>
        {
            var info = new AuthorizationInfo { IsAuthenticated = true, Client = "Jellyfin Web", Device = "Firefox", DeviceId = deviceId };
            info.User = new Jellyfin.Database.Implementations.Entities.User("alice", "auth", "reset") { Id = userId };
            Jellyfin.Data.UserEntityExtensions.AddDefaultPermissions(info.User);
            return info;
        });
        var provider = new FederationMediaSourceProvider(NullLogger<FederationMediaSourceProvider>.Instance, manager, accessor.Object, authorization.Object, new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance));

        static MediaBrowser.Model.Dlna.DeviceProfile Plays(string videoCodecs, string audioCodecs) => new()
        {
            DirectPlayProfiles = new[]
            {
                new MediaBrowser.Model.Dlna.DirectPlayProfile { Type = MediaBrowser.Model.Dlna.DlnaProfileType.Video, Container = "mp4,mkv", VideoCodec = videoCodecs, AudioCodec = audioCodecs }
            }
        };

        var itemId = item.Id.ToString("N");
        try
        {
            // The browser says what it plays: H.264 with AAC. The 4K HEVC copy is first by
            // priority, but nobody may convert it here, so the title's own id plays the other.
            context = new DefaultHttpContext();
            FederationPlaybackProfileFilter.Set(context, Plays("h264", "aac,mp3"));
            var asked = (await provider.GetMediaSources(item, CancellationToken.None)).ToList();
            Assert.Equal(2, asked.Count);
            var own = Assert.Single(asked, s => s.Id == itemId);
            Assert.Contains($"itemId={smallId:N}", own.Path);
            Assert.Same(own, asked[0]);
            var bigHash = Assert.Single(asked, s => s.Id != itemId).Id;

            // The stream request that follows carries no capabilities: same copy.
            context = new DefaultHttpContext();
            var streaming = (await provider.GetMediaSources(item, CancellationToken.None)).ToList();
            Assert.Contains($"itemId={smallId:N}", Assert.Single(streaming, s => s.Id == itemId).Path);
            Assert.Equal(bigHash, Assert.Single(streaming, s => s.Id != itemId).Id);

            // A copy picked by name keeps its own id, and the pick does not change the device's default.
            context = new DefaultHttpContext();
            context.Request.QueryString = new QueryString("?MediaSourceId=" + bigHash);
            FederationPlaybackProfileFilter.Set(context, Plays("h264", "aac,mp3"));
            var picked = (await provider.GetMediaSources(item, CancellationToken.None)).ToList();
            Assert.Contains($"itemId={bigId:N}", Assert.Single(picked, s => s.Id == bigHash).Path);
            Assert.Contains($"itemId={smallId:N}", Assert.Single(picked, s => s.Id == itemId).Path);

            // A TV that plays HEVC and DTS gets the 4K copy under the same id.
            deviceId = "tv-1";
            context = new DefaultHttpContext();
            FederationPlaybackProfileFilter.Set(context, Plays("h264,hevc", "aac,dts"));
            var tv = (await provider.GetMediaSources(item, CancellationToken.None)).ToList();
            Assert.Contains($"itemId={bigId:N}", Assert.Single(tv, s => s.Id == itemId).Path);

            // ... while the browser's own choice is untouched.
            deviceId = "browser-1";
            context = new DefaultHttpContext();
            var again = (await provider.GetMediaSources(item, CancellationToken.None)).ToList();
            Assert.Contains($"itemId={smallId:N}", Assert.Single(again, s => s.Id == itemId).Path);
        }
        finally
        {
            ViewerCopyBinding.Shared.Reset();
        }
    }

    [Fact]
    public async Task GetMediaSources_OwnedTitle_OffersAFriendCopyOnlyWhenTheOwnFileNeedsConverting()
    {
        OwnedTitleFriendCopies.Shared.Reset();
        _plugin.Configuration.LocalTranscodeRestriction = LocalTranscodeRestriction.BlockAll;
        _plugin.Configuration.LibraryMappings.Add(new Configuration.LibraryMapping { LocalLibraryName = "Owned Check", MediaType = "Movie", Enabled = true });
        var compatibleId = Guid.NewGuid();
        var heavyId = Guid.NewGuid();
        var compatible = new RemoteServer { Id = "compatible-friend", Name = "Compatible", Url = "http://compatible.example", ApiKey = "c-key", Enabled = true, StreamingMode = StreamingMode.Proxy, WanCapMode = WanCapMode.Off };
        var heavy = new RemoteServer { Id = "heavy-friend", Name = "Heavy", Url = "http://heavy.example", ApiKey = "h-key", Enabled = true, StreamingMode = StreamingMode.Proxy, WanCapMode = WanCapMode.Off };
        _plugin.Configuration.RemoteServers.Add(compatible);
        _plugin.Configuration.RemoteServers.Add(heavy);
        _cache.UpsertByProviderId("Owned Check", "imdb", "tt7700001", new BaseItemDto { Id = heavyId, Name = "Owned", Container = "mkv" }, heavy.Id, heavyId, 0, "Movie");
        _cache.UpsertByProviderId("Owned Check", "imdb", "tt7700001", new BaseItemDto { Id = compatibleId, Name = "Owned", Container = "mp4" }, compatible.Id, compatibleId, 1, "Movie");

        const string HeavyBody = "{\"MediaSources\":[{\"Id\":\"b\",\"Container\":\"mkv\",\"Bitrate\":40000000,\"MediaStreams\":[{\"Type\":\"Video\",\"Codec\":\"hevc\",\"Height\":2160,\"BitRate\":40000000},{\"Type\":\"Audio\",\"Codec\":\"dts\",\"Language\":\"eng\",\"Channels\":6}]}]}";
        const string CompatibleBody = "{\"MediaSources\":[{\"Id\":\"s\",\"Container\":\"mp4\",\"Bitrate\":6000000,\"MediaStreams\":[{\"Type\":\"Video\",\"Codec\":\"h264\",\"Height\":1080,\"BitRate\":6000000},{\"Type\":\"Audio\",\"Codec\":\"aac\",\"Language\":\"eng\",\"Channels\":2}]}]}";
        var factory = new Mock<IRemoteServerClientFactory>();
        factory.Setup(f => f.GetClient(heavy.Id)).Returns(new RemoteServerClient(heavy, NullLogger.Instance, new HttpClient(new PlaybackPreflightHandler(HttpStatusCode.OK, HeavyBody)) { BaseAddress = new Uri(heavy.Url) }));
        factory.Setup(f => f.GetClient(compatible.Id)).Returns(new RemoteServerClient(compatible, NullLogger.Instance, new HttpClient(new PlaybackPreflightHandler(HttpStatusCode.OK, CompatibleBody)) { BaseAddress = new Uri(compatible.Url) }));
        var manager = new FederationLibraryManager(Mock.Of<ILibraryManager>(), NullLogger<FederationLibraryManager>.Instance, factory.Object, _cache, _bandwidthMonitor, _mediaStreamRepository.Object);

        var userId = Guid.NewGuid();
        var deviceId = "browser-1";
        HttpContext? context = null;
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.SetupGet(a => a.HttpContext).Returns(() => context);
        var authorization = new Mock<IAuthorizationContext>();
        authorization.Setup(a => a.GetAuthorizationInfo(It.IsAny<HttpContext>())).ReturnsAsync(() =>
        {
            var info = new AuthorizationInfo { IsAuthenticated = true, Client = "Jellyfin Web", Device = "Firefox", DeviceId = deviceId };
            info.User = new Jellyfin.Database.Implementations.Entities.User("alice", "auth", "reset") { Id = userId };
            Jellyfin.Data.UserEntityExtensions.AddDefaultPermissions(info.User);
            return info;
        });
        var ownStreams = new List<MediaStream>
        {
            new() { Type = MediaStreamType.Video, Codec = "hevc", Height = 2160 },
            new() { Type = MediaStreamType.Audio, Codec = "aac", Language = "eng", Channels = 2 }
        };
        var provider = new FederationMediaSourceProvider(NullLogger<FederationMediaSourceProvider>.Instance, manager, accessor.Object, authorization.Object, new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance))
        {
            OwnStreams = _ => ownStreams
        };
        var owned = new MediaBrowser.Controller.Entities.Movies.Movie { Id = Guid.NewGuid(), Name = "Owned", Container = "mkv" };
        owned.ProviderIds["Imdb"] = "tt7700001";

        static MediaBrowser.Model.Dlna.DeviceProfile Plays(string videoCodecs, string audioCodecs) => new()
        {
            DirectPlayProfiles = new[]
            {
                new MediaBrowser.Model.Dlna.DirectPlayProfile { Type = MediaBrowser.Model.Dlna.DlnaProfileType.Video, Container = "mp4,mkv", VideoCodec = videoCodecs, AudioCodec = audioCodecs }
            }
        };

        try
        {
            // Nothing offered yet and no capabilities sent: an ordinary request for an owned title.
            context = new DefaultHttpContext();
            Assert.Empty(await provider.GetMediaSources(owned, CancellationToken.None));

            // A TV that plays the own HEVC file: the own file plays, no friend is asked.
            deviceId = "tv-1";
            context = new DefaultHttpContext();
            FederationPlaybackProfileFilter.Set(context, Plays("h264,hevc", "aac,dts"));
            Assert.Empty(await provider.GetMediaSources(owned, CancellationToken.None));

            // A browser that only plays H.264: the friend's H.264 copy is offered, the
            // friend's own HEVC copy is not, and it is never offered for conversion.
            deviceId = "browser-1";
            context = new DefaultHttpContext();
            FederationPlaybackProfileFilter.Set(context, Plays("h264", "aac,mp3"));
            var offered = Assert.Single(await provider.GetMediaSources(owned, CancellationToken.None));
            Assert.Contains($"itemId={compatibleId:N}", offered.Path);
            Assert.NotEqual(owned.Id.ToString("N"), offered.Id);
            Assert.True(offered.SupportsDirectStream);
            Assert.False(offered.SupportsTranscoding);
            Assert.Equal("Compatible", offered.Name);

            // The stream request that follows carries no capabilities: same copy, same id.
            context = new DefaultHttpContext();
            var streaming = Assert.Single(await provider.GetMediaSources(owned, CancellationToken.None));
            Assert.Equal(offered.Id, streaming.Id);

            // Another device of the same viewer was offered nothing.
            deviceId = "tv-1";
            context = new DefaultHttpContext();
            Assert.Empty(await provider.GetMediaSources(owned, CancellationToken.None));

            // Once the browser plays the own file as stored (say, the file was replaced), the offer ends.
            deviceId = "browser-1";
            ownStreams[0] = new MediaStream { Type = MediaStreamType.Video, Codec = "h264", Height = 1080 };
            context = new DefaultHttpContext();
            FederationPlaybackProfileFilter.Set(context, Plays("h264", "aac,mp3"));
            Assert.Empty(await provider.GetMediaSources(owned, CancellationToken.None));
            context = new DefaultHttpContext();
            Assert.Empty(await provider.GetMediaSources(owned, CancellationToken.None));

            // With the automatic choice off and conversion allowed, owned titles are never touched.
            ownStreams[0] = new MediaStream { Type = MediaStreamType.Video, Codec = "hevc", Height = 2160 };
            _plugin.Configuration.LocalTranscodeRestriction = LocalTranscodeRestriction.AlwaysAllow;
            context = new DefaultHttpContext();
            FederationPlaybackProfileFilter.Set(context, Plays("h264", "aac,mp3"));
            Assert.Empty(await provider.GetMediaSources(owned, CancellationToken.None));
        }
        finally
        {
            OwnedTitleFriendCopies.Shared.Reset();
        }
    }

    private sealed class PlaybackPreflightHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;

        private readonly string? _body;

        public PlaybackPreflightHandler(HttpStatusCode status, string? body = null)
        {
            _status = status;
            _body = body;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_status != HttpStatusCode.OK)
            {
                return Task.FromResult(new HttpResponseMessage(_status));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    _body ?? "{\"MediaSources\":[{\"Id\":\"healthy\",\"Container\":\"mkv\",\"Bitrate\":59000000,\"MediaStreams\":[{\"Type\":\"Video\",\"Codec\":\"hevc\",\"Height\":2160,\"BitRate\":59000000}]}]}",
                    Encoding.UTF8,
                    "application/json")
            });
        }
    }

}
