using System;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Entities.Movies;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public sealed class ContinuityIntegrationTests
{
    [Theory]
    [InlineData("Workprint v2")]
    [InlineData("Director's Cut")]
    [InlineData("Rare")]
    [InlineData("DirectorsCut")]
    [InlineData("Alternate Ending B")]
    public void FileOnlyEditionEvidenceVetoesAutomaticReplay(string label)
    {
        var original = PlaybackRecoveryTests.Movie(Guid.NewGuid());
        var alternate = PlaybackRecoveryTests.Movie(Guid.NewGuid());
        alternate.MediaSources![0].Name = label;
        var a = PlaybackRecoveryIdentity.From(original, "Movie")!;
        var b = PlaybackRecoveryIdentity.From(alternate, "Movie");
        Assert.False(a.Matches(b));
    }

    [Fact]
    public void DoubleEpisodeIsNotAReplacementForSingleEpisode()
    {
        var e = PlaybackRecoveryTests.Movie(Guid.NewGuid());
        e.ParentIndexNumber = 1;
        e.IndexNumber = 2;
        var single = PlaybackRecoveryIdentity.From(e, "Episode")!;
        e.IndexNumberEnd = 3;
        Assert.False(single.Matches(PlaybackRecoveryIdentity.From(e, "Episode")));
    }

    [Theory]
    [InlineData("Rare")]
    [InlineData("VHS")]
    public void ProgressRecognizesUncommonEditionLabels(string label)
    {
        var m = new Movie { Name = "Sample", RunTimeTicks = TimeSpan.FromMinutes(100).Ticks, ProviderIds = new() { ["Imdb"] = "tt0123456" } };
        var regular = WatchProgressIdentity.From(m, _ => null)!;
        m.Path = "/media/Sample." + label + ".mkv";
        Assert.False(regular.Matches(WatchProgressIdentity.From(m, _ => null)));
    }
}
