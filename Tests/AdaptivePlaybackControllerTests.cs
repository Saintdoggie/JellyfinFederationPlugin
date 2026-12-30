using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class AdaptivePlaybackControllerTests : IDisposable
{
    private readonly RealPluginInstance _plugin = new();
    private readonly Mock<IAuthorizationContext> _authorization = new();
    private readonly Mock<ILibraryManager> _library = new();
    private readonly FederationItemCache _cache = new(NullLogger<FederationItemCache>.Instance);
    private readonly AdaptivePlaybackController _controller;
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _itemId = Guid.NewGuid();
    private readonly RemoteServer _server;
    private readonly FederatedCacheEntry _entry;
    private readonly Mock<MediaBrowser.Controller.SyncPlay.ISyncPlayManager> _sync = new();
    private readonly LinkSpeedHistory _speeds = new();
    private readonly FederationBandwidthAllocator _bandwidth = new();

    public AdaptivePlaybackControllerTests()
    {
        _plugin.Configuration.EnableAdaptivePlayback = true;
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "auth", "reset") { Id = _userId };
        user.AddDefaultPermissions();
        user.SetPermission(PermissionKind.EnableVideoPlaybackTranscoding, true);
        user.SetPermission(PermissionKind.EnableAudioPlaybackTranscoding, true);
        var info = new AuthorizationInfo { User = user, IsAuthenticated = true, DeviceId = "browser" };
        _authorization.Setup(a => a.GetAuthorizationInfo(It.IsAny<HttpContext>())).ReturnsAsync(info);
        _server = new RemoteServer { Id = "peer", Enabled = true, Name = "Server 1", ApiKey = "NEVER-EXPOSE-KEY", Url = "http://private-address" };
        _plugin.Configuration.RemoteServers.Add(_server);
        var remoteId = Guid.NewGuid();
        _entry = _cache.UpsertRaw("Movies", _server.Id, remoteId, new BaseItemDto { Id = remoteId, Name = "Movie", RunTimeTicks = 7200L * 10000000 }, 0, "Movie");
        var item = new Mock<MediaBrowser.Controller.Entities.Movies.Movie>();
        item.Object.Id = _itemId; item.Object.ProviderIds = new Dictionary<string, string> { ["FederationKey"] = _entry.Key };
        item.Setup(i => i.IsVisible(user, false)).Returns(true);
        _library.Setup(l => l.GetItemById(_itemId)).Returns(item.Object);
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(new BaseItem[] { item.Object });
        var factory = Mock.Of<IRemoteServerClientFactory>();
        var monitor = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, factory);
        var manager = new FederationLibraryManager(_library.Object, NullLogger<FederationLibraryManager>.Instance, factory,
            _cache, monitor, Mock.Of<MediaBrowser.Controller.Persistence.IMediaStreamRepository>());
        _controller = new AdaptivePlaybackController(_authorization.Object, Mock.Of<IUserManager>(), _library.Object, manager,
            new RemoteAccessControlService(NullLogger<RemoteAccessControlService>.Instance), new AdaptiveSourceRanking(), new AdaptivePreparationGate(),
            _sync.Object, _speeds, bandwidth: _bandwidth);
        _controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
    }
    public void Dispose() => _plugin.Dispose();

    [Fact]
    public async Task DiscardingATrialOnlyReleasesTheExactAuthenticatedViewerAndDevice()
    {
        var device = "browser";
        var otherUser = Guid.NewGuid();
        var viewer = FederationBandwidthAllocator.ViewerKey(_userId, device);
        _bandwidth.Allocate("regular", "session", 9, 10, viewer);
        Assert.True(_bandwidth.AllocateTrial("target", "session", _userId, device, 3, 10, 1).Accepted);
        Assert.True(_bandwidth.AllocateTrial("tv", "session", _userId, "other", 4, 10, 1).Accepted);
        Assert.True(_bandwidth.AllocateTrial("another", "session", otherUser, device, 5, 10, 1).Accepted);
        _controller.Request.QueryString = new QueryString($"?userId={otherUser:N}&deviceId=other");
        Assert.IsType<NoContentResult>(await _controller.ReleaseTrial("missing"));
        Assert.Equal(3, _bandwidth.ReservedMbps("target"));
        _plugin.Configuration.EnableAdaptivePlayback = false;
        Assert.IsType<NoContentResult>(await _controller.ReleaseTrial("session"));
        Assert.IsType<NoContentResult>(await _controller.ReleaseTrial("session"));
        Assert.Equal("private, no-store", _controller.Response.Headers.CacheControl.ToString());
        Assert.Equal(0, _bandwidth.ReservedMbps("target"));
        Assert.Equal(9, _bandwidth.ReservedMbps("regular"));
        Assert.Equal(4, _bandwidth.ReservedMbps("tv"));
        Assert.Equal(5, _bandwidth.ReservedMbps("another"));
    }

    [Fact]
    public async Task TrialPreviewIsPerOwnerAndOnlyExemptsTheAuthenticatedCandidateSession()
    {
        _plugin.Configuration.UseSingleUpgrade = true;
        _server.WanCapMode = WanCapMode.Off;
        var other = new RemoteServer { Name = "Target", ApiKey = Guid.NewGuid().ToString(),
            WanCapMode = WanCapMode.Manual, WanMaxBitrateMbps = 10 };
        _plugin.Configuration.RemoteServers.Add(other);
        var first = SingleUpgradeTests.Film(720, 3_000_000);
        first.Id = _entry.GetPrimarySource()!.RemoteItemId;
        _entry.UpdateFromRemote(first, _server.Id, first.Id, 0);
        var second = SingleUpgradeTests.Film(1080, 8_000_000);
        _entry.AddSource(other.Id, second.Id, 1);
        _entry.UpdateFromRemote(second, other.Id, second.Id, 1);
        async Task<JsonElement> Target()
        {
            var result = Assert.IsType<OkObjectResult>(await _controller.Sources(_itemId));
            var json = JsonSerializer.SerializeToElement(result.Value);
            Assert.DoesNotContain("other-private", json.GetRawText());
            Assert.DoesNotContain("candidate-private", json.GetRawText());
            Assert.DoesNotContain(_userId.ToString("N"), json.GetRawText());
            var rows = json.GetProperty("Sources").EnumerateArray().OrderBy(r => r.GetProperty("Name").GetString()).ToArray();
            Assert.Equal(JsonValueKind.Null, rows[0].GetProperty("TrialHeadroomMbps").ValueKind);
            Assert.Equal(10, rows[1].GetProperty("ConfiguredCapMbps").GetInt32());
            return rows[1];
        }
        _bandwidth.Allocate(other.Id, "other-private", 7, 10, FederationBandwidthAllocator.ViewerKey(_userId, "tv"));
        var preview = await Target();
        Assert.Equal(3, preview.GetProperty("TrialHeadroomMbps").GetInt32());
        Assert.Equal(JsonValueKind.Null, preview.GetProperty("BudgetMbps").ValueKind);
        Assert.Equal(7, _bandwidth.ReservedMbps(other.Id));
        _controller.Request.Headers["X-Federation-Trial-Session"] = "other-private";
        Assert.Equal(3, (await Target()).GetProperty("TrialHeadroomMbps").GetInt32());
        Assert.True(_bandwidth.AllocateTrial(other.Id, "candidate-private", _userId, "browser", 10, 10, 1).Accepted);
        Assert.Equal(0, (await Target()).GetProperty("TrialHeadroomMbps").GetInt32());
        _controller.Request.Headers["X-Federation-Trial-Session"] = "candidate-private";
        Assert.Equal(3, (await Target()).GetProperty("TrialHeadroomMbps").GetInt32());
        _speeds.Record(other.Id, 10, DateTime.UtcNow);
        preview = await Target();
        Assert.Equal(8, preview.GetProperty("BudgetMbps").GetInt32());
        Assert.Equal(1, preview.GetProperty("TrialHeadroomMbps").GetInt32());
        _controller.Request.QueryString = new QueryString("?mediaSourceId=" + Guid.NewGuid().ToString("N"));
        Assert.Equal(JsonValueKind.Null, (await Target()).GetProperty("TrialHeadroomMbps").ValueKind);
    }

    [Fact]
    public async Task SingleUpgradeAddsEvidenceWithoutChangingManualChoicesAndRechecksRevocation()
    {
        var other = new RemoteServer { Id = "other", Name = "Server 2", Enabled = true, ApiKey = Guid.NewGuid().ToString(),
            FederationId = Guid.NewGuid().ToString(), WanCapMode = WanCapMode.Manual, WanMaxBitrateMbps = 4, WanMaxHeight = 720 };
        _plugin.Configuration.RemoteServers.Add(other);
        _server.WanCapMode = WanCapMode.Off;
        _speeds.Record(_server.Id, 20, DateTime.UtcNow);
        var first = SingleUpgradeTests.Film(720, 3_000_000);
        first.Id = _entry.GetPrimarySource()!.RemoteItemId;
        _entry.UpdateFromRemote(first, _server.Id, first.Id, 0);
        var second = SingleUpgradeTests.Film(1080, 8_000_000);
        _entry.AddSource(other.Id, second.Id, 1);
        _entry.UpdateFromRemote(second, other.Id, second.Id, 1);
        async Task<JsonElement> Read()
        {
            var result = Assert.IsType<OkObjectResult>(await _controller.Sources(_itemId));
            return JsonSerializer.SerializeToElement(result.Value);
        }
        static JsonElement[] Rows(JsonElement response) => response.GetProperty("Sources").EnumerateArray()
            .OrderBy(s => s.GetProperty("Name").GetString()).ToArray();

        var before = await Read();
        Assert.False(before.GetProperty("SingleUpgrade").GetBoolean());
        _plugin.Configuration.UseSingleUpgrade = true;
        var after = await Read();
        Assert.True(after.GetProperty("SingleUpgrade").GetBoolean());
        var rows = Rows(after);
        Assert.Equal(2, rows.Length);
        Assert.Equal(Rows(before).Select(s => s.GetProperty("Id").GetString()), rows.Select(s => s.GetProperty("Id").GetString()));
        Assert.All(rows, row => Assert.True(row.GetProperty("AutoEligible").GetBoolean()));
        Assert.DoesNotContain(other.FederationId, after.GetRawText());
        Assert.DoesNotContain(other.ApiKey, after.GetRawText());
        Assert.Equal(16, rows[0].GetProperty("BudgetMbps").GetInt32());
        Assert.Equal(0, rows[0].GetProperty("MaxHeight").GetInt32());
        Assert.Equal(720, rows[1].GetProperty("MaxHeight").GetInt32());
        Assert.Equal(1080, rows[1].GetProperty("Height").GetInt32());
        Assert.Equal(1920, rows[1].GetProperty("Width").GetInt32());
        Assert.Equal(4, rows[1].GetProperty("ConfiguredCapMbps").GetInt32());
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("BudgetMbps").ValueKind);

        _controller.Request.QueryString = new QueryString("?MediaSourceId=" + Guid.NewGuid().ToString("N"));
        Assert.All(Rows(await Read()), row => Assert.False(row.GetProperty("AutoEligible").GetBoolean()));
        _controller.Request.QueryString = QueryString.Empty;
        _sync.Setup(s => s.IsUserActive(_userId)).Returns(true);
        var grouped = Rows(await Read());
        Assert.Equal(2, grouped.Length);
        Assert.All(grouped, row => Assert.False(row.GetProperty("FallbackEligible").GetBoolean()));
        _sync.Setup(s => s.IsUserActive(_userId)).Returns(false);
        other.FriendUserAccessRules.Add(new RemoteUserAccessRule { RemoteUserId = _userId.ToString("N"), Mode = RemoteUserAccessMode.Blocked });
        var survivor = Assert.Single(Rows(await Read()));
        Assert.False(survivor.GetProperty("AutoEligible").GetBoolean());
        Assert.True(survivor.GetProperty("FallbackEligible").GetBoolean());
    }

    [Fact]
    public async Task RankingExposesOnlyAuthorizedMetadataNotPathsOrKeys()
    {
        var result = Assert.IsType<OkObjectResult>(await _controller.Sources(_itemId));
        var json = JsonSerializer.Serialize(result.Value);
        Assert.Contains("Server 1", json); Assert.Contains("TimelineName", json);
        Assert.DoesNotContain("NEVER-EXPOSE-KEY", json); Assert.DoesNotContain("private-address", json); Assert.DoesNotContain("Path", json);
        _library.Verify(l => l.GetItemList(It.Is<InternalItemsQuery>(q => q.User!.Id == _userId && q.ItemIds.Contains(_itemId))), Times.Once);
    }
    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task RankingFallsBackToPositiveStreamBitrateTotal(int? aggregateBitrate)
    {
        var source = _entry.GetSourcesSnapshot().Single();
        source.Bitrate = aggregateBitrate;
        source.MediaStreams = new[]
        {
            new MediaStream { BitRate = 6_000_000 },
            new MediaStream { BitRate = 2_000_000 },
            new MediaStream { BitRate = -8_000_000 },
        };

        var result = Assert.IsType<OkObjectResult>(await _controller.Sources(_itemId));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
        Assert.Equal(8_000_000, json.RootElement.GetProperty("Sources")[0].GetProperty("Bitrate").GetInt64());
        Assert.Equal(74.35, json.RootElement.GetProperty("Sources")[0].GetProperty("Score").GetDouble());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisabledOrRevokedSourceIsOmittedImmediately(bool blocked)
    {
        if (blocked) _server.FriendUserAccessRules.Add(new RemoteUserAccessRule { RemoteUserId = _userId.ToString("N"), Mode = RemoteUserAccessMode.Blocked });
        else _server.Enabled = false;
        var result = Assert.IsType<OkObjectResult>(await _controller.Sources(_itemId));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
        Assert.Equal(0, json.RootElement.GetProperty("Sources").GetArrayLength());
    }
    [Fact]
    public async Task InvisibleLibraryCannotBeRankedEvenWithAnItemId()
    {
        _library.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(Array.Empty<BaseItem>());
        Assert.IsType<NotFoundResult>(await _controller.Sources(_itemId));
    }
    [Fact]
    public async Task UnsignedQueryUserCannotSupplyAuthentication()
    {
        _authorization.Setup(a => a.GetAuthorizationInfo(It.IsAny<HttpContext>())).ReturnsAsync((AuthorizationInfo)null!);
        _controller.Request.QueryString = new QueryString("?UserId=" + _userId.ToString("N"));
        Assert.IsType<UnauthorizedResult>(await _controller.Sources(_itemId));
        Assert.IsType<UnauthorizedResult>(await _controller.Prepare());
        Assert.IsType<UnauthorizedResult>(await _controller.ReleaseTrial("session"));
    }
    [Fact]
    public async Task FeatureDisabledRefusesNewPreparationsAndRanking()
    {
        _plugin.Configuration.EnableAdaptivePlayback = false;
        Assert.IsType<NotFoundResult>(await _controller.Sources(_itemId));
        Assert.IsType<NotFoundResult>(await _controller.Prepare());
    }
}
