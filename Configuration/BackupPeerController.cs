using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Federation.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Federation.Configuration;

[ApiController]
[Route(BackupProof.Route)]
public sealed class BackupPeerController(BackupSource source) : ControllerBase
{
    // Public verification material only. It is fetched directly at opt-in,
    // not during a pull, and is never read from an inbound settings body.
    [HttpHead("Identity")]
    [AllowAnonymous]
    public IActionResult Identity()
    {
        try
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null || !ReferenceEquals(BackupPolicies.Peer(caller.Id), caller)) return StatusCode(403);
            Response.Headers.CacheControl = "no-store";
            Response.Headers[BackupIdentity.KeyHeader] = BackupIdentity.PublicKey();
            Response.Headers[BackupIdentity.ServerHeader] = Plugin.Instance!.Configuration.LocalFederationId;
            return NoContent();
        }
        catch (Exception) { return StatusCode(503); }
    }

    // Bootstrap only: no item, permit, file access or reusable authority.
    [HttpHead]
    [AllowAnonymous]
    public IActionResult GetChallenge()
    {
        try
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null || source.Challenge(caller) is not { } nonce) return StatusCode(403);
            Response.Headers.CacheControl = "no-store";
            Response.Headers[BackupProof.ChallengeHeader] = nonce;
            return NoContent();
        }
        catch (Exception) { return StatusCode(503); }
    }

    [HttpPost]
    [AllowAnonymous]
    [RequestSizeLimit(2048)]
    public async Task<IActionResult> Read([FromBody] BackupRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var caller = FederationTokenAuth.ResolveCaller(Request);
            if (caller == null || !BackupPolicies.Direct(caller)) return StatusCode(403);
            var permit = Request.Headers[BackupSource.PermitHeader].ToString();
            if (permit.Length is 0 or > 128) return StatusCode(403);
            var proof = Request.Headers[BackupProof.ProofHeader].ToString();
            var signature = Request.Headers[BackupIdentity.SignatureHeader].ToString();
            var result = await source.ReadAsync(caller, permit, request, proof, signature, cancellationToken).ConfigureAwait(false);
            Response.Headers.CacheControl = "no-store";
            if (result.Status is 200 or 206)
            {
                if (source.Challenge(caller) is not { } next) return StatusCode(403);
                Response.Headers[BackupProof.ChallengeHeader] = next;
            }
            if (result.Status == 200) return Ok(result.Manifest);
            if (result.Status != 206 || result.Bytes == null || result.Manifest == null) return StatusCode(result.Status);
            Response.StatusCode = 206;
            Response.Headers.ETag = "\"" + result.Manifest.Digest + "\"";
            Response.Headers.ContentRange = FormattableString.Invariant($"bytes {request.Offset}-{request.Offset + result.Bytes.Length - 1}/{result.Manifest.Length}");
            return File(result.Bytes, "application/octet-stream");
        }
        catch (Exception) { return StatusCode(503); }
    }
}
