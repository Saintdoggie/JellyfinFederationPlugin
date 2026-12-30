using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class PosterBatchTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly FederationItemCache _cache = new(NullLogger<FederationItemCache>.Instance);
    private readonly RemoteServer _peer = new() { Id = Guid.NewGuid().ToString("N"), Enabled = true, Url = "https://peer.invalid" };
    private readonly List<(BaseItem Item, FederatedCacheEntry Entry)> _cards = [];
    private readonly Grants _handler = new();
    private readonly HttpClient _http;
    private readonly RemoteServerClient _client;
    private readonly FederationArtworkService _service;

    public PosterBatchTests()
    {
        BaseItem.FileSystem = Mock.Of<IFileSystem>();
        _plugin.Configuration.RemoteServers.Add(_peer);
        _http = new HttpClient(_handler) { BaseAddress = new Uri(_peer.Url) };
        _client = new RemoteServerClient(_peer, NullLogger.Instance, _http);
        var clients = new Mock<IRemoteServerClientFactory>();
        clients.Setup(f => f.GetClient(_peer.Id)).Returns(_client);
        var manager = new FederationLibraryManager(Mock.Of<ILibraryManager>(), NullLogger<FederationLibraryManager>.Instance,
            clients.Object, _cache, new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, clients.Object),
            Mock.Of<IMediaStreamRepository>());
        _service = new FederationArtworkService(NullLogger<FederationArtworkService>.Instance, manager,
            new ExternalCatalogRegistry([]), Mock.Of<IProviderManager>());
    }

    public void Dispose()
    {
        _client.Dispose();
        _http.Dispose();
        _plugin.Dispose();
    }

    private sealed class Grants : HttpMessageHandler
    {
        internal readonly List<string[]> Batches = [];
        internal int Singles;
        internal bool Unsupported;
        internal Action? OnRequest;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = json.RootElement;
            if (root.GetProperty("Purpose").GetString() != "Image")
                throw new InvalidOperationException();
            OnRequest?.Invoke();
            if (root.TryGetProperty("ItemIds", out var batch))
            {
                var ids = batch.EnumerateArray().Select(e => e.GetString()!).ToArray();
                Batches.Add(ids);
                if (Unsupported) return new(HttpStatusCode.BadRequest);
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { purpose = "Image", tokens = ids.Select(id => new { itemId = id, token = "art-" + id }) })
                };
            }
            Singles++;
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { purpose = "Image", token = "individual", expiresUtc = DateTime.UtcNow.AddMinutes(10) })
            };
        }
    }

    private FederatedCacheEntry Add(double ratio = 0.66)
    {
        var entry = _cache.UpsertRaw("Movies", _peer.Id, Guid.NewGuid(), new BaseItemDto
        {
            Name = "Film", PrimaryImageAspectRatio = ratio, ImageTags = new() { [ImageType.Primary] = "poster" }
        }, 1, "Movie");
        _cards.Add((new Movie(), entry));
        return entry;
    }

    private async Task Prepare(CancellationToken token = default)
    {
        var count = 0;
        await foreach (var row in _service.PreparePostersAsync(_cards, token))
            Assert.Equal(_cards[count++], row);
        Assert.Equal(_cards.Count, count);
    }

    [Fact]
    public void LibraryCoversCountsOnlyMovieAndSeriesPostersAndRecognizesTheCurrentSource()
    {
        void WithArt(string tag, double ratio = 0.67, string type = "Movie")
        {
            var entry = Add(ratio);
            entry.ItemType = type;
            var item = _cards[^1].Item;
            var source = entry.SingleSource()!;
            item.SetImagePath(ImageType.Primary, new FileSystemMetadata { FullName = "/art/poster.jpg" });
            item.SetProviderId(FederationArtworkService.PrimaryImageTagProviderId,
                tag == "own" ? $"{source.ServerId}:{source.RemoteItemId:N}:poster" : tag);
        }
        WithArt("matched:source");
        WithArt("tmdb:verified");
        WithArt("placeholder:1");
        WithArt("own", 1.8);
        WithArt("own", 1.8, "Episode");
        WithArt("own", type: "Series");
        WithArt("other:old", 1.8);
        Add();
        Assert.Equal(new LibraryCovers("Films", 7, 1, 1, 1, 2), LibraryCovers.Count("Films", _cards));
    }

    [Fact]
    public async Task PosterRequestsAreBatchedAndFeedTheUsualPerFileCache()
    {
        for (var i = 0; i < 150; i++) Add();
        await Prepare();
        Assert.Equal(new[] { 64, 64, 22 }, _handler.Batches.Select(b => b.Length));
        foreach (var (_, entry) in _cards)
        {
            var id = entry.SingleSource()!.RemoteItemId.ToString("N");
            Assert.Equal("art-" + id, (await _client.GetImageTokenAsync(id)).Token);
        }
        Assert.Equal(0, _handler.Singles);
        await Prepare();
        Assert.Equal(3, _handler.Batches.Count);
    }

    [Fact]
    public async Task PersonalHiddenRestrictedLinkedMultiSourceAndFrameCardsAreNotPrefetched()
    {
        Add();
        _cards[^1].Item.SetImagePath(ImageType.Primary, new FileSystemMetadata { FullName = "/manual.jpg" });
        _plugin.Configuration.HiddenFederatedItemIds = [Add().Key];
        Add(1.78);
        Add().SingleSource()!.LinkedRevision = "revision";
        Add().AddSource("other", Guid.NewGuid(), 2);
        var first = Add();
        var second = Add();
        await Prepare();
        Assert.Equal(new[] { first, second }.Select(e => e.SingleSource()!.RemoteItemId.ToString("N")), Assert.Single(_handler.Batches));
        _peer.FriendUserAccessRules.Add(new() { Mode = RemoteUserAccessMode.Blocked });
        Add();
        Add();
        await Prepare();
        Assert.Single(_handler.Batches);
    }

    [Fact]
    public async Task IncompatiblePeerIsTriedOnceThenUsesSingleRequests()
    {
        _handler.Unsupported = true;
        for (var i = 0; i < 130; i++) Add();
        await Prepare();
        Assert.Single(_handler.Batches);
        var (token, _) = await _client.GetImageTokenAsync(_cards[0].Entry.SingleSource()!.RemoteItemId.ToString("N"));
        Assert.Equal("individual", token);
        Assert.Equal(1, _handler.Singles);
    }

    [Fact]
    public async Task CancellationDuringTheBatchDoesNotStartFurtherPages()
    {
        using var stop = new CancellationTokenSource();
        _handler.OnRequest = stop.Cancel;
        for (var i = 0; i < 80; i++) Add();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Prepare(stop.Token));
        Assert.Single(_handler.Batches);
    }
}
