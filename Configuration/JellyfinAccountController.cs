using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Configuration;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Federation.Api;

[ApiController]
[Route("Plugins/Federation/JellyfinAccounts")]
[Authorize(Policy = "RequiresElevation")]
public sealed class JellyfinAccountController : ControllerBase
{
    private readonly JellyfinAccountCatalogProvider _provider;
    public JellyfinAccountController(JellyfinAccountCatalogProvider provider) => _provider = provider;

    [HttpPost]
    public async Task<IActionResult> Add([FromBody] AccountLogin body, CancellationToken ct)
    {
        if (body == null || !body.OwnerAllowsFederation || !JellyfinAccountCatalogProvider.ValidAddress(body.Url) || string.IsNullOrWhiteSpace(body.Username))
            return BadRequest(new { error = "Enter the server owner's approved address and username. Use HTTPS for internet servers." });
        var config = Plugin.Instance?.Configuration;
        if (config == null) return BadRequest(new { error = "Plugin not initialized." });
        var url = body.Url.TrimEnd('/');
        if (config.RemoteServers.Any(s => string.Equals(s.Url.TrimEnd('/'), url, StringComparison.OrdinalIgnoreCase)))
            return BadRequest(new { error = "This server is already connected." });
        var server = await _provider.LoginAsync(url, body.Username, body.Password ?? string.Empty, ct).ConfigureAwait(false);
        if (server == null) return BadRequest(new { error = "Sign-in failed. Use an ordinary playback-enabled Jellyfin account and check the address and credentials." });
        config.RemoteServers.Add(server);
        Plugin.Instance!.SaveConfiguration();
        return Ok(new { success = true, server = FederationServerPresentation.Sanitize(server, null) });
    }

    public sealed record AccountLogin(string Url, string Username, string? Password, bool OwnerAllowsFederation);
}
