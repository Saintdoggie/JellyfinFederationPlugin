using System;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class WatchProgressIdentityTests
{
    private static Movie Film(string name = "Sample") => new()
    {
        Id = Guid.NewGuid(), Name = name, RunTimeTicks = TimeSpan.FromMinutes(90).Ticks,
        ProviderIds = new(StringComparer.Ordinal) { ["tmdb"] = "123", ["Imdb"] = "tt0123456" }
    };

    [Fact]
    public void EpisodesNeedSeriesAndEpisodeIdentityAndExactNumbering()
    {
        var series = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["Tvdb"] = "333" } };
        var episode = new Episode { Id = Guid.NewGuid(), Name = "Pilot", SeriesId = series.Id,
            ProviderIds = Film().ProviderIds, ParentIndexNumber = 1, IndexNumber = 1, RunTimeTicks = Film().RunTimeTicks };
        WatchProgressIdentity? Read() => WatchProgressIdentity.From(episode, id => id == series.Id ? series : null);
        var source = Assert.IsType<WatchProgressIdentity>(Read());
        Assert.True(source.Matches(Read()));
        Assert.False(source.Matches(WatchProgressIdentity.From(Film(), _ => null)));
        episode.IndexNumberEnd = 2;
        Assert.False(source.Matches(Read()));
        episode.IndexNumberEnd = null;
        episode.ParentIndexNumber = 2;
        Assert.False(source.Matches(Read()));
        episode.ParentIndexNumber = 1;
        episode.IndexNumber = null;
        Assert.False(source.Matches(Read()));
        episode.IndexNumber = 1;
        series.ProviderIds["Tvdb"] = "444";
        Assert.False(source.Matches(Read()));
        episode.SeriesId = Guid.Empty;
        Assert.False(source.Matches(Read()));
    }

    [Theory]
    [InlineData("Sample - Extended", "Sample - Extended Cut", true)]
    [InlineData("Theatrical", "Extended", false)]
    [InlineData("Theatrical 1080p", "Theatrical 1080p Alternate Ending", false)]
    [InlineData("Director’s cut", "Sample", false)]
    [InlineData("Workprint", "Theatrical", false)]
    [InlineData("Sample", "Sample.DirectorsCut", false)]
    [InlineData("Sample", "Sample-TheatricalCut", false)]
    [InlineData("Sample", "Sample.AltEnding", false)]
    [InlineData("Sample", "Sample.ExtendedEdition", false)]
    [InlineData("Sample", "Sample.DC.1080p", false)]
    [InlineData("Alternate ending", "Original ending", false)]
    [InlineData("Alternate ending A", "Alternate ending B", false)]
    [InlineData("Sample - Special Edition 2001", "Sample - Special Edition 2004", false)]
    [InlineData("Sample - International Cut", "Sample - International Edition", false)]
    [InlineData("Sample", "Sample", true)]
    public void SameRuntimeIsNotEnough(string a, string b, bool expected)
    {
        var source = WatchProgressIdentity.From(Film(a), _ => null)!;
        var dest = Film(b);
        dest.RunTimeTicks += TimeSpan.FromSeconds(1).Ticks;
        Assert.Equal(expected, source.Matches(WatchProgressIdentity.From(dest, _ => null)));
    }

    [Fact]
    public void RejectsConflictsNameOnlyMissingAndDifferentRuntimeAndFilenameCut()
    {
        var movie = Film();
        var source = WatchProgressIdentity.From(movie, _ => null)!;
        bool Match() => source.Matches(WatchProgressIdentity.From(movie, _ => null));
        movie.Path = "/media/Sample - Directors.Cut.1080p.mkv";
        Assert.False(Match());
        movie.Path = null;
        movie.LocalAlternateVersions = ["Other version.mkv"];
        Assert.False(Match());
        movie.LocalAlternateVersions = [];
        movie.ProviderIds["Imdb"] = "tt1123456";
        Assert.False(Match());
        movie.ProviderIds.Remove("Imdb");
        Assert.True(Match());
        movie.RunTimeTicks += TimeSpan.FromSeconds(40).Ticks;
        Assert.False(Match());
        movie.RunTimeTicks = null;
        Assert.False(Match());
        movie.RunTimeTicks = source.Runtime;
        movie.ProviderIds.Clear();
        Assert.False(Match());
    }
}
