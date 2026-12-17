using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Federation.Services;

public sealed class BackupStorage
{
    private readonly Func<long?> _free;
    internal static string Root => Path.Combine(Plugin.Instance!.DataFolderPath, "federation-replicas");
    public BackupStorage() : this(Available) { }
    internal BackupStorage(Func<long?> free) => _free = free;

    internal static long? Available()
    {
        // Use the volume that actually holds the plugin directory, not '/' on a container host.
        var directory = Directory.Exists(Root) ? Root : Plugin.Instance!.DataFolderPath;
        if (!Directory.Exists(directory)) return null;
        return new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(directory)! : directory).AvailableFreeSpace;
    }

    internal bool Fits(BackupOptions options, long used, long remaining) => remaining >= 0 && used >= 0
        && (options.QuotaGiB * (1L << 30)) - used >= remaining
        && _free() is { } free && free - (options.ReserveGiB * (1L << 30)) >= remaining;

    internal static FileInfo[] Files()
    {
        var root = new DirectoryInfo(Root);
        if (!BackupTitle.Plain(root)) throw new IOException();
        if (!root.Exists) return [];
        var files = root.EnumerateFiles().Take(10001).ToArray();
        if (files.Length > 10000 || files.Any(f => f.LinkTarget != null || f.Attributes.HasFlag(FileAttributes.ReparsePoint))) throw new IOException();
        return files;
    }

    internal long Used() => Files().Sum(f => f.Length);
    internal static bool Complete(FileInfo[] files, BackupCandidate row) => files.Any(f =>
        f.Name.StartsWith(row.CopyKey + ".", StringComparison.Ordinal) && f.Extension == ".replica");
}

public partial class FederationDownloadService
{
    private static readonly SemaphoreSlim ReplicaSlot = new(1, 1);

    // Participate in the download concurrency limit but never call FinishTarget,
    // RunPostMoveSteps, library refresh, replacement, or ordinary queue cleanup.
    internal static async Task<string> CopyReplicaAsync(BackupStorage storage, BackupGrant grant, BackupCandidate row,
        Func<BackupRequest, CancellationToken, Task<BackupReply>> fetch, Func<bool, bool> current, CancellationToken ct)
    {
        if (!ReplicaSlot.Wait(0, ct)) return "busy";
        try
        {
            if (!BrowseDownloadSlots.Wait(0, ct)) return "busy";
            try { return await Transfer().ConfigureAwait(false); }
            finally { BrowseDownloadSlots.Release(); }
        }
        finally { ReplicaSlot.Release(); }

        async Task<string> Transfer()
        {
            var options = grant.Options;
            if (row.Duplicate || !options.Pull || !(options.Selections.Contains(row.Title) || options.Selections.Contains(row.Library))
                || !current(true)) return "paused";
            var files = BackupStorage.Files();
            if (BackupStorage.Complete(files, row)) return "exists";
            if (files.Length >= 9999) return "space";
            var used = files.Sum(f => f.Length);
            var prefix = row.CopyKey + "." + BackupPolicies.Hash(grant.Binding, grant.Admin.ToString("N"), row.Title) + ".";
            var parts = files.Where(f => f.Name.StartsWith(row.CopyKey + ".", StringComparison.Ordinal) && f.Extension == ".partial").ToArray();
            if (parts.Length > 1 || (parts.Length == 1 && !parts[0].Name.StartsWith(prefix, StringComparison.Ordinal))) return "changed";
            var part = parts.FirstOrDefault();
            long offset = part?.Length ?? 0;
            if (row.Size > BackupSource.Maximum || (row.Size > 0 && offset > row.Size)) return "changed";
            if (!storage.Fits(options, used, Math.Max(0, row.Size - offset))) return "space";
            var prefixDigest = part == null || offset == 0 ? null : await HashFile(part.FullName).ConfigureAwait(false);
            if (!current(false)) return "paused";
            var reply = await fetch(new(row.ItemId, row.Identity, Offset: offset, PrefixDigest: prefixDigest), ct).ConfigureAwait(false);
            if (reply.Status != 200) return Reason(reply.Status);
            var manifest = reply.Manifest;
            if (manifest == null || manifest.ItemId != row.ItemId || manifest.Identity != row.Identity
                || !BackupPolicies.IsHash(manifest.Digest) || manifest.Length is < 1024 or > BackupSource.Maximum
                || offset > manifest.Length || (row.Size > 0 && manifest.Length != row.Size)) return "changed";
            var partial = Path.Combine(BackupStorage.Root, prefix + manifest.Digest + ".partial");
            var final = Path.Combine(BackupStorage.Root, row.CopyKey + "." + manifest.Digest + ".replica");
            if (part != null && part.FullName != partial) return "changed";
            if (files.Any(f => f.Name.EndsWith("." + manifest.Digest + ".replica", StringComparison.Ordinal))) return "exists";
            if (!storage.Fits(options, used, manifest.Length - offset)) return "space";
            if (!current(true)) return "paused";
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(BackupStorage.Root);
            else Directory.CreateDirectory(BackupStorage.Root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (!AreJobPathsInsideRoot(BackupStorage.Root, final, partial) || !BackupTitle.Plain(new FileInfo(partial))) return "changed";
            await using (var file = new FileStream(partial, part == null ? FileMode.CreateNew : FileMode.Append,
                FileAccess.Write, FileShare.None, 65536, true))
            {
                if (file.Length != offset) return "changed";
                while (offset < manifest.Length)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!current(false)) return "paused";
                    if (!storage.Fits(options, used, manifest.Length - offset)) return "space";
                    var start = Stopwatch.GetTimestamp();
                    var block = await fetch(new(row.ItemId, row.Identity, manifest.Digest, offset), ct).ConfigureAwait(false);
                    if (block.Status != 206) return Reason(block.Status);
                    if (block.Manifest != manifest || block.Bytes == null || block.Bytes.Length != Math.Min(manifest.Length - offset,
                            BackupSource.BlockSize - offset % BackupSource.BlockSize)) return "integrity";
                    var delay = TimeSpan.FromSeconds((double)block.Bytes.Length / (options.KiBPerSecond * 1024L)) - Stopwatch.GetElapsedTime(start);
                    if (delay > TimeSpan.Zero) await Task.Delay(delay, ct).ConfigureAwait(false);
                    if (!current(false)) return "paused";
                    if (!storage.Fits(options, used, manifest.Length - offset)) return "space";
                    await file.WriteAsync(block.Bytes, ct).ConfigureAwait(false);
                    await file.FlushAsync(ct).ConfigureAwait(false);
                    offset += block.Bytes.Length;
                    used += block.Bytes.Length;
                }
                file.Flush(true);
            }
            if (!ValidateCompletedDownload(partial) || await HashFile(partial).ConfigureAwait(false) != manifest.Digest) return "integrity";
            if (!current(true)) return "paused";
            var confirm = await fetch(new(row.ItemId, row.Identity, manifest.Digest, manifest.Length), ct).ConfigureAwait(false);
            if (confirm.Status != 200 || confirm.Manifest != manifest) return Reason(confirm.Status);
            ct.ThrowIfCancellationRequested();
            // Recovery must still be possible after the friend and its catalog disappear.
            // A receipt alone is NOT a commit. Reuse only an exact, crash-left receipt.
            var receipt = Path.ChangeExtension(final, ".json");
            var data = JsonSerializer.SerializeToUtf8Bytes(new
            {
                Version = 1, row.Label, row.Container, row.CopyKey, row.ItemId, row.Identity, manifest.Digest, manifest.Length
            });
            if (!storage.Fits(options, storage.Used(), data.Length)) return "space";
            if (!current(true)) return "paused";
            if (File.Exists(receipt))
            {
                if (new FileInfo(receipt).Length != data.Length || !File.ReadAllBytes(receipt).SequenceEqual(data)) return "changed";
            }
            else
            {
                var temporary = Path.Combine(BackupStorage.Root, Guid.NewGuid().ToString("N") + ".tmp");
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    output.Write(data);
                    output.Flush(true);
                }
                File.Move(temporary, receipt, overwrite: false);
            }
            ct.ThrowIfCancellationRequested();
            if (!current(false)) return "paused";
            File.Move(partial, final, overwrite: false);
            return "complete";
        }

        async Task<string> HashFile(string path)
        {
            await using var input = File.OpenRead(path);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[BackupSource.BlockSize];
            while (true)
            {
                if (input.Position % (32L * BackupSource.BlockSize) == 0 && !current(false)) throw new OperationCanceledException();
                var read = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read == 0) break;
                hash.AppendData(buffer, 0, read);
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }

        static string Reason(int status) => status switch
        {
            401 or 403 => "denied", 404 => "unavailable", 409 => "changed", 429 => "limited", _ => "retry"
        };
    }
}
