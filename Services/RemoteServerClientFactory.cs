using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Shared factory for <see cref="RemoteServerClient"/> instances. Reuses HttpClients per server
    /// so sockets are shared across requests.
    /// </summary>
    public interface IRemoteServerClientFactory
    {
        /// <summary>
        /// Gets or creates a client for the given server configuration.
        /// </summary>
        RemoteServerClient GetClient(RemoteServer server);

        /// <summary>
        /// Gets or creates a client for the given server ID (must be configured).
        /// </summary>
        RemoteServerClient? GetClient(string serverId);

        /// <summary>
        /// Drops the cached HttpClient for the given server (call on config change).
        /// </summary>
        void Invalidate(string serverId);

        /// <summary>
        /// Drops all cached clients.
        /// </summary>
        void InvalidateAll();

        /// <summary>
        /// Learns whether an http peer permanently redirects to https (see
        /// <see cref="RemoteServerClientFactory.EffectiveUrl"/>). Never throws.
        /// </summary>
        Task<bool> ProbeHttpsUpgradeAsync(RemoteServer server, CancellationToken cancellationToken);
    }

    // The header, base address and wrapper must come from one capture, never
    // from separate reads of a mutable configuration row. Only the fingerprint
    // goes into shared grant caches.
    internal sealed class RemoteServerBinding
    {
        internal RemoteServerBinding(RemoteServer server)
        {
            ArgumentNullException.ThrowIfNull(server);
            // Capture one hop only. Issuer includes the lender ID and its own
            // row digest, not a recursive walk through possibly malformed links.
            ApiKey = server.ApiKey;
            _issuer = PeerPlaybackGrants.Issuer.Capture(server);
            // Config edits do not take the pool lock. Never construct even an
            // unpooled client from a torn address/header pair.
            if (ApiKey != server.ApiKey || BaseUrl != RemoteServerClientFactory.EffectiveUrl(server) || ServerId != server.Id)
            {
                throw new InvalidOperationException("The remote pairing changed during transport creation.");
            }

            _kind = server.Kind;
            Paired = server.Paired;
            _linked = server.Linked;
            Fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                Issuer = _issuer, ApiKey, Kind = _kind, Paired, Linked = _linked
            })));
        }

        private readonly PeerPlaybackGrants.Issuer _issuer;
        private readonly ServerKind _kind;
        private readonly bool _linked;
        internal bool Paired { get; }
        internal string ServerId => _issuer.ServerId;
        internal string BaseUrl => _issuer.PeerBase;
        internal bool Borrowed => !string.IsNullOrEmpty(_issuer.LenderId);
        internal string ApiKey { get; }
        internal string Fingerprint { get; }

        internal bool Matches(RemoteServer server)
            => ApiKey == server.ApiKey && _kind == server.Kind && Paired == server.Paired && _linked == server.Linked
                && _issuer == PeerPlaybackGrants.Issuer.Capture(server);

        internal bool Current(RemoteServer server)
        {
            if (!Matches(server) || !FriendPrivacyPolicy.Active(server)) return false;
            var config = Plugin.Instance?.Configuration;
            if (config == null) return !Borrowed;
            var live = config.RemoteServers.Find(s => s.Id == ServerId);
            if (live == null || !FriendPrivacyPolicy.Active(live) || (!ReferenceEquals(server, live) && !Matches(live))) return false;
            if (!Borrowed) return true;

            var lender = config.RemoteServers.Find(s => s.Id == _issuer.LenderId);
            return lender is { Linked: true } && FriendPrivacyPolicy.Active(lender)
                && LinkedServerService.CannotLink(lender) == null
                && !string.IsNullOrWhiteSpace(lender.LinkKey) && !string.IsNullOrWhiteSpace(lender.IssuedLinkKey)
                && BorrowedViewer.Link(lender) == _issuer.LenderBinding;
        }
    }

    /// <summary>
    /// Default implementation of <see cref="IRemoteServerClientFactory"/>.
    /// </summary>
    public class RemoteServerClientFactory : IRemoteServerClientFactory, IDisposable
    {
        private static readonly TimeSpan HttpsRecheckInterval = TimeSpan.FromHours(24);

        // Keyed by server id; From is the configured URL the check was made for,
        // so editing a server's URL discards its old result.
        private static readonly ConcurrentDictionary<string, (string From, string? To, DateTime CheckedUtc)> HttpsUpgrades = new(StringComparer.OrdinalIgnoreCase);

        private static readonly HttpClient RedirectProbeClient = new(FederationHttp.Handler(allowAutoRedirect: false));

        private readonly ILoggerFactory _loggerFactory;
        private readonly Dictionary<string, (RemoteServerBinding Binding, HttpClient Client)> _httpClients = new();

        /// <summary>
        /// Initializes a new instance of the <see cref="RemoteServerClientFactory"/> class.
        /// </summary>
        public RemoteServerClientFactory(ILoggerFactory loggerFactory)
        {
            _loggerFactory = loggerFactory;
        }

        /// <inheritdoc />
        public RemoteServerClient GetClient(RemoteServer server)
        {
            if (server == null)
            {
                throw new ArgumentNullException(nameof(server));
            }

            var logger = _loggerFactory.CreateLogger<RemoteServerClient>();
            // Serialize capture/publication with invalidation. A detached sync may
            // still need a transport, but must not claim the live row's pool slot.
            lock (_httpClients)
            {
                if (_httpClients.TryGetValue(server.Id, out var pooled) && pooled.Binding.Matches(server))
                {
                    return new RemoteServerClient(server, logger, pooled.Binding, pooled.Client);
                }

                var binding = new RemoteServerBinding(server);
                var name = server.Name;
                var client = RemoteServerClient.CreateDefaultHttpClient(binding, (_, to) => LogBlockedRedirect(binding.ServerId, name, to));
                if (binding.Current(server)) _httpClients[binding.ServerId] = (binding, client);
                return new RemoteServerClient(server, logger, binding, client);
            }
        }

        /// <inheritdoc />
        public RemoteServerClient? GetClient(string serverId)
        {
            var config = Plugin.Instance?.Configuration;
            var server = config?.RemoteServers?.Find(s => s.Id == serverId);
            return server == null ? null : GetClient(server);
        }

        /// <inheritdoc />
        /// <remarks>
        /// The old client is retired, not disposed: a sync, stream or download
        /// still using it would otherwise fail on the spot - saving any setting
        /// during a sync aborted it with "Cannot access a disposed object". New
        /// requests get a fresh client; the retired one's pooled connections close
        /// after the handler's idle timeout and it is then garbage collected.
        /// </remarks>
        public void Invalidate(string serverId)
        {
            lock (_httpClients) _httpClients.Remove(serverId);
        }

        /// <inheritdoc />
        public void InvalidateAll()
        {
            lock (_httpClients) _httpClients.Clear();
        }

        /// <inheritdoc />
        public void Dispose()
        {
            lock (_httpClients)
            {
                foreach (var entry in _httpClients.Values) entry.Client.Dispose();
                _httpClients.Clear();
            }
        }

        /// <summary>
        /// The base URL to actually talk to a peer on: its configured URL, or the
        /// https form of it once <see cref="ProbeHttpsUpgradeAsync"/> has seen the
        /// peer permanently redirect http to https. The configured URL itself is
        /// never rewritten - friend and pool bookkeeping compare it as a string.
        /// </summary>
        public static string EffectiveUrl(RemoteServer server)
        {
            var configured = server.Url.TrimEnd('/');
            return server.Id != null
                && HttpsUpgrades.TryGetValue(server.Id, out var upgrade)
                && string.Equals(upgrade.From, configured, StringComparison.OrdinalIgnoreCase)
                && upgrade.To != null
                    ? upgrade.To
                    : configured;
        }

        /// <summary>
        /// Checks once a day whether an http peer permanently redirects to https on
        /// the same host. Such a peer answers every http request with a
        /// <c>Connection: close</c> redirect (an extra connection and round trip on
        /// every call), and an http Direct-mode media URL is blocked as mixed content
        /// by a browser viewing this server over https. Never throws.
        /// </summary>
        /// <returns>True when the effective URL changed.</returns>
        public async Task<bool> ProbeHttpsUpgradeAsync(RemoteServer server, CancellationToken cancellationToken)
        {
            var configured = server.Url?.TrimEnd('/');
            if (string.IsNullOrEmpty(configured)
                || server.Id == null
                || server.Paired
                || server.Kind != ServerKind.Jellyfin
                || !Uri.TryCreate(configured, UriKind.Absolute, out var uri)
                || uri.Scheme != Uri.UriSchemeHttp
                || (HttpsUpgrades.TryGetValue(server.Id, out var known)
                    && string.Equals(known.From, configured, StringComparison.OrdinalIgnoreCase)
                    && DateTime.UtcNow - known.CheckedUtc < HttpsRecheckInterval))
            {
                return false;
            }

            string? upgraded = null;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                using var response = await RedirectProbeClient.GetAsync($"{configured}/System/Info/Public", HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                upgraded = HttpsUpgradeTarget(uri, response.StatusCode, response.Headers.Location);
            }
            catch (Exception ex)
            {
                _loggerFactory.CreateLogger<RemoteServerClientFactory>().LogDebug(ex, "[Federation] https check for {ServerName} failed", server.Name);
                return false;
            }

            var previous = EffectiveUrl(server);
            HttpsUpgrades[server.Id] = (configured, upgraded, DateTime.UtcNow);
            if (string.Equals(previous, EffectiveUrl(server), StringComparison.Ordinal))
            {
                return false;
            }

            if (upgraded != null)
            {
                _loggerFactory.CreateLogger<RemoteServerClientFactory>().LogInformation(
                    "[Federation] {ServerName} permanently redirects to https; using {Url} for requests and Direct streams",
                    server.Name,
                    upgraded);
            }

            Invalidate(server.Id);
            return true;
        }

        /// <summary>
        /// The https base URL a response upgrades to, or null unless it is a
        /// permanent redirect to https on the same host and the same path.
        /// </summary>
        internal static string? HttpsUpgradeTarget(Uri requested, System.Net.HttpStatusCode status, Uri? location)
        {
            if ((status != System.Net.HttpStatusCode.MovedPermanently && status != System.Net.HttpStatusCode.PermanentRedirect)
                || location == null)
            {
                return null;
            }

            var target = location.IsAbsoluteUri ? location : new Uri(requested, location);
            if (target.Scheme != Uri.UriSchemeHttps
                || !string.Equals(target.Host, requested.Host, StringComparison.OrdinalIgnoreCase)
                || !target.AbsolutePath.EndsWith("/System/Info/Public", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var basePath = target.AbsolutePath.Substring(0, target.AbsolutePath.Length - "/System/Info/Public".Length);
            var requestedBase = requested.AbsolutePath.EndsWith("/System/Info/Public", StringComparison.OrdinalIgnoreCase)
                ? requested.AbsolutePath.Substring(0, requested.AbsolutePath.Length - "/System/Info/Public".Length)
                : requested.AbsolutePath;
            if (!string.Equals(basePath.TrimEnd('/'), requestedBase.TrimEnd('/'), StringComparison.Ordinal))
            {
                return null;
            }

            return target.GetLeftPart(UriPartial.Authority) + basePath.TrimEnd('/');
        }

        /// <summary>Test seam: forgets every learned upgrade.</summary>
        internal static void ResetHttpsUpgradesForTests() => HttpsUpgrades.Clear();

        /// <summary>Test seam: records an upgrade without a network call.</summary>
        internal static void SeedHttpsUpgradeForTests(RemoteServer server, string? upgradedUrl)
            => HttpsUpgrades[server.Id] = (server.Url.TrimEnd('/'), upgradedUrl, DateTime.UtcNow);

        private static readonly ConcurrentDictionary<string, string> RedirectWarned = new();

        private void LogBlockedRedirect(string serverId, string name, Uri to)
        {
            if (RedirectWarned.TryGetValue(serverId, out var seen) && seen == to.IdnHost)
            {
                return;
            }

            RedirectWarned[serverId] = to.IdnHost;
            _loggerFactory.CreateLogger<RemoteServerClientFactory>().LogWarning("[Federation] {ServerName} redirects to {Host}; update its address (the token is not sent to a different host)", name, to.IdnHost);
        }
    }
}
