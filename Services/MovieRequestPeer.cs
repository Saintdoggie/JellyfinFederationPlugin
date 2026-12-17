using System;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;

namespace Jellyfin.Plugin.Federation.Services;

// FederationTokenAuth authenticates the connection. Prove possession of the *other*
// direction too: the normal outbound federation key can be lent to a linked server.
// Different domains prevent reflecting a reply as a request. We sign typed values,
// not the host's JSON casing, GUID formatting or optional null fields.
public sealed record MovieRequestMessage(Guid Sender, Guid Recipient, Guid Nonce, string Operation, Guid Viewer,
    Guid Grant = default, Guid Id = default, MovieTitle? Film = null, long Sent = 0, string? Proof = null)
{
    internal MovieRequestMessage Sign(string key)
    {
        var packet = this with { Sent = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Proof = null };
        return packet with { Proof = MovieRequestPeer.Mac(key, "request", packet) };
    }

    internal bool Valid(MovieFriend pair)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return Sender == pair.Remote && Recipient == pair.Local && Viewer != Guid.Empty && Nonce != Guid.Empty
            && Sent >= now - 120 && Sent <= now + 120 && Proof?.Length == 64
            && FederationTokenAuth.FixedTimeEquals(Proof, MovieRequestPeer.Mac(pair.Server.ApiKey, "request", this with { Proof = null }));
    }
}

public sealed record MovieRequestReply(Guid Nonce, Guid Grant, string State, string? Proof = null)
{
    internal MovieRequestReply Sign(string key) => this with { Proof = MovieRequestPeer.Mac(key, "reply", this with { Proof = null }) };
}

// A policy belongs to this exact pairing; a reused config row or new address
// cannot silently inherit it. The binding is private, never an API identifier.
internal sealed record MovieFriend(RemoteServer Server, Guid Local, Guid Remote, string Binding)
{
    internal static MovieFriend? Get(string id)
    {
        var config = Plugin.Instance?.Configuration;
        var server = config?.RemoteServers?.SingleOrDefault(s => s.Id == id);
        if (server is not { Enabled: true, Kind: ServerKind.Jellyfin, IsThroughLink: false }
            || !FriendPrivacyPolicy.Active(server)
            || LinkCatalog.IsHiddenLinkedSource(server) || !Guid.TryParse(config!.LocalFederationId, out var local)
            || !Guid.TryParse(server.FederationId, out var remote) || local == Guid.Empty || remote == Guid.Empty || remote == local
            || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(server.ApiKey) || string.IsNullOrWhiteSpace(server.IssuedApiKey)
            || server.ApiKey == server.IssuedApiKey || !Uri.TryCreate(server.Url, UriKind.Absolute, out var url)
            || url.Scheme is not ("http" or "https") || url.UserInfo.Length + url.Query.Length + url.Fragment.Length != 0
            || server.Paired != FederationHttp.IsPairUrl(server.Url)) return null;
        if (server.Paired && (!server.PairSafetyConfirmed || !server.PairPeerConfirmed
            || !ulong.TryParse(server.PairingId, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out var pairing) || server.Url != FederationHttp.PairUrl(pairing))) return null;
        var binding = MovieRequestPeer.Mac(server.IssuedApiKey, "pair",
            new { id, local, remote, server.ApiKey, server.Url, server.PairingId, server.PairPeerFingerprint });
        return new(server, local, remote, binding);
    }

    internal bool Current => Get(Server.Id)?.Binding == Binding;
    internal bool CanSend(Guid user) => Get(Server.Id) is { } now && now.Binding == Binding
        && RemoteAccessControlService.FindRule(now.Server, user)?.Mode != RemoteUserAccessMode.Blocked;
    internal bool CanReceive(Guid user) => Get(Server.Id) is { } now && now.Binding == Binding
        && FriendPrivacyPolicy.HasScope(now.Server)
        && now.Server.RemoteUserAccessRules?.Any(r => Guid.TryParse(r.RemoteUserId, out var id) && id == user && r.Mode == RemoteUserAccessMode.Blocked) != true;
}

public sealed class MovieRequestPeer
{
    private sealed class PeerGuidConverter : JsonConverter<Guid>
    {
        public override Guid Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            => Guid.TryParse(reader.GetString(), out var id) ? id : throw new JsonException();
        public override void Write(Utf8JsonWriter writer, Guid value, JsonSerializerOptions options) => writer.WriteStringValue(value);
    }

    private static readonly JsonSerializerOptions ReplyOptions = new(JsonSerializerDefaults.Web) { Converters = { new PeerGuidConverter() } };
    private static readonly HttpClient Client = new(FederationHttp.Handler(useCookies: false));
    private readonly HttpClient _client;
    public MovieRequestPeer() : this(Client) { }
    internal MovieRequestPeer(HttpClient client) => _client = client;

    internal async Task<MovieRequestReply> AskAsync(MovieFriend friend, Guid viewer, string operation, CancellationToken ct,
        Guid grant = default, Guid id = default, MovieTitle? film = null)
    {
        if (!friend.CanSend(viewer)) throw new MovieRequestFailure(403);
        var server = friend.Server;
        var message = new MovieRequestMessage(friend.Local, friend.Remote, Guid.NewGuid(), operation, viewer, grant, id, film)
            .Sign(server.IssuedApiKey);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,
                RemoteServerClientFactory.EffectiveUrl(server) + "/Plugins/Federation/Peer/MovieRequests")
            {
                Content = new StringContent(JsonSerializer.Serialize(message), Encoding.UTF8, "application/json")
            };
            request.Headers.Add(FederationTokenAuth.Header, server.ApiKey);
            if (!friend.CanSend(viewer)) throw new MovieRequestFailure(403);
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new MovieRequestFailure((int)response.StatusCode switch { 401 or 403 => 403, 404 => 404, 409 => 409, 429 => 429, _ => 503 });
            var bytes = await HttpContentReader.ReadBytesAsync(response.Content, 2048, timeout.Token).ConfigureAwait(false);
            var reply = JsonSerializer.Deserialize<MovieRequestReply>(bytes, ReplyOptions);
            if (reply == null || reply.Nonce != message.Nonce || reply.Proof?.Length != 64
                || !FederationTokenAuth.FixedTimeEquals(reply.Proof, reply.Sign(server.IssuedApiKey).Proof!)) throw new MovieRequestFailure(503);
            if (!friend.CanSend(viewer)) throw new MovieRequestFailure(403);
            return reply;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (MovieRequestFailure) { throw; }
        catch (Exception) { throw new MovieRequestFailure(503); }
    }

    internal static string Mac(string key, string purpose, object data) => Convert.ToHexString(HMACSHA256.HashData(
        Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes("movie-requests/v1/" + purpose + ":" + JsonSerializer.Serialize(data))));
}
