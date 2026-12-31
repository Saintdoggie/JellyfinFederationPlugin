using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>Optional original-file chapters for one authorized full catalog page.</summary>
internal sealed class FederationChapters
{
    internal const int MaxPerItem = 128;
    private const int MaxRows = 8192;
    private readonly Dictionary<Guid, (JsonObject Item, long Duration)> _items = new();

    internal static string? CleanName(string? input)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Length > 96) return null;
        if (input.Any(c => !char.IsLetterOrDigit(c) && !" -'’,!()?–—".Contains(c))) return null;
        return input.Trim();
    }

    // Check before compacting strips source ids and before a denied alternate
    // is filtered out. Never infer a timeline from a matching title.
    internal void Consider(Guid id, JsonObject item)
    {
        if (id == Guid.Empty || _items.Count >= 512 || item["Type"]?.ToString() is not ("Movie" or "Episode")
            || !Guid.TryParse(item["Id"]?.ToString(), out var itemId) || itemId != id
            || item.ContainsKey("LinkedRevision")
            || item["MediaSourceCount"] is { } count && count.ToString() != "1"
            || item["MediaSources"] is not JsonArray { Count: 1 } sources || sources[0] is not JsonObject file
            || !Guid.TryParse(file["Id"]?.ToString(), out var sourceId) || sourceId != id
            || !long.TryParse(item["RunTimeTicks"]?.ToString(), out var duration) || duration <= 0
            || !long.TryParse(file["RunTimeTicks"]?.ToString(), out var runtime) || runtime != duration)
            return;
        _items.TryAdd(id, (item, duration));
    }

    internal async Task AttachAsync(IServiceProvider services, CancellationToken cancellation)
    {
        if (_items.Count == 0) return;
        try
        {
            if (services?.GetService<IDbContextFactory<JellyfinDbContext>>() is not { } factory) return;
            await using var db = await factory.CreateDbContextAsync(cancellation).ConfigureAwait(false);
            var ids = _items.Keys.ToArray();
            var rows = await db.Chapters.AsNoTracking().Where(c => ids.Contains(c.ItemId))
                .Select(c => new { c.ItemId, c.StartPositionTicks, c.Name })
                .Take(MaxRows + 1).ToListAsync(cancellation).ConfigureAwait(false);
            if (rows.Count > MaxRows) return;
            foreach (var group in rows.GroupBy(c => c.ItemId))
                Attach(group.Key, group.Select(c => (c.StartPositionTicks, (string?)c.Name)));
        }
        catch (Exception) when (!cancellation.IsCancellationRequested)
        {
            // A host without chapter support still serves the normal catalog.
        }
    }

    internal void Attach(Guid id, IEnumerable<(long Start, string? Name)> rows)
    {
        if (!_items.TryGetValue(id, out var target)) return;
        var chapters = new JsonArray();
        long last = -1;
        foreach (var row in rows.OrderBy(r => r.Start))
        {
            if (row.Start <= last || row.Start >= target.Duration) continue;
            if (chapters.Count == MaxPerItem) return;
            last = row.Start;
            chapters.Add(new JsonObject
            {
                ["StartPositionTicks"] = row.Start,
                ["Name"] = CleanName(row.Name) ?? $"Chapter {chapters.Count + 1}"
            });
        }
        if (chapters.Count == 0 || target.Item["MediaSources"] is not JsonArray { Count: 1 }) return;
        // CompactItem deliberately strips the source ID. Send only the
        // confirmed original ID alongside the sanitized chapter list.
        target.Item["ChapterSourceId"] = id.ToString("N");
        target.Item["Chapters"] = chapters;
    }
}
