using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public class EditionMergeTests
{
    private readonly FederationItemCache _cache = new(NullLogger<FederationItemCache>.Instance);
    private static readonly long Runtime = TimeSpan.FromMinutes(95).Ticks;

    internal static void AssertSeparateTimelines(BaseItemDto marked, params BaseItemDto[] others)
    {
        var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
        FederatedCacheEntry Add(BaseItemDto item) => cache.UpsertByProviderId("Movies", "imdb", item.ProviderIds!["Imdb"],
            item, Guid.NewGuid().ToString("N"), item.Id, 0, "Movie");
        var entry = Add(marked);
        var source = Assert.Single(entry.Sources);
        var recovery = Assert.IsType<PlaybackRecoveryIdentity>(source.RecoveryIdentity);
        var progress = WatchProgressIdentity.From(new Movie
        {
            Name = entry.Metadata.Name, RunTimeTicks = marked.RunTimeTicks, ProviderIds = marked.ProviderIds!
        }, _ => null)!;
        Assert.True(progress.MatchesEntry(entry, cache));
        Assert.True(recovery.Matches(PlaybackRecoveryIdentity.From(marked, "Movie")));
        foreach (var other in others)
        {
            Assert.Equal(marked.RunTimeTicks, other.RunTimeTicks);
            Assert.Equal(marked.ProviderIds!["Imdb"], other.ProviderIds!["Imdb"]);
            var sibling = Add(other);
            Assert.NotSame(entry, sibling);
            Assert.False(progress.MatchesEntry(sibling, cache));
            var alternative = Assert.Single(sibling.Sources);
            Assert.False(recovery.Matches(Assert.IsType<PlaybackRecoveryIdentity>(alternative.RecoveryIdentity)));
            Assert.False(PlaybackRecoveryIdentity.CanStartTogether(source, alternative));
        }
    }

    [Fact]
    public void DiscFallback_DoesNotEraseAnExplicitCut()
    {
        var tagged = _cache.UpsertByProviderId("Movies", "imdb", "tt10", new BaseItemDto
            { Name = "Film Theatrical", RunTimeTicks = Runtime, ProductionYear = 2020 }, "a", Guid.NewGuid(), 0, "Movie");
        _cache.UpsertRaw("Movies", "b", Guid.NewGuid(), new BaseItemDto
            { Name = "Film Extended T00", RunTimeTicks = Runtime, ProductionYear = 2020 }, 0, "Movie");
        _cache.GroupMovieCopies("Movies", _cache.GetEntriesForMapping("Movies").ToList(), new(), true);
        Assert.Single(_cache.GetEntryByKey(tagged.Key)!.Sources);
    }
    [Theory]
    [InlineData("Film (Director’s Cut)", "Director's Cut - 4K", "director")]
    [InlineData("Film Director Cut", "Directors Edition", "director")]
    [InlineData("Film (Director)", "Director's Cut", "director")]
    [InlineData("Film - Director’s", "Directors Cut", "director")]
    [InlineData("Film (Alternate Endings)", "Alt Ending", "alternate ending")]
    [InlineData("Film Extended", "Extended.Edition", "extended")]
    [InlineData("Film (Theatrical)", "Theatrical Cut", "theatrical")]
    [InlineData("Film Workprint", "WORK-PRINT", "workprint")]
    [InlineData("Film Alt Ending", "Alternate Ending", "alternate ending")]
    [InlineData("Film Fan Edit", "FANEDIT", "fan edit")]
    [InlineData("Film (Rare)", "Rare version", "rare")]
    [InlineData("Film Remux", "Film 2160p HEVC", "")]
    public void CanonicalCutIsNotAFileLabel(string left, string right, string key)
    {
        Assert.Equal(key, EditionIdentity.Key(left));
        Assert.True(EditionIdentity.Compatible(left, right));
        Assert.Equal(key == "", EditionIdentity.Compatible(left, null));
        Assert.False(EditionIdentity.Compatible(left, "Extended Director's Cut"));
    }
    private FederatedCacheEntry Film(string name, string server, Guid? id = null, long? ticks = null, string mapping = "Movies")
        => _cache.UpsertByProviderId(mapping, "imdb", "tt20", new BaseItemDto
        {
            Name = name, RunTimeTicks = ticks ?? Runtime, ProviderIds = new() { ["Imdb"] = "tt20" },
            Etag = "linked:" + new string('A', 64), MediaSources = new[] { new MediaSourceInfo { Size = 1000, Container = "mkv" } }
        }, server, id ?? Guid.NewGuid(), 0, "Movie");

    [Fact]
    public void OnePosterPerTimeline_EvenWithSameProviderDurationAndServer()
    {
        var plain = Film("Film", "a");
        var cut = Film("Film (Director’s Cut)", "a");
        var second = Film("Film Directors Cut", "b");
        Assert.Same(cut, second);
        Assert.NotSame(plain, second);
        Assert.Equal(2, cut.GetSourcesSnapshot().Length);
        foreach (var edition in new[] { "Theatrical", "Extended", "Workprint", "Rare", "Alternate Ending" })
            Assert.Single(Film("Film " + edition, "a").Sources);
        Assert.Single(Film("Film", "c", ticks: Runtime * 2).Sources);
        Assert.Equal(8, _cache.Count);
    }

    [Fact]
    public void ChangingOneCutDoesNotChangeItsSiblingsOrLeaveStaleMembership()
    {
        var id = Guid.NewGuid();
        var first = Film("Film", "a", id);
        Film("Film", "b");
        var changed = Film("Film Extended", "a", id);
        Assert.NotEqual(first.Key, changed.Key);
        Assert.Equal("b", Assert.Single(first.Sources).ServerId);
        Assert.Equal(changed.Key, _cache.TryGetLocalKeyForRemoteItem("a", id));
        Assert.Equal(changed.Key, Film("Film Extended", "a", id).Key);
    }

    [Fact]
    public void RemapKeepsEachExactRevisionAndTimeline()
    {
        var first = Film("Film (Extended)", "a");
        var moved = Film("Film Extended", "b", mapping: "Old");
        var source = moved.GetPrimarySource()!;
        moved.SetNativeId("b", source.RemoteItemId, "native");
        _cache.RemapMapping("Old", "Movies");
        var actual = first.Sources.Single(s => s.ServerId == "b");
        Assert.Equal("Film Extended", actual.TimelineName);
        Assert.Equal(new string('A', 64), actual.LinkedRevision);
        Assert.Equal("native", actual.NativeId);
        Assert.Equal(1000, actual.Size);
        Assert.Equal(first.Key, _cache.TryGetLocalKeyForRemoteItem("b", source.RemoteItemId));
    }
    [Fact]
    public void OwnedVersionLookupMatchesExactEditionAndRuntimeAfterProviderRekey()
    {
        var config = new PluginConfiguration { LibraryMappings = [new() { LocalLibraryName = "Movies", Enabled = true }] };
        var local = new Movie { Name = "Film", RunTimeTicks = Runtime, ProviderIds = new() { ["Imdb"] = "tt20" } };
        var id = Guid.NewGuid();
        var old = _cache.UpsertRaw("Movies", "a", id, new BaseItemDto { Name = "Film Extended", RunTimeTicks = Runtime }, 0, "Movie");
        Assert.Same(old, Film("Film Extended", "a", id));
        Assert.Same(old, Film("Film Extended", "b"));
        Assert.Null(OwnedTitleFriendCopies.FindEntry(_cache, config, local));
        local.Name = "Film Extended Edition";
        Assert.Equal(old.Key, OwnedTitleFriendCopies.FindEntry(_cache, config, local)?.Key);
        _cache.PruneServerSources("Movies", "a", Array.Empty<Guid>());
        Assert.Equal("b", Assert.Single(_cache.GetEntryByKey(old.Key)!.Sources).ServerId);
        local.RunTimeTicks = Runtime * 2;
        Assert.Null(OwnedTitleFriendCopies.FindEntry(_cache, config, local));
    }

    [Fact]
    public void VersionLabelUsesOnlySafeCutText()
    {
        var source = new FederatedSource { TimelineName = "/private/Film.Workprint.mkv", ServerId = "a", RemoteItemId = Guid.NewGuid() };
        var alternate = FederationMediaSourceNameFilter.BuildAlternate(source, "Friend", null);
        Assert.Contains("Workprint", alternate.Name);
        Assert.DoesNotContain("private", alternate.Name);
    }
    [Fact]
    public void ASourceOnlyCutIsVisibleOnTheCardWithoutCopyingAFileName()
    {
        var entry = _cache.UpsertByProviderId("Movies", "imdb", "tt20", new BaseItemDto
        {
            Name = "Film", MediaSources = [new MediaSourceInfo { Name = "/private/Film.Directors.Cut.mkv" }], RunTimeTicks = Runtime
        }, "a", Guid.NewGuid(), 0, "Movie");
        Assert.Equal("Film · Director's Cut", entry.Metadata.Name);
        Assert.Equal(entry.Metadata.Name, entry.GetPrimarySource()!.TimelineName);
        Assert.Same(entry, Film("Film Director's Cut", "b"));
        Assert.NotSame(entry, Film("Film", "c"));
    }
    [Fact]
    public void ARestrictedSiblingKeepsItsOwnRatingAfterMerging()
    {
        var primary = new BaseItemDto { Name = "Film", OfficialRating = "PG", RunTimeTicks = Runtime };
        var restricted = new BaseItemDto { Name = "Film", OfficialRating = "R", RunTimeTicks = Runtime };
        var peer = new RemoteServer { Id = "b", Enabled = true, FriendUserAccessRules = [new() { MaxAllowedRating = "PG-13" }] };
        var id = Guid.NewGuid();
        var entry = _cache.UpsertByProviderId("Movies", "imdb", "tt9", primary, "a", Guid.NewGuid(), 0, "Movie");
        _cache.UpsertByProviderId("Movies", "imdb", "tt9", restricted, peer.Id, id, 1, "Movie");
        Assert.False(RemoteAccessControlService.IsAllowedForEveryConfiguredUser(peer, "Movies", id, entry.Metadata.OfficialRating, _cache));
    }

    [Fact]
    public async System.Threading.Tasks.Task RestartSeparatesPreviouslyMixedCutsBeforePlaybackOrSync()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "edition-" + Guid.NewGuid() + ".json");
        try
        {
            _cache.Initialize(path);
            var entry = Film("Film", "a");
            var id = Guid.NewGuid();
            entry.AddSource("b", id, 1);
            var extra = entry.Sources[1];
            extra.TimelineName = "Film Workprint";
            extra.LinkedRevision = new string('C', 64);
            extra.RunTimeTicks = Runtime;
            extra.Size = 301;
            await _cache.SaveAsync();
            var next = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
            next.Initialize(path);
            Assert.Equal("a", Assert.Single(next.GetEntryByKey(entry.Key)!.Sources).ServerId);
            var other = next.GetEntryByKey(next.TryGetLocalKeyForRemoteItem("b", id)!)!;
            Assert.Equal("Film Workprint", other.Metadata.Name);
            Assert.Equal(extra.LinkedRevision, Assert.Single(other.Sources).LinkedRevision);
            Assert.Equal(301, other.Sources[0].Size);
            Assert.NotEqual(entry.Key, other.Key);
            var updated = next.UpsertByProviderId("Movies", "imdb", "tt20", new BaseItemDto
                { Name = "Film Workprint", RunTimeTicks = Runtime }, "b", id, 1, "Movie");
            Assert.Equal(other.Key, updated.Key);
        }
        finally { System.IO.File.Delete(path); }
    }
    [Fact]
    public void GainingAnAlreadyKnownIdConvergesWithoutDroppingTheExactCopy()
    {
        var film = Film("Film", "a");
        var id = Guid.NewGuid();
        var raw = _cache.UpsertRaw("Movies", "b", id, new BaseItemDto { Name = "Film", RunTimeTicks = Runtime }, 1, "Movie");
        raw.SetNativeId("b", id, "other");
        var updated = Film("Film", "b", id);
        Assert.Same(film, updated);
        Assert.Single(_cache.GetAllEntries());
        Assert.Equal(film.Key, _cache.TryGetLocalKeyForRemoteItem("b", id));
        Assert.Equal("other", film.Sources.Single(s => s.ServerId == "b").NativeId);
        Assert.Equal(new string('A', 64), film.Sources.Single(s => s.ServerId == "b").LinkedRevision);
    }

    [Theory]
    [InlineData("Film Workprint A", "Film Workprint B")]
    [InlineData("Film Workprint v2", "Film Workprint v1")]
    [InlineData("Film Alternate Ending 1", "Film Alternate Ending 2")]
    [InlineData("Film (TV Edit)", "Film")]
    [InlineData("Film (Rare Cut A)", "Film (Rare Cut B)")]
    [InlineData("Film Workprint #1", "Film Workprint #2")]
    [InlineData("Film (Ultimate Cut)", "Film")]
    [InlineData("Film (Original Cut)", "Film")]
    public void RareCutsStayDistinct(string left, string right) => Assert.False(EditionIdentity.Compatible(left, right));

    [Fact]
    public void RawOwnerChangingCutDoesNotRejoinItsOwnFormerCard()
    {
        var id = Guid.NewGuid();
        FederatedCacheEntry Raw(string name) => _cache.UpsertRaw("Movies", "a", id,
            new BaseItemDto { Name = name, RunTimeTicks = Runtime }, 0, "Movie");
        var home = Raw("Film");
        Assert.Same(home, Film("Film", "a", id));
        Assert.Same(home, Film("Film", "b"));
        var now = Raw("Film Workprint");
        Assert.NotEqual(home.Key, now.Key);
        Assert.Equal("b", Assert.Single(home.Sources).ServerId);
        Assert.Equal("Film Workprint", Assert.Single(now.Sources).TimelineName);
        Assert.Same(now, Raw("Film Workprint"));
        Assert.Same(home, Film("Film", "c"));
    }

    [Fact]
    public void MappingRenameKeepsTheProviderAliasOfAnEnrichedRawCard()
    {
        var id = Guid.NewGuid();
        var home = _cache.UpsertRaw("Old", "a", id, new BaseItemDto { Name = "Film", RunTimeTicks = Runtime }, 0, "Movie");
        Assert.Same(home, Film("Film", "a", id, mapping: "Old"));
        _cache.RemapMapping("Old", "Movies");
        Assert.Same(home, Film("Film", "b"));
    }

    [Fact]
    public void DifferentRuntimeClustersDoNotDuplicateTheLongVersion()
    {
        var original = Film("Film", "a");
        var longVersion = Film("Film", "b", ticks: Runtime * 2);
        Assert.NotSame(original, longVersion);
        Assert.Same(longVersion, Film("Film", "c", ticks: Runtime * 2));
        Assert.Single(original.Sources);
    }

    [Fact]
    public void OnlyFileDurationIsStillTimelineEvidence()
    {
        var normal = Film("Film", "a");
        var longCut = _cache.UpsertByProviderId("Movies", "imdb", "tt20", new BaseItemDto
            { Name = "Film", MediaSources = [new MediaSourceInfo { RunTimeTicks = Runtime * 2 }] }, "b", Guid.NewGuid(), 1, "Movie");
        Assert.NotSame(normal, longCut);
        Assert.Equal(Runtime * 2, longCut.Metadata.RunTimeTicks);
        Assert.Equal(Runtime * 2, Assert.Single(longCut.Sources).RunTimeTicks);
    }

    [Fact]
    public void RuntimeAgreementCannotDriftThroughAChangingPrimary()
    {
        var home = Film("Film", "c");
        var delta = TimeSpan.FromSeconds(80).Ticks;
        Assert.Same(home, Film("Film", "b", ticks: Runtime + delta));
        Assert.NotSame(home, Film("Film", "a", ticks: Runtime + 2 * delta));
    }

    [Fact]
    public void UnknownLegacySiblingCannotBypassACeiling()
    {
        var id = Guid.NewGuid();
        var peer = new RemoteServer { Id = "b", Enabled = true, FriendUserAccessRules = [new() { MaxAllowedRating = "PG" }] };
        var film = _cache.UpsertByProviderId("Movies", "imdb", "tt9", new BaseItemDto { Name = "Film", OfficialRating = "R" }, "a", Guid.NewGuid(), 0, "Movie");
        // Pre-upgrade cache rows have no rating provenance for the secondary file.
        film.AddSource("b", id, 1);
        _cache.IndexRemoteItem("b", id, film.Key);
        Assert.False(RemoteAccessControlService.IsAllowedForEveryConfiguredUser(peer, "Movies", id, film.Metadata.OfficialRating, _cache));
        _cache.UpsertByProviderId("Movies", "imdb", "tt9", new BaseItemDto { Name = "Film", OfficialRating = "G" }, "b", id, 1, "Movie");
        Assert.True(RemoteAccessControlService.IsAllowedForEveryConfiguredUser(peer, "Movies", id, film.Metadata.OfficialRating, _cache));
    }

    [Fact]
    public void RawSplitIsStableWhenRebuiltFromTheSameEvidence()
    {
        var id = Guid.NewGuid();
        string Split()
        {
            var cache = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
            var before = cache.UpsertRaw("Movies", "a", id, new BaseItemDto { Name = "Film", RunTimeTicks = Runtime }, 0, "Movie");
            var after = cache.UpsertRaw("Movies", "a", id, new BaseItemDto { Name = "Film Theatrical", RunTimeTicks = Runtime }, 0, "Movie");
            Assert.NotEqual(before.Key, after.Key);
            Assert.True(FederationItemCache.TryParsePath(after.FederationPath, out _, out _, out _, out var server, out var remote));
            Assert.Equal("a", server);
            Assert.Equal(id, remote);
            return after.Key;
        }
        Assert.Equal(Split(), Split());
    }

    [Fact]
    public async System.Threading.Tasks.Task LegacyUnsuffixedNamedPrimaryKeepsItsKeyAndAcceptsOnlyItsOwnCut()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "edition-" + Guid.NewGuid() + ".json");
        try
        {
            _cache.Initialize(path);
            var home = Film("Film", "a");
            home.Metadata.Name = home.Sources[0].TimelineName = "Film Extended";
            var id = Guid.NewGuid();
            home.AddSource("b", id, 1);
            home.Sources[1].TimelineName = "Film";
            home.Sources[1].RunTimeTicks = Runtime;
            await _cache.SaveAsync();
            var next = new FederationItemCache(NullLogger<FederationItemCache>.Instance);
            next.Initialize(path);
            FederatedCacheEntry Add(string name, string server) => next.UpsertByProviderId("Movies", "imdb", "tt20",
                new BaseItemDto { Name = name, RunTimeTicks = Runtime }, server, Guid.NewGuid(), 2, "Movie");
            Assert.Equal(home.Key, Add("Film Extended", "c").Key);
            Assert.Equal(next.TryGetLocalKeyForRemoteItem("b", id), Add("Film", "d").Key);
            Assert.Equal(2, next.Count);
        }
        finally { System.IO.File.Delete(path); }
    }
}
