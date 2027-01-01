using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>
/// Compress a completed Jellyfin video or audio playlist for a player that
/// requests gzip. No media or playback authorization passes through here.
/// </summary>
internal sealed class HlsPlaylistResultFilter : IResultFilter
{
    public void OnResultExecuting(ResultExecutingContext context)
    {
        var http = context.HttpContext;
        if (http.Request.Path.Value?.EndsWith(".m3u8", System.StringComparison.OrdinalIgnoreCase) != true
            || !RemoteMediaPath.TryParse(http.Request.Path.Value, out var path)
            || path?.Kind is not (RemoteMediaKind.HlsVariant or RemoteMediaKind.HlsMaster)
            || context.Result is not FileContentResult file
            || file.EnableRangeProcessing || file.EntityTag != null || file.LastModified.HasValue
            || !string.IsNullOrEmpty(file.FileDownloadName) || file.FileContents.Length is < 1024 or > HlsPlaylistTransfer.MaxBytes
            || !file.ContentType.Contains("mpegurl", System.StringComparison.OrdinalIgnoreCase)
            || !System.MemoryExtensions.StartsWith<byte>(file.FileContents, "#EXTM3U"u8)
            || !HlsPlaylistTransfer.AcceptsGzip(http)) return;

        var (bytes, encoding) = PeerCatalogWire.EncodeBytes(file.FileContents, "gzip", file.FileContents);
        if (encoding == null || bytes.Length >= file.FileContents.Length) return;
        file.FileContents = bytes;
        http.Response.Headers.ContentEncoding = encoding;
        http.Response.ContentLength = bytes.Length;
    }

    public void OnResultExecuted(ResultExecutedContext context)
    {
    }
}
