using System;
using System.IO;
using System.Buffers;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Federation.Services
{
    internal static class HttpContentReader
    {
        internal const int ControlJsonLimit = 64 * 1024;
        internal const int CatalogJsonLimit = 64 * 1024 * 1024;

        public static async Task<string> ReadTextAsync(HttpContent content, int maximumBytes, CancellationToken cancellationToken)
            => System.Text.Encoding.UTF8.GetString(await ReadBytesAsync(content, maximumBytes, cancellationToken).ConfigureAwait(false));

        public static async Task<byte[]> ReadBytesAsync(HttpContent content, int maximumBytes, CancellationToken cancellationToken)
        {
            if (content.Headers.ContentLength > maximumBytes)
            {
                throw new InvalidDataException("The remote response exceeds the permitted size.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            using var source = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            // A tiny grant response used to allocate a 64 KiB backing store,
            // a 32 KiB read buffer and a final copy. Read directly into the
            // bounded result. Do not preallocate a huge untrusted length.
            var declared = content.Headers.ContentLength;
            if (declared is >= 0 and <= ControlJsonLimit)
            {
                var bytes = new byte[(int)declared.Value];
                try { await source.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false); }
                catch (EndOfStreamException ex) { throw new InvalidDataException("Incomplete remote response.", ex); }
                if (await source.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false) != 0)
                    throw new InvalidDataException("Remote response exceeds its advertised length.");
                return bytes;
            }

            using var buffer = new MemoryStream(Math.Min(maximumBytes, 4096));
            var chunk = ArrayPool<byte>.Shared.Rent(32 * 1024);
            try
            {
                while (true)
                {
                    var read = await source.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                    if (read == 0) break;
                    if (buffer.Length + read > maximumBytes || buffer.Length + read > declared)
                        throw new InvalidDataException("The remote response exceeds the permitted size.");
                    buffer.Write(chunk, 0, read);
                }

                if (declared.HasValue && buffer.Length != declared)
                    throw new InvalidDataException("Incomplete remote response.");
                return buffer.ToArray();
            }
            finally { ArrayPool<byte>.Shared.Return(chunk, clearArray: true); }
        }
    }

    internal sealed class BoundedHttpClient : IDisposable
    {
        private readonly HttpClient _inner;

        public BoundedHttpClient(HttpClient inner)
        {
            _inner = inner;
        }

        internal HttpClient InnerClient => _inner;

        public Task<HttpResponseMessage> GetAsync(string? requestUri, CancellationToken cancellationToken)
            => _inner.GetAsync(requestUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        public Task<HttpResponseMessage> GetAsync(string? requestUri, HttpCompletionOption completionOption, CancellationToken cancellationToken)
            => _inner.GetAsync(requestUri, completionOption, cancellationToken);

        public Task<HttpResponseMessage> PostAsync(string? requestUri, HttpContent content, CancellationToken cancellationToken)
            => _inner.SendAsync(new HttpRequestMessage(HttpMethod.Post, requestUri) { Content = content }, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _inner.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, HttpCompletionOption completionOption, CancellationToken cancellationToken)
            => _inner.SendAsync(request, completionOption, cancellationToken);

        public void Dispose() => _inner.Dispose();
    }

    internal static class BrowseImagePolicy
    {
        public const int MaximumBytes = 5 * 1024 * 1024;
        public const int GridPosterMaxWidth = 480;
        public const int DetailPosterMaxWidth = 800;

        public static bool TryGetContentType(string? value, out string contentType)
        {
            contentType = value?.Split(';', 2)[0].Trim().ToLowerInvariant() ?? string.Empty;
            return contentType is "image/jpeg" or "image/png" or "image/webp" or "image/gif" or "image/avif";
        }
    }
}
