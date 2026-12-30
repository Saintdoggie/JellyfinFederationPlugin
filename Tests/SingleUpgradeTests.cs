using System;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

[Collection("PluginInstance")]
public sealed class SingleUpgradeTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void CapIsOnlyACeilingAndTransferFreshnessIsIndependentOfProbes()
    {
        var clock = new Clock();
        var ranking = new AdaptiveSourceRanking(clock);
        Assert.Null(ranking.BudgetMbps("one", null, 10));
        Assert.Null(ranking.BudgetMbps("one", double.NaN, 5));
        Assert.Equal(8, ranking.BudgetMbps("one", 10, null));
        Assert.Equal(0, ranking.BudgetMbps("one", 0.9, 5));
        ranking.ObserveTransfer("one", 5_000_000, TimeSpan.FromSeconds(2)); // 20 Mbps
        Assert.Equal(16, ranking.BudgetMbps("one", null, null));
        Assert.Equal(8, ranking.BudgetMbps("one", 10, 20));
        Assert.Equal(16, ranking.BudgetMbps("one", 100, 20));
        Assert.Equal(3, ranking.BudgetMbps("one", 100, 3));
        clock.Now += TimeSpan.FromMinutes(5);
        ranking.ObserveProbe("one", true);
        Assert.Null(ranking.BudgetMbps("one", null, 10));
        Assert.Equal(80, ranking.BudgetMbps("one", 100, null));
    }

    private static RemoteServer Owner() => new()
    {
        Id = Guid.NewGuid().ToString(), FederationId = Guid.NewGuid().ToString(),
        Enabled = true, Kind = ServerKind.Jellyfin, StreamingMode = StreamingMode.Direct,
        Url = "https://peer.example", ApiKey = Guid.NewGuid().ToString()
    };

    internal static BaseItemDto Film(int height, int bitrate) => new()
    {
        Id = Guid.NewGuid(), Name = "Film", RunTimeTicks = TimeSpan.FromMinutes(90).Ticks,
        ProviderIds = new() { ["Imdb"] = "tt1234567" },
        MediaStreams = [
            new MediaStream { Index = 0, Type = MediaStreamType.Video, Width = height * 16 / 9, Height = height, BitRate = bitrate },
            new MediaStream { Index = 1, Type = MediaStreamType.Audio, Language = "eng", IsDefault = true }
        ]
    };

    private static SingleUpgradeSource Copy(RemoteServer server, Action<FederatedSource>? change = null,
        bool automatic = true, bool useOwner = true)
    {
        var film = Film(720, 3_000_000);
        var source = new FederatedSource
        {
            ServerId = server.Id, RemoteItemId = film.Id, RunTimeTicks = film.RunTimeTicks,
            TimelineName = film.Name, MediaStreams = film.MediaStreams, HasCurrentMediaStreams = true,
            RecoveryIdentity = PlaybackRecoveryIdentity.From(film, "Movie")
        };
        change?.Invoke(source);
        return SingleUpgradeSource.Describe(source, server, "Movie", Guid.NewGuid(), automatic,
            useOwner, PlaybackRecoveryIdentity.AdaptiveTag(source), 3_000_000);
    }

    [Fact]
    public void ConversionNeedsOwnerConfirmationAndConsentInTheRightDirection()
    {
        var owner = Owner();
        Assert.False(Copy(owner).CanConvert);
        owner.AllowRemoteTranscode = false;
        PeerTranscodeCapability.Record(owner.Id, true);
        Assert.True(Copy(owner).CanConvert);
        Assert.False(Copy(owner, useOwner: false).CanConvert);
        PeerTranscodeCapability.RecordRefusal(owner.Id);
        Assert.False(Copy(owner).CanConvert);
    }

    [Fact]
    public void InitialPairNeedsTwoIndependentOwnersAndExactTimeline()
    {
        var server = Owner();
        var first = Copy(server);
        var second = Copy(Owner());
        var pair = SingleUpgradeSource.Eligible([first, second]);
        Assert.Equal(2, pair.Auto.Count);
        Assert.Equal(2, pair.Fallback.Count);
        Assert.NotEqual(server.FederationId, first.OwnerKey);
        var survivor = SingleUpgradeSource.Eligible([first]);
        Assert.Empty(survivor.Auto);
        Assert.Same(first.Source, Assert.Single(survivor.Fallback));
        var duplicate = Owner();
        duplicate.FederationId = server.FederationId.ToUpperInvariant();
        var ambiguous = SingleUpgradeSource.Eligible([first, Copy(duplicate), second]);
        Assert.Empty(ambiguous.Auto);
        Assert.Same(second.Source, Assert.Single(ambiguous.Fallback));
    }

    [Theory]
    [InlineData("grouped")]
    [InlineData("linked")]
    [InlineData("borrowed")]
    [InlineData("paired")]
    [InlineData("proxy")]
    [InlineData("account")]
    [InlineData("obsolete")]
    [InlineData("multiple")]
    [InlineData("silent")]
    [InlineData("unknown")]
    [InlineData("ambiguous")]
    [InlineData("revision")]
    [InlineData("missing-id")]
    public void NoAutomaticOrEmergencyEligibilityWithoutIndividualProof(string reason)
    {
        var owner = Owner();
        switch (reason)
        {
            case "linked": owner.Linked = true; break;
            case "borrowed": owner.ViaLinkedServerId = "other"; break;
            case "paired": owner.Paired = true; break;
            case "proxy": owner.StreamingMode = StreamingMode.Proxy; break;
            case "account": owner.Kind = ServerKind.JellyfinAccount; break;
        }
        var denied = Copy(owner, source =>
        {
            var tracks = source.MediaStreams!;
            switch (reason)
            {
                case "obsolete": source.HasCurrentMediaStreams = false; break;
                case "multiple": source.MediaStreams = [.. tracks, new MediaStream { Type = MediaStreamType.Video, Index = 2 }]; break;
                case "silent": source.MediaStreams = [tracks[0]]; break;
                case "unknown": tracks[1].Language = "und"; break;
                case "ambiguous": source.MediaStreams = [.. tracks, new MediaStream { Type = MediaStreamType.Audio, Language = "eng", Index = 2 }]; break;
                case "revision": source.LinkedRevision = "changed"; break;
                case "missing-id": source.RecoveryIdentity = null; break;
            }
        }, automatic: reason != "grouped");
        var result = SingleUpgradeSource.Eligible([Copy(Owner()), denied]);
        Assert.Empty(result.Auto);
        Assert.DoesNotContain(denied.Source, result.Fallback);
    }

    [Theory]
    [InlineData("duration")]
    [InlineData("episode")]
    [InlineData("cut")]
    [InlineData("provider")]
    [InlineData("language")]
    public void ASecondFileIsNotEnoughEvidence(string reason)
    {
        var other = Copy(Owner(), source =>
        {
            var id = source.RecoveryIdentity!;
            switch (reason)
            {
                case "duration":
                    source.RunTimeTicks += TimeSpan.FromMilliseconds(251).Ticks;
                    source.RecoveryIdentity = id with { Duration = source.RunTimeTicks!.Value };
                    break;
                case "episode": source.RecoveryIdentity = id with { Episode = 2 }; break;
                case "cut": source.RecoveryIdentity = id with { Cut = "extended" }; break;
                case "provider": source.RecoveryIdentity = id with { Imdb = "7654321" }; break;
                case "language": source.MediaStreams![1].Language = "ita"; break;
            }
        });
        Assert.Empty(SingleUpgradeSource.Eligible([Copy(Owner()), other]).Auto);
    }
}
