using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Which copy a title's own media source id means for one viewer's device.
    /// </summary>
    /// <remarks>
    /// Players ask to play "the title" (the source whose id is the item's id).
    /// Which friend's copy that is can now differ per device: a browser gets the
    /// copy it plays as stored, a TV may get another. The choice is made when the
    /// player sends its capabilities (PlaybackInfo) and must then stay the same
    /// for every later request of that play - stream, playlist, segment, progress
    /// - which arrive without the capabilities. In memory only; holds ids, never
    /// addresses or tokens.
    /// </remarks>
    public sealed class ViewerCopyBinding
    {
        /// <summary>A binding nobody used for this long is forgotten (longer than any film).</summary>
        internal static readonly TimeSpan ForgetAfter = TimeSpan.FromHours(12);

        private const int Max = 4096;

        private readonly ConcurrentDictionary<string, Bound> _bound = new(StringComparer.Ordinal);

        internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

        /// <summary>The shared instance every playback path consults.</summary>
        internal static ViewerCopyBinding Shared { get; } = new();

        // A stream offset belongs to a file, not a title. Keep the physical
        // source separate from the Auto ID Jellyfin sends on subsequent seeks.
        internal sealed record FileChoice(string Copy, string? Version, long? Size, string? Tag, long? Duration, string Cut)
        {
            internal static FileChoice From(string copy, MediaSourceInfo file)
                => new(copy, file.Id, file.Size, file.ETag, file.RunTimeTicks, EditionIdentity.Key(file.Name));
        }

        private static readonly object RangeKey = new();
        internal sealed record RangeGuard(Guid Item, FileChoice Expected)
        {
            internal MediaSourceInfo? Verified;
        }

        internal RangeGuard? GuardRange(HttpContext context, Guid user, string? device, Guid item)
        {
            if (!context.Request.Headers.ContainsKey("Range") || string.IsNullOrWhiteSpace(device)
                || !_bound.TryGetValue(Scope(user, device, item), out var bound) || bound.File == null
                || UtcNow() - bound.SeenUtc > ForgetAfter) return null;
            var guard = new RangeGuard(item, bound.File);
            context.Items[RangeKey] = guard;
            return guard;
        }

        internal static RangeGuard? Guard(HttpContext? context, Guid item)
            => context?.Items[RangeKey] is RangeGuard guard && guard.Item == item ? guard : null;

        /// <summary>Binds the title's own source id to a copy for this viewer's device.</summary>
        internal void Bind(Guid userId, string? deviceId, Guid itemId, string copyKey, string? remoteMediaSourceId, MediaSourceInfo? file = null)
        {
            var now = UtcNow();
            _bound[Scope(userId, deviceId, itemId)] = new Bound(copyKey, remoteMediaSourceId, now, file == null ? null : FileChoice.From(copyKey, file));
            if (_bound.Count > Max)
            {
                foreach (var stale in _bound.OrderBy(p => p.Value.SeenUtc).Take(_bound.Count - (Max * 3 / 4)).ToList())
                {
                    _bound.TryRemove(stale);
                }
            }
        }

        /// <summary>The copy bound for this viewer's device, refreshed by being asked for; null when none.</summary>
        internal (string CopyKey, string? RemoteMediaSourceId)? Find(Guid userId, string? deviceId, Guid itemId)
            => Find(userId, deviceId, itemId, out _);

        // Read the file evidence and selector from the same binding. A later
        // play on this device may replace both while a lookup is in flight.
        internal (string CopyKey, string? RemoteMediaSourceId)? Find(Guid userId, string? deviceId, Guid itemId, out FileChoice? file)
        {
            file = null;
            var scope = Scope(userId, deviceId, itemId);
            // A skip can overlap a new play or stop. Touch or expire only
            // the exact choice we read, never a newer binding for the device.
            while (_bound.TryGetValue(scope, out var bound))
            {
                var now = UtcNow();
                if (now - bound.SeenUtc > ForgetAfter)
                {
                    if (_bound.TryRemove(new KeyValuePair<string, Bound>(scope, bound))) return null;
                }
                else if (_bound.TryUpdate(scope, bound with { SeenUtc = now }, bound))
                {
                    file = bound.File;
                    return (bound.CopyKey, bound.RemoteMediaSourceId);
                }
            }

            return null;
        }

        /// <summary>Drops the binding, for example when its copy stopped answering.</summary>
        internal void Forget(Guid userId, string? deviceId, Guid itemId)
            => _bound.TryRemove(Scope(userId, deviceId, itemId), out _);

        internal void Reset() => _bound.Clear();

        private static string Scope(Guid userId, string? deviceId, Guid itemId)
        {
            var device = deviceId?.Trim().ToLowerInvariant() ?? string.Empty;
            // Keep the key bounded without collapsing devices with a common prefix.
            if (device.Length > 128)
                device = "long:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(device)));
            return userId.ToString("N") + "|" + device + "|" + itemId.ToString("N");
        }

        private sealed record Bound(string CopyKey, string? RemoteMediaSourceId, DateTime SeenUtc, FileChoice? File);
    }

    /// <summary>
    /// Keeps the capabilities a player sent with its play request where the media
    /// source provider can read them. Jellyfin has already read the request body
    /// by the time the provider runs, so this is the only place to catch them.
    /// </summary>
    public sealed class FederationPlaybackProfileFilter : IAsyncActionFilter
    {
        private const string ItemKey = "Federation.DeviceProfile";
        private static readonly object StartKey = new();
        private const string SourceKey = "Federation.RequestedMediaSourceId";

        /// <summary>The device profile sent with this request, or null.</summary>
        internal static DeviceProfile? Get(HttpContext? context)
            => context != null && context.Items.TryGetValue(ItemKey, out var value) ? value as DeviceProfile : null;

        /// <summary>The media source id named in the body of this play request, or null.</summary>
        internal static string? GetRequestedMediaSourceId(HttpContext? context)
            => context != null && context.Items.TryGetValue(SourceKey, out var value) ? value as string : null;

        // An explicit playback start may have a bounded wait for duplicate
        // copies. Keep resumes distinct until the provider verifies a prior
        // play of the exact file. Track overrides always use full negotiation.
        private static readonly object ResumeStartKey = new();
        private static readonly object DirectStreamKey = new();
        private static readonly object RateKey = new();
        private static readonly object SingleAudioStartKey = new();

        internal static (int Audio, long Limit)? SingleAudioStart(HttpContext? context)
            => context != null && context.Items.TryGetValue(SingleAudioStartKey, out var start)
                ? start as (int, long)? : null;
        private static readonly long? DefaultProfileRate = new DeviceProfile().MaxStreamingBitrate;

        // A rate limit still matters on a resume or an explicit track choice
        // even though those requests may not use the fast-start shortcut.
        internal static double? BitrateMbps(HttpContext? context)
        {
            long? rate = Get(context)?.MaxStreamingBitrate;
            if (rate is not > 0) rate = null;
            if (context?.Items.TryGetValue(RateKey, out var raw) == true && raw is long requested)
                rate = Math.Min(rate ?? long.MaxValue, requested);
            else if (rate == DefaultProfileRate)
                // Jellyfin populates its default even on a codec-only profile.
                // Do not turn an omitted request limit into a new 8 Mbps cap.
                return null;
            return rate / 1_000_000d;
        }
        internal static (long Limit, long Position)? ResumeStart(HttpContext? context)
            => context != null && context.Items.TryGetValue(ResumeStartKey, out var start)
                ? start as (long, long)? : null;
        internal static bool AllowsDirectStream(HttpContext? context)
            => context != null && context.Items.ContainsKey(DirectStreamKey);

        internal static long? StartBitrateLimit(HttpContext? context)
            => context != null && context.Items.TryGetValue(StartKey, out var limit) ? limit as long? : null;

        private static readonly object ConversionStartKey = new();
        internal static bool ConversionStart(HttpContext? context)
            => context?.Items.ContainsKey(ConversionStartKey) == true;

        // A forced conversion is a separate case from the direct-play shortcut.
        // A resume, track selection or conflicting query must get full negotiation.
        internal static bool FreshConversion(object body, Func<string, object?> argument, IQueryCollection query)
        {
            foreach (var field in new[] { "IsPlayback", "EnableTranscoding", "EnableDirectPlay", "EnableDirectStream",
                "StartTimeTicks", "AudioStreamIndex", "SubtitleStreamIndex", "LiveStreamId", "MediaSourceId" })
            {
                bool? expected = field switch
                {
                    "IsPlayback" or "EnableTranscoding" => true,
                    "EnableDirectPlay" or "EnableDirectStream" => false,
                    _ => null
                };
                var found = false;
                foreach (var raw in new[] { body.GetType().GetProperty(field)?.GetValue(body), argument(field), query[field].ToString() })
                {
                    if (raw?.ToString() is not { Length: > 0 } value) continue;
                    if (expected == null)
                    {
                        if (field == "StartTimeTicks" && value == "0") continue;
                        if (field == "SubtitleStreamIndex" && value == "-1") continue;
                        return false;
                    }
                    if (!bool.TryParse(value, out var flag) || flag != expected) return false;
                    found = true;
                }
                // Jellyfin 12.4 does not expose the body IsPlayback value on
                // this DTO. Still honor an explicit false and require all three
                // conversion switches, including both direct modes off.
                if (field != "IsPlayback" && expected != null && !found) return false;
            }
            return true;
        }

        private static bool IsPlaybackStart(ActionExecutingContext action, object body, out long limit, out long position)
        {
            limit = long.MaxValue;
            position = 0;
            long? start = null;
            bool? stream = null;
            int? audio = null;
            bool noSubtitles = false;
            var query = action.HttpContext.Request.Query;
            var playing = false;
            foreach (var name in new[] { "IsPlayback", "StartTimeTicks", "AudioStreamIndex", "SubtitleStreamIndex",
                "MaxStreamingBitrate", "EnableDirectPlay", "EnableDirectStream", "LiveStreamId" })
            {
                action.ActionArguments.TryGetValue(char.ToLowerInvariant(name[0]) + name[1..], out var argument);
                foreach (var raw in new[] { body.GetType().GetProperty(name)?.GetValue(body), argument, query[name].ToString() })
                {
                    if (raw?.ToString() is not { Length: > 0 } value) continue;
                    if (name == "IsPlayback")
                    {
                        if (!bool.TryParse(value, out var play) || !play) return false;
                        playing = true;
                    }
                    else if (name == "MaxStreamingBitrate")
                    {
                        if (!long.TryParse(value, out var rate) || rate <= 0) return false;
                        limit = Math.Min(limit, rate);
                    }
                    else if (name == "EnableDirectPlay")
                    {
                        if (!bool.TryParse(value, out var allow) || !allow) return false;
                    }
                    else if (name == "EnableDirectStream")
                    {
                        stream = stream != false && bool.TryParse(value, out var allowStream) && allowStream;
                    }
                    else if (name == "AudioStreamIndex")
                    {
                        if (!int.TryParse(value, out var index) || index < 0 || (audio.HasValue && audio != index)) return false;
                        audio = index;
                    }
                    else if (name == "SubtitleStreamIndex")
                    {
                        if (value != "-1") return false;
                        noSubtitles = true;
                    }
                    else if (name == "StartTimeTicks")
                    {
                        if (!long.TryParse(value, out var ticks) || ticks < 0 || (start.HasValue && ticks != start)) return false;
                        start = ticks;
                    }
                    else return false;
                }
            }

            position = start ?? 0;
            if (audio.HasValue || noSubtitles)
            {
                // Web 12.4 names even a movie's sole sound track. This is
                // usable only if that exact single track is verified live.
                if (playing && position == 0 && stream != false && audio.HasValue && noSubtitles)
                    action.HttpContext.Items[SingleAudioStartKey] = (audio.Value, limit);
                return false;
            }
            if (playing && stream == true) action.HttpContext.Items[DirectStreamKey] = true;
            return playing;
        }

        /// <summary>Test seam and internal callers: attaches a profile to a request.</summary>
        internal static void Set(HttpContext context, DeviceProfile profile) => context.Items[ItemKey] = profile;

        /// <inheritdoc />
        public async System.Threading.Tasks.Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            if (context.ActionArguments.TryGetValue("playbackStopInfo", out var body)
                && body is MediaBrowser.Model.Session.PlaybackStopInfo { Failed: true } failed
                && context.ActionDescriptor.RouteValues.TryGetValue("action", out var action) && action == "ReportPlaybackStopped")
            {
                try
                {
                    var services = context.HttpContext.RequestServices;
                    if (services.GetService<MediaBrowser.Controller.Net.IAuthorizationContext>() is { } auth
                        && await auth.GetAuthorizationInfo(context.HttpContext).ConfigureAwait(false) is
                            { IsAuthenticated: true, User: { } user, DeviceId: { Length: > 0 and <= 128 } device })
                        services.GetService<PlaybackContinuity>()?.FailedStop(new(user.Id, device), failed);
                }
                catch (Exception) { /* Optional recovery must never prevent a stop. */ }
            }
            OnActionExecuting(context);
            // Yield the link before startup, including local Jellyfin titles.
            var http = context.HttpContext;
            if (Get(http) != null && HttpMethods.IsPost(http.Request.Method)
                && http.User.Identity?.IsAuthenticated == true)
                http.RequestServices?.GetService<WanBandwidthMonitor>()?.Playback.Playing();
            var executed = await next().ConfigureAwait(false);
            OnActionExecuted(executed);
            try
            {
                await ApplySoundHelpAsync(context, executed).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The response Jellyfin built is still a valid one.
                context.HttpContext.RequestServices.GetService<Microsoft.Extensions.Logging.ILogger<FederationPlaybackProfileFilter>>()
                    ?.LogDebug(ex, "[Federation] Sound help check failed");
            }

            // Keep loopback paths inside the media-source manager for ffmpeg.
            // Only the final PlaybackInfo sent to a player gets a URL on
            // the server the player is actually connected to.
            if (Get(context.HttpContext) != null
                && executed.Result is Microsoft.AspNetCore.Mvc.ObjectResult { Value: MediaBrowser.Model.MediaInfo.PlaybackInfoResponse response })
            {
                PlaybackContinuity.Publish(context.HttpContext, response);
                if (context.ActionArguments.TryGetValue("itemId", out var owner) && owner is Guid video)
                {
                    HlsResume.Publish(context.HttpContext, video, response);
                    if (Plugin.Instance?.Configuration.ShortHlsSegments == true && response.MediaSources != null)
                    {
                        foreach (var source in response.MediaSources)
                            HlsStartup.TryTune(video, source, NativePlaybackRequest.Get(context.HttpContext),
                                Plugin.Instance.Configuration.LimitH264Conversions);
                    }
                }
                NativeClientPlaybackPath.Rewrite(context.HttpContext.Request, response.MediaSources,
                    context.ActionArguments.TryGetValue("itemId", out var rawItem) && rawItem is Guid itemId ? itemId : null, response.PlaySessionId);
            }
        }

        /// <summary>Reads what the player sent before Jellyfin answers (see <see cref="Get"/>).</summary>
        public void OnActionExecuting(ActionExecutingContext context)
        {
            if (!context.ActionDescriptor.RouteValues.TryGetValue("controller", out var controller)
                || !string.Equals(controller, "MediaInfo", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            foreach (var argument in context.ActionArguments.Values)
            {
                if (argument == null)
                {
                    continue;
                }

                try
                {
                    // The DTO type lives in Jellyfin's API assembly; read it by shape.
                    var type = argument.GetType();
                    if (type.GetProperty("DeviceProfile")?.GetValue(argument) is DeviceProfile profile)
                    {
                        Set(context.HttpContext, profile);
                        context.ActionArguments.TryGetValue("maxStreamingBitrate", out var rateArg);
                        foreach (var rawRate in new[] { type.GetProperty("MaxStreamingBitrate")?.GetValue(argument),
                            rateArg, context.HttpContext.Request.Query["MaxStreamingBitrate"].ToString() })
                        {
                            if (long.TryParse(rawRate?.ToString(), out var rate) && rate > 0)
                            {
                                var items = context.HttpContext.Items;
                                items[RateKey] = items.TryGetValue(RateKey, out var old) && old is long prior ? Math.Min(prior, rate) : rate;
                            }
                        }
                        if (type.GetProperty("MediaSourceId")?.GetValue(argument) is string sourceId && sourceId.Length > 0)
                        {
                            context.HttpContext.Items[SourceKey] = sourceId;
                        }

                        if (FreshConversion(argument,
                            name => context.ActionArguments.TryGetValue(char.ToLowerInvariant(name[0]) + name[1..], out var value) ? value : null,
                            context.HttpContext.Request.Query))
                            context.HttpContext.Items[ConversionStartKey] = true;
                        NativePlaybackRequest.Capture(context, argument, profile);
                        DivertOwnedTitlePick(context, argument);
                        PlaybackContinuity.MarkResume(context.HttpContext, argument);
                        if (IsPlaybackStart(context, argument, out var limit, out var position))
                        {
                            if (position == 0) context.HttpContext.Items[StartKey] = limit;
                            else context.HttpContext.Items[ResumeStartKey] = (limit, position);
                        }
                        return;
                    }
                }
                catch (Exception)
                {
                    // Without the profile the choice simply falls back to the device-neutral one.
                }
            }
        }

        /// <summary>
        /// A title this server owns, asked for with another server's copy picked in
        /// the version list. Jellyfin answers a named source with that source alone,
        /// so a copy the device cannot play as stored would end in an error. The
        /// name is taken off the request and kept beside it instead: Jellyfin then
        /// answers with every copy, the picked one goes first when the device plays
        /// it as stored, and the own file plays when it does not.
        /// </summary>
        private static void DivertOwnedTitlePick(ActionExecutingContext context, object body)
        {
            var config = Plugin.Instance?.Configuration;
            var property = body.GetType().GetProperty("MediaSourceId");
            var named = property?.GetValue(body) as string;
            if (string.IsNullOrEmpty(named) && context.ActionArguments.TryGetValue("mediaSourceId", out var fromQuery))
            {
                named = fromQuery as string;
            }

            if (!OwnedTitleFriendCopies.Listed(config)
                || string.IsNullOrEmpty(named)
                || !context.ActionArguments.TryGetValue("itemId", out var rawItem)
                || rawItem is not Guid itemId
                || (Guid.TryParse(named, out var namedId) && namedId == itemId))
            {
                return;
            }

            var services = context.HttpContext.RequestServices;
            var federation = services.GetService<FederationLibraryManager>();
            var item = services.GetService<MediaBrowser.Controller.Library.ILibraryManager>()?.GetItemById(itemId);
            if (federation == null || item == null || federation.IsFederatedItem(item))
            {
                return;
            }

            var entry = OwnedTitleFriendCopies.FindEntry(federation.Cache, config!, item);
            if (entry == null
                || !entry.GetSourcesSnapshot().Any(s => string.Equals(FederationMediaSourceProvider.BuildSourceId(s), named, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            context.HttpContext.Items[OwnedTitleFriendCopies.PickKey] = named;
            if (property is { CanWrite: true })
            {
                property.SetValue(body, null);
            }

            if (context.ActionArguments.ContainsKey("mediaSourceId"))
            {
                context.ActionArguments["mediaSourceId"] = null;
            }
        }

        /// <summary>Reorders Jellyfin's answer where a friend's copy must come first.</summary>
        public void OnActionExecuted(ActionExecutedContext context)
        {
            // A title this server owns, with a friend's copy offered beside the own
            // file (see OwnedTitleFriendCopies): Jellyfin lists the own file first
            // even when it has to be converted, and many players take the first.
            try
            {
                if (context.HttpContext.Items.TryGetValue(OwnedTitleFriendCopies.OfferKey, out var marker)
                    && marker is IReadOnlyCollection<string> offered
                    && context.Result is Microsoft.AspNetCore.Mvc.ObjectResult { Value: MediaBrowser.Model.MediaInfo.PlaybackInfoResponse response }
                    && response.MediaSources is { Count: > 1 } sources)
                {
                    response.MediaSources = OwnedTitleFriendCopies.Order(
                        sources,
                        offered,
                        context.HttpContext.Items.TryGetValue(OwnedTitleFriendCopies.PreferredKey, out var first) ? first as IReadOnlyCollection<string> : null);
                }
            }
            catch (Exception)
            {
                // The response Jellyfin built is still a valid one.
            }
        }
        // A friend's title this server may not convert, on a device that plays
        // its picture: copy the picture and fix the sound (SoundHelpService).
        private static async System.Threading.Tasks.Task ApplySoundHelpAsync(ActionExecutingContext context, ActionExecutedContext executed)
        {
            if (TranscodePolicy.MayConvertForOwnViewers(Plugin.Instance?.Configuration)
                || executed.Result is not Microsoft.AspNetCore.Mvc.ObjectResult { Value: MediaBrowser.Model.MediaInfo.PlaybackInfoResponse response }
                || !context.ActionArguments.TryGetValue("itemId", out var rawItem) || rawItem is not Guid itemId)
            {
                return;
            }

            var services = context.HttpContext.RequestServices;
            var soundHelp = services.GetService<SoundHelpService>();
            var library = services.GetService<MediaBrowser.Controller.Library.ILibraryManager>();
            var authorization = services.GetService<MediaBrowser.Controller.Net.IAuthorizationContext>();
            if (soundHelp == null || library == null || authorization == null
                || FederationLibraryManager.GetFederationKey(library.GetItemById(itemId)) == null)
            {
                return;
            }

            var info = await authorization.GetAuthorizationInfo(context.HttpContext).ConfigureAwait(false);
            if (info?.UserId is not { } userId || userId == Guid.Empty)
            {
                return;
            }

            int? audioIndex = null;
            long? startTicks = null;
            foreach (var argument in context.ActionArguments)
            {
                if (argument.Value == null)
                {
                    continue;
                }

                switch (argument.Key.ToLowerInvariant())
                {
                    case "audiostreamindex" when argument.Value is int index:
                        audioIndex ??= index;
                        break;
                    case "starttimeticks" when argument.Value is long ticks:
                        startTicks ??= ticks;
                        break;
                    default:
                        var type = argument.Value.GetType();
                        if (type.GetProperty("DeviceProfile") != null)
                        {
                            audioIndex = type.GetProperty("AudioStreamIndex")?.GetValue(argument.Value) as int? ?? audioIndex;
                            startTicks = type.GetProperty("StartTimeTicks")?.GetValue(argument.Value) as long? ?? startTicks;
                        }

                        break;
                }
            }

            await soundHelp.ApplyAsync(
                response,
                new SoundHelpService.SoundHelpRequest(userId, itemId, Get(context.HttpContext), audioIndex, startTicks, info.User?.AudioLanguagePreference),
                context.HttpContext.RequestAborted).ConfigureAwait(false);
        }
    }
}
