using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public class OriginalDeliveryTests
{
    [Fact]
    public void RequiresExplicitOptIn() => Assert.False(new PluginConfiguration().UseOriginalVideoNode);

    private const string Valid = "https://node.example/v/abcdefghijklmnopqrstuvwxyz0123456789_ABCD";
    private static DefaultHttpContext Client()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Request.Headers.UserAgent = "Dalvik/2.1.0 (Android TV)";
        return ctx;
    }

    [Theory]
    [InlineData("", 100L)]
    [InlineData("bytes=0-", 100L)]
    [InlineData("bytes=49-90", 42L)]
    [InlineData("bytes=90-500", 10L)]
    [InlineData("bytes=-9", 9L)]
    [InlineData("bytes=90-80", 0L)]
    [InlineData("bytes=100-", 0L)]
    [InlineData("bytes=-0", 0L)]
    [InlineData("bytes=0-1,5-7", 0L)]
    [InlineData("items=0-2", 0L)]
    public void SingleFileRangeOnly(string range, long expected)
        => Assert.Equal(expected, OriginalDelivery.RangeLength(range, 100));

    [Theory]
    [InlineData(Valid, true)]
    [InlineData("https://node.example/v/short", false)]
    [InlineData(Valid + "?key=viewer", false)]
    [InlineData(Valid + "#player", false)]
    [InlineData("http://node.example/v/abcdefghijklmnopqrstuvwxyz0123456789_ABCD", false)]
    [InlineData("https://user@node.example/v/abcdefghijklmnopqrstuvwxyz0123456789_ABCD", false)]
    [InlineData("https://127.0.0.1/v/abcdefghijklmnopqrstuvwxyz0123456789_ABCD", false)]
    [InlineData("https://service.internal/v/abcdefghijklmnopqrstuvwxyz0123456789_ABCD", false)]
    public void OnlyOpaqueTicketsOnPublicHttps(string address, bool expected)
        => Assert.Equal(expected, OriginalDelivery.SafeLocation(new Uri(address)));

    [Theory]
    [InlineData("Origin")]
    [InlineData("If-Range")]
    [InlineData("Cookie")]
    [InlineData("Authorization")]
    [InlineData("X-Emby-Authorization")]
    [InlineData("X-Emby-Token")]
    [InlineData("X-API-Key")]
    [InlineData("ApiKey")]
    [InlineData("X-Federation-Viewer")]
    public void SensitiveOrConditionalHeadersKeepTheServerPath(string name)
    {
        var ctx = Client();
        Assert.True(OriginalDelivery.PlayerRequest(ctx.Request));
        ctx.Request.Headers[name] = "test";
        Assert.False(OriginalDelivery.PlayerRequest(ctx.Request));
    }

    [Fact]
    public void NoAutomaticRedirectForProbesServersOrLimits()
    {
        var ctx = Client();
        ctx.Request.Method = "HEAD";
        Assert.False(OriginalDelivery.PlayerRequest(ctx.Request));
        ctx.Request.Method = "GET";
        ctx.Request.Headers.UserAgent = "Federation";
        Assert.False(OriginalDelivery.PlayerRequest(ctx.Request));
        ctx.Request.Headers.UserAgent = "Mozilla/5.0";
        Assert.False(OriginalDelivery.PlayerRequest(ctx.Request));
        var friend = new RemoteServer { Enabled = true, Kind = ServerKind.Jellyfin, MaxConcurrentStreams = 1 };
        Assert.False(OriginalDelivery.Allowed(friend));
        friend.MaxConcurrentStreams = 0;
        friend.MonthlyDataCapGb = 1;
        Assert.False(OriginalDelivery.Allowed(friend));
        friend.MonthlyDataCapGb = 0;
        friend.Linked = true;
        Assert.False(OriginalDelivery.Allowed(friend));
        friend.Linked = false;
        friend.Enabled = false;
        Assert.False(OriginalDelivery.Allowed(friend));
    }

    private sealed class Fake : IOriginalVideoNode, IOriginalVideoLease
    {
        public Uri Location { get; set; } = new(Valid);
        internal int Renewals;
        internal int Closed;
        internal bool Called;
        internal bool Refuse;
        internal Action? During;
        internal long Sent = 10;
        public Task<IOriginalVideoLease?> PrepareAsync(string path, long size, string range, CancellationToken token)
        {
            Called = true;
            Assert.Equal(100, size);
            Assert.Equal("bytes=10-19", range);
            During?.Invoke();
            return Task.FromResult<IOriginalVideoLease?>(Refuse ? null : this);
        }
        public Task<(long Sent, bool Complete)> RenewAsync(CancellationToken cancel)
            => Task.FromResult(++Renewals == 1 ? (0L, false) : (Sent, true));
        public ValueTask DisposeAsync() { Closed++; return ValueTask.CompletedTask; }
    }

    [Theory]
    [InlineData("deliver", true)]
    [InlineData("over-report", true)]
    [InlineData("revoked", false)]
    [InlineData("refused", false)]
    [InlineData("expired", false)]
    [InlineData("unsafe", false)]
    public async Task CheckedBeforeAndAfterPreparationWithMeteringAndCleanup(string role, bool expected)
    {
        var ctx = Client();
        ctx.Request.Headers.Range = "bytes=10-19";
        ctx.Request.QueryString = new QueryString("?token=not-forwarded");
        var source = new Fake { Refuse = role == "refused", Sent = role == "over-report" ? 50 : 10 };
        if (role == "unsafe") source.Location = new Uri(Valid + "?auth=secret");
        var active = role != "expired";
        if (role == "revoked") source.During = () => active = false;
        long total = 0;
        Assert.Equal(expected, await OriginalDelivery.TryAsync(ctx, source, System.IO.Path.GetFullPath("test.mkv"), 100,
            () => active, n => total += n, NullLogger.Instance));
        Assert.Equal(role == "deliver" ? 10 : 0, total);
        Assert.Equal(expected ? 2 : 0, source.Renewals);
        Assert.Equal(role != "expired", source.Called);
        Assert.Equal(role is "expired" or "refused" ? 0 : 1, source.Closed);
        Assert.Equal(expected ? Valid : "", ctx.Response.Headers.Location.ToString());
    }
}
