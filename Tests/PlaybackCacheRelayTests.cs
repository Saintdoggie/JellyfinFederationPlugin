using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Jellyfin.Plugin.Federation.Api;
using MediaBrowser.Controller.Security;
using Microsoft.AspNetCore.Mvc;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class PlaybackCacheRelayTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly Guid _item = Guid.NewGuid();
    private readonly User _user = new("viewer", "test", "test") { Id = Guid.NewGuid() };
    private readonly User _other = new("other", "test", "test") { Id = Guid.NewGuid() };
    private readonly Clock _time = new();
    private readonly RemoteServer _server = new()
    {
        Id = Guid.NewGuid().ToString("N"), FederationId = Guid.NewGuid().ToString("N"), Url = "https://friend.example",
        StreamingMode = StreamingMode.Proxy, ApiKey = FederationTokenAuth.GenerateToken(),
        IssuedApiKey = FederationTokenAuth.GenerateToken(), WanCapMode = WanCapMode.Off
    };
    private readonly FederationLibraryManager _manager;
    private readonly FederationStreamHandler _relay;
    private readonly FederationStreamHandler _uncachedRelay;
    private readonly PlaybackCache _cache;
    private readonly byte[] _content = RandomNumberGenerator.GetBytes(2 * PlaybackCacheProtocol.BlockSize);
    private string _revision = FederationTokenAuth.GenerateToken();
    private string _grant = "synthetic-grant";
    private int _fetches;
    private int _proofs;
    private int _requests;
    private int _offers;
    private bool _accessUnavailable;
    private bool _deleted;
    private bool _hidden;
    private int _lookups;
    private Action? _onMint;
    private Action<HttpResponseMessage>? _onAnswer;
    private readonly List<string> _challenges = new();

    private sealed class Clock : TimeProvider
    {
        public long Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now;
    }

    public PlaybackCacheRelayTests()
    {
        _plugin.Configuration.RemoteServers.Add(_server);
        _plugin.Configuration.PlaybackCacheMiB = 4;
        var catalog = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var entry = catalog.UpsertRaw("Movies", _server.Id, _item, new BaseItemDto { Name = "Synthetic", Container = "mkv" }, 0, "Movie");
        var local = new Movie { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string> { ["FederationKey"] = entry.Key } };
        _other.AddDefaultPermissions();
        _other.SetPermission(PermissionKind.EnableMediaPlayback, true);
        _user.AddDefaultPermissions();
        _user.SetPermission(PermissionKind.EnableMediaPlayback, true);
        var users = new Mock<IUserManager>();
        users.Setup(u => u.GetUserById(_user.Id)).Returns(() =>
        {
            _lookups++;
            if (_accessUnavailable) throw new InvalidOperationException("synthetic");
            return _deleted ? null : _user;
        });
        users.Setup(u => u.GetUserById(_other.Id)).Returns(_other);
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetNewItemId(It.IsAny<string>(), It.IsAny<Type>())).Returns(local.Id);
        library.Setup(l => l.GetItemById<BaseItem>(local.Id, It.IsAny<User>())).Returns(() => _hidden ? null : local);
        var factory = new Mock<IRemoteServerClientFactory>();
        var issuer = new HttpClient(new Peer(_ =>
        {
            _onMint?.Invoke();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { token = _grant, remoteTranscode = true }))
            };
        })) { BaseAddress = new Uri(_server.Url) };
        // The production factory shares the transport, not the client bound to
        // the pairing that existed when the stream was opened.
        factory.Setup(f => f.GetClient(_server)).Returns(() => new RemoteServerClient(_server, NullLogger.Instance, issuer));
        var monitor = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, factory.Object);
        _manager = new FederationLibraryManager(library.Object, NullLogger<FederationLibraryManager>.Instance,
            factory.Object, catalog, monitor, Mock.Of<IMediaStreamRepository>());
        var access = new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance, catalog);
        _cache = new PlaybackCache(_manager, access, monitor, users.Object, library.Object, _time);
        _relay = new FederationStreamHandler(NullLogger<FederationStreamHandler>.Instance, _manager, access, factory.Object,
            new ExternalCatalogRegistry([]), monitor, playbackCache: _cache);
        _uncachedRelay = new FederationStreamHandler(NullLogger<FederationStreamHandler>.Instance, _manager, access, factory.Object,
            new ExternalCatalogRegistry([]), monitor, users: users.Object, library: library.Object, clock: _time);
        FederationStreamHandler.HttpClientOverride = new HttpClient(new Peer(Serve));
    }

    public void Dispose()
    {
        FederationStreamHandler.HttpClientOverride?.Dispose();
        FederationStreamHandler.HttpClientOverride = null;
        _cache.Dispose();
        _plugin.Dispose();
    }

    private sealed class Peer(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    private HttpResponseMessage Serve(HttpRequestMessage request)
    {
        _requests++;
        if (request.Headers.Range == null)
        {
            var whole = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_content) };
            _onAnswer?.Invoke(whole);
            return whole;
        }
        var range = request.Headers.Range.Ranges.Single();
        int start = (int)range.From!.Value, end = (int)(range.To ?? _content.Length - 1);
        if (start >= _content.Length) return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
        var count = end - start + 1;
        var offered = request.Headers.TryGetValues(PlaybackCacheProtocol.RequestHeader, out var values) ? values.Single() : null;
        if (offered != null) _offers++;
        if (offered?.Length > 1) _challenges.Add(offered);
        if (offered is { Length: 194 } && offered.Split('.')[1] == _revision
            && offered.Split('.')[2] == Convert.ToHexString(SHA256.HashData(_content.AsSpan(start, count))))
        {
            _proofs++;
            var hit = new HttpResponseMessage(HttpStatusCode.NoContent);
            hit.Headers.Add(PlaybackCacheProtocol.ProofHeader, PlaybackCacheProtocol.Proof(_server.ApiKey, offered, start, end, _content.Length));
            _onAnswer?.Invoke(hit);
            return hit;
        }
        _fetches++;
        var reply = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(_content, start, count) };
        reply.Content.Headers.ContentType = new MediaTypeHeaderValue("video/x-matroska");
        reply.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, _content.Length);
        if (offered != null) reply.Headers.Add(PlaybackCacheProtocol.RevisionHeader, _revision);
        _onAnswer?.Invoke(reply);
        return reply;
    }

    private async Task<DefaultHttpContext> Play(string range, CancellationToken token = default, User? actor = null, Action<DefaultHttpContext>? configure = null)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "GET";
        http.Request.Headers.Range = range;
        var viewer = (actor ?? _user).Id.ToString("N");
        var sig = _manager.CreateProxySignature(_server.Id, _item, false, viewer, DateTimeOffset.UtcNow);
        http.Request.QueryString = new QueryString("?sig=" + sig);
        http.Response.Body = new MemoryStream();
        configure?.Invoke(http);
        await _relay.HandleProxyAsync(_server.Id, _item.ToString("N"), http.Request, http.Response, token, requestingUserId: viewer);
        return http;
    }

    [Fact]
    public async Task RepeatedRangeAndSeekUseRealCacheWithoutSkippingOwner()
    {
        var first = await Play("bytes=333-400000");
        Assert.Equal(206, first.Response.StatusCode);
        var again = await Play("bytes=333-400000");
        Assert.Equal(_content[333..400001], ((MemoryStream)again.Response.Body).ToArray());
        var seek = await Play("bytes=1000-2020");
        Assert.Equal(_content[1000..2021], ((MemoryStream)seek.Response.Body).ToArray());
        Assert.Equal($"bytes 1000-2020/{_content.Length}", seek.Response.Headers.ContentRange.ToString());
        Assert.Equal(1021, seek.Response.ContentLength);
        Assert.Equal(3, _requests);
        Assert.Equal(2, _proofs);
        Assert.Equal(1, _fetches);
    }

    private const string Chunk = "bytes=100-2000";

    [Fact]
    public async Task ExplicitSourceWorksWithoutACacheServiceButStillRequiresAFreshViewer()
    {
        var viewer = _user.Id.ToString("N");
        var sig = _manager.CreateProxySignature(_server.Id, _item, false, viewer);
        async Task<HttpResponse> Get()
        {
            var context = new DefaultHttpContext();
            context.Request.Method = "GET";
            context.Request.Headers.Range = Chunk;
            context.Request.QueryString = new QueryString($"?sig={sig}&mediaSourceId={_item:N}");
            context.Response.Body = new MemoryStream();
            await _uncachedRelay.HandleProxyAsync(_server.Id, _item.ToString("N"), context.Request,
                context.Response, default, requestingUserId: viewer);
            return context.Response;
        }
        Assert.Equal(206, (await Get()).StatusCode);
        _deleted = true;
        var refusal = await Get();
        Assert.Equal(403, refusal.StatusCode);
        Assert.Equal(0, refusal.Body.Length);
        Assert.Equal(1, _requests);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(8, false)]
    [InlineData(8, true)]
    public async Task SameSignedProxyStopsAfterDisableRegardlessOfRangeOrBudget(int budget, bool ranged)
    {
        _plugin.Configuration.PlaybackCacheMiB = budget;
        var viewer = _user.Id.ToString("N");
        var sig = _manager.CreateProxySignature(_server.Id, _item, false, viewer);
        var query = new QueryString($"?serverId={_server.Id}&itemId={_item:N}&requestingUserId={viewer}&sig={sig}");
        Task<DefaultHttpContext> Fetch() => Play(Chunk, configure: ctx =>
        {
            ctx.Request.QueryString = query;
            if (!ranged) ctx.Request.Headers.Remove("Range");
        });
        var ok = await Fetch();
        Assert.Equal(ranged ? 206 : 200, ok.Response.StatusCode);
        Assert.Equal(ranged ? _content[100..2001] : _content, ((MemoryStream)ok.Response.Body).ToArray());
        _user.SetPermission(PermissionKind.IsDisabled, true);
        var denied = await Fetch();
        Assert.Equal(403, denied.Response.StatusCode);
        Assert.Equal(0, denied.Response.Body.Length);
        Assert.Equal(1, _requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitFriendVersionRequiresItsVisibleLocalTitle(bool owned)
    {
        _plugin.Configuration.EnableDedup = true;
        _plugin.Configuration.LibraryMappings.Add(new LibraryMapping { Enabled = true, LocalLibraryName = "Movies" });
        var catalog = _manager.Cache;
        var raw = catalog.GetEntryByKey(catalog.TryGetLocalKeyForRemoteItem(_server.Id, _item)!)!;
        raw.Metadata.RunTimeTicks = TimeSpan.FromMinutes(90).Ticks;
        raw.Metadata.ProductionYear = 1998;
        var tagged = catalog.UpsertByProviderId("Movies", "imdb", "tt22", new BaseItemDto
        {
            Name = raw.Metadata.Name, RunTimeTicks = raw.Metadata.RunTimeTicks, ProductionYear = raw.Metadata.ProductionYear
        }, "other", Guid.NewGuid(), 0, "Movie");
        var title = new Movie { Id = Guid.NewGuid(), Name = raw.Metadata.Name, ProductionYear = raw.Metadata.ProductionYear,
            RunTimeTicks = raw.Metadata.RunTimeTicks, ProviderIds = new() { ["Imdb"] = "tt22" } };
        if (owned) catalog.LocalMovies.Add(title);
        else title.ProviderIds["FederationKey"] = tagged.Key;
        catalog.GroupMovieCopies("Movies", [tagged, raw], new(), true);
        _hidden = true; // No standalone item for this raw version.
        var library = Mock.Get(_cache.Library);
        library.Setup(l => l.GetNewItemId(tagged.FederationPath, It.IsAny<Type>())).Returns(title.Id);
        library.Setup(l => l.GetItemById<BaseItem>(title.Id, _user)).Returns(title);
        var allowed = await Play(Chunk);
        Assert.Equal(206, allowed.Response.StatusCode);
        Assert.Equal(_content[100..2001], ((MemoryStream)allowed.Response.Body).ToArray());
        Assert.Equal(0, _offers);
        library.Setup(l => l.GetItemById<BaseItem>(title.Id, _user)).Returns((BaseItem?)null);
        Assert.Equal(403, (await Play(Chunk)).Response.StatusCode);
        Assert.Equal(1, _requests);
    }

    [Theory]
    [InlineData("mint", 403)]
    [InlineData("headers", 403)]
    [InlineData("reissue", 403)]
    [InlineData("read", 503)]
    public async Task UncachedRevocationDuringUpstreamWaitCannotYieldBytesOrRetry(string stage, int status)
    {
        _plugin.Configuration.PlaybackCacheMiB = 0;
        var mints = 0;
        _onMint = () =>
        {
            mints++;
            if (stage == "mint") _user.SetPermission(PermissionKind.IsDisabled, true);
        };
        _onAnswer = reply =>
        {
            if (stage == "headers") _hidden = true;
            if (stage == "reissue")
            {
                _deleted = true;
                reply.StatusCode = HttpStatusCode.Unauthorized;
            }
            if (stage == "read") reply.Content = new StreamContent(new DelayedBody(_content, () =>
            {
                _time.Now += TimeSpan.FromSeconds(6).Ticks;
                _accessUnavailable = true;
            }));
        };
        var result = await Play(Chunk, configure: ctx => ctx.Request.Headers.Remove("Range"));
        Assert.Equal(status, result.Response.StatusCode);
        Assert.Equal(0, result.Response.Body.Length);
        Assert.Equal(stage == "mint" ? 0 : 1, _requests);
        Assert.Equal(1, mints);
    }

    [Theory]
    [InlineData(0, "before")]
    [InlineData(0, "headers")]
    [InlineData(0, "read")]
    [InlineData(4, "read")]
    public async Task ShortReadCannotContinueAfterViewerRevocation(int budget, string stage)
    {
        _plugin.Configuration.PlaybackCacheMiB = budget;
        var reads = 0;
        _onAnswer = reply =>
        {
            if (_requests == 1)
            {
                reply.Content = new StreamContent(new DelayedBody(_content[100..200], () =>
                {
                    if (++reads == 2 && stage == "before") _deleted = true;
                }));
                reply.Content.Headers.ContentLength = 1901;
                reply.Content.Headers.ContentRange = new ContentRangeHeaderValue(100, 2000, _content.Length);
            }
            else if (stage == "headers") _user.SetPermission(PermissionKind.IsDisabled, true);
            else if (stage == "read")
            {
                reply.Content = new StreamContent(new DelayedBody(_content[200..2001], () =>
                {
                    _time.Now += TimeSpan.FromSeconds(6).Ticks;
                    _user.SetPermission(PermissionKind.EnableMediaPlayback, false);
                }));
                reply.Content.Headers.ContentRange = new ContentRangeHeaderValue(200, 2000, _content.Length);
            }
            reply.Content.Headers.ContentType = new MediaTypeHeaderValue("video/x-matroska");
        };
        var result = await Play(Chunk);
        Assert.Equal(stage == "before" ? 1 : 2, _requests);
        Assert.Equal(_content[100..200], ((MemoryStream)result.Response.Body).ToArray());
    }

    [Fact]
    public async Task SlowUncachedStreamStopsBeforeWritingMoreWithoutPerPacketLookups()
    {
        _plugin.Configuration.PlaybackCacheMiB = 0;
        var reads = 0;
        _onAnswer = reply =>
        {
            var range = reply.Content.Headers.ContentRange;
            reply.Content = new StreamContent(new DelayedBody(_content[100..2001], () =>
            {
                if (++reads == 51)
                {
                    _time.Now += TimeSpan.FromSeconds(6).Ticks;
                    _server.FriendUserAccessRules.Add(new RemoteUserAccessRule
                        { RemoteUserId = _user.Id.ToString("N"), Mode = RemoteUserAccessMode.Blocked });
                }
            }, 10));
            reply.Content.Headers.ContentRange = range;
        };
        var result = await Play(Chunk);
        Assert.Equal(_content[100..600], ((MemoryStream)result.Response.Body).ToArray());
        Assert.Equal(1, _requests);
        Assert.InRange(_lookups, 1, 6);
    }

    [Theory]
    [InlineData("disabled", 4, false, 403)]
    [InlineData("deleted", 0, true, 403)]
    [InlineData("playback", 0, false, 403)]
    [InlineData("hidden", 0, true, 403)]
    [InlineData("error", 4, false, 503)]
    public async Task SignedViewerIsCheckedBeforeAnyMintEvenWithoutCaching(string reason, int budget, bool range, int status)
    {
        _plugin.Configuration.PlaybackCacheMiB = budget;
        switch (reason)
        {
            case "disabled": _user.SetPermission(PermissionKind.IsDisabled, true); break;
            case "deleted": _deleted = true; break;
            case "playback": _user.SetPermission(PermissionKind.EnableMediaPlayback, false); break;
            case "hidden": _hidden = true; break;
            case "error": _accessUnavailable = true; break;
        }
        var mints = 0;
        _onMint = () => mints++;
        var result = await Play(Chunk, configure: ctx => { if (!range) ctx.Request.Headers.Remove("Range"); });
        Assert.Equal(status, result.Response.StatusCode);
        Assert.Equal(0, result.Response.Body.Length);
        Assert.Equal(0, mints);
        Assert.Equal(0, _requests);
    }

    [Fact]
    public async Task SignedDownloadUsesDownloadPermissionRatherThanPlaybackPermission()
    {
        _user.SetPermission(PermissionKind.EnableMediaPlayback, false);
        _user.SetPermission(PermissionKind.EnableContentDownloading, true);
        var sig = _manager.CreateProxySignature(_server.Id, _item, false, _user.Id.ToString("N"), download: true);
        Task<DefaultHttpContext> Download() => Play(Chunk, configure: ctx =>
            ctx.Request.QueryString = new QueryString("?download=true&sig=" + sig));
        Assert.Equal(206, (await Download()).Response.StatusCode);
        _user.SetPermission(PermissionKind.EnableContentDownloading, false);
        Assert.Equal(403, (await Download()).Response.StatusCode);
        Assert.Equal(1, _requests);
        Assert.Equal(0, _offers);
    }

    [Fact]
    public async Task FriendExpiryWhileAwaitingTheOwnerInvalidatesAlreadyCachedBytes()
    {
        await Play(Chunk);
        _onAnswer = _ => _server.Privacy.ExpiresUtc = DateTime.UtcNow.AddSeconds(-1);
        var denied = await Play(Chunk);
        Assert.Equal(403, denied.Response.StatusCode);
        Assert.Equal(0, denied.Response.Body.Length);
        Assert.Equal(403, (await Play(Chunk)).Response.StatusCode);
        Assert.Equal(2, _requests);
    }

    [Fact]
    public async Task DisabledViewerCannotFallBackToTheSameSignedUrl()
    {
        await Play(Chunk);
        _user.SetPermission(PermissionKind.IsDisabled, true);
        var answer = await Play(Chunk);
        Assert.Equal(403, answer.Response.StatusCode);
        Assert.Equal(0, answer.Response.Body.Length);
        Assert.Equal(1, _requests);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(503)]
    public async Task RefusalOrOwnerFailureNeverUsesACachedGrant(int status)
    {
        await Play(Chunk);
        _onAnswer = resp => resp.StatusCode = (HttpStatusCode)status;
        var denied = await Play(Chunk);
        Assert.Equal(status, denied.Response.StatusCode);
        Assert.Equal(0, denied.Response.Body.Length);
        Assert.Single(_challenges);
    }

    [Fact]
    public async Task RevokedWhileWaitingForOwnerDropsTheHit()
    {
        await Play(Chunk);
        _onAnswer = _ => _server.FriendUserAccessRules.Add(new RemoteUserAccessRule
            { RemoteUserId = _user.Id.ToString("N"), Mode = RemoteUserAccessMode.Blocked });
        var denied = await Play(Chunk);
        Assert.Equal(403, denied.Response.StatusCode);
        Assert.Equal(0, denied.Response.Body.Length);
        Assert.Equal(1, _proofs);
        Assert.Equal(403, (await Play(Chunk)).Response.StatusCode);
        Assert.Equal(2, _requests);
    }

    [Fact]
    public async Task StaleReceiptIsNotAuthorizationForASecondRequest()
    {
        await Play(Chunk);
        await Play(Chunk);
        var replay = PlaybackCacheProtocol.Proof(_server.ApiKey, _challenges.Single(), 100, 2000, _content.Length);
        _onAnswer = resp =>
        {
            resp.Headers.Remove(PlaybackCacheProtocol.ProofHeader);
            resp.Headers.Add(PlaybackCacheProtocol.ProofHeader, replay);
        };
        var denied = await Play(Chunk);
        Assert.Equal(503, denied.Response.StatusCode);
        Assert.Equal(0, denied.Response.Body.Length);
        Assert.NotEqual(_challenges[0], _challenges[1]);
    }

    [Fact]
    public async Task SeparateViewerCredentialAndRevisionNeverShareBytes()
    {
        await Play(Chunk);
        await Play(Chunk, actor: _other);
        Assert.Equal(2, _offers);
        Assert.Empty(_challenges);
        _server.ApiKey = FederationTokenAuth.GenerateToken();
        Assert.Equal(206, (await Play(Chunk)).Response.StatusCode);
        _server.IssuedApiKey = FederationTokenAuth.GenerateToken();
        Assert.Equal(206, (await Play(Chunk)).Response.StatusCode);
        Assert.Empty(_challenges);
        _revision = FederationTokenAuth.GenerateToken();
        _content[120] ^= 255;
        var fresh = await Play(Chunk);
        Assert.Single(_challenges);
        Assert.Equal(_content[100..2001], ((MemoryStream)fresh.Response.Body).ToArray());
        Assert.Equal(5, _fetches);
    }

    [Fact]
    public async Task LruBudgetAndAbsoluteExpiryApplyEvenAfterAHit()
    {
        for (var i = 0; i < 4; i++) await Play($"bytes={i * 5000}-{i * 5000 + 4095}");
        await Play("bytes=0-4095");
        await Play("bytes=20000-24095");
        await Play("bytes=5000-9095");
        Assert.Equal(6, _fetches);
        _time.Now += PlaybackCache.Lifetime.Ticks - 1;
        await Play("bytes=0-4095");
        Assert.Equal(2, _proofs);
        _time.Now++;
        await Play("bytes=0-4095");
        Assert.Equal(7, _fetches);
    }

    [Fact]
    public async Task DisabledCappedUnsupportedAndUnsignedRequestsSendNoOffer()
    {
        _plugin.Configuration.PlaybackCacheMiB = 0;
        await Play(Chunk);
        _plugin.Configuration.PlaybackCacheMiB = 999;
        await Play(Chunk);
        _plugin.Configuration.PlaybackCacheMiB = 4;
        _server.WanCapMode = WanCapMode.Manual;
        _server.WanMaxBitrateMbps = 4;
        await Play(Chunk);
        _server.WanCapMode = WanCapMode.Off;
        _server.Linked = true;
        await Play(Chunk);
        _server.Linked = false;
        await Play(Chunk, configure: context => context.Request.QueryString = default);
        await Play(Chunk, configure: context => context.Request.QueryString += new QueryString("?mediaSourceId=other"));
        await Play(Chunk, configure: context => context.Request.Headers.IfRange = "different");
        Assert.Equal(7, _requests);
        Assert.Equal(0, _offers);
    }

    // The upstream returns short network reads; stop the first downstream write
    // and prove the receiver really advances beyond the relay's single read.
    private sealed class ShortReads(byte[] content, int stallAfter) : MemoryStream(content, writable: false)
    {
        internal TaskCompletionSource Stalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position >= stallAfter)
            {
                Stalled.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, cancellationToken); }
                finally { Cancelled.TrySetResult(); }
            }
            return await base.ReadAsync(buffer[..Math.Min(buffer.Length, 4096)], cancellationToken);
        }
    }

    private sealed class BlockedClient : MemoryStream
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    [Fact]
    public async Task BackgroundReadOverlapsPlaybackAndDisconnectDrainsPendingWork()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var upstream = new ShortReads(_content, 128 * 1024);
        var downstream = new BlockedClient();
        _onAnswer = reply =>
        {
            reply.Content = new StreamContent(upstream);
            reply.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
            reply.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, _content.Length - 1, _content.Length);
        };
        var play = Play("bytes=0-", stop.Token, configure: c => c.Response.Body = downstream);
        try
        {
            await downstream.Started.Task.WaitAsync(TimeSpan.FromSeconds(1));
            await upstream.Stalled.Task.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(128 * 1024, upstream.Position);
            Assert.Equal(1, _requests);
        }
        finally
        {
            stop.Cancel();
            await play.WaitAsync(TimeSpan.FromSeconds(1));
        }
        Assert.True(upstream.Cancelled.Task.IsCompleted);
        _onAnswer = null;
        await Play(Chunk);
        Assert.Empty(_challenges);
    }

    [Fact]
    public async Task TwoActiveReadersNeverQueueOrReserveForAThirdAndReleaseAfterDisconnect()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var first = new BlockedClient();
        var second = new BlockedClient();
        var a = Play("bytes=0-", stop.Token, configure: c => c.Response.Body = first);
        await first.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var b = Play("bytes=10000-", stop.Token, configure: c => c.Response.Body = second);
        try
        {
            await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var fresh = await Play(Chunk).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(206, fresh.Response.StatusCode);
            Assert.Equal(2, _offers);
            Assert.Equal(3, _requests);
        }
        finally
        {
            stop.Cancel();
            await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(2));
        }
        await Play(Chunk);
        Assert.Equal(3, _offers);
    }

    [Fact]
    public async Task DisablingPurgesReadyBytesAndInvalidatesCheckedOutBytes()
    {
        await Play(Chunk);
        await Play("bytes=5000-6000");
        _onAnswer = _ =>
        {
            _plugin.Configuration.PlaybackCacheMiB = 0;
            _relay.RefreshPlaybackCache();
            _plugin.Configuration.PlaybackCacheMiB = 4;
        };
        var result = await Play(Chunk);
        Assert.Equal(503, result.Response.StatusCode);
        Assert.Equal(0, result.Response.Body.Length);
        _onAnswer = null;
        await Play(Chunk);
        await Play("bytes=5000-6000");
        Assert.Single(_challenges);
    }

    [Fact]
    public async Task UnknownOwnerAndWrongRangesCannotSeedEntries()
    {
        _onAnswer = reply => reply.Headers.Remove(PlaybackCacheProtocol.RevisionHeader);
        await Play(Chunk);
        _onAnswer = reply => reply.Content.Headers.ContentRange = new ContentRangeHeaderValue(101, 2001, _content.Length);
        var shifted = await Play(Chunk);
        Assert.Equal(0, shifted.Response.Body.Length);
        Assert.Equal(503, shifted.Response.StatusCode);
        _onAnswer = reply => reply.Content.Headers.ContentEncoding.Add("gzip");
        var encoded = await Play(Chunk);
        Assert.Equal(0, encoded.Response.Body.Length);
        Assert.Equal(503, encoded.Response.StatusCode);
        _onAnswer = null;
        await Play(Chunk);
        Assert.Equal(4, _fetches);
        Assert.Empty(_challenges);
    }

    [Fact]
    public async Task OpenEndedRangePrefetchNeverSplicesBlocks()
    {
        await Play("bytes=0-");
        var part = await Play("bytes=1500000-1500009");
        Assert.Equal(_content[1500000..1500010], ((MemoryStream)part.Response.Body).ToArray());
        var split = await Play("bytes=1048570-1048580");
        Assert.Equal(_content[1048570..1048581], ((MemoryStream)split.Response.Body).ToArray());
        Assert.Equal(1, _proofs);
        Assert.Equal(2, _fetches);
    }

    [Fact]
    public async Task ShutdownCancelsThePendingBackgroundReadEvenBeforeClientDisconnects()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var upstream = new ShortReads(_content, 65536);
        var client = new BlockedClient();
        _onAnswer = reply =>
        {
            reply.Content = new StreamContent(upstream);
            reply.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
            reply.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, _content.Length - 1, _content.Length);
        };
        var play = Play("bytes=0-", stop.Token, configure: c => c.Response.Body = client);
        try
        {
            await client.Started.Task.WaitAsync(TimeSpan.FromSeconds(1));
            await upstream.Stalled.Task.WaitAsync(TimeSpan.FromSeconds(1));
            _cache.Dispose();
            await upstream.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            stop.Cancel();
            await play.WaitAsync(TimeSpan.FromSeconds(1));
        }
    }
    private sealed class Loopback(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> dispatch) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => dispatch(request, token);
    }

    [Fact]
    public async Task TwoRelaySmoke_RealOwnerRechecksEachHitMetersAndEnforcesLimits()
    {
        // Two controller sides, with only the HTTP transport, native original and
        // Jellyfin stores replaced. No file accesses, installed servers or sockets.
        using var grants = new FederationPlaybackTokenService(null);
        using var sessions = new FederationUserSessionTokenService();
        using var limits = new FriendDataLimits(null, () => null);
        var peer = new RemoteServer { Id = "receiver", FederationId = Guid.NewGuid().ToString("N"),
            ApiKey = _server.IssuedApiKey, IssuedApiKey = _server.ApiKey, ShareAllLibraries = true, MaxConcurrentStreams = 1 };
        _plugin.Configuration.RemoteServers.Add(peer);
        _plugin.Configuration.InternalServerUrl = "http://127.0.0.1:8096";
        _grant = grants.Issue(_item.ToString("N"), peer.FederationId, FederationTokenPurpose.Playback, _user.Id.ToString("N"));
        var item = new Movie { Id = _item, Path = "/synthetic/test.mkv" };
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(_item)).Returns(item);
        var auth = new Mock<IAuthenticationManager>();
        auth.Setup(a => a.GetApiKeys()).ReturnsAsync(new[] { new AuthenticationInfo
            { AppName = FederationFriendService.InternalRelayKeyName, AccessToken = "synthetic" } });
        var friends = new FederationFriendService(NullLogger<FederationFriendService>.Instance, auth.Object, null!, _manager, null!, null!);
        var peerStatus = new List<int>();
        var nativeRequests = 0;
        async Task<HttpResponseMessage> Route(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.IsLoopback)
            {
                nativeRequests++;
                Assert.Equal($"/Videos/{_item:N}/stream?Static=true", request.RequestUri.PathAndQuery);
                Assert.False(request.Headers.Contains(FederationTokenAuth.Header));
                var original = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(_content, 100, 1901) };
                original.Content.Headers.ContentType = new MediaTypeHeaderValue("video/x-matroska");
                original.Content.Headers.ContentRange = new ContentRangeHeaderValue(100, 2000, _content.Length);
                return original;
            }
            Assert.Equal($"/Plugins/Federation/DirectStream/{_item:N}", request.RequestUri.AbsolutePath);
            var controller = (FederationController)RuntimeHelpers.GetUninitializedObject(typeof(FederationController));
            controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
            void Set(string name, object value) => typeof(FederationController).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(controller, value);
            Set("_friends", friends);
            Set("_libraryManager", library.Object);
            Set("_peerAccess", new FederationPeerAccessService(library.Object));
            Set("_limits", limits);
            Set("_playbackTokens", grants);
            Set("_userSessionTokens", sessions);
            Set("_federationManager", _manager);
            Set("_streamHandler", _relay);
            Set("_logger", NullLogger<FederationController>.Instance);
            controller.Request.Method = "GET";
            foreach (var field in request.Headers) controller.Request.Headers[field.Key] = field.Value.ToArray();
            using var body = new MemoryStream();
            controller.Response.Body = body;
            var result = await controller.DirectStream(_item.ToString("N"), PeerPlaybackGrants.TokenFromDirectPath(request.RequestUri.AbsoluteUri)!, ct);
            var status = (result as StatusCodeResult)?.StatusCode ?? controller.Response.StatusCode;
            peerStatus.Add(status);
            var message = new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent(body.ToArray()) };
            foreach (var field in controller.Response.Headers)
                if (!message.Headers.TryAddWithoutValidation(field.Key, field.Value.ToString()))
                    message.Content.Headers.TryAddWithoutValidation(field.Key, field.Value.ToString());
            return message;
        }

        FederationFriendService.ResetRelayKeyCheckForTests();
        FederationStreamHandler.HttpClientOverride!.Dispose();
        FederationStreamHandler.HttpClientOverride = new HttpClient(new Loopback(Route));
        try
        {
            Assert.Equal(206, (await Play(Chunk)).Response.StatusCode);
            var hit = await Play(Chunk);
            Assert.Equal(_content[100..2001], ((MemoryStream)hit.Response.Body).ToArray());
            Assert.Equal(new[] { 206, 204 }, peerStatus);
            Assert.Equal(1901, limits.UsedThisMonth(peer.FederationId));
            Assert.False(hit.Response.Headers.ContainsKey(PlaybackCacheProtocol.ProofHeader));
            Assert.False(hit.Response.Headers.ContainsKey(PlaybackCacheProtocol.RevisionHeader));
            Assert.Equal(2, nativeRequests);
            _content[1400] ^= 255;
            var fresh = await Play(Chunk);
            Assert.Equal(_content[100..2001], ((MemoryStream)fresh.Response.Body).ToArray());
            Assert.Equal(206, peerStatus.Last());
            limits.ForgetStream(peer.FederationId, $"d:{_item:N}:{_user.Id:N}");
            using (var other = limits.TryOpenStream(peer.FederationId, "other-stream", 1))
            {
                Assert.NotNull(other);
                Assert.Equal(429, (await Play(Chunk)).Response.StatusCode);
            }
            limits.ForgetStream(peer.FederationId, "other-stream");
            peer.MonthlyDataCapGb = 1;
            limits.Reserve(peer.FederationId, FriendDataLimits.BytesPerGb, FriendDataLimits.BytesPerGb);
            Assert.Equal(429, (await Play(Chunk)).Response.StatusCode);
            peer.MonthlyDataCapGb = 0;
            Assert.Equal(206, (await Play(Chunk)).Response.StatusCode);
            peer.ExcludedItemIds.Add(_item.ToString("N"));
            var denied = await Play(Chunk);
            Assert.Equal(403, denied.Response.StatusCode);
            Assert.Equal(0, denied.Response.Body.Length);
            Assert.Equal(4, nativeRequests);

            // Rotating the reciprocal secret also retires the viewer/item grant.
            // The owner must reject it, not fall through to a session or the cache.
            peer.ExcludedItemIds.Clear();
            await Play(Chunk);
            peer.IssuedApiKey = FederationTokenAuth.GenerateToken();
            var unpaired = await Play(Chunk);
            Assert.Equal(403, unpaired.Response.StatusCode);
            Assert.Equal(0, unpaired.Response.Body.Length);
            Assert.Equal(5, nativeRequests);
        }
        finally { FederationFriendService.ResetRelayKeyCheckForTests(); }
    }

    [Fact]
    public async Task PairingChangeDuringGrantRejectionCannotRetryUsingTheOldSignature()
    {
        await Play(Chunk);
        _onAnswer = response =>
        {
            _onAnswer = null;
            _server.ApiKey = FederationTokenAuth.GenerateToken();
            response.StatusCode = HttpStatusCode.Unauthorized;
        };
        var answer = await Play(Chunk);
        Assert.Equal(0, answer.Response.Body.Length);
        Assert.True(answer.Response.StatusCode is 401 or 403);
        Assert.Equal(2, _requests);
    }

    [Fact]
    public async Task AnOpenSeekBeyondACachedTailStillReachesTheOwnerFor416()
    {
        await Play("bytes=0-");
        var invalid = await Play($"bytes={_content.Length + 7}-");
        Assert.Equal(416, invalid.Response.StatusCode);
        Assert.Equal(0, invalid.Response.Body.Length);
        Assert.Equal(2, _requests);
    }

    [Fact]
    public async Task AccessChangeDuringSlowBodyDoesNotPublishOrServeTheBlock()
    {
        _onAnswer = reply =>
        {
            reply.Content = new StreamContent(new DelayedBody(_content[100..2001], () =>
            {
                _user.SetPermission(PermissionKind.EnableMediaPlayback, false);
                _time.Now += TimeSpan.FromSeconds(10).Ticks;
            }));
            reply.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
            reply.Content.Headers.ContentRange = new ContentRangeHeaderValue(100, 2000, _content.Length);
        };
        var denied = await Play(Chunk);
        Assert.Equal(403, denied.Response.StatusCode);
        Assert.Equal(0, denied.Response.Body.Length);
        Assert.Equal(1, _requests);
        _onAnswer = null;
        _user.SetPermission(PermissionKind.EnableMediaPlayback, true);
        await Play(Chunk);
        Assert.Empty(_challenges);
    }

    private sealed class DelayedBody(byte[] bytes, Action delay, int size = int.MaxValue) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            delay();
            return base.ReadAsync(buffer[..Math.Min(size, buffer.Length)], cancellationToken);
        }
    }

    [Fact]
    public async Task FailedAccessCheckAfterSlowReadDoesNotResumeWithoutAuthorization()
    {
        _onAnswer = reply =>
        {
            _onAnswer = null;
            reply.Content = new StreamContent(new DelayedBody(_content[100..2001], () =>
            {
                _accessUnavailable = true;
                _time.Now += TimeSpan.FromSeconds(10).Ticks;
            }));
            reply.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
            reply.Content.Headers.ContentRange = new ContentRangeHeaderValue(100, 2000, _content.Length);
        };
        var denied = await Play(Chunk);
        Assert.Equal(0, denied.Response.Body.Length);
        Assert.Equal(1, _requests);
        Assert.True(denied.Response.StatusCode is 403 or 503);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShortPrefetchResumesAtWrittenByteOnlyForTheSameRevision(bool replace)
    {
        _onAnswer = reply =>
        {
            _onAnswer = null;
            reply.Content = new ByteArrayContent(_content, 100, 100);
            reply.Content.Headers.ContentType = new MediaTypeHeaderValue("video/x-matroska");
            reply.Content.Headers.ContentLength = 1901;
            reply.Content.Headers.ContentRange = new ContentRangeHeaderValue(100, 2000, _content.Length);
            if (replace) _revision = FederationTokenAuth.GenerateToken();
        };
        var result = await Play(Chunk);
        Assert.Equal(replace ? _content[100..200] : _content[100..2001], ((MemoryStream)result.Response.Body).ToArray());
        Assert.Equal(2, _requests);
        Assert.Equal(2, _offers);
        await Play(Chunk);
        Assert.Empty(_challenges);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PairingPinnedBeforeMintAndThroughoutGrantReissue(bool retry)
    {
        if (retry)
        {
            await Play(Chunk);
            _onAnswer = answer =>
            {
                _onAnswer = null;
                answer.StatusCode = HttpStatusCode.Unauthorized;
            };
        }
        _onMint = () => _server.IssuedApiKey = FederationTokenAuth.GenerateToken();
        var denied = await Play(Chunk);
        Assert.Equal(0, denied.Response.Body.Length);
        Assert.Equal(403, denied.Response.StatusCode);
        Assert.Equal(retry ? 2 : 0, _requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutdownOrDisconnectCancelsHeldHitWithoutWaitingForDownstream(bool shutdown)
    {
        await Play(Chunk);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var disconnected = new CancellationTokenSource();
        var downstream = new BlockedClient();
        var pending = Play(Chunk, stop.Token, configure: http =>
        {
            http.RequestAborted = disconnected.Token;
            http.Response.Body = downstream;
        });
        try
        {
            await downstream.Started.Task.WaitAsync(TimeSpan.FromSeconds(1));
            if (shutdown) _cache.Dispose();
            else disconnected.Cancel();
            await pending.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(1, _proofs);
            Assert.Equal(2, _requests);
        }
        finally
        {
            stop.Cancel();
            await pending;
        }
    }

    [Fact]
    public async Task NeverReadsPastTheLastNegotiatedByte()
    {
        using var oversized = new MemoryStream(_content[100..2501]);
        _onAnswer = reply =>
        {
            reply.Content = new StreamContent(oversized);
            reply.Content.Headers.ContentLength = 1901;
            reply.Content.Headers.ContentRange = new ContentRangeHeaderValue(100, 2000, _content.Length);
            reply.Content.Headers.ContentType = new MediaTypeHeaderValue("video/x-matroska");
        };
        var result = await Play(Chunk);
        Assert.Equal(_content[100..2001], ((MemoryStream)result.Response.Body).ToArray());
        Assert.Equal(1, _requests);
    }
}
