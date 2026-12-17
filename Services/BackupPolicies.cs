using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Jellyfin.Plugin.Federation.Configuration;

namespace Jellyfin.Plugin.Federation.Services;

public sealed record BackupOptions
{
    public bool AllowBackup { get; init; }
    public bool Pull { get; init; }
    public string[] Selections { get; init; } = [];
    public int StartUtc { get; init; } = 1;
    public int EndUtc { get; init; } = 6;
    public int QuotaGiB { get; init; } = 100;
    public int ReserveGiB { get; init; } = 10;
    public int KiBPerSecond { get; init; } = 1024;

    internal bool InWindow(int hour) => StartUtc < EndUtc
        ? hour >= StartUtc && hour < EndUtc : hour >= StartUtc || hour < EndUtc;

    internal bool Valid => StartUtc is >= 0 and <= 23 && EndUtc is >= 0 and <= 23 && StartUtc != EndUtc
        && KiBPerSecond is >= 64 and <= 102400 && ReserveGiB is >= 1 and <= 1000000 && QuotaGiB is >= 1 and <= 1000000
        && Selections is { Length: <= 128 } && (!Pull || Selections.Length > 0)
        && Selections.All(BackupPolicies.IsHash) && Selections.Distinct().Count() == Selections.Length;
}

internal sealed record BackupGrant(string ServerId, string Binding, Guid Admin, Guid Revision, BackupOptions Options, string? ReceiverKey = null);

// This file is separate from the general configuration POST. A new friendship, changed
// address or replacement key must not inherit a previous administrator's consent.
public sealed class BackupPolicies
{
    private readonly object _gate = new();
    private BackupGrant[]? _settings;
    private static string Store => Path.Combine(Plugin.Instance!.DataFolderPath, "library-backup.json");
    internal static string Hash(params string[] parts) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)));
    internal static bool IsHash(string? text) => text is { Length: 64 } && text.AsSpan().IndexOfAnyExcept("0123456789ABCDEF") < 0;
    internal static string Binding(RemoteServer peer) => Hash(peer.Id, peer.FederationId, peer.Url, peer.ApiKey,
        peer.IssuedApiKey, peer.PairingId, peer.PairPeerFingerprint, peer.LinkKey, peer.IssuedLinkKey);
    internal static string Handle(RemoteServer peer) => Hash("backup", Binding(peer));

    internal static bool Direct(RemoteServer? peer) => peer is { Enabled: true, Kind: ServerKind.Jellyfin, IsThroughLink: false }
        && FriendPrivacyPolicy.Active(peer)
        && !string.IsNullOrWhiteSpace(peer.Id)
        && BackupGuidConverter.TryParse(Plugin.Instance?.Configuration.LocalFederationId, out var local)
        && BackupGuidConverter.TryParse(peer.FederationId, out var remote) && remote != local
        && !string.IsNullOrWhiteSpace(peer.IssuedApiKey) && !string.IsNullOrWhiteSpace(peer.ApiKey)
        && !FederationTokenAuth.FixedTimeEquals(peer.IssuedApiKey, peer.ApiKey)
        // The paired-link request gate intentionally has no backup route.
        && !peer.Paired && Uri.TryCreate(peer.Url, UriKind.Absolute, out var uri) && !FederationHttp.IsPairHost(uri.Host)
        && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
        && LinkedServerService.TransportIsPrivate(peer.Url);

    internal static RemoteServer? Peer(string id)
    {
        var peers = Plugin.Instance?.Configuration.RemoteServers;
        var candidate = peers?.FirstOrDefault(p => p.Id == id);
        if (candidate == null || !Direct(candidate)) return null;
        // Existing bulk permits identify the friend by FederationId. Neither that
        // identity nor the token used by ResolveCaller may resolve ambiguously.
        return peers!.Any(p => p != candidate && p.Enabled && !p.IsThroughLink
            && (p.Id == candidate.Id || p.IssuedApiKey == candidate.IssuedApiKey
                || FederationPeerAccessService.IdsEqual(p.FederationId, candidate.FederationId))) ? null : candidate;
    }

    private BackupGrant[] Read()
    {
        if (_settings != null) return _settings;
        if (!File.Exists(Store)) return _settings = [];
        if (new FileInfo(Store).Length > 2 * 1024 * 1024) throw new InvalidDataException();
        var grants = JsonSerializer.Deserialize<BackupGrant[]>(File.ReadAllBytes(Store));
        if (grants == null || grants.Length > 128 || grants.Any(g => g?.Options?.Valid != true || g.Admin == Guid.Empty || g.Revision == Guid.Empty))
            throw new InvalidDataException();
        // Never upgrade an old, unpinned grant into permission for a new receiver.
        return _settings = grants.Select(g => g.Options.AllowBackup && !BackupIdentity.Valid(g.ReceiverKey)
            ? g with { ReceiverKey = null, Options = g.Options with { AllowBackup = false } } : g).ToArray();
    }

    internal BackupGrant[] Current()
    {
        lock (_gate) return Read().Where(g => Peer(g.ServerId) is { } peer && Binding(peer) == g.Binding).ToArray();
    }

    internal BackupGrant? For(RemoteServer peer)
    {
        lock (_gate) return Direct(peer) && ReferenceEquals(peer, Peer(peer.Id))
            ? Read().SingleOrDefault(g => g.ServerId == peer.Id && g.Binding == Binding(peer)) : null;
    }

    internal bool Save(RemoteServer peer, Guid admin, BackupOptions options, Guid expected = default, string? receiverKey = null)
    {
        lock (_gate)
        {
            if (!Direct(peer) || !ReferenceEquals(peer, Peer(peer.Id)) || admin == Guid.Empty || !options.Valid
                || (options.AllowBackup && (!peer.AllowDownloads || !peer.AllowBulkDownloads || !LinkCatalog.SendsThere(peer)))) return false;
            var old = For(peer);
            if (options.AllowBackup)
            {
                if (!BackupIdentity.Valid(receiverKey) || (old?.ReceiverKey != null && old.ReceiverKey != receiverKey)) return false;
            }
            else receiverKey = null;
            if (old != null && old.Admin == admin && old.ReceiverKey == receiverKey && JsonSerializer.Serialize(old.Options) == JsonSerializer.Serialize(options)) return true;
            if ((old?.Revision ?? Guid.Empty) != expected) return false;
            var grants = Read().Where(g => g.ServerId != peer.Id && Plugin.Instance!.Configuration.RemoteServers.Any(p => p.Id == g.ServerId)).ToList();
            if (grants.Count >= 128) return false;
            grants.Add(new(peer.Id, Binding(peer), admin, Guid.NewGuid(), options with { Selections = options.Selections.ToArray() }, receiverKey));
            Directory.CreateDirectory(Path.GetDirectoryName(Store)!);
            var temp = Store + "." + Guid.NewGuid().ToString("N");
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, grants);
                file.Flush(true);
            }
            File.Move(temp, Store, overwrite: true);
            _settings = grants.ToArray();
            return true;
        }
    }
}
