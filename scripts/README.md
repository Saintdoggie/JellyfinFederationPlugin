# Repeatable validation and pushes

## Connection, preview and first episode

Run `JELLYFIN_TEST_IMAGE=docker.io/jellyfin/jellyfin:12.4 python3 scripts/federation_first_import_smoke.py` with a Release build, local Podman image and Playwright Chromium. Two isolated servers check the invitation protocol, admin-only operations, local account and library previews, chapter timestamps and an indexed TV import. Only synthetic media and disposable accounts are used.

## One-time quality upgrade in Jellyfin Web

Use a normal Release build, a preloaded Jellyfin 12.4 image, Podman, Python Playwright and Chromium with per-URL network shaping. Run the cases separately.

```sh
export JELLYFIN_TEST_IMAGE=docker.io/jellyfin/jellyfin:12.4
python3 scripts/federation_single_upgrade_smoke.py
python3 scripts/federation_single_upgrade_smoke.py --slow
python3 scripts/federation_single_upgrade_smoke.py --fallback
python3 scripts/federation_single_upgrade_smoke.py --drop
python3 scripts/federation_single_upgrade_smoke.py --recover
python3 scripts/federation_single_upgrade_smoke.py --busy
python3 scripts/federation_single_upgrade_smoke.py --saver
python3 scripts/federation_single_upgrade_smoke.py --signal
python3 scripts/federation_single_upgrade_smoke.py --extended
```

Two disposable owners share a synthetic 4K movie at about 100 Mbps and a 480p encode of the same clip with an ordinary viewer on a third server. The browser limits the high owner to 16 Mbps or 1 Mbps. The receiving server uses a 12 Mbps manual cap and 1080p limit. Check a single upgrade, the manual selector, rejection of an unsustainable trial and a locked emergency fallback after a simulated decoder failure. Only the active player's clock and dimensions count. Set FEDERATION_QA_SHOTS to an existing temporary directory to save the Stream info toolbar at three sizes.

After the upgrade, --drop reduces the link to 1 Mbps, while --recover restores the link after the backup begins buffering. Check that the first case returns once without a visible wait and the second keeps the sharper picture. The --busy case starts a second viewer and checks the first viewer’s capacity returns on stop. The --saver case simulates the browser Data Saver signal and checks that the high owner never starts. The --signal case replaces the silence with a single generated tone. It measures complete silent windows in the mixed Web Audio graph before the output device, sends silence to the destination, and rejects a gap of 150 ms or more. It cannot verify physical speaker or lip sync behavior. The --extended case generates a 138-second clip and checks that playback progress keeps the reservation active past 90 seconds. Allow about 2 GB of temporary disk space for this case.

## Poster repair and the standard layout

With a normal Release build, ffmpeg, Podman and a local Jellyfin 12.4 image, run these checks separately. The layout check also needs Python Playwright and Chromium.

```sh
export JELLYFIN_TEST_IMAGE=docker.io/jellyfin/jellyfin:12.4
python3 scripts/federation_cover_smoke.py
python3 scripts/federation_layout_smoke.py
```

Both use disposable servers on an isolated network. The first checks image bytes, poster summaries, a bracketed provider ID, translated and missing display names, noisy titles, a separate sequel and a manual replacement. The second compares grouped and classic catalogs, changes the layout, takes one owner offline, retries it through the dashboard and verifies the saved destination after a restart. Neither enables online searches.

## Flex login smoke test

Run `JELLYFIN_TEST_IMAGE=docker.io/jellyfin/jellyfin:12.4 python3 scripts/federation_flex_smoke.py`
after a normal Release build. The script creates a stock remote Jellyfin (no plugin)
and a Federation receiver with generated accounts and synthetic media. It checks ordinary
login with and without a password, invalid login, admin-only configuration, catalog import,
admin/viewer byte-for-byte playback and seek ranges, an offline catalog, masked
source identity, encrypted addresses surviving a receiver restart, and private logs. The fixture
uses loopback-bound containers and does not contact existing remote servers.

## Jellyfin-to-Jellyfin startup benchmark

After a Release build, run `python3 scripts/jellyfin_startup.py --samples 20`.
This creates two disposable Jellyfin servers on a unique container network and
loopback host ports, imports synthetic H.264/AAC media, and compares local and
federated metadata/first-byte/range timings. Four simultaneous requests also verify
the returned bytes against the source. It requires ffmpeg and a locally cached
Jellyfin image; `--image` selects that image without pulling it.

The JSON report defaults to `artifacts/qa/jellyfin-startup.json` and contains no
credentials or private URLs. Private fixture state remains in a mode-0700 system
temporary directory. Only generated containers/network are removed on completion.
This measures HTTP startup on a local container network using an admin identity;
it does **not** measure first rendered frame, client codec negotiation, transcoding,
WAN conditions or watch-party synchronization. The first measured request is not
guaranteed cache-cold after library scanning.

For a real Chromium video-frame callback measurement, also pass
`--playwright-module /absolute/path/to/node_modules/playwright` and optionally
`--chromium /absolute/path/to/chrome`. `--browser-samples` defaults to 3 per path.
This uses a plain video element and the native static stream route; it does not
substitute for jellyfin-web negotiation or transcode testing. Browser credentials
are passed to the subprocess through stdin; never publish private fixture logs.

Add `--transcode` to compare actual local and federated software conversion to
H.264/AAC MP4. The probe verifies a smaller decoded frame, rather than trusting a
successful HTTP response. `--codec hevc10 --height 1080 --transcode-width 1280`
generates a 10-bit HEVC MKV and tests conversion with a 1280-pixel width ceiling;
Jellyfin may choose smaller output for the specified bitrate. HEVC cases skip the
raw browser probe and measure converted playback. Use a separate `--output` path
for each case to retain comparable reports. This is forced conversion of synthetic
SDR media, not HDR tone mapping or automatic device-profile negotiation.

## Direct-link NAT checks

The isolated NAT networks require a deliberately relaxed test build. Normal Release
binaries ignore `FEDERATION_DIRECTLINK_TEST_ALLOW_PRIVATE`, even when it is present:

```sh
dotnet build JellyfinFederationPlugin.csproj -c Release -p:FederationTestHooks=true
python3 scripts/federation_directlink_smoke.py --plugin-dir bin/Release/net10.0
dotnet build JellyfinFederationPlugin.csproj -c Release
```

The final normal build is required before any standard gate, package, or deployment.
Use a separate output directory instead if the normal Release output must be retained.
The fixture creates its own networks and generated credentials; do not point it at a
live server or publish its private logs.

`--bridge` runs the accepting side the way a Windows server does (the punched socket
stays open and carries the link; `Services/DirectLink/UdpBridge.cs`). The `paired`
scenario needs a build with `PairingService.ReviewLocked` off; never commit or ship one.

## Windows direct-link check

`federation_windows_smoke.py` drives a real Windows machine over ssh (key login,
PowerShell) and a Linux Jellyfin container on this machine's host network. It needs a
portable Jellyfin unpacked on the Windows machine and a test-hooks build:

```sh
dotnet build JellyfinFederationPlugin.csproj -c Release -p:FederationTestHooks=true -o /tmp/fed-test-build
python3 scripts/federation_windows_smoke.py --ssh user@winhost --win-host 198.51.100.10 \
    --win-lan-ip 192.0.2.10 --linux-ip 192.0.2.11 \
    --win-jellyfin 'C:\jf-test\server\jellyfin' --win-root 'C:\jf-test' --plugin-dir /tmp/fed-test-build
```

`--win-host` is an address the Windows test server's web port answers on (the firewall
usually blocks it on the LAN; a VPN address works). The link itself is punched between
the two LAN addresses, through the firewall. The script changes no firewall rule,
makes the test media on the Windows machine, stops both servers at the end and deletes
nothing there. `--scenario paired` needs the unlocked build described above; run it
until Windows has had both roles (the first check prints the role).

## Linked native catalog and activity

Run `federation_linked_smoke.py` normally, then with `FEDERATION_QA_LINKED_DIRECT=1` and `FEDERATION_QA_RELINK=1` separately. The first checks both directions of a three-server link, original playback, range seeks, viewer isolation and revocation. The second checks a pre-existing direct friendship; the third checks that an old player URL cannot be used after a new link. `FEDERATION_QA_VIEWER_ACTIVITY_ONLY=1` shortens the peer smoke for diagnosis, not for the final gate.

## Two-server federation checks

After a Release build:

```sh
JELLYFIN_TEST_IMAGE=<image id> python3 scripts/federation_peer_smoke.py     # playback, per-user hiding, unshare, device downloads, friends' favorites, friends' viewers on the owner's dashboard, Playback Info connection, outage, server-download destinations
FEDERATION_SOURCE_DLL=<older plugin dll> JELLYFIN_TEST_IMAGE=<image id> python3 scripts/federation_peer_smoke.py  # current receiver, older friend
JELLYFIN_TEST_IMAGE=<image id> python3 scripts/federation_handoff_smoke.py  # remote-transcode handoff end to end
JELLYFIN_TEST_IMAGE=<image id> python3 scripts/federation_owned_title_smoke.py  # own HEVC file plus a friend's H.264 copy: who gets which, redirect to the friend, seeking, support report
JELLYFIN_TEST_IMAGE=<image id> python3 scripts/federation_linked_smoke.py  # three servers: link by codes (wrong code counted), B plays C through A with nothing done on C, removal and unlink
JELLYFIN_TEST_IMAGE=<image id> python3 scripts/federation_sound_help_smoke.py  # two linked servers, viewer server never converts: Dolby Digital to a browser (picture copied, sound converted on the linked server, in sync, after a seek), wrapper-only change, refusals
JELLYFIN_TEST_IMAGE=<image id> python3 scripts/federation_standby_smoke.py  # three servers: standby friend in the playlist, start on another friend, hls.js losing its server mid-play (browser stage needs Python Playwright)
JELLYFIN_TEST_IMAGE=<image id> python3 scripts/federation_party_smoke.py    # watch parties across two servers (scripted SyncPlay players)
```

Real Chrome against two servers (needs Python Playwright and Chrome or Chromium):

```sh
JELLYFIN_TEST_IMAGE=<image id> python3 scripts/federation_ui_smoke.py   # server tabs full, home rows and search by server, download relayed, the plugin's dashboard page, themes, friend offline
JELLYFIN_TEST_IMAGE=<image id> python3 scripts/federation_ui_lab.py --hold   # keep the two servers up to look by hand; details in a private file it names
python3 scripts/federation_ui_smoke.py --lab <that lab.json> tabs plugin     # run chosen stages against the held lab
FEDERATION_QA_THEME_CSS=<folder of community theme .css> python3 scripts/federation_ui_smoke.py themes   # every plugin text measured on every theme (stock themes only without the folder)
```

`scripts/federation_browser.py` gives the browser stages a signed-in page. The other
checks start their servers with `FEDERATION_PLAYERS_REACH_PRIVATE=1`, because servers
that know each other by container name would otherwise (correctly) never send a
player to one another; the UI lab leaves it off.

Each creates two disposable Jellyfin containers on a private network, makes them friends and
removes everything afterwards. The handoff check proves the owner converts, segments come from
the owner without any receiver credential, the receiver runs no ffmpeg, subtitles come from the
owner, stop frees the owner's job, a block cuts in-flight URLs, and opt-out/limit fall back.

## Build and release gates

From the repository root:

```sh
./scripts/test.sh          # Clean Release builds + both .NET suites and UI tests twice
./scripts/test.sh --all    # Also cross-build Windows and run disposable real Plex/Jellyfin checks
./scripts/push.sh          # Validate/reuse an exact recent full pass, then push this review branch
```

Commit the intended files before running `push.sh`. It never stages files, force-pushes,
merges, tags, or publishes a release. It refuses detached HEAD, dirty trees, and
`master`/`main`: pushing the latter automatically publishes the rolling Companion
release. Use a review branch until the Windows/Funnel/client release checks are done.

`push.sh` reuses a full success only when every tracked and nonignored untracked file,
the toolchain, and the local container image IDs match, and the result is less than
24 hours old. It checks that neither the branch nor commit changed while testing and
pushes the exact tested commit. A failed rerun invalidates the receipt. To force a new
run, use `test.sh --all` without `--reuse`. Receipts live in Git's private metadata;
builds and private runtime fixtures live in ignored `artifacts/qa/`.

## Prerequisites

The normal gate needs Python 3, .NET SDK 10 (plus .NET 9 runtime for Companion tests), Node/npm and Git. `DOTNET` can select an
SDK executable; otherwise PATH and `$HOME/.dotnet/dotnet` are checked. The scripts run
`npm ci`, so dependencies match `package-lock.json`. CI runs the same automated gate.

The full live gate additionally needs **Linux with usable FUSE**, Podman (preferred)
or Docker, ffmpeg with H.264/AAC encoding, and rclone. Set `CONTAINER_ENGINE`,
`FFMPEG_BINARY` or `RCLONE_BINARY` when necessary. An rclone binary can also be placed
at `artifacts/qa/tools/rclone`. Install these once; the gate does not change host
permissions or silently install system software.

Load the test images once:

```sh
podman pull docker.io/jellyfin/jellyfin:12.0
podman pull docker.io/plexinc/pms-docker:latest
```

`JELLYFIN_TEST_IMAGE` and `PLEX_TEST_IMAGE` can select pinned tags/digests instead.
The gate resolves the installed images to immutable IDs and records them in the
receipt. It never implicitly pulls updated images or uses existing server data.

## What the live gate does

It generates one synthetic H.264/AAC movie and two numbered episodes, creates uniquely
named disposable Jellyfin and Plex containers on loopback ephemeral ports, publishes
and runs an isolated Companion, and starts its managed rclone mount. It checks:

- Explicit library import, actual media information, source episode numbering.
- Mount reads, HEAD, normal/suffix Range requests and automatic mount restart.
- Outgoing third-party catalog exclusion, old/new token denial and cleanup after sync.
- Library deselection/reselection and preservation of catalog during a source outage.
- Actual Plex video/audio analysis and decoding media served through Plex.
- Refusal to share the imported Plex section onward.

Cleanup stops/removes only the newly named containers and their Companion process.
Private fixture data is retained for debugging under a mode-0700 directory. Runtime
logs contain generated owner access information: **do not upload fixture directories
or logs**. No production server, user library, fixed port or existing configuration is
used. The fixture PMS runs as container root to match the FUSE owner; this does not
validate different-user mount permissions.

The full gate does not pretend to test a Windows machine, WinFsp, the friend's real
Funnel, physical Plex clients, or the full two-server ordinary-user/admin matrix.
Those remain explicit release checks in `Companion/TODO.md`. Windows cross-compilation
proves a build succeeds, not that its host permissions and playback work.

## Explicit preview publishing

`./scripts/release-preview.sh` runs/reuses the full gate, pushes the review branch,
and publishes a GitHub **prerelease** attached to that exact commit. It requires `gh`
authentication and includes Windows/Plugin preview ZIPs plus checksums. It does not
replace `companion-latest`, change the plugin manifest, or publish a stable release.
Only run it when preview publication is intended; `push.sh` alone never publishes.

## Plex metadata and two-Jellyfin regression fixtures

After building the plugin in Release mode, run:

```sh
python3 scripts/federation_metadata_smoke.py
python3 scripts/federation_peer_smoke.py
```

These additional fixtures require Podman and the installed Jellyfin 12/Plex test
images above. `JELLYFIN_TEST_IMAGE` and `PLEX_TEST_IMAGE` select pinned local images.
Encoding/decoding uses Jellyfin's bundled ffmpeg inside a disposable container.
The fixtures bind fresh loopback ports, generate temporary credentials, and clean
up only their own containers, pod or network. Private runtime data stays under
mode-0700 `/tmp/federation-*-qa-*` directories; never publish it.

The Plex fixture verifies real MKV/MP4 sizes, codecs, subtitle/audio indexes,
series/episode hierarchy, selected-poster changes, raw playback, HEAD, suffix and
80 concurrent Range requests with eight workers. It asks Jellyfin to transcode
with audio track 2 and a one-second seek and decodes the result. It also verifies
admin/viewer outage hiding, cached-catalog preservation and stable-ID recovery.

The peer fixture establishes a real friendship between two Jellyfin servers and
checks Direct/Proxy playback, HEAD and seek ranges as an admin and ordinary viewer.
It checks viewer-specific access revocation, old playback URL rejection, server
disablement, outage hiding, cache preservation and stable-ID playback recovery.
These are API/ffmpeg checks; physical TV/Xbox clients and Windows/Funnel remain
separate validation.

## Private sharing integration

The automated gate also runs `private_sharing_smoke.py` on Linux against the
published Companion. It injects an isolated CLI executable through the test
process's PATH, without accessing the host's Tailscale daemon. It checks HTTP
owner authorization, failed login, discovered port/address, concurrent setup,
restart rebinding, refusal to switch an active private listener to public, and
verified removal of only Companion's owned listener. Runtime state is private
and removed afterward. Unit and DOM tests cover malformed configuration and
error recovery. This is simulated network CLI integration; it does not establish
a real two-account tailnet, issue HTTPS certificates or measure NAT/DERP bandwidth.
Those are required before promoting the private-sharing preview to stable.

## Original-file relay integration

After publishing the current Companion to `artifacts/qa/companion` and building
the plugin in Release mode, run `python3 scripts/federation_metadata_smoke.py
--companion-files`. It adds a real Companion and a disposable Plex API proxy
to the metadata fixture. The proxy forwards real catalog/artwork but returns
HTTP 402 for all media/transcode requests. The fixture maps discovered Plex
folders to read-only original files and checks the same Jellyfin playback,
transcode, Range stress and outage matrix, followed by peer revocation.
No video API calls may occur after original-file mode is enabled.

`DOTNET` selects an SDK with the .NET 9 ASP.NET runtime. The Companion-file
fixture uses the Plex image's normal initialization; `pms-docker:public` can
download the current server binary at startup. Other fixtures require an image
with the server binary already installed. Record the actual PMS version when
testing the public image. No Plex sign-in or account claim is performed; this
test does not establish paid-playback policy for a claimed account.

### Android TV playback under WAN delay

Use Linux with rootless Podman, Python 3, nsenter, tc netem and the Jellyfin 12.4 image. Run from the checkout with a trusted plugin archive. Each invocation creates three isolated servers, shares synthetic media through ordinary accounts, applies network shaping inside the test namespaces, then removes the containers and temporary media. Compare releases sequentially with identical parameters.

```sh
python3 scripts/tv_wan.py /path/to/Jellyfin.Federation.zip --mode direct --link 70 12 --reverse-after-warm 3000 --trials 3
python3 scripts/tv_wan.py /path/to/Jellyfin.Federation.zip --mode limited --link 70 12 --reverse-after-warm 3000 --trials 3
python3 scripts/tv_wan.py /path/to/Jellyfin.Federation.zip --mode limited --link 70 12 --alternate-ms 3000 --segments 6 --trials 2
python3 scripts/tv_wan.py /path/to/Jellyfin.Federation.zip --mode tracks --link 3000 12 --alternate-ms 70 --trials 1
python3 scripts/tv_wan.py /path/to/Jellyfin.Federation.zip --mode resume --link 135 12 --trials 1
python3 scripts/tv_wan.py /path/to/Jellyfin.Federation.zip --mode forced --long-video --link 85 8 --trials 1
```

The two link numbers specify added owner egress delay in milliseconds and rate in Mbps. The optional alternate delay applies to the second owner. A fresh connection can pay for the delay several times. The HTTP probe checks that traffic actually goes through the shaped interface.

| Mode | What the player requests |
| --- | --- |
| forced | Conversion to HLS at 3 Mbps |
| limited | Automatic negotiation with a 3 Mbps cap for a 6 Mbps source |
| direct | Direct play with an 80 Mbps cap |
| tracks | Direct play with the sole audio track and subtitles disabled |
| resume | HLS at 45.25 seconds, with the position removed from the subsequent master URL |

Use `--long-video` with forced or resume for a silent, low-bitrate two-hour sample. Use `--no-gzip` to check an identity-only player. `--segments` controls how many sequential HLS requests to measure. Decode time includes receiving the first full segment or first MiB and decoding one frame with FFmpeg. `modeled_stall_s` estimates missed deadlines when playback begins with that first segment and no extra buffer. A resume gets credit for the remaining duration of its first segment. A real player may wait for a larger buffer.

Use `--reverse-after-warm` to begin with two responsive copies, slow the second owner, then swap the delay onto the first. After the initial trial the command fails if Auto sends the player to the stalled owner. The link shaping applies only to the temporary owner containers. Leave both servers running for the full set of trials.

The first trial of a new invocation exercises cold server caches. Later trials share the same servers. The client uses a Moonfin-style Android TV request and software decoding. It does not run the app, emulate Fire TV hardware, or measure physical screen latency. Process launch and fresh per-segment connection overhead count toward the results. Keep credentials, logs and media URLs private. VERSION, PROBE and RESULT lines report measurements.
