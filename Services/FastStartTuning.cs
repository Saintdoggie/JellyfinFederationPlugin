using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Bounds how long ffmpeg analyses a federated stream before it starts.
    /// </summary>
    /// <remarks>
    /// Jellyfin launches ffmpeg with a server-wide <c>-analyzeduration 200M
    /// -probesize 1G</c> unless the media source carries its own
    /// <see cref="MediaSourceInfo.AnalyzeDurationMs"/>. Those defaults suit local files,
    /// but a federated source is read over the internet: any stream whose parameters
    /// ffmpeg cannot settle early (the PGS subtitle tracks in a Blu-ray remux have no
    /// size until their first picture, often minutes in) keeps it reading until it has
    /// pulled up to a gigabyte before the first output byte. Measured against a ~48 Mbps
    /// MKV with a PGS track first appearing at 80 s over a 100 Mbps link, the default
    /// probe read 486 MB in 39 s; a 3 s window read 20 MB in 1.7 s.
    /// This only changes how much input is read for analysis. Nothing about the
    /// encoded or remuxed output - resolution, bitrate, codecs - depends on it.
    /// </remarks>
    public static class FastStartTuning
    {
        /// <summary>The shortest analysis window handed to ffmpeg.</summary>
        public const int MinAnalyzeDurationMs = 4000;

        /// <summary>The longest analysis window handed to ffmpeg.</summary>
        public const int MaxAnalyzeDurationMs = 8000;

        /// <summary>Used when the source bitrate is not known.</summary>
        public const int DefaultAnalyzeDurationMs = 5000;

        /// <summary>Roughly how many input bytes the analysis window should cost.</summary>
        public const long TargetProbeBytes = 40_000_000;

        /// <summary>
        /// Chooses an analysis window that costs about <see cref="TargetProbeBytes"/>
        /// of input: long enough for low-bitrate sources to show every stream, short
        /// enough that a very high-bitrate remux does not read hundreds of megabytes.
        /// </summary>
        /// <param name="bitrate">Total source bitrate in bits per second, if known.</param>
        /// <returns>The window in milliseconds.</returns>
        public static int ComputeAnalyzeDurationMs(long? bitrate)
        {
            if (bitrate is not > 0)
            {
                return DefaultAnalyzeDurationMs;
            }

            var ms = TargetProbeBytes * 8L * 1000L / bitrate.Value;
            return (int)Math.Clamp(ms, MinAnalyzeDurationMs, MaxAnalyzeDurationMs);
        }

        /// <summary>
        /// Tunes federated HTTP streams and optionally indexed video files.
        /// Preserve an explicit window and the existing defaults for live inputs.
        /// </summary>
        /// <param name="item">The item the sources belong to.</param>
        /// <param name="sources">The sources Jellyfin is about to use or return.</param>
        /// <returns>The number of sources changed.</returns>
        public static int Apply(BaseItem? item, IEnumerable<MediaSourceInfo>? sources)
        {
            return TuneSources(item, sources, FederationLibraryManager.GetFederationKey(item) != null);
        }

        // A friend version of an owned title has no federation key. Only the
        // provider knows that these HTTP inputs are verified peer copies.
        internal static int TuneSources(BaseItem? item, IEnumerable<MediaSourceInfo>? sources, bool federated)
        {
            if (sources == null || Plugin.Instance?.Configuration?.FastStartProbing == false)
            {
                return 0;
            }

            if (item == null) return 0;
            var shorten = Plugin.Instance?.Configuration?.ShortVideoProbes == true
                && item is MediaBrowser.Controller.Entities.Movies.Movie or MediaBrowser.Controller.Entities.TV.Episode;
            if (!federated && !shorten) return 0;

            var changed = 0;
            foreach (var source in sources)
            {
                if (source == null || source.AnalyzeDurationMs is > 0) continue;
                var peer = federated && source.Protocol == MediaProtocol.Http;
                // A mounted library looks like an ordinary file to Jellyfin. Keep
                // the short window opt-in and require completed stream discovery.
                if (shorten && (peer || source.Protocol == MediaProtocol.File) && IndexedVideo(source))
                    source.AnalyzeDurationMs = 1500;
                else if (peer)
                    source.AnalyzeDurationMs = ComputeAnalyzeDurationMs(SourceBitrate(source));
                else
                    continue;
                changed++;
            }

            return changed;
        }

        private static bool IndexedVideo(MediaSourceInfo source)
            => source.RunTimeTicks is > 0 && !source.IsInfiniteStream && !source.RequiresOpening
                && string.IsNullOrEmpty(source.LiveStreamId)
                && (string.Equals(source.Container, "mkv", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(source.Container, "mp4", StringComparison.OrdinalIgnoreCase))
                && source.MediaStreams?.Any(s => s.Type == MediaStreamType.Video && s.Width > 0 && s.Height > 0
                    && (string.Equals(s.Codec, "h264", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(s.Codec, "hevc", StringComparison.OrdinalIgnoreCase))) == true;

        private static long? SourceBitrate(MediaSourceInfo source)
        {
            if (source.Bitrate is > 0)
            {
                return source.Bitrate;
            }

            var streamTotal = source.MediaStreams?
                .Where(s => s.BitRate.HasValue)
                .Sum(s => (long)s.BitRate!.Value) ?? 0;
            return streamTotal > 0 ? streamTotal : null;
        }
    }
}
