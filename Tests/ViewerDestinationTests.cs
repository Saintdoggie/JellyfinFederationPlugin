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
        var reports = System.Threading.Channels.Channel.CreateUnbounded<string>();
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
        async Task<string> Next() => await reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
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
        }
        finally
        {
            ViewerCopyBinding.Shared.Forget(session.UserId, session.DeviceId, movie.Id);
            await reporter.StopAsync(default);
        }
    }

    private sealed class Reports(System.Threading.Channels.ChannelWriter<string> writer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var report = JsonSerializer.Deserialize<PeerViewerReport>(await request.Content!.ReadAsStringAsync(cancellationToken), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            writer.TryWrite(request.RequestUri!.Host.Split('.')[0] + ":" + report!.Event);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }
}
