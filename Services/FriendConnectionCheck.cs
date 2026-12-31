using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>Read-only invitation rehearsal. Only the submitted address is contacted.
/// A public response is never evidence of a trusted friend's identity.</summary>
internal static class FriendConnectionCheck
{
    internal const int InvitationProtocol = 1;
    internal sealed record Protocol(int ScopedInvitationProtocol);
    internal sealed record Step(string Label, string Status, string Detail);
    internal sealed record Report(bool Success, string Message, Step[] Checks);
    internal sealed record LocalState(Step Approval, Step ReturnPath, bool AlreadyKnown);

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    // Match the invitation service's address comparison. These are local observations,
    // never a reason to attach a new address to an existing friend's keys.
    internal static LocalState ReadLocalState(PluginConfiguration config, string url, string dashboard)
    {
        bool Same(string address) => string.Equals(address.TrimEnd('/'), url, StringComparison.OrdinalIgnoreCase);
        var incoming = config.IncomingFriendRequests.FirstOrDefault(r => Same(r.RemoteServerUrl));
        var outgoing = config.OutgoingFriendRequests.Any(r => Same(r.RemoteServerUrl));
        var known = config.RemoteServers.Any(s => s.Kind == ServerKind.Jellyfin && !s.IsThroughLink && Same(s.Url));
        var approval = incoming != null
            ? new Step("Approval", "Pending", incoming.IdentityChanged
                ? "The sender's identity changed. Verify it with their admin before reviewing the request."
                : "Your admin needs to review the incoming invitation in Friends.")
            : outgoing
                ? new Step("Approval", "Pending", "Ask their admin to review your invitation in Friends.")
                : known
                    ? new Step("Approval", "Skipped", "A friend already uses this address. Use Test on that friend to check the saved connection.")
                    : new Step("Approval", "Skipped", "No invitation at this address.");

        var configured = !string.IsNullOrEmpty(config.ServerUrl);
        var canReply = configured ? ConfigValidator.IsValidServerUrl(config.ServerUrl)
            : ConfigValidator.IsValidServerUrl(dashboard) && !ConfigValidator.IsPrivateOrLoopbackHost(dashboard);
        var returnPath = !canReply
            ? new Step("Return path", "Failed", "Set this server's public address in Settings → Connection so your friend can reply.")
            : new Step("Return path", "Unknown", "Only the invitation handshake checks whether their server can reach yours.");
        return new LocalState(approval, returnPath, incoming != null || outgoing || known);
    }

    internal static async Task<Report> RunAsync(HttpClient client, string? input, Func<string, LocalState> current,
        CancellationToken cancellationToken)
    {
        var url = (input ?? string.Empty).Trim().TrimEnd('/');
        if (url.Length > 2048 || url.Any(char.IsControl) || url.Contains('\\') || !ConfigValidator.IsValidServerUrl(url))
        {
            const string message = "Enter the full HTTP or HTTPS server address including its base path, without credentials, a query or a fragment.";
            return new(false, message, [new("Address", "Failed", message)]);
        }

        var target = new Uri(url);
        var dns = target.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6
            ? new Step("DNS", "Skipped", "Numeric address.") : new Step("DNS", "Unknown", "Resolution unconfirmed.");
        var tls = target.Scheme == Uri.UriSchemeHttps
            ? new Step("TLS", "Unknown", "Certificate unchecked.") : new Step("TLS", "Skipped", "HTTP is unencrypted. Use HTTPS over the internet.");
        var server = new Step("Server", "Unknown", "No response yet.");
        var path = new Step("Base path", "Unknown", "Unchecked.");
        var jellyfin = new Step("Jellyfin", "Unknown", "Version unavailable.");
        var plugin = new Step("Federation", "Unknown", "Compatibility unchecked.");

        Report Finish()
        {
            // Read the pending lists after network I/O. An invitation can arrive
            // while this check is running. Never hold the sharing lock across I/O.
            var local = current(url);
            Step[] checks = [dns, server, tls, path, jellyfin, plugin, local.Approval, local.ReturnPath];
            var issue = checks.FirstOrDefault(c => c.Status == "Failed");
            if (issue != null) return new(false, issue.Detail, checks);
            if (local.AlreadyKnown) return new(false, local.Approval.Detail, checks);
            if (plugin.Status != "Passed") return new(false, plugin.Detail, checks);
            return new(true, "This server can reach theirs. Choose what to share, send an invitation and ask their admin to accept.", checks);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        Task<HttpResponseMessage> Read(string route) => client.GetAsync(url + route, HttpCompletionOption.ResponseHeadersRead, token);

        try
        {
            using var response = await Read("/System/Info/Public").ConfigureAwait(false);
            if (dns.Status != "Skipped") dns = new("DNS", "Passed", "Name resolved.");
            if (tls.Status != "Skipped") tls = new("TLS", "Passed", "Certificate accepted.");
            server = new("Server", "Passed", $"HTTP {(int)response.StatusCode}.");
            if (!response.IsSuccessStatusCode)
            {
                if ((int)response.StatusCode >= 500)
                    server = new("Server", "Failed", "Their server or reverse proxy reported an error. Ask their admin to check Jellyfin and retry.");
                else
                    path = new("Base path", "Failed", (int)response.StatusCode switch
                    {
                        >= 300 and < 400 => "The address redirects. Ask for the final Jellyfin address including its base path.",
                        401 or 403 => "Ask their admin to let Jellyfin's public server information through the reverse proxy.",
                        _ => "Check their Jellyfin base path. Include any server prefix and remove /web."
                    });
                return Finish();
            }

            var bytes = await HttpContentReader.ReadBytesAsync(response.Content, HttpContentReader.ControlJsonLimit, token).ConfigureAwait(false);
            var info = JsonSerializer.Deserialize<SystemInfo>(bytes, Json);
            if (!Guid.TryParse(info?.Id, out var id) || id == Guid.Empty || string.IsNullOrWhiteSpace(info!.ServerName)
                || !Version.TryParse(info.Version, out var version))
            {
                path = BadPath();
                return Finish();
            }
            path = new("Base path", "Passed", "Jellyfin public information received.");
            jellyfin = new("Jellyfin", "Passed", version.ToString());
            using var protocol = await Read("/Plugins/Federation/Friends/Protocol").ConfigureAwait(false);
            if (protocol.IsSuccessStatusCode)
            {
                var data = await HttpContentReader.ReadBytesAsync(protocol.Content, 4096, token).ConfigureAwait(false);
                var advertised = JsonSerializer.Deserialize<Protocol>(data, Json)?.ScopedInvitationProtocol;
                plugin = advertised switch
                {
                    InvitationProtocol => new("Federation", "Passed", "Compatible invitation protocol."),
                    > 0 => new("Federation", "Failed", "Invitation protocols differ. Ask both admins to update Federation."),
                    _ => UnknownProtocol()
                };
            }
            else if (protocol.StatusCode == HttpStatusCode.NotFound && version.Major < 12)
            {
                // 0.0.135 was the final 10.11 build. Authenticated invitation
                // callbacks arrived in 0.0.205. Prefer an explicitly advertised
                // capability above if a backport ever provides one.
                plugin = new("Federation", "Failed", "This Jellyfin version predates authenticated invitations. Ask their admin to upgrade Jellyfin and Federation before inviting.");
            }
            else if (protocol.StatusCode == HttpStatusCode.NotFound)
            {
                // Older peers may still support invitations. A 401 on the old token
                // route is inconclusive, never a reason to send saved credentials.
                using var legacy = await Read("/Plugins/Federation/Peer/SystemInfo").ConfigureAwait(false);
                plugin = legacy.StatusCode == HttpStatusCode.NotFound
                    ? new("Federation", "Failed", "Federation routes were missing. Ask their admin to check the plugin and reverse proxy.")
                    : UnknownProtocol();
            }
            else plugin = UnknownProtocol();
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or InvalidDataException or JsonException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (path.Status == "Passed")
                plugin = UnknownProtocol();
            else if (ex is OperationCanceledException)
                server = new("Server", "Failed", "The connection timed out. Check the address and ask their admin to confirm the server is online.");
            else if (ex is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError }
                || ex.InnerException is SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain })
                dns = new("DNS", "Failed", "Check the host name and whether this server can resolve it.");
            else if (ex is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } || ex.InnerException is AuthenticationException)
            {
                if (dns.Status != "Skipped") dns = new("DNS", "Passed", "Name resolved.");
                tls = new("TLS", "Failed", "Ask their admin to check the HTTPS port, certificate name, expiry and chain.");
            }
            else if (ex is JsonException or InvalidDataException)
                path = BadPath();
            else
                server = new("Server", "Failed", "Could not reach their server. Check the port and ask their admin to check the server and firewall.");
        }

        return Finish();
    }

    private static Step BadPath() => new("Base path", "Failed", "The response was not Jellyfin public information. Check the base path and reverse proxy login page.");
    private static Step UnknownProtocol() => new("Federation", "Unknown", "Ask their admin to confirm Federation 0.0.205 or newer and check the proxy. Older builds cannot report compatibility here.");
}
