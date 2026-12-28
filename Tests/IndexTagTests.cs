using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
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
        public int Patches;
        public bool CorruptPatch;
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
                original["NextCursor"]!.GetValue<int>(), tags.Single(), null,
                request.Headers.TryGetValues(PeerCatalogWire.BlockHeader, out var hints) ? hints.Single() : null);
            var reply = JsonNode.Parse(bytes)!;
            if (reply["UnchangedIndex"] != null) Hits++;
            if (reply["ChangedBlocks"] != null)
            {
                Patches++;
                if (CorruptPatch)
                {
                    reply["ChangedBlocks"]![0]!["Rows"]![0]![1] = "changed";
                    bytes = JsonSerializer.SerializeToUtf8Bytes(reply);
                }
            }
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

public partial class FederationSyncServiceTests
{
    [Fact]
    public async Task IndexBlocksRoundTripEditsAndDoNotCommitBadReplies()
    {
        var peer = new IndexedPeerHandler();
        var ids = Enumerable.Range(0, 2100).Select(i => peer.Add("Movie", "Film " + i)).ToArray();
        using var conditional = new ConditionalIndex(peer);
        var (sync, cache, mapping, config, server) = CreateMovieSync(conditional);
        sync.RetryDelays = [];
        sync.IndexPageSize = 2100;
        await RunWithStatusAsync(sync, mapping, config);
        peer.Fetched.Clear();
        // The first probe was a one-row request. Prime the stable page size.
        await RunWithStatusAsync(sync, mapping, config);
        peer.Change(ids[1200], "New name");
        conditional.CorruptPatch = true;
        var failed = await RunWithStatusAsync(sync, mapping, config);
        Assert.Equal(FederationSyncStatus.Failed, failed.State);
        Assert.Empty(peer.Fetched);
        Assert.Equal(ids.Length, cache.Count);
        Assert.Equal(1, conditional.Patches);
        conditional.CorruptPatch = false;
        var done = await RunWithStatusAsync(sync, mapping, config);
        Assert.Equal(FederationSyncStatus.Done, done.State);
        Assert.Equal(ids[1200], Assert.Single(peer.Fetched));
        Assert.Equal("New name", cache.GetEntryByKey(cache.TryGetLocalKeyForRemoteItem(server.Id, ids[1200])!)!.Metadata.Name);
        Assert.Equal(2, conditional.Patches);
        peer.Fetched.Clear();
        peer.Remove(ids[1400]);
        await RunWithStatusAsync(sync, mapping, config);
        Assert.Equal(2, conditional.Patches);
        Assert.True(cache.HoldsRemoteItem(mapping.LocalLibraryName, server.Id, ids[1400]));
        await RunWithStatusAsync(sync, mapping, config);
        Assert.False(cache.HoldsRemoteItem(mapping.LocalLibraryName, server.Id, ids[1400]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(511)]
    [InlineData(512)]
    [InlineData(7999)]
    public void IndexBlockBoundariesAndLegacyPeers(int index)
    {
        var rows = Enumerable.Range(0, 8000).Select(i => (Guid.NewGuid(), "tag+/" + i)).ToArray();
        var tag = PeerCatalogWire.IndexTag(rows);
        const string blocks = PeerCatalogWire.BlockProtocol;
        PeerCatalogWire.EncodeIndexReply(rows, false, rows.Length, tag, null, blocks);
        Assert.Equal(PeerCatalogWire.IndexTag(rows), tag);
        Assert.Equal("v1", blocks);
        var updated = rows.ToArray();
        updated[index] = (Guid.NewGuid(), "new");
        var (bytes, _) = PeerCatalogWire.EncodeIndexReply(updated, true, 9005, tag, null, blocks);
        Assert.True(bytes.Length < 40000);
        using var reply = JsonDocument.Parse(bytes);
        var page = PeerCatalogWire.ApplyBlocks(reply.RootElement, rows, tag, 1000);
        Assert.NotNull(page);
        Assert.True(page.HasMore);
        Assert.Equal(9005, page.NextCursor);
        Assert.Equal(updated, page.Entries.ToArray());
        Assert.Null(PeerCatalogWire.ApplyBlocks(reply.RootElement, rows, "other", 1000));
        Assert.Null(PeerCatalogWire.ApplyBlocks(reply.RootElement, rows, tag, 2000));
        Assert.NotEqual(rows[index], updated[index]);
        using var legacy = JsonDocument.Parse(PeerCatalogWire.EncodeIndexReply(updated, false, 8000, tag, null).Body);
        Assert.Equal(8000, legacy.RootElement.GetProperty("Items").GetArrayLength());
        using var invalid = JsonDocument.Parse(PeerCatalogWire.EncodeIndexReply(updated, false, 8000, tag, null, "bad").Body);
        Assert.Equal(8000, invalid.RootElement.GetProperty("Items").GetArrayLength());
    }

    [Fact]
    public void IndexBlockColdOwnerSendsCompletePageAndLearnsTheNewDigest()
    {
        var rows = Enumerable.Range(0, 2000).Select(i => (Guid.NewGuid(), "digest" + i)).ToArray();
        var before = PeerCatalogWire.IndexTag(rows);
        rows[1] = (Guid.NewGuid(), "updated");
        var body = PeerCatalogWire.EncodeIndexReply(rows, false, rows.Length, before, null, PeerCatalogWire.BlockProtocol).Body;
        Assert.Equal(rows.Length, JsonNode.Parse(body)!["Items"]!.AsArray().Count);
        var updated = PeerCatalogWire.IndexTag(rows);
        rows[2] = (Guid.NewGuid(), "another");
        var patch = PeerCatalogWire.EncodeIndexReply(rows, false, rows.Length, updated, null, PeerCatalogWire.BlockProtocol).Body;
        Assert.Single(JsonNode.Parse(patch)!["ChangedBlocks"]!.AsArray());
    }

    [Fact]
    public void IndexBlocksNeverReuseChangedVisibilityOrAcceptReorderedParts()
    {
        var rows = Enumerable.Range(0, 3000).Select(i => (Guid.NewGuid(), "h"+i)).ToArray();
        var tag = PeerCatalogWire.IndexTag(rows);
        const string blocks = PeerCatalogWire.BlockProtocol;
        PeerCatalogWire.EncodeIndexReply(rows, false, rows.Length, tag, null, blocks);
        var updated = rows.ToArray();
        updated[800] = (Guid.NewGuid(), "new");
        updated[2090] = (Guid.NewGuid(), "new2");
        var patch = JsonNode.Parse(PeerCatalogWire.EncodeIndexReply(updated, false, 3000, tag, null, blocks).Body)!;
        var parts = patch["ChangedBlocks"]!.AsArray();
        Assert.Equal(2, parts.Count);
        Assert.DoesNotContain(rows[800].Item1.ToString("N"), patch.ToJsonString());
        Assert.Equal(updated, PeerCatalogWire.ApplyBlocks(JsonSerializer.SerializeToElement(patch), rows, tag, 0)!.Entries.ToArray());
        parts[1]!["Offset"] = parts[0]!["Offset"]!.GetValue<int>();
        Assert.Null(PeerCatalogWire.ApplyBlocks(JsonSerializer.SerializeToElement(patch), rows, tag, 0));
        var fewer = PeerCatalogWire.EncodeIndexReply(updated[..^1], false, 3000, tag, null, blocks);
        Assert.Equal(2999, JsonNode.Parse(fewer.Body)!["Items"]!.AsArray().Count);
    }
}
