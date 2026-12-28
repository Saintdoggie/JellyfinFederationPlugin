using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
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

    internal sealed record Snapshot(Dictionary<string, string> Items, List<string> UnavailableIds,
        bool HasFriends, bool HasFlex, int OfflineSources, string Tag);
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
        int n = 0;
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (hidden != null && (hidden.Contains(entry.Key)
                || entry.SplitFromKey is string parent && hidden.Contains(parent))) continue;
            var label = SourceLabel(entry, live);
            var previous = prior != null && n < prior.Cards.Count ? prior.Cards[n] : default;
            // ComputeItemId is deterministic on the federation key and CLR type.
            bool same = previous.Key == entry.Key && previous.Type == entry.ItemType;
            if (same && previous.Label == label)
            {
                changed?.Add(previous);
            }
            else
            {
                // Copy the matching prefix only on the first difference.
                changed ??= prior?.Cards.GetRange(0, n) ?? new List<Card>();
                changed.Add(new(entry.Key, entry.ItemType, same ? previous.Id : localId(entry).ToString("N"), label));
            }
            n++;
        }

        if (prior != null && changed == null && n == prior.Cards.Count && prior.Result.HasFriends == hasFriends
            && prior.Result.HasFlex == hasFlex && prior.Result.OfflineSources == offline)
            return prior.Result;

        var cards = changed ?? prior?.Cards.GetRange(0, n) ?? new List<Card>();
        var items = new Dictionary<string, string>(cards.Count, StringComparer.OrdinalIgnoreCase);
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var card in cards)
        {
            if (items.ContainsKey(card.Id)) continue;
            if (card.Label == null) missing.Add(card.Id);
            else
            {
                items[card.Id] = card.Label;
                missing.Remove(card.Id);
            }
        }

        var result = new Snapshot(items, new List<string>(missing), hasFriends, hasFlex, offline, $"W/\"{Guid.NewGuid():N}\"");
        Volatile.Write(ref _last, new Published(cards, result));
        return result;
    }

    private static string? SourceLabel(FederatedCacheEntry entry, Dictionary<string, (string Name, bool Online)> live)
    {
        if (entry.SingleSource() is { } only)
            return live.TryGetValue(only.ServerId, out var one) ? one.Name : null;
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
