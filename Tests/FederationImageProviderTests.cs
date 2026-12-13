using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Providers;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class FederationImageProviderTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly RemoteServer _server = new()
    {
        Id = "private-source", Kind = ServerKind.Plex, Enabled = true,
        Url = "https://private.invalid:32400/plex", ApiKey = "synthetic-token"
    };
    private readonly Mock<IExternalCatalogProvider> _catalog = new(MockBehavior.Strict);
    private readonly FederatedCacheEntry _entry;
    private readonly Movie _item = new();
    private readonly FederationImageProvider _images;
    private readonly FederationMetadataProvider _metadata;
    private readonly ArtworkHandler _handler = new();
    private readonly HttpClient _client;

    public FederationImageProviderTests()
    {
        _plugin.Configuration.RemoteServers.Add(_server);
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var clients = Mock.Of<IRemoteServerClientFactory>();
        var manager = new FederationLibraryManager(Mock.Of<ILibraryManager>(), NullLogger<FederationLibraryManager>.Instance,
            clients, cache, new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, clients), Mock.Of<IMediaStreamRepository>());
        var id = Guid.NewGuid();
        _entry = cache.UpsertRaw("Movies", _server.Id, id, new BaseItemDto { Id = id, Type = BaseItemKind.Movie }, 0, "Movie");
        _entry.SetNativeId(_server.Id, id, "777");
        _item.ProviderIds["FederationKey"] = _entry.Key;
        _catalog.SetupGet(p => p.Kind).Returns(ServerKind.Plex);
        _catalog.Setup(p => p.GetImagesAsync(_server, "777", It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult<ExternalImageSet?>(new ExternalImageSet(
                $"{_server.Url}/library/metadata/777/thumb/1?X-Plex-Token={_server.ApiKey}",
                $"{_server.Url}/library/metadata/777/art/2?X-Plex-Token={_server.ApiKey}")));
        _client = new HttpClient(_handler);
        _images = new FederationImageProvider(NullLogger<FederationImageProvider>.Instance, manager,
            new ExternalCatalogRegistry(new[] { _catalog.Object })) { ImageClient = _client };
        _metadata = new FederationMetadataProvider(NullLogger<FederationMetadataProvider>.Instance, manager, _images);
    }

    public void Dispose()
    {
        _client.Dispose();
        _plugin.Dispose();
    }

    private sealed class ArtworkHandler : HttpMessageHandler
    {
        public Uri? Requested { get; private set; }
        public bool Redirect { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested = request.RequestUri;
            if (Redirect)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = Requested } });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(new byte[] { 1, 2, 3 })
            });
        }
    }

    [Theory]
    [InlineData(ImageType.Primary, "thumb/1")]
    [InlineData(ImageType.Backdrop, "art/2")]
    public async Task PlexArtwork_ResolvesServerSideWithCurrentCredential(ImageType type, string path)
    {
        var image = (await _images.GetImages(_item, CancellationToken.None)).Single(i => i.Type == type);
        _server.ApiKey = "rotated-token";
        using var response = await _images.GetImageResponse(image.Url, CancellationToken.None);

        Assert.Equal($"{_server.Url}/library/metadata/777/{path}?X-Plex-Token=rotated-token", _handler.Requested?.AbsoluteUri);
        Assert.Null(response.RequestMessage);
        Assert.Equal(new byte[] { 1, 2, 3 }, await response.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("removed")]
    [InlineData("remapped")]
    [InlineData("relocated")]
    [InlineData("flex")]
    [InlineData("unknown")]
    public async Task PlexArtwork_RequiresExactCurrentSource(string change)
    {
        var url = (await _images.GetImages(_item, CancellationToken.None)).First().Url;
        var source = Assert.Single(_entry.GetSourcesSnapshot());
        switch (change)
        {
            case "disabled": _server.Enabled = false; break;
            case "removed": _entry.RemoveSources(_server.Id, new[] { source.RemoteItemId }); break;
            case "remapped": _entry.SetNativeId(_server.Id, source.RemoteItemId, "888"); break;
            case "relocated": _server.Url = "https://different.invalid"; break;
            case "flex": _server.Kind = ServerKind.JellyfinAccount; break;
            case "unknown": url += "/other"; break;
        }

        using var response = await _images.GetImageResponse(url, CancellationToken.None);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Null(_handler.Requested);
        _catalog.Verify(p => p.GetImagesAsync(It.IsAny<RemoteServer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("https://different.invalid/poster")]
    [InlineData("https://private.invalid:32401/plex/poster")]
    [InlineData("https://private.invalid:32400/other/poster")]
    [InlineData(null)]
    public async Task PlexArtwork_RejectsUnavailableOrOutOfScopeImages(string? target)
    {
        var image = (await _images.GetImages(_item, CancellationToken.None)).First();
        _catalog.Setup(p => p.GetImagesAsync(_server, "777", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExternalImageSet(target, null));

        using var response = await _images.GetImageResponse(image.Url, CancellationToken.None);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Null(_handler.Requested);
    }

    [Fact]
    public async Task PlexArtwork_DisabledDuringLookup_DoesNotFetchImage()
    {
        var image = (await _images.GetImages(_item, CancellationToken.None)).First();
        _catalog.Setup(p => p.GetImagesAsync(_server, "777", It.IsAny<CancellationToken>()))
            .Callback(() => _server.Enabled = false)
            .ReturnsAsync(new ExternalImageSet(_server.Url + "/poster", null));

        using var response = await _images.GetImageResponse(image.Url, CancellationToken.None);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Null(_handler.Requested);
    }

    [Fact]
    public async Task PlexArtwork_DoesNotPassThroughUpstreamRedirects()
    {
        var image = (await _images.GetImages(_item, CancellationToken.None)).First();
        _handler.Redirect = true;
        using var response = await _images.GetImageResponse(image.Url, CancellationToken.None);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Null(response.Headers.Location);
    }

    [Fact]
    public async Task PlexArtwork_MergedItemResolvesExactServerEvenWithMatchingIds()
    {
        var second = new RemoteServer { Id = "second", Kind = ServerKind.Plex, Enabled = true, Url = "https://second.invalid" };
        _plugin.Configuration.RemoteServers.Add(second);
        var id = Assert.Single(_entry.GetSourcesSnapshot()).RemoteItemId;
        _entry.AddSource(second.Id, id, 1);
        _entry.SetNativeId(second.Id, id, "777");
        _catalog.Setup(p => p.GetImagesAsync(second, "777", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExternalImageSet(second.Url + "/poster?X-Plex-Token=second-token", null));

        var images = (await _images.GetImages(_item, CancellationToken.None)).ToArray();
        Assert.Equal(new[] { ImageType.Primary, ImageType.Backdrop, ImageType.Primary }, images.Select(i => i.Type));
        _server.Enabled = false;
        using var missing = await _images.GetImageResponse(images[0].Url, CancellationToken.None);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Null(_handler.Requested);
        using var response = await _images.GetImageResponse(images[2].Url, CancellationToken.None);
        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal("second.invalid", _handler.Requested?.Host);
    }

    [Fact]
    public async Task PlexArtwork_MetadataImportCarriesOnlyResolvableLocalReferences()
    {
        var info = new MovieInfo();
        info.ProviderIds["FederationKey"] = _entry.Key;
        var result = await _metadata.GetMetadata(info, CancellationToken.None);
        Assert.True(result.HasMetadata);
        Assert.NotNull(result.RemoteImages);
        Assert.Equal(new[] { ImageType.Primary, ImageType.Backdrop }, result.RemoteImages.Select(i => i.Item2));
        foreach (var (url, _) in result.RemoteImages)
        {
            Assert.Matches("^federation-art://[0-9a-f]{32}$", url);
            using var response = await _images.GetImageResponse(url, CancellationToken.None);
            Assert.True(response.IsSuccessStatusCode);
        }
    }

    [Fact]
    public async Task PlexArtwork_FullCacheStillPublishesResolvableReferences()
    {
        // Two new references per lookup; cross the shared cache limit.
        for (var i = 0; i <= FederationImageProvider.ArtworkCapacity / 2; i++)
        {
            var images = (await _images.GetImages(_item, CancellationToken.None)).ToArray();
            Assert.Equal(new[] { ImageType.Primary, ImageType.Backdrop }, images.Select(i => i.Type));
            foreach (var image in images)
            {
                Assert.Matches("^federation-art://[0-9a-f]{32}$", image.Url);
                using var response = await _images.GetImageResponse(image.Url, CancellationToken.None);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Null(response.RequestMessage);
            }
        }
    }

    [Fact]
    public async Task PlexArtwork_OnlyPublishesOpaqueReferences()
    {
        var images = (await _images.GetImages(_item, CancellationToken.None)).ToArray();
        Assert.Equal(new[] { ImageType.Primary, ImageType.Backdrop }, images.Select(i => i.Type));
        var metadata = JsonSerializer.Serialize(images);
        Assert.DoesNotContain("X-Plex-Token", metadata, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_server.ApiKey, metadata);
        Assert.DoesNotContain("private.invalid", metadata);
        Assert.DoesNotContain(_server.Id, metadata);
        Assert.NotEqual(images[0].Url, images[1].Url);
        Assert.All(images, image => Assert.Matches("^federation-art://[0-9a-f]{32}$", image.Url));
    }
}
