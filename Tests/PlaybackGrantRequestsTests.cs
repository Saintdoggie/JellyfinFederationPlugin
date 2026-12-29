using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class PlaybackGrantRequestsTests
{
    private sealed class Owner : HttpMessageHandler
    {
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public bool Denied, Declines;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            int call = Interlocked.Increment(ref Calls);
            // Observe actual cancellation of the owner's wait. A second
            // callback registration can be disposed by the wait continuation
            // before cancellation gets to invoke that registration.
            try { await Release.Task.WaitAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                Cancelled.TrySetResult();
                throw;
            }
            if (Denied) return new HttpResponseMessage(HttpStatusCode.Forbidden);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"token\":\"fixture-{call}\",\"remoteTranscode\":{(Declines ? "false" : "true")}}}")
            };
        }
    }

    private static RemoteServer Server() => new() { Id = Guid.NewGuid().ToString("N"), Enabled = true,
        Url = "http://fixture.invalid", ApiKey = "fixture" };
    private static HttpClient Transport(Owner owner) => new(owner) { BaseAddress = new Uri("http://fixture.invalid") };

    [Fact]
    public async Task SixteenColdRangeRequestsShareOneGrantEvenIfTheFirstViewerRequestLeaves()
    {
        using var owner = new Owner();
        using var http = Transport(owner);
        var server = Server();
        using var first = new RemoteServerClient(server, NullLogger.Instance, http);
        using var second = new RemoteServerClient(server, NullLogger.Instance, http);
        using var cancel = new CancellationTokenSource();
        var start = first.GetPlaybackTokenAsync("movie", cancel.Token, "viewer");
        var seeks = Enumerable.Range(0,15).Select(_ => second.GetPlaybackTokenAsync("movie", localActingUserId: "viewer")).ToArray();
        cancel.Cancel();
        Assert.Null((await start.WaitAsync(TimeSpan.FromSeconds(3))).Token);
        Assert.False(owner.Cancelled.Task.IsCompleted);
        owner.Release.SetResult();
        var responses = await Task.WhenAll(seeks).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.All(responses, result => Assert.Equal("fixture-1", result.Token));
        Assert.Equal(1, owner.Calls);
    }

    [Fact]
    public async Task LastWaiterLeavingStopsTheOwnerRequestAndAllowsImmediateRetry()
    {
        using var owner = new Owner();
        using var http = Transport(owner);
        using var client = new RemoteServerClient(Server(), NullLogger.Instance, http);
        using var cancel = new CancellationTokenSource();
        var pending = client.GetPlaybackTokenAsync("movie", cancel.Token);
        cancel.Cancel();
        Assert.Null((await pending).Token);
        await owner.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        owner.Release.SetResult();
        Assert.Equal("fixture-2", (await client.GetPlaybackTokenAsync("movie")).Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitInvalidationDetachesOldResponseAndCannotEraseTheReplacement(bool all)
    {
        using var owner = new Owner();
        using var http = Transport(owner);
        var server = Server();
        using var client = new RemoteServerClient(server, NullLogger.Instance, http);
        var old = client.GetPlaybackTokenAsync("movie");
        if (all) RemoteServerClient.InvalidatePlaybackTokens(server.Id);
        else RemoteServerClient.InvalidateItemPlaybackToken(server.Id, "movie", null);
        var replacement = client.GetPlaybackTokenAsync("movie");
        Assert.Null((await old).Token);
        await owner.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        owner.Release.SetResult();
        Assert.Equal("fixture-2", (await replacement).Token);
        Assert.Equal("fixture-2", (await client.GetPlaybackTokenAsync("movie")).Token);
        Assert.Equal(2, owner.Calls);
    }

    [Fact]
    public async Task SimultaneousGrantsStayIsolatedByViewerRevisionPurposeAndPairing()
    {
        using var owner = new Owner();
        using var http = Transport(owner);
        var server = Server();
        using var client = new RemoteServerClient(server, NullLogger.Instance, http);
        var a = client.GetPlaybackTokenAsync("movie", localActingUserId:"a");
        var b = client.GetPlaybackTokenAsync("movie", localActingUserId:"b");
        var revision = client.GetItemGrantAsync("movie", default, "a", expectedRevision:"alternate");
        var image = client.GetPlaybackTokenAsync("movie", localActingUserId:"a", purpose:FederationTokenPurpose.Image);
        var other = Server();
        other.Id = server.Id;
        other.ApiKey = "another-fixture";
        using var changed = new RemoteServerClient(other, NullLogger.Instance, http);
        var pairing = changed.GetPlaybackTokenAsync("movie", localActingUserId:"a");
        owner.Release.SetResult();
        var grants = new[] { (await a).Token, (await b).Token, (await revision).Token, (await pairing).Token };
        Assert.All(grants, Assert.NotNull);
        Assert.Equal(4, grants.Distinct().Count());
        Assert.Null((await image).Token);
        Assert.Equal(5, owner.Calls);
    }

    [Fact]
    public async Task DenialDoesNotSerializeRetriesOrSuppressALaterRefresh()
    {
        using var owner = new Owner { Denied = true };
        using var http = Transport(owner);
        using var client = new RemoteServerClient(Server(), NullLogger.Instance, http);
        var seeks = Enumerable.Range(0,16).Select(_ => client.GetPlaybackTokenAsync("movie")).ToArray();
        owner.Release.SetResult();
        Assert.All(await Task.WhenAll(seeks), grant => Assert.Null(grant.Token));
        Assert.Equal(1, owner.Calls);
        owner.Denied = false;
        owner.Declines = true;
        Assert.Equal("fixture-2", (await client.GetPlaybackTokenAsync("movie")).Token);
        Assert.Equal("fixture-3", (await client.GetPlaybackTokenAsync("movie")).Token);
    }
}
