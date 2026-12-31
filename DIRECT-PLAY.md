# Player fixes: direct play of federated titles — plan and working notes

**Taking over?** Read "State right now" first, then "Steps". Everything an agent
needs to continue is in this file, `AGENTS.md` (the code) and `TODO.md` (release
checklist). Nothing lives only in a chat.

Owner's rule (2026-11-12): a federated title plays **from the server that has the
file straight to the viewer's app or browser**. The viewer's own server takes part
only when nothing else works. Reasons: the viewer's server may have little upload,
every extra hop adds delay, and a small server must not do work for a file it does
not hold. This holds with the direct link (UDP/QUIC) and without it.

This file is the plan of record for that work. Update the step list when a step is
finished, and add findings where the next agent will look for them. `TODO.md` holds
the release checklist; `AGENTS.md` describes the code. No personal data here: use
`example.com` and `203.0.113.x`.

## State right now

The release baseline is 2.7.0. Keep file-specific chapter lists and download validators separate from alternate copies. [Start small, upgrade once](docs/ONE-UPGRADE.md) is a separate, opt-in Web mode. Keep its preparation and one-way switching logic out of original-file range handling. A trial requiring owner conversion uses the receiver-only federationOwnerOnly marker on a prepared Web master request. It can only decline local fallback. The authorization and source checks still apply to every play.

Only automatic upgrades add federationTrial=1 to a prepared video master. TrialHeadroomMbps is the free portion of a known budget. A null value means there is no reliable estimate. The last Sources check sends X-Federation-Trial-Session so only the current viewer and device can account for a reservation they already hold. Preserve the atomic admission check and exact cleanup on failed or discarded trials.

Run scripts/federation_single_upgrade_smoke.py normally and with each option in scripts/README.md. Check both sustained and temporary loss of throughput after the upgrade. The backup may start before the buffer empties but must never cause repeated quality changes. Keep the shared-connection and audio checks separate from the normal case.

The older work log below records previous
experiments and assumptions. Use [pairing](docs/PAIRING.md) for the current
no-domain path. Stock players need the receiver for a paired connection.

### Changes in 2.1.0

- On eligible original streams a producer that sees a dropped read or a
  short response fixes its last fetched byte. The relay can preopen one
  continuation while it delivers the remaining queued bytes. The next
  response must still pass the normal authorization and range checks.
  A player seek cancels unused work. This gives stock apps recovery
  without changing the URL or requiring a web player.
- A confirmed, previously connected pairing can wake a waiting retry
  when a play needs it. A stable ordinary Direct Link gets a prompt
  reconnect attempt. Normal backoff still applies to repeated failures.
- Never confuse a successful redirect or a checksum with a displayed
  frame. The two-home tests exercise QUIC over UDP. Actual player buffers
  and route availability depend on the client and network.
- Automatic native resumes may use a previously progressing copy on the
  same device after verifying its exact identity. Compatible same-origin
  Web starts can take the primary H.264/AAC MP4 with no extra tracks.
  Device bitrate limits still apply during ranking.

- An authenticated static stream or Range request carrying the item ID can
  reuse a verified single original for this viewer and device. With smart
  selection off, only the current primary qualifies. The path still goes
  through Jellyfin's visibility check, the provider and the owner’s item grant.
- A working Direct primary can finish a native start before a slow Proxy
  alternate. Preserve full negotiation for named tracks, unverified resumes and
  explicit editions. Keep the local-title path free of friend probes.
- HLS playlist addresses share the fetch budget. A silent link gets up to
  two seconds before the configured address is tried. A rejected request
  still stops at the refusal. The first-segment log measures a request.
- For an original with known length and a validator, the first upstream
  stall after progress can trigger a range retry after three seconds on
  the owner or four on the receiver. A disconnected pair can wait briefly
  for the existing connector. Check the exact range and validator before
  delivering more bytes.
- Further validation should measure time to displayed frames on real TV
  hardware and residential networks, especially after a seek during a
  network change. Test longer outages separately from brief packet loss.

## Historical work log

- **Released in 0.0.223:** steps 1–3 below (copy play from the owner server, both
  sides, proven on two test servers) and the linked-server rule (a linked server's
  title is never converted on the other server; the viewer is told what the device
  could not take).
- **Not yet proven on a real device.** All proof so far is the test servers in
  `scripts/`. Step 8 lists the devices.
- **After 0.0.223, test-only commits:** phone-app stage and seek stage in
  `scripts/federation_handoff_smoke.py` (steps 3 and 4).
- **Next:** real-internet timing with a disposable test server on the owner's VPS
  (see "Real-world test bench"), then steps 5, 6, 7, 7b.
- **0.0.223 is not installed on the owner's live servers** as of 2026-11-12
  evening (someone was watching; ask before any restart).
- **Known and unfixed:** see "Open problems".
- **Branch `work/copy-play-codec-tag` (2026-11-18, after 0.0.229, unreleased):**
  two fixes found by replaying real apps' play requests as a real user against a
  live server (a Quick Connect session; an API key cannot reach the handoff paths).
  1. `CopyPlay.WrapperOnlyReasons` now includes `VideoCodecTagNotSupported`
     (HEVC `hev1` vs `hvc1`, Dolby Vision `dvh1`): Jellyfin's HLS code rewrites that
     label while copying, so it is not a conversion. Before, a plain HEVC mkv on a
     server that cannot convert was never a copy play.
  2. `FederationMediaSourceManager.UsePlayableDefaultSound` sets the source's
     `DefaultAudioStreamIndex` to a same-language track the device's reported
     profile plays, when Jellyfin's default does not. Cause: Jellyfin saves the
     sound track a viewer used last (`UserData.AudioStreamIndex`, every user has
     `RememberAudioSelections`) and uses it before the plugin's `IsDefault` flags,
     even after a failed try, so one TrueHD play left TrueHD as the default for
     every device. Test: `DevicePlayFitTests`.
  3. **Sound-only conversion** (`PluginConfiguration.AllowSoundOnlyConversion`, off
     by default; Settings -> Who converts -> "Allow sound-only conversion for
     friends and linked servers"). A server that converts no video (a small VPS)
     may still re-encode just the *sound* for a device that plays none of the
     file's tracks (TrueHD/DTS in a browser): the picture stays `-c copy`, only
     the sound is encoded (about 2-3% of one core per film). The owner advertises
     it as `soundOnly` in the playback token answer; the receiver records it
     (`PeerTranscodeCapability.ServesSoundOnly`) and passes it to
     `CopyPlay.Fits(..., soundOnly)`, which then also accepts `Audio*NotSupported`
     reasons. The owner's gateway re-checks with `OwnerAccepts(query, streams,
     soundOnly)` and rewrites with `ForceCopy(query, soundOnly)`: `VideoCodec=copy`
     always, the sound wishes (`AudioCodec`, `AudioBitrate`, channel limit) kept
     when the request needs them. A reason about the picture never passes, with or
     without consent. Without consent the play is refused as before (the
     "ask": the admin's switch; the refusal text is where to offer it). Tests:
     `CopyPlayTests`; smoke stage "sound-only conversion" in
     `scripts/federation_handoff_smoke.py` (owner log shows picture `(copy)`,
     sound `aac -> mp3 (libmp3lame)`, receiver runs no ffmpeg).
  4. **Dolby Vision range and picture subtitles (0.0.231).** (a) `CopyPlay.Fits` now
     lets `VideoRangeTypeNotSupported` through when the file's picture is Dolby
     Vision with a plain base layer (`DOVIWithEL` = profile 7, `DOVIWithHDR10`,
     `DOVIWithHDR10Plus`, `DOVIWithELHDR10Plus`, `DOVIWithHLG`, `DOVIWithSDR`;
     `HasPlayableBaseLayer`); profile 5 (`DOVI`) and `DOVIInvalid` still refuse. A
     browser that lists HDR10 plays the base layer. Checked on the home server with
     a profile 8 file: the owner-style rewrite (`VideoCodec=copy`, range/level keys
     dropped) gives HEVC Main 10 PQ, tag `hvc1`, no Dolby Vision box, sound AAC.
     Profile 7 (extra layer) was NOT checked: the only such files are on the 4K box.
     (b) `AllowPlayWithoutBurnedSubtitle` (off by default, Settings -> Who converts):
     the viewer's server leaves a picture subtitle that would need burning in out
     of the request it forwards (`CopyPlay.Fits(..., dropBurnedSubtitle)` and the
     query filter in `FederationRemoteTranscodeFilter.ResolveAsync`), and the
     `SubtitleCodecNotSupported` reason passes then. The film plays without that
     subtitle. Proper fix still open: turn PGS into a text subtitle (OCR on the
     Windows PC, cached) so it is shown without burning.
- **Still open from that work:** (a) apps echo the remembered track back as their
  own pick (`AudioStreamIndex` in the play request), so the swap does not reach
  them; fix where the plugin would refuse (`FederationRemoteTranscodeFilter`
  `LocalRefusal`): use the playable same-language track and copy-play. (b) A
  bitmap subtitle (PGS) that only a burn-in could show makes `CopyPlay.Fits` fail
  and the play is refused; play without that subtitle instead. (c)
  `FederationDirectStreamRedirectFilter` redirects only when the player's scheme
  equals the friend's (ExoPlayer refuses cross-scheme redirects); clients that
  follow them (Swiftfin, Infuse, mpv-based) are relayed through this server when
  this server is reached over http and the friend over https. (d) A listing can
  name a file a Radarr upgrade has since replaced (404 until the next sync).
  (e) Android TV's real profile is in `jellyfin-androidtv`
  `util/profile/deviceProfile.kt` (PGS embedded on, ASS/SSA burn-in unless libass
  is on, DTS/TrueHD/AC3 only with pass-through); Swiftfin's in
  `Shared/Extensions/JellyfinAPI/DeviceProfile.swift` (native AVPlayer: mp4/m4v/mov
  only). Use them when replaying an app.

## The rules, in the owner's words (2026-11-12)

1. Direct from the server that has the file to the player is always better: less
   delay, and no second server's upload in the way. "Has to work flawlessly",
   with the UDP direct link and without it, in apps and in browsers.
2. Linked servers: "I don't want it to transcode through the other server …
   it should try to direct play, if not able to then fail and explain the codec
   needed."
3. Write steps, ideas and plans into documents so any agent can take over.

## Words used here

- **Owner server**: the friend or linked server that holds the file.
- **Receiver**: the server the viewer is signed in to.
- **As stored**: the file's own bytes, unchanged (Jellyfin: direct play).
- **Copy play**: the owner server repackages the file into a streaming playlist
  without re-encoding picture or sound (ffmpeg `-c copy`). Nearly free on CPU. Not a
  conversion.
- **Conversion**: picture or sound is re-encoded.

## Where each player gets a federated title from (Direct mode friend)

| Player | Device plays the file as stored | Device needs another wrapper only | Needs picture or sound re-encoded |
| --- | --- | --- | --- |
| Android TV app, Findroid, Swiftfin, Roku, Kodi, desktop app | owner server, as stored (0.0.218, 0.0.221) | **step 1–2** | owner converts if it may, else receiver |
| Android phone app | authenticated static request, then owner redirect for eligible originals (1.3.0) | **step 1–2** | same |
| Browser | owner server when both are https or both http (302 from the receiver's static route); otherwise relayed by the receiver | **step 1–2** | same |

Before step 1 the two "step 1–2" cells are served by the receiver's own ffmpeg (it
reads the owner's file over http and repackages it), so every byte crosses the
receiver. That is the gap this plan closes.

Proxy mode friends and non-Jellyfin sources always go through the receiver by
design; this plan is about Direct mode Jellyfin friends.

## What happens on a skip in 2.1.2

A static request for an already bound original can refresh the file metadata
and its playback grant together. When both resolve within the short wait and
the exact device binding and permissions still match, other copies do not
need to answer. A new Smart selection can assign the item ID to one healthy
equivalent copy when a probed primary failed. A concurrent lookup cannot
restore a binding replaced by a new play or removed by Stop.

For a nonzero original range without conditional headers, a silent first
header request can retry after four seconds at the owner or six seconds at
the receiver. A stalled first body read with a verifiable version can retry
after three or four seconds respectively. The deadlines apply to the first
attempt. They are not guarantees on time to picture. Encoders, cached data,
conditional requests and capped transfers have separate constraints.

### A second encoding after a failed play

On a bound automatic static range, the request has to resolve to the selected
owner, item and file with the same reported size and tag. A matching provider
source is retained only inside the current request. If the selected file is
missing, a 503 prevents Jellyfin’s stored default from silently taking its
place. These checks use the identity information the peer supplied. They do
not compare the entire file or guarantee an unchanged file behind stale metadata.

On a new Auto request with Smart selection, a recent failed play can move a
compatible alternative ahead of the failed choice. The app must report Failed
on the stopped session. The plugin matches a known start on the same account,
device, item, selector and session. A newer start supersedes the older one.
The hint expires after 90 seconds. Keep the same edition, single sound track,
language and stream number. The client negotiates a new play and supplies the
resume position. A named copy never takes this shortcut. If an alternate is
also unavailable the player can still show an error.

Run `python3 scripts/federation_native_retry_smoke.py` for a stopped owner.
Repeat with `--keep-online` for a player-reported failure on a reachable owner.
The servers hold different encodings. Compare the bytes from the retry to the
selected file and follow the static redirect for a subsequent seek.

### Long gaps between keyframes

A player seeking within a repackaged MKV needs the actual video boundaries.
Jellyfin 12.4 reads cues from a local Matroska file. A signed relay address
has no local file to inspect. In our 90-second fixture, Jellyfin used six-second
entries while the actual intervals were roughly 10.42 seconds.

For a supported Proxy owner, the receiver requests optional MKV cue times
with the existing authorized playback metadata. The owner requires one visible
local file and its own extraction setting. It uses available keyframe data
or allows two concurrent metadata readers with up to 200 ms of waiting.
The receiver checks the source, runtime, order and count (up to 8,192 cues).
The optional adapter in Services/FederatedKeyframes.cs provides those times
only for the exact main playlist request. A temporary fragment identifies
the container to Jellyfin's extension check. Jellyfin decides whether to
use the times for remuxing and writes the playlist. Re-encoding keeps the
encoder's own timing. No keyframe data is written to the receiver's library.
Older peers or unsupported extractors retain Jellyfin's normal behavior.

Exercise a Release build on isolated servers using
`python3 scripts/federation_seek_smoke.py --mode Proxy --mkv --burst`.
Repeat in Direct mode and without --mkv. The test jumps quickly through
23, 70 and 43 seconds on the way to 12. It verifies the destination against
decoded frames and finishes playback.

## Facts established (do not re-derive)

- In Jellyfin Web 12.4, disabling Direct Play can force HLS even for a playable
  MP4. In the long-GOP fixture, a six-second playlist and a backward seek left
  the browser waiting at 11.54 s between buffered ranges ending at 10.35 s and
  starting at 17.35 s. The same movie played locally with HTTP byte ranges.
- Since 2.1.1, an eligible Web profile can negotiate the original on a live
  authorized Jellyfin copy with a single H.264 video track and one AAC audio
  track. FFprobe may list several container aliases including MP4. Keep quality
  caps, client reachability and known header problems in the decision. The
  owner uses the existing item grant in Direct mode. Proxy uses a viewer-bound
  relay through the receiver. Adaptive playback keeps its own negotiation.
- Web 12.4 reads PlaySessionId from its chosen media URL when it reports
  playback. On a negotiated Web original, keep the response session in the URL
  fragment. The browser can identify the play without changing a signed query
  or sending the session to the owner. Missing sessions suppress recovery.
  Test this behavior again when updating Jellyfin Web.
- To check a release build with rootless Podman and Playwright, run
  `python3 scripts/federation_seek_smoke.py --mode Direct` and repeat with
  `--mode Proxy`. The receiver merges two copies. The viewer clicks Play,
  pauses and uses the seek bar at 55, 12, 78, 39 and 7 seconds. The test waits
  for decoded frames near each target, checks the byte route and plays to the
  last second. Run the separate recovery smoke to test a stopped owner.
- Jellyfin's `MediaInfoHelper` turns direct stream off (`EnableDirectStream=false`
  unless forced), so "wrapper only" plays arrive as HLS transcode requests whose
  `TranscodeReasons` say why: `ContainerNotSupported`, or `DirectPlayError` when
  nothing but our flag stood in the way.
- A Jellyfin streaming request with `VideoCodec=copy` and `AudioCodec=copy` is taken
  as stream copy (`EncodingHelper.IsCopyCodec`); `TryStreamCopy` never turns a
  requested copy back into an encode. The variant and segment links Jellyfin writes
  repeat the request's query, so the choice holds for the whole play.
- The receiver's `Peer/Play` handoff already fetches the master playlist from the
  owner and points the player at the owner (or at the direct link relay for a home
  viewer). Copy play reuses all of it.
- The Android phone app (jellyfin-android) hands a direct-play Http source to an
  playlist reader. For eligible originals, the [Android queue manager](https://github.com/jellyfin/jellyfin-android/blob/master/app/src/main/java/org/jellyfin/mobile/player/queue/QueueManager.kt)
  builds an authenticated static request from the item and source IDs for a File
  source. Only the negotiated response is changed. The underlying source remains HTTP,
  and the redirect filter rechecks access before sending the player to the owner.
- Android TV 0.19: direct play uses `source.path` when `isRemote`; direct stream
  and transcode both use `transcodingUrl`.

## Design: copy play from the owner server

Owner side (`Peer/Play/{token}/…`, `FederationRemoteTranscodeGateway`):

- A playlist or segment request for a title the caller may play is served even
  when this server converts nothing for friends (`LocalTranscodeRestriction`
  `BlockAll`, weak hardware, or converting switched off for that friend). In that
  case the request is rewritten so it **cannot** encode: `VideoCodec=copy`,
  `AudioCodec=copy`, size and bitrate limits removed, burned-in subtitles removed.
- The owner says it does this with `copyPlay` in the playback-token answer.
- A copy play counts as one stream against the friend's stream limit and data cap.
  It does not count against the conversion limit.

Receiver side (`FederationRemoteTranscodeFilter`):

- For a Direct mode friend that does not convert but offers `copyPlay`, a playlist
  request is sent to the owner when it needs no re-encoding:
  every entry of `TranscodeReasons` is `ContainerNotSupported` or
  `DirectPlayError`, no subtitle is to be burned in, stream copy is not refused by
  the player, and the source fits under the bitrate cap for that friend.
- Anything else stays as it is today (owner converts if it may; else the receiver).
- The owner's token for this is kept apart from conversion grants
  (`PeerPlaybackGrants`, the same store subtitles use), so it can never route a
  real conversion to an owner that refuses to convert.
- If the owner fails to answer, the receiver does what it did before.

Policy line: copy play is allowed wherever plain direct play is allowed. It must
never start an encoder on the owner. The rewrite on the owner is the guarantee;
the receiver's check only avoids sending requests that would then not play.

## Steps

- [x] **1. Owner serves copy plays.** (0.0.223) Token answer `copyPlay`; the
  gateway (`RemoteTranscodeGateway` action → `FederationRemoteTranscodeGateway`)
  accepts playlist/segment kinds without the conversion permission and rewrites
  them with `CopyPlay.ForceCopy`. `CopyPlay.OwnerAccepts` refuses a request that
  would need an encoder (403, so the receiver falls back as before).
- [x] **2. Receiver sends copy-eligible plays to the owner.** (0.0.223)
  `PeerTranscodeCapability.ServesCopyPlay`; `CopyPlay.Fits` in
  `FederationRemoteTranscodeFilter.ResolveAsync`; grant from
  `PeerPlaybackGrants.FindDirect` (the no-conversion store); `Handoff.CopyPlay`.
- [x] **3. Two-server proof.** (0.0.223) Stage "copy play" in
  `scripts/federation_handoff_smoke.py`: owner converts nothing; the player gets a
  playlist whose segments come from the owner; the owner's log is an
  `FFmpeg.Remux` with `-codec:v:0 copy -codec:a:0 copy`; the receiver runs no
  ffmpeg; a must-convert request is not sent as a copy play.
  The Android phone identity (`Client="Jellyfin Android"`) has its own stage: it
  retries with direct play disabled. Jellyfin's reasons are
  `AudioCodecNotSupported,DirectPlayError` (the first one is the false reason
  described below), and the play comes from the owner as an `FFmpeg.Remux`.
- [x] **3b. Linked servers never convert each other's titles.** (0.0.223)
  `LinkedPlayRule` + `FederationRemoteTranscodeFilter.LocalRefusal`: HTTP 409
  `linked-server-no-conversion` with a message built from `TranscodeReasons` and
  the file's tracks; the same text goes to the player's screen through Jellyfin's
  session message (`ShowRefusalAsync`). The owner converting its own file and
  sending it straight to the player is still allowed: that is not "through the
  other server". Stage in `scripts/federation_linked_smoke.py`.
- [x] **4. Seeking.** (test added after 0.0.223) Stage "seeking forward and back"
  in the handoff smoke: segments 8, 1, 4, 0 of a copy play each start (first
  picture timestamp) within 0.25 s of where the playlist says. The test file has
  keyframes about every 10.4 s; Jellyfin cuts copy-play segments on the file's
  keyframes (6.7–10.4 s here), so sparse keyframes give long segments, not wrong
  ones. **Not covered:** resume from a saved position in a real app (apps send
  `StartTimeTicks` or just ask for a later segment; both reach the owner
  unchanged), and files with keyframes more than ~20 s apart.
- [ ] **5. Sound.** When the usual track cannot be copied for the device and
  another in the viewer's language can (0.0.218 picks it), the copy play uses that
  track. When none can, say so plainly instead of failing.
- [ ] **6. Browsers.** Mixed content (https receiver, http owner) and a
  cross-origin owner: use the direct link relay or the owner's https address;
  confirm in Chromium with hls.js and with native HLS.
- [ ] **7. Receiver that converts nothing.** Offer a `TranscodingUrl` when the
  owner can copy-play, so a phone on a no-convert receiver can play at all.
- [ ] **7b. Labels.** A copy play is a handed-off HLS play, so Playback Info and
  the dashboard still call it "friend converts". Give it its own route label
  (`FederatedRoute` in `Services/FederationViewerActivity.cs`) and wording
  ("repackaged by <server>, not converted").
- [ ] **7c. Friends reached through a link** (`RemoteServer.ViaLinkedServerId`)
  are not covered by the linked rule; only `Linked` servers are. Ask the owner
  whether they should be.
- [ ] **8. Real devices.** Android TV, Android phone, desktop app, Chrome, an iOS
  app. Record what each one requested and where the bytes came from.

## Real-world test bench (owner's idea, 2026-11-12)

The smokes run every server on one machine, so they prove routing, not speed.
The owner allows disposable test servers on their VPS to measure delay and
throughput over the real internet: a test owner server there, a test receiver at
home, and a script playing the part of the player, comparing a copy play straight
from the far server with the old route through the near one. Keep test servers
apart from the live ones (own container names, own folders, own ports, generated
test clips only), never restart or reconfigure the live servers for it, and do
not delete anything afterwards without asking. Record results here.

## Jellyfin behaviour found while building this (saves you a day)

- `TranscodeReasons` can contain `AudioCodecNotSupported` although the player
  takes the sound as it is: when the user's track preference leaves Jellyfin no
  candidate track (for instance a file whose only sound track is not flagged
  default), `StreamBuilder` reports it anyway. `CopyPlay.Fits` therefore accepts
  that one reason, but only when every sound track of the file is in the
  request's `AudioCodec` list, can ride in the segment kind, and has no more
  channels than the player takes. No track number is compared, because the two
  servers number tracks differently (a separate subtitle file shifts them).
- A transcoding profile that lists the file's own picture and sound formats makes
  the play copyable even when the direct-play profile names another picture
  format: the player said it takes them in a playlist.
- The owner's variant and segment links repeat the rewritten query
  (`VideoCodec=copy&AudioCodec=copy`), without the original `AudioCodec` list.
  `OwnerAccepts` lets those through as they are.
- ffmpeg logs always contain the word `libx264` (build banner, source metadata).
  Check the command line (`-codec:v:0 …`) and the `FFmpeg.Remux` file name.
- The global `EnableRemoteTranscodeForFriends` posted through
  `Plugins/Federation/Configuration` did not stop a linked test server from
  converting; `Friends/{id}/RemoteTranscode {"Allow": false}` did. Not looked into.
- With `UseFriendsTranscoders` off the filter used to step aside completely, which
  also skipped the "this server converts nothing" refusal. It now still refuses.

## Open problems

- **A storage mount can hand every player wrong bytes.** Seen 2026-11-12 on a
  server whose library is an rclone SFTP mount with `--sftp-chunk-size 512k`:
  every read after the first 255 KiB was wrong (same length, different bytes), so
  every title from that server showed a broken picture in every player, and
  conversions logged thousands of decode errors. rclone's documentation says to
  stay at 255k or below. This is outside the plugin (its direct path copies the
  bytes Jellyfin reads), but it looks exactly like a playback bug. Check it first
  when a direct play shows blocks: compare `md5sum` of a range read through the
  mount with `rclone cat --offset N --count M` of the same range.
  *Idea:* a plugin health check that reads a small range twice by two routes, or
  spots ffmpeg logs full of "Invalid NAL unit size", and warns the admin.
- Simulated Android phone requests verified the owner redirect and exact seek
  bytes. Confirm the player follows that redirect on physical hardware in step 8.
- Burning in a friend's separate subtitle file fails (see `TODO.md`).

## How to tell where the bytes came from

- Receiver log: `handed to <friend>: it repackages its file without converting
  (copy play)` is a copy play; `handed to <friend>: it converts` is a conversion on
  the owner; `Not converting <item> here: …` is the linked-server refusal;
  `is not a copy play from <friend> (… reasons: …)` says why a play stayed here.
- Receiver log: `handed to <friend>` lines mean the owner serves the play;
  `converting … here` or an ffmpeg start on the receiver means it does not.
- Owner ffmpeg log (`log/FFmpeg.*`): `-codec:v:0 copy` and `-codec:a:0 copy` for a
  copy play; `Remux` in the file name.
- Player's Playback Info → Federation block.

## Ideas not yet planned

- The owner could offer a plain progressive remux (`stream.mp4`, copy) for players
  that take a file address but not MKV; cheaper than a playlist for those.
- Burning a friend's separate subtitle file into the picture needs the conversion
  to run on the owner, or the file fetched to the receiver first.
- When the owner's upload is the narrow side, a lower-bitrate version on another
  server should win (the scorer already ranks by link speed; check it with copy
  plays).
- Check additional browser formats against actual device profiles and owner
  headers before extending the H.264/AAC original path.
