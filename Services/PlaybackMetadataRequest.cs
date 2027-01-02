using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>
/// A peer can promptly grant a video while its separate metadata GET stalls
/// on a stale connection. Allow one identical, read-only attempt while that
/// GET still has no reply. No user, owner, grant or URL can be substituted.
/// </summary>
internal static class PlaybackMetadataRequest
{
    private static readonly SemaphoreSlim ExtraRequests = new(8, 8);
    internal static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(650);

    internal static async Task<HttpResponseMessage> ReadAsync(
        Func<CancellationToken, Task<HttpResponseMessage>> send, Func<bool>? mayRepeat,
        CancellationToken token, TimeSpan? delay = null)
    {
        token.ThrowIfCancellationRequested();
        if (mayRepeat == null) return await send(token).ConfigureAwait(false);
        using var first = CancellationTokenSource.CreateLinkedTokenSource(token);
        var original = send(first.Token);
        if (original.IsCompleted) return await original.ConfigureAwait(false);

        try
        {
            return await original.WaitAsync(delay ?? Delay, token).ConfigureAwait(false);
        }
        catch (TimeoutException) { /* Check the original again below. */ }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // WaitAsync's callback can run before the linked source is
            // notified. Cancel explicitly before disposing the registration.
            Cancel(first);
            _ = DrainAsync(original);
            throw;
        }

        bool StillAllowed()
        {
            try { return mayRepeat(); }
            catch (Exception) { return false; }
        }

        // Never retry a completed error, a denial, or an invalidated slot.
        if (original.IsCompleted || token.IsCancellationRequested || !StillAllowed() || !ExtraRequests.Wait(0))
            return await original.ConfigureAwait(false);

        using var second = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<HttpResponseMessage>? extra = null;
        Task<HttpResponseMessage>? winner = null;
        try
        {
            if (original.IsCompleted || !StillAllowed())
            {
                winner = original;
                return await original.ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            extra = send(second.Token);
            await Task.WhenAny(original, extra).WaitAsync(token).ConfigureAwait(false);
            // Prefer the original when both have answered. A received HTTP
            // status, including a refusal, is final and reaches the caller.
            winner = original.IsCompleted ? original : extra;
            return await winner.ConfigureAwait(false);
        }
        finally
        {
            var loser = winner == original ? extra : original;
            if (winner != original) Cancel(first);
            if (winner != extra) Cancel(second);
            _ = ReleaseAfterAsync(loser, winner == null ? extra : null);
        }
    }

    private static void Cancel(CancellationTokenSource stop)
    {
        try { stop.Cancel(); }
        catch (AggregateException) { /* A losing request must not break the reply. */ }
    }

    private static async Task DrainAsync(Task<HttpResponseMessage>? pending)
    {
        if (pending == null) return;
        try { (await pending.ConfigureAwait(false)).Dispose(); }
        catch (Exception) { /* The other request or the caller has already finished. */ }
    }

    private static async Task ReleaseAfterAsync(Task<HttpResponseMessage>? a, Task<HttpResponseMessage>? b)
    {
        try { await Task.WhenAll(DrainAsync(a), DrainAsync(b)).ConfigureAwait(false); }
        finally { ExtraRequests.Release(); }
    }
}
