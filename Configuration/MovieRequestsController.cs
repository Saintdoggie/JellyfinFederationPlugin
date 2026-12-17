using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Federation.Configuration;

[ApiController]
[Authorize]
[Route("Plugins/Federation")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(4096)]
public sealed class MovieRequestsController(IAuthorizationContext authorization, MovieRequestService requests) : ControllerBase
{
    [Authorize(Policy = "RequiresElevation")]
    [HttpGet("MovieRequests/Admin")]
    public IActionResult Admin() => Guard(() => Ok(requests.Admin()));

    [Authorize(Policy = "RequiresElevation")]
    [HttpPost("MovieRequests/Policy")]
    public IActionResult Policy([FromBody] MovieRequestPolicy input) => Guard(() => { requests.SetPolicy(input); return NoContent(); });

    [Authorize(Policy = "RequiresElevation")]
    [HttpPost("MovieRequests/Decide")]
    public IActionResult Decide([FromBody] MovieRequestDecision input) => Guard(() => { requests.Decide(input); return NoContent(); });

    [HttpPost("MovieRequests/Search")]
    public Task<IActionResult> Search([FromBody] MovieTitle film) => Viewer(async (user, ct) =>
        Ok(await requests.SearchAsync(user, film, ct).ConfigureAwait(false)));

    [HttpPost("MovieRequests/Submit")]
    public Task<IActionResult> Submit([FromBody] MovieRequestSubmit input) => Viewer(async (user, ct) =>
        Ok(await requests.SubmitAsync(user, input, ct).ConfigureAwait(false)));

    [HttpGet("MovieRequests")]
    public Task<IActionResult> Mine() => Viewer(async (user, ct) => Ok(await requests.MineAsync(user, ct).ConfigureAwait(false)));

    [HttpPost("MovieRequests/{id:guid}/Seen")]
    public Task<IActionResult> Seen(Guid id) => Viewer((user, _) =>
    {
        requests.Seen(user, id);
        return Task.FromResult<IActionResult>(NoContent());
    });

    private async Task<IActionResult> Viewer(Func<Guid, CancellationToken, Task<IActionResult>> action)
    {
        try
        {
            var info = await authorization.GetAuthorizationInfo(HttpContext).ConfigureAwait(false);
            if (info?.IsAuthenticated != true || (info.User?.Id ?? info.UserId) == Guid.Empty) return Unauthorized();
            var id = info.User?.Id ?? info.UserId;
            if (!requests.Allowed(id)) return StatusCode(403);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(18));
            var result = await action(id, timeout.Token).ConfigureAwait(false);
            return requests.Allowed(id) ? result : StatusCode(403);
        }
        catch (MovieRequestFailure e) { return StatusCode(e.Status); }
        catch (Exception) { return StatusCode(503); }
    }

    [AllowAnonymous]
    [HttpPost("Peer/MovieRequests")]
    public IActionResult Peer([FromBody] MovieRequestMessage message) => Guard(() =>
    {
        var caller = FederationTokenAuth.ResolveCaller(Request);
        if (caller == null) return Unauthorized();
        if (caller.Paired && Services.Pairing.PairedLinkContext.FriendId(Request) != caller.Id) return StatusCode(403);
        return Ok(requests.Receive(caller, message));
    });

    private IActionResult Guard(Func<IActionResult> action)
    {
        try { return action(); }
        catch (MovieRequestFailure e) { return StatusCode(e.Status); }
        catch (Exception) { return StatusCode(503); }
    }
}
