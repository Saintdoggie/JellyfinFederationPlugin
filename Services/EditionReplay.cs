using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services;

public partial class FederationItemCache
{
    // A prune-only repair may be confirmed by a viewer after the last catalogue
    // save. Persist just that transition, not an entire potentially mid-sync
    // catalogue. A regular cache save incorporates and retires these receipts.
    private readonly object _saveGate = new();
    private const int MaxReplayBytes = 32 * 1024 * 1024;
    private string ReplayPath => _cacheFilePath + ".replay";
    private sealed record Receipt(string Digest, ProgressSplit Confirmed, ProgressSplit? Ordinary);

    private string ReplayDigest(FederatedCacheEntry row, ProgressSplit? previous)
    {
        // Only a hash goes to disk. Neither a matching provider nor a matching
        // source count is sufficient to replay a decision on another snapshot.
        var evidence = new
        {
            File = _savedFingerprint, row.Key, row.ItemType, row.ProgressPrunes, Previous = previous,
            Copies = row.Sources.Select(s => new { s.ServerId, s.RemoteItemId })
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(evidence)));
    }

    private void WriteReceipt(FederatedCacheEntry snapshot, ProgressSplit? previous, ProgressSplit confirmed, ProgressSplit? ordinary)
    {
        if (_savedFingerprint == null || string.IsNullOrEmpty(_cacheFilePath)) return;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Receipt(ReplayDigest(snapshot, previous), confirmed, ordinary));
        var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var output = new FileStream(ReplayPath, options);
        if (output.Length + bytes.Length + 2 > MaxReplayBytes) throw new InvalidDataException();
        output.WriteByte((byte)'\n'); // isolate any torn record from an interrupted write
        output.Write(bytes);
        output.WriteByte((byte)'\n');
        output.Flush(flushToDisk: true);
    }

    private void RestoreReceipts()
    {
        if (!File.Exists(ReplayPath)) return;
        try
        {
            var receipts = new Dictionary<string, Receipt>(StringComparer.Ordinal);
            using var input = File.OpenRead(ReplayPath);
            if (input.Length > MaxReplayBytes) throw new InvalidDataException();
            using var reader = new StreamReader(input);
            while (reader.ReadLine() is { } line)
            {
                if (line.Length is 0 or > 2048) continue;
                try
                {
                    if (JsonSerializer.Deserialize<Receipt>(line) is { Digest.Length: 64, Confirmed.RefreshId: not null } receipt)
                        receipts[receipt.Digest] = receipt;
                }
                catch (JsonException) { } // a torn final append is never evidence
                if (receipts.Count > WatchProgressJournal.MaxRecords) throw new InvalidDataException();
            }
            foreach (var row in _entries.Values)
            {
                if (row.ProgressPrunes is not { } prunes) continue;
                var previous = _progressSplits.GetValueOrDefault(row.Key);
                if (!receipts.TryGetValue(ReplayDigest(row, previous), out var receipt)) continue;
                var all = previous?.Combine(prunes) ?? prunes;
                var split = receipt.Confirmed;
                var original = receipt.Ordinary == null ? split : split.Combine(receipt.Ordinary);
                if (split.Kind != row.ItemType || split.Since != all.Since || split.Count <= (previous?.Count ?? 0)
                    || all.Count != original.Count || all.RefreshId != original.RefreshId) continue;
                ConfirmPruneReplay(row.Snapshot(), previous, split, receipt.Ordinary, restoring: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or OverflowException)
        {
            // Keep the actual cache intact; the journal still requires exact proof.
            _logger.LogWarning("[Federation] Could not restore the catalogue's watch repair receipts");
        }
    }
}
