using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.Federation.Configuration;

/// <summary>Admin-only scheduling hints for a saved friend TV library.</summary>
[ApiController]
[Route("Plugins/Federation/Starter")]
public sealed class StarterImportController(
    FederationSyncService sync, IRemoteServerClientFactory clients, IHostApplicationLifetime lifetime) : ControllerBase
{
    private const int PageSize = 25;

    [HttpGet("Series")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> Series([FromQuery] string serverId, [FromQuery] string remoteLibraryId,
        [FromQuery] string localLibraryName, CancellationToken token, [FromQuery] int startIndex = 0)
    {
        if (startIndex is < 0 or > 100000) return BadRequest();
        var server = StarterSelection.Resolve(serverId, remoteLibraryId, localLibraryName);
        if (server == null) return NotFound();
        var client = clients.GetClient(server);
        if (client == null) return StatusCode(503);
        var rows = await client.GetItemsAsync(mediaType: "Series", parentId: remoteLibraryId,
            startIndex: startIndex, limit: PageSize, sortBy: "DateCreated", slim: true, cancellationToken: token)
            .ConfigureAwait(false);
        if (rows == null || rows.Count > PageSize || !client.CurrentPairing ||
            StarterSelection.Resolve(serverId, remoteLibraryId, localLibraryName) == null) return StatusCode(503);
        return Ok(new
        {
            items = rows.Where(x => x.Type == BaseItemKind.Series && PeerCatalogPage.IsOwned(x))
                .Select(x => new { id = x.Id, name = x.Name, year = x.ProductionYear }).ToArray(),
            hasMore = (rows as PeerCatalogPage.RemoteItemPage)?.HasMore ?? (rows.Count == PageSize)
        });
    }

    public sealed record RequestBody(string ServerId, string RemoteLibraryId, string LocalLibraryName, Guid SeriesId);

    [HttpPost("Prioritize")]
    [Authorize(Policy = "RequiresElevation")]
    public async Task<IActionResult> Prioritize([FromBody] RequestBody request, CancellationToken token)
    {
        var server = StarterSelection.Resolve(request.ServerId, request.RemoteLibraryId, request.LocalLibraryName);
        if (server == null || request.SeriesId == Guid.Empty) return NotFound();
        var client = clients.GetClient(server);
        if (client == null) return StatusCode(503);
        // Use the owner's episode order to choose an ID only. Details and ancestry
        // must still come from the ordinary indexed import of the selected library.
        var rows = await client.GetItemsAsync(mediaType: "Episode", parentId: request.SeriesId.ToString("N"),
            limit: 25, sortBy: "EpisodeOrder", slim: true, cancellationToken: token).ConfigureAwait(false);
        if (rows == null || rows.Count > 25 || !client.CurrentPairing)
            return Ok(new { success = false, message = "Your friend could not return the episode list. Retry when connected." });
        var first = StarterSelection.FirstEpisode(rows, request.SeriesId);
        if (first == null)
            return Ok(new { success = false, message = "No numbered episode was found in the first 25 shared entries. Normal import is unchanged." });
        token.ThrowIfCancellationRequested();
        var selection = new StarterSelection(request.ServerId, request.RemoteLibraryId,
            request.LocalLibraryName, request.SeriesId, first.Id);
        var success = sync.QueueStarter(selection, lifetime.ApplicationStopping);
        return Ok(new
        {
            success,
            message = success
                ? "First numbered episode prioritized for this indexed import. It will be added after series details if eligible. The rest continues in the background."
                : "This import is busy, finishing, or already has a priority request. Check progress and retry after it finishes."
        });
    }
}
