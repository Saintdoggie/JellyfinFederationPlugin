using System;
using System.Collections.Generic;
using System.Threading;
using Jellyfin.Data.Enums;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>One account, one recursive library read. Never resolve parents from a previous sync.</summary>
internal sealed class FlexCatalogSnapshot
{
    private readonly HashSet<Guid> _seen = new();
    private readonly Dictionary<Guid, BaseItemDto> _series = new();
    private readonly Dictionary<Guid, BaseItemDto> _seasons = new();
    private readonly List<BaseItemDto> _media = new();

    internal bool Add(BaseItemDto item, out bool included)
    {
        included = false;
        if (item.Id == Guid.Empty || !_seen.Add(item.Id)) return false;
        if (item.Type is not (BaseItemKind.Movie or BaseItemKind.Episode or BaseItemKind.Season or BaseItemKind.Series)) return false;
        // Count these rows for paging/duplicate checks, but never import an
        // upstream placeholder as a real file or loop another federation.
        if (!PeerCatalogPage.IsOwned(item)
            || (item.Type is BaseItemKind.Movie or BaseItemKind.Episode && item.LocationType == LocationType.Virtual)) return true;
        if (item.ParentId == Guid.Empty) item.ParentId = null;
        if (item.SeriesId == Guid.Empty) item.SeriesId = null;
        if (item.SeasonId == Guid.Empty) item.SeasonId = null;
        included = true;
        switch (item.Type)
        {
            case BaseItemKind.Series:
                _series.Add(item.Id, item);
                break;
            case BaseItemKind.Season:
                _seasons.Add(item.Id, item);
                break;
            default:
                _media.Add(item);
                break;
        }

        return true;
    }

    // A number is not an identity if the same stock parent lists multiple
    // distinct seasons or episodes at that number. Keep all their native IDs,
    // including the first one, independently of page or refresh order.
    internal static HashSet<Guid> CollidingChildIds(IReadOnlyList<ExternalItem> items, CancellationToken ct)
    {
        var first = new Dictionary<(Guid Parent, int Number), Guid>();
        var collisions = new HashSet<Guid>();
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            if (item.Dto is not { Type: BaseItemKind.Episode or BaseItemKind.Season, ParentId: Guid parent, IndexNumber: int number } dto) continue;
            if (first.TryAdd((parent, number), dto.Id)) continue;
            collisions.Add(first[(parent, number)]);
            collisions.Add(dto.Id);
        }

        return collisions;
    }

    internal IReadOnlyList<ExternalItem>? Complete(CancellationToken ct)
    {
        // First collect all exact links. A later episode can supply a missing
        // series or index on its season, but siblings must agree on both.
        foreach (var episode in _media)
        {
            ct.ThrowIfCancellationRequested();
            if (episode.Type != BaseItemKind.Episode) continue;
            if (episode.ParentId is Guid parent)
            {
                // A flat show can have the series itself as physical parent.
                if (_series.ContainsKey(parent))
                {
                    episode.SeriesId ??= parent;
                    if (episode.SeriesId != parent) return null;
                }
                else
                {
                    episode.SeasonId ??= parent;
                    if (episode.SeasonId != parent) return null;
                }
            }

            if (episode.SeasonId is not Guid seasonId) continue;
            if (!_seasons.TryGetValue(seasonId, out var season)) return null;
            season.SeriesId ??= episode.SeriesId;
            season.IndexNumber ??= episode.ParentIndexNumber;
            if (string.IsNullOrWhiteSpace(season.Name)) season.Name = episode.SeasonName;
            if ((episode.SeriesId.HasValue && episode.SeriesId != season.SeriesId)
                || (episode.ParentIndexNumber.HasValue && episode.ParentIndexNumber != season.IndexNumber)) return null;
        }

        var items = new List<ExternalItem>(_seen.Count);
        void Append(BaseItemDto dto) => items.Add(new ExternalItem(dto, dto.Id.ToString("N")));
        foreach (var series in _series.Values)
        {
            ct.ThrowIfCancellationRequested();
            Append(series);
        }

        var numbered = new Dictionary<(Guid Series, int Number), Guid>();
        foreach (var season in _seasons.Values)
        {
            ct.ThrowIfCancellationRequested();
            season.SeriesId ??= season.ParentId;
            if (season.SeriesId is not Guid seriesId || !_series.TryGetValue(seriesId, out var series)
                || (season.ParentId.HasValue && season.ParentId != seriesId)) return null;
            season.ParentId = seriesId;
            if (string.IsNullOrWhiteSpace(season.SeriesName)) season.SeriesName = series.Name;
            if (string.IsNullOrWhiteSpace(season.Name))
                season.Name = season.IndexNumber.HasValue ? $"Season {season.IndexNumber}" : "Season";
            if (season.IndexNumber is int number && !numbered.TryAdd((seriesId, number), season.Id))
                numbered[(seriesId, number)] = Guid.Empty; // No unique match by number.
            Append(season);
        }

        foreach (var item in _media)
        {
            ct.ThrowIfCancellationRequested();
            if (item.Type == BaseItemKind.Episode)
            {
                if (!item.SeasonId.HasValue && item.SeriesId is Guid seriesId && item.ParentIndexNumber is int number
                    && numbered.TryGetValue((seriesId, number), out var match)) item.SeasonId = match;
                if (item.SeasonId is not Guid seasonId || !_seasons.TryGetValue(seasonId, out var season)) return null;
                item.ParentId = season.Id;
                item.SeriesId = season.SeriesId;
                if (string.IsNullOrWhiteSpace(item.SeriesName)) item.SeriesName = season.SeriesName;
                if (string.IsNullOrWhiteSpace(item.SeasonName)) item.SeasonName = season.Name;
                item.ParentIndexNumber = season.IndexNumber;
            }

            Append(item);
        }

        return items;
    }
}
