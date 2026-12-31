using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Federation.Configuration;

public sealed record ImportPreviewRequest(string LocalLibraryName);

[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("Plugins/Federation/ImportPreview")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ImportPreviewController(FederationSyncService sync) : ControllerBase
{
    [HttpPost]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Preview([FromBody] ImportPreviewRequest request, CancellationToken cancellationToken)
    {
        // Only the name is accepted. The server, library IDs and filters always come from saved settings.
        if (string.IsNullOrWhiteSpace(request?.LocalLibraryName)) return BadRequest();
        var config = Plugin.Instance?.Configuration;
        var matches = config?.LibraryMappings?.Where(m => m.Enabled && m.LocalLibraryName == request.LocalLibraryName).Take(2).ToArray();
        if (matches?.Length > 1) return Conflict();
        var mapping = matches?.FirstOrDefault();
        if (config == null || mapping?.RemoteLibrarySources is not { Count: > 0 }) return BadRequest();
        return Ok(await sync.PreviewImportAsync(mapping, config, cancellationToken).ConfigureAwait(false));
    }
}
