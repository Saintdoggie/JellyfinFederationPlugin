using System;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Services;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public partial class FederationSyncServiceTests
{
    private sealed class CatalogPageEditor(IndexedPeerHandler peer) : DelegatingHandler(peer)
    {
        private readonly bool _indexed = peer.SupportsIndex;
        public Action<JsonObject>? Edit { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            var url = request.RequestUri!;
            if (Edit is not { } edit || !url.AbsolutePath.EndsWith("/Peer/Items", StringComparison.Ordinal)
                || url.Query.Contains("index=true", StringComparison.Ordinal) != _indexed)
                return response;

            var page = JsonNode.Parse(await response.Content.ReadAsStringAsync(token))!.AsObject();
            if (page["HasMore"]?.GetValue<bool>() == true || page["Items"]!.AsArray().Count == 0) return response;
            edit(page);
            response.Content.Dispose();
            response.Content = new StringContent(page.ToJsonString(), Encoding.UTF8, "application/json");
            return response;
        }
    }

    [Theory]
    [InlineData("short")]
    [InlineData("cursor")]
    [InlineData("missing-paging")]
    [InlineData("mixed-rows")]
    public async Task InvalidFinalIndexPagePreservesStoredIndexAndTitles(string defect)
    {
        var peer = new IndexedPeerHandler();
        var ids = Enumerable.Range(0, 4).Select(i => peer.Add("Movie", $"Movie {i}")).ToArray();
        using var pages = new CatalogPageEditor(peer);
        var (sync, cache, mapping, config, server) = CreateMovieSync(pages);
        sync.IndexPageSize = 2;
        Assert.Equal(FederationSyncStatus.Done, (await RunWithStatusAsync(sync, mapping, config)).State);
        var key = $"Movies|{server.Id}|lib1|Movie";
        var stored = cache.GetSyncIndex(key);
        Assert.NotNull(stored);
        peer.Fetched.Clear();
        pages.Edit = page =>
        {
            switch (defect)
            {
                case "short": page["Items"]!.AsArray().RemoveAt(1); break;
                case "cursor": page["NextCursor"] = 3; break; // Two rows after cursor 2 require at least 4.
                case "missing-paging": page.Remove("HasMore"); break;
                case "mixed-rows": page["Items"]![1] = new JsonObject(); break;
            }
        };

        for (int attempt = 0; attempt < 2; attempt++)
        {
            Assert.Equal(FederationSyncStatus.Failed, (await RunWithStatusAsync(sync, mapping, config)).State);
            Assert.Same(stored, cache.GetSyncIndex(key));
            Assert.All(ids, id => Assert.True(cache.HoldsRemoteItem(mapping.LocalLibraryName, server.Id, id)));
            Assert.Null(cache.GetPendingRemoval(FederationItemCache.RemovalKey(mapping.LocalLibraryName, server.Id)));
        }

        // A legitimate cursor may include hidden rows. Older indexes omit the count.
        pages.Edit = page =>
        {
            page.Remove("TotalRecordCount");
            page["NextCursor"] = 9;
        };
        Assert.Equal(FederationSyncStatus.Done, (await RunWithStatusAsync(sync, mapping, config)).State);
        Assert.Empty(peer.Fetched);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("invalid")]
    public async Task UnreadableLegacyRowCannotAuthorizeRemovalAtEndOfLibrary(string defect)
    {
        var peer = new IndexedPeerHandler { SupportsIndex = false };
        peer.Add("Movie", "First");
        var second = peer.Add("Movie", "Second");
        using var pages = new CatalogPageEditor(peer);
        var (sync, cache, mapping, config, server) = CreateMovieSync(pages);
        Assert.Equal(FederationSyncStatus.Done, (await RunWithStatusAsync(sync, mapping, config)).State);
        pages.Edit = page =>
        {
            page["HasMore"] = false;
            var row = page["Items"]![1]!.AsObject();
            if (defect == "missing") row.Remove("Id");
            else row["Id"] = defect == "empty" ? Guid.Empty.ToString() : "invalid";
        };

        for (int attempt = 0; attempt < 2; attempt++)
        {
            Assert.Equal(FederationSyncStatus.Failed, (await RunWithStatusAsync(sync, mapping, config)).State);
            Assert.Equal(2, cache.Count);
            Assert.True(cache.HoldsRemoteItem(mapping.LocalLibraryName, server.Id, second));
            Assert.Null(cache.GetPendingRemoval(FederationItemCache.RemovalKey(mapping.LocalLibraryName, server.Id)));
        }

        pages.Edit = page =>
        {
            var row = page["Items"]![1]!.AsObject();
            foreach (var name in new[] { "ProductionYear", "RunTimeTicks", "ParentIndexNumber", "IndexNumber" })
                row[name] = null;
        };
        var recovered = await RunWithStatusAsync(sync, mapping, config);
        Assert.Equal(FederationSyncStatus.Done, recovered.State);
        Assert.Equal(2, recovered.Downloaded);
    }
}
