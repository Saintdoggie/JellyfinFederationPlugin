#!/usr/bin/env python3
"""Disposable three-Jellyfin check of linked servers.

Server A is friends with C (which shares a movie) and with B. A and B are
linked by clicking Link on both and typing each server's six-digit code on the
other, exactly as an admin does. Expected:

* a wrong code is refused and counted; the link is made only after both codes;
* B then uses C as its own friend, through A, with nothing done on C: C's
  friends list and incoming requests are unchanged;
* B's viewer plays C's movie, and the stream request goes straight to C;
* the friends list of A is refused to a caller without the link key;
* removing C on A removes it from B; unlinking clears the link on both.

Only containers/network created here are touched; production is never used.
"""
import json
import os
from pathlib import Path
import secrets
import shutil
import subprocess
import tempfile
import time
from urllib.parse import urlsplit
import federation_metadata_smoke as qa
from federation_peer_smoke import no_redirect


def smoke():
    work = Path(tempfile.mkdtemp(prefix='federation-linked-qa-')); os.chmod(work, 0o700)
    suffix = secrets.token_hex(5)
    network = 'fed-linked-' + suffix
    roles = ('a', 'b', 'c')
    names = {role: f'fed-linked-{role}-{suffix}' for role in roles}
    created = []
    stage = 'setup'
    try:
        qa.FFMPEG_PREFIX = ['podman', 'run', '--rm', '--security-opt', 'label=disable', '-v', f'{work}:{work}',
            '--entrypoint', '/usr/lib/jellyfin-ffmpeg/ffmpeg', qa.JELLYFIN_IMAGE]
        media = work / 'media-c'; media.mkdir()
        qa.run(['ffmpeg', '-v', 'error', '-f', 'lavfi', '-i', 'testsrc2=size=640x360:rate=24', '-f', 'lavfi', '-i',
            'sine=frequency=440:sample_rate=48000', '-t', '20', '-c:v', 'libx264', '-preset', 'veryfast', '-pix_fmt', 'yuv420p',
            '-c:a', 'aac', '-metadata:s:a:0', 'language=eng', '-y', media / 'QA Linked (2026).mp4'])
        for role in roles:
            (work / f'media-{role}').mkdir(exist_ok=True)
        # A and B each have one native movie. C already knows A, never needs to add B.
        shutil.copy(media / 'QA Linked (2026).mp4', work / 'media-b' / 'QA OwnB (2026).mp4')
        shutil.copy(media / 'QA Linked (2026).mp4', work / 'media-a' / 'QA OwnA (2026).mp4')
        qa.run(['podman', 'network', 'create', network])
        servers: dict[str, dict] = {}
        for role in roles:
            name = names[role]
            config = work / name
            plugin = config / 'plugins/Federation'; plugin.mkdir(parents=True)
            shutil.copy(qa.REPO / 'bin/Release/net10.0/Jellyfin.Plugin.Federation.dll', plugin)
            created.append(name)
            qa.run(['podman', 'run', '-d', '--name', name, '--network', network, '--security-opt', 'label=disable', '-e', 'FEDERATION_PLAYERS_REACH_PRIVATE=1',
                '-p', '127.0.0.1::8096', '-v', f'{config}:/config', '-v', f'{work / ("media-" + role)}:/media:ro', qa.JELLYFIN_IMAGE])
            base = 'http://' + qa.run(['podman', 'port', name, '8096/tcp'])
            qa.wait_for(lambda: qa.request(base, '/Startup/User'), 'Jellyfin did not start')
            qa.request(base, '/Startup/Configuration', data={'UICulture':'en-US','MetadataCountryCode':'US','PreferredMetadataLanguage':'en'}, expected=204)
            password = secrets.token_urlsafe(32)
            qa.request(base, '/Startup/User', data={'Name':'qa-admin','Password':password}, expected=204)
            qa.request(base, '/Startup/RemoteAccess', data={'EnableRemoteAccess':True,'EnableAutomaticPortMapping':False}, expected=204)
            qa.request(base, '/Startup/Complete', data={}, expected=204)
            auth_header = {'Authorization':'MediaBrowser Client="Federation linked QA", Device="Sandbox", DeviceId="linked-qa", Version="1"'}
            auth = qa.request(base, '/Users/AuthenticateByName', auth_header, {'Username':'qa-admin','Pw':password})
            admin = {'Authorization':'MediaBrowser Token="'+auth['AccessToken']+'"'}
            qa.request(base, '/Users/New', admin, {'Name':'qa-viewer'})
            viewer = qa.request(base, '/Users/AuthenticateByName', auth_header, {'Username':'qa-viewer','Pw':''})
            settings = qa.request(base, '/Plugins/Federation/Configuration', admin)
            settings['ServerUrl'] = f'http://{name}:8096'
            settings['InternalServerUrl'] = 'http://127.0.0.1:8096'
            qa.request(base, '/Plugins/Federation/Configuration', admin, settings)
            if role in ('a', 'b', 'c'):
                qa.request(base, '/Library/VirtualFolders?name=QA%20Native&collectionType=movies&refreshLibrary=true', admin,
                    {'LibraryOptions':{'PathInfos':[{'Path':'/media'}],'EnableRealtimeMonitor':False,'EnableInternetProviders':False}}, expected=204)
            servers[role] = {'name': name, 'base': base, 'admin': admin, 'host': f'http://{name}:8096', 'config': config,
                             'viewer': {'Authorization':'MediaBrowser Token="'+viewer['AccessToken']+'"'}, 'viewer_id': viewer['User']['Id']}
        a, b, c = servers['a'], servers['b'], servers['c']

        def friends_of(server):
            return qa.request(server['base'], '/Plugins/Federation/Configuration', server['admin'])['RemoteServers']

        def row_for(server, other):
            return next(s for s in friends_of(server) if s['Url'].rstrip('/') == other['host'])

        def befriend(sender, receiver, share_all=True):
            qa.check(qa.request(sender['base'], '/Plugins/Federation/Friends/Send', sender['admin'], {'Url': receiver['host']})['success'], 'Friend request failed')
            pending = qa.request(receiver['base'], '/Plugins/Federation/Friends', receiver['admin'])['incoming'][0]['Id']
            qa.check(qa.request(receiver['base'], f'/Plugins/Federation/Friends/{pending}/Accept', receiver['admin'], {})['success'], 'Friend accept failed')
            if share_all:
                theirs = row_for(receiver, sender)['Id']
                qa.check(qa.request(receiver['base'], f'/Plugins/Federation/Friends/{theirs}/Sharing', receiver['admin'], {'ShareAll': True})['success'], 'Sharing failed')

        stage = 'A is friends with C (which shares a movie) and with B'
        # Adding the folder can coincide with a startup scan. Verify both
        # source files before testing link direction, not only C's movie.
        for owner, title in ((a, 'QA OwnA'), (b, 'QA OwnB'), (c, 'QA Linked')):
            def ready():
                rows = qa.request(owner['base'], '/Items?Recursive=true&IncludeItemTypes=Movie', owner['admin'])['Items']
                return len(rows) == 1 and rows[0]['Name'] == title
            if not ready():
                qa.wait_for(lambda: not any(t['Key'] == 'RefreshLibrary' and t['State'] == 'Running'
                                            for t in qa.request(owner['base'], '/ScheduledTasks', owner['admin'])), 'Initial scan did not finish')
                if not ready():
                    qa.request(owner['base'], '/Library/Refresh', owner['admin'], {}, expected=204)
            qa.wait_for(ready, 'Owner did not scan its local movie: ' + title, 90)
        befriend(a, c)
        befriend(b, a)
        library_id = next(l['ItemId'] for l in qa.request(c['base'], '/Library/VirtualFolders', c['admin']) if l['Name'] == 'QA Native')
        settings = qa.request(a['base'], '/Plugins/Federation/Configuration', a['admin'])
        c_on_a = next(s for s in settings['RemoteServers'] if s['Url'].rstrip('/') == c['host'])
        settings['LibraryMappings'] = [{'LocalLibraryName':'Movies','MediaType':'Movie','Enabled':True,'AutoProvision':True,'AutoManaged':True,
            'RemoteServerIds':[c_on_a['Id']],
            'RemoteLibrarySources':[{'ServerId':c_on_a['Id'],'RemoteLibraryId':library_id,'RemoteLibraryName':'QA Native'}]}]
        qa.request(a['base'], '/Plugins/Federation/Configuration', a['admin'], settings)
        def share(owner, receiver, allow):
            row = row_for(owner, receiver)
            result = qa.request(owner['base'], f'/Plugins/Federation/Friends/{row["Id"]}/Sharing', owner['admin'], {'ShareAll': allow, 'FolderIds': []})
            qa.check(result['success'], 'Sharing update failed')

        def subscribe(receiver, owner):
            folder = next(l for l in qa.request(owner['base'], '/Library/VirtualFolders', owner['admin']) if l['Name'] == 'QA Native')
            remote = row_for(receiver, owner)['Id']
            config = qa.request(receiver['base'], '/Plugins/Federation/Configuration', receiver['admin'])
            mapping = next((m for m in config['LibraryMappings'] if m['MediaType'] == 'Movie'), None)
            if not mapping:
                mapping = {'LocalLibraryName': 'QA Native', 'MediaType': 'Movie', 'Enabled': True, 'AutoProvision': True,
                           'AutoManaged': True, 'RemoteServerIds': [], 'RemoteLibrarySources': []}
                config['LibraryMappings'].append(mapping)
            if not any(s['ServerId'] == remote for s in mapping['RemoteLibrarySources']):
                mapping['RemoteServerIds'].append(remote)
                mapping['RemoteLibrarySources'].append({'ServerId': remote, 'RemoteLibraryId': folder['ItemId'], 'RemoteLibraryName': folder['Name']})
                qa.request(receiver['base'], '/Plugins/Federation/Configuration', receiver['admin'], config)
                qa.request(receiver['base'], '/Plugins/Federation/ProvisionLibraries', receiver['admin'], {})

        def titles(server):
            qa.request(server['base'], '/Plugins/Federation/Refresh', server['admin'], {})
            return {m['Name']: m['Id'] for m in qa.request(server['base'], '/Items?Recursive=true&IncludeItemTypes=Movie', server['viewer'])['Items']}

        share(b, a, True)
        subscribe(a, b)
        qa.wait_for(lambda: 'QA OwnB' in titles(a), 'A never imported B', 60)
        share(a, c, True)
        subscribe(c, a)
        qa.wait_for(lambda: 'QA OwnA' in titles(c), 'C never imported A', 60)
        qa.check('QA OwnB' not in titles(c), 'Ordinary friend was re-exported before linking')
        direct = os.getenv('FEDERATION_QA_LINKED_DIRECT') == '1'
        if direct:
            befriend(c, b)
            subscribe(c, b)
            direct_id = qa.wait_for(lambda: titles(c).get('QA OwnB'), 'Direct friend did not import', 60)
            saved = row_for(c, b)
        c_friends_before = [s['Url'] for s in friends_of(c)]
        qa.check(set(c_friends_before) == ({a['host'], b['host']} if direct else {a['host']}), 'Initial friendships were wrong')
        print('LINKED PASS: A is friends with C and B; checked initial friendships', flush=True)

        stage = 'linking needs both codes; a wrong code is refused'
        b_on_a, a_on_b = row_for(a, b)['Id'], row_for(b, a)['Id']
        early = qa.request(b['base'], f'/Plugins/Federation/Link/{a_on_b}/Code', b['admin'], {'Code': '123456'})
        qa.check(not early['success'], 'A code was accepted before Link was clicked here')
        qa.check(qa.request(a['base'], f'/Plugins/Federation/Link/{b_on_a}/Start', a['admin'], {})['success'], 'Link did not start on A')
        asked = qa.request(b['base'], '/Plugins/Federation/Link/Status', b['admin'])
        qa.check(any(s['friendId'] == a_on_b and s['peerAsked'] for s in asked), 'B was not told that A wants to link')
        qa.check(qa.request(b['base'], f'/Plugins/Federation/Link/{a_on_b}/Start', b['admin'], {})['success'], 'Link did not start on B')

        def code_on(server, row):
            return next(s for s in qa.request(server['base'], '/Plugins/Federation/Link/Status', server['admin']) if s['friendId'] == row)

        a_code = code_on(a, b_on_a)['code']
        wrong = '000000' if a_code != '000000' else '111111'
        bad = qa.request(b['base'], f'/Plugins/Federation/Link/{a_on_b}/Code', b['admin'], {'Code': wrong})
        qa.check(not bad['success'] and 'not the code' in bad['message'], f'A wrong code was not refused: {bad}')
        qa.check(code_on(a, b_on_a)['attemptsLeft'] == 4, 'The wrong code was not counted')
        if code_on(a, b_on_a)['codeSecondsLeft'] < 3:
            time.sleep(4)
        good = qa.request(b['base'], f'/Plugins/Federation/Link/{a_on_b}/Code', b['admin'], {'Code': code_on(a, b_on_a)['code']})
        qa.check(good['success'], f'The right code was refused: {good}')
        qa.check(not row_for(a, b).get('Linked') and not row_for(b, a).get('Linked'), 'Linked after one code only')
        if os.getenv('FEDERATION_QA_RELINK') == '1':
            # B entered A's first code. A restarts before entering B's code.
            # Neither endpoint may combine those two different attempts.
            qa.request(a['base'], f'/Plugins/Federation/Link/{b_on_a}/Pending', a['admin'], method='DELETE')
            qa.check(qa.request(a['base'], f'/Plugins/Federation/Link/{b_on_a}/Start', a['admin'], {})['success'],
                     'Cannot restart pending approval')
            qa.check(not code_on(b, a_on_b)['theyAcceptedMyEntry'], 'An old approval survived the peer restart')
            qa.check(qa.request(a['base'], f'/Plugins/Federation/Link/{b_on_a}/Code', a['admin'],
                                {'Code': code_on(b, a_on_b)['code']})['success'], 'Cannot verify current attempt')
            qa.check(not row_for(a, b).get('Linked') and not row_for(b, a).get('Linked'), 'Mixed approvals made a link')
            qa.check(qa.request(b['base'], f'/Plugins/Federation/Link/{a_on_b}/Code', b['admin'],
                                {'Code': code_on(a, b_on_a)['code']})['success'], 'Fresh reciprocal approval failed')
            print('LINKED PASS: cancelling one side required two approvals from the new pair of attempts', flush=True)
        else:
            if code_on(b, a_on_b)['codeSecondsLeft'] < 3:
                time.sleep(4)
            done = qa.request(a['base'], f'/Plugins/Federation/Link/{b_on_a}/Code', a['admin'], {'Code': code_on(b, a_on_b)['code']})
            qa.check(done['success'], 'The second code was refused')
        qa.wait_for(lambda: row_for(a, b).get('Linked') and row_for(b, a).get('Linked'), 'The link was not made on both servers', 20)
        print('LINKED PASS: early and wrong codes refused and counted; linked only after both codes', flush=True)

        if direct:
            stage = 'C and B already know one another'
            def only_direct():
                listings = titles(c)
                cache = json.loads((c['config'] / 'plugins/Jellyfin.Plugin.Federation/federation-cache.json').read_text())
                owners = [src['ServerId'] for entry in cache['Entries'] for src in entry['Sources'] if src['TimelineName'] == 'QA OwnB']
                return listings.get('QA OwnB') == direct_id and owners == [saved['Id']]
            # Let the post-link exchange complete, then sync both sides twice.
            time.sleep(3)
            for _ in range(2):
                titles(b)
                qa.check(only_direct(), 'A duplicated or replaced C’s own direct source')
            qa.check(not any(r.get('ViaLinkedServerId') for s in (b,c) for r in friends_of(s)), 'Borrowed a duplicate of a direct friend')
            qa.check([s['Url'] for s in friends_of(c)] == c_friends_before, 'Direct friend list changed')
            current = row_for(c, b)
            for field in ('Id', 'StreamingMode', 'ShareAllLibraries', 'SharedLibraryFolderIds', 'RemoteUserAccessRules', 'Enabled'):
                qa.check(current.get(field) == saved.get(field), f'Direct {field} changed')
            qa.check(not qa.request(c['base'], '/Plugins/Federation/Friends', c['admin'])['incoming'], 'Duplicate friend request')
            print('LINKED PASS: existing B–C friendship, settings, exact catalog source and item id preserved', flush=True)
            return

        stage = 'B uses C through A, with nothing done on C'
        through = qa.wait_for(lambda: [s for s in friends_of(b) if s.get('ViaLinkedServerId') == a_on_b], 'B did not get C through the link', 60)
        qa.check(len(through) == 1 and through[0]['Url'].rstrip('/') == c['host'], f'B got the wrong friends through the link: {[s["Url"] for s in through]}')
        qa.check(not through[0].get('HasIssuedApiKey'), 'A friend through the link must never be able to call B')
        qa.check([s['Url'] for s in friends_of(c)] == c_friends_before, 'C\'s friends changed')
        qa.check(not qa.request(c['base'], '/Plugins/Federation/Friends', c['admin'])['incoming'], 'C got a friend request')
        status, _, _ = no_redirect(a['base'], '/Plugins/Federation/Peer/Linked/Friends', {})
        qa.check(status == 401, f'A listed its friends to an anonymous caller (HTTP {status})')
        print('LINKED PASS: B uses C through A; C unchanged; A\'s friends list refused without the link key', flush=True)

        stage = 'C gets the linked native movie under A without adding B'
        linked_id = qa.wait_for(lambda: titles(c).get('QA OwnB'), 'C did not get B through its existing A library', 80)
        qa.check([s['Url'] for s in friends_of(c)] == c_friends_before, 'C was given another friend')
        qa.check(not qa.request(c['base'], '/Plugins/Federation/Friends', c['admin'])['incoming'], 'C got an invitation')
        print('LINKED PASS: C imports B through the A library without a new friend', flush=True)

        stage = 'C plays and seeks B through A without a second friendship'
        def open_linked():
            info = qa.request(c['base'], f'/Items/{linked_id}/PlaybackInfo?userId={c["viewer_id"]}', c['viewer'],
                {'UserId': c['viewer_id'], 'MaxStreamingBitrate': 120000000, 'EnableDirectPlay': True, 'EnableDirectStream': True,
                 'DeviceProfile': {'DirectPlayProfiles': [{'Type': 'Video', 'Container': 'mp4,mov', 'VideoCodec': 'h264', 'AudioCodec': 'aac'}]}})
            qa.check(b['host'] not in json.dumps(info), 'The linked origin address escaped to the player')
            source = info['MediaSources'][0]
            status, headers, _ = no_redirect(c['base'], f'/Videos/{linked_id}/stream.mp4?static=true&mediaSourceId={source["Id"]}', c['viewer'])
            url = headers.get('Location') or headers.get('location') or ''
            qa.check(status == 302 and url.startswith(a['host'] + '/Plugins/Federation/DirectStream/'), f'C did not play through A (HTTP {status})')
            return url[len(a['host']):]

        link_path = open_linked()
        def card(server):
            return next((s for s in qa.request(server['base'], '/Sessions', server['admin'])
                         if (s.get('DeviceId') or '').startswith('federation-viewer-') and s.get('NowPlayingItem')), None)

        # Merely negotiating a copy is not proof that the owner is streaming.
        not_opened = {'ItemId': linked_id, 'MediaSourceId': linked_id, 'PlaySessionId': 'qa-unopened', 'PlayMethod': 'DirectPlay'}
        qa.request(c['base'], '/Sessions/Playing', c['viewer'], not_opened, expected=204)
        time.sleep(2)
        qa.check(not card(a) and not card(b), 'A report without streamed bytes reached a linked owner')
        qa.request(c['base'], '/Sessions/Playing/Stopped', c['viewer'], not_opened, expected=204)
        original = (work / 'media-b' / 'QA OwnB (2026).mp4').read_bytes()
        for start in (0, 131072):
            status, _, data = no_redirect(a['base'], link_path, {'Range': f'bytes={start}-{start + 4095}'})
            qa.check(status == 206 and data == original[start:start + 4096], f'Wrong linked range at {start} (HTTP {status})')
        print('LINKED PASS: C plays and seeks the linked movie through A with exact bytes', flush=True)

        stage = 'C activity is shown only on the server that holds the selected file'
        qa.check(not card(a) and not card(b), 'Login or browsing announced a viewer')
        # A's dashboard preference must not suppress a card on the actual owner.
        qa.request(a['base'], '/Plugins/Federation/Settings/Viewers', a['admin'], {'ShowFriendsViewers': False})
        play = {'ItemId': linked_id, 'MediaSourceId': linked_id, 'PlaySessionId': 'qa-through', 'PlayMethod': 'DirectPlay'}
        qa.request(c['base'], '/Sessions/Playing', c['viewer'], play, expected=204)
        on_b = qa.wait_for(lambda: card(b), 'B did not show C watching its title', 10)
        qa.check(on_b['NowPlayingItem']['Name'] == 'QA OwnB' and not card(a), 'Wrong owner was notified of C playback')
        qa.request(c['base'], '/Sessions/Playing/Stopped', c['viewer'], play, expected=204)
        qa.wait_for(lambda: not card(b), 'C playback did not leave B', 10)
        for server in (a, b):
            log = qa.request(server['base'], '/System/ActivityLog/Entries?limit=100', server['admin'])['Items']
            qa.check(not any(' · via ' in e['Name'] for e in log), 'Remote login/logout appeared in activity')
        print('LINKED PASS: only B shows C live; no spurious login or logout', flush=True)

        # Proxy mode must work with an exact item grant, not a generic session.
        settings = qa.request(c['base'], '/Plugins/Federation/Configuration', c['admin'])
        settings['RemoteServers'][0]['StreamingMode'] = 'Proxy'
        qa.request(c['base'], '/Plugins/Federation/Configuration', c['admin'], settings)
        status, _, chunk = no_redirect(c['base'], f'/Videos/{linked_id}/stream.mp4?static=true&mediaSourceId={linked_id}',
                                       {'Authorization': c['viewer']['Authorization'], 'Range': 'bytes=32768-36863'})
        qa.check(status == 206 and chunk == original[32768:36864], f'Linked proxy range failed (HTTP {status})')
        print('LINKED PASS: C can also use Proxy for the exact linked original', flush=True)

        if os.getenv('FEDERATION_QA_RELINK') == '1':
            stage = 'linked credentials stay at the approved endpoint'
            candidate = dict(row_for(a, b), Url=b['host'] + '/changed')
            qa.request(a['base'], f'/Plugins/Federation/Servers/{b_on_a}', a['admin'], candidate, method='PUT', expected=409, raw=True)
            settings = qa.request(a['base'], '/Plugins/Federation/Configuration', a['admin'])
            settings['RemoteServers'] = [candidate if r['Id'] == b_on_a else r for r in settings['RemoteServers']]
            qa.request(a['base'], '/Plugins/Federation/Configuration', a['admin'], settings, expected=409, raw=True)
            qa.check(row_for(a, b)['Linked'], 'Changing endpoints lost the original link')
            print('LINKED PASS: both endpoint edit routes refused to transfer a live link', flush=True)
            stage = 'old URL after re-link'
            def proxy_path():
                info = qa.request(c['base'], f'/Items/{linked_id}/PlaybackInfo', c['viewer'])
                path = urlsplit(info['MediaSources'][0]['Path'])
                qa.check(path.path.endswith('/Plugins/Federation/Stream') and 'linkedRevision=' in path.query, 'Proxy path not pinned to a linked revision')
                return path.path + '?' + path.query
            old_proxy = proxy_path()
            probe = {'Range': 'bytes=8192-12287'}
            status, _, data = no_redirect(c['base'], old_proxy, probe)
            qa.check(status == 206 and data == original[8192:12288], 'Signed proxy did not serve the selected bytes')
            qa.request(b['base'], f'/Plugins/Federation/Link/{a_on_b}', b['admin'], method='DELETE')
            qa.check(no_redirect(a['base'], link_path, {'Range': 'bytes=0-15'})[0] == 403, 'Old grant survived unlink')
            for server, row in ((a, b_on_a), (b, a_on_b)):
                qa.check(qa.request(server['base'], f'/Plugins/Federation/Link/{row}/Start', server['admin'], {})['success'], 'Cannot restart link')
            for src, row, other, other_row in ((b, a_on_b, a, b_on_a), (a, b_on_a, b, a_on_b)):
                qa.check(qa.request(src['base'], f'/Plugins/Federation/Link/{row}/Code', src['admin'], {'Code': code_on(other, other_row)['code']})['success'], 'Cannot re-link')
            qa.wait_for(lambda: [r for r in friends_of(b) if r.get('ViaLinkedServerId') == a_on_b], 'Lent friend did not return')
            qa.check(no_redirect(a['base'], link_path, {'Range': 'bytes=0-15'})[0] == 403, 'Old playback grant revived after relinking')
            # Remove every in-memory token. A new grant for A's unchanged
            # catalog id must not let an old signed range switch to a new link.
            qa.run(['podman', 'restart', '-t', '3', c['name']])
            c['base'] = 'http://' + qa.run(['podman', 'port', c['name'], '8096/tcp'])
            # System/Info/Public is also served by Jellyfin's temporary startup
            # listener. Wait for the real plugin before testing denial.
            stage = 'signed proxy after receiver restart'
            qa.wait_for(lambda: row_for(c, a), 'C plugin did not restart')
            qa.check(no_redirect(c['base'], old_proxy, probe)[0] in (403, 404), 'Cold-cache seek revived the old proxy URL')
            def renewed():
                if titles(c).get('QA OwnB') != linked_id: return False
                new = proxy_path()
                if new == old_proxy: return False
                status, _, data = no_redirect(c['base'], new, probe)
                return status == 206 and data == original[8192:12288]
            qa.wait_for(renewed, 'A fresh sync did not restore the new linked revision', 90)
            qa.check(no_redirect(c['base'], old_proxy, probe)[0] in (403, 404), 'Old signed range worked after a fresh sync')
            print('LINKED PASS: retired Direct and Proxy URLs stay revoked across re-link, cold cache and resync; a new path plays', flush=True)
            return

        stage = 'B plays C directly'
        def b_movies():
            qa.request(b['base'], '/Plugins/Federation/Refresh', b['admin'], {})
            items = qa.request(b['base'], '/Items?Recursive=true&IncludeItemTypes=Movie', b['viewer'])['Items']
            return items or None
        def b_titles():
            return sorted(m['Name'] for m in (b_movies() or []) if m['Name'] != 'QA OwnB')
        movie = qa.wait_for(lambda: next((m for m in (b_movies() or []) if m['Name'] == 'QA Linked'), None), 'C\'s movie did not appear on B', 120)
        body = {'UserId': b['viewer_id'], 'MaxStreamingBitrate': 120000000, 'EnableDirectPlay': True, 'EnableDirectStream': True, 'EnableTranscoding': True,
                'DeviceProfile': {'MaxStreamingBitrate': 120000000,
                    'DirectPlayProfiles': [{'Type':'Video','Container':'mp4,mov','VideoCodec':'h264','AudioCodec':'aac'}],
                    'TranscodingProfiles': [], 'SubtitleProfiles': [], 'CodecProfiles': [], 'ContainerProfiles': []}}
        source = qa.request(b['base'], f'/Items/{movie["Id"]}/PlaybackInfo?userId={b["viewer_id"]}', b['viewer'], body)['MediaSources'][0]
        status, headers, _ = no_redirect(b['base'], f'/Videos/{movie["Id"]}/stream.mp4?static=true&mediaSourceId={source["Id"]}', b['viewer'])
        target = headers.get('Location') or headers.get('location') or ''
        qa.check(status == 302 and target.startswith(c['host'] + '/Plugins/Federation/DirectStream/'), f'The stream was not sent to C (HTTP {status}, {target[:60]})')
        got, head = qa.request(c['base'] + target[len(c['host']):], '', {'Range': 'bytes=0-65535'}, expected=206, raw=True)
        qa.check(head[4:8] == b'ftyp', 'C did not send the MP4 file')
        print('LINKED PASS: B\'s viewer plays C\'s movie; the stream goes straight to C', flush=True)

        stage = 'only C sees the borrowed-friend playback, without a borrowed identity'
        borrowed = {'ItemId': movie['Id'], 'MediaSourceId': source['Id'], 'PlaySessionId': 'qa-borrowed', 'PlayMethod': 'DirectPlay'}
        qa.request(b['base'], '/Sessions/Playing', b['viewer'], borrowed, expected=204)
        on_c = qa.wait_for(lambda: card(c), 'The native owner did not see the borrowed play', 12)
        qa.check(on_c['NowPlayingItem']['Name'] == 'QA Linked' and not card(a), 'Borrowed play was announced to the wrong server')
        qa.check('qa-viewer' not in (on_c.get('UserName') or '') and 'Sandbox' not in (on_c.get('DeviceName') or ''), 'A borrowed identity leaked')
        second_login = qa.request(b['base'], '/Users/AuthenticateByName',
            {'Authorization':'MediaBrowser Client="Federation linked QA", Device="Second player", DeviceId="linked-second", Version="1"'},
            {'Username':'qa-viewer','Pw':''})
        second = {'Authorization':'MediaBrowser Token="' + second_login['AccessToken'] + '"'}
        concurrent = {**borrowed, 'PlaySessionId':'qa-borrowed-second'}
        qa.request(b['base'], '/Sessions/Playing', second, concurrent, expected=204)
        time.sleep(1)
        qa.request(b['base'], '/Sessions/Playing/Stopped', b['viewer'], borrowed, expected=204)
        qa.request(b['base'], '/Sessions/Playing/Progress', second, {**concurrent, 'IsPaused':True}, expected=204)
        time.sleep(2)
        qa.check((card(c) or {}).get('Id') == on_c['Id'] and not card(a), 'First stop ended the overlapping play')
        qa.request(b['base'], '/Sessions/Playing/Stopped', second, concurrent, expected=204)
        qa.wait_for(lambda: not card(c), 'Borrowed play did not leave the owner', 12)
        print('LINKED PASS: only C shows anonymous playback until the last overlapping player stops', flush=True)

        stage = 'link direction: B stops showing A\'s own titles; friends used through the link stay'
        own_library = next(l['ItemId'] for l in qa.request(a['base'], '/Library/VirtualFolders', a['admin']) if l['Name'] == 'QA Native')
        settings = qa.request(b['base'], '/Plugins/Federation/Configuration', b['admin'])
        if not any(src.get('ServerId') == a_on_b for m in settings.get('LibraryMappings') or [] for src in m.get('RemoteLibrarySources') or []):
            target = next((m for m in settings.get('LibraryMappings') or [] if m.get('MediaType') == 'Movie'), None)
            if target is None:
                target = {'LocalLibraryName':'Movies','MediaType':'Movie','Enabled':True,'AutoProvision':True,'RemoteServerIds':[],'RemoteLibrarySources':[]}
                settings.setdefault('LibraryMappings', []).append(target)
            target.setdefault('RemoteServerIds', []).append(a_on_b)
            target.setdefault('RemoteLibrarySources', []).append({'ServerId':a_on_b,'RemoteLibraryId':own_library,'RemoteLibraryName':'QA Native'})
            qa.request(b['base'], '/Plugins/Federation/Configuration', b['admin'], settings)
            qa.request(b['base'], '/Plugins/Federation/ProvisionLibraries', b['admin'], {})
        qa.wait_for(lambda: b_titles() == ['QA Linked', 'QA OwnA'] or None, 'B did not show A\'s own title beside C\'s', 120)
        both = code_on(b, a_on_b)
        qa.check(both['direction'] == 0 and both['receivesHere'] and both['sendsThere'], f'A new link is not both ways: {both}')
        refused = qa.request(b['base'], f'/Plugins/Federation/Link/{a_on_b}/Direction', b['admin'], {'Direction': 7})
        qa.check(not refused['success'], 'An unknown direction was accepted')
        changed = qa.request(b['base'], f'/Plugins/Federation/Link/{a_on_b}/Direction', b['admin'], {'Direction': 1})
        qa.check(changed['success'], f'B could not set the direction: {changed}')
        qa.wait_for(lambda: b_titles() == ['QA Linked'] or None, 'A\'s own title stayed on B, or C\'s title went with it', 120)
        on_a = code_on(a, b_on_a)
        qa.check(on_a['direction'] == 2 and on_a['receivesHere'] and not on_a['sendsThere'], f'A does not show the same direction from its side: {on_a}')
        qa.check([s for s in friends_of(b) if s.get('ViaLinkedServerId') == a_on_b], 'The friend used through the link was dropped with the titles')
        status, _, _ = no_redirect(a['base'], '/Plugins/Federation/Peer/Linked/Direction', {})
        qa.check(status in (401, 405), f'The peer direction route answered an anonymous caller (HTTP {status})')
        # Either server's admin can change it: A sets it back.
        back = qa.request(a['base'], f'/Plugins/Federation/Link/{b_on_a}/Direction', a['admin'], {'Direction': 0})
        qa.check(back['success'], f'A could not set the direction back: {back}')
        qa.wait_for(lambda: b_titles() == ['QA Linked', 'QA OwnA'] or None, 'A\'s own title did not come back on B', 120)
        qa.check(code_on(b, a_on_b)['direction'] == 0, 'B did not learn that A set the link back to both ways')
        print('LINKED PASS: direction set on B hides A\'s own title there (C\'s stays), A shows it from its side, A sets it back and the title returns', flush=True)

        stage = 'a linked server\'s title is never converted on the other server'
        # A's own title on B. A player that cannot take it as stored must not make
        # B pull the file across and convert it: B refuses and names the format.
        own = next(m for m in b_movies() if m['Name'] == 'QA OwnA')
        def offer(profile, bitrate):
            info = qa.request(b['base'], f'/Items/{own["Id"]}/PlaybackInfo?userId={b["viewer_id"]}', b['viewer'],
                {'UserId': b['viewer_id'], 'MaxStreamingBitrate': bitrate, 'EnableDirectPlay': False, 'EnableDirectStream': False, 'EnableTranscoding': True,
                 'AllowVideoStreamCopy': False, 'AllowAudioStreamCopy': False, 'DeviceProfile': {'MaxStreamingBitrate': bitrate, **profile, 'SubtitleProfiles': [], 'CodecProfiles': [], 'ContainerProfiles': []}})
            return info['MediaSources'][0].get('TranscodingUrl') or ''
        hls = lambda video, audio: [{'Container':'ts','Type':'Video','VideoCodec':video,'AudioCodec':audio,'Protocol':'hls','Context':'Streaming','MinSegments':1}]
        b_logs = lambda: sorted((b['config'] / 'log').glob('FFmpeg.*.log'))
        # A may convert its own file for B's viewer and send it straight to the
        # player; that is not "through B". Here A converts nothing for friends.
        qa.check(qa.request(a['base'], f'/Plugins/Federation/Friends/{b_on_a}/RemoteTranscode', a['admin'], {'Allow': False})['success'], 'A could not stop converting for B')
        before = b_logs()
        # The player's quality setting is far below the file: only a conversion could meet it.
        url = offer({'DirectPlayProfiles': [], 'TranscodingProfiles': hls('h264', 'aac')}, 400000)
        qa.check(url, 'B offered no conversion address to refuse')
        def refused():
            status, _, answer = no_redirect(b['base'], url, {})
            return (status, answer) if status == 409 else None
        status, answer = qa.wait_for(refused, 'B did not refuse to convert a linked server\'s title', 40)
        answer = json.loads(answer or b'{}') if status == 409 else {}
        qa.check(status == 409 and answer.get('error') == 'linked-server-no-conversion', f'B did not refuse to convert a linked server\'s title (HTTP {status})')
        qa.check('linked server' in answer.get('message', '') and 'H.264' in answer['message'], f'The refusal does not explain itself: {answer.get("message")}')
        qa.check(b_logs() == before, 'B started ffmpeg for a linked server\'s title')
        print('LINKED PASS: B refuses to convert A\'s title and says why: ' + answer['message'], flush=True)

        stage = 'removing C on A removes it from B; unlinking clears both'
        refused = qa.request(b['base'], f'/Plugins/Federation/Servers/{through[0]["Id"]}', b['admin'], method='DELETE', expected=409)
        qa.check('linked server' in str(refused), 'B could remove a friend that comes from A')
        def rejected():
            status, _, _ = no_redirect(a['base'], link_path, {'Range': 'bytes=0-15'})
            qa.check(status == 403, f'A stale linked stream was not rejected (HTTP {status})')
        share(a, c, False)
        rejected()
        share(a, c, True)
        share(b, a, False)
        rejected()
        share(b, a, True)
        qa.request(a['base'], f'/Plugins/Federation/Servers/{c_on_a["Id"]}', a['admin'], method='DELETE')
        rejected()
        print('LINKED PASS: either sharing revocation and unfriending reject the previous player URL', flush=True)
        qa.wait_for(lambda: not [s for s in friends_of(b) if s.get('ViaLinkedServerId')], 'C stayed on B after A removed it', 30)
        unlinked = qa.request(b['base'], f'/Plugins/Federation/Link/{a_on_b}', b['admin'], method='DELETE')
        qa.check(unlinked['success'], f'Unlink failed: {unlinked}')
        qa.wait_for(lambda: not row_for(a, b).get('Linked') and not row_for(b, a).get('Linked'), 'The link stayed on one side', 20)
        qa.check(row_for(a, b) and row_for(b, a), 'Unlinking removed the friendship itself')
        print('LINKED PASS: C removed on A leaves B; unlink clears both sides and keeps the friendship', flush=True)
    except Exception as e:
        detail = str(e) if isinstance(e, (RuntimeError, KeyError, StopIteration)) else f'{type(e).__name__}: {e}'
        raise RuntimeError(f'{stage}: {detail}. Private fixture retained at {work}; do not publish logs.') from None
    finally:
        for name in reversed(created):
            subprocess.run(['podman','stop','-t','2',name], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            subprocess.run(['podman','rm',name], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        subprocess.run(['podman','network','rm',network], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    print('LINKED: isolated containers cleaned up; production untouched', flush=True)


if __name__ == '__main__':
    smoke()
