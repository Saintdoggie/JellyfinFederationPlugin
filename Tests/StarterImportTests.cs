using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Authorization;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class StarterImportTests
{
    private sealed class TvPeer : HttpMessageHandler
    {
        internal Guid Series = Guid.NewGuid(), Season = Guid.NewGuid(), Pilot = Guid.NewGuid(), Later = Guid.NewGuid();
        internal readonly List<Guid> Details = new();
        internal Action? Checking;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            Task<HttpResponseMessage> Reply(object body) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(body, options: System.Text.Json.JsonSerializerOptions.Default)
            });
            if (!uri.AbsolutePath.EndsWith("/Peer/Items", StringComparison.Ordinal)) return Reply(new { });
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
            var show = query["mediaType"].ToString() == "Series";
            if (query.ContainsKey("index"))
            {
                Checking?.Invoke();
                var all = show ? new[] { Series } : new[] { Later, Pilot };
                int cursor = query.TryGetValue("cursor", out var raw) && int.TryParse(raw, out var offset) ? offset : 0;
                var page = all.Skip(cursor).Take(int.Parse(query["limit"].ToString())).ToArray();
                return Reply(new { Items = page.Select(id => new[] { id.ToString("N"), "hash" }),
                    HasMore = cursor + page.Length < all.Length, NextCursor = cursor + page.Length });
            }
            var ids = query["ids"].ToString().Split(',').Select(Guid.Parse).ToArray();
            Details.AddRange(ids);
            return Reply(new { Items = ids.Select(id => new
            {
                Id = id, Type = show ? "Series" : "Episode", Name = id == Pilot ? "Pilot" : "Other",
                SeriesId = show ? (Guid?)null : Series, SeasonId = show ? (Guid?)null : Season,
                ParentIndexNumber = 1, IndexNumber = id == Pilot ? 1 : 2
            }), HasMore = false });
        }
    }

    [Fact]
    public async Task ActiveImportPromotesExactPilotOnceAndKeepsOwnerIndexOrder()
    {
        using var plugin = new RealPluginInstance();
        var dir = System.IO.Directory.CreateTempSubdirectory("fed-starter-");
        try
        {
            using var peer = new TvPeer();
            using var http = new HttpClient(peer) { BaseAddress = new Uri("http://friend.invalid") };
            var server = new RemoteServer { Id = "friend", Url = http.BaseAddress.ToString(), Name = "Friend",
                ApiKey = FederationTokenAuth.GenerateToken(), WanCapMode = WanCapMode.Off };
            var mapping = new LibraryMapping { LocalLibraryName = "TV", MediaType = "Series" };
            mapping.RemoteLibrarySources.Add(new() { ServerId = server.Id, RemoteLibraryId = "shows" });
            plugin.Configuration.RemoteServers.Add(server);
            plugin.Configuration.LibraryMappings.Add(mapping);
            var clients = new Mock<IRemoteServerClientFactory>();
            clients.Setup(f => f.GetClient(server)).Returns(new RemoteServerClient(server, NullLogger.Instance, http));
            var library = new Mock<ILibraryManager>();
            var root = new Mock<Folder>();
            root.SetupGet(r => r.Children).Returns(Array.Empty<BaseItem>());
            library.Setup(l => l.GetUserRootFolder()).Returns(root.Object);
            var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
            cache.Initialize(System.IO.Path.Combine(dir.FullName, "cache.json"));
            var monitor = new WanBandwidthMonitor(NullLogger<WanBandwidthMonitor>.Instance, clients.Object);
            var manager = new FederationLibraryManager(library.Object, NullLogger<FederationLibraryManager>.Instance,
                clients.Object, cache, monitor, Mock.Of<IMediaStreamRepository>());
            var persistence = new FederationItemPersistenceService(library.Object,
                NullLogger<FederationItemPersistenceService>.Instance, manager, Mock.Of<IItemPersistenceService>());
            var sync = new FederationSyncService(NullLogger<FederationSyncService>.Instance, manager, clients.Object,
                cache, persistence, monitor, Mock.Of<IServiceProvider>(), new ExternalCatalogRegistry([])) { RetryDelays = [] };
            var pick = new StarterSelection(server.Id, "shows", "TV", peer.Series, peer.Pilot);
            var accepted = false;
            peer.Checking = () => accepted = sync.QueueStarter(pick, default);
            // No real destination folder. Exercise the indexed import, checkpoint
            // and ancestry independently of the final Jellyfin database write.
            await sync.SyncServerAsync(server.Id);
            Assert.True(accepted);
            Assert.Equal(new[] { peer.Series, peer.Pilot, peer.Later }, peer.Details);
            var index = cache.GetSyncIndex("TV|friend|shows|Episode")!;
            Assert.Equal(new[] { peer.Later, peer.Pilot }, index.Items.Keys);
            Assert.Equal(peer.Series, index.Items[peer.Pilot].Series);
            Assert.Equal(peer.Season, index.Items[peer.Pilot].Season);
            Assert.True(cache.HoldsRemoteItem("TV", server.Id, peer.Season));
            Assert.True(System.IO.File.Exists(cache.CacheFilePath));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void OnlySavedEnabledDirectSeriesMappingsCanSchedule()
    {
        using var plugin = new RealPluginInstance();
        var server = new RemoteServer { Id = "friend", ApiKey = FederationTokenAuth.GenerateToken() };
        var map = new LibraryMapping { LocalLibraryName = "TV", MediaType = "Series" };
        map.RemoteLibrarySources.Add(new() { ServerId = server.Id, RemoteLibraryId = "shows" });
        plugin.Configuration.RemoteServers.Add(server);
        Assert.Null(StarterSelection.Resolve(server.Id, "shows", "TV"));
        plugin.Configuration.LibraryMappings.Add(map);
        Assert.Same(server, StarterSelection.Resolve(server.Id, "shows", "TV"));
        Assert.Null(StarterSelection.Resolve(server.Id, "wrong", "TV"));
        Assert.Null(StarterSelection.Resolve(server.Id, "shows", "wrong"));
        server.Enabled = false;
        Assert.Null(StarterSelection.Resolve(server.Id, "shows", "TV"));
        server.Enabled = true;
        map.Enabled = false;
        Assert.Null(StarterSelection.Resolve(server.Id, "shows", "TV"));
    }

    [Fact]
    public void SelectionRequiresExactSeriesAndSkipsSpecialsAndUnnumberedRows()
    {
        var series = Guid.NewGuid();
        BaseItemDto Row(int season, int? number, Guid? show = null) => new()
        {
            Type = BaseItemKind.Episode, Id = Guid.NewGuid(), SeriesId = show ?? series,
            ParentIndexNumber = season, IndexNumber = number
        };
        var bad = new[] { Row(0, 1), Row(1, null), Row(1, 1, Guid.NewGuid()), Row(1, 0) };
        Assert.Null(StarterSelection.FirstEpisode(bad, series));
        var first = Row(1, 2);
        Assert.Same(first, StarterSelection.FirstEpisode(bad.Concat(new[] { Row(2, 1), Row(1, 3), first }), series));
    }

    [Fact]
    public void PriorityMovesOnlyUnissuedWorkAndNeverDuplicatesAnEpisode()
    {
        var ids = Enumerable.Range(0, 100000).Select(_ => Guid.NewGuid()).ToArray();
        var pending = ids.ToList();
        Assert.False(StarterSelection.Promote(pending, 400, ids[399]));
        Assert.False(StarterSelection.Promote(pending, 400, Guid.NewGuid()));
        Assert.True(StarterSelection.Promote(pending, 400, ids[^1]));
        Assert.False(StarterSelection.Promote(pending, 400, ids[^1]));
        Assert.Equal(ids.Take(400), pending.Take(400));
        Assert.Equal(ids[^1], pending[400]);
        Assert.Equal(ids.Skip(400).SkipLast(1), pending.Skip(401));
        Assert.False(StarterSelection.Promote(pending, pending.Count, ids[0]));
    }

    [Theory]
    [InlineData(nameof(StarterImportController.Series))]
    [InlineData(nameof(StarterImportController.Prioritize))]
    public void BothActionsRequireAdministrator(string action)
    {
        var method = typeof(StarterImportController).GetMethod(action)!;
        Assert.Equal("RequiresElevation", method.GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        Assert.Null(method.GetCustomAttribute<AllowAnonymousAttribute>());
    }
}
