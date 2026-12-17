using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Api;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public class BorrowedViewerTests
{
    private static RemoteServer Friend(string id) => new()
    {
        Id = id, FederationId = Guid.NewGuid().ToString("N"), Name = id, Url = $"https://{id}.example",
        ApiKey = FederationTokenAuth.GenerateToken(), IssuedApiKey = FederationTokenAuth.GenerateToken(), Enabled = true
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BorrowedPlayback_OnlySendsAnOpaqueReceiptToTheAuthenticatedLender(bool failFirstLookup)
    {
        using var plugin = new RealPluginInstance();
        var link = Friend("lender");
        link.Linked = true;
        link.LinkKey = FederationTokenAuth.GenerateToken();
        link.IssuedLinkKey = FederationTokenAuth.GenerateToken();
        var owner = Friend("owner");
        owner.ViaLinkedServerId = link.Id;
        owner.IssuedApiKey = string.Empty;
        plugin.Configuration.RemoteServers.AddRange([link, owner]);
        var messages = Channel.CreateUnbounded<(Uri Url, string? Link, string Body)>();
        var clients = new Mock<IRemoteServerClientFactory>();
        foreach (var peer in plugin.Configuration.RemoteServers)
        {
            var http = new HttpClient(new Capture(messages.Writer)) { BaseAddress = new Uri(peer.Url) };
            var client = new RemoteServerClient(peer, NullLogger.Instance, http);
            if (failFirstLookup && peer == link)
                clients.SetupSequence(c => c.GetClient(peer.Id)).Throws(new InvalidOperationException("Changed pairing"))
                    .Returns(client).Returns(client).Returns(client);
            else clients.Setup(c => c.GetClient(peer.Id)).Returns(client);
        }

        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var item = Guid.NewGuid();
        cache.UpsertByProviderId("Movies", "Tmdb", "1", new BaseItemDto { Name = "Film" }, owner.Id, item, 1, "Movie");
        var movie = new Movie { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string> { ["FederationKey"] = "Movies/Tmdb:1" } };
        var sessions = new Mock<ISessionManager>();
        var session = new SessionInfo(sessions.Object, NullLogger.Instance) { Id = "private-session", UserId = Guid.NewGuid(), UserName = "private-user", DeviceId = "private-device" };
        var manager = new FederationLibraryManager(null!, NullLogger<FederationLibraryManager>.Instance, clients.Object, cache, null!, null!);
        var reporter = new FederationViewerReporter(sessions.Object, manager, new RemoteTranscodeHandoffs(), NullLogger<FederationViewerReporter>.Instance);
        var play = new PlaybackProgressEventArgs { Session = session, Item = movie, MediaSourceId = movie.Id.ToString("N"), PlaySessionId = "private-play" };
        var token = FederationTokenAuth.GenerateToken();
        await reporter.StartAsync(default);
        try
        {
            sessions.Raise(s => s.PlaybackStart += null, play); // no grant
            var linkKey = link.LinkKey;
            PeerPlaybackGrants.RecordDirect(session.UserId, movie.Id, play.MediaSourceId,
                PeerPlaybackGrants.Issuer.Capture(owner), item, "previous-token");
            link.LinkKey = FederationTokenAuth.GenerateToken();
            Assert.Null(PeerPlaybackGrants.FindDirect(session.UserId, movie.Id, play.MediaSourceId));
            link.LinkKey = linkKey;
            var issuer = PeerPlaybackGrants.Issuer.Capture(owner);
            PeerPlaybackGrants.RecordDirect(session.UserId, movie.Id, play.MediaSourceId, issuer, Guid.NewGuid(), token);
            sessions.Raise(s => s.PlaybackStart += null, play); // wrong file
            PeerPlaybackGrants.RecordDirect(session.UserId, movie.Id, play.MediaSourceId, issuer, item, token, Guid.NewGuid().ToString("N"));
            sessions.Raise(s => s.PlaybackStart += null, play); // another edition of the same item
            PeerPlaybackGrants.RecordDirect(session.UserId, movie.Id, play.MediaSourceId, issuer, item, token);
            plugin.Configuration.ShareViewersWithFriends = false;
            sessions.Raise(s => s.PlaybackStart += null, play);
            plugin.Configuration.ShareViewersWithFriends = true;
            sessions.Raise(s => s.PlaybackStart += null, play);
            // Two simultaneous players reuse one viewer/item grant. C shows one
            // anonymous card and must not consume the receipt on the first stop.
            var other = new SessionInfo(sessions.Object, NullLogger.Instance) { Id = "private-other", UserId = session.UserId, DeviceId = "private-second" };
            var second = new PlaybackProgressEventArgs { Session = other, Item = movie, MediaSourceId = play.MediaSourceId, PlaySessionId = "private-overlap" };
            sessions.Raise(s => s.PlaybackStart += null, second);
            sessions.Raise(s => s.PlaybackStopped += null, new PlaybackStopEventArgs { Session = session, Item = movie, PlaySessionId = play.PlaySessionId });
            second.IsPaused = true;
            sessions.Raise(s => s.PlaybackProgress += null, second);
            sessions.Raise(s => s.PlaybackStopped += null, new PlaybackStopEventArgs { Session = other, Item = movie, PlaySessionId = second.PlaySessionId });
            // Losing one delivery during reconfiguration must not stop the queue.
            foreach (var stopped in failFirstLookup ? new[] { false, false, true } : new[] { false, false, false, true })
            {
                var (url, key, body) = await messages.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
                Assert.Equal(link.Url + "/Plugins/Federation/Peer/Linked/BorrowedViewer", url.AbsoluteUri);
                Assert.Equal(link.LinkKey, key);
                Assert.DoesNotContain("private-", body);
                Assert.DoesNotContain(token, body);
                Assert.DoesNotContain(owner.ApiKey, body);
                Assert.DoesNotContain(session.UserId.ToString("N"), body);
                using var json = JsonDocument.Parse(body);
                Assert.Equal(3, json.RootElement.GetPropertyCount());
                Assert.Equal(stopped, json.RootElement.GetProperty("Stopped").GetBoolean());
            }
        }
        finally
        {
            PeerPlaybackGrants.ForgetDirect(session.UserId, movie.Id, play.MediaSourceId);
            await reporter.StopAsync(default);
        }
    }

    private static FederationController Controller(RemoteServer caller)
    {
        var controller = (FederationController)RuntimeHelpers.GetUninitializedObject(typeof(FederationController));
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        controller.Request.Headers[FederationTokenAuth.Header] = caller.IssuedApiKey;
        return controller;
    }

    private static void Set(FederationController controller, string field, object value)
        => typeof(FederationController).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(controller, value);

    [Fact]
    public async Task Lender_RequiresBothKeysAndTheExactCurrentDirectFriend()
    {
        using var plugin = new RealPluginInstance();
        var borrower = Friend("borrower");
        borrower.Linked = true;
        borrower.LinkKey = FederationTokenAuth.GenerateToken();
        borrower.IssuedLinkKey = FederationTokenAuth.GenerateToken();
        var owner = Friend("owner");
        plugin.Configuration.RemoteServers.AddRange([borrower, owner]);
        var controller = Controller(borrower);
        var messages = Channel.CreateUnbounded<(Uri Url, string? Link, string Body)>();
        var clients = new Mock<IRemoteServerClientFactory>();
        var http = new HttpClient(new Capture(messages.Writer)) { BaseAddress = new Uri(owner.Url) };
        clients.Setup(c => c.GetClient(owner)).Returns(new RemoteServerClient(owner, NullLogger.Instance, http));
        Set(controller, "_clientFactory", clients.Object);
        var proof = BorrowedViewer.Proof("grant", Guid.NewGuid(), Guid.NewGuid());
        var message = new LinkedViewerPulse(BorrowedViewer.Owner(owner, proof), proof, false);
        Assert.IsType<UnauthorizedResult>(await controller.LinkedBorrowedViewer(message, default));
        controller.Request.Headers[RemoteServerClient.OwnerKeyHeader] = borrower.IssuedLinkKey;
        Assert.IsType<NoContentResult>(await controller.LinkedBorrowedViewer(message, default));
        Assert.True(messages.Reader.TryRead(out var sent));
        Assert.Equal(owner.Url + "/Plugins/Federation/Peer/BorrowedViewer", sent.Url.AbsoluteUri);
        Assert.Null(sent.Link);
        using var json = JsonDocument.Parse(sent.Body);
        Assert.Equal(2, json.RootElement.GetPropertyCount());
        Assert.Equal(proof, json.RootElement.GetProperty("proof").GetString());
        owner.ViaLinkedServerId = borrower.Id;
        await controller.LinkedBorrowedViewer(message, default);
        owner.ViaLinkedServerId = string.Empty;
        owner.ApiKey = FederationTokenAuth.GenerateToken();
        await controller.LinkedBorrowedViewer(message, default);
        Assert.False(messages.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Owner_RequiresTheActualOriginalAndOnlyCreatesAUserlessAnonymousCard()
    {
        using var plugin = new RealPluginInstance();
        var lender = Friend("lender");
        var other = Friend("other");
        plugin.Configuration.RemoteServers.AddRange([lender, other]);
        var movie = new Movie { Id = Guid.NewGuid() };
        var user = Guid.NewGuid();
        using var tokens = new FederationPlaybackTokenService(null);
        var token = tokens.Issue(movie.Id.ToString("N"), lender.FederationId, FederationTokenPurpose.Playback, user.ToString("N"));
        var pulse = new BorrowedViewerPulse(BorrowedViewer.Proof(token, movie.Id, user), false);
        var library = new Mock<ILibraryManager>();
        library.Setup(l => l.GetItemById(movie.Id)).Returns(movie);
        var sessions = new Mock<ISessionManager>();
        var anonymous = new SessionInfo(sessions.Object, NullLogger.Instance) { Id = "local-card" };
        sessions.SetReturnsDefault(Task.FromResult(anonymous));
        var service = new FederationRemoteViewerService(sessions.Object, library.Object, new FederationPeerAccessService(library.Object), NullLogger<FederationRemoteViewerService>.Instance);
        var controller = Controller(lender);
        Set(controller, "_remoteViewers", service);
        async Task Open(int status, string method = "GET")
        {
            var feature = new Mock<IHttpResponseFeature>();
            feature.SetupGet(r => r.StatusCode).Returns(status);
            feature.SetupGet(r => r.Headers).Returns(new HeaderDictionary { ContentLength = 100 });
            Func<Task>? start = null;
            feature.Setup(r => r.OnStarting(It.IsAny<Func<object, Task>>(), It.IsAny<object>()))
                .Callback<Func<object, Task>, object>((run, state) => start = () => run(state));
            controller.HttpContext.Features.Set(feature.Object);
            controller.Request.Method = method;
            controller.ObserveBorrowedOriginal(lender, movie.Id, token, user.ToString("N"), false, null, null);
            if (start != null) await start();
        }

        await Open(403);
        await Open(200, "HEAD");
        await controller.PeerBorrowedViewer(pulse);
        Assert.Empty(service.Current());
        await Open(206);
        controller.Request.Headers[FederationTokenAuth.Header] = other.IssuedApiKey;
        await controller.PeerBorrowedViewer(pulse);
        controller.Request.Headers[FederationTokenAuth.Header] = lender.IssuedApiKey;
        await controller.PeerBorrowedViewer(pulse with { Proof = BorrowedViewer.Proof(token, movie.Id, Guid.NewGuid()) });
        plugin.Configuration.ShowFriendsViewers = false;
        await controller.PeerBorrowedViewer(pulse);
        plugin.Configuration.ShowFriendsViewers = true;
        await Open(206);
        lender.ExcludedItemIds.Add(movie.Id.ToString("N"));
        await controller.PeerBorrowedViewer(pulse);
        Assert.Empty(service.Current());
        lender.ExcludedItemIds.Clear();
        await Open(206);
        lender.RemoteUserAccessRules.Add(new RemoteUserAccessRule { RemoteUserId = user.ToString(), Mode = RemoteUserAccessMode.Blocked });
        await controller.PeerBorrowedViewer(pulse);
        Assert.Empty(service.Current());
        lender.RemoteUserAccessRules.Clear();
        await Open(206);
        await controller.PeerBorrowedViewer(pulse);
        await controller.PeerBorrowedViewer(pulse);
        var card = Assert.Single(service.Current());
        Assert.Equal(movie.Id, card.ItemId);
        Assert.Equal("Anonymous viewer", card.Viewer);
        Assert.NotEqual(lender.Name, card.Friend);
        Assert.Equal(Guid.Empty, anonymous.UserId);
        var login = Assert.Single(sessions.Invocations, i => i.Method.Name == nameof(ISessionManager.LogSessionActivity));
        Assert.Null(login.Arguments[5]);
        Assert.StartsWith(FederationRemoteViewerService.DeviceIdPrefix, (string)login.Arguments[2]);
        Assert.Equal("0.0.0.0", login.Arguments[4]);
        Assert.Single(sessions.Invocations, i => i.Method.Name == nameof(ISessionManager.OnPlaybackStart));
        Assert.Single(sessions.Invocations, i => i.Method.Name == nameof(ISessionManager.OnPlaybackProgress));
        await controller.PeerBorrowedViewer(pulse with { Stopped = true });
        await controller.PeerBorrowedViewer(pulse);
        Assert.Empty(service.Current());
        sessions.Verify(s => s.ReportSessionEnded(anonymous.Id), Times.Once);
    }

    private sealed class Capture(ChannelWriter<(Uri, string?, string)> writer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var owner = request.Headers.TryGetValues(RemoteServerClient.OwnerKeyHeader, out var values) ? string.Join("", values) : null;
            writer.TryWrite((request.RequestUri!, owner, await request.Content!.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }
}
