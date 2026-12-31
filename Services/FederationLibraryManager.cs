using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Controller.Entities;
using PersonInfo = MediaBrowser.Controller.Entities.PersonInfo;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Coordinates federation resolution: looks up items in the cache, builds virtual
    /// <see cref="BaseItem"/> shells, and exposes remote server clients via the shared
    /// <see cref="IRemoteServerClientFactory"/>.
    /// </summary>
    public class FederationLibraryManager
    {
        /// <summary>
        /// Metadata fields this plugin itself populates on every federated item
        /// (see <see cref="MaterializeItem"/>) - locked so Jellyfin's own local
        /// metadata providers never overwrite them with an unrelated match.
        /// Exposed for <see cref="FederationItemPersistenceService"/> to backfill
        /// onto items created before this locking existed.
        /// </summary>
        public static readonly MetadataField[] LockedMetadataFields =
        {
            MetadataField.Name,
            MetadataField.Overview,
            MetadataField.OfficialRating,
            MetadataField.Genres,
            MetadataField.Studios,
            MetadataField.Tags,
            MetadataField.Runtime,
            MetadataField.Cast,
            MetadataField.ProductionLocations
        };

        /// <summary>
        /// HMAC capability lifetime in hours, matching playback tokens. Expiry is
        /// a UTC unix hour so ffmpeg can reuse one URL for a viewing session.
        /// </summary>
        internal const int ProxySignatureLifetimeHours = 24;

        internal const int DefaultLoopbackPort = 8096;

        private readonly ILibraryManager _libraryManager;
        private readonly ILogger<FederationLibraryManager> _logger;
        private readonly IRemoteServerClientFactory _clientFactory;
        private readonly FederationItemCache _cache;
        private readonly WanBandwidthMonitor _bandwidthMonitor;
        private readonly IMediaStreamRepository _mediaStreamRepository;
        private readonly IHttpContextAccessor? _httpContextAccessor;
        private readonly IServerApplicationHost? _applicationHost;
        private int _observedListenPort;

        /// <summary>
        /// Initializes a new instance of the <see cref="FederationLibraryManager"/> class.
        /// </summary>
        public FederationLibraryManager(
            ILibraryManager libraryManager,
            ILogger<FederationLibraryManager> logger,
            IRemoteServerClientFactory clientFactory,
            FederationItemCache cache,
            WanBandwidthMonitor bandwidthMonitor,
            IMediaStreamRepository mediaStreamRepository,
            IHttpContextAccessor? httpContextAccessor = null,
            IServerApplicationHost? applicationHost = null)
        {
            _libraryManager = libraryManager;
            _logger = logger;
            _clientFactory = clientFactory;
            _cache = cache;
            _bandwidthMonitor = bandwidthMonitor;
            _mediaStreamRepository = mediaStreamRepository;
            _httpContextAccessor = httpContextAccessor;
            _applicationHost = applicationHost;
        }

        /// <summary>
        /// Gets the item cache.
        /// </summary>
        public FederationItemCache Cache => _cache;

        /// <summary>
        /// Gets the client factory.
        /// </summary>
        public IRemoteServerClientFactory ClientFactory => _clientFactory;

        /// <summary>
        /// Gets the WAN bandwidth monitor, so <see cref="FederationMediaSourceProvider"/>
        /// can tell whether a given server's Direct-mode stream is currently a capped
        /// transcode rather than the raw source file.
        /// </summary>
        public WanBandwidthMonitor BandwidthMonitor => _bandwidthMonitor;

        /// <summary>
        /// Initializes the manager (loads cache if not already loaded).
        /// </summary>
        public void Initialize(string cacheFilePath)
        {
            _logger.LogInformation("[Federation] Initializing Federation Library Manager");
            _cache.Initialize(cacheFilePath);
        }

        /// <summary>
        /// Materializes a cache entry into a Jellyfin <see cref="BaseItem"/> shell.
        /// </summary>
        public BaseItem MaterializeItem(FederatedCacheEntry entry)
        {
            var item = CreateItemShell(entry.ItemType);
            item.Name = entry.Metadata.Name ?? "Unknown";

            // The remote stream URL, set as this item's own Path. This is what makes
            // federated media actually playable, and it is why an earlier attempt at a
            // synthetic "federation://" path was wrong rather than the idea of a path
            // being wrong:
            //
            // Jellyfin builds every item's *static* media source in
            // BaseItem.GetVersionInfo from item.Path. With Path null it produces a
            // source with Type = MediaSourceType.Placeholder and no path, container or
            // streams - literally Jellyfin's marker for "there is no media here". Worse,
            // MediaSourceManager.GetPlaybackMediaSources guards its
            // EnableRemoteContentProbe branch on `mediaSources[0].Type != Placeholder`,
            // so a placeholder also *suppresses* the probe that would have discovered
            // the codecs. Clients then get an unplayable source and report
            // "Unable to find a valid media source to play" - which is precisely the
            // reported symptom. A "federation://" path failed differently: Jellyfin
            // parsed it as a local file path that does not exist.
            //
            // An http(s) URL is a protocol Jellyfin natively understands
            // (MediaProtocol.Http), so the static source comes out as a real, probeable
            // Http source, and LocationType resolves to Remote from the URL alone -
            // BaseItem.GetVersionInfo derives both MediaSourceInfo.Protocol and
            // LocationType from item.Path/PathProtocol regardless of IsShortcut.
            //
            // IsShortcut/ShortcutPath (the .strm mechanism) was tried here to also get
            // MediaSourceInfo.IsRemote = true, but it does not work the way that name
            // suggests: ProbeProvider.FetchShortcutInfo unconditionally does
            // File.ReadAllLines(item.Path), expecting Path to be a real *local* .strm
            // file whose *contents* are the target URL - not the URL itself. Since our
            // Path already *is* the URL, that read throws DirectoryNotFoundException on
            // every metadata refresh, which - because the failure prevents MediaStreams
            // from ever being saved - fires on every single playback attempt, not just
            // the first. Clients see this as a stuck "loading" spinner and often retry,
            // which kills the in-flight ffmpeg transcode and restarts it from scratch.
            // The only thing IsRemote actually gates client-side is a handful of legacy
            // TV platforms (Tizen/webOS/Orsay/OperaTV/EdgeUWP) refusing to direct-play a
            // remote source; leaving it unset costs correctness only for those, in
            // exchange for playback actually working everywhere else.
            // Choose one file for this materialization. Re-ranking between
            // fields could stamp a path, runtime, and source ID from different
            // copies if an owner's availability changes during the operation.
            var primary = GetPlaybackSource(entry);
            var media = MediaForSource(entry, primary);
            var streamUrl = ResolvePlaybackUrl(entry, primary);
            if (streamUrl != null)
            {
                item.Path = streamUrl;
            }

            // Lets Jellyfin certify direct play without waiting on a probe. When the
            // remote did not report one, the container is discovered by the
            // EnableRemoteContentProbe pass described above instead.
            //
            // Deliberately independent of whether streamUrl above is non-null, and
            // no longer WAN-cap aware: the stamped proxy-gateway Path always
            // serves the raw source file. Per-request provider URLs may request
            // a WAN-capped transcode and advertise its converted format
            // separately. The remote's real container describes this static Path.
            //
            // Static paths identify one exact source. A sibling's tracks/container
            // must never describe its bytes, even when both files are Matroska.
            if (IsStreamableType(entry.ItemType) && primary != null
                && GetServer(primary.ServerId) is { Enabled: true }
                && !string.IsNullOrEmpty(media.Container))
            {
                item.Container = media.Container;
            }

            item.Overview = entry.Metadata.Overview;
            item.ProductionYear = entry.Metadata.ProductionYear;
            item.PremiereDate = entry.Metadata.PremiereDate;
            item.CommunityRating = entry.Metadata.CommunityRating;
            item.OfficialRating = entry.Metadata.OfficialRating;
            item.RunTimeTicks = IsStreamableType(entry.ItemType) ? media.Runtime : entry.Metadata.RunTimeTicks;
            item.Size = primary?.Size;
            item.Studios = entry.Metadata.Studios ?? Array.Empty<string>();
            item.Genres = entry.Metadata.Genres ?? Array.Empty<string>();

            // Source-server tag: Jellyfin renders Tags as small labeled chips on the
            // item detail page, which is the closest thing to a "which server is this
            // from" badge available without a jellyfin-web client-side plugin. Kept as
            // its own tag (not folded into remote Tags) so it survives even if the
            // remote item has no tags of its own, and reads the same on every client.
            // Cosmetic only, so a config-access failure here must not break
            // materialization of the item itself.
            string? sourceServerName = null;
            try
            {
                sourceServerName = primary != null
                    ? GetServer(primary.ServerId)?.Name
                    : null;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Could not resolve source server name for tag on {Key}", entry.Key);
            }

            item.Tags = AppendServerTag(entry.Metadata.Tags, sourceServerName);

            // Every field set above already came from the remote source's own
            // metadata - locking them keeps Jellyfin's own local metadata
            // providers (TMDb, OMDb, ...) from ever running an "identify" search
            // against a federated item and overwriting it with an unrelated
            // match, including custom Plex/Jellyfin artwork and cast. Confirmed
            // live: dozens of Plex-sourced movies with weak source metadata
            // ended up all displaying the same wrong TMDb title.
            item.OriginalTitle = entry.Metadata.OriginalTitle;
            item.ProductionLocations = Array.Empty<string>();
            item.LockedFields = LockedMetadataFields;

            if (item is Episode ep)
            {
                ep.SeriesName = entry.Metadata.SeriesName;
                ep.IndexNumber = entry.Metadata.IndexNumber;
                ep.IndexNumberEnd = entry.Metadata.IndexNumberEnd;
                ep.ParentIndexNumber = entry.Metadata.ParentIndexNumber;

                // ParentId (set by the caller) is the raw hierarchy link; clients
                // separately use SeriesId/SeasonId for navigation (season grouping,
                // "up next"), so both need to point at the same local deterministic ids.
                var seasonEntry = entry.ParentKey != null ? _cache.GetEntryByKey(entry.ParentKey) : null;
                if (seasonEntry != null)
                {
                    ep.SeasonId = ComputeItemId(seasonEntry);
                    var seriesEntry = seasonEntry.ParentKey != null ? _cache.GetEntryByKey(seasonEntry.ParentKey) : null;
                    if (seriesEntry != null)
                    {
                        var seriesId = ComputeItemId(seriesEntry);
                        ep.SeriesId = seriesId;

                        // The actual mechanism Jellyfin's Shows/{id}/Seasons and
                        // Shows/{id}/Episodes endpoints use to find children: Series.
                        // GetSeasons/GetEpisodes filter by SeriesPresentationUniqueKey
                        // matching the series' own GetPresentationUniqueKey() - a
                        // string field, entirely separate from ParentId/AncestorIds/
                        // SeriesId. It's normally computed and stored by Jellyfin's own
                        // library-scan pipeline; CreateItems doesn't touch it, so it
                        // was silently null on every federated episode and season,
                        // which is why they were undiscoverable from the show/season
                        // pages even after 0.0.13's ancestry-ordering fix. The series'
                        // own default (see BaseItem.CreatePresentationUniqueKey) is
                        // just its id in "N" format, matched below for the series item
                        // itself.
                        ep.SeriesPresentationUniqueKey = seriesId.ToString("N");
                    }
                }
            }

            if (item is Season season)
            {
                // Jellyfin's SeriesMetadataService backfills any season a series'
                // episodes reference but that doesn't exist yet, and it matches
                // purely on this field:
                //   seasons.FirstOrDefault(i => i.IndexNumber == seasonNumber)
                // Leaving it null made every federated season invisible to that
                // check, so Jellyfin created a second, empty season next to each
                // real one. Those duplicates render the series' own poster because
                // they have no images of their own.
                season.IndexNumber = entry.Metadata.IndexNumber;
                season.SeriesName = entry.Metadata.SeriesName;

                var seriesEntry = entry.ParentKey != null ? _cache.GetEntryByKey(entry.ParentKey) : null;
                if (seriesEntry != null)
                {
                    var seriesId = ComputeItemId(seriesEntry);
                    season.SeriesId = seriesId;
                    season.SeriesPresentationUniqueKey = seriesId.ToString("N");
                }
            }

            if (item is MusicAlbum musicAlbum)
            {
                musicAlbum.AlbumArtists = entry.Metadata.AlbumArtist != null ? new[] { entry.Metadata.AlbumArtist } : Array.Empty<string>();
                musicAlbum.Artists = entry.Metadata.Artists ?? Array.Empty<string>();
            }

            if (item is Audio audio)
            {
                audio.Album = entry.Metadata.Album;
                audio.AlbumArtists = entry.Metadata.AlbumArtist != null ? new[] { entry.Metadata.AlbumArtist } : Array.Empty<string>();
                audio.Artists = entry.Metadata.Artists ?? Array.Empty<string>();
                audio.IndexNumber = entry.Metadata.IndexNumber;
            }

            // Provider IDs - record all dedup provider ids on the local shell so Jellyfin
            // can match against them.
            item.ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (entry.Metadata.ProviderIds != null)
            {
                foreach (var kvp in entry.Metadata.ProviderIds)
                {
                    item.ProviderIds[kvp.Key] = kvp.Value;
                }
            }

            // Federation identity: FederationKey is used everywhere instead of Path
            // (see IsFederatedItem, FederationMediaSourceProvider, image/metadata
            // providers, and FederationItemPersistenceService's dedup check).
            item.ProviderIds["FederationKey"] = entry.Key;

            if (primary != null)
            {
                item.ProviderIds["FederationSource"] = primary.ServerId;
                item.ProviderIds["FederationRemoteId"] = primary.RemoteItemId.ToString();
            }

            // Stable local id derived from cache key so the same virtual item survives refreshes.
            item.Id = _libraryManager.GetNewItemId(entry.FederationPath, item.GetType());

            // Media streams are intentionally NOT saved here. MediaStreamInfos rows have
            // a foreign key on the item's own BaseItems row, which for a brand-new item
            // doesn't exist yet at this point - MaterializeItem only builds the in-memory
            // BaseItem; ILibraryManager.CreateItems is what actually persists it, and that
            // always happens later (see FederationItemPersistenceService, which batches
            // items tier-by-tier before calling CreateItems). Saving here reliably threw
            // a FOREIGN KEY constraint failure for every newly-created item's first sync,
            // silently caught and downgraded to "fall back to a live probe" - which
            // produces confusing metadata for anything the source's own container
            // mislabels (e.g. a plain stereo track whose internal title says "Surround
            // 5.1"), rather than the clean data ToDto/ApplyMediaDetails actually built.
            // The caller persists these via TryPersistMediaStreams once CreateItems has
            // run for this item's tier.

            // Explicit rather than relying on BaseItem's lazy default (Id.ToString("N"))
            // - Series.CreatePresentationUniqueKey() can diverge from that default when
            // a library has "EnableAutomaticSeriesGrouping" on. Pinning it here keeps it
            // exactly equal to what Episode/Season.SeriesPresentationUniqueKey above are
            // computed against, regardless of that setting.
            item.PresentationUniqueKey = item.Id.ToString("N");

            item.DateCreated = entry.LastRefreshedUtc == default ? DateTime.UtcNow : entry.LastRefreshedUtc;
            item.DateModified = item.DateCreated;

            // Deliberately false. Jellyfin reads IsVirtualItem as "missing episode",
            // not "has no local file": Series.GetEpisodes and SetSeasonQueryOptions
            // both set query.IsMissing = false unless the user turns on
            // DisplayMissingEpisodes, and BaseItemRepository collapses that to a flat
            //   .Where(e => e.IsVirtualItem == isVirtualItem.Value)
            // so every federated season and episode was filtered out of the
            // Shows/{id}/Seasons and Shows/{id}/Episodes endpoints the show page
            // depends on. Federated items are remote, not missing.
            //
            // This does not expose them to library-scan deletion: Folder.
            // ValidateChildren only removes children where item.IsFileProtocol is
            // true, and that is driven by Path (still null here), not by this flag.
            item.IsVirtualItem = false;

            return item;
        }

        /// <summary>
        /// Computes the deterministic local item id for a cache entry without fully
        /// materializing it. Used to resolve parent ids for nested items (Season
        /// under Series, Episode under Season) - since ids are pure deterministic
        /// hashes of the entry's federation path and CLR type, a child's parent id
        /// is computable even before the parent itself has been persisted.
        /// </summary>
        public Guid ComputeItemId(FederatedCacheEntry entry)
        {
            return _libraryManager.GetNewItemId(entry.FederationPath, GetClrType(entry.ItemType));
        }

        /// <summary>
        /// Gets a remote server client for the given server ID.
        /// </summary>
        public RemoteServerClient? GetClient(string serverId) => _clientFactory.GetClient(serverId);

        /// <summary>
        /// Gets all cache entries for a mapping.
        /// </summary>
        public IEnumerable<FederatedCacheEntry> GetEntriesForMapping(string mappingName)
            => _cache.GetEntriesForMapping(mappingName);

        /// <summary>
        /// Gets all cache entries.
        /// </summary>
        public IEnumerable<FederatedCacheEntry> GetAllEntries() => _cache.GetAllEntries();

        /// <summary>
        /// Returns the remote server configuration for an ID, or null.
        /// </summary>
        public RemoteServer? GetServer(string serverId)
        {
            if (Plugin.Instance?.Configuration?.RemoteServers is { } servers)
            {
                foreach (var server in servers)
                    if (server.Id == serverId) return server;
            }
            return null;
        }

        /// <summary>
        /// Projected seconds to start playing a source of this bitrate from this server,
        /// or null when its connection speed has not been measured yet.
        /// </summary>
        public double? ProjectedStartSeconds(RemoteServer server, long? sourceBitrateBps)
            => _bandwidthMonitor.ProjectedStartSeconds(server, sourceBitrateBps);

        /// <summary>Source whose bytes and persisted playback metadata must agree.</summary>
        internal FederatedSource? GetPlaybackSource(FederatedCacheEntry entry)
        {
            var config = Plugin.Instance?.Configuration;
            if (entry.SingleSource() is { } only && config?.RemoteServers is { } servers)
            {
                // A single copy only needs the status of its own server.
                foreach (var server in servers)
                {
                    if (!string.Equals(server.Id, only.ServerId, StringComparison.OrdinalIgnoreCase)) continue;
                    return server.Enabled && FederationItemPersistenceService.AvailabilityOverride?.IsOffline(server.Id) != true
                        ? only : null;
                }
                return null;
            }
            return FederationItemPersistenceService.FirstEnabledSource(entry, config,
                FederationItemPersistenceService.ResolveOfflineServerIds(config));
        }

        /// <summary>
        /// Resolves the stream URL for an entry's primary source, or null when the
        /// entry isn't streamable media (a Series/Season folder), has no source, or
        /// the URL can't be built. Never throws - a failure here must degrade to a
        /// pathless item rather than break materialization entirely, since
        /// <see cref="FederationMediaSourceProvider"/> can still supply a source at
        /// playback time (it has an HTTP request context to resolve a proxy URL from,
        /// which a background sync does not).
        /// </summary>
        private string? ResolvePlaybackUrl(FederatedCacheEntry entry, FederatedSource? primary)
        {
            if (!IsStreamableType(entry.ItemType))
            {
                return null;
            }

            try
            {
                return primary == null ? null : BuildStaticPath(entry, primary);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Federation] Could not build a playback URL for {Key}; item will rely on the media source provider instead", entry.Key);
                return null;
            }
        }

        /// <summary>
        /// The client-facing static Path this plugin stamps on a federated item:
        /// this server's own <c>/Plugins/Federation/Stream</c> proxy gateway, for
        /// both streaming modes. That endpoint uses a signed, item-scoped URL and
        /// mints a short-lived remote token per request (see
        /// <see cref="FederationStreamHandler.BuildDirectStreamUrlAsync"/>), so
        /// unlike <see cref="BuildPlaybackUrl"/>'s Direct-mode output it is safe to
        /// persist on <c>item.Path</c>, which Jellyfin serializes straight into
        /// client-facing static media sources.
        /// <para>
        /// Why a Path matters at all: Jellyfin resolves <c>LocationType</c> from
        /// item.Path, and jellyfin-web's <c>canPlay()</c> hides the Play button for
        /// any non-Program item with <c>LocationType === 'Virtual'</c> - i.e. an
        /// empty Path. Direct mode used to return null here (token-security), which
        /// left every Direct-mode item without a Play button anywhere in the web
        /// client, regardless of the perfectly good source
        /// <see cref="FederationMediaSourceProvider"/> serves through PlaybackInfo.
        /// Routing the stamped URL through this server's proxy costs a relay hop
        /// for the static source, but playback is only possible with a button.
        /// </para>
        /// <para>
        /// Null when the caller cannot prove an item-specific shared path is safe.
        /// The entry-aware overload should be preferred for materialized items; this
        /// conservative overload remains for static exports/downloads that do not
        /// carry enough context to evaluate per-user library/rating rules.
        /// </para>
        /// </summary>
        public string? BuildStaticPath(string itemType, FederatedSource src, bool download = false)
        {
            var server = GetServer(src.ServerId);
            if (server == null || !server.Enabled || string.IsNullOrEmpty(server.ApiKey))
            {
                return null;
            }

            if (server.FriendUserAccessRules != null && server.FriendUserAccessRules.Count > 0)
            {
                return null;
            }

            return BuildProxyStreamUrl(itemType, src, download: download);
        }

        /// <summary>
        /// Builds the shared item Path when every configured local-user override
        /// allows this exact item. This avoids one narrow rule removing the Play
        /// button for every other user while preserving the rule boundary for items
        /// that genuinely differ by user.
        /// </summary>
        public string? BuildStaticPath(FederatedCacheEntry entry, FederatedSource src, bool download = false)
        {
            var server = GetServer(src.ServerId);
            if (server == null || !server.Enabled
                || !RemoteAccessControlService.IsAllowedForEveryConfiguredUser(
                    server,
                    entry.MappingName,
                    src.RemoteItemId,
                    entry.Metadata.OfficialRating,
                    _cache))
            {
                return null;
            }

            // Bind the static source to the file its persisted tracks describe.
            // Reconciliation changes both together when reachability changes.
            return BuildProxyStreamUrl(
                entry.ItemType,
                src,
                download: download,
                autoSelect: false);
        }

        /// <summary>
        /// Builds this server's own loopback proxy-gateway URL for a source (see
        /// <see cref="BuildStaticPath"/>). Contains an item-scoped HMAC capability,
        /// never the remote server credential used to create it.
        /// </summary>
        private string? BuildProxyStreamUrl(
            string itemType,
            FederatedSource src,
            string? requestingUserId = null,
            bool download = false,
            bool autoSelect = false)
        {
            var server = GetServer(src.ServerId);
            if (server == null || !server.Enabled || string.IsNullOrEmpty(server.ApiKey))
            {
                return null;
            }

            // Loopback, not GetLocalServerUrl() (which is the public URL used
            // for peer/federation handshakes). This URL is fetched by this
            // server's own transcoder and by clients through this server's
            // normal reverse-proxy/host setup - never a reason to hairpin out
            // through DNS/CDN/tunnel and back to the same Jellyfin process,
            // which on a VPS-fronted setup (i.e. essentially every production
            // setup) is what turned 4K playback startup into minutes-long waits.
            var localUrl = GetInternalPlaybackBaseUrl();
            var audioFlag = IsAudioType(itemType) ? "&audio=true" : string.Empty;
            var userFlag = string.IsNullOrEmpty(requestingUserId) ? string.Empty : $"&requestingUserId={Uri.EscapeDataString(requestingUserId)}";
            var downloadFlag = download ? "&download=true" : string.Empty;
            var autoFlag = autoSelect ? "&auto=true" : string.Empty;
            var revision = src.LinkedRevision;
            if (revision != null && (download || autoSelect)) return null;
            var revisionFlag = revision == null ? string.Empty : "&linkedRevision=" + Uri.EscapeDataString(revision);
            var signature = CreateProxySignature(src.ServerId, src.RemoteItemId, IsAudioType(itemType), requestingUserId, DateTimeOffset.UtcNow, download, autoSelect, revision);
            return $"{localUrl}/Plugins/Federation/Stream?serverId={Uri.EscapeDataString(src.ServerId)}&itemId={src.RemoteItemId:N}{audioFlag}{userFlag}{downloadFlag}{autoFlag}{revisionFlag}&sig={signature}";
        }

        /// <summary>
        /// Creates an item/user-scoped signature for the capability media URL. The
        /// configured remote credential is only HMAC key material and never appears
        /// in the URL; changing or removing the server immediately invalidates it.
        /// v2 binds a UTC unix-hour expiry, download purpose, and Auto-selection
        /// authority so query parameters cannot broaden a signed URL's behavior.
        /// </summary>
        public string CreateProxySignature(
            string serverId,
            Guid remoteItemId,
            bool isAudio,
            string? requestingUserId,
            bool download = false,
            bool autoSelect = false)
            => CreateProxySignature(serverId, remoteItemId, isAudio, requestingUserId, DateTimeOffset.UtcNow, download, autoSelect);

        /// <summary>
        /// Test seam for minting a signature at a chosen UTC time.
        /// </summary>
        internal string CreateProxySignature(
            string serverId,
            Guid remoteItemId,
            bool isAudio,
            string? requestingUserId,
            DateTimeOffset utcNow,
            bool download = false,
            bool autoSelect = false,
            string? linkedRevision = null)
        {
            var server = GetServer(serverId);
            if (server == null || !server.Enabled || string.IsNullOrEmpty(server.ApiKey))
            {
                return string.Empty;
            }

            var normalizedUser = Guid.TryParse(requestingUserId, out var userGuid) ? userGuid.ToString("N") : string.Empty;
            var expUnixHour = GetUtcUnixHour(utcNow) + ProxySignatureLifetimeHours;
            var payload = BuildV2ProxySignaturePayload(serverId, remoteItemId, isAudio, normalizedUser, expUnixHour, download, autoSelect, linkedRevision);
            return $"{ComputeProxySignatureMac(server.ApiKey, payload)}.{expUnixHour}";
        }

        /// <summary>
        /// Validates a proxy URL signature in constant time. v2 binds expiry,
        /// download purpose and Auto-selection authority. Non-expiring legacy
        /// signatures are refused; stored paths are restamped during reconciliation.
        /// </summary>
        public bool ValidateProxySignature(
            string serverId,
            Guid remoteItemId,
            bool isAudio,
            string? requestingUserId,
            string? signature,
            bool download = false,
            bool autoSelect = false)
            => ValidateProxySignature(serverId, remoteItemId, isAudio, requestingUserId, signature, DateTimeOffset.UtcNow, download, autoSelect);

        /// <summary>
        /// Test seam for validating a signature against a chosen UTC time.
        /// </summary>
        internal bool ValidateProxySignature(
            string serverId,
            Guid remoteItemId,
            bool isAudio,
            string? requestingUserId,
            string? signature,
            DateTimeOffset utcNow,
            bool download = false,
            bool autoSelect = false,
            string? linkedRevision = null)
        {
            if (string.IsNullOrEmpty(signature)
                || (!string.IsNullOrEmpty(requestingUserId) && !Guid.TryParse(requestingUserId, out _)))
            {
                return false;
            }

            var server = GetServer(serverId);
            if (server == null || !server.Enabled || string.IsNullOrEmpty(server.ApiKey))
            {
                return false;
            }

            var normalizedUser = Guid.TryParse(requestingUserId, out var userGuid) ? userGuid.ToString("N") : string.Empty;
            var v2Match = false;
            var separator = signature.IndexOf('.');
            if (separator == 64 && signature.Length >= 66)
            {
                var hexOk = true;
                for (var i = 0; i < 64; i++)
                {
                    if (!Uri.IsHexDigit(signature[i]))
                    {
                        hexOk = false;
                        break;
                    }
                }

                if (hexOk
                    && long.TryParse(signature.AsSpan(65), NumberStyles.None, CultureInfo.InvariantCulture, out var expUnixHour))
                {
                    var payload = BuildV2ProxySignaturePayload(serverId, remoteItemId, isAudio, normalizedUser, expUnixHour, download, autoSelect, linkedRevision);
                    var expectedMac = ComputeProxySignatureMac(server.ApiKey, payload);
                    var macOk = MacEquals(expectedMac, signature.Substring(0, 64));
                    var notExpired = GetUtcUnixHour(utcNow) < expUnixHour;
                    v2Match = macOk & notExpired;
                }
            }

            return v2Match;
        }

        /// <summary>
        /// How much signature lifetime a stored static Path must have left for a
        /// sync to keep it instead of restamping. Half the lifetime means a stored
        /// item is rewritten about twice a day instead of on every hourly sync.
        /// </summary>
        internal static readonly TimeSpan StaticPathRefreshMargin = TimeSpan.FromHours(ProxySignatureLifetimeHours / 2);

        /// <summary>
        /// True when a stored proxy Path is still as good as a freshly built one:
        /// identical apart from its signature, and that signature is a v2 one that
        /// stays valid for at least <paramref name="minRemaining"/>. A plain string
        /// comparison is not enough because every signature carries an expiry hour,
        /// so a freshly built URL differs from the stored one after every clock hour
        /// even when nothing about the source changed. That made every hourly sync
        /// rewrite every federated item and made playback warn about stale paths.
        /// </summary>
        public bool IsStoredStaticPathCurrent(string? storedPath, string? expectedPath, TimeSpan minRemaining)
            => IsStoredStaticPathCurrent(storedPath, expectedPath, DateTimeOffset.UtcNow, minRemaining);

        /// <summary>
        /// Test seam for <see cref="IsStoredStaticPathCurrent(string?, string?, TimeSpan)"/> at a chosen UTC time.
        /// </summary>
        internal bool IsStoredStaticPathCurrent(string? storedPath, string? expectedPath, DateTimeOffset utcNow, TimeSpan minRemaining)
        {
            if (string.IsNullOrEmpty(storedPath) || string.IsNullOrEmpty(expectedPath))
            {
                return false;
            }

            if (string.Equals(storedPath, expectedPath, StringComparison.Ordinal))
            {
                return true;
            }

            if (!TrySplitSignature(storedPath, out var storedBase, out var storedSignature)
                || !TrySplitSignature(expectedPath, out var expectedBase, out _)
                || !string.Equals(storedBase, expectedBase, StringComparison.Ordinal)
                || storedSignature.IndexOf('.') < 0
                || !Uri.TryCreate(storedPath, UriKind.Absolute, out var uri))
            {
                return false;
            }

            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
            if (!Guid.TryParse(query.TryGetValue("itemId", out var itemValue) ? itemValue.ToString() : null, out var remoteItemId))
            {
                return false;
            }

            var serverId = query.TryGetValue("serverId", out var serverValue) ? serverValue.ToString() : string.Empty;
            var user = query.TryGetValue("requestingUserId", out var userValue) ? userValue.ToString() : null;
            return ValidateProxySignature(
                serverId,
                remoteItemId,
                IsTrue(query, "audio"),
                string.IsNullOrEmpty(user) ? null : user,
                storedSignature,
                utcNow + minRemaining,
                IsTrue(query, "download"),
                IsTrue(query, "auto"),
                query.TryGetValue("linkedRevision", out var revision) ? revision.ToString() : null);

            static bool IsTrue(Dictionary<string, Microsoft.Extensions.Primitives.StringValues> query, string name)
                => query.TryGetValue(name, out var value) && string.Equals(value.ToString(), "true", StringComparison.OrdinalIgnoreCase);
        }

        // Proxy URLs always end in "&sig=<signature>" (see BuildProxyStreamUrl).
        private static bool TrySplitSignature(string path, out string withoutSignature, out string signature)
        {
            var index = path.LastIndexOf("&sig=", StringComparison.Ordinal);
            if (index < 0 || path.IndexOf('&', index + 5) >= 0)
            {
                withoutSignature = string.Empty;
                signature = string.Empty;
                return false;
            }

            withoutSignature = path.Substring(0, index);
            signature = path.Substring(index + 5);
            return signature.Length > 0;
        }

        private static long GetUtcUnixHour(DateTimeOffset utcNow)
            => utcNow.ToUnixTimeSeconds() / 3600;

        private static string BuildV2ProxySignaturePayload(
            string serverId,
            Guid remoteItemId,
            bool isAudio,
            string normalizedUser,
            long expUnixHour,
            bool download,
            bool autoSelect,
            string? linkedRevision)
            => $"v2\n{serverId}\n{remoteItemId:N}\n{(isAudio ? "1" : "0")}\n{normalizedUser}\n{expUnixHour}\n{(download ? "1" : "0")}{(autoSelect ? "\n1" : string.Empty)}"
                + (string.IsNullOrEmpty(linkedRevision) ? string.Empty : "\nlinked:" + linkedRevision);

        private static bool MacEquals(string expected, string supplied)
        {
            var expectedBytes = Encoding.UTF8.GetBytes(expected);
            var suppliedBytes = Encoding.UTF8.GetBytes(supplied);
            return expectedBytes.Length == suppliedBytes.Length
                && CryptographicOperations.FixedTimeEquals(expectedBytes, suppliedBytes);
        }

        private static string ComputeProxySignatureMac(string apiKey, string payload)
        {
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(apiKey));
            return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
        }

        /// <summary>
        /// Builds the URL a federated item's media would stream from for a given
        /// source, or null when it can't be built at all: server gone/disabled.
        /// <para>
        /// For Proxy mode this is the same loopback proxy-gateway URL that
        /// <see cref="BuildStaticPath"/> stamps on <c>item.Path</c>. For Direct
        /// mode this still builds the real, federation-token-bearing remote URL
        /// (WAN-cap decision, container/codec/bitrate query params and all) - it is
        /// the source of truth for "what would this source actually serve" that
        /// <see cref="MaterializeItem"/> uses to derive <c>Container</c>, and it is
        /// deliberately never handed to a client: <see cref="BuildStaticPath"/>
        /// (used for <c>item.Path</c>, which Jellyfin serializes straight into
        /// client-facing static media sources) routes Direct mode through this
        /// server's secret-free proxy gateway instead, and
        /// <see cref="FederationMediaSourceProvider.GetMediaSources"/> mints a
        /// short-lived, single-item-scoped token URL per request for its own
        /// sources. Callers that could put this return value in front of a client
        /// MUST treat a Direct-mode result as internal-only.
        /// </para>
        /// </summary>
        /// <param name="itemType">Cache entry item type, e.g. "Movie" or "Audio".</param>
        /// <param name="src">The remote source to stream from.</param>
        public string? BuildPlaybackUrl(string itemType, FederatedSource src)
        {
            var server = GetServer(src.ServerId);
            if (server == null || !server.Enabled)
            {
                return null;
            }

            // A non-Jellyfin server is always proxied regardless of the configured
            // mode: Direct mode below builds a Jellyfin-specific streaming URL
            // that means nothing to another product, and these servers'
            // credentials authenticate against the whole remote server (no scoped
            // per-item token equivalent), so they must never reach a client.
            if (server.StreamingMode == StreamingMode.Proxy || server.Kind != ServerKind.Jellyfin)
            {
                return BuildProxyStreamUrl(itemType, src);
            }

            // Direct mode: real URL, api_key and all - see this method's doc
            // comment. Internal-only; never persisted to item.Path or otherwise
            // handed to a client (see ResolvePlaybackUrl and
            // FederationMediaSourceProvider.BuildPlaybackPathAsync).
            var endpoint = IsAudioType(itemType) ? "Audio" : "Videos";
            var baseUrl = $"{RemoteServerClientFactory.EffectiveUrl(server)}/{endpoint}/{src.RemoteItemId:N}/stream";
            var apiKeyParam = $"api_key={Uri.EscapeDataString(server.ApiKey)}";

            // A cap never applies to audio (already a fraction of any sensible video
            // cap). For video, WanBandwidthMonitor decides: direct play (the original,
            // and still default, behavior) whenever it can - same network, unknown, or
            // a WAN link that measured generously fast - and only a real number once
            // it has positively confirmed both that the link is WAN-only *and* what it
            // can actually sustain.
            var capMbps = IsAudioType(itemType) ? null : _bandwidthMonitor.GetEffectiveCapMbps(server);
            if (capMbps == null)
            {
                return $"{baseUrl}?{apiKeyParam}&Static=true";
            }

            // Have the remote transcode down to the largest bitrate this link can
            // sustain before this server ever pulls a byte, instead of pulling the raw
            // (potentially 25+ Mbps for a 4K HDR release) source file across the
            // internet only to immediately re-encode it.
            var videoBitrateBps = capMbps.Value * 950_000L - 256_000L;
            var heightParam = server.WanMaxHeight > 0 ? $"&MaxHeight={server.WanMaxHeight}" : string.Empty;
            return $"{baseUrl}.mp4?{apiKeyParam}&VideoCodec=h264&AudioCodec=aac&VideoBitrate={videoBitrateBps}&AudioBitrate=256000{heightParam}";
        }

        /// <summary>
        /// Query-string suffix for the token-gated DirectStream URL. Empty when
        /// audio or when no WAN cap applies (LAN, Off, unclassified, or a fast
        /// WAN link). DirectStream honors these by requesting a lower-bitrate
        /// transcode from this server's native loopback endpoint instead of
        /// <c>Static=true</c>.
        /// <para>
        /// Also empty when <paramref name="source"/>'s cached description shows the
        /// file already fits: bitrate at or under the cap and, when a height limit
        /// is set, height at or under it. Asking the peer to "cap" such a file only
        /// makes it re-encode on its CPU (slow to start, often slower than real
        /// time) and loses byte-range seeking, for no bandwidth saving. A source
        /// whose bitrate or height is unknown keeps the cap.
        /// </para>
        /// </summary>
        public string BuildDirectStreamCapQuery(RemoteServer server, bool isAudio, FederatedSource? source = null)
            => BuildDirectStreamCapQuery(server, isAudio, source?.Bitrate, source?.MediaStreams);

        internal string BuildDirectStreamCapQuery(RemoteServer server, bool isAudio, int? bitrate, IReadOnlyList<MediaStream>? streams)
        {
            if (isAudio || Plugin.Instance?.Configuration.UseFriendsTranscoders == false
                || PeerTranscodeCapability.DeclinesConversion(server.Id))
            {
                return string.Empty;
            }

            var capMbps = _bandwidthMonitor.GetEffectiveCapMbps(server);
            if (capMbps is null or <= 0)
            {
                return string.Empty;
            }

            if (SourceFitsCap(bitrate, streams, capMbps.Value, server.WanMaxHeight))
            {
                return string.Empty;
            }

            var height = server.WanMaxHeight > 0 ? $"&maxHeight={server.WanMaxHeight}" : string.Empty;
            return $"&capMbps={capMbps.Value}{height}";
        }

        private static bool SourceFitsCap(int? totalBitrate, IReadOnlyList<MediaStream>? streams, int capMbps, int maxHeight)
        {
            streams ??= Array.Empty<MediaStream>();
            long bitrate = totalBitrate is > 0
                ? totalBitrate.Value
                : streams.Where(s => s.BitRate is > 0).Sum(s => (long)s.BitRate!.Value);
            if (bitrate <= 0 || bitrate > capMbps * 1_000_000L)
            {
                return false;
            }

            if (maxHeight <= 0)
            {
                return true;
            }

            var height = streams.Where(s => s.Type == MediaStreamType.Video).Select(s => s.Height.GetValueOrDefault()).DefaultIfEmpty(0).Max();
            return height > 0 && height <= maxHeight;
        }

        /// <summary>
        /// Returns the currently sustainable configured/measured video rate for a
        /// server, or null when the path is intentionally uncapped or unknown.
        /// Used to order live alternate sources before Jellyfin picks its default.
        /// </summary>
        public int? GetEffectiveWanCapMbps(RemoteServer server)
            => _bandwidthMonitor.GetEffectiveCapMbps(server);

        /// <summary>
        /// Native loopback stream URL used by DirectStream. LAN/uncapped stays
        /// <c>Static=true</c>; a positive WAN cap requests h264/aac at that bitrate.
        /// Audio is never capped.
        /// </summary>
        public static string BuildDirectGatewayLoopbackUrl(string localBaseUrl, Guid itemId, bool audio, int? capMbps, int maxHeight = 0, string? mediaSourceId = null)
        {
            var endpoint = audio ? "Audio" : "Videos";
            var baseUrl = $"{localBaseUrl.TrimEnd('/')}/{endpoint}/{itemId:N}/stream";
            var sourceParam = string.IsNullOrWhiteSpace(mediaSourceId) || mediaSourceId.Length > 128
                ? string.Empty
                : $"&MediaSourceId={Uri.EscapeDataString(mediaSourceId)}";
            if (audio || capMbps is null or <= 0)
            {
                return $"{baseUrl}?Static=true{sourceParam}";
            }

            var videoBitrateBps = capMbps.Value * 950_000L - 256_000L;
            var heightParam = maxHeight > 0 ? $"&MaxHeight={maxHeight}" : string.Empty;
            return $"{baseUrl}.mp4?VideoCodec=h264&AudioCodec=aac&VideoBitrate={videoBitrateBps}&AudioBitrate=256000{heightParam}{sourceParam}";
        }

        /// <summary>
        /// Item types whose media is streamed directly. Container types (Series,
        /// Season, BoxSet, PhotoAlbum) are folders and must never get a stream path.
        /// Photo/Book are not streamed through the media pipeline either.
        /// </summary>
        public static bool IsStreamableType(string itemType)
        {
            return itemType is "Movie" or "Episode" or "Video" or "MusicVideo" or "Audio";
        }

        /// <summary>
        /// True when a deduplicated item's siblings are not the same container
        /// family (mkv vs mp4 vs mpegts). Auto may switch which sibling the
        /// shared Path delivers, so a single stamped Container cannot describe
        /// the bytes ffmpeg will actually read.
        /// </summary>
        public static bool SourcesHaveMixedContainerFamilies(IEnumerable<FederatedSource> sources)
        {
            string? family = null;
            foreach (var source in sources)
            {
                var next = NormalizeContainerFamily(source.Container);
                if (next == null)
                {
                    continue;
                }

                if (family == null)
                {
                    family = next;
                    continue;
                }

                if (!string.Equals(family, next, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// True when both containers are unknown or belong to the same demuxer
        /// family, so ffmpeg `-f` for one can parse the other.
        /// </summary>
        public static bool ContainersAreCompatible(string? advertised, string? candidate)
        {
            var advertisedFamily = NormalizeContainerFamily(advertised);
            var candidateFamily = NormalizeContainerFamily(candidate);
            return advertisedFamily == null
                || candidateFamily == null
                || string.Equals(advertisedFamily, candidateFamily, StringComparison.Ordinal);
        }

        /// <summary>
        /// Maps a Jellyfin/ffprobe container string onto the demuxer family ffmpeg
        /// would use for `-f`. Unknown or empty values return null.
        /// </summary>
        public static string? NormalizeContainerFamily(string? container)
        {
            if (string.IsNullOrWhiteSpace(container))
            {
                return null;
            }

            var normalized = container.Trim().ToLowerInvariant();
            if (HasContainerToken(normalized, "mkv")
                || normalized.Contains("matroska", StringComparison.Ordinal)
                || HasContainerToken(normalized, "webm"))
            {
                return "mkv";
            }

            if (normalized.Contains("mpegts", StringComparison.Ordinal)
                || HasContainerToken(normalized, "ts")
                || HasContainerToken(normalized, "m2ts")
                || HasContainerToken(normalized, "mts"))
            {
                return "mpegts";
            }

            if (HasContainerToken(normalized, "mp4")
                || HasContainerToken(normalized, "m4v")
                || HasContainerToken(normalized, "m4a")
                || HasContainerToken(normalized, "mov")
                || HasContainerToken(normalized, "3gp")
                || HasContainerToken(normalized, "3g2")
                || HasContainerToken(normalized, "mj2"))
            {
                return "mp4";
            }

            var first = normalized.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return first.Length == 0 ? null : first[0];
        }

        private static bool HasContainerToken(string container, string token)
        {
            foreach (var part in container.Split(new[] { ',', '/', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (part.Equals(token, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        // The merged fields can outlive the source that supplied them. Only
        // legacy primary records which predate per-source metadata may use
        // them. UpdateFromRemote records an empty rating even for unrated
        // files, so a null rating identifies a legacy record.
        internal static (string? Container, long? Runtime, MediaStream[]? Streams) MediaForSource(
            FederatedCacheEntry entry, FederatedSource? source)
        {
            if (source == null) return default;
            var legacy = source.OfficialRating == null && ReferenceEquals(source, entry.GetPrimarySource())
                ? entry.Metadata : null;
            return (source.Container ?? legacy?.Container, source.RunTimeTicks ?? legacy?.RunTimeTicks,
                source.MediaStreams ?? legacy?.MediaStreams);
        }

        /// <summary>
        /// Backfills real per-stream codec/resolution/audio data onto an item that
        /// already exists (created before this was tracked, or synced before the
        /// remote reported any) - the reconciliation loop's equivalent of the save in
        /// <see cref="MaterializeItem"/>, for items that path doesn't run for since
        /// they already exist. The static Path serves the original file, so the
        /// remote's real stream data describes its bytes. Per-request provider
        /// sources describe a capped transcode separately when needed. Returns
        /// true when it actually saved anything.
        /// </summary>
        public bool TryPersistMediaStreams(BaseItem item, FederatedCacheEntry entry)
        {
            // Creation is batched. A peer can recover between choosing the
            // item's path and saving its tracks. Match both parts of the
            // original file identity even when one owner has several copies.
            var server = item.GetProviderId("FederationSource");
            if (string.IsNullOrEmpty(server) || !Guid.TryParse(item.GetProviderId("FederationRemoteId"), out var id))
                return false;

            var selected = entry.GetPrimarySource();
            if (selected == null || selected.ServerId != server || selected.RemoteItemId != id)
            {
                selected = null;
                foreach (var candidate in entry.GetSourcesSnapshot())
                {
                    if (candidate.ServerId != server || candidate.RemoteItemId != id) continue;
                    selected = candidate;
                    break;
                }
            }

            return TryPersistSelectedStreams(item, MediaForSource(entry, selected).Streams);
        }

        internal bool TryPersistSelectedStreams(BaseItem item, MediaStream[]? streams)
        {
            if (streams is not { Length: > 0 })
            {
                return ClearPersistedMediaStreams(item);
            }

            // Jellyfin keys a persisted stream by (item, stream index) and its database
            // layer throws "cannot be tracked because another instance with the same key
            // value" on a duplicate - which dropped the whole save, left the item with no
            // stream info, and sent its first play through Jellyfin's slow remote probe of
            // the file. Some sources (Plex titles with external subtitle files) report two
            // streams with one index; keep the first of each so the rest still persist.
            var unique = streams.GroupBy(s => s.Index).Select(g => g.First()).ToArray();

            try
            {
                _mediaStreamRepository.SaveMediaStreams(item.Id, unique, CancellationToken.None);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Federation] Could not backfill media streams for {Name}", item.Name);
                return false;
            }
        }

        /// <summary>
        /// Removes persisted per-stream rows so the next play probes the live Path.
        /// Used when Auto can switch between incompatible containers.
        /// </summary>
        public bool ClearPersistedMediaStreams(BaseItem item)
        {
            try
            {
                _mediaStreamRepository.SaveMediaStreams(item.Id, Array.Empty<MediaStream>(), CancellationToken.None);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Federation] Could not clear media streams for {Name}", item.Name);
                return false;
            }
        }

        private static bool IsAudioType(string itemType) => itemType is "Audio";

        /// <summary>
        /// Gets the public URL this server advertises to peers (federation
        /// handshakes, peer callbacks). Returns config.ServerUrl or empty when
        /// the admin has not set one - never a made-up loopback address, since
        /// a peer cannot reach that.
        /// </summary>
        public string GetLocalServerUrl()
        {
            var config = Plugin.Instance?.Configuration;
            if (!string.IsNullOrEmpty(config?.ServerUrl))
            {
                return config.ServerUrl.TrimEnd('/');
            }

            return string.Empty;
        }

        /// <summary>
        /// Existing local library that a friend's Movie/Series (etc.) catalog
        /// should merge into, so checking a Plex "TV Shows" section lands in
        /// this server's Shows folder rather than creating a new one.
        /// </summary>
        public string LocalLibraryNameFor(string mediaType)
            => FederationLibraryTargets.Resolve(mediaType, _libraryManager.GetVirtualFolders());

        /// <summary>
        /// Local virtual folders, for collapsing leftover Federated Movies/Shows
        /// mappings onto the real Movies/Shows libraries at startup.
        /// </summary>
        public IReadOnlyList<MediaBrowser.Model.Entities.VirtualFolderInfo> GetVirtualFolders()
            => (IReadOnlyList<MediaBrowser.Model.Entities.VirtualFolderInfo>?)_libraryManager.GetVirtualFolders()
               ?? Array.Empty<MediaBrowser.Model.Entities.VirtualFolderInfo>();

        /// <summary>
        /// Cast/crew copied from the source server, for <see cref="ILibraryManager.UpdatePeople"/>.
        /// </summary>
        public static List<PersonInfo> ToPersonInfos(FederatedCacheEntry entry)
        {
            var people = new List<PersonInfo>();
            if (entry.Metadata.People == null)
            {
                return people;
            }

            foreach (var person in entry.Metadata.People)
            {
                if (string.IsNullOrWhiteSpace(person.Name))
                {
                    continue;
                }

                var info = new PersonInfo
                {
                    Name = person.Name,
                    Role = person.Role
                };
                if (!string.IsNullOrWhiteSpace(person.Type)
                    && Enum.TryParse<PersonKind>(person.Type, true, out var kind))
                {
                    info.Type = kind;
                }

                people.Add(info);
            }

            return people;
        }

        /// <summary>
        /// Base URL the server-side transcoder uses when fetching a Proxy-mode
        /// federated stream from itself. Prefers <c>InternalServerUrl</c>, then the
        /// live Kestrel port, then the configured <c>HttpPort</c>, then 8096.
        /// </summary>
        public string GetInternalPlaybackBaseUrl()
        {
            var config = Plugin.Instance?.Configuration;
            if (!string.IsNullOrEmpty(config?.InternalServerUrl))
            {
                return config.InternalServerUrl.TrimEnd('/');
            }

            return $"http://127.0.0.1:{ResolveLoopbackListenPort()}";
        }

        /// <summary>
        /// True when <paramref name="url"/> is this plugin's default loopback
        /// fallback (<c>127.0.0.1:8096</c> / <c>localhost:8096</c>) and
        /// <paramref name="liveBaseUrl"/> is a different reachable base, so a
        /// sync-stamped Path would send ffmpeg at a dead port.
        /// </summary>
        internal static bool IsDeadDefaultLoopbackUrl(string? url, string? liveBaseUrl)
        {
            if (string.IsNullOrEmpty(url)
                || string.IsNullOrEmpty(liveBaseUrl)
                || !Uri.TryCreate(url, UriKind.Absolute, out var stamped)
                || !Uri.TryCreate(liveBaseUrl, UriKind.Absolute, out var live))
            {
                return false;
            }

            return stamped.IsLoopback
                && stamped.Port == DefaultLoopbackPort
                && live.Port > 0
                && live.Port != DefaultLoopbackPort;
        }

        internal int ResolveLoopbackListenPort()
        {
            var livePort = _httpContextAccessor?.HttpContext?.Connection?.LocalPort ?? 0;
            if (livePort > 0)
            {
                _observedListenPort = livePort;
                return livePort;
            }

            if (_observedListenPort > 0)
            {
                return _observedListenPort;
            }

            try
            {
                var configured = _applicationHost?.HttpPort ?? 0;
                if (configured > 0)
                {
                    return configured;
                }
            }
            catch (Exception)
            {
                // Test doubles may not implement HttpPort.
            }

            return DefaultLoopbackPort;
        }

        /// <summary>
        /// The constant tag stamped on every federated item, always as the
        /// first tag so it renders at the front of the item's tag list. Lets
        /// every federated title - from every server - be filtered as one
        /// group in any Jellyfin client's tag filter, independent of the
        /// per-server "🌐 ServerName" tag below (which varies per source).
        /// </summary>
        public const string FederationTagName = "Federated";

        /// <summary>Placeholder path given to a friend's external (sidecar) stream, see <see cref="RedactStreamPath"/>.</summary>
        public const string ExternalStreamPathPrefix = "federation-external-stream:";

        /// <summary>
        /// Removes a friend's filesystem path from one of its streams. Streams inside
        /// the file get null; an external one (a sidecar subtitle) gets a distinct
        /// placeholder instead. Jellyfin maps a stream to an ffmpeg input index by
        /// counting the streams that share its Path, so a null on the sidecar made it
        /// count as part of the file and shifted every index by one: a transcode on
        /// this server of any friend title with an external subtitle asked ffmpeg for
        /// a stream that doesn't exist and failed.
        /// </summary>
        public static void RedactStreamPath(MediaStream stream)
            => stream.Path = stream.IsExternal ? ExternalStreamPathPrefix + stream.Index.ToString(CultureInfo.InvariantCulture) : null;

        /// <summary>
        /// Builds a federated item's tag list: the constant
        /// <see cref="FederationTagName"/> first (see its doc comment), then the
        /// remote item's own tags, then a "🌐 ServerName" tag identifying the
        /// source server - replacing any previous tag of either known shape so
        /// re-materializing after a primary source change doesn't leave stale
        /// server tags (or duplicate "Federated" markers) behind. Hide tags
        /// (<see cref="FederationVisibilityService"/>) the item already carries are
        /// kept, sorted, at the end, so every tag writer produces the same order and
        /// an unchanged item is never re-saved.
        /// </summary>
        public static string[] AppendServerTag(string[]? tags, string? serverName)
            => ComposeTags(tags, serverName, (tags ?? Array.Empty<string>()).Where(FederationVisibilityService.IsHiddenTag));

        /// <summary>
        /// <see cref="AppendServerTag"/> with the hide tags replaced by
        /// <paramref name="hiddenTags"/>: the one place an item's full federation
        /// tag list is built.
        /// </summary>
        public static string[] ComposeTags(string[]? tags, string? serverName, IEnumerable<string> hiddenTags)
        {
            var kept = (tags ?? Array.Empty<string>())
                .Where(t => !t.StartsWith(ServerTagPrefix, StringComparison.Ordinal)
                    && !string.Equals(t, FederationTagName, StringComparison.OrdinalIgnoreCase)
                    && !FederationVisibilityService.IsHiddenTag(t));
            var result = kept.Prepend(FederationTagName);
            if (!string.IsNullOrEmpty(serverName))
            {
                result = result.Append(ServerTagPrefix + serverName);
            }

            return result
                .Concat(hiddenTags.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t, StringComparer.Ordinal))
                .ToArray();
        }

        internal const string ServerTagPrefix = "🌐 ";

        /// <summary>
        /// Extracts the source server name from a "🌐 ServerName" tag if one is present -
        /// the same tag <see cref="AppendServerTag"/> stamps on every materialized
        /// federation item. Used to label a federated item without a second lookup
        /// through <see cref="FederationItemCache"/> or <see cref="PluginConfiguration"/>.
        /// </summary>
        public static string? GetServerNameFromTags(IReadOnlyList<string>? tags)
        {
            var tag = tags?.FirstOrDefault(t => t.StartsWith(ServerTagPrefix, StringComparison.Ordinal));
            return tag != null ? tag.Substring(ServerTagPrefix.Length) : null;
        }

        /// <summary>
        /// Provider id stamped on a local file that was downloaded from a friend.
        /// Distinct from <c>FederationKey</c>: that id marks a live federated
        /// placeholder (remote playback). This one must not take over local
        /// playback, but it is equally ineligible for outgoing sharing.
        /// </summary>
        public const string FederationDownloadedFromProviderId = "FederationDownloadedFrom";

        /// <summary>
        /// Checks if an item is federated.
        /// </summary>
        public bool IsFederatedItem(BaseItem? item) => GetFederationKey(item) != null;

        /// <summary>
        /// Gets the <c>FederationKey</c> provider id stamped on a materialized federation
        /// item (see <see cref="MaterializeItem"/>), or null if the item isn't federated.
        /// </summary>
        public static string? GetFederationKey(BaseItem? item)
        {
            if (item?.ProviderIds != null && TryGetProviderId(item.ProviderIds, "FederationKey", out var key) && !string.IsNullOrEmpty(key))
            {
                return key;
            }

            return null;
        }

        /// <summary>
        /// Gets the <see cref="FederationDownloadedFromProviderId"/> origin stamped on a
        /// downloaded copy, or null if the item was not downloaded from a friend.
        /// </summary>
        public static string? GetFederationDownloadedFrom(BaseItem? item)
        {
            if (item?.ProviderIds != null
                && TryGetProviderId(item.ProviderIds, FederationDownloadedFromProviderId, out var origin)
                && !string.IsNullOrEmpty(origin))
            {
                return origin;
            }

            return null;
        }

        /// <summary>
        /// True when the item (or catalog row) is someone else's media and must not
        /// be re-exported. Live federated placeholders carry <c>FederationKey</c>;
        /// downloaded copies carry <see cref="FederationDownloadedFromProviderId"/>.
        /// </summary>
        public static bool IsIneligibleForOutgoingShare(BaseItem? item)
            => item == null || IsIneligibleForOutgoingShare(item.ProviderIds)
                || !DownloadedFileRegistry.Available || FederationDownloadService.IsDownloadedFilePath(item.Path);

        /// <inheritdoc cref="IsIneligibleForOutgoingShare(BaseItem?)"/>
        public static bool IsIneligibleForOutgoingShare(IReadOnlyDictionary<string, string>? providerIds)
            => TryGetProviderId(providerIds, "FederationKey", out _)
                || TryGetProviderId(providerIds, FederationDownloadedFromProviderId, out _);

        /// <summary>
        /// Marks a local file as a downloaded federated copy. No-ops when the item
        /// is still a live federated placeholder or already stamped. Returns whether
        /// a new provider id was written.
        /// </summary>
        public static bool TryStampDownloadedCopy(BaseItem item, string? origin)
        {
            if (GetFederationKey(item) != null)
            {
                return false;
            }

            item.ProviderIds ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (TryGetProviderId(item.ProviderIds, FederationDownloadedFromProviderId, out _))
            {
                return false;
            }

            item.ProviderIds[FederationDownloadedFromProviderId] =
                string.IsNullOrWhiteSpace(origin) ? "downloaded" : origin.Trim();
            return true;
        }

        /// <summary>
        /// Case-insensitive provider id lookup. Dedup provider names are configured
        /// lowercase ("imdb", "tmdb", "tvdb"), but Jellyfin stamps them on both
        /// <see cref="BaseItem.ProviderIds"/> and <see cref="MediaBrowser.Model.Dto.BaseItemDto.ProviderIds"/>
        /// Pascal-cased ("Imdb", "Tmdb") and neither dictionary is guaranteed to use
        /// a case-insensitive comparer - a plain <c>TryGetValue(key, ...)</c> with the
        /// configured casing silently misses every real entry, which is why dedup
        /// (both across servers and against content the user already owns locally)
        /// never actually matched anything despite the provider ids being right there.
        /// </summary>
        public static bool TryGetProviderId(IReadOnlyDictionary<string, string>? providerIds, string key, out string value)
        {
            if (providerIds != null)
            {
                foreach (var kv in providerIds)
                {
                    if (!string.IsNullOrEmpty(kv.Value) && string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                    {
                        value = kv.Value;
                        return true;
                    }
                }
            }

            value = string.Empty;
            return false;
        }

        private static BaseItem CreateItemShell(string itemType)
        {
            return (BaseItem)Activator.CreateInstance(GetClrType(itemType))!;
        }

        /// <summary>
        /// Maps a cache entry's item type to the Jellyfin CLR type to instantiate.
        ///
        /// These must be Jellyfin's own stock types, never plugin subclasses of them.
        /// BaseItem.GetBaseItemKind() resolves an item's kind with
        /// <c>Enum.Parse&lt;BaseItemKind&gt;(GetType().Name)</c> - it parses the CLR
        /// *class name* - so a subclass named anything not already in that enum throws
        /// ArgumentException. That call sits under DtoService.AttachBasicFields and
        /// under Folder.GetCachedChildren, so a subclass takes down every API response
        /// containing one of these items and every attempt to enumerate a folder that
        /// holds one. 0.0.22 introduced FederatedMovie/FederatedSeries/... to override
        /// LocationType, and that is exactly what happened.
        ///
        /// The override is no longer needed: materialized items carry the remote stream
        /// URL on Path, and BaseItem.LocationType already resolves a non-file path to
        /// Remote on its own.
        /// </summary>
        internal static Type GetClrType(string itemType)
        {
            return itemType switch
            {
                "Movie" => typeof(Movie),
                "Series" => typeof(Series),
                "Season" => typeof(Season),
                "Episode" => typeof(Episode),
                "Audio" => typeof(Audio),
                "MusicAlbum" => typeof(MusicAlbum),
                "MusicVideo" => typeof(MusicVideo),
                "Video" => typeof(Video),
                "Photo" => typeof(Photo),
                "PhotoAlbum" => typeof(PhotoAlbum),
                "Book" => typeof(Book),
                "BoxSet" => typeof(BoxSet),
                _ => typeof(Movie)
            };
        }
    }
}
