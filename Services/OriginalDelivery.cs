using System;
using System.IO;
using System.Linq;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>
/// Optional trusted delivery service installed by the server administrator.
/// A node may serve only a matching copy of this authorized original.
/// No credentials, client headers, or query strings are passed to the node.
/// </summary>
public interface IOriginalVideoNode
{
    /// <summary>
    /// Return a disabled, short-lived, single-use ticket for the exact file
    /// and range, or null to leave delivery with Jellyfin. Respect cancellation.
    /// </summary>
    Task<IOriginalVideoLease?> PrepareAsync(string path, long size, string range, CancellationToken cancellationToken);
}

/// <summary>
/// A single original transfer. The node must stop if a renewal has not
/// arrived for two seconds. Disposal revokes any outstanding ticket.
/// </summary>
public interface IOriginalVideoLease : IAsyncDisposable
{
    /// <summary>Public HTTPS URL for exactly one GET. Never include a Jellyfin credential.</summary>
    Uri Location { get; }

    /// <summary>Authorize one short interval and return the cumulative response body bytes and completion status.</summary>
    Task<(long Sent, bool Complete)> RenewAsync(CancellationToken cancellationToken);
}

internal static class OriginalDelivery
{
    internal static IOriginalVideoNode? Resolve(HttpContext context)
    {
        try { return context.RequestServices?.GetService<IOriginalVideoNode>(); }
        catch (Exception) { return null; }
    }

    // The normal metered path handles limited, linked, paired, converted,
    // conditional, browser and download requests. No client name grants access.
    internal static bool Allowed(RemoteServer? peer)
        => peer is { Enabled: true, Kind: ServerKind.Jellyfin, IsThroughLink: false, Linked: false, Paired: false,
            MonthlyDataCapGb: 0, MaxConcurrentStreams: 0 } && FriendPrivacyPolicy.Active(peer);

    internal static bool PlayerRequest(HttpRequest request)
    {
        if (!HttpMethods.IsGet(request.Method) || request.Headers.ContainsKey("Origin")
            || request.Headers.ContainsKey(PlaybackCacheProtocol.RequestHeader)
            || request.Headers.Range.Count > 1 || request.Headers.Keys.Any(k =>
                k.StartsWith("If-", StringComparison.OrdinalIgnoreCase)
                || k.Contains("authorization", StringComparison.OrdinalIgnoreCase)
                || k.Contains("token", StringComparison.OrdinalIgnoreCase)
                || k.Contains("cookie", StringComparison.OrdinalIgnoreCase)
                || k.Contains("key", StringComparison.OrdinalIgnoreCase)
                || k.StartsWith("X-Federation-", StringComparison.OrdinalIgnoreCase))) return false;
        var agent = request.Headers.UserAgent.ToString();
        return agent.StartsWith("Dalvik/", StringComparison.Ordinal)
            || agent.StartsWith("AndroidXMedia3/", StringComparison.Ordinal)
            || agent.StartsWith("ExoPlayerLib/", StringComparison.Ordinal)
            || (agent.StartsWith("Mozilla/5.0 (compatible; Moonfin/", StringComparison.Ordinal) && agent.EndsWith(')'));
    }

    internal static long RangeLength(string range, long size)
    {
        if (size <= 0) return 0;
        if (range.Length == 0) return size;
        if (!range.StartsWith("bytes=", StringComparison.Ordinal) || range.Length > 48
            || !RangeHeaderValue.TryParse(range, out var parsed) || parsed.Ranges.Count != 1) return 0;
        var r = parsed.Ranges.Single();
        if (r.From is long start)
            return start >= size ? 0 : Math.Min(r.To ?? (size - 1), size - 1) - start + 1;
        return Math.Min(r.To ?? 0, size);
    }

    internal static bool SafeLocation(Uri? target)
    {
        if (target is not { IsAbsoluteUri: true } || target.Scheme != Uri.UriSchemeHttps
            || target.UserInfo.Length != 0 || target.Query.Length != 0 || target.Fragment.Length != 0
            || target.OriginalString.Length > 1024 || PlayerReach.IsPrivateAddress(target.AbsoluteUri)) return false;
        var tail = target.Segments.LastOrDefault();
        return tail is { Length: >= 32 and <= 128 } && tail.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    }

    private static readonly SemaphoreSlim Slots = new(16);

    internal static async Task<bool> TryAsync(HttpContext http, IOriginalVideoNode node, string path, long size,
        Func<bool> authorized, Action<long> account, ILogger logger)
    {
        var range = http.Request.Headers.Range.ToString();
        long maximum = RangeLength(range, size);
        if (maximum <= 0 || !Path.IsPathFullyQualified(path) || http.Response.HasStarted || !Slots.Wait(0)) return false;
        IOriginalVideoLease? lease = null;
        var sent = 0L;
        var committed = false;
        try
        {
            if (!authorized()) return false;
            using var prepare = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
            prepare.CancelAfter(TimeSpan.FromMilliseconds(1100));
            lease = await node.PrepareAsync(path, size, range, prepare.Token).ConfigureAwait(false);
            if (lease == null) return false;
            var location = lease.Location;
            if (!SafeLocation(location) || !authorized()) return false;
            var initial = await lease.RenewAsync(prepare.Token).ConfigureAwait(false);
            if (initial.Complete || initial.Sent != 0 || !authorized()) return false;
            prepare.Token.ThrowIfCancellationRequested();

            // Finish the redirect so the player can open its ticket. Keep
            // the original request's stream lease and access checks alive
            // while the node transfers bytes over its own connection.
            var response = http.Response;
            var stopping = http.RequestServices?.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? default;
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            lifetime.CancelAfter(TimeSpan.FromHours(12));
            response.Headers.CacheControl = "private, no-store";
            response.Headers["Referrer-Policy"] = "no-referrer";
            response.Headers.Location = location.AbsoluteUri;
            response.StatusCode = StatusCodes.Status302Found;
            response.ContentLength = 0;
            committed = true;
            await response.CompleteAsync().ConfigureAwait(false);
            var started = Environment.TickCount64;
            while (!lifetime.IsCancellationRequested && authorized())
            {
                using var interval = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                interval.CancelAfter(TimeSpan.FromMilliseconds(1100));
                var state = await lease.RenewAsync(interval.Token).ConfigureAwait(false);
                if (state.Sent < sent || state.Sent > maximum) break;
                if (state.Sent > sent) account(state.Sent - sent);
                sent = state.Sent;
                if (state.Complete || sent == maximum || (sent == 0 && Environment.TickCount64 - started > 25_000)) break;
                await Task.Delay(600, lifetime.Token).ConfigureAwait(false);
            }
            return true;
        }
        catch (Exception ex)
        {
            // Exceptions may contain a one-use URL. Keep the logs free of it.
            logger.LogDebug("[Federation] Optional original delivery ended ({Kind})", ex.GetType().Name);
            return committed || http.Response.HasStarted;
        }
        finally
        {
            try { if (lease != null) await lease.DisposeAsync().ConfigureAwait(false); }
            catch (Exception) { /* A lost connection must also expire at the node. */ }
            Slots.Release();
        }
    }
}
