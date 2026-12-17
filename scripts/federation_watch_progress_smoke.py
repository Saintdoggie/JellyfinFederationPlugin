#!/usr/bin/env python3
"""Run with the disposable Jellyfin QA image. No existing server or media inputs.

Use real playback events and the native resume endpoint. Both containers see
read-only fixtures; adding a synthetic local copy exercises the dedup swap
without granting a server permission to delete anything from a media mount.
"""
import os
import secrets
import shutil
import uuid

import federation_metadata_smoke as qa
from federation_ui_lab import Lab

MOVIE = 'QA Timeline (2026) [imdbid-tt9912843].mkv'
POSITION = 240 * 10_000_000


def smoke():
    lab = Lab()
    try:
        lab.up()
        friend, receiver = lab.servers
        base, admin, viewer = (receiver[k] for k in ('base', 'admin', 'viewer'))
        viewer_id = receiver['viewer_id']
        fixture = lab.work / ('media-' + friend['name']) / MOVIE
        qa.run(['ffmpeg', '-v', 'error', '-f', 'lavfi', '-i', 'color=blue:s=320x180:r=2',
                '-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=8000', '-t', '720',
                '-c:v', 'libx264', '-preset', 'ultrafast', '-c:a', 'aac', '-y', fixture])

        def scan(server):
            qa.request(server['base'], '/Library/Refresh', server['admin'], method='POST', expected=204)

        def title(server, remote):
            return next((m for m in lab.movies(server['base'], server['admin'])
                         if m.get('ProviderIds', {}).get('Imdb') == 'tt9912843'
                         and bool(m['ProviderIds'].get('FederationKey')) == remote), None)

        def status():
            return qa.request(base, '/Plugins/Federation/Sync/Status', admin)

        def refresh():
            if not status()['running']:
                qa.request(base, '/Plugins/Federation/Refresh', admin, {})
            return title(receiver, True)

        def state(item_id, headers):
            return qa.request(base, '/Items/' + item_id, headers)['UserData']

        def resumed(item_id):
            items = qa.request(base, '/UserItems/Resume?userId=' + viewer_id + '&MediaTypes=Video', viewer)['Items']
            return any(i['Id'] == item_id and i['UserData']['PlaybackPositionTicks'] == POSITION
                       and not i['UserData']['Played'] for i in items)

        scan(friend)
        original = qa.wait_for(lambda: title(friend, False), 'Friend scan failed')
        virtual = qa.wait_for(refresh, 'Federated movie did not appear')['Id']
        session = {'ItemId': virtual, 'MediaSourceId': virtual, 'PlaySessionId': secrets.token_hex(16)}
        qa.request(base, '/Sessions/Playing', viewer, dict(session, PlayMethod='DirectPlay'), expected=204)
        qa.request(base, '/Sessions/Playing/Progress', viewer, dict(session, PositionTicks=POSITION, IsPaused=True), expected=204)
        qa.request(base, '/Sessions/Playing/Stopped', viewer, dict(session, PositionTicks=POSITION), expected=204)
        qa.wait_for(lambda: resumed(virtual), 'Viewer resume missing before rebuild')
        admin_id = qa.request(base, '/Users/Me', admin)['Id']
        played = '/UserPlayedItems/' + virtual + '?userId=' + admin_id
        qa.request(base, played, admin, method='POST')
        qa.check(state(virtual, admin)['Played'], 'Admin mark played failed')

        qa.wait_for(lambda: not status()['running'], 'Initial sync never completed')
        before = status().get('finishedUtc')
        result = qa.request(base, '/Plugins/Federation/Sync/FullResync', admin, {'LocalLibraryName': 'QA Native'})
        qa.check(result['started'], 'Rebuild refused')
        qa.wait_for(lambda: not status()['running'] and status().get('finishedUtc') != before, 'Rebuild did not finish')
        rebuilt = qa.wait_for(lambda: title(receiver, True), 'Title missing after rebuild')['Id']
        qa.wait_for(lambda: resumed(rebuilt) and state(rebuilt, admin)['Played'], 'Rebuild mixed or lost user state')
        qa.request(base, '/UserPlayedItems/' + rebuilt + '?userId=' + admin_id, admin, method='DELETE')
        qa.wait_for(lambda: not state(rebuilt, admin)['Played'], 'Unwatch failed')
        qa.run(['podman', 'restart', '-t', '10', receiver['name']])
        qa.wait_for(lambda: resumed(rebuilt), 'Resume lost on restart')
        qa.check(not state(rebuilt, admin)['Played'], 'Restart resurrected a watched flag')
        shutil.copy(fixture, lab.work / ('media-' + receiver['name']) / MOVIE)
        scan(receiver)
        local = qa.wait_for(lambda: title(receiver, False), 'Local copy not indexed')['Id']
        qa.check(uuid.UUID(local) != uuid.UUID(rebuilt), 'Fixture did not switch item ids')
        qa.request(base, '/Plugins/Federation/Refresh', admin, {})
        qa.wait_for(lambda: not title(receiver, True) and resumed(local), 'Local copy did not take over Continue Watching')
        qa.check(not state(local, admin)['Played'], 'Local copy resurrected an explicit unwatch')
        origin = qa.request(friend['base'], '/Items/' + original['Id'], friend['admin'])['UserData']
        qa.check(not origin['Played'] and not origin['PlaybackPositionTicks'], 'Friend watch state was changed')
        print('PASS: separate local viewers, full resync, restart, unwatch and friend-to-local resume')
    finally:
        lab.down()
        if os.environ.get('FEDERATION_QA_KEEP') != '1':
            shutil.rmtree(lab.work, ignore_errors=True)


if __name__ == '__main__':
    smoke()
