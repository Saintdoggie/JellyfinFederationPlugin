using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Federation.Services;

public sealed record MovieRequestSearch(Guid? ItemId, Guid? Existing, Guid[] Routes);
public sealed record MovieRequestSubmit(Guid Route, MovieTitle Film);
public sealed record MovieRequestView(Guid Id, MovieTitle Film, string State, Guid? ItemId, bool Unread, Guid? RetryRoute = null);
public sealed record MovieRequestPolicy(string ServerId, [property: JsonRequired] bool Send, [property: JsonRequired] bool Receive,
    [property: JsonRequired] string? ExpectedRevision);
public sealed record MovieRequestDecision(Guid Id, bool? Accept);
public sealed record MovieRequestInbox(Guid Id, string ServerId, MovieTitle Film, string State);
public sealed record MovieRequestOwner(string ServerId, bool Send, bool Receive, string? OwnerCode, string Revision);
public sealed record MovieRequestSettings(MovieRequestOwner[] Friends, MovieRequestInbox[] Inbox);

public sealed class MovieRequestService(MovieRequestBook book, MovieRequestPeer peer, MovieRequestCatalog catalog,
    FederationPeerAccessService access)
{
    internal static void Register(IServiceCollection services)
    {
        services.AddSingleton<MovieRequestBook>();
        services.AddSingleton<MovieRequestPeer>();
        services.AddSingleton<MovieRequestCatalog>();
        services.AddSingleton<MovieRequestService>();
    }

    private static MoviePolicy? PolicyFor(MovieLedger data, MovieFriend friend)
        => data.Policies.FirstOrDefault(p => p.Binding == friend.Binding && p.Server == friend.Server.Id);

    // Edit snapshots live only as long as this exact configuration row. Rotate
    // even when revocation deletes the last grant: off -> on -> off must not
    // restore a stale revision. No tombstones in the bounded request book.
    private readonly ConditionalWeakTable<RemoteServer, string> _policyEpochs = new();

    private string PolicyRevision(MovieFriend pair, MoviePolicy? policy)
        => MovieRequestPeer.Mac(pair.Binding, "policy", new
        {
            Epoch = _policyEpochs.GetValue(pair.Server, static _ => Guid.NewGuid().ToString("N")),
            pair.Server.SharingRevision, pair.Server.Privacy.Revision, Send = policy?.Send, Receive = policy?.Receive
        });

    private static bool ActiveInbox(MovieLedger data, MovieTicket row)
        => MovieRequestBook.Recent(row) && MovieFriend.Get(row.Server) is { } pair && pair.CanReceive(row.Viewer)
            && PolicyFor(data, pair)?.Receive == row.Grant;

    internal MovieRequestSettings Admin()
    {
        var plugin = Plugin.Instance!;
        MovieLedger data;
        MovieRequestOwner[] friends;
        // Read the grants and their edit epochs together, including during a save.
        lock (plugin.SharingLock)
        {
            data = book.Read();
            friends = plugin.Configuration.RemoteServers.Select(s => MovieFriend.Get(s.Id)).OfType<MovieFriend>()
                .Select(f =>
                {
                    var policy = PolicyFor(data, f);
                    var route = policy?.Send ?? Guid.Empty;
                    return new MovieRequestOwner(f.Server.Id, route != Guid.Empty, (policy?.Receive ?? Guid.Empty) != Guid.Empty,
                        route == Guid.Empty ? null : route.ToString("N")[..6], PolicyRevision(f, policy));
                }).ToArray();
        }

        // A shared review is not a shared ticket: each requester keeps a
        // distinct receipt and never learns who else asked for this movie.
        var inbox = data.Inbox.Where(t => ActiveInbox(data, t))
            .DistinctBy(t => (t.Server, t.Film.Title.ToUpperInvariant(), t.Film.Year, t.State))
            .OrderByDescending(t => t.Created).Select(t => new MovieRequestInbox(t.Id, t.Server, t.Film, t.State)).ToArray();
        return new(friends, inbox);
    }

    internal void SetPolicy(MovieRequestPolicy input)
    {
        static Guid Grant(bool allow, Guid? old) => !allow ? Guid.Empty : old is { } id && id != Guid.Empty ? id : Guid.NewGuid();
        RemoteServer? changed = null;
        lock (Plugin.Instance!.SharingLock)
        {
            book.Change(Apply);
            if (changed != null) _policyEpochs.Remove(changed);
        }

        MovieLedger Apply(MovieLedger data)
        {
            var pair = MovieFriend.Get(input.ServerId)
                ?? throw new MovieRequestFailure(string.IsNullOrEmpty(input.ExpectedRevision) ? 403 : 409);
            if (string.IsNullOrWhiteSpace(input.ExpectedRevision)) throw new MovieRequestFailure(400);
            var old = PolicyFor(data, pair);
            if (!FederationTokenAuth.FixedTimeEquals(input.ExpectedRevision, PolicyRevision(pair, old)))
                throw new MovieRequestFailure(409);
            var policy = new MoviePolicy(input.ServerId, pair.Binding, Grant(input.Send, old?.Send), Grant(input.Receive, old?.Receive));
            if (policy == old) return data;
            changed = pair.Server;
            var servers = Plugin.Instance!.Configuration.RemoteServers;
            var others = data.Policies.Where(p => p.Server != input.ServerId && servers.Any(s => s.Id == p.Server));
            return data with
            {
                Policies = input.Send || input.Receive ? [.. others, policy] : others.ToArray(),
                Inbox = data.Inbox.Where(t => t.Server != input.ServerId || t.Grant == policy.Receive).ToArray(),
                Outbox = data.Outbox.Where(t => t.Server != input.ServerId || t.Route == policy.Send).ToArray()
            };
        }
    }

    internal void Decide(MovieRequestDecision input)
    {
        if (input.Id == Guid.Empty || input.Accept == null) throw new MovieRequestFailure(400);
        book.Change(data =>
        {
            var ticket = data.Inbox.SingleOrDefault(t => t.Id == input.Id && ActiveInbox(data, t)) ?? throw new MovieRequestFailure(404);
            var state = input.Accept.Value ? "Approved" : "Denied";
            if (ticket.State == state) return data;
            if (ticket.State != "Pending") throw new MovieRequestFailure(409);
            bool Matches(MovieTicket t) => t.Server == ticket.Server && t.Grant == ticket.Grant && t.State == "Pending"
                && ticket.Film.Matches(t.Film.Title, t.Film.Year) && ActiveInbox(data, t);
            return data with { Inbox = data.Inbox.Select(t => Matches(t) ? t with { State = state } : t).ToArray() };
        });
    }

    // The viewer sees only opaque route choices and their own supplied titles.
    // There is no server name, peer item id or viewer identity on either UI.
    private MovieFriend? Destination(Guid viewer, Guid route)
    {
        if (route == Guid.Empty || catalog.Viewer(viewer) == null) return null;
        var policy = book.Read().Policies.SingleOrDefault(p => p.Send == route);
        return policy != null && MovieFriend.Get(policy.Server) is { } pair && pair.Binding == policy.Binding
            && pair.CanSend(viewer) ? pair : null;
    }

    private MovieFriend RequireDestination(Guid viewer, Guid route) => Destination(viewer, route) ?? throw new MovieRequestFailure(403);

    private static MovieTicket? Duplicate(MovieLedger data, Guid viewer, MovieTitle film) => data.Outbox.FirstOrDefault(t =>
        t.Viewer == viewer && MovieRequestBook.Recent(t) && t.Film.Matches(film.Title, film.Year)
        && MovieFriend.Get(t.Server) is { } pair && PolicyFor(data, pair)?.Send == t.Route);

    internal bool Allowed(Guid viewer) => catalog.Viewer(viewer) != null;

    internal async Task<MovieRequestSearch> SearchAsync(Guid viewer, MovieTitle input, CancellationToken ct)
    {
        var film = MovieTitle.Require(input);
        if (await catalog.FindAsync(viewer, film, ct).ConfigureAwait(false) is Guid item) return new(item, null, []);
        if (Duplicate(book.Read(), viewer, film) is { } found) return new(null, found.Id, []);
        var routes = book.Read().Policies.Where(p => p.Send != Guid.Empty).Select(p => p.Send).ToArray();
        var ready = new bool[routes.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, routes.Length),
            new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct }, async (i, token) =>
            {
                try
                {
                    var pair = RequireDestination(viewer, routes[i]);
                    var reply = await peer.AskAsync(pair, viewer, "Check", token).ConfigureAwait(false);
                    ready[i] = reply.State == "Ready" && reply.Grant != Guid.Empty;
                }
                catch (MovieRequestFailure) { /* Don't identify an offline or non-participating friend. */ }
            }).ConfigureAwait(false);
        return new(null, null, routes.Where((r, i) => ready[i] && Destination(viewer, r) != null).ToArray());
    }

    internal async Task<MovieRequestView> SubmitAsync(Guid viewer, MovieRequestSubmit input, CancellationToken ct)
    {
        var film = MovieTitle.Require(input.Film);
        if (input.Route == Guid.Empty) throw new MovieRequestFailure(400);
        // Direct API callers cannot bypass the viewer-scoped lookup. Do it
        // before contacting a prospective owner and again after its preflight.
        RequireDestination(viewer, input.Route);
        if (await catalog.FindAsync(viewer, film, ct).ConfigureAwait(false) != null) throw new MovieRequestFailure(409);
        var pair = RequireDestination(viewer, input.Route);
        var check = await peer.AskAsync(pair, viewer, "Check", ct).ConfigureAwait(false);
        if (check.State != "Ready" || check.Grant == Guid.Empty) throw new MovieRequestFailure(403);
        if (await catalog.FindAsync(viewer, film, ct).ConfigureAwait(false) != null) throw new MovieRequestFailure(409);
        // Claim before contacting the owner. Concurrent retries use the same
        // wire id, including a retry after a crash or a lost acknowledgement.
        MovieTicket? row = null;
        book.Change(data =>
        {
            RequireDestination(viewer, input.Route);
            row = Duplicate(data, viewer, film);
            if (row != null)
            {
                if (row.Route != input.Route || row.Grant != check.Grant) throw new MovieRequestFailure(409);
                return data;
            }
            var mine = data.Outbox.Where(t => t.Viewer == viewer && MovieRequestBook.Recent(t)).ToArray();
            if (mine.Length >= 24 || mine.Count(t => !t.Seen && t.State != "Denied") >= 8) throw new MovieRequestFailure(429);
            row = new(Guid.NewGuid(), Guid.NewGuid(), viewer, film, pair.Server.Id, input.Route, check.Grant, DateTime.UtcNow, "Sending");
            return data with { Outbox = [.. data.Outbox, row] };
        });
        return (await RefreshAsync(row!, row!.State == "Sending", ct).ConfigureAwait(false)).Read();
    }

    private sealed record Update(MovieRequestView View, MovieRequestCatalog.Match? Match = null)
    {
        // Another ticket in the same poll could have taken much longer.
        internal MovieRequestView Read() => Match == null || Match.StillVisible() ? View
            : View with { State = "Approved", ItemId = null, Unread = false };
    }

    private async Task<Update> RefreshAsync(MovieTicket row, bool send, CancellationToken ct)
    {
        var pair = RequireDestination(row.Viewer, row.Route);
        var reply = await peer.AskAsync(pair, row.Viewer, send ? "Submit" : "Status", ct, row.Grant, row.WireId,
            send ? row.Film : null).ConfigureAwait(false);
        if (reply.Grant != row.Grant || reply.State is not ("Pending" or "Approved" or "Denied")) throw new MovieRequestFailure(503);
        RequireDestination(row.Viewer, row.Route);
        var match = reply.State == "Approved" ? await catalog.MatchAsync(row.Viewer, row.Film, ct).ConfigureAwait(false) : null;
        if (match != null)
        {
            // The owner may have withdrawn permission during a slow lookup,
            // including a lookup that found the movie on a different server.
            var confirmation = await peer.AskAsync(pair, row.Viewer, "Status", ct, row.Grant, row.WireId).ConfigureAwait(false);
            if (confirmation.Grant != row.Grant || confirmation.State != "Approved") throw new MovieRequestFailure(403);
            if (!match.StillVisible()) match = null;
        }
        var state = match != null ? "Available" : reply.State;
        var seen = false;
        book.Change(data =>
        {
            RequireDestination(row.Viewer, row.Route);
            var current = data.Outbox.SingleOrDefault(t => t.Id == row.Id) ?? throw new MovieRequestFailure(404);
            seen = current.Seen;
            if (current.State == state) return data;
            if (current != row) throw new MovieRequestFailure(409); // stale concurrent reply
            return data with { Outbox = data.Outbox.Select(t => t.Id == row.Id ? t with { State = state } : t).ToArray() };
        });
        return new(new(row.Id, row.Film, state, match?.Id, !seen && match != null), match);
    }

    // Pull on Jellyfin Web's authenticated inbox poll. No callbacks, remote
    // pushes, session broadcasts or use of a stale cached availability result.
    internal async Task<MovieRequestView[]> MineAsync(Guid viewer, CancellationToken ct)
    {
        var rows = book.Read().Outbox.Where(t => t.Viewer == viewer && MovieRequestBook.Recent(t) && !t.Seen)
            .OrderByDescending(t => t.Created).ToArray();
        var views = await Task.WhenAll(rows.Select(async row =>
        {
            if (Destination(viewer, row.Route) == null) return null;
            if (row.State == "Denied") return new Update(new(row.Id, row.Film, row.State, null, false));
            try { return await RefreshAsync(row, false, ct).ConfigureAwait(false); }
            catch (MovieRequestFailure)
            {
                return new Update(new(row.Id, row.Film, "Unconfirmed", null, false, row.State == "Sending" ? row.Route : null));
            }
        })).ConfigureAwait(false);
        return views.Where((v, i) => v != null && Destination(viewer, rows[i].Route) != null).OfType<Update>()
            .Select(update => update.Read()).ToArray();
    }

    internal void Seen(Guid viewer, Guid id)
    {
        book.Change(data =>
        {
            var row = data.Outbox.SingleOrDefault(t => t.Id == id && t.Viewer == viewer && MovieRequestBook.Recent(t))
                ?? throw new MovieRequestFailure(404);
            RequireDestination(viewer, row.Route);
            if (row.Seen) return data;
            if (row.State is not ("Available" or "Denied")) throw new MovieRequestFailure(409);
            return data with { Outbox = data.Outbox.Select(t => t.Id == id ? t with { Seen = true } : t).ToArray() };
        });
    }

    internal MovieRequestReply Receive(RemoteServer caller, MovieRequestMessage message)
    {
        var pair = MovieFriend.Get(caller.Id);
        if (pair == null || pair.Server != caller || !message.Valid(pair) || !pair.CanReceive(message.Viewer))
            throw new MovieRequestFailure(403);
        if (message.Operation == "Visible") return catalog.Visible(pair, message, access);
        var grant = PolicyFor(book.Read(), pair)?.Receive ?? Guid.Empty;
        if (grant == Guid.Empty || (message.Operation != "Check" && message.Grant != grant)) throw new MovieRequestFailure(403);
        if (message.Operation == "Check") return new MovieRequestReply(message.Nonce, grant, "Ready").Sign(caller.ApiKey);
        if (message.Id == Guid.Empty || message.Operation is not ("Submit" or "Status")) throw new MovieRequestFailure(400);
        var film = message.Operation == "Submit" ? MovieTitle.Require(message.Film) : null;
        MovieTicket? ticket = null;
        book.Change(data =>
        {
            if (PolicyFor(data, pair)?.Receive != grant || !pair.CanReceive(message.Viewer)) throw new MovieRequestFailure(403);
            var rows = data.Inbox.Where(t => t.Server == caller.Id && t.Grant == grant && MovieRequestBook.Recent(t)).ToArray();
            ticket = rows.SingleOrDefault(t => t.WireId == message.Id);
            if (ticket != null)
            {
                if (ticket.Viewer != message.Viewer) throw new MovieRequestFailure(404);
                if (film != null && ticket.Film != film) throw new MovieRequestFailure(409);
                return data;
            }
            if (film == null) throw new MovieRequestFailure(404);
            if (rows.Any(t => t.Viewer == message.Viewer && t.Film.Matches(film.Title, film.Year))) throw new MovieRequestFailure(409);
            if (rows.Length >= 128 || rows.Count(t => t.Viewer == message.Viewer) >= 24) throw new MovieRequestFailure(429);
            ticket = new(Guid.NewGuid(), message.Id, message.Viewer, film, caller.Id, Guid.Empty, grant, DateTime.UtcNow, "Pending");
            return data with { Inbox = [.. data.Inbox, ticket] };
        });
        return new MovieRequestReply(message.Nonce, grant, ticket!.State).Sign(caller.ApiKey);
    }
}
