using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Linked servers: two servers of one owner that are already friends, joined
    /// after an admin on each clicks "Link" and types the six-digit code the
    /// other server shows (<see cref="LinkCode"/>). Linked servers then use each
    /// other's friends as their own: server B gets server A's own key for each of
    /// A's friends, so to those friends B is A - same sharing, limits and
    /// conversion rules, nothing for them to accept. Settings are not shared.
    /// </summary>
    /// <remarks>
    /// <para>Trust: whoever controls either server can act as the other towards
    /// its friends, which is what linking means. The codes make sure one person
    /// holds both admin pages: a friend's key alone cannot start or finish a
    /// link, because the code is only ever shown on the admin page. Keys only
    /// travel over https, a private or Tailscale address, or a local host name.</para>
    /// <para>A friend used through a link (<see cref="RemoteServer.IsThroughLink"/>)
    /// is read and played only: it never calls this server, is never sent an
    /// unfriend, rule, pool, party, viewer or direct-link message, and is not
    /// passed on again (no chains). A direct friendship always wins over one
    /// through a link.</para>
    /// </remarks>
    public sealed partial class LinkedServerService : BackgroundService
    {
        /// <summary>How long a started link waits for both codes.</summary>
        internal static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(10);

        /// <summary>Wrong codes allowed before a started link is dropped.</summary>
        internal const int MaxAttempts = 5;

        /// <summary>How often friends are fetched again from each linked server.</summary>
        internal static readonly TimeSpan RefreshEvery = TimeSpan.FromMinutes(30);

        private readonly ILogger<LinkedServerService> _logger;
        private readonly IRemoteServerClientFactory _clientFactory;
        private readonly IServiceProvider? _services;
        private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, DateTime> _peerAsked = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim _importLock = new(1, 1);
        internal TimeSpan InitialRefreshDelay { get; set; } = TimeSpan.FromMinutes(1);

        /// <summary>Initializes a new instance of the <see cref="LinkedServerService"/> class.</summary>
        public LinkedServerService(ILogger<LinkedServerService> logger, IRemoteServerClientFactory clientFactory, IServiceProvider? services = null)
        {
            _logger = logger;
            _clientFactory = clientFactory;
            _services = services;
        }

        /// <summary>Clock, replaceable in tests.</summary>
        internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

        /// <summary>Test seam: what happens after a link's direction changed (default: remove or sync that server's titles).</summary>
        internal Func<RemoteServer, bool, Task>? AfterDirection { get; set; }

        /// <summary>Test seam: what happens after friends were added, changed or removed (default: sync and reconcile).</summary>
        internal Func<IReadOnlyList<string>, IReadOnlyList<LibraryMapping>, Task>? AfterImport { get; set; }

        private static PluginConfiguration Config => Plugin.Instance!.Configuration;

        /// <inheritdoc />
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await Task.Delay(InitialRefreshDelay, stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await RefreshAllAsync(stoppingToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    _logger.LogWarning("[Federation] Linked server refresh deferred ({Type})", ex.GetType().Name);
                }
                await Task.Delay(RefreshEvery, stoppingToken).ConfigureAwait(false);
            }
        }

        /// <inheritdoc />
        public override void Dispose()
        {
            base.Dispose();
            _importLock.Dispose();
        }

        /// <summary>
        /// Whether keys may be sent to <paramref name="url"/>: https, a private or
        /// Tailscale address, or a local name (no dot, or .local/.lan/.internal/.home.arpa).
        /// </summary>
        internal static bool TransportIsPrivate(string? url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return false;
            }

            if (uri.Scheme == Uri.UriSchemeHttps)
            {
                return true;
            }

            if (uri.Scheme != Uri.UriSchemeHttp)
            {
                return false;
            }

            var host = uri.Host.TrimEnd('.').ToLowerInvariant();
            return ConfigValidator.IsPrivateOrLoopbackHost(url)
                || (uri.HostNameType == UriHostNameType.Dns && !host.Contains('.', StringComparison.Ordinal))
                || host.EndsWith(".local", StringComparison.Ordinal)
                || host.EndsWith(".lan", StringComparison.Ordinal)
                || host.EndsWith(".internal", StringComparison.Ordinal)
                || host.EndsWith(".home.arpa", StringComparison.Ordinal);
        }

        /// <summary>Why <paramref name="friend"/> cannot be linked, or null when it can.</summary>
        internal static string? CannotLink(RemoteServer? friend)
        {
            if (friend == null)
            {
                return "Friend not found.";
            }

            if (friend.Kind != ServerKind.Jellyfin || friend.IsThroughLink)
            {
                return "Only a Jellyfin server you are friends with directly can be linked.";
            }

            if (friend.Paired)
            {
                return "A friend connected with pairing codes can't be linked.";
            }

            if (!friend.Enabled || string.IsNullOrEmpty(friend.ApiKey) || string.IsNullOrEmpty(friend.IssuedApiKey))
            {
                return $"{friend.Name} is switched off or not fully connected. Reconnect it first.";
            }

            if (!TransportIsPrivate(friend.Url))
            {
                return $"{friend.Name}'s address is plain http on the internet. Linking sends keys, so it needs an https address (or a private or Tailscale one).";
            }

            return null;
        }

        /// <summary>Admin: what the page shows for every friend that is linked or being linked.</summary>
        internal IReadOnlyList<LinkStatus> Status()
        {
            lock (Plugin.Instance!.SharingLock) return ReadStatus();
        }

        private IReadOnlyList<LinkStatus> ReadStatus()
        {
            var now = UtcNow();
            Sweep(now);
            var servers = Config.RemoteServers ?? new List<RemoteServer>();
            var result = new List<LinkStatus>();
            foreach (var friend in servers.Where(s => s.Kind == ServerKind.Jellyfin && !s.IsThroughLink))
            {
                if (_pending.TryGetValue(friend.Id, out var pending) && CurrentAttempt(friend.Id, pending) == null) pending = null;
                var asked = _peerAsked.TryGetValue(friend.Id, out var at) && now - at < PendingLifetime;
                if (!friend.Linked && pending == null && !asked)
                {
                    continue;
                }

                result.Add(new LinkStatus(
                    friend.Id,
                    friend.Name,
                    friend.Linked,
                    friend.LinkedAtUtc,
                    pending == null ? null : LinkCode.Current(pending.Secret, now),
                    pending == null ? 0 : LinkCode.SecondsLeft(now),
                    pending == null ? 0 : (int)Math.Max(0, (pending.CreatedUtc + PendingLifetime - now).TotalSeconds),
                    asked,
                    pending?.AcceptedAttempt != null,
                    pending?.ReceivedKey != null,
                    pending == null ? 0 : MaxAttempts - pending.Attempts,
                    servers.Where(s => s.ViaLinkedServerId == friend.Id).Select(s => s.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList(),
                    CannotLink(friend),
                    friend.LinkCatalog,
                    friend.LinkCatalogPeer,
                    LinkCatalog.ReceivesHere(friend),
                    LinkCatalog.SendsThere(friend),
                    friend.Linked ? LinkCatalog.Describe(friend) : null));
            }

            return result;
        }

        /// <summary>Admin: starts linking with <paramref name="friendId"/>; shows a code and tells the friend.</summary>
        internal async Task<(bool Ok, string Message)> StartAsync(string friendId, CancellationToken cancellationToken)
        {
            RemoteServer? friend;
            Pending pending;
            lock (Plugin.Instance!.SharingLock)
            {
                friend = Config.RemoteServers?.FirstOrDefault(s => s.Id == friendId);
                var why = CannotLink(friend);
                if (why != null) return (false, why);
                if (!FriendPrivacyPolicy.Active(friend)) return (false, "This friend is not active.");
                if (friend!.Linked) return (false, $"{friend.Name} is already linked.");
                if (DecisionPending(friendId)) return (false, ConfirmAgain);
                pending = new Pending(friend, UtcNow());
                _pending[friend.Id] = pending;
            }
            var (status, _) = await _clientFactory.GetClient(friend).SendLinkAsync<LinkAnswer>(HttpMethod.Post, "Request", new { }, null, cancellationToken).ConfigureAwait(false);
            lock (Plugin.Instance!.SharingLock)
            {
                if (CurrentAttempt(friendId, pending) == null) return (false, LinkChanged);
            }
            _logger.LogInformation("[Federation] Started linking with {Name}", friend.Name);
            return status is >= 200 and < 300
                ? (true, $"Type this code on {friend.Name} (its Friends tab → this server → Link), then type {friend.Name}'s code here.")
                : (true, $"{friend.Name} could not be told (it may run an older version). Open {friend.Name} yourself, click Link there, and swap codes.");
        }

        /// <summary>Admin: stops a link that is being made.</summary>
        internal bool Cancel(string friendId)
        {
            lock (Plugin.Instance!.SharingLock)
            {
                if (DecisionPending(friendId)) return false;
                _pending.TryRemove(friendId, out _);
                _peerAsked.TryRemove(friendId, out _);
                return true;
            }
        }

        /// <summary>
        /// Admin: the code shown on the other server, typed here. Sends it with
        /// this server's new link key; the other server checks it against its own
        /// secret. The link is made once both codes were accepted.
        /// </summary>
        internal async Task<(bool Ok, string Message)> EnterCodeAsync(string friendId, string? code, CancellationToken cancellationToken)
        {
            RemoteServer? friend;
            Pending? pending;
            long verifyGeneration;
            string? receivedAtSend;
            var digits = LinkCode.Normalize(code);
            bool retry;
            lock (Plugin.Instance!.SharingLock)
            {
                if (!_pending.TryGetValue(friendId, out pending))
                    return (false, "Click Link first, so this server shows its own code too.");
                friend = CurrentAttempt(friendId, pending);
                if (friend == null) return (false, LinkChanged);
                retry = pending.Ready && (pending.Witnessed || string.IsNullOrWhiteSpace(code));
                if (!retry && digits != null) pending.VerifyGeneration++;
                verifyGeneration = pending.VerifyGeneration;
                receivedAtSend = pending.ReceivedAttempt;
            }
            if (retry) return await FinishAsync(friendId, pending, cancellationToken).ConfigureAwait(false);

            if (digits == null)
            {
                return (false, "Type the six digits shown on the other server.");
            }

            var verify = new LinkVerifyBody { Code = digits, Key = pending.MyIssuedKey, Attempt = pending.Attempt };
            var (status, answer) = await _clientFactory.GetClient(friend).SendLinkAsync<LinkAnswer>(HttpMethod.Post, "Verify", verify, null, cancellationToken).ConfigureAwait(false);
            if (status == 0)
            {
                return (false, $"{friend.Name} could not be reached.");
            }

            if (status == 404)
            {
                return (false, $"{friend.Name} runs a version without linking. Update it first.");
            }

            if (answer == null || !answer.Ok)
            {
                return (false, answer?.Error switch
                {
                    "not-started" => $"Click Link on {friend.Name} first, then type its code here.",
                    "update-required" => "Update Federation on both servers before making a new link.",
                    "too-many" => $"Too many wrong codes: {friend.Name} stopped this link. Start again on both servers.",
                    _ => $"That is not the code {friend.Name} shows. Codes change every {LinkCode.StepSeconds} seconds."
                });
            }

            lock (Plugin.Instance!.SharingLock)
            {
                friend = CurrentAttempt(friendId, pending);
                if (friend == null) return (false, LinkChanged);
                if (pending.Witnessed) return (false, ConfirmAgain);
                if (pending.VerifyGeneration != verifyGeneration) return (false, LinkChanged);
                if (!ValidAttempt(answer.Attempt)) return (false, "Update Federation on both servers before making a new link.");
                // A lost restart notice can leave an old incoming approval. Only
                // replace one already present at send, never a newer peer's entry.
                if (pending.ReceivedAttempt != answer.Attempt)
                {
                    if (pending.ReceivedAttempt != receivedAtSend) return (false, LinkChanged);
                    pending.ReceivedAttempt = pending.ReceivedKey = null;
                }
                pending.AcceptedAttempt = answer.Attempt;
                if (!pending.Ready) return (true, $"{friend.Name} accepted this code. Now type this server's code on {friend.Name}.");
            }
            return await FinishAsync(friendId, pending, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Admin: sets which way titles flow over the link with
        /// <paramref name="friendId"/> (from this side), and tells the linked
        /// server so both store the same value. When it can't be told, this side
        /// keeps the new value and the narrower of the two applies until they
        /// agree (<see cref="LinkCatalog.ReceivesHere"/>).
        /// </summary>
        internal async Task<(bool Ok, string Message)> SetDirectionAsync(string friendId, int direction, CancellationToken cancellationToken)
        {
            if (!LinkCatalog.IsValid(direction)) return (false, "Unknown direction.");
            var value = (LinkCatalogDirection)direction;
            RemoteServer? friend;
            LinkSnapshot link;
            bool receivedBefore;
            lock (Plugin.Instance!.SharingLock)
            {
                friend = Config.RemoteServers?.FirstOrDefault(s => s.Id == friendId && !s.IsThroughLink);
                if (friend == null || !friend.Linked) return (false, "This server is not linked.");
                link = new LinkSnapshot(friend);
                receivedBefore = LinkCatalog.ReceivesHere(friend);
                friend.LinkCatalog = value;
                Plugin.Instance.SaveConfiguration();
            }

            var (status, answer) = await _clientFactory.GetClient(friend).SendLinkAsync<LinkAnswer>(HttpMethod.Post, "Direction", new LinkDirectionBody { Direction = (int)value }, link.Key, cancellationToken).ConfigureAwait(false);
            var told = status is >= 200 and < 300 && answer?.Ok == true;
            lock (Plugin.Instance.SharingLock)
            {
                friend = link.Resolve(Config);
                if (friend == null || friend.LinkCatalog != value) return (false, "The link changed. Refresh and check its direction.");
                if (told)
                {
                    friend.LinkCatalogPeer = value;
                    Plugin.Instance.SaveConfiguration();
                }
            }

            _logger.LogInformation("[Federation] Link with {Name}: {Direction}", friend.Name, LinkCatalog.Describe(friend));
            await DirectionChangedAsync(friend, receivedBefore).ConfigureAwait(false);
            if (told)
            {
                return (true, LinkCatalog.Describe(friend) + ". " + friend.Name + " has the same setting.");
            }

            return (true, status == 404
                ? $"Saved here, but {friend.Name} runs an older version that can't store this. Update the other server; until then the narrower setting applies."
                : $"Saved here, but {friend.Name} could not be told. It is told again when it answers; until then the narrower setting applies.");
        }

        /// <summary>Peer: the linked server's admin changed the direction (sent from its side).</summary>
        internal async Task<LinkAnswer> PeerSetDirectionAsync(RemoteServer caller, LinkDirectionBody? body)
        {
            if (body == null || !LinkCatalog.IsValid(body.Direction))
            {
                return new LinkAnswer { Ok = false, Error = "invalid" };
            }

            var mine = LinkCatalog.Mirror((LinkCatalogDirection)body.Direction);
            bool receivedBefore;
            lock (Plugin.Instance!.SharingLock)
            {
                if (!caller.Linked || !FriendPrivacyPolicy.Active(caller) || !Config.RemoteServers.Contains(caller))
                    return new LinkAnswer { Ok = false, Error = "not-linked" };
                receivedBefore = LinkCatalog.ReceivesHere(caller);
                caller.LinkCatalog = mine;
                caller.LinkCatalogPeer = mine;
                Plugin.Instance.SaveConfiguration();
            }
            _logger.LogInformation("[Federation] {Name} changed the link: {Direction}", caller.Name, LinkCatalog.Describe(caller));
            await DirectionChangedAsync(caller, receivedBefore).ConfigureAwait(false);
            return new LinkAnswer { Ok = true, Linked = true };
        }

        // Called under SharingLock with the exact pairing that supplied this status.
        private static void NotePeerDirection(RemoteServer linked, int? reported)
        {
            if (reported is not int value || !LinkCatalog.IsValid(value)) return;
            var mirrored = LinkCatalog.Mirror((LinkCatalogDirection)value);
            if (linked.LinkCatalogPeer == mirrored) return;
            linked.LinkCatalogPeer = mirrored;
            Plugin.Instance!.SaveConfiguration();
        }

        private async Task DirectionChangedAsync(RemoteServer linked, bool receivedBefore)
        {
            if (receivedBefore == LinkCatalog.ReceivesHere(linked))
            {
                return;
            }

            if (AfterDirection != null)
            {
                await AfterDirection(linked, receivedBefore).ConfigureAwait(false);
                return;
            }

            var services = _services;
            if (services == null)
            {
                return;
            }

            var linkedId = linked.Id;
            _ = Task.Run(async () =>
            {
                try
                {
                    var sync = services.GetService<FederationSyncService>();
                    if (sync == null)
                    {
                        return;
                    }

                    if (receivedBefore)
                    {
                        // Its titles stop coming here: take them out now, through
                        // the same sweep and reconcile as an unticked library.
                        var persistence = services.GetService<FederationItemPersistenceService>();
                        var cache = services.GetService<FederationItemCache>();
                        foreach (var name in sync.PruneUnselectedServerSources())
                        {
                            var mapping = Config.LibraryMappings?.FirstOrDefault(m => string.Equals(m.LocalLibraryName, name, StringComparison.OrdinalIgnoreCase));
                            if (mapping != null && persistence != null)
                            {
                                await persistence.ReconcileMappingAsync(mapping, CancellationToken.None).ConfigureAwait(false);
                            }
                        }

                        if (cache != null)
                        {
                            await cache.SaveAsync(CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                    else if (Config.RemoteServers.Any(s => s.Id == linkedId))
                    {
                        await sync.SyncServerAsync(linkedId, CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Federation] Applying the link direction failed; the next sync applies it");
                }
            });
        }

        /// <summary>Peer: the friend's admin clicked Link (shown here so this admin clicks it too).</summary>
        internal void PeerRequested(RemoteServer caller)
        {
            lock (Plugin.Instance!.SharingLock)
            {
                if (!Config.RemoteServers.Contains(caller) || caller.Linked || !FriendPrivacyPolicy.Active(caller)) return;
                _peerAsked[caller.Id] = UtcNow();
                if (!_pending.TryGetValue(caller.Id, out var pending) || pending.Witnessed) return;
                // A new attempt on the peer retires both approvals and any
                // verification still in flight. Do not reset the attempt budget.
                pending.VerifyGeneration++;
                pending.AcceptedAttempt = pending.ReceivedAttempt = pending.ReceivedKey = null;
            }
        }

        private static bool ValidAttempt(string? value) => Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty;

        /// <summary>Peer: the friend's admin typed this server's code.</summary>
        internal LinkAnswer PeerVerify(RemoteServer caller, LinkVerifyBody? body)
        {
            if (CannotLink(caller) != null || body == null || string.IsNullOrEmpty(body.Key) || body.Key.Length != 64)
            {
                return new LinkAnswer { Ok = false, Error = "invalid" };
            }

            lock (Plugin.Instance!.SharingLock)
            {
                if (!_pending.TryGetValue(caller.Id, out var pending) || CurrentAttempt(caller.Id, pending) != caller)
                    return new LinkAnswer { Ok = false, Error = "not-started" };

                if (pending.Witnessed) return new LinkAnswer { Error = "confirming" };
                var now = UtcNow();
                if (!LinkCode.Matches(pending.Secret, body.Code, now))
                {
                    pending.Attempts++;
                    if (pending.Attempts >= MaxAttempts)
                    {
                        _pending.TryRemove(caller.Id, out _);
                        _logger.LogWarning("[Federation] Stopped linking with {Name}: {Count} wrong codes", caller.Name, MaxAttempts);
                        return new LinkAnswer { Ok = false, Error = "too-many" };
                    }

                    return new LinkAnswer { Ok = false, Error = "wrong-code" };
                }

                if (!ValidAttempt(body.Attempt)) return new LinkAnswer { Ok = false, Error = "update-required" };
                // Request is best effort. Even if the restart notice was lost,
                // a new peer attempt can never inherit a previous approval.
                if (pending.AcceptedAttempt != body.Attempt) pending.AcceptedAttempt = null;
                if (pending.ReceivedAttempt == body.Attempt && pending.ReceivedKey != body.Key)
                    return new LinkAnswer { Ok = false, Error = "invalid" };
                pending.ReceivedAttempt = body.Attempt;
                pending.ReceivedKey = body.Key;
                // Verify records one code only. A delayed message is not evidence
                // that its sender still has this pending attempt.
                return new LinkAnswer { Ok = true, Attempt = pending.Attempt };
            }
        }

        /// <summary>True when <paramref name="caller"/> is linked and presented its link key.</summary>
        internal static bool IsLinkedCaller(RemoteServer? caller, string? presentedKey)
            => caller != null
                && caller.Linked
                && !string.IsNullOrEmpty(caller.IssuedLinkKey)
                && !string.IsNullOrEmpty(presentedKey)
                && FederationTokenAuth.FixedTimeEquals(caller.IssuedLinkKey, presentedKey);

        /// <summary>
        /// Peer: this server's own friends, with this server's key for each, for
        /// the linked server <paramref name="caller"/>. Never friends this server
        /// itself uses through a link, paired friends, Plex/Companion entries, or
        /// the caller.
        /// </summary>
        internal static List<LinkedFriend> Export(RemoteServer caller)
        {
            var config = Config;
            var mappings = config.LibraryMappings ?? new List<LibraryMapping>();
            return (config.RemoteServers ?? new List<RemoteServer>())
                .Where(s => s.Kind == ServerKind.Jellyfin
                    && s.Enabled
                    && !s.IsThroughLink
                    && !s.Paired
                    && FriendPrivacyPolicy.ShowsFriend(caller, s)
                    && !string.IsNullOrEmpty(s.ApiKey)
                    && ConfigValidator.IsValidServerUrl(s.Url)
                    && !string.Equals(s.FederationId, caller.FederationId, StringComparison.OrdinalIgnoreCase))
                .Select(s => new LinkedFriend
                {
                    FederationId = s.FederationId,
                    Name = s.Name,
                    Url = s.Url,
                    Key = s.ApiKey,
                    Libraries = mappings
                        .Where(m => m.Enabled)
                        .SelectMany(m => (m.RemoteLibrarySources ?? new List<RemoteLibrarySource>())
                            .Where(src => src.ServerId == s.Id)
                            .Select(src => new LinkedLibrary { Id = src.RemoteLibraryId, Name = src.RemoteLibraryName, MediaType = m.MediaType }))
                        .GroupBy(l => l.Id, StringComparer.Ordinal)
                        .Select(g => g.First())
                        .ToList()
                })
                .ToList();
        }

        /// <summary>Peer: the linked server unlinked; forget the link and the friends used through it.</summary>
        internal Task PeerRemovedAsync(RemoteServer caller, CancellationToken cancellationToken)
            => RemoveThroughAsync(new LinkSnapshot(caller), unlink: true, cancellationToken);

        /// <summary>Admin: unlinks <paramref name="friendId"/> on both servers (the other side best effort).</summary>
        internal async Task<(bool Ok, string Message)> UnlinkAsync(string friendId, CancellationToken cancellationToken)
        {
            var friend = Config.RemoteServers?.FirstOrDefault(s => s.Id == friendId);
            if (friend == null || !friend.Linked)
            {
                return (false, "This server is not linked.");
            }

            var link = new LinkSnapshot(friend);
            await _clientFactory.GetClient(friend).SendLinkAsync<LinkAnswer>(HttpMethod.Post, "Remove", new { }, link.Key, cancellationToken).ConfigureAwait(false);
            // The peer may already have revoked the link. Finish locally even if
            // the request ends while we wait for an import to release the lock.
            var removed = await RemoveThroughAsync(link, unlink: true, CancellationToken.None).ConfigureAwait(false);
            if (removed < 0)
            {
                return (false, "The link changed while unlinking. Refresh and try again.");
            }

            return (true, $"Unlinked from {friend.Name}. {removed} friend(s) used through it were removed here; the friendship with {friend.Name} itself stays.");
        }

        /// <summary>
        /// Called after this server removed <paramref name="server"/>: a linked
        /// server takes its friends with it; one of this server's own friends is
        /// dropped from every linked server soon after.
        /// </summary>
        internal async Task OnServerRemovedAsync(RemoteServer server, CancellationToken cancellationToken)
        {
            if (server.Linked)
            {
                await RemoveThroughAsync(new LinkSnapshot(server), unlink: false, cancellationToken).ConfigureAwait(false);
            }
            else if (!server.IsThroughLink)
            {
                await NotifyLinkedAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>Tells every linked server that this server's friends changed.</summary>
        internal async Task NotifyLinkedAsync(CancellationToken cancellationToken)
        {
            foreach (var linked in (Config.RemoteServers ?? new List<RemoteServer>()).Where(s => s.Linked && s.Enabled).ToList())
            {
                await _clientFactory.GetClient(linked).SendLinkAsync<LinkAnswer>(HttpMethod.Post, "Changed", new { }, linked.LinkKey, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>Fetches friends again from every linked server.</summary>
        internal async Task RefreshAllAsync(CancellationToken cancellationToken)
        {
            foreach (var linked in (Config.RemoteServers ?? new List<RemoteServer>()).Where(s => s.Linked).ToList())
            {
                try
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    budget.CancelAfter(TimeSpan.FromSeconds(30));
                    await RefreshStatusAsync(linked, budget.Token).ConfigureAwait(false);
                    budget.Token.ThrowIfCancellationRequested();
                    await ImportFromAsync(linked, budget.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning("[Federation] Could not fetch friends from linked server {Name} ({Type})", linked.Name, ex.GetType().Name);
                }
            }
        }

        /// <summary>The capabilities this version offers over a link (<c>Peer/Linked/Status</c>).</summary>
        internal static readonly string[] Capabilities = { "link-direction" };

        /// <summary>Test seam / part 4: adds this server's state (hardware, disk, jobs) to its status answer.</summary>
        internal static Action<LinkPeerStatus, RemoteServer>? FillStatus { get; set; }

        /// <summary>What this server tells <paramref name="caller"/> about itself.</summary>
        internal static LinkPeerStatus OwnStatus(RemoteServer caller)
        {
            var status = new LinkPeerStatus
            {
                Version = Plugin.Instance?.Version?.ToString() ?? string.Empty,
                Direction = (int)caller.LinkCatalog,
                Capabilities = Capabilities.ToList()
            };
            FillStatus?.Invoke(status, caller);
            return status;
        }

        /// <summary>Last status each linked server reported, by local id.</summary>
        internal ConcurrentDictionary<string, (DateTime AtUtc, LinkPeerStatus? Status, int HttpStatus)> PeerStatus { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Asks <paramref name="linked"/> for its status (version, direction,
        /// capabilities, ...) and notes the direction it has. Null when it did
        /// not answer; a 404 means it runs a version older than 0.0.222.
        /// </summary>
        internal async Task<LinkPeerStatus?> RefreshStatusAsync(RemoteServer linked, CancellationToken cancellationToken)
        {
            var link = new LinkSnapshot(linked);
            if (!linked.Linked || CannotLink(linked) != null || string.IsNullOrEmpty(link.Key))
            {
                return null;
            }

            var (status, body) = await _clientFactory.GetClient(linked).SendLinkAsync<LinkPeerStatus>(HttpMethod.Get, "Status", null, link.Key, cancellationToken).ConfigureAwait(false);
            await _importLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                RemoteServer? current;
                bool receivedBefore;
                lock (Plugin.Instance!.SharingLock)
                {
                    current = link.Resolve(Config);
                    if (current == null || CannotLink(current) != null) return null;
                    var ok = status is >= 200 and < 300 && body != null;
                    PeerStatus[current.Id] = (UtcNow(), ok ? body : null, status);
                    if (!ok) return null;
                    receivedBefore = LinkCatalog.ReceivesHere(current);
                    NotePeerDirection(current, body!.Direction);
                }
                await DirectionChangedAsync(current, receivedBefore).ConfigureAwait(false);
                return body;
            }
            finally
            {
                _importLock.Release();
            }
        }

        /// <summary>
        /// Fetches <paramref name="linked"/>'s friends and makes this server's
        /// friends-through-the-link match them: added, updated (renamed, new key),
        /// or removed. Their libraries go into this server's libraries of the
        /// same type. Returns how many rows changed, or -1 for an unavailable
        /// or stale response (nothing is removed then).
        /// </summary>
        internal async Task<int> ImportFromAsync(RemoteServer linked, CancellationToken cancellationToken)
        {
            var link = new LinkSnapshot(linked);
            if (!linked.Linked || CannotLink(linked) != null || string.IsNullOrEmpty(link.Key))
            {
                return -1;
            }

            var (status, friends) = await _clientFactory.GetClient(linked).SendLinkAsync<List<LinkedFriend>>(HttpMethod.Get, "Friends", null, link.Key, cancellationToken).ConfigureAwait(false);
            if (status is < 200 or >= 300 || friends == null)
            {
                _logger.LogInformation("[Federation] Linked server {Name} did not list its friends (HTTP {Status}); keeping what is here", linked.Name, status);
                return -1;
            }

            return await ApplyAsync(link, friends, cancellationToken).ConfigureAwait(false);
        }

        // A config save can replace the row, and a new handshake can reuse it.
        // Bind the reply to the keys in effect when the request was sent.
        private readonly struct LinkSnapshot(RemoteServer server)
        {
            public string Id { get; } = server.Id;
            public string Key { get; } = server.LinkKey;
            private string IssuedKey { get; } = server.IssuedLinkKey;
            private string Binding { get; } = BorrowedViewer.Link(server);

            public RemoteServer? Resolve(PluginConfiguration config, bool revoking = false)
            {
                var id = Id;
                var current = config.RemoteServers?.FirstOrDefault(s => s.Id == id);
                return current != null && current.Linked
                    && current.LinkKey == Key && current.IssuedLinkKey == IssuedKey
                    && (revoking || FriendPrivacyPolicy.Active(current) && Binding == BorrowedViewer.Link(current)) ? current : null;
            }
        }

        /// <summary>The reconciliation step of <see cref="ImportFromAsync"/>, on an already fetched list.</summary>
        internal Task<int> ApplyAsync(RemoteServer linked, IReadOnlyList<LinkedFriend> friends, CancellationToken cancellationToken)
            => ApplyAsync(new LinkSnapshot(linked), friends, cancellationToken);

        private async Task<int> ApplyAsync(LinkSnapshot link, IReadOnlyList<LinkedFriend> friends, CancellationToken cancellationToken)
        {
            await _importLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var touchedServers = new List<string>();
                var touchedMappings = new HashSet<LibraryMapping>();
                int changed;
                lock (Plugin.Instance!.SharingLock)
                {
                    var config = Config;
                    var current = link.Resolve(config);
                    if (current == null || CannotLink(current) != null) return -1;
                    changed = Reconcile(config, current, friends, touchedServers, touchedMappings);
                }

                if (changed > 0 || touchedMappings.Count > 0)
                    await AfterChangeAsync(touchedServers, touchedMappings.ToList()).ConfigureAwait(false);
                return changed;
            }
            finally
            {
                _importLock.Release();
            }
        }

        private int Reconcile(PluginConfiguration config, RemoteServer linked, IReadOnlyList<LinkedFriend> friends,
            List<string> touchedServers, HashSet<LibraryMapping> touchedMappings)
        {
            config.LibraryMappings ??= new List<LibraryMapping>();
            var selfId = config.LocalFederationId ?? string.Empty;
            var selfUrl = (config.ServerUrl ?? string.Empty).TrimEnd('/');
            var direct = config.RemoteServers.Where(s => !s.IsThroughLink).ToList();
            var mine = config.RemoteServers.Where(s => s.ViaLinkedServerId == linked.Id).ToList();
            // Each exact source may already have its own destination. Respect
            // disabled mappings as well, so a refresh cannot re-enable one.
            var assigned = config.LibraryMappings.SelectMany(m => m.RemoteLibrarySources ?? [])
                .Select(s => (s.ServerId, s.RemoteLibraryId)).ToHashSet();
            var keep = new HashSet<string>(StringComparer.Ordinal);
            var changed = 0;

            foreach (var f in friends.Take(500))
            {
                if (f == null
                    || string.IsNullOrEmpty(f.Key) || f.Key.Length > 128
                    || !ConfigValidator.IsValidServerUrl(f.Url)
                    || (!string.IsNullOrEmpty(f.FederationId) && string.Equals(f.FederationId, selfId, StringComparison.OrdinalIgnoreCase))
                    || (selfUrl.Length > 0 && string.Equals(f.Url.TrimEnd('/'), selfUrl, StringComparison.OrdinalIgnoreCase))
                    || string.Equals(f.FederationId, linked.FederationId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // A friendship of this server's own always wins.
                if (direct.Any(d => SameServer(d, f.FederationId, f.Url)))
                {
                    continue;
                }

                // Another linked server already provides it: first one wins.
                if (config.RemoteServers.Any(s => s.IsThroughLink && s.ViaLinkedServerId != linked.Id && SameServer(s, f.FederationId, f.Url)))
                {
                    continue;
                }

                var row = mine.FirstOrDefault(s => SameServer(s, f.FederationId, f.Url));
                var name = string.IsNullOrWhiteSpace(f.Name) ? f.Url : f.Name!.Trim();
                if (name.Length > 100)
                {
                    name = name[..100];
                }

                if (row == null)
                {
                    row = new RemoteServer
                    {
                        Id = Guid.NewGuid().ToString(),
                        Kind = ServerKind.Jellyfin,
                        Name = name,
                        Url = f.Url.TrimEnd('/'),
                        ApiKey = f.Key,
                        FederationId = f.FederationId ?? string.Empty,
                        Enabled = true,
                        StreamingMode = StreamingMode.Direct,
                        ShareAllLibraries = false,
                        AllowDownloads = false,
                        ViaLinkedServerId = linked.Id
                    };
                    config.RemoteServers.Add(row);
                    changed++;
                    touchedServers.Add(row.Id);
                }
                else if (row.ApiKey != f.Key || row.Url != f.Url.TrimEnd('/') || row.Name != name)
                {
                    // A reader holding the prior row must see the old address AND
                    // key, even when this refresh changes both at once.
                    var index = config.RemoteServers.IndexOf(row);
                    if (index < 0 || !ReferenceEquals(config, Config)) return -1;
                    var next = row.WithEndpoint(f.Url.TrimEnd('/'), f.Key);
                    next.Name = name;
                    config.RemoteServers[index] = next;
                    mine[mine.IndexOf(row)] = next;
                    row = next;
                    changed++;
                    touchedServers.Add(row.Id);
                    _clientFactory.Invalidate(row.Id);
                }

                keep.Add(row.Id);
                foreach (var lib in (f.Libraries ?? new List<LinkedLibrary>()).Take(200))
                {
                    if (lib == null || string.IsNullOrWhiteSpace(lib.Id))
                    {
                        continue;
                    }

                    if (!assigned.Add((row.Id, lib.Id))) continue;
                    var mapping = MappingFor(config, lib.MediaType);
                    mapping.RemoteLibrarySources.Add(new RemoteLibrarySource { ServerId = row.Id, ServerName = row.Name, RemoteLibraryId = lib.Id, RemoteLibraryName = lib.Name ?? string.Empty });
                    if (!mapping.RemoteServerIds.Contains(row.Id))
                    {
                        mapping.RemoteServerIds.Add(row.Id);
                    }

                    touchedMappings.Add(mapping);
                    if (!touchedServers.Contains(row.Id))
                    {
                        touchedServers.Add(row.Id);
                    }
                }
            }

            var gone = mine.Where(s => !keep.Contains(s.Id)).ToList();
            foreach (var row in gone)
            {
                foreach (var mapping in RemoveRow(config, row))
                {
                    touchedMappings.Add(mapping);
                }

                changed++;
            }

            if (changed > 0 || touchedMappings.Count > 0)
            {
                Plugin.Instance!.SaveConfiguration();
                _logger.LogInformation("[Federation] Friends through linked server {Name}: {Count} now, {Changed} change(s)", linked.Name, keep.Count, changed);
            }

            return changed;
        }

        internal static bool SameServer(RemoteServer s, string? federationId, string? url)
            => FederationPeerAccessService.IdsEqual(s.FederationId, federationId)
                || (!string.IsNullOrEmpty(url) && string.Equals(s.Url?.TrimEnd('/'), url.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));

        // This server's own library of that type (as the library picker would choose), or a new one.
        private static LibraryMapping MappingFor(PluginConfiguration config, string? mediaType)
        {
            var type = string.IsNullOrWhiteSpace(mediaType) ? "Movie" : mediaType!;
            var existing = config.LibraryMappings.FirstOrDefault(m => m.Enabled && m.AutoManaged && string.Equals(m.MediaType, type, StringComparison.OrdinalIgnoreCase))
                ?? config.LibraryMappings.FirstOrDefault(m => m.Enabled && string.Equals(m.MediaType, type, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                existing.RemoteLibrarySources ??= new List<RemoteLibrarySource>();
                existing.RemoteServerIds ??= new List<string>();
                return existing;
            }

            var mapping = new LibraryMapping
            {
                LocalLibraryName = FederationLibraryTargets.DefaultName(type),
                MediaType = type,
                Enabled = true,
                AutoProvision = true,
                AutoManaged = true
            };
            config.LibraryMappings.Add(mapping);
            return mapping;
        }

        // Removes a friend-through-a-link row and its library sources; returns the mappings it was in.
        private List<LibraryMapping> RemoveRow(PluginConfiguration config, RemoteServer row)
        {
            config.RemoteServers.Remove(row);
            var affected = new List<LibraryMapping>();
            foreach (var mapping in config.LibraryMappings ?? new List<LibraryMapping>())
            {
                var before = mapping.RemoteLibrarySources?.Count ?? 0;
                mapping.RemoteLibrarySources?.RemoveAll(s => s.ServerId == row.Id);
                mapping.RemoteServerIds?.RemoveAll(id => id == row.Id);
                if ((mapping.RemoteLibrarySources?.Count ?? 0) != before)
                {
                    affected.Add(mapping);
                }
            }

            RemoteServerClient.InvalidateServerCaches(row.Id);
            _clientFactory.Invalidate(row.Id);
            return affected;
        }

        private async Task<int> RemoveThroughAsync(LinkSnapshot link, bool unlink, CancellationToken cancellationToken)
        {
            await _importLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                List<RemoteServer> rows;
                var mappings = new HashSet<LibraryMapping>();
                lock (Plugin.Instance!.SharingLock)
                {
                    var config = Config;
                    // Revoke the live link and remove its rows in one critical section
                    // with apply. On server removal the direct row is already gone.
                    if (unlink)
                    {
                        var friend = link.Resolve(config, revoking: true);
                        if (friend == null)
                        {
                            return -1;
                        }

                        friend.Linked = false;
                        friend.LinkedAtUtc = null;
                        friend.LinkKey = string.Empty;
                        friend.IssuedLinkKey = string.Empty;
                        friend.LinkCatalog = LinkCatalogDirection.BothWays;
                        friend.LinkCatalogPeer = null;
                        PeerStatus.TryRemove(friend.Id, out _);
                        Cancel(friend.Id);
                        _logger.LogInformation("[Federation] Unlinked from {Name}", friend.Name);
                    }

                    rows = (config.RemoteServers ?? new List<RemoteServer>()).Where(s => s.ViaLinkedServerId == link.Id).ToList();
                    foreach (var row in rows)
                    {
                        foreach (var m in RemoveRow(config, row))
                        {
                            mappings.Add(m);
                        }
                    }

                    if (unlink || rows.Count > 0)
                    {
                        Plugin.Instance!.SaveConfiguration();
                    }
                }

                if (rows.Count > 0)
                {
                    await AfterChangeAsync(Array.Empty<string>(), mappings.ToList()).ConfigureAwait(false);
                }

                return rows.Count;
            }
            finally
            {
                _importLock.Release();
            }
        }

        private async Task AfterChangeAsync(IReadOnlyList<string> servers, IReadOnlyList<LibraryMapping> mappings)
        {
            if (AfterImport != null)
            {
                await AfterImport(servers, mappings).ConfigureAwait(false);
                return;
            }

            // Work that may take minutes runs after the reply: sync the friends
            // that came or changed, and take removed ones' titles out.
            var services = _services;
            if (services == null)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    // A friend's library of a type this server had no library for needs one.
                    if (mappings.Count > 0 && Config.AutoProvisionLibraries)
                    {
                        var provisioning = services.GetService<LibraryProvisioningService>();
                        if (provisioning != null)
                        {
                            await provisioning.EnsureLibrariesAsync(CancellationToken.None).ConfigureAwait(false);
                        }
                    }

                    var persistence = services.GetService<FederationItemPersistenceService>();
                    foreach (var mapping in mappings.Where(m => m.Enabled))
                    {
                        if (persistence != null)
                        {
                            await persistence.ReconcileMappingAsync(mapping, CancellationToken.None).ConfigureAwait(false);
                        }
                    }

                    var sync = services.GetService<FederationSyncService>();
                    foreach (var id in servers)
                    {
                        if (sync != null && Config.RemoteServers.Any(s => s.Id == id))
                        {
                            await sync.SyncServerAsync(id, CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Federation] Syncing friends through a linked server failed; the next sync retries");
                }
            });
        }

        private const string LinkChanged = "This link attempt changed or expired. Start again on both servers.";

        // Called under SharingLock, including after a peer round trip. An ordinary
        // settings save can replace the object without changing the pairing. A
        // cancelled/restarted attempt or a different connection cannot inherit it.
        private RemoteServer? CurrentAttempt(string id, Pending expected)
        {
            if (!_pending.TryGetValue(id, out var current) || current != expected) return null;
            var friend = Config.RemoteServers?.FirstOrDefault(s => s.Id == id);
            if (friend is { Linked: false } && FriendPrivacyPolicy.Active(friend) && CannotLink(friend) == null
                && UtcNow() - expected.CreatedUtc <= PendingLifetime && expected.Binding == BorrowedViewer.Link(friend)) return friend;
            _pending.TryRemove(id, out _);
            return null;
        }

        // Called only after both halves and a live confirmation, under SharingLock.
        private void Publish(RemoteServer friend, Pending pending)
        {
            var before = (friend.LinkKey, friend.IssuedLinkKey, friend.LinkedAtUtc, friend.Linked);
            friend.LinkKey = pending.ReceivedKey!;
            friend.IssuedLinkKey = pending.MyIssuedKey;
            friend.LinkedAtUtc = UtcNow();
            friend.Linked = true;
            try { Plugin.Instance!.SaveConfiguration(); }
            catch
            {
                (friend.LinkKey, friend.IssuedLinkKey, friend.LinkedAtUtc, friend.Linked) = before;
                throw;
            }
            _pending.TryRemove(friend.Id, out _);
            _peerAsked.TryRemove(friend.Id, out _);
            _logger.LogInformation("[Federation] Linked with {Name}", friend.Name);
            _ = Task.Run(async () =>
            {
                try
                {
                    // The other side may finish a moment later; give it that moment.
                    await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    await ImportFromAsync(friend, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Federation] Could not fetch friends from newly linked {Name}; retrying on the next refresh", friend.Name);
                }
            });
        }

        private void Sweep(DateTime now)
        {
            foreach (var kv in _pending)
            {
                if (now - kv.Value.CreatedUtc > PendingLifetime)
                {
                    _pending.TryRemove(kv.Key, out _);
                }
            }

            foreach (var kv in _peerAsked)
            {
                if (now - kv.Value > PendingLifetime)
                {
                    _peerAsked.TryRemove(kv.Key, out _);
                }
            }
        }

        private sealed class Pending(RemoteServer friend, DateTime createdUtc)
        {
            public string Binding { get; } = BorrowedViewer.Link(friend);
            public byte[] Secret { get; } = LinkCode.NewSecret();
            public DateTime CreatedUtc { get; } = createdUtc;
            public int Attempts { get; set; }
            public string MyIssuedKey { get; } = FederationTokenAuth.GenerateToken();
            public string Attempt { get; } = Guid.NewGuid().ToString("N");
            public long VerifyGeneration { get; set; }
            public string? AcceptedAttempt { get; set; }
            public string? ReceivedAttempt { get; set; }
            public string? ReceivedKey { get; set; }
            public bool Ready => ReceivedKey != null && ReceivedAttempt != null && ReceivedAttempt == AcceptedAttempt;
            public string? Ticket { get; set; }
            public bool Witnessed { get; set; }
        }
    }

    /// <summary>What the page shows for one friend that is linked or being linked.</summary>
    internal sealed record LinkStatus(
        string FriendId,
        string Name,
        bool Linked,
        DateTime? LinkedAtUtc,
        string? Code,
        int CodeSecondsLeft,
        int SecondsLeft,
        bool PeerAsked,
        bool TheyAcceptedMyEntry,
        bool IAcceptedTheirEntry,
        int AttemptsLeft,
        IReadOnlyList<string> FriendsThrough,
        string? CannotLink,
        LinkCatalogDirection Direction = LinkCatalogDirection.BothWays,
        LinkCatalogDirection? PeerDirection = null,
        bool ReceivesHere = true,
        bool SendsThere = true,
        string? DirectionText = null);

    /// <summary>Body of <c>Link/{id}/Direction</c> and <c>Peer/Linked/Direction</c>: a <see cref="LinkCatalogDirection"/> as a number, from the sender's side.</summary>
    public sealed class LinkDirectionBody
    {
        /// <summary>Gets or sets the direction from the sender's side.</summary>
        public int Direction { get; set; }
    }

    /// <summary>What a linked server says about itself (<c>Peer/Linked/Status</c>, since 0.0.222).</summary>
    public sealed class LinkPeerStatus
    {
        /// <summary>Gets or sets the plugin version.</summary>
        public string Version { get; set; } = string.Empty;

        /// <summary>Gets or sets the link direction from the answering server's side (a <see cref="LinkCatalogDirection"/> number).</summary>
        public int? Direction { get; set; }

        /// <summary>Gets or sets what the answering server can do over a link.</summary>
        public List<string> Capabilities { get; set; } = new();

        /// <summary>Gets or sets whether it may convert, and why not.</summary>
        public bool MayConvert { get; set; }

        /// <summary>Gets or sets why it may not convert (null when it may).</summary>
        public string? ConvertNote { get; set; }

        /// <summary>Gets or sets its hardware encoder ("none" when it has none).</summary>
        public string? Encoder { get; set; }

        /// <summary>Gets or sets CPU threads.</summary>
        public int CpuThreads { get; set; }

        /// <summary>Gets or sets whether it has ffmpeg.</summary>
        public bool HasFfmpeg { get; set; }

        /// <summary>Gets or sets free bytes where it keeps job files (null when unknown).</summary>
        public long? FreeBytes { get; set; }

        /// <summary>Gets or sets jobs it is running now (its own and for linked servers).</summary>
        public int ActiveJobs { get; set; }

        /// <summary>Gets or sets jobs waiting.</summary>
        public int QueuedJobs { get; set; }
    }

    /// <summary>Body of <c>Peer/Linked/Verify</c>.</summary>
    public sealed class LinkVerifyBody
    {
        /// <summary>Gets or sets the sender's current link attempt, not a credential.</summary>
        public string? Attempt { get; set; }

        /// <summary>Gets or sets the six digits the admin typed.</summary>
        public string? Code { get; set; }

        /// <summary>Gets or sets the link key the sender minted for the receiver to call it with.</summary>
        public string? Key { get; set; }
    }

    /// <summary>Answer of the link calls.</summary>
    public sealed class LinkAnswer
    {
        /// <summary>Gets or sets the answering attempt on successful verification only.</summary>
        public string? Attempt { get; set; }

        /// <summary>Gets or sets a value indicating whether the call did what it asked.</summary>
        public bool Ok { get; set; }

        /// <summary>Gets or sets a value indicating whether the link is now made on the answering side.</summary>
        public bool Linked { get; set; }

        /// <summary>Gets or sets why not: not-started, wrong-code, too-many, invalid.</summary>
        public string? Error { get; set; }
    }

    /// <summary>One friend a linked server lends (<c>Peer/Linked/Friends</c>).</summary>
    public sealed class LinkedFriend
    {
        /// <summary>Gets or sets the friend's federation id.</summary>
        public string? FederationId { get; set; }

        /// <summary>Gets or sets the friend's name.</summary>
        public string? Name { get; set; }

        /// <summary>Gets or sets the friend's address.</summary>
        public string Url { get; set; } = string.Empty;

        /// <summary>Gets or sets the lending server's key for the friend.</summary>
        public string Key { get; set; } = string.Empty;

        /// <summary>Gets or sets the friend's libraries the lending server uses.</summary>
        public List<LinkedLibrary>? Libraries { get; set; }
    }

    /// <summary>One library of a lent friend.</summary>
    public sealed class LinkedLibrary
    {
        /// <summary>Gets or sets the friend's library id.</summary>
        public string Id { get; set; } = string.Empty;

        /// <summary>Gets or sets its name.</summary>
        public string? Name { get; set; }

        /// <summary>Gets or sets the type of the library it goes into (Movie, Series, ...).</summary>
        public string? MediaType { get; set; }
    }
}
