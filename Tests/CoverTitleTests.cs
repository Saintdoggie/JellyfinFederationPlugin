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
        Assert.Equal("blade runner 2049", CoverTitle.Parse("Blade Runner 2049 (2017)", 2017)?.Name);
        Assert.Equal("1917", CoverTitle.Parse("1917 (2019)", 2019)?.Name);
    }

    private readonly FederationItemCache _cache = new(NullLogger<FederationItemCache>.Instance);
    private FederatedCacheEntry Film(string name, string? id = null, string mapping = "Movies", string type = "Movie")
        => _cache.UpsertRaw(mapping, Guid.NewGuid().ToString(), Guid.NewGuid(), new BaseItemDto
        {
            Name = name, ProductionYear = 2023, RunTimeTicks = TimeSpan.FromMinutes(124).Ticks,
            ProviderIds = id == null ? null : new() { ["Tmdb"] = id }
        }, 0, type);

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
