#!/usr/bin/env python3
"""Run against two disposable Jellyfin fixtures using federation_peer_smoke's setup/cleanup."""
import os
import time
from datetime import datetime, timedelta, timezone
from unittest.mock import patch
from urllib.parse import urlsplit
from uuid import UUID

import federation_peer_smoke as peer

qa = peer.qa
root = '/Plugins/Federation'


def value(obj, key):
    return obj[key] if key in obj else obj[key[0].upper() + key[1:]]


def path_only(location):
    # Never follow a peer-supplied URL. Address only the disposable owner.
    parts = urlsplit(location)
    qa.check(parts.path.startswith(root + '/DirectStream/') and 'token=' in parts.query, 'Expected direct owner grant')
    return parts.path + '?' + parts.query


def privacy(source, receiver, native, imported):
    owner, admin, local, local_id, _ = source
    base, manager, viewer, _, _ = receiver
    stale = qa.request(owner, root + '/Configuration', admin)
    config = qa.request(base, root + '/Configuration', manager)
    owner_url = root + '/Friends/' + stale['RemoteServers'][0]['Id'] + '/Privacy'
    receiver_url = root + '/Friends/' + config['RemoteServers'][0]['Id'] + '/Privacy'
    qa.request(owner, owner_url, local, expected=403, raw=True)
    qa.request(owner, owner_url, local, {}, expected=403, raw=True)

    def save(server, headers, url, **changes):
        old = value(qa.request(server, url, headers), 'settings')
        body = {k[0].lower() + k[1:]: v for k, v in old.items()}
        body.setdefault('expiresUtc', None)
        body.update(changes)
        qa.request(server, url, headers, body)
        qa.request(server, url, headers, body, expected=409, raw=True)
        return value(qa.request(server, url, headers), 'preview')

    preview = save(owner, admin, owner_url, userVisibility='Selected', userIds=[str(UUID(local_id))],
                   friendVisibility='None', shareFavorites=False, sharePopular=False)
    qa.check(value(preview, 'users') == ['qa-viewer'] and not value(preview, 'favorites')
             and not value(preview, 'popular'), 'Selected visibility or social switches ignored')
    qa.request(owner, root + '/Configuration', admin, stale)
    saved = value(qa.request(owner, owner_url, admin), 'preview')
    qa.check(value(saved, 'users') == ['qa-viewer'] and not value(saved, 'favorites'), 'Stale save broadened access')

    def session():
        sessions = qa.request(owner, '/Sessions', admin)
        return next((s for s in sessions if (s.get('NowPlayingItem') or {}).get('Id') == native), None)

    play = {'ItemId': imported, 'MediaSourceId': imported, 'PlaySessionId': 'privacy-anon', 'PlayMethod': 'DirectPlay'}
    save(base, manager, receiver_url, viewerReports='Anonymous', userVisibility='None')
    qa.request(base, '/Sessions/Playing', viewer, play, expected=204)
    card = qa.wait_for(session, 'Missing anonymous viewer')
    qa.check(card['UserName'].startswith('Anonymous viewer (') and not UUID(card.get('UserId') or '0'*32).int,
             'Viewer was named or attached to a login')
    qa.request(base, '/Sessions/Playing/Stopped', viewer, play, expected=204)
    qa.wait_for(lambda: session() is None, 'Anonymous viewer did not stop')
    save(base, manager, receiver_url, viewerReports='Off')
    play['PlaySessionId'] = 'privacy-off'
    qa.request(base, '/Sessions/Playing', viewer, play, expected=204)
    time.sleep(4)
    qa.check(session() is None, 'Off still reported a viewer')
    qa.request(base, '/Sessions/Playing/Stopped', viewer, play, expected=204)

    config['RemoteServers'][0]['StreamingMode'] = 'Direct'
    qa.request(base, root + '/Configuration', manager, config)
    qa.request(base, root + '/Refresh', manager, {})
    info = qa.request(base, f'/Items/{imported}/PlaybackInfo', viewer)
    stream = path_only(info['MediaSources'][0]['Path'])
    status, headers, _ = peer.no_redirect(base, f'/Items/{imported}/Download', viewer)
    qa.check(status == 302, 'Missing direct download grant')
    download = path_only(headers.get('Location') or headers['location'])
    ranges = {'Range': 'bytes=0-31'}
    for path in (stream, download):
        status, _, segment = peer.no_redirect(owner, path, ranges)
        qa.check(status == 206 and len(segment) == 32, 'Grant not usable before expiry')
    lib = next(x for x in qa.request(owner, '/Library/VirtualFolders', admin) if x['Name'] == 'QA Native')
    end = datetime.now(timezone.utc) + timedelta(seconds=8)
    preview = save(owner, admin, owner_url, libraryExpirations=[{
        'libraryId': str(UUID(lib['ItemId'])), 'expiresUtc': end.isoformat().replace('+00:00', 'Z')}])
    qa.check('QA Native' in value(preview, 'libraries'), 'Future expiry removed current access')
    time.sleep(max(0, end.timestamp() - time.time()) + 1)
    after = value(qa.request(owner, owner_url, admin), 'preview')
    qa.check('QA Native' not in value(after, 'libraries'), 'Expired library still visible')
    for path in (stream, download):
        qa.check(peer.no_redirect(owner, path, ranges)[0] == 403, 'Owner honored an expired URL')
    qa.check(not value(save(owner, admin, owner_url, expiresUtc='2001-01-01T00:00:00Z'), 'active'),
             'Expired relationship still active')
    print('PRIVACY PASS: admin boundary, preview, stale writes, anonymous/off, revoked playback and download', flush=True)


if __name__ == '__main__':
    qa.check(not peer.OLD_SOURCE, 'Use two current builds for the privacy test')
    with patch.dict(os.environ, FEDERATION_QA_VIEWER_ACTIVITY_ONLY='1'), patch.object(peer, 'viewer_activity', privacy):
        peer.smoke()
