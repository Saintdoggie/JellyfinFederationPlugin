using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Federation.Services;

// One request at a time, no unbounded queue. A restart derives work from approved
// scopes and the actual files. A denial, busy player or interrupted window never
// turns into a normal download or a request to a different source.
public sealed class LibraryBackupService : BackgroundService
{
    private readonly BackupPolicies _policies;
    private readonly BackupCatalog _catalog;
    private readonly BackupStorage _storage;
    private readonly Func<bool> _busy;
    private readonly Func<DateTime> _now;
    private readonly Func<HttpClient> _client;
    private sealed record Cursor(int Offset, DateTime Next, string Status);
    // Jellyfin's API emits compact GUIDs; plain System.Text.Json emits dashed
    // ones. Decode only these two wire forms, then compare the exact item.
    private sealed record WireManifest(string ItemId, string Identity, string Digest, long Length);
    private readonly ConcurrentDictionary<Guid, Cursor> _states = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal LibraryBackupService(BackupPolicies policies, BackupCatalog catalog, BackupStorage storage, Func<bool> busy,
        Func<DateTime>? now = null, Func<HttpClient>? client = null)
    {
        _policies = policies; _catalog = catalog; _storage = storage; _busy = busy;
        _now = now ?? (() => DateTime.UtcNow);
        _client = client ?? (() => new HttpClient(FederationHttp.Handler(useCookies: false)) { Timeout = TimeSpan.FromMinutes(12) });
    }

    internal string Status(BackupGrant? grant) => grant?.Options.Pull != true ? "off"
        : !grant.Options.InWindow(_now().Hour) ? "scheduled" : _busy() ? "playback"
        : _states.TryGetValue(grant.Revision, out var state) ? state.Status : "waiting";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try { await TickAsync(stoppingToken).ConfigureAwait(false); }
            catch (Exception) { /* A damaged or unavailable store must not stop Jellyfin or enable copies. */ }
        }
    }

    internal async Task TickAsync(CancellationToken ct)
    {
        var grants = _policies.Current();
        foreach (var key in _states.Keys.Where(k => !grants.Any(g => g.Revision == k))) _states.TryRemove(key, out _);
        foreach (var grant in grants)
        {
            ct.ThrowIfCancellationRequested();
            if (!grant.Options.Pull || !grant.Options.InWindow(_now().Hour) || _busy()) continue;
            var cursor = _states.GetOrAdd(grant.Revision, new Cursor(0, DateTime.MinValue, "waiting"));
            if (cursor.Next > _now()) continue;
            int offset = cursor.Offset;
            void Finish(string state, int delayMinutes = 0) => _states[grant.Revision] = new(offset, _now().AddMinutes(delayMinutes), state);
            try
            {
                var peer = BackupPolicies.Peer(grant.ServerId);
                if (peer == null || _policies.For(peer) != grant || !_catalog.CanPull(peer, grant.Admin)) { Finish("denied", 5); continue; }
                var files = BackupStorage.Files();
                var page = _catalog.Page(peer, grant.Admin, grant.Options.Selections, offset);
                var row = page.FirstOrDefault(c => !c.Duplicate && !BackupStorage.Complete(files, c));
                if (row == null)
                {
                    offset = page.Length == BackupCatalog.PageSize ? offset + page.Length : 0;
                    Finish("checked", offset == 0 ? 5 : 0);
                    continue;
                }
                var receiver = Plugin.Instance!.Configuration.LocalFederationId;
                bool Current(bool copies) => !ct.IsCancellationRequested && !_busy() && grant.Options.InWindow(_now().Hour)
                    && Plugin.Instance!.Configuration.LocalFederationId == receiver && _policies.For(peer) == grant
                    && _catalog.Current(peer, grant.Admin, row, copies);
                Finish("checking");
                using var client = _client();
                client.BaseAddress = BackupProof.BaseAddress(peer);
                client.DefaultRequestHeaders.Add(FederationTokenAuth.Header, peer.ApiKey);
                using var remote = new RemoteServerClient(peer, NullLogger.Instance, client);
                using var signer = BackupIdentity.Open();
                string? permit = null;
                string? challenge = null;
                static string? NextChallenge(HttpResponseMessage reply) =>
                    reply.Headers.TryGetValues(BackupProof.ChallengeHeader, out var values)
                        && values.Take(2).ToArray() is [var value] && BackupPolicies.IsHash(value) ? value : null;
                long length = 0;
                async Task<BackupReply> Fetch(BackupRequest request, CancellationToken cancel)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    timeout.CancelAfter(TimeSpan.FromMinutes(request.Digest == null || request.Offset == length ? 12 : 1));
                    var token = timeout.Token;
                    var renew = permit != null;
                    while (Current(false))
                    {
                        if (permit == null)
                        {
                            (permit, _) = await remote.RequestDownloadTokenAsync(row.ItemId.ToString("N"), true, token, true, grant.Admin).ConfigureAwait(false);
                            if (permit is not { Length: 48 } || !permit.All(char.IsAsciiHexDigit)) return new(403);
                            if (!Current(false)) return new(403);
                        }
                        // Bootstrap once per permit; successful reads carry the next one-use challenge.
                        if (challenge == null)
                        {
                            using var head = new HttpRequestMessage(HttpMethod.Head, BackupProof.Route);
                            using var reply = await client.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                            if (reply.StatusCode != HttpStatusCode.NoContent || (challenge = NextChallenge(reply)) == null
                                || !Current(false)) return new(403);
                        }
                        using var message = new HttpRequestMessage(HttpMethod.Post, BackupProof.Route)
                        {
                            Content = new StringContent(JsonSerializer.Serialize(request), Encoding.UTF8, "application/json")
                        };
                        message.Headers.Add(BackupSource.PermitHeader, permit);
                        var proof = BackupProof.Sign(peer.IssuedApiKey, peer.ApiKey,
                            receiver, peer.FederationId, challenge, permit, request);
                        message.Headers.Add(BackupProof.ProofHeader, proof);
                        message.Headers.Add(BackupIdentity.SignatureHeader, BackupIdentity.Sign(signer, proof));
                        challenge = null;
                        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                        if (!Current(false)) return new(403);
                        if (response.StatusCode == HttpStatusCode.Forbidden && renew)
                        {
                            // An owner permit expires after 15 minutes. Refresh once through the
                            // normal bulk gate, then retry exactly this block or final check.
                            renew = false; permit = null; continue;
                        }
                        if (!response.IsSuccessStatusCode) return new((int)response.StatusCode);
                        if ((challenge = NextChallenge(response)) == null) return new(403);
                        if (request.Digest == null || request.Offset == length)
                        {
                            if (response.StatusCode != HttpStatusCode.OK) return new(409);
                            var body = await HttpContentReader.ReadBytesAsync(response.Content, HttpContentReader.ControlJsonLimit, token).ConfigureAwait(false);
                            var manifest = JsonSerializer.Deserialize<WireManifest>(body, Json);
                            if (manifest == null || !BackupGuidConverter.TryParse(manifest.ItemId, out var id) || id != request.ItemId) return new(409);
                            length = manifest.Length;
                            return new(200, new BackupManifest(id, manifest.Identity, manifest.Digest, length));
                        }
                        Finish("copying");
                        var count = (int)Math.Min(length - request.Offset, BackupSource.BlockSize - request.Offset % BackupSource.BlockSize);
                        var range = response.Content.Headers.ContentRange;
                        if (response.StatusCode != HttpStatusCode.PartialContent || range?.Unit != "bytes" || range.From != request.Offset
                            || range.To != request.Offset + count - 1 || range.Length != length || response.Content.Headers.ContentLength != count
                            || response.Headers.ETag?.ToString() != "\"" + request.Digest + "\"" || response.Content.Headers.ContentEncoding.Count != 0) return new(409);
                        var bytes = await HttpContentReader.ReadBytesAsync(response.Content, count, token).ConfigureAwait(false);
                        return new(206, new(request.ItemId, request.Identity, request.Digest, length), bytes);
                    }
                    return new(403);
                }
                var result = await FederationDownloadService.CopyReplicaAsync(_storage, grant, row, Fetch, Current, ct).ConfigureAwait(false);
                if (result == "limited")
                {
                    // The owner may have started playback between the manifest
                    // and a data block. Keep the cursor, let its buffered stream
                    // window expire, then reauthorize and verify the same prefix.
                    // The periodic scheduler is the only retry path.
                    _states[grant.Revision] = new(offset, _now() + FriendDataLimits.ActiveWindow + TimeSpan.FromSeconds(1), result);
                    continue;
                }
                if (result is not ("paused" or "retry" or "busy")) offset += Array.IndexOf(page, row) + 1;
                if (page.Length < BackupCatalog.PageSize && offset >= cursor.Offset + page.Length) offset = 0;
                Finish(result, result == "complete" ? 0 : 5);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { Finish("retry", 5); }
        }
    }
}
