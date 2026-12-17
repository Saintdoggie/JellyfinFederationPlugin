#!/usr/bin/env python3
"""Integration-only disposable two-server backup check. No production addresses or accounts."""
import datetime
import hashlib
import os
import shutil
import time
from urllib.parse import urlsplit

from federation_peer_smoke import no_redirect
from federation_ui_lab import FRIEND_ONLY, Lab
import federation_metadata_smoke as qa


ROUTE = '/Plugins/Federation/Backup'


def field(row, key):
    return row[key] if key in row else row[key[0].lower() + key[1:]]


def admin(server, route=ROUTE, body=None):
    return qa.request(server['base'], route, server['admin'], body)


def edit(server, **changes):
    peer, = field(admin(server), 'Peers')
    old = field(peer, 'Options')
    options = {k: field(old, k) for k in ('AllowBackup', 'Pull', 'Selections', 'StartUtc', 'EndUtc',
                                           'QuotaGiB', 'ReserveGiB', 'KiBPerSecond')}
    options.update(changes)
    return {'Handle': field(peer, 'Handle'), 'Revision': field(peer, 'Revision'), 'Options': options}


def smoke():
    if os.environ.get('FEDERATION_QA_KEEP') == '1':
        raise RuntimeError('This check requires disposable fixtures')
    lab = Lab()
    try:
        lab.up()
        owner, receiver = lab.servers
        before = {m['Id'] for m in lab.movies(receiver['base'], receiver['admin'])}
        for server in lab.servers:
            qa.request(server['base'], ROUTE, server['viewer'], expected=403, raw=True)
            opts = edit(server)['Options']
            qa.check(not opts['Pull'] and not opts['AllowBackup'], 'A fresh setup enabled backups')
        pair = admin(owner, '/Plugins/Federation/Configuration')['RemoteServers'][0]['Id']
        access = f'/Plugins/Federation/Friends/{pair}/DownloadAccess'
        admin(owner, access, {'AllowDownloads': True, 'AllowBulkDownloads': False})
        qa.request(owner['base'], ROUTE, owner['admin'], edit(owner, AllowBackup=True), expected=403, raw=True)
        admin(owner, access, {'AllowDownloads': True, 'AllowBulkDownloads': True})
        admin(owner, body=edit(owner, AllowBackup=True))
        qa.check(edit(owner)['Options']['AllowBackup'], 'Owner consent did not persist')
        if os.environ.get('FEDERATION_QA_BACKUP_RESTART') == '1':
            # Restart both installations after enrollment. A new key or a lost
            # pin must not silently turn into a new approval during the pull.
            consent = edit(owner)['Revision']
            for server in (owner, receiver):
                qa.run(['podman', 'restart', '-t', '5', server['name']])
                server['base'] = 'http://' + qa.run(['podman', 'port', server['name'], '8096/tcp'])
                qa.wait_for(lambda: field(admin(server), 'Peers'), 'Backup API did not return after restart')
            qa.check(edit(owner)['Revision'] == consent and edit(owner)['Options']['AllowBackup'],
                     'Owner approval changed on restart')
            def ready():
                admin(receiver, '/Plugins/Federation/Availability/Rescan', {})
                return {m['Id'] for m in lab.movies(receiver['base'], receiver['admin'])} == before
            qa.wait_for(ready, 'Catalog did not return after restart')
            print('BACKUP PASS: enrolled pair restarted with unchanged consent and catalog', flush=True)
        choices = admin(receiver, ROUTE + '/Preview', dict(edit(receiver), Choices=True))
        rows = field(choices, 'Rows')
        qa.check(any(field(r, 'Status') == 'duplicate' for r in rows), 'No matching local title detected')
        target = next(r for r in rows if field(r, 'Status') in ('eligible', 'unknown'))
        hour = datetime.datetime.now(datetime.timezone.utc).hour
        save = edit(receiver, Pull=True, Selections=[field(target, 'Title')], StartUtc=hour, EndUtc=(hour + 2) % 24,
                    QuotaGiB=1, ReserveGiB=1, KiBPerSecond=512)
        preview = admin(receiver, ROUTE + '/Preview', save)
        qa.check(len(field(preview, 'Rows')) == 1, 'Unexpected selection')
        config = lab.work / receiver['name']
        qa.check(not list(config.rglob('*.replica')), 'Preview created a copy')
        # Fill the configured quota with a sparse file only in the private QA store.
        admin(receiver, body=edit(receiver, **dict(save['Options'], Pull=False)))
        policy, = config.rglob('library-backup.json')
        store = policy.parent / 'federation-replicas'
        store.mkdir(mode=0o700, exist_ok=True)
        marker = store / 'quota-check'
        with marker.open('xb') as sparse:
            sparse.truncate((1 << 30) + 1)
        save = edit(receiver, Pull=True)
        admin(receiver, body=save)
        admin(receiver, body=save)
        qa.check(edit(receiver)['Options']['Pull'], 'Schedule did not persist')
        def status():
            peer, = field(admin(receiver), 'Peers')
            return field(peer, 'Status')
        qa.wait_for(lambda: status() == 'space', 'Quota was not enforced', 90)
        qa.check(not list(store.glob('*.partial')) and not list(store.glob('*.replica')), 'Over-quota bytes written')
        marker.unlink()
        # Read an actual range through the owner gateway, so playback is
        # guaranteed to overlap the next attempt rather than depending on a
        # background media probe racing the scheduler.
        movie = next(m for m in lab.movies(receiver['base'], receiver['viewer'])
                     if m.get('ProviderIds', {}).get('Imdb') == FRIEND_ONLY[0][1])
        info = qa.request(receiver['base'], f"/Items/{movie['Id']}/PlaybackInfo", receiver['viewer'])
        direct = urlsplit(info['MediaSources'][0]['Path'])
        qa.check(direct.netloc == urlsplit(owner['host']).netloc and '/Plugins/Federation/DirectStream/' in direct.path,
                 'Expected a direct gateway on the fixture owner')
        started = time.monotonic()
        code, _, chunk = no_redirect(owner['base'], direct.path + '?' + direct.query, {'Range': 'bytes=0-8191'})
        qa.check(code == 206 and chunk == (lab.work / 'seed.mkv').read_bytes()[:8192], 'Owner range was not served')
        # Keep the same title, reset the schedule with a new rate. A real 429
        # waits for the 120s buffered-play window plus a scheduler tick.
        save = edit(receiver, KiBPerSecond=768)
        admin(receiver, body=save)
        qa.wait_for(lambda: status() == 'limited', 'Backup did not yield to active owner playback', 75)
        qa.check(not list(store.glob('*.partial')) and not list(store.glob('*.replica')), 'Copied during active playback')
        print('BACKUP PASS: quota and active owner playback both prevented new bytes', flush=True)
        # Observe the owner's actual quiet window. Background media probes can
        # renew the lease after the test range, causing a second legitimate 429.
        # Still fail promptly if an idle owner misses the next retry and tick.
        repeat = os.environ.get('FEDERATION_QA_BACKUP_REPEAT_PLAY') == '1'
        limited_at = time.monotonic()
        quiet_at = previous = None
        last_play = started
        while True:
            now = time.monotonic()
            qa.check(now - limited_at < 425, 'Owner never stayed quiet long enough to finish')
            if repeat and now - limited_at >= 94:
                code, _, chunk = no_redirect(owner['base'], direct.path + '?' + direct.query, {'Range': 'bytes=8192-16383'})
                qa.check(code == 206 and chunk == (lab.work / 'seed.mkv').read_bytes()[8192:16384], 'Second range failed')
                last_play = time.monotonic()
                repeat = False
            peer, = admin(owner, '/Plugins/Federation/Servers')
            active = field(peer, 'ActiveStreams') > 0 or any(s.get('NowPlayingItem') for s in admin(owner, '/Sessions'))
            state = status()
            qa.check(state in ('waiting', 'checking', 'playback', 'limited', 'copying', 'complete', 'checked'),
                     'Scheduled replica entered an unexpected state')
            if state != previous:
                print('Scheduler state:', state, flush=True)
                previous = state
            copies = list(store.glob('*.replica'))
            if active:
                quiet_at = None
                qa.check(not copies and not list(store.glob('*.partial')), 'Copied during active owner playback')
            elif quiet_at is None:
                quiet_at = now
            if copies:
                break
            qa.check(quiet_at is None or now - quiet_at < 185, 'Scheduled replica did not resume after owner went idle')
            time.sleep(1)
        qa.check(not repeat and time.monotonic() - last_play >= 120, 'Copy completed before the buffered stream expired')
        expected = hashlib.sha256((lab.work / 'seed.mkv').read_bytes()).digest()
        qa.check(len(copies) == 1 and hashlib.sha256(copies[0].read_bytes()).digest() == expected, 'Replica mismatch')
        final = admin(receiver, ROUTE + '/Preview', save)
        qa.check(field(field(final, 'Rows')[0], 'Status') == 'exists', 'Completed file not recognized')
        qa.check({m['Id'] for m in lab.movies(receiver['base'], receiver['admin'])} == before, 'Library changed')
        admin(owner, body=edit(owner, AllowBackup=False))
        admin(receiver, body=edit(receiver, Pull=False))
        qa.check(not edit(owner)['Options']['AllowBackup'] and not edit(receiver)['Options']['Pull'], 'Revoke failed')
        qa.check(copies[0].is_file(), 'Revocation removed a copy')
        print('BACKUP PASS: elevated settings, dual consent, preview, scheduled SHA-256 copy, unchanged catalog, revoke')
    finally:
        lab.down()
        shutil.rmtree(lab.work)


if __name__ == '__main__':
    smoke()
