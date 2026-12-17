# Flex account connections

Flex signs in with a playback-enabled, non-administrator account on a server whose operator has approved this use. The account is not a Federation friendship. Its files stay on the receiving Jellyfin server's proxy path, including when a TV or phone asks to seek. It is not a download permission. Use a separate password for each account.

## Optional private outbound path

Set `FEDERATION_FLEX_PROXY` to the base URL of a trusted HTTP CONNECT proxy, or put its URL on one line in `flex-proxy.url` inside Federation's data directory (beside `federation-cache.json`). The environment variable takes precedence. Restart Jellyfin after changes. Without either setting, Flex uses the server's normal outbound network; the remote operator sees its outgoing IP address. Configure the proxy **before** adding an account if that matters.

With the setting present, Flex sign-in, health checks, catalog pages, artwork and original streams require HTTPS destinations. The proxy connects to the source, and the receiving Jellyfin host validates TLS to the source. No direct retry is made on a proxy failure. A malformed setting blocks these operations. Keep a plain HTTP proxy inside a private encrypted network, never on a public listener. Restrict the proxy to the receiving host, approved upstream names and ports, and public destination IPs. Never forward client address headers. Test that an unapproved destination is refused. The proxy operator can see destination hosts, traffic sizes and timing. The source sees the proxy's IP and the account's activity. Neither the proxy nor TLS makes an untrusted file safe to decode.

This setting does not route normal Federation friends, direct links, the Jellyfin web UI, or other plugins. It does not increase upload capacity. Direct-mode friends that support it can already send media straight to the app, bypassing the receiving server. Flex deliberately does not hand a stranger's server address or account credential to the player. A remote viewer of a Flex item still uses the receiving server's upload.

## Recovery after an older installation saved an empty allow list

An absent library restriction and an explicit empty list have different meanings. An empty list is still deny-all; it is never reset automatically. As an administrator, review the account's available libraries and explicitly permit only the IDs approved for sync before refreshing that server. An incomplete or inconsistent catalog page fails the import rather than pruning existing titles.

## Checking an import

A successful connection checks the account, not the library. Check the last successful refresh and item count for each mapping in the sync status. The TV count includes series, seasons and episodes, not just shows. A manual server refresh checks for new episodes immediately; scheduled refreshes can reuse a successful import for six hours.

Flex reads the selected library in recursive pages, then links TV rows before updating the cache. A missing series or season pointer can be recovered from an exact parent link or a unique season number **within the same series**. Season zero is distinct from an unknown season, and episodes without numbers keep their source IDs. Titles and previously cached parents are never evidence for a new match. Missing parent rows, conflicting links, ambiguous number-only matches, incomplete pages and account changes fail the import. The previous catalog and successful timestamp are kept. Check access, let the source finish its scan and retry; do not clear the cache or widen permissions.

The catalog read does not request details or playback information for each episode. Poster mirroring and playback use the existing private route. When the source offers several files, Flex requires the unique original matching the item ID instead of borrowing another version's tracks or serving its bytes. Two distinct items listed under the same season and episode number on one account keep separate IDs on import; the number alone cannot prove they are copies.
