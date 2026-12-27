#!/usr/bin/env python3
"""Disposable stock Jellyfin + Federation receiver, using generated local movies and TV."""
import os
import json
from pathlib import Path
import secrets
import shutil
import subprocess
import tempfile
import urllib.parse
import federation_metadata_smoke as qa


def smoke():
    work = Path(tempfile.mkdtemp(prefix='federation-flex-qa-'))
    os.chmod(work, 0o700)
    suffix = secrets.token_hex(5)
    network = 'fed-flex-' + suffix
    names = ['fed-flex-source-' + suffix, 'fed-flex-receiver-' + suffix]
    created = []
    stage = 'setup'
    try:
        media = work / 'media'; media.mkdir()
        movie = media / 'Movies/QA Flex (2026).mkv'
        movie.parent.mkdir()
        qa.FFMPEG_PREFIX = ['podman', 'run', '--rm', '--security-opt', 'label=disable', '-v', f'{work}:{work}',
                            '--entrypoint', '/usr/lib/jellyfin-ffmpeg/ffmpeg', qa.JELLYFIN_IMAGE]
        qa.run(['ffmpeg', '-v', 'error', '-f', 'lavfi', '-i', 'testsrc2=size=320x180:rate=24', '-t', '4', '-c:v', 'libx264', '-y', movie])
        payload = movie.read_bytes()
        series_dir = media / 'Shows/QA Series'
        originals = {}

        def add_episode(season, number):
            episode = series_dir / f'Season {season:02d}/QA Series - S{season:02d}E{number:02d}.mkv'
            episode.parent.mkdir(parents=True, exist_ok=True)
            # Distinct pictures and tones make a wrong episode detectable even
            # when different seasons contain the same episode number.
            n = len(originals)
            qa.run(['ffmpeg', '-v', 'error', '-f', 'lavfi', '-i', f'testsrc2=size={240+n*16}x160:rate=20',
                    '-f', 'lavfi', '-i', f'sine=frequency={440+n*110}:sample_rate=48000', '-t', '3',
                    '-c:v', 'libx264', '-c:a', 'aac', '-metadata:s:a:0', 'language=eng', '-y', episode])
            data = episode.read_bytes()
            qa.check(len(data) > 8704 and all(data[8192:8704] != other[8192:8704] for other in [payload, *originals.values()]),
                     'Fixture needs distinct episode seek bytes')
            originals[season, number] = data

        for coordinate in ((0, 1), (1, 1), (1, 2), (2, 1)):
            add_episode(*coordinate)
        poster = series_dir / 'poster.jpg'
        qa.run(['ffmpeg','-v','error','-f','lavfi','-i','color=c=blue:s=200x300','-frames:v','1','-y',poster])
        qa.run(['podman', 'network', 'create', network])
        servers = []
        for number, name in enumerate(names):
            config = work / name; config.mkdir()
            if number == 1:
                plugin = config / 'plugins/Federation'; plugin.mkdir(parents=True)
                shutil.copy(qa.REPO / 'bin/Release/net10.0/Jellyfin.Plugin.Federation.dll', plugin)
            created.append(name)
            mounts = ['-v', f'{media}:/media:ro'] if number == 0 else []
            qa.run(['podman', 'run', '-d', '--name', name, '--network', network, '--security-opt', 'label=disable',
                    '-p', '127.0.0.1::8096', '-v', f'{config}:/config', *mounts, qa.JELLYFIN_IMAGE])
            base = 'http://' + qa.run(['podman', 'port', name, '8096/tcp'])
            qa.wait_for(lambda: qa.request(base, '/Startup/User'), 'Jellyfin did not start')
            qa.request(base, '/Startup/Configuration', data={'UICulture':'en-US','MetadataCountryCode':'US','PreferredMetadataLanguage':'en'}, expected=204)
            password = secrets.token_urlsafe(32)
            qa.request(base, '/Startup/User', data={'Name':'qa-admin','Password':password}, expected=204)
            qa.request(base, '/Startup/RemoteAccess', data={'EnableRemoteAccess':True,'EnableAutomaticPortMapping':False}, expected=204)
            qa.request(base, '/Startup/Complete', data={}, expected=204)
            auth_header = {'Authorization':'MediaBrowser Client="Federation Flex QA", Device="Sandbox", DeviceId="flex-qa", Version="1"'}
            auth = qa.request(base, '/Users/AuthenticateByName', auth_header, {'Username':'qa-admin','Pw':password})
            admin = {'Authorization':'MediaBrowser Token="'+auth['AccessToken']+'"'}
            qa.request(base, '/Users/New', admin, {'Name':'qa-viewer'})
            viewer = qa.request(base, '/Users/AuthenticateByName', auth_header, {'Username':'qa-viewer','Pw':''})
            qa.check(not viewer['User']['Policy']['IsAdministrator'], 'Viewer is elevated')
            servers.append((base, admin, {'Authorization':'MediaBrowser Token="'+viewer['AccessToken']+'"'}, viewer['User']['Id']))
        source, receiver = servers
        source_base, source_admin, source_viewer, source_user_id = source
        base, admin, viewer, viewer_id = receiver
        qa.request(source_base, '/Library/VirtualFolders?name=QA%20Native&collectionType=movies&refreshLibrary=true', source_admin,
                   {'LibraryOptions':{'PathInfos':[{'Path':'/media/Movies'}],'EnableRealtimeMonitor':False,'EnableInternetProviders':False}}, expected=204)
        def movies(url, headers):
            return qa.request(url, '/Items?Recursive=true&IncludeItemTypes=Movie&Fields=MediaSources,MediaStreams', headers)['Items']
        native = qa.wait_for(lambda: movies(source_base, source_viewer), 'Source did not scan media')[0]
        qa.request(source_base, '/Library/VirtualFolders?name=QA%20TV&collectionType=tvshows&refreshLibrary=true', source_admin,
                   {'LibraryOptions':{'PathInfos':[{'Path':'/media/Shows'}],'EnableRealtimeMonitor':False,'EnableInternetProviders':False}}, expected=204)
        def scanned():
            nonlocal attempts
            rows = qa.request(source_base, '/Items?Recursive=true&IncludeItemTypes=Episode&Fields=MediaStreams', source_viewer)['Items']
            if (len(rows) == len(originals) and {(r.get('ParentIndexNumber'), r.get('IndexNumber')) for r in rows} == set(originals)
                    and all({'Audio', 'Video'} <= {s['Type'] for s in r.get('MediaStreams', [])} for r in rows)):
                return rows
            attempts += 1
            if attempts in (4, 16, 35):
                qa.request(source_base, '/Library/Refresh', source_admin, method='POST', expected=204)
        attempts = 0
        qa.wait_for(scanned, 'TV scan failed')
        stage = 'login'
        ip = qa.run(['podman','inspect','--format','{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}',names[0]])
        body = {'Url':f'http://{ip}:8096','Username':'qa-viewer','Password':'','OwnerAllowsFederation':True}
        path = '/Plugins/Federation/JellyfinAccounts'
        qa.request(base,path,viewer,body,expected=403,raw=True)
        qa.request(base,path,admin,{**body,'OwnerAllowsFederation':False},expected=400)
        qa.request(base,path,admin,{**body,'Password':secrets.token_urlsafe(16)},expected=400)
        # Verify the same normal login flow also works with a non-empty password.
        protected_password = secrets.token_urlsafe(32)
        qa.request(source_base, '/Users/New', source_admin, {'Name':'qa-protected','Password':protected_password})
        protected = qa.request(base,path,admin,{**body,'Username':'qa-protected','Password':protected_password})
        qa.request(base, '/Plugins/Federation/Servers/' + protected['server']['Id'], admin, method='DELETE')
        result = qa.request(base,path,admin,body)
        friend = result['server']['Id']
        qa.check(result['server']['Kind']==3 and result['server']['HasApiKey'] and not result['server']['HasIssuedApiKey'], 'Wrong server type or credential state')
        qa.check('ApiKey' not in result['server'], 'Credential exposed')
        qa.check(result['server']['Url']=='' and result['server']['UserId']=='' and result['server']['Name'].startswith('Flex '), 'Private identity was returned')
        qa.check(qa.request(base, '/Plugins/Federation/TestServer', admin, {'Id':friend})['success'], 'Saved-ID health test failed')
        saved = qa.request(base, '/Plugins/Federation/Servers', admin)
        qa.check(ip not in json.dumps(saved), 'Source address exposed in management list')
        qa.check(not any(ip in file.read_text(errors='replace') for file in (work / names[1] / 'plugins/configurations').glob('*.xml')), 'Source address persisted in plaintext config')
        stage = 'catalog'
        libraries = qa.request(base, '/Plugins/Federation/GetRemoteLibraries', admin)['servers']
        library = next(lib for s in libraries if s['serverId']==friend for lib in s['libraries'] if lib['name']=='QA Native')
        tv = next(lib for s in libraries if s['serverId']==friend for lib in s['libraries'] if lib['name']=='QA TV')
        native_show = qa.request(source_base, '/Items?Recursive=true&IncludeItemTypes=Series', source_viewer)['Items'][0]
        qa.check(native_show.get('ImageTags', {}).get('Primary'), 'Fixture needs an actual show poster')
        batch = qa.request(base, f'/Plugins/Federation/Browse/{friend}/Images', admin, {'ItemIds':[native_show['Id']]})
        qa.check(len(batch)==1 and not batch[0].get('dataUrl') and not batch[0].get('local'), 'Admin grid fetched unmirrored Flex art')
        settings = qa.request(base,'/Plugins/Federation/Configuration',admin)
        settings['LibraryMappings'] = [{'LocalLibraryName':'QA Flex','MediaType':'Movie','Enabled':True,'AutoProvision':True,
            'RemoteLibrarySources':[{'ServerId':friend,'RemoteLibraryId':library['id']}]},
            {'LocalLibraryName':'QA Series','MediaType':'Series','Enabled':True,'AutoProvision':True,
            'RemoteLibrarySources':[{'ServerId':friend,'RemoteLibraryId':tv['id']}]}]
        qa.request(base,'/Plugins/Federation/Configuration',admin,settings)
        qa.request(base,'/Plugins/Federation/ProvisionLibraries',admin,{})

        def refresh(all_mappings=False):
            # A startup task can take the lock just after a status read. A
            # skipped trigger is not proof of a completed manual import.
            def attempt():
                if qa.request(base, '/Plugins/Federation/Sync/Status', admin)['running']:
                    return None
                if all_mappings:
                    result = qa.request(base, '/Plugins/Federation/Refresh', admin, {})
                else:
                    result = qa.request(base, '/Plugins/Federation/RefreshServer', admin, {'ServerId':friend})
                return None if result['Success'] and result['Message'] == 'A sync is already in progress; skipped' else result

            result = qa.wait_for(attempt, 'No explicit Flex refresh completed')
            qa.check(result['Success'] and result['FailedSources'] == 0 and result['ItemCount'] == 2 + len({s for s, _ in originals}) + len(originals),
                     'Explicit refresh failed or counted the wrong number of items')

        refresh(all_mappings=True)

        def refreshed():
            # A startup sync may already own the lock. A movie row alone is
            # visible before artwork and series have finished persisting.
            status = qa.request(base, '/Plugins/Federation/Sync/Status', admin)
            states = [r['state'] for r in status['libraries'] if r['serverId'] == friend]
            if status['running'] or states != ['done', 'done']:
                return None
            return qa.request(base, '/Plugins/Federation/BrowseLocalItems?type=Movie&incoming=true&startIndex=0&limit=1', admin)['items']
        imported = qa.wait_for(refreshed,'Flex catalog did not import')[0]
        imported = {'Id':imported['id']}
        stage = 'incoming catalog and poster'
        page = qa.request(base, '/Plugins/Federation/BrowseLocalItems?type=Movie&incoming=true&startIndex=0&limit=1', admin)
        qa.check(len(page['items']) == 1 and page['items'][0]['id'] == imported['Id'], 'Incoming hide picker did not list the Flex film')
        qa.request(base, '/Plugins/Federation/BrowseLocalItems?incoming=true', viewer, expected=403, raw=True)
        qa.check(not qa.request(base, '/Plugins/Federation/BrowseLocalItems?type=Movie', admin)['items'], 'Incoming item leaked into outgoing sharing')
        # Stock Jellyfin can supply a landscape video frame as Primary. It is not a poster.
        _, cover = qa.request(base, f'/Items/{imported["Id"]}/Images/Primary', viewer, raw=True)
        qa.check(cover == (qa.REPO / 'Web/cover-unavailable.png').read_bytes(), 'Missing art did not use the neutral local cover')
        for sort in ('SortName','DateCreated','CommunityRating','Random'):
            for order in ('Ascending', 'Descending'):
                grid = qa.request(base, f'/Items?Recursive=true&IncludeItemTypes=Movie,Series&SortBy={sort}&SortOrder={order}&Limit=1', viewer)
                qa.check(grid['TotalRecordCount']==1 and len(grid['Items'])==1 and grid['Items'][0]['Type']=='Series',
                         'Expected only the postered show before paging: '+sort+' '+order)
        print('FLEX PASS: placeholder hidden, real cover kept before four sorts both ways, still manageable by admin',flush=True)

        viewer_paths = {}

        def watch_tv():
            shows = qa.request(base, '/Items?Recursive=true&IncludeItemTypes=Series', viewer)['Items']
            qa.check(len(shows) == 1, 'Expected exactly one imported show')
            show_id = shows[0]['Id']
            _, image = qa.request(base, f'/Items/{show_id}/Images/Primary', viewer, raw=True)
            qa.check(image and image != (qa.REPO / 'Web/cover-unavailable.png').read_bytes(), 'Show poster missing')
            seasons = qa.request(base, f'/Shows/{show_id}/Seasons?UserId={viewer_id}', viewer)['Items']
            numbers = {season for season, _ in originals}
            qa.check(len(seasons) == len(numbers) and {s.get('IndexNumber') for s in seasons} == numbers,
                     'Missing or duplicate seasons, including specials')
            ids = {'show': show_id}
            for season in seasons:
                season_id, number = season['Id'], season['IndexNumber']
                ids[number] = season_id
                eps = qa.request(base, f'/Shows/{show_id}/Episodes?UserId={viewer_id}&SeasonId={season_id}&Fields=MediaSources,MediaStreams', viewer)['Items']
                qa.check(len(eps) == sum(s == number for s, _ in originals), 'Season page episode count changed')
                for ep in eps:
                    coordinate = (number, ep['IndexNumber'])
                    qa.check(coordinate in originals and coordinate not in ids and ep.get('ParentIndexNumber') == number
                             and ep.get('SeriesId') == show_id and ep.get('SeasonId') == season_id, 'Wrong episode hierarchy')
                    ids[coordinate] = ep['Id']
                    qa.check(ep.get('LocationType') == 'Remote' and ep.get('MediaSources') and ep['MediaSources'][0].get('Type') != 'Placeholder',
                             'Episode is not playable on its season page')
                    info = qa.request(base, f'/Items/{ep["Id"]}/PlaybackInfo', viewer)
                    media_source = info['MediaSources'][0]
                    qa.check({'Audio', 'Video'} <= {s['Type'] for s in media_source['MediaStreams']}, 'Episode tracks missing')
                    path = urllib.parse.urlsplit(media_source['Path'])
                    exposed = json.dumps([shows, seasons, ep, info])
                    qa.check('/Plugins/Federation/' in path.path and 'api_key=' not in exposed.lower() and ip not in exposed
                             and '/media/Shows/' not in exposed and source_user_id not in exposed,
                             'Episode exposed private source details')
                    stream = path.path + ('?' + path.query if path.query else '')
                    viewer_paths[coordinate] = stream
                    headers, data = qa.request(base, stream, viewer, raw=True)
                    qa.check(data == originals[coordinate] and 'Location' not in headers and ip not in json.dumps(headers),
                             'Original episode or relay headers incorrect')
                    for target, offset in ((stream, 8192), (f'/Videos/{ep["Id"]}/stream?Static=true', 137)):
                        _, part = qa.request(base, target, {**viewer, 'Range': f'bytes={offset}-{offset+511}'}, expected=206, raw=True)
                        qa.check(part == originals[coordinate][offset:offset+512], 'Wrong original episode seek bytes')
            qa.check(len(set(ids.values())) == len(ids) and set(originals) <= ids.keys(), 'Lost or duplicated episodes')
            return ids

        stage = 'initial viewer TV navigation and originals'
        initial_ids = watch_tv()
        imports = qa.request(base, '/Items?Recursive=true&IncludeItemTypes=Movie,Series&SortBy=DateCreated,SortName&SortOrder=Descending,Ascending&Limit=18&federationFriends=imports', viewer)
        qa.check([item['Id'] for item in imports['Items']] == [initial_ids['show']], 'Flex shelf must contain the playable show exactly once')
        catalog = qa.request(base, '/Plugins/Federation/ClientCatalog', viewer)
        qa.check(catalog.get('recentImports') and catalog.get('hasFlex') and ip not in json.dumps(catalog), 'Missing or unsafe Flex shelf data')
        stage = 'disabled account blocks existing episode URLs'
        # Exercise path removal and restoration through the supported service,
        # never by editing Jellyfin's database or manufacturing signed URLs.
        def account():
            return next(s for s in qa.request(base, '/Plugins/Federation/Servers', admin) if s['Id'] == friend)

        def toggle(enabled):
            path = f'/Plugins/Federation/Servers/{friend}'
            body = {**account(), 'Enabled':enabled}
            # A stale autosave cannot toggle access. Only the explicit admin
            # action used by the web settings screen may change it.
            qa.request(base, path, admin, body, method='PUT')
            qa.check(account()['Enabled'] != enabled, 'Autosave changed account access')
            qa.request(base, path + '?setEnabled=' + str(enabled).lower(), admin, body, method='PUT')
            row = account()
            qa.check(row['Enabled'] == enabled, 'Account toggle was not applied')
            qa.check(not row['AllowDownloads'] and not row['AllowBulkDownloads']
                     and row.get('AllowedExternalLibraryIds') == result['server'].get('AllowedExternalLibraryIds'),
                     'Changing account availability changed Flex consent or download rights')

        toggle(False)
        qa.request(base, viewer_paths[0, 1], {**viewer, 'Range':'bytes=137-648'}, expected=403, raw=True)
        toggle(True)
        stage = 'encrypted address restart'
        qa.run(['podman','stop','-t','20',names[1]])
        qa.run(['podman','start',names[1]])
        qa.wait_for(lambda: qa.request(base, '/Plugins/Federation/TestServer', admin, {'Id':friend}).get('success'), 'Encrypted address failed after restart')
        stage = 'library consent after restart'
        again = qa.request(base, '/Plugins/Federation/GetRemoteLibraries', admin)['servers']
        counts = {lib['id']:lib.get('itemCount') for s in again if s['serverId']==friend for lib in s['libraries']}
        qa.check(counts.get(library['id']) == 1 and counts.get(tv['id']) == len(initial_ids), 'Wrong saved counts for separate Flex libraries')
        qa.check(any(s['serverId'] == friend and any(l['id'] == library['id'] for l in s['libraries']) for s in again),
                 'Receiver restart lost Flex library access')

        qa.check(account().get('AllowedExternalLibraryIds') == result['server'].get('AllowedExternalLibraryIds'),
                 'Receiver restart changed the saved Flex library scope')
        refresh()
        stage = 'restore viewer navigation after re-enable and restart'
        qa.request(base, '/Plugins/Federation/Availability/Rescan', admin, {})
        qa.check(watch_tv() == initial_ids, 'Recovered TV IDs changed after restart')
        stage = 'new episode and repeat refresh'
        add_episode(2, 2)
        attempts = 0
        qa.request(source_base, '/Library/Refresh', source_admin, method='POST', expected=204)
        qa.wait_for(scanned, 'New TV episode did not scan')
        stage = 'background Flex discovery without a manual refresh'
        def discovered():
            return len(qa.request(base, '/Items?Recursive=true&IncludeItemTypes=Episode', viewer)['Items']) == len(originals)
        qa.wait_for(discovered, 'New Flex episode did not arrive in the background', seconds=270)
        print('FLEX PASS: latest episode imported automatically while the full snapshot was still fresh', flush=True)
        expanded_ids = watch_tv()
        qa.check(initial_ids.items() <= expanded_ids.items() and (2, 2) in expanded_ids, 'Refresh lost existing TV IDs')
        refresh()
        qa.check(watch_tv() == expanded_ids, 'Repeat refresh duplicated or replaced TV rows')
        print('FLEX PASS: specials, two seasons, new episode, metadata tracks, restart recovery, viewer navigation and exact original/seek bytes', flush=True)
        stage = 'playback'
        for headers in (admin, viewer):
            info = qa.request(base, f'/Items/{imported["Id"]}/PlaybackInfo', headers)
            playable = info['MediaSources'][0]
            p = urllib.parse.urlsplit(playable['Path'])
            qa.check('/Plugins/Federation/' in p.path and 'api_key=' not in p.query and ip not in json.dumps(info), 'Not a private local proxy path')
            stream = p.path + ('?'+p.query if p.query else '')
            response_headers, served = qa.request(base, stream, headers, raw=True)
            qa.check(ip not in json.dumps(response_headers) and 'Location' not in response_headers, 'Remote address or redirect leaked')
            qa.check(served==payload,'Flex bytes differ')
            _, ranged = qa.request(base, stream, {**headers,'Range':'bytes=137-648'}, expected=206, raw=True)
            qa.check(ranged==payload[137:649], 'Flex seek bytes differ')
        stage = 'private catalog'
        catalog = qa.request(base, '/Plugins/Federation/ClientCatalog', viewer)
        qa.check(ip not in json.dumps(catalog) and any(str(name).startswith('Flex ') for name in catalog['items'].values()), 'Catalog exposed the private source')
        stage = 'offline catalog'
        def sync_rows():
            return [r for r in qa.request(base, '/Plugins/Federation/Sync/Status', admin)['libraries'] if r['serverId'] == friend]

        previous = {r['key']: (r['lastSuccessUtc'], r['lastTotal']) for r in sync_rows()}
        qa.check(len(previous) == 2 and all(stamp for stamp, _ in previous.values()), 'No complete pre-outage status')
        qa.run(['podman','stop','-t','2',names[0]])
        libraries = qa.request(base, '/Plugins/Federation/GetRemoteLibraries', admin)['servers']
        qa.check(any(s['serverId']==friend and s.get('error') for s in libraries), 'An offline catalog was treated as empty')
        failed = qa.request(base, '/Plugins/Federation/RefreshServer', admin, {'ServerId':friend})
        rows = sync_rows()
        qa.check(not failed['Success'] and failed['FailedSources'] == 2 and len(rows) == 2 and ip not in json.dumps([failed, rows])
                 and all(r['state'] == 'failed' and not r.get('removed') and not r.get('waitingRemovals')
                         and (r['lastSuccessUtc'], r['lastTotal']) == previous[r['key']] for r in rows),
                 'Offline refresh pruned, renewed a successful sync or disclosed private data')
        # Check only Federation's receiver logs; any remote source necessarily has
        # its own normal network logs. Do not print private addresses or log lines.
        receiver_logs = (work / names[1] / 'log').glob('*.log')
        qa.check(not any(ip in line for file in receiver_logs for line in file.read_text(errors='replace').splitlines() if 'Jellyfin.Plugin.Federation.' in line), 'Federation logs disclosed source address')
        print('FLEX PASS: stock Jellyfin, protected and passwordless accounts, rejected login, restricted admin endpoint, import, admin/viewer playback, seeking offline catalog and private source identity', flush=True)
    except Exception as e:
        detail = str(e) if isinstance(e, (RuntimeError, KeyError)) else type(e).__name__
        raise RuntimeError(f'{stage}: {detail}. Private fixture retained at {work}; do not publish logs.') from None
    finally:
        for name in reversed(created):
            subprocess.run(['podman','stop','-t','2',name],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
            subprocess.run(['podman','rm',name],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
        subprocess.run(['podman','network','rm',network],stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)

if __name__ == '__main__':
    smoke()
