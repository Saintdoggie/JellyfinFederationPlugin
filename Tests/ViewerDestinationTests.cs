using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public class ViewerDestinationTests
{
    [Fact]
    public void LinkedReports_StayWithTheStreamThatActuallyOpened()
    {
        using var pins = new LinkedViewerPins();
        var id = Guid.NewGuid();
        var viewer = Guid.NewGuid();
        var play = new PeerViewerReport { Key = "one", ItemId = id, ViewerId = viewer.ToString(), Event = ViewerEvents.Start };
        Assert.False(pins.Accept("friend", play, "origin-a"));
        pins.Opened("friend", viewer, id, "origin-a");
        Assert.False(pins.Accept("other", play, "origin-a"));
        Assert.False(pins.Accept("friend", play, "origin-b"));
        Assert.True(pins.Accept("friend", play, "origin-a"));
        pins.Opened("friend", viewer, id, "origin-b");
        play.Event = ViewerEvents.Progress;
        Assert.False(pins.Accept("friend", play, "origin-b"));
        Assert.True(pins.Accept("friend", play, "origin-a"));
        play.ViewerId = null;
        play.Event = ViewerEvents.Stop;
        Assert.False(pins.Accept("friend", play, "origin-b"));
        Assert.True(pins.Accept("friend", play, "origin-a"));
        Assert.False(pins.Accept("friend", play, "origin-a"));
    }

    [Fact]
    public async Task ReportsFollowThePlayingDeviceAndHandoff_NotEveryOwnersDefaultCopy()
    {
        using var plugin = new RealPluginInstance();
        var factory = new Mock<IRemoteServerClientFactory>();
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var reports = System.Threading.Channels.Channel.CreateUnbounded<(string Host, PeerViewerReport Report)>();
        var remoteId = Guid.NewGuid(); // Two installations can even have the same native item id.
        foreach (var name in new[] { "first", "second", "third" })
        {
            var peer = new RemoteServer { Id = name, Name = name, Url = "https://" + name + ".example", ApiKey = FederationTokenAuth.GenerateToken(), Enabled = true };
            plugin.Configuration.RemoteServers.Add(peer);
            var http = new HttpClient(new Reports(reports.Writer)) { BaseAddress = new Uri(peer.Url) };
            factory.Setup(f => f.GetClient(name)).Returns(new RemoteServerClient(peer, NullLogger.Instance, http));
            cache.UpsertByProviderId("Movies", "Tmdb", "1", new BaseItemDto { Name = "Film" }, name, remoteId, plugin.Configuration.RemoteServers.Count, "Movie");
        }

        var entry = cache.GetEntryByKey("Movies/Tmdb:1")!;
        var movie = new Movie { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string> { ["FederationKey"] = entry.Key } };
        var sessions = new Mock<ISessionManager>();
        var session = new SessionInfo(sessions.Object, NullLogger.Instance) { Id = "local", DeviceId = "TV", UserId = Guid.NewGuid(), UserName = "Viewer" };
        var manager = new FederationLibraryManager(null!, NullLogger<FederationLibraryManager>.Instance, factory.Object, cache, null!, null!);
        var handoffs = new RemoteTranscodeHandoffs();
        var reporter = new FederationViewerReporter(sessions.Object, manager, handoffs, NullLogger<FederationViewerReporter>.Instance);
        var play = new PlaybackProgressEventArgs { Session = session, Item = movie, MediaSourceId = movie.Id.ToString("N"), PlaySessionId = "play" };
        async Task<string> Next()
        {
            var (host, report) = await reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            return host + ":" + report.Event;
        }
        await reporter.StartAsync(default);
        try
        {
            ViewerCopyBinding.Shared.Bind(session.UserId, session.DeviceId, movie.Id, SourceCandidateFactory.Key(entry.GetSourcesSnapshot()[1]), null);
            sessions.Raise(s => s.PlaybackStart += null, play);
            Assert.Equal("second:start", await Next());
            handoffs.Record("play", "third");
            sessions.Raise(s => s.PlaybackProgress += null, play);
            Assert.Equal("second:stop", await Next());
            Assert.Equal("third:start", await Next());
            sessions.Raise(s => s.PlaybackStopped += null, new PlaybackStopEventArgs { Session = session, Item = movie, PlaySessionId = "play" });
            Assert.Equal("third:stop", await Next());
            // Neither an unknown version nor an ambiguous default should be announced.
            play.PlaySessionId = "next";
            play.MediaSourceId = Guid.NewGuid().ToString("N");
            sessions.Raise(s => s.PlaybackStart += null, play);
            ViewerCopyBinding.Shared.Forget(session.UserId, session.DeviceId, movie.Id);
            play.MediaSourceId = movie.Id.ToString("N");
            sessions.Raise(s => s.PlaybackStart += null, play);
            play.MediaSourceId = FederationMediaSourceProvider.BuildSourceId(entry.GetSourcesSnapshot()[1]);
            sessions.Raise(s => s.PlaybackStart += null, play);
            Assert.Equal("second:start", await Next());
            // Without a smart device binding the signed static path still proves
            // which file is playing, even if another server now ranks first.
            movie.Path = manager.BuildStaticPath(entry, entry.GetSourcesSnapshot()[2]);
            play.PlaySessionId = "static";
            play.MediaSourceId = movie.Id.ToString("N");
            sessions.Raise(s => s.PlaybackStart += null, play);
            Assert.Equal("third:start", await Next());

            // Only a grant identifies this encoding. If its row is edited in
            // place, neither progress nor the previous stop belongs to the new peer.
            var owner = plugin.Configuration.RemoteServers[0];
            play.PlaySessionId = "version";
            play.MediaSourceId = Guid.NewGuid().ToString("N");
            PeerPlaybackGrants.RecordDirect(session.UserId, movie.Id, play.MediaSourceId,
                PeerPlaybackGrants.Issuer.Capture(owner), remoteId, "version-token");
            sessions.Raise(s => s.PlaybackStart += null, play);
            Assert.Equal("first:start", await Next());
            owner.ApiKey = FederationTokenAuth.GenerateToken();
            play.IsPaused = true;
            sessions.Raise(s => s.PlaybackProgress += null, play);
            sessions.Raise(s => s.PlaybackStopped += null, new PlaybackStopEventArgs { Session = session, Item = movie, PlaySessionId = play.PlaySessionId });
            play.PlaySessionId = "control";
            play.MediaSourceId = FederationMediaSourceProvider.BuildSourceId(entry.GetSourcesSnapshot()[1]);
            sessions.Raise(s => s.PlaybackStart += null, play);
            Assert.Equal("second:start", await Next());
        }
        finally
        {
            ViewerCopyBinding.Shared.Forget(session.UserId, session.DeviceId, movie.Id);
            await reporter.StopAsync(default);
        }
    }

    [Theory]
    [InlineData(false, "in-place")]
    [InlineData(false, "during-progress")]
    [InlineData(true, "replace")]
    [InlineData(false, "stop-first")]
    [InlineData(false, "disabled-stop")]
    [InlineData(false, "missing-owner")]
    [InlineData(true, "missing-source")]
    public async Task ReusedRowCannotInheritPlaybackFromProgressOrStop(bool handoff, string change)
    {
        using var plugin = new RealPluginInstance();
        var reports = System.Threading.Channels.Channel.CreateUnbounded<(string Host, PeerViewerReport Report)>();
        var factory = new Mock<IRemoteServerClientFactory>();
        var owner = new RemoteServer { Id = "owner", Url = "https://original.example", ApiKey = FederationTokenAuth.GenerateToken(), Enabled = true };
        plugin.Configuration.RemoteServers.Add(owner);
        // Use a current client for each pairing. A stale client would mask a misdirected report.
        void Connect(RemoteServer peer)
        {
            var http = new HttpClient(new Reports(reports.Writer)) { BaseAddress = new Uri(peer.Url) };
            factory.Setup(f => f.GetClient(peer.Id)).Returns(new RemoteServerClient(peer, NullLogger.Instance, http));
        }

        Connect(owner);
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var remoteId = Guid.NewGuid();
        void AddSource() => cache.UpsertByProviderId("Movies", "Tmdb", "1", new BaseItemDto { Name = "Film" }, owner.Id, remoteId, 1, "Movie");
        AddSource();
        var entry = cache.GetEntryByKey("Movies/Tmdb:1")!;
        var movie = new Movie { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string> { ["FederationKey"] = entry.Key } };
        var sessions = new Mock<ISessionManager>();
        var session = new SessionInfo(sessions.Object, NullLogger.Instance) { Id = "local", DeviceId = "TV", UserId = Guid.NewGuid(), UserName = "Viewer" };
        var manager = new FederationLibraryManager(null!, NullLogger<FederationLibraryManager>.Instance, factory.Object, cache, null!, null!);
        var handoffs = new RemoteTranscodeHandoffs();
        var reporter = new FederationViewerReporter(sessions.Object, manager, handoffs, NullLogger<FederationViewerReporter>.Instance);
        var play = new PlaybackProgressEventArgs
        {
            Session = session, Item = movie, PlaySessionId = change == "stop-first" ? null : "old",
            MediaSourceId = handoff ? "conversion" : FederationMediaSourceProvider.BuildSourceId(entry.GetSourcesSnapshot()[0])
        };
        if (handoff) handoffs.Record(play.PlaySessionId, owner.Id);
        void Progress(long ticks)
        {
            play.IsPaused = !play.IsPaused;
            play.PlaybackPositionTicks = ticks;
            sessions.Raise(s => s.PlaybackProgress += null, play);
        }

        void Stop() => sessions.Raise(s => s.PlaybackStopped += null, new PlaybackStopEventArgs
        {
            Session = session, Item = movie, PlaySessionId = play.PlaySessionId, PlaybackPositionTicks = 900
        });

        async Task Expect(string host, string kind, long? ticks)
        {
            var (destination, report) = await reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(host, destination);
            Assert.Equal(kind, report.Event);
            Assert.Equal(FederationViewerReporter.ReportKey(session.Id, play.PlaySessionId), report.Key);
            Assert.Equal(ticks, report.PositionTicks);
            if (kind == ViewerEvents.Stop) return;
            Assert.Equal(session.UserName, report.ViewerName);
            Assert.Equal(session.DeviceId, report.DeviceId);
            Assert.Equal(play.PlaySessionId, report.PlaySessionId);
        }

        await reporter.StartAsync(default);
        try
        {
            sessions.Raise(s => s.PlaybackStart += null, play);
            await Expect("original", ViewerEvents.Start, null);
            Progress(100);
            await Expect("original", ViewerEvents.Progress, 100);
            if (change == "disabled-stop")
            {
                plugin.Configuration.ShareViewersWithFriends = false;
                Stop();
                plugin.Configuration.ShareViewersWithFriends = true;
                Progress(150);
                // Flush before replacing the peer, which would mask a queued leak.
                play.PlaySessionId = "control";
                sessions.Raise(s => s.PlaybackStart += null, play);
                await Expect("original", ViewerEvents.Start, 150);
            }

            if (change == "missing-owner")
            {
                plugin.Configuration.RemoteServers.Clear();
                Progress(200);
            }

            void Replace()
            {
                if (change is not ("in-place" or "during-progress")) owner = new RemoteServer { Id = owner.Id, Enabled = true };
                owner.ApiKey = FederationTokenAuth.GenerateToken();
                owner.Url = "https://replacement.example";
                plugin.Configuration.RemoteServers = [owner];
                Connect(owner);
            }

            if (change == "during-progress")
            {
                // Edit the mutable row while checking whether progress is due.
                reporter.UtcNow = () => { Replace(); return DateTime.UtcNow; };
                Progress(225);
                reporter.UtcNow = () => DateTime.UtcNow;
            }
            else
            {
                Replace();
            }

            if (change == "missing-source")
            {
                entry.RemoveSources(owner.Id, [remoteId]);
                Progress(250);
                AddSource();
            }

            if (change != "stop-first")
            {
                Progress(300);
                Progress(400);
                Progress(500);
            }

            Stop();
            Progress(600); // A late event must not reopen the stopped play either.
            owner.Privacy.ViewerReports = ViewerReporting.Off;
            sessions.Raise(s => s.PlaybackStart += null, play);
            owner.Privacy.ViewerReports = ViewerReporting.Named;
            Progress(650); // A denied start is not permission to report later.
            Stop();

            // An ordered, valid start flushes any unexpected reports ahead of it.
            // Clients without a play id reuse the report key on a fresh start.
            if (play.PlaySessionId != null) play.PlaySessionId = "new";
            play.PlaybackPositionTicks = 0;
            if (handoff) handoffs.Record(play.PlaySessionId, owner.Id);
            sessions.Raise(s => s.PlaybackStart += null, play);
            await Expect("replacement", ViewerEvents.Start, 0);
            Progress(700);
            await Expect("replacement", ViewerEvents.Progress, 700);
            Stop();
            await Expect("replacement", ViewerEvents.Stop, 900);
        }
        finally
        {
            await reporter.StopAsync(default);
        }
    }

    private sealed class LateResponse(TaskCompletionSource sent, Task release) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            sent.TrySetResult();
            await release.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewOwnerReceivesStartsAfterPriorLookupFailureOrLateNotFound(bool acquisitionFailure)
    {
        using var plugin = new RealPluginInstance();
        var reports = System.Threading.Channels.Channel.CreateUnbounded<(string Host, PeerViewerReport Report)>();
        var factory = new Mock<IRemoteServerClientFactory>();
        var owner = new RemoteServer { Id = "owner", Url = "https://original.example", ApiKey = FederationTokenAuth.GenerateToken(), Enabled = true };
        plugin.Configuration.RemoteServers.Add(owner);
        // Use a current client for each pairing. A stale client would mask a misdirected report.
        void Connect(RemoteServer peer)
        {
            var http = new HttpClient(new Reports(reports.Writer)) { BaseAddress = new Uri(peer.Url) };
            factory.Setup(f => f.GetClient(peer.Id)).Returns(new RemoteServerClient(peer, NullLogger.Instance, http));
        }

        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var entry = cache.UpsertByProviderId("Movies", "Tmdb", "1", new BaseItemDto { Name = "Film" }, owner.Id, Guid.NewGuid(), 1, "Movie");
        var movie = new Movie { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string> { ["FederationKey"] = entry.Key } };
        var sessions = new Mock<ISessionManager>();
        var session = new SessionInfo(sessions.Object, NullLogger.Instance) { Id = "local", DeviceId = "TV", UserId = Guid.NewGuid(), UserName = "Viewer" };
        var manager = new FederationLibraryManager(null!, NullLogger<FederationLibraryManager>.Instance, factory.Object, cache, null!, null!);
        var handoffs = new RemoteTranscodeHandoffs();
        var reporter = new FederationViewerReporter(sessions.Object, manager, handoffs, NullLogger<FederationViewerReporter>.Instance);
        var play = new PlaybackProgressEventArgs
        {
            Session = session, Item = movie, PlaySessionId = "first",
            MediaSourceId = FederationMediaSourceProvider.BuildSourceId(entry.GetSourcesSnapshot()[0])
        };

        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new LateResponse(sent, release.Task)) { BaseAddress = new Uri(owner.Url) };
        using var client = new RemoteServerClient(owner, NullLogger.Instance, http);
        factory.Setup(f => f.GetClient(owner.Id)).Returns(() =>
        {
            if (!acquisitionFailure) return client;
            sent.TrySetResult();
            throw new InvalidOperationException("Concurrent snapshot change");
        });
        await reporter.StartAsync(default);
        try
        {
            sessions.Raise(s => s.PlaybackStart += null, play);
            await sent.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var newOwner = new RemoteServer { Id = owner.Id, Url = "https://replacement.example", ApiKey = FederationTokenAuth.GenerateToken(), Enabled = true };
            plugin.Configuration.RemoteServers = [newOwner];
            Connect(newOwner);
            play.PlaySessionId = "new";
            sessions.Raise(s => s.PlaybackStart += null, play);
            release.TrySetResult();
            var next = await reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("replacement", next.Host);
            Assert.Equal(ViewerEvents.Start, next.Report.Event);
        }
        finally { await reporter.StopAsync(default); }
    }

    private sealed class Reports(System.Threading.Channels.ChannelWriter<(string, PeerViewerReport)> writer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var report = JsonSerializer.Deserialize<PeerViewerReport>(await request.Content!.ReadAsStringAsync(cancellationToken), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            writer.TryWrite((request.RequestUri!.Host.Split('.')[0], report!));
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }
}
