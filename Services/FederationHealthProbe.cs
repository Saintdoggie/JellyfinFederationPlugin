using System;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.Federation.Configuration;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Federation.Services;

internal sealed record HealthFailure(string Category, DateTime AtUtc);

// Owned by the pinger snapshot, not a second availability cache. Forgetting a friend
// also forgets its version and failures. No error text leaves the pinger.
internal sealed record FederationHealthProbe(string Pairing, DateTime SinceUtc, double? LatencyMs,
    string? PluginVersion, HealthFailure[] Failures)
{
    // Only a local comparison stamp. A reconnect can keep the row id while
    // changing the peer; never label its predecessor's readings as its own.
    internal static string Stamp(RemoteServer server) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(string.Join('\0', server.FederationId, server.Url, server.ApiKey))));

    internal static FederationHealthProbe Record(ServerAvailability state, string pairing, bool online, double? latency, string? version)
    {
        var previous = state.Health;
        var since = previous?.SinceUtc ?? DateTime.MinValue;
        if (previous != null && previous.Pairing != pairing)
        {
            since = state.LastCheckedUtc;
            previous = null;
        }
        var failures = previous?.Failures ?? [];
        if (online)
        {
            return new(pairing, since, latency is >= 0 && double.IsFinite(latency.Value) ? latency : null, SafeVersion(version), failures);
        }

        var failure = new HealthFailure(Category(state.LastError), state.LastCheckedUtc);
        return new(pairing, since, previous?.LatencyMs, previous?.PluginVersion,
            failures.Where(f => f.Category != failure.Category).Prepend(failure).Take(4).ToArray());
    }

    private static string Category(string? error) => error switch
    {
        "HTTP 401" or "HTTP 403" => "AccessDenied",
        "HTTP 404" => "MissingEndpoint",
        "HTTP 429" => "RateLimited",
        "HTTP 408" or "HTTP 504" or "The server did not answer in time." => "Timeout",
        "HttpRequestException" or "SocketException" => "Network",
        _ when error?.EndsWith("; update its address", StringComparison.Ordinal) == true => "Redirect",
        _ when error?.StartsWith("HTTP 5", StringComparison.Ordinal) == true => "ServerError",
        _ => "ProbeFailed"
    };

    // SystemInfo is already buffered by TokenRedirect. Read only the bounded version
    // field. A missing/malformed optional field must never make the friend go offline.
    internal static async Task<string?> VersionAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is not (> 0 and <= HttpContentReader.ControlJsonLimit)) return null;
        try
        {
            using var body = JsonDocument.Parse(await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
            var root = body.RootElement;
            if (root.ValueKind == JsonValueKind.Object
                && (root.TryGetProperty("FederationPluginVersion", out var value) || root.TryGetProperty("federationPluginVersion", out value))
                && value.ValueKind == JsonValueKind.String)
            {
                return SafeVersion(value.GetString());
            }
        }
        catch (Exception) { /* Optional metadata only. */ }
        return null;
    }

    // Jellyfin reports assembly versions with a final .0. Never echo arbitrary
    // peer-supplied text, build labels or four-component address strings.
    internal static string? SafeVersion(string? raw)
        => raw is { Length: <= 23 } && Version.TryParse(raw, out var v)
            && v.Build >= 0 && v.Revision is -1 or 0 && v.Major <= 65535 && v.Minor <= 65535 && v.Build <= 65535
            ? v.ToString(3) : null;
}
