using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Federation.Services;

// Native clients may ask for sources and download flags together. Resolve the
// exact IDs on their authorized page once. Never store a viewer's permissions,
// an offer, or a media URL beyond the result being rendered.
internal sealed class FederationBrowseItems
{
    internal const int BatchSize = 500;
    private static readonly object Key = new();
    private readonly object _result;
    private readonly ILibraryManager _library;
    private readonly Dictionary<Guid, BaseItem?> _items = new();

    private FederationBrowseItems(object result, ILibraryManager library)
    {
        _result = result;
        _library = library;
    }

    internal static IEnumerable<(BaseItemDto Dto, BaseItem? Item)> Resolve(
        ResultExecutingContext context, ILibraryManager library, IEnumerable<BaseItemDto> candidates)
    {
        var request = context.HttpContext.Items;
        if (request[Key] is not FederationBrowseItems page || !ReferenceEquals(page._result, context.Result)
            || !ReferenceEquals(page._library, library))
            request[Key] = page = new FederationBrowseItems(context.Result, library);

        foreach (var batch in candidates.Chunk(BatchSize))
        {
            if (context.HttpContext.RequestAborted.IsCancellationRequested) yield break;
            var missing = batch.Select(dto => dto.Id).Where(id => id != Guid.Empty && !page._items.ContainsKey(id)).Distinct().ToArray();
            if (page._items.Count + missing.Length > BatchSize)
            {
                page._items.Clear();
                missing = batch.Select(dto => dto.Id).Where(id => id != Guid.Empty).Distinct().ToArray();
            }

            page.Load(missing);
            foreach (var dto in batch)
                yield return (dto, page._items.GetValueOrDefault(dto.Id));
        }
    }

    private void Load(Guid[] ids)
    {
        if (ids.Length == 0) return;
        if (ids.Length == 1)
        {
            _items[ids[0]] = _library.GetItemById(ids[0]);
            return;
        }

        // A missing item stays missing. Grouping by presentation key would
        // silently substitute the primary for an alternate in Continue Watching.
        var rows = _library.GetItemList(new InternalItemsQuery
        {
            ItemIds = ids,
            GroupByPresentationUniqueKey = false,
            EnableTotalRecordCount = false,
            Recursive = true
        });
        foreach (var id in ids) _items[id] = null;
        foreach (var row in rows)
            if (_items.ContainsKey(row.Id)) _items[row.Id] = row;
    }
}
