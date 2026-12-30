# Fast start with one upgrade

Jellyfin Federation 2.5.0 · optional Jellyfin Web beta

## Set it up

1. On the Jellyfin server you sign in to, open **Dashboard → Federation → Settings → Advanced → Playback → Jellyfin Web**. Enable **Start small, upgrade once**. This also enables **Adaptive playback**. Reload Jellyfin Web after saving.
2. Use two regular **Direct** Jellyfin friends. The copies must be the same movie or episode, merged into one title. On the server with the higher-quality file, allow **Convert my titles for friends’ viewers** and allow conversion for this friend. On the receiving server, enable **Let a friend’s server convert its own titles for my viewers**.
3. If you know the upload limit, open **Friends → Manage → Connection → Server details and quality limits → Estimate a manual cap** on the receiving server. Enter the upload available from the server with the better file. A 16 Mbps upload suggests 12 Mbps. **Use 12 Mbps** saves that Manual limit for this connection. Leave it on Auto if you prefer automatic measurement.
4. Start from the beginning with **Auto** selected. Choosing a specific version pins it. The player can keep using the current copy throughout the movie. You can turn off automatic switching in the player.

The cap applies to the connection. Concurrent conversions to this receiver can share it. Other viewers, internet traffic and the viewer's download speed also matter. A manual cap limits the request. It cannot reserve internet capacity.

## What happens during playback

When a large default copy exceeds its budget and a compatible small copy fits, the player can start on the smaller one. It keeps that picture and sound active while requesting the sharper version a few seconds ahead. A constrained original requires the server with the file to convert it before it crosses the slow connection. If that server cannot provide the upgrade, the player gives up the trial and keeps watching the first copy.

A trial needs a sharper decoded picture, a continuous reserve of at least ten seconds at the join, and a fill rate at least 1.2 times playback including decoder startup. The player aligns the muted decoder with the current clock and checks the source and permissions again before taking over. A browser can still introduce a small audio or video discontinuity. There is no promise of uninterrupted playback on every device or internet connection.

One successful upgrade ends quality comparisons for that play. A sustained empty buffer or a playback failure can trigger one emergency return to a lighter compatible copy. That return locks out further upgrades, even if the other connection recovers. An explicit restart begins a new play. Pausing or seeking cancels work prepared for the old position.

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
