using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public partial class DeviceDownloadTests
{
    // Change local state after the owner has prepared its reply but before the
    // planning call can consume it. No timing assumptions or network access.
    private sealed class PermitReplyHandler(PermitHandler permits) : DelegatingHandler(permits)
    {
        public Action? BeforeReply { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            BeforeReply?.Invoke();
            return response;
        }
    }

    private void AssertDownloadRefused(IActionResult? result, int status)
    {
        var refusal = Assert.IsType<ObjectResult>(result);
        Assert.Equal(status, refusal.StatusCode);
        Assert.Equal("no-store", _response.Headers.CacheControl.ToString());
        Assert.False(_response.Headers.ContainsKey("ETag"));
        Assert.False(_response.Headers.ContainsKey("Content-Disposition"));
        Assert.False(_response.Headers.ContainsKey("Location"));
        Assert.Equal(0, _response.Body.Length);
        var body = JsonSerializer.Serialize(refusal.Value);
        Assert.DoesNotContain("permit-", body);
        Assert.DoesNotContain("://", body);
    }

    [Theory]
    [InlineData("disabled", false, 403)]
    [InlineData("viewer", true, 403)]
    [InlineData("sharing", false, 403)]
    [InlineData("friend rule", true, 403)]
    [InlineData("hidden library", true, 404)]
    [InlineData("size", false, 409)]
    [InlineData("runtime", true, 409)]
    [InlineData("container", true, 409)]
    public async Task DeviceDownload_RechecksPermissionAndFileAfterPermit(string change, bool resume, int status)
    {
        var source = _entry.Sources.Single();
        source.Size = 1000;
        source.RunTimeTicks = TimeSpan.FromMinutes(30).Ticks;
        source.Container = "mkv";
        var permits = new PermitHandler();
        using var handler = new PermitReplyHandler(permits);
        var service = Service(handler);
        string? validator = null;
        if (resume)
        {
            Assert.IsType<RedirectResult>(await DownloadAsync(service, "bytes=0-499"));
            validator = _response.Headers.ETag.ToString();
            Assert.NotEmpty(validator);
        }

        handler.BeforeReply = () =>
        {
            switch (change)
            {
                case "disabled": _friend.Enabled = false; break;
                case "viewer": _viewer.SetPermission(PermissionKind.EnableContentDownloading, false); break;
                case "sharing": _friend.PeerAllowsDownloads = false; break;
                case "friend rule":
                    _friend.FriendUserAccessRules.Add(new RemoteUserAccessRule
                    {
                        RemoteUserId = _viewer.Id.ToString("N"), AllowDownload = false
                    });
                    break;
                case "hidden library":
                    _library.Setup(l => l.GetItemById<BaseItem>(_movie.Id, _viewer)).Returns((BaseItem?)null);
                    break;
                case "size": source.Size++; break;
                case "runtime": source.RunTimeTicks++; break;
                case "container": source.Container = "mp4"; break;
                default: throw new ArgumentOutOfRangeException(nameof(change));
            }
        };

        AssertDownloadRefused(await DownloadAsync(service, resume ? "bytes=500-" : null, ifRange: validator), status);
        Assert.Equal(resume ? 2 : 1, permits.Calls);
    }

    [Fact]
    public async Task DeniedFreshDownloadCannotPrimeABareResumeAfterVisibilityReturns()
    {
        var permits = new PermitHandler();
        using var handler = new PermitReplyHandler(permits);
        var service = Service(handler);
        handler.BeforeReply = () =>
            _library.Setup(l => l.GetItemById<BaseItem>(_movie.Id, _viewer)).Returns((BaseItem?)null);
        AssertDownloadRefused(await DownloadAsync(service, null), 404);
        handler.BeforeReply = null;
        AssertDownloadRefused(await DownloadAsync(service, "bytes=4-"), 409);
        Assert.Equal(1, permits.Calls);
    }

    [Fact]
    public async Task DeviceDownload_HttpsCheckCannotOutliveDownloadPermission()
    {
        // The HTTPS result is cached by address. Use a fresh address for this probe.
        _friend.Url = $"http://{Guid.NewGuid():N}.example";
        var permits = new PermitHandler();
        var service = Service(permits);
        var probes = 0;
        service.HttpsProbe = (_, _) =>
        {
            probes++;
            _friend.PeerAllowsDownloads = false;
            return Task.FromResult(true);
        };

        AssertDownloadRefused(await DownloadAsync(service, null), 403);
        Assert.Equal(1, probes);
        Assert.Equal(1, permits.Calls);
    }

    [Fact]
    public async Task DeviceDownload_HeadDoesNotReserveAllowanceOrPrimeBareRange()
    {
        var permits = new PermitHandler();
        var service = Service(permits);
        AssertDownloadRefused(await DownloadAsync(service, null, method: "HEAD"), 405);
        Assert.Equal("GET", _response.Headers.Allow.ToString());
        AssertDownloadRefused(await DownloadAsync(service, "bytes=100-"), 409);
        Assert.Equal(0, permits.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task DeviceResume_NoSharedPinForUnidentifiedClients(string device)
    {
        var permits = new PermitHandler();
        var service = Service(permits);
        Assert.IsType<RedirectResult>(await DownloadAsync(service, null, device));
        var tag = _response.Headers.ETag.ToString();
        AssertDownloadRefused(await DownloadAsync(service, "bytes=4-", device, tag), 409);
        AssertDownloadRefused(await DownloadAsync(service, "bytes=4-", device), 409);
        Assert.Equal(1, permits.Calls);
    }

    [Fact]
    public async Task DeviceResume_ChangedOwnerAddressNeedsFreshStartBeforePermit()
    {
        var permits = new PermitHandler();
        var service = Service(permits);
        Assert.IsType<RedirectResult>(await DownloadAsync(service, null));
        var tag = _response.Headers.ETag.ToString();
        _friend.Url = "https://moved.example";
        AssertDownloadRefused(await DownloadAsync(service, "bytes=4-", ifRange: tag), 409);
        Assert.Equal(1, permits.Calls);
    }

    private sealed class LimitedOwnerHandler(PermitHandler permits) : DelegatingHandler(permits)
    {
        public FederationPlaybackTokenService Allowance { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var viewer = request.Headers.GetValues(RemoteServerClient.RemoteUserIdHeader).Single();
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var item = body.RootElement.GetProperty("ItemId").GetString()!;
            if (!Allowance.TryReserveViewerDownload("friend", viewer, item, out _))
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            return await base.SendAsync(request, cancellationToken);
        }
    }

    [Fact]
    public async Task DeviceResume_ReauthorizesOpenAndSuffixRangesAtHourlyLimit()
    {
        var permits = new PermitHandler();
        using var owner = new LimitedOwnerHandler(permits);
        var service = Service(owner);
        var viewer = _viewer.Id.ToString("N");
        for (var i = 1; i < FederationPlaybackTokenService.ViewerDownloadLimit; i++)
            Assert.True(owner.Allowance.TryReserveViewerDownload("friend", viewer, $"existing-{i}", out _));

        AssertDownloadRefused(await DownloadAsync(service, "bytes=bad"), 416);
        Assert.Equal(0, permits.Calls);
        _entry.Sources.Single().Size = 1000;
        Assert.IsType<RedirectResult>(await DownloadAsync(service, "bytes=0-499"));
        var tag = _response.Headers.ETag.ToString();
        Assert.NotEmpty(tag);
        Assert.False(owner.Allowance.TryReserveViewerDownload("friend", viewer, "another", out _));
        foreach (var range in new[] { "bytes=500-", "bytes=-10" })
        {
            var redirect = Assert.IsType<RedirectResult>(await DownloadAsync(service, range, ifRange: tag));
            Assert.Contains($"/{_remoteId:N}?token=permit-{permits.Calls}&download=true", redirect.Url);
            Assert.Equal(tag, _response.Headers.ETag.ToString());
            Assert.Equal(viewer, permits.LastUserId);
            Assert.Equal("Download", permits.LastPurpose);
        }

        Assert.Equal(3, permits.Calls);
        Assert.False(owner.Allowance.TryReserveViewerDownload("friend", viewer, "another", out _));
    }
}
