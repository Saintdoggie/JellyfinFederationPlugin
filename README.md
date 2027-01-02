# Jellyfin Federation



Disclaimer: this fork has been primarily written by AI, and has not had a human review: use at your own risk.

Jellyfin Federation connects your Jellyfin server with your friends' servers. You can browse
their titles in your own libraries without copying the files. A reachable Direct friend can send video straight to your player. A friend paired by code uses a private link to your server.

This is NOT true federation: it does not connect you to unknown public Jellyfin servers. You only
connect with servers whose admins you send a friend request to (or accept one from).

Current release: **2.8.3** for Jellyfin 12. [Download the release](https://github.com/Saintdoggie/JellyfinFederationPlugin/releases/latest) or [install through Jellyfin](#installation).

## Faster video starts

Update the receiving server and the owner for all improvements. Existing libraries and friendships stay in place.

On an automatic start with two to four matching Direct owners, a short availability check can identify a slow route even when file details and playback grants are cached. The receiver gives other routes up to 120 ms after the first successful answer. If there is no quick answer, a late reply is checked once more to distinguish a recovered route from a persistently slow one. The comparison ends within 3.5 seconds. Named versions, byte ranges, linked items and time-based resumes keep their own rules.

If an owner grants play but the metadata request still has no response after 650 ms, the receiver may issue one more identical read to that owner. It never retries a received refusal. Background bandwidth tests yield to playback and keep the last good reading for the next idle sync.

* **Automatic playback.** A native client that asks for direct play and conversion together can start with a ready, authorized owner while another copy is still connecting. The plugin checks the device profile and the selected sound track. A named version stays pinned. Switching for a time-based resume requires matching file and timeline evidence. A byte offset always belongs to the negotiated file.
* **Connection speed.** If a TV requests a lower bitrate than the original and conversion is available, the server can offer HLS within that budget. A compatible original can still play directly. Supported Moonfin Android players using a local HTTP address can follow a safe upgrade to a public HTTPS owner.
* **Playlists.** Compatible players and updated owners can use gzip for HLS playlists. The receiver can reuse a playlist request already in progress. For a known VOD resume, it can start the requested transport-stream segment instead of asking for the beginning of the title.
* **Conversions.** Advanced settings includes **Start converted video with shorter segments**. Eligible local and federated conversions normally use two seconds. For a video up to an hour long, automatic starts at up to 3 Mbps and eligible starts with the H.264 limit enabled can use one-second segments. A duration specified by the player wins. Disable this option if frequent segment requests make a connection less reliable.

### Optional limit for H.264 conversions

Enable **Limit H.264 video conversions to 1080p and 8 Mbps** in Advanced settings on the server that encodes the video. This is off by default. It applies to eligible HLS requests when Jellyfin already needs to convert video. It keeps a smaller player budget and does not force a direct original or a video stream copy through an encoder. Audio requires additional bandwidth. For example, a player setting of 2 Mbps is still appropriate on a link that can only carry 4 Mbps.

An 8 Mbps limit can reduce the time needed to receive the first segment when a TV advertises a very high default rate. Higher-quality encodes are possible with the setting off. Test with your own titles and players. A video sent directly to the TV still needs enough bandwidth for its original bitrate.

During startup, Federation holds large bandwidth samples for 45 seconds while checking library access and refreshing titles. The existing startup task then checks eligible peers in sequence. Active playback keeps priority and interrupted measurements stay due for a later idle refresh.

The owner can share two in-progress HLS segments across retries. Each slot is limited to 1/64 of the runtime memory budget, up to 96 MiB. The retry cache writes nothing to disk. The optional receiver playback cache and Jellyfin's transcode files have separate limits.

For indexed MKV or MP4 video on slow storage, try **Shorten video probes on network drives and friend streams** along with **Start friends' titles faster**. The optional 1.5-second probe applies to H.264 and HEVC video, including local files. It measures video time. Turn it off if tracks are missing. The server still needs enough sustained input bandwidth to read the original.

See the [TV test instructions](scripts/README.md#android-tv-playback-under-wan-delay) for repeatable startup measurements.

### Separate storage server

If you run your own HTTPS delivery server, an [optional local add-in](docs/ORIGINAL-DELIVERY.md) can send eligible original video ranges directly from storage to supported players. The integration is off by default. The standard plugin does not install a server, open ports or change your storage configuration.

## Get started

1. Open **Dashboard → Plugins → Federation** and choose **Add a friend**. If neither of you has a reachable server address, supported Linux servers can [pair without a domain](docs/PAIRING.md). Each admin approves the connection and chooses which libraries to share.
2. Choose where to put incoming titles. If you have several movie libraries, pick the right one beside each source. To change these choices later, open **Libraries**, review the destinations and choose **Save library choices**.
3. Watch from the usual Movies and Shows screens. You can close the dashboard during a sync.

If a server is unavailable in **Libraries**, choose **Retry** beside its name. That request only asks that server. Your other selections stay editable. A failed or incomplete reply keeps the saved sources that could not be checked. When a friend explicitly reports zero shared libraries, the picker shows that empty list.

If an import stops, choose **Review libraries** and retry just that friend. Saved progress survives a restart. **Troubleshooting → Full resync** clears and rebuilds a library, so try a normal retry first.

### Check a connection and preview an import

1. In **Friends → Add a friend**, enter the Jellyfin server address including its base path. **Check address** or Enter tests the public server response and invitation protocol. The other server still needs to accept an invitation. Only **Send request** sends one. Older servers may report unknown compatibility.
2. Save the sources in **Libraries**. Open **Preview the next import**, choose a saved library and select **Preview changes**. Counts are per source copy. Unsaved choices stay separate. A partial preview cannot establish removals. The preview handles up to 16 sources, 100,000 index records and 2,000 changed records in 30 seconds.
3. For an indexed TV library, open **Import a first episode early → Show recent series**, select a show and choose **Prioritize first episode**. Federation looks for the first numbered episode among the first 25 entries in the owner’s episode order. One show can take priority per sync. Already running work continues. The episode must still pass all import checks.
4. In **Libraries → Check a user's access**, select a local account, friend and library. Check whether the account can browse, play and download a particular copy. This is a local estimate. The owner still checks permissions and limits at request time.

### Chapters, browsing and downloads

Update both servers for chapter support. A normal sync can bring in chapter names and times for a movie or episode with one confirmed original. Older catalog entries may need their next detail refresh. Apps that display Jellyfin chapters can use them from the item details. Alternate cuts, ambiguous sources and conflicting timelines are skipped.

Home rows reuse an index of unavailable copies. A device seeking a previously selected version can check the exact owner first. If a file or connection changes during a download, restart the download from the beginning. The server checks current permissions again before sending a file.

### One Jellyfin library

New installs use Jellyfin’s standard layout. An upgrade keeps the current look. To switch, open **Dashboard → Federation → Settings → Basic** and enable **Use Jellyfin’s standard layout**. Reload Jellyfin Web. Extra rows, server tabs, cloud badges, source labels and loading overlays disappear. Videos still play through the usual Play button, and **Video** still offers a choice when there are several copies. Turn the layout switch off to bring back the extras and your previous display choices.

In apps, a movie with a single original can list just the quality. A fallback or a choice between owners keeps source labels. Ordinary users see the movie's own tags in standard item details. Admins retain the technical tags for managing metadata. This setting controls presentation. Sharing, downloads and playback permissions are unchanged.

### Automatic poster repair

Run **Sync now** on the receiving server. You can keep the original files and filenames. A normal refresh looks for a suitable cover from the source, then checks the same incoming library for a unique permitted match. This works even with duplicate merging off.

- Matching movie or series IDs can recover a poster when names are unrelated. On a title without provider metadata, a single explicit label such as `[tmdbid-123]` or `[imdbid-tt1234567]` can help find artwork. Without a usable ID, a local movie poster match requires the same year and edition, a runtime within five seconds, and a close title or original title. The matcher handles common release suffixes, punctuation, accents and small spelling mistakes.
- If a title is missing or translated, Federation can also use a matching original title from the library. Movies still need compatible years, editions and runtimes. Series without IDs need an exact normalized title, a matching full premiere date and just one identified match. January 1 is skipped for series because some sources use it when only the year is known.
- A portrait can replace a mirrored video frame. A custom image you picked in Jellyfin takes priority. A poster match never changes the movie’s name, provider identity, playback file or history.
- **Find missing movie posters with TMDb** is optional and off by default. After local checks, Jellyfin’s installed TMDb provider can search by movie ID or cleaned title and year. The provider receives those search details from your server. It does not receive paths, friend credentials or a media URL. No separate API key is needed.
- Online searches are limited to two at once and up to 32 attempts per library pass, with a 12-second search window. Later syncs rotate through the remaining movies. Ambiguous results, conflicting IDs and restricted sources can still leave a blank poster. Use Jellyfin’s **Edit images** to choose one manually.

After a sync, open **Libraries → Sync status → Posters**. The last completed check for each library shows how many movies and series used a match or TMDb, and how many have a widescreen image or a missing poster. These counts reset at restart. **Poster settings** opens the optional lookup switch without turning it on.

### Basic and Advanced settings

**Basic** covers the library layout, poster lookup, playback start and copy selection. With the extra display features enabled, Basic also controls server labels and cloud badges. **Advanced** has seven searchable groups. Search for a task such as buffering, subtitles or syncing. Open all groups to see every control. Changing views keeps your current choices. Library selections still require an explicit save.

On a phone, use the **Section** menu to reach all seven dashboard sections. Settings shortcuts reveal the right Advanced group, even if you were using Basic. Changes to a custom library stay in a draft until you save library choices. Applying a change keeps previously selected sources that did not respond.

### How refreshes work

Jellyfin Web groups catalog IDs by source. Background tabs defer library-change events until you return. A change during a lookup triggers one additional check. A damaged update leaves the last good catalog visible. On first import, Federation can request permission for up to 64 new posters together. Each download still checks the individual title and permissions. Older servers can continue with individual requests.

Both peers on 1.3.0 or newer can confirm unchanged pages after sharing checks. Older peers still work. Every indexed sync checks the visible title list. A change to a show still refreshes its episodes.

Starting with 1.4.0, the daily check compares the local import timestamp with the stored index for each unchanged title. It re-fetches entries that are uncertain, merged, skipped or missing. Linked sources, libraries with incoming content filters and recovery runs keep daily full checks. Eligible libraries still fetch every detail at the first scheduled sync after seven days. A change invisible to the remote hash and local timestamp can therefore take up to a week to correct. Flex uses its own schedule.

Upgrading from 1.3.0 can reuse compatible index entries. The first daily review of an older cache will fetch details once to establish local timestamps. No action is required.

### Picking the server that plays a movie

On a shared movie or episode with more than one available copy, open **Video** in Jellyfin Web or the version list in an app that shows Jellyfin media sources. Choose **Auto** for the usual selection or choose a specific entry by server, resolution and bitrate. A manual choice stays on that copy when you seek. Switch back to Auto to let Jellyfin select again. A title with just one available copy stays simple. Some clients hide the version list.

### Adding or removing friends

Send the invitation once and choose what to share. Keep **Friends** open to see pending invitations update. An invitation alone never grants access. With both servers on 2.2.0 or newer, **Cancel** asks the other inbox to clear the pending invitation too. If the other server was offline or too old, its admin may need to decline the old request before you resend.

Removing a friend disconnects the local relationship and tells the other server when reachable. A running sync can finish before library cleanup, so posters may remain briefly. Other friends and their copies stay in place. Re-adding the same address requires a new invitation and approval.

### Skipping forward and back

On 2.1.2, an app asking for an already selected original can refresh its track information without waiting on a second owner. A seek on a verified original can retry sooner when the connection goes quiet. Jellyfin Web shows the destination after 0.9 seconds if a jump is still waiting. Turn off the loading overlay to hide this hint.

For an MKV that freezes after you rewind in Proxy mode, update both servers. With supported Jellyfin 12 builds and MKV keyframe extraction enabled, the receiving server can use the owner’s video timing when it packages the original picture for streaming. This works with the Jellyfin playlist a native app receives. Keep the streaming mode you already use.

### When one copy stops playing

With Smart source selection on, choose Auto and try Play or Resume again. If the app reported a failed play, Federation can prefer another compatible copy of the same cut for 90 seconds on that device. This requires a fresh playback request and a matching single audio track. It does not change a manually selected version. Some apps report an ordinary stop even when playback failed.

Two files can show the same scene at different byte offsets. If the original disappears during an app seek, Federation refuses to redirect that bound range to another encoding. A new playback request can use the saved time instead.

### Seeking in Jellyfin Web

If a shared MP4 freezes after you skip back, update the Jellyfin server you sign in to and start a new play. Version 2.1.1 lets a compatible browser request the original video by byte range when it has one H.264 picture track and one AAC sound track. Direct mode gets it from the owner when the browser can reach it. Proxy mode uses the existing relay. Keep your current quality and sharing settings.

### Start small, upgrade once

If one friend has a small copy and another has a sharper file with limited upload, try **Settings → Advanced → Playback → Jellyfin Web → Start small, upgrade once**. Reload Web and start on **Auto**. A compatible small copy can start first while the other owner prepares a version within its upload budget. The player switches once if the sharper version buffers fast enough. An emergency fallback stays on the lighter copy.

For a 16 Mbps upload, **Friends → Manage → Connection → Server details and quality limits → Estimate a manual cap and resolution** offers **Use 12 Mbps** or **Use 12 Mbps + 1080p**. The second option respects any lower height limit. If a recent measurement is available, **Fill from recent link reading** previews it without starting a speed test. The owner may need to convert a large original.

Open **Stream info** in the player to see the current picture, seconds buffered and the requested stream limit when available. An upgrade uses spare upload on the friend’s connection. If the buffer keeps shrinking after an upgrade, the player can prepare a backup before the video freezes. A refill keeps the sharper picture. A browser reporting Data Saver skips the extra upgrade stream. Manual version selections stay pinned. [Setup, requirements and bandwidth examples](docs/ONE-UPGRADE.md)

### When a friend is slow

For a new native playback request with a verified direct copy, Federation gives alternate servers 750 ms more to reply. A named version, resume, selected track or conversion keeps the normal checks. When Jellyfin asks for the same already negotiated file during a seek, a warm lookup can skip unrelated friends. If a sync detects a changed file, the next playback lookup refreshes its tracks.

For a failed sync, use **Check connection** on the affected friend. **Connection settings** opens that exact friend’s controls.

An independent library can finish while another friend is still being checked. A library that combines sources waits for all of its contributors. Imports involving the same friend or local library keep their original order. Database writes stay serialized. A stalled download that has already started can still delay other work.

A retry shows progress for the libraries involved in that run. Other libraries keep their own history. Switching sources in Jellyfin Web returns the active view to its first page and leaves unrelated pagination alone.

### If playback briefly loses the connection

The optional adaptive web player can retry a missing segment while the video already in memory keeps playing. A receiver can read ahead for up to four eligible streams. Each video has an 8 MiB allowance and audio has 2 MiB. When memory permits, high-bitrate videos can share another 32 MiB to cover up to three seconds each. The four video reserves together stay within 64 MiB of media data. The reserve is temporary and starts filling as soon as the first bytes arrive. On a Direct connection the player manages its own network buffer.

On a retry, Federation checks the requested range and the file identifiers available from the owner. A different file, a refused request or a revoked permission can still stop the stream. A sustained outage can drain the buffer. [See the 2.1.0 release notes and measurements](https://github.com/Saintdoggie/JellyfinFederationPlugin/releases/tag/2.1.0).

### No public server address

Open **Settings → Pair without a domain (beta)**. Exchange two private codes and compare the safety number on a call. Both admins confirm before choosing libraries. This option starts off. Paired playback flows through the viewer’s server because the app cannot reach the owner. Ordinary Direct friendships keep their existing path. [Requirements, setup and privacy](docs/PAIRING.md)

### Dashboard privacy

After changing accounts or servers, reload the dashboard to work in the new session. The previous session's dashboard stays hidden. Federation tells browsers and proxies to avoid storing administrator responses. Changes for each friend save in order, even if the list moves while a request is pending. Wait for the saved indicator before leaving the page.

New catalog and progress files are created with owner-only permissions on Unix. The plugin leaves existing files and folder ownership alone. Continue running Jellyfin under its usual service account.

### Playback and seeking

If several requests for the exact same play arrive together, Federation can share the pending owner authorization request. Viewer, pairing, title and revision boundaries are kept separate. This reduces duplicate work on the owner without changing your routing or quality settings. On supported Android clients, choosing a compatible friend version of a movie you also own can use the authenticated static route and seek directly on the owner. An ordinary play keeps the local default.

### Idle sync and browsing

Version 1.6.0 checks the complete visible index and verifies local source membership before reusing a matching plan. After a successful sync the plugin can skip building a new cache snapshot while its tracked state and backing files stay unchanged. A restart, recovery, pending checkpoint, explicit save or a day since the last verification brings back the deep comparison. Edited catalogs still use the incremental storage path below.

Jellyfin stream records are read in batches of up to 256 items. If a batch read fails or is unavailable, the plugin returns to individual checks. Missing stream data can still be repaired. Jellyfin Web updates added or recycled cards without revisiting the entire poster grid on every timer tick.

### Saving changes and backups

On large catalogs, the first coordinated save or validation can build an in-memory index of where each title lives in the JSON. Subsequent small syncs reuse unchanged records. The plugin still reads and verifies the base file and writes the same atomic progress format. Explicit saves, daily checks, wide changes and repairs can still inspect every title. No migration or new database is needed.

For catalogs of at least 8 MiB, small changes can be stored in a single matching `.progress` file beside the JSON. This file can contain committed changes. Keep it with the JSON, including when using a custom cache location. Before a backup or downgrade, stop Jellyfin cleanly so the plugin can consolidate the latest changes into the JSON. If a stop was interrupted or consolidation failed, start and stop the current plugin normally before installing an older build. For a live backup, use a consistent filesystem snapshot of both files. Copying only the JSON can lose recent catalog changes.

The plugin compares the serialized catalog with its base in bounded windows. It still reads the full base on an incremental save. Larger changes, failed comparisons and broad rebuilds use a full JSON replacement. A damaged change file is ignored and the previous JSON is retained for recovery.

With both peers on 1.5.0 or newer, a warmed index page can send only the changed groups of 512 rows. The receiver checks the entire reconstructed page before using it. Older peers, new page sizes, cold caches and widespread changes use the existing full-page response. Both peers still check the index.

The built-in compressor works automatically. [Optional Rust and Blood compression and build instructions](native/blood/README.md) are available for Linux x64.

### Upgrading to 2.7

Federation 2.7 keeps the existing Jellyfin 12 catalog and plugin ID. Keep your existing friends and library mappings. You do not need to pair again. You can upgrade one server at a time. Update the receiving server and reload Jellyfin Web. If you already enabled **Start small, upgrade once**, the new playback checks apply automatically. If you use Plex, update your existing Plex integration to the matching 2.8.1 package.

Back up the Jellyfin configuration, database and Federation plugin data before upgrading. Install the new version, restart Jellyfin and check the last successful sync for each library. For rollback, stop Jellyfin and restore the previous plugin and matching backup together.

Flex connects a stock Jellyfin account rather than a Federation friend. Use a dedicated non-admin account and select only the libraries you want imported. [Flex transport](docs/FLEX-TRANSPORT.md) explains the optional outbound proxy. Proxy playback keeps the account credentials off the player; it does not hide the receiver’s network address from the source unless you configure a separate egress route.

- Flex-only movies and shows without real posters stay in the incoming catalog but are hidden from library grids. Their episodes, local copies and titles shared by another source are not filtered for missing posters.
- Flex checks the 12 newest movie, show and episode IDs in each selected library about every two minutes. A change starts a background refresh of the affected library mapping, including sibling folders from that account. A normal scheduled scan can reuse a matching snapshot for up to six hours. Manual refresh bypasses that delay. Check sync status before retrying a large library.
- The first import after upgrading may take time. Do not remove and re-add the server to retry it.

## Features

**Browsing and playing**
- Friends' movies, shows and music appear in your libraries, kept up to date automatically.
- You choose what each friend can see of your library, and can set rules per viewer (block,
  only some libraries or titles, rating limit). Hidden titles are hidden everywhere, not just at playback.
- When a friend's title needs converting for a device, the friend's server converts its own copy
  and streams it straight to the player. Your viewer stays signed in to your server, which keeps
  their progress and history.
- A friend's title plays only from that friend while it converts for you; if the friend is busy
  or can't play it, the player says so. Your server converts instead only when the friend has
  converting switched off or runs an older version.
- Seeking and starting are quick when a friend converts: your server starts the friend's conversion early,
  and a friend's conversion log for each play shows in your Dashboard → Logs.

**Downloads**
- Download to your device: viewers allowed to download get the normal Download button on
  friends' titles (web, Jellyfin for Android, Findroid, Swiftfin). The friend can turn this off,
  and without bulk permission each viewer can save 30 titles an hour from a friend.
- Download to your server (admins): copy a friend's title into your Movies or Shows library
  (the default), another library, a new folder, or a separate "Federation Downloads" library.
  Files are named so Jellyfin identifies them. Downloaded copies are excluded from onward sharing.
- Keep `federation-downloaded-files.json` and its `.origins` file together when backing up the plugin data folder.
  Older installations can have just the JSON list. If the plugin cannot read a record file, the dashboard
  warns you and outgoing sharing pauses. Check permissions and restore the records from a consistent backup.
  Deleting these files can remove the evidence that a movie came from a friend.
- If the plugin cannot record a finished download, it keeps the staged file. After correcting the storage
  problem, resume the transfer. Old replacement jobs stay paused even when a friend reconnects.
  Use Storage cleanup for any explicit removal of a local copy.

**Watching together**
- Watch parties across servers using Jellyfin's group watching (SyncPlay): choose "New group with
  friends" or "Invite friends". Everyone plays their own server's copy; play, pause and seeking are shared.
- Friends' favorites: a "Favorites on (friend)" row per friend (titles only, never who favorited them).
- Friends' viewers watching your titles show on your dashboard under Active devices.
- Playback Info in the player has a "Federation" section showing which friend, how the video
  travels and who converts it.

**Optional**
- Hardware sharing: servers can share their conversion hardware and let it decide who converts
  a friend's title. Off by default (Advanced tab).
- Pools: groups of servers that all federate with each other.
- Plex: install the optional Plex add-in to bring Plex libraries into Jellyfin or use the separate
  Companion app (see below). Ordinary Jellyfin friends do not need the add-in.

Open **Settings → Advanced** to search all settings.

## Requirements

- Jellyfin 12.x for the current release (2.8.3, built for .NET 10).
- Jellyfin 10.11.x: use 0.0.135 (the last 10.11 build). The 12.x plugin cannot load on 10.11.
- Use a server address your friends can reach, or [pair by code](docs/PAIRING.md) on supported Linux servers. Pairing requires outbound UDP, QUIC and ML-KEM support on both sides. Some routers prevent a direct server link.

## Installation

1. In Jellyfin, go to Dashboard → Plugins → Repositories and add:
   `https://raw.githubusercontent.com/Saintdoggie/JellyfinFederationPlugin/master/manifest.json`
2. Install the **Jellyfin Federation** plugin from the catalog.
3. Restart Jellyfin, then open Dashboard → Plugins → Federation.
4. Only if you use Plex, install **Jellyfin Federation Plex** at the same version. If you already use a manual add-in, update it with `Jellyfin.Plugin.Federation.Plex-2.8.3.zip` from the same release and follow [the manual guide](Plex/INSTALL.md). Choose one installation method.

Existing friend connections and settings are kept when you update. Plex settings and cached titles
are also retained while the add-in is absent, but those sources cannot refresh or play until it is installed.

## Adding a friend

1. Open the **Friends** tab and choose **Add a friend**.
2. Enter your friend's server address and pick what they can see of your library.
3. Send the request. Once your friend accepts it on their server, both servers add each other
   automatically and their titles appear after the first sync.

Manage a friend from the Friends tab to change what they can see, set per-viewer rules, or
adjust connection settings.

## How Direct playback works

For ordinary Jellyfin friends, leave **Streaming mode** on **Direct**. The
player fetches the original from the server holding the file whenever possible.
If the player needs another format, that server can repackage or convert the
stream and send the media straight to the device. Your server still coordinates
sign-in, playback and playlists.

An active server-to-server link is a fallback for a home player that cannot reach
the owner directly. If a compatible stream is unavailable from the owner, local
conversion remains subject to your conversion settings. A private address or an
incompatible network can require a relay. Explicit Proxy settings, paired servers
and private account integrations retain their existing routing.

## Browsing and comparing libraries

With **Use Jellyfin’s standard layout** switched off, Jellyfin Web shows server tabs. **All** combines local and imported titles. **Friends only**
shows imports without local cards. With a Flex account, this tab is **Imported**
and includes Flex too. Choose a server to see the titles you both own.
Search and the standard home rows follow the same selection.

**New from friends** appears on Home for enabled friends. With Flex, **New from
your servers** combines incoming movies and shows in one row. Jellyfin applies
your library permissions and ratings before displaying the row. Offline sources
are marked and their unavailable titles can return when they reconnect.

Open a movie to see **Other editions** where a different cut has a matching
provider ID. Each cut keeps its own playback history. Multiple encodings of the
same cut stay in the version picker. Manual poster choices are preserved.

In **Libraries**, review **Suggested matches** and choose **Select matches**
to stage compatible libraries together. Nothing is imported until you save.
The connection map in **Federation health** shows server measurements only.

Enable **Pick the best copy** under playback settings for device-aware ranking.
After playback advances, comparable choices can prefer the same version on
resume or the same server for the next numbered episode in a season. Hints are
private to the account and device, last up to 24 hours and clear on restart.
Jellyfin’s remember-track settings and explicit choices take precedence.
Regular sources remain ahead of Flex in automatic selection. Flex stays
proxied so its account credentials stay off the device.

Apps that display Jellyfin version counts can show available movie and episode
copies on cards. Open a title to choose a version. Web uses the Video selector.
Friends’ Popular and Favorites cards show your own watch progress. During
playback, **Playback Info → Federation** shows the confirmed path from the
friend to the player, including any relay or conversion. Speed and buffer
figures appear when the server has measurements. Playback advice explains
common format, subtitle and bandwidth issues without changing your settings.

In **Federation → Friends → Library comparison**, compare imported movies, shows,
overlap and known 4K copies. Counts include offline direct friends and exclude local
cards. This is an administrator view. In **Libraries**, search by library, friend or
destination. **Select shown** and **Clear shown** affect only matching rows.
Review the selected count and choose **Save library choices** to apply changes.

Federation checks the saved index first on repeat syncs with compatible friends.
With an idle receiver, Federation can request up to four metadata batches at
once after the first successful response. Active playback, low memory, slow
downloads and short proxy request limits reduce that to two smaller batches.
Results are applied in order. Incomplete replies are retried and cannot
authorize removals. The importer checks whether a recovery checkpoint is due every 2,000 titles by default.

Large catalogs load and save as a stream to limit memory use. An unchanged
web catalog poll rechecks availability and uses a private HTTP validator to
avoid sending the same list again. No new runtime or database is required.

### Design credit

Thanks to [LLukas22 and the Jellyswarrm contributors](https://github.com/LLukas22/Jellyswarrm)
for inspiration on native version counts, comparing libraries, updating the catalog
after changes and limiting concurrent work. Federation implements these ideas
in its own plugin. See the [package credit and MIT notice](Jellyswarrm-MIT.txt).
No Jellyswarrm server is required.

## Hide movies across pages

Open **Federation → Hide titles**. Pick **This server’s library** to hide listings received from friends, or **Friends** to stop sharing local titles. Search if you want to narrow the list. **Select loaded** picks the posters already browsed. **Select all** includes all matches, even on pages you haven't opened. Changing the search keeps earlier picks for that destination.

Click a poster again to leave it out, or open **Review selected titles** to remove individual picks. Nothing is hidden until you press the hide button. Failed items stay selected for retry. To bring back an incoming title, use **Libraries → Titles you hid**. Hiding a listing never deletes its source file.

## What friends see when you link your servers

Update both servers before creating a new link. Existing links and direct friendships do not need to be recreated. If the final exchange is interrupted, use **Retry confirmation** while both attempts are still active. Cancelled or expired attempts require new codes.

If A and B are yours, a friend of A can play B's original files through A without adding B. Update both linked servers and the server your friend watches from, especially for Proxy playback. B must share the library with A, A must receive it through the link, and the title must appear in a library A shares with the friend. The friend keeps their usual library selections. Allow time for the linked friends list and library sync to refresh.

An existing direct friendship with B takes priority, even if switched off. Links do not pass along other friends' files, Flex accounts, or downloaded copies. A relays the original bytes, including seeks; the linked route does not grant downloads or remote conversion. Both A and B need to be online.

Signing in or browsing stays local. When viewer sharing is enabled, the server with the selected file can show live playback without logging the remote device as a local login or logout. If B plays a friend's original directly using A's friendship, the friend sees an anonymous viewer, not B's username or device. Old activity entries are not deleted.

## Adding a Flex server (ordinary Jellyfin login)

With the remote owner's permission, open **Friends → Add a Jellyfin login (Flex server)**.
Enter the server's base URL (HTTPS for internet servers), the username of a regular
playback-enabled account, and its password (leave blank if the account is passwordless).
Choose the movie and TV libraries to receive. The remote server does not need Federation.

Flex servers are one-way, always proxied, and last in automatic source selection:
a regular connected source takes precedence, even if a Flex copy is higher quality.
When Flex is the only available copy, it can play normally. Offline copies are hidden
until the server returns. The login password is not saved; the encrypted account
session is kept on your server. If the account session expires, remove and sign in again.
Flex does not support remote conversion, friend-to-friend features or downloads.
Flex source addresses are encrypted in the saved configuration and never sent to
Federation viewers or disclosed in friends-of-friends introductions. The dashboard uses
private aliases and a saved-ID connection check. Media and artwork are requested
server-to-server, without forwarding viewer credentials or network-address headers.
The remote Jellyfin operator can still see the receiving server's network address,
as with any server-to-server connection.

## Compatibility between friends

Friends don't have to upgrade at the same time; basic sync and playback keep working with older
friends. Newer features need **both** servers on at least:

| Feature | Both servers need |
| --- | --- |
| Friend's server converts and streams directly to the player | 0.0.187 |
| Direct device downloads and friends' favorites | 0.0.188 (older friends: downloads go through your server) |
| Watch parties across servers | 0.0.189 |
| Friends' viewers on your dashboard, hardware sharing | 0.0.190 |
| Smooth seeking and faster start when the friend converts, the friend's conversion logs in your Dashboard → Logs | 0.0.193 |
| Encrypted direct links between homes (opt-in) | 0.0.196 |
| Authenticated friend accept/reject callbacks | 0.0.205 (upgrade both before changing friend requests) |

Discovery only fills the Discovery tab. It never sends a friend request automatically;
choose **Add friend** and a sharing scope yourself.

## Troubleshooting

- **A friend's titles disappeared:** the friend is probably unreachable. Their titles are hidden
  (not deleted) until they come back. Use **Check now** on the Friends tab.
- **A friend's title won't convert or play:** check the player's Playback Info → Federation section
  for which server converts and why. The friend may be at its limit or unable to
  play that title on its side.
- **A new feature doesn't work with one friend:** check both servers' plugin versions against the
  table above.
- More detail is in the plugin's **Log** tab and in Jellyfin's server logs.

## Integrations

Dashboard → Federation → **Integrations** shows compatible entries from the reviewed
[integration catalog](integrations/catalog.json). The catalog is discovery-only: it does not
download code, run scripts, or install third-party DLLs. Plex shows as installed when its
version-matched add-in is present; otherwise use the linked installation guide.

## Plex Companion

Plex owners use the separate [Federation Companion](Companion/README.md). Its setup guide covers
library consent, friend connections, playback diagnostics, and the media mount required for Jellyfin imports.

Before installing it, read its [permissions, Windows security notices, Linux setup and removal guide](Companion/README.md#windows-app-tray-and-permissions).
It runs a local background dashboard and saves private access tokens. The read-only media helper,
sign-in startup and remote sharing are optional. Windows builds are unsigned: investigate Defender
detections; do not disable protection or add blanket antivirus exclusions. Release installers
verify published SHA-256 checksums.

## Credits and license

Thanks to Stephan Voeth (@svoeth) for the faster, more reliable sync in 0.0.186.

MIT License. See [LICENSE](LICENSE).

## Disclaimer

This fork has been primarily written by AI and has not had a human review. Use it at your own risk.

## Development notes and acknowledgments

See the [current roadmap and technical references](docs/PLAYBACK-PLAN.md).
Thanks to [C0PT3R’s MSFP](https://github.com/C0PT3R/jellyfin-plugin-msfp)
for ideas on weighing identity evidence, [Lowitle’s Jellyfin to Jellyfin](https://github.com/Lowitle/jellyfin-to-jellyfin-plugin)
for protecting existing exports during incomplete updates, and
[JPKribs’ Server Sync](https://github.com/JPKribs/jellyfin-plugin-serversync)
for reference points on range recovery and ambiguous matches. These
changes were implemented independently.
