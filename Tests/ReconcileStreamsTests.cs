using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Row = Jellyfin.Database.Implementations.Entities.MediaStreamInfo;
using Kind = Jellyfin.Database.Implementations.Entities.MediaStreamTypeEntity;

namespace Jellyfin.Plugin.Federation.Tests;

public class ReconcileStreamsTests
{
    private static Row Video(Guid id) => new()
    {
        Item = null!, ItemId = id, StreamType = (Kind)MediaStreamType.Video, StreamIndex = 0,
        Codec = "hevc", Level = 123.4f, Width = 3840, DvProfile = 7, Hdr10PlusPresentFlag = true
    };

    [Fact]
    public async Task OneThousandItemsUseFourFreshReadsAndMissingRowsStillNeedRepair()
    {
        var ids = Enumerable.Range(0, 1000).Select(_ => Guid.NewGuid()).ToArray();
        var calls = 0;
        Task<List<Row>> Load(Guid[] batch, CancellationToken token)
        {
            calls++;
            Assert.InRange(batch.Length, 1, 256);
            return Task.FromResult(batch.Where(id => id != ids[37]).Select(Video).ToList());
        }
        var repairs = new List<Guid>();
        await foreach (var (id, rows) in ReconcileStreams.Pages(ids, id => id, Load, NullLogger.Instance, default))
        {
            var track = new MediaStream { Type = MediaStreamType.Video, Index = 0, Codec = "hevc", Level = 123.4,
                Width = 3840, DvProfile = 7, Hdr10PlusPresentFlag = true };
            if (!ReconcileStreams.Same(rows![id], [track])) repairs.Add(id);
        }
        Assert.Equal(4, calls);
        Assert.Equal(ids[37], Assert.Single(repairs));
    }

    [Fact]
    public async Task FailureSignalsIndividualReadsRatherThanTreatingDataAsMissing()
    {
        var ids = Enumerable.Range(0, 1000).Select(_ => Guid.NewGuid()).ToArray();
        int calls = 0, fallbacks = 0;
        Task<List<Row>> Load(Guid[] batch, CancellationToken token)
        {
            if (++calls == 2) throw new InvalidOperationException();
            return Task.FromResult(batch.Select(Video).ToList());
        }
        await foreach (var (id, rows) in ReconcileStreams.Pages(ids, id => id, Load, NullLogger.Instance, default))
        {
            if (rows == null) fallbacks++;
            else Assert.Equal(id, Assert.Single(rows[id]).ItemId);
        }
        Assert.Equal(2, calls);
        Assert.Equal(744, fallbacks);
    }

    [Fact]
    public void ComparePersistedFieldsAndUseTheSameFirstIndexAsJellyfinWriter()
    {
        var id = Guid.NewGuid();
        var picture = Video(id);
        var subs = new Row { Item = null!, ItemId = id, StreamType = (Kind)MediaStreamType.Subtitle,
            StreamIndex = 9, Language = "eng", IsHearingImpaired = true, IsForced = true, IsExternal = true,
            Path = "federation-external-stream:9" };
        var video = new MediaStream { Type = MediaStreamType.Video, Index = 0, Codec = "hevc", Level = 123.4,
            Width = 3840, DvProfile = 7, Hdr10PlusPresentFlag = true };
        var subtitle = new MediaStream { Type = MediaStreamType.Subtitle, Index = 9, Language = "eng", IsForced = true,
            IsHearingImpaired = true, IsExternal = true, Path = subs.Path, DeliveryUrl = "transient" };
        bool Matches() => ReconcileStreams.Same([subs, picture], [video, subtitle, new MediaStream { Index = 9 }]);
        Assert.True(Matches());
        Assert.False(ReconcileStreams.Same([subs, picture, picture], [video, subtitle]));
        picture.DvProfile = 8;
        Assert.False(Matches());
        picture.DvProfile = 7;
        subtitle.Language = "spa";
        Assert.False(Matches());
        subtitle.Language = "eng";
        subtitle.IsHearingImpaired = false;
        Assert.False(Matches());
        subtitle.IsHearingImpaired = true;
        subtitle.IsForced = false;
        Assert.False(Matches());
        subtitle.IsForced = true;
        subtitle.Path = null;
        Assert.False(Matches());
        Assert.False(ReconcileStreams.Same([subs], []));
        Assert.True(ReconcileStreams.Same([], []));
    }
}
