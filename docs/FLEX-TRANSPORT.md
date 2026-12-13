# Flex account connections

Flex signs in with a playback-enabled, non-administrator account on a server whose operator has approved this use. The account is not a Federation friendship. Its files stay on the receiving Jellyfin server's proxy path, including when a TV or phone asks to seek. It is not a download permission. Use a separate password for each account.

## Optional private outbound path

Set `FEDERATION_FLEX_PROXY` to the base URL of a trusted HTTP CONNECT proxy, or put its URL on one line in `flex-proxy.url` inside Federation's data directory (beside `federation-cache.json`). The environment variable takes precedence. Restart Jellyfin after changes. Without either setting, Flex uses the server's normal outbound network; the remote operator sees its outgoing IP address. Configure the proxy **before** adding an account if that matters.

With the setting present, Flex sign-in, health checks, catalog pages, artwork and original streams require HTTPS destinations. The proxy connects to the source, and the receiving Jellyfin host validates TLS to the source. No direct retry is made on a proxy failure. A malformed setting blocks these operations. Keep a plain HTTP proxy inside a private encrypted network, never on a public listener. Restrict the proxy to the receiving host, approved upstream names and ports, and public destination IPs. Never forward client address headers. Test that an unapproved destination is refused. The proxy operator can see destination hosts, traffic sizes and timing. The source sees the proxy's IP and the account's activity. Neither the proxy nor TLS makes an untrusted file safe to decode.

This setting does not route normal Federation friends, direct links, the Jellyfin web UI, or other plugins. It does not increase upload capacity. Direct-mode friends that support it can already send media straight to the app, bypassing the receiving server. Flex deliberately does not hand a stranger's server address or account credential to the player. A remote viewer of a Flex item still uses the receiving server's upload.

## Recovery after an older installation saved an empty allow list

An absent library restriction and an explicit empty list have different meanings. An empty list is still deny-all; it is never reset automatically. As an administrator, review the account's available libraries and explicitly permit only the IDs approved for sync before refreshing that server. An incomplete or inconsistent catalog page fails the import rather than pruning existing titles.
