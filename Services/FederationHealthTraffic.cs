using System;

namespace Jellyfin.Plugin.Federation.Services;

internal sealed record HealthTraffic(int ActiveStreams, int GatewayStreams, double? UploadMbps);

// Owner-side activity, independent of optional viewer reports. Only aggregate the
// same leases the stream limit counts. A gateway lease need not be a transcode.
public sealed partial class FriendDataLimits
{
    private void ObserveWrite(string friendId, int bytes)
    {
        if (_usage.TryGetValue(friendId, out var cell)) cell.Upload.Add(UtcNow(), bytes);
    }

    internal HealthTraffic HealthTrafficFor(string friendId, DateTime now)
    {
        var active = 0;
        var gateways = 0;
        lock (_lock)
        {
            var since = now - ActiveWindow;
            foreach (var (key, stream) in _streams)
            {
                if (key.Friend != friendId || (stream.InFlight <= 0 && stream.LastSeenUtc < since)) continue;
                active++;
                if (key.Key.StartsWith("p:", StringComparison.Ordinal)) gateways++;
            }
        }

        return new(active, gateways, _usage.TryGetValue(friendId, out var cell) ? cell.Upload.Mbps(now) : null);
    }

    // The last ten complete seconds of successful response writes, including
    // downloads. Per existing usage cell; no timer, history file or session ids.
    private sealed class UploadWindow
    {
        private const int Seconds = 10;
        private readonly (long Second, long Bytes)[] _bins = new (long, long)[Seconds + 1];

        internal void Add(DateTime now, int bytes)
        {
            var second = now.Ticks / TimeSpan.TicksPerSecond;
            lock (_bins)
            {
                ref var slot = ref _bins[second % _bins.Length];
                if (slot.Second < second) slot = (second, 0);
                if (slot.Second == second) slot.Bytes += bytes;
            }
        }

        internal double? Mbps(DateTime now)
        {
            var end = now.Ticks / TimeSpan.TicksPerSecond;
            long bytes = 0;
            lock (_bins)
            {
                foreach (var bin in _bins)
                {
                    if (bin.Second >= end - Seconds && bin.Second < end) bytes += bin.Bytes;
                }
            }

            return bytes > 0 ? bytes * 8d / Seconds / 1_000_000 : null;
        }
    }
}
