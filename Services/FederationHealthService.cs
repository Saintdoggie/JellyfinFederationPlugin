using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Federation.Configuration;

namespace Jellyfin.Plugin.Federation.Services;

internal sealed record HealthSnapshot(DateTime CapturedUtc, string? PluginVersion, FriendHealth[] Friends);
internal sealed record HealthThroughput(double Mbps, DateTime AtUtc, string Source, bool Stale);
internal sealed record FriendHealth(Guid? ServerId, string Reachability, bool Stale = false, bool Confirming = false,
    DateTime? CheckedUtc = null, DateTime? LastSeenUtc = null, double? LatencyMs = null,
    string? PluginVersion = null, HealthFailure[]? Failures = null, HealthThroughput? Throughput = null,
    HealthTraffic? Traffic = null, int? ReservedMbps = null);

/// <summary>The Friends panel's read-only view of direct Federation relationships.</summary>
public sealed class FederationHealthService(FederationAvailabilityService availability, AdaptiveSourceRanking ranking,
    LinkSpeedHistory speeds, FriendDataLimits limits, FederationBandwidthAllocator allocator)
{
    // An idle round may stretch to ten minutes. Age annotates, never changes, the
    // availability service's confirmed offline decision.
    private static readonly TimeSpan ProbeAge = FederationAvailabilityService.ExpectedOfflineInterval + FederationAvailabilityService.ProbeInterval;

    internal HealthSnapshot Snapshot(IEnumerable<RemoteServer> servers, DateTime? atUtc = null)
    {
        var now = atUtc ?? DateTime.UtcNow;
        return new(now, typeof(Plugin).Assembly.GetName().Version?.ToString(3),
            servers.Where(s => s.Kind == ServerKind.Jellyfin && !s.IsThroughLink)
                .Select(s => Read(s, now)).ToArray());
    }

    private FriendHealth Read(RemoteServer server, DateTime now)
    {
        Guid? id = Guid.TryParse(server.Id, out var guid) ? guid : null;
        if (!server.Enabled) return new(id, "Disabled");
        if (string.IsNullOrWhiteSpace(server.Id)) return new(id, "Unknown");
        var state = availability.GetAvailability(server.Id);
        var probe = state?.Health;
        var reach = state?.Reachability ?? ServerReachability.Unknown;
        if (probe != null && probe.Pairing != FederationHealthProbe.Stamp(server))
            return reach == ServerReachability.Offline ? new(id, "Offline", Stale: true) : new(id, "Unknown");
        var since = probe?.SinceUtc ?? DateTime.MinValue;
        var check = Valid(state?.LastCheckedUtc, now);
        var seen = Valid(state?.LastOnlineUtc, now);
        if (seen < since) seen = null;
        var stale = check.HasValue ? now - check.Value > ProbeAge : reach != ServerReachability.Unknown;
        var confirming = reach != ServerReachability.Offline && state?.LastError != null;
        var (mbps, transfer, stall) = ranking.HealthMeasurements(server.Id);
        var failures = (probe?.Failures ?? []).Append(new HealthFailure("RelayStall", stall))
            .Where(f => f.AtUtc >= since && f.AtUtc <= now && now - f.AtUtc < TimeSpan.FromDays(1)).OrderByDescending(f => f.AtUtc).ToArray();
        HealthThroughput? throughput = null;
        if (mbps.HasValue && transfer >= since && transfer <= now && now - transfer < TimeSpan.FromMinutes(5))
            throughput = new(mbps.Value, transfer, "Relay", false);
        else if (speeds.LatestSample(server.Id, now) is { } link && link.Utc >= since)
            throughput = new(link.Mbps, link.Utc, "Link", now - link.Utc > LinkSpeedHistory.SettledInterval + LinkSpeedHistory.LearningInterval);

        var traffic = string.IsNullOrWhiteSpace(server.FederationId) || string.IsNullOrEmpty(server.IssuedApiKey)
            ? null : limits.HealthTrafficFor(server.FederationId, now);
        return new(id, reach.ToString(), stale, confirming, check, seen,
            seen.HasValue && now - seen.Value <= ProbeAge ? probe?.LatencyMs : null,
            probe?.PluginVersion ?? (since == DateTime.MinValue ? FederationHealthProbe.SafeVersion(server.FederationPluginVersion) : null), failures,
            throughput, traffic, now - since < FederationBandwidthAllocator.IdleFor ? null : allocator.ReservedMbps(server.Id));
    }

    private static DateTime? Valid(DateTime? value, DateTime now) => value > DateTime.MinValue && value <= now ? value : null;
}
