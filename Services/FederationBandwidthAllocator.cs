using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>Shares one friend's measured capacity between active playback sessions.</summary>
    public sealed class FederationBandwidthAllocator
    {
        internal static readonly TimeSpan IdleFor = TimeSpan.FromSeconds(90);
        private const int MaxReservations = 512;
        private readonly object _sync = new();
        private readonly Dictionary<(string Server, string Session), Reservation> _reservations = new();

        internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

        internal static string ViewerKey(Guid userId, string? deviceId) => userId.ToString("N") + "|" + deviceId;

        // Never let an unbound or truncated identifier exempt someone else's play.
        private static string? ConfirmedViewer(Guid userId, string? deviceId)
            => userId == Guid.Empty || string.IsNullOrWhiteSpace(deviceId) || deviceId.Length > 223
                ? null : Normalize(ViewerKey(userId, deviceId), 256);

        // A read-only estimate for a prospective upgrade. In particular, don't
        // call Allocate: doing so would rebalance live plays, replace one on the
        // same device and let polling keep otherwise expired reservations alive.
        internal int? TrialHeadroomMbps(string serverId, int? capacityMbps, Guid userId, string? deviceId, string? trialSession)
        {
            if (capacityMbps is not >= 0 || string.IsNullOrWhiteSpace(serverId)) return null;
            var server = Normalize(serverId, 128);
            var session = trialSession is { Length: > 0 and <= 128 } && !trialSession.Contains(',')
                ? Normalize(trialSession, 128) : null;
            var viewer = session != null ? ConfirmedViewer(userId, deviceId) : null;
            lock (_sync)
            {
                var now = UtcNow();
                var spare = Remaining(server, capacityMbps.Value, session, viewer, now);
                // The final check cannot raise a rendition above the share
                // booked when its master started, even if a viewer just left.
                return session != null && viewer != null && _reservations.TryGetValue((server, session), out var own)
                    && own.Trial && own.Viewer == viewer && now - own.LastSeenUtc <= IdleFor
                    ? Math.Min(spare, own.Mbps) : spare;
            }
        }

        private int Remaining(string server, int capacity, string? session, string? viewer, DateTime now)
        {
            var remaining = capacity;
            foreach (var (key, reservation) in _reservations)
            {
                if (key.Server != server || now - reservation.LastSeenUtc > IdleFor) continue;
                // The buffered candidate already has a reservation when
                // the browser makes its final check before switching.
                if (viewer != null && key.Session == session && reservation.Viewer == viewer) continue;
                if (reservation.Mbps >= remaining) return 0;
                remaining -= reservation.Mbps;
            }
            return remaining;
        }

        // Admit and book in one critical section. Unlike a normal play, a
        // speculative master cannot replace a viewer or redivide existing shares.
        internal BandwidthAllocation AllocateTrial(string serverId, string? playSessionId, Guid userId,
            string? deviceId, int? requestedCapMbps, int? capacityMbps, int minimumMbps)
        {
            if (!capacityMbps.HasValue) return new(true, requestedCapMbps);
            if (capacityMbps <= 0 || minimumMbps <= 0 || string.IsNullOrWhiteSpace(serverId)
                || playSessionId is not { Length: > 0 and <= 128 } || string.IsNullOrWhiteSpace(playSessionId)
                || playSessionId.Contains(',') || ConfirmedViewer(userId, deviceId) is not { } viewer)
                return new(false, null);

            var server = Normalize(serverId, 128);
            var session = Normalize(playSessionId, 128);
            var key = (server, session);
            lock (_sync)
            {
                var now = UtcNow();
                Prune(now);
                if (_reservations.TryGetValue(key, out var existing))
                {
                    if (!existing.Trial || existing.Viewer != viewer) return new(false, null);
                }
                else if (_reservations.Count >= MaxReservations || _reservations.Values.Any(r =>
                    r.Server == server && r.Trial && r.Viewer == viewer)) return new(false, null);

                var share = Math.Min(requestedCapMbps ?? capacityMbps.Value,
                    Remaining(server, capacityMbps.Value, session, viewer, now));
                if (existing != null) share = Math.Min(share, existing.Mbps);
                if (share < minimumMbps) return new(false, null);
                if (existing != null)
                {
                    existing.LastSeenUtc = now;
                    existing.Mbps = existing.RequestedMbps = share;
                    return new(true, share);
                }
                var created = new Reservation(server, share, now, viewer) { Trial = true };
                _reservations[key] = created;
                // Only this initial master can undo this exact booking. A late
                // failure cannot remove a different play which reused the ID.
                return new(true, share)
                {
                    UndoTrial = () =>
                    {
                        lock (_sync)
                        {
                            if (_reservations.TryGetValue(key, out var current) && ReferenceEquals(current, created))
                                _reservations.Remove(key);
                        }
                    }
                };
            }
        }

        // Direct handoffs fetch their segments from the owner, so the
        // receiving server may see no further media requests during a film.
        internal void ObserveProgress(string serverId, string? playSessionId, Guid userId, string? deviceId)
        {
            if (playSessionId is not { Length: > 0 and <= 128 }
                || ConfirmedViewer(userId, deviceId) is not { } viewer) return;
            var key = (Normalize(serverId, 128), Normalize(playSessionId, 128));
            lock (_sync)
            {
                var now = UtcNow();
                if (_reservations.TryGetValue(key, out var reservation) && reservation.Viewer == viewer
                    && now - reservation.LastSeenUtc <= IdleFor)
                    reservation.LastSeenUtc = now;
            }
        }

        /// <summary>
        /// Books bandwidth from <paramref name="serverId"/>'s measured capacity for one play.
        /// A device normally replaces its previous play when it retries or advances an episode.
        /// Measured capacity is an estimate, not an admission-control guarantee: active plays
        /// are rebalanced instead of refusing a new viewer merely because the estimate is full.
        /// </summary>
        public BandwidthAllocation Allocate(string serverId, string? playSessionId, int? requestedCapMbps, int? sharedCapacityMbps, string? viewer = null)
        {
            if (string.IsNullOrWhiteSpace(playSessionId) || sharedCapacityMbps is not > 0 || requestedCapMbps is not > 0)
            {
                return new BandwidthAllocation(true, requestedCapMbps);
            }

            var server = Normalize(serverId, 128);
            var session = Normalize(playSessionId, 128);
            if (server.Length == 0 || session.Length == 0)
            {
                return new BandwidthAllocation(true, requestedCapMbps);
            }

            lock (_sync)
            {
                var now = UtcNow();
                Prune(now);
                var key = (server, session);
                var who = string.IsNullOrWhiteSpace(viewer) ? null : Normalize(viewer, 256);
                if (_reservations.TryGetValue(key, out var existing))
                {
                    if (existing.Trial)
                    {
                        // Follow-up playlist requests need not carry the
                        // receiver-only trial hint. Never expand their share.
                        if (existing.Viewer != who) return new(false, null);
                        existing.LastSeenUtc = now;
                        existing.Mbps = existing.RequestedMbps = Math.Min(existing.Mbps,
                            Math.Min(requestedCapMbps.Value, sharedCapacityMbps.Value));
                        return new(true, existing.Mbps);
                    }
                    existing.LastSeenUtc = now;
                    existing.RequestedMbps = Math.Min(existing.RequestedMbps, requestedCapMbps.Value);
                    Rebalance(server, sharedCapacityMbps.Value);
                    return new BandwidthAllocation(true, existing.Mbps);
                }

                if (who != null)
                {
                    foreach (var earlier in _reservations.Where(pair => pair.Key.Server == server && pair.Value.Viewer == who).Select(pair => pair.Key).ToArray())
                    {
                        _reservations.Remove(earlier);
                    }
                }

                if (_reservations.Count >= MaxReservations)
                {
                    return new BandwidthAllocation(false, null);
                }

                _reservations[key] = new Reservation(server, requestedCapMbps.Value, now, who);
                Rebalance(server, sharedCapacityMbps.Value);
                return new BandwidthAllocation(true, _reservations[key].Mbps);
            }
        }

        public void Release(string serverId, string? playSessionId)
        {
            if (string.IsNullOrWhiteSpace(playSessionId))
            {
                return;
            }

            lock (_sync)
            {
                _reservations.Remove((Normalize(serverId, 128), Normalize(playSessionId, 128)));
            }
        }

        // A speculative player can be discarded before Jellyfin ever emits
        // PlaybackStopped. Never use the general stop path for this hint.
        internal void ReleaseTrial(string? playSessionId, Guid userId, string? deviceId)
        {
            if (playSessionId is not { Length: > 0 and <= 128 } || playSessionId.Contains(',')
                || ConfirmedViewer(userId, deviceId) is not { } viewer) return;
            var session = Normalize(playSessionId, 128);
            lock (_sync)
            {
                foreach (var (key, reservation) in _reservations)
                    if (key.Session == session && reservation.Trial && reservation.Viewer == viewer)
                        _reservations.Remove(key);
            }
        }

        public void ReleaseEverywhere(string? playSessionId)
        {
            if (string.IsNullOrWhiteSpace(playSessionId))
            {
                return;
            }

            var session = Normalize(playSessionId, 128);
            lock (_sync)
            {
                foreach (var key in _reservations.Keys.Where(key => key.Session == session).ToArray())
                {
                    _reservations.Remove(key);
                }
            }
        }

        public int ReservedMbps(string serverId)
        {
            lock (_sync)
            {
                Prune(UtcNow());
                var server = Normalize(serverId, 128);
                return _reservations.Values.Where(r => r.Server == server).Sum(r => r.Mbps);
            }
        }

        internal void Reset()
        {
            lock (_sync)
            {
                _reservations.Clear();
            }
        }

        private void Prune(DateTime now)
        {
            foreach (var pair in _reservations.Where(pair => now - pair.Value.LastSeenUtc > IdleFor).ToArray())
            {
                _reservations.Remove(pair.Key);
            }
        }

        /// <summary>
        /// Water-fills the requested caps without exceeding the estimate while there
        /// are fewer viewers than whole Mbps. One Mbps is the unavoidable floor when
        /// there are more viewers than Mbps; refusing them would repeat the 429 bug.
        /// </summary>
        private void Rebalance(string server, int sharedCapacityMbps)
        {
            var remaining = _reservations.Values.Where(r => r.Server == server).ToList();
            if (remaining.Count == 0)
            {
                return;
            }

            var available = sharedCapacityMbps;
            while (remaining.Count > 0)
            {
                var share = Math.Max(1, available / remaining.Count);
                var satisfied = remaining.Where(r => r.RequestedMbps <= share).ToList();
                if (satisfied.Count == 0)
                {
                    foreach (var reservation in remaining)
                    {
                        reservation.Mbps = Math.Min(reservation.RequestedMbps, share);
                    }

                    return;
                }

                foreach (var reservation in satisfied)
                {
                    reservation.Mbps = reservation.RequestedMbps;
                    available -= reservation.Mbps;
                    remaining.Remove(reservation);
                }
            }
        }

        private static string Normalize(string? value, int max)
        {
            var normalized = value?.Trim().ToLowerInvariant() ?? string.Empty;
            return normalized.Length <= max ? normalized : normalized.Substring(0, max);
        }

        private sealed class Reservation
        {
            public Reservation(string server, int requestedMbps, DateTime seen, string? viewer = null)
            {
                Server = server;
                RequestedMbps = requestedMbps;
                Mbps = requestedMbps;
                LastSeenUtc = seen;
                Viewer = viewer;
            }

            public string Server { get; }

            public string? Viewer { get; }

            public bool Trial { get; init; }

            public int RequestedMbps { get; set; }

            public int Mbps { get; set; }

            public DateTime LastSeenUtc { get; set; }
        }
    }

    public sealed record BandwidthAllocation(bool Accepted, int? CapMbps)
    {
        internal Action? UndoTrial { get; init; }
    }

    public sealed class FederationBandwidthExceededException : Exception
    {
        public FederationBandwidthExceededException()
            : base("The friend has no unallocated bandwidth for this playback.")
        {
        }
    }
}
