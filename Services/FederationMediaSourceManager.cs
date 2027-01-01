// Jellyfin declares IMediaSourceManager without nullable annotations; mirror that here so
// the signatures match it exactly and the build stays warning-free.
#nullable disable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Wraps Jellyfin's <see cref="IMediaSourceManager"/> so every federated media
    /// source carries a bounded ffmpeg analysis window (<see cref="FastStartTuning"/>).
    /// </summary>
    /// <remarks>
    /// An item's own (static) media source is built by Jellyfin from the item and has
    /// no hook of its own, and Jellyfin always makes it the default source, so the
    /// only place to influence it is where the manager hands sources out. Everything
    /// is forwarded untouched; only <c>AnalyzeDurationMs</c> is filled in, for peer streams
    /// and optionally for indexed video files. A failure while tuning never fails the call.
    /// </remarks>
    public sealed class FederationMediaSourceManager : IMediaSourceManager
    {
        // The provider interface has no selector argument. Carry the manager's
        // exact lookup through this async call only, including non-HTTP lookups.
        private static readonly AsyncLocal<(Guid ItemId, string SourceId)> Lookup = new();
        internal static string RequestedSourceId(Guid itemId) => Lookup.Value.ItemId == itemId ? Lookup.Value.SourceId : null;

        // The static stream action needs the selected source only. Keep the
        // authenticated user for Jellyfin's checks and track defaults, and scope
        // the selector to this call so a later browse still gets every version.
        internal async Task<IReadOnlyList<MediaSourceInfo>> GetSelectedSourcesAsync(
            BaseItem item, User user, string sourceId, bool enablePathSubstitution, CancellationToken token)
        {
            var previous = Lookup.Value;
            Lookup.Value = (item.Id, sourceId);
            try
            {
                return await GetPlaybackMediaSources(item, user, false, enablePathSubstitution, token).ConfigureAwait(false);
            }
            finally
            {
                Lookup.Value = previous;
            }
        }

        private readonly IMediaSourceManager _inner;
        private readonly Microsoft.AspNetCore.Http.IHttpContextAccessor _httpContextAccessor;

        /// <summary>
        /// Initializes a new instance of the <see cref="FederationMediaSourceManager"/> class.
        /// </summary>
        /// <param name="inner">Jellyfin's own manager that every call is forwarded to.</param>
        /// <param name="httpContextAccessor">Reads what the player said it plays; optional.</param>
        public FederationMediaSourceManager(IMediaSourceManager inner, Microsoft.AspNetCore.Http.IHttpContextAccessor httpContextAccessor = null)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _httpContextAccessor = httpContextAccessor;
        }

        /// <inheritdoc />
        public async Task<IReadOnlyList<MediaSourceInfo>> GetPlaybackMediaSources(BaseItem item, User user, bool allowMediaProbe, bool enablePathSubstitution, CancellationToken cancellationToken)
        {
            // Jellyfin may resolve a relayed static range again after the
            // redirect filter. Keep the file verified for this request alone.
            if (item != null && ViewerCopyBinding.Guard(_httpContextAccessor?.HttpContext, item.Id)?.Verified is { } verified)
                return new[] { verified };
            var sources = await _inner.GetPlaybackMediaSources(item, user, allowMediaProbe, enablePathSubstitution, cancellationToken).ConfigureAwait(false);
            sources = PreferProviderSources(item, sources);
            if (item != null && user != null && sources != null)
                PlaybackContinuity.ApplyTracks(_httpContextAccessor?.HttpContext, user, item.Id, sources);
            UsePlayableDefaultSound(item, sources, FederationPlaybackProfileFilter.Get(_httpContextAccessor?.HttpContext));
            Tune(item, sources);
            return sources;
        }

        /// <summary>
        /// Jellyfin picks each source's default sound track after the provider has
        /// run, and prefers the track a viewer used last time (remembered for every
        /// device, even after a failed try) over the provider's choice. For a
        /// federated title that left a TV holding a TrueHD track it cannot play next
        /// to a 5.1 AC-3 one it can. Decided by what the device reported it plays:
        /// when the default track does not and another in the same language does,
        /// that one becomes the default. A track named in the play request is set by
        /// Jellyfin after this, so the viewer's own pick still wins.
        /// </summary>
        internal static void UsePlayableDefaultSound(BaseItem item, IEnumerable<MediaSourceInfo> sources, MediaBrowser.Model.Dlna.DeviceProfile profile)
        {
            if (profile == null || sources == null || item == null || FederationLibraryManager.GetFederationKey(item) == null)
            {
                return;
            }

            try
            {
                foreach (var source in sources)
                {
                    var better = DevicePlayFit.PlayableAlternativeTo(profile, source?.MediaStreams, source?.DefaultAudioStreamIndex, source?.Container);
                    if (better != null)
                    {
                        source.DefaultAudioStreamIndex = better;
                    }
                }
            }
            catch (Exception)
            {
                // A better default is an improvement; playback must never depend on it.
            }
        }

        /// <inheritdoc />
        public IReadOnlyList<MediaSourceInfo> GetStaticMediaSources(BaseItem item, bool enablePathSubstitution, User user = null)
        {
            var sources = _inner.GetStaticMediaSources(item, enablePathSubstitution, user);
            Tune(item, sources);
            return sources;
        }

        /// <inheritdoc />
        public async Task<MediaSourceInfo> GetMediaSource(BaseItem item, string mediaSourceId, string liveStreamId, bool enablePathSubstitution, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(liveStreamId) && item != null && FederationLibraryManager.GetFederationKey(item) != null)
            {
                // Same lookup Jellyfin's own GetMediaSource does, but through this
                // wrapper so the id resolves to the source PlaybackInfo handed out.
                var sources = await GetSelectedSourcesAsync(item, null, mediaSourceId, enablePathSubstitution, cancellationToken).ConfigureAwait(false);
                return sources.FirstOrDefault(s => string.Equals(s.Id, mediaSourceId, StringComparison.OrdinalIgnoreCase));
            }

            // Locally owned titles can also offer friend copies. Keep an
            // explicit local version from probing those offers.
            Lookup.Value = (item?.Id ?? Guid.Empty, mediaSourceId);
            var source = await _inner.GetMediaSource(item, mediaSourceId, liveStreamId, enablePathSubstitution, cancellationToken).ConfigureAwait(false);
            if (source != null)
            {
                Tune(item, new[] { source });
            }

            return source;
        }

        /// <summary>
        /// For a federated item, keeps one source per id: when
        /// <see cref="FederationMediaSourceProvider"/> returned a source under the
        /// item's own id, it takes the place of the static source Jellyfin built from
        /// the stored Path. Jellyfin lists static sources first and every lookup
        /// takes the first id match, so without this the stored loopback relay always
        /// won over the provider's direct-from-peer source.
        /// </summary>
        internal static IReadOnlyList<MediaSourceInfo> PreferProviderSources(BaseItem item, IReadOnlyList<MediaSourceInfo> sources)
        {
            if (sources == null || sources.Count < 2 || item == null || FederationLibraryManager.GetFederationKey(item) == null)
            {
                return sources;
            }

            var result = new List<MediaSourceInfo>(sources.Count);
            var positions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var source in sources)
            {
                if (source?.Id != null && positions.TryGetValue(source.Id, out var position))
                {
                    // Static sources come before provider ones, so the later
                    // duplicate is the provider's.
                    result[position] = source;
                    continue;
                }

                if (source?.Id != null)
                {
                    positions[source.Id] = result.Count;
                }

                result.Add(source);
            }

            return result.Count == sources.Count ? sources : result;
        }

        private static void Tune(BaseItem item, IEnumerable<MediaSourceInfo> sources)
        {
            try
            {
                FastStartTuning.Apply(item, sources);
            }
            catch (Exception)
            {
                // Tuning is an optimisation. Playback must never depend on it.
            }
        }

        /// <inheritdoc />
        public void AddParts(IEnumerable<IMediaSourceProvider> providers) => _inner.AddParts(providers);

        /// <inheritdoc />
        public IReadOnlyList<MediaStream> GetMediaStreams(Guid itemId) => _inner.GetMediaStreams(itemId);

        /// <inheritdoc />
        public IReadOnlyList<MediaStream> GetMediaStreams(MediaStreamQuery query) => _inner.GetMediaStreams(query);

        /// <inheritdoc />
        public IReadOnlyList<MediaAttachment> GetMediaAttachments(Guid itemId) => _inner.GetMediaAttachments(itemId);

        /// <inheritdoc />
        public IReadOnlyList<MediaAttachment> GetMediaAttachments(MediaAttachmentQuery query) => _inner.GetMediaAttachments(query);

        /// <inheritdoc />
        public Task<LiveStreamResponse> OpenLiveStream(LiveStreamRequest request, CancellationToken cancellationToken) => _inner.OpenLiveStream(request, cancellationToken);

        /// <inheritdoc />
        public Task<Tuple<LiveStreamResponse, IDirectStreamProvider>> OpenLiveStreamInternal(LiveStreamRequest request, CancellationToken cancellationToken) => _inner.OpenLiveStreamInternal(request, cancellationToken);

        /// <inheritdoc />
        public Task<MediaSourceInfo> GetLiveStream(string id, CancellationToken cancellationToken) => _inner.GetLiveStream(id, cancellationToken);

        /// <inheritdoc />
        public Task<Tuple<MediaSourceInfo, IDirectStreamProvider>> GetLiveStreamWithDirectStreamProvider(string id, CancellationToken cancellationToken) => _inner.GetLiveStreamWithDirectStreamProvider(id, cancellationToken);

        /// <inheritdoc />
        public ILiveStream GetLiveStreamInfo(string id) => _inner.GetLiveStreamInfo(id);

        /// <inheritdoc />
        public ILiveStream GetLiveStreamInfoByUniqueId(string uniqueId) => _inner.GetLiveStreamInfoByUniqueId(uniqueId);

        /// <inheritdoc />
        public Task<IReadOnlyList<MediaSourceInfo>> GetRecordingStreamMediaSources(ActiveRecordingInfo info, CancellationToken cancellationToken) => _inner.GetRecordingStreamMediaSources(info, cancellationToken);

        /// <inheritdoc />
        public Task CloseLiveStream(string id) => _inner.CloseLiveStream(id);

        /// <inheritdoc />
        public Task<MediaSourceInfo> GetLiveStreamMediaInfo(string id, CancellationToken cancellationToken) => _inner.GetLiveStreamMediaInfo(id, cancellationToken);

        /// <inheritdoc />
        public bool SupportsDirectStream(string path, MediaProtocol protocol) => _inner.SupportsDirectStream(path, protocol);

        /// <inheritdoc />
        public MediaProtocol GetPathProtocol(string path) => _inner.GetPathProtocol(path);

        /// <inheritdoc />
        public void SetDefaultAudioAndSubtitleStreamIndices(BaseItem item, MediaSourceInfo source, User user) => _inner.SetDefaultAudioAndSubtitleStreamIndices(item, source, user);

        /// <inheritdoc />
        public Task AddMediaInfoWithProbe(MediaSourceInfo mediaSource, bool isAudio, string cacheKey, bool addProbeDelay, bool isLiveStream, CancellationToken cancellationToken) => _inner.AddMediaInfoWithProbe(mediaSource, isAudio, cacheKey, addProbeDelay, isLiveStream, cancellationToken);
    }
}
