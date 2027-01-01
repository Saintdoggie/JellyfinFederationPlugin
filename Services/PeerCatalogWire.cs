using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>
/// Wire format of a full Peer/Items sync page. A full catalog item is about
/// 14 KB of JSON, most of it fields the receiving side never reads (person
/// image data, a second copy of every media stream inside MediaSources,
/// server file paths, the serving admin's own UserData). Both trimming and
/// gzip are opt-in per request, so older callers keep the unchanged payload.
/// </summary>
internal static class PeerCatalogWire
{
    /// <summary>
    /// Top-level fields RemoteServerClient.ParseItem reads. Keep in step with it:
    /// anything not listed here never reaches a compact caller.
    /// </summary>
    private static readonly HashSet<string> ItemFields = new(StringComparer.Ordinal)
    {
        "Id", "Name", "OriginalTitle", "Type", "Overview", "CommunityRating", "OfficialRating",
        "PremiereDate", "DateCreated", "ProductionYear", "RunTimeTicks", "Container",
        "MediaSources", "MediaStreams", "Album", "AlbumId", "AlbumArtist", "Artists", "BackdropImageTags",
        "Genres", "ImageTags", "PrimaryImageAspectRatio", "IndexNumber", "IndexNumberEnd", "ParentIndexNumber", "People", "ProviderIds",
        "SeasonId", "SeasonName", "SeriesId", "SeriesName", "Studios", "Tags", "LinkedRevision"
    };

    private static readonly HashSet<string> MediaSourceFields = new(StringComparer.Ordinal)
    {
        "Container", "Size", "Bitrate", "RunTimeTicks", "Name"
    };

    private static readonly HashSet<string> PersonFields = new(StringComparer.Ordinal) { "Name", "Role", "Type" };

    private static readonly HashSet<string> StudioFields = new(StringComparer.Ordinal) { "Name" };

    private const int MinimumCompressedLength = 1024;
    internal const string IndexTagHeader = "X-Federation-Index-Tag";

    internal const string BlockHeader = "X-Federation-Index-Blocks";
    internal const string BlockProtocol = "v1";
    private const int BlockSize = 512;
    private const int MaxBlockPage = 8000;

    // Both peers hash the same canonical UTF-8 [id, hash] array. Keep the
    // ordinary JSON writer's escaping (including '+' in Base64). Flush batches
    // into the digest so a match never needs a full serialized page in memory.
    // Cache only digests of already-filtered pages. A lookup never grants
    // access, skips visibility checks or returns the contents of another page.
    // At most 1024 pages x 16 hashes. A cold or evicted page falls back to
    // normal transfer. Never admit a caller-supplied tag as a cache key.
    private static readonly Dictionary<string, string> BlockTags = new(StringComparer.Ordinal);
    private static readonly Queue<string> BlockOrder = new();

    private static string? PreviousBlocks(string tag)
    {
        lock (BlockTags) return BlockTags.GetValueOrDefault(tag);
    }

    private static void RememberBlocks(string tag, string blocks)
    {
        lock (BlockTags)
        {
            if (BlockTags.ContainsKey(tag)) return;
            if (BlockOrder.Count >= 1024) BlockTags.Remove(BlockOrder.Dequeue());
            BlockTags.Add(tag, blocks);
            BlockOrder.Enqueue(tag);
        }
    }

    internal static bool SupportsBlocks(int count) => count is > BlockSize and <= MaxBlockPage;

    internal static string IndexTag(IReadOnlyList<(Guid Id, string Hash)> rows)
        => IndexTag(rows, false, out _);

    // The optional summary is bounded to 16 hashes. Reuse the same serialized
    // bytes for both levels so no item has to be encoded twice on a hit.
    private static string IndexTag(IReadOnlyList<(Guid Id, string Hash)> rows, bool includeBlocks, out string? blocks)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var part = includeBlocks && SupportsBlocks(rows.Count)
            ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        var tags = part == null ? null : new StringBuilder().Append(rows.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(':');
        var buffer = new ArrayBufferWriter<byte>(8192);
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartArray();
        for (var i = 0; i < rows.Count; i++)
        {
            WriteIndexRow(writer, rows[i]);
            bool boundary = part != null && ((i + 1) % BlockSize == 0 || i + 1 == rows.Count);
            if (writer.BytesPending >= 4096 || boundary)
            {
                writer.Flush();
                digest.AppendData(buffer.WrittenSpan);
                part?.AppendData(buffer.WrittenSpan);
                if (boundary) tags!.Append(Convert.ToHexString(part!.GetHashAndReset()));
                buffer.ResetWrittenCount();
            }
        }
        writer.WriteEndArray();
        writer.Flush();
        digest.AppendData(buffer.WrittenSpan);
        blocks = tags?.ToString();
        return Convert.ToHexString(digest.GetHashAndReset());
    }

    private static List<int>? ChangedBlocks(string? expected, string? actual)
    {
        if (actual == null || expected == null || expected.Length != actual.Length) return null;
        var prefix = actual.IndexOf(':') + 1;
        if (!expected.AsSpan(0, prefix).SequenceEqual(actual.AsSpan(0, prefix))) return null;
        var changed = new List<int>();
        for (int start = prefix, offset = 0; start < actual.Length; start += 64, offset += BlockSize)
            if (!actual.AsSpan(start, 64).SequenceEqual(expected.AsSpan(start, 64))) changed.Add(offset);
        return changed.Count > 0 && changed.Count * 2 <= (actual.Length - prefix) / 64 ? changed : null;
    }

    // A patch is valid only against our exact prior page. Rebuild into a
    // separate array and verify the complete ordered result before publishing.
    internal static PeerCatalogIndexPage? ApplyBlocks(JsonElement root, IReadOnlyList<(Guid Id, string Hash)> known,
        string tag, int cursor)
    {
        if (known.Count is <= BlockSize or > MaxBlockPage
            || root.TryGetProperty("Items", out _) || root.TryGetProperty("UnchangedIndex", out _)
            || root.GetProperty("BaseIndex").GetString() != tag
            || root.GetProperty("TotalRecordCount").GetInt32() != known.Count
            || !root.GetProperty("NextCursor").TryGetInt32(out var next)
            || (long)next - cursor < known.Count) return null;
        var blocks = root.GetProperty("ChangedBlocks");
        if (blocks.ValueKind != JsonValueKind.Array || blocks.GetArrayLength() is 0 or > 16) return null;
        var updated = known.ToArray();
        var last = -1;
        foreach (var block in blocks.EnumerateArray())
        {
            int offset = block.GetProperty("Offset").GetInt32();
            if (offset <= last || offset >= known.Count || offset % BlockSize != 0) return null;
            last = offset;
            var rows = block.GetProperty("Rows");
            if (rows.GetArrayLength() != Math.Min(BlockSize, known.Count - offset)) return null;
            foreach (var row in rows.EnumerateArray())
            {
                if (row.GetArrayLength() != 2 || !Guid.TryParseExact(row[0].GetString(), "N", out var id)
                    || id == Guid.Empty || row[1].GetString() is not { Length: > 0 } hash) return null;
                updated[offset++] = (id, hash);
            }
        }
        if (IndexTag(updated) != root.GetProperty("UpdatedIndex").GetString()) return null;
        return new PeerCatalogIndexPage(true, updated, root.GetProperty("HasMore").GetBoolean(), next);
    }

    private static void WriteIndexRow(Utf8JsonWriter writer, (Guid Id, string Hash) row)
    {
        Span<byte> id = stackalloc byte[32];
        if (!row.Id.TryFormat(id, out var written, "N")) throw new InvalidOperationException();
        writer.WriteStartArray();
        writer.WriteStringValue(id[..written]);
        writer.WriteStringValue(row.Hash);
        writer.WriteEndArray();
    }

    internal static (byte[] Body, string? ContentEncoding) EncodeIndexReply(
        IReadOnlyList<(Guid Id, string Hash)> visible, bool more, int cursor, string? requestedTag, string? acceptEncoding,
        string? requestedBlocks = null)
    {
        // This runs only after viewer-specific filtering. Old clients never
        // send block hints. Changed page sizes fall back to a normal response.
        var patches = requestedBlocks == BlockProtocol && SupportsBlocks(visible.Count);
        var previous = patches && requestedTag?.Length == 64 ? PreviousBlocks(requestedTag) : null;
        string? actualBlocks = null;
        var actualTag = visible.Count != 0 && (patches || requestedTag?.Length == 64)
            ? IndexTag(visible, patches && previous == null, out actualBlocks) : null;
        var match = actualTag != null && requestedTag == actualTag;
        if (!match && patches && previous != null)
            actualTag = IndexTag(visible, true, out actualBlocks);
        if (actualBlocks != null) RememberBlocks(actualTag!, actualBlocks);
        var changed = match ? null : ChangedBlocks(previous, actualBlocks);
        var capacity = changed == null ? Math.Min(visible.Count, MaxBlockPage) : changed.Count * BlockSize;
        var buffer = new ArrayBufferWriter<byte>(match ? 256 : 256 + capacity * 72);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("TotalRecordCount", visible.Count);
            writer.WriteBoolean("HasMore", more);
            writer.WriteNumber("NextCursor", cursor);
            if (match) writer.WriteString("UnchangedIndex", requestedTag);
            else if (changed != null)
            {
                writer.WriteString("BaseIndex", requestedTag);
                writer.WriteString("UpdatedIndex", actualTag);
                writer.WriteStartArray("ChangedBlocks");
                foreach (int offset in changed)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("Offset", offset);
                    writer.WriteStartArray("Rows");
                    for (int i = offset; i < Math.Min(offset + BlockSize, visible.Count); i++)
                        WriteIndexRow(writer, visible[i]);
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            else
            {
                writer.WriteStartArray("Items");
                for (var i = 0; i < visible.Count; i++) WriteIndexRow(writer, visible[i]);
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        return EncodeBytes(buffer.WrittenSpan, acceptEncoding);
    }

    internal static bool TryReadItemId(JsonNode? row, out Guid id)
    {
        id = Guid.Empty;
        return row is JsonObject obj && obj["Id"] is JsonValue field
            && field.TryGetValue<string>(out var text) && Guid.TryParse(text, out id) && id != Guid.Empty;
    }

    // Match a loopback detail response to the stable cursor positions. A title
    // deleted since the order was captured may be absent. Malformed rows, repeats,
    // and IDs not requested (including cached hits) must never imply deletions.
    internal static bool MatchDetails(List<(Guid Id, JsonNode? Node, string? Hash)> rows, JsonArray details,
        int requestedCount, bool index)
    {
        var slots = new Dictionary<Guid, int>(requestedCount);
        for (var i = 0; i < rows.Count; i++)
            if (rows[i].Hash == null) slots.TryAdd(rows[i].Id, i);

        foreach (var node in details)
        {
            if (TryReadItemId(node, out var id) && slots.Remove(id, out var slot))
                rows[slot] = (id, node, null);
            else if (index) return false;
        }
        return true;
    }

    /// <summary>Most ids one Peer/Items?ids= request may name.</summary>
    public const int MaxIdsPerRequest = 200;

    /// <summary>
    /// Fingerprint of one compacted item exactly as a compact caller would
    /// receive it. Computed per caller, after sharing rules, so it never
    /// reflects a field or item that caller is not allowed to see.
    /// </summary>
    public static string ItemHash(JsonObject compactedItem)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(compactedItem.ToJsonString()));
        return Convert.ToBase64String(digest, 0, 16).TrimEnd('=');
    }

    /// <summary>
    /// Parses a Peer/Items ids= list. Null when it is malformed or too long.
    /// </summary>
    public static List<Guid>? ParseIds(string? ids)
    {
        if (string.IsNullOrWhiteSpace(ids))
        {
            return null;
        }

        var parsed = new List<Guid>();
        foreach (var part in ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Guid.TryParse(part, out var id) || parsed.Count == MaxIdsPerRequest)
            {
                return null;
            }

            parsed.Add(id);
        }

        return parsed.Count == 0 ? null : parsed.Distinct().ToList();
    }

    /// <summary>Strips one Peer/Items item down to what a sync caller reads.</summary>
    public static void CompactItem(JsonObject item)
    {
        Keep(item, ItemFields);
        // Some Jellyfin imports only populate the file's tracks. Promote
        // those before compacting, only when the file is unambiguous.
        if (item["MediaStreams"] is not JsonArray { Count: > 0 }
            && item["MediaSources"] is JsonArray { Count: 1 } versions
            && versions[0] is JsonObject fileInfo && fileInfo["MediaStreams"] is JsonArray { Count: > 0 } tracks)
        {
            fileInfo.Remove("MediaStreams");
            item["MediaStreams"] = tracks;
        }
        KeepInEach(item["MediaSources"], MediaSourceFields);
        if (item["MediaSources"] is JsonArray files)
        {
            // A Jellyfin version name can be a filename. Export only an
            // allowlisted edition, never the original text or path.
            foreach (var file in files.OfType<JsonObject>())
            {
                if (file["Name"] is JsonValue value && value.TryGetValue<string>(out var name)
                    && EditionIdentity.SourceLabel(name) is { } cut) file["Name"] = cut;
                else file.Remove("Name");
            }
        }
        KeepInEach(item["People"], PersonFields);
        KeepInEach(item["Studios"], StudioFields);
        if (item["MediaStreams"] is JsonArray streams)
        {
            // A stream's Path is a file on the serving server; the receiver clears it.
            foreach (var stream in streams.OfType<JsonObject>())
            {
                stream.Remove("Path");
                stream.Remove("DeliveryUrl");
            }
        }
    }

    /// <summary>
    /// Compresses <paramref name="json"/> with the best encoding the caller
    /// accepts. Older callers keep the unchanged payload.
    /// </summary>
    public static (byte[] Body, string? ContentEncoding) Encode(string json, string? acceptEncoding)
    {
        var raw = Encoding.UTF8.GetBytes(json);
        return EncodeBytes(raw, acceptEncoding, raw);
    }

    internal static (byte[] Body, string? ContentEncoding) EncodeBytes(ReadOnlySpan<byte> raw, string? acceptEncoding, byte[]? owned = null)
    {
        var encoding = raw.Length < MinimumCompressedLength ? null
            : AcceptsEncoding(acceptEncoding, "br") ? "br" : AcceptsGzip(acceptEncoding) ? "gzip" : null;
        if (encoding == null) return (owned ?? raw.ToArray(), null);

        using var output = new MemoryStream();
        using (Stream compressor = encoding == "br"
            ? new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true)
            : new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            compressor.Write(raw);
        }

        return (output.ToArray(), encoding);
    }

    /// <summary>Reads a bounded response body, undoing Brotli or gzip.</summary>
    public static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken, int maximumBytes = 256 * 1024 * 1024)
    {
        var encodings = response.Content.Headers.ContentEncoding;
        if (encodings.Count == 0)
        {
            var bytes = await HttpContentReader.ReadBytesAsync(response.Content, maximumBytes, cancellationToken).ConfigureAwait(false);
            return Encoding.UTF8.GetString(bytes);
        }

        if (encodings.Count != 1 || !(encodings.First() is "gzip" or "br" || string.Equals(encodings.First(), "gzip", StringComparison.OrdinalIgnoreCase) || string.Equals(encodings.First(), "br", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("Unsupported response encoding: " + string.Join(", ", encodings));
        }

        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using Stream decompressed = string.Equals(encodings.First(), "br", StringComparison.OrdinalIgnoreCase)
            ? new BrotliStream(body, CompressionMode.Decompress)
            : new GZipStream(body, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[32 * 1024];
        while (true)
        {
            var read = await decompressed.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
            }

            if (output.Length + read > maximumBytes)
            {
                throw new InvalidDataException("The remote catalog exceeds the permitted size.");
            }

            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
    }

    internal static bool AcceptsGzip(string? acceptEncoding) => AcceptsEncoding(acceptEncoding, "gzip");

    private static bool AcceptsEncoding(string? acceptEncoding, string encoding)
    {
        if (string.IsNullOrWhiteSpace(acceptEncoding))
        {
            return false;
        }

        foreach (var part in acceptEncoding.Split(','))
        {
            var pieces = part.Split(';');
            if (!string.Equals(pieces[0].Trim(), encoding, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var parameter in pieces.Skip(1))
            {
                var pair = parameter.Split('=', 2);
                if (pair.Length == 2
                    && string.Equals(pair[0].Trim(), "q", StringComparison.OrdinalIgnoreCase)
                    && double.TryParse(pair[1].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var quality)
                    && quality <= 0)
                {
                    return false;
                }
            }

            return true;
        }

        return false;
    }

    private static void Keep(JsonObject node, HashSet<string> fields)
    {
        foreach (var name in node.Select(p => p.Key).Where(k => !fields.Contains(k)).ToList())
        {
            node.Remove(name);
        }
    }

    private static void KeepInEach(JsonNode? node, HashSet<string> fields)
    {
        if (node is not JsonArray array)
        {
            return;
        }

        foreach (var entry in array.OfType<JsonObject>())
        {
            Keep(entry, fields);
        }
    }
}
