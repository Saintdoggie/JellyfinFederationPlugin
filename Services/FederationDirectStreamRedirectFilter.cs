using System;
using System.Linq;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>
    /// Sends a native client's direct-play request for a federated title straight
    /// to the friend's server instead of relaying it through this one.
    /// </summary>
    /// <remarks>
    /// Apps such as Findroid do not play <c>MediaSourceInfo.Path</c>; they ask this
    /// server for <c>/Videos/{id}/stream?static=true</c>. For an Http source
    /// Jellyfin answers that by downloading the peer's file and re-sending every
    /// byte over this server's upload. When the chosen source is a Direct-mode
    /// peer source, this answers with a 302 to that source's own item-scoped
    /// DirectStream URL instead - the same URL PlaybackInfo already hands browsers.
    /// <para>
    /// Jellyfin's stream endpoint itself allows anonymous requests, so this only
    /// ever redirects for an authenticated user who can see the item; everything
    /// else (anonymous, API-key, transcode, live stream, Proxy-mode source, a
    /// scheme change a player may refuse to follow) falls through to Jellyfin
    /// unchanged. A previously bound static range with no matching file must
    /// stop here, since the stored default may be a different encoding.
    /// </para>
    /// </remarks>
    public sealed class FederationDirectStreamRedirectFilter : IAsyncActionFilter
    {
        private readonly IAuthorizationContext _authorization;
        private readonly IUserManager _users;
        private readonly ILibraryManager _library;
        private readonly IMediaSourceManager _mediaSources;
        private readonly ILogger<FederationDirectStreamRedirectFilter> _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="FederationDirectStreamRedirectFilter"/> class.
        /// </summary>
        public FederationDirectStreamRedirectFilter(
            IAuthorizationContext authorization,
            IUserManager users,
            ILibraryManager library,
            IMediaSourceManager mediaSources,
            ILogger<FederationDirectStreamRedirectFilter> logger)
        {
            _authorization = authorization;
            _users = users;
            _library = library;
            _mediaSources = mediaSources;
            _logger = logger;
        }

        /// <inheritdoc />
        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            if (IsStaticMediaStream(context))
            {
                try
                {
                    var (target, route) = await ResolveRedirectAsync(context).ConfigureAwait(false);
                    if (context.Result != null) return;
                    if (route != null)
                    {
                        // Jellyfin fetches a relayed original itself, without the
                        // player's play session, so the relay cannot name the
                        // session; this request can.
                        FederationPlaybackRoutes.Record(RemoteMediaPath.QueryValue(context.HttpContext.Request.Query, "PlaySessionId"), route);
                    }

                    if (target != null)
                    {
                        // The URL carries an item-scoped token; never log it.
                        _logger.LogInformation("[Federation] Direct-play request for federated item {ItemId} sent straight to the friend's server", context.ActionArguments["itemId"]);
                        context.HttpContext.Response.Headers.CacheControl = "private, no-store";
                        context.HttpContext.Response.Headers["Referrer-Policy"] = "no-referrer";
                        context.Result = new RedirectResult(target, permanent: false);
                        return;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "[Federation] Direct-play redirect check failed; letting Jellyfin serve the request");
                }
            }

            await next().ConfigureAwait(false);
        }

        /// <summary>
        /// The URL to redirect a static stream request to, or null when the source
        /// must stay with Jellyfin: only a remote Http source on a peer's
        /// DirectStream gateway, and only when the redirect keeps the request's
        /// scheme (ExoPlayer, for one, refuses cross-protocol redirects by default).
        /// A friend known by a private address is only given to a player on the
        /// same network (<see cref="PlayerReach.PlayerCanOpen"/>).
        /// </summary>
        internal static string? RedirectTarget(MediaSourceInfo? source, string requestScheme, System.Net.IPAddress? client)
            => RedirectTarget(source, requestScheme) is { } target && PlayerReach.PlayerCanOpen(target, client) ? target : null;

        /// <summary>The scheme and gateway part of the rule, without the player's address.</summary>
        internal static string? RedirectTarget(MediaSourceInfo? source, string requestScheme)
        {
            if (source is not { IsRemote: true, Protocol: MediaProtocol.Http }
                || string.IsNullOrEmpty(source.Path)
                || !Uri.TryCreate(source.Path, UriKind.Absolute, out var uri)
                || !uri.AbsolutePath.Contains("/Plugins/Federation/DirectStream/", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(uri.Scheme, requestScheme, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return source.Path;
        }

        /// <summary>
        /// The route an unconverted (static) request for a friend's title takes:
        /// straight to the friend when redirected, otherwise through this server
        /// unchanged (Jellyfin fetches the original itself, whether from this plugin's
        /// loopback relay or a gateway it could not redirect to). Null for anything else.
        /// </summary>
        internal static string? ObservedRoute(MediaSourceInfo? source, string? redirectTarget)
        {
            if (redirectTarget != null)
            {
                return FederatedRoute.Direct;
            }

            return source is { Protocol: MediaProtocol.Http } && !string.IsNullOrEmpty(source.Path)
                ? FederatedRoute.Relay
                : null;
        }

        /// <summary>
        /// The client scheme after Jellyfin's trusted-proxy middleware has processed
        /// any forwarding headers.
        /// </summary>
        internal static string RequestScheme(HttpRequest request) => request.Scheme;

        // Moonfin's native Android Media3 reader follows HTTP to HTTPS.
        // A local HTTP login can therefore reach a public HTTPS owner. Keep
        // the conservative behavior for other players and never downgrade.
        internal static string? PlayerTarget(MediaSourceInfo? source, HttpRequest request, AuthorizationInfo info)
        {
            var client = request.HttpContext.Connection.RemoteIpAddress;
            var scheme = RequestScheme(request);
            var normal = RedirectTarget(source, scheme, client);
            if (normal != null || scheme != Uri.UriSchemeHttp || !info.IsAuthenticated
                || !(string.Equals(info.Client, "Moonfin for Android TV", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(info.Client, "Moonfin for Android", StringComparison.OrdinalIgnoreCase))
                || FederationRemoteTranscodeFilter.IsBrowser(request, info)
                || request.Headers.Keys.Any(k =>
                    k.Contains("authorization", StringComparison.OrdinalIgnoreCase)
                    || k.Contains("token", StringComparison.OrdinalIgnoreCase)
                    || k.Contains("cookie", StringComparison.OrdinalIgnoreCase)
                    || k.Contains("api-key", StringComparison.OrdinalIgnoreCase))
                || RedirectTarget(source, Uri.UriSchemeHttps, client) is not { } upgrade
                || PlayerReach.IsPrivateAddress(upgrade)
                || !Uri.TryCreate(upgrade, UriKind.Absolute, out var target)
                || target.UserInfo.Length != 0 || target.Fragment.Length != 0) return normal;

            var args = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(target.Query);
            if (!args.TryGetValue("token", out var grant) || grant.Count != 1 || string.IsNullOrEmpty(grant[0])
                || args.Keys.Any(k => k.ToLowerInvariant() is not ("token" or "mediasourceid" or "audio" or "capmbps" or "maxheight")))
                return null;
            return upgrade;
        }

        private static bool IsStaticMediaStream(ActionExecutingContext context)
        {
            var values = context.ActionDescriptor.RouteValues;
            if (!values.TryGetValue("controller", out var controller)
                || !values.TryGetValue("action", out var action))
            {
                return false;
            }

            var video = string.Equals(controller, "Videos", StringComparison.OrdinalIgnoreCase)
                && action is "GetVideoStream" or "GetVideoStreamByContainer";
            var audio = string.Equals(controller, "Audio", StringComparison.OrdinalIgnoreCase)
                && action is "GetAudioStream" or "GetAudioStreamByContainer";
            return (video || audio)
                && context.ActionArguments.TryGetValue("static", out var isStatic) && isStatic is true
                && !(context.ActionArguments.TryGetValue("liveStreamId", out var live) && live is string { Length: > 0 })
                && context.ActionArguments.TryGetValue("itemId", out var id) && id is Guid;
        }

        private async Task<(string? Target, string? Route)> ResolveRedirectAsync(ActionExecutingContext context)
        {
            var itemId = (Guid)context.ActionArguments["itemId"]!;
            var item = _library.GetItemById(itemId);
            var requestedSource = context.ActionArguments.TryGetValue("mediaSourceId", out var requestedId) ? requestedId as string : null;
            if (item == null)
            {
                return (null, null);
            }

            // A static audio request must name an actual audio item. The
            // universal audio negotiation endpoint still belongs to Jellyfin.
            if (string.Equals(context.ActionDescriptor.RouteValues["controller"], "Audio", StringComparison.OrdinalIgnoreCase)
                && item is not MediaBrowser.Controller.Entities.Audio.Audio) return (null, null);

            if (FederationLibraryManager.GetFederationKey(item) == null
                && (OwnedTitleFriendCopies.Shared.IsEmpty
                    || string.IsNullOrEmpty(requestedSource)
                    || (Guid.TryParse(requestedSource, out var asGuid) && asGuid == itemId)))
            {
                // A title this server owns, playing its own file. Only a request
                // naming another source can be a friend's copy offered beside it
                // (see OwnedTitleFriendCopies); the provider decides whether it is.
                return (null, null);
            }

            var info = await _authorization.GetAuthorizationInfo(context.HttpContext).ConfigureAwait(false);
            if (info == null || !info.IsAuthenticated)
            {
                return (null, null);
            }

            var viewer = new LocalPlaybackViewer(info);
            if (viewer.Denied(context)) return (null, null);
            var user = info.User ?? (info.UserId != Guid.Empty ? _users.GetUserById(info.UserId) : null);
            if (user == null || _library.GetItemById<BaseItem>(itemId, user) == null)
            {
                return (null, null);
            }

            var auto = (string.IsNullOrEmpty(requestedSource) || (Guid.TryParse(requestedSource, out var selected) && selected == itemId))
                && FederationLibraryManager.GetFederationKey(item) != null;
            var guard = auto ? ViewerCopyBinding.Shared.GuardRange(context.HttpContext, user.Id, info.DeviceId, itemId) : null;
            MediaSourceInfo? source;
            try
            {
                var pending = auto && _mediaSources is FederationMediaSourceManager manager && !string.IsNullOrEmpty(requestedSource)
                    ? manager.GetSelectedSourcesAsync(item, user, requestedSource, false, context.HttpContext.RequestAborted)
                    : _mediaSources.GetPlaybackMediaSources(item, user, false, false, context.HttpContext.RequestAborted);
                var waited = !pending.IsCompleted;
                var sources = await pending.ConfigureAwait(false);
                if (viewer.Denied(context, waited)) return (null, null);
                source = string.IsNullOrEmpty(requestedSource)
                    ? sources.FirstOrDefault()
                    : sources.FirstOrDefault(s => string.Equals(s.Id, requestedSource, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception) when (guard != null) { source = null; }
            if (guard != null && (source == null || !ReferenceEquals(guard.Verified, source)))
            {
                // Never send the old file's offset to a fallback owner. A
                // fresh PlaybackInfo call can choose another copy safely.
                context.HttpContext.Response.Headers.CacheControl = "private, no-store";
                context.Result = new StatusCodeResult(StatusCodes.Status503ServiceUnavailable);
                return (null, null);
            }
            var target = PlayerTarget(source, context.HttpContext.Request, info);
            return (target, ObservedRoute(source, target));
        }
    }
}
