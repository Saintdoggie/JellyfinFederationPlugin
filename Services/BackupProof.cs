using System;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.Federation.Services;

// Each typed request needs both a pairing MAC and a signature from the
// dedicated receiver key pinned when the owner explicitly granted access.
internal sealed class BackupProof(TimeProvider clock)
{
    internal const string Route = "Plugins/Federation/Peer/Backup/v3";
    // Combine only fixed, relative routes with a directory URI. A leading
    // slash would send the credentials outside a configured reverse-proxy prefix.
    internal static Uri BaseAddress(Configuration.RemoteServer peer)
        => new(RemoteServerClientFactory.EffectiveUrl(peer).TrimEnd('/') + "/", UriKind.Absolute);

    internal const string ChallengeHeader = "X-Federation-Backup-Challenge";
    internal const string ProofHeader = "X-Federation-Backup-Proof";
    private sealed record Challenge(string Value, long Created);
    private readonly ConditionalWeakTable<BackupGrant, Challenge> _pending = new();

    // Sign typed fields, not wire casing, omitted nulls or GUID formatting.
    internal static string Sign(string reciprocal, string ordinary, string receiver, string owner,
        string challenge, string permit, BackupRequest request)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Domain = "federation/backup/v3/POST", Receiver = Guid.Parse(receiver), Owner = Guid.Parse(owner),
            Key = BackupPolicies.Hash(ordinary), Challenge = challenge, Permit = BackupPolicies.Hash(permit),
            request.ItemId, request.Identity, request.Digest, request.Offset, request.PrefixDigest
        });
        return Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(reciprocal), payload));
    }

    // One outstanding nonce per live consent, not per request. A borrowed key
    // may learn the nonce but cannot replace it or consume it with a bad MAC.
    // Restart or a new grant discards it. Only the owner's monotonic clock matters.
    private bool Fresh(Challenge value) => clock.GetElapsedTime(value.Created) < TimeSpan.FromMinutes(2);

    internal string Issue(BackupGrant grant)
    {
        lock (_pending)
        {
            if (_pending.TryGetValue(grant, out var pending) && Fresh(pending)) return pending.Value;
            var challenge = new Challenge(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), clock.GetTimestamp());
            _pending.AddOrUpdate(grant, challenge);
            return challenge.Value;
        }
    }

    internal bool Consume(BackupGrant grant, Configuration.RemoteServer caller, string owner,
        string permit, BackupRequest request, string proof, string signature)
    {
        if (!BackupPolicies.IsHash(proof)) return false;
        lock (_pending)
        {
            if (!_pending.TryGetValue(grant, out var pending) || !Fresh(pending)) return false;
            var expected = Sign(caller.ApiKey, caller.IssuedApiKey, caller.FederationId, owner, pending.Value, permit, request);
            return FederationTokenAuth.FixedTimeEquals(expected, proof)
                && BackupIdentity.Verify(grant.ReceiverKey, expected, signature) && _pending.Remove(grant);
        }
    }
}
