# Handoff: where the work stands

For any agent or person taking over. Read `AGENTS.md` first (what the code is and
the rules), then this file (what is going on now), then `TODO.md` (every open item,
newest release first). Keep this file current: update "State right now" whenever a
release goes out or a piece of work stops half way.

## 2.2.0 · App versions, friends and catalog saves

Keep the title ID for Auto. The explicit selectors include the primary and
use BuildSourceId. Verify both library item routes, revoked visibility, the
static redirect and the one-use Web playback preset after any picker edits.
Run scripts/federation_version_picker_smoke.py and
scripts/federation_friend_cycle_smoke.py in the sandbox.

Friend invitation state spans controller scopes. Removal revokes the
configured relationship before cleanup waits for the sync lock. Do not
prune by address or a replacement ID. Retain per-request authentication
checks after waiting on owners, including on remote playlist delivery.

Services/CatalogEntrySpans.cs indexes records in a validated base JSON.
Entry changes must call EntryChanged for every affected key. Changes to the
serialized tail call CatalogMetadataChanged. An untracked bulk operation
must call CatalogChanged to disable reuse. Keep the daily deep validation,
explicit SaveAsync, file stamps, full digests, atomic replacement and
consolidation. Test byte equality, restart, failed writes and remapping with
SparseCatalogTests and the original incremental cache suites.

## 2.1.2 · Skips and playback feedback

For MKV remuxes, run scripts/federation_seek_smoke.py with --mkv --burst in
Direct and Proxy modes. Repeat with --burst for MP4. The Proxy fix relies on
the host's optional IKeyframeExtractor interface. Check compatibility against
the actual server when upgrading the SDK. Keep local files and encoded video
on Jellyfin's normal path. Only an automatic, device-aware negotiation may
choose a surviving copy after a failed primary. Do not reinterpret explicit
tracks, editions or named sources as automatic picks.

For a reported native failure, use scripts/federation_native_retry_smoke.py.
Keep the retry preference scoped to a fresh Auto selection and the same
device. Existing ranges must never be reinterpreted against another file.

## 2.1.1 · Backward seeks in Jellyfin Web

The original-file path now includes a narrow Web case in FederationMediaSourceProvider.
Keep Jellyfin's final device negotiation and the signed Direct and Proxy paths.
Run scripts/federation_seek_smoke.py with --mode Direct and --mode Proxy after
changes. It checks displayed frames on a clip with widely spaced keyframes.
Keep the separate recovery test for a lost owner. See DIRECT-PLAY.md.

## 2.1.0 · Playback and connections

The [active work list](docs/PLAYBACK-PLAN.md) prioritizes native playback,
accurate catalog artwork and easier sharing. See DIRECT-PLAY.md for buffer
and network constraints. Approximate names may only choose art. Keep them
out of deduplication, watch history, playback grants and edition selection.

The Saintdoggie 2.1.0 release follows 2.0.0 and keeps the Jellyfin 12 catalog. See [playback notes](DIRECT-PLAY.md) for the current
selection and retry behavior. Storage changes propagate failed final saves
to sync health. A queued sharing change waits for the current scan. The
optional Plex adapter checks page progress, limits concurrent detail reads
to three per section and validates playable parts during source selection.
Companion is separate and unchanged.

The server download path now journals a valid staged download before moving
it. Keep the original path list and its .origins file together. An unreadable
registry blocks outgoing catalog publication until it can be read again.
Old queued quality replacements remain paused. Watch progress uses an
in-memory index for targeted recovery. Keep the existing cross-provider
reset checks, split fences and complete startup and periodic repair passes.
Friend notices use four concurrent sends at most with separate deadlines.
The sharing editor serializes updates by friend and resolves saved exclusion
labels when a panel opens.

## 0.0.240 native Moonfin compatibility agent

Moonfin 3.1.1 deliberately sends a Mozilla-compatible user agent on native API requests. Recognize that exact agent together with a known native Moonfin client and no browser Origin. The TrueHD two-server fixture now uses the real agent. Browser-origin requests retain their previous treatment.

## 0.0.239 compatible audio copy ranking

Rank a file with a compatible same-language audio track as directly playable. Both original tracks remain available, and the fallback must fit the file container and video profile. The two-server TrueHD/AC3 fixture uses Moonfin Android TV request profiles with and without TrueHD. Run it with FEDERATION_QA_TRUEHD_FALLBACK=1. Real HDMI passthrough still needs a physical player.

## 0.0.238 original audio playback

Original audio through the owner gateway now uses a 64 KiB–2 MiB reserve. Audio responses below 256 KiB follow the existing lightweight relay. Audio and video share four read-ahead slots. Run the two-server music check with FEDERATION_QA_ORIGINAL_AUDIO=1.

## 0.0.237 bitrate-aware server read-ahead

On original video the owner starts with two seconds of the selected file’s bitrate, then adds two seconds of observed upload within the per-request 1–64 MiB bounds. The high-bitrate fixture now uses a 120 Mbps video encoder target.

## 0.0.236 adaptive server read-ahead

The owning server can keep original video bytes ready while it uploads a large DirectStream response. The reserve follows completed HTTP response writes. New plays start with 1 MiB and can grow to 32 MiB. Four large responses can use the expanded reserve concurrently. Smaller requests and additional concurrent plays use the existing relay. The owning server must run this release for its direct streams to use the new reserve.

## 0.0.235 original-only peers

Direct playback respects the owning peer's conversion policy when a WAN limit applies. The 4K transport fixture now sets a 4 Mbps limit toward a peer that has disabled conversion for this friend and verifies the complete original and seek ranges.

## 0.0.234 native TV playback

Compatible native clients receive the signed proxy playback address on the receiving server's public-facing request origin. Moonfin and Findroid can use the authenticated static video endpoint for a private peer. The relay overlaps a blocked write with one read of up to 256 KiB. Slow upstream reads now produce rate-limited timing events.

The two-server fixture covers HEVC with TrueHD and DTS, 4K original-file delivery, nonzero byte ranges and Moonfin Android TV and tvOS request patterns. Re-run the high-bitrate path with `FEDERATION_QA_4K_TRANSPORT=1 FEDERATION_QA_NATIVE_AUDIO=truehd python3 scripts/federation_peer_smoke.py`. Actual living-room playback and WAN buffering still need verification.

## State right now (2026-12-31, Saintdoggie repository)

Version 2.7.0 integrates the native app and setup work. Run scripts/federation_first_import_smoke.py on two isolated servers for address checking, administrator permissions, import and user previews, chapters and episode priority. See README.md for controls. Chapter-aware catalog hashes must remain separate from plain hashes. Keep the original ID, file and timeline checks on both ends. Verify that disabling a friend during an in-flight import or download stops delivery.

For TV imports, run StarterImportTests and ImportRecoveryRegressionTests. A queued request is a hint. The first episode must survive a restart with its series and season before the full library finishes. Check UserPreviewTests for visibility before paging and DeviceDownloadTests for current permission and file checks. Physical TV and phone checks remain separate.

Version 2.6.0 keeps the 2.5.0 **Start small, upgrade once** mode opt-in for Jellyfin Web. See docs/ONE-UPGRADE.md for setup, the connection preset, Stream info and bandwidth limits. Keep manual choices pinned and exclude resumes from automatic upgrades. When an upgrade requires conversion at the owner, never fall back to converting the original on the receiver.

Run each case in scripts/README.md separately. Protect an existing viewer’s allocation when preparing another stream. Keep the cleanup request bound to the exact viewer, device and trial session. Pausing, seeking or recovering throughput during a backup must not change the visible picture. The synthetic tone test checks the browser audio graph. Verify real films, physical speakers, long streams and home connections separately.

For local original-title artwork, guard the separate movie and series buckets. Series require exact normalized titles and a full, non-January-1 premiere date. Check CoverTitleTests, EditionArtworkTests and scripts/federation_cover_smoke.py. A borrowed poster must survive an ordinary refresh, respect a new manual image and stop being used after a permission change.

For 2.3.0 and 2.4.0 library work, keep artwork guesses separate from playback identity. Check library drafts after partial replies and verify the per-file permissions on batched image requests. TODO.md lists outstanding device and library coverage.

Version 2.0.0 keeps the Jellyfin 12 plugin identity, catalog and existing settings. Recheck upgrades using an existing 1.8.0 installation. The optional Plex integrations require matching 2.0.0 packages. Companion stays separate.

For playback changes run scripts/federation_buffer_smoke.py with Playwright Chromium and ffmpeg, plus the owner and receiver tests in FederationStreamHandlerTests. Keep direct playback and the separate paired route distinct. The paired reconnect tests cover a verified peer returning during a long retry delay. Real home router combinations and physical TVs remain unverified.

A valid authenticated rules or library reply establishes peer presence for the current plan. A generic HTTP success cannot confirm that the peer plugin is missing. Keep the progress checkpoint and active viewer checks when a new local movie replaces a virtual listing. The settings picker defers new-friend setup while a library draft is in progress.

Version 1.8.0 adds a separate, off-by-default Linux pairing beta. Only an explicit HybridVersion 2 opt-in and new JFP2 codes can start it. Old PairingOptIn values and unversioned rows stay inactive. See docs/PAIRING.md for the two-way procedure, IP disclosure and the distinction between hybrid setup and the QUIC video transport. Test with two isolated routers and a local STUN responder. Preserve the 1.1.0 and previous-version upgrade checks.

Playback now distinguishes a fresh play from enumeration and resume. Recheck PlaybackRecoveryControllerTests, PlaybackMetadataCacheTests, RelayHeaderTests and SegmentReadAheadTests when changing media sources, limits or read-ahead. An incomplete catalog page must leave saved titles intact. CatalogPageIntegrityTests covers older and indexed friends.

Use Saintdoggie/JellyfinFederationPlugin on origin for releases and the catalog. Versions 1.2.0 through 1.6.0 and the four checkpoints have been mirrored here with their original ZIPs. Check migration from 1.1.0 as well as the previous release. The parallel grant code lives in PlaybackGrantRequests.cs and the Android alternate copy regression is in federation_owned_title_smoke.py.

Version 1.7.0 moves per-friend preparation into LibrarySyncPlanning. Full sync consumes ready independent libraries while the original sync lock still serializes database work. Recheck merged libraries, cancellation and stale per-user rules with LibrarySyncPlanningTests. DashboardResponsePolicy applies only to elevated actions in the plugin assembly. The peer smoke verifies cache headers and viewer denial. Source filter behavior depends on Jellyfin Web's query shape, so rerun the browser checks after client upgrades.

Version 1.6.0 skips deep serialization only for coordinated sync saves with unchanged catalog and split revisions, matching backing-file stamps and a recent successful deep check. Any new mutation of persisted cache data must advance the relevant revision. Explicit SaveAsync remains the path for mutable DTO edits. SyncSaveTests cover invalidation, recovery and failed file repair. ReconcileStreams batches existing stream reads with individual fallback. Verify the field comparison against the target Jellyfin version on future API upgrades. The browser observer and 5,000-card tests are in federation-badge.js and federation-grid.test.js.

Version 1.5.0 uses one atomic .progress sidecar for either an intermediate compressed snapshot or a committed delta. Never remove it as a temporary file. CacheDelta.cs, CacheCheckpoint.cs and IncrementalCacheTests cover consolidation and recovery. Index block replies are opt-in and reconstructed against the prior page before verifying the full ordered result. Tests are in IndexTagTests.cs. The storage work reduces writes but still scans the serialized snapshot. The index work reduces response bytes but still enumerates visible titles.

Version 1.4.0 keeps the 1.3 import format key for compatible upgrades. If the import interpretation changes, bump the version inside SyncContext. Changes to labels, navigation or the plugin assembly alone should not force a full import. IndexReviewTests cover the daily selective review, weekly full pass, clock changes and legacy stamps. PeerIndexHashCacheTests cover bounded admission when scans cross the cache limit. The 1.4.0 package and repository belong to Saintdoggie. Companion has its own release process and remains unchanged.

## Previous state (2026-11-29)

- 0.0.233 adds private Flex sources to 0.0.232: source addresses are encrypted
  in saved configuration, hidden from the dashboard's sanitized APIs and excluded
  from friends-of-friends lists. Opaque `Flex <id>` labels replace remote names.
  Account credentials travel only in server-to-server authentication headers;
  relay requests do not copy the viewer's IP, cookies, credentials or validators.
  Redirects and non-media responses cannot pass through to players. The remote
  operator still sees the receiving server's network address.
- 0.0.232 is the Flex account-server update, based on master 0.0.231.
- The owner requested URL + username + optional password for ordinary Jellyfin servers,
  with all such servers treated as last-resort sources. They are one-way, owner-approved
  connections: no remote plugin, no incoming friendship, no client-side account token.
- The core adapter is `Services/JellyfinAccountCatalogProvider.cs`; the admin endpoint
  is `Configuration/JellyfinAccountController.cs`. `ServerKind.JellyfinAccount` is 3.
  Flex always uses Proxy and ranks after regular enabled/available sources; an existing
  local title still wins. Primary artwork is mirrored server-side. Remote conversion and
  downloads are not supported in this initial implementation.
- The disposable `scripts/federation_flex_smoke.py` checks protected/blank-password
  accounts, invalid credentials, ordinary-viewer rejection on the admin endpoint, catalog
  import, admin/viewer exact stream bytes, Range and offline library listing against stock
  Jellyfin 12.4. The 0.0.233 test also checks hidden addresses and account IDs,
  encrypted persisted addresses across a restart, local client catalog/playback URLs,
  and no source address in Federation receiver logs. The standard two-plugin peer
  matrix also passed.
- No live server was modified. The remaining apps/platform queue in `TODO.md` is unchanged.

## What the owner asked for (2026-11-15) and where each item is

| Asked | Status | Where |
|---|---|---|
| Release the Video dropdown and Windows link work | Done: 0.0.225, 0.0.226 | `TODO.md` |
| Downloads from federated servers must not bring up a local IP | Done in 0.0.227 | `Services/PlayerReach.cs` |
| Server view "condensed": no empty space where a title was | Done in 0.0.227 (offline servers' titles left out by the server) | `FederationLocalOnlyItemsFilter.UnavailableItemIds` |
| "A plugin page for the plugin page" | Done in 0.0.227, read as the plugin's page under Dashboard → Plugins | `Services/FederationPluginPageFilter.cs` |
| Bug fixes | 0.0.227 has three (below); keep looking | "How bugs were found" |
| Injected web additions work across all themes | Done in 0.0.228 (9 themes measured in Chrome) | `scripts/federation_theme_smoke.py` |
| Major: better experience | Done in 0.0.229 (home rows, search, tabs at once, copy-play labels) | `TODO.md` 0.0.229 |
| Major: better federation, platform and app compatibility | Queue item 2 | `TODO.md` "Queue" |

Two of the owner's sentences were read, not confirmed. If the owner says the
reading is wrong, the work is small to redo:

- "donwlaod stuff without it binking up a local ip": read as "a device that
  downloads a friend's title is sent to an address like 192.168.x or 100.x". The
  owner's home server knows its friends by https names, so the case probably comes
  from another server of theirs or from a friend's side. Not reproduced on their
  servers; the rule is proven on test servers.
- "a plugin padge for the plugin padge": read as Jellyfin's own page for the plugin
  (Dashboard → Plugins → Jellyfin Federation), which had no logo, said
  "Repository: Unknown" and showed an error banner on hand-copied installs.

## How to build, test and release

Tools on the owner's machine: `~/.dotnet/dotnet` (SDK 10), Node 22, Podman, Python
Playwright with `/usr/bin/google-chrome`, Jellyfin test image
`docker.io/jellyfin/jellyfin:12.4`.

```sh
~/.dotnet/dotnet build JellyfinFederationPlugin.csproj -c Release -v q --no-incremental
~/.dotnet/dotnet test Tests/Jellyfin.Plugin.Federation.Tests.csproj -c Release -v q   # twice
npm test                                                                             # twice
export JELLYFIN_TEST_IMAGE=docker.io/jellyfin/jellyfin:12.4
python3 scripts/federation_ui_smoke.py           # real Chrome: tabs, download, plugin page, offline friend
python3 scripts/federation_peer_smoke.py         # the other two-server checks are listed in scripts/README.md
FEDERATION_QA_BROWSER=1 python3 scripts/federation_owned_title_smoke.py
```

Release (one version everywhere, see `AGENTS.md` "Validation and release policy"):

```sh
python3 scripts/release_prepare.py prepare OLD NEW "NEW: one-paragraph changelog"   # then rebuild
scripts/release_publish.sh NEW "NEW: title" notes.md commit-message.txt
```

`release_publish.sh` needs `~/.config/federation-release-denylist` (one regex of
names, domains and addresses that must never be committed) and stops if the diff
matches it. Release notes end with `---` and an "Authored by Claude <model> (Claude
Code), working with the repository owner." line. Write notes for a reader who has
not followed the work: what changed for them, what was checked, what was not.

Things that will waste your time if you do not know them:

- **Browser stages sign in through `scripts/federation_browser.py`.** On Jellyfin
  12.4's web client a headless browser that opens the sign-in address directly
  signs in and then stays on the sign-in page, plugin or not. Do not use the form.
- **Library scans in fixtures sometimes miss the files.** `federation_ui_lab.py`
  asks for the scan again; `federation_owned_title_smoke.py` can still fail in
  "setup" with "did not scan its title". Run it again before suspecting the code,
  and do not run two fixtures at once.
- **The checks set `FEDERATION_PLAYERS_REACH_PRIVATE=1`** on their containers,
  because the servers know each other by container name (a private name). The UI
  lab does not, so it shows the real default.
- **The script starts before jellyfin-web has a session.** On a fresh page load
  `window.ApiClient` does not exist yet when `federation-badge.js` runs. Anything
  that needs the signed-in person belongs in `loadSession()` (run again by
  `watchSession()` when the token appears or changes), not at the top level.
- **jellyfin-web keeps a library's page position**, in the open page's state and
  in `localStorage` (`movies - <library id>`, field `StartIndex`), across visits.
  A tab is another list: `setOriginFilter` calls `firstPageOfEveryLibrary()` when
  the tab changes. Anything new that changes what a library list holds must do the
  same, and must be tried on a library of several pages (stage `tabs` sets
  `libraryPageSize` to 5 for that; the lab's 16 titles fit one default page).
- **jellyfin-web keeps answers across page loads** (an IndexedDB store named
  `keyval-store`). A reload of the home page asks the server for nothing while the
  kept answer counts as fresh, so "reload the page" does not refresh a row.
  `reloadLibraryItems()` marks the kept answers stale first, then asks the rows to
  refresh. Playwright sees no `/Items/Latest` request on a second load for the same
  reason.
- **Jellyfin ignores `ids` on a search** (`/Items?searchTerm=`), and the home rows'
  endpoints take no id list at all. `FederationLocalOnlyItemsFilter` narrows those
  answers after Jellyfin has produced them (`AnswerHomeRowAsync`, `HomeRowRule`).
- **jellyfin-web keeps the theme in the browser** (`localStorage["<user id>-appTheme"]`),
  not in the server's display preferences. `fb.signed_in_page(..., local={'appTheme': x})`
  sets it; the theme check fails if the theme's stylesheet is not on the page.
- The theme check wants community stylesheets in a folder named by
  `FEDERATION_QA_THEME_CSS` (ElegantFin, Scyfin, Zesty were used; fetch their
  released `.css` yourself, they are not in the repository). Without it only the six
  stock themes run.
- `federation_ui_lab.py --hold` keeps two servers up for looking at things by
  hand; `FEDERATION_QA_KEEP=1` keeps them after a failure. Remove what you keep.
- Old stopped `fdl-*` containers and a `fed-ui-preview` container on the owner's
  machine belong to earlier sessions. Leave them.
- Since 0.0.227 the manifest writes versions with four parts (`0.0.227.0`); tags,
  `meta.json` and the csproj keep three. `release_prepare.py` does this.

## How bugs were found (do this again)

The three fixes in 0.0.227 came from two cheap sources, not from reading code:

1. The owner's home server log, grouped by message with addresses masked (the
   commands are in `TODO.md` under 0.0.227). 364 failed `Peer/Items` requests in
   three days pointed at the catalogue listing that never finished.
2. Looking at the real pages in Chrome on the lab (`federation_ui_lab.py --hold`).

Seen in that log and **not** fixed, because they are Jellyfin's or the machine's:
trickplay errors for friends' titles (Jellyfin's task tries every video; friends'
titles have no local file), `database is locked` during library scans, and
"No space left on device" on 2026-11-14.

## Rules that are easy to break

- Never install into or restart the owner's live servers without their go-ahead in
  the conversation, and never while someone is watching (check `/Sessions`).
- Never commit real addresses, domains, names or passwords. Examples use
  `203.0.113.x`, `example.com`, `friend.example`.
- Never delete files or folders the session did not create.
- No CSS gradients; every colour the web script adds comes from `--fed-*` tokens.
- No new setting where the plugin can decide by itself.
- Release after each finished phase; say plainly what was not checked on real
  devices.
