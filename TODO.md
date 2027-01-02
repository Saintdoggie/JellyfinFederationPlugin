# Jellyfin Federation — remaining work

Takeover notes and the owner's current requests: `HANDOFF.md`.

## 2.8.3 · Startup and optional H.264 limits

- [x] Keep availability and sharing checks active while postponing first-sync bandwidth transfers. Recheck the current peer and playback state before sampling.
- [x] Bound only confirmed video conversions when the local administrator opts in. Respect smaller limits, explicit durations, audio-only remuxes, live streams, originals and downloads.
- [x] Measure a generated 4K Main 10 PQ clip in the Android TV client. Verify the encoder, transfer size and playback progression.
- [ ] Check hardware decoders and additional receiver and owner combinations on physical devices.

## 2.8.2 · Repeated TV starts

- [x] Compare cached equivalent Direct owners again at play time. Preserve edition, grant, exact version, track and seek constraints.
- [x] Exercise automatic route reversal and a delayed first metadata request in the Android TV app using an isolated x86 VM with a generated clip.
- [x] Stop background link tests while a viewer starts or plays video. Keep the previous result when a measurement is canceled.
- [x] Check one-second segments for short, low-bitrate starts and retain the existing duration on resumes and long titles.
- [ ] Compare displayed video on physical TVs, including weak Wi-Fi, higher bitrates, forced subtitles and different decoder hardware.

## 2.8.1 · Optional original file delivery

- [x] Keep delivery opt-in, restrict requests and endpoints, and retain active transfer permission checks. Test both fallback and live revocation in a disposable two-server setup with a private test node.
- [x] Document the trust boundary, lease requirements and unsupported routes for add-in authors.
- [ ] Verify more native player and reverse-proxy combinations. The standard release has no node implementation or public listener.

## 2.8.0 · Automatic starts, selected audio and HLS

- [x] Exercise automatic TV negotiation and explicit track selection with either owner delayed. Retain permission checks, byte-range identity, edition and audio matching.
- [x] Test compressed and identity playlists, bounded expansion, canceled waiters and correct VOD resume segments.
- [x] Compare a two-hour synthetic playlist on the shaped network. Inspect the decoded frame, transfer sizes and which owner served the segment.
- [ ] Measure physical TV startup and sustained playback on more off-site connections. The protocol test does not include hardware or display delays.

## 2.7.0 · Connections, previews and native playback

- [x] Check a server address separately from sending an invitation. Preview a saved import and local account access without changing permissions.
- [x] Prioritize one series and numbered episode during an indexed import, retain checkpoints and recheck access when replies arrive.
- [x] Deliver chapters for an exact original, reuse verified native selections and reject changed or unauthorized device download resumes.
- [ ] Verify chapters and downloads on physical devices and compare cold and warm browsing on large household catalogs.

## 2.6.0 · Shared connections, early recovery and poster repair

- [x] Estimate spare capacity per friend. Admit speculative upgrades without reducing other reservations. Release only the matching trial on rejection, discard or stop.
- [x] Prepare a backup while a sustained slowdown drains the active Web buffer. Keep the sharper copy on recovery and check the playback clock before a necessary return.
- [x] Show Stream info from the visible decoder. Honor Data Saver during automatic upgrades. Preview an upload and height preset without changing unrelated settings.
- [x] Repair more movie and series posters from existing original titles and premiere dates, preserving local identity and manual covers.
- [ ] Check the timing of audible transitions on actual speakers, real household uplinks, long HDR films, subtitle rendering and different browser decoder limits.

## 2.5.0 · Start small, upgrade once

- [x] Offer a single buffered upgrade to a genuinely sharper copy on a different Direct owner. Check current permission, file identity, edition, tracks, actual decoded dimensions and the playback clock. Decline a local conversion fallback for an upgrade that requires owner-side compression.
- [x] Preserve explicit version selections through Web negotiation. Hold the smaller source after one emergency retreat. Test normal, slow and failed playback with the three-server fixture.
- [x] Preview an upload budget without changing the friend or any library draft. Require a separate action to save the manual cap.
- [ ] Check real household uplinks, long HDR films, subtitle rendering, different browser decoder limits and audible transitions with independently encoded audio. Leave the feature opt-in.

## 2.4.0 · Library recovery, poster checks and browser performance

- [x] Retry one failed library listing, keep pending edits and avoid dropping sources on partial responses. Preserve disabled mappings and provisioning flags.
- [x] Recognize additional release labels and single bracketed provider IDs as artwork hints. Keep guesses out of identity and playback.
- [x] Request image grants in bounded batches, with the existing single-image fallback and per-file access checks.
- [x] Group catalog IDs for Web, defer background polls and preserve changes that arrive during requests. Keep the classic endpoint format for older clients.
- [ ] Compare real WAN and on-device catalog performance on larger household libraries.

## 2.3.0 · Posters, library destinations and the Jellyfin layout

- [x] Keep artwork-only matches separate from media identity, source selection and watch progress. Test unknown IDs, noisy names, aliases, conflicting years, numbered sequels, ambiguous results, hidden donors, revocation and manual replacements.
- [x] Use one selected file for path, container, runtime, size and persisted tracks. Keep the original owner when a higher-priority copy comes online during a batch.
- [x] Give the first connection and Libraries a destination picker. Keep separate compatible folders across a settings round trip. Preserve drafts after a failed library save.
- [x] Keep existing installs on their current layout. Test standard Jellyfin Web at desktop and mobile widths, including a return to the source tabs.
- [ ] Check the display of tags and the native picker on physical TV and phone apps. Compare multilingual poster coverage across additional library languages. External cover lookup stays opt-in.

## 2.2.0 · Library browsing and friendship lifecycle

- [x] Include the primary owner in the built-in version list alongside Auto. Check both manual selections and named seek ranges.
- [x] Share batched local lookups across version and download filters. Keep request-specific visibility decisions.
- [x] Cancel pending invitations on both upgraded servers and serialize removal cleanup behind active syncs.
- [x] Save small catalog edits without copying and serializing every title. Keep the existing delta format.
- [ ] Verify version picker behavior on physical TV and phone apps and compare high-latency storage for large libraries.

## 2.1.2 · Seek reliability

- [x] Refuse a known file mismatch on a bound app range. Test a fresh device retry with two different encodings and a failing owner.
- [ ] Measure how each physical app reports a failed stop, including whether it supplies the session, source and Failed flag. Apps that omit those fields retain normal behavior.
- [x] Check the displayed frame after a burst of jumps on an MP4 and a long-GOP MKV in Direct and Proxy modes.
- [x] Retain the device's selected owner through a metadata refresh. Revalidate the selection before using it.
- [x] Exercise a silent first read after a nonzero range and reject a changed file on retry.
- [ ] Check the new timing path on a physical player. Test private links and a wider selection of subtitle, alternate-track and long-duration files. Measure full transcodes separately.
- [ ] Measure fallback when the selected owner takes longer than the short head start and another owner is also slow.

## 2.1.1 · Browser seeks

- [x] Reproduce a stalled backward seek on a merged movie and check decoded frames in both directions in Chromium. Keep the original stream available for compatible H.264/AAC files in Direct and Proxy mode.
- [ ] Check long gaps between keyframes when HLS is required by subtitles, audio selection or the player. Compare playlist timing against the first timestamps in the returned fragments. Test Safari and embedded TV browsers on physical devices.

## 2.1.0 and next steps

[Active roadmap, implementation checks and reference projects](docs/PLAYBACK-PLAN.md)

## 1.8.0 · Pairing and playback

- [x] Require a new opt-in on both Linux servers. Verify version-two code exchange, separate confirmation and default-empty sharing. Legacy records stay inactive.
- [x] Exercise two-way playback and nonzero ranges on two isolated Jellyfin servers, including reconnect after UDP interruption. Check the direct route separately for ordinary friendships.
- [x] Compare source selection against 1.7.0 with a delayed duplicate. Cover explicit picks, resumes, bandwidth limits and incomplete catalog updates.
- [ ] Verify pairing across real home routers and long-running high-bitrate playback on physical devices. Test a public IP change, distinguish it from a brief outage and document when another invitation is required.
- [ ] Obtain independent review of hybrid setup before promoting it beyond beta. Keep Windows pairing unavailable until private-key file permissions and native provider support are verified.

## 0.0.240 Moonfin client identity

- [x] Recognize Moonfin native compatibility user agent during playback negotiation.
- [ ] Verify the updated release on the affected Fire Cube.

## 0.0.239 compatible audio

- [x] Match copy ranking to the compatible audio default and check the actual container.
- [ ] Verify physical TrueHD passthrough on an affected Fire TV.

## 0.0.238 original audio

- [x] Extend adaptive read-ahead to original audio with smaller memory bounds and preserve byte-range seeks.

## 0.0.237 bitrate-aware read-ahead

- [x] Size the initial reserve from the selected file and adjust it using observed upload. Check original-file delivery at a 120 Mbps video encoder target.

## 0.0.236 server read-ahead

- [x] Buffer a bounded number of original bytes on the serving peer, estimate the target from completed upload bytes per second, and release the reserve on seek, disconnect or retry.
- [ ] Compare buffer depletion on an affected TV before and after the owning server update.

## 0.0.235 direct playback from original-only peers

- [x] Honor a peer's explicit conversion refusal and the receiver's setting to disable use of friends' transcoders when building a capped direct playback URL. Check the owner's current policy before starting a capped progressive encode.

## 0.0.234 native app 4K delivery

- [x] Correct Proxy-mode native PlaybackInfo URLs without changing ffmpeg's internal path.
- [x] Preserve original-file static playback for known native clients when the friend address is private; leave browser and official Android phone fallback intact.
- [x] Evaluate a capped direct gateway against the selected file when a peer offers multiple versions.
- [x] Pipeline relay reads/writes under backpressure, preserving byte-exact range resume and cancellation.
- [ ] Run real affected 4K title on Moonfin (Fire Cube, Sony Android/Google TV, Apple TV); confirm original video/audio delivered, no hidden conversion, actual route and sustained WAN throughput. Compare direct owner vs federation; look for `Upstream data gap` and `stalled/dropped` log events. Dolby Vision metadata/HDMI output need physical verification.

## Queue (owner's request of 2026-11-15, after 0.0.227)

Hardest and most useful first. Each is its own release.

1. ~~Web additions on every theme.~~ Done in 0.0.228; what is left of it is listed there.
2. **Apps and platforms.** (a) Android phone app direct from the owning server (needs a source shape its player accepts; copy play is the route, see `DIRECT-PLAY.md` steps 4-8). (b) A friend's separate subtitle file burned in on this server fails (ffmpeg gets a placeholder path). (c) A picked copy of an owned title is not copy-played by its server. (d) Friends reached through a link are not covered by the linked rule. (e) Players handed a private address inside a converted (hand-off) playlist: `PlayerReach` is applied to downloads, redirects and direct-play offers only.
3. ~~Experience.~~ Done in 0.0.229.
4. **0.0.230/0.0.231 (copy plays on weak servers, sound-only conversion, Dolby Vision range, play without a burned subtitle).** Released from `work/copy-play-codec-tag`; notes in `DIRECT-PLAY.md`. Still open from it: a title whose only blocker is a PGS burn-in plays without that subtitle; apps that echo the remembered sound track back; the http-to-https redirect gap; the stale listing after a Radarr upgrade. Another session's unreleased work was also numbered 0.0.230 in `~/Documents/jf-w-225` (uncommitted); it must rebase onto the current release and take the next unused version.

## 0.0.233 — private Flex connections

- [x] No Flex addresses or account IDs in Federation management responses, viewer catalog or playback paths; opaque aliases replace upstream names, and Flex is excluded from friends-of-friends introductions.
- [x] Encrypt the saved Flex base address alongside the account token, including migration from 0.0.232. Route media and images through this server, with the account credential in server-side authorization headers. Do not forward viewer identity or conditional headers upstream. Do not follow upstream redirects or serve upstream manifests/error documents as media.
- [x] Stock Jellyfin 12.4 smoke checks address hiding, persisted encryption and restart, admin/viewer playback and seek, offline listing, and absence of the source address in Federation receiver logs. Unit tests cover the saved-origin boundary, private aliases, discovery eligibility and relay header isolation.
- [ ] The receiving server's own network address remains visible to the remote operator. No third-party proxy, production server, or real community server was used.

## 0.0.232 — Flex Jellyfin account servers

- [x] One-way sign-in with the owner-approved base URL, regular username and optional password. The remote server needs no plugin. Only an encrypted session token is persisted; it is never returned by the admin API or player URL.
- [x] Movie and TV library mapping, catalog paging, primary artwork mirroring, proxy playback, disabled/offline catalog handling, and last-resort ordering for Flex sources in smart and ordinary source selection. Existing local titles stay preferred.
- [x] Disposable Jellyfin 12.4 checks with no plugin on the source: protected and passwordless accounts, invalid sign-in, local admin-only endpoint, movie import, playback and byte-range seeks as admin and ordinary viewer, and offline library error without treating it as an empty catalog. The existing direct/proxy peer matrix passed.
- [ ] Remote conversions, native downloads, direct links, friend-to-friend features, music and other media types are not supported for Flex accounts. Account sessions that expire must be reconnected by removing and adding the server again. No real third-party server or living-room client was contacted.

## 0.0.229 — a tab opens at its first page; home rows and search by server; tabs at once; copy plays called what they are

- [x] **Fix: a server tab showed a late slice of its list, or nothing** (owner's report on 0.0.228, library of about 900 titles: "sorting media by server still is broken"). jellyfin-web keeps a library's page position in the page's own state and in the browser (`localStorage`, key `movies - <library id>` and the like, field `StartIndex`). Choosing a tab kept it, so a server with fewer titles was asked from the middle (`startIndex=200` of 63) and "This server" from beyond its end gave an empty page. `setOriginFilter` now calls `firstPageOfEveryLibrary()` when the tab really changes: every saved `StartIndex` goes to 0 and the open page's state is set through its own updater (found by `walkPageFibers`). The two-server lab never saw it because its library fits one page; stage `tabs` now runs with a five-title page and picks each tab from page 3.
- [ ] A library page of the older kind (lists refreshed with `notifyRefreshNeeded`) that is already open keeps its position in memory; only its saved position is cleared. For a friend's tab the server still starts over when the position is past the end; for "This server" it does not.
- [ ] Not seen on the owner's library, only on the lab.
- [x] **Home rows answered by the server.** Recently Added, Continue Watching and Next Up carry the chosen tab (`isHomeRowUrl` in the web script). Their endpoints take no id list, so `FederationLocalOnlyItemsFilter.AnswerHomeRowAsync` asks Jellyfin for more (`WidenedLimit`: five times, 60 to 300), keeps what the tab holds (`HomeRowRule`: an episode goes by its show, a track by its album; titles whose every server is offline are always left out) and cuts the row to the asked length. The browser no longer hides cards on the home page under a server's tab.
- [x] **Search answered by the server.** Jellyfin ignores `ids` when `searchTerm` is set, so a server tab's search is narrowed in the answer the same way. Before, the browser hid the other cards; apps got everything.
- [x] **Choosing a tab on the home page refreshes its rows.** jellyfin-web keeps the rows' answers (across page loads); `reloadLibraryItems` now marks them stale before asking the rows to refresh. It used to refresh first and got the kept answer back.
- [x] **Tabs drawn with the page.** The server names of the last catalogue are kept in the browser (`federationOriginNames`: names and a number derived from the token, never the token) and used until the catalogue answers.
- [x] **Copy plays are not "converted".** `FederationPlaybackRoutes.RecordCopyPlay` notes a hand-off served as a copy play. Playback Info then says the friend "sends its file as it is, repackaged for streaming" with Conversion "None", and the owner's dashboard shows the play as DirectStream instead of Transcode (`FederatedRoute.OwnerPlayMethod`). The route name sent between servers is unchanged (`friend-converts`).
- [x] `scripts/federation_ui_smoke.py` stage `home`: the rows over the API for both tabs (full length, an unknown server name gives an empty row), then Chrome on the home page and the search page under each tab with no card hidden.
- [ ] Under a server's tab the home page still lists every library under My Media, and search still lists people, studios and artists from everywhere: only titles are narrowed.
- [ ] A row asked with no limit is narrowed but not widened; a row whose first 300 titles hold fewer than the asked number for the tab comes back short.
- [ ] Continue Watching and Next Up were narrowed in unit tests and over the API shape only: the lab's viewer has nothing in progress, so Chrome showed Recently Added only.
- [ ] The copy-play wording was not seen in a browser; the unit tests cover the rule and the two-server check covers Playback Info for ordinary plays.

## 0.0.228 — the web additions on every theme; three sign-in fixes

- [x] `scripts/federation_theme_smoke.py` (stage `themes` of `federation_ui_smoke.py`): for dark, light, appletv, blueradiance, purplehaze, wmc and the community stylesheets ElegantFin, Scyfin and Zesty it opens the library page, a title owned here with a copy elsewhere, a friend's title, its "..." menu and the "Download to this server" dialog in Chrome and measures every piece of plugin text against what is painted behind it (a theme's gradient at every colour it names). 189 pieces, lowest 4.36:1, no gradient painted by the plugin.
- [x] **Fix: the chosen server tab was hard to read on light themes.** It wrote in `--fed-accent-strong` (promised 3:1 on the bare surface) on top of `--fed-accent-soft`: 2.76:1 on Light, 2.65:1 on ElegantFin, 3.1:1 on Apple TV. New token `--fed-accent-on-soft` (4.5:1 on the wash). The "From" label used opacity .55 (3.5:1); it now uses `--fed-text-muted`.
- [x] **Fix: nothing of the plugin for up to 30 seconds after a page load.** The script starts before jellyfin-web has a session; the first `ClientCatalog` request went out with no token, was refused, and was asked again only by the 30 second timer. Friends' titles had no server name, no badge, no menu entries and no server tabs until then. `loadSession()` now runs again as soon as a token appears or changes (`watchSession`, every second), and `getToken()` reads the stored session by the address fields jellyfin-web really writes (`ManualAddress`, `LocalAddress`, `RemoteAddress`; it looked for `Url`, which is never there).
- [x] **Fix: an administrator was treated as an ordinary viewer until a reload.** `resolveAdminState` ran once, before `ApiClient` existed, and never again: no "Download to this server", "Hide from this server" or "Stop sharing". It now asks `/Users/Me` when `ApiClient` is not there yet and runs again on sign-in; signing out forgets the last person's catalogue and rights.
- [x] **Fix: menu entries missing on a slow menu.** The "..." entries waited 20 frames (a third of a second) for jellyfin-web to draw the menu; now up to 5 seconds.
- [x] **Fix: title-page additions went to a hidden page** when one title was opened from another (`detailScope`).
- [x] Gate on 2026-11-16: see the release notes.
- [ ] Not opened by the theme check: the friends' rows on the home page, the player overlay ("Playing from", loading bar, Playback Info block), toasts, the SyncPlay entries, the progress ring on a poster during a server download, and the settings page inside the dashboard. Their colours come from the same tokens and the token rules are unit-tested (`Web/tests/federation-theme.test.js`), but no browser has measured them.
- [ ] Not judged: the dialog's submit button and a dialog header gradient are the theme's own (Apple TV: its own button is 2.86:1). The check skips them on purpose.
- [ ] ElegantFin leaves a gap above the server tabs (its own top padding for the library header). Cosmetic.
- [ ] Community themes were measured at the versions fetched on 2026-11-15; they change often.

## 0.0.227 — downloads and players never get a private address; full pages; catalogue requests that finish; the plugin's dashboard page

- [x] **Download without a private address.** A device that downloads a friend's title was redirected to the friend's address exactly as this server knows it. When that is a LAN or Tailscale address or a local name, the device was shown an address it cannot open. Such a friend's file now comes through this server (`DeviceDownload.Decide`, `PlayerReach.IsPrivateAddress`), and so does one from a friend set to Proxy, which used to be ignored for downloads.
- [x] **Players too.** A direct-play request is not redirected to a private address, and apps are not offered it to fetch from, unless the player is plainly on the same network (both on Tailscale, or the same IPv4 /24): `PlayerReach.PlayerCanOpen`, used in `FederationDirectStreamRedirectFilter.RedirectTarget` and the two `SupportsDirectPlay` offers in `FederationMediaSourceProvider`. `FEDERATION_PLAYERS_REACH_PRIVATE=1` in the server's environment restores the old behaviour for a server whose every viewer is local; the container checks set it because their servers know each other by container name.
- [x] **Full pages.** Titles whose every server is offline or switched off are left out of `/Items` library queries by the server (`FederationLocalOnlyItemsFilter.UnavailableItemIds`, into the query's own `excludeItemIds`), so pages are full, the count is right, and apps get the same list as the web client. The browser used to hide those cards after the page was filled. The titles stay in the library and return with the server.
- [x] **Fix: a server not checked yet hid its titles.** `ClientCatalog` treated "not checked yet" as offline, so after a restart friends' titles were hidden in the web client until the first check. Only "known offline" hides now.
- [x] **Fix: a friend's catalogue request failed forever on a large library.** `Peer/Items` lists every id of a library in one internal read with a 30 second limit; on a large library and a busy disk it was cut off, answered as an unhandled error, and started from nothing on the friend's next try. Seen on the owner's home server: 364 failures in three days, one per minute. The read now runs once per list in the background with a 10 minute limit; a request waits 20 seconds, then gets the last complete list or "try again in 30 seconds" (`GetStableItemOrderAsync`, `LoadStableOrderAsync`). A timed-out internal read is a warning and a 503, not an unhandled error.
- [x] **The plugin's page under Dashboard → Plugins.** It had no logo and "Repository: Unknown", and on a hand-copied install an error banner and no notes. `Services/FederationPluginPageFilter.cs` answers the three requests the page makes for this plugin when Jellyfin has nothing (logo built into the plugin, installed version with its notes). The manifest now writes versions with four parts so the page recognises the installed version from a repository install.
- [x] `scripts/federation_ui_smoke.py` (real Chrome, two servers): server tabs full with no hidden card, download relayed, plugin page complete, friend offline leaves full pages and returns. `scripts/federation_peer_smoke.py` now expects offline titles to be left out of lists and kept by id.
- [ ] Not reproduced on the owner's servers: which of their servers handed out a private address. Their home server knows its friends by https names.
- [ ] Not measured on the owner's home server: how long the full list of its largest library takes. If it is over 10 minutes the catalogue request still fails (it now says so in the log: "Could not list this server's titles for friends").
- [ ] A converted play handed off to a friend (HLS playlist with the friend's address) still carries a private address when that is all this server knows; see Queue 2(e).
- [ ] The plugin page fix for the installed version needs the new four-part manifest version; older versions listed in the manifest keep three parts and are not marked "Installed".
- [ ] Jellyfin's trickplay task still logs an error for every friend title (it tries every video; a friend's title has no local file). Not something the plugin controls.

How the home server's log was read (addresses masked, nothing copied out):

```sh
grep -E "\[(ERR|WRN)\]" log_YYYYMMDD.log | grep -i federation \
  | sed -E 's/^\[[^]]+\] //; s/[0-9a-f]{32}/<id>/g; s#https?://[^ "]+#<url>#g; s/[0-9]+/N/g' | sort | uniq -c | sort -rn | head -30
```

## 0.0.226 — Windows servers: direct link and pairing

Asked for on 2026-11-15: friends who run Jellyfin on Windows must be able to use the direct link. Design notes: `docs/DIRECT-LINK.md` "Windows servers", `docs/PAIRING.md` "Windows and two fixes".

- [x] The link key loads on Windows (`DirectLinkIdentity.KeyFlags`). Before, every link a Windows server dialled failed with "the platform does not support ephemeral keys", and the key was never saved.
- [x] A friend can dial in to a Windows server with Windows Firewall on and no rule: the accepting side keeps its punched socket and carries the link through `Services/DirectLink/UdpBridge.cs`. Before, the friend's first QUIC packet was dropped and the link ended as "the friend didn't answer".
- [x] The same for the accepting role of a paired link.
- [x] Pairing: an answer code from a server whose clock runs a second behind is no longer refused as "time is off".
- [x] Pairing: confirming the safety number on both servers now finishes (tokens swap) in either order; it used to hang until the link reconnected. Found with the lock off; pairing itself stays review-locked.
- [x] `scripts/federation_windows_smoke.py`: real Windows 11 machine against a Linux container. Direct scenario 8/8 (both directions connected, a title played each way over the link, 780 to 1,290 Mbps on the LAN). Paired scenario 8/8 in both roles on a private unlocked build.
- [x] `scripts/federation_directlink_smoke.py --bridge` runs the Linux accepting side the Windows way; its confirm calls send the safety number again (the `paired` scenario had gone stale), and the "connected with a speed" check waits for the measurement instead of reading it once.
- [x] Gate on 2026-11-15: clean Release build with 0 warnings; 2,108 plugin tests twice; NAT matrix `all` 32/32 the normal way; the Windows way 31/32 in a run that shared the machine with the Windows check (the one miss read "connected, 0 Mbps", most likely the speed read before it was measured; that race is fixed above) and `cone` 27/27 run alone; `paired` 19/19 both ways on a private unlocked build. The bridge is slower on Linux (330 to 450 Mbps in the harness against 1,700 without it) because the punched socket was first used asynchronously; Linux never uses it outside the test switch. Web and Companion code untouched, their suites not rerun.
- [x] Released as 0.0.226 after 0.0.225, on the owner's word ("release them both", 2026-11-15). The merge touched no file 0.0.225 changed except the notes; unit and web suites were run again twice on the merged tree, the NAT and Windows runs are the ones above.
- [ ] Two real home routers with Windows on one side. The check above was one LAN with the harness's own STUN responder, so it proves the firewall and Windows' QUIC, not NAT behaviour (that is the container matrix, on Linux).
- [ ] Windows 10: untested. Its TLS may not offer QUIC; the status line should then say direct links are not available.
- [ ] Jellyfin installed as a Windows service under another account, and third-party firewalls.
- [ ] Pairing files on Windows: `RestrictToOwner` and the pairing certificate's Unix mode do nothing there, so the files rely on the data folder's own permissions. Give them an owner-only ACL before pairing is unlocked.
- [ ] Each side takes the first path that answers; servers joined by several networks at once (two LAN cards, LAN plus VPN) can pick different paths and the link is refused as "not the friend's address". Needs a final "this path" punch packet from the dialler. The Windows rig pins one address per side.
- [ ] A friend made by address still needs a reachable https address. "No port forwarding at all" is pairing, which is locked for review since 2026-10-23.

## 0.0.225 — one Video dropdown for every server's copy

- [x] Every copy is labelled resolution · bitrate · codec · abbreviated server (`LOCAL` for this server), rather than a bare server name or file size. Offline copies keep their offline warning.
- [x] A linked server's clearly better copy stays at the front; multiple leading linked copies sort by width, then video bitrate. The existing 4K-over-1080p comparison is unchanged.
- [x] On enriched jellyfin-web item pages, the separate Version row is folded into an enabled Video row. Changing Video updates the native source selector and therefore its `mediaSourceId`, Audio and Subtitles flow; ordinary local version controls stay unchanged.
- [x] Full automated gate on the edited files: 2,103 plugin tests and 165 web tests; Release plugin build with zero warnings.
- [x] Disposable owned-title two-server fixture passed all 10 stages against the rebuilt Release DLL: real quality/server labels, exact selected-copy streaming and seek, incompatible-copy fallback and full source attribution. An earlier run correctly rejected a stale pre-change DLL.
- [x] Real Chrome on the two-server fixture: one enabled Video dropdown with the exact labels, no Version row, and a pick moves the native source (`browser_video_picker` in `scripts/federation_owned_title_smoke.py`, run with `FEDERATION_QA_BROWSER=1`). Browser stages sign in through `scripts/federation_browser.py`: the sign-in form leaves a headless browser on the sign-in page on Jellyfin 12.4's web client, plugin or not.
- [ ] Not looked at on the owner's live library.

## 0.0.224 — server tabs that work, and one card per title with every server's copy

- [x] Library server tabs (All / This server / each server): the server now answers the tab, so every page is full and the count is that server's count. Before, newer library pages asked through XMLHttpRequest, which the tab did not catch: the browser got an ordinary page of the whole library and could only hide cards on it ("1-100 of 742" with one card).
- [x] A server's tab also lists titles owned here that the server has too. Such a title has one card (the own one), so no tag could find it; the tab is answered from the catalogue (`federationOrigin=<server name>` on `/Items`, `FederationLocalOnlyItemsFilter.ItemIdsOnServer`, put into the query's own `ids`).
- [x] The tabs sit directly above the grid as one row of pills that scrolls sideways on a phone (they used to land under the grid on newer library pages).
- [x] A title owned here lists every other server's copy in its version list (`FederationMediaSourceNameFilter.WithOtherServersCopies`); the own file is "This server" and comes first, unless a linked server's copy is clearly better (`OwnedTitleFriendCopies.IsBetterCopy`: picture a fifth wider, or same size at 1.5x the bitrate), which then leads.
- [x] A copy picked there plays from its server when the device plays it as stored; when it does not, the own file plays (`FederationPlaybackProfileFilter.DivertOwnedTitlePick`, `OwnedTitleFriendCopies.Order` with preferred ids). A linked server's better copy is also offered first to players that name no copy.
- [x] Stages added to `scripts/federation_owned_title_smoke.py` (version list, picked copy, fallback, server tab incl. a stale page number).
- [x] Gate for 0.0.224: clean Release build with 0 warnings, 2,102 plugin and 182 web tests twice, Companion 224 pass with the same 3 `RcloneBootstrapperTests` failures, and the owned-title (10 stages), versions, linked, handoff, standby and sound-help container runs.
- [ ] Not seen in a real browser against a live library: the tab row was only rendered in a test page, and the reload of the newer library pages after a tab click (query cache found through the page root, else a page reload) is untested there.
- [ ] "A linked server's better copy leads" is covered by unit tests only; no linked pair in the smoke holds a better copy.
- [ ] A picked copy the device cannot play as stored is not repackaged or converted by its server (copy play is wired for federated titles, not for copies of owned titles): the own file plays instead. The viewer's sound and subtitle choice is not carried to a picked copy.
- [ ] Home page rows and search still hide cards in the browser; a title owned here is not shown under another server's tab there.

## 0.0.223 — player fixes: copy play, and linked servers never convert for each other

Plan of record and takeover notes: `DIRECT-PLAY.md`.

- [x] A player that cannot take the plain file (another wrapper, or an app that only reads playlists) gets the title repackaged by the server that holds it, picture and sound copied, even when that server converts nothing. The viewer's server does no work and carries no bytes.
- [x] The owner's rewrite cannot start an encoder; a request that needs one is refused there and handled as before.
- [x] A linked server's title is never converted on the other server. The play is refused with what the device could not take (picture format, sound format, quality setting, subtitle), in the answer, the log and on the player's screen.
- [x] The "this server converts nothing" refusal also holds with "use friends' converters" off (it used to be skipped).
- [x] Two-server and three-server checks added to `scripts/federation_handoff_smoke.py` and `scripts/federation_linked_smoke.py`.
- [ ] Not tried on a real phone, TV or desktop app. Whether an app shows Jellyfin's on-screen message depends on the app.
- [ ] Copy plays are still labelled "friend converts" in Playback Info and the dashboard.
- [ ] Seeking inside a copy play on files with sparse keyframes, mixed https/http in browsers, and a viewer's server that converts nothing: steps 4, 6, 7 in `DIRECT-PLAY.md`.
- [ ] Friends reached through a link are not covered by the linked rule.

## 0.0.222 — which way titles flow over a link

- [x] Per link: both ways, only this server's titles go there, or only theirs come here. Either server's admin sets it (Friends → the linked server → Manage → Link); the other server takes the same setting, and when they disagree the narrower applies. Titles of the linked server itself are hidden and removed from the library; friends used through the link, sound help and the link itself are unaffected.
- [x] Three-server check in `scripts/federation_linked_smoke.py` (set on B, shown mirrored on A, C's title stays, set back from A).
- [ ] The sending server does not refuse its catalogue to a linked server that should not receive it; the rule is applied where titles would show. Fine between two servers of one owner; add a refusal if links ever join different owners.
- [ ] Dropped by the owner (2026-11-11): conversion jobs between linked servers. `LinkPeerStatus` keeps unused fields for it.

## 0.0.221 — the right version for the device

- [x] One friend holding several versions of a title (4K HEVC beside 1080p H.264): the device gets the version it plays as stored under the title's own id; later requests of the play keep it; a version picked by the viewer still plays. Before, the biggest version was offered first and converted. `scripts/federation_versions_smoke.py` (fails on the old behaviour).
- [x] A copy that plays as stored goes before one whose picture must be converted (same language, not struggling), unless it is a much smaller picture.
- [x] Desktop app offered originals directly (by client name). Not checked on the real app: if its shell does not accept a remote address it falls back to the route through this server, as before.
- [ ] Android phone app still gets video through this server.

## 0.0.220 — injected UI follows any theme

- [x] Every colour, corner radius and font the web script adds comes from `--fed-*` tokens derived from the live theme; text is checked for contrast on its surface, and the player overlay keeps a plate that reads over any picture. A theme or Custom CSS can set `--federation-<name>` to override a token.
- [x] Re-derived when the theme link, Custom CSS, body classes or the system colour scheme change.
- [x] Checked in Chromium against Jellyfin 12's own stylesheets with the six stock themes and three community themes (ElegantFin, Zesty, Scyfin): badge shown, all contrast checks pass. Harness was temporary, not in the repo.
- [ ] Not looked at by eye on every injected surface (downloads list, action sheets, player Playback Info) under each theme; the settings page under Dashboard is not part of this.

## 0.0.218 — apps play friends' titles as stored

Owner's rule (2026-11-11): apps must play a friend's or linked server's title directly; converting on this server is the last resort, not the default.

- [x] Android TV app is offered a friend's original to play as stored. Cause of the conversions: every federated source was offered with `SupportsDirectPlay=false` to any client named "Jellyfin ... Android ...", and Jellyfin then gives a server-driven app only a conversion address (HLS through this server's ffmpeg), even for a file the TV plays as stored. The TV app opens a remote source's own address as a file, so in Direct mode it now fetches from the friend's `DirectStream` gateway itself. The Android phone app stays on the relayed route: its player reads a direct-play Http source as an HLS playlist.
- [x] A browser or app is offered a sound track it plays when the usual one does not and the copy has another in the same language (`DevicePlayFit.PlayableAudioIndex`).
- [x] Two-server check: TV identity gets the original with no conversion address and a working direct request; phone identity keeps the relayed route (`scripts/federation_peer_smoke.py`).
- [ ] Not checked on a physical TV, phone or desktop app.
- [x] 0.0.219: a friend's subtitles and subtitle fonts come from the friend even when it converts no video for us (`RemoteMediaPath.IsSubtitleOrFont`, token answer `subtitles`, `PeerPlaybackGrants.RecordSubtitles`, `Handoff.SubtitlesOnly`). Fixes a separate subtitle file (sidecar) failing to load; both servers need 0.0.219. E2E stage in `scripts/federation_handoff_smoke.py`.
- [ ] Burning a friend's separate subtitle file into the picture on this server still fails (ffmpeg gets the `FederationLibraryManager.RedactStreamPath` placeholder as its input). Needs the file fetched to a local temporary copy first, or the conversion done by the friend.
- [ ] Android phone app still gets its video through this server's ffmpeg (copy when the device plays the codecs). A direct route needs a source shape that app's player accepts.

## Unreleased watch-party, integration and playback review branch

- [x] Add negotiated party wire v2: per-link connection IDs and sequences, send-time-aware heartbeats, bounded work/outbox queues, one pending heartbeat per link, and version-1 compatibility for older friends.
- [x] Reject stale heartbeat corrections and provider-id fallback to a demonstrably different runtime. Full multi-edition/timeline mapping and automatic reconnect are not claimed.
- [x] Let converted HLS work without a configured public address without trusting request Host/forwarded headers.
- [x] Replace same-device stale bandwidth reservations and water-fill estimated capacity across active plays instead of returning a routine second-play 429. Physical fluctuating-WAN validation remains separate.
- [x] Persist viewer/playback token hashes across restarts, flush on shutdown, and serialize token-file writes. No user-visibility/privacy defaults were changed.
- [x] Add a discovery-only Integrations tab and GitHub `integrations/catalog.json`; compatible Plex support appears with its install state and guide. No package downloader, unsigned installer, remote HTML/JavaScript, or third-party executable loading was added.
- [x] Align the Plex add-in and installation guide with core 0.0.207.
- [x] Focused regression suites, full 1,806-test plugin suite, 227 Companion tests, 154 web tests, and the two-server eight-stage party smoke pass. The smoke also verifies the bundled integration catalog without downloading code.
- [x] Repeat the complete automated suites on the final files twice: 1,806 plugin + 227 Companion + 154 web tests per pass, plus catalog validation and the live two-server party/catalog smoke.
- [ ] Run real web/Android/TV party clients and fluctuating-WAN/concurrent-viewer checks before release.
- [ ] Deferred to later reviewed phases: automatic party reconnect, a host-sequenced control revision model, signed package installation/rollback, and an out-of-process add-in sandbox. This branch does not claim those features.

## In progress — automatic copy and server switching (0.0.209 holds steps 3a, 4 and 5; 0.0.210 steps 1 and 2; 0.0.211 step 3b)

Owner's goal: pressing play always ends in video without the owner or viewer choosing anything, and without new settings. Work order is hardest first.

Agreed rules:

- A copy on the viewer's own server wins whenever it can play. If it would need converting, a friend's copy that plays as-is is tried first, then conversion.
- Friends' servers are ranked on measured delivery speed; a server whose upload cannot carry the copy is not picked.
- Audio language follows the user's Jellyfin preference, English when unset.
- A server with no adequate GPU or CPU behaves as "never convert" automatically; the existing setting stays only as an override.
- Converting on the receiving server for light work (HDR to SDR, audio only) is wanted later, not now.

Steps:

- [x] 1. Mid-play switch between friends' servers for converted (HLS) plays (0.0.210): `HandoffStandby` lists a second friend's copy in the master playlist as a redundant variant (same attributes, the other friend's `main.m3u8` through the playlist relay). Offered only when the video is converted, segments are MPEG-TS, both copies are within a second in length, the sound language maps and no subtitle track is selected; a friend whose link would carry less is not offered. No reservation and no conversion on the standby until a player asks; `RemoteTranscodeHandoffs` keeps every server a play used (`AddStandby`, `Activate`, `TakeStopAll`) so the stop reaches all of them and pause pings follow the player. `scripts/federation_standby_smoke.py` covers it on three servers, including hls.js 1.7.3 in headless Chromium losing its server mid-play (moved after 3 s, no pause, on a stopped container). Not covered: a server that hangs instead of refusing (the player waits out its own timeouts), fMP4/HEVC plays, plays with a subtitle track, ExoPlayer/AVPlayer, and direct-played files (they need a reload).
- [x] 2. Start on another friend (0.0.210): when the friend picked for a new converted play does not answer its master playlist within `HandoffStandby.StartCooldown` (8 s) or answers with an error, `StartOnAnotherServerAsync` starts the play on the next friend holding the title and notes the failure for copy ranking. A 403 keeps its existing handling. Follow-up requests addressed by the first copy's id (external subtitles) still go to the first friend, so this is limited to plays without a selected subtitle track. A timed watchdog on the first segment is not built: segments go from the friend to the player, so this server cannot see them; the standby variant is what covers that case.
- [x] 3a. Codec- and language-aware copy choice (0.0.209): `DevicePlayFit` compares each copy with the device profile the player sends; `SourceSelectionScorer` ranks an as-stored copy above one needing conversion, treats "device cannot play it and nobody may convert" as last resort, and prefers sound in the user's language (English when unset). `ViewerCopyBinding` makes the title's own media source id mean the chosen copy per user and device for the whole play. Active with smart selection on, and always on a server set never to convert. Provider-level test covers browser, TV, explicit pick and follow-up requests.
- [x] 3b. Own-copy rule (0.0.211). With dedup on, `FederationItemPersistenceService.HasLocalMatch` never creates a library item for a friend's copy of a title this server owns, so the own file always plays. New: `FederationMediaSourceProvider.FriendCopiesForOwnedTitleAsync` offers a friend's copy on the owned title only when `DevicePlayFit` says the device cannot play the own file as stored and can play the friend's copy as stored; `OwnedTitleFriendCopies` remembers the offer per viewer, device and title for the stream request that follows, `FederationPlaybackProfileFilter.OnActionExecuted` puts the friend's copy first in the PlaybackInfo response and drops one Jellyfin found unplayable as stored (never left for conversion), and `FederationDirectStreamRedirectFilter` sends the stream request to the friend. `scripts/federation_owned_title_smoke.py` covers it on two servers. Not covered: episodes were not run (same code path, movies only tested), Proxy-mode friends are unit-tested only, the friend's dashboard does not list the viewer, and Playback Info does not name the friend for an owned title.
- [x] 4. Automatic "can this server convert" (0.0.209): `TranscodeHardware.TooWeakToConvert` (no hardware encoder and fewer than 4 CPU threads) makes the default `LocalTranscodeRestriction.None` act as `BlockAll` through `TranscodePolicy.Effective`; `AlwaysAllow` overrides. The settings page says when the automatic check is the reason.
- [x] 5. Link-speed history (0.0.209): `LinkSpeedHistory` keeps up to 24 readings per friend in `federation-link-speeds.json`; sampled each sync (hourly) until a day is covered, then daily; `GetMeasuredLinkMbps` returns the average. Only the friend-to-here direction is timed; an upload-direction reading is not done.
- [x] Gate for 0.0.210: clean Release build with 0 warnings, 1,959 plugin and 163 web tests three times on the final files, catalog check, Companion 224 pass with the same 3 `RcloneBootstrapperTests` failures, and the standby (5 stages, with hls.js in headless Chromium), handoff (12 stages) and peer (10 stages) container runs.
- [x] Gate for 0.0.211: see the release commit; same suites plus the owned-title container run (5 stages).
- [x] Upload-direction speed reading: dropped by the owner on 2026-11-10. Each server times the direction it receives, which is the only number the choices use.
- [x] Startup log line for the conversion rule (0.0.216): `TranscodePolicy.Describe`, logged once by `FederationEntryPoint`.
- [ ] Light conversion on the receiving server (HDR to SDR, audio only): deferred by the owner; the audio half is now part of "Requested next".
- [ ] Physical players for steps 1 and 2 (TV, phone, Apple): not done. Released on the owner's release-per-phase instruction with that stated in the release notes.

## Requested next (owner, 2026-11-10) — not started

Order given by the owner: finish the list above first, then the settings page.

- [x] Settings page redesign (0.0.215): seven tabs (Friends with pools and friends of friends, Libraries, Hide titles, Downloads, Free up space, Settings, Log); settings autosave (`scheduleAutosave`, each card's `data-fed-save` names its endpoint); library choices keep one explicit Save (`librariesDirty`, `saveIncludesLibraries`) because saving adds or removes titles; per-friend Manage panel in four sections that autosave. Browser check: two disposable servers, every change verified through the API. Originally: no UI commits by the other maintainer exist from late October or November 2026 (checked every branch and GitHub on 2026-11-10; their last commits, the `Web/` module move and the logo, are in master), and the owner said to start fresh in that case. No CSS gradients (owner preference). Go through every button and setting and decide whether it is needed.
- [x] Linked servers (0.0.213). Owner decided (2026-11-11): to friends the linked server *is* the same server, nothing for friends to accept. Design: each linked server lends its own direct friends with its own key; codes are RFC 6238 on both admin pages; see AGENTS.md "Since 0.0.213". Known limits: a friend's per-user rules for the lending server's users do not match the other server's users (friend-level sharing applies); the friend's dashboard shows viewers of both as the lending server; watch parties, viewer reports and direct links with friends through a link are off.
- [x] Sound help on a linked server (0.0.214): picture copied, only sound sent to the linked server and back as AAC stereo; wrapper-only changes done locally with no conversion; loading bar explains with an ETA; nothing saved (owner chose "convert each play"). Not done: quality choice for the sound (fixed AAC 192k stereo), own titles (Jellyfin converts those itself), physical-device checks.
- [x] "Check support" (0.0.212): Advanced → Who converts video. `Services/PlaySupportReport.cs` (player tables, same test as the per-device copy choice), `PlaySupportReportService` (background, one run at a time, 60,000-file cap, kept in memory), `GET/POST Plugins/Federation/PlaySupport`. Player lists are typical capabilities, not measured devices; hardware-dependent support counts as not playing. Not shown in a page section of its own until the redesign.

## 0.0.208 — smart playback, quality ladder and settings grouping

- [x] "Playing from <server>" label and "Why this copy" in Playback Info; relayed static plays record their observed route.
- [x] `LocalTranscodeRestriction` (None / BlockFriends / BlockAll) enforced at token mint, gateway and local conversion.
- [x] Opt-in smart source selection (`SmartSourceSelection`, default off): pure scorer with dwell, memory and failure back-off. A per-device default copy is not claimed; Jellyfin plays the source whose id equals the item id.
- [x] Opt-in adaptive quality ladder (`AdaptiveQualityLadder`, default off) for converted streams on owner hand-off and local conversion. Abandoned level files wait for Jellyfin's own cleanup.
- [x] Advanced settings grouped into six sections with a filter.
- [x] Standalone Plex plugin project and container smoke. It is not published in the catalog yet; the copied add-in DLL remains the documented install.
- [x] Gate on the final files, twice: clean Release build with 0 warnings, 1,911 plugin and 163 web tests; Companion 224 pass with 3 `RcloneBootstrapperTests` failures that predate this work; integration catalog check; disposable two-server handoff (including both ladder stages), peer and Plex plugin smokes.
- [ ] Physical players on a throttled link for the ladder, and two servers holding the same title for smart selection.
- [ ] Web-reported screen size/HDR for selection, and a per-viewer pinned copy.

## 0.0.207 — playback compatibility, capacity and truthful diagnostics

- [x] Report play method, observed transport, conversion location, original/delivered formats and conversion reasons independently. Unknown play methods/routes are no longer presented as Direct Play, and alternate sources use the same capability flags as provider sources.
- [x] Add bounded, rate-limited, URL-free per-device route telemetry and use recent real measurements with headroom, fast stall reduction and conservative recovery. Native clients without telemetry retain declared/server-route limits rather than fabricated measurements.
- [x] Preserve every Jellyfin remote media source and its exact `mediaSourceId` through provider IDs, DirectStream, playback grants, native loopback, HLS/progressive/subtitle requests and transcode handoff. Clients can negotiate between remote encodings instead of always receiving the first file.
- [x] Share measured friend capacity between playback sessions, coalesce requests by PlaySessionId, expire/release reservations, and return a clear capacity refusal when no usable allocation remains.
- [x] Extend the opt-in prepared web player to episodes, bounded quality step-down/up, and startup recovery through a freshly authorized replacement session. Do not splice different files or transcoders into an active response.
- [x] Mark over-cap Proxy/Plex sources for real conversion, cap converted output, and stop throttling the original input that ffmpeg must decode.
- [x] Improve native-app compatibility: identify clients from authenticated session data or standard Jellyfin headers on token-only requests, enable original direct play only for suitable native transports, preserve Android/browser fallbacks, and refresh cached negative transcode capabilities when a friend re-enables handoff.
- [x] Automated gate passed twice: 1,788 plugin, 227 Companion and 153 web tests per pass, plus clean builds and private-sharing sandbox checks. Focused playback suites and Release builds also passed. The disposable two-server handoff smoke passed negotiation, owner conversion, direct segments, seek/subtitle/audio, stop/log cleanup, revocation, opt-out fallback, off→on recovery, concurrent-session refusal and owner restart.
- [x] The full push gate passed on the review branch, including the Windows Companion cross-build and disposable Plex/Jellyfin integration with real media mounts, Range handling, media decoding and sharing revocation.
- [ ] Validate the same title on the physical F213/Firefox setup and affected handheld/TV devices, including original vs converted codecs, startup/seek, subtitles, stalls, dropped frames and actual route measurements.
- [ ] Complete concurrent-viewer and fluctuating-WAN playback checks. The automated Plex/Jellyfin gate is not a physical-device or live-WAN substitute.

## 0.0.206 — sparse updates, inherited ratings and playback repairs

- [x] Preserve omitted configuration/settings fields instead of erasing friends or re-enabling sharing; require an explicit friend sharing scope and keep omitted friend limits. Validate server streaming/WAN values before mutation, permit fixed-address paired-friend tests/edits, and reject whitespace-duplicate mapping names (B91/B92, B106, B682/B55, B720, B766 and the partial-settings group).
- [x] Enforce per-user and global rating ceilings through series/season/episode parent chains during sync, visibility, stream-time authorization and shared-path checks (B640).
- [x] Restore read-ahead transport fallback without redirecting access denials, retain audio/text-subtitle choices for capped Direct sources, and supply the authorized internal playback user for universal audio (B51, B615/B622/B661, B620/B200).
- [x] Focused affected suites passed 366 tests; the standalone full plugin suite passed 1,734 tests. Real sparse-update/consent/limits checks, peer playback/recovery, the nine-stage handoff (including universal-audio GET/HEAD), eight-stage party matrix, and 32/32 direct-link/NAT checks passed. The normal Release build was restored.
- [x] Full gate passed: 1,734 plugin, 227 Companion and 149 web tests in each of two automated passes, Windows cross-build, and disposable Plex/Jellyfin integration on the frozen files.
- Deferred by impact: cosmetic error/status/response-shape differences, routine log/message polish, low-severity stale-state cleanup, in-flight party toggle semantics (B767/B769), and nuanced lifecycle changes. These are not claimed fixed by this release; the unreviewed report backlog is not a commitment to change every reported behavior.

## 0.0.205 — federation consent and input hardening

- [x] Make discovery review-only, authenticate friend/pool callbacks, bind pool invitations to members and targets, and cap pending requests, pool growth, user rules, party snapshots and availability blobs.
- [x] Repair per-user session registration, keep blocked-user and stream-time checks, restrict user enumeration to sharing friends, fix administrator reporting, and coalesce urgent catalog notices without repeatedly extending the removal window.
- [x] Focused federation suite passed 176 tests; 32 PR #11 reverse-proxy/HTTP tests also passed. Live two-node checks passed all 24 cases, including session mint/206 streaming, callback rejection, discovery non-contact, pool caps and payload limits; unchanged full configuration POSTs returned 200 on both nodes.
- [x] Peer playback/recovery, nine-stage handoff and eight-stage watch-party matrices passed. The direct-link/NAT matrix passed all 32 checks with the documented isolated test-hook build; the normal Release build was restored.
- [x] Full gate passed: 1,721 plugin, 227 Companion and 149 web tests in each of two automated passes, Windows cross-build, and disposable Plex/Jellyfin integration on the frozen release files.

## 0.0.204 — security hardening

- [x] Require pool membership for notices, stop automatic contact with untrusted roster URLs, keep internal relay keys in process memory, and bound friend-facing HTTP responses without redirects or proxies.
- [x] Deduplicate, cap and rate-limit playback tokens; revoke existing access immediately when a friend is disabled. Bind pairing/direct-link packets, QUIC acceptance and requests to the authenticated friend and exact endpoint; reject replays and revalidate read-ahead access. Pairing remains review-locked.
- [x] Validate viewer reports against the friend roster, namespace device sessions, bound shared segment/playlist caches, and construct public playlist URLs from configured `ServerUrl` rather than request `Host`.
- [x] Full gate passed: 1,708 plugin, 227 Companion and 149 web tests in each of two automated passes, Windows cross-build, and disposable Plex/Jellyfin integration. Peer, handoff and eight-stage watch-party smoke tests passed; the direct-link/NAT matrix passed all 32 checks, including attack reproductions, read-ahead, dial-back and symmetric fallback.
- [x] Live two-node attack checks passed for pool injection, oversized responses, credential redirects, token floods, pairing acknowledgement replay, viewer spoofing and friend-disable revocation; anonymous access controls still held.

## 0.0.203 — measured adaptive playback

- [x] Remove the blanket phone/tablet 1080p and 13 Mbps conversion ceiling. Original-quality direct streaming remains available; necessary conversions retain the app's own limits and use measured WAN/direct-link capacity or an explicit manual cap.
- [x] Remove Auto's 50 Mbps uncapped cutoff and 10–45 Mbps clamps. Every measured WAN speed now gets an 85% playback budget, including high-bitrate remuxes and links below 10 Mbps. Failed first measurements retain the conservative pending cap instead of becoming unlimited.
- [x] Measure Jellyfin peers with three bounded steady-state samples over the real uncapped media route, reject truncated bodies, use the median, and retain the bitrate-test endpoint only as a fallback. The whole probe has a 30-second deadline and per-server concurrency remains bounded.
- [x] Focused playback/negotiation/bandwidth/source-selection/direct-link suite: 298 tests passed.
- [ ] Confirm highest sustainable original/converted quality and startup on the physical Android device and a real fluctuating WAN. Server-side measurements cannot guarantee zero buffering or measure a phone's separate path to a friend.
- [x] Full gate passed: 1,679 plugin, 227 Companion and 149 web tests in each of two automated passes, Windows cross-build, and disposable Plex/Jellyfin integration. Two-server direct/proxy playback and the complete remote-transcode handoff matrix also passed; release DLLs matched the validated builds.

## 0.0.202 — app compatibility

- [x] Phone/tablet apps (Jellyfin for Android, Findroid, Swiftfin on iPhone/iPad, Streamyfin) get a handed-off conversion held to 1080p and ~12 Mbps (`HandheldClientLimits`). Cause: a 4K HDR title became a 4K, 33 Mbps conversion the friend made at 1.08x real time, and the Android player gave up with "Source error" about 2 s in (2026-10-26 14:23 UTC). TV apps and the web client are unchanged.
- [ ] Confirm on the real device: the friend plays one 4K title from a friend server on Android; check the conversion log shows <=1080p and the app no longer errors.
- [ ] If "Source error" persists: capture the app's error detail, and check MP3-in-MPEG-TS audio and burned-in PGS subtitles (the app asked for an image subtitle; consider a text track or none by default on handhelds).
- [ ] Swiftfin/tvOS and iPhone have no test of their own yet: replay their PlaybackInfo and stream requests against the plugin.
- [ ] Android's client name is read from the sign-in headers or, with an api_key, the device record; confirm `info.Client` is filled for a token-only master request.

## 0.0.201 — optional Plex add-in and browser playback resilience

- [x] Separate Plex/Companion into the optional `Plex/` add-in; retain existing identifiers, configuration and cached titles, and fail closed without provider or Jellyfin-protocol fallthrough when it is absent.
- [x] Move Plex administration and Companion setup into the add-in page; keep core federation settings and provide missing-add-in guidance.
- [x] Add `scripts/package-plex-addin.sh` and `Plex/INSTALL.md`; the archive contains only the add-in DLL and installation instructions.
- [x] Complete the full automated gate and isolated Jellyfin host checks for core-only and core-plus-add-in discovery, DI, pages, routes and authorization before any commit or release. The add-in-first/core-first DI regression and elevated page-resource loader are covered. Chromium exposed and verified the fix for the loader's unsupported Jellyfin 12 token header; desktop/mobile-width initialization, real add-in configuration rendering and anonymous denial pass.
- [x] Increase adaptive HLS jitter tolerance with bounded 45/60-second and 128 MiB buffers, 20-second manifest/segment timeouts and bounded retries. Record only sanitized error details and buffered seconds, never playback URLs or tokens.
- [ ] Compare the same title's play method, codecs, route and automatic-switch notices in Chrome and Firefox on the affected client. Source inspection found no browser-specific federation branch or three-minute timer; confirm whether the HLS tolerance change fixes the observed stalls and investigate direct-link Range/read-ahead behavior if it does not.

## 0.0.200 — transport hardening and bandwidth pass

- [x] Close the reviewed admin-injection, credential-recovery, rating-filter, SSRF, response-MIME and transcode-admission issues; verify Companion update integrity and callback DNS pinning.
- [x] Bound friend-controlled catalog/image/session growth, reject legacy non-expiring playback capabilities, and keep pairing confirmation bound to its safety number. Pairing remains review-locked and off.
- [x] Negotiate opt-in Brotli catalog sync with gzip/identity compatibility and enforce compressed/expanded body limits.
- [x] Make authenticated direct links available before asynchronous speed sampling; preserve the Auto cap on measurement failure, bound setup/forwarding, revalidate responders, and prefilter unexpected QUIC sources.
- [x] Enforce read-ahead memory/key/body-length correctness, resume clean relay truncations, retain slow completed segments, deduplicate WAN samples, and rank missing aggregate bitrates from media streams.
- [x] Fetch display-sized, high-DPI artwork instead of originals and stream remote image responses without buffering whole bodies.
- [x] Keep raw HTTP sources out of Android's HLS-only direct-play path while retaining original-quality direct streaming and transcoding; preserve whole-body timeouts and peer fallback on direct-link failure.
- [x] Remove residual real server/friend labels and media titles from tracked examples and tests.
- [x] Complete the full disposable integration/release gate; physical Windows, Funnel and client checks remain separate.

## 0.0.199 — friends' addresses out of logs (2026-10-22)

- [x] Public addresses in direct-link and pairing logs, status details and error text shown as a per-run tag; private/LAN/Tailscale kept.
- [x] Real friend names, home paths and the owner's domain removed from tests, docs and comments (public repo).

## 0.0.198 — pairing codes (beta) and link hardening (2026-10-22)

- [x] Pairing codes, Beta tab, QUIC windows; security review + adversarial pass, all findings fixed (Tests/Adversarial).
- [x] Direct link: header allowlist; read-ahead playlist cap.
- [ ] Mutual-friend (mailbox) reconnect; relay tickets for remote viewers of paired friends.
- [ ] Smaller receive windows on paired links; Windows MsQuic.

## 0.0.197 — relay read-ahead (2026-10-22)

- [x] Direct-link relay fetches the player's next 3 segments over the link (one download to friend-a stopped near 110 Mbps; four at once 178).
- [ ] Live: one-at-a-time playback speed to friend-a with read-ahead.
- [ ] Read-ahead for the Proxy streaming path.

## 0.0.196 — direct links released as beta, opt-in (2026-10-22)

- [x] Opt-in (`DirectLinkOptIn`, default off; 0.0.195's saved `EnableDirectLink` ignored), Beta badge, switch at the top of the Friends tab.
- [x] Dial back as soon as a friend links in (live: friend-a linked 14:21, our side waited until 14:34).
- [x] Live on 0.0.195 between this server and friend-a: both directions up, 115 Mbps, both routers cone.
- [ ] Live: a home viewer play over the link ("comes over the direct link to this home viewer" in the log).
- [ ] Optional private relay through a friend's own VPS (UDP forward) for friends who keep their home address hidden.
- [ ] Hide friends' home addresses from logs and the status page.

## 0.0.195 (test build, branch `test-branch-udp-connection`) — direct links (2026-10-22)

- [x] Friend-to-friend direct link: STUN + UDP hole punching, QUIC with pinned mutual TLS + session proof,
      HTTP/1.1 per QUIC stream; only Peer/Play, DirectStream and Peer/BitrateTest carried (`docs/DIRECT-LINK.md`).
- [x] QUIC runs in a private AssemblyLoadContext with the bundled MsQuic 2.6.3 (Jellyfin caches "no QUIC" before plugins load).
- [x] Home-network viewers get handed-off video through `DirectLink/{serverId}/...` on this server; others go to the friend.
- [x] Library downloads from a friend over the link; Friends tab status/mode/retry; Advanced switch; Playback Info row.
- [x] Sonnet security review + ultra review: all findings fixed (`edeaf92`, `0d4d16b`).
- [x] Two-home NAT harness `scripts/federation_directlink_smoke.py` (cone connects ~1.2–1.4 Gbps; symmetric both sides falls back).
- [ ] Live: install on this server and friend-a (both need 0.0.195); check Friends tab "Connected · N Mbps" and Playback Info.
- [ ] Live: does rootless Podman (pasta) keep UDP ports for punching here? Is friend-a's VPS a full tunnel / are they behind CGNAT?
- [ ] Windows servers (MsQuic ships with .NET there; needs testing + firewall prompt). IPv6 candidates.
- [ ] Merge to master after a day or two of real use.

## 0.0.194 — data limits, Popular on friends' servers, direct downloads, review fixes (2026-10-21)

- [x] Per-friend monthly GB and simultaneous-stream limits on the owner, counted on DirectStream and the
      Peer/Play gateway (adapted from svoeth's PR #3; its activity card, user hiding and collections not taken).
- [x] "Popular on <friend>" Home rows: distinct local users' plays of the owner's own titles, last 30 days.
- [x] Device downloads redirect straight to the friend (https rebuilt for http-configured friends).
- [x] WAN speed test: cap never above the measured speed (live: "low-bandwidth peer" measures 1–7 Mbps and was capped at 10).
- [x] Fixes from the 2026-10-21 review (`~/Documents/federation-review-2026-10-21/`): rating scales, corrupt-cache
      mass delete, `{}` library prune, disk full, batch image tokens, segment hot path, pool/discovery address checks,
      token never sent to another host on redirect, web rescans and stuck progress.
- [x] Gate twice (1215 plugin / 170 Companion / 139 web); two-server peer 9/9, handoff 9/9, party 8/8 on 12.2.
- [ ] Live checks: a cap reached mid-HLS and mid-download; an apex→www friend redirect; first Popular load on a big
      library; a client that omits PlaySessionId with a transcode limit set; friend-a's WAN classification (new Info line).
- [ ] PR #3: reply to svoeth (split into small PRs: end dates + preview, friends-of-friends control).

## 0.0.189 — watch parties with friends (2026-10-20)

- [x] SyncPlay groups across servers: "New group with friends" / "Invite friends" in the group menu;
      friends' viewers join from their normal group list; each server plays its own copy.
- [x] Play/pause/seek/title changes shared; loading or buffering anywhere pauses everyone (Wait/Go handshake).
- [x] Two-server test with scripted SyncPlay players: 8 stages incl. reversed roles, second joiner, title change.
- [ ] Real-world check with real apps (web, Android) once both friends run 0.0.189.
- [ ] Not covered: friends of friends (a party only reaches the host's direct friends), Plex/Companion sources.

## 0.0.188 — downloads to device and friends' favorites (2026-10-19)

- [x] Any viewer can download a friend's title with their app's own Download button (web, Android,
      Findroid, Swiftfin): CanDownload is reported for friends' files, `/Items/{id}/Download` sends the
      app straight to the friend (named file, viewer-bound permit) or relays when it must.
- [x] Fixed: the old web-only "Download to device" handed browsers this server's loopback address
      (never worked off the server itself) and refused every title once any per-user rule existed.
- [x] Friend download consent covers viewers (friend switch + per-viewer rule), with a per-viewer allowance.
- [x] Friends' favorites: "Favorites on (friend)" rows on the Favorites tab; titles only, per-viewer visibility.
- [ ] Real-world check once both friends run 0.0.188 (older friends: downloads are relayed, no favorites row).
- [ ] Not covered: Plex/Companion sources (no Download button), native-app favorites rows (web only).

## 0.0.187 — remote-transcode handoff and access that hides (2026-10-19)

Branch `feature/direct-play-and-access`.

- [x] Remote-transcode handoff: a viewer signed in here plays a friend's title that must be
  converted; the friend's server converts its own file and streams it straight to the player
  (`Peer/Play/{token}/...` gateway, `FederationRemoteTranscodeFilter`, session bridge for pause/stop).
  Falls back to converting here when the friend can't. Two-server proof: `scripts/federation_handoff_smoke.py`.
- [x] Friend per-user rules hide titles (native BlockedTags + per-user hide tag), not only refuse playback.
  Receiver pulls its rules from each friend every sync (`Peer/UserRules`).
- [x] Unsharing a library removes it from the friend at once (sharing notice skips spacing; revoked
  libraries prune without the glitch brakes). Proof: `scripts/federation_peer_smoke.py`.
- [x] Fixed: transcoding a friend title with an external subtitle on the receiving server failed
  (stream index shifted by the redacted sidecar path).
- [ ] Real-world check on the user's servers (both friends must run 0.0.187 for the handoff and the
  rule pull; the hiding of already-pushed rules works with older friends).
- [ ] Not covered yet: Plex/Companion sources (always converted here), adaptive web player, live TV.

## Top priority — major streaming redesign and federated watch parties

**Scope clarification: Jellyfin-to-Jellyfin only for this phase.** User reports
30–60+ seconds to start, depending on quality/codec.

- [x] Map current playback path and write the phased redesign/party plan.
- [x] Initial code: coordinate duplicate metadata requests, isolate cache by viewer/address/credential, add metadata and first-body-write debug timing. Four focused regressions pass; not yet a measured end-to-end speed improvement.
- [x] Initial two-Jellyfin HTTP benchmark passed (20 samples/path plus four concurrent requests, exact Range bytes). Local-network H.264/AAC first-byte p95 26.4 ms; does not reproduce the reported codec/WAN delay. See the plan for full evidence and limits.
- [x] Optional Chromium first-frame probe passed (three new browser instances per path): federated 58.1–67.7 ms on synthetic static MP4 over the local container network. This is not jellyfin-web codec negotiation.
- [x] Added/ran verified H.264 conversion and 1080p HEVC Main 10 SDR conversion benchmarks. Federated HEVC first frames 1.171–1.200 s versus local 1.170–1.206 s (three probes each); does not reproduce the reported WAN/client delay. HTTP/Range integrity passed, including concurrent reads. Added total source-preparation timing; 47 focused regressions passed.
- [x] Final implementation gate passed: clean builds, 425 plugin + 60 Companion + 29 JavaScript tests twice, plus Python gate tests. All disposable benchmark containers/networks were cleaned up. Final documentation records the result; push automation must validate the final committed snapshot.
- [ ] Next: controlled-WAN/cold-cache cases, actual jellyfin-web negotiation, offline-alternate timing, and a regression for importing while source media analysis is incomplete (fresh fixture reproduced a native stream extension error). Clean builds and 425 plugin + 60 Companion + 29 JS tests previously passed twice. Rerun the gate on frozen files before pushing. Current branch: `work/jellyfin-streaming-redesign`; no redesign release yet.

User request (2026-09-06): federated content takes too long to start. Treat this as a substantial architectural redesign, potentially rebuilding the streaming subsystem, rather than a small performance patch. Support watching federated media with multiple friends at the same time. This is delicate work: preserve working behavior while replacing the parts that measurements and design review show need rebuilding.

- [ ] Map the complete playback architecture and propose the replacement design: source selection, metadata, authorization, transport/relay, Plex media mounts, buffering, transcoding, session lifecycle and watch-party synchronization. Document migration, compatibility and rollback before implementation; unrelated plugin systems are outside this rebuild unless a concrete dependency requires changes.
- [ ] Measure Jellyfin-to-Jellyfin startup before changing the architecture: metadata lookup, authorization/token requests, source connection, first byte, client buffering and transcoding. Include controlled WAN conditions and the actual connection when available; Plex/Companion redesign is deferred.
- [ ] Remove measured startup bottlenecks and unnecessary requests/hops while preserving current sharing checks, credential isolation, Range/seek behavior, cancellation and source fallback. Record comparable before/after timings; do not assume larger buffers improve startup.
- [x] (0.0.189) Design and implement watch parties for federated content: assess Jellyfin SyncPlay integration first, then define supported clients and same-server versus cross-server participation, invitations, synchronized play/pause/seek, late joining and reconnects.
- [ ] Require each participant to have their own authorized access to the source media. Party membership must never grant access to another friend's imported library, expose credentials or bypass revoked sharing.
- [ ] Test concurrent viewers, slow connections, buffering, seeking, disconnects, source outages and access revocation with bounded resource use. Keep independent playback reliable when party members stall or leave.
- [ ] Keep this checklist updated with measured findings, implementation progress, validation evidence and remaining limitations so another model can take over safely. Do not publish streaming architecture changes before focused regressions and the applicable live playback matrix pass.

Completed work is removed from this file. Git history and GitHub releases keep the validation record.

## Fast federated playback start (target: 4-30 s from click)

Findings (measured 2026-10-03, live server): start time is roughly `6 s x file bitrate / link speed`.
Jellyfin serves the first HLS segment only once the next exists (2 x 3 s of source). plex-source (Plex, Proxy
mode) delivers ~8 Mbps whatever the connection count, so a 93 Mbps remux takes ~75 s. The transcode broker
already trims ffmpeg's probe to 1 s / 1 MB on the Windows GPU box, so the analysis-window change is harmless but
does not help this setup. Fewer bytes from the friend's side is the only fix for link-bound titles.

Done
- [x] Diagnose why it is slow (link-bound; model predicted 74 s, measured 75-85 s).
- [x] 0.0.171: bounded ffmpeg analysis window for federated sources (`FastStartProbing`, on by default). Verified in a throwaway Jellyfin 12; no gain behind the transcode broker.
- [x] Persist stream info when a source reports duplicate stream indexes (avoids Jellyfin's slow first-play probe).

In progress
- [x] Link-speed measurement: daily, on new server, on reconnect; Jellyfin peers and Plex (consented files only). Live: plex-source measured 7.1-7.6 Mbps automatically.

Loading experience
- [x] Start-time estimator and `GET /Plugins/Federation/StartEstimate/{itemId}` with tests. Live check: 93 Mbps title projected 78 s vs 75-85 s measured.
- [x] Fun-fact service: server-side call to a free fact API, short timeout, built-in fallback list, `LoadingFunFacts` toggle, tests.
- [x] Settings `LoadingOverlay` / `LoadingFunFacts` / `FastStartProbing`: on the admin settings page, saved, and `loadingOverlay` exposed through `ClientSettings`.
- [x] jellyfin-web overlay: simple bottom bar, projected countdown, reason text, rotating fun fact; only if still black after ~1.5 s; 15 jsdom tests. Served live; rendered in headless Firefox at desktop and phone widths and looks as intended.
- [x] Timing logs: media-source resolution time and slow upstream responses (`[Federation][timing]`). Still wanted: time to first segment.

Real speed-up (fewer bytes from the friend)
- [x] Probe whether plex-source's Plex allows transcoding (`Diagnostics/PlexTranscodeProbe/{itemId}`). Result 2026-10-03: HTTP 403 with an empty body from BOTH Plex's decision call and the transcode call. Cause: `Companion/PlexFederationRelay.cs` is an allowlist (sections, metadata, parts) and answers everything else 403, so the friend's consent scope blocks transcoding.
- [x] Prefer the faster source for titles on several servers when the first choice would exceed a 30 s start budget (hysteresis, measured sources only). Simulated on the real catalog: 26 of 104 multi-server movies would move to friend-a once it is online, saving 28-74 s each.
- [ ] Owner decision needed: Auto WAN cap floor is 10 Mbps (set at the owner's request) but low-bandwidth peer measures 2.0 Mbps, so its capped stream is 5x too fast for the link. Consider a floor that follows the link.
- [ ] Capped Plex stream for link-bound titles. BLOCKED on friend consent: needs an opt-in Companion setting (default off) that lets the relay pass `/video/:/transcode/universal/{decision,start.mkv,stop}` for shared items only, the friend updating Companion and enabling it, then the plugin path (bitrate = min(client max, ~80% of measured link)), original-quality copy kept as a version, seek/resume, audio track and subtitles.
- [ ] Mid-stream sharpening: multi-level HLS playlist (for example 3 / 8 / original Mbps) so the player starts low and switches up; investigate jellyfin-web / hls.js behaviour and TV native players first.
- [ ] Optional: warm a title when its detail page opens or the next episode is queued (small capped LRU, no bulk caching).

Diagnosis and release
- [ ] Diagnose friend-a (gigabit peer, still slow) once it is online, using the new stage timings.
- [ ] Full gate before publishing: commit on `feature/fast-start`, run the suite twice, two-server ordinary-user/admin matrix, update `manifest.json` / `meta.json` / zip checksum, push, GitHub release (needs GitHub login on this machine).
- [ ] Rollback if needed: previous plugin folder is in `/config/plugin-backups/Jellyfin Federation_0.0.170` inside the `jellyfin` container.

## Companion desktop app — Windows + Linux

Companion now ships as a real background app: WinExe + tray on Windows, XDG
autostart on Linux, single-instance, rotating log, low-memory GC settings, and
an owner "Companion app" card.

## Active Plex repair — shipped as 0.0.133

The Plex ownership/playback repair from `fix/plex-federation-reliability` is
published in 0.0.133. See `Companion/TODO.md` for implementation details and
remaining live Windows/Funnel/client checks.

- [x] Fix onward sharing: An example title was third-party federated media, not the user's own. Do not renumber it. Peer catalog, metadata and playback authorization now exclude imported content; old playback tokens are rechecked. Companion and Downloads also filter older peers' forwarded items.
- [x] Fix Downloads source isolation: reject delayed responses from a previously selected server; bind selected rows and queued requests to their source. Recheck server state and item ownership when a queued download starts.
- [x] Replace native Plex `.strm` playback assumptions with authenticated read-only WebDAV media plus an rclone mount. Preserve source media containers/sizes, season/episode ranges and explicit library selection; show reasons for missing media information.
- [x] Implement managed mount start/restart, scoped source consent, current Plex part ownership checks, import cleanup that preserves unrelated files, and catalog preservation on failures.
- [x] Final automated runs passed twice: **404 plugin + 59 Companion + 26 JavaScript tests = 489**. Release build/publish and Windows x64 self-contained preview compilation passed. Diff whitespace check clean.
- [x] Live disposable Jellyfin/Companion/rclone/Plex checks passed: real H.264/AAC metadata and Plex-served media decode, HEAD, normal/suffix byte ranges, ownership revocation including old tokens, removal/reselect, source outage, and managed mount restart. Browser checks passed at 390/1440/1920px.
- [ ] Validate the friend's actual **Windows + WinFsp + Plex + Tailscale Funnel** setup, real Plex client playback/transcoding, and the complete two-server ordinary-user/admin release matrix. Linux tests and Windows compilation do not substitute for this.
- [ ] Review very large catalogs, multi-part video source selection and alternate episode-order matching before claiming universal playback support.
- [x] Published as 0.0.133. Remaining live Windows/Funnel/client checks are post-release validation, not a catalog gate. Preview artifacts stay under ignored `artifacts/plex-repair-preview/`.

## Repeatable checks and preview pushes

- `scripts/test.sh --all`: clean builds, automated suites twice, Windows cross-build, and a fresh disposable Plex/Jellyfin/rclone smoke fixture.
- `scripts/push.sh`: require a committed review branch, run/reuse a matching full gate, push the exact tested commit without force or release side effects.
- `scripts/release-preview.sh`: explicit preview publication with Windows and plugin ZIPs/checksums; never replaces companion-latest or changes the manifest.
- Validation receipts expire after 24 hours and are invalidated by changed files/toolchains/images. See `scripts/README.md`; Windows/Funnel/client release checks remain explicit.

## Usability and interface

- [ ] Split the large embedded settings page into maintainable assets or bounded modules without breaking Jellyfin's plugin page loader.
- [ ] Add guided repair actions for offline friends: retry, edit address, replace token where applicable, and explain which side needs attention.
- [ ] Make status, loading, empty, retry, disabled, success, and error states consistent across every settings tab.
- [ ] Finish responsive and accessibility review for Friends, Pools, Companion, Discovery, Libraries, Browse, Catalog, Storage, and Advanced at mobile, laptop, TV, zoomed, and high-contrast layouts.
- [ ] Add stable diagnostic codes to user-facing failures so an administrator can match a friendly message to the server log.
- [x] Replace manual paging in Browse, Catalog, and Downloads with lazy loading and off-screen image loading.

## Playback and reliability

- [ ] Preserve each user's watch progress when deleting a local movie or series in favor of a higher-quality copy on another federated server. Carry resume positions and watched/unwatched status over to the matching remote movie or episodes so switching copies does not reset progress. Requested for planning only; do not implement yet.
- [ ] Add a playback preflight diagnostic showing the chosen source, friend reachability, version compatibility, authorization result, metadata result, and final media-source viability.
- [ ] Test physical Xbox hardware and record the Jellyfin client version, media format, direct-play/transcode decision, and failure stage.
- [ ] Expand the playback matrix for subtitles, audio switching, resume/seek, fallback sources, Plex, Companion imports, and mixed plugin versions.
- [ ] Preserve watch progress when a federated item must be deleted and recreated.
- [ ] Reduce the extra local relay hop used by Direct mode while retaining scoped authorization and never exposing a long-lived credential.

## Adaptive source ranking and prepared handoff — requested after reliability fixes

- [ ] Design continuous ranking for a movie available on two, three or more authorized servers. Combine recent uptime/failure history, sustainable throughput, latency, buffer health, this movie's bitrate/quality, client codec/HDR compatibility and transcode capacity. Keep lower-quality copies eligible when they offer more reliable playback; do not select on resolution alone.
- [ ] Reuse passive playback measurements and shared cached health snapshots. Bound probe concurrency, add jitter, timeouts, failure backoff and minimum refresh intervals, and avoid one uptime probe per viewer. Measure the overhead with large peer/catalog counts.
- [ ] Use score hysteresis, minimum dwell time and switching cooldowns to prevent oscillation. React quickly to actual source failure; upgrade to a newly online or better-performing source only when the improvement is sustained.
- [ ] Verify equivalent movie edition, timeline, duration and selected audio/subtitles before handing off. Provider-ID equality alone does not establish compatible cuts or seek positions.
- [ ] Prepare one replacement source before a voluntary switch: authorize it, seek to the projected presentation time, start any required transcode and fill a bounded buffer. Keep the current source playing until the candidate is ready; cap speculative bandwidth/CPU and dispose abandoned work.
- [ ] Implement a client/session-aware handoff at a compatible keyframe/segment boundary, preserving audio/subtitles, resume position and watch progress. Never splice different source-file bytes into one HTTP Range response. Determine which Jellyfin clients can support seamless switching; retain a truthful fallback for incompatible/native clients and sudden failures without enough buffered media.
- [ ] Roll back failed preparations and handle source disappearance, server disablement, access revocation and cancellation during handoff. Aim for minimal interruption; measure stall time rather than promising zero buffering under all network conditions.
- [ ] Show a brief, accessible top-corner notice such as “Switched to Server 2” only after a successful handoff. Keep secrets and internal addresses out of the notice; provide an optional explanation/disable control.
- [ ] Stress-test 2/3/N servers, competing viewers, bandwidth changes, flapping availability, mixed containers/codecs/editions, subtitle/audio switching, transcode exhaustion and cancellation. Record continuity, quality, startup/seek latency, speculative traffic and probe load.

## Companion sharing and public portability

- [x] Implement a preview of an integrated free sharing option using Companion's authenticated local-media relay rather than depending on Plex Remote Access or a Plex-facing Funnel. Support a private network when public ingress is unavailable; discover the runtime listener, installed network helper and machine address automatically.
- [x] Research September 2026 enforcement extending Plex paid remote playback to third-party apps. Do not promise that changing a tunnel provider removes Plex's remote-video requirements; see the Companion guide for sources.
- [x] Implement opt-in original-file sharing on Windows/Linux: discover Plex library folders, support explicit container/drive mappings, recheck the exact part and consent, preserve HEAD/Range seeking, and let receiving Jellyfin transcode. Never fall back to Plex video APIs on a file error; reject imported media and links below approved roots.
- [ ] Validate original-file mode with a claimed free Plex account and on Windows, including ordinary-user file permissions, mapped drives and cancellation. The blocked-video-API sandbox proves independence from Plex streaming, not actual account entitlement or private-network reachability.
- [ ] Prefer configurable/discovered paths, ports and addresses across Windows/Linux/macOS and containers. Never bake a developer's username, home directory, server address or credentials into shipped code or setup instructions.

- [ ] Before promoting private sharing to stable, verify two separately approved Tailscale server computers: real HTTPS certificates, cross-account access, catalog/HEAD/Range/decoded media, access revocation, restart, direct/DERP behavior and receiving-side imports. Current sandbox uses a simulated network CLI; do not claim real private-network playback yet.

## Federation state and security

- [ ] Make leaving a pool durable so a later stale pool notice cannot silently rejoin it.
- [ ] Remove stale federation access rules and session records when a Jellyfin user is deleted.
- [ ] Reconcile items and mappings immediately when a disabled friend is removed or its libraries are no longer shared.
- [ ] Continue endpoint authorization, SSRF, path traversal, header injection, secret handling, cancellation, and resource-exhaustion review.

## Future — Radarr and Sonarr requests

- [ ] Design administrator-only Radarr and Sonarr connections with encrypted-at-rest API keys that never reach clients, peers, URLs, or logs.
- [ ] Add an optional Request action that confirms target server, root folder, monitor policy, and quality profile before submission.
- [ ] Keep request permission separate from federation sharing and download permission, with rate limits and untrusted-metadata validation.
- [ ] Deduplicate against local libraries and existing Radarr/Sonarr queues; show owned, requested, downloading, imported, rejected, and failed states.
- [ ] Add root-folder allow lists and SSRF, secret-storage, rate-limit, and destructive-action tests before enabling integrations.

## Deferred design

- [ ] Design optional friend ratings and comments for a completed movie, episode, or season. Do not implement until scheduled by the project owner.
