using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.AspNetCore.Authorization;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public partial class FederationSyncServiceTests
{
    [Fact]
    public async Task ImportPreviewDistinguishesChangesWithoutTouchingTheSavedCatalog()
    {
        var peer = new IndexedPeerHandler();
        peer.Add("Movie", "Unchanged");
        var edit = peer.Add("Movie", "Before");
        var gone = peer.Add("Movie", "Gone");
        var (sync, cache, mapping, config, server) = CreateMovieSync(peer);
        await RunWithStatusAsync(sync, mapping, config);
        var revision = cache.PreviewRevision;
        var original = cache.GetEntryByKey(cache.TryGetLocalKeyForRemoteItem(server.Id, edit)!)!;
        peer.Fetched.Clear();
        peer.Change(edit, "Edited");
        peer.Remove(gone);
        var added = peer.Add("Movie", "New");
        var preview = await sync.PreviewImportAsync(mapping, config, CancellationToken.None);

        Assert.True(preview.Complete, preview.Message);
        Assert.Equal("New", Assert.Single(preview.Added.Samples));
        Assert.Equal("Unchanged", Assert.Single(preview.Existing.Samples));
        Assert.Equal("Gone", Assert.Single(preview.Removals.Samples));
        Assert.Equal("Edited", Assert.Single(preview.Updated.Samples));
        Assert.Equal(2, peer.Fetched.Count);
        Assert.Equal("Before", original.Metadata.Name);
        Assert.Equal(revision, cache.PreviewRevision);
        Assert.False(cache.HoldsRemoteItem(mapping.LocalLibraryName, server.Id, added));
        Assert.True(cache.HoldsRemoteItem(mapping.LocalLibraryName, server.Id, gone));
        Assert.Null(cache.GetPendingRemoval(mapping.LocalLibraryName + "|" + server.Id));
        Assert.False(sync.Status.Running);
        peer.Fetched.Clear();
        await RunWithStatusAsync(sync, mapping, config);
        Assert.Equal(2, peer.Fetched.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportPreviewOnIncompleteOrLegacyPeerDoesNotDiscardEvidence(bool legacy)
    {
        var peer = new IndexedPeerHandler();
        var first = peer.Add("Movie", "Old");
        var (sync, cache, mapping, config, server) = CreateMovieSync(peer);
        await RunWithStatusAsync(sync, mapping, config);
        var revision = cache.PreviewRevision;
        peer.Remove(first);
        peer.Add("Movie", "Later");
        peer.SupportsIndex = !legacy;
        peer.FailIds = true;
        var preview = await sync.PreviewImportAsync(mapping, config, CancellationToken.None);
        Assert.False(preview.Complete);
        Assert.Equal(0, preview.Removals.Count);
        Assert.Equal(revision, cache.PreviewRevision);
        Assert.True(cache.HoldsRemoteItem(mapping.LocalLibraryName, server.Id, first));
    }

    [Fact]
    public async Task ImportPreviewHandlesParentLinksAndFiltersWithoutPersistingAnything()
    {
        var peer = new IndexedPeerHandler();
        var show = peer.Add("Series", "Show");
        peer.Add("Episode", "Pilot", show, Guid.NewGuid());
        peer.Add("Episode", "Lost", Guid.NewGuid(), Guid.NewGuid());
        var (sync, cache, mapping, config, _) = CreateMovieSync(peer);
        mapping.MediaType = "Series";
        var result = await sync.PreviewImportAsync(mapping, config, CancellationToken.None);
        Assert.True(result.Complete, result.Message);
        Assert.Equal(2, result.Added.Count);
        Assert.Equal("Lost", Assert.Single(result.Unmatched.Samples));
        config.IncomingFilter = new() { AllowedItemTypes = ["Series"] };
        result = await sync.PreviewImportAsync(mapping, config, CancellationToken.None);
        Assert.True(result.Complete, result.Message);
        Assert.Equal(2, result.Filtered.Count);
        Assert.Equal(0, result.Unmatched.Count);
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public async Task ImportPreviewCountsSeriesAndEpisodesAgainstOneBudgetBeforeCopyingTheOldIndex()
    {
        var peer = new IndexedPeerHandler();
        peer.Add("Series", "Show");
        var (sync, cache, mapping, config, server) = CreateMovieSync(peer);
        mapping.MediaType = "Series";
        var key = $"{mapping.LocalLibraryName}|{server.Id}|{mapping.RemoteLibrarySources.Single().RemoteLibraryId}|Episode";
        var large = new SyncIndexSnapshot();
        var row = new SyncIndexItem { H = "hash", Skip = true };
        var tail = new byte[8];
        for (var i = 1; i <= 100_000; i++) large.Items.Add(new Guid(i, 0, 0, tail), row);
        cache.SetSyncIndex(key, large);
        var revision = cache.PreviewRevision;

        var result = await sync.PreviewImportAsync(mapping, config, CancellationToken.None);
        Assert.False(result.Complete);
        Assert.Contains("100,000", result.Message);
        Assert.Equal(0, result.Removals.Count);
        Assert.Single(peer.IndexLimits);
        Assert.Empty(peer.Fetched);
        Assert.Same(large, cache.GetSyncIndex(key));
        Assert.Equal(revision, cache.PreviewRevision);
    }

    [Fact]
    public async Task ImportPreviewHonorsCancellationAndReleasesItsSingleSlot()
    {
        var peer = new IndexedPeerHandler();
        for (int i = 0; i < 10; i++) peer.Add("Movie", "Sample " + i);
        var (sync, cache, mapping, config, _) = CreateMovieSync(peer);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sync.PreviewImportAsync(mapping, config, new CancellationToken(true)));
        var result = await sync.PreviewImportAsync(mapping, config, CancellationToken.None);
        Assert.True(result.Complete, result.Message);
        Assert.Equal(10, result.Added.Count);
        Assert.Equal(5, result.Added.Samples.Count);
        Assert.Equal(0, cache.Count);
        Assert.Equal("RequiresElevation", typeof(ImportPreviewController).GetCustomAttribute<AuthorizeAttribute>()?.Policy);
    }
}
