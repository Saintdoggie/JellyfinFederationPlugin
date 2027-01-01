using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class RelayHeaderTests : IDisposable
{
    private const string Original = "http://friend.example/video";
    private readonly DeadlineClock _clock = new();
    private readonly DefaultHttpContext _context = new();
    private readonly Lifetime _lifetime = new();
    private readonly MemoryStream _body = new();
    private readonly FederationStreamHandler _relay;

    public RelayHeaderTests()
    {
        _context.Features.Set<IHttpRequestLifetimeFeature>(_lifetime);
        _context.Request.Method = HttpMethods.Get;
        _context.Response.Body = _body;
        _relay = new FederationStreamHandler(NullLogger<FederationStreamHandler>.Instance,
            null!, null!, null!, null!, null!, clock: _clock);
    }

    public void Dispose()
    {
        FederationStreamHandler.HttpClientOverride?.Dispose();
        FederationStreamHandler.HttpClientOverride = null;
        _body.Dispose();
    }

    private sealed class Lifetime : IHttpRequestLifetimeFeature
    {
        public bool Aborted { get; private set; }
        public CancellationToken RequestAborted { get; set; }
        public void Abort() => Aborted = true;
    }

    private sealed class Upstream(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(send(request, token));
    }

    // Expire only the header timer. No sleeps or dependence on host scheduling.
    private sealed class DeadlineClock : TimeProvider
    {
        internal Deadline Latest { get; private set; } = null!;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => Latest = new Deadline(callback, state, dueTime);
    }

    private sealed class Deadline(TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
    {
        internal TimeSpan Due { get; private set; } = dueTime;
        internal void Fire() { if (Due != Timeout.InfiniteTimeSpan) callback(state); }
        public bool Change(TimeSpan due, TimeSpan period) { Due = due; return true; }
        public void Dispose() => Due = Timeout.InfiniteTimeSpan;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed class SlowBody(Action onRead) : MemoryStream(new byte[] { 1, 2, 3 })
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            onRead();
            return base.ReadAsync(buffer, token);
        }
    }

    private sealed class SilentAfterPrefix : MemoryStream
    {
        private bool _sent;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (_sent) await Task.Delay(Timeout.Infinite, token);
            _sent = true;
            buffer.Span[0] = 1;
            return 1;
        }
    }

    [Theory]
    [InlineData("bytes=15-19", false, 4)]
    [InlineData("bytes=0-", false, 4)]
    [InlineData("bytes=0-", true, 30)]
    [InlineData("bytes=-10", false, 30)]
    [InlineData("bytes=15-19", true, 30)]
    public async Task OnlyInitialUnconditionalSeekGetsTheShortHeaderDeadline(string range, bool conditional, int seconds)
    {
        _context.Request.Headers.Range = range;
        if (conditional) _context.Request.Headers.IfRange = "\"old\"";
        var attempts = new System.Collections.Generic.List<TimeSpan>();
        FederationStreamHandler.HttpClientOverride = new HttpClient(new Upstream((_, token) =>
        {
            attempts.Add(_clock.Latest.Due);
            if (attempts.Count == 1) _clock.Latest.Fire();
            token.ThrowIfCancellationRequested();
            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        }));
        await _relay.HandleOriginalMediaGatewayAsync(Original, _context.Request, _context.Response, default, "key");
        Assert.Equal(new[] { TimeSpan.FromSeconds(seconds), TimeSpan.FromSeconds(30) }, attempts);
        Assert.Empty(_body.ToArray());
    }

    private sealed class SilentSeek : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SilentSeekReopensBeforeFirstByteOnlyForTheSameVersion(bool changed)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        _relay.OriginalReadTimeout = TimeSpan.FromMilliseconds(40);
        _context.Request.Headers.Range = "bytes=43-44";
        int calls = 0;
        string? range = null, tag = null;
        FederationStreamHandler.HttpClientOverride = new HttpClient(new Upstream((request, _) =>
        {
            calls++;
            range = request.Headers.Range?.ToString();
            tag = request.Headers.IfRange?.EntityTag?.Tag;
            var result = Partial(43, 44, [2, 3]);
            if (calls == 1)
            {
                result.Content = new StreamContent(new SilentSeek());
                result.Content.Headers.ContentLength = 2;
                result.Content.Headers.ContentRange = new(43, 44, 100);
            }
            result.Headers.ETag = new(changed && calls > 1 ? "\"different\"" : "\"same\"");
            return result;
        }));
        await _relay.HandleOriginalMediaGatewayAsync(Original, _context.Request, _context.Response, stop.Token, "key");
        Assert.Equal(2, calls);
        Assert.Equal("bytes=43-44", range);
        Assert.Equal("\"same\"", tag);
        Assert.Equal(changed ? Array.Empty<byte>() : new byte[] { 2, 3 }, _body.ToArray());
        Assert.Equal(changed, _lifetime.Aborted);
    }

    [Fact]
    public async Task SilentVersionedOriginalReopensAtExactByteBeforeTheNormalDeadline()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        _relay.OriginalReadTimeout = TimeSpan.FromMilliseconds(40);
        int calls = 0;
        string? range = null, tag = null;
        FederationStreamHandler.HttpClientOverride = new HttpClient(new Upstream((request, _) =>
        {
            calls++;
            range = request.Headers.Range?.ToString();
            tag = request.Headers.IfRange?.EntityTag?.Tag;
            var result = calls == 1
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SilentAfterPrefix()) }
                : new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent([2, 3]) };
            result.Content.Headers.ContentLength = calls == 1 ? 3 : 2;
            if (calls > 1) result.Content.Headers.ContentRange = new(1, 2, 3);
            result.Headers.ETag = new("\"version\"");
            return result;
        }));
        await _relay.HandleOriginalMediaGatewayAsync(Original, _context.Request, _context.Response, stop.Token, "key");
        Assert.Equal(2, calls);
        Assert.Equal("bytes=1-", range);
        Assert.Equal("\"version\"", tag);
        Assert.Equal(new byte[] { 1, 2, 3 }, _body.ToArray());
        Assert.False(_lifetime.Aborted);
    }

    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 1)]
    public async Task UnansweredHeadersHaveBoundedRetriesAndDisconnectStopsImmediately(bool disconnect, int attempts)
    {
        var calls = 0;
        using var client = new CancellationTokenSource();
        FederationStreamHandler.HttpClientOverride = new HttpClient(new Upstream((_, token) =>
        {
            calls++;
            if (disconnect) client.Cancel();
            else _clock.Latest.Fire();
            token.ThrowIfCancellationRequested();
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        await _relay.HandleDirectGatewayAsync(Original, _context.Request, _context.Response, client.Token);
        Assert.Equal(attempts, calls);
        if (!disconnect) Assert.Equal(StatusCodes.Status504GatewayTimeout, _context.Response.StatusCode);
        Assert.Equal(disconnect, _lifetime.Aborted);
        Assert.Equal(0, _body.Length);
    }

    [Theory]
    [InlineData(false, 30)]
    [InlineData(true, 300)]
    public async Task HeaderDeadlineEndsBeforeTheBodyAndAllowsLocalEncoderStartup(bool conversion, int seconds)
    {
        var url = FederationLibraryManager.BuildDirectGatewayLoopbackUrl("http://localhost", Guid.NewGuid(), false, conversion ? 4 : null);
        TimeSpan? startup = null, duringRead = null;
        FederationStreamHandler.HttpClientOverride = new HttpClient(new Upstream((_, _) =>
        {
            startup = _clock.Latest.Due;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new SlowBody(() => duringRead = _clock.Latest.Due))
            };
        }));

        await _relay.HandleDirectGatewayAsync(url, _context.Request, _context.Response, default, "test");
        Assert.Equal(TimeSpan.FromSeconds(seconds), startup);
        Assert.Equal(Timeout.InfiniteTimeSpan, duringRead);
        Assert.Equal(new byte[] { 1, 2, 3 }, _body.ToArray());
    }

    private static HttpResponseMessage Partial(int from, int to, byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentLength = to - from + 1;
        content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, 100);
        return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StalledResumeHeadersRetryFromTheLastDeliveredByte(bool persistent)
    {
        int calls = 0;
        string? retry = null;
        _context.Request.Headers.Range = "bytes=0-4";
        FederationStreamHandler.HttpClientOverride = new HttpClient(new Upstream((request, token) =>
        {
            if (++calls == 1) return Partial(0, 4, [0, 1]);
            retry = request.Headers.Range?.ToString();
            if (persistent || calls == 2)
            {
                _clock.Latest.Fire();
                token.ThrowIfCancellationRequested();
            }
            return Partial(2, 4, [2, 3, 4]);
        }));

        await _relay.HandleOriginalMediaGatewayAsync(Original, _context.Request, _context.Response, default, "test");
        Assert.Equal(3, calls);
        Assert.Equal("bytes=2-4", retry);
        Assert.Equal(StatusCodes.Status206PartialContent, _context.Response.StatusCode);
        Assert.Equal(persistent ? new byte[] { 0, 1 } : new byte[] { 0, 1, 2, 3, 4 }, _body.ToArray());
        Assert.Equal(persistent, _lifetime.Aborted);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(8)]
    [InlineData(10)]
    [InlineData(9)]
    public async Task BoundedRetryAtZeroRequiresTheSameRange(int? end)
    {
        int calls = 0;
        _context.Request.Headers.Range = "bytes=0-9";
        FederationStreamHandler.HttpClientOverride = new HttpClient(new Upstream((_, _) =>
        {
            if (++calls == 1) return Partial(0, 9, []);
            return end.HasValue
                ? Partial(0, end.Value, new byte[end.Value + 1])
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[100]) };
        }));

        await _relay.HandleDirectGatewayAsync(Original, _context.Request, _context.Response, default);
        Assert.Equal(2, calls);
        Assert.Equal(end != 9, _lifetime.Aborted);
        Assert.Equal(end == 9 ? 10 : 0, _body.Length);
        Assert.Equal(10, _context.Response.ContentLength);
    }
}
