using System;
using Jellyfin.Plugin.Federation.Services;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public class MovieFileLabelTests
{
    [Theory]
    [InlineData("02 - 2 Red Cars [2003]", "2 Red Cars", 2003, 6)]
    [InlineData("06 - Fast And Funny 6 [2003]", "Fast & Funny 6", 2003, 1)]
    [InlineData("05 - Fast Five [2003]", "Fast Five", 2003, 72)]
    [InlineData("Example (Widescreen)", "Example", 2025, 1)]
    [InlineData("Example-C1 T00", "Example", 2025, 0)]
    [InlineData("Example: Part 2-X1 T00", "Example - Part 2", 2025, 3)]
    [InlineData("Example 50th Anniversary Edition T00", "Example", 2025, 0)]
    [InlineData("Marvel’s Example- Part 2 -", "Example: Part 2", 2025, 0)]
    [InlineData("Example- Part 2-FPL_MainFeature_t11", "Example: Part 2", 2025, 0)]
    [InlineData("Example (Live Action)", "Example", 2025, 0)]
    [InlineData("Example ENG + PTBR AUDIO", "Example", 2003, 0)]
    [InlineData("Example 2049 (2003)", "Example 2049", 2003, 1)]
    public void FileLabelMatchesOneFullTitle(string label, string title, int year, int difference)
    {
        var wanted = MovieIdentity.From(title, 2003, TimeSpan.FromMinutes(105).Ticks);
        var raw = MovieIdentity.From(label, year, wanted.Ticks + TimeSpan.FromSeconds(difference).Ticks);
        Assert.True(raw.Matches(wanted));
        Assert.True(wanted.Matches(raw));
    }

    [Fact]
    public void EmptyNumberedFilenameDoesNotThrowOrMatch()
    {
        var raw = MovieIdentity.From("01 - [2020]", 2020, TimeSpan.FromMinutes(50).Ticks);
        Assert.False(raw.Matches(MovieIdentity.From("01", 2020, raw.Ticks)));
    }

    [Theory]
    [InlineData("02 - Red Cars 2 [2003]", "Red Cars", 2003, 2)]
    [InlineData("02 - Red Cars [2009]", "Red Cars", 2009, 2)]
    [InlineData("Example Theatrical", "Example", 2025, 0)]
    [InlineData("Example Extended T00", "Example", 2025, 0)]
    [InlineData("Red Cars [2009] T00", "Red Cars", 2009, 0)]
    [InlineData("Red Cars 2049", "Red Cars", 2003, 0)]
    [InlineData("Red Cars 3-C1 T00", "Red Cars 2", 2003, 0)]
    [InlineData("Red Cars (Extended Cut)", "Red Cars", 2003, 1100)]
    [InlineData("Red Cars", "Red Cars", 2009, 1)]
    [InlineData("Making of Red Cars", "Red Cars", 2003, 0)]
    [InlineData("Cars [2003]", "Red Cars", 2003, 1)]
    [InlineData("Red Cars Part III", "Red Cars Part II", 2003, 0)]
    [InlineData("Red Cars X1", "Red Cars", 2003, 0)]
    [InlineData("Red Cars C1", "Red Cars", 2003, 0)]
    public void KeepsSequelYearsAndDifferentMoviesApart(string label, string title, int year, int difference)
    {
        var wanted = MovieIdentity.From(title, 2003, TimeSpan.FromMinutes(105).Ticks);
        var raw = MovieIdentity.From(label, year, wanted.Ticks + TimeSpan.FromSeconds(difference).Ticks);
        Assert.False(raw.Matches(wanted));
    }
}