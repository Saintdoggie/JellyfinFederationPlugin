using Jellyfin.Plugin.Federation.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Federation.Configuration;

/// <summary>Local observations only. No user, server selector or diagnostic target supplied by the client.</summary>
[ApiController]
[Route("Plugins/Federation/Health")]
[Authorize(Policy = "RequiresElevation")]
public sealed class FederationHealthController(FederationHealthService health) : ControllerBase
{
    [HttpGet]
    public IActionResult Snapshot()
    {
        Response.Headers.CacheControl = "private, no-store";
        var servers = Plugin.Instance?.Configuration?.RemoteServers;
        return servers == null ? StatusCode(503) : Ok(health.Snapshot(servers.ToArray()));
    }
}
