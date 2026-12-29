using System;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Federation.Services;

// Local playback permission is distinct from title visibility and the owner's
// sharing rules. Capture the authenticated viewer once, before any peer waits.
internal readonly struct LocalPlaybackViewer(AuthorizationInfo? authorization)
{
    private readonly Guid _id = authorization?.UserId ?? Guid.Empty;

    internal bool Allowed(HttpContext? afterWait = null)
    {
        // Preserve the existing internal/ffmpeg and API-key paths. Those have
        // no local viewer and retain their own grant and sharing checks.
        if (_id == Guid.Empty) return authorization?.User == null;
        if (authorization is not { IsAuthenticated: true } || !Permitted(authorization.User)) return false;
        if (afterWait == null) return true;

        // Jellyfin caches AuthorizationInfo for the entire HTTP request.
        // Re-read the account after waiting for a peer, once per batch, never
        // once per title copy. Warm synchronous lookups need no extra read.
        try
        {
            var users = afterWait.RequestServices?.GetService<IUserManager>();
            return users == null || Permitted(users.GetUserById(_id));
        }
        catch (Exception)
        {
            return false;
        }
    }

    private bool Permitted(User? current)
        => current != null && current.Id == _id && !current.HasPermission(PermissionKind.IsDisabled)
            && current.HasPermission(PermissionKind.EnableMediaPlayback);

    internal bool Denied(ActionExecutingContext context, bool afterWait = false)
    {
        if (Allowed(afterWait ? context.HttpContext : null)) return false;
        context.HttpContext.Response.Headers.CacheControl = "private, no-store";
        context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
        return true;
    }
}
