using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services;

public partial class FederationItemCache
{
    // Only the coordinates of the canonical base JSON live in memory. The
    // sidecar remains one complete JFCD1 delta against that exact file.
    private const int MaxEdits = 4096;
    private readonly object _changeGate = new();
    private EntrySpan[]? _baseEntries;
    private HashSet<string>? _edits;
    private readonly record struct EntrySpan(string Key, long Offset, int Length);
    internal long SparsePasses { get; private set; }

    private void EntryChanged(string key)
    {
        InvalidateAvailabilityRows();
        lock (_changeGate)
        {
            if (_edits != null && _edits.Add(key) && _edits.Count > MaxEdits) _edits = null;
            CatalogMetadataChanged();
        }
    }

    private void CatalogChanged()
    {
        InvalidateAvailabilityRows();
        lock (_changeGate)
        {
            _edits = null;
            CatalogMetadataChanged();
        }
    }

    private void ResetSpans()
    {
        lock (_changeGate)
        {
            _edits = null;
            _baseEntries = null;
        }
    }

    private void RememberBase(EntrySpan[]? entries, long revision, long splits)
    {
        lock (_changeGate)
        {
            if (entries == null || revision != _catalogRevision || splits != SplitRevision) return;
            _baseEntries = entries;
            _edits = new(StringComparer.Ordinal);
        }
    }

    private bool TrySaveEditedEntries()
    {
        string[] edits;
        EntrySpan[] entries;
        lock (_changeGate)
        {
            if (_baseEntries == null || _edits == null) return false;
            entries = _baseEntries;
            edits = _edits.ToArray();
        }
        try
        {
            Array.Sort(edits, StringComparer.Ordinal);
            var payload = SnapshotMetadata([], false);
            var digest = TrySaveDelta(payload, entries, edits);
            if (digest == null) return false;
            _savedFingerprint = digest;
            _savedRefreshUtc = payload.LastRefreshUtc;
            _hasDelta = true;
            SparsePasses++;
            return true;
        }
        catch (Exception ex)
        {
            // The ordinary save remains responsible for reporting a failure.
            _logger.LogWarning("[Federation] Retrying with a full catalog after {Failure}", ex.GetType().Name);
            return false;
        }
    }

    // Preserve the existing JSON field order and null omission. The index
    // is useful only if the bytes match the full serializer. On first load
    // compare against the saved digest before trusting any byte position.
    private byte[] WriteEntries(CachePayload payload, Stream output, EntrySpan[] entries, string[]? edits = null)
    {
        using var hash = SHA256.Create();
        using var stream = new CryptoStream(output, hash, CryptoStreamMode.Write, leaveOpen: true);
        var header = JsonSerializer.SerializeToUtf8Bytes(new CachePayload
        {
            LastRefreshUtc = payload.LastRefreshUtc, Entries = [], RecoveryPending = payload.RecoveryPending
        }, CacheJsonOptions);
        if (!header.AsSpan().EndsWith("[]}"u8)) throw new InvalidDataException("Unsupported catalog header");
        stream.Write(header.AsSpan(0, header.Length - 2));
        long offset = header.Length - 2;
        var first = true;
        var buffer = new ArrayBufferWriter<byte>(4096);
        using var json = new Utf8JsonWriter(buffer);

        void Separator()
        {
            if (!first) { stream.Write(","u8); offset++; }
            first = false;
        }

        void Write(FederatedCacheEntry entry, int index)
        {
            Separator();
            buffer.ResetWrittenCount();
            json.Reset(buffer);
            JsonSerializer.Serialize(json, entry, CacheJsonOptions);
            if (index >= 0) entries[index] = new(entry.Key, offset, buffer.WrittenCount);
            stream.Write(buffer.WrittenSpan);
            offset += buffer.WrittenCount;
        }

        if (edits == null)
        {
            for (var i = 0; i < payload.Entries.Count; i++) Write(payload.Entries[i], i);
        }
        else
        {
            // Each changed key replaces, inserts or deletes a record. Copy
            // runs include the original commas between unchanged records.
            var writer = (DeltaWriter)output;
            int at = 0, count = 0;
            void CopyUntil(string? key)
            {
                var start = at;
                while (at < entries.Length && (key == null || string.CompareOrdinal(entries[at].Key, key) < 0)) at++;
                if (at == start) return;
                Separator();
                var end = entries[at - 1];
                long length = end.Offset + end.Length - entries[start].Offset;
                writer.CopyOriginal(stream, entries[start].Offset, length);
                offset += length;
                count += at - start;
            }
            foreach (var key in edits)
            {
                CopyUntil(key);
                if (at < entries.Length && entries[at].Key == key) at++;
                if (!_entries.TryGetValue(key, out var entry)) continue;
                Write(entry.Snapshot(), -1);
                count++;
            }
            CopyUntil(null);
            if (count != _entries.Count) throw new InvalidDataException("Catalog changed during incremental save");
        }

        stream.Write("]"u8);
        void Field<T>(ReadOnlySpan<byte> name, T? value) where T : class
        {
            if (value == null) return;
            stream.Write(name);
            JsonSerializer.Serialize(stream, value, CacheJsonOptions);
        }
        Field(",\"ProgressSplits\":"u8, payload.ProgressSplits);
        Field(",\"SyncIndexes\":"u8, payload.SyncIndexes);
        Field(",\"Aliases\":"u8, payload.Aliases);
        Field(",\"PendingRemovals\":"u8, payload.PendingRemovals);
        stream.Write("}"u8);
        stream.FlushFinalBlock();
        return hash.Hash!;
    }
}
