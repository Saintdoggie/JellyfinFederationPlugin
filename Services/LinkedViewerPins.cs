using System;
using Microsoft.Extensions.Caching.Memory;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>Pin a linked dashboard report to the grant that actually delivered the file.</summary>
internal sealed class LinkedViewerPins : IDisposable
{
    private readonly MemoryCache _pins = new(new MemoryCacheOptions { SizeLimit = 8192 });
    private readonly object _gate = new();
    private sealed record Play(Guid Viewer, string Scope);

    // The player GET does not carry a Jellyfin play-session id. Match it once
    // by authenticated friend, viewer and item. If two different owners served
    // the same item recently, withhold a new card rather than guessing.
    internal void Opened(string caller, Guid viewer, Guid item, string scope)
    {
        lock (_gate)
        {
            var key = (caller, viewer, item);
            if (_pins.TryGetValue(key, out string? previous) && previous != scope) scope = string.Empty;
            _pins.Set(key, scope, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2) });
        }
    }

    internal bool Accept(string caller, PeerViewerReport report, string scope)
    {
        lock (_gate)
        {
            var key = (caller, report.Key, report.ItemId);
            _pins.TryGetValue(key, out Play? play);
            if (report.Event == ViewerEvents.Stop)
            {
                if (play?.Scope != scope) return false;
                _pins.Remove(key);
                return true;
            }

            if (!Guid.TryParse(report.ViewerId, out var viewer) || viewer == Guid.Empty) return false;
            if (play != null) return play.Scope == scope && play.Viewer == viewer;
            if (!_pins.TryGetValue((caller, viewer, report.ItemId), out string? opened) || opened != scope) return false;
            _pins.Set(key, new Play(viewer, scope), new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = TimeSpan.FromHours(12) });
            return _pins.TryGetValue(key, out _);
        }
    }

    public void Dispose() => _pins.Dispose();
}
