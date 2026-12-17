using System;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>A single confirmation exchange. No address, code or reusable key is accepted here.</summary>
public sealed record LinkFinal(string Sender, string Receiver, string Ticket, string Proof);

public sealed partial class LinkedServerService
{
    internal const string ConfirmAgain = "Both codes were accepted. Retry confirmation to check the other server before continuing.";

    // The sender's code verification and the receiver's verification must name the
    // same two attempts and the same two independently issued keys, in wire order.
    private static string Proof(string sender, string receiver, string ticket, string issued, string received)
        => Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(issued),
            Encoding.UTF8.GetBytes($"federation/link/confirm/1\n{sender}\n{receiver}\n{ticket}\n{received}")));

    private static bool Valid(LinkFinal? final) => final is { Proof.Length: 64 }
        && ValidAttempt(final.Sender) && ValidAttempt(final.Receiver) && ValidAttempt(final.Ticket);

    private static bool Matches(LinkFinal final, string issued, string received)
        => !string.IsNullOrEmpty(issued) && !string.IsNullOrEmpty(received)
            && FederationTokenAuth.FixedTimeEquals(final.Proof, Proof(final.Sender, final.Receiver, final.Ticket, issued, received));

    // Once we witness the other side's decision, the reply might be lost after
    // it commits. Do not report a successful cancel or replace those keys.
    private bool DecisionPending(string id) => _pending.TryGetValue(id, out var p) && p.Witnessed && CurrentAttempt(id, p) != null;

    private async Task<(bool Ok, string Message)> FinishAsync(string id, Pending pending, CancellationToken cancellationToken)
    {
        LinkFinal final;
        RemoteServer? friend;
        lock (Plugin.Instance!.SharingLock)
        {
            friend = CurrentAttempt(id, pending);
            if (friend == null || !pending.Ready) return (false, LinkChanged);
            if (pending.Ticket != null) return (false, "A confirmation is already in progress.");
            var ticket = Guid.NewGuid().ToString("N");
            var peer = pending.AcceptedAttempt!;
            final = new(pending.Attempt, peer, ticket, Proof(pending.Attempt, peer, ticket, pending.MyIssuedKey, pending.ReceivedKey!));
            pending.Ticket = ticket;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var (status, answer) = await _clientFactory.GetClient(friend).SendLinkAsync<LinkAnswer>(
                HttpMethod.Post, "Confirm", final, null, timeout.Token).ConfigureAwait(false);
            lock (Plugin.Instance.SharingLock)
            {
                friend = Config.RemoteServers.Find(s => s.Id == id);
                if (friend is { Linked: true } && Matches(final, friend.IssuedLinkKey, friend.LinkKey))
                    return (true, $"Linked with {friend.Name}.");
                friend = CurrentAttempt(id, pending);
                if (friend == null || !pending.Ready || pending.AcceptedAttempt != final.Receiver
                    || !Matches(final, pending.MyIssuedKey, pending.ReceivedKey!)) return (false, LinkChanged);
                if (!pending.Witnessed || status != 200 || answer is not { Ok: true, Linked: true } || answer.Attempt != final.Receiver)
                    return (false, ConfirmAgain);
                Publish(friend, pending);
                return (true, $"Linked with {friend.Name}. Its friends are being added here.");
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return (false, ConfirmAgain); }
        finally { lock (Plugin.Instance.SharingLock) pending.Ticket = null; }
    }

    // Confirm can arrive late too. Require a live round trip to the original
    // direct friend, never a URL or a callback target taken from the payload.
    internal async Task<LinkAnswer> PeerConfirmAsync(RemoteServer caller, LinkFinal? final, CancellationToken cancellationToken)
    {
        if (final == null || !Valid(final)) return new() { Error = "invalid" };
        Pending? pending;
        LinkAnswer accepted = new() { Ok = true, Linked = true, Attempt = final.Receiver };
        lock (Plugin.Instance!.SharingLock)
        {
            if (!Config.RemoteServers.Contains(caller) || CannotLink(caller) != null || !FriendPrivacyPolicy.Active(caller))
                return new() { Error = "invalid" };
            // A retry after a lost final reply may acknowledge an existing pair,
            // but never mint, reinstate or rotate either credential.
            if (caller.Linked && Matches(final, caller.LinkKey, caller.IssuedLinkKey)) return accepted;
            if (!_pending.TryGetValue(caller.Id, out pending) || CurrentAttempt(caller.Id, pending) != caller
                || !pending.Ready || pending.Attempt != final.Receiver || pending.AcceptedAttempt != final.Sender
                || !Matches(final, pending.ReceivedKey!, pending.MyIssuedKey)) return new() { Error = "not-ready" };
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        var (status, witness) = await _clientFactory.GetClient(caller).SendLinkAsync<LinkAnswer>(
            HttpMethod.Post, "Witness", final, null, timeout.Token).ConfigureAwait(false);
        if (status != 200 || witness is not { Ok: true } || witness.Attempt != final.Sender) return new() { Error = "not-ready" };
        lock (Plugin.Instance.SharingLock)
        {
            var current = CurrentAttempt(caller.Id, pending);
            if (current == null || !pending.Ready || pending.AcceptedAttempt != final.Sender
                || !Matches(final, pending.ReceivedKey!, pending.MyIssuedKey)) return new() { Error = "not-ready" };
            Publish(current, pending);
            return accepted;
        }
    }

    internal LinkAnswer PeerWitness(RemoteServer caller, LinkFinal? final)
    {
        lock (Plugin.Instance!.SharingLock)
        {
            if (final == null || !Valid(final) || !_pending.TryGetValue(caller.Id, out var pending)
                || CurrentAttempt(caller.Id, pending) != caller || !pending.Ready || pending.Ticket != final.Ticket
                || pending.Attempt != final.Sender || pending.AcceptedAttempt != final.Receiver
                || !Matches(final, pending.MyIssuedKey, pending.ReceivedKey!)) return new() { Error = "not-ready" };
            pending.Witnessed = true;
            return new() { Ok = true, Attempt = pending.Attempt };
        }
    }
}
