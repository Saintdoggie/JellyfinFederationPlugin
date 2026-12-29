using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace Jellyfin.Plugin.Federation.Tests;

/// <summary>
/// Regression coverage for the "seeking is broken / playback stalls" bug in Proxy
/// mode: <see cref="FederationStreamHandler.HandleProxyAsync"/> was reporting
/// <c>Content-Length</c> as <c>rangeStart + remote's partial length</c> instead of
/// just the remote's partial length, overstating it by exactly the seek offset on
/// every non-zero-start Range request - which is every seek, and every buffer-ahead
/// read during ordinary playback. Clients then waited for bytes that would never
/// arrive.
/// </summary>
[Collection("PluginInstance")]
public class FederationStreamHandlerTests : IDisposable
{
    private readonly RealPluginInstance _plugin;
    private readonly FederationStreamHandler _handler;
    private readonly RecordingLogger<FederationStreamHandler> _handlerLogger = new();
    private readonly ITestOutputHelper _output;

    public FederationStreamHandlerTests(ITestOutputHelper output)
    {
        _output = output;
        _plugin = new RealPluginInstance();
        _plugin.Configuration.RemoteServers.Add(new RemoteServer
        {
            Id = "serverA",
            Name = "Friend",
            Url = "http://friend.example:8096",
            ApiKey = "secret-key",
            Enabled = true
        });

        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var bandwidthMonitor = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, Moq.Mock.Of<IRemoteServerClientFactory>());
        var federationManager = new FederationLibraryManager(
            Moq.Mock.Of<MediaBrowser.Controller.Library.ILibraryManager>(),
            NullLogger<FederationLibraryManager>.Instance,
            Moq.Mock.Of<IRemoteServerClientFactory>(),
            cache,
            bandwidthMonitor, Moq.Mock.Of<MediaBrowser.Controller.Persistence.IMediaStreamRepository>());

        var accessControl = new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance);

        // HandleProxyAsync now mints a playback token from the remote before
        // relaying (see BuildDirectStreamUrlAsync) - a fake token-issuing client
        // stands in for that, separate from HttpClientOverride (which fakes the
        // actual byte-relay fetch to the token-gated DirectStream URL below).
        var tokenClient = new RemoteServerClient(
            _plugin.Configuration.RemoteServers.Single(),
            NullLogger.Instance,
            new HttpClient(new FakeHandler(_ => Json("{\"token\":\"fake-playback-token\"}"))) { BaseAddress = new Uri("http://friend.example:8096") });
        var clientFactory = new Moq.Mock<IRemoteServerClientFactory>();
        clientFactory.Setup(f => f.GetClient(Moq.It.IsAny<RemoteServer>())).Returns(tokenClient);

        _handler = new FederationStreamHandler(_handlerLogger, federationManager, accessControl, clientFactory.Object, new ExternalCatalogRegistry(Array.Empty<IExternalCatalogProvider>()), bandwidthMonitor);
    }

    private static HttpResponseMessage Json(string body)
    {
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    public void Dispose()
    {
        FederationStreamHandler.HttpClientOverride = null;
        _plugin.Dispose();
    }

    [Fact]
    public async Task ProxyCannotUseAPreviousClientAfterSameIdReplacement()
    {
        var old = _plugin.Configuration.RemoteServers.Single();
        _plugin.Configuration.RemoteServers[0] = new RemoteServer
        {
            Id = old.Id, Url = old.Url, Enabled = true, ApiKey = FederationTokenAuth.GenerateToken()
        };
        var requests = 0;
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var (request, response, body) = MakeContext("bytes=0-15");
        await _handler.HandleProxyAsync(old.Id, Guid.NewGuid().ToString("N"), request, response, default);
        Assert.Equal(StatusCodes.Status403Forbidden, response.StatusCode);
        Assert.Equal(0, requests);
        Assert.Equal(0, body.Length);
    }

    [Fact]
    public async Task ProxyRequestsAnItemBoundGrant_NotAnUnscopedViewerSession()
    {
        var server = _plugin.Configuration.RemoteServers.Single();
        var manager = new FederationLibraryManager(null!, NullLogger<FederationLibraryManager>.Instance, null!, null!, null!, null!);
        using var http = new HttpClient(new FakeHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/PlaybackToken", StringComparison.Ordinal)
            ? Json("""{"token":"specific"}""") : Json("""{"token":"generic"}"""))) { BaseAddress = new Uri(server.Url) };
        using var client = new RemoteServerClient(server, NullLogger.Instance, http);
        var factory = new Moq.Mock<IRemoteServerClientFactory>();
        factory.Setup(f => f.GetClient(server)).Returns(client);
        var relay = new FederationStreamHandler(_handlerLogger, manager, null!, factory.Object,
            new ExternalCatalogRegistry(Array.Empty<IExternalCatalogProvider>()), null!);
        var url = await relay.BuildDirectStreamUrlAsync(server.Id, Guid.NewGuid().ToString("N"), false, default, Guid.NewGuid().ToString("N"));
        Assert.EndsWith("?token=specific", url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StaticDirectRelay_UsesOriginalBytesEvenWithWanCap()
    {
        var server = _plugin.Configuration.RemoteServers.Single();
        server.StreamingMode = StreamingMode.Direct;
        server.WanCapMode = WanCapMode.Manual;
        server.WanMaxBitrateMbps = 12;
        server.WanMaxHeight = 1080;

        var url = await _handler.BuildDirectStreamUrlAsync(
            server.Id, Guid.NewGuid().ToString("N"), false, CancellationToken.None);

        Assert.Contains("/Plugins/Federation/DirectStream/", url);
        Assert.DoesNotContain("capMbps=", url);
        Assert.DoesNotContain("maxHeight=", url);
    }

    [Theory]
    [InlineData("https://user:password@friend.example:8096/Plugins/Federation/DirectStream/item?token=super-secret#fragment", "friend.example")]
    [InlineData("http://192.0.2.10/video?X-Plex-Token=plex-secret", "192.0.2.10")]
    [InlineData("not a valid stream URL token=still-secret", "remote server")]
    public void SafeUpstreamHost_StripsEveryCredentialBearingUrlComponent(string url, string expected)
    {
        var safeValue = FederationStreamHandler.GetSafeUpstreamHost(url);

        Assert.Equal(expected, safeValue);
        Assert.DoesNotContain("secret", safeValue, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", safeValue, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FlexRelay_OnlyForwardsAccountAuthAndByteRanges()
    {
        var flex = new RemoteServer { Kind = ServerKind.JellyfinAccount, Url = "https://private-source.invalid", ApiKey = "account-session" };
        _plugin.Configuration.RemoteServers.Add(flex);
        var url = flex.Url + "/Videos/" + Guid.NewGuid().ToString("N") + "/stream?Static=true";
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(req =>
        {
            Assert.Contains("Token=\"account-session\"", req.Headers.Authorization?.ToString());
            Assert.DoesNotContain("account-session", req.RequestUri!.ToString());
            Assert.False(req.Headers.Contains("X-Forwarded-For"));
            Assert.False(req.Headers.Contains("Cookie"));
            Assert.False(req.Headers.Contains("If-None-Match"));
            Assert.Equal("bytes=2-4", req.Headers.Range?.ToString());
            var upstream = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(new byte[] { 2, 3, 4 }) };
            upstream.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("video/mp4");
            upstream.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(2, 4, 10);
            upstream.Headers.Add("Set-Cookie", "source-session=private");
            upstream.Headers.Add("X-Upstream", "private-source.invalid");
            return upstream;
        }));
        var (request, response, body) = MakeContext("bytes=2-4");
        request.Headers.Authorization = "MediaBrowser Token=\"viewer-key\"";
        request.Headers["X-Forwarded-For"] = "192.0.2.12";
        request.Headers.Cookie = "viewer-cookie=private";
        request.Headers.IfNoneMatch = "\"viewer-validator\"";
        await _handler.HandleDirectGatewayAsync(url, request, response, CancellationToken.None);
        Assert.Equal(206, response.StatusCode);
        Assert.Equal(new byte[] { 2, 3, 4 }, body.ToArray());
        Assert.False(response.Headers.ContainsKey("Set-Cookie"));
        Assert.False(response.Headers.ContainsKey("X-Upstream"));
        Assert.Equal("Flex server", FederationStreamHandler.GetSafeUpstreamHost(url));
    }

    [Fact]
    public async Task AutoPath_PrefersHighestQualitySourceThatFitsMeasuredCap_AndPreservesItemRoute()
    {
        var highId = Guid.NewGuid();
        var healthyId = Guid.NewGuid();
        var high = new RemoteServer
        {
            Id = "plex-high",
            Name = "Plex high",
            Url = "http://plex-high.example",
            ApiKey = "high-token",
            Kind = ServerKind.Plex,
            Enabled = true,
            WanCapMode = WanCapMode.Manual,
            WanMaxBitrateMbps = 10
        };
        var healthy = new RemoteServer
        {
            Id = "plex-healthy",
            Name = "Plex healthy",
            Url = "http://plex-healthy.example",
            ApiKey = "healthy-token",
            Kind = ServerKind.Plex,
            Enabled = true,
            WanCapMode = WanCapMode.Manual,
            WanMaxBitrateMbps = 10
        };
        _plugin.Configuration.RemoteServers.Add(high);
        _plugin.Configuration.RemoteServers.Add(healthy);

        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var entry = cache.UpsertByProviderId(
            "Movies",
            "imdb",
            "tt-auto-fallback",
            new MediaBrowser.Model.Dto.BaseItemDto
            {
                Id = highId,
                Name = "Shared Movie",
                MediaStreams = new[]
                {
                    new MediaBrowser.Model.Entities.MediaStream
                    {
                        Type = MediaBrowser.Model.Entities.MediaStreamType.Video,
                        Height = 2160,
                        BitRate = 40_000_000
                    }
                }
            },
            high.Id,
            highId,
            0,
            "Movie");
        cache.UpsertByProviderId(
            "Movies",
            "imdb",
            "tt-auto-fallback",
            new MediaBrowser.Model.Dto.BaseItemDto
            {
                Id = healthyId,
                Name = "Shared Movie",
                MediaStreams = new[]
                {
                    new MediaBrowser.Model.Entities.MediaStream
                    {
                        Type = MediaBrowser.Model.Entities.MediaStreamType.Video,
                        Height = 1080,
                        BitRate = 8_000_000
                    }
                }
            },
            healthy.Id,
            healthyId,
            1,
            "Movie");
        entry.SetNativeId(high.Id, highId, "plex-native-high");
        entry.SetNativeId(healthy.Id, healthyId, "plex-native-healthy");

        var external = new Moq.Mock<IExternalCatalogProvider>();
        external.SetupGet(provider => provider.Kind).Returns(ServerKind.Plex);
        external.Setup(provider => provider.ResolveStreamUrlAsync(high, "plex-native-high", Moq.It.IsAny<CancellationToken>()))
            .Returns(Task.FromResult<string?>("http://media.example/high.mp4"));
        external.Setup(provider => provider.ResolveStreamUrlAsync(healthy, "plex-native-healthy", Moq.It.IsAny<CancellationToken>()))
            .Returns(Task.FromResult<string?>("http://media.example/healthy.mp4"));
        var registry = new ExternalCatalogRegistry(new[] { external.Object });
        var bandwidth = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, Moq.Mock.Of<IRemoteServerClientFactory>());
        var manager = new FederationLibraryManager(
            Moq.Mock.Of<MediaBrowser.Controller.Library.ILibraryManager>(),
            NullLogger<FederationLibraryManager>.Instance,
            Moq.Mock.Of<IRemoteServerClientFactory>(),
            cache,
            bandwidth,
            Moq.Mock.Of<MediaBrowser.Controller.Persistence.IMediaStreamRepository>());
        var handler = new FederationStreamHandler(
            NullLogger<FederationStreamHandler>.Instance,
            manager,
            new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance),
            Moq.Mock.Of<IRemoteServerClientFactory>(),
            registry,
            bandwidth);

        string? relayedUrl = null;
        var expected = Encoding.UTF8.GetBytes("healthy fallback bytes");
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(request =>
        {
            relayedUrl = request.RequestUri?.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(expected) };
        }));
        var (request, response, body) = MakeContext(null);

        await handler.HandleProxyAsync(
            high.Id,
            highId.ToString("N"),
            request,
            response,
            CancellationToken.None,
            autoSelect: true);

        Assert.Equal("http://media.example/healthy.mp4", relayedUrl);
        Assert.Equal(expected, body.ToArray());
        external.Verify(provider => provider.ResolveStreamUrlAsync(high, "plex-native-high", Moq.It.IsAny<CancellationToken>()), Moq.Times.Never);
        external.Verify(provider => provider.ResolveStreamUrlAsync(healthy, "plex-native-healthy", Moq.It.IsAny<CancellationToken>()), Moq.Times.Once);
    }

    [Fact]
    public async Task AutoPath_PrefersALiveSiblingInTheAdvertisedContainerFamily()
    {
        var mkvId = Guid.NewGuid();
        var mp4Id = Guid.NewGuid();
        var mkv = new RemoteServer
        {
            Id = "plex-mkv",
            Name = "Plex mkv",
            Url = "http://plex-mkv.example",
            ApiKey = "mkv-token",
            Kind = ServerKind.Plex,
            Enabled = true,
            WanCapMode = WanCapMode.Manual,
            WanMaxBitrateMbps = 20
        };
        var mp4 = new RemoteServer
        {
            Id = "plex-mp4",
            Name = "Plex mp4",
            Url = "http://plex-mp4.example",
            ApiKey = "mp4-token",
            Kind = ServerKind.Plex,
            Enabled = true,
            WanCapMode = WanCapMode.Manual,
            WanMaxBitrateMbps = 20
        };
        _plugin.Configuration.RemoteServers.Add(mkv);
        _plugin.Configuration.RemoteServers.Add(mp4);

        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var entry = cache.UpsertByProviderId(
            "Movies",
            "imdb",
            "tt-auto-container",
            new MediaBrowser.Model.Dto.BaseItemDto
            {
                Id = mkvId,
                Name = "Shared Movie",
                Container = "mkv",
                MediaStreams = new[]
                {
                    new MediaBrowser.Model.Entities.MediaStream
                    {
                        Type = MediaBrowser.Model.Entities.MediaStreamType.Video,
                        Height = 720,
                        BitRate = 4_000_000
                    }
                }
            },
            mkv.Id,
            mkvId,
            0,
            "Movie");
        cache.UpsertByProviderId(
            "Movies",
            "imdb",
            "tt-auto-container",
            new MediaBrowser.Model.Dto.BaseItemDto
            {
                Id = mp4Id,
                Name = "Shared Movie",
                Container = "mov,mp4,m4a,3gp,3g2,mj2",
                MediaStreams = new[]
                {
                    new MediaBrowser.Model.Entities.MediaStream
                    {
                        Type = MediaBrowser.Model.Entities.MediaStreamType.Video,
                        Height = 2160,
                        BitRate = 8_000_000
                    }
                }
            },
            mp4.Id,
            mp4Id,
            1,
            "Movie");
        entry.SetNativeId(mkv.Id, mkvId, "plex-native-mkv");
        entry.SetNativeId(mp4.Id, mp4Id, "plex-native-mp4");

        var external = new Moq.Mock<IExternalCatalogProvider>();
        external.SetupGet(provider => provider.Kind).Returns(ServerKind.Plex);
        external.Setup(provider => provider.ResolveStreamUrlAsync(mkv, "plex-native-mkv", Moq.It.IsAny<CancellationToken>()))
            .Returns(Task.FromResult<string?>("http://media.example/movie.mkv"));
        external.Setup(provider => provider.ResolveStreamUrlAsync(mp4, "plex-native-mp4", Moq.It.IsAny<CancellationToken>()))
            .Returns(Task.FromResult<string?>("http://media.example/movie.mp4"));
        var registry = new ExternalCatalogRegistry(new[] { external.Object });
        var bandwidth = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, Moq.Mock.Of<IRemoteServerClientFactory>());
        var manager = new FederationLibraryManager(
            Moq.Mock.Of<MediaBrowser.Controller.Library.ILibraryManager>(),
            NullLogger<FederationLibraryManager>.Instance,
            Moq.Mock.Of<IRemoteServerClientFactory>(),
            cache,
            bandwidth,
            Moq.Mock.Of<MediaBrowser.Controller.Persistence.IMediaStreamRepository>());
        var handler = new FederationStreamHandler(
            NullLogger<FederationStreamHandler>.Instance,
            manager,
            new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance),
            Moq.Mock.Of<IRemoteServerClientFactory>(),
            registry,
            bandwidth);

        string? relayedUrl = null;
        var expected = Encoding.UTF8.GetBytes("mkv sibling bytes");
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(request =>
        {
            relayedUrl = request.RequestUri?.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(expected) };
        }));
        var (request, response, body) = MakeContext(null);

        await handler.HandleProxyAsync(
            mkv.Id,
            mkvId.ToString("N"),
            request,
            response,
            CancellationToken.None,
            autoSelect: true);

        Assert.Equal("http://media.example/movie.mkv", relayedUrl);
        Assert.Equal(expected, body.ToArray());
        external.Verify(provider => provider.ResolveStreamUrlAsync(mkv, "plex-native-mkv", Moq.It.IsAny<CancellationToken>()), Moq.Times.Once);
        external.Verify(provider => provider.ResolveStreamUrlAsync(mp4, "plex-native-mp4", Moq.It.IsAny<CancellationToken>()), Moq.Times.Never);
    }

    [Fact]
    public async Task RelayFailure_DoesNotLogCredentialBearingUrlOrExceptionMessage()
    {
        const string secret = "do-not-log-this-token";
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(_ =>
            throw new HttpRequestException($"Request failed for https://friend.example/video?token={secret}")));
        var (request, response, _) = MakeContext(null);

        await _handler.HandleProxyAsync("serverA", Guid.NewGuid().ToString("N"), request, response, CancellationToken.None);

        Assert.Equal(StatusCodes.Status500InternalServerError, response.StatusCode);
        Assert.NotEmpty(_handlerLogger.Entries);
        Assert.All(_handlerLogger.Entries, entry =>
        {
            Assert.DoesNotContain(secret, entry.Message, StringComparison.Ordinal);
            Assert.Null(entry.Exception);
        });
    }

    private static (HttpRequest Request, HttpResponse Response, MemoryStream Body) MakeContext(string? rangeHeader)
    {
        var context = new DefaultHttpContext();
        if (rangeHeader != null)
        {
            context.Request.Headers["Range"] = rangeHeader;
        }

        var body = new MemoryStream();
        context.Response.Body = body;
        return (context.Request, context.Response, body);
    }

    [Fact]
    public async Task ProxyHead_ProbesTheRemoteAndReturnsRangeMetadataWithoutABody()
    {
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(req =>
        {
            Assert.Equal(HttpMethod.Head, req.Method);
            Assert.Equal("bytes=100-199", req.Headers.Range?.ToString());
            var upstream = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(Array.Empty<byte>())
            };
            upstream.Headers.TryAddWithoutValidation("Accept-Ranges", "bytes");
            upstream.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(100, 199, 1000);
            upstream.Content.Headers.ContentLength = 100;
            return upstream;
        }));

        var (request, response, body) = MakeContext("bytes=100-199");
        request.Method = HttpMethods.Head;
        await _handler.HandleProxyAsync("serverA", Guid.NewGuid().ToString("N"), request, response, CancellationToken.None);

        Assert.Equal(StatusCodes.Status206PartialContent, response.StatusCode);
        Assert.Equal(100, response.ContentLength);
        Assert.Equal("bytes 100-199/1000", response.Headers["Content-Range"].ToString());
        Assert.Equal("bytes", response.Headers["Accept-Ranges"].ToString());
        Assert.Equal(0, body.Length);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    public async Task DirectGateway_UsesNativeAuthorizationWithoutLeakingOrForwardingViewerCredentials(string method)
    {
        const string relayKey = "internal-key";
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(req =>
        {
            Assert.Equal(method, req.Method.Method);
            Assert.Equal("MediaBrowser Token=\"internal-key\"", req.Headers.Authorization?.ToString());
            Assert.DoesNotContain(relayKey, req.RequestUri!.ToString());
            Assert.False(req.Headers.Contains("X-Emby-Token"));
            Assert.Equal("bytes=2-4", req.Headers.Range?.ToString());
            var result = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(method == "HEAD" ? Array.Empty<byte>() : new byte[] { 2, 3, 4 })
            };
            result.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(2, 4, 10);
            result.Content.Headers.ContentLength = 3;
            return result;
        }));
        var (request, response, body) = MakeContext("bytes=2-4");
        request.Method = method;
        request.Headers.Authorization = "MediaBrowser Token=\"viewer-key\"";
        await _handler.HandleDirectGatewayAsync("http://127.0.0.1/Videos/item/stream?Static=true", request, response, CancellationToken.None, relayKey);

        Assert.Equal(206, response.StatusCode);
        Assert.Equal(method == "HEAD" ? 0 : 3, body.Length);
        Assert.DoesNotContain(relayKey, string.Join(" ", response.Headers));
    }

    [Fact]
    public async Task SlowDownstreamWrite_OverlapsTheNextUpstreamRead_AndKeepsEveryByte()
    {
        // A deterministic stand-in for two bandwidth-limited network hops.
        // The first downstream write cannot finish until the upstream starts
        // its next read. A serial relay stalls; a bounded pipelined one flows.
        var expected = Enumerable.Range(0, 700_123).Select(i => (byte)(i * 37)).ToArray();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var nextRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upstream = new SignallingReadStream(expected, nextRead);
        using var downstream = new WaitingWriteStream(nextRead.Task);
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(_ =>
        {
            var content = new StreamContent(upstream);
            content.Headers.ContentLength = expected.Length;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Response.Body = downstream;

        await _handler.HandleDirectGatewayAsync("http://127.0.0.1/relay", context.Request,
            context.Response, timeout.Token);

        Assert.False(timeout.IsCancellationRequested);
        Assert.Equal(expected, downstream.ToArray());
        Assert.Equal(expected.Length, context.Response.ContentLength);
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(768 * 1024)]
    public async Task OriginalVideo_DrainsTheReserveWhileTheSourceIsStalled(int stallAt)
    {
        var expected = new byte[2 * OriginalMediaReadAhead.MinimumBytes];
        new Random(76).NextBytes(expected);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var upstream = new PausedSource(expected, stallAt, stalled, recovered.Task);
        // The upload starts accepting bytes once the source has hit its stall.
        // The source does not recover until the upload drains all preceding bytes.
        using var downstream = new DrainReserveStream(stalled.Task, stallAt, recovered);
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(_ =>
        {
            var content = new StreamContent(upstream);
            content.Headers.ContentLength = expected.Length;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Response.Body = downstream;
        await _handler.HandleOriginalMediaGatewayAsync("http://localhost/Videos/item/stream?Static=true",
            context.Request, context.Response, timeout.Token, "test");
        Assert.False(timeout.IsCancellationRequested);
        Assert.True(recovered.Task.IsCompletedSuccessfully);
        Assert.Equal(expected, downstream.ToArray());
    }

    private sealed class PausedSource(byte[] bytes, int stallAt, TaskCompletionSource stalled, Task recovered) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (Position == stallAt)
            {
                stalled.TrySetResult();
                await recovered.WaitAsync(token);
            }

            if (Position < stallAt) buffer = buffer[..(int)Math.Min(buffer.Length, stallAt - Position)];
            return await base.ReadAsync(buffer, token);
        }
    }

    private sealed class DrainReserveStream(Task stalled, int stallAt, TaskCompletionSource recovered) : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            await stalled.WaitAsync(token);
            await base.WriteAsync(buffer, token);
            if (Length >= stallAt) recovered.TrySetResult();
        }
    }

    [Fact]
    public async Task OriginalVideo_BoundsSpeculativeReadsAndReturnsSlotsOnSeek()
    {
        var data = new byte[2 * OriginalMediaReadAhead.MinimumBytes];
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var active = new System.Collections.Generic.List<OriginalMediaReadAhead>();
        using var source = new MemoryStream(data);
        Assert.Null(OriginalMediaReadAhead.TryStart(source, 65536, deadline.Token));
        try
        {
            for (var i = 0; i < 4; i++)
            {
                var play = OriginalMediaReadAhead.TryStart(i == 0 ? source : new MemoryStream(data), data.Length, deadline.Token);
                active.Add(Assert.IsType<OriginalMediaReadAhead>(play));
            }
            Assert.Null(OriginalMediaReadAhead.TryStart(source, data.Length, deadline.Token));
            // Reading from the reserve without completing any HTTP writes must
            // not release further source reads.
            var first = new byte[OriginalMediaReadAhead.MinimumBytes];
            await active[0].Reader.ReadExactlyAsync(first, deadline.Token);
            Assert.Equal(OriginalMediaReadAhead.MinimumBytes, source.Position);
        }
        finally
        {
            foreach (var play in active) await play.DisposeAsync();
        }
        await using var reopened = OriginalMediaReadAhead.TryStart(source, data.Length, deadline.Token);
        Assert.NotNull(reopened);
    }

    [Fact]
    public async Task OriginalVideo_ShortBodyResumesTheExactRange()
    {
        const int offset = 311;
        const int cut = 123456;
        var expected = new byte[2 * OriginalMediaReadAhead.MinimumBytes];
        new Random(36).NextBytes(expected);
        var calls = 0;
        var upper = offset + expected.Length - 1;
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(request =>
        {
            var first = ++calls == 1;
            var start = offset + (first ? 0 : cut);
            Assert.Equal($"bytes={start}-{upper}", request.Headers.Range?.ToString());
            HttpContent content = first
                ? new StreamContent(new MemoryStream(expected[..cut]))
                : new ByteArrayContent(expected[cut..]);
            content.Headers.ContentLength = upper - start + 1;
            content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(start, upper, upper + 999);
            return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
        }));
        var (request, response, body) = MakeContext($"bytes={offset}-{upper}");
        request.Method = HttpMethods.Get;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await _handler.HandleOriginalMediaGatewayAsync("http://localhost/Videos/item/stream?Static=true",
            request, response, deadline.Token, "test");
        Assert.Equal(2, calls);
        Assert.Equal(expected, body.ToArray());
        Assert.Equal(206, response.StatusCode);
    }

    [Theory]
    [InlineData("bytes=311-", false)]
    [InlineData("bytes=311-400000", false)]
    [InlineData("bytes=311-400000", true)]
    public async Task OriginalVideo_IgnoredSeekResumesTheFullResponseFromTheLastWrittenByte(string seekRange, bool idleStall)
    {
        const int cut = 123456;
        var readStalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverResumes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expected = new byte[2 * OriginalMediaReadAhead.MinimumBytes];
        new Random(37).NextBytes(expected);
        var ranges = new System.Collections.Generic.List<string?>();
        using var client = new HttpClient(new FakeHandler(request =>
        {
            ranges.Add(request.Headers.Range?.ToString());
            if (ranges.Count == 1)
            {
                var content = new StreamContent(idleStall
                    ? new PausedSource(expected, cut, readStalled, neverResumes.Task)
                    : new MemoryStream(expected[..cut]));
                content.Headers.ContentLength = expected.Length;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }

            // Serve exactly what the relay asked for, even if its cursor is wrong.
            var range = Assert.Single(request.Headers.Range!.Ranges);
            var start = (int)range.From!.Value;
            var end = (int)(range.To ?? (expected.Length - 1));
            var resumed = new ByteArrayContent(expected[start..(end + 1)]);
            resumed.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(start, end, expected.Length);
            return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = resumed };
        }));
        FederationStreamHandler.HttpClientOverride = client;
        var (request, response, body) = MakeContext(seekRange);
        request.Method = HttpMethods.Get;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));

        await _handler.HandleOriginalMediaGatewayAsync("http://localhost/Videos/item/stream?Static=true",
            request, response, deadline.Token, "test");

        Assert.False(deadline.IsCancellationRequested);
        Assert.Equal(idleStall, readStalled.Task.IsCompletedSuccessfully);
        Assert.Equal(new[] { seekRange, $"bytes={cut}-" }, ranges);
        Assert.Equal(StatusCodes.Status200OK, response.StatusCode);
        Assert.Equal(expected.Length, response.ContentLength);
        Assert.Equal(expected, body.ToArray());
    }

    [Fact]
    public async Task OriginalVideo_ClientCancelsAStalledSeekWithoutResuming()
    {
        const int start = 311;
        const int cut = 123456;
        var expected = new byte[2 * OriginalMediaReadAhead.MinimumBytes];
        new Random(38).NextBytes(expected);
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverResumes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var upstream = new PausedSource(expected, cut, stalled, neverResumes.Task);
        using var downstream = new DrainReserveStream(stalled.Task, cut, written);
        using var client = new HttpClient(new FakeHandler(_ =>
        {
            calls++;
            var content = new StreamContent(upstream);
            content.Headers.ContentLength = expected.Length;
            content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(start,
                start + expected.Length - 1, start + expected.Length);
            return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
        }));
        FederationStreamHandler.HttpClientOverride = client;
        var lifetime = new SpyRequestLifetimeFeature();
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        context.Request.Method = HttpMethods.Get;
        context.Request.Headers.Range = $"bytes={start}-";
        context.Response.Body = downstream;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var relay = _handler.HandleOriginalMediaGatewayAsync("http://localhost/Videos/item/stream?Static=true",
            context.Request, context.Response, cancellation.Token, "test");
        await written.Task.WaitAsync(cancellation.Token);
        cancellation.Cancel();
        await relay.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, calls);
        Assert.True(lifetime.AbortCalled);
        Assert.Equal(expected[..cut], downstream.ToArray());
    }

    [Theory]
    [InlineData(120_000_000, 30_000_000)]
    [InlineData(8_000_000, 2_000_000)]
    [InlineData(null, 0)]
    public void OriginalVideo_StartsWithSelectedFileThenAdaptsToUpload(int? bitrate, int expectedReserve)
    {
        var reserve = OriginalMediaReadAhead.MediaReserve(bitrate);
        Assert.Equal(expectedReserve, reserve);
        var start = Math.Max(OriginalMediaReadAhead.MinimumBytes, reserve);
        var fast = OriginalMediaReadAhead.NextTarget(start, 20_000_000, TimeSpan.FromSeconds(1), reserve);
        var slow = OriginalMediaReadAhead.NextTarget(fast, 250_000, TimeSpan.FromSeconds(1), reserve);
        Assert.InRange(slow, start, fast - 1);
        Assert.True(fast <= OriginalMediaReadAhead.MaximumBytes);
    }

    [Fact]
    public async Task OriginalAudio_UsesSmallReserveAndSkipsProbeRequests()
    {
        const int bitrate = 320_000;
        var data = new byte[768 * 1024];
        using var source = new MemoryStream(data);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        const OriginalMediaKind kind = OriginalMediaKind.Audio;
        Assert.Null(OriginalMediaReadAhead.TryStart(source, 32 * 1024, deadline.Token, bitrate, kind));
        await using var play = OriginalMediaReadAhead.TryStart(source, data.Length, deadline.Token, bitrate, kind);
        Assert.NotNull(play);
        var reserve = OriginalMediaReadAhead.MediaReserve(bitrate, kind);
        Assert.Equal(80_000, reserve);
        await play.Reader.ReadExactlyAsync(new byte[reserve], deadline.Token);
        Assert.Equal(reserve, source.Position);
        Assert.Equal(2 * 1024 * 1024, OriginalMediaReadAhead.NextTarget(2 * 1024 * 1024,
            125_000_000, TimeSpan.FromSeconds(1), reserve, kind));
        Assert.Equal(64 * 1024, OriginalMediaReadAhead.NextTarget(64 * 1024, 0, TimeSpan.FromSeconds(1), 0, kind));
    }

    [Fact]
    public void OriginalVideo_SizesReserveFromCompletedUploadRateWithinLimits()
    {
        const int mib = OriginalMediaReadAhead.MinimumBytes;
        Assert.Equal(5 * mib, OriginalMediaReadAhead.NextTarget(2 * mib, 4 * mib, TimeSpan.FromSeconds(2)));
        Assert.Equal(3 * mib, OriginalMediaReadAhead.NextTarget(5 * mib, 32_000, TimeSpan.FromSeconds(2)));
        Assert.Equal(64 * mib, OriginalMediaReadAhead.NextTarget(64 * mib, 125_000_000, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task ReadAheadFailure_ResumesAfterTheCompletedWrite_NotAfterThePrefetchedBytes()
    {
        var expected = Enumerable.Range(0, 700_123).Select(i => (byte)(i * 37)).ToArray();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var nextRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var downstream = new WaitingWriteStream(nextRead.Task);
        var requests = 0;
        const int chunk = 262144;
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(request =>
        {
            if (++requests == 1)
            {
                var content = new StreamContent(new SignallingReadStream(expected, nextRead, failSecond: true));
                content.Headers.ContentLength = expected.Length;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }

            Assert.Equal("bytes=262144-", request.Headers.Range?.ToString());
            var resumed = new ByteArrayContent(expected[chunk..]);
            resumed.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(chunk, expected.Length - 1, expected.Length);
            return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = resumed };
        }));
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Response.Body = downstream;

        await _handler.HandleDirectGatewayAsync("http://127.0.0.1/relay", context.Request,
            context.Response, timeout.Token);

        Assert.False(timeout.IsCancellationRequested);
        Assert.Equal(2, requests);
        Assert.Equal(expected, downstream.ToArray());
    }

    private sealed class SignallingReadStream : MemoryStream
    {
        private readonly TaskCompletionSource _secondRead;
        private readonly bool _failSecond;
        private int _calls;

        public SignallingReadStream(byte[] bytes, TaskCompletionSource secondRead, bool failSecond = false) : base(bytes)
        {
            _secondRead = secondRead;
            _failSecond = failSecond;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (++_calls == 2)
            {
                _secondRead.TrySetResult();
                if (_failSecond) return ValueTask.FromException<int>(new IOException("Simulated read-ahead stall"));
            }
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class WaitingWriteStream : MemoryStream
    {
        private readonly Task _nextRead;
        private int _calls;

        public WaitingWriteStream(Task nextRead) => _nextRead = nextRead;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (++_calls == 1) await _nextRead.WaitAsync(cancellationToken);
            await base.WriteAsync(buffer, cancellationToken);
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(4, false)]
    [InlineData(8, false)]
    [InlineData(1, true)]
    [InlineData(4, true)]
    [InlineData(8, true)]
    public async Task DirectGateway_BoundedConcurrentRelays_PreserveBytesAndHonorCancellation(int concurrency, bool cancelMidStream)
    {
        const int length = 8 * 1024 * 1024 + 123;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var previousClient = FederationStreamHandler.HttpClientOverride;
        var sources = new GeneratedMediaStream[concurrency];
        var calls = 0;
        using var client = new HttpClient(new FakeHandler(request =>
        {
            Interlocked.Increment(ref calls);
            var index = int.Parse(request.RequestUri!.Query.AsSpan(1));
            var content = new StreamContent(sources[index]);
            content.Headers.ContentLength = length;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));
        FederationStreamHandler.HttpClientOverride = client;
        try
        {
            for (var round = 0; round < (cancelMidStream ? 1 : 2); round++)
            {
                var arrived = 0;
                var waitingForCancellation = 0;
                var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var contexts = new DefaultHttpContext[concurrency];
                var sinks = new VerifyingCountingStream[concurrency];
                var lifetimes = new SpyRequestLifetimeFeature[concurrency];
                for (var index = 0; index < concurrency; index++)
                {
                    sources[index] = new GeneratedMediaStream(length, index + round * concurrency, async token =>
                    {
                        if (Interlocked.Increment(ref arrived) == concurrency)
                        {
                            ready.TrySetResult();
                        }

                        await ready.Task.WaitAsync(token);
                    }, cancelMidStream ? () =>
                    {
                        if (Interlocked.Increment(ref waitingForCancellation) == concurrency)
                        {
                            cancellation.Cancel();
                        }
                    } : null);
                    sinks[index] = new VerifyingCountingStream(length, index + round * concurrency);
                    lifetimes[index] = new SpyRequestLifetimeFeature();
                    contexts[index] = new DefaultHttpContext();
                    contexts[index].Request.Method = HttpMethods.Get;
                    contexts[index].Response.Body = sinks[index];
                    contexts[index].Features.Set<IHttpRequestLifetimeFeature>(lifetimes[index]);
                }

                var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
                var stopwatch = Stopwatch.StartNew();
                var tasks = Enumerable.Range(0, concurrency).Select(index => _handler.HandleDirectGatewayAsync(
                    $"http://127.0.0.1/relay?{index}",
                    contexts[index].Request,
                    contexts[index].Response,
                    cancellation.Token)).ToArray();
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(35));
                stopwatch.Stop();
                var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;

                Assert.False(deadline.IsCancellationRequested);
                Assert.Equal(concurrency, arrived);
                Assert.Equal(concurrency * (round + 1), calls);
                for (var index = 0; index < concurrency; index++)
                {
                    Assert.Equal(StatusCodes.Status200OK, contexts[index].Response.StatusCode);
                    Assert.Equal(length, contexts[index].Response.ContentLength);
                    Assert.Equal(cancelMidStream ? 262144 : length, sinks[index].BytesWritten);
                    Assert.Equal(0, sinks[index].MismatchedBytes);
                    Assert.InRange(sinks[index].LargestWrite, 1, 262144);
                    Assert.True(sources[index].Disposed);
                    Assert.Equal(cancelMidStream, lifetimes[index].AbortCalled);
                    sinks[index].Dispose();
                }

                var totalBytes = sinks.Sum(sink => sink.BytesWritten);
                _output.WriteLine(
                    $"Concurrency={concurrency}, cancellation={cancelMidStream}, round={round + 1}, " +
                    $"bytes={totalBytes}, elapsedMs={stopwatch.Elapsed.TotalMilliseconds:F2}, " +
                    $"MiB/s={totalBytes / 1048576d / stopwatch.Elapsed.TotalSeconds:F2}, " +
                    $"processAllocatedBytes={allocated}. Synthetic generation/verification included; not a network or isolated allocation benchmark.");
            }
        }
        finally
        {
            cancellation.Cancel();
            FederationStreamHandler.HttpClientOverride = previousClient;
        }
    }

    private sealed class GeneratedMediaStream : Stream
    {
        private readonly int _length;
        private readonly int _seed;
        private readonly Func<CancellationToken, Task> _onFirstRead;
        private readonly Action? _onSecondRead;
        private int _position;

        public GeneratedMediaStream(int length, int seed, Func<CancellationToken, Task> onFirstRead, Action? onSecondRead)
        {
            _length = length;
            _seed = seed;
            _onFirstRead = onFirstRead;
            _onSecondRead = onSecondRead;
        }

        public bool Disposed { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_position == 0)
            {
                await _onFirstRead(cancellationToken);
            }
            else if (_onSecondRead != null)
            {
                _onSecondRead();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(buffer.Length, _length - _position);
            for (var index = 0; index < count; index++)
            {
                var position = _position + index;
                buffer.Span[index] = unchecked((byte)((position * 31) ^ (position >> 8) ^ (position >> 16) ^ (_seed * 97)));
            }

            _position += count;
            return count;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class VerifyingCountingStream : Stream
    {
        private readonly int _length;
        private readonly int _seed;

        public VerifyingCountingStream(int length, int seed)
        {
            _length = length;
            _seed = seed;
        }

        public long BytesWritten { get; private set; }
        public long MismatchedBytes { get; private set; }
        public int LargestWrite { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => BytesWritten;
        public override long Position
        {
            get => BytesWritten;
            set => throw new NotSupportedException();
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (BytesWritten + buffer.Length > _length)
            {
                throw new IOException("Relay exceeded the finite expected body length");
            }

            for (var index = 0; index < buffer.Length; index++)
            {
                var position = BytesWritten + index;
                var expected = unchecked((byte)((position * 31) ^ (position >> 8) ^ (position >> 16) ^ (_seed * 97)));
                if (buffer.Span[index] != expected)
                {
                    MismatchedBytes++;
                }
            }

            BytesWritten += buffer.Length;
            LargestWrite = Math.Max(LargestWrite, buffer.Length);
            return ValueTask.CompletedTask;
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Seek_MidFileRangeRequest_ContentLengthMatchesTheActualPartialBodySize()
    {
        // A 6,000,000-byte file; the client seeks and asks for everything from byte
        // 1,000,000 onward. The remote correctly returns a 206 with a Content-Length
        // of 5,000,000 (the partial length), which is exactly what this proxy must
        // also report to the client - not 6,000,000 (1,000,000 + 5,000,000), which
        // is what the bug reported.
        var remoteBytes = new byte[5_000_000];
        new Random(42).NextBytes(remoteBytes);

        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(req =>
        {
            Assert.Equal("bytes=1000000-", string.Join(",", req.Headers.GetValues("Range")));

            var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(remoteBytes)
            };
            resp.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(1_000_000, 5_999_999, 6_000_000);
            return resp;
        }));

        var (request, response, body) = MakeContext("bytes=1000000-");

        await _handler.HandleProxyAsync("serverA", Guid.NewGuid().ToString("N"), request, response, CancellationToken.None);

        Assert.Equal(5_000_000, response.ContentLength);
        Assert.Equal(remoteBytes.Length, body.Length);
    }

    [Fact]
    public async Task SuffixRange_ResumesWithinTheSourcesAbsoluteBounds()
    {
        var calls = 0;
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(req =>
        {
            calls++;
            Assert.Equal(calls == 1 ? "bytes=-20" : "bytes=90-99", req.Headers.Range!.ToString());
            var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = calls == 1 ? new PartialThenFailContent(new byte[10], 20) : new ByteArrayContent(new byte[10])
            };
            resp.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(calls == 1 ? 80 : 90, 99, 100);
            return resp;
        }));
        var (request, response, body) = MakeContext("bytes=-20");
        await _handler.HandleProxyAsync("serverA", Guid.NewGuid().ToString("N"), request, response, CancellationToken.None);
        Assert.Equal(2, calls);
        Assert.Equal(20, response.ContentLength);
        Assert.Equal(20, body.Length);
    }

    [Fact]
    public async Task InitialZeroStartRequest_ContentLengthMatchesFullBody()
    {
        // The one case the bug happened to get right by coincidence (0 + length ==
        // length) - kept as a baseline so a future change can't silently break this
        // path while "fixing" the seek case.
        var remoteBytes = Encoding.UTF8.GetBytes("hello world, this is the whole file");

        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(req =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(remoteBytes) };
            return resp;
        }));

        var (request, response, body) = MakeContext(null);

        await _handler.HandleProxyAsync("serverA", Guid.NewGuid().ToString("N"), request, response, CancellationToken.None);

        Assert.Equal(remoteBytes.Length, response.ContentLength);
        Assert.Equal(remoteBytes.Length, body.Length);
    }

    [Fact]
    public async Task UpstreamRefusesBytesZeroRange_RetriesWithoutRangeAndRelaysTheWholeFile()
    {
        // ffprobe opens a song with "Range: bytes=0-". A friend (or a proxy in
        // front of it) answering 416 left the song unprobed and unplayable.
        var remoteBytes = Encoding.UTF8.GetBytes("ID3 the whole song");
        var ranges = new System.Collections.Generic.List<string?>();
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(req =>
        {
            var range = req.Headers.TryGetValues("Range", out var values) ? string.Join(",", values) : null;
            ranges.Add(range);
            return range != null
                ? new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable) { Content = new ByteArrayContent(Array.Empty<byte>()) }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(remoteBytes) };
        }));

        var (request, response, body) = MakeContext("bytes=0-");
        await _handler.HandleProxyAsync("serverA", Guid.NewGuid().ToString("N"), request, response, CancellationToken.None, isAudio: true);

        Assert.Equal(new string?[] { "bytes=0-", null }, ranges);
        Assert.Equal(200, response.StatusCode);
        Assert.Equal(remoteBytes, body.ToArray());

        // A real partial request is not rewritten: its 416 goes back to the client.
        ranges.Clear();
        (request, response, body) = MakeContext("bytes=100-");
        await _handler.HandleProxyAsync("serverA", Guid.NewGuid().ToString("N"), request, response, CancellationToken.None, isAudio: true);
        Assert.Equal(new string?[] { "bytes=100-" }, ranges);
        Assert.Equal(416, response.StatusCode);
    }

    [Fact]
    public async Task ManualWanCap_DoesNotStarveTheTranscodersSourceInput()
    {
        // The cap belongs on the converted output, not on the original input
        // that ffmpeg must decode at real-time speed.
        var server = _plugin.Configuration.RemoteServers.Single(s => s.Id == "serverA");
        server.StreamingMode = StreamingMode.Proxy;
        server.WanCapMode = WanCapMode.Manual;
        server.WanMaxBitrateMbps = 1; // 125,000 bytes/sec

        var remoteBytes = new byte[400_000];
        new Random(11).NextBytes(remoteBytes);

        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(remoteBytes) }));

        var (request, response, body) = MakeContext(null);

        var stopwatch = Stopwatch.StartNew();
        await _handler.HandleProxyAsync("serverA", Guid.NewGuid().ToString("N"), request, response, CancellationToken.None);
        stopwatch.Stop();

        Assert.Equal(remoteBytes.Length, body.Length);

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"expected an unthrottled source relay, took {stopwatch.Elapsed}");
    }

    [Fact]
    public async Task ClientCancelsMidStream_AbortsConnectionInsteadOfReturningWithIncompleteBody()
    {
        // Reproduces the "Response Content-Length mismatch: too few bytes written"
        // crash: headers (with a Content-Length covering the whole remaining file)
        // are already sent, then the client's request is cancelled mid-transfer -
        // exactly what happens on every ordinary seek/prefetch range request a
        // video player opens and abandons. Before the fix, HandleProxyAsync just
        // returned in that case, leaving ASP.NET/Kestrel to discover far fewer
        // bytes were written than promised and throw its own fatal exception,
        // resetting the connection instead of closing it cleanly. The fix must
        // instead abort the connection itself so no such mismatch is ever detected.
        // Headers (Content-Length = 1,000,000, the "whole remaining file") get
        // committed as soon as the response arrives; the body stream itself then
        // throws OperationCanceledException on its very first read, standing in
        // for a client that cancels mid-transfer - deterministic and independent
        // of whether any particular in-memory Stream/HttpClient plumbing happens
        // to honor a pre-cancelled CancellationToken.
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(req =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new CancelingContent(1_000_000) }));

        var (request, response, body) = MakeContext(null);

        // DefaultHttpContext.Abort() only does anything if an
        // IHttpRequestLifetimeFeature is registered to receive it - a real
        // Kestrel-hosted request always has one; this bare test double does not
        // unless one is attached, so a spy stands in to observe whether our code
        // actually called HttpContext.Abort().
        var lifetime = new SpyRequestLifetimeFeature();
        response.HttpContext.Features.Set<IHttpRequestLifetimeFeature>(lifetime);

        await _handler.HandleProxyAsync("serverA", Guid.NewGuid().ToString("N"), request, response, CancellationToken.None);

        Assert.True(lifetime.AbortCalled);
    }

    [Fact]
    public async Task LinkedProxy_CacheMissOnSeekCannotSwitchOriginal()
    {
        var server = _plugin.Configuration.RemoteServers.Single();
        var id = Guid.NewGuid().ToString("N");
        var first = new string('A', 64);
        var replacement = new string('B', 64);
        var revision = first;
        using var http = new HttpClient(new FakeHandler(_ => Json(System.Text.Json.JsonSerializer.Serialize(new
        {
            token = Guid.NewGuid().ToString("N"), linkedOriginal = true, linkedRevision = revision
        })))) { BaseAddress = new Uri(server.Url) };
        using var client = new RemoteServerClient(server, NullLogger.Instance, http);
        var factory = new Moq.Mock<IRemoteServerClientFactory>();
        factory.Setup(f => f.GetClient(server)).Returns(client);
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var manager = new FederationLibraryManager(null!, NullLogger<FederationLibraryManager>.Instance, factory.Object, cache, null!, null!);
        var relay = new FederationStreamHandler(_handlerLogger, manager, null!, factory.Object,
            new ExternalCatalogRegistry(Array.Empty<IExternalCatalogProvider>()), null!);
        var gets = 0;
        using var stream = new HttpClient(new FakeHandler(_ =>
        {
            gets++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("original bytes") };
        }));
        FederationStreamHandler.HttpClientOverride = stream;
        async Task<int> Status(string stamp, string? range)
        {
            var (request, response, _) = MakeContext(range);
            request.QueryString = new QueryString("?linkedRevision=" + stamp);
            await relay.HandleProxyAsync(server.Id, id, request, response, default);
            return response.StatusCode;
        }
        Assert.Equal(200, await Status(first, null));
        RemoteServerClient.InvalidateItemPlaybackToken(server.Id, id, null);
        revision = replacement;
        Assert.Equal(403, await Status(first, "bytes=1024-"));
        Assert.Equal(1, gets);
        Assert.Equal(200, await Status(replacement, null));
        Assert.Equal(2, gets);
    }

    [Fact]
    public async Task RejectedLinkedRange_MustNotRemintAfterConcurrentInvalidation()
    {
        var server = _plugin.Configuration.RemoteServers.Single();
        var id = Guid.NewGuid().ToString("N");
        var mints = 0;
        using var http = new HttpClient(new FakeHandler(_ => ++mints == 1
            ? Json(System.Text.Json.JsonSerializer.Serialize(new { token = "first", linkedOriginal = true, linkedRevision = new string('A', 64) }))
            : Json("""{"token":"second"}"""))) { BaseAddress = new Uri(server.Url) };
        using var client = new RemoteServerClient(server, NullLogger.Instance, http);
        var factory = new Moq.Mock<IRemoteServerClientFactory>();
        factory.Setup(f => f.GetClient(server)).Returns(client);
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var manager = new FederationLibraryManager(null!, NullLogger<FederationLibraryManager>.Instance, factory.Object, cache, null!, null!);
        var relay = new FederationStreamHandler(_handlerLogger, manager, null!, factory.Object,
            new ExternalCatalogRegistry(Array.Empty<IExternalCatalogProvider>()), null!);
        using var stream = new HttpClient(new FakeHandler(_ =>
        {
            RemoteServerClient.InvalidateItemPlaybackToken(server.Id, id, null);
            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        }));
        FederationStreamHandler.HttpClientOverride = stream;
        var (request, response, _) = MakeContext("bytes=1024-");
        request.QueryString = new QueryString("?linkedRevision=" + new string('A', 64));
        await relay.HandleProxyAsync(server.Id, id, request, response, default);
        Assert.Equal(403, response.StatusCode);
        Assert.Equal(1, mints);
    }

    [Fact]
    public async Task RemoteRejectsCachedToken_RemintsAndRelaysAgain()
    {
        // The remote restarted and wiped its in-memory token stores, while this
        // side still holds a token it considers valid: the first relay attempt
        // comes back 403. The handler must drop the dead token, mint a fresh one,
        // and relay once more - without this recovery every stream stayed broken
        // for up to 5 hours (the session-token cache TTL) after each remote
        // restart, with player retries re-sending the exact dead token.
        var remoteBytes = Encoding.UTF8.GetBytes("recovered after re-mint");
        var attempts = 0;

        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(_ =>
        {
            attempts++;
            return attempts == 1
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(remoteBytes) };
        }));

        var (request, response, body) = MakeContext(null);

        await _handler.HandleProxyAsync("serverA", Guid.NewGuid().ToString("N"), request, response, CancellationToken.None);

        Assert.Equal(2, attempts);
        Assert.Equal(200, response.StatusCode);
        Assert.Equal(remoteBytes.Length, body.Length);
    }

    [Fact]
    public async Task RemoteRejectsCachedItemToken_RetryUsesFreshlyMintedToken()
    {
        // Companion to the test above, pinning the item-scoped token cache half
        // of the recovery: the rejected token must actually be dropped from
        // RemoteServerClient's cache, so the retry relay carries a DIFFERENT
        // (freshly minted) token - not the cached dead one pulled straight back
        // out. Without InvalidateItemPlaybackToken in the 401/403 path, the
        // second relay would re-send "tok-stale", get 403 again, and playback
        // would stay broken for the cache TTL after every remote restart.
        var remoteBytes = Encoding.UTF8.GetBytes("recovered with fresh token");
        var relayTokens = new System.Collections.Generic.List<string?>();

        var mintCount = 0;
        var tokenClient = new RemoteServerClient(
            _plugin.Configuration.RemoteServers.Single(),
            NullLogger.Instance,
            new HttpClient(new FakeHandler(_ => Json("{\"token\":\"tok-stale-" + (++mintCount == 1 ? "1" : "2") + "\"}"))) { BaseAddress = new Uri("http://friend.example:8096") });
        var clientFactory = new Moq.Mock<IRemoteServerClientFactory>();
        clientFactory.Setup(f => f.GetClient(Moq.It.IsAny<RemoteServer>())).Returns(tokenClient);

        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var bandwidthMonitor = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, Moq.Mock.Of<IRemoteServerClientFactory>());
        var federationManager = new FederationLibraryManager(
            Moq.Mock.Of<MediaBrowser.Controller.Library.ILibraryManager>(),
            NullLogger<FederationLibraryManager>.Instance,
            Moq.Mock.Of<IRemoteServerClientFactory>(),
            cache,
            bandwidthMonitor,
            Moq.Mock.Of<MediaBrowser.Controller.Persistence.IMediaStreamRepository>());

        var handlerWithFreshClient = new FederationStreamHandler(
            NullLogger<FederationStreamHandler>.Instance,
            federationManager,
            new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance),
            clientFactory.Object,
            new ExternalCatalogRegistry(Array.Empty<IExternalCatalogProvider>()),
            bandwidthMonitor);

        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(req =>
        {
            relayTokens.Add(System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query)["token"]);
            return relayTokens.Count == 1
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(remoteBytes) };
        }));

        var (request, response, body) = MakeContext(null);

        await handlerWithFreshClient.HandleProxyAsync("serverA", Guid.NewGuid().ToString("N"), request, response, CancellationToken.None);

        Assert.Equal(2, relayTokens.Count);
        Assert.Equal("tok-stale-1", relayTokens[0]);
        Assert.Equal("tok-stale-2", relayTokens[1]);
        Assert.Equal(2, mintCount);
        Assert.Equal(remoteBytes.Length, body.Length);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false, false, "bytes=1234-")]
    [InlineData(false, true, false, null)]
    [InlineData(false, false, true, "bytes=1234-")]
    public async Task RejectedStaticStreamToken_OnlyFallsBackToASiblingAllowedForEveryUser(bool restricted, bool grouped, bool auto = true, string? range = null)
    {
        var primary = _plugin.Configuration.RemoteServers.Single();
        var sibling = new RemoteServer { Id = "sibling", Url = "https://sibling.example", ApiKey = "peer-token", Enabled = true };
        if (restricted)
        {
            sibling.FriendUserAccessRules.Add(new RemoteUserAccessRule
            {
                RemoteUserId = Guid.NewGuid().ToString("N"),
                MaxAllowedRating = "PG-13"
            });
        }

        _plugin.Configuration.RemoteServers.Add(sibling);
        var primaryId = Guid.NewGuid();
        var siblingId = Guid.NewGuid();
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        if (grouped)
        {
            var film = new MediaBrowser.Model.Dto.BaseItemDto { Name = "Example", OfficialRating = "PG", RunTimeTicks = TimeSpan.FromMinutes(101).Ticks };
            var disc = new MediaBrowser.Model.Dto.BaseItemDto { Name = "Example_t00", OfficialRating = "R", RunTimeTicks = film.RunTimeTicks };
            var identified = cache.UpsertByProviderId("Movies", "imdb", "tt-group", film, primary.Id, primaryId, 0, "Movie");
            var raw = cache.UpsertRaw("Movies", sibling.Id, siblingId, disc, 1, "Movie");
            cache.GroupMovieCopies("Movies", new() { identified, raw }, new(), true);
            Assert.Equal(2, cache.GetEntryByKey(identified.Key)!.GetSourcesSnapshot().Length);
        }
        else
        {
            foreach (var (server, id) in new[] { (primary, primaryId), (sibling, siblingId) })
            {
                cache.UpsertByProviderId("Movies", "imdb", "tt-static-sibling", new MediaBrowser.Model.Dto.BaseItemDto
                {
                    Id = id, Name = "Shared movie", OfficialRating = "R"
                }, server.Id, id, 0, "Movie");
            }
        }

        var primaryMints = 0;
        var siblingMints = 0;
        using var primaryHttp = new HttpClient(new FakeHandler(req => req.RequestUri!.AbsolutePath.Contains("/PlaybackInfo/")
            ? Json("{\"MediaSources\":[{\"Container\":\"mkv\"}]}") : ++primaryMints == 1
            ? Json("{\"token\":\"stale\"}")
            : new HttpResponseMessage(HttpStatusCode.Forbidden))) { BaseAddress = new Uri(primary.Url) };
        using var siblingHttp = new HttpClient(new FakeHandler(_ =>
        {
            siblingMints++;
            return Json("{\"token\":\"sibling-token\"}");
        })) { BaseAddress = new Uri(sibling.Url) };
        var clientFactory = new Moq.Mock<IRemoteServerClientFactory>();
        clientFactory.Setup(f => f.GetClient(primary)).Returns(new RemoteServerClient(primary, NullLogger.Instance, primaryHttp));
        clientFactory.Setup(f => f.GetClient(sibling)).Returns(new RemoteServerClient(sibling, NullLogger.Instance, siblingHttp));
        var bandwidthMonitor = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, clientFactory.Object);
        var federationManager = new FederationLibraryManager(Moq.Mock.Of<MediaBrowser.Controller.Library.ILibraryManager>(),
            NullLogger<FederationLibraryManager>.Instance, clientFactory.Object, cache, bandwidthMonitor,
            Moq.Mock.Of<MediaBrowser.Controller.Persistence.IMediaStreamRepository>());
        var handler = new FederationStreamHandler(NullLogger<FederationStreamHandler>.Instance, federationManager,
            new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance, cache), clientFactory.Object,
            new ExternalCatalogRegistry(Array.Empty<IExternalCatalogProvider>()), bandwidthMonitor);

        var relayHosts = new System.Collections.Generic.List<string>();
        using var relayHttp = new HttpClient(new FakeHandler(req =>
        {
            relayHosts.Add(req.RequestUri!.Host);
            return relayHosts.Count == 1
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("sibling bytes") };
        }));
        FederationStreamHandler.HttpClientOverride = relayHttp;
        var (request, response, body) = MakeContext(range);

        await handler.HandleProxyAsync(primary.Id, primaryId.ToString("N"), request, response, CancellationToken.None, autoSelect: auto);

        Assert.Equal(2, primaryMints);
        if (!auto || range != null)
        {
            Assert.Equal(0, siblingMints);
            Assert.Single(relayHosts);
            Assert.Equal(StatusCodes.Status403Forbidden, response.StatusCode);
            Assert.Empty(body.ToArray());
            return;
        }
        Assert.Equal(restricted ? 0 : 1, siblingMints);
        Assert.Equal(restricted ? new[] { "friend.example" } : new[] { "friend.example", "sibling.example" }, relayHosts);
        Assert.Equal(restricted ? StatusCodes.Status500InternalServerError : StatusCodes.Status200OK, response.StatusCode);
        Assert.Equal(restricted ? string.Empty : "sibling bytes", Encoding.UTF8.GetString(body.ToArray()));
    }

    [Fact]
    public async Task StaleLookupRepairsExactIndexEvenWithSameGuidOnAnotherServer()
    {
        var server = _plugin.Configuration.RemoteServers.Single();
        server.Kind = ServerKind.Plex;
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var id = Guid.NewGuid();
        var entry = cache.UpsertRaw("Movies", "other", id, new MediaBrowser.Model.Dto.BaseItemDto { Id = id }, 0, "Movie");
        var target = cache.UpsertRaw("Movies", server.Id, id, new MediaBrowser.Model.Dto.BaseItemDto { Id = id }, 0, "Movie");
        target.SetNativeId(server.Id, id, "target");
        entry.SetNativeId("other", id, "other");
        var index = (System.Collections.Concurrent.ConcurrentDictionary<(string, Guid), string>)typeof(FederationItemCache)
            .GetField("_remoteIndex", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(cache)!;
        Assert.True(index.TryRemove((server.Id, id), out _));
        var factory = Moq.Mock.Of<IRemoteServerClientFactory>();
        var monitor = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, factory);
        var manager = new FederationLibraryManager(Moq.Mock.Of<MediaBrowser.Controller.Library.ILibraryManager>(),
            NullLogger<FederationLibraryManager>.Instance, factory, cache, monitor, Moq.Mock.Of<MediaBrowser.Controller.Persistence.IMediaStreamRepository>());
        var provider = new Moq.Mock<IExternalCatalogProvider>();
        provider.SetupGet(p => p.Kind).Returns(ServerKind.Plex);
        provider.Setup(p => p.ResolveStreamUrlAsync(server, "target", Moq.It.IsAny<CancellationToken>())).Returns(Task.FromResult<string?>("https://media.example/target"));
        var handler = new FederationStreamHandler(_handlerLogger, manager, new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance, cache),
            factory, new ExternalCatalogRegistry(new[] { provider.Object }), monitor);
        Assert.Equal("https://media.example/target", await handler.BuildDirectStreamUrlAsync(server.Id, id.ToString("N"), false, CancellationToken.None));
        Assert.Equal(target.Key, cache.TryGetLocalKeyForRemoteItem(server.Id, id));
        Assert.Equal(entry.Key, cache.TryGetLocalKeyForRemoteItem("other", id));
    }

    private sealed class SpyRequestLifetimeFeature : IHttpRequestLifetimeFeature
    {
        public bool AbortCalled { get; private set; }

        public CancellationToken RequestAborted { get; set; }

        public void Abort() => AbortCalled = true;
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public System.Collections.Generic.List<(string Message, Exception? Exception)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((formatter(state, exception), exception));
            }
        }
    }

    /// <summary>
    /// HttpContent whose body stream reports a length but throws
    /// <see cref="OperationCanceledException"/> the moment anything tries to read
    /// it - simulating a client that disconnects after headers went out but before
    /// any of the promised body was delivered.
    /// </summary>
    private sealed class CancelingContent : HttpContent
    {
        private readonly long _length;

        public CancelingContent(long length)
        {
            _length = length;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            length = _length;
            return true;
        }

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new ThrowingStream());

        private sealed class ThrowingStream : Stream
        {
            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new OperationCanceledException("Simulated client cancellation mid-stream");

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
                => throw new OperationCanceledException("Simulated client cancellation mid-stream");

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    [Fact]
    public async Task RetryReceivesNonPartialResponse_AbortsInsteadOfCorruptingStream()
    {
        // Reproduces an ultra-review finding: after a stall triggers an internal
        // retry from a non-zero offset, a remote/proxy that ignores the resumed
        // Range header and answers 200 (the whole file from byte 0) must not be
        // spliced onto what was already written - that corrupts the client's
        // decode stream and would eventually overflow the Content-Length already
        // committed on attempt 1.
        var firstChunk = new byte[100];
        new Random(11).NextBytes(firstChunk);
        var wrongChunk = new byte[900];
        new Random(12).NextBytes(wrongChunk);

        var callCount = 0;
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(req =>
        {
            callCount++;
            if (callCount == 1)
            {
                // Answers fully (Content-Length covers the whole 1000-byte file),
                // then stalls after handing back only the first 100 bytes -
                // triggering the internal stall/retry path.
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new PartialThenFailContent(firstChunk, 1000) };
            }

            // The resumed request correctly asks for "bytes=100-", but this buggy
            // remote/proxy ignores it and answers with the whole file from byte 0
            // instead of a 206 starting at offset 100.
            Assert.Equal("bytes=100-", string.Join(",", req.Headers.GetValues("Range")));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(wrongChunk) };
        }));

        var (request, response, body) = MakeContext(null);
        var lifetime = new SpyRequestLifetimeFeature();
        response.HttpContext.Features.Set<IHttpRequestLifetimeFeature>(lifetime);

        await _handler.HandleProxyAsync("serverA", Guid.NewGuid().ToString("N"), request, response, CancellationToken.None);

        Assert.True(lifetime.AbortCalled);
        Assert.Equal(firstChunk, body.ToArray());
    }

    [Fact]
    public async Task RetryReceivesNonSuccessAfterBodyBytes_AbortsInsteadOfReturningTruncatedResponse()
    {
        var firstChunk = new byte[100];
        new Random(21).NextBytes(firstChunk);
        var callCount = 0;
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(req =>
        {
            callCount++;
            if (callCount == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new PartialThenFailContent(firstChunk, 1000)
                };
            }

            Assert.Equal("bytes=100-", req.Headers.Range?.ToString());
            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        }));
        var (request, response, body) = MakeContext(null);
        var lifetime = new SpyRequestLifetimeFeature();
        response.HttpContext.Features.Set<IHttpRequestLifetimeFeature>(lifetime);

        await _handler.HandleProxyAsync("serverA", Guid.NewGuid().ToString("N"), request, response, CancellationToken.None);

        Assert.Equal(2, callCount);
        Assert.True(lifetime.AbortCalled);
        Assert.Equal(firstChunk, body.ToArray());
    }

    [Fact]
    public async Task CleanUpstreamEofBeforeContentLength_ResumesAtNextByteAndCompletesExactBody()
    {
        var expected = new byte[300];
        new Random(22).NextBytes(expected);
        const int firstLength = 117;
        var callCount = 0;
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(req =>
        {
            callCount++;
            if (callCount == 1)
            {
                Assert.False(req.Headers.Contains("Range"));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    // Clean EOF after 117 bytes despite declaring all 300.
                    Content = new StallAfterOneChunkContent(expected[..firstLength], expected.Length, isFinal: true)
                };
            }

            Assert.Equal($"bytes={firstLength}-", req.Headers.Range?.ToString());
            var resumed = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(expected[firstLength..])
            };
            resumed.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(firstLength, expected.Length - 1, expected.Length);
            return resumed;
        }));
        var (request, response, body) = MakeContext(null);
        var lifetime = new SpyRequestLifetimeFeature();
        response.HttpContext.Features.Set<IHttpRequestLifetimeFeature>(lifetime);

        await _handler.HandleProxyAsync("serverA", Guid.NewGuid().ToString("N"), request, response, CancellationToken.None);

        Assert.Equal(2, callCount);
        Assert.Equal(expected.Length, response.ContentLength);
        Assert.Equal(expected, body.ToArray());
        Assert.False(lifetime.AbortCalled);
    }

    /// <summary>
    /// HttpContent whose body stream hands back a fixed chunk of bytes and then
    /// throws a plain (non-cancellation) IOException on the next read - standing
    /// in for a remote connection that stalls/drops partway through a response.
    /// </summary>
    private sealed class PartialThenFailContent : HttpContent
    {
        private readonly byte[] _data;
        private readonly long _totalLength;

        public PartialThenFailContent(byte[] data, long totalLength)
        {
            _data = data;
            _totalLength = totalLength;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            length = _totalLength;
            return true;
        }

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new PartialThenFailStream(_data));

        private sealed class PartialThenFailStream : Stream
        {
            private readonly byte[] _data;
            private int _position;

            public PartialThenFailStream(byte[] data)
            {
                _data = data;
            }

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_position >= _data.Length)
                {
                    throw new IOException("Simulated connection stall");
                }

                var toCopy = Math.Min(_data.Length - _position, buffer.Length);
                _data.AsSpan(_position, toCopy).CopyTo(buffer.Span);
                _position += toCopy;
                return ValueTask.FromResult(toCopy);
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    [Fact]
    public async Task RepeatedStallsWithProgressBetweenThem_CompleteInsteadOfAbortingAfterThreeTotal()
    {
        // Regression test: MaxAttempts (3) used to be a lifetime budget for the
        // whole relay, so a long-running stream that hit its 4th stall anywhere
        // in its runtime - even after successfully relaying plenty of data in
        // between - died permanently and aborted the response. This is exactly
        // the shape a long federated relay hits in practice (e.g. FFmpeg reading
        // a proxied stream as its transcode input over a WAN link with ordinary
        // hiccups): the retry budget must reset on forward progress so more than
        // MaxAttempts stalls succeed, as long as each is followed by a
        // successfully relayed chunk before the next one.
        const int totalLength = 500;
        const int chunkSize = 100;
        var full = new byte[totalLength];
        new Random(7).NextBytes(full);

        var callCount = 0;
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(req =>
        {
            callCount++;
            var start = 0;
            if (req.Headers.TryGetValues("Range", out var values))
            {
                start = int.Parse(values.First().Substring("bytes=".Length).TrimEnd('-'));
            }

            var thisChunk = Math.Min(chunkSize, totalLength - start);
            var isFinal = start + thisChunk >= totalLength;
            var data = full.AsSpan(start, thisChunk).ToArray();

            var resp = new HttpResponseMessage(start == 0 ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
            {
                Content = new StallAfterOneChunkContent(data, totalLength - start, isFinal)
            };
            if (start > 0)
            {
                resp.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(start, totalLength - 1, totalLength);
            }

            return resp;
        }));

        var (request, response, body) = MakeContext(null);
        await _handler.HandleProxyAsync("serverA", Guid.NewGuid().ToString("N"), request, response, CancellationToken.None);

        Assert.Equal(full, body.ToArray());
        Assert.True(callCount > 3, $"expected more than MaxAttempts (3) upstream requests across the full relay, got {callCount}");
    }

    /// <summary>
    /// HttpContent whose body stream hands back exactly one chunk of bytes, then
    /// either signals a clean end-of-stream (the final chunk) or throws a plain
    /// (non-cancellation) IOException on the next read - standing in for a
    /// remote connection that stalls/drops right after delivering one chunk,
    /// requiring the caller to reconnect and resume from where it left off.
    /// </summary>
    private sealed class StallAfterOneChunkContent : HttpContent
    {
        private readonly byte[] _data;
        private readonly long _totalLength;
        private readonly bool _isFinal;

        public StallAfterOneChunkContent(byte[] data, long totalLength, bool isFinal)
        {
            _data = data;
            _totalLength = totalLength;
            _isFinal = isFinal;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            length = _totalLength;
            return true;
        }

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new StallAfterOneChunkStream(_data, _isFinal));

        private sealed class StallAfterOneChunkStream : Stream
        {
            private readonly byte[] _data;
            private readonly bool _isFinal;
            private int _position;

            public StallAfterOneChunkStream(byte[] data, bool isFinal)
            {
                _data = data;
                _isFinal = isFinal;
            }

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_position >= _data.Length)
                {
                    if (_isFinal)
                    {
                        return ValueTask.FromResult(0);
                    }

                    throw new IOException("Simulated connection stall");
                }

                var toCopy = Math.Min(_data.Length - _position, buffer.Length);
                _data.AsSpan(_position, toCopy).CopyTo(buffer.Span);
                _position += toCopy;
                return ValueTask.FromResult(toCopy);
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    [Fact]
    public async Task ReceiverFeedsThePlayerThroughAnUpstreamPauseOnOneConnection()
    {
        var data = new byte[2 * OriginalMediaReadAhead.MinimumBytes];
        new Random(88).NextBytes(data);
        const int pauseAt = 896 * 1024;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var downstream = new DrainReserveStream(paused.Task, pauseAt, drained);
        var calls = 0;
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(_ =>
        {
            calls++;
            var content = new StreamContent(new PausedSource(data, pauseAt, paused, drained.Task));
            content.Headers.ContentLength = data.Length;
            content.Headers.ContentType = new("video/mp4");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }));
        var (request, response, _) = MakeContext(null);
        response.Body = downstream;
        await _handler.HandleProxyAsync("serverA", Guid.NewGuid().ToString("N"), request, response, deadline.Token);
        Assert.True(drained.Task.IsCompletedSuccessfully);
        Assert.Equal(1, calls);
        Assert.Equal(data, downstream.ToArray());
    }

    [Theory]
    [InlineData("recover", 3)]
    [InlineData("new-version", 2)]
    [InlineData("new-length", 2)]
    [InlineData("denied", 2)]
    [InlineData("throttled", 2)]
    [InlineData("retry-after", 2)]
    [InlineData("disconnected", 1)]
    public async Task BriefOutageKeepsTheExactPositionAndIdentity(string mode, int attempts)
    {
        var data = new byte[2 * OriginalMediaReadAhead.MinimumBytes];
        new Random(6).NextBytes(data);
        const int cut = 331777;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var calls = 0;
        string? range = null, validator = null;
        var outage = new Stopwatch();
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(request =>
        {
            if (++calls == 1)
            {
                var first = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new PartialThenFailContent(data[..cut], data.Length)
                };
                first.Content.Headers.ContentType = new("video/mp4");
                first.Headers.ETag = new("\"original\"");
                if (mode == "disconnected") cancel.CancelAfter(50);
                outage.Start();
                return first;
            }
            range = request.Headers.Range?.ToString();
            validator = request.Headers.IfRange?.EntityTag?.Tag;
            if (mode == "denied") return new HttpResponseMessage(HttpStatusCode.Forbidden);
            if (mode == "throttled") return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            if (mode == "retry-after" || (mode == "recover" && calls == 2))
            {
                var down = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                if (mode == "retry-after") down.Headers.RetryAfter = new(TimeSpan.FromSeconds(20));
                return down;
            }
            var resumed = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(data[cut..]) };
            resumed.Headers.ETag = new(mode == "new-version" ? "\"other\"" : "\"original\"");
            resumed.Content.Headers.ContentType = new("video/mp4");
            var length = data.Length + (mode == "new-length" ? 1 : 0);
            resumed.Content.Headers.ContentRange = new(cut, length - 1, length);
            return resumed;
        }));
        var (request, response, body) = MakeContext(null);
        var lifetime = new SpyRequestLifetimeFeature();
        response.HttpContext.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        await _handler.HandleProxyAsync("serverA", Guid.NewGuid().ToString("N"), request, response, cancel.Token);
        Assert.Equal(attempts, calls);
        if (attempts > 1)
        {
            Assert.Equal($"bytes={cut}-", range);
            Assert.Equal("\"original\"", validator);
        }
        if (mode == "recover")
        {
            Assert.True(outage.ElapsedMilliseconds >= 650);
            Assert.Equal(data, body.ToArray());
            Assert.False(lifetime.AbortCalled);
        }
        else
        {
            Assert.True(lifetime.AbortCalled);
            Assert.Equal(data[..(int)body.Length], body.ToArray());
            Assert.True(body.Length <= cut);
        }
    }

    [Theory]
    [InlineData("original", true)]
    [InlineData("other", false)]
    [InlineData(null, false)]
    public async Task OwnerRetryRechecksTheSelectedFileBeforeAppendingBytes(string? current, bool allowed)
    {
        var attempts = 0;
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(_ =>
        {
            if (++attempts == 1) return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new PartialThenFailContent([1, 2], 4) };
            var rest = new ByteArrayContent([3, 4]);
            rest.Headers.ContentRange = new(2, 3, 4);
            return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = rest };
        }));
        var (request, response, body) = MakeContext(null);
        request.Method = "GET";
        var lifetime = new SpyRequestLifetimeFeature();
        response.HttpContext.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        await _handler.HandleOriginalMediaGatewayAsync("http://localhost/item", request, response,
            default, "test", fileStamp: "original", currentStamp: () => current);
        Assert.Equal(2, attempts);
        Assert.Equal(!allowed, lifetime.AbortCalled);
        Assert.Equal(allowed ? new byte[] { 1, 2, 3, 4 } : [1, 2], body.ToArray());
    }

    private sealed class PacedPlayer(Task interrupted, Task retry) : MemoryStream
    {
        internal bool SawOverlap;
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token = default)
        {
            if (Length == 0)
            {
                await interrupted.WaitAsync(token);
                await Task.Delay(40, token);
            }
            else if (!SawOverlap)
            {
                await retry.WaitAsync(token);
                SawOverlap = true;
            }
            await base.WriteAsync(bytes, token);
        }
    }

    [Theory]
    [InlineData("ok")]
    [InlineData("changed")]
    [InlineData("refused")]
    [InlineData("seek")]
    public async Task VerifiedNativeRangeReopensBeforePlayerDrainsQueuedBytes(string scenario)
    {
        const int start = 4096, cut = 900000;
        var data = new byte[2 * 1024 * 1024];
        new Random(421).NextBytes(data);
        var interrupted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var downstream = new PacedPlayer(interrupted.Task, retry.Task);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var initial = new PausedSource(data[..cut], cut, interrupted, Task.CompletedTask);
        int calls = 0;
        long? from = null, to = null;
        long deliveredWhenOpened = 0;
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(request =>
        {
            var first = ++calls == 1;
            if (!first)
            {
                from = request.Headers.Range!.Ranges.Single().From;
                to = request.Headers.Range.Ranges.Single().To;
                deliveredWhenOpened = downstream.Length;
                retry.TrySetResult();
                if (scenario == "seek") stop.Cancel();
                if (scenario == "refused") return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
            var result = new HttpResponseMessage(HttpStatusCode.PartialContent)
                { Content = first ? new StreamContent(initial) : new ByteArrayContent(data[cut..]) };
            result.Content.Headers.ContentType = new("video/mp4");
            result.Content.Headers.ContentRange = new(start + (first ? 0 : cut), start + data.Length - 1, start + data.Length + 5000);
            result.Content.Headers.ContentLength = first ? data.Length : data.Length - cut;
            result.Headers.ETag = new(!first && scenario == "changed" ? "\"v2\"" : "\"v1\"");
            return result;
        }));
        var (request, response, _) = MakeContext($"bytes={start}-{start + data.Length - 1}");
        request.Method = "GET";
        response.Body = downstream;
        var lifetime = new SpyRequestLifetimeFeature();
        response.HttpContext.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        await _handler.HandleOriginalMediaGatewayAsync("http://localhost/item", request, response, stop.Token, "key");
        Assert.Equal(2, calls);
        Assert.InRange(deliveredWhenOpened, 1, cut - 1);
        Assert.Equal(start + cut, from);
        Assert.Equal(start + data.Length - 1, to);
        Assert.Equal(scenario != "ok", lifetime.AbortCalled);
        Assert.Equal(data[..(int)downstream.Length], downstream.ToArray());
        if (scenario != "seek") Assert.Equal(scenario == "ok" ? data.Length : cut, downstream.Length);
    }

    // Exercise both actual relay loops. The first owner reply is cut after
    // three bytes on the simulated network, then the receiver must resume.
    private sealed class InterruptedBridge(FederationStreamHandler relay, bool replace, bool nativeTag) : HttpMessageHandler
    {
        internal int Calls;
        internal string? Stamp;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.Host == "localhost")
            {
                var retry = request.Headers.Range != null;
                var native = new HttpResponseMessage(retry ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(!retry ? [1, 2, 3, 4, 5, 6] : replace ? [40, 50, 60] : [4, 5, 6])
                };
                if (nativeTag) native.Headers.ETag = new(retry && replace ? "\"version-b\"" : "\"version-a\"");
                native.Content.Headers.ContentType = new("video/mp4");
                if (retry) native.Content.Headers.ContentRange = new(3, 5, 6);
                return native;
            }

            var (input, output, bytes) = MakeContext(request.Headers.Range?.ToString());
            input.Method = "GET";
            Calls++;
            await relay.HandleOriginalMediaGatewayAsync("http://localhost/Videos/movie/stream", input, output,
                token, "test", fileStamp: nativeTag ? null : Calls > 1 && replace ? "revision-b" : "revision-a");
            var identity = output.Headers[RelayContinuity.StampHeader].ToString();
            Stamp ??= identity;
            var wire = new HttpResponseMessage((HttpStatusCode)output.StatusCode)
            {
                Content = new StreamContent(new MemoryStream(Calls == 1 ? bytes.ToArray()[..3] : bytes.ToArray()))
            };
            wire.Headers.Add(RelayContinuity.StampHeader, identity);
            wire.Content.Headers.ContentLength = output.ContentLength;
            wire.Content.Headers.ContentType = new("video/mp4");
            if (Calls > 1) wire.Content.Headers.ContentRange = new(3, 5, 6);
            return wire;
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task ResumedProxyNeverJoinsSameSizeReplacementsAcrossOwnerGateway(bool replace, bool nativeTag)
    {
        var hop = new InterruptedBridge(_handler, replace, nativeTag);
        using var client = new HttpClient(hop);
        FederationStreamHandler.HttpClientOverride = client;
        var (request, response, body) = MakeContext(null);
        var lifetime = new SpyRequestLifetimeFeature();
        response.HttpContext.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        await _handler.HandleProxyAsync("serverA", Guid.NewGuid().ToString("N"), request, response, default);
        Assert.Equal(2, hop.Calls);
        Assert.True(PlaybackCacheProtocol.Hex(hop.Stamp));
        Assert.False(response.Headers.ContainsKey(RelayContinuity.StampHeader));
        Assert.Equal(replace, lifetime.AbortCalled);
        Assert.Equal(replace ? new byte[] { 1, 2, 3 } : [1, 2, 3, 4, 5, 6], body.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChunkedPartialResponseMustCompleteItsDeclaredRange(bool malformed)
    {
        var calls = 0;
        FederationStreamHandler.HttpClientOverride = new HttpClient(new FakeHandler(req =>
        {
            calls++;
            var content = new StreamContent(new MemoryStream(calls == 1 ? [1, 2] : [3, 4, 5]));
            content.Headers.ContentLength = null;
            content.Headers.ContentRange = new(calls > 1 ? 12 : malformed ? 11 : 10, 14, 50);
            return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
        }));
        var (request, response, body) = MakeContext("bytes=10-14");
        await _handler.HandleProxyAsync("serverA", Guid.NewGuid().ToString("N"), request, response, default);
        Assert.Equal(malformed ? 502 : 206, response.StatusCode);
        Assert.Equal(malformed ? 1 : 2, calls);
        Assert.Equal(malformed ? Array.Empty<byte>() : [1, 2, 3, 4, 5], body.ToArray());
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }
}
