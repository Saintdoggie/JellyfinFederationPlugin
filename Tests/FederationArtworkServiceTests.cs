using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class FederationArtworkServiceTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();

    public FederationArtworkServiceTests()
    {
        MediaBrowser.Controller.Entities.BaseItem.FileSystem = Mock.Of<MediaBrowser.Model.IO.IFileSystem>();
    }

    public void Dispose() => _plugin.Dispose();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedPlexPoster_ReplacesPrimaryImage_AndRecordsSourceTag(bool identicalTagFromOtherServer)
    {
        var server = new RemoteServer
        {
            Id = "plex-art",
            Name = "Plex friend",
            Url = "https://plex.example:32400",
            ApiKey = "secret",
            Kind = ServerKind.Plex,
            Enabled = true
        };
        _plugin.Configuration.RemoteServers.Add(server);

        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var remoteId = Guid.NewGuid();
        var entry = cache.UpsertRaw("Movies", server.Id, remoteId, new BaseItemDto { Name = "Movie" }, 0, "Movie");
        entry.Metadata.RemoteNativeId = "500";
        entry.Metadata.PrimaryImageTag = "/library/metadata/500/thumb/new";

        var library = new Mock<ILibraryManager>();
        library.Setup(x => x.GetNewItemId(It.IsAny<string>(), It.IsAny<Type>()))
            .Returns((string path, Type type) => new Guid(MD5.HashData(Encoding.UTF8.GetBytes(path + type.FullName))));
        var clientFactory = Mock.Of<IRemoteServerClientFactory>();
        var manager = new FederationLibraryManager(
            library.Object,
            NullLogger<FederationLibraryManager>.Instance,
            clientFactory,
            cache,
            new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, clientFactory),
            Mock.Of<MediaBrowser.Controller.Persistence.IMediaStreamRepository>());

        var external = new FakeExternalProvider();
        var providerManager = new Mock<IProviderManager>();
        providerManager
            .Setup(p => p.SaveImage(It.IsAny<MediaBrowser.Controller.Entities.BaseItem>(), It.IsAny<Stream>(), "image/jpeg", ImageType.Primary, null, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var service = new FederationArtworkService(
            NullLogger<FederationArtworkService>.Instance,
            manager,
            new ExternalCatalogRegistry(new[] { external }),
            providerManager.Object);

        var item = new Movie { Name = "Movie" };
        MediaBrowser.Controller.Entities.BaseItemExtensions.SetImagePath(
            item,
            ImageType.Primary,
            new MediaBrowser.Model.IO.FileSystemMetadata
            {
                FullName = "/old/poster.jpg",
                LastWriteTimeUtc = DateTime.UtcNow
            });
        item.SetProviderId(FederationArtworkService.PrimaryImageTagProviderId, identicalTagFromOtherServer
            ? $"different-plex:{remoteId:N}:{entry.Metadata.PrimaryImageTag}"
            : "/library/metadata/500/thumb/old");

        var changed = await service.SyncPrimaryImageAsync(item, entry, CancellationToken.None);

        Assert.True(changed);
        Assert.Equal($"{server.Id}:{remoteId:N}:{entry.Metadata.PrimaryImageTag}", item.GetProviderId(FederationArtworkService.PrimaryImageTagProviderId));
        Assert.Equal("500", external.LastNativeId);
        providerManager.Verify(p => p.SaveImage(
            item,
            It.IsAny<Stream>(),
            "image/jpeg",
            ImageType.Primary,
            null,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void Artwork_IsFetchedAtBoundedDisplaySizes()
    {
        var id = Guid.NewGuid();
        Assert.Equal(640, FederationArtworkService.MaxWidthFor("Episode"));
        Assert.Equal(1000, FederationArtworkService.MaxWidthFor("Movie"));
        Assert.Equal(1000, FederationArtworkService.MaxWidthFor("Series"));
        Assert.Equal(1000, FederationArtworkService.MaxWidthFor("Season"));
        Assert.Null(FederationArtworkService.MaxWidthFor("Unknown"));
        Assert.Equal(
            $"https://friend.example/Plugins/Federation/Peer/Images/{id:N}/Primary?token=t%2B1&maxWidth=640",
            FederationArtworkService.BuildPosterUrl("https://friend.example/", id, "t+1", 640));
        Assert.Equal(
            $"https://friend.example/Plugins/Federation/Peer/Images/{id:N}/Primary?token=t&maxWidth=1000",
            FederationArtworkService.BuildPosterUrl("https://friend.example", id, "t", FederationArtworkService.MaxWidthFor("Movie")));
        Assert.Equal(
            $"https://friend.example/Plugins/Federation/Peer/Images/{id:N}/Primary?token=t",
            FederationArtworkService.BuildPosterUrl("https://friend.example", id, "t", null));
    }

    [Fact]
    public async Task UnchangedPlexPoster_WithLocalImage_DoesNotFetchAgain()
    {
        var server = new RemoteServer { Id = "plex-same", Name = "Plex", Kind = ServerKind.Plex, Enabled = true };
        _plugin.Configuration.RemoteServers.Add(server);
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var entry = cache.UpsertRaw("Movies", server.Id, Guid.NewGuid(), new BaseItemDto { Name = "Movie" }, 0, "Movie");
        entry.Metadata.RemoteNativeId = "501";
        entry.Metadata.PrimaryImageTag = "same-tag";

        var clients = Mock.Of<IRemoteServerClientFactory>();
        var manager = new FederationLibraryManager(
            Mock.Of<ILibraryManager>(),
            NullLogger<FederationLibraryManager>.Instance,
            clients,
            cache,
            new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, clients),
            Mock.Of<MediaBrowser.Controller.Persistence.IMediaStreamRepository>());
        var external = new FakeExternalProvider();
        var providerManager = new Mock<IProviderManager>();
        var service = new FederationArtworkService(
            NullLogger<FederationArtworkService>.Instance,
            manager,
            new ExternalCatalogRegistry(new[] { external }),
            providerManager.Object);
        var item = new Movie { Name = "Movie" };
        MediaBrowser.Controller.Entities.BaseItemExtensions.SetImagePath(
            item,
            ImageType.Primary,
            new MediaBrowser.Model.IO.FileSystemMetadata
            {
                FullName = "/cached/poster.jpg",
                LastWriteTimeUtc = DateTime.UtcNow
            });
        item.SetProviderId(FederationArtworkService.PrimaryImageTagProviderId, $"{server.Id}:{entry.GetPrimarySource()!.RemoteItemId:N}:same-tag");

        Assert.False(await service.SyncPrimaryImageAsync(item, entry, CancellationToken.None));
        Assert.Null(external.LastNativeId);
        providerManager.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task PlexPoster_WithoutCachedThumbTag_StillFetchesByNativeId()
    {
        var server = new RemoteServer
        {
            Id = "plex-notag",
            Name = "Plex",
            Kind = ServerKind.Plex,
            Enabled = true
        };
        _plugin.Configuration.RemoteServers.Add(server);
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var remoteId = Guid.NewGuid();
        var entry = cache.UpsertRaw("Movies", server.Id, remoteId, new BaseItemDto { Name = "Movie" }, 0, "Movie");
        entry.SetNativeId(server.Id, remoteId, "9626");

        var clients = Mock.Of<IRemoteServerClientFactory>();
        var manager = new FederationLibraryManager(
            Mock.Of<ILibraryManager>(),
            NullLogger<FederationLibraryManager>.Instance,
            clients,
            cache,
            new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, clients),
            Mock.Of<MediaBrowser.Controller.Persistence.IMediaStreamRepository>());
        var external = new FakeExternalProvider();
        var providerManager = new Mock<IProviderManager>();
        providerManager
            .Setup(p => p.SaveImage(It.IsAny<MediaBrowser.Controller.Entities.BaseItem>(), It.IsAny<Stream>(), "image/jpeg", ImageType.Primary, null, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var service = new FederationArtworkService(
            NullLogger<FederationArtworkService>.Instance,
            manager,
            new ExternalCatalogRegistry(new[] { external }),
            providerManager.Object);

        var item = new Movie { Name = "Movie" };
        MediaBrowser.Controller.Entities.BaseItemExtensions.SetImagePath(item, ImageType.Primary,
            new MediaBrowser.Model.IO.FileSystemMetadata { FullName = "/cached/old.jpg", LastWriteTimeUtc = DateTime.UtcNow });
        item.SetProviderId(FederationArtworkService.PrimaryImageTagProviderId, $"{server.Id}:{remoteId:N}:native:9626");
        Assert.True(await service.SyncPrimaryImageAsync(item, entry, CancellationToken.None));
        Assert.Equal("9626", external.LastNativeId);
        Assert.Equal($"{server.Id}:{remoteId:N}:native:9626", item.GetProviderId(FederationArtworkService.PrimaryImageTagProviderId));
        providerManager.Verify(p => p.SaveImage(
            item,
            It.IsAny<Stream>(),
            "image/jpeg",
            ImageType.Primary,
            null,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task MixedItem_JellyfinPrimary_StillCopiesPlexSiblingPoster()
    {
        var jellyfin = new RemoteServer
        {
            Id = "jf-primary",
            Name = "Jellyfin friend",
            Kind = ServerKind.Jellyfin,
            Enabled = true
        };
        var plex = new RemoteServer
        {
            Id = "plex-sib",
            Name = "Plex",
            Kind = ServerKind.Plex,
            Enabled = true
        };
        _plugin.Configuration.RemoteServers.Add(jellyfin);
        _plugin.Configuration.RemoteServers.Add(plex);
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var jfId = Guid.NewGuid();
        var plexId = Guid.NewGuid();
        var entry = cache.UpsertByProviderId(
            "Movies",
            "imdb",
            "tt-art-mixed",
            new BaseItemDto { Id = jfId, Name = "Shared" },
            jellyfin.Id,
            jfId,
            0,
            "Movie");
        cache.UpsertByProviderId(
            "Movies",
            "imdb",
            "tt-art-mixed",
            new BaseItemDto { Id = plexId, Name = "Shared" },
            plex.Id,
            plexId,
            1,
            "Movie");
        entry.SetNativeId(plex.Id, plexId, "9111");

        var clients = Mock.Of<IRemoteServerClientFactory>();
        var manager = new FederationLibraryManager(
            Mock.Of<ILibraryManager>(),
            NullLogger<FederationLibraryManager>.Instance,
            clients,
            cache,
            new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, clients),
            Mock.Of<MediaBrowser.Controller.Persistence.IMediaStreamRepository>());
        var external = new FakeExternalProvider();
        var providerManager = new Mock<IProviderManager>();
        providerManager
            .Setup(p => p.SaveImage(It.IsAny<MediaBrowser.Controller.Entities.BaseItem>(), It.IsAny<Stream>(), "image/jpeg", ImageType.Primary, null, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var service = new FederationArtworkService(
            NullLogger<FederationArtworkService>.Instance,
            manager,
            new ExternalCatalogRegistry(new[] { external }),
            providerManager.Object);

        entry.Metadata.PrimaryImageTag = "jellyfin-primary-tag";
        var item = new Movie { Name = "Shared" };
        MediaBrowser.Controller.Entities.BaseItemExtensions.SetImagePath(item, ImageType.Primary,
            new MediaBrowser.Model.IO.FileSystemMetadata { FullName = "/cached/old.jpg", LastWriteTimeUtc = DateTime.UtcNow });
        item.SetProviderId(FederationArtworkService.PrimaryImageTagProviderId, $"{plex.Id}:{plexId:N}:jellyfin-primary-tag");
        Assert.True(await service.SyncPrimaryImageAsync(item, entry, CancellationToken.None));
        Assert.Equal("9111", external.LastNativeId);
        providerManager.Verify(p => p.SaveImage(
            item,
            It.IsAny<Stream>(),
            "image/jpeg",
            ImageType.Primary,
            null,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task MissingMovieCover_UsesEmbeddedPoster_NotAFrame_AndSkipsRepeatWrites()
    {
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var entry = cache.UpsertRaw("Movies", "missing", Guid.NewGuid(), new BaseItemDto { Name = "Film" }, 0, "Movie");
        var clients = Mock.Of<IRemoteServerClientFactory>();
        var manager = new FederationLibraryManager(Mock.Of<ILibraryManager>(), NullLogger<FederationLibraryManager>.Instance,
            clients, cache, new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, clients),
            Mock.Of<MediaBrowser.Controller.Persistence.IMediaStreamRepository>());
        var images = new Mock<IProviderManager>();
        var item = new Movie { Name = "Film" };
        var service = new FederationArtworkService(NullLogger<FederationArtworkService>.Instance, manager,
            new ExternalCatalogRegistry(Array.Empty<IExternalCatalogProvider>()), images.Object);
        Assert.True(await service.SyncPrimaryImageAsync(item, entry, CancellationToken.None));
        images.Verify(p => p.SaveImage(item, It.Is<Stream>(s => s is MemoryStream), "image/png", ImageType.Primary,
            null, It.IsAny<CancellationToken>()), Times.Once);
        MediaBrowser.Controller.Entities.BaseItemExtensions.SetImagePath(item, ImageType.Primary,
            new MediaBrowser.Model.IO.FileSystemMetadata { FullName = "/cached/poster.png", LastWriteTimeUtc = DateTime.UtcNow });
        Assert.False(await service.SyncPrimaryImageAsync(item, entry, CancellationToken.None));
    }

    [Fact]
    public async Task FlexEpisodes_DoNotDownloadThousandsOfVideoStillsAsCovers()
    {
        var server = new RemoteServer { Id = "flex", Kind = ServerKind.JellyfinAccount, Enabled = true };
        _plugin.Configuration.RemoteServers.Add(server);
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var id = Guid.NewGuid();
        var entry = cache.UpsertRaw("TV", server.Id, id, new BaseItemDto { Name = "Episode" }, 0, "Episode");
        entry.SetNativeId(server.Id, id, id.ToString("N"));
        entry.GetPrimarySource()!.PrimaryImageTag = "still";
        var clients = Mock.Of<IRemoteServerClientFactory>();
        var manager = new FederationLibraryManager(Mock.Of<ILibraryManager>(), NullLogger<FederationLibraryManager>.Instance,
            clients, cache, new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, clients),
            Mock.Of<MediaBrowser.Controller.Persistence.IMediaStreamRepository>());
        var provider = new Mock<IExternalCatalogProvider>();
        provider.SetupGet(p => p.Kind).Returns(ServerKind.JellyfinAccount);
        var service = new FederationArtworkService(NullLogger<FederationArtworkService>.Instance, manager,
            new ExternalCatalogRegistry(new[] { provider.Object }), Mock.Of<IProviderManager>());
        Assert.False(await service.SyncPrimaryImageAsync(new MediaBrowser.Controller.Entities.TV.Episode(), entry, CancellationToken.None));
        provider.Verify(p => p.GetPrimaryImageResponseAsync(It.IsAny<RemoteServer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private sealed class FakeExternalProvider : IExternalCatalogProvider
    {
        public ServerKind Kind => ServerKind.Plex;

        public string? LastNativeId { get; private set; }

        public Task<ExternalImageSet?> GetImagesAsync(RemoteServer server, string nativeId, CancellationToken cancellationToken)
        {
            LastNativeId = nativeId;
            return Task.FromResult<ExternalImageSet?>(new ExternalImageSet(
                "https://plex.example/poster.jpg?token=internal",
                null));
        }

        public Task<HttpResponseMessage?> GetPrimaryImageResponseAsync(RemoteServer server, string nativeId, CancellationToken cancellationToken)
        {
            LastNativeId = nativeId;
            return Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[] { 1, 2, 3 })
                {
                    Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg") }
                }
            });
        }

        public Task<IReadOnlyList<ExternalLibrary>> GetLibrariesAsync(RemoteServer server, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ExternalLibrary>>(Array.Empty<ExternalLibrary>());

        public Task<IReadOnlyList<ExternalLibrary>> GetAllLibrariesAsync(RemoteServer server, CancellationToken cancellationToken)
            => GetLibrariesAsync(server, cancellationToken);

        public Task<IReadOnlyList<ExternalItem>?> GetItemsAsync(RemoteServer server, string libraryId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ExternalItem>?>(Array.Empty<ExternalItem>());

        public Task<IReadOnlyList<ExternalItem>?> GetAllItemsAsync(RemoteServer server, string libraryId, CancellationToken cancellationToken)
            => GetItemsAsync(server, libraryId, cancellationToken);

        public Task<string?> ResolveStreamUrlAsync(RemoteServer server, string nativeId, CancellationToken cancellationToken)
            => Task.FromResult<string?>(null);

        public Task<string?> TestConnectionAsync(RemoteServer server, CancellationToken cancellationToken)
            => Task.FromResult<string?>(server.Name);
    }
}
