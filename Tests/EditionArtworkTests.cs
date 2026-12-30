using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Providers;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class EditionArtworkTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly FederationArtworkService _service;
    private readonly FederationImageProvider _images;
    private readonly Mock<IExternalCatalogProvider> _catalog = new();
    private readonly Mock<IProviderManager> _saves = new();
    private readonly FederationItemCache _cache = new(NullLogger<FederationItemCache>.Instance);
    private readonly Movie _movie = new();
    private readonly FederatedCacheEntry _entry;
    private readonly RemoteServer _first;

    public EditionArtworkTests()
    {
        BaseItem.FileSystem = Mock.Of<IFileSystem>();
        var factory = Mock.Of<IRemoteServerClientFactory>();
        var manager = new FederationLibraryManager(Mock.Of<ILibraryManager>(), NullLogger<FederationLibraryManager>.Instance,
            factory, _cache, new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, factory), Mock.Of<IMediaStreamRepository>());
        _catalog.SetupGet(c => c.Kind).Returns(ServerKind.Plex);
        var registry = new ExternalCatalogRegistry([_catalog.Object]);
        _images = new FederationImageProvider(NullLogger<FederationImageProvider>.Instance, manager, registry);
        _service = new FederationArtworkService(NullLogger<FederationArtworkService>.Instance, manager, registry, _saves.Object);
        _first = Add("a", 1.8);
        _entry = Assert.Single(_cache.GetAllEntries());
        _movie.ProviderIds["FederationKey"] = _entry.Key;
    }

    public void Dispose() => _plugin.Dispose();

    private RemoteServer Add(string id, double ratio)
    {
        var server = new RemoteServer { Id = id, Enabled = true, Kind = ServerKind.Plex, Url = "https://" + id + ".invalid" };
        _plugin.Configuration.RemoteServers.Add(server);
        var remote = Guid.NewGuid();
        var entry = _cache.UpsertByProviderId("Films", "imdb", "tt42", new BaseItemDto
        {
            Name = "Film", ImageTags = new() { [ImageType.Primary] = id }, PrimaryImageAspectRatio = ratio
        }, id, remote, _plugin.Configuration.RemoteServers.Count, "Movie");
        entry.SetNativeId(id, remote, id);
        _catalog.Setup(c => c.GetImagesAsync(server, id, It.IsAny<CancellationToken>())).ReturnsAsync(new ExternalImageSet(server.Url + "/poster", null));
        _catalog.Setup(c => c.GetPrimaryImageResponseAsync(server, id, It.IsAny<CancellationToken>())).ReturnsAsync(Poster);
        return server;
    }

    private static HttpResponseMessage Poster() => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/jpeg") } }
    };

    private static void Block(RemoteServer server) => server.FriendUserAccessRules.Add(new() { Mode = RemoteUserAccessMode.Blocked });

    [Fact]
    public void CoverRankPrefersLessCroppingAndNeverUsesAnUntaggedGuess()
    {
        int Score(string kind, double? ratio, string? tag = "poster") =>
            FederationArtworkService.Rank(new FederatedCacheEntry { ItemType = kind },
                new FederatedSource { PrimaryImageAspectRatio = ratio, PrimaryImageTag = tag });
        Assert.True(Score("Movie", 0.667) < Score("Movie", 0.92));
        Assert.True(Score("Series", 0.67) < Score("Series", null));
        Assert.True(Score("Movie", null) < Score("Movie", 1.8));
        Assert.True(Score("Movie", 1.8) < Score("Movie", 0.67, null));
        Assert.True(Score("Episode", 1.78) < Score("Episode", 1.3));
        Assert.True(Score("MusicAlbum", 1) < Score("MusicAlbum", .7));
    }

    [Theory]
    [InlineData("Northern.Lights.2023.2160p.WEB-DL.HEVC.mkv", 2023, 0, true)]
    [InlineData("Norhtern Lights", 2023, 3, true)]
    [InlineData("Northen Lights", 2023, 3, true)]
    [InlineData("Northern Lights", 2024, 0, false)]
    [InlineData("Northern Lights 2", 2023, 0, false)]
    [InlineData("Northern Lights Extended Cut", 2023, 0, false)]
    [InlineData("Northern Lights", 2023, 6, false)]
    [InlineData("Northern Lights", 0, 0, false)]
    [InlineData("Northern.Lights.2024.2160p.mkv", 2023, 0, false)]
    public async Task CoverMatchNeverChangesThePlaybackSource(string title, int year, int delta, bool expected)
    {
        _entry.SingleSource()!.PrimaryImageAspectRatio = 0.67;
        var runtime = TimeSpan.FromMinutes(114).Ticks;
        _entry.Metadata.Name = "Northern Lights";
        _entry.Metadata.ProviderIds = new() { ["Tmdb"] = "1324" };
        _entry.Metadata.ProductionYear = 2023;
        _entry.Metadata.RunTimeTicks = runtime;
        var peer = new RemoteServer { Id = "raw", Enabled = true, Url = "https://raw.invalid" };
        _plugin.Configuration.RemoteServers.Add(peer);
        var id = Guid.NewGuid();
        var raw = _cache.UpsertRaw("Films", peer.Id, id, new BaseItemDto
            { Name = title, ProductionYear = year, RunTimeTicks = runtime + delta * TimeSpan.TicksPerSecond }, 1, "Movie");
        _movie.ProviderIds["FederationKey"] = raw.Key;
        var candidates = new MoviePosterIndex([raw, _entry]);
        Assert.Equal(expected, candidates.Match(raw) == _entry);
        await _service.SyncPrimaryImageAsync(_movie, raw, candidates, default);
        var marker = _movie.GetProviderId(FederationArtworkService.PrimaryImageTagProviderId);
        if (expected) Assert.StartsWith("matched:a:", marker);
        else Assert.Equal("placeholder:1", marker);
        Assert.Equal(id, Assert.Single(_cache.GetEntryByKey(raw.Key)!.GetSourcesSnapshot()).RemoteItemId);
        Assert.Equal(raw.Key, _movie.GetProviderId("FederationKey"));
        Assert.Equal(title, raw.Metadata.Name);
    }

    [Fact]
    public async Task AmbiguousAndRevokedArtCannotBeBorrowed()
    {
        _entry.SingleSource()!.PrimaryImageAspectRatio = 0.67;
        var data = _entry.Metadata;
        data.Name = "Northern Lights";
        data.ProviderIds = new() { ["Tmdb"] = "1324" };
        data.ProductionYear = 2023;
        data.RunTimeTicks = TimeSpan.FromMinutes(110).Ticks;
        var raw = _cache.UpsertRaw("Films", "raw", Guid.NewGuid(), new BaseItemDto
            { Name = "Northen Lights", ProductionYear = 2023, RunTimeTicks = data.RunTimeTicks }, 1, "Movie");
        _plugin.Configuration.RemoteServers.Add(new RemoteServer { Id = "raw", Enabled = true, Url = "https://raw.invalid" });
        _movie.ProviderIds["FederationKey"] = raw.Key;
        var duplicate = _entry.Snapshot();
        Assert.Null(new MoviePosterIndex([_entry, duplicate]).Match(raw));
        _catalog.Setup(c => c.GetPrimaryImageResponseAsync(_first, "a", It.IsAny<CancellationToken>()))
            .Callback(() => Block(_first)).ReturnsAsync(Poster);
        await _service.SyncPrimaryImageAsync(_movie, raw, new MoviePosterIndex([_entry]), default);
        Assert.Equal("placeholder:1", _movie.GetProviderId(FederationArtworkService.PrimaryImageTagProviderId));
    }

    [Fact]
    public async Task PersonalPosterIsNotReplacedOrProbed()
    {
        _movie.SetImagePath(ImageType.Primary, new FileSystemMetadata { FullName = "/custom/art.jpg" });
        Assert.False(await _service.SyncPrimaryImageAsync(_movie, _entry, default));
        Assert.False(_images.Supports(_movie));
        Assert.Empty(await _images.GetImages(_movie, default));
        _saves.VerifyNoOtherCalls();
        _catalog.Verify(c => c.GetPrimaryImageResponseAsync(_first, "a", It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SharedPosterPrefersPortraitThenFallsBackOnMidflightDenial()
    {
        var better = Add("b", 0.67);
        var blocked = Add("c", 0.67);
        Block(blocked);
        _catalog.Setup(c => c.GetPrimaryImageResponseAsync(better, "b", It.IsAny<CancellationToken>()))
            .Callback(() => Block(better)).ReturnsAsync(Poster);
        Assert.True(await _service.SyncPrimaryImageAsync(_movie, _entry, default));
        _catalog.Verify(c => c.GetPrimaryImageResponseAsync(better, "b", It.IsAny<CancellationToken>()), Times.Once);
        _catalog.Verify(c => c.GetPrimaryImageResponseAsync(blocked, "c", It.IsAny<CancellationToken>()), Times.Never);
        Assert.StartsWith("a:", _movie.GetProviderId(FederationArtworkService.PrimaryImageTagProviderId));
    }

    [Fact]
    public async Task RevokedSourceCannotOfferOrRedeemCachedArt()
    {
        var image = Assert.Single(await _images.GetImages(_movie, default));
        Block(_first);
        Assert.Empty(await _images.GetImages(_movie, default));
        using var response = await _images.GetImageResponse(image.Url, default);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        _catalog.Verify(c => c.GetImagesAsync(_first, "a", It.IsAny<CancellationToken>()), Times.Once);
    }
    [Fact]
    public async Task AManualReplacementAfterAnImportIsNotOverwritten()
    {
        _saves.Setup(s => s.SaveImage(_movie, It.IsAny<Stream>(), "image/jpeg", ImageType.Primary, null, It.IsAny<CancellationToken>()))
            .Callback(() => _movie.SetImagePath(ImageType.Primary, new FileSystemMetadata { FullName = "/cache/poster.jpg", LastWriteTimeUtc = DateTime.UtcNow }))
            .Returns(Task.CompletedTask);
        Assert.True(await _service.SyncPrimaryImageAsync(_movie, _entry, default));
        _movie.SetImagePath(ImageType.Primary, new FileSystemMetadata { FullName = "/cache/personal.jpg", LastWriteTimeUtc = DateTime.UtcNow });
        _entry.GetPrimarySource()!.PrimaryImageTag = "new";
        Assert.False(await _service.SyncPrimaryImageAsync(_movie, _entry, default));
    }
    [Fact]
    public async Task DeniedPosterIsReplacedByThePlaceholderOnRefresh()
    {
        _saves.Setup(s => s.SaveImage(_movie, It.IsAny<Stream>(), "image/jpeg", ImageType.Primary, null, It.IsAny<CancellationToken>()))
            .Callback(() => _movie.SetImagePath(ImageType.Primary, new FileSystemMetadata { FullName = "/cache/poster.jpg", LastWriteTimeUtc = DateTime.UtcNow }))
            .Returns(Task.CompletedTask);
        Assert.True(await _service.SyncPrimaryImageAsync(_movie, _entry, default));
        Block(_first);
        Assert.True(await _service.SyncPrimaryImageAsync(_movie, _entry, default));
        Assert.Equal("placeholder:1", _movie.GetProviderId(FederationArtworkService.PrimaryImageTagProviderId));
    }

    [Fact]
    public async Task HiddenAfterLookupCannotRedeemAReferenceOrTriggerPosterFetch()
    {
        var image = Assert.Single(await _images.GetImages(_movie, default));
        _plugin.Configuration.HiddenFederatedItemIds = [_entry.Key];
        Assert.False(_images.Supports(_movie));
        using var response = await _images.GetImageResponse(image.Url, default);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await _service.SyncPrimaryImageAsync(_movie, _entry, default);
        _catalog.Verify(c => c.GetPrimaryImageResponseAsync(_first, "a", It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ChangedPeerAccountCannotReuseAnEarlierReference()
    {
        _first.UserId = "before";
        var image = Assert.Single(await _images.GetImages(_movie, default));
        _first.UserId = "after";
        _catalog.Setup(c => c.GetImagesAsync(_first, "a", It.IsAny<CancellationToken>())).ReturnsAsync((ExternalImageSet?)null);
        using var response = await _images.GetImageResponse(image.Url, default);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        _catalog.Verify(c => c.GetImagesAsync(_first, "a", It.IsAny<CancellationToken>()), Times.Once);
    }

    private const string Image = "https://image.tmdb.org/t/p/original/poster.jpg";
    private static RemoteSearchResult Hit(string name = "Northern Lights", int year = 2023,
        string id = "1234", string url = Image) => new()
        {
            Name = name, ProductionYear = year, ProviderIds = new() { ["Tmdb"] = id }, ImageUrl = url
        };

    private (FederatedCacheEntry Entry, MoviePosterIndex Covers, Mock<IRemoteMetadataProvider<Movie, MovieInfo>> Online)
        Lookup(params RemoteSearchResult[] hits)
    {
        var peer = new RemoteServer { Id = "raw", Enabled = true, Url = "https://raw.invalid" };
        _plugin.Configuration.RemoteServers.Add(peer);
        var raw = _cache.UpsertRaw("Films", peer.Id, Guid.NewGuid(), new BaseItemDto
        {
            Name = "Norhtern.Lights.2023.1080p.WEB-DL.x265.mkv", RunTimeTicks = TimeSpan.FromMinutes(122).Ticks
        }, 1, "Movie");
        _movie.ProviderIds["FederationKey"] = raw.Key;
        var online = new Mock<IRemoteMetadataProvider<Movie, MovieInfo>>();
        online.SetupGet(p => p.Name).Returns("TheMovieDb");
        _saves.Setup(p => p.GetMetadataProviders<Movie>(It.IsAny<Movie>(), It.IsAny<LibraryOptions>(), false))
            .Returns([online.Object]);
        online.Setup(p => p.GetSearchResults(It.IsAny<MovieInfo>(), It.IsAny<CancellationToken>())).ReturnsAsync(hits);
        online.Setup(p => p.GetImageResponse(Image, It.IsAny<CancellationToken>())).ReturnsAsync(Poster);
        _saves.Setup(s => s.SaveImage(_movie, It.IsAny<Stream>(), It.IsAny<string>(), ImageType.Primary, null, It.IsAny<CancellationToken>()))
            .Callback(() => _movie.SetImagePath(ImageType.Primary, new FileSystemMetadata { FullName = "/cache/art.jpg", LastWriteTimeUtc = DateTime.UtcNow }))
            .Returns(Task.CompletedTask);
        return (raw, new MoviePosterIndex([raw]), online);
    }

    [Fact]
    public async Task CoverLookupNeedsOptInSendsOnlyCleanEvidenceAndDoesNotIdentifyTheMovie()
    {
        var (raw, index, online) = Lookup(Hit(), Hit("Northern Lights 2"), Hit(year: 1997));
        Assert.True(await _service.SyncPrimaryImageAsync(_movie, raw, index, default));
        Assert.Equal("placeholder:1", _movie.GetProviderId(FederationArtworkService.PrimaryImageTagProviderId));
        online.VerifyNoOtherCalls();
        _plugin.Configuration.EnableTmdbCovers = true;
        Assert.True(await _service.SyncPrimaryImageAsync(_movie, raw, index, default));
        Assert.StartsWith("tmdb:", _movie.GetProviderId(FederationArtworkService.PrimaryImageTagProviderId));
        Assert.False(await _service.SyncPrimaryImageAsync(_movie, raw, index, default));
        online.Verify(p => p.GetSearchResults(It.Is<MovieInfo>(m => m.Name == "norhtern lights" && m.Year == 2023
            && m.ProviderIds.Count == 0 && string.IsNullOrEmpty(m.Path)), It.IsAny<CancellationToken>()), Times.Once);
        online.Verify(p => p.GetImageResponse(Image, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(raw.Key, _movie.GetProviderId("FederationKey"));
        Assert.False(_movie.ProviderIds.ContainsKey("Tmdb"));
        Assert.Contains("x265", raw.Metadata.Name);
        Block(_plugin.Configuration.RemoteServers.Last());
        Assert.True(await _service.SyncPrimaryImageAsync(_movie, raw, index, default));
        Assert.Equal("placeholder:1", _movie.GetProviderId(FederationArtworkService.PrimaryImageTagProviderId));
    }

    [Theory]
    [InlineData("ambiguous")]
    [InlineData("wrongyear")]
    [InlineData("sequel")]
    [InlineData("origin")]
    [InlineData("restricted")]
    [InlineData("manual")]
    public async Task CoverLookupRejectsUncertainOrUnavailableArtAndSuppressesRepeatMisses(string kind)
    {
        var (raw, index, online) = Lookup(kind switch
        {
            "ambiguous" => [Hit(), Hit(id: "111", url: "")],
            "wrongyear" => [Hit(year: 2024)],
            "sequel" => [Hit("Northern Lights II")],
            "origin" => [Hit(url: "https://image.tmdb.org.example.invalid/t/p/original/poster.jpg")],
            _ => [Hit()]
        });
        _plugin.Configuration.EnableTmdbCovers = true;
        if (kind == "manual") _movie.SetImagePath(ImageType.Primary, new FileSystemMetadata { FullName = "/custom/art.jpg" });
        if (kind == "restricted") Block(_plugin.Configuration.RemoteServers.Last());
        await _service.SyncPrimaryImageAsync(_movie, raw, index, default);
        Assert.False(await _service.SyncPrimaryImageAsync(_movie, raw, index, default));
        online.Verify(p => p.GetImageResponse(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        online.Verify(p => p.GetSearchResults(It.IsAny<MovieInfo>(), It.IsAny<CancellationToken>()),
            kind is "manual" or "restricted" ? Times.Never() : Times.Once());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CoverLookupVerifiesAnImdbOnlySearchAgainstTheExactReturnedId(bool same)
    {
        var (raw, index, online) = Lookup();
        _plugin.Configuration.EnableTmdbCovers = true;
        raw.Metadata.ProviderIds = new() { ["Imdb"] = "tt9912345" };
        var details = Hit();
        details.ProviderIds["Imdb"] = same ? "tt9912345" : "tt9912346";
        online.SetupSequence(p => p.GetSearchResults(It.IsAny<MovieInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Hit()]).ReturnsAsync([details]);
        Assert.True(await _service.SyncPrimaryImageAsync(_movie, raw, index, default));
        online.Verify(p => p.GetSearchResults(It.Is<MovieInfo>(i => i.ProviderIds.ContainsKey("Tmdb") && i.ProviderIds["Tmdb"] == "1234"
            && string.IsNullOrEmpty(i.Name)), It.IsAny<CancellationToken>()), Times.Once);
        online.Verify(p => p.GetImageResponse(Image, It.IsAny<CancellationToken>()), same ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task CoverLookupRechecksWhenPermissionChangesDuringDownload()
    {
        var (raw, index, online) = Lookup(Hit());
        _plugin.Configuration.EnableTmdbCovers = true;
        online.Setup(p => p.GetImageResponse(Image, It.IsAny<CancellationToken>()))
            .Callback(() => Block(_plugin.Configuration.RemoteServers.Last())).ReturnsAsync(Poster);
        Assert.True(await _service.SyncPrimaryImageAsync(_movie, raw, index, default));
        Assert.Equal("placeholder:1", _movie.GetProviderId(FederationArtworkService.PrimaryImageTagProviderId));
    }

    [Theory]
    [InlineData("ok")]
    [InlineData("denied")]
    [InlineData("different")]
    [InlineData("linked")]
    public async Task CoverLookupForMergedMoviesRequiresPermissionAndAgreementFromEveryCopy(string kind)
    {
        var (raw, index, online) = Lookup(Hit());
        _plugin.Configuration.EnableTmdbCovers = true;
        raw.Metadata.ProviderIds = new() { ["Tmdb"] = "1234" };
        raw.SingleSource()!.ProviderIds = raw.Metadata.ProviderIds;
        var second = new RemoteServer { Id = "second", Enabled = true, Url = "https://second.invalid" };
        _plugin.Configuration.RemoteServers.Add(second);
        raw.AddSource(second.Id, Guid.NewGuid(), 3);
        var other = raw.GetSourcesSnapshot().Single(s => s.ServerId == second.Id);
        other.ProviderIds = new() { ["Tmdb"] = kind == "different" ? "999" : "1234" };
        if (kind == "denied") Block(second);
        if (kind == "linked") other.LinkedRevision = "revision";
        Assert.True(await _service.SyncPrimaryImageAsync(_movie, raw, index, default));
        online.Verify(p => p.GetImageResponse(Image, It.IsAny<CancellationToken>()), kind == "ok" ? Times.Once() : Times.Never());
        Assert.Equal(2, raw.SourceCount);
    }

    [Fact]
    public async Task CoverLookupRejectsAChangedProviderIdOnImdbConfirmation()
    {
        var (raw, index, online) = Lookup();
        _plugin.Configuration.EnableTmdbCovers = true;
        raw.Metadata.ProviderIds = new() { ["Imdb"] = "tt9912345" };
        var different = Hit(id: "4567");
        different.ProviderIds["Imdb"] = "tt9912345";
        online.SetupSequence(p => p.GetSearchResults(It.IsAny<MovieInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Hit()]).ReturnsAsync([different]);
        await _service.SyncPrimaryImageAsync(_movie, raw, index, default);
        online.Verify(p => p.GetImageResponse(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CoverLookupRotatesPastRecentMissesWhenTheNextScanStarts()
    {
        var (raw, index, online) = Lookup();
        _plugin.Configuration.EnableTmdbCovers = true;
        Assert.True(await _service.SyncPrimaryImageAsync(_movie, raw, index, default));
        var next = new MoviePosterIndex([raw, _entry]);
        var order = _service.InRefreshOrder([(_movie, raw), (new Movie(), _entry)]);
        Assert.Equal(new[] { _entry, raw }, order.Select(row => row.Entry));
        for (int i = 0; i < 32; i++) Assert.True(next.TryReserveLookup());
        Assert.False(next.TryReserveLookup());
    }

    [Fact]
    public async Task CoverLookupManualArtClearsOnlyTheStalePlaceholderMarker()
    {
        var (raw, index, online) = Lookup();
        Assert.True(await _service.SyncPrimaryImageAsync(_movie, raw, index, default));
        Assert.Equal("placeholder:1", _movie.GetProviderId(FederationArtworkService.PrimaryImageTagProviderId));
        _movie.SetImagePath(ImageType.Primary, new FileSystemMetadata { FullName = "/custom/poster.jpg" });
        _plugin.Configuration.EnableTmdbCovers = true;
        Assert.True(await _service.SyncPrimaryImageAsync(_movie, raw, index, default));
        Assert.False(_movie.ProviderIds.ContainsKey(FederationArtworkService.PrimaryImageTagProviderId));
        Assert.False(_movie.ProviderIds.ContainsKey("FederationPosterStamp"));
        Assert.Equal(raw.Key, _movie.GetProviderId("FederationKey"));
        Assert.True(FederationArtworkService.PersonalArt(_movie));
        Assert.False(await _service.SyncPrimaryImageAsync(_movie, raw, index, default));
        online.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OriginalTitlePosterIsLocalOnlyAndRetiredWhenPermissionChanges()
    {
        var (raw, _, online) = Lookup(Hit());
        _plugin.Configuration.EnableTmdbCovers = true;
        raw.Metadata.Name = string.Empty;
        raw.Metadata.OriginalTitle = "Northern Lights";
        raw.Metadata.ProductionYear = 2023;
        _entry.Metadata.Name = "Northern Lights";
        _entry.Metadata.ProductionYear = 2023;
        _entry.Metadata.ProviderIds = new() { ["Tmdb"] = "123" };
        _entry.Metadata.RunTimeTicks = raw.Metadata.RunTimeTicks;
        _entry.SingleSource()!.PrimaryImageAspectRatio = 0.67;
        var index = new MoviePosterIndex([raw, _entry]);
        Assert.True(await _service.SyncPrimaryImageAsync(_movie, raw, index, default));
        Assert.StartsWith("matched:", _movie.GetProviderId(FederationArtworkService.PrimaryImageTagProviderId));
        Block(_first);
        Assert.True(await _service.SyncPrimaryImageAsync(_movie, raw, index, default));
        Assert.Equal("placeholder:1", _movie.GetProviderId(FederationArtworkService.PrimaryImageTagProviderId));
        Assert.Equal(raw.Key, _movie.GetProviderId("FederationKey"));
        Assert.False(_movie.ProviderIds.ContainsKey("Tmdb"));
        online.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CoverLookupSkipsWideDonorsAndKeepsPermittedPostersDuringAnOutage()
    {
        var (raw, _, _) = Lookup();
        _entry.Metadata.Name = "Northern Lights";
        _entry.Metadata.ProductionYear = 2023;
        _entry.Metadata.ProviderIds = new() { ["Tmdb"] = "123" };
        _entry.Metadata.RunTimeTicks = raw.Metadata.RunTimeTicks;
        var index = new MoviePosterIndex([raw, _entry]);
        Assert.True(await _service.SyncPrimaryImageAsync(_movie, raw, index, default));
        Assert.Equal("placeholder:1", _movie.GetProviderId(FederationArtworkService.PrimaryImageTagProviderId));
        var source = _entry.SingleSource()!;
        source.PrimaryImageAspectRatio = 0.67;
        Assert.True(await _service.SyncPrimaryImageAsync(_movie, raw, index, default));
        var matched = _movie.GetProviderId(FederationArtworkService.PrimaryImageTagProviderId);
        Assert.StartsWith("matched:", matched);
        source.PrimaryImageTag = "changed";
        _catalog.Setup(c => c.GetPrimaryImageResponseAsync(_first, "a", It.IsAny<CancellationToken>()))
            .ReturnsAsync((HttpResponseMessage?)null);
        Assert.False(await _service.SyncPrimaryImageAsync(_movie, raw, index, default));
        Assert.Equal(matched, _movie.GetProviderId(FederationArtworkService.PrimaryImageTagProviderId));
        Block(_first);
        Assert.True(await _service.SyncPrimaryImageAsync(_movie, raw, index, default));
        Assert.Equal("placeholder:1", _movie.GetProviderId(FederationArtworkService.PrimaryImageTagProviderId));
    }
}
