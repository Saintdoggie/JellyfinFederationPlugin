using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class ProbeRoundTests
{
    private static FederationAvailabilityService Probes(Func<RemoteServer, CancellationToken, Task<string?>> test)
    {
        var provider = new Mock<IExternalCatalogProvider>();
        provider.SetupGet(p => p.Kind).Returns(ServerKind.JellyfinAccount);
        provider.Setup(p => p.TestConnectionAsync(It.IsAny<RemoteServer>(), It.IsAny<CancellationToken>())).Returns(test);
        return new FederationAvailabilityService(NullLogger<FederationAvailabilityService>.Instance,
            Mock.Of<IRemoteServerClientFactory>(), new ExternalCatalogRegistry([provider.Object]), null!);
    }

    [Fact]
    public async Task OneUnknownFriendDoesNotDoubleTheEntireRound()
    {
        using var plugin = new RealPluginInstance();
        var accounts = Enumerable.Range(0, 24).Select(i => new RemoteServer
            { Id = i.ToString(), Kind = ServerKind.JellyfinAccount, Enabled = true }).ToList();
        plugin.Configuration.RemoteServers = accounts;
        var requests = new int[accounts.Count];
        using var service = Probes((server, _) =>
        {
            Interlocked.Increment(ref requests[int.Parse(server.Id)]);
            return Task.FromResult<string?>(server == accounts[0] ? null : "up");
        });
        await service.EnsureProbedAsync(default, TimeSpan.Zero);
        Assert.Equal(25, requests.Sum());
        Assert.Equal(2, requests[0]);
        Assert.True(service.IsOffline("0"));
        Assert.All(requests.Skip(1), n => Assert.Equal(1, n));
    }

    [Fact]
    public async Task ReconnectRechecksOnlyTheCurrentRowEvenDuringOfflineBackoff()
    {
        using var plugin = new RealPluginInstance();
        var returning = new RemoteServer { Id = "returning", Enabled = true, Kind = ServerKind.JellyfinAccount };
        var other = new RemoteServer { Id = "other", Enabled = true, Kind = ServerKind.JellyfinAccount };
        plugin.Configuration.RemoteServers = [returning, other];
        var checks = new System.Collections.Generic.List<string>();
        using var service = Probes((server, _) =>
        {
            checks.Add(server.Id);
            return Task.FromResult<string?>("up");
        });
        service.RecordResult(returning, false, "offline");
        service.RecordResult(returning, false, "offline");
        Assert.True(service.IsOffline(returning.Id));
        await service.RecheckPairAsync(returning, default);
        Assert.False(service.IsOffline(returning.Id));
        plugin.Configuration.RemoteServers[0] = new RemoteServer { Id = returning.Id, Enabled = true, Kind = returning.Kind };
        await service.RecheckPairAsync(returning, default);
        Assert.Equal(returning.Id, Assert.Single(checks));
    }

    [Fact]
    public async Task ReconnectOvertakesSlowRoundAndLateFailureCannotUndoIt()
    {
        using var plugin = new RealPluginInstance();
        var peer = new RemoteServer { Id = "return", Enabled = true, Kind = ServerKind.JellyfinAccount };
        plugin.Configuration.RemoteServers = [peer];
        var old = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var service = Probes((_, _) => ++calls == 1 ? old.Task : Task.FromResult<string?>("up"));
        service.RecordResult(peer, false, "down");
        service.RecordResult(peer, false, "down");
        var round = service.ProbeAllAsync();
        try
        {
            await service.RecheckPairAsync(peer, default).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(service.IsOffline(peer.Id));
        }
        finally { old.TrySetResult(null); await round; }
        Assert.Null(service.GetAvailability(peer.Id)!.LastError);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("disabled")]
    [InlineData("cancel")]
    [InlineData("replaced")]
    [InlineData("edited")]
    public async Task LateResponsesCannotPublishStaleAvailability(string mode)
    {
        using var plugin = new RealPluginInstance();
        using var stop = new CancellationTokenSource();
        var peer = new RemoteServer { Id = "source", Enabled = true, Kind = ServerKind.JellyfinAccount };
        plugin.Configuration.RemoteServers = [peer];
        using var service = Probes((server, _) =>
        {
            switch (mode)
            {
                case "removed": plugin.Configuration.RemoteServers.Clear(); break;
                case "disabled": server.Enabled = false; break;
                case "cancel": stop.Cancel(); break;
                case "replaced": plugin.Configuration.RemoteServers = [new RemoteServer { Id = peer.Id, Enabled = true }]; break;
                case "edited": server.Url = "https://changed.invalid"; break;
            }
            return Task.FromResult<string?>("up");
        });
        if (mode == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ProbeAllAsync(stop.Token));
        else await service.ProbeAllAsync();
        Assert.Empty(service.GetAll());
    }
}
