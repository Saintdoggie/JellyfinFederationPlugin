using System;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Federation.Api;

public sealed record PlaybackCacheSettings(int? BudgetMiB, bool? NextEpisode = null);

public partial class FederationController
{
    [HttpGet("Settings/PlaybackCache")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult GetPlaybackCacheSettings()
        => Ok(new PlaybackCacheSettings(Plugin.Instance?.Configuration.PlaybackCacheMiB ?? 0,
            Plugin.Instance?.Configuration.PlaybackCacheNextEpisode == true));

    [HttpPost("Settings/PlaybackCache")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult SetPlaybackCacheSettings([FromBody] PlaybackCacheSettings? settings)
    {
        if (settings?.BudgetMiB is not (0 or 4 or 8 or 16 or 32 or 64)
            || (settings.BudgetMiB == 0 && settings.NextEpisode == true)) return BadRequest();
        if (Plugin.Instance is not { } plugin) return StatusCode(503);
        try { plugin.UpdatePlaybackCache(settings.BudgetMiB.Value, settings.NextEpisode); }
        catch (Exception) { return StatusCode(503); }
        if (!Services.PlaybackCacheEpisodes.Enabled) Services.PlaybackCacheEpisodes.ClearUploads();
        _streamHandler?.RefreshPlaybackCache();
        return GetPlaybackCacheSettings();
    }
}
