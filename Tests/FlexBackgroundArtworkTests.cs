using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Providers;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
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
public sealed class FlexBackgroundArtworkTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly FederationItemCache _cache = new(NullLogger<FederationItemCache>.Instance);
    private readonly FederationLibraryManager _manager;
    private readonly Mock<IExternalCatalogProvider> _flex = new(MockBehavior.Strict);
    private readonly RemoteServer _account = new() { Id = "flex", Kind = ServerKind.JellyfinAccount, Enabled = true };

    public FlexBackgroundArtworkTests()
    {
        _plugin.Configuration.RemoteServers.Add(_account);
        BaseItem.FileSystem = Mock.Of<MediaBrowser.Model.IO.IFileSystem>();
        _flex.SetupGet(p => p.Kind).Returns(ServerKind.JellyfinAccount);
        var clients = Mock.Of<IRemoteServerClientFactory>();
        _manager = new FederationLibraryManager(Mock.Of<ILibraryManager>(), NullLogger<FederationLibraryManager>.Instance,
            clients, _cache, new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, clients),
            Mock.Of<IMediaStreamRepository>());
    }

    public void Dispose() => _plugin.Dispose();

    [Theory]
    [InlineData("Movie")]
    [InlineData("Episode")]
    public async Task FlexOnlyItems_DoNotAdvertiseRemoteImages(string type)
    {
        var (item, _) = AddFlexItem(type);
        var provider = new FederationImageProvider(NullLogger<FederationImageProvider>.Instance, _manager,
            new ExternalCatalogRegistry(new[] { _flex.Object }));

        Assert.False(provider.Supports(item));
        Assert.Empty(await provider.GetImages(item, CancellationToken.None));
        _flex.Verify(p => p.GetImagesAsync(It.IsAny<RemoteServer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void MixedItem_StillAdvertisesPeerImages()
    {
        var (item, entry) = AddFlexItem();
        var peer = new RemoteServer { Id = "peer", Kind = ServerKind.Jellyfin, Enabled = true };
        _plugin.Configuration.RemoteServers.Add(peer);
        entry.AddSource(peer.Id, Guid.NewGuid(), 1);
        var provider = new FederationImageProvider(NullLogger<FederationImageProvider>.Instance, _manager,
            new ExternalCatalogRegistry(new[] { _flex.Object }));

        Assert.True(provider.Supports(item));
    }

    [Fact]
    public async Task FlexDownloads_WaitForPreviousBodyAndMinimumSpacing()
    {
        var (firstItem, firstEntry) = AddFlexItem();
        var (secondItem, secondEntry) = AddFlexItem();
        using var firstBody = new PausedPosterBody();
        var secondStarted = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        SetupFlex(firstEntry).ReturnsAsync(PosterResponse(new StreamContent(firstBody)));
        SetupFlex(secondEntry).Returns(() =>
        {
            secondStarted.TrySetResult(Stopwatch.GetTimestamp());
            return Task.FromResult<HttpResponseMessage?>(PosterResponse());
        });
        var service = CreateService();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = service.SyncPrimaryImageAsync(firstItem, firstEntry, deadline.Token);
        await firstBody.Reading.Task.WaitAsync(deadline.Token);
        var second = service.SyncPrimaryImageAsync(secondItem, secondEntry, deadline.Token);
        var releasedAt = Stopwatch.GetTimestamp();
        try
        {
            Assert.False(secondStarted.Task.IsCompleted);
        }
        finally
        {
            firstBody.Resume.TrySetResult();
        }

        Assert.True(await first);
        Assert.True(await second);
        Assert.True(Stopwatch.GetElapsedTime(releasedAt, await secondStarted.Task) >= TimeSpan.FromMilliseconds(200));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedTag_SkipsRetryWhileAnotherPosterIsInFlight_AndRecoversOnNewTag(bool throws)
    {
        var (item, entry) = AddFlexItem();
        var (otherItem, otherEntry) = AddFlexItem();
        using var otherBody = new PausedPosterBody();
        var attempts = 0;
        SetupFlex(entry).Returns(() => ++attempts == 1
            ? throws
                ? Task.FromException<HttpResponseMessage?>(new HttpRequestException())
                : Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.NotFound))
            : Task.FromResult<HttpResponseMessage?>(PosterResponse()));
        SetupFlex(otherEntry).ReturnsAsync(PosterResponse(new StreamContent(otherBody)));
        var service = CreateService();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // Missing images can still use the normal placeholder on a failed download.
        Assert.True(await service.SyncPrimaryImageAsync(item, entry, deadline.Token));
        Assert.Equal("placeholder:1", item.GetProviderId(FederationArtworkService.PrimaryImageTagProviderId));
        item.SetImagePath(ImageType.Primary, new MediaBrowser.Model.IO.FileSystemMetadata { FullName = "/local/placeholder.png" });
        var unrelated = service.SyncPrimaryImageAsync(otherItem, otherEntry, deadline.Token);
        await otherBody.Reading.Task.WaitAsync(deadline.Token);
        try
        {
            Assert.False(await service.SyncPrimaryImageAsync(item, entry, deadline.Token).WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.Equal(1, attempts);
        }
        finally
        {
            otherBody.Resume.TrySetResult();
        }

        Assert.True(await unrelated);
        var source = entry.GetPrimarySource()!;
        source.PrimaryImageTag = "updated";
        Assert.True(await service.SyncPrimaryImageAsync(item, entry, deadline.Token));
        Assert.Equal(2, attempts);
        Assert.Equal($"{_account.Id}:{source.RemoteItemId:N}:updated", item.GetProviderId(FederationArtworkService.PrimaryImageTagProviderId));
    }

    [Fact]
    public async Task FailedTag_ExpiresAfterSixHours()
    {
        var (item, entry) = AddFlexItem();
        SetupFlex(entry).ReturnsAsync((HttpResponseMessage?)null);
        var clock = new ManualClock();
        var service = CreateService(clock);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await service.SyncPrimaryImageAsync(item, entry, deadline.Token);
        clock.Elapsed = TimeSpan.FromHours(6) - TimeSpan.FromSeconds(1);
        await service.SyncPrimaryImageAsync(item, entry, deadline.Token);
        VerifyFlexAttempts(entry, Times.Once());

        clock.Elapsed = TimeSpan.FromHours(6);
        await service.SyncPrimaryImageAsync(item, entry, deadline.Token);
        VerifyFlexAttempts(entry, Times.Exactly(2));
    }

    [Theory]
    [InlineData("removed-account")]
    [InlineData("disabled")]
    [InlineData("relocated")]
    [InlineData("changed-user")]
    [InlineData("changed-kind")]
    [InlineData("removed-entry")]
    [InlineData("removed-source")]
    [InlineData("remapped")]
    [InlineData("retagged")]
    public async Task QueuedFlexPoster_RequiresCurrentAccountAndExactSource(string change)
    {
        var (firstItem, firstEntry) = AddFlexItem();
        var (item, entry) = AddFlexItem();
        var source = entry.GetPrimarySource()!;
        using var body = new PausedPosterBody();
        SetupFlex(firstEntry).ReturnsAsync(PosterResponse(new StreamContent(body)));
        SetupFlex(entry).ReturnsAsync(PosterResponse());
        var service = CreateService(new ManualClock());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var first = service.SyncPrimaryImageAsync(firstItem, firstEntry, deadline.Token);
        await body.Reading.Task.WaitAsync(deadline.Token);
        // Exercise revocation both behind the gate and during its spacing delay.
        if (change != "removed-account")
        {
            body.Resume.TrySetResult();
            Assert.True(await first);
        }

        var queued = service.SyncPrimaryImageAsync(item, entry, deadline.Token);
        try
        {
            Assert.False(queued.IsCompleted);
            switch (change)
            {
                case "removed-account": _plugin.Configuration.RemoteServers.Remove(_account); break;
                case "disabled": _account.Enabled = false; break;
                case "relocated": _account.Url = "https://different.invalid"; break;
                case "changed-user": _account.UserId = "another-user"; break;
                case "changed-kind": _account.Kind = ServerKind.Plex; break;
                case "removed-entry": _cache.Clear(); break;
                case "removed-source": entry.RemoveSources(_account.Id, new[] { source.RemoteItemId }); break;
                case "remapped": entry.SetNativeId(_account.Id, source.RemoteItemId, "different"); break;
                case "retagged": source.PrimaryImageTag = "new"; break;
            }
        }
        finally
        {
            body.Resume.TrySetResult();
        }

        await Task.WhenAll(first, queued);
        _flex.Verify(p => p.GetPrimaryImageResponseAsync(It.IsAny<RemoteServer>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal("placeholder:1", item.GetProviderId(FederationArtworkService.PrimaryImageTagProviderId));
    }

    [Fact]
    public async Task QueuedDuplicate_RechecksFailedTagBeforeFetching()
    {
        var (item, entry) = AddFlexItem();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var failedResponse = new TaskCompletionSource<HttpResponseMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        SetupFlex(entry).Returns(failedResponse.Task);
        var service = CreateService();

        var first = service.SyncPrimaryImageAsync(item, entry, deadline.Token);
        var second = service.SyncPrimaryImageAsync(new Movie(), entry, deadline.Token);
        failedResponse.SetResult(null);
        await Task.WhenAll(first, second);

        VerifyFlexAttempts(entry, Times.Once());
    }

    [Fact]
    public async Task CallerCancellation_DoesNotCoolDownActiveOrQueuedTag()
    {
        var (item, entry) = AddFlexItem();
        var (queuedItem, queuedEntry) = AddFlexItem();
        using var body = new PausedPosterBody();
        SetupFlex(entry).ReturnsAsync(PosterResponse(new StreamContent(body)));
        var service = CreateService();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var activeCancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var queuedCancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var active = service.SyncPrimaryImageAsync(item, entry, activeCancellation.Token);
        await body.Reading.Task.WaitAsync(deadline.Token);
        var queued = service.SyncPrimaryImageAsync(queuedItem, queuedEntry, queuedCancellation.Token);

        queuedCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        VerifyFlexAttempts(queuedEntry, Times.Never());
        activeCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active);

        SetupFlex(entry).ReturnsAsync(PosterResponse());
        SetupFlex(queuedEntry).ReturnsAsync(PosterResponse());
        Assert.True(await service.SyncPrimaryImageAsync(item, entry, deadline.Token));
        Assert.True(await service.SyncPrimaryImageAsync(queuedItem, queuedEntry, deadline.Token));
        VerifyFlexAttempts(entry, Times.Exactly(2));
        VerifyFlexAttempts(queuedEntry, Times.Once());
    }

    [Fact]
    public async Task PlexArtwork_BypassesTheFlexGate()
    {
        var (flexItem, flexEntry) = AddFlexItem();
        using var body = new PausedPosterBody();
        SetupFlex(flexEntry).ReturnsAsync(PosterResponse(new StreamContent(body)));

        var plex = new RemoteServer { Id = "plex", Kind = ServerKind.Plex, Enabled = true };
        _plugin.Configuration.RemoteServers.Add(plex);
        var id = Guid.NewGuid();
        var plexEntry = _cache.UpsertRaw("Media", plex.Id, id, new BaseItemDto { Id = id, Name = "Plex Movie" }, 0, "Movie");
        plexEntry.SetNativeId(plex.Id, id, "123");
        var provider = new Mock<IExternalCatalogProvider>();
        provider.SetupGet(p => p.Kind).Returns(ServerKind.Plex);
        provider.Setup(p => p.GetPrimaryImageResponseAsync(plex, "123", It.IsAny<CancellationToken>())).ReturnsAsync(PosterResponse());
        var service = CreateService(otherProvider: provider.Object);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var flex = service.SyncPrimaryImageAsync(flexItem, flexEntry, deadline.Token);
        await body.Reading.Task.WaitAsync(deadline.Token);
        try
        {
            Assert.True(await service.SyncPrimaryImageAsync(new Movie(), plexEntry, deadline.Token).WaitAsync(TimeSpan.FromSeconds(1)));
            provider.Verify(p => p.GetPrimaryImageResponseAsync(plex, "123", It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            body.Resume.TrySetResult();
        }

        Assert.True(await flex);
    }

    [Fact]
    public async Task KnownWideFrameSkipsTheAccountDetailRequestAndPacingGate()
    {
        var (item, entry) = AddFlexItem();
        entry.SingleSource()!.PrimaryImageAspectRatio = 16d / 9;
        var service = CreateService();
        Assert.True(await service.SyncPrimaryImageAsync(item, entry, new MoviePosterIndex([entry]), default));
        VerifyFlexAttempts(entry, Times.Never());
        Assert.Equal("placeholder:1", item.GetProviderId(FederationArtworkService.PrimaryImageTagProviderId));
        entry.SingleSource()!.PrimaryImageAspectRatio = 0.67;
        SetupFlex(entry).ReturnsAsync(PosterResponse());
        Assert.True(await service.SyncPrimaryImageAsync(item, entry, default));
        VerifyFlexAttempts(entry, Times.Once());
    }

    private FederationArtworkService CreateService(TimeProvider? clock = null, IExternalCatalogProvider? otherProvider = null)
        => new(NullLogger<FederationArtworkService>.Instance, _manager,
            new ExternalCatalogRegistry(otherProvider == null ? new[] { _flex.Object } : new[] { _flex.Object, otherProvider }),
            Mock.Of<IProviderManager>())
        {
            Clock = clock ?? TimeProvider.System
        };

    private void VerifyFlexAttempts(FederatedCacheEntry entry, Times times)
        => _flex.Verify(p => p.GetPrimaryImageResponseAsync(_account, entry.GetPrimarySource()!.RemoteItemId.ToString("N"), It.IsAny<CancellationToken>()), times);

    private Moq.Language.Flow.ISetup<IExternalCatalogProvider, Task<HttpResponseMessage?>> SetupFlex(FederatedCacheEntry entry)
        => _flex.Setup(p => p.GetPrimaryImageResponseAsync(_account, entry.GetPrimarySource()!.RemoteItemId.ToString("N"), It.IsAny<CancellationToken>()));

    private static HttpResponseMessage PosterResponse(HttpContent? content = null)
    {
        content ??= new ByteArrayContent(new byte[] { 1, 2, 3 });
        content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class PausedPosterBody() : MemoryStream(new byte[] { 1, 2, 3 })
    {
        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reading.TrySetResult();
            await Resume.Task.WaitAsync(cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        public TimeSpan Elapsed { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
    }

    private (BaseItem Item, FederatedCacheEntry Entry) AddFlexItem(string type = "Movie")
    {
        var id = Guid.NewGuid();
        var entry = _cache.UpsertRaw("Media", _account.Id, id, new BaseItemDto { Id = id, Name = "Title" }, 0, type);
        entry.SetNativeId(_account.Id, id, id.ToString("N"));
        entry.GetPrimarySource()!.PrimaryImageTag = "poster";
        BaseItem item = type == "Episode" ? new Episode() : new Movie();
        item.SetProviderId("FederationKey", entry.Key);
        return (item, entry);
    }
}
