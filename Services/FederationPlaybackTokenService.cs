using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Jellyfin.Plugin.Federation.Services
{
    public enum FederationTokenPurpose
    {
        Playback = 0,
        Download = 1,
        BulkDownload = 2,
        Image = 3
    }

    /// <summary>
    /// Mints and validates short-lived, single-item-scoped playback tokens used by
    /// Direct-mode federated streaming (see <see cref="FederationMediaSourceProvider"/>
    /// and <c>FederationController.DirectStream</c>). Replaces embedding a friend
    /// server's real, long-lived API key directly in a stream URL handed to a browser
    /// client: any logged-in user on the receiving server could otherwise read that
    /// key straight out of dev tools/network tab and use it directly against the
    /// friend's server, far beyond what a single stream should have granted them.
    /// <para>
    /// Reads check only the requested token. Issuance and persistence retire
    /// expired tokens from the front of an ordered index. No background scan.
    /// </para>
    /// <para>
    /// Outstanding tokens survive a restart: friends cache them, and a restart
    /// that forgot them refused every play in progress or about to start until
    /// the friend's cache ran out. Only token digests are persisted.
    /// Reusable plaintext grants exist only in the in-memory scope index.
    /// </para>
    /// </summary>
    public class FederationPlaybackTokenService : IDisposable
    {
        private static readonly TimeSpan PlaybackTokenLifetime = TimeSpan.FromHours(24);
        private static readonly TimeSpan DownloadTokenLifetime = TimeSpan.FromMinutes(15);

        // A viewer saving a title to their own device: the transfer can take
        // hours and the app resumes it with fresh range requests on the same
        // URL. Every request still re-checks friendship, sharing and download
        // permission, so the longer life only covers the resume window.
        private static readonly TimeSpan ViewerDownloadTokenLifetime = TimeSpan.FromHours(12);
        internal static readonly TimeSpan OrdinaryDownloadWindow = TimeSpan.FromHours(1);
        internal const int OrdinaryDownloadLimit = 3;

        // Viewer downloads are personal (an episode or a season to a phone), so
        // they get their own allowance instead of the friend-wide three items
        // an hour meant for a friend's server copying titles. The friend-wide
        // cap keeps a friend server from using made-up viewers as a bulk pull.
        internal const int ViewerDownloadLimit = 30;
        internal const int ViewerDownloadFriendLimit = 120;

        private const int MaxStoredTokens = 20000;
        private const int MaxNewTokensPerFriendPerMinute = 600;
        private const int MaxNewTokensGlobalPerMinute = 5000;

        private readonly ConcurrentDictionary<string, Entry> _tokens = new(StringComparer.Ordinal);
        private readonly Dictionary<GrantScope, ScopedToken> _scopeTokens = new();
        // Only writers touch the two secondary indexes, under _mintGate.
        private readonly SortedSet<(DateTime Expires, string Key)> _expiry = new(
            Comparer<(DateTime Expires, string Key)>.Create((a, b) => a.Expires != b.Expires
                ? a.Expires.CompareTo(b.Expires) : string.CompareOrdinal(a.Key, b.Key)));
        private readonly object _mintGate = new();
        private readonly Dictionary<string, int> _friendMintCounts = new(StringComparer.OrdinalIgnoreCase);
        private DateTime _mintWindowUtc = DateTime.MinValue;
        private int _globalMintCount;
        private readonly string? _storePath;
        private readonly Timer? _saveTimer;
        private readonly object _saveGate = new();
        private int _saveScheduled;

        /// <summary>
        /// Initializes a new instance of the <see cref="FederationPlaybackTokenService"/> class
        /// that keeps its tokens in the plugin's data folder (none in tests).
        /// </summary>
        public FederationPlaybackTokenService()
            : this(DefaultStorePath())
        {
        }

        internal FederationPlaybackTokenService(string? storePath)
        {
            _storePath = storePath;
            if (storePath != null)
            {
                Load(storePath);
                _saveTimer = new Timer(_ => Save(), null, Timeout.Infinite, Timeout.Infinite);
            }
        }
        private readonly object _downloadGate = new();
        private readonly Dictionary<string, Dictionary<string, DateTime>> _ordinaryDownloads = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Mints a fresh token scoped to a single remote item id and the friend
        /// relationship it was minted through, valid for 24 hours. Binding the
        /// friendship id means the token dies with the relationship: previously an
        /// item token minted just before an unfriend kept working for up to 24
        /// hours afterwards, because nothing at stream time ever re-resolved which
        /// friend the minting call came from.
        /// </summary>
        /// <param name="remoteItemId">
        /// The remote item id this token authorizes streaming for. Compared against
        /// the same string format the caller uses everywhere else (e.g. <c>src.RemoteItemId:N</c>)
        /// so it is stored and matched consistently.
        /// </param>
        /// <param name="federationId">
        /// The calling friend's persistent federation id (<see cref="Configuration.RemoteServer.FederationId"/>),
        /// used to re-resolve which friend this token belongs to at stream time.
        /// </param>
        /// <returns>The newly minted token.</returns>
        public string Issue(string remoteItemId, string federationId)
            => Issue(remoteItemId, federationId, FederationTokenPurpose.Playback, null);

        public string Issue(
            string remoteItemId,
            string federationId,
            FederationTokenPurpose purpose,
            string? remoteUserId = null)
        {
            if (!TryIssue(remoteItemId, federationId, purpose, remoteUserId, out var token, out _))
            {
                throw new InvalidOperationException("The playback-token mint limit was reached.");
            }

            return token!;
        }

        public bool TryIssue(
            string remoteItemId,
            string federationId,
            FederationTokenPurpose purpose,
            string? remoteUserId,
            out string? token,
            out TimeSpan retryAfter,
            string? linkedScope = null)
            => TryIssueWithExpiry(remoteItemId, federationId, purpose, remoteUserId, out token, out retryAfter, out _, linkedScope);

        internal TimeProvider GrantClock { get; set; } = TimeProvider.System;

        internal bool TryIssueWithExpiry(string remoteItemId, string federationId, FederationTokenPurpose purpose,
            string? remoteUserId, out string? token, out TimeSpan retryAfter, out DateTime expiresUtc, string? linkedScope = null)
        {
            expiresUtc = default;
            token = null;
            retryAfter = TimeSpan.Zero;
            var pairing = FriendPrivacyPolicy.Pairing(federationId);
            var scope = new GrantScope(pairing, federationId, remoteItemId, purpose, remoteUserId ?? string.Empty, linkedScope);
            lock (_mintGate)
            {
                var now = GrantClock.GetUtcNow().UtcDateTime;
                RetireExpired(now);
                if (_scopeTokens.TryGetValue(scope, out var existing)
                    && existing.ExpiresUtc > now
                    // Start new plays with a fresh grant inside the receiver's
                    // five-minute renewal window. Existing URLs keep their own
                    // expiry and cannot remove the replacement scope on expiry.
                    && (purpose != FederationTokenPurpose.Playback || existing.ExpiresUtc - now > TimeSpan.FromMinutes(5))
                    && _tokens.ContainsKey(existing.Key))
                {
                    token = existing.Token;
                    expiresUtc = existing.ExpiresUtc;
                    return true;
                }

                if (now - _mintWindowUtc >= TimeSpan.FromMinutes(1))
                {
                    _mintWindowUtc = now;
                    _globalMintCount = 0;
                    _friendMintCounts.Clear();
                }

                _friendMintCounts.TryGetValue(federationId, out var friendCount);
                if (friendCount >= MaxNewTokensPerFriendPerMinute || _globalMintCount >= MaxNewTokensGlobalPerMinute)
                {
                    retryAfter = _mintWindowUtc + TimeSpan.FromMinutes(1) - now;
                    return false;
                }

                token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
                var key = Key(token);
                var expires = now + GetLifetime(purpose, !string.IsNullOrWhiteSpace(remoteUserId));
                // Make room before inserting so a short-lived download cannot
                // immediately evict itself and return an unusable grant.
                if (_expiry.Count >= MaxStoredTokens) Retire(_expiry.Min.Key);
                _tokens[key] = new Entry(remoteItemId, federationId, purpose, remoteUserId, expires, linkedScope, pairing, scope);
                expiresUtc = expires;
                _expiry.Add((expires, key));
                _scopeTokens[scope] = new ScopedToken(key, token, expires);
                _friendMintCounts[federationId] = friendCount + 1;
                _globalMintCount++;
            }

            ScheduleSave();
            return true;
        }

        /// <summary>
        /// Applies the source-owned safety limit for friends that have ordinary
        /// downloads enabled but not bulk downloads. The caller cannot evade it
        /// by splitting a library pull into repeated one-item requests: only
        /// three distinct items per rolling hour are authorized until the source
        /// admin explicitly enables bulk access. Re-authorizing the same item is
        /// allowed so an interrupted transfer can retry.
        /// </summary>
        public bool TryReserveOrdinaryDownload(
            string federationId,
            string remoteItemId,
            out TimeSpan retryAfter)
            => TryReserve(federationId, remoteItemId, OrdinaryDownloadLimit, out retryAfter);

        /// <summary>
        /// The allowance for one viewer on a friend's server saving titles to
        /// their own device, when the friend has ordinary but not bulk
        /// downloads: <see cref="ViewerDownloadLimit"/> distinct items per
        /// viewer per rolling hour, and <see cref="ViewerDownloadFriendLimit"/>
        /// across all of that friend's viewers. Re-authorizing an item already
        /// counted (a resumed transfer) is always allowed.
        /// </summary>
        public bool TryReserveViewerDownload(
            string federationId,
            string remoteUserId,
            string remoteItemId,
            out TimeSpan retryAfter)
        {
            lock (_downloadGate)
            {
                var viewerBucket = federationId + "|viewer|" + remoteUserId.Trim().ToLowerInvariant();
                var friendBucket = federationId + "|viewers";
                var itemKey = remoteUserId.Trim().ToLowerInvariant() + "|" + remoteItemId;
                if (!TryReserve(viewerBucket, remoteItemId, ViewerDownloadLimit, out retryAfter, commit: false)
                    || !TryReserve(friendBucket, itemKey, ViewerDownloadFriendLimit, out retryAfter, commit: false))
                {
                    return false;
                }

                TryReserve(viewerBucket, remoteItemId, ViewerDownloadLimit, out _);
                TryReserve(friendBucket, itemKey, ViewerDownloadFriendLimit, out _);
                retryAfter = TimeSpan.Zero;
                return true;
            }
        }

        private bool TryReserve(string bucket, string remoteItemId, int limit, out TimeSpan retryAfter, bool commit = true)
        {
            var now = DateTime.UtcNow;
            lock (_downloadGate)
            {
                if (!_ordinaryDownloads.TryGetValue(bucket, out var reservations))
                {
                    reservations = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
                    _ordinaryDownloads[bucket] = reservations;
                }

                foreach (var expired in reservations
                    .Where(pair => now - pair.Value >= OrdinaryDownloadWindow)
                    .Select(pair => pair.Key)
                    .ToList())
                {
                    reservations.Remove(expired);
                }

                if (reservations.ContainsKey(remoteItemId))
                {
                    retryAfter = TimeSpan.Zero;
                    return true;
                }

                if (reservations.Count >= limit)
                {
                    var oldest = reservations.Values.Min();
                    retryAfter = (oldest + OrdinaryDownloadWindow) - now;
                    return false;
                }

                if (commit)
                {
                    reservations[remoteItemId] = now;
                }

                retryAfter = TimeSpan.Zero;
                return true;
            }
        }

        public static TimeSpan GetLifetime(FederationTokenPurpose purpose)
            => GetLifetime(purpose, viewerBound: false);

        /// <summary>
        /// Token lifetime by purpose. An ordinary Download token minted for a
        /// named viewer (a device download) lives long enough for the app to
        /// resume an interrupted transfer; a server copy keeps the short life.
        /// </summary>
        public static TimeSpan GetLifetime(FederationTokenPurpose purpose, bool viewerBound)
            => purpose switch
            {
                FederationTokenPurpose.Download when viewerBound => ViewerDownloadTokenLifetime,
                FederationTokenPurpose.Download or FederationTokenPurpose.BulkDownload => DownloadTokenLifetime,
                _ => PlaybackTokenLifetime
            };

        /// <summary>
        /// DirectStream video/audio (and <c>download=true</c> file transfers).
        /// Image tokens are deliberately excluded so a poster URL cannot fetch
        /// the full media file.
        /// </summary>
        internal static bool AllowsDirectStream(FederationTokenPurpose purpose, bool download)
        {
            if (download)
            {
                return purpose == FederationTokenPurpose.Download || purpose == FederationTokenPurpose.BulkDownload;
            }

            return purpose == FederationTokenPurpose.Playback;
        }

        /// <summary>
        /// DirectImage / Peer/Images. Playback tokens are rejected so an
        /// <c>&lt;img&gt;</c> URL never reuses a capability that DirectStream
        /// would honor for the whole file.
        /// </summary>
        internal static bool AllowsDirectImage(FederationTokenPurpose purpose)
            => purpose == FederationTokenPurpose.Image;

        /// <summary>
        /// Validates a token against the remote item id it is being used for. True
        /// only when the token exists, has not expired, and was minted for exactly
        /// this item (case-insensitive, matching the hex-string convention item ids
        /// use elsewhere in this codebase). The minting friendship id is returned
        /// via <paramref name="federationId"/> - callers must additionally check
        /// that the friendship still exists (see the controller's
        /// <c>IsStreamTokenAuthorized</c>) so an unfriend revokes outstanding
        /// tokens immediately rather than at expiry.
        /// </summary>
        public bool TryValidate(string? token, string? remoteItemId, out string? federationId)
            => TryValidate(token, remoteItemId, out federationId, out _);

        public bool TryValidate(
            string? token,
            string? remoteItemId,
            out string? federationId,
            out FederationTokenPurpose purpose)
            => TryValidate(token, remoteItemId, out federationId, out purpose, out _);

        public bool TryValidate(
            string? token,
            string? remoteItemId,
            out string? federationId,
            out FederationTokenPurpose purpose,
            out string? remoteUserId)
            => TryReadScope(token, remoteItemId, out federationId, out purpose, out remoteUserId, out var linkedScope) && linkedScope == null;

        // A linked grant must never open the native gateway. Its caller must
        // check the current link and exact source before serving any bytes.
        internal bool TryReadScope(string? token, string? remoteItemId, out string? federationId,
            out FederationTokenPurpose purpose, out string? remoteUserId, out string? linkedScope)
        {
            linkedScope = null;
            federationId = null;
            purpose = FederationTokenPurpose.Playback;
            remoteUserId = null;

            if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(remoteItemId))
            {
                return false;
            }

            var key = Key(token);
            if (!_tokens.TryGetValue(key, out var entry))
            {
                return false;
            }

            if (entry.ExpiresUtc <= GrantClock.GetUtcNow().UtcDateTime || entry.Pairing != FriendPrivacyPolicy.Pairing(entry.FederationId))
            {
                lock (_mintGate) Retire(key);
                return false;
            }

            linkedScope = entry.LinkedScope;
            federationId = entry.FederationId;
            purpose = entry.Purpose;
            remoteUserId = entry.RemoteUserId;
            return string.Equals(entry.RemoteItemId, remoteItemId, StringComparison.OrdinalIgnoreCase);
        }

        private void RetireExpired(DateTime now)
        {
            while (_expiry.Count != 0 && _expiry.Min.Expires <= now) Retire(_expiry.Min.Key);
        }

        private void Retire(string key)
        {
            if (!_tokens.TryRemove(key, out var entry)) return;
            _expiry.Remove((entry.ExpiresUtc, key));
            if (entry.Scope is GrantScope scope && _scopeTokens.TryGetValue(scope, out var cached) && cached.Key == key)
                _scopeTokens.Remove(scope);
        }

        private static string Key(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

        private static string? DefaultStorePath()
        {
            var dir = Plugin.Instance?.DataFolderPath;
            return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, "federation-playback-tokens.json");
        }

        private void ScheduleSave()
        {
            if (_saveTimer != null && Interlocked.Exchange(ref _saveScheduled, 1) == 0)
            {
                _saveTimer.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
            }
        }

        private void Load(string path)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return;
                }

                var now = DateTime.UtcNow;
                var stored = JsonSerializer.Deserialize<List<StoredToken>>(File.ReadAllText(path)) ?? new List<StoredToken>();
                foreach (var t in stored.Where(t => !string.IsNullOrEmpty(t.Key) && t.ExpiresUtc > now)
                    .OrderByDescending(t => t.ExpiresUtc))
                {
                    var expires = DateTime.SpecifyKind(t.ExpiresUtc, DateTimeKind.Utc);
                    if (_tokens.TryAdd(t.Key, new Entry(t.RemoteItemId, t.FederationId, t.Purpose, t.RemoteUserId, expires, t.LinkedScope, t.Pairing, null)))
                        _expiry.Add((expires, t.Key));
                    if (_expiry.Count >= MaxStoredTokens) break;
                }
            }
            catch (Exception)
            {
                // A damaged file only means friends mint new tokens, as after
                // any expiry; never a reason to fail startup.
            }
        }

        /// <summary>Flushes a token minted just before shutdown.</summary>
        public void Dispose()
        {
            _saveTimer?.Dispose();
            if (Volatile.Read(ref _saveScheduled) != 0)
            {
                Save();
            }

            GC.SuppressFinalize(this);
        }

        /// <summary>Writes the outstanding tokens' hashes; internal for tests.</summary>
        internal void Save()
        {
            lock (_saveGate)
            {
                Interlocked.Exchange(ref _saveScheduled, 0);
                if (_storePath == null)
                {
                    return;
                }

                try
                {
                    lock (_mintGate) RetireExpired(GrantClock.GetUtcNow().UtcDateTime);
                    var list = _tokens
                        .Select(kv => new StoredToken
                        {
                            Key = kv.Key,
                            RemoteItemId = kv.Value.RemoteItemId,
                            FederationId = kv.Value.FederationId,
                            Purpose = kv.Value.Purpose,
                            RemoteUserId = kv.Value.RemoteUserId,
                            LinkedScope = kv.Value.LinkedScope,
                            Pairing = kv.Value.Pairing,
                            ExpiresUtc = kv.Value.ExpiresUtc
                        })
                        .ToList();
                    PrivateState.Save(_storePath, list);
                }
                catch (Exception)
                {
                    // Best effort, see Load.
                }
            }
        }

        private sealed class StoredToken
        {
            public string Key { get; set; } = string.Empty;

            public string RemoteItemId { get; set; } = string.Empty;

            public string FederationId { get; set; } = string.Empty;

            public FederationTokenPurpose Purpose { get; set; }

            public string? RemoteUserId { get; set; }

            public string? LinkedScope { get; set; }

            public string? Pairing { get; set; }

            public DateTime ExpiresUtc { get; set; }
        }

        private sealed record GrantScope(string? Pairing, string Friend, string Item, FederationTokenPurpose Purpose, string Viewer, string? Link);

        private readonly record struct ScopedToken(string Key, string Token, DateTime ExpiresUtc);

        private readonly record struct Entry(
            string RemoteItemId,
            string FederationId,
            FederationTokenPurpose Purpose,
            string? RemoteUserId,
            DateTime ExpiresUtc,
            string? LinkedScope,
            string? Pairing,
            GrantScope? Scope);
    }
}
