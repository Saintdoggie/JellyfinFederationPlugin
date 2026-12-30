using System;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.Extensions.Logging.Abstractions;
using MediaBrowser.Model.Dto;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public class CoverTitleTests
{
    [Theory]
    [InlineData("Northern.Lights.2023.2160p.WEB-DL.HEVC-GRP.mkv", null)]
    [InlineData("Northern Lights [2023] [1080p] [BluRay] [x265] [10bit] [5.1]", null)]
    [InlineData("Northern_Lights_(2023)_4K_HDR10+_HEVC_DTS-HD.MA.7.1.m2ts", 2023)]
    [InlineData("Nörthern—Líghts", 2023)]
    [InlineData("NorthernLights", 2023)]
    [InlineData("Northern.Lights.2023.1080p.WEB-DL.DDP5.1.H.264-Group.mkv", 2023)]
    [InlineData("Northern.Lights.1080p.BluRay.x265.mkv", 2023)]
    [InlineData("Northern Lights [1080p] [Web-DL] [x264]", 2023)]
    [InlineData("Northern Ligths (2023)", null)]
    [InlineData("Northern.Lights.2023.1080p.AMZN.WEB-DL.DDP5.1.H.264-GROUP.mkv", null)]
    [InlineData("Northern Lights (2023) [1080p] [WEBRip] [5.1] [YTS.MX].mp4", null)]
    [InlineData("[QxR].Northern.Lights.2023.1080pWEB-DLx265.AAC2.0.mkv", null)]
    [InlineData("Northern.Lights.2023.WEBDLH264.DDP51-GalaxyRG[TGx].mkv", 2023)]
    [InlineData("Northern.Lights.[.2023.].mkv", null)]
    [InlineData("Northern Lights ( 2023 )", null)]
    [InlineData("Northern.Lights.2023.1080pWEBRip.AAC.5.1.[Tigole][QxR].mkv", null)]
    [InlineData("Northern Lights 720pWebRipX264 E-AC3 5.1 [GRP]", 2023)]
    public void CommonLabelsAndSmallTyposHaveTheSameArtworkHint(string raw, int? year)
    {
        var target = CoverTitle.Parse(raw, year);
        Assert.NotNull(target);
        Assert.True(target.Value.SameName(CoverTitle.Parse("Northern Lights", 2023)!.Value), target.Value.Name);
    }

    [Theory]
    [InlineData("Northern Lights 2 (2023)")]
    [InlineData("Northern Lights II (2023)")]
    [InlineData("Northern.Lights.2023.1080p-II.mkv")]
    [InlineData("Northern.Lights.2023.1080p-IMAX.mkv")]
    [InlineData("Northern.Lights.2023.1080p-Extras.mkv")]
    [InlineData("Northern.Lights.2023.1080p-Chapter.mkv")]
    [InlineData("Northern.Lights.2023.1080p-Tmdb.mkv")]
    [InlineData("Northern.Lights.2023.1080p-[II].mkv")]
    [InlineData("Northern.Lights.2023.1080p.WEB-DL.[Part.2].[Group].mkv")]
    [InlineData("[Group] Northern.Lights.2024.1080pWEBRipx264.mkv")]
    [InlineData("Northern.Lights.2023.1080pWEBRipx264.DirectorsCut.[QxR].mkv")]
    [InlineData("Northern.Lights.2023.1080pWEBRipx264.[UnknownLabel].mkv")]
    [InlineData("Northern Lights (2023) [PSA]")]
    [InlineData("Northern Lights 2024 WEB-DL")]
    [InlineData("Northern Lights [2024]")]
    [InlineData("Northern Lights 2023 4K EXTENDED")]
    [InlineData("Northern Lights 2023 Workprint")]
    [InlineData("Northern Lights Disc 1")]
    [InlineData("Northern Lights (Director's Cut)")]
    [InlineData("Northern Lights 2023 WEB DL Extra")]
    [InlineData("Northen Ligths")]
    [InlineData("A/B/Northern Lights")]
    [InlineData("https://example.com/Northern.Lights.2023.1080p?key=value")]
    [InlineData("Northern Lights\n")]
    public void UnrelatedOrAmbiguousEvidenceCannotWin(string raw)
        => Assert.False(CoverTitle.Parse(raw, 2023)?.SameName(CoverTitle.Parse("Northern Lights", 2023)!.Value) == true);

    [Fact]
    public void EmptyOrOversizedLabelsAndUnpairedSurrogatesDoNotInterruptTheScan()
    {
        Assert.Null(CoverTitle.Parse(new string('a', 301), 2023));
        Assert.Null(CoverTitle.Parse("bad\ud800", 2023));
        Assert.Null(CoverTitle.Parse("  ", 2023));
        Assert.Null(CoverTitle.Parse("Northern Lights", null));
        Assert.Null(CoverTitle.Parse("___!!!___", 2023));
        Assert.Null(CoverTitle.Parse("www.example.com", 2023));
        Assert.Null(CoverTitle.Parse("Northern\u202eLights.2023.1080p.mkv", 2023));
        Assert.Null(CoverTitle.Parse("Northern Lights [2023) 1080p", 2023));
        Assert.Null(CoverTitle.Parse("Northern Lights (2023) [1080p", 2023));
        Assert.Null(CoverTitle.Parse("Northern Lights [2023] 1080p]", 2023));
        Assert.Equal("blade runner 2049", CoverTitle.Parse("Blade Runner 2049 (2017)", 2017)?.Name);
        Assert.Equal("1917", CoverTitle.Parse("1917 (2019)", 2019)?.Name);
    }

    [Theory]
    [InlineData("Blade.Runner.2049.2017.2160pWEB-DLH265.mkv", "blade runner 2049", 2017)]
    [InlineData("1917.2019.1080p.BluRay.x264.[Group].mkv", "1917", 2019)]
    [InlineData("[Group] Northern.Lights.Part.II.2023.1080p.WEB-DL.mkv", "northern lights part ii", 2023)]
    [InlineData("Northern.Lights.2.2023.720pWEBRip.X264.[QxR].mkv", "northern lights 2", 2023)]
    public void AdjacentYearNeverConsumesTitleNumbersOrParts(string raw, string expected, int year)
    {
        var parsed = CoverTitle.Parse(raw, null);
        Assert.NotNull(parsed);
        Assert.Equal(year, parsed.Value.Year);
        Assert.Equal(expected, parsed.Value.Name);
        Assert.Null(CoverTitle.Parse(raw, year + 1));
    }

    [Fact]
    public void AccentFoldingKeepsNonLatinLettersDistinct()
    {
        Assert.Equal(CoverTitle.Parse("Café", 2023), CoverTitle.Parse("Cafe\u0301", 2023));
        Assert.Equal("cafe", CoverTitle.Parse("Café", 2023)?.Name);
        Assert.Equal(CoverTitle.Parse("ガ", 2023), CoverTitle.Parse("カ\u3099", 2023));
        Assert.NotEqual(CoverTitle.Parse("ガ", 2023), CoverTitle.Parse("カ", 2023));
    }

    [Fact]
    public void QualifiersAreNotSpellingErrors()
    {
        var chapter = CoverTitle.Parse("Northern Lights Chapter Two", 2023)!.Value;
        var chapters = CoverTitle.Parse("Northern Lights Chapters Two", 2023)!.Value;
        Assert.False(chapter.SameName(chapters));
        Assert.False(chapter.CanUseAlias(chapters));
    }

    private readonly FederationItemCache _cache = new(NullLogger<FederationItemCache>.Instance);
    private FederatedCacheEntry Film(string name, string? id = null, string mapping = "Movies", string type = "Movie")
        => _cache.UpsertRaw(mapping, Guid.NewGuid().ToString(), Guid.NewGuid(), new BaseItemDto
        {
            Name = name, ProductionYear = 2023, RunTimeTicks = TimeSpan.FromMinutes(124).Ticks,
            ProviderIds = id == null ? null : new() { ["Tmdb"] = id }
        }, 0, type);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("...")]
    [InlineData("Unknown")]
    [InlineData("Untitled (2023)")]
    public void MissingDisplayNameUsesExactOriginalTitleOnlyForArt(string display)
    {
        var target = Film(display);
        var donor = Film("Northern Lights II", "123");
        target.Metadata.OriginalTitle = "Northern.Lights.II";
        var index = new MoviePosterIndex([target, donor]);
        var source = target.SingleSource();
        var request = TmdbCoverLookup.For(target);
        Assert.Same(donor, index.Match(target));
        Assert.Same(source, target.SingleSource());
        Assert.True(MovieIdentity.Untagged(target));
        Assert.Equal(display, target.Metadata.Name);
        Assert.Equal(request, TmdbCoverLookup.For(target));
        target.Metadata.OriginalTitle = "Norhtern Lights II";
        Assert.Null(index.Match(target));
        target.Metadata.OriginalTitle = "Northern Lights";
        Assert.Null(index.Match(target));
    }

    [Theory]
    [InlineData("Northern Lights [2022]")]
    [InlineData("Northern Lights II")]
    [InlineData("Northern Lights Extended Cut")]
    [InlineData("Northern Lights [tmdbid-123] [tmdbid-456]")]
    [InlineData("https://example.com/video")]
    [InlineData("Northern Lights [2023")]
    public void AnOriginalTitleCannotRescueConflictingOrUnsafeLabels(string display)
    {
        var target = Film(display);
        target.Metadata.OriginalTitle = "Northern Lights";
        var donor = Film("Northern Lights", "123");
        Assert.Null(new MoviePosterIndex([target, donor]).Match(target));
    }

    [Fact]
    public void TwoLocalizedTitlesNeedIdenticalOriginalsAndCompatibleRuntime()
    {
        var target = Film("Aurores boréales");
        var donor = Film("Nordlichter", "123");
        target.Metadata.OriginalTitle = donor.Metadata.OriginalTitle = "Northern Lights";
        var index = new MoviePosterIndex([target, donor]);
        Assert.Same(donor, index.Match(target));
        target.Metadata.OriginalTitle = "Northen Lights";
        Assert.Null(index.Match(target));
        target.Metadata.OriginalTitle = "Northern Lights";
        target.Metadata.RunTimeTicks += 6 * TimeSpan.TicksPerSecond;
        Assert.Null(index.Match(target));
        target.Metadata.RunTimeTicks = null;
        Assert.Null(index.Match(target));
    }

    [Fact]
    public void MoviePremiereCanSupplyMissingYearButCannotOverrideAConflict()
    {
        var target = Film("");
        var donor = Film("Northern Lights", "123");
        target.Metadata.OriginalTitle = donor.Metadata.Name;
        target.Metadata.ProductionYear = null;
        var index = new MoviePosterIndex([donor]);
        Assert.Null(index.Match(target));
        target.Metadata.PremiereDate = new DateTime(2023, 8, 1);
        Assert.Same(donor, index.Match(target));
        target.Metadata.ProductionYear = 2022;
        Assert.Null(index.Match(target));
    }

    private FederatedCacheEntry Series(string name, string? id = null, string mapping = "TV")
    {
        var entry = Film(name, id, mapping, "Series");
        entry.Metadata.PremiereDate = new DateTime(2023, 5, 12);
        entry.Metadata.RunTimeTicks = null;
        return entry;
    }

    [Fact]
    public void SeriesNeedsUniqueIdentifiedDonorInSameLibraryAndRechecksChanges()
    {
        var target = Series("Untitled");
        var donor = Series("Northern Lights", "123");
        target.Metadata.OriginalTitle = "Northern Lights";
        var index = new MoviePosterIndex([target, donor, Series("Northern Lights", "111", "Kids"),
            Film("Northern Lights", "222", "TV"), Series("Northern Lights")]);
        Assert.Same(donor, index.Match(target));
        Assert.Null(TmdbCoverLookup.For(target));
        Assert.Null(new MoviePosterIndex([target, donor, Series("Northern Lights", "456")]).Match(target));
        donor.Metadata.PremiereDate = new DateTime(2023, 5, 13);
        Assert.Null(index.Match(target));
    }

    [Theory]
    [InlineData("Northen Lights", 5, 12)]
    [InlineData("Northern Lights 2", 5, 12)]
    [InlineData("Northern Lights", 5, 13)]
    [InlineData("Northern Lights", 0, 0)]
    [InlineData("Northern Lights", 1, 1)]
    [InlineData("Unknown", 5, 12)]
    public void SeriesCannotRelyOnFuzzyNamesYearOnlyOrDefaultDates(string name, int month, int day)
    {
        var target = Series(name);
        var donor = Series("Northern Lights", "123");
        target.Metadata.PremiereDate = month == 0 ? null : new DateTime(2023, month, day);
        if (month < 2) donor.Metadata.PremiereDate = target.Metadata.PremiereDate;
        Assert.Null(new MoviePosterIndex([target, donor]).Match(target));
    }

    [Theory]
    [InlineData("Movie")]
    [InlineData("Series")]
    public void OriginalTitlesNeverBridgeConflictingProviderIds(string kind)
    {
        var target = kind == "Movie" ? Film("", "123") : Series("", "123");
        var donor = kind == "Movie" ? Film("Northern Lights", "123") : Series("Northern Lights", "123");
        target.Metadata.OriginalTitle = "Northern Lights";
        target.Metadata.ProviderIds!["Imdb"] = "tt9912345";
        donor.Metadata.ProviderIds!["Imdb"] = "tt9912346";
        Assert.Null(new MoviePosterIndex([target, donor]).Match(target));
        target.Metadata.ProviderIds = null;
        Assert.Null(new MoviePosterIndex([target, donor]).Match(target)); // source still has an ID
    }

    [Theory]
    [InlineData("Movie")]
    [InlineData("Series")]
    public void MatchingIdsSurviveGarbledNamesButNeverCrossTypeMappingOrEdition(string type)
    {
        var target = Film("rip 07323", "123", type: type);
        var donor = Film("Lights", "123", type: type);
        var index = new MoviePosterIndex([target, donor, Film("Lights", "123", "Different", type),
            Film("Lights", "123", type: type == "Movie" ? "Series" : "Movie"), Film("Lights Extended Cut", "123", type: type)]);
        Assert.Same(donor, index.Match(target));
        donor.Metadata.ProductionYear = 2005;
        Assert.Null(index.Match(target));
        donor.Metadata.ProductionYear = 2023;
        donor.Metadata.ProviderIds!["Tmdb"] = "124";
        Assert.Null(index.Match(target));
    }

    [Fact]
    public void OriginalTitleCanIdentifyArtButConflictingAliasesAndNumbersCannot()
    {
        var target = Film("Northern Lights");
        var donor = Film("Aurores boréales", "123");
        donor.Metadata.OriginalTitle = "Northern Lights";
        Assert.Same(donor, new MoviePosterIndex([target, donor]).Match(target));
        Assert.Null(new MoviePosterIndex([target, donor, Film("Northern Lights", "124")]).Match(target));
        target.Metadata.OriginalTitle = "Aurores boréales";
        foreach (var sequel in new[] { "Northern Lights 2", "Northern Lights II", "Northern Lights Part Two" })
        {
            target.Metadata.Name = sequel;
            Assert.Null(new MoviePosterIndex([target, donor]).Match(target));
        }
    }

    [Fact]
    public void UnparsedReleaseSuffixesNeverLeaveThisServer()
    {
        Assert.Null(TmdbCoverLookup.For(Film("Northern.Lights.2023.1080p.WEB-DL.H264.unknown-label.mkv")));
        Assert.NotNull(TmdbCoverLookup.For(Film("Northern.Lights.2023.1080p.WEB-DL.H264-Group.mkv")));
        Assert.Null(TmdbCoverLookup.For(Film("Northern.Lights.2023.1080pWEBRipX264.[UnknownLabel].mkv")));
        var cleaned = TmdbCoverLookup.For(Film("[Group].Northern.Lights.2023.1080pWEBRipx264.AAC2.0.mkv"));
        Assert.Equal("northern lights", cleaned?.Search().Name);
        Assert.Equal(2023, cleaned?.Search().Year);
    }

    [Theory]
    [InlineData("video_unknown [tmdbid-123].mkv", "Tmdb", "123")]
    [InlineData("8xA12 {tmdb-123}", "Tmdb", "123")]
    [InlineData("disc_t00 [IMDBID-tt1234567]", "Imdb", "tt1234567")]
    [InlineData("badname [imdb=TT1234567]", "Imdb", "tt1234567")]
    public void CoverHintUsesOnlyAnExplicitValidatedIdAndNeverChangesIdentity(string name, string provider, string id)
    {
        var target = Film(name);
        var donor = Film("Completely different name");
        donor.Metadata.ProviderIds = new() { [provider] = id };
        var index = new MoviePosterIndex([target, donor]);
        Assert.Same(donor, index.Match(target));
        var lookup = TmdbCoverLookup.For(target);
        Assert.NotNull(lookup);
        var search = lookup.Value.Search();
        Assert.Equal(id, search.ProviderIds[provider]);
        Assert.True(string.IsNullOrEmpty(search.Name));
        Assert.True(string.IsNullOrEmpty(search.Path));
        Assert.True(MovieIdentity.Untagged(target));
        Assert.Equal(name, target.Metadata.Name);
        Assert.Single(target.GetSourcesSnapshot());
    }

    [Theory]
    [InlineData("video tmdbid-123")]
    [InlineData("video [tmdbid-123] [tmdb-124]")]
    [InlineData("video [tmdbid-123] [imdbid-tt1234567]")]
    [InlineData("video [imdbid-123]")]
    [InlineData("video [tmdbid-000]")]
    [InlineData("video [tmdbid-123}")]
    [InlineData("video [tmdbid-12345bad]")]
    [InlineData("video [tmdbid-tt1234567]")]
    [InlineData("https://example.com/[tmdbid-123]")]
    public void CoverHintRejectsBareConflictingMalformedAndAddressLabels(string name)
    {
        var target = Film(name);
        Assert.Null(CoverHint.Ids(target));
        Assert.Null(TmdbCoverLookup.For(target));
        Assert.Null(new MoviePosterIndex([Film("Unknown", "123")]).Match(target));
    }

    [Fact]
    public void CatalogIdsTakePrecedenceOverFilenameHints()
    {
        var movie = Film("unknown [tmdb-123]", "456");
        Assert.Equal("456", CoverHint.Ids(movie)?.Tmdb);
        Assert.Null(new MoviePosterIndex([Film("Unknown", "123")]).Match(movie));
        var series = Film("8xA {tvdb-123}", type: "Series");
        Assert.Equal("123", CoverHint.Ids(series)?.Tvdb);
        Assert.Null(TmdbCoverLookup.For(series));
    }

    [Fact]
    public void UncertainIdentityAndSplitOrLinkedSourcesAreNotGuessed()
    {
        var target = Film("Northern Lights");
        var donor = Film("Northern Lights", "123");
        var index = new MoviePosterIndex([target, donor]);
        target.SplitFromKey = "old";
        Assert.Null(index.Match(target));
        target.SplitFromKey = null;
        target.SingleSource()!.LinkedRevision = "revision";
        Assert.Null(index.Match(target));
        target.SingleSource()!.LinkedRevision = null;
        target.Metadata.ProviderIds = new() { ["Tmdb"] = "non-numeric" };
        Assert.Null(index.Match(target));
        Assert.Null(TmdbCoverLookup.For(target));
    }
}
