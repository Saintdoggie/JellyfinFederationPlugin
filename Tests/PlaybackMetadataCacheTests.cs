using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class PlaybackMetadataCacheTests
{
    private sealed class Owner : HttpMessageHandler
    {
        internal int Calls;
        internal int Grants;
        internal bool PauseFirst;
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref Grants);
                return new(HttpStatusCode.OK) { Content = new StringContent("{\"token\":\"grant\",\"remoteTranscode\":true}") };
            }
            int call = Interlocked.Increment(ref Calls);
            if (PauseFirst && call == 1)
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(token);
            }
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"MediaSources\":[{{\"Id\":\"version-{call}\"}}]}}")
            };
        }
    }

    private static RemoteServer Server() => new()
    {
        Id = Guid.NewGuid().ToString("N"), Url = "https://fixture.invalid", Enabled = true, ApiKey = "fixture"
    };

    [Fact]
    public async Task ReplacementEvictsAllViewerAndPairingVariantsButNoOtherItemServerOrGrant()
    {
        using var owner = new Owner();
        using var http = new HttpClient(owner) { BaseAddress = new Uri("https://fixture.invalid") };
        var server = Server();
        var changed = Guid.NewGuid();
        var stable = Guid.NewGuid().ToString("N");
        var otherBinding = Server();
        otherBinding.Id = server.Id;
        otherBinding.ApiKey = "new-fixture";
        using var a = new RemoteServerClient(server, NullLogger.Instance, http);
        using var b = new RemoteServerClient(otherBinding, NullLogger.Instance, http);
        using var c = new RemoteServerClient(Server(), NullLogger.Instance, http);
        async Task ReadAll()
        {
            Assert.NotNull(await a.GetPlaybackInfoAsync(changed.ToString("D"), localActingUserId: "first"));
            Assert.NotNull(await a.GetPlaybackInfoAsync(changed.ToString("N").ToUpperInvariant(), localActingUserId: "first"));
            Assert.NotNull(await a.GetPlaybackInfoAsync(changed.ToString("N"), localActingUserId: "second"));
            Assert.NotNull(await b.GetPlaybackInfoAsync(changed.ToString("N"), localActingUserId: "first"));
            Assert.NotNull(await a.GetPlaybackInfoAsync(stable, localActingUserId: "first"));
            Assert.NotNull(await c.GetPlaybackInfoAsync(changed.ToString("N"), localActingUserId: "first"));
            Assert.NotNull((await a.GetPlaybackTokenAsync(changed.ToString("N"), localActingUserId: "first")).Token);
        }

        await ReadAll();
        Assert.Equal(5, owner.Calls);
        RemoteServerClient.InvalidatePlaybackInfo(server.Id, [Guid.NewGuid()]);
        await ReadAll();
        Assert.Equal(5, owner.Calls);
        RemoteServerClient.InvalidatePlaybackInfo(server.Id, [changed]);
        await ReadAll();
        Assert.Equal(8, owner.Calls);
        Assert.Equal(1, owner.Grants);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetiredInFlightReplyCannotBlockOrOverwriteNewMetadata(bool wholeServer)
    {
        using var owner = new Owner { PauseFirst = true };
        using var http = new HttpClient(owner) { BaseAddress = new Uri("https://fixture.invalid") };
        var server = Server();
        using var client = new RemoteServerClient(server, NullLogger.Instance, http);
        var id = Guid.NewGuid();
        var old = client.GetPlaybackInfoAsync(id.ToString("N"));
        await owner.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var queued = client.GetPlaybackInfoAsync(id.ToString("N"));
        if (wholeServer) RemoteServerClient.InvalidateServerCaches(server.Id);
        else RemoteServerClient.InvalidatePlaybackInfo(server.Id, [id]);
        try
        {
            var live = await client.GetPlaybackInfoAsync(id.ToString("N")).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("version-2", Assert.Single(live!.MediaSources!).Id);
        }
        finally { owner.Release.TrySetResult(); }
        Assert.Null(await old);
        Assert.Null(await queued);
        var hit = await client.GetPlaybackInfoAsync(id.ToString("N"));
        Assert.Equal("version-2", Assert.Single(hit!.MediaSources!).Id);
        Assert.Equal(2, owner.Calls);
    }

    [Fact]
    public async Task CancellingOptionalLookupDoesNotLogErrorOrPopulateTheCache()
    {
        var log = new Mock<ILogger>();
        using var owner = new Owner { PauseFirst = true };
        using var http = new HttpClient(owner) { BaseAddress = new Uri("https://fixture.invalid") };
        using var client = new RemoteServerClient(Server(), log.Object, http);
        using var cts = new CancellationTokenSource();
        var pending = client.GetPlaybackInfoAsync("movie", cancellationToken: cts.Token);
        await owner.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cts.Cancel();
        Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.DoesNotContain(log.Invocations, invocation =>
            invocation.Method.Name == "Log" && invocation.Arguments[0] is LogLevel.Error);
        Assert.NotNull(await client.GetPlaybackInfoAsync("movie"));
        Assert.Equal(2, owner.Calls);
    }
}
