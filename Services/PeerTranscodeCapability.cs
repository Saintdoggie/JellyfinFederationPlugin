using System;
using System.Collections.Concurrent;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Receiver side: whether each friend currently lets this server hand
    /// conversion of its titles to it (remote-transcode handoff). Learned from
    /// every fresh Playback token (<see cref="PlaybackTokenResponse.RemoteTranscode"/>),
    /// so it costs no extra request. A gateway refusal turns it off for a while,
    /// so a friend that just disabled it (or hit its limit) isn't asked again on
    /// every play; the next token mint after that re-learns it.
    /// </summary>
    public static class PeerTranscodeCapability
    {
        /// <summary>How long a gateway refusal keeps the handoff off for that friend.</summary>
        internal static readonly TimeSpan RefusalBackoff = TimeSpan.FromMinutes(2);

        private static readonly ConcurrentDictionary<string, (bool? Supported, DateTime? RefusedUntil)> State = new(StringComparer.OrdinalIgnoreCase);

        private static readonly ConcurrentDictionary<string, bool> SharedSegments = new(StringComparer.OrdinalIgnoreCase);

        private static readonly ConcurrentDictionary<string, bool> QualityLadders = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Clock, replaceable in tests.</summary>
        private static readonly ConcurrentDictionary<string, bool> Subtitles = new(StringComparer.OrdinalIgnoreCase);

        private static readonly ConcurrentDictionary<string, bool> CopyPlays = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, bool> SoundOnlys = new(StringComparer.OrdinalIgnoreCase);

        internal static Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

        /// <summary>Records what a fresh token said.</summary>
        public static void Record(string? serverId, bool supported) => RecordPlaybackToken(serverId, supported);

        internal static void RecordPlaybackToken(string? serverId, bool? supported)
        {
            if (string.IsNullOrEmpty(serverId))
            {
                return;
            }

            State.AddOrUpdate(serverId, _ => (supported, null), (_, old) => (supported, old.RefusedUntil));
        }

        /// <summary>Notes that the friend's gateway just refused (403/429/5xx or unreachable).</summary>
        public static void RecordRefusal(string? serverId)
        {
            if (string.IsNullOrEmpty(serverId))
            {
                return;
            }

            var until = UtcNow() + RefusalBackoff;
            State.AddOrUpdate(serverId, _ => (true, until), (_, old) => (old.Supported, until));
        }

        /// <summary>True when the handoff should be tried for this friend right now.</summary>
        public static bool IsAvailable(string? serverId)
            => !string.IsNullOrEmpty(serverId)
                && State.TryGetValue(serverId, out var state)
                && state.Supported == true
                && (state.RefusedUntil == null || state.RefusedUntil <= UtcNow());

        /// <summary>True when a negative answer must be refreshed rather than reused from a token cache.</summary>
        public static bool NeedsRefresh(string? serverId)
            => !string.IsNullOrEmpty(serverId) && State.TryGetValue(serverId, out var state) && state.Supported != true;

        // Legacy peers omitted the permission field and supported the progressive
        // gateway before HLS handoff existed. An explicit refusal covers both.
        internal static bool DeclinesConversion(string serverId)
            => State.TryGetValue(serverId, out var state)
                && (state.Supported == false || state.RefusedUntil > UtcNow());

        /// <summary>Records whether the friend shares repeated segment requests (see <see cref="PlaybackTokenResponse.SharedSegments"/>).</summary>
        public static void RecordSharedSegments(string? serverId, bool shared)
        {
            if (!string.IsNullOrEmpty(serverId))
            {
                SharedSegments[serverId] = shared;
            }
        }

        /// <summary>
        /// True when asking this friend for a segment early is safe: a second
        /// request for it joins the first instead of restarting the conversion.
        /// </summary>
        public static bool HasSharedSegments(string? serverId)
            => !string.IsNullOrEmpty(serverId) && SharedSegments.TryGetValue(serverId, out var shared) && shared;

        /// <summary>Records whether the friend keeps quality levels apart (see <see cref="PlaybackTokenResponse.QualityLadder"/>).</summary>
        public static void RecordQualityLadder(string? serverId, bool supported)
        {
            if (!string.IsNullOrEmpty(serverId))
            {
                QualityLadders[serverId] = supported;
            }
        }

        /// <summary>
        /// True when lower quality levels may be offered for this friend's
        /// conversions: it runs each level as its own conversion. Without that a
        /// level change would keep serving the old quality under the new address.
        /// </summary>
        public static bool HasQualityLadder(string? serverId)
            => !string.IsNullOrEmpty(serverId) && QualityLadders.TryGetValue(serverId, out var supported) && supported;

        /// <summary>Test hook.</summary>
        /// <summary>Records whether the friend serves subtitles of its titles without converting video (see <see cref="PlaybackTokenResponse.Subtitles"/>).</summary>
        public static void RecordSubtitles(string? serverId, bool supported)
        {
            if (!string.IsNullOrEmpty(serverId))
            {
                Subtitles[serverId] = supported;
            }
        }

        /// <summary>Whether the friend serves subtitles of its titles even when it converts no video for us.</summary>
        public static bool ServesSubtitles(string? serverId)
            => !string.IsNullOrEmpty(serverId) && Subtitles.TryGetValue(serverId, out var supported) && supported;

        /// <summary>Records whether the friend repackages its titles without re-encoding (see <see cref="PlaybackTokenResponse.CopyPlay"/>).</summary>
        public static void RecordCopyPlay(string? serverId, bool supported)
        {
            if (!string.IsNullOrEmpty(serverId))
            {
                CopyPlays[serverId] = supported;
            }
        }

        /// <summary>Whether the friend serves copy plays (<see cref="CopyPlay"/>) even when it converts nothing for us.</summary>
        public static bool ServesCopyPlay(string? serverId)
            => !string.IsNullOrEmpty(serverId) && CopyPlays.TryGetValue(serverId, out var supported) && supported;

        /// <summary>Records whether the friend re-encodes only the sound of a copy play (see <see cref="PlaybackTokenResponse.SoundOnly"/>).</summary>
        public static void RecordSoundOnly(string? serverId, bool supported)
        {
            if (!string.IsNullOrEmpty(serverId))
            {
                SoundOnlys[serverId] = supported;
            }
        }

        /// <summary>Whether the friend answers a copy play that needs only its sound converted by encoding that sound and copying the picture.</summary>
        public static bool ServesSoundOnly(string? serverId)
            => !string.IsNullOrEmpty(serverId) && SoundOnlys.TryGetValue(serverId, out var supported) && supported;

        internal static void Reset()
        {
            SoundOnlys.Clear();
            CopyPlays.Clear();
            Subtitles.Clear();
            State.Clear();
            SharedSegments.Clear();
            QualityLadders.Clear();
        }
    }
}
