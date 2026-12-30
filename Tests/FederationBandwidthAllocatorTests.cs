using System;
using System.Linq;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Jellyfin.Plugin.Federation.Services;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public class FederationBandwidthAllocatorTests
{
    private readonly FederationBandwidthAllocator _allocator = new();
    private DateTime _now = new(2026, 10, 29, 12, 0, 0, DateTimeKind.Utc);

    public FederationBandwidthAllocatorTests() => _allocator.UtcNow = () => _now;

    [Fact]
    public void TrialPreviewDistinguishesUnknownFromBusyWithoutMutatingOrRefreshing()
    {
        var viewer = Guid.NewGuid();
        int? Preview(int? capacity) => _allocator.TrialHeadroomMbps("Friend", capacity, viewer, "tv", null);
        Assert.Null(Preview(null));
        Assert.Equal(0, Preview(0));
        Assert.Equal(10, Preview(10));
        _allocator.Allocate("friend", "main", 7, 10, FederationBandwidthAllocator.ViewerKey(viewer, "tv"));
        _allocator.Allocate("other", "main", 10, 10);
        _now += FederationBandwidthAllocator.IdleFor;
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(0, Preview(4));
            Assert.Equal(3, Preview(10));
            Assert.Null(Preview(null));
        }
        Assert.Equal(7, _allocator.ReservedMbps("friend"));
        _now = _now.AddTicks(1);
        Assert.Equal(10, Preview(10));
        // Even stale rows are not pruned as a side effect of a preview.
        _now = _now.AddSeconds(-2);
        Assert.Equal(3, Preview(10));
    }

    [Fact]
    public void TrialCanOnlyUseSpareCapacityAndCannotReplaceARealSession()
    {
        var viewer = Guid.NewGuid();
        var who = FederationBandwidthAllocator.ViewerKey(viewer, "web");
        _allocator.Allocate("friend", "main", 7, 10, who);
        Assert.False(_allocator.AllocateTrial("friend", "main", viewer, "web", 10, 10, 1).Accepted);
        Assert.False(_allocator.AllocateTrial("friend", "large", viewer, "web", 10, 10, 4).Accepted);
        var trial = _allocator.AllocateTrial("friend", "trial", viewer, "web", 10, 10, 1);
        Assert.True(trial.Accepted);
        Assert.Equal(3, trial.CapMbps);
        Assert.Equal(10, _allocator.ReservedMbps("friend"));
        Assert.Equal(3, _allocator.AllocateTrial("friend", "trial", viewer, "web", 10, 10, 1).CapMbps);
        Assert.Equal(3, _allocator.Allocate("friend", "trial", 10, 10, who).CapMbps);
        Assert.False(_allocator.AllocateTrial("friend", "trial", Guid.NewGuid(), "web", 10, 10, 1).Accepted);
        Assert.False(_allocator.AllocateTrial("friend", "other", Guid.NewGuid(), "web", 10, 10, 1).Accepted);
        Assert.Equal(3, _allocator.TrialHeadroomMbps("friend", 10, viewer, "web", "trial"));
        Assert.Equal(0, _allocator.TrialHeadroomMbps("friend", 10, viewer, "tv", "trial"));
        Assert.Equal(0, _allocator.TrialHeadroomMbps("friend", 10, Guid.NewGuid(), "web", "trial"));
        Assert.Equal(0, _allocator.TrialHeadroomMbps("friend", 10, viewer, "web", "trial,main"));
        _allocator.Release("friend", "trial");
        Assert.Equal(7, _allocator.ReservedMbps("friend"));
        _allocator.ReleaseEverywhere("main");
        Assert.Equal(10, _allocator.TrialHeadroomMbps("friend", 10, viewer, "web", null));
    }

    [Fact]
    public void FinalPreviewCannotOverstateAnAlreadyLimitedTrialAfterAnotherViewerStops()
    {
        var user = Guid.NewGuid();
        _allocator.Allocate("peer", "other", 7, 10);
        Assert.Equal(3, _allocator.AllocateTrial("peer", "trial", user, "web", 10, 10, 1).CapMbps);
        _allocator.ReleaseEverywhere("other");
        Assert.Equal(7, _allocator.TrialHeadroomMbps("peer", 10, user, "web", null));
        Assert.Equal(3, _allocator.TrialHeadroomMbps("peer", 10, user, "web", "trial"));
        _allocator.ReleaseTrial("trial", user, "web");
        Assert.Equal(10, _allocator.TrialHeadroomMbps("peer", 10, user, "web", null));
    }

    [Fact]
    public void LateTrialFailureCannotReleaseAReplacementWhichReusesTheSameSession()
    {
        var id = Guid.NewGuid();
        var initial = _allocator.AllocateTrial("friend", "same", id, "web", 5, 10, 1);
        Assert.NotNull(initial.UndoTrial);
        _allocator.ReleaseEverywhere("same");
        _allocator.Allocate("friend", "same", 8, 10, FederationBandwidthAllocator.ViewerKey(id, "web"));
        initial.UndoTrial();
        Assert.Equal(8, _allocator.ReservedMbps("friend"));
    }

    [Fact]
    public async Task SimultaneousTrialsCannotBothClaimTheLastSpareShare()
    {
        _allocator.Allocate("friend", "live", 7, 10, "live-viewer");
        var trials = await Task.WhenAll(Enumerable.Range(1, 32).Select(i => Task.Run(() =>
            _allocator.AllocateTrial("friend", "candidate-" + i, Guid.NewGuid(), "web", 10, 10, 1))));
        Assert.Equal(3, Assert.Single(trials, t => t.Accepted).CapMbps);
        _allocator.Release("friend", "live");
        Assert.Equal(3, _allocator.ReservedMbps("friend"));
    }

    [Theory]
    [InlineData("playing", 7)]
    [InlineData("paused", 0)]
    [InlineData("other-user", 0)]
    [InlineData("other-device", 0)]
    [InlineData("stopped", 0)]
    [InlineData("expired", 0)]
    public async Task ProgressOnlyExtendsAnActiveMatchingHandoff(string scenario, int reserved)
    {
        var sessions = new Mock<ISessionManager>();
        var handoffs = new RemoteTranscodeHandoffs { UtcNow = () => _now };
        var factory = Mock.Of<IRemoteServerClientFactory>();
        var manager = new FederationLibraryManager(Mock.Of<ILibraryManager>(), NullLogger<FederationLibraryManager>.Instance,
            factory, new FederationItemCache(NullLogger<FederationItemCache>.Instance),
            new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, factory), null!);
        var bridge = new RemoteTranscodeSessionBridge(sessions.Object, handoffs, manager,
            NullLogger<RemoteTranscodeSessionBridge>.Instance, bandwidth: _allocator);
        var id = Guid.NewGuid();
        var session = new SessionInfo(sessions.Object, NullLogger.Instance)
        {
            UserId = scenario == "other-user" ? Guid.NewGuid() : id,
            DeviceId = scenario == "other-device" ? "desk" : "tv"
        };
        await bridge.StartAsync(default);
        try
        {
            _allocator.Allocate("friend", "p", 7, 10, FederationBandwidthAllocator.ViewerKey(id, "tv"));
            handoffs.Record("p", "friend");
            _now = _now.AddSeconds(scenario == "expired" ? 91 : 80);
            if (scenario == "stopped")
                sessions.Raise(s => s.PlaybackStopped += null, new PlaybackStopEventArgs { Session = session, PlaySessionId = "p" });
            sessions.Raise(s => s.PlaybackProgress += null,
                new PlaybackProgressEventArgs { Session = session, PlaySessionId = "p", IsPaused = scenario == "paused" });
            _now = _now.AddSeconds(12);
            Assert.Equal(reserved, _allocator.ReservedMbps("friend"));
        }
        finally { await bridge.StopAsync(default); }
    }

    [Fact]
    public void SessionsShareRemainingCapacity_AndRequestsForOnePlayDoNotDoubleCount()
    {
        var first = _allocator.Allocate("friend", "play-1", 20, 30);
        var duplicate = _allocator.Allocate("friend", "play-1", 25, 30);
        var second = _allocator.Allocate("friend", "play-2", 20, 30);
        var third = _allocator.Allocate("friend", "play-3", 5, 30);

        Assert.Equal(20, first.CapMbps);
        Assert.Equal(20, duplicate.CapMbps);
        Assert.Equal(15, second.CapMbps);

        // Capacity is rebalanced rather than refusing the next play. The smaller
        // request is satisfied first and the remaining capacity is shared again.
        Assert.True(third.Accepted);
        Assert.Equal(5, third.CapMbps);
        Assert.Equal(29, _allocator.ReservedMbps("friend"));
        Assert.Equal(12, _allocator.Allocate("friend", "play-1", 20, 30).CapMbps);
        Assert.Equal(12, _allocator.Allocate("friend", "play-2", 20, 30).CapMbps);
        Assert.Equal(29, _allocator.ReservedMbps("friend"));
    }

    [Fact]
    public void UsedUpCapacity_RebalancesEverySessionInsteadOfRefusing()
    {
        Assert.Equal(30, _allocator.Allocate("friend", "play-1", 30, 30).CapMbps);
        Assert.Equal(15, _allocator.Allocate("friend", "play-2", 30, 30).CapMbps);
        Assert.Equal(10, _allocator.Allocate("friend", "play-3", 30, 30).CapMbps);

        Assert.Equal(10, _allocator.Allocate("friend", "play-1", 30, 30).CapMbps);
        Assert.Equal(10, _allocator.Allocate("friend", "play-2", 30, 30).CapMbps);
        Assert.Equal(30, _allocator.ReservedMbps("friend"));
    }

    [Fact]
    public void ANewPlayFromTheSameDevice_ReplacesItsEarlierReservation()
    {
        Assert.Equal(30, _allocator.Allocate("friend", "play-1", 30, 30, "user|device").CapMbps);
        Assert.Equal(30, _allocator.Allocate("friend", "play-2", 30, 30, "user|device").CapMbps);
        Assert.Equal(30, _allocator.ReservedMbps("friend"));

        Assert.Equal(15, _allocator.Allocate("friend", "play-3", 30, 30, "user|tv").CapMbps);
        Assert.Equal(30, _allocator.ReservedMbps("friend"));
    }

    [Fact]
    public void StopReleasesCapacity()
    {
        _allocator.Allocate("friend", "play-1", 20, 30);
        _allocator.Release("friend", "play-1");
        Assert.Equal(0, _allocator.ReservedMbps("friend"));
        Assert.True(_allocator.Allocate("friend", "play-2", 20, 30).Accepted);
    }

    [Fact]
    public void StopWithoutHandoffReleasesEveryReservationForThatPlay()
    {
        _allocator.Allocate("friend-a", "play-1", 10, 20);
        _allocator.Allocate("friend-b", "play-1", 10, 20);
        _allocator.Allocate("friend-b", "play-2", 5, 20);
        _allocator.ReleaseEverywhere("play-1");
        Assert.Equal(0, _allocator.ReservedMbps("friend-a"));
        Assert.Equal(5, _allocator.ReservedMbps("friend-b"));
    }

    [Fact]
    public void IdleReservationExpires()
    {
        _allocator.Allocate("friend", "play-1", 20, 30);
        _now = _now.AddSeconds(91);
        Assert.Equal(0, _allocator.ReservedMbps("friend"));
        Assert.Equal(20, _allocator.Allocate("friend", "play-2", 20, 30).CapMbps);
    }

    [Fact]
    public void UncappedOrSessionlessPlaybackIsNotRejected()
    {
        Assert.True(_allocator.Allocate("friend", null, 20, 30).Accepted);
        Assert.True(_allocator.Allocate("friend", "play", null, 30).Accepted);
        Assert.True(_allocator.Allocate("friend", "play", 20, null).Accepted);
    }

    [Fact]
    public void CapacityIsIsolatedByFriend()
    {
        _allocator.Allocate("friend-a", "play", 20, 20);
        Assert.Equal(20, _allocator.Allocate("friend-b", "other", 20, 20).CapMbps);
    }
}
