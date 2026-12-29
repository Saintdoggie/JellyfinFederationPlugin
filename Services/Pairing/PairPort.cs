using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Federation.Services.Pairing
{
    /// <summary>
    /// One pairing's UDP port while its link is down (docs/PAIRING.md, "The pairing
    /// ports"). It sends probes to the friend's endpoints and answers only valid punch
    /// packets for this pairing, with an ack of the same size. A path is found when an
    /// ack comes back. Nothing else on the port is ever answered.
    /// </summary>
    public sealed class PairPort : IDisposable
    {
        /// <summary>
        /// Most authenticated packets handled per second from one address. All packets
        /// use the global port budget; only valid packets consume a source bucket.
        /// </summary>
        public const int MaxPacketsPerSecond = 50;

        private const int MaxSourcesPerSecond = 64;
        private const int MaxSentNonces = 512;

        private static readonly TimeSpan Linger = TimeSpan.FromMilliseconds(1200);

        // Both ends must receive their own acknowledgement before leaving
        // UDP discovery for QUIC. A returning peer can otherwise spend its
        // entire 1.2-second listening window inside our 15-second sleep.
        private sealed class Wake : IDisposable
        {
            internal readonly SemaphoreSlim Signal = new(0, 1);
            internal volatile IPEndPoint[]? Sleeping;
            public void Dispose() => Signal.Dispose();
        }

        private Wake? _sleep;
        private long _lastPlaybackWake;

        // A local play can advance a scheduled retry on a previously
        // connected pair. Only the normal loop chooses destinations and
        // validates replies. Coalesce concurrent requests and seeks.
        internal bool WakeForPlayback()
        {
            var wake = Volatile.Read(ref _sleep);
            if (wake?.Sleeping is not { Length: > 0 }) return false;
            var last = Volatile.Read(ref _lastPlaybackWake);
            var now = Stopwatch.GetTimestamp();
            if ((last != 0 && Stopwatch.GetElapsedTime(last, now) < TimeSpan.FromSeconds(5))
                || Interlocked.CompareExchange(ref _lastPlaybackWake, now, last) != last) return false;
            try { wake.Signal.Release(); return true; }
            catch (Exception ex) when (ex is SemaphoreFullException or ObjectDisposedException) { return false; }
        }

        private readonly Socket _socket;
        private byte _ownRole;
        private readonly Func<DateTimeOffset> _now;
        private readonly ReplayWindow _replay = new();
        private byte[]? _punchKey;
        private byte[]? _pairTag;
        private readonly Dictionary<UInt128, IPEndPoint> _expectedAcks = new();
        private readonly HashSet<IPAddress> _probed = new();
        private readonly Queue<UInt128> _expectedOrder = new();

        private PairPort(Socket socket, byte ownRole, Func<DateTimeOffset>? now)
        {
            _socket = socket;
            _ownRole = ownRole;
            _now = now ?? (() => DateTimeOffset.UtcNow);
            Port = ((IPEndPoint)socket.LocalEndPoint!).Port;
        }

        /// <summary>Gets the local port.</summary>
        public int Port { get; }

        /// <summary>Gets the socket (for STUN before the punch starts).</summary>
        public Socket Socket => _socket;

        /// <summary>Binds <paramref name="port"/> on all IPv4 addresses.</summary>
        /// <returns>The port.</returns>
        public static PairPort Bind(int port, byte ownRole, Func<DateTimeOffset>? now = null)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    // Windows reports an ICMP "unreachable" as a receive error, which would
                    // end the loop; ignore it like Linux does.
                    const int SioUdpConnReset = -1744830452;
                    socket.IOControl(SioUdpConnReset, new byte[] { 0 }, null);
                }

                socket.Bind(new IPEndPoint(IPAddress.Any, port));
                return new PairPort(socket, ownRole, now);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        /// <summary>Picks a free port in the range, trying each once in random order.</summary>
        /// <returns>The bound port, or null when every port is taken.</returns>
        public static PairPort? BindAny(int first, int last, byte ownRole, ISet<int> taken)
        {
            var ports = Enumerable.Range(first, Math.Max(0, last - first + 1)).Where(p => !taken.Contains(p)).OrderBy(_ => Random.Shared.Next()).ToList();
            foreach (var port in ports)
            {
                try
                {
                    return Bind(port, ownRole);
                }
                catch (SocketException)
                {
                    // In use by something else; try the next.
                }
            }

            return null;
        }

        /// <summary>
        /// Sets the pair key and this side's role once they are known (the offerer
        /// learns both from the answer; a port bound for a code doesn't know its role).
        /// </summary>
        public void SetKey(byte[] pairKey, byte ownRole)
        {
            if (ownRole > 1)
            {
                throw new ArgumentOutOfRangeException(nameof(ownRole));
            }

            _ownRole = ownRole;
            _punchKey = PairingCrypto.SubKey(pairKey, "punch");
            _pairTag = PairPunchPacket.PairTag(pairKey);
        }

        /// <summary>Sends one STUN request to keep the router's mapping for this port alive.</summary>
        public void KeepAlive(IPEndPoint stunServer)
        {
            try
            {
                _socket.SendTo(DirectLink.StunClient.BuildRequest(out _), stunServer);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // No route right now, or the pending offer was disposed.
            }
        }

        /// <summary>
        /// Probes <paramref name="targets"/> and answers the friend's probes until an ack
        /// comes back, then keeps answering briefly so the friend gets its ack too.
        /// <paramref name="schedule"/> gives the wait before each round of probes (by
        /// round number); null means stop probing (answers continue).
        /// </summary>
        /// <returns>The working path, or null when <paramref name="cancellationToken"/> ends first.</returns>
        public async Task<IPEndPoint?> PunchAsync(Func<IReadOnlyList<IPEndPoint>> targets, Func<int, TimeSpan?> schedule, CancellationToken cancellationToken)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            IPEndPoint? path = null;
            var acked = new TaskCompletionSource<IPEndPoint>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var wake = new Wake();
            Volatile.Write(ref _sleep, wake);
            var probing = Task.Run(() => ProbeLoopAsync(targets, schedule, acked.Task, wake, stop.Token), CancellationToken.None);
            var receiving = Task.Run(() => ReceiveLoopAsync(acked, wake, stop.Token), CancellationToken.None);
            try
            {
                path = await acked.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                await Task.Delay(Linger, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                path = null;
            }
            finally
            {
                Volatile.Write(ref _sleep, null);
                stop.Cancel();
                await Task.WhenAll(probing, receiving).ConfigureAwait(false);
            }

            return path;
        }

        private async Task ProbeLoopAsync(Func<IReadOnlyList<IPEndPoint>> targets, Func<int, TimeSpan?> schedule, Task found, Wake wake, CancellationToken cancellationToken)
        {
            try
            {
                IPEndPoint[] previous = [];
                for (var round = 0; !found.IsCompleted; round++)
                {
                    var wait = schedule(round);
                    if (wait == null)
                    {
                        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                    }

                    if (wait > Linger)
                    {
                        wake.Sleeping = previous;
                        try { await wake.Signal.WaitAsync(wait.Value, cancellationToken).ConfigureAwait(false); }
                        finally { wake.Sleeping = null; }
                    }
                    else if (wait > TimeSpan.Zero)
                    {
                        await Task.Delay(wait.Value, cancellationToken).ConfigureAwait(false);
                    }

                    if (found.IsCompleted) return;
                    if (_punchKey == null || _pairTag == null)
                    {
                        continue;
                    }

                    previous = targets().ToArray();
                    foreach (var target in previous)
                    {
                        lock (_probed)
                        {
                            if (_probed.Count < 64)
                            {
                                _probed.Add(target.Address);
                            }
                        }

                        var nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
                        Expect(AckNonce(nonce), target);
                        await SendAsync(PairPunchPacket.Build(PairPunchPacket.Probe, _ownRole, _pairTag, _punchKey, _now(), nonce), target, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Done.
            }
        }

        private async Task ReceiveLoopAsync(TaskCompletionSource<IPEndPoint> acked, Wake wake, CancellationToken cancellationToken)
        {
            var buffer = new byte[2048];
            var budgets = new Dictionary<IPAddress, int>();
            var window = Stopwatch.StartNew();
            var globalUsed = 0;
            var lastWake = 0L;
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    SocketReceiveFromResult received;
                    try
                    {
                        received = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cancellationToken).ConfigureAwait(false);
                    }
                    catch (SocketException)
                    {
                        // ICMP errors from earlier sends; keep listening.
                        continue;
                    }

                    if (received.RemoteEndPoint is not IPEndPoint from)
                    {
                        continue;
                    }

                    if (window.ElapsedMilliseconds >= 1000)
                    {
                        window.Restart();
                        budgets.Clear();
                        globalUsed = 0;
                    }

                    if (globalUsed >= MaxSourcesPerSecond * MaxPacketsPerSecond)
                    {
                        continue;
                    }

                    globalUsed++;
                    var packet = buffer.AsSpan(0, received.ReceivedBytes);
                    var key = _punchKey;
                    var tag = _pairTag;
                    if (key == null || tag == null || PairPunchPacket.PeekPairTag(packet) is not { } theirs || !theirs.AsSpan().SequenceEqual(tag))
                    {
                        continue;
                    }

                    var type = PairPunchPacket.Verify(packet, _ownRole, key, _now(), _replay);
                    if (type == 0)
                    {
                        continue;
                    }

                    budgets.TryGetValue(from.Address, out var used);
                    bool probedThere;
                    lock (_probed)
                    {
                        probedThere = _probed.Contains(from.Address);
                    }

                    if (used >= MaxPacketsPerSecond || (used == 0 && budgets.Count >= MaxSourcesPerSecond && !probedThere))
                    {
                        continue;
                    }

                    budgets[from.Address] = used + 1;
                    if (type == PairPunchPacket.Probe)
                    {
                        // The ack carries a nonce made from the probe's, so it answers only that probe.
                        var answer = AckNonce(PairPunchPacket.Nonce(packet));
                        await SendAsync(PairPunchPacket.Build(PairPunchPacket.Ack, _ownRole, tag, key, _now(), answer), from, cancellationToken).ConfigureAwait(false);
                        // Only a verified probe from an exact endpoint we
                        // already dialled can expedite an existing retry.
                        // No new destinations and no restart of expired offers.
                        if (!acked.Task.IsCompleted && wake.Sleeping is { } allowed && allowed.Contains(from)
                            && (lastWake == 0 || Stopwatch.GetElapsedTime(lastWake) >= TimeSpan.FromSeconds(1))
                            && wake.Signal.CurrentCount == 0)
                        {
                            lastWake = Stopwatch.GetTimestamp();
                            try { wake.Signal.Release(); }
                            catch (SemaphoreFullException) { /* A playback request already woke it. */ }
                        }
                    }
                    else if (type == PairPunchPacket.Ack && WasExpected(PairPunchPacket.Nonce(packet), from))
                    {
                        // An old ack replayed from elsewhere answers no probe sent from this port.
                        acked.TrySetResult(from);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Done.
            }
            catch (ObjectDisposedException)
            {
                // Closed.
            }
        }

        /// <summary>The nonce an ack to a probe with <paramref name="probeNonce"/> carries.</summary>
        /// <returns>16 bytes.</returns>
        internal static byte[] AckNonce(ReadOnlySpan<byte> probeNonce)
        {
            Span<byte> input = stackalloc byte[19];
            "ack"u8.CopyTo(input);
            probeNonce.Slice(0, 16).CopyTo(input.Slice(3));
            return System.Security.Cryptography.SHA256.HashData(input).AsSpan(0, 16).ToArray();
        }

        private void Expect(byte[] ackNonce, IPEndPoint target)
        {
            var key = System.Buffers.Binary.BinaryPrimitives.ReadUInt128BigEndian(ackNonce);
            lock (_expectedAcks)
            {
                if (!_expectedAcks.ContainsKey(key))
                {
                    _expectedOrder.Enqueue(key);
                }

                _expectedAcks[key] = target;
                while (_expectedOrder.Count > MaxSentNonces)
                {
                    _expectedAcks.Remove(_expectedOrder.Dequeue());
                }
            }
        }

        private bool WasExpected(byte[] ackNonce, IPEndPoint from)
        {
            var key = System.Buffers.Binary.BinaryPrimitives.ReadUInt128BigEndian(ackNonce);
            lock (_expectedAcks)
            {
                return _expectedAcks.TryGetValue(key, out var target) && target.Equals(from);
            }
        }

        private async Task SendAsync(byte[] packet, IPEndPoint target, CancellationToken cancellationToken)
        {
            try
            {
                await _socket.SendToAsync(packet, SocketFlags.None, target, cancellationToken).ConfigureAwait(false);
            }
            catch (SocketException)
            {
                // Unreachable right now.
            }
        }

        /// <inheritdoc />
        public void Dispose() => _socket.Dispose();
    }
}
