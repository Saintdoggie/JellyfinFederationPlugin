using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>The friend refused a download for a reason that retrying will not fix (its monthly data cap).</summary>
    internal sealed class DownloadRefusedException : Exception
    {
        public DownloadRefusedException(string message)
            : base(message)
        {
        }
    }

    /// <summary>
    /// Shared HTTP-to-file copy used by both Jellyfin-peer downloads and
    /// external catalog URLs. Supports Range resume so a crashed or paused
    /// transfer can continue from the bytes already on disk instead of
    /// starting over.
    /// </summary>
    /// <summary>
    /// <see cref="Progress{T}"/> posts through a sync context or the thread
    /// pool, so the last byte/speed sample can land after the transfer has
    /// already completed. Downloads need the callback on the copy loop itself.
    /// </summary>
    internal sealed class ImmediateProgress<T> : IProgress<T>
    {
        private readonly Action<T> _handler;

        public ImmediateProgress(Action<T> handler)
        {
            _handler = handler;
        }

        public void Report(T value) => _handler(value);
    }

    internal static class DownloadTransfer
    {
        public static async Task CopyUrlToFileAsync(
            HttpClient client,
            string url,
            string destinationPath,
            long resumeFrom,
            IProgress<(long BytesRead, long? TotalBytes)>? progress,
            CancellationToken cancellationToken,
            long? expectedTotal = null)
        {
            if (resumeFrom < 0)
            {
                resumeFrom = 0;
            }

            if (resumeFrom > 0 && File.Exists(destinationPath))
            {
                var onDisk = new FileInfo(destinationPath).Length;
                if (onDisk < resumeFrom)
                {
                    resumeFrom = onDisk;
                }
            }
            else if (resumeFrom > 0 && !File.Exists(destinationPath))
            {
                resumeFrom = 0;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (resumeFrom > 0)
            {
                request.Headers.Range = new RangeHeaderValue(resumeFrom, null);
            }

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var partial = response.StatusCode == HttpStatusCode.PartialContent;
            if (partial)
            {
                var range = response.Content.Headers.ContentRange;
                if (range == null || !string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
                    || range.From != resumeFrom || !range.To.HasValue || !range.Length.HasValue
                    || (resumeFrom > 0 && expectedTotal is > 0 && range.Length != expectedTotal)
                    || range.To.Value != range.Length.Value - 1
                    || (response.Content.Headers.ContentLength is long size && size != range.Length.Value - resumeFrom))
                {
                    throw new HttpRequestException("Source returned a different byte range. Keeping the partial download.");
                }
            }
            if (!partial)
            {
                if (resumeFrom > 0 && response.StatusCode == HttpStatusCode.OK)
                {
                    // Remote ignored Range: rewrite from the start so we never
                    // splice a full body onto a prefix of itself.
                    resumeFrom = 0;
                }
                else
                {
                    if ((int)response.StatusCode == 429 && response.Headers.TryGetValues(FriendDataLimits.RefusalHeader, out var refusal))
                    {
                        var reason = System.Linq.Enumerable.FirstOrDefault(refusal);
                        var message = "The friend's server refused the download: " + FriendDataLimits.Describe(reason);
                        // A used-up monthly cap will not lift until next month, so retrying
                        // is pointless; a stream limit can clear in minutes, so it stays transient.
                        throw reason == FriendDataLimits.DataLimitReason
                            ? new DownloadRefusedException(message)
                            : new HttpRequestException(message);
                    }

                    response.EnsureSuccessStatusCode();
                }
            }

            long? totalBytes = null;
            if (response.Content.Headers.ContentRange?.Length is long length && length > 0)
            {
                totalBytes = length;
            }
            else if (response.Content.Headers.ContentLength is long contentLength)
            {
                totalBytes = resumeFrom + contentLength;
            }

            var mode = resumeFrom > 0 ? FileMode.OpenOrCreate : FileMode.Create;
            await using var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var fileStream = new FileStream(destinationPath, mode, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            if (resumeFrom > 0)
            {
                fileStream.Seek(resumeFrom, SeekOrigin.Begin);
                fileStream.SetLength(resumeFrom);
            }

            var buffer = new byte[81920];
            long totalRead = resumeFrom;
            progress?.Report((totalRead, totalBytes));
            int read;
            while ((read = await remoteStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                totalRead += read;
                progress?.Report((totalRead, totalBytes));
            }

            if (totalBytes.HasValue && totalRead != totalBytes.Value)
            {
                throw new HttpRequestException("Download ended before the advertised file size was received.");
            }

            progress?.Report((totalRead, totalBytes));
        }
    }
}
