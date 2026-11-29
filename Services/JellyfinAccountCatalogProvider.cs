using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Model.Dto;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>A one-way connection using an explicitly supplied ordinary Jellyfin account.</summary>
public sealed class JellyfinAccountCatalogProvider : IExternalCatalogProvider
{
    private static readonly HttpClient Http = new(FederationHttp.Handler()) { Timeout = TimeSpan.FromSeconds(25) };
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, Converters = { new JsonStringEnumConverter(), new JellyfinGuidConverter() } };
    private readonly HttpClient _http;
    public JellyfinAccountCatalogProvider() : this(Http) { }
    internal JellyfinAccountCatalogProvider(HttpClient http) => _http = http;
    public ServerKind Kind => ServerKind.JellyfinAccount;

    private static bool ValidToken(string? token) => token is { Length: > 0 and <= 128 }
        && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal static bool ValidAddress(string? url) => ConfigValidator.IsValidServerUrl(url)
        && (new Uri(url!).Scheme == Uri.UriSchemeHttps || ConfigValidator.IsPrivateOrLoopbackHost(url));

    internal async Task<RemoteServer?> LoginAsync(string url, string username, string password, CancellationToken ct)
    {
        if (!ValidAddress(url) || string.IsNullOrWhiteSpace(username)) return null;
        var server = new RemoteServer { Kind = Kind, Url = url.TrimEnd('/'), Name = "Jellyfin account", StreamingMode = StreamingMode.Proxy,
            Priority = int.MaxValue, ShareAllLibraries = false, AllowDownloads = false, AllowBulkDownloads = false,
            PeerAllowsDownloads = false, AllowRemoteTranscode = false };
        using var request = Request(server, HttpMethod.Post, "/Users/AuthenticateByName");
        request.Content = JsonContent.Create(new { Username = username, Pw = password });
        var auth = await ReadAsync<LoginResult>(request, ct).ConfigureAwait(false);
        if (auth?.User is not { Id: var id, Policy: { IsAdministrator: false, EnableMediaPlayback: true } } || id == Guid.Empty || !ValidToken(auth.AccessToken)) return null;
        server.UserId = id.ToString("N");
        server.ApiKey = auth.AccessToken;
        var name = await TestConnectionAsync(server, ct).ConfigureAwait(false);
        if (name == null) return null;
        server.Name = name;
        return server;
    }

    public async Task<string?> TestConnectionAsync(RemoteServer server, CancellationToken ct)
    {
        var user = await GetAsync<AccountUser>(server, "/Users/Me", ct).ConfigureAwait(false);
        if (user?.Policy is not { IsAdministrator: false, EnableMediaPlayback: true } || !Guid.TryParse(server.UserId, out var id) || user.Id != id) return null;
        var info = await GetAsync<PublicInfo>(server, "/System/Info/Public", ct).ConfigureAwait(false);
        return info?.ServerName ?? "Jellyfin account";
    }

    internal async Task<IReadOnlyList<ExternalLibrary>?> TryGetLibrariesAsync(RemoteServer server, CancellationToken ct, bool all = false)
    {
        var page = await GetAsync<ItemPage>(server, $"/Users/{server.UserId}/Views", ct).ConfigureAwait(false);
        if (page?.Items == null) return null;
        return page.Items.Where(i => i.Id != Guid.Empty && i.CollectionType?.ToString().ToLowerInvariant() is "movies" or "tvshows")
            .Select(i => new ExternalLibrary(i.Id.ToString("N"), i.Name ?? "Library", i.CollectionType?.ToString().ToLowerInvariant() == "movies" ? "Movie" : "Series"))
            .Where(l => all || Allowed(server, l.Id)).ToArray();
    }

    public async Task<IReadOnlyList<ExternalLibrary>> GetAllLibrariesAsync(RemoteServer server, CancellationToken ct)
        => await TryGetLibrariesAsync(server, ct, all: true).ConfigureAwait(false) ?? Array.Empty<ExternalLibrary>();

    public async Task<IReadOnlyList<ExternalLibrary>> GetLibrariesAsync(RemoteServer server, CancellationToken ct)
        => await TryGetLibrariesAsync(server, ct).ConfigureAwait(false) ?? Array.Empty<ExternalLibrary>();

    private static bool Allowed(RemoteServer server, string libraryId) => server.AllowedExternalLibraryIds == null || server.AllowedExternalLibraryIds.Contains(libraryId, StringComparer.OrdinalIgnoreCase);

    public Task<IReadOnlyList<ExternalItem>?> GetItemsAsync(RemoteServer server, string libraryId, CancellationToken ct)
        => Allowed(server, libraryId) ? GetAllItemsAsync(server, libraryId, ct) : Task.FromResult<IReadOnlyList<ExternalItem>?>(null);

    public async Task<IReadOnlyList<ExternalItem>?> GetAllItemsAsync(RemoteServer server, string libraryId, CancellationToken ct)
    {
        if (!Guid.TryParse(libraryId, out var parent)) return null;
        var items = new List<ExternalItem>();
        var seen = new HashSet<Guid>();
        const int size = 200;
        for (var start = 0; start < 1_000_000; start += size)
        {
            var page = await GetAsync<ItemPage>(server, $"/Items?UserId={server.UserId}&ParentId={parent:N}&Recursive=true&IncludeItemTypes=Movie,Series,Season,Episode&Fields=Overview,ProviderIds,People,Genres,Studios,Tags,MediaSources,MediaStreams,DateCreated,ParentId&SortBy=SortName&StartIndex={start}&Limit={size}", ct).ConfigureAwait(false);
            if (page?.Items == null || page.TotalRecordCount == null || page.Items.Length > size) return null;
            foreach (var item in page.Items)
            {
                if (item.Id == Guid.Empty || !seen.Add(item.Id)) return null;
                item.Path = null;
                item.MediaSources = item.MediaSources?.Select(SafeSource).ToArray();
                foreach (var stream in item.MediaStreams ?? Array.Empty<MediaBrowser.Model.Entities.MediaStream>()) FederationLibraryManager.RedactStreamPath(stream);
                items.Add(new ExternalItem(item, item.Id.ToString("N")));
            }
            if (start + page.Items.Length >= page.TotalRecordCount)
                return items.OrderBy(i => i.Dto.Type == BaseItemKind.Series ? 0 : i.Dto.Type == BaseItemKind.Season ? 1 : 2).ToArray();
            if (page.Items.Length != size) return null;
        }
        return null;
    }

    private static MediaSourceInfo SafeSource(MediaSourceInfo source) => new()
    {
        Container = source.Container, Size = source.Size, Bitrate = source.Bitrate, RunTimeTicks = source.RunTimeTicks,
        MediaStreams = source.MediaStreams?.Select(stream => { FederationLibraryManager.RedactStreamPath(stream); return stream; }).ToList()
    };

    public async Task<string?> ResolveStreamUrlAsync(RemoteServer server, string nativeId, CancellationToken ct)
    {
        if (!Guid.TryParse(nativeId, out var id) || await GetMediaSourceAsync(server, nativeId, ct).ConfigureAwait(false) == null) return null;
        return $"{server.Url.TrimEnd('/')}/Videos/{id:N}/stream?Static=true&UserId={server.UserId}&api_key={Uri.EscapeDataString(server.ApiKey)}";
    }

    public async Task<MediaSourceInfo?> GetMediaSourceAsync(RemoteServer server, string nativeId, CancellationToken ct)
    {
        if (!Guid.TryParse(nativeId, out var id)) return null;
        var info = await GetAsync<PlaybackInfoResponse>(server, $"/Items/{id:N}/PlaybackInfo?UserId={server.UserId}", ct).ConfigureAwait(false);
        var source = info?.MediaSources?.FirstOrDefault(s => s.SupportsDirectPlay || s.SupportsDirectStream);
        return source == null ? null : SafeSource(source);
    }

    public async Task<ExternalImageSet?> GetImagesAsync(RemoteServer server, string nativeId, CancellationToken ct)
    {
        if (!Guid.TryParse(nativeId, out var id)) return null;
        var item = await GetAsync<BaseItemDto>(server, $"/Users/{server.UserId}/Items/{id:N}", ct).ConfigureAwait(false);
        if (item == null) return null;
        string Image(string kind) => $"{server.Url.TrimEnd('/')}/Items/{id:N}/Images/{kind}?api_key={Uri.EscapeDataString(server.ApiKey)}";
        return new ExternalImageSet(item.ImageTags?.ContainsKey(MediaBrowser.Model.Entities.ImageType.Primary) == true ? Image("Primary") : null,
            item.BackdropImageTags?.Length > 0 ? Image("Backdrop") : null);
    }

    public async Task<HttpResponseMessage?> GetPrimaryImageResponseAsync(RemoteServer server, string nativeId, CancellationToken ct)
    {
        if (!Guid.TryParse(nativeId, out var id) || !ValidAddress(server.Url) || !ValidToken(server.ApiKey)) return null;
        if (await GetAsync<BaseItemDto>(server, $"/Users/{server.UserId}/Items/{id:N}", ct).ConfigureAwait(false) == null) return null;
        try
        {
            using var request = Request(server, HttpMethod.Get, $"/Items/{id:N}/Images/Primary");
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested) { return null; }
    }

    private static HttpRequestMessage Request(RemoteServer server, HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, server.Url.TrimEnd('/') + path);
        var auth = $"MediaBrowser Client=\"Jellyfin Federation\", Device=\"Federation\", DeviceId=\"{server.Id}\", Version=\"1.0\"";
        if (!string.IsNullOrEmpty(server.ApiKey)) auth += $", Token=\"{server.ApiKey}\"";
        request.Headers.TryAddWithoutValidation("Authorization", auth);
        return request;
    }

    private async Task<T?> GetAsync<T>(RemoteServer server, string path, CancellationToken ct) where T : class
    {
        if (!ValidAddress(server.Url) || !Guid.TryParse(server.UserId, out _) || !ValidToken(server.ApiKey)) return null;
        using var request = Request(server, HttpMethod.Get, path);
        return await ReadAsync<T>(request, ct).ConfigureAwait(false);
    }

    private async Task<T?> ReadAsync<T>(HttpRequestMessage request, CancellationToken ct) where T : class
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(25));
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var body = await HttpContentReader.ReadTextAsync(response.Content, HttpContentReader.CatalogJsonLimit, limit.Token).ConfigureAwait(false);
            return JsonSerializer.Deserialize<T>(body, Json);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or System.IO.IOException || ex is OperationCanceledException && !ct.IsCancellationRequested) { return null; }
    }

    private sealed class JellyfinGuidConverter : JsonConverter<Guid>
    {
        public override Guid Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => Guid.TryParse(reader.GetString(), out var id) ? id : throw new JsonException("Invalid Jellyfin item ID.");
        public override void Write(Utf8JsonWriter writer, Guid value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString("N"));
    }

    private sealed record LoginResult(string AccessToken, AccountUser User);
    private sealed record AccountUser(Guid Id, AccountPolicy? Policy);
    private sealed record AccountPolicy(bool IsAdministrator, bool EnableMediaPlayback);
    private sealed record PublicInfo(string ServerName);
    private sealed record ItemPage(BaseItemDto[]? Items, int? TotalRecordCount);
}
