using System;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Federation.Configuration;

internal static class BackupRegistration
{
    internal static void AddLibraryBackup(this IServiceCollection services)
    {
        services.AddSingleton<BackupPolicies>();
        services.AddSingleton<BackupCatalog>();
        services.AddSingleton<BackupStorage>();
        services.AddSingleton(sp => new LibraryBackupService(sp.GetRequiredService<BackupPolicies>(), sp.GetRequiredService<BackupCatalog>(),
            sp.GetRequiredService<BackupStorage>(), Busy(sp)));
        services.AddHostedService(sp => sp.GetRequiredService<LibraryBackupService>());
        services.AddSingleton(sp => new BackupSource(sp.GetRequiredService<BackupPolicies>(), sp.GetRequiredService<ILibraryManager>(),
            sp.GetRequiredService<IUserManager>(), sp.GetRequiredService<FederationPeerAccessService>(), sp.GetRequiredService<FederationPlaybackTokenService>(),
            sp.GetRequiredService<FriendDataLimits>(), Busy(sp)));
    }

    private static Func<bool> Busy(IServiceProvider sp)
    {
        var sessions = sp.GetRequiredService<ISessionManager>();
        var limits = sp.GetRequiredService<FriendDataLimits>();
        return () => sessions.Sessions.Any(s => s.NowPlayingItem != null)
            || Plugin.Instance!.Configuration.RemoteServers.Any(p => BackupPolicies.Direct(p) && limits.ActiveStreams(p.FederationId) > 0);
    }
}

public sealed record BackupEdit(string Handle, Guid Revision, BackupOptions Options, int Offset = 0, bool Choices = false);

[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("Plugins/Federation/Backup")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class BackupController(IAuthorizationContext authorization, IUserManager users, BackupPolicies policies,
    BackupCatalog catalog, BackupStorage storage, LibraryBackupService worker) : ControllerBase
{
    private async Task<Guid> Admin()
    {
        var info = await authorization.GetAuthorizationInfo(HttpContext).ConfigureAwait(false);
        var id = info?.User?.Id ?? info?.UserId ?? Guid.Empty;
        return info?.IsAuthenticated == true && id != Guid.Empty && BackupTitle.Admin(users, id, false) ? id : Guid.Empty;
    }

    private static string Handle(RemoteServer peer, Guid admin) => BackupPolicies.Hash(BackupPolicies.Handle(peer), admin.ToString("N"));

    [HttpGet]
    public async Task<IActionResult> Settings()
    {
        try
        {
            var admin = await Admin().ConfigureAwait(false);
            if (admin == Guid.Empty) return StatusCode(403);
            var peers = Plugin.Instance!.Configuration.RemoteServers.Where(BackupPolicies.Direct).Take(128).Select(peer =>
            {
                var grant = policies.For(peer);
                var handle = Handle(peer, admin);
                return new
                {
                    Handle = handle, Name = BackupCatalog.Label(peer.Name, "Friend " + handle[..8]),
                    Revision = grant?.Revision ?? Guid.Empty, Options = grant?.Options ?? new BackupOptions(),
                    Status = worker.Status(grant), CanGrant = peer.AllowDownloads && peer.AllowBulkDownloads && LinkCatalog.SendsThere(peer),
                    CanPull = catalog.CanPull(peer, admin),
                    Libraries = BackupCatalog.Libraries(peer).Take(128).Select(l => new { l.Id, Name = BackupCatalog.Label(l.Name, "Library " + l.Id[..8]) }).ToArray()
                };
            }).ToArray();
            return Ok(new { Peers = peers });
        }
        catch (Exception) { return StatusCode(503); }
    }

    [HttpPost("Preview")]
    [RequestSizeLimit(16384)]
    public Task<IActionResult> Preview([FromBody] BackupEdit input) => Apply(input, false);

    [HttpPost]
    [RequestSizeLimit(16384)]
    public Task<IActionResult> Save([FromBody] BackupEdit input) => Apply(input, true);

    private async Task<IActionResult> Apply(BackupEdit input, bool save)
    {
        try
        {
            if (input?.Options?.Valid != true || !BackupPolicies.IsHash(input.Handle) || input.Offset is < 0 or > 1000000) return BadRequest();
            var admin = await Admin().ConfigureAwait(false);
            if (admin == Guid.Empty) return StatusCode(403);
            var peer = Plugin.Instance!.Configuration.RemoteServers.SingleOrDefault(p => BackupPolicies.Direct(p) && Handle(p, admin) == input.Handle);
            if (peer == null) return NotFound();
            var options = input.Options;
            if ((!save || options.Pull) && !catalog.CanPull(peer, admin)) return StatusCode(403);
            if (save)
            {
                if (options.AllowBackup && (!peer.AllowDownloads || !peer.AllowBulkDownloads || !LinkCatalog.SendsThere(peer))) return StatusCode(403);
                var previous = policies.For(peer);
                var added = options.Selections.Except(previous?.Options.Selections ?? []).ToArray();
                if (added.Length != 0 && !catalog.Known(peer, admin, added)) return BadRequest();
                string? receiverKey = null;
                if (options.AllowBackup)
                {
                    receiverKey = previous?.ReceiverKey ?? await BackupIdentity.FetchAsync(peer, HttpContext.RequestAborted).ConfigureAwait(false);
                    if (receiverKey == null) return StatusCode(503);
                    if (await Admin().ConfigureAwait(false) != admin || HttpContext.RequestAborted.IsCancellationRequested) return StatusCode(403);
                }
                if (Handle(peer, admin) != input.Handle || !policies.Save(peer, admin, options, input.Revision, receiverKey)) return Conflict();
                return Ok(new { Revision = policies.For(peer)!.Revision });
            }
            var page = catalog.Page(peer, admin, input.Choices ? null : options.Selections, input.Offset);
            var files = BackupStorage.Files();
            var used = files.Sum(f => f.Length);
            var budget = used;
            var rows = page.Select(row =>
            {
                var done = BackupStorage.Complete(files, row);
                var saved = files.Where(f => f.Extension is ".replica" or ".partial" && f.Name.StartsWith(row.CopyKey + ".", StringComparison.Ordinal)).Sum(f => f.Length);
                var needed = Math.Max(0, row.Size - saved);
                var status = done ? "exists" : row.Duplicate ? "duplicate" : row.Size <= 0 ? "unknown"
                    : row.Size > BackupSource.Maximum || saved > row.Size ? "changed"
                    : !storage.Fits(options, used, budget - used + needed) ? "space" : saved > 0 ? "resume" : "eligible";
                if (status is "eligible" or "resume") budget += needed;
                return new { row.Title, row.Label, row.Mapping, row.Size, Status = status, Saved = saved, Record = row.CopyKey };
            }).ToArray();
            if (Handle(peer, admin) != input.Handle || !catalog.CanPull(peer, admin)) return StatusCode(403);
            return Ok(new { Rows = rows, Used = used, Planned = budget - used, Next = page.Length == BackupCatalog.PageSize ? input.Offset + page.Length : 0 });
        }
        catch (Exception) { return StatusCode(503); }
    }
}
