using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>Hold only the expensive bandwidth transfers during the first sync.
/// No credentials or item paths are retained. Shutdown also ends the wait.</summary>
internal sealed class StartupMeasurements
{
    internal const int DelayMilliseconds = 45_000;
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
    private long? _until;
    internal Func<long> Now { get; set; } = () => Environment.TickCount64;

    internal void Begin()
    {
        lock (_pending)
        {
            _pending.Clear();
            _until = Now() + DelayMilliseconds;
        }
    }

    internal bool Defer(string id)
    {
        lock (_pending)
        {
            if (!_until.HasValue || Now() >= _until.Value || string.IsNullOrEmpty(id)) return false;
            // Very large installations can pick up any overflow at their
            // next regular refresh. Never start extra probes on overflow.
            if (_pending.Count < 256) _pending.Add(id);
            return true;
        }
    }

    internal async Task<string[]> TakeAsync(CancellationToken token)
    {
        try
        {
            long left;
            lock (_pending) left = (_until ?? 0) - Now();
            if (left > 0) await Task.Delay(TimeSpan.FromMilliseconds(left), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            lock (_pending)
            {
                var result = new string[_pending.Count];
                _pending.CopyTo(result);
                _pending.Clear();
                _until = null;
                return result;
            }
        }
        catch (OperationCanceledException)
        {
            lock (_pending)
            {
                _pending.Clear();
                _until = null;
            }
            throw;
        }
    }
}
