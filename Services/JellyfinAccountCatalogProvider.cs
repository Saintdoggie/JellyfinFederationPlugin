using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Federation.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Federation.Services;

/// <summary>A one-way connection using an explicitly supplied ordinary Jellyfin account.</summary>
public sealed class JellyfinAccountCatalogProvider : IExternalCatalogProvider
{
    private static HttpClient Http => FlexTransport.Client;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(), new JellyfinGuidConverter() },
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { LimitItemFields } }
    };

    // Do not deserialize account data, paths, links, trailers or other upstream
    // transport fields into the catalog. This also applies to Views and image lookups.
    private static void LimitItemFields(JsonTypeInfo info)
    {
        if (info.Type != typeof(BaseItemDto)) return;
        for (var i = info.Properties.Count - 1; i >= 0; i--)
        {
            if (info.Properties[i].Name is not ("Id" or "Type" or "Name" or "OriginalTitle" or "CollectionType"
                or "SeriesId" or "SeriesName" or "SeasonId" or "SeasonName" or "ParentId" or "ParentIndexNumber"
                or "IndexNumber" or "IndexNumberEnd" or "Overview" or "ProductionYear" or "DateCreated" or "PremiereDate"
                or "CommunityRating" or "OfficialRating" or "Genres" or "Studios" or "Tags" or "ProviderIds"
                or "ImageTags" or "BackdropImageTags" or "PrimaryImageAspectRatio" or "SeriesPrimaryImageTag"
                or "ParentBackdropImageTags" or "ParentBackdropItemId" or "ParentLogoImageTag" or "ParentLogoItemId"
                or "Container" or "MediaStreams" or "MediaSources" or "RunTimeTicks" or "LocationType"))
                info.Properties.RemoveAt(i);
        }
    }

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
        var read = new AccountRead(server);
        if (!read.Current) return null;
        var user = await GetAsync<AccountUser>(read.Account, "/Users/Me", ct).ConfigureAwait(false);
        if (!read.Current || user?.Policy is not { IsAdministrator: false, EnableMediaPlayback: true }
            || !Guid.TryParse(read.Account.UserId, out var id) || user.Id != id) return null;
        return server.Name;
    }

    internal async Task<IReadOnlyList<ExternalLibrary>?> TryGetLibrariesAsync(RemoteServer server, CancellationToken ct, bool all = false)
    {
        var read = new AccountRead(server);
        if (!read.Current) return null;
        var page = await GetAsync<ItemPage>(read.Account, $"/Users/{read.Account.UserId}/Views", ct).ConfigureAwait(false);
        if (!read.Current || page?.Items == null || page.Items.Any(item => item == null)) return null;
        return page.Items.Where(i => i.Id != Guid.Empty && i.CollectionType?.ToString().ToLowerInvariant() is "movies" or "tvshows")
            .Select(i => new ExternalLibrary(i.Id.ToString("N"), i.Name ?? "Library", i.CollectionType?.ToString().ToLowerInvariant() == "movies" ? "Movie" : "Series"))
            .Where(l => all || Allowed(server, l.Id)).ToArray();
    }

    public async Task<IReadOnlyList<ExternalLibrary>> GetAllLibrariesAsync(RemoteServer server, CancellationToken ct)
        => await TryGetLibrariesAsync(server, ct, all: true).ConfigureAwait(false) ?? Array.Empty<ExternalLibrary>();

    public async Task<IReadOnlyList<ExternalLibrary>> GetLibrariesAsync(RemoteServer server, CancellationToken ct)
        => await TryGetLibrariesAsync(server, ct).ConfigureAwait(false) ?? Array.Empty<ExternalLibrary>();

    private static bool Allowed(RemoteServer server, string libraryId) => server.AllowedExternalLibraryIds == null || server.AllowedExternalLibraryIds.Contains(libraryId, StringComparer.OrdinalIgnoreCase);

    // Never mix a previous account's request with the new account's response,
    // even if a reconnect retained the same local server ID.
    private sealed class AccountRead(RemoteServer server)
    {
        private readonly bool _saved = Plugin.Instance?.Configuration?.RemoteServers?.Contains(server) == true;
        internal RemoteServer Account { get; } = new() { Id = server.Id, Kind = server.Kind, Url = server.Url, UserId = server.UserId, ApiKey = server.ApiKey };

        internal bool Current => server.Enabled && server.Id == Account.Id && server.Kind == Account.Kind && server.Url == Account.Url
            && server.UserId == Account.UserId && server.ApiKey == Account.ApiKey
            && (!_saved || Plugin.Instance?.Configuration?.RemoteServers?.Contains(server) == true);
    }

    // A bounded change signal, never an authoritative catalog. No artwork,
    // media streams, personal history or management credentials are needed.
    internal async Task<Guid[]?> RecentIdsAsync(RemoteServer server, string libraryId, CancellationToken ct)
    {
        if (!Guid.TryParse(libraryId, out var parent) || parent == Guid.Empty || !Allowed(server, libraryId)) return null;
        var read = new AccountRead(server);
        if (!read.Current || read.Account.Kind != ServerKind.JellyfinAccount) return null;
        var page = await GetAsync<ItemPage>(read.Account,
            $"/Items?UserId={read.Account.UserId}&ParentId={parent:N}&Recursive=true&IncludeItemTypes=Movie,Series,Episode"
            + "&SortBy=DateCreated&SortOrder=Descending&Limit=12&EnableImages=false&EnableTotalRecordCount=false&EnableUserData=false",
            ct).ConfigureAwait(false);
        if (!read.Current || !Allowed(server, libraryId) || page?.Items is not { Length: <= 12 } rows
            || rows.Any(i => i == null || i.Id == Guid.Empty)) return null;
        var ids = rows.Select(i => i.Id).Order().ToArray();
        return ids.Distinct().Count() == ids.Length ? ids : null;
    }

    public Task<IReadOnlyList<ExternalItem>?> GetItemsAsync(RemoteServer server, string libraryId, CancellationToken ct)
        => ReadLibraryAsync(server, libraryId, ct, forSync: true);

    public Task<IReadOnlyList<ExternalItem>?> GetAllItemsAsync(RemoteServer server, string libraryId, CancellationToken ct)
        => ReadLibraryAsync(server, libraryId, ct, forSync: false);

    private async Task<IReadOnlyList<ExternalItem>?> ReadLibraryAsync(RemoteServer server, string libraryId, CancellationToken ct, bool forSync)
    {
        if (!Guid.TryParse(libraryId, out var parent) || parent == Guid.Empty) return null;
        // Pin the request identity for all pages. Refresh must still be allowed
        // after a slow page or retry; elevated ad-hoc Browse has its own scope.
        var read = new AccountRead(server);
        var account = read.Account;
        bool Current() => read.Current && (!forSync || Allowed(server, libraryId));

        var snapshot = new FlexCatalogSnapshot();
        const int pageSize = 1_000;
        const int maxItems = 1_000_000;
        const int maxPages = 5_000;
        int? expectedTotal = null;
        var start = 0;
        for (var pageNumber = 0; pageNumber < maxPages; pageNumber++)
        {
            // Counting a large library can take longer than downloading the page.
            // Always confirm the total on both boundaries, even with short pages.
            bool skipCount = expectedTotal.HasValue && start + pageSize < expectedTotal.Value;
            if (!Current()) return null;
            var page = await GetAsync<ItemPage>(account,
                $"/Items?UserId={account.UserId}&ParentId={parent:N}&Recursive=true&IncludeItemTypes=Movie,Series,Season,Episode"
                + $"&EnableUserData=false&Fields=Overview,ProviderIds,Genres,Studios,Tags,MediaStreams,MediaSources,DateCreated,ParentId,PrimaryImageAspectRatio&SortBy=SortName&StartIndex={start}&Limit={pageSize}"
                + (skipCount ? "&EnableTotalRecordCount=false" : string.Empty),
                ct, catalogPageAllowed: Current).ConfigureAwait(false);
            if (!Current() || page?.Items is not { } rows || page.TotalRecordCount is not int total
                || (page.StartIndex.HasValue && page.StartIndex != start)
                || total is < 0 or > maxItems || rows.Length > pageSize) return null;
            // Null means the snapshot could not be completed; the sync must not prune from it.
            expectedTotal ??= total;
            // When counting is off Jellyfin can report the page length, zero or the real total.
            if (skipCount && (total == rows.Length || total == 0)) total = expectedTotal.Value;
            var end = start + rows.Length;
            if (total != expectedTotal || end > total || (end < total && rows.Length == 0)) return null;
            foreach (var item in rows)
            {
                if (item == null || !snapshot.Add(item, out var included) || item.Studios?.Any(s => s == null) == true
                    || item.Tags?.Any(t => t == null) == true || item.Genres?.Any(g => g == null) == true
                    || item.MediaStreams?.Any(s => s == null) == true
                    || item.MediaSources?.Any(s => s == null || s.MediaStreams?.Any(m => m == null) == true) == true) return null;
                if (!included) continue;
                foreach (var stream in item.MediaStreams ?? Array.Empty<MediaStream>()) RedactStream(stream);
                var sources = item.MediaSources;
                item.MediaSources = null;
                if (item.Type is BaseItemKind.Movie or BaseItemKind.Episode && sources is { Length: > 0 })
                {
                    // File-only edition labels come from the original's source name.
                    // Never borrow an alternate version's tracks, bitrate or duration.
                    if (Original(sources, item.Id) is not { } exact) return null;
                    var original = SafeSource(exact);
                    item.MediaSources = [original];
                    if (!string.IsNullOrWhiteSpace(original.Container)) item.Container = original.Container;
                    if (original.RunTimeTicks is > 0) item.RunTimeTicks = original.RunTimeTicks;
                    if (original.MediaStreams is { Count: > 0 }) item.MediaStreams = original.MediaStreams.ToArray();
                }
                // Cache.UpdateFromRemote sums track bitrates into an Int32. A
                // malformed late row must fail before earlier rows are upserted.
                if (item.MediaStreams is { Length: > 0 } tracks && item.MediaSources?.FirstOrDefault()?.Bitrate == null
                    && tracks.Sum(s => Math.Abs((long)(s.BitRate ?? 0))) > int.MaxValue) return null;
            }
            ct.ThrowIfCancellationRequested();
            if (end == total)
            {
                var items = snapshot.Complete(ct);
                return Current() ? items : null;
            }
            start = end;
        }
        return null;
    }

    // Stock Jellyfin's original has the item's GUID. A single unlabelled
    // source can only be the default; never guess among multiple files.
    private static MediaSourceInfo? Original(IReadOnlyList<MediaSourceInfo> sources, Guid id)
    {
        if (sources.Count == 1 && sources[0] is { Type: not MediaSourceType.Placeholder } only && string.IsNullOrEmpty(only.Id)) return only;
        MediaSourceInfo? match = null;
        foreach (var source in sources)
        {
            if (source == null) return null;
            if (!Guid.TryParse(source.Id, out var candidate) || candidate != id) continue;
            if (match != null || source.Type == MediaSourceType.Placeholder) return null;
            match = source;
        }

        return match;
    }

    private static MediaStream RedactStream(MediaStream stream)
    {
        FederationLibraryManager.RedactStreamPath(stream);
        stream.DeliveryUrl = null;
        return stream;
    }

    private static MediaSourceInfo SafeSource(MediaSourceInfo source) => new()
    {
        Name = EditionIdentity.SourceLabel(source.Name),
        Container = source.Container, Size = source.Size, Bitrate = source.Bitrate, RunTimeTicks = source.RunTimeTicks,
        MediaStreams = source.MediaStreams?.Select(RedactStream).ToList()
    };

    public async Task<string?> ResolveStreamUrlAsync(RemoteServer server, string nativeId, CancellationToken ct)
    {
        if (!Guid.TryParse(nativeId, out var id)) return null;
        var read = new AccountRead(server);
        var source = await ReadOriginalAsync(read, id, ct).ConfigureAwait(false);
        if (source == null) return null;
        var selector = string.IsNullOrEmpty(source.Id) ? string.Empty : $"&MediaSourceId={id:N}";
        return $"{read.Account.Url.TrimEnd('/')}/Videos/{id:N}/stream?Static=true&UserId={read.Account.UserId}{selector}";
    }

    public async Task<MediaSourceInfo?> GetMediaSourceAsync(RemoteServer server, string nativeId, CancellationToken ct)
    {
        if (!Guid.TryParse(nativeId, out var id)) return null;
        var source = await ReadOriginalAsync(new AccountRead(server), id, ct).ConfigureAwait(false);
        return source == null ? null : SafeSource(source);
    }

    private async Task<MediaSourceInfo?> ReadOriginalAsync(AccountRead read, Guid id, CancellationToken ct)
    {
        if (id == Guid.Empty || !read.Current) return null;
        var server = read.Account;
        var info = await GetAsync<PlaybackInfoResponse>(server, $"/Items/{id:N}/PlaybackInfo?UserId={server.UserId}", ct).ConfigureAwait(false);
        if (!read.Current) return null;
        var source = info?.MediaSources is { } sources ? Original(sources, id) : null;
        return source != null && (source.SupportsDirectPlay || source.SupportsDirectStream)
            && source.MediaStreams?.Any(s => s == null) != true ? source : null;
    }

    public async Task<ExternalImageSet?> GetImagesAsync(RemoteServer server, string nativeId, CancellationToken ct)
    {
        var read = new AccountRead(server);
        if (!read.Current || !Guid.TryParse(nativeId, out var id) || id == Guid.Empty) return null;
        var item = await GetAsync<BaseItemDto>(read.Account, $"/Users/{read.Account.UserId}/Items/{id:N}", ct).ConfigureAwait(false);
        if (!read.Current || item == null || item.Id != id) return null;
        string Image(string kind) => $"{read.Account.Url.TrimEnd('/')}/Items/{id:N}/Images/{kind}";
        return new ExternalImageSet(item.ImageTags?.ContainsKey(ImageType.Primary) == true ? Image("Primary") : null,
            item.BackdropImageTags?.Length > 0 ? Image("Backdrop") : null);
    }

    public async Task<HttpResponseMessage?> GetPrimaryImageResponseAsync(RemoteServer server, string nativeId, CancellationToken ct)
    {
        var read = new AccountRead(server);
        if (!read.Current || !Guid.TryParse(nativeId, out var id) || id == Guid.Empty) return null;
        var item = await GetAsync<BaseItemDto>(read.Account, $"/Users/{read.Account.UserId}/Items/{id:N}?Fields=PrimaryImageAspectRatio", ct).ConfigureAwait(false);
        if (!read.Current || item?.Id != id || item.ImageTags?.ContainsKey(ImageType.Primary) != true
            || (item.Type is BaseItemKind.Movie or BaseItemKind.Series or BaseItemKind.Season && item.PrimaryImageAspectRatio is >= 1)) return null;
        try
        {
            using var request = Request(read.Account, HttpMethod.Get, $"/Items/{id:N}/Images/Primary?maxWidth={FederationArtworkService.PrimaryImageMaxWidth}");
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (read.Current) return response;
            response.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested) { return null; }
    }

    private static HttpRequestMessage Request(RemoteServer server, HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, server.Url.TrimEnd('/') + path);
        Authorize(request, server);
        return request;
    }

    internal static void Authorize(HttpRequestMessage request, RemoteServer server)
    {
        var auth = $"MediaBrowser Client=\"Jellyfin Federation\", Device=\"Federation\", DeviceId=\"{server.Id}\", Version=\"1.0\"";
        if (!string.IsNullOrEmpty(server.ApiKey)) auth += $", Token=\"{server.ApiKey}\"";
        request.Headers.TryAddWithoutValidation("Authorization", auth);
    }

    private async Task<T?> GetAsync<T>(RemoteServer server, string path, CancellationToken ct, Func<bool>? catalogPageAllowed = null) where T : class
    {
        if (!ValidAddress(server.Url) || !Guid.TryParse(server.UserId, out _) || !ValidToken(server.ApiKey)) return null;
        using var request = Request(server, HttpMethod.Get, path);
        return await ReadAsync<T>(request, ct, catalogPageAllowed == null ? null : () =>
            catalogPageAllowed() ? Request(server, HttpMethod.Get, path) : null).ConfigureAwait(false);
    }

    private async Task<T?> ReadAsync<T>(HttpRequestMessage request, CancellationToken ct, Func<HttpRequestMessage?>? retryCatalogPage = null) where T : class
    {
        var catalogPage = retryCatalogPage != null;
        // One wall-clock budget covers headers, body, and any retry for this page.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Large remote libraries can spend over a minute calculating a total.
        // Allow one such read and a bounded retry, never on the playback path.
        deadline.CancelAfter(TimeSpan.FromSeconds(catalogPage ? 210 : 25));
        try
        {
            var maxAttempts = catalogPage ? 2 : 1;
            for (var attempt = 0; attempt < maxAttempts; attempt++)
            {
                deadline.Token.ThrowIfCancellationRequested();
                using var retry = attempt == 0 ? null : retryCatalogPage!();
                if (attempt != 0 && retry == null) return null;
                using var attemptLimit = catalogPage ? CancellationTokenSource.CreateLinkedTokenSource(deadline.Token) : null;
                attemptLimit?.CancelAfter(TimeSpan.FromSeconds(120));
                var token = attemptLimit?.Token ?? deadline.Token;
                var retryDelay = TimeSpan.FromMilliseconds(250);
                var canRetry = attempt + 1 < maxAttempts;
                try
                {
                    using var response = await _http.SendAsync(retry ?? request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (response.IsSuccessStatusCode)
                    {
                        if (catalogPage && response.StatusCode != System.Net.HttpStatusCode.OK) return null;
                        const int flexPageJsonLimit = 16 * 1024 * 1024;
                        var body = await HttpContentReader.ReadBytesAsync(response.Content,
                            catalogPage ? flexPageJsonLimit : HttpContentReader.CatalogJsonLimit, token).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        var result = JsonSerializer.Deserialize<T>(body, Json);
                        token.ThrowIfCancellationRequested();
                        return result;
                    }
                    if (!canRetry || (int)response.StatusCode is not (408 or 429 or 500 or 502 or 503 or 504)) return null;
                    var retryAfter = response.Headers.RetryAfter;
                    var serverDelay = retryAfter?.Delta ?? (retryAfter?.Date - DateTimeOffset.UtcNow);
                    if (serverDelay > TimeSpan.FromSeconds(5)) return null;
                    if (serverDelay > retryDelay) retryDelay = serverDelay.Value;
                }
                catch (Exception ex) when (ex is JsonException or System.IO.InvalidDataException)
                {
                    ct.ThrowIfCancellationRequested();
                    return null;
                }
                catch (Exception ex) when (ex is HttpRequestException or System.IO.IOException or OperationCanceledException)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!canRetry || deadline.IsCancellationRequested) return null;
                }
                await Task.Delay(retryDelay, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        return null;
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
    private sealed record ItemPage(BaseItemDto[]? Items, int? TotalRecordCount, int? StartIndex);
}
