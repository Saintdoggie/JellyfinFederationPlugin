# Optional delivery of original video

This integration is for administrators who run a second, trusted server with local access to the same video files. It avoids sending video from the storage server through the Jellyfin host and back out to the player. Jellyfin continues to authorize the transfer and track usage. No additional viewer login is needed.

## Before enabling

The standard plugin has no network address or built-in delivery server. Install a trusted local add-in that implements the [delivery interface](../Services/OriginalDelivery.cs) on the server that owns the files. The add-in must be built for the installed plugin and registered in the same plugin load context. Do not upload a plugin or send credentials to an unknown service.

Leave **Let a trusted node stream originals to friends** off unless you administer the add-in, its delivery host and its control channel. The node sees the file path, requested range and connecting player IP. Arrange a public HTTPS endpoint for the player and a separate authenticated private control connection. A server that only provides SFTP needs a delivery service before it can be used this way.

Use Advanced settings on the owner to turn the integration on or off. Disabling the option makes new plays use the regular route and ends renewals for existing node deliveries.

## What qualifies

Only a recognized native player's authorized original video GET is eligible. The request must identify a viewer and an ordinary direct friendship. Downloads, conversions, audio, alternate-file selectors, linked or paired origins, browser requests, conditional reads, multi-range requests and cache coordination stay on the normal path. A stream count limit or monthly cap also keeps delivery on Jellyfin.

An unavailable node can fall back before a redirect. After a redirect, the player must request a fresh range from Jellyfin to recover. Never concatenate a replacement file at an old byte offset.

## Implementing the service

* Register `IOriginalVideoNode` with Jellyfin dependency injection. Preparing a lease must be quick, respect cancellation and return null if the file cannot be verified. Only map administrator-approved originals to a read-only root. Verify the physical file revision, size and range. Reject symlinks and paths outside that root.
* Provide an opaque one-use URL on a public HTTPS host. The path must end in 32 to 128 URL-safe alphanumeric, dash or underscore characters. Do not accept arbitrary queries, viewer headers or Jellyfin credentials. Tickets must start disabled, expire promptly and never appear in logs.
* The first renewal arms the ticket. Report zero bytes until the player redeems it. Match the exact GET and range, return accurate Content-Length and Content-Range, and report cumulative body bytes as they are delivered. Never send another file, playlist or conversion through this interface.
* Require ongoing permission. A lease must stop serving within two seconds of its last successful renewal, even if the Jellyfin host disappears. Revoke immediately on disposal. A client that never arrives must not retain resources indefinitely. An installed provider must enforce these obligations itself.
* Keep the private control channel authenticated, encrypted and unreachable by players. Do not expose a directory list, a ticket issuer or an administration endpoint on the public port.

Test a normal play, a nonzero seek, a stale ticket, a replay, a wrong range, an unavailable node and revocation during an active transfer. Verify that active stream limits and monthly caps bypass delegation. Use only disposable accounts when testing permission changes.
