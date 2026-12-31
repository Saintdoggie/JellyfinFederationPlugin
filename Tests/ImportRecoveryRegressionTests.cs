using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public partial class FederationSyncServiceTests
{
    [Collection("PluginInstance")]
    public sealed class ImportRecoveryRegressionTests
    {
        [Theory]
        [InlineData("unchanged")]
        [InlineData("episode")]
        [InlineData("series")]
        [InlineData("filter")]
        public async Task StarterSurvivesLostPeerAndRestartAndRechecksChanges(string change)
        {
            using var plugin = new RealPluginInstance();
            var dir = Directory.CreateTempSubdirectory("fed-starter-");
            try
            {
                var path = Path.Combine(dir.FullName, "catalog.json");
                var peer = new IndexedPeerHandler { FailIdsAfter = 2 };
                var other = peer.Add("Series", "Other");
                var show = peer.Add("Series", "Selected");
                var season = Guid.NewGuid();
                var missing = peer.Add("Episode", "Other pilot", other, Guid.NewGuid());
                var pilot = peer.Add("Episode", "Selected pilot", show, season);
                var (sync, cache, mapping, _, server) = CreateMovieSync(peer);
                mapping.MediaType = "Series";
                var config = plugin.Configuration;
                config.RemoteServers.Add(server);
                config.LibraryMappings.Add(mapping);
                cache.Initialize(path);
                await cache.SaveAsync();
                sync.IdsBatchSize = 1;
                sync.RetryDelays = [];
                var selection = new StarterSelection(server.Id, mapping.RemoteLibrarySources.Single().RemoteLibraryId,
                    mapping.LocalLibraryName, show, pilot);
                peer.OnIndexRequest = () =>
                {
                    Assert.True(sync.QueueStarter(selection, CancellationToken.None));
                    Assert.True(sync.QueueStarter(selection, CancellationToken.None));
                    Assert.False(sync.QueueStarter(selection with { Series = other, Episode = missing }, CancellationToken.None));
                    return Task.CompletedTask;
                };

                var interrupted = await RunWithStatusAsync(sync, mapping, config);
                Assert.Equal(FederationSyncStatus.Failed, interrupted.State);
                Assert.Equal(new[] { show, pilot }, peer.Fetched);
                Assert.Equal(2, interrupted.Checkpointed);
                // The next ordinary checkpoint can reuse (or lose) its sidecar.
                // Published entries must already be present in the base JSON.
                Assert.False(File.Exists(path + ".progress"));
                var pilotKey = cache.TryGetLocalKeyForRemoteItem(server.Id, pilot);
                Assert.NotNull(pilotKey);

                // No final save. A fresh cache must recover through the early checkpoint alone.
                var (retry, loaded, _, _, _) = CreateMovieSync(peer);
                using var http = new HttpClient(peer) { BaseAddress = new Uri(server.Url) };
                LastClientFactory!.Setup(f => f.GetClient(server))
                    .Returns(new RemoteServerClient(server, NullLogger.Instance, http));
                loaded.Initialize(path);
                Assert.Equal(3, loaded.Count);
                var parentKey = loaded.TryGetLocalKeyForRemoteItem(server.Id, season);
                Assert.NotNull(parentKey);
                Assert.Equal(parentKey, loaded.GetEntryByKey(pilotKey!)!.ParentKey);
                Assert.Equal(loaded.TryGetLocalKeyForRemoteItem(server.Id, show), loaded.GetEntryByKey(parentKey!)!.ParentKey);
                peer.FailIdsAfter = null;
                peer.Fetched.Clear();
                retry.RetryDelays = [];
                // A refused key is not an empty library. Keep the catalog on
                // disk and make no attempts to retrieve unauthorized details.
                peer.RejectKey = true;
                var denied = await RunWithStatusAsync(retry, mapping, config);
                Assert.Equal(FederationSyncStatus.Failed, denied.State);
                Assert.Contains("Reconnect", denied.Error);
                Assert.Empty(peer.Fetched);
                Assert.Equal(3, loaded.Count);
                peer.RejectKey = false;

                if (change == "series") peer.Change(show, "Revised show");
                if (change == "episode") peer.Change(pilot, "Revised pilot");
                if (change == "filter") config.IncomingFilter.BlockedGenres.Add("Unrelated");
                var resumed = await RunWithStatusAsync(retry, mapping, config);
                Assert.Equal(FederationSyncStatus.Done, resumed.State);
                var expected = change switch
                {
                    "unchanged" => new[] { other, missing },
                    "episode" => new[] { other, missing, pilot },
                    _ => new[] { other, show, missing, pilot }
                };
                Assert.Equal(expected, peer.Fetched);
                Assert.Equal(6, loaded.Count);
                Assert.Equal(pilotKey, loaded.TryGetLocalKeyForRemoteItem(server.Id, pilot));
                var key = $"{mapping.LocalLibraryName}|{server.Id}|{selection.Library}";
                Assert.Equal(new[] { other, show }, loaded.GetSyncIndex(key + "|Series")!.Items.Keys);
                Assert.Equal(new[] { missing, pilot }, loaded.GetSyncIndex(key + "|Episode")!.Items.Keys);
                peer.Fetched.Clear();
                Assert.Equal(FederationSyncStatus.Done, (await RunWithStatusAsync(retry, mapping, config)).State);
                Assert.Empty(peer.Fetched);
                Assert.All(loaded.GetAllEntries(), row => Assert.Single(row.GetSourcesSnapshot()));
            }
            finally { dir.Delete(true); }
        }

        // A successful response is already on its way when the local admin
        // disables the friend. Leaving this response unchecked poisons retries.
        private sealed class RevokeDuringReply(IndexedPeerHandler peer) : DelegatingHandler(peer)
        {
            internal Action? Disable;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                var reply = await base.SendAsync(request, token);
                var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri!.Query);
                if (reply.IsSuccessStatusCode && query.ContainsKey("ids")
                    && query.TryGetValue("mediaType", out var type) && type.ToString() == "Episode")
                    Interlocked.Exchange(ref Disable, null)?.Invoke();
                return reply;
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task DisablingPeerDuringDetailReplyDoesNotImportOrTrustThatEpisode(bool starter)
        {
            using var plugin = new RealPluginInstance();
            var dir = Directory.CreateTempSubdirectory("fed-revoke-");
            try
            {
                var peer = new IndexedPeerHandler();
                using var transport = new RevokeDuringReply(peer);
                var show = peer.Add("Series", "Show");
                var pilot = peer.Add("Episode", "Pilot", show, Guid.NewGuid());
                var (sync, cache, mapping, _, server) = CreateMovieSync(transport);
                mapping.MediaType = "Series";
                var config = plugin.Configuration;
                config.RemoteServers.Add(server);
                config.LibraryMappings.Add(mapping);
                var path = Path.Combine(dir.FullName, "catalog.json");
                cache.Initialize(path);
                sync.RetryDelays = [];
                var source = mapping.RemoteLibrarySources.Single();
                if (starter)
                {
                    var pick = new StarterSelection(server.Id, source.RemoteLibraryId, mapping.LocalLibraryName, show, pilot);
                    peer.OnIndexRequest = () =>
                    {
                        Assert.True(sync.QueueStarter(pick, default));
                        return Task.CompletedTask;
                    };
                }
                transport.Disable = () => server.Enabled = false;
                var denied = await RunWithStatusAsync(sync, mapping, config);
                Assert.False(server.Enabled);
                Assert.Equal(FederationSyncStatus.Failed, denied.State);
                Assert.Null(cache.TryGetLocalKeyForRemoteItem(server.Id, pilot));
                var key = $"{mapping.LocalLibraryName}|{server.Id}|{source.RemoteLibraryId}|Episode";
                Assert.NotEqual(true, cache.GetSyncIndex(key)?.Items.ContainsKey(pilot));
                await cache.SaveAsync();
                peer.Fetched.Clear();
                server.Enabled = true;
                var (retry, loaded, _, _, _) = CreateMovieSync(peer);
                using var http = new HttpClient(peer) { BaseAddress = new Uri(server.Url) };
                LastClientFactory!.Setup(f => f.GetClient(server))
                    .Returns(new RemoteServerClient(server, NullLogger.Instance, http));
                loaded.Initialize(path);
                Assert.Null(loaded.TryGetLocalKeyForRemoteItem(server.Id, pilot));
                Assert.Equal(FederationSyncStatus.Done, (await RunWithStatusAsync(retry, mapping, config)).State);
                Assert.Single(peer.Fetched, id => id == pilot);
                Assert.Equal(3, loaded.Count);
            }
            finally { dir.Delete(true); }
        }
    }
}
