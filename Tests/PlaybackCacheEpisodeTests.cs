using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Api;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class PlaybackCacheEpisodeTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly Mock<ILibraryManager> _library = new();
    private readonly Guid _series = Guid.NewGuid(), _season = Guid.NewGuid();
    private readonly Guid _viewer = Guid.NewGuid();
    private readonly List<Episode> _episodes = new();
    private readonly FederationPlaybackTokenService _tokens = new(null);
    private readonly FriendDataLimits _limits = new(null, () => null);
    private readonly RemoteServer _peer = new()
    {
        Id = Guid.NewGuid().ToString("N"), FederationId = Guid.NewGuid().ToString("N"),
        ApiKey = FederationTokenAuth.GenerateToken(), IssuedApiKey = FederationTokenAuth.GenerateToken(), ShareAllLibraries = true
    };
    private readonly string _grant;
    private Episode EpisodeAt(int index) => new()
    {
        Id = Guid.NewGuid(), SeriesId = _series, SeasonId = _season, ParentId = _season,
        ParentIndexNumber = 1, IndexNumber = index, Path = $"/synthetic/{index}.mkv", RunTimeTicks = TimeSpan.FromMinutes(22).Ticks
    };

    public PlaybackCacheEpisodeTests()
    {
        _plugin.Configuration.RemoteServers.Add(_peer);
        _plugin.Configuration.PlaybackCacheMiB = 4;
        _episodes.AddRange([EpisodeAt(2), EpisodeAt(3)]);
        _grant = _tokens.Issue(_episodes[0].Id.ToString("N"), _peer.FederationId, FederationTokenPurpose.Playback, _viewer.ToString("N"));
        _library.Setup(l => l.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => _episodes.SingleOrDefault(e => e.Id == id));
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) =>
            _episodes.Where(e => e.IndexNumber == query.IndexNumber).Cast<BaseItem>().ToArray());
    }

    public void Dispose()
    {
        _tokens.Dispose();
        _limits.Dispose();
        _plugin.Dispose();
    }

    [Theory]
    [InlineData("otherSeries")]
    [InlineData("otherSeason")]
    [InlineData("multi")]
    [InlineData("duplicateNow")]
    [InlineData("duplicateNext")]
    [InlineData("special")]
    [InlineData("gap")]
    public void ExactNextEpisodeOrNothing(string condition)
    {
        Episode? Resolve() => PlaybackCacheEpisodes.Next(_library.Object, _episodes[0]);
        Assert.Same(_episodes[1], Resolve());
        switch (condition)
        {
            case "otherSeries": _episodes[1].SeriesId = Guid.NewGuid(); break;
            case "otherSeason": _episodes[1].SeasonId = Guid.NewGuid(); break;
            case "multi": _episodes[0].IndexNumberEnd = 3; break;
            case "duplicateNow": _episodes.Add(EpisodeAt(2)); break;
            case "duplicateNext": _episodes.Add(EpisodeAt(3)); break;
            case "special": _episodes[0].ParentIndexNumber = 0; break;
            case "gap": _episodes[1].IndexNumber = 4; break;
        }
        Assert.Null(Resolve());
    }

    private FederationController Controller(string method, string? grant = null)
    {
        var c = (FederationController)RuntimeHelpers.GetUninitializedObject(typeof(FederationController));
        c.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        void Set(string field, object value) => typeof(FederationController).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(c, value);
        Set("_playbackTokens", _tokens);
        Set("_limits", _limits);
        Set("_libraryManager", _library.Object);
        Set("_peerAccess", new FederationPeerAccessService(_library.Object));
        c.Request.Method = method;
        c.Request.Headers[FederationTokenAuth.Header] = _peer.IssuedApiKey;
        c.Request.Headers[RemoteServerClient.RemoteUserIdHeader] = _viewer.ToString("N");
        c.Request.Headers[PlaybackCacheProtocol.RequestHeader] = "1";
        c.Request.Headers.Range = "bytes=0-99";
        c.Request.Headers[PlaybackCacheEpisodes.CurrentHeader] = grant ?? _grant;
        return c;
    }

    private PlaybackCacheProtocol.Owner? _source;
    private async Task<PlaybackCacheNextRequest?> Offer(bool uploaded = true)
    {
        var c = Controller("GET");
        var current = _episodes[0];
        Assert.Null(c.CheckPlaybackCacheOwner(_peer, current.Id, _grant, _viewer.ToString("N"), out var owner));
        Assert.NotNull(owner);
        using var native = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(new byte[100]) };
        native.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 99, 200);
        native.Content.Headers.ContentType = new MediaTypeHeaderValue("video/x-matroska");
        Assert.False(await PlaybackCacheProtocol.ConfirmAsync(owner, c.Request, c.Response, native, default));
        if (!c.Response.Headers.TryGetValue(PlaybackCacheEpisodes.OfferHeader, out var consent)) return null;
        _source = owner;
        if (uploaded) owner.Uploaded();
        return new(current.Id, _episodes[1].Id, _series, _season, 1, 2, owner.Revision, consent.ToString(), FederationTokenAuth.GenerateToken());
    }

    [Fact]
    public async Task OwnerPreparesOnlyAnItemScopedGrantWithoutServingMediaOrAnnouncingAPlay()
    {
        using var active = _limits.TryOpenStream(_peer.FederationId, $"d:{_episodes[0].Id:N}:{_viewer:N}", 0);
        Assert.Null(await Offer());
        _plugin.Configuration.PlaybackCacheNextEpisode = true;
        var ask = await Offer();
        Assert.NotNull(ask);
        var c = Controller("POST");
        Assert.IsType<NoContentResult>(c.PreparePlaybackCacheNext(ask));
        var grant = c.Response.Headers[PlaybackCacheEpisodes.GrantHeader].ToString();
        var revision = c.Response.Headers[PlaybackCacheProtocol.RevisionHeader].ToString();
        Assert.True(_tokens.TryValidate(grant, ask.Next.ToString("N"), out var friend, out var purpose, out var viewer));
        Assert.Equal(_peer.FederationId, friend);
        Assert.Equal(_viewer.ToString("N"), viewer);
        Assert.Equal(FederationTokenPurpose.Playback, purpose);
        Assert.False(_tokens.TryValidate(grant, ask.Current.ToString("N"), out _));
        Assert.Equal(PlaybackCacheEpisodes.Receipt(_peer.IssuedApiKey, ask, _viewer, revision, grant),
            c.Response.Headers[PlaybackCacheProtocol.ProofHeader].ToString());
        Assert.Equal(0, _limits.UsedThisMonth(friend!));
        Assert.Equal(1, _limits.ActiveStreams(friend!));
        var use = Controller("GET");
        use.Request.Headers[PlaybackCacheEpisodes.UseHeader] = revision;
        Assert.Null(use.CheckPlaybackCacheOwner(_peer, ask.Next, grant, viewer, out var check));
        Assert.NotNull(check);
        Assert.Equal(revision, check.Revision);
        _plugin.Configuration.PlaybackCacheNextEpisode = false;
        Assert.False(check.Authorized());
        Assert.Equal(403, use.CheckPlaybackCacheOwner(_peer, ask.Next, grant, viewer, out _));
    }

    [Theory]
    [InlineData("optOut")]
    [InlineData("deniedNext")]
    [InlineData("deniedNow")]
    [InlineData("pair")]
    [InlineData("user")]
    [InlineData("stale")]
    [InlineData("consent")]
    [InlineData("series")]
    [InlineData("item")]
    [InlineData("duplicate")]
    [InlineData("cap")]
    [InlineData("streams")]
    [InlineData("linked")]
    [InlineData("downloaded")]
    [InlineData("cancel")]
    public async Task OwnerFailsClosedWithoutAnyPreparationReceipt(string change)
    {
        _plugin.Configuration.PlaybackCacheNextEpisode = true;
        using var active = _limits.TryOpenStream(_peer.FederationId, "active", 0);
        var ask = (await Offer())!;
        var c = Controller("POST");
        switch (change)
        {
            case "optOut": _plugin.Configuration.PlaybackCacheNextEpisode = false; break;
            case "deniedNext": _peer.ExcludedItemIds.Add(ask.Next.ToString("N")); break;
            case "deniedNow": _peer.ExcludedItemIds.Add(ask.Current.ToString("N")); break;
            case "pair": _peer.IssuedApiKey = FederationTokenAuth.GenerateToken(); break;
            case "user": c.Request.Headers[RemoteServerClient.RemoteUserIdHeader] = Guid.NewGuid().ToString("N"); break;
            case "stale": _episodes[0].Path = "/synthetic/changed.mkv"; break;
            case "consent": ask = ask with { Consent = FederationTokenAuth.GenerateToken() }; break;
            case "series": ask = ask with { Series = Guid.NewGuid() }; break;
            case "item": ask = ask with { Next = Guid.NewGuid() }; break;
            case "duplicate": _episodes.Add(EpisodeAt(3)); break;
            case "cap": _peer.MonthlyDataCapGb = 1; break;
            case "streams": _peer.MaxConcurrentStreams = 1; break;
            case "linked": _peer.Linked = true; break;
            case "downloaded": _episodes[1].ProviderIds["FederationKey"] = "other"; break;
            case "cancel": c.HttpContext.RequestAborted = new CancellationToken(true); break;
        }
        Assert.True(Assert.IsType<StatusCodeResult>(c.PreparePlaybackCacheNext(ask)).StatusCode is 400 or 403 or 429 or 503);
        Assert.False(c.Response.Headers.ContainsKey(PlaybackCacheEpisodes.GrantHeader));
        Assert.False(c.Response.Headers.ContainsKey(PlaybackCacheProtocol.ProofHeader));
    }

    [Fact]
    public async Task PreparedRevisionCannotFollowAnEpisodeReassignedToAnotherSeries()
    {
        _plugin.Configuration.PlaybackCacheNextEpisode = true;
        using var active = _limits.TryOpenStream(_peer.FederationId, "current", 0);
        var ask = (await Offer())!;
        var c = Controller("POST");
        Assert.IsType<NoContentResult>(c.PreparePlaybackCacheNext(ask));
        var grant = c.Response.Headers[PlaybackCacheEpisodes.GrantHeader].ToString();
        var use = Controller("GET");
        use.Request.Headers[PlaybackCacheEpisodes.UseHeader] = c.Response.Headers[PlaybackCacheProtocol.RevisionHeader];
        _episodes[1].SeriesId = Guid.NewGuid();
        Assert.Equal(403, use.CheckPlaybackCacheOwner(_peer, ask.Next, grant, _viewer.ToString("N"), out _));
    }

    [Fact]
    public async Task KnowingTheSharedSecretCannotInventConsentForAnUnrelatedActiveStream()
    {
        _plugin.Configuration.PlaybackCacheNextEpisode = true;
        using var unrelated = _limits.TryOpenStream(_peer.FederationId, "something-else", 0);
        var ask = (await Offer())!;
        var invented = PlaybackCacheProtocol.Proof(_peer.IssuedApiKey, "next-offer-v1:" + ask.Revision, 0, 0, 0);
        var c = Controller("POST");
        var rejected = Assert.IsType<StatusCodeResult>(c.PreparePlaybackCacheNext(ask with { Consent = invented }));
        Assert.True(rejected.StatusCode is 400 or 403);
        Assert.False(c.Response.Headers.ContainsKey(PlaybackCacheEpisodes.GrantHeader));
    }

    [Fact]
    public async Task MerelyGettingHeadersDoesNotQualifyEvenWithAnotherActiveStream()
    {
        _plugin.Configuration.PlaybackCacheNextEpisode = true;
        using var unrelated = _limits.TryOpenStream(_peer.FederationId, "unrelated", 0);
        var ask = (await Offer(uploaded: false))!;
        var c = Controller("POST");
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(c.PreparePlaybackCacheNext(ask)).StatusCode);
        Assert.False(c.Response.Headers.ContainsKey(PlaybackCacheEpisodes.GrantHeader));
    }

    [Fact]
    public async Task OptingOutInvalidatesAnOfferEvenIfItsOriginalStreamIsStillRunning()
    {
        _plugin.Configuration.PlaybackCacheNextEpisode = true;
        using var active = _limits.TryOpenStream(_peer.FederationId, "current", 0);
        var ask = (await Offer(uploaded: false))!;
        var c = Controller("POST");
        Assert.IsType<OkObjectResult>(c.SetPlaybackCacheSettings(new(4, false)));
        Assert.IsType<OkObjectResult>(c.SetPlaybackCacheSettings(new(4, true)));
        _source!.Uploaded();
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(c.PreparePlaybackCacheNext(ask)).StatusCode);
        Assert.False(c.Response.Headers.ContainsKey(PlaybackCacheEpisodes.GrantHeader));
    }

    [Fact]
    public void AClaimedRangeOfferCannotBeRearmedByLaterWritesOfTheSameStream()
    {
        _plugin.Configuration.PlaybackCacheNextEpisode = true;
        var consent = PlaybackCacheEpisodes.Consent(_peer.IssuedApiKey, FederationTokenAuth.GenerateToken());
        var upload = new PlaybackCacheEpisodes.Upload(consent);
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        upload.Note(now - 20 * System.Diagnostics.Stopwatch.Frequency);
        Assert.True(PlaybackCacheEpisodes.ClaimUpload(consent));
        upload.Note(now);
        Assert.False(PlaybackCacheEpisodes.ClaimUpload(consent));
    }

    [Theory]
    [InlineData("viewer")]
    [InlineData("optout")]
    [InlineData("canceled")]
    public async Task AChangeDuringTheFinalOwnerLookupCannotYieldAGrant(string reason)
    {
        _plugin.Configuration.PlaybackCacheNextEpisode = true;
        using var active = _limits.TryOpenStream(_peer.FederationId, "current", 0);
        var ask = (await Offer())!;
        var c = Controller("POST");
        int lookups = 0;
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) =>
        {
            if (query.IndexNumber == 3 && ++lookups == 2)
            {
                if (reason == "viewer") _peer.ExcludedItemIds.Add(ask.Next.ToString("N"));
                if (reason == "optout")
                {
                    c.SetPlaybackCacheSettings(new(4, false));
                    c.SetPlaybackCacheSettings(new(4, true));
                }
                if (reason == "canceled") c.HttpContext.RequestAborted = new CancellationToken(true);
            }
            return _episodes.Where(e => e.IndexNumber == query.IndexNumber).Cast<BaseItem>().ToArray();
        });
        Assert.Equal(403, Assert.IsType<StatusCodeResult>(c.PreparePlaybackCacheNext(ask)).StatusCode);
        Assert.False(c.Response.Headers.ContainsKey(PlaybackCacheEpisodes.GrantHeader));
    }
}
