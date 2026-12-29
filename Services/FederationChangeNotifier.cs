using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Tells friends when this server's own catalog changed, so they sync it
    /// within minutes instead of at their next scheduled sync (see
    /// FederationSyncService.OnFriendCatalogChanged on the receiving side).
    /// Changes are collected until the library has been quiet for
    /// <see cref="QuietPeriod"/> (at most <see cref="MaxDelay"/> after the first
    /// one), so a library scan sends one notice, not thousands. A friend is only
    /// told when one of the changed titles is visible to it, or when anything was
    /// removed. Items federated in from friends are ignored, so syncs between two
    /// servers cannot notify each other in a loop.
    /// </summary>
    public sealed class FederationChangeNotifier : IDisposable
    {
        private const int MaxTrackedChanges = 100_000;

        private readonly ILogger<FederationChangeNotifier> _logger;
        private readonly ILibraryManager _libraryManager;
        private readonly IRemoteServerClientFactory _clientFactory;
        private readonly FederationPeerAccessService _peerAccess;
        private readonly object _sync = new();
        private readonly HashSet<Guid> _changed = new();
        private bool _removedOrMany;
        private readonly HashSet<LocalMovieChange> _movieKeys = new();
        internal FederationItemCache? LocalCatalog { get; set; }
        internal Func<IReadOnlyCollection<LocalMovieChange>, Task<IReadOnlyList<LocalMovieChange>>>? LocalMoviesReady { get; set; }
        private DateTime? _firstChangeUtc;
        private Timer? _timer;
        private CancellationTokenSource? _lifetime;
        private readonly SemaphoreSlim _outgoing = new(4, 4);
        internal TimeSpan NoticeTimeout { get; set; } = TimeSpan.FromSeconds(8);
        private bool _started;

        public FederationChangeNotifier(
            ILogger<FederationChangeNotifier> logger,
            ILibraryManager libraryManager,
            IRemoteServerClientFactory clientFactory,
            FederationPeerAccessService peerAccess)
        {
            _logger = logger;
            _libraryManager = libraryManager;
            _clientFactory = clientFactory;
            _peerAccess = peerAccess;
        }

        internal TimeSpan QuietPeriod { get; set; } = TimeSpan.FromSeconds(12);

        internal TimeSpan MaxDelay { get; set; } = TimeSpan.FromSeconds(60);

        public void Start()
        {
            lock (_sync)
            {
                if (_started)
                {
                    return;
                }

                _started = true;
                _lifetime = new CancellationTokenSource();
                var token = _lifetime.Token;
                _timer = new Timer(_ => _ = FlushSafelyAsync(token), null, Timeout.Infinite, Timeout.Infinite);
            }

            _libraryManager.ItemAdded += OnItemAdded;
            _libraryManager.ItemUpdated += OnItemUpdated;
            _libraryManager.ItemRemoved += OnItemRemoved;
        }

        public void Dispose()
        {
            _libraryManager.ItemAdded -= OnItemAdded;
            _libraryManager.ItemUpdated -= OnItemUpdated;
            _libraryManager.ItemRemoved -= OnItemRemoved;
            CancellationTokenSource? lifetime;
            lock (_sync)
            {
                _timer?.Dispose();
                _timer = null;
                _started = false;
                lifetime = _lifetime;
                _lifetime = null;
            }

            lifetime?.Cancel();
            lifetime?.Dispose();
        }

        private void OnItemAdded(object? sender, ItemChangeEventArgs e) => Record(e.Item, removed: false);

        private void OnItemUpdated(object? sender, ItemChangeEventArgs e) => Record(e.Item, removed: false);

        private void OnItemRemoved(object? sender, ItemChangeEventArgs e) => Record(e.Item, removed: true);

        internal void Record(BaseItem? item, bool removed)
        {
            if (!IsShareableCatalogItem(item))
            {
                return;
            }

            // Capture only matching catalogue keys. A library scan can publish
            // a new local movie before its metadata is complete. Reuse this
            // notifier's quiet period instead of running a sync per update.
            var keys = !removed && item is Movie movie && LocalCatalog is { } cache
                && Plugin.Instance?.Configuration is { EnableDedup: true } config
                ? MatchingMovies(movie, cache, config) : null;
            lock (_sync)
            {
                if (keys != null)
                    foreach (var key in keys)
                        if (_movieKeys.Count < MaxTrackedChanges) _movieKeys.Add(new(key, item!.Id));
                if (removed || _changed.Count >= MaxTrackedChanges)
                {
                    _removedOrMany = true;
                }
                else
                {
                    _changed.Add(item!.Id);
                }

                var now = DateTime.UtcNow;
                _firstChangeUtc ??= now;
                var due = _firstChangeUtc.Value + MaxDelay;
                if (now + QuietPeriod < due)
                {
                    due = now + QuietPeriod;
                }

                _timer?.Change(due > now ? due - now : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            }
        }

        private static List<string>? MatchingMovies(Movie movie, FederationItemCache cache, PluginConfiguration config)
        {
            if (movie.ProviderIds == null || movie.IsVirtualItem || string.IsNullOrEmpty(movie.Path)
                || config.DedupProviderIds == null || config.LibraryMappings == null) return null;
            List<string>? matches = null;
            foreach (var provider in config.DedupProviderIds)
            {
                if (!FederationLibraryManager.TryGetProviderId(movie.ProviderIds, provider, out var id)
                    || string.IsNullOrWhiteSpace(id)) continue;
                foreach (var mapping in config.LibraryMappings)
                {
                    if (!mapping.Enabled || mapping.MediaType != "Movie") continue;
                    var key = FederationItemCache.BuildProviderKey(mapping.LocalLibraryName, provider, id);
                    if (cache.FindMovie(key, EditionIdentity.LocalTitle(movie), movie.RunTimeTicks, static _ => false) is { } entry)
                        (matches ??= new()).Add(entry.Key);
                }
            }
            return matches;
        }

        private static bool IsShareableCatalogItem(BaseItem? item)
            => item != null
                && (item is Video || item is Audio || item is Series || item is Season || item is MusicAlbum)
                && !FederationLibraryManager.IsIneligibleForOutgoingShare(item);

        private async Task FlushSafelyAsync(CancellationToken token)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                await FlushAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Federation] Could not send change notices to friends");
            }
        }

        /// <summary>Sends the notices for everything collected so far. Returns how many friends were told.</summary>
        internal async Task<int> FlushAsync(CancellationToken cancellationToken)
        {
            List<Guid> changed;
            LocalMovieChange[] localMatches;
            bool removedOrMany;
            lock (_sync)
            {
                changed = _changed.ToList();
                localMatches = _movieKeys.ToArray();
                _movieKeys.Clear();
                removedOrMany = _removedOrMany;
                _changed.Clear();
                _removedOrMany = false;
                _firstChangeUtc = null;
            }

            // An active viewer or a busy sync must not delay notices to
            // friends. Dispatch independently, observing both operations.
            var local = localMatches.Length == 0 || LocalMoviesReady == null
                ? Task.CompletedTask : Task.Run(() => RecheckAsync(localMatches));
            try { return await NotifyAsync(changed, removedOrMany, cancellationToken).ConfigureAwait(false); }
            finally { await local.ConfigureAwait(false); }
        }

        private async Task RecheckAsync(LocalMovieChange[] matches)
        {
            try
            {
                if (LocalMoviesReady is not { } ready) return;
                var deferred = await ready(matches).ConfigureAwait(false);
                if (deferred.Count == 0) return;
                lock (_sync)
                {
                    if (!_started) return;
                    foreach (var match in deferred)
                        if (_movieKeys.Count < MaxTrackedChanges) _movieKeys.Add(match);
                    if (_firstChangeUtc == null) _timer?.Change(TimeSpan.FromSeconds(30), Timeout.InfiniteTimeSpan);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Federation] Local duplicate check deferred to the next library sync");
            }
        }

        private async Task<int> NotifyAsync(List<Guid> changed, bool removedOrMany, CancellationToken cancellationToken)
        {
            if (changed.Count == 0 && !removedOrMany)
            {
                return 0;
            }

            var friends = (Plugin.Instance?.Configuration?.RemoteServers ?? new List<RemoteServer>())
                .Where(s => s.Enabled
                    && s.Kind == ServerKind.Jellyfin
                    && !string.IsNullOrEmpty(s.ApiKey)
                    && (s.ShareAllLibraries || (s.SharedLibraryFolderIds?.Count ?? 0) > 0))
                .ToList();
            var told = 0;
            // The metadata client normally allows long imports. A notice is
            // tiny and optional. Bound it separately and isolate each failure.
            async Task SendAsync(RemoteServer friend)
            {
                await _outgoing.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var current = Plugin.Instance?.Configuration?.RemoteServers?.Find(s => s.Id == friend.Id);
                    if (!ReferenceEquals(current, friend) || !friend.Enabled || friend.Kind != ServerKind.Jellyfin
                        || string.IsNullOrEmpty(friend.ApiKey)
                        || (!friend.ShareAllLibraries && !(friend.SharedLibraryFolderIds?.Count > 0))) return;
                    if (!removedOrMany && !changed.Any(id => _peerAccess.IsItemVisible(friend, null, id))) return;

                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(NoticeTimeout);
                    var client = _clientFactory.GetClient(friend);
                    if (client != null && await client.NotifyCatalogChangedAsync(timeout.Token).ConfigureAwait(false))
                        Interlocked.Increment(ref told);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    _logger.LogDebug("[Federation] Catalog notice to {Friend} deferred until the next sync ({Reason})", friend.Name, ex.GetType().Name);
                }
                finally { _outgoing.Release(); }
            }

            await Task.WhenAll(friends.Select(SendAsync)).ConfigureAwait(false);

            if (told > 0)
            {
                _logger.LogInformation("[Federation] Told {Count} friend(s) that this server's catalog changed", told);
            }

            return told;
        }
    }
}
