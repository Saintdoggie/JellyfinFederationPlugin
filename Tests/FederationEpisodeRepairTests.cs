using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Repair = Jellyfin.Plugin.Federation.Services.FederationItemPersistenceService;

namespace Jellyfin.Plugin.Federation.Tests;

public class FederationEpisodeRepairTests
{
    [Fact]
    public void TemporaryOutageDoesNotStripEpisodePathButDisableDoes()
    {
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        var entry = cache.UpsertRaw("Shows", "flex", Guid.NewGuid(), new BaseItemDto { Name = "Pilot" }, 0, "Episode");
        var config = new PluginConfiguration { RemoteServers = new() { new RemoteServer { Id = "flex", Kind = ServerKind.JellyfinAccount, Enabled = true } } };
        var offline = new HashSet<string> { "flex" };
        Assert.Null(Repair.FirstEnabledSource(entry, config, offline));
        Assert.Equal("flex", Repair.SourceForRestamp(entry, config, offline)?.ServerId);
        config.RemoteServers[0].Enabled = false;
        Assert.Null(Repair.SourceForRestamp(entry, config, offline));
    }

    [Fact]
    public void OnlyRestoreAnAvailableSeasonWithAnActualEpisode()
    {
        var season = new Season { Id = Guid.NewGuid(), IsVirtualItem = true };
        var source = new FederatedSource { ServerId = "flex", RemoteItemId = Guid.NewGuid() };
        Assert.False(Repair.RestoreSeason(season, source, new()));
        Assert.False(Repair.RestoreSeason(season, null, new() { season.Id }));
        Assert.True(season.IsVirtualItem);
        Assert.True(Repair.RestoreSeason(season, source, new() { season.Id }));
        Assert.False(season.IsVirtualItem);
        Assert.False(Repair.RestoreSeason(season, source, new() { season.Id }));
    }

    [Fact]
    public async Task OneStaleReferenceDoesNotRollBackTheRestOfTheLibrary()
    {
        var items = Enumerable.Range(0, 1500).Select(_ => (BaseItem)new Episode { Id = Guid.NewGuid() }).ToArray();
        var saved = new List<BaseItem>();
        var maxSize = 0;
        var skipped = await Repair.SaveRestampsAsync(items, batch =>
        {
            maxSize = Math.Max(maxSize, batch.Count);
            if (batch.Contains(items[800])) throw new InvalidOperationException("Save failed", new Exception("SQLite Error 19: 'FOREIGN KEY constraint failed'."));
            saved.AddRange(batch);
            return Task.CompletedTask;
        }, CancellationToken.None);
        Assert.Equal(items[800].Id, Assert.Single(skipped));
        Assert.InRange(maxSize, 1, 512);
        Assert.Equal(items.Where(i => i != items[800]), saved);
    }

    [Fact]
    public async Task StopBeforeSavingWhenCancelledAndPropagateOtherFailures()
    {
        var items = new BaseItem[] { new Episode() };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Repair.SaveRestampsAsync(items, _ => Task.CompletedTask, new CancellationToken(true)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Repair.SaveRestampsAsync(items, _ => throw new InvalidOperationException("Database locked"), CancellationToken.None));
    }
}
