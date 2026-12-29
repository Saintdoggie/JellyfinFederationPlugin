using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations;
using MediaBrowser.Model.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Row = Jellyfin.Database.Implementations.Entities.MediaStreamInfo;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>Read one bounded page of persisted streams at a time, never across reconciliations.</summary>
internal static class ReconcileStreams
{
    internal const int BatchSize = 256;

    internal static async Task<List<Row>> ReadAsync(IDbContextFactory<JellyfinDbContext> factory, Guid[] ids, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token).ConfigureAwait(false);
        return await db.MediaStreamInfos.AsNoTracking().Where(s => ids.Contains(s.ItemId))
            .ToListAsync(token).ConfigureAwait(false);
    }

    internal static async IAsyncEnumerable<(T Item, ILookup<Guid, Row>? Streams)> Pages<T>(IEnumerable<T> source,
        Func<T, Guid?> playableId, Func<Guid[], CancellationToken, Task<List<Row>>>? read, ILogger logger,
        [EnumeratorCancellation] CancellationToken token)
    {
        foreach (var batch in source.Chunk(BatchSize))
        {
            token.ThrowIfCancellationRequested();
            ILookup<Guid, Row>? rows = null;
            if (read != null)
            {
                var ids = batch.Select(playableId).OfType<Guid>().Distinct().ToArray();
                if (ids.Length != 0)
                {
                    try
                    {
                        var records = await read(ids, token).ConfigureAwait(false);
                        rows = records.ToLookup(row => row.ItemId);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Never treat a failed page as an empty database. Fall back
                        // to the original Jellyfin read for this and remaining pages.
                        logger.LogWarning(ex, "[Federation] Using individual stream checks for this library");
                        read = null;
                    }
                }
            }
            foreach (var item in batch) yield return (item, rows);
        }
    }

    // Compare the fields Jellyfin stores, not presentation-only fields like
    // translated language labels, calculated titles or temporary delivery URLs.
    // TryPersistMediaStreams keeps the first occurrence of each stream index.
    internal static bool Same(IEnumerable<Row> stored, MediaStream[] expected)
    {
        var remaining = new Dictionary<int, MediaStream>(expected.Length);
        foreach (var track in expected) remaining.TryAdd(track.Index, track);
        foreach (var row in stored)
            if (!remaining.Remove(row.StreamIndex, out var track) || !SameTrack(row, track)) return false;
        return remaining.Count == 0;
    }

    private static bool SameTrack(Row row, MediaStream track)
        => (MediaStreamType)row.StreamType == track.Type && row.Codec == track.Codec && row.CodecTag == track.CodecTag
            && row.Language == track.Language && row.Title == track.Title && row.Comment == track.Comment
            && row.IsDefault == track.IsDefault && row.IsOriginal == track.IsOriginal && row.IsForced == track.IsForced
            && row.IsHearingImpaired.GetValueOrDefault() == track.IsHearingImpaired
            && row.IsExternal == track.IsExternal && row.Path == track.Path
            && row.BitRate == track.BitRate && row.BitDepth == track.BitDepth && row.SampleRate == track.SampleRate
            && row.ChannelLayout == track.ChannelLayout && row.Channels == track.Channels
            && row.Height == track.Height && row.Width == track.Width && row.AspectRatio == track.AspectRatio
            && row.Rotation == track.Rotation && row.IsAnamorphic == track.IsAnamorphic
            && row.IsInterlaced.GetValueOrDefault() == track.IsInterlaced && row.IsAvc == track.IsAVC
            && row.PixelFormat == track.PixelFormat && row.Level == (float?)track.Level && row.Profile == track.Profile
            && row.RefFrames == track.RefFrames && row.NalLengthSize == track.NalLengthSize
            && row.TimeBase == track.TimeBase && row.CodecTimeBase == track.CodecTimeBase
            && row.RealFrameRate == track.RealFrameRate && row.AverageFrameRate == track.AverageFrameRate
            && row.ColorPrimaries == track.ColorPrimaries && row.ColorSpace == track.ColorSpace
            && row.ColorTransfer == track.ColorTransfer && row.Hdr10PlusPresentFlag == track.Hdr10PlusPresentFlag
            && row.DvVersionMajor == track.DvVersionMajor && row.DvVersionMinor == track.DvVersionMinor
            && row.DvProfile == track.DvProfile && row.DvLevel == track.DvLevel
            && row.DvBlSignalCompatibilityId == track.DvBlSignalCompatibilityId && row.RpuPresentFlag == track.RpuPresentFlag
            && row.ElPresentFlag == track.ElPresentFlag && row.BlPresentFlag == track.BlPresentFlag;
}
