using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grant = (string? Token, System.DateTime? ExpiresUtc, bool Linked, string? Revision);

namespace Jellyfin.Plugin.Federation.Services;

public partial class RemoteServerClient
{
    // Metadata probes, the first range and seeks can race on a cold item.
    // Only playback grants participate. Image and download purposes stay separate.
    private readonly record struct GrantKey(string Server, string Pairing, string Item, string? Viewer, string? Name, string? Revision);
    private static readonly Dictionary<GrantKey, PendingGrant> PendingGrants = new();

    private sealed class PendingGrant
    {
        internal readonly CancellationTokenSource Stop = new();
        internal readonly TaskCompletionSource<Grant> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Waiters;
        internal bool Retired;
    }

    private async Task<Grant> SharedPlaybackGrantAsync(GrantKey key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        PendingGrant pending;
        bool start;
        lock (PendingGrants)
        {
            if (!PendingGrants.TryGetValue(key, out pending!))
                PendingGrants.Add(key, pending = new PendingGrant());
            start = ++pending.Waiters == 1;
        }

        // No network calls or cancellation callbacks while holding the lock.
        if (start) _ = CompleteGrantAsync(key, pending);
        try
        {
            return await pending.Result.Task.WaitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            bool stop;
            lock (PendingGrants)
            {
                // Invalidation wakes all waiters. The last one also cancels
                // the detached HTTP request without removing its replacement.
                stop = --pending.Waiters == 0 && (pending.Retired || !pending.Result.Task.IsCompleted);
                if (stop && !pending.Retired)
                {
                    pending.Retired = true;
                    PendingGrants.Remove(key);
                }
            }
            if (stop)
            {
                try { pending.Stop.Cancel(); }
                catch (ObjectDisposedException) { /* The request completed as the last waiter left. */ }
            }
        }
    }

    private async Task CompleteGrantAsync(GrantKey key, PendingGrant pending)
    {
        Grant result = default;
        try
        {
            // Recheck the cache after winning the slot: a preceding request
            // could have finished between the initial cache read and the lock.
            if (CurrentPairing)
                result = await GetItemGrantCoreAsync(key.Item, pending.Stop.Token, key.Viewer, key.Name,
                    FederationTokenPurpose.Playback, key.Revision, pending).ConfigureAwait(false);
        }
        finally
        {
            lock (PendingGrants)
            {
                if (!pending.Retired) PendingGrants.Remove(key);
                pending.Result.TrySetResult(pending.Retired ? default : result);
            }
            pending.Stop.Dispose();
        }
    }

    // Called under PendingGrants. Detached replies may never repopulate the
    // cache or remove a replacement request for the same item.
    private static void RetirePendingGrants(string server, string? item = null, string? viewer = null)
    {
        foreach (var (key, pending) in PendingGrants.ToArray())
        {
            if (key.Server != server || (item != null && (key.Item != item || (key.Viewer ?? string.Empty) != (viewer ?? string.Empty)))) continue;
            pending.Retired = true;
            PendingGrants.Remove(key);
            pending.Result.TrySetResult(default);
        }
    }
}
