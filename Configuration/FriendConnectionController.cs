using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Federation.Configuration;

[ApiController]
[Route("Plugins/Federation/Friends")]
public sealed class FriendConnectionController : ControllerBase
{
    public sealed record Address(string? Url);

    // Before exchanging credentials advertise only the invitation protocol.
    // No identity, version, callback target or information about other friends.
    [AllowAnonymous]
    [HttpGet("Protocol")]
    public IActionResult Protocol()
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(new FriendConnectionCheck.Protocol(FriendConnectionCheck.InvitationProtocol));
    }

    [Authorize(Policy = "RequiresElevation")]
    [HttpPost("Check")]
    public async Task<IActionResult> Check([FromBody] Address address, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        var plugin = Plugin.Instance;
        if (plugin == null) return StatusCode(503);

        FriendConnectionCheck.LocalState Current(string url)
        {
            var dashboard = $"{Request.Scheme}://{Request.Host}{Request.PathBase}";
            lock (plugin.SharingLock)
                return FriendConnectionCheck.ReadLocalState(plugin.Configuration, url, dashboard);
        }

        // Use a fresh transport for this explicit check. Do not reuse a friend's
        // credentials, cookies, open connections or previously validated TLS session.
        using var client = new System.Net.Http.HttpClient(FederationHttp.Handler(useCookies: false));
        return Ok(await FriendConnectionCheck.RunAsync(client, address.Url, Current, cancellationToken).ConfigureAwait(false));
    }
}
