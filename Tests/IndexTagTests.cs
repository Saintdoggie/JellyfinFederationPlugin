using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Services;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public partial class FederationSyncServiceTests
{
    private sealed class ConditionalIndex(IndexedPeerHandler peer) : DelegatingHandler(peer)
    {
        public int Hits;
        public bool Malformed;
        public bool Legacy;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            if (!request.Headers.TryGetValues(PeerCatalogWire.IndexTagHeader, out var tags)) return response;
            Assert.Contains("index=true", request.RequestUri!.Query);
            if (Legacy) return response;
            var original = JsonNode.Parse(await response.Content.ReadAsStringAsync(token))!;
            response.Dispose();
            var entries = original["Items"]!.AsArray().Select(pair =>
                (Guid.Parse(pair![0]!.GetValue<string>()), pair[1]!.GetValue<string>())).ToArray();
            var (bytes, _) = PeerCatalogWire.EncodeIndexReply(entries, original["HasMore"]!.GetValue<bool>(),
                original["NextCursor"]!.GetValue<int>(), tags.Single(), null);
            if (JsonNode.Parse(bytes)!["UnchangedIndex"] != null) Hits++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = Malformed ? new StringContent("{\"UnchangedIndex\":\"wrong\",\"TotalRecordCount\":0,\"NextCursor\":0,\"HasMore\":false}")
                                    : new ByteArrayContent(bytes)
            };
        }
    }

    [Fact]
    public async Task UnchangedPagesReuseOnlyExactMatchesAndPreserveTheCacheAfterOneEdit()
    {
        var dir = Directory.CreateTempSubdirectory("peer-page-");
        try
        {
            var peer = new IndexedPeerHandler();
            var ids = Enumerable.Range(0, 12).Select(i => peer.Add("Movie", "Title " + i)).ToArray();
            using var conditional = new ConditionalIndex(peer);
            var (sync, cache, mapping, config, _) = CreateMovieSync(conditional);
            sync.IndexPageSize = 5;
            var path = Path.Combine(dir.FullName, "cache.json");
            cache.Initialize(path);
            await RunWithStatusAsync(sync, mapping, config);
            Assert.Equal(0, conditional.Hits);
            peer.Fetched.Clear();
            peer.Change(ids[0], "Revised");
            await RunWithStatusAsync(sync, mapping, config);
            Assert.Equal(2, conditional.Hits);
            Assert.Equal(ids[0], Assert.Single(peer.Fetched));
            await cache.SaveAsync();
            var saved = File.ReadAllBytes(path);
            conditional.Hits = 0;
            peer.Fetched.Clear();
            await RunWithStatusAsync(sync, mapping, config);
            Assert.Equal(3, conditional.Hits);
            Assert.Empty(peer.Fetched);
            await cache.SaveAsync();
            Assert.Equal(saved, File.ReadAllBytes(path));

            conditional.Malformed = true;
            var failed = await RunWithStatusAsync(sync, mapping, config);
            Assert.Equal(FederationSyncStatus.Failed, failed.State);
            Assert.Equal(12, cache.Count);
            conditional.Legacy = true;
            Assert.Equal(FederationSyncStatus.Done, (await RunWithStatusAsync(sync, mapping, config)).State);
            Assert.Empty(peer.Fetched);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void LargeIndexMatchesTheStandardJsonArrayAcrossBufferFlushes()
    {
        var rows = Enumerable.Range(0, 8000).Select(i => (Guid.NewGuid(), $"ab+/c{i}")).ToArray();
        var json = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(rows.Select(r => new[] { r.Item1.ToString("N"), r.Item2 }));
        var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(json));
        Assert.Equal(expected, PeerCatalogWire.IndexTag(rows));
        var reply = PeerCatalogWire.EncodeIndexReply(rows, false, rows.Length, expected, "br,gzip");
        Assert.Null(reply.ContentEncoding);
        Assert.True(reply.Body.Length < 200);
        Assert.Equal(expected, JsonNode.Parse(reply.Body)!["UnchangedIndex"]!.GetValue<string>());
    }

    [Fact]
    public void PageAgreementRequiresIdenticalOrderedVisibleRowsAndUsesFreshCursor()
    {
        var rows = new[] { (Guid.NewGuid(), "a+/"), (Guid.NewGuid(), "b") };
        var tag = PeerCatalogWire.IndexTag(rows);
        JsonNode Page((Guid, string)[] visible, string? known)
            => JsonNode.Parse(PeerCatalogWire.EncodeIndexReply(visible, true, 8, known, null).Body)!;
        var match = Page(rows, tag);
        Assert.Equal(tag, match["UnchangedIndex"]!.GetValue<string>());
        Assert.Null(match["Items"]);
        Assert.Equal(8, match["NextCursor"]!.GetValue<int>());
        Assert.True(match["HasMore"]!.GetValue<bool>());
        Assert.Empty(Page([], tag)["Items"]!.AsArray());
        Assert.Single(Page(rows[..1], tag)["Items"]!.AsArray());
        Assert.NotNull(Page(rows.Reverse().ToArray(), tag)["Items"]);
        Assert.NotNull(Page(rows, null)["Items"]);
    }
}
