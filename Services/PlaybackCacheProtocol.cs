using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Federation.Services;

// Conditional original playback, never an independent permission to read media.
// One normal authorized GET per request, even on hits. Only a fresh proof of
// identical bytes suppresses the body on the owner-to-receiver hop.
internal static class PlaybackCacheProtocol
{
    internal const int BlockSize = 1024 * 1024;
    internal const string RequestHeader = "X-Federation-Playback-Cache";
    internal const string RevisionHeader = "X-Federation-Playback-Revision";
    internal const string ProofHeader = "X-Federation-Playback-Proof";
    private const int ChallengeLength = 3 * 64 + 2; // nonce.revision.sha256
    private static readonly SemaphoreSlim Checks = new(2, 2);
    internal sealed class Owner(string revision, Func<bool> authorized, string? nextOffer = null)
    {
        internal string Revision { get; } = revision;
        internal string? NextOffer { get; } = nextOffer;
        private readonly PlaybackCacheEpisodes.Upload? _upload = nextOffer == null ? null : new(nextOffer);
        internal void Uploaded() => _upload?.Note(Stopwatch.GetTimestamp());
        internal bool Authorized()
        {
            try { return authorized(); }
            catch (Exception) { throw new PlaybackCache.RevokedException(503); }
        }
    }

    internal static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal static bool Hex(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitUpper);

    internal static bool DirectFriend(RemoteServer? server)
        => server is { Enabled: true, Kind: ServerKind.Jellyfin, Linked: false, Paired: false, IsThroughLink: false }
            && !string.IsNullOrWhiteSpace(server.FederationId) && !string.IsNullOrWhiteSpace(server.Id)
            && !string.IsNullOrWhiteSpace(server.ApiKey) && !string.IsNullOrWhiteSpace(server.IssuedApiKey);

    internal static string Challenge(string revision, ReadOnlySpan<byte> bytes)
        => $"{Convert.ToHexString(RandomNumberGenerator.GetBytes(32))}.{revision}.{Convert.ToHexString(SHA256.HashData(bytes))}";

    internal static string Proof(string key, string challenge, long start, long end, long total)
        => Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"playback-cache-v1\n{challenge}\n{start}-{end}/{total}"))));

    internal static RangeItemHeaderValue? Range(HttpRequest request)
    {
        if (!HttpMethods.IsGet(request.Method) || request.Headers.Range.Count != 1
            || request.Headers.Keys.Any(k => k.StartsWith("If-", StringComparison.OrdinalIgnoreCase))
            || !RangeHeaderValue.TryParse(request.Headers.Range.ToString(), out var parsed)
            || parsed.Unit != "bytes" || parsed.Ranges.Count != 1) return null;
        var range = parsed.Ranges.Single();
        return range.From.HasValue ? range : null;
    }

    internal static bool ExactResponse(RangeItemHeaderValue? range, HttpResponseMessage native)
        => range?.From is long start && native.StatusCode == HttpStatusCode.PartialContent
            && native.Content.Headers.ContentRange is { Unit: "bytes", From: long from, To: long end, Length: long total }
            && from == start && end >= from && end < total && end == (range.To ?? total - 1)
            && native.Content.Headers.ContentLength == end - from + 1 && native.Content.Headers.ContentEncoding.Count == 0
            && native.Content.Headers.ContentType?.MediaType is "video/mp4" or "video/x-matroska" or "video/webm" or "video/x-m4v";

    // Never retry a downstream write: partial delivery cannot be distinguished from no delivery.
    internal static async Task WriteAsync(HttpResponse response, ReadOnlyMemory<byte> bytes, long start, long total,
        string mediaType, CancellationToken token)
    {
        response.StatusCode = StatusCodes.Status206PartialContent;
        response.ContentType = mediaType;
        response.Headers.AcceptRanges = "bytes";
        response.Headers.ContentRange = FormattableString.Invariant($"bytes {start}-{start + bytes.Length - 1}/{total}");
        response.ContentLength = bytes.Length;
        try { await response.Body.WriteAsync(bytes, token).ConfigureAwait(false); }
        catch (Exception) { response.HttpContext.Abort(); }
    }

    internal static async Task<bool> ConfirmAsync(Owner owner, HttpRequest request, HttpResponse response,
        HttpResponseMessage native, CancellationToken token)
    {
        if (!owner.Authorized()) { response.StatusCode = 403; return true; }
        if (!ExactResponse(Range(request), native)) return false;
        var challenge = request.Headers[RequestHeader].ToString();
        var fields = challenge.Length == ChallengeLength ? challenge.Split('.') : Array.Empty<string>();
        if (fields.Length != 3 || !Hex(fields[0]) || fields[1] != owner.Revision || !Hex(fields[2])
            || native.Content.Headers.ContentLength is not (long count and <= BlockSize) || !Checks.Wait(0))
        {
            response.Headers[RevisionHeader] = owner.Revision;
            if (owner.NextOffer != null) response.Headers[PlaybackCacheEpisodes.OfferHeader] = owner.NextOffer;
            return false;
        }

        // Read just this requested native range. Neither a timestamp nor a file
        // length alone can detect a same-size replacement. No extra media GET.
        var bytes = new byte[count];
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            var body = await native.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            await body.ReadExactlyAsync(bytes, deadline.Token).ConfigureAwait(false);
            var digest = Convert.ToHexString(SHA256.HashData(bytes));
            deadline.Token.ThrowIfCancellationRequested();
            if (!owner.Authorized()) { response.StatusCode = 403; return true; }
            var range = native.Content.Headers.ContentRange!;
            if (FederationTokenAuth.FixedTimeEquals(fields[2], digest))
            {
                response.StatusCode = StatusCodes.Status204NoContent;
                response.Headers[ProofHeader] = Proof(request.Headers[FederationTokenAuth.Header].ToString(), challenge,
                    range.From!.Value, range.To!.Value, range.Length!.Value);
            }
            else
            {
                response.Headers[RevisionHeader] = owner.Revision;
                await WriteAsync(response, bytes, range.From!.Value, range.Length!.Value,
                    native.Content.Headers.ContentType!.MediaType!, token).ConfigureAwait(false);
            }
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            Checks.Release();
        }
    }
}
