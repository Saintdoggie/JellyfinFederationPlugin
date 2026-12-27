#!/usr/bin/env python3
"""Lead-only, disposable three-Jellyfin check; use a preloaded image and Release build.

Each friend has the same theatrical feature plus a different named cut. All
four files are copies of ONE synthetic clip, with identical runtimes and IMDb
IDs. Check the receiver's authenticated viewer listing and a second refresh.
"""
from pathlib import Path
import secrets
import shutil
import subprocess
import tempfile

import federation_metadata_smoke as qa


IMDB = 'tt9912345'


def cards(rows):
    expected = {'theatrical': 2, 'extended': 1, 'workprint': 1}
    if len(rows) != len(expected):
        return None
    observed = {}
    for row in rows:
        cuts = [cut for cut in expected if cut in row['Name'].casefold()]
        if len(cuts) != 1 or cuts[0] in observed:
            return None
        cut = cuts[0]
        sources = row.get('MediaSources') or []
        if len(sources) != expected[cut] or len({s['Id'] for s in sources}) != len(sources):
            return None
        if any(cut not in s.get('Name', '').casefold() for s in sources):
            return None
        observed[cut] = (row['Id'], sorted(s['Id'] for s in sources))
    return observed if len({r['Id'] for r in rows}) == len(expected) else None


def smoke(work):
    suffix = secrets.token_hex(6)
    network = 'fed-editions-' + suffix
    names = [f'fed-editions-{role}-{suffix}' for role in ('one', 'two', 'receiver')]
    clip = work / 'clip.mkv'
    qa.run(['podman', 'run', '--pull=never', '--rm', '--network=none', '--security-opt', 'label=disable',
            '-v', f'{work}:{work}', '--entrypoint', '/usr/lib/jellyfin-ffmpeg/ffmpeg', qa.JELLYFIN_IMAGE,
            '-v', 'error', '-f', 'lavfi', '-i', 'testsrc2=size=480x270:rate=24', '-f', 'lavfi', '-i',
            'sine=frequency=440:sample_rate=48000', '-t', '60', '-c:v', 'libx264', '-preset', 'veryfast', '-c:a', 'aac', clip])
    created = []
    qa.run(['podman', 'network', 'create', network])
    try:
        servers = []
        for name, other in zip(names, ('Extended', 'Workprint', None)):
            media = work / ('media-' + name)
            media.mkdir()
            if other:
                for label in ('Theatrical', other):
                    shutil.copy(clip, media / f'QA Editions {label} (2026) [imdbid-{IMDB}].mkv')
            config = work / name
            plugin = config / 'plugins/Federation'
            plugin.mkdir(parents=True)
            shutil.copy(qa.REPO / 'bin/Release/net10.0/Jellyfin.Plugin.Federation.dll', plugin)
            container = qa.run(['podman', 'run', '--pull=never', '-d', '--name', name, '--network', network, '--security-opt', 'label=disable', '-e', 'FEDERATION_PLAYERS_REACH_PRIVATE=1',
                '-p', '127.0.0.1::8096', '-v', f'{config}:/config', '-v', f'{media}:/media:ro', qa.JELLYFIN_IMAGE])
            created.append(container)
            base = 'http://' + qa.run(['podman', 'port', name, '8096/tcp'])
            qa.wait_for(lambda: qa.request(base, '/Startup/User'), 'Jellyfin did not start')
            qa.request(base, '/Startup/Configuration', data={'UICulture':'en-US','MetadataCountryCode':'US','PreferredMetadataLanguage':'en'}, expected=204)
            password = secrets.token_urlsafe(32)
            qa.request(base, '/Startup/User', data={'Name':'qa-admin','Password':password}, expected=204)
            qa.request(base, '/Startup/RemoteAccess', data={'EnableRemoteAccess':True,'EnableAutomaticPortMapping':False}, expected=204)
            qa.request(base, '/Startup/Complete', data={}, expected=204)
            auth_header = {'Authorization':'MediaBrowser Client="Federation editions QA", Device="Sandbox", DeviceId="editions-qa", Version="1"'}
            auth = qa.request(base, '/Users/AuthenticateByName', auth_header, {'Username':'qa-admin','Pw':password})
            admin = {'Authorization':'MediaBrowser Token="'+auth['AccessToken']+'"'}
            qa.request(base, '/Users/New', admin, {'Name':'qa-viewer'})
            viewer = qa.request(base, '/Users/AuthenticateByName', auth_header, {'Username':'qa-viewer','Pw':''})
            settings = qa.request(base, '/Plugins/Federation/Configuration', admin)
            settings['ServerUrl'] = f'http://{name}:8096'
            settings['InternalServerUrl'] = 'http://127.0.0.1:8096'
            qa.request(base, '/Plugins/Federation/Configuration', admin, settings)
            servers.append({'name': name, 'base': base, 'admin': admin, 'config': config, 'host': f'http://{name}:8096',
                            'viewer': {'Authorization':'MediaBrowser Token="'+viewer['AccessToken']+'"'}, 'viewer_id': viewer['User']['Id']})
        friends, receiver = servers[:2], servers[2]
        base, admin, viewer = receiver['base'], receiver['admin'], receiver['viewer']

        def movies(url, headers):
            return qa.request(url, '/Items?Recursive=true&IncludeItemTypes=Movie&Fields=MediaSources,ProviderIds', headers)['Items']
        for friend in friends:
            qa.request(friend['base'], '/Library/VirtualFolders?name=QA%20Native&collectionType=movies&refreshLibrary=true', friend['admin'],
                {'LibraryOptions':{'PathInfos':[{'Path':'/media'}],'EnableRealtimeMonitor':False,'EnableInternetProviders':False}}, expected=204)
        for friend in friends:
            def scanned():
                rows = movies(friend['base'], friend['admin'])
                return len(rows) == 2 and all((r.get('ProviderIds') or {}).get('Imdb') == IMDB for r in rows)
            qa.wait_for(scanned, 'Two distinct native editions with the same provider ID did not scan')

        stage = 'friendship with both friends, one library from the two of them'
        sources = []
        for friend in friends:
            qa.check(qa.request(base, '/Plugins/Federation/Friends/Send', admin, {'Url': friend['host']})['success'], 'Friend request failed')
            pending = qa.request(friend['base'], '/Plugins/Federation/Friends', friend['admin'])['incoming'][0]['Id']
            qa.check(qa.request(friend['base'], f'/Plugins/Federation/Friends/{pending}/Accept', friend['admin'], {})['success'], 'Friend accept failed')
            theirs = qa.request(friend['base'], '/Plugins/Federation/Configuration', friend['admin'])['RemoteServers'][0]['Id']
            qa.check(qa.request(friend['base'], f'/Plugins/Federation/Friends/{theirs}/Sharing', friend['admin'], {'ShareAll':True})['success'], 'Sharing failed')
            friend['library'] = next(l['ItemId'] for l in qa.request(friend['base'], '/Library/VirtualFolders', friend['admin']) if l['Name'] == 'QA Native')
        settings = qa.request(base, '/Plugins/Federation/Configuration', admin)
        qa.check(len(settings['RemoteServers']) == 2, 'The receiver does not have two friends')
        for remote in settings['RemoteServers']:
            friend = next(f for f in friends if f['host'] in (remote.get('Url') or '') or f['name'] in (remote.get('Url') or ''))
            friend['id'] = remote['Id']
            remote['WanCapMode'] = 'Off'
            remote['StreamingMode'] = 'Direct'
            sources.append({'ServerId': remote['Id'], 'RemoteLibraryId': friend['library']})
        settings['LibraryMappings'] = [{'LocalLibraryName':'QA Federated','MediaType':'Movie','Enabled':True,'AutoProvision':True,
            'RemoteLibrarySources': sources}]
        settings['SmartSourceSelection'] = True
        settings['EnableDedup'] = True
        settings['DedupProviderIds'] = ['imdb']
        qa.request(base, '/Plugins/Federation/Configuration', admin, settings)
        qa.request(base, '/Plugins/Federation/ProvisionLibraries', admin, {})

        def refresh():
            qa.request(base, '/Plugins/Federation/Refresh', admin, {})
            return cards(movies(base, viewer))

        first = qa.wait_for(refresh, 'Expected three edition cards and two exact theatrical versions')
        second = qa.wait_for(refresh, 'Edition listing unavailable after second refresh')
        qa.check(first == second, 'A card or a version changed identity on refresh')
        links = qa.request(base, '/Plugins/Federation/Editions/' + first['theatrical'][0], viewer)
        qa.check({row['id'] for row in links} == {first['extended'][0], first['workprint'][0]},
                 'Edition links did not point at the two other local cuts')
        qa.check(all(set(row) == {'label', 'minutes', 'id'} for row in links), 'Unexpected fields in edition links')
        print('EDITIONS PASS: two theatrical copies, distinct extended and workprint cards; stable selectors')
    finally:
        for container in reversed(created):
            subprocess.run(['podman', 'rm', '-f', container], stdout=subprocess.DEVNULL, check=False)
        qa.run(['podman', 'network', 'rm', network])


if __name__ == '__main__':
    with tempfile.TemporaryDirectory(prefix='federation-editions-qa-') as directory:
        smoke(Path(directory))
