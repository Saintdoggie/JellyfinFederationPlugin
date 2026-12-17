using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Federation.Services;

internal sealed class BackupGuidConverter : JsonConverter<Guid>
{
    internal static bool TryParse(string? value, out Guid id) => (Guid.TryParseExact(value, "N", out id)
        || Guid.TryParseExact(value, "D", out id)) && id != Guid.Empty;

    public override Guid Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        => reader.TokenType == JsonTokenType.String && TryParse(reader.GetString(), out var id) ? id : throw new JsonException();
    public override void Write(Utf8JsonWriter writer, Guid value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}

public sealed record BackupRequest([property: JsonConverter(typeof(BackupGuidConverter))] Guid ItemId,
    string Identity, string? Digest = null, long Offset = 0, string? PrefixDigest = null);
internal sealed record BackupManifest(Guid ItemId, string Identity, string Digest, long Length);
internal sealed record BackupReply(int Status, BackupManifest? Manifest = null, byte[]? Bytes = null);

internal static class BackupTitle
{
    internal static Dictionary<string, string> Providers(IReadOnlyDictionary<string, string>? ids)
    {
        var result = new Dictionary<string, string>();
        foreach (var key in new[] { "Tmdb", "Imdb", "Tvdb" })
        {
            var value = ids?.SingleOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).Value;
            if (string.IsNullOrEmpty(value) || value.Length > 24) continue;
            if (key == "Imdb" ? value.StartsWith("tt", StringComparison.Ordinal) && value.Length > 2 && value.Skip(2).All(char.IsAsciiDigit)
                : value.All(char.IsAsciiDigit) && value[0] != '0') result.Add(key, value);
        }
        return result;
    }

    internal static string? Identity(BaseItem item) => Identity(item is Episode ? "Episode" : "Movie", item.Name,
        item.RunTimeTicks, item.ParentIndexNumber, item.IndexNumber, Providers(item.ProviderIds));

    internal static string? Identity(string type, string? name, long? ticks, int? season, int? episode, Dictionary<string, string> ids)
    {
        if (ids.Count == 0 || string.IsNullOrWhiteSpace(name) || ticks is not > 0 || type is not ("Movie" or "Episode")
            || (type == "Episode" && (season is not >= 0 || episode is not > 0))) return null;
        return BackupPolicies.Hash(type, name, ticks.Value.ToString(CultureInfo.InvariantCulture),
            type == "Episode" ? FormattableString.Invariant($"{season}:{episode}") : "", string.Join(',', ids.Select(p => p.Key + ":" + p.Value)));
    }

    internal static bool Admin(IUserManager users, Guid id, bool downloading)
        => users.GetUserById(id) is { } user && user.Id == id && user.HasPermission(PermissionKind.IsAdministrator)
            && !user.HasPermission(PermissionKind.IsDisabled) && (!downloading || user.HasPermission(PermissionKind.EnableContentDownloading));

    internal static bool Plain(FileSystemInfo info)
    {
        if (info.LinkTarget != null || (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint))) return false;
        var parent = info is FileInfo file ? file.Directory : ((DirectoryInfo)info).Parent;
        return parent == null || Plain(parent);
    }
}

// Only the single, native Jellyfin item file can be read. Each block is compared with
// the owner's original full-file scan, not merely a timestamp, size or HTTP ETag.
public sealed class BackupSource
{
    internal const int BlockSize = 1024 * 1024;
    internal const long Maximum = 128L << 30;
    internal const string PermitHeader = "X-Federation-Backup-Permit";
    private readonly SemaphoreSlim _slot = new(1, 1);
    private readonly Dictionary<string, Snapshot> _snapshots = new();
    private readonly BackupPolicies _policies;
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly FederationPeerAccessService _access;
    private readonly FederationPlaybackTokenService _tokens;
    private readonly FriendDataLimits _limits;
    private readonly Func<bool> _busy;
    private readonly BackupProof _proof;
    private sealed record Snapshot(Guid Revision, Guid Viewer, string Path, DateTime Stamp, BackupManifest Manifest, byte[] Blocks);

    internal BackupSource(BackupPolicies policies, ILibraryManager library, IUserManager users, FederationPeerAccessService access,
        FederationPlaybackTokenService tokens, FriendDataLimits limits, Func<bool> busy, TimeProvider? clock = null)
    {
        _proof = new(clock ?? TimeProvider.System);
        _policies = policies; _library = library; _users = users; _access = access; _tokens = tokens; _limits = limits; _busy = busy;
    }

    internal string? Challenge(RemoteServer caller) => _policies.For(caller) is { Options.AllowBackup: true } grant
        ? _proof.Issue(grant) : null;

    internal async Task<BackupReply> ReadAsync(RemoteServer caller, string permit, BackupRequest request, string proof, string signature, CancellationToken ct)
    {
        if (request.ItemId == Guid.Empty || !BackupPolicies.IsHash(request.Identity) || request.Offset is < 0 or > Maximum
            || (request.Digest == null ? (request.Offset > 0 && !BackupPolicies.IsHash(request.PrefixDigest)) : !BackupPolicies.IsHash(request.Digest))) return new(400);
        var owner = Plugin.Instance!.Configuration.LocalFederationId;
        var grant = _policies.For(caller);
        if (grant?.Options.AllowBackup != true || !_proof.Consume(grant, caller, owner, permit, request, proof, signature)
            || !Authorized(out var item, out var viewer)) return new(403);
        if (!_slot.Wait(0, ct)) return new(429);
        try
        {
            var file = new FileInfo(item!.Path);
            if (!file.Exists || !BackupTitle.Plain(file) || file.Length is <= 0 or > Maximum) return new(404);
            var length = file.Length;
            if (request.Offset > length) return new(409);
            var time = file.LastWriteTimeUtc;
            bool Current()
            {
                file.Refresh();
                return file.Exists && file.Length == length && file.LastWriteTimeUtc == time && BackupTitle.Plain(file)
                    && Authorized(out var fresh, out var who) && who == viewer && fresh!.Path == file.FullName;
            }

            if (Busy()) return new(429);
            await using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            if (request.Digest == null || request.Offset == length)
            {
                var hashes = new byte[((length + BlockSize - 1) / BlockSize) * 32];
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[BlockSize];
                for (long offset = 0; offset < length; offset += BlockSize)
                {
                    if (Busy()) return new(429);
                    if (offset % (32L * BlockSize) == 0 && !Current()) return new(403);
                    var size = (int)Math.Min(length - offset, BlockSize);
                    await stream.ReadExactlyAsync(buffer.AsMemory(0, size), ct).ConfigureAwait(false);
                    if (request.Digest == null && request.Offset > offset && request.Offset <= offset + size)
                    {
                        var prefix = (int)(request.Offset - offset);
                        hash.AppendData(buffer, 0, prefix);
                        if (Convert.ToHexString(hash.GetCurrentHash()) != request.PrefixDigest) return new(409);
                        hash.AppendData(buffer, prefix, size - prefix);
                    }
                    else hash.AppendData(buffer, 0, size);
                    SHA256.HashData(buffer.AsSpan(0, size), hashes.AsSpan((int)(offset / BlockSize) * 32, 32));
                }

                var digest = Convert.ToHexString(hash.GetHashAndReset());
                if (request.Digest != null && request.Digest != digest) return new(409);
                if (!Current()) return new(403);
                var manifest = new BackupManifest(request.ItemId, request.Identity, digest, length);
                if (_snapshots.Count >= 4 && !_snapshots.ContainsKey(caller.Id)) _snapshots.Remove(_snapshots.Keys.First());
                _snapshots[caller.Id] = new(grant.Revision, viewer, file.FullName, time, manifest, hashes);
                return new(200, manifest);
            }

            if (request.Offset >= length || !_snapshots.TryGetValue(caller.Id, out var snapshot)
                || snapshot.Revision != grant.Revision || snapshot.Viewer != viewer || snapshot.Path != file.FullName || snapshot.Stamp != time
                || snapshot.Manifest != new BackupManifest(request.ItemId, request.Identity, request.Digest, length)) return new(409);
            var skip = (int)(request.Offset % BlockSize);
            var bytes = new byte[Math.Min(length - request.Offset + skip, BlockSize)];
            stream.Position = request.Offset - skip;
            await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(snapshot.Blocks.AsSpan((int)(request.Offset / BlockSize) * 32, 32)))
                return new(409);
            if (skip != 0) bytes = bytes[skip..];
            await PaceAsync(bytes.Length, grant.Options, ct).ConfigureAwait(false);
            if (!Current()) return new(403);
            if (Busy() || _limits.Reserve(caller.FederationId, bytes.Length, FriendDataLimits.CapBytes(caller.MonthlyDataCapGb)) != bytes.Length) return new(429);
            return new(206, snapshot.Manifest, bytes);
        }
        finally { _slot.Release(); }

        bool Busy() => _busy() || _limits.ActiveStreams(caller.FederationId) > 0
            || _limits.IsOverCap(caller.FederationId, FriendDataLimits.CapBytes(caller.MonthlyDataCapGb));

        bool Authorized(out BaseItem? native, out Guid user)
        {
            native = null;
            user = default;
            if (Plugin.Instance!.Configuration.LocalFederationId != owner || _policies.For(caller) != grant
                || !LinkCatalog.SendsThere(caller) || !BackupTitle.Admin(_users, grant!.Admin, false)
                || !_tokens.TryValidate(permit, request.ItemId.ToString("N"), out var friend, out var purpose, out var viewerId)
                || friend != caller.FederationId || purpose != FederationTokenPurpose.BulkDownload || !Guid.TryParse(viewerId, out user)
                || user == Guid.Empty || !_access.IsDownloadAllowedForRemoteUser(caller, viewerId)
                || !_access.IsBulkDownloadAllowedForRemoteUser(caller, viewerId) || !_access.IsItemVisible(caller, viewerId, request.ItemId)) return false;
            native = _library.GetItemById(request.ItemId);
            return native is Movie or Episode && native is Video video && video.Id == request.ItemId
                && !video.LocalAlternateVersions.Any() && !video.LinkedAlternateVersions.Any() && !video.AdditionalParts.Any()
                && !native.IsShortcut && Path.IsPathFullyQualified(native.Path)
                && !native.Path.StartsWith(@"\\", StringComparison.Ordinal) && !native.Path.StartsWith("//", StringComparison.Ordinal)
                && Path.GetExtension(native.Path).ToLowerInvariant() is ".mkv" or ".mp4" or ".m4v" or ".avi" or ".webm" or ".ts" or ".mov"
                && !FederationLibraryManager.IsIneligibleForOutgoingShare(native) && !FederationDownloadService.IsDownloadedFilePath(native.Path)
                && BackupTitle.Identity(native) == request.Identity;
        }
    }

    internal static Task PaceAsync(int bytes, BackupOptions options, CancellationToken ct) =>
        Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(1000d * bytes / (options.KiBPerSecond * 1024L))), ct);
}
