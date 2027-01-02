using System;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>
/// One interruptible background measurement group per server. A player never
/// waits for the next catalog refresh or for a blocked network read to exit.
/// </summary>
internal sealed class PlaybackTrafficPriority
{
    internal const long QuietMilliseconds = 35_000;
    private readonly object _gate = new();
    private CancellationTokenSource? _inFlight;
    private long _quietUntil;
    internal Func<long> Now { get; set; } = () => Environment.TickCount64;

    internal CancellationTokenSource? Begin(CancellationToken caller)
    {
        lock (_gate)
        {
            if (caller.IsCancellationRequested || Now() < _quietUntil) return null;
            _inFlight ??= new CancellationTokenSource();
            return CancellationTokenSource.CreateLinkedTokenSource(caller, _inFlight.Token);
        }
    }

    internal void Playing()
    {
        CancellationTokenSource? group;
        lock (_gate)
        {
            _quietUntil = Now() + QuietMilliseconds;
            group = _inFlight;
            _inFlight = null;
        }
        if (group != null) _ = InterruptAsync(group);
    }

    private static async Task InterruptAsync(CancellationTokenSource group)
    {
        try { await group.CancelAsync().ConfigureAwait(false); }
        catch (Exception) { /* A background callback must not break Play. */ }
        finally { group.Dispose(); }
    }
}
