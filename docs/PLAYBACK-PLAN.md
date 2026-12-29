# Federation improvement plan

December 29, 2026 · Federation 2.1.0 and next steps

## Three goals

1. **Playback that feels local in Jellyfin apps.** Preserve the direct owner-to-player path. Keep the receiver available for private links and devices that cannot reach the owner. Measure the time to a displayed frame, the time to resume after a seek, stalls, failed starts and the share of results below five seconds. Keep the selected edition, language, subtitles and quality limits.
2. **An accurate catalog with trustworthy covers.** Keep stable IDs, 4K details, editions and watch history. A poster match must never link two different files for playback.
3. **Easy connections with explicit sharing.** Help administrators find the right server, distinguish their own servers from friends, and reconnect automatically without expanding anyone’s access.

## What changed in testing

- A single original-file request completed through a three-second UDP interruption on isolated 720p and 4K fixtures. The entire file matched in both runs. The paired link recovered separately after a longer outage. Continuous playback through a full disconnect remains open.
- A 12-second optional metadata delay produced a median 12.136 seconds to choose the browser source before the new shortcut and 0.934 seconds afterward. Three controlled trials per case. This measures source selection.
- The owner conversion test exposed startup HTTP 503 responses after a restart and incomplete segments on a quality switch. A bounded retry and new encoder output names on a switch passed the repeat test. Refusals and explicit retry instructions still stop immediate retries.
- Five 32-title backup previews on a 50,000-movie fixture made five library lookups, previously 160. Median managed allocations for that batch were approximately 12 MB, previously 315 MB. The backup still scans the catalog to check for other copies.
- Two administrators linked test servers from Chromium at 390 and 1280 pixels wide. Both codes were required. A separate three-server check exercised direct playback, direction changes, revocation and unlinking.

## Next engineering steps

1. Repeat the interruption tests on a physical TV and phone. Time decoded frames as well as bytes. The current paired test held a single HTTP request through a three-second outage. The longer outage test started a new request after reconnect.
2. For paired owner conversion, agree on supported conversion types before issuing a session. An old peer or disabled owner must never start work. Verify that no paired address, server credential or internal playlist URL reaches a player. Test each direction independently, including seeking, stopping and access revocation while an encoder is active.
3. Compare a changed-entry journal with full snapshots on real sync workload sizes. Preserve the old catalog until the new format passes recovery, mixed-version and rollback tests.

## Research and credit

These projects informed the design. The code in this repository is independently implemented. The three reference checkouts contain GPLv3 licenses and are separate from this project.

- [C0PT3R · MSFP identification](https://github.com/C0PT3R/jellyfin-plugin-msfp/blob/faeca0579cedaf10d838f05703428f6e622fbeeb/src/Jellyfin.Plugin.Msfp/Identification/Matcher.cs) weighs several clues and distinguishes uncertain matches. Its [paired sources](https://github.com/C0PT3R/jellyfin-plugin-msfp/blob/faeca0579cedaf10d838f05703428f6e622fbeeb/src/Jellyfin.Plugin.Msfp/Viewing/PairedSources.cs) distinguish catalog information from the negotiated play. Apply those principles to conservative local cover matching and device-specific source selection. Keep filenames and credentials local.
- [Lowitle · Jellyfin to Jellyfin](https://github.com/Lowitle/jellyfin-to-jellyfin-plugin/blob/312a10c208e229abe82b02dbc7d5bdf1283202c4/JellyfinToJellyfin/Services/MirrorGenerator.cs) protects existing files during incomplete sync. Its [stream controller](https://github.com/Lowitle/jellyfin-to-jellyfin-plugin/blob/312a10c208e229abe82b02dbc7d5bdf1283202c4/JellyfinToJellyfin/Api/StreamController.cs) preserves range and conditional requests. Use these as checks on our export and retry behavior. Keep ordinary Direct streams on the owner.
- [JPKribs · Server Sync streaming](https://github.com/JPKribs/jellyfin-plugin-serversync/blob/4b805cb71fd2f828d52ff114a33f86dd6d24fea1/Jellyfin.Plugin.ServerSync/Services/Links/LinkStreamer.cs) separates a slow upstream from a paused viewer. Its [rename matcher](https://github.com/JPKribs/jellyfin-plugin-serversync/blob/4b805cb71fd2f828d52ff114a33f86dd6d24fea1/Jellyfin.Plugin.ServerSync/Services/ContentSync/Tables/RenameMatcher.cs) requires a unique match. Our approach keeps the existing authorization checks, requires exact offsets and rejects ambiguous artwork. [The project is retiring](https://github.com/JPKribs/jellyfin-plugin-serversync#deprecation).

## TODO in descending order of implementation difficulty

Checked items are locally verified within the stated test scope. Open boxes include work that is implemented but still needs the physical-device or router test described below.

### Native playback and connection recovery

- [x] **1. Recover an interrupted original while the app consumes its reserve.** Open one continuation at the first unread upstream byte. Deliver it only after all earlier bytes have been sent, checking permission, version, range and length. Exercise a paused player, cancellation, changed file, failed seek and refusal.
- [ ] **2. Support owner-side conversion over a paired link.** Negotiate capability and owner consent before starting an encoder. Bind each HLS playlist, segment, subtitle, seek and stop to the same authenticated session. Test old peers, capacity denials and cancellation. Keep local conversion policy in effect until that entire route works.
- [ ] **3. Keep one uninterrupted play across a router outage.** Verify a running player through actual packet loss and reconnection on two isolated networks. Compare hashes and frame continuity. A successful new request after reconnect is separate evidence.
- [ ] **4. Recover stable links promptly and wake sleeping pairs on playback.** A one-second retry for a previously stable link and a bounded wake for confirmed pairs are implemented. Verify the ordinary link timer under repeated router changes. Keep the existing authenticated destination checks and backoff on repeated failures. Test concurrent retries, removed friends and shutdown.
- [x] **5. Make native 4K selection account for player limits.** Recover nested track data only on unambiguous originals. Compare high-rate and low-rate profiles, HDR, wide cinema frames, audio compatibility and exact seeking.
- [x] **6. Reuse a proven resume choice.** Require the same viewer, device, title, file, duration and cut. Test progress events, revoked grants and explicit track overrides.
- [x] **7. Avoid optional copies blocking a browser that accepts Direct Stream.** Verify a plain H.264/AAC MP4 with delayed duplicates, unsupported codecs, subtitles and mixed origins. Preserve normal app playback flags.

### Index integrity and backend load

- [x] **8. Save small catalog changes without rebuilding every title.** Reuse indexed ranges of verified base JSON. Keep aliases and removal state together. Fall back to full validation for splits and bulk changes. Check restart, failed writes, comparison to a full save and 100,000 synthetic titles. The existing storage format stays in use.
- [x] **9. Match missing cover art within a library.** Require a unique identified movie, year, near-identical runtime and edition. Reject ambiguous names, changed numbers, hidden or restricted sources. Never overwrite custom artwork or alter playback IDs.
- [x] **10. Keep backup scans bounded.** Limit duplicate lookups to IDs on the requested page and preserve the last eligibility check before committing a file. Measure repeated scans of a large catalog.
- [x] **11. Keep valid exports during a write failure.** Write through temporary files, preserve previous ownership on a partial run and retry cleanup after success. Test foreign files and directory collisions.
- [x] **12. Bound poster and diagnostic work.** Cap active workers, share concurrent checks and retry incomplete results sooner than verified successes. Keep cancellation and late replies isolated.
- [x] **13. Stop idle group timers and overlapping linked refreshes.** Verify that the first party starts its heartbeat, the last one stops it and shutdown drains scheduled work.

### Friendship, discovery and setup

- [x] **14. Make friend discovery responsive.** Bound waits, check multiple consenting friends concurrently, discard stale responses, deduplicate results and preserve the last valid results on transient failure. Never send requests automatically.
- [x] **15. Make the ownership link flow reliable.** Show an entry point from Friends. Test actual browser node lists, status refresh, direction changes, failed attempts and code entry on two servers. Preserve both administrators’ confirmation.
- [x] **16. Put discovery and pairing beside the address field.** Distinguish ordinary friends, private pairing and linking servers you own. Show pending invitations and let the user review sharing before sending.
- [ ] **17. Test release candidates on physical clients.** Record first frame, five seeks, resume, device and route for TV, phone and browser across household networks. Separate controlled tests from physical-device results.
