using System;
using System.Net.Http;
using System.Net.Http.Headers;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>Keep retries on the representation that supplied the first bytes.</summary>
internal sealed class RelayContinuity
{
    internal const string StampHeader = "X-Federation-Original-Version";
    private string? _stamp;
    private EntityTagHeaderValue? _tag;
    private string? _type;
    private long? _total;
    private long? _end;

    internal static string? Stamp(HttpResponseMessage reply, string? file)
    {
        var tag = reply.Headers.ETag;
        var strong = tag is { IsWeak: false } && tag.Tag != "*" ? tag.Tag : null;
        return file == null && strong == null ? null : PlaybackCacheProtocol.Digest($"{file}\n{strong}");
    }

    internal static bool ValidPartial(HttpResponseMessage reply, HttpRequestMessage request)
    {
        if (reply.StatusCode != System.Net.HttpStatusCode.PartialContent) return true;
        var h = reply.Content.Headers;
        if (h.ContentRange is not { Unit: "bytes", From: long first, To: long last } range
            || last < first || last == long.MaxValue || last >= range.Length
            || h.ContentLength is long count && count != last - first + 1) return false;
        if (request.Headers.Range is not { Ranges.Count: 1 } requested) return false;
        var item = System.Linq.Enumerable.Single(requested.Ranges);
        if (item.From is long offset)
            return offset == first && (item.To == null || last <= item.To);
        return item.To is long suffix && range.Length is long total
            && first == Math.Max(0, total - suffix) && last == total - 1;
    }

    private static string? ReceivedStamp(HttpResponseMessage reply)
        => reply.Headers.TryGetValues(StampHeader, out var values) ? string.Join(",", values) : null;

    internal void Capture(HttpResponseMessage reply)
    {
        var headers = reply.Content.Headers;
        if (reply.Headers.ETag is { IsWeak: false } tag && tag.Tag != "*") _tag = tag;
        _stamp = ReceivedStamp(reply);
        _type = headers.ContentType?.MediaType;
        _total = headers.ContentRange?.Length ?? (headers.ContentRange == null ? headers.ContentLength : null);
        _end = headers.ContentRange?.To ?? _total - 1;
    }

    // A silent read is only worth abandoning early if we can verify the
    // continuation. Unversioned streams keep the full idle allowance.
    internal bool CanReopen(long offset, bool verifiedLocalFile)
        => _end is long end && offset > 0 && offset <= end
            && (verifiedLocalFile || _tag != null || !string.IsNullOrWhiteSpace(_stamp));

    internal void Prepare(HttpRequestMessage next)
    {
        // Only the upstream's own validator travels back to it. Preserve
        // the player's original conditional headers if present.
        if (_tag != null && next.Headers.Range != null && !next.Headers.Contains("If-Range"))
            next.Headers.IfRange = new RangeConditionHeaderValue(_tag);
    }

    internal bool Matches(HttpResponseMessage reply, long offset)
    {
        var headers = reply.Content.Headers;
        if (_stamp != null && _stamp != ReceivedStamp(reply)) return false;
        if (_tag != null && !_tag.Equals(reply.Headers.ETag)) return false;
        if (_type != null && !string.Equals(headers.ContentType?.MediaType, _type, StringComparison.OrdinalIgnoreCase)) return false;
        if (headers.ContentRange is { } range)
            return range.Unit == "bytes" && range.From == offset && range.To >= offset
                && (!_total.HasValue || range.Length == _total)
                && (!_end.HasValue || range.To == _end);
        return offset == 0 && (!_total.HasValue || headers.ContentLength == _total);
    }

    internal bool CanWrite(long offset, int count)
        => _end is not long end || (offset >= 0 && end >= offset && end - offset >= count - 1);
}
