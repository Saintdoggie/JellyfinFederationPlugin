using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Caching.Memory;

namespace Jellyfin.Plugin.Federation.Services;

// Anonymous is not a made-up user in Peer/Users. Confirm a single, exact report
// back over the authenticated friendship. Older peers simply refuse it. Never
// fall back to including a name, changing the selected origin, or a fake login.
internal static class AnonymousViewer
{
    internal static string Binding(RemoteServer peer)
        => $"{BorrowedViewer.Link(peer)}:{peer.Privacy.Revision:N}:{peer.SharingRevision:N}";

    // A new nonce for every pulse. The owner can still apply rules for a GUID it
    // already knows, without disclosing a stable identifier or a roster entry.
    internal static string Subject(string nonce, Guid user)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"viewer\n{nonce}\n{user:N}")));

    internal static bool Matches(PeerViewerReport report, Guid user)
        => report.AnonymousProof != null && report.SubjectProof == Subject(report.AnonymousProof, user);

    internal static string? RuleSubject(RemoteServer peer, PeerViewerReport report)
        => report.AnonymousProof == null ? report.ViewerId : peer.RemoteUserAccessRules.FirstOrDefault(r =>
            Guid.TryParse(r.RemoteUserId, out var user) && Matches(report, user))?.RemoteUserId;

    internal static bool Valid(PeerViewerReport report)
        => report.AnonymousProof is { Length: 64 } nonce && nonce.All(char.IsAsciiHexDigitUpper)
            && report.SubjectProof is { Length: 64 } subject && subject.All(char.IsAsciiHexDigitUpper)
            && report.ViewerId == null && report.ViewerName == null && report.DeviceName == null && report.DeviceId == null
            && report.Client == null && report.ClientVersion == null && report.PlaySessionId == null
            && report.Event is ViewerEvents.Start or ViewerEvents.Progress && report.ItemId != Guid.Empty
            && report.Key is { Length: > 0 and <= 64 } && report.Route?.Length is not > 32 && report.PlayMethod?.Length is not > 32;
}

public sealed partial class FederationViewerReporter
{
    private readonly MemoryCache _proofs = new(new MemoryCacheOptions { SizeLimit = 1024 });
    private sealed record Receipt(string Pair, Guid User, string? ForwardedFor);

    internal PeerViewerReport? PrepareReport(RemoteServer current, PeerViewerReport report)
    {
        if (FriendPrivacyPolicy.Reports(current) == ViewerReporting.Off || current.IsThroughLink) return null;
        if (report.Event == ViewerEvents.Stop) return report;
        if (!Guid.TryParse(report.ViewerId, out var user) || user == Guid.Empty) return null;
        return FriendPrivacyPolicy.Named(current, user) ? report : Redact(current, report, user, null);
    }

    private static string Fingerprint(PeerViewerReport report)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(report)));

    // Forwarded receipts are issued only after the authenticated viewer and
    // the exact opened linked copy were both verified on the intermediary.
    internal PeerViewerReport Redact(RemoteServer destination, PeerViewerReport report, Guid user, RemoteServer? source)
    {
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var safe = new PeerViewerReport
        {
            Event = report.Event, Key = report.Key, ItemId = report.ItemId,
            PositionTicks = report.PositionTicks, IsPaused = report.IsPaused,
            Route = report.Route, PlayMethod = report.PlayMethod,
            AnonymousProof = nonce, SubjectProof = AnonymousViewer.Subject(nonce, user)
        };
        _proofs.Set(Fingerprint(safe), new Receipt(AnonymousViewer.Binding(destination), user,
            source == null ? null : AnonymousViewer.Binding(source)), new MemoryCacheEntryOptions
            { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(20) });
        return safe;
    }

    internal bool Confirm(RemoteServer peer, PeerViewerReport report, IUserManager users)
    {
        if (!AnonymousViewer.Valid(report) || FriendPrivacyPolicy.Reports(peer) == ViewerReporting.Off) return false;
        var key = Fingerprint(report);
        Receipt? receipt;
        lock (_proofs)
        {
            if (!_proofs.TryGetValue(key, out receipt) || receipt == null || receipt.Pair != AnonymousViewer.Binding(peer)) return false;
            _proofs.Remove(key);
        }

        if (receipt.ForwardedFor != null)
            return peer.Linked && LinkCatalog.ReceivesHere(peer) && Plugin.Instance!.Configuration.RemoteServers.Any(s => FriendPrivacyPolicy.ShowsFriend(peer, s)
                && AnonymousViewer.Binding(s) == receipt.ForwardedFor);
        return users.GetUserById(receipt.User) is { } user && !user.HasPermission(PermissionKind.IsDisabled)
            && receipt.Pair == AnonymousViewer.Binding(peer) && Plugin.Instance?.Configuration.RemoteServers.Contains(peer) == true
            && FriendPrivacyPolicy.Reports(peer) != ViewerReporting.Off;
    }
}

public sealed partial class FederationRemoteViewerService
{
    private async Task<bool> ConfirmAnonymous(RemoteServer caller, PeerViewerReport report)
    {
        if (_clientFactory == null || !AnonymousViewer.Valid(report) || caller.IsThroughLink || !FriendPrivacyPolicy.Active(caller)
            || string.IsNullOrEmpty(caller.ApiKey) || string.IsNullOrEmpty(caller.IssuedApiKey)) return false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            return await _clientFactory.GetClient(caller).PostPeerAsync("ViewerProof", report, timeout.Token).ConfigureAwait(false) == 204;
        }
        catch (OperationCanceledException) { return false; }
    }
}
