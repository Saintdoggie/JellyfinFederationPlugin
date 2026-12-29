using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.MediaEncoding.Keyframes;
using Jellyfin.MediaEncoding.Keyframes.Matroska;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Federation.Services;

// The local HLS generator only knows the signed HTTP path. Give its remux
// pass the same Matroska cue times it could read beside a local file.
internal static class FederatedKeyframes
{
    private const int MaxCues = 8192;
    private static readonly object RequestKey = new();
    private static readonly SemaphoreSlim Readers = new(2, 2);
    private sealed record Selection(Guid Id, string Path, KeyframeData Data);

    internal static bool IsMatroska(string? container)
        => container?.Split(',', StringSplitOptions.TrimEntries)
            .Any(name => name.Equals("mkv", StringComparison.OrdinalIgnoreCase) || name.Equals("matroska", StringComparison.OrdinalIgnoreCase)) == true;

    internal static bool IsVariant(HttpContext? context, Guid itemId)
        => context != null && context.Request.Path.Value?.EndsWith("/main.m3u8", StringComparison.OrdinalIgnoreCase) == true
            && RemoteMediaPath.TryParse(context.Request.Path.Value, out var path)
            && path is { Audio: false, Kind: RemoteMediaKind.HlsVariant } && path.ItemId == itemId;

    internal static bool Valid(KeyframeData data, long runtime)
    {
        if (runtime <= 0 || runtime > TimeSpan.TicksPerDay || data.TotalDuration <= 0
            || Math.Abs(data.TotalDuration - runtime) > TimeSpan.TicksPerSecond
            || data.KeyframeTicks is not { Count: > 1 and <= MaxCues } keys
            || keys[0] < 0 || keys[0] > TimeSpan.TicksPerSecond || keys[^1] >= data.TotalDuration)
            return false;
        for (var i = 1; i < keys.Count; i++)
            if (keys[i] <= keys[i - 1]) return false;
        return true;
    }

    // Called only after peer access and source filtering. Never accept a file
    // path from the request or scan a movie with ffprobe on the playback path.
    internal static async Task AttachAsync(HttpContext context, ILibraryManager library, Guid itemId, JsonObject json)
    {
        if (context.Request.Query["mkvCues"] != "1" || json["MediaSources"] is not JsonArray { Count: 1 } sources
            || sources[0] is not JsonObject file || !Guid.TryParse(file["Id"]?.ToString(), out var source) || source != itemId
            || !long.TryParse(file["RunTimeTicks"]?.ToString(), out var runtime)) return;
        try
        {
            var services = context.RequestServices;
            if (services.GetService<IServerConfigurationManager>()?.GetConfiguration("encoding") is not EncodingOptions options
                || options.AllowOnDemandMetadataBasedKeyframeExtractionForExtensions?.Any(e =>
                    string.Equals(e.TrimStart('.'), "mkv", StringComparison.OrdinalIgnoreCase)) != true
                || library.GetItemById(itemId) is not MediaBrowser.Controller.Entities.Video video
                || !video.IsFileProtocol || video.Path is not { } path || !Path.IsPathFullyQualified(path)
                || !path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) || FederationLibraryManager.GetFederationKey(video) != null)
                return;

            var data = services.GetService<IKeyframeManager>()?.GetKeyframeData(itemId).FirstOrDefault();
            if (data == null && Readers.Wait(0))
            {
                var read = Task.Run(() =>
                {
                    try { return MatroskaKeyframeExtractor.GetKeyframeData(path); }
                    catch (Exception) { return null; }
                    finally { Readers.Release(); }
                });
                data = await read.WaitAsync(TimeSpan.FromMilliseconds(200), context.RequestAborted).ConfigureAwait(false);
            }
            if (data != null && Valid(data, runtime))
                json["FederationCues"] = JsonSerializer.SerializeToNode(data);
        }
        catch (Exception) { /* Optional metadata. Older peers and unavailable disks keep normal playback. */ }
    }

    internal static KeyframeData? Parse(JsonElement cues, MediaSourceInfo file, Guid remoteId)
    {
        if (cues.ValueKind != JsonValueKind.Object || !Guid.TryParse(file.Id, out var id) || id != remoteId
            || !IsMatroska(file.Container) || file.RunTimeTicks is not > 0 || !cues.TryGetProperty("TotalDuration", out var duration)
            || duration.ValueKind != JsonValueKind.Number || !duration.TryGetInt64(out var total)
            || !cues.TryGetProperty("KeyframeTicks", out var keys) || keys.ValueKind != JsonValueKind.Array
            || keys.GetArrayLength() is not (> 1 and <= MaxCues)) return null;
        var ticks = new long[keys.GetArrayLength()];
        var i = 0;
        foreach (var key in keys.EnumerateArray())
            if (key.ValueKind != JsonValueKind.Number || !key.TryGetInt64(out ticks[i++])) return null;
        var data = new KeyframeData(total, ticks);
        return Valid(data, file.RunTimeTicks.Value) ? data : null;
    }

    internal static void Select(HttpContext context, MediaSourceInfo file, KeyframeData data)
    {
        if (!Guid.TryParse(file.Id, out var source) || file.Path == null || file.Path.Contains('#')) return;
        // Jellyfin checks the extension before consulting any extractor.
        // This fragment exists only while constructing main.m3u8. It is
        // never used for the player URL or for the encoder's input.
        var path = file.Path + "#federation.mkv";
        context.Items[RequestKey] = new Selection(source, path, data);
        file.Path = path;
    }

    internal static KeyframeData? Find(HttpContext? context, Guid source, string path)
        => context?.Items[RequestKey] is Selection match && match.Id == source && match.Path == path ? match.Data : null;
}

// Jellyfin ships this public extension interface only in the server assembly,
// outside the plugin SDK. Bind the known signature if present. Jellyfin itself
// decides whether video is copied and computes all segment URLs and durations.
internal class FederationCueExtractor : DispatchProxy
{
    private readonly IHttpContextAccessor _http = new HttpContextAccessor();
    internal static bool Available { get; private set; }

    internal static bool Register(IServiceCollection services)
    {
        try
        {
            var contract = Type.GetType("Jellyfin.MediaEncoding.Hls.Extractors.IKeyframeExtractor, Jellyfin.MediaEncoding.Hls");
            if (contract == null || contract.GetMethods().Length != 2
                || contract.GetProperty("IsMetadataBased")?.PropertyType != typeof(bool)
                || contract.GetMethod("TryExtractKeyframes", [typeof(Guid), typeof(string), typeof(KeyframeData).MakeByRefType()])?.ReturnType != typeof(bool))
                return false;
            var adapter = (FederationCueExtractor)Create(contract, typeof(FederationCueExtractor));
            services.AddSingleton(contract, adapter);
            Available = true;
            return true;
        }
        catch (Exception) { return false; }
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == "get_IsMetadataBased") return true;
        if (args is not [Guid id, string path, _]) return false;
        args[2] = FederatedKeyframes.Find(_http.HttpContext, id, path);
        return args[2] != null;
    }
}
