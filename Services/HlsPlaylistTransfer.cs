using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>Bounded transfer for the text of an HLS playlist. Never applied to the media itself.</summary>
internal static class HlsPlaylistTransfer
{
    internal const int MaxBytes = 8 * 1024 * 1024;

    internal static HttpRequestMessage Request(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
        return request;
    }

    internal static Task<string> ReadAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > MaxBytes)
            throw new InvalidDataException("Playlist exceeds the permitted size.");
        // The decompressed size must meet the same limit as a plain reply.
        return PeerCatalogWire.ReadBodyAsync(response, token, MaxBytes);
    }

    internal static bool AcceptsGzip(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        if (!HttpMethods.IsGet(request.Method) || request.Headers.ContainsKey("Range")
            || response.StatusCode != StatusCodes.Status200OK || response.Headers.ContainsKey("Content-Encoding"))
            return false;
        response.Headers.AppendCommaSeparatedValues("Vary", "Accept-Encoding");
        return PeerCatalogWire.AcceptsGzip(request.Headers.AcceptEncoding.ToString());
    }

    internal static byte[] Encode(HttpContext context, string playlist)
    {
        if (!AcceptsGzip(context)) return Encoding.UTF8.GetBytes(playlist);
        var (bytes, encoding) = PeerCatalogWire.Encode(playlist, "gzip");
        if (encoding != null) context.Response.Headers.ContentEncoding = encoding;
        return bytes;
    }
}
