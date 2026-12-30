using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Federation.Configuration;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>Only source labels and availability. No sessions, playback URLs, or user data.</summary>
internal sealed class CatalogProjection
{
    // At most one immutable result for a live cache. Revalidate every source and
    // capability before reusing it, including in-place changes between syncs.
    private static readonly ConditionalWeakTable<FederationItemCache, CatalogProjection> Projections = new();
    internal static CatalogProjection For(FederationItemCache cache)
        => Projections.GetValue(cache, static _ => new CatalogProjection());

    internal sealed record SourceGroup(
        [property: JsonPropertyName("label")] string Label,
        [property: JsonPropertyName("ids")] List<string> Ids);

    internal sealed record Snapshot(Dictionary<string, string> Items, List<string> UnavailableIds,
        bool HasFriends, bool HasFlex, int OfflineSources, string Tag)
    {
        private SourceGroup[]? _groups;
        internal string GroupedTag { get; } = $"W/\"{Guid.NewGuid():N}\"";

        // Group the final visible labels, never the raw source rows. A 304
        // needs no grouping. Reuse ID strings and keep label case intact.
        internal SourceGroup[] Groups(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _groups) is { } prior) return prior;
            var groups = new Dictionary<string, SourceGroup>(StringComparer.Ordinal);
            foreach (var (id, label) in Items)
            {
                token.ThrowIfCancellationRequested();
                if (!groups.TryGetValue(label, out var group))
                    groups[label] = group = new(label, []);
                group.Ids.Add(id);
            }
            var result = groups.Values.ToArray();
            return Interlocked.CompareExchange(ref _groups, result, null) ?? result;
        }
    }
    private readonly record struct Card(string Key, string Type, string Id, string? Label);
    private sealed record Published(List<Card> Cards, Snapshot Result);
    private Published? _last;

    internal static Snapshot Build(IEnumerable<FederatedCacheEntry> entries, IEnumerable<RemoteServer> servers,
        Func<string, ServerReachability> reach, Func<FederatedCacheEntry, Guid> localId)
        => new CatalogProjection().Read(entries, servers, reach, localId);

    internal Snapshot Read(IEnumerable<FederatedCacheEntry> entries, IEnumerable<RemoteServer> servers,
        Func<string, ServerReachability> reach, Func<FederatedCacheEntry, Guid> localId,
        HashSet<string>? hidden = null, CancellationToken cancellationToken = default)
    {
        var live = new Dictionary<string, (string Name, bool Online)>(StringComparer.OrdinalIgnoreCase);
        bool hasFriends = false, hasFlex = false;
        int offline = 0;
        foreach (var server in servers)
        {
            if (!server.Enabled || LinkCatalog.IsHiddenLinkedSource(server) || string.IsNullOrEmpty(server.Id)) continue;
            if (server.Kind == ServerKind.Jellyfin && !FriendPrivacyPolicy.Active(server)) continue;
            var friend = FriendLibrary.Direct(server);
            var flex = FlexPrivacy.IsFlex(server);
            hasFriends |= friend;
            hasFlex |= flex;
            var state = reach(server.Id);
            if (state == ServerReachability.Offline)
            {
                if (friend || flex) offline++;
                continue;
            }
            live[server.Id] = (server.Name ?? string.Empty, state == ServerReachability.Online);
        }

        var prior = Volatile.Read(ref _last);
        List<Card>? changed = null;
        int n = 0, previousIndex = 0;
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (hidden != null && (hidden.Contains(entry.Key)
                || entry.SplitFromKey is string parent && hidden.Contains(parent))) continue;
            var label = SourceLabel(entry, live);
            var previous = prior != null && previousIndex < prior.Cards.Count ? prior.Cards[previousIndex] : default;
            // A single removed/hidden card shifts the entire suffix. Look a few
            // places ahead for a deletion, or leave the old cursor in place for
            // an insertion. A miss simply computes the ID. Never reuse by position.
            if (prior != null && previous.Key != entry.Key)
            {
                var end = Math.Min(previousIndex + 9, prior.Cards.Count);
                for (int i = previousIndex + 1; i < end; i++)
                {
                    if (prior.Cards[i].Key != entry.Key) continue;
                    previous = prior.Cards[i];
                    previousIndex = i;
                    break;
                }
            }
            bool sameKey = previous.Key == entry.Key;
            bool same = sameKey && previous.Type == entry.ItemType;
            if (same && previous.Label == label && previousIndex == n)
            {
                changed?.Add(previous);
            }
            else
            {
                if (changed == null)
                {
                    // Reserve the previous size with room for new cards. Avoid
                    // repeated full-list growth after an early difference.
                    var capacity = prior != null ? prior.Cards.Count + 16
                        : entries.TryGetNonEnumeratedCount(out int count) ? count : 0;
                    changed = new List<Card>(capacity);
                    if (prior != null) changed.AddRange(CollectionsMarshal.AsSpan(prior.Cards)[..n]);
                }
                changed.Add(new(entry.Key, entry.ItemType, same ? previous.Id : localId(entry).ToString("N"), label));
            }
            if (sameKey) previousIndex++;
            n++;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (prior != null && changed == null && n == prior.Cards.Count)
        {
            if (prior.Result.HasFriends == hasFriends && prior.Result.HasFlex == hasFlex && prior.Result.OfflineSources == offline)
                return prior.Result;

            // A connectivity counter alone need not duplicate every card and ID.
            return Publish(prior.Cards, prior.Result.Items, prior.Result.UnavailableIds);
        }

        var cards = changed ?? prior?.Cards.GetRange(0, n) ?? new List<Card>();
        var items = new Dictionary<string, string>(cards.Count, StringComparer.OrdinalIgnoreCase);
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in cards)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (card.Label != null)
            {
                items.TryAdd(card.Id, card.Label);
                missing.Remove(card.Id);
            }
            else if (!items.ContainsKey(card.Id)) missing.Add(card.Id);
        }
        return Publish(cards, items, new List<string>(missing));

        Snapshot Publish(List<Card> list, Dictionary<string, string> labels, List<string> unavailable)
        {
            var result = new Snapshot(labels, unavailable, hasFriends, hasFlex, offline, $"W/\"{Guid.NewGuid():N}\"");
            Interlocked.CompareExchange(ref _last, new Published(list, result), prior);
            return result;
        }
    }

    private static string? SourceLabel(FederatedCacheEntry entry, Dictionary<string, (string Name, bool Online)> live)
    {
        if (live.Count == 0) return null;
        if (entry.SingleSource() is { } only)
            return live.TryGetValue(only.ServerId, out var one) ? one.Name : null;
        // Multi-copy titles normally have their first source online. This
        // case needs neither an array allocation nor a second pass.
        if (entry.PrimarySourceIndex == 0 && entry.GetPrimarySource() is { } first
            && live.TryGetValue(first.ServerId, out var preferred) && preferred.Online) return preferred.Name;
        string? fallback = null;
        foreach (var source in entry.GetSourcesSnapshot())
        {
            if (!live.TryGetValue(source.ServerId, out var server)) continue;
            if (server.Online) return server.Name;
            fallback ??= server.Name;
        }
        return fallback;
    }
}
