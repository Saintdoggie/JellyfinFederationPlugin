using System;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Federation.Configuration;

[ApiController]
[Authorize]
[Route("Plugins/Federation/Adaptive")]
public sealed class AdaptivePlaybackController : ControllerBase
{
    private readonly IAuthorizationContext _authorization;
    private readonly IUserManager _users;
    private readonly ILibraryManager _library;
    private readonly FederationLibraryManager _manager;
    private readonly RemoteAccessControlService _access;
    private readonly AdaptiveSourceRanking _ranking;
    private readonly AdaptivePreparationGate _preparations;
    private readonly MediaBrowser.Controller.SyncPlay.ISyncPlayManager? _sync;
    private readonly LinkSpeedHistory? _speeds;
    private readonly TranscodePlacementService? _placement;
    private readonly FederationBandwidthAllocator? _bandwidth;

    public AdaptivePlaybackController(IAuthorizationContext authorization, IUserManager users, ILibraryManager library,
        FederationLibraryManager manager, RemoteAccessControlService access, AdaptiveSourceRanking ranking, AdaptivePreparationGate preparations,
        MediaBrowser.Controller.SyncPlay.ISyncPlayManager? sync = null, LinkSpeedHistory? speeds = null,
        TranscodePlacementService? placement = null, FederationBandwidthAllocator? bandwidth = null)
    {
        _authorization = authorization; _users = users; _library = library; _manager = manager;
        _access = access; _ranking = ranking; _preparations = preparations; _sync = sync;
        _speeds = speeds; _placement = placement; _bandwidth = bandwidth;
    }

    private Jellyfin.Database.Implementations.Entities.User? Viewer(AuthorizationInfo? info)
        => info?.User ?? (info?.UserId is { } id && id != Guid.Empty ? _users.GetUserById(id) : null);

    private async Task<Jellyfin.Database.Implementations.Entities.User?> UserAsync()
        => Viewer(await _authorization.GetAuthorizationInfo(HttpContext).ConfigureAwait(false));

    [HttpGet("Hls")]
    [AllowAnonymous]
    public IActionResult Hls()
    {
        var stream = typeof(AdaptivePlaybackController).Assembly.GetManifestResourceStream("Jellyfin.Plugin.Federation.Web.vendor.hls.light.min.js");
        return stream == null ? NotFound() : File(stream, "application/javascript");
    }

    /// <summary>Cache-only ranking, no polling of upstream servers and no credential-bearing paths.</summary>
    [HttpGet("{itemId:guid}/Sources")]
    public async Task<IActionResult> Sources(Guid itemId)
    {
        Response.Headers.CacheControl = "private, no-store";
        var info = await _authorization.GetAuthorizationInfo(HttpContext).ConfigureAwait(false);
        var user = Viewer(info);
        if (user == null) return Unauthorized();
        var trial = Request.Headers["X-Federation-Trial-Session"];
        var trialSession = info is { IsAuthenticated: true } && trial.Count == 1 ? trial[0] : null;
        var config = Plugin.Instance?.Configuration;
        if (config?.EnableAdaptivePlayback != true) return NotFound();
        var item = _library.GetItemById(itemId);
        if (item == null || !item.IsVisible(user, false)
            || !_library.GetItemList(new InternalItemsQuery(user) { ItemIds = new[] { itemId }, Recursive = true, Limit = 1 }).Any()) return NotFound();
        var key = FederationLibraryManager.GetFederationKey(item);
        var entry = key == null ? null : _manager.Cache.GetEntryByKey(key);
        if (entry == null || entry.ItemType is not ("Movie" or "Episode")) return NotFound();
        var grouped = _sync?.IsUserActive(user.Id) == true;
        var selector = Request.Query["MediaSourceId"].ToString();
        var automatic = config.UseSingleUpgrade && _sync != null && !grouped && entry.SplitFromKey == null
            && (selector.Length == 0 || Guid.TryParse(selector, out var selected) && selected == itemId)
            && user.Id != Guid.Empty && !user.HasPermission(PermissionKind.IsDisabled)
            && user.HasPermission(PermissionKind.EnableMediaPlayback)
            && user.HasPermission(PermissionKind.EnableVideoPlaybackTranscoding)
            && user.HasPermission(PermissionKind.EnableAudioPlaybackTranscoding);
        var visible = entry.GetSourcesSnapshot()
            .Select(source => (Source: source, Server: _manager.GetServer(source.ServerId)))
            .Where(p => p.Server is { Enabled: true }
                && !LinkCatalog.IsHiddenLinkedSource(p.Server)
                && FederationItemPersistenceService.AvailabilityOverride?.IsOffline(p.Source.ServerId) != true
                && _access.IsAllowed(p.Server, user.Id, entry.MappingName, p.Source.RemoteItemId))
            .Select(p => (p.Source, p.Server, Bitrate: p.Source.Bitrate is > 0 ? p.Source.Bitrate.Value
                : p.Source.MediaStreams?.Where(s => s.BitRate is > 0).Sum(s => (long)s.BitRate!.Value) ?? 0))
            .Select(p =>
            {
                var server = p.Server!;
                var timeline = !grouped && server is { Kind: ServerKind.Jellyfin, IsThroughLink: false }
                    ? PlaybackRecoveryIdentity.AdaptiveTag(p.Source) : string.Empty;
                var useOwner = config.UseFriendsTranscoders && (!config.SmartTranscodePlacement
                    || _placement?.Last(server.Id, itemId)?.FriendConverts == true);
                var evidence = SingleUpgradeSource.Describe(p.Source, server, entry.ItemType, user.Id,
                    automatic && !EditionIdentity.Conflicts(entry.Metadata.ProviderIds, p.Source.ProviderIds),
                    useOwner, timeline, p.Bitrate);
                var cap = _manager.GetEffectiveWanCapMbps(server);
                var budget = _ranking.BudgetFor(server.Id, _manager.BandwidthMonitor, _speeds, cap);
                var manual = server.WanCapMode == WanCapMode.Manual && cap is > 0 ? cap : null;
                return (p.Source, Server: server, p.Bitrate, Evidence: evidence, Cap: cap, Budget: budget, Manual: manual);
            }).ToArray();
        var eligible = SingleUpgradeSource.Eligible(visible.Select(p => p.Evidence));
        var sources = visible.Select(p => new
            {
                Id = FederationMediaSourceProvider.BuildSourceId(p.Source),
                StaticIdentity = p.Source.ServerId + ":" + p.Source.RemoteItemId.ToString("N"),
                Name = p.Server.Name,
                p.Evidence.TimelineId,
                TimelineName = p.Source.TimelineName,
                RunTimeTicks = p.Source.RunTimeTicks,
                p.Bitrate,
                p.Evidence.Width,
                p.Evidence.Height,
                p.Evidence.OwnerKey,
                p.Evidence.CanConvert,
                MaxHeight = p.Cap is > 0 ? Math.Max(0, p.Server.WanMaxHeight) : 0,
                ConfiguredCapMbps = p.Manual,
                BudgetMbps = p.Budget,
                TrialHeadroomMbps = eligible.Auto.Contains(p.Source)
                    ? _bandwidth?.TrialHeadroomMbps(p.Server.Id, p.Budget ?? p.Manual, user.Id, info?.DeviceId, trialSession)
                    : null,
                AutoEligible = eligible.Auto.Contains(p.Source),
                FallbackEligible = eligible.Fallback.Contains(p.Source),
                Score = _ranking.Score(p.Server, p.Bitrate,
                    p.Source.MediaStreams?.Where(s => s.Type == MediaStreamType.Video).Select(s => s.Height.GetValueOrDefault()).DefaultIfEmpty(0).Max() ?? 0,
                    p.Cap),
                Streams = p.Source.MediaStreams?.Where(s => s.Type is MediaStreamType.Audio or MediaStreamType.Subtitle)
                    .Select(s => new { s.Index, Type = s.Type.ToString(), s.Language, s.Title, s.IsDefault, s.IsForced, s.IsHearingImpaired, s.Channels })
            }).OrderByDescending(p => p.Score).ToArray();
        return Ok(new { Sources = sources, SingleUpgrade = config.UseSingleUpgrade });
    }

    [HttpPost("Preparation")]
    public async Task<IActionResult> Prepare()
    {
        var user = await UserAsync().ConfigureAwait(false);
        if (user == null) return Unauthorized();
        if (Plugin.Instance?.Configuration.EnableAdaptivePlayback != true) return NotFound();
        if (_sync?.IsUserActive(user.Id) == true) return Conflict();
        var lease = _preparations.Acquire(user.Id);
        return lease.HasValue ? Ok(new { Lease = lease.Value }) : StatusCode(429);
    }

    [HttpDelete("Preparation/{lease:guid}")]
    public async Task<IActionResult> Release(Guid lease)
    {
        var user = await UserAsync().ConfigureAwait(false);
        if (user == null) return Unauthorized();
        _preparations.Release(user.Id, lease);
        return NoContent();
    }

    [HttpDelete("Trial/{playSessionId}")]
    public async Task<IActionResult> ReleaseTrial(string playSessionId)
    {
        Response.Headers.CacheControl = "private, no-store";
        var info = await _authorization.GetAuthorizationInfo(HttpContext).ConfigureAwait(false);
        if (info is not { IsAuthenticated: true } || info.UserId == Guid.Empty) return Unauthorized();
        // Also accept cleanup after the feature is disabled. The response
        // never reveals whether another account or device has a reservation.
        _bandwidth?.ReleaseTrial(playSessionId, info.UserId, info.DeviceId);
        return NoContent();
    }
}
