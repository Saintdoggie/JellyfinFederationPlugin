# Fast start with one upgrade

Jellyfin Federation 2.6.0 · optional Jellyfin Web beta

## Set it up

1. On the Jellyfin server you sign in to, open **Dashboard → Federation → Settings → Advanced → Playback → Jellyfin Web**. Enable **Start small, upgrade once**. This also enables **Adaptive playback**. Reload Jellyfin Web after saving.
2. Use two regular **Direct** Jellyfin friends. The copies must be the same movie or episode, merged into one title. On the server with the higher-quality file, allow **Convert my titles for friends’ viewers** and allow conversion for this friend. On the receiving server, enable **Let a friend’s server convert its own titles for my viewers**.
3. If you know the upload limit, open **Friends → Manage → Connection → Server details and quality limits → Estimate a manual cap and resolution** on the receiving server. Enter the upload available from the server with the better file. For 16 Mbps, **Use 12 Mbps** saves a manual bitrate limit and keeps the current height. **Use 12 Mbps + 1080p** sets both limits. Leave the connection on Auto if you prefer automatic measurement.
4. Start from the beginning with **Auto** selected. Choosing a specific version pins it. The player can keep using the current copy throughout the movie. You can turn off automatic switching in the player.

**Fill from recent link reading** appears when a confirmed online connection has a recent server-to-server link measurement. The reading must be at most one hour old and its dashboard snapshot at most five minutes old. Filling it only updates the preview. The path from the owner to a Web player may have a different speed.

The calculator leaves 20% free and rounds down to whole Mbps. For converted video, it suggests these starting points and keeps any stricter maximum height you set. A reading below 1.25 Mbps cannot produce a positive whole-Mbps cap with this margin.

| Suggested bitrate cap | Maximum height |
| --- | --- |
| 1 Mbps | 360p |
| 2–3 Mbps | 480p |
| 4–7 Mbps | 720p |
| 8–34 Mbps | 1080p |
| 35 Mbps or more | 2160p |

The cap applies to the connection. Concurrent conversions to this receiver can share it. Other viewers, internet traffic and the viewer's download speed also matter. A manual cap limits the request. It cannot reserve internet capacity.

## What happens during playback

When a large default copy exceeds its budget and a compatible small copy fits, the player can start on the smaller one. It keeps that picture and sound active while requesting the sharper version a few seconds ahead. A constrained original requires the server with the file to convert it before it crosses the slow connection. If that server cannot provide the upgrade, the player gives up the trial and keeps watching the first copy.

A trial needs a sharper decoded picture, a continuous reserve of at least ten seconds at the join, and a fill rate at least 1.2 times playback including decoder startup. The player allows an extra second for the final checks. It aligns the muted decoder with the current clock and checks the source, remaining capacity and permissions again before taking over. A browser can still introduce a small audio or video discontinuity.

Open **Stream info** in the top controls to see the current decoded height, continuous buffer in seconds, the bitrate limit requested by this player when known, and what the player is doing. The limit is a ceiling. Actual network speed and the bitrate used by the encoder can differ. The panel reads the browser’s video element and starts no network test. Escape closes it.

## When the connection changes

- Before preparing a sharper copy, Federation checks how much of the known budget is still free on that friend’s connection. If a 10 Mbps budget already has 7 Mbps reserved, the trial can take up to 3 Mbps. The receiving server checks again when starting the stream. Other connections or unmeasured traffic can still compete for the same physical link.
- A browser that reports **Data Saver** skips the extra upgrade stream. A compatible smaller copy can still start immediately. Single-version plays and manual choices keep their normal paths.
- After an upgrade, regular quality comparisons stop. If the visible buffer loses at least 3.5 seconds over four to eight seconds of playback and drops to seven seconds or less, the player may prepare one lighter backup. It keeps the sharper picture visible. A refill to ten seconds cancels the backup. A single late two-second segment can buy more time without canceling it. If the reserve falls to three seconds or less, the player can switch after checking the backup, its permissions and the playback clock.
- A playback failure or persistent stall can still trigger an emergency return. Once the player returns to a lighter copy, it stays there even if the connection recovers. An explicit restart begins a new play. Pausing or seeking cancels work for the old position.
- Closing or discarding a trial releases its reservation. If cleanup cannot reach the server, an inactive reservation normally expires after 90 seconds. The feature has no control over other receivers or third-party traffic.

## Why the original may need conversion

A two-hour movie averaging 100 Mbps contains about 90 GB. A 16 Mbps source can transfer 14.4 GB during those two hours. Buffering hides brief peaks but cannot overcome that sustained difference. If you insist on the original from the first frame, the theoretical minimum preload is 10 hours 30 minutes with a perfect constant-rate connection and continuous downloading during playback.

Starting a separate small copy immediately improves the experience. Even if the better server started sending **only the ending** at once, that ideal 16 Mbps link could deliver only the final 19 minutes 12 seconds of a constant 100 Mbps original. A permanent switch to the untouched original could first happen 1 hour 40 minutes 48 seconds into the movie. That calculation assumes independent links, no seeking, enough storage and no overhead. It illustrates the limit. This player instead asks for a sustainable rendition of the better copy and uses a short in-memory buffer.

[Jellyfin’s transcoding guide](https://jellyfin.org/docs/general/post-install/transcoding/) explains why remuxing alone cannot shrink the original video. [Hardware acceleration](https://jellyfin.org/docs/general/administration/hardware-acceleration/) may help the owner keep up. Check audio, subtitles and HDR appearance on your own equipment.

## Limits

- This option uses the adaptive Web player and H.264/AAC playback. It may temporarily use two conversions. Native TV and phone apps retain their ordinary selection paths.
- A qualifying pair needs independent owners, one unambiguous file per owner, matching catalog identity, edition and title, durations within 250 ms, and compatible audio and selected subtitles. Matching poster art is never evidence. Two different edits with identical metadata can still be misaligned.
- One-upgrade mode skips speculative changes for manual selections, group playback, paused or seeking players, picture-in-picture, a video in native fullscreen, and uncertain source or track information. Resumes skip starter selection and promotional upgrades. The player's own fullscreen button uses the whole player surface.
- A regular synchronized catalog and current playback permissions are required. Paired, linked, Flex and indirect sources are excluded from the new automatic upgrade. Older owners may lack the required handoff support.
- HLS clients ordinarily switch aligned variants. The [HLS specification](https://www.rfc-editor.org/rfc/rfc8216.html#section-6.2.4) describes the common timing they require. Independent encodes can use different segment boundaries. This player prepares a second decoder at the same movie time and never combines byte ranges from different files.
