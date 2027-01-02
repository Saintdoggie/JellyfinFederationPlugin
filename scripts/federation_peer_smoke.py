#!/usr/bin/env python3
"""Disposable two-Jellyfin admin/viewer playback and revocation matrix."""
import json
import os
from pathlib import Path
import secrets
import shutil
import subprocess
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import federation_metadata_smoke as qa


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def no_redirect(base, path, headers):
    """GET without following redirects: (status, headers, body)."""
    opener = urllib.request.build_opener(_NoRedirect)
    try:
        with opener.open(urllib.request.Request(base + path, headers=headers), timeout=45) as r:
            return r.status, dict(r.headers), r.read()
    except urllib.error.HTTPError as e:
        return e.code, dict(e.headers), e.read()


OLD_SOURCE = os.environ.get('FEDERATION_SOURCE_DLL')


def viewer_activity(source, receiver, native_id, imported_id):
    """A friend's play is live on the owner, not a local device connection."""
    source_base, source_admin, _, _, _ = source
    base, admin, _, _, _ = receiver

    def login(url, username, device, device_id):
        header = {'Authorization': f'MediaBrowser Client="Federation QA", Device="{device}", DeviceId="{device_id}", Version="1"'}
        auth = qa.request(url, '/Users/AuthenticateByName', header, {'Username': username, 'Pw': ''})
        return {'Authorization': header['Authorization'] + ', Token="' + auth['AccessToken'] + '"'}

    def activity(device):
        entries = qa.request(source_base, '/System/ActivityLog/Entries?limit=100', source_admin)['Items']
        return {e['Type'] for e in entries if device in e['Name']}

    def peer_session():
        return next((s for s in qa.request(source_base, '/Sessions', source_admin)
                     if s.get('DeviceName', '').startswith('qa-remote-device · via ')), None)

    # Use a dedicated viewer so stopping this tiny clip cannot change Latest
    # for the viewer used by the rest of the peer smoke.
    qa.request(base, '/Users/New', admin, {'Name': 'qa-activity-viewer'})
    remote = login(base, 'qa-activity-viewer', 'qa-remote-device', 'qa-remote-device')
    play = {'ItemId': imported_id, 'MediaSourceId': imported_id, 'PlaySessionId': 'qa-activity', 'PlayMethod': 'DirectPlay'}
    qa.request(base, '/Sessions/Playing', remote, play, expected=204)
    # Session registration precedes OnPlaybackStart. Wait for the first
    # populated item, then verify its identity separately.
    def ready_session():
        row = peer_session()
        return row if row and (row.get('NowPlayingItem') or {}).get('Id') else None
    active = qa.wait_for(ready_session, 'Federated playback did not appear in the owner dashboard')
    qa.check((active.get('NowPlayingItem') or {}).get('Id') == native_id, 'Dashboard did not show the owner title')
    qa.request(base, '/Sessions/Playing/Stopped', remote, play, expected=204)
    qa.wait_for(lambda: peer_session() is None, 'Federated viewer did not leave the owner dashboard')
    # A real local user must still be logged even if their application picks a prefixed device ID.
    local = login(source_base, 'qa-viewer', 'qa-local-device', 'federation-viewer-qa-local-device')
    qa.request(source_base, '/Sessions/Logout', local, {}, expected=204)
    qa.wait_for(lambda: {'SessionStarted', 'SessionEnded'} <= activity('qa-local-device'),
                'Genuine local login/logout disappeared from the owner activity log', seconds=10)
    leaked = activity('qa-remote-device')
    qa.check(not leaked, f'Federated device leaked into owner activity log: {sorted(leaked)}')
    print('PEER PASS: federated viewer appears live without owner activity entries; local login/logout still logged', flush=True)


def smoke():
    work = Path(tempfile.mkdtemp(prefix='federation-peer-qa-')); os.chmod(work, 0o700)
    suffix = secrets.token_hex(5)
    network = 'fed-peer-' + suffix
    names = ['fed-peer-source-' + suffix, 'fed-peer-receiver-' + suffix]
    created = []
    stage = 'setup'
    try:
        media = work / 'media'; media.mkdir()
        movie = media / 'QA Peer (2026).mkv'
        qa.FFMPEG_PREFIX = ['podman', 'run', '--rm', '--security-opt', 'label=disable', '-v', f'{work}:{work}',
            '--entrypoint', '/usr/lib/jellyfin-ffmpeg/ffmpeg', qa.JELLYFIN_IMAGE]
        # Optional native-codec fixture: generated HEVC Main10 HDR signalling
        # and TrueHD or DTS audio; does not require third-party movie files.
        truehd_fallback = os.environ.get('FEDERATION_QA_TRUEHD_FALLBACK') == '1'
        native_audio = 'truehd' if truehd_fallback else os.environ.get('FEDERATION_QA_NATIVE_AUDIO', 'aac')
        high_bitrate = os.environ.get('FEDERATION_QA_4K_TRANSPORT') == '1'
        if native_audio not in ('aac', 'truehd', 'dts'):
            raise ValueError('FEDERATION_QA_NATIVE_AUDIO must be aac, truehd or dts')
        native_video = 'h264' if native_audio == 'aac' else 'hevc'
        video_args = ['-c:v', 'libx264'] if native_video == 'h264' else [
            '-c:v', 'libx265', '-pix_fmt', 'yuv420p10le', '-x265-params', 'pools=1:frame-threads=1:log-level=error',
            '-color_primaries', 'bt2020', '-color_trc', 'smpte2084', '-colorspace', 'bt2020nc']
        audio_args = ['-c:a', 'dca' if native_audio == 'dts' else native_audio, '-strict', '-2']
        if truehd_fallback:
            audio_args = ['-map', '0:v:0', '-map', '1:a:0', '-map', '1:a:0',
                '-c:a:0', 'truehd', '-c:a:1', 'ac3', '-strict', '-2',
                '-metadata:s:a:0', 'language=eng', '-metadata:s:a:1', 'language=eng',
                '-disposition:a:0', 'default', '-disposition:a:1', '0']
        if high_bitrate:
            # Constant high bitrate makes the test a substantial transfer rather
            # than a tiny sample which can be satisfied by socket buffers.
            native_video = 'h264'
            video_args = ['-c:v', 'libx264', '-threads', '4', '-preset', 'ultrafast', '-b:v', '120M',
                          '-minrate', '120M', '-maxrate', '120M', '-bufsize', '120M', '-x264-params', 'nal-hrd=cbr']
        size = '3840x2160' if high_bitrate else '320x180'
        qa.run(['ffmpeg', '-v', 'error', '-f', 'lavfi', '-i', f'testsrc2=size={size}:rate=24', '-f', 'lavfi', '-i',
            'sine=frequency=440:sample_rate=48000', '-t', '8' if high_bitrate else '4', *video_args, *audio_args, '-y', movie])
        audio_check = os.environ.get('FEDERATION_QA_ORIGINAL_AUDIO') == '1'
        music_mount = []
        if audio_check:
            music = work / 'music'
            album = music / 'QA Artist' / 'QA Album'
            album.mkdir(parents=True)
            track = album / '01 - Original tone.mp3'
            qa.run(['ffmpeg', '-v', 'error', '-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=48000',
                    '-t', '24', '-c:a', 'libmp3lame', '-b:a', '320k', '-metadata', 'title=Original tone',
                    '-metadata', 'artist=QA Artist', '-metadata', 'album=QA Album', '-y', track])
            music_mount = ['-v', f'{music}:/music:ro']
        payload = movie.read_bytes()
        qa.run(['podman', 'network', 'create', network])
        servers = []
        for number, name in enumerate(names):
            config = work / name
            plugin = config / 'plugins/Federation'; plugin.mkdir(parents=True)
            # FEDERATION_SOURCE_DLL runs the source on an older release, to check a
            # current receiver against a friend that hasn't updated yet.
            shutil.copy(OLD_SOURCE if (number == 0 and OLD_SOURCE) else qa.REPO / 'bin/Release/net10.0/Jellyfin.Plugin.Federation.dll', plugin)
            created.append(name)
            qa.run(['podman', 'run', '-d', '--name', name, '--network', network, '--security-opt', 'label=disable', '-e', 'FEDERATION_PLAYERS_REACH_PRIVATE=' + ('0' if high_bitrate and number == 1 else '1'),
                '-p', '127.0.0.1::8096', '-v', f'{config}:/config', '-v', f'{media}:/media:ro', *music_mount, qa.JELLYFIN_IMAGE])
            base = 'http://' + qa.run(['podman', 'port', name, '8096/tcp'])
            qa.wait_for(lambda: qa.request(base, '/Startup/User'), 'Jellyfin did not start')
            qa.request(base, '/Startup/Configuration', data={'UICulture':'en-US','MetadataCountryCode':'US','PreferredMetadataLanguage':'en'}, expected=204)
            password = secrets.token_urlsafe(32)
            qa.request(base, '/Startup/User', data={'Name':'qa-admin','Password':password}, expected=204)
            qa.request(base, '/Startup/RemoteAccess', data={'EnableRemoteAccess':True,'EnableAutomaticPortMapping':False}, expected=204)
            qa.request(base, '/Startup/Complete', data={}, expected=204)
            auth_header = {'Authorization':'MediaBrowser Client="Federation peer QA", Device="Sandbox", DeviceId="peer-qa", Version="1"'}
            auth = qa.request(base, '/Users/AuthenticateByName', auth_header, {'Username':'qa-admin','Pw':password})
            admin = {'Authorization':'MediaBrowser Token="'+auth['AccessToken']+'"'}
            qa.request(base, '/Users/New', admin, {'Name':'qa-viewer'})
            viewer = qa.request(base, '/Users/AuthenticateByName', auth_header, {'Username':'qa-viewer','Pw':''})
            qa.check(not viewer['User']['Policy']['IsAdministrator'], 'Viewer is elevated')
            settings = qa.request(base, '/Plugins/Federation/Configuration', admin)
            settings['ServerUrl'] = f'http://{name}:8096'
            settings['InternalServerUrl'] = 'http://127.0.0.1:8096'
            qa.request(base, '/Plugins/Federation/Configuration', admin, settings)
            servers.append((base, admin, {'Authorization':'MediaBrowser Token="'+viewer['AccessToken']+'"'}, viewer['User']['Id'], config))
        source, receiver = servers
        source_base, source_admin, _, _, _ = source
        base, admin, viewer, viewer_id, config = receiver
        qa.request(source_base, '/Library/VirtualFolders?name=QA%20Native&collectionType=movies&refreshLibrary=true', source_admin,
            {'LibraryOptions':{'PathInfos':[{'Path':'/media'}],'EnableRealtimeMonitor':False,'EnableInternetProviders':False}}, expected=204)
        if audio_check:
            qa.wait_for(lambda: qa.request(source_base, '/Items?Recursive=true&IncludeItemTypes=Movie', source_admin)['Items'],
                'Source did not scan movie before adding music library')
            qa.request(source_base, '/Library/VirtualFolders?name=QA%20Audio&collectionType=music&refreshLibrary=true', source_admin,
                {'LibraryOptions':{'PathInfos':[{'Path':'/music'}],'EnableRealtimeMonitor':False,'EnableInternetProviders':False}}, expected=204)
            def scanned_tracks():
                tracks = qa.request(source_base, '/Items?Recursive=true&IncludeItemTypes=Audio', source_admin)['Items']
                if not tracks:
                    # A scan already running for the movie library may have taken
                    # its directory snapshot before the music library was added.
                    qa.request(source_base, '/Library/Refresh', source_admin, {}, expected=204)
                return tracks
            qa.wait_for(scanned_tracks, 'Source did not scan audio track')
        def movies(url, headers):
            return qa.request(url, '/Items?Recursive=true&IncludeItemTypes=Movie&Fields=MediaSources,MediaStreams', headers)['Items']
        native = qa.wait_for(lambda: movies(source_base, source_admin), 'Source did not scan media')[0]
        stage = 'dashboard response caching'
        for endpoint in ('Configuration', 'Sync/Status', 'Servers', 'NowWatching', 'Logs'):
            route = '/Plugins/Federation/' + endpoint
            qa.request(base, route, viewer, expected=403, raw=True)
            headers, _ = qa.request(base, route, admin, raw=True)
            normalized = {k.lower(): v.lower() for k, v in headers.items()}
            qa.check('no-store' in normalized.get('cache-control', '') and 'private' in normalized.get('cache-control', ''),
                     f'{endpoint} did not opt out of caching')
            qa.check(normalized.get('referrer-policy') == 'no-referrer'
                     and normalized.get('x-content-type-options') == 'nosniff', f'Missing dashboard headers on {endpoint}')
        print('PRIVACY PASS: five admin endpoints denied viewers and returned private no-store responses for admins', flush=True)
        stage = 'actual friendship and catalog'
        sent = qa.request(base, '/Plugins/Federation/Friends/Send', admin, {'Url':f'http://{names[0]}:8096'})
        qa.check(sent['success'], 'Friend request failed')
        pending = qa.request(source_base, '/Plugins/Federation/Friends', source_admin)['incoming'][0]['Id']
        qa.check(qa.request(source_base, f'/Plugins/Federation/Friends/{pending}/Accept', source_admin, {})['success'], 'Friend accept failed')
        source_settings = qa.request(source_base, '/Plugins/Federation/Configuration', source_admin)
        source_friend = source_settings['RemoteServers'][0]['Id']
        qa.check(qa.request(source_base, f'/Plugins/Federation/Friends/{source_friend}/Sharing', source_admin, {'ShareAll':True})['success'], 'Sharing failed')
        settings = qa.request(base, '/Plugins/Federation/Configuration', admin)
        friend = settings['RemoteServers'][0]['Id']
        libraries = qa.request(source_base, '/Library/VirtualFolders', source_admin)
        library_id = next(l['ItemId'] for l in libraries if l['Name']=='QA Native')
        settings['LibraryMappings'] = [{'LocalLibraryName':'QA Federated','MediaType':'Movie','Enabled':True,'AutoProvision':True,
            'RemoteLibrarySources':[{'ServerId':friend,'RemoteLibraryId':library_id}]}]
        if audio_check:
            music_id = next(lib['ItemId'] for lib in libraries if lib['Name'] == 'QA Audio')
            settings['LibraryMappings'].append({'LocalLibraryName':'Federated audio', 'MediaType':'Audio', 'Enabled':True,
                'AutoProvision':True, 'RemoteLibrarySources':[{'ServerId':friend,'RemoteLibraryId':music_id}]})
            settings['RemoteServers'][0]['StreamingMode'] = 'Direct'
        settings['RemoteServers'][0]['WanCapMode'] = 'Off'
        qa.request(base, '/Plugins/Federation/Configuration', admin, settings)
        qa.request(base, '/Plugins/Federation/ProvisionLibraries', admin, {})
        def refreshed():
            qa.request(base, '/Plugins/Federation/Refresh', admin, {})
            return movies(base, admin)
        imported = qa.wait_for(refreshed, 'Friend catalog did not import')[0]; item_id = imported['Id']
        if not OLD_SOURCE:
            stage = 'federated viewer activity isolation'
            viewer_activity(source, receiver, native['Id'], item_id)
            if os.environ.get('FEDERATION_QA_VIEWER_ACTIVITY_ONLY') == '1':
                return
        if truehd_fallback:
            stage = 'Moonfin TrueHD capability change'
            qa.request(source_base, f'/Plugins/Federation/Friends/{source_friend}/RemoteTranscode',
                source_admin, {'Allow':False})
            login_header = {'Authorization':'MediaBrowser Client="Moonfin for Android TV", Device="Sandbox Fire TV", DeviceId="qa-fire-tv", Version="1"'}
            login = qa.request(base, '/Users/AuthenticateByName', login_header, {'Username':'qa-viewer','Pw':''})
            app = {'Authorization': login_header['Authorization'] + ', Token="' + login['AccessToken'] + '"',
                'User-Agent':'Mozilla/5.0 (compatible; Moonfin/3.1.1)'}
            for mode in ('Direct', 'Proxy'):
                current = qa.request(base, '/Plugins/Federation/Configuration', admin)
                current['RemoteServers'][0]['StreamingMode'] = mode
                qa.request(base, '/Plugins/Federation/Configuration', admin, current)
                refreshed()
                for supports_hd in (True, False):
                    profile = {'MaxStreamingBitrate':120000000,
                        'DirectPlayProfiles':[{'Type':'Video','Container':'mkv','VideoCodec':native_video,
                            'AudioCodec':'truehd,ac3' if supports_hd else 'ac3'}],
                        'TranscodingProfiles':[{'Type':'Video','Container':'ts','Protocol':'hls','VideoCodec':'h264','AudioCodec':'aac','Context':'Streaming'}]}
                    info = qa.request(base, f'/Items/{item_id}/PlaybackInfo?userId={viewer_id}', app,
                        {'UserId':viewer_id,'DeviceProfile':profile,'EnableDirectPlay':True,'EnableDirectStream':True,'EnableTranscoding':True})
                    src = info['MediaSources'][0]
                    tracks = [s for s in src['MediaStreams'] if s['Type']=='Audio']
                    selected = next((s['Codec'] for s in tracks if s['Index']==src.get('DefaultAudioStreamIndex')), None)
                    qa.check(src.get('SupportsDirectPlay') and not src.get('TranscodingUrl'), f'{mode}: original playback denied')
                    qa.check(selected == ('truehd' if supports_hd else 'ac3'), f'{mode}: selected {selected} hd={supports_hd}')
                    qa.check({t['Codec'] for t in tracks} == {'truehd','ac3'}, 'Original tracks changed')
                    if mode == 'Direct':
                        direct = urllib.parse.urlsplit(src['Path'])
                        status, _, data = no_redirect(source_base, direct.path + '?' + direct.query, {'Range':'bytes=100-16383'})
                    else:
                        status, _, data = no_redirect(base, f'/Videos/{item_id}/stream?Static=true&MediaSourceId={src["Id"]}', {**app,'Range':'bytes=100-16383'})
                    qa.check(status==206 and data==payload[100:16384], f'{mode}: wrong original bytes')
            print('TRUEHD PASS: Fire TV profile switches between TrueHD and AC3 without converting or modifying either track', flush=True)
            return
        if audio_check:
            stage = 'original audio delivery and seek'
            def songs():
                refreshed()
                return qa.request(base, '/Items?Recursive=true&IncludeItemTypes=Audio', viewer)['Items']
            song_id = qa.wait_for(songs, 'Audio did not import')[0]['Id']
            info = qa.request(base, f'/Items/{song_id}/PlaybackInfo?userId={viewer_id}', viewer)
            path = urllib.parse.urlsplit(info['MediaSources'][0]['Path'])
            qa.check('/Plugins/Federation/DirectStream/' in path.path and
                     urllib.parse.parse_qs(path.query).get('audio') == ['true'], 'Missing original audio gateway')
            status, redirect, _ = no_redirect(base, f'/Audio/{song_id}/stream?Static=true', viewer)
            qa.check(status in (302, 307), f'Expected direct audio redirect, received HTTP {status}')
            location = urllib.parse.urlsplit(redirect['Location'])
            qa.check(location.netloc == path.netloc and location.path == path.path
                     and urllib.parse.parse_qs(location.query).get('audio') == ['true'], 'Wrong direct audio destination')
            route = location.path + '?' + location.query
            expected = track.read_bytes()
            status, _, full = no_redirect(source_base, route, {})
            qa.check(status == 200 and full == expected, 'Original audio bytes differ')
            status, _, part = no_redirect(source_base, route, {'Range':'bytes=310000-650000'})
            qa.check(status == 206 and part == expected[310000:650001], 'Audio seek returned wrong bytes')
            print('AUDIO PASS: ordinary viewer received complete original MP3 and exact seek bytes', flush=True)
            return
        if high_bitrate:
            stage = '4K private-peer native transport'
            profile = {'MaxStreamingBitrate': 180000000,
                'DirectPlayProfiles': [{'Type':'Video', 'Container':'mkv', 'VideoCodec':native_video, 'AudioCodec':native_audio}],
                'TranscodingProfiles': [{'Type':'Video', 'Container':'ts', 'Protocol':'hls', 'VideoCodec':'h264', 'AudioCodec':'aac', 'Context':'Streaming'}]}
            body = {'UserId':viewer_id, 'DeviceProfile':profile, 'EnableDirectPlay':True, 'EnableDirectStream':True, 'EnableTranscoding':True}
            def fetch_full(url, path, headers, label):
                start = time.monotonic()
                _, actual = qa.request(url, path, headers, raw=True)
                qa.check(actual == payload, f'{label}: full file differs')
                speed = len(payload) * 8 / (time.monotonic() - start) / 1_000_000
                print(f'4K TRANSPORT: {label}: {len(payload)/1_000_000:.1f} MB at {speed:.1f} Mbps (local containers, not WAN)', flush=True)
            # This owner serves originals only. A cap below the file's bitrate
            # must never turn this 4K test into an encoder speed test.
            qa.request(source_base, f'/Plugins/Federation/Friends/{source_friend}/RemoteTranscode',
                source_admin, {'Allow':False})
            stock = f'/Videos/{native["Id"]}/stream?Static=true'
            fetch_full(source_base, stock, source_admin, 'stock owner')
            for mode in ('Direct', 'Proxy'):
                current = qa.request(base, '/Plugins/Federation/Configuration', admin)
                current['RemoteServers'][0]['StreamingMode'] = mode
                current['RemoteServers'][0]['WanCapMode'] = 'Manual' if mode == 'Direct' else 'Off'
                current['RemoteServers'][0]['WanMaxBitrateMbps'] = 4
                qa.request(base, '/Plugins/Federation/Configuration', admin, current)
                refreshed()
                if mode == 'Direct':
                    # A public/reachable peer is opened directly by native
                    # clients. Resolve the same gateway to the source fixture's
                    # host-mapped address rather than pretending its container
                    # DNS name is reachable on the test runner.
                    raw_info = qa.request(base, f'/Items/{item_id}/PlaybackInfo', viewer)
                    direct = urllib.parse.urlsplit(raw_info['MediaSources'][0]['Path'])
                    qa.check('/Plugins/Federation/DirectStream/' in direct.path, 'Direct mode did not offer the owner gateway')
                    qa.check('capMbps' not in urllib.parse.parse_qs(direct.query), 'Original-only peer was asked to convert')
                    fetch_full(source_base, direct.path + '?' + direct.query, {}, 'federation owner gateway')
                for client in ('Moonfin for Android TV', 'Moonfin for tvOS', 'Findroid'):
                    login_header = {'Authorization': f'MediaBrowser Client="{client}", Device="Sandbox", DeviceId="4k-{client}", Version="1"'}
                    login = qa.request(base, '/Users/AuthenticateByName', login_header, {'Username':'qa-viewer','Pw':''})
                    app = {'Authorization': login_header['Authorization'] + ', Token="' + login['AccessToken'] + '"'}
                    info = qa.request(base, f'/Items/{item_id}/PlaybackInfo?userId={viewer_id}', app, body)
                    source = info['MediaSources'][0]
                    qa.check(source.get('SupportsDirectPlay') and not source.get('TranscodingUrl'), f'{client}/{mode}: not original play')
                    qa.check(not source.get('IsRemote') and (source.get('Path') or '').startswith(base + '/'), f'{client}/{mode}: unreachable player address')
                    route = f'/Videos/{item_id}/stream?Static=true&MediaSourceId={source["Id"]}'
                    fetch_full(base, route, app, client + '/' + mode)
                    # Range requests must return the precise requested slice,
                    # including after a long transfer and near the end.
                    for offset in (0, len(payload)//3, len(payload)*2//3, len(payload)-65536):
                        last = offset + 65535
                        status, headers, data = no_redirect(base, route, {**app, 'Range':f'bytes={offset}-{last}'})
                        qa.check(status == 206 and data == payload[offset:last+1], f'{client}/{mode}: bad seek at {offset}, HTTP {status}')
            print('4K TRANSPORT PASS: private Direct and Proxy, Moonfin Android TV/tvOS and Findroid, full original file and repeated ranges', flush=True)
            return
        stage = 'sparse configuration and consent updates'
        before = qa.request(base, '/Plugins/Federation/Configuration', admin)
        qa.request(base, '/Plugins/Federation/Configuration', admin, {})
        after = qa.request(base, '/Plugins/Federation/Configuration', admin)
        qa.check(after['RemoteServers'][0]['Id'] == friend and after['RemoteServers'][0]['HasApiKey'], 'Empty configuration erased the friend or token')
        qa.check(after['LibraryMappings'] == before['LibraryMappings'], 'Empty configuration erased mappings')
        qa.request(base, f'/Plugins/Federation/Friends/{friend}/Sharing', admin, {}, expected=400)
        qa.check(qa.request(base, f'/Plugins/Federation/Friends/{friend}/Limits', admin,
            {'MonthlyDataCapGb':25,'MaxConcurrentStreams':7})['success'], 'Setting friend limits failed')
        qa.request(base, f'/Plugins/Federation/Friends/{friend}/Limits', admin, {'MaxConcurrentStreams':3})
        limited = next(s for s in qa.request(base, '/Plugins/Federation/Servers', admin) if s['Id'] == friend)
        qa.check(limited['MonthlyDataCapGb'] == 25 and limited['MaxConcurrentStreams'] == 3, 'Partial limits reset an omitted value')
        qa.request(base, f'/Plugins/Federation/Friends/{friend}/Limits', admin, {'MonthlyDataCapGb':0,'MaxConcurrentStreams':0})
        qa.request(base, '/Plugins/Federation/Settings/WatchParties', admin,
            {'HostWatchPartiesWithFriends':False,'JoinFriendsWatchParties':True})
        qa.request(base, '/Plugins/Federation/Settings/WatchParties', admin, {'JoinFriendsWatchParties':False})
        parties = qa.request(base, '/Plugins/Federation/Settings/WatchParties', admin)
        qa.check(not parties['HostWatchPartiesWithFriends'] and not parties['JoinFriendsWatchParties'], 'Partial party settings reset an omitted flag')
        qa.request(base, '/Plugins/Federation/Settings/WatchParties', admin,
            {'HostWatchPartiesWithFriends':True,'JoinFriendsWatchParties':True})
        qa.request(base, '/Plugins/Federation/Settings/Viewers', admin, {'ShareViewersWithFriends':False,'ShowFriendsViewers':False})
        qa.request(base, '/Plugins/Federation/Settings/Viewers', admin, {'ShowFriendsViewers':True})
        viewers = qa.request(base, '/Plugins/Federation/Settings/Viewers', admin)
        qa.check(not viewers['ShareViewersWithFriends'] and viewers['ShowFriendsViewers'], 'Partial viewer settings re-enabled sharing')
        qa.request(base, '/Plugins/Federation/Settings/Viewers', admin, {'ShareViewersWithFriends':True,'ShowFriendsViewers':True})
        qa.request(base, '/Plugins/Federation/Settings/Favorites', admin,
            {'ShareFavoritesWithFriends':False,'ShowFriendsFavorites':False,'SharePopularWithFriends':False,'ShowFriendsPopular':False})
        qa.request(base, '/Plugins/Federation/Settings/Favorites', admin, {'ShowFriendsFavorites':True})
        favorites = qa.request(base, '/Plugins/Federation/Settings/Favorites', admin)
        qa.check(not favorites['ShareFavoritesWithFriends'] and not favorites['SharePopularWithFriends'] and favorites['ShowFriendsFavorites'],
            'Partial favorites settings re-enabled sharing')
        qa.request(base, '/Plugins/Federation/Settings/Favorites', admin,
            {'ShareFavoritesWithFriends':True,'ShowFriendsFavorites':True,'SharePopularWithFriends':True,'ShowFriendsPopular':True})
        qa.request(base, '/Plugins/Federation/Settings/RemoteTranscode', admin,
            {'EnableRemoteTranscodeForFriends':True,'MaxRemoteTranscodesPerFriend':5,'UseFriendsTranscoders':True})
        qa.request(base, '/Plugins/Federation/Settings/RemoteTranscode', admin, {'ShareConversionLogsWithFriends':False})
        remote = qa.request(base, '/Plugins/Federation/Settings/RemoteTranscode', admin)
        qa.check(remote['MaxRemoteTranscodesPerFriend'] == 5 and remote['EnableRemoteTranscodeForFriends'] and remote['UseFriendsTranscoders'],
            'Partial remote-transcode settings reset omitted values')
        hardware_before = qa.request(base, '/Plugins/Federation/Settings/Hardware', admin)
        qa.request(base, '/Plugins/Federation/Settings/Hardware', admin,
            {'ShareTranscodeHardware':False,'SmartTranscodePlacement':True,'ManualTranscodeCpuThreads':12})
        qa.request(base, '/Plugins/Federation/Settings/Hardware', admin, {'PlacementMinimumHd':'any'})
        hardware = qa.request(base, '/Plugins/Federation/Settings/Hardware', admin)
        qa.check(not hardware['ShareTranscodeHardware'] and hardware['ManualTranscodeCpuThreads'] == 12 and hardware['PlacementMinimumHd'] == 'any',
            'Partial hardware settings reset omitted values')
        qa.request(base, '/Plugins/Federation/Settings/Hardware', admin, hardware_before)
        qa.request(base, '/Plugins/Federation/Settings/DirectLink', admin, {'EnableDirectLink':True})
        qa.request(base, '/Plugins/Federation/Settings/DirectLink', admin, {'DirectLinkStunServers':['stun.example:3478']})
        links = qa.request(base, '/Plugins/Federation/Settings/DirectLink', admin)
        qa.check(links['EnableDirectLink'], 'STUN-only update disabled direct links')
        qa.request(base, '/Plugins/Federation/Settings/DirectLink', admin, {'EnableDirectLink':False})
        server = next(s for s in qa.request(base, '/Plugins/Federation/Servers', admin) if s['Id'] == friend)
        old_cap = server['WanCapMode']
        server['WanCapMode'] = 99
        qa.request(base, f'/Plugins/Federation/Servers/{friend}', admin, server, expected=400, method='PUT')
        server = next(s for s in qa.request(base, '/Plugins/Federation/Servers', admin) if s['Id'] == friend)
        qa.check(server['WanCapMode'] == old_cap, 'Invalid WAN enum mutated stored state')
        config_url = '/Plugins/Federation/Configuration'
        before_limit = qa.request(base, config_url, admin)
        qa.check(before_limit.get('LimitH264Conversions') is False, 'H.264 conversion limit must default off')
        for enabled in (True, False):
            settings = qa.request(base, config_url, admin)
            settings['LimitH264Conversions'] = enabled
            qa.request(base, config_url, admin, settings)
            after = qa.request(base, config_url, admin)
            qa.check(after.get('LimitH264Conversions') is enabled
                     and after.get('ShortHlsSegments') == before_limit.get('ShortHlsSegments'),
                     'H.264 limit did not round-trip independently')
        print('PEER PASS: optional H.264 conversion ceiling round-trips without changing segment preferences', flush=True)
        print('PEER PASS: sparse updates preserve configuration, consent and limits; invalid WAN enum is atomic', flush=True)
        stage = 'Direct/Proxy admin/viewer streams'
        def path_only(url):
            p = urllib.parse.urlsplit(url)
            return p.path + ('?' + p.query if p.query else '')
        def target(url):
            # Direct-mode sources point at the source server itself (the bytes go
            # source -> client, never through the receiver); reach it on its
            # host-mapped port. Everything else is a receiver path.
            host = urllib.parse.urlsplit(url).netloc
            return (source_base if host == f'{names[0]}:8096' else base), path_only(url)
        def proxy_path(url):
            parts = urllib.parse.urlsplit(url)
            # Generic PlaybackInfo can return the receiver's persisted loopback Path.
            receiver_hosts = ('', urllib.parse.urlsplit(base).netloc, '127.0.0.1:8096', f'{names[1]}:8096')
            qa.check(parts.netloc in receiver_hosts
                and parts.path == '/Plugins/Federation/Stream', 'Proxy playback did not use the receiver gateway')
            return path_only(url)
        for mode in ('Direct','Proxy'):
            settings = qa.request(base, '/Plugins/Federation/Configuration', admin)
            settings['RemoteServers'][0]['StreamingMode'] = mode
            qa.request(base, '/Plugins/Federation/Configuration', admin, settings)
            refreshed()
            for headers in (admin, viewer):
                info = qa.request(base, f'/Items/{item_id}/PlaybackInfo', headers)
                playable = info['MediaSources'][0]
                qa.check(playable.get('Size')==native['MediaSources'][0].get('Size'), 'Playback size differs from native Jellyfin source')
                qa.check(playable['Container']==native['MediaSources'][0]['Container'], 'Playback container differs from native Jellyfin source')
                host, stream = target(playable['Path'])
                qa.check(mode == 'Proxy' or host == source_base, 'Direct source is relayed through the receiver')
                _, served = qa.request(host, stream, headers, raw=True)
                qa.check(served == payload, 'Peer stream bytes differ')
                head, body = qa.request(host, stream, headers, method='HEAD', raw=True)
                qa.check(not body and int(head['Content-Length'])==len(payload), 'HEAD differs')
                _, ranged = qa.request(host, stream, {**headers,'Range':'bytes=137-648'}, expected=206, raw=True)
                qa.check(ranged==payload[137:649], 'Seek range differs')
            if mode == 'Proxy':
                old_proxy_path = proxy_path(playable['Path'])  # Last PlaybackInfo above is the viewer's.
            print(f'PEER PASS: {mode} native metadata, admin/viewer full playback, HEAD and seek ranges', flush=True)
        stage = 'viewer rule and old-capability revocation'
        result = qa.request(source_base, f'/Plugins/Federation/Friends/{source_friend}/RemoteUserRule', source_admin,
            {'RemoteUserId':viewer_id,'RemoteUserName':'qa-viewer','Mode':'Blocked'})
        qa.check(result['success'], 'Viewer revocation failed')
        qa.request(base, old_proxy_path, viewer, expected=403, raw=True)
        info = qa.request(base, f'/Items/{item_id}/PlaybackInfo', admin)
        qa.check(qa.request(*target(info['MediaSources'][0]['Path']), admin, raw=True)[1]==payload, 'Viewer revocation blocked admin')
        stage = 'viewer rule hides titles, not just playback'
        def viewer_sees():
            listed = len(movies(base, viewer))
            searched = len(qa.request(base, '/Items?Recursive=true&IncludeItemTypes=Movie&SearchTerm=QA%20Peer', viewer)['Items'])
            latest = len(qa.request(base, '/Items/Latest?IncludeItemTypes=Movie', viewer))
            return listed, searched, latest
        qa.wait_for(lambda: viewer_sees() == (0, 0, 0) or None, 'Blocked viewer still sees the friend title')
        qa.request(base, f'/Items/{item_id}?userId={viewer_id}', viewer, expected=404)
        qa.request(base, f'/Items/{item_id}/PlaybackInfo', viewer, expected=404)
        qa.check(len(movies(base, admin)) == 1, 'Blocking the viewer hid the title from the admin too')
        qa.check(qa.request(source_base, f'/Plugins/Federation/Friends/{source_friend}/RemoteUserRule', source_admin,
            {'RemoteUserId':viewer_id,'Mode':'AllLibraries'})['success'], 'Viewer restore failed')
        qa.wait_for(lambda: viewer_sees() == (1, 1, 1) or None, 'Unblocked viewer did not get the title back')
        qa.check(qa.request(source_base, f'/Plugins/Federation/Friends/{source_friend}/RemoteUserRule', source_admin,
            {'RemoteUserId':viewer_id,'Mode':'AllLibraries','BlockedItemIds':[native['Id']]})['success'], 'Per-item block failed')
        qa.wait_for(lambda: viewer_sees() == (0, 0, 0) or None, 'Per-item block did not hide the title')
        qa.check(len(movies(base, admin)) == 1, 'Per-item block hid the title from the admin too')
        policy = qa.request(base, f'/Users/{viewer_id}', admin)['Policy']
        qa.check(any(t.startswith('federation-hidden-') for t in policy.get('BlockedTags') or []), 'Viewer policy has no hide tag')
        qa.check(qa.request(source_base, f'/Plugins/Federation/Friends/{source_friend}/RemoteUserRule', source_admin,
            {'RemoteUserId':viewer_id,'Mode':'AllLibraries'})['success'], 'Viewer restore failed')
        qa.wait_for(lambda: viewer_sees() == (1, 1, 1) or None, 'Unblocked viewer did not get the title back')
        # The catalog and the Jellyfin policy are updated by separate async
        # steps. A restored listing can appear just before the policy write.
        def policy_restored():
            policy = qa.request(base, f'/Users/{viewer_id}', admin)['Policy']
            return not any(t.startswith('federation-hidden-') for t in policy.get('BlockedTags') or [])
        qa.wait_for(policy_restored, 'Hide tag left on an unrestricted viewer', seconds=5)
        qa.check(viewer_sees() == (1, 1, 1), 'Title disappeared after policy cleanup')
        print('PEER PASS: friend per-user block/per-item block hide the title from that user only (list, search, Latest, direct id) and restore', flush=True)
        stage = 'friend unshares the library'
        qa.check(qa.request(source_base, f'/Plugins/Federation/Friends/{source_friend}/Sharing', source_admin, {'ShareAll':False,'FolderIds':[]})['success'], 'Unshare failed')
        qa.wait_for(lambda: (not movies(base, admin) and not movies(base, viewer)) or None, 'Unshared library titles are still listed on the friend')
        qa.check(qa.request(source_base, f'/Plugins/Federation/Friends/{source_friend}/Sharing', source_admin, {'ShareAll':True})['success'], 'Reshare failed')
        qa.wait_for(refreshed, 'Reshared library did not come back')
        print('PEER PASS: unsharing a library removes its titles from the friend; resharing restores them', flush=True)
        stage = 'viewers download friends\' titles to their devices'
        item_id = movies(base, viewer)[0]['Id']
        def can_download(headers, user_id):
            return qa.request(base, f'/Items/{item_id}?userId={user_id}', headers).get('CanDownload')
        admin_id = qa.request(base, '/Users/Me', admin)['Id']
        qa.wait_for(lambda: can_download(viewer, viewer_id), 'Download is not offered on the friend title')
        if OLD_SOURCE:
            # A friend before 0.0.188 doesn't name the file itself, so this server
            # relays it; 0.0.188 does, so the viewer is sent straight there.
            status, relayed_headers, relayed = no_redirect(base, f'/Items/{item_id}/Download', viewer)
            if status == 302:
                location = relayed_headers.get('Location') or relayed_headers.get('location')
                relayed_headers, relayed = qa.request(source_base, path_only(location), {}, raw=True)
            qa.check(status in (200, 302) and relayed == payload, f'Download from an older friend failed (HTTP {status})')
            qa.check('QA Peer (2026).mkv' in (relayed_headers.get('Content-Disposition') or ''), 'Downloaded file is not named')
            qa.check(qa.request(source_base, f'/Plugins/Federation/Friends/{source_friend}/DownloadAccess', source_admin,
                {'AllowDownloads':False,'AllowBulkDownloads':False})['success'], 'Friend download switch failed')
            status, _, body = no_redirect(base, f'/Items/{item_id}/Download', viewer)
            qa.check(status == 403 and b'error' in body, f'Older friend refusal not passed on (HTTP {status})')
            qa.check(qa.request(source_base, f'/Plugins/Federation/Friends/{source_friend}/DownloadAccess', source_admin,
                {'AllowDownloads':True,'AllowBulkDownloads':False})['success'], 'Friend download restore failed')
            qa.check(no_redirect(base, f'/Items/{item_id}/Download', viewer)[0] in (200, 302), 'Download did not come back')
            qa.check(not qa.request(base, '/Plugins/Federation/FriendFavorites', viewer)['sections'], 'Older friend produced a favorites row')
            print('PEER PASS (older friend): downloads work (named, relayed or direct by the friend\'s version), the friend\'s refusal passed on; no favorites row, no errors', flush=True)
        else:
            # The friend is still set to Proxy from the playback stage: since 0.0.227
            # its file comes through this server, like its video.
            status, relayed_headers, relayed = no_redirect(base, f'/Items/{item_id}/Download', viewer)
            qa.check(status == 200 and relayed == payload and 'attachment' in (relayed_headers.get('Content-Disposition') or ''),
                     f'Download from a Proxy friend answered HTTP {status}, expected the file through this server')
            tag = relayed_headers.get('ETag') or ''
            qa.check(len(tag) > 2 and tag.startswith('"') and tag.endswith('"'), 'Relayed download lacks a strong validator')
            resume_headers = {**viewer, 'Range': 'bytes=137-648', 'If-Range': tag}
            status, resumed_headers, resumed = no_redirect(base, f'/Items/{item_id}/Download', resume_headers)
            qa.check(status == 206 and resumed_headers.get('ETag') == tag and resumed == payload[137:649]
                     and resumed_headers.get('Content-Range') == f'bytes 137-648/{len(payload)}', 'Relayed resume differs')
            status, _, _ = no_redirect(base, f'/Items/{item_id}/Download', {**resume_headers, 'If-Range': '"wrong-source"'})
            qa.check(status == 409, 'Receiver accepted a mismatched download validator')
            current = qa.request(base, '/Plugins/Federation/Configuration', admin)
            current['RemoteServers'][0]['StreamingMode'] = 'Direct'
            qa.request(base, '/Plugins/Federation/Configuration', admin, current)
            status, located, _ = no_redirect(base, f'/Items/{item_id}/Download', viewer)
            qa.check(status == 302, f'Device download answered HTTP {status}, expected a redirect to the friend')
            location = located.get('Location') or located.get('location')
            parts = urllib.parse.urlsplit(location)
            qa.check(parts.netloc == f'{names[0]}:8096' and '/Plugins/Federation/DirectStream/' in parts.path
                and 'download=true' in parts.query and 'token=' in parts.query, 'Device download is not sent to the friend')
            secret = viewer['Authorization'].split('"')[1]
            qa.check(secret not in location and 'api_key' not in location.lower(), 'Device download URL carries a credential')
            got_headers, got = qa.request(source_base, path_only(location), {}, raw=True)
            qa.check(got == payload, 'File from the friend differs')
            disposition = got_headers.get('Content-Disposition') or ''
            qa.check(disposition.startswith('attachment') and 'QA Peer (2026).mkv' in disposition, 'Friend does not name the downloaded file')
            forwarded = {**viewer, 'X-Forwarded-For': '198.51.100.24', 'X-Forwarded-Proto': 'https'}
            status, located, _ = no_redirect(base, f'/Items/{item_id}/Download', forwarded)
            qa.check(status == 302, 'An untrusted forwarded scheme changed the download route')
            repeated_headers, repeated = qa.request(source_base, path_only(located['Location']), {}, raw=True)
            qa.check(repeated == payload, 'Repeated direct download differs')
            qa.check('QA Peer (2026).mkv' in (repeated_headers.get('Content-Disposition') or ''), 'Repeated direct download is not named')
            status, located, _ = no_redirect(base, f'/Items/{item_id}/Download', {**forwarded, 'Range': 'bytes=137-648'})
            qa.check(status == 302, 'Ranged direct download did not redirect to the friend')
            _, ranged = qa.request(source_base, path_only(located['Location']), {'Range': 'bytes=137-648'}, expected=206, raw=True)
            qa.check(ranged == payload[137:649], 'Direct download cannot resume')
            qa.check(qa.request(source_base, f'/Plugins/Federation/Friends/{source_friend}/RemoteUserRule', source_admin,
                {'RemoteUserId':viewer_id,'Mode':'AllLibraries','AllowDownload':False})['success'], 'Viewer download rule failed')
            qa.wait_for(lambda: can_download(viewer, viewer_id) is False or None, 'Download still offered after the friend turned it off for the viewer')
            status, _, body = no_redirect(base, f'/Items/{item_id}/Download', viewer)
            qa.check(status == 403 and b'error' in body, f'Viewer download not refused with a reason (HTTP {status})')
            qa.check(can_download(admin, admin_id), 'A per-viewer download rule removed Download for the admin too')
            qa.check(qa.request(source_base, f'/Plugins/Federation/Friends/{source_friend}/RemoteUserRule', source_admin,
                {'RemoteUserId':viewer_id,'Mode':'AllLibraries'})['success'], 'Viewer download restore failed')
            qa.wait_for(lambda: can_download(viewer, viewer_id), 'Download did not come back for the viewer')
            qa.check(qa.request(source_base, f'/Plugins/Federation/Friends/{source_friend}/DownloadAccess', source_admin,
                {'AllowDownloads':False,'AllowBulkDownloads':False})['success'], 'Friend download switch failed')
            refreshed()
            qa.wait_for(lambda: (refreshed() and can_download(admin, admin_id) is False) or None, 'Download still offered after the friend turned downloads off')
            qa.check(no_redirect(base, f'/Items/{item_id}/Download', admin)[0] == 403, 'Download not refused after the friend turned downloads off')
            qa.check(qa.request(source_base, f'/Plugins/Federation/Friends/{source_friend}/DownloadAccess', source_admin,
                {'AllowDownloads':True,'AllowBulkDownloads':False})['success'], 'Friend download restore failed')
            qa.wait_for(lambda: (refreshed() and can_download(viewer, viewer_id)) or None, 'Download did not come back')
            qa.request(source_base, f'/Plugins/Federation/DirectStream/{native["Id"]}?token=forged&download=true', {}, expected=403, raw=True)
            current = qa.request(base, '/Plugins/Federation/Configuration', admin)
            current['RemoteServers'][0]['StreamingMode'] = 'Proxy'
            qa.request(base, '/Plugins/Federation/Configuration', admin, current)
            print('PEER PASS: any viewer downloads a friend title in their app: straight from the friend (named file, no credential, resumable), untrusted scheme headers ignored, refused with a reason when the friend turns it off per viewer or for everyone', flush=True)
            stage = 'friends\' favorites'
            source_admin_id = qa.request(source_base, '/Users/Me', source_admin)['Id']
            qa.request(source_base, f'/UserFavoriteItems/{native["Id"]}?userId={source_admin_id}', source_admin, {})
            qa.request(source_base, '/Plugins/Federation/Peer/Favorites', {}, expected=401, raw=True)
            def favorite_ids(headers):
                data = qa.request(base, '/Plugins/Federation/FriendFavorites', headers)
                return [i for section in data.get('sections') or [] for i in section.get('itemIds') or []]
            local = item_id.replace('-', '').lower()
            qa.wait_for(lambda: local in favorite_ids(viewer) or None, 'Friend favorite not shown to the viewer')
            data = qa.request(base, '/Plugins/Federation/FriendFavorites', viewer)
            qa.check(data['sections'][0]['name'] == settings['RemoteServers'][0]['Name'], 'Favorites section is not named after the friend')
            qa.check('qa-admin' not in json.dumps(data), 'Favorites reveal who favorited')
            qa.check(qa.request(source_base, f'/Plugins/Federation/Friends/{source_friend}/RemoteUserRule', source_admin,
                {'RemoteUserId':viewer_id,'Mode':'AllLibraries','BlockedItemIds':[native['Id']]})['success'], 'Per-item block failed')
            qa.wait_for(lambda: viewer_sees() == (0, 0, 0) or None, 'Per-item block did not hide the title')
            qa.check(local not in favorite_ids(viewer), 'A hidden title is shown in the viewer\'s friends\' favorites')
            qa.check(local in favorite_ids(admin), 'Hiding from the viewer removed the favorite for the admin')
            # A title only some viewers may see has no shared path (Jellyfin calls it Virtual).
            qa.check(can_download(admin, admin_id), 'Download not offered on a title other viewers are blocked from')
            # The friend is set to Proxy here, so the file comes through this server (200), not by redirect.
            qa.check(no_redirect(base, f'/Items/{item_id}/Download', {**admin, 'Range': 'bytes=0-99'})[0] in (200, 206), 'Admin download of a per-viewer title failed')
            qa.check(qa.request(source_base, f'/Plugins/Federation/Friends/{source_friend}/RemoteUserRule', source_admin,
                {'RemoteUserId':viewer_id,'Mode':'AllLibraries'})['success'], 'Viewer restore failed')
            qa.wait_for(lambda: viewer_sees() == (1, 1, 1) or None, 'Unblocked viewer did not get the title back')
            qa.request(source_base, '/Plugins/Federation/Settings/Favorites', source_admin, {'ShareFavoritesWithFriends':False,'ShowFriendsFavorites':True})
            qa.wait_for(lambda: (refreshed() and not favorite_ids(admin)) or None, 'Friend favorites still shown after the friend stopped sharing them')
            qa.request(source_base, '/Plugins/Federation/Settings/Favorites', source_admin, {'ShareFavoritesWithFriends':True,'ShowFriendsFavorites':True})
            qa.wait_for(lambda: (refreshed() and local in favorite_ids(admin)) or None, 'Friend favorites did not come back')
            qa.request(base, '/Plugins/Federation/Settings/Favorites', admin, {'ShareFavoritesWithFriends':True,'ShowFriendsFavorites':False})
            qa.check(not favorite_ids(viewer), 'Friends\' favorites shown after this server turned them off')
            qa.request(base, '/Plugins/Federation/Settings/Favorites', admin, {'ShareFavoritesWithFriends':True,'ShowFriendsFavorites':True})
            print('PEER PASS: friends\' favorites: titles only, per viewer visibility, owner and receiver switches', flush=True)
            stage = 'friends\' viewers on the owner\'s dashboard'
            receiver_name = source_settings['RemoteServers'][0]['Name']
            native_id = native['Id'].replace('-', '').lower()
            def owner_view():
                sessions = qa.request(source_base, '/Sessions', source_admin)
                return next((s for s in sessions if (s.get('NowPlayingItem') or {}).get('Id', '').replace('-', '').lower() == native_id), None)
            ticks = 10_000_000
            play = {'ItemId': item_id, 'MediaSourceId': item_id, 'PlaySessionId': 'qa-play-1', 'PositionTicks': 30 * ticks,
                'PlayMethod': 'DirectPlay', 'CanSeek': True, 'IsPaused': False}
            qa.request(base, '/Sessions/Playing', viewer, play, expected=204)
            shown = qa.wait_for(owner_view, 'Friend\'s viewer not shown on the owner\'s dashboard')
            qa.check(shown['UserName'] == f'qa-viewer ({receiver_name})', f'Friend viewer labelled {shown.get("UserName")!r}')
            qa.check(shown.get('UserId') in (None, '', '00000000000000000000000000000000', '00000000-0000-0000-0000-000000000000'), 'Friend viewer was tied to a local user')
            qa.check(receiver_name in (shown.get('DeviceName') or ''), 'Device line does not say which friend')
            qa.check(abs(shown['PlayState']['PositionTicks'] - 30 * ticks) < 15 * ticks, 'Owner shows the wrong position')
            qa.check(shown['PlayState'].get('PlayMethod') in ('DirectPlay', 'DirectStream'), 'Owner shows the wrong play method')
            qa.request(base, '/Sessions/Playing/Progress', viewer, {**play, 'PositionTicks': 95 * ticks, 'IsPaused': True}, expected=204)
            qa.wait_for(lambda: (owner_view() or {}).get('PlayState', {}).get('IsPaused') or None, 'Pause not shown on the owner\'s dashboard')
            qa.check(abs(owner_view()['PlayState']['PositionTicks'] - 95 * ticks) < 2 * ticks, 'Seek not shown on the owner\'s dashboard')
            # The route is reported only once it has been observed, so fetch a
            # piece of the stream the way a player does, naming the play session.
            status, _, _ = no_redirect(base, f'/Videos/{item_id}/stream?static=true&mediaSourceId={item_id}&PlaySessionId=qa-play-1',
                {**viewer, 'Range': 'bytes=0-1023'})
            qa.check(status in (200, 206, 302), f'Player stream request answered {status}')
            # A TV app is offered the friend's original to play as stored (it
            # opens the copy's own address, or this server's static stream); the
            # Android phone app uses an authenticated static File request so
            # the player can seek the original without treating it as HLS.
            def app_source(client, device_id):
                login_header = {'Authorization': f'MediaBrowser Client="{client}", Device="Sandbox", DeviceId="{device_id}", Version="1"'}
                login = qa.request(base, '/Users/AuthenticateByName', login_header, {'Username':'qa-viewer','Pw':''})
                app = {'Authorization': login_header['Authorization'] + ', Token="' + login['AccessToken'] + '"'}
                profile = {'MaxStreamingBitrate': 120000000, 'DirectPlayProfiles': [{'Type': 'Video', 'Container': 'mkv', 'VideoCodec': native_video, 'AudioCodec': native_audio}],
                    'TranscodingProfiles': [{'Type': 'Video', 'Container': 'ts', 'Protocol': 'hls', 'VideoCodec': 'h264', 'AudioCodec': 'aac', 'Context': 'Streaming'}]}
                answer = qa.request(base, f'/Items/{item_id}/PlaybackInfo?userId={viewer_id}', app,
                    {'UserId': viewer_id, 'DeviceProfile': profile, 'EnableDirectPlay': True, 'EnableDirectStream': True, 'EnableTranscoding': True})
                return app, answer['MediaSources'][0]
            # Direct mode: there the plugin describes the source per app. (In
            # Proxy mode Jellyfin builds it from the item's own address.)
            def set_mode(mode):
                current = qa.request(base, '/Plugins/Federation/Configuration', admin)
                current['RemoteServers'][0]['StreamingMode'] = mode
                qa.request(base, '/Plugins/Federation/Configuration', admin, current)
                refreshed()
            set_mode('Direct')
            tv, tv_source = app_source('Jellyfin Android TV', 'peer-qa-tv')
            qa.check(tv_source.get('SupportsDirectPlay') is True, f'TV app is not offered the original to play as stored: {tv_source.get("SupportsDirectPlay")}')
            qa.check(not tv_source.get('TranscodingUrl'), 'TV app was given a conversion address for a title it plays as stored')
            qa.check(tv_source.get('IsRemote') and '/Plugins/Federation/DirectStream/' in (tv_source.get('Path') or ''), 'TV app\'s direct address is not the friend\'s stream gateway')
            _, tv_bytes = qa.request(*target(tv_source['Path']), {'Range': 'bytes=137-648'}, expected=206, raw=True)
            qa.check(tv_bytes == payload[137:649], 'TV app\'s direct address did not serve the original')
            status, _, _ = no_redirect(base, f'/Videos/{item_id}/stream?static=true&mediaSourceId={tv_source["Id"]}', {**tv, 'Range': 'bytes=0-1023'})
            qa.check(status in (200, 206, 302), f'TV app\'s direct request answered {status}')
            for client in ('Jellyfin Android', 'Jellyfin for Android'):
                phone, phone_source = app_source(client, 'peer-qa-phone-' + client.replace(' ', '-'))
                qa.check(phone_source.get('SupportsDirectPlay') is True and phone_source.get('Protocol') == 'File',
                    'Android phone was not offered an authenticated static original')
                qa.check(not phone_source.get('TranscodingUrl') and '/DirectStream/' not in phone_source.get('Path', ''),
                    'Android phone received a raw gateway or unnecessary conversion')
                status, headers, _ = no_redirect(base, f'/Videos/{item_id}/stream?static=true&mediaSourceId={phone_source["Id"]}', {**phone, 'Range': 'bytes=137-648'})
                qa.check(status == 302, f'Android static request did not redirect to owner (HTTP {status})')
                owner, location = target(headers['Location'])
                qa.check(owner == source_base and '/Plugins/Federation/DirectStream/' in location, 'Wrong original source')
                _, phone_bytes = qa.request(owner, location, {'Range': 'bytes=137-648'}, expected=206, raw=True)
                qa.check(phone_bytes == payload[137:649], 'Android static seek bytes differ from original')
            print('PHONE PASS: direct owner redirect and exact seek for both Android identities', flush=True)
            set_mode('Proxy')
            # Native players can use Path itself, not just /Videos/.../stream.
            # A server-side loopback address is the TV's own loopback, not ours.
            for client in ('Moonfin for Android TV', 'Moonfin for Android', 'Jellyfin Android TV', 'Findroid', 'Wholphin', 'Litefin', 'Kodi'):
                app, native_source = app_source(client, 'peer-qa-proxy-' + client.replace(' ', '-'))
                qa.check(native_source.get('SupportsDirectPlay') is True, f'{client}: compatible proxy source is not direct playable')
                qa.check(not native_source.get('TranscodingUrl'), f'{client}: unnecessary conversion')
                video = next(s for s in native_source['MediaStreams'] if s['Type'] == 'Video')
                sound = next(s for s in native_source['MediaStreams'] if s['Type'] == 'Audio')
                qa.check(video['Codec'] == native_video and sound['Codec'] == native_audio, f'{client}: original codecs not advertised')
                path = native_source.get('Path') or ''
                qa.check(path.startswith(base + '/Plugins/Federation/Stream?'), f'{client}: proxy path uses a server-only address')
                _, original = qa.request(*target(path), {'Range': 'bytes=137-648'}, expected=206, raw=True)
                qa.check(original == payload[137:649], f'{client}: proxy direct-play bytes differ')
                # Moonfin's native resolver uses this route for same-server
                # sources (and for remote paths it cannot open).
                status, headers, static_bytes = no_redirect(base,
                    f'/Videos/{item_id}/stream?Static=true&MediaSourceId={native_source["Id"]}',
                    {**app, 'Range': 'bytes=137-648'})
                qa.check(status == 206, f'{client}: static-file seek answered HTTP {status}, expected 206')
                qa.check(static_bytes == payload[137:649], f'{client}: static-file seek returned the wrong bytes')
            print('PEER PASS: TV and native apps get original bytes in Direct and Proxy modes; Android phone app follows the authenticated static route', flush=True)
            connection = qa.request(base, '/Plugins/Federation/Playback/Connection', viewer)
            qa.check(connection.get('federated') and connection.get('friend') == settings['RemoteServers'][0]['Name'], f'Playback Info connection wrong: {connection}')
            qa.check(connection.get('route') in ('direct', 'relay') and connection.get('routeText'), 'Playback Info has no route')
            qa.check(connection.get('friendHardware'), 'Playback Info lacks the friend\'s shared hardware')
            qa.request(base, f'/Plugins/Federation/Playback/Connection?itemId={native_id}', viewer, expected=404, raw=True)
            qa.request(base, '/Sessions/Playing/Stopped', viewer, {**play, 'PositionTicks': 96 * ticks}, expected=204)
            qa.wait_for(lambda: owner_view() is None or None, 'Friend viewer still shown after stopping')
            qa.request(source_base, '/Plugins/Federation/Peer/Viewers', {}, {'Key': 'x', 'ItemId': native['Id']}, expected=401, raw=True)
            qa.request(source_base, '/Plugins/Federation/Peer/Hardware', {}, expected=401, raw=True)
            hardware = qa.request(base, '/Plugins/Federation/Settings/Hardware', admin)
            qa.check(hardware['friends'] and hardware['friends'][0]['hardware'], 'Friend hardware not listed for the admin')
            # A viewer the owner blocked from the title is never shown.
            qa.check(qa.request(source_base, f'/Plugins/Federation/Friends/{source_friend}/RemoteUserRule', source_admin,
                {'RemoteUserId':viewer_id,'Mode':'AllLibraries','BlockedItemIds':[native['Id']]})['success'], 'Per-item block failed')
            qa.wait_for(lambda: viewer_sees() == (0, 0, 0) or None, 'Per-item block did not hide the title')
            try:
                qa.request(base, '/Sessions/Playing', viewer, {**play, 'PlaySessionId': 'qa-play-blocked'}, expected=204)
            except RuntimeError:
                pass  # Jellyfin may refuse the report itself; either way nothing may reach the owner.
            time.sleep(4)
            qa.check(owner_view() is None, 'A viewer the owner blocked from the title is shown on its dashboard')
            qa.request(base, '/Sessions/Playing', admin, {**play, 'PlaySessionId': 'qa-play-2'}, expected=204)
            qa.wait_for(lambda: (owner_view() or {}).get('UserName', '').startswith('qa-admin') or None, 'Admin viewer not shown on the owner\'s dashboard')
            qa.request(base, '/Sessions/Playing/Stopped', admin, {**play, 'PlaySessionId': 'qa-play-2'}, expected=204)
            qa.check(qa.request(source_base, f'/Plugins/Federation/Friends/{source_friend}/RemoteUserRule', source_admin,
                {'RemoteUserId':viewer_id,'Mode':'AllLibraries'})['success'], 'Viewer restore failed')
            qa.wait_for(lambda: viewer_sees() == (1, 1, 1) or None, 'Unblocked viewer did not get the title back')
            qa.request(source_base, '/Plugins/Federation/Settings/Viewers', source_admin, {'ShareViewersWithFriends': True, 'ShowFriendsViewers': False})
            qa.request(base, '/Sessions/Playing', viewer, {**play, 'PlaySessionId': 'qa-play-3'}, expected=204)
            qa.wait_for(lambda: (qa.request(base, '/Plugins/Federation/Playback/Connection', viewer).get('federated')) or None, 'Viewer not playing')
            time.sleep(4)
            qa.check(owner_view() is None, 'Friend viewer shown although the owner turned it off')
            qa.request(base, '/Sessions/Playing/Stopped', viewer, {**play, 'PlaySessionId': 'qa-play-3'}, expected=204)
            qa.request(source_base, '/Plugins/Federation/Settings/Viewers', source_admin, {'ShareViewersWithFriends': True, 'ShowFriendsViewers': True})
            print('PEER PASS: friends\' viewers show on the owner\'s dashboard (name (friend), position, pause, stop), not for blocked viewers or with the owner\'s switch off; Playback Info connection; hardware shared', flush=True)
        stage = 'disable source'
        settings = qa.request(base, '/Plugins/Federation/Configuration', admin)
        toggle = f'/Plugins/Federation/Servers/{friend}?setEnabled='
        qa.request(base, toggle + 'false', admin, settings['RemoteServers'][0], method='PUT')
        qa.request(base, old_proxy_path, viewer, expected=403, raw=True)
        refreshed()
        qa.check(not movies(base, admin) and not movies(base, viewer), 'Disabled source remains visible')
        qa.request(base, toggle + 'true', admin, settings['RemoteServers'][0], method='PUT')
        qa.wait_for(refreshed, 'Reenabled source did not return')
        resume_path = None
        if not OLD_SOURCE:
            stage = 'pre-restart device download'
            # Use a new viewer so the owner cannot reuse an earlier download permit.
            qa.request(base, '/Users/New', admin, {'Name': 'qa-resume'})
            resume_login = qa.request(base, '/Users/AuthenticateByName', auth_header, {'Username': 'qa-resume', 'Pw': ''})
            qa.check(not resume_login['User']['Policy']['IsAdministrator'], 'Resume viewer is elevated')
            resume_viewer = {'Authorization': 'MediaBrowser Token="' + resume_login['AccessToken'] + '"'}
            set_mode('Direct')
            status, headers, _ = no_redirect(base, f'/Items/{item_id}/Download', resume_viewer)
            qa.check(status == 302, 'Could not get a device download before restart')
            location = headers['Location']
            parts = urllib.parse.urlsplit(location)
            query = urllib.parse.parse_qs(parts.query)
            qa.check(parts.netloc == f'{names[0]}:8096' and parts.path.startswith('/Plugins/Federation/DirectStream/')
                and query.get('download') == ['true'] and query.get('token'), 'Restart download did not redirect to the owner')
            resume_path = path_only(location)
            prefix_headers, prefix = qa.request(source_base, resume_path, {'Range': 'bytes=0-136'}, expected=206, raw=True)
            qa.check(prefix_headers.get('Content-Range') == f'bytes 0-136/{len(payload)}' and prefix == payload[:137],
                'Wrong pre-restart download range')
            # The saved direct URL belongs to the owner; keep the receiver in
            # Proxy mode for the existing offline and playback recovery checks.
            set_mode('Proxy')
        cache = list(config.rglob('federation-cache.json'))[0]
        snapshot = json.loads(cache.read_text())
        stage = 'owner stop and receiver outage probes'
        qa.run(['podman','stop','-t','2',names[0]])
        for _ in range(2): qa.request(base, '/Plugins/Federation/Availability/Rescan', admin, {})
        # Since 0.0.184 titles already in the library are kept while their server
        # is offline (they come back without churn). Since 0.0.227 library lists
        # leave them out on the server, so pages stay full in every app.
        qa.wait_for(lambda: not movies(base, viewer), 'Offline source titles are still listed', 40)
        qa.check(qa.request(base, f'/Items/{item_id}?userId={viewer_id}', viewer)['Id'] == item_id, 'Offline source titles were dropped from the library')
        refreshed()
        qa.check(json.loads(cache.read_text())==snapshot, 'Outage erased cached catalog')
        stage = 'owner restart and public API readiness'
        qa.run(['podman','start',names[0]])
        source_base = 'http://' + qa.run(['podman', 'port', names[0], '8096/tcp'])
        qa.wait_for(lambda: qa.request(source_base, '/System/Info/Public'), 'Source restart failed')
        stage = 'receiver recovery after owner restart'
        def listed_again():
            # Lists leave the titles out until a check has seen the server again.
            qa.request(base, '/Plugins/Federation/Availability/Rescan', admin, {})
            return movies(base, viewer)
        recovered = qa.wait_for(listed_again, 'Source titles did not return')
        qa.check(recovered[0]['Id']==item_id, 'Recovery changed identity')
        # A listed title does not guarantee the owner's media can be served yet.
        def playable_again():
            qa.request(base, '/Plugins/Federation/Availability/Rescan', admin, {})
            return qa.request(base, f'/Items/{item_id}/PlaybackInfo', viewer).get('MediaSources') or None
        sources = qa.wait_for(playable_again, 'Recovered source never became playable')
        recovered_path = proxy_path(sources[0]['Path'])
        def recovered_playback():
            _, body = qa.request(base, recovered_path, viewer, raw=True)
            return body == payload or None
        qa.wait_for(recovered_playback, 'Recovery playback failed or Jellyfin did not finish stream initialization')
        print('PEER PASS: viewer-only revocation, old URL denial, disabled/offline hiding, catalog retention and stable-ID Proxy playback recovery', flush=True)
        if resume_path:
            # Public system info may answer before media streaming is ready.
            # Now fetch from the saved owner URL without asking for a new permit.
            stage = 'device download resume after owner restart'
            suffix_headers, suffix_bytes = qa.request(source_base, resume_path, {'Range': 'bytes=137-'}, expected=206, raw=True)
            qa.check(suffix_headers.get('Content-Range') == f'bytes 137-{len(payload) - 1}/{len(payload)}'
                and prefix + suffix_bytes == payload, 'Restart changed the resumed download')
            print('PEER PASS: device download resumed on its original URL after source restart; byte-identical file', flush=True)
        if not OLD_SOURCE:
            # Last: a server download replaces the friend's title with the local file.
            stage = 'server downloads land in the chosen library'
            (config / 'qa-movies').mkdir()
            qa.request(base, '/Library/VirtualFolders?name=QA%20Movies&collectionType=movies&refreshLibrary=false', admin,
                {'LibraryOptions':{'PathInfos':[{'Path':'/config/qa-movies'}],'EnableRealtimeMonitor':False,'EnableInternetProviders':False}}, expected=204)
            destinations = qa.request(base, '/Plugins/Federation/Download/Destinations', admin)
            qa.check(destinations['defaultDestination'] == 'auto', 'Default destination is not the matching library')
            qa.check(any(o['id'] == 'library:QA Movies' and o['path'] == '/config/qa-movies' for o in destinations['options']), 'QA Movies not offered')
            qa.check(not any('/plugins/' in o['path'].lower() for o in destinations['options']), 'The plugin\'s own folders are offered')
            qa.request(base, '/Plugins/Federation/Download/Destinations', viewer, expected=403, raw=True)
            qa.request(base, '/Plugins/Federation/Settings/DownloadDestination', admin, {'Destination': 'library:Nope'}, expected=400, raw=True)
            def finished(operation):
                def check():
                    progress = qa.request(base, f'/Plugins/Federation/Download/Progress/{operation}', admin)
                    return progress if progress.get('isComplete') else None
                done = qa.wait_for(check, 'Server download did not finish')
                qa.check(done.get('success'), f'Server download failed: {done.get("status")}')
            started = qa.request(base, '/Plugins/Federation/Download', admin, {'ItemId': item_id})
            finished(started['operationId'])
            landed = config / 'qa-movies' / 'QA Peer (2026)' / 'QA Peer (2026).mkv'
            qa.check(landed.exists() and landed.read_bytes() == payload, 'Download did not land as Movies/Name (Year)/Name (Year).mkv')
            qa.check(not list((config / 'qa-movies').rglob('*.partial')), 'A partial file was left behind')
            started = qa.request(base, '/Plugins/Federation/Browse/Download', admin, {'ServerId': friend, 'ItemId': native['Id'],
                'Name': 'QA Peer', 'Type': 'Movie', 'Year': 2026, 'Destination': 'folder:QA Friends'})
            finished(started['operationId'])
            fresh = config / 'QA Friends' / 'QA Peer (2026)' / 'QA Peer (2026).mkv'
            qa.check(fresh.exists() and fresh.read_bytes() == payload, 'New-folder download did not land beside the Movies folder')
            folders = qa.request(base, '/Library/VirtualFolders', admin)
            qa.check(any(f['Name'] == 'QA Friends' and '/config/QA Friends' in (f.get('Locations') or []) for f in folders), 'The new folder did not become a library')
            started = qa.request(base, '/Plugins/Federation/Browse/Download', admin, {'ServerId': friend, 'ItemId': native['Id'],
                'Name': 'QA Peer', 'Type': 'Movie', 'Year': 2026, 'Destination': 'library:QA Movies'})
            finished(started['operationId'])
            qa.check((config / 'qa-movies' / 'QA Peer (2026)' / f'QA Peer (2026) - {settings["RemoteServers"][0]["Name"]}.mkv').exists(),
                'A second copy was not saved as a version')
            refused = qa.request(base, '/Plugins/Federation/Browse/Download', admin, {'ServerId': friend, 'ItemId': native['Id'],
                'Name': 'QA Peer', 'Destination': 'folder:../escape'}, expected=400)
            qa.check(not refused.get('success'), 'An escaping folder was accepted')
            print('PEER PASS: server downloads go to the matching library as Name (Year)/Name (Year).ext, to a new folder made into a library, a second copy as a version; bad destinations refused', flush=True)
    except Exception as e:
        detail = str(e) if isinstance(e, (RuntimeError, KeyError)) else type(e).__name__
        raise RuntimeError(f'{stage}: {detail}. Private fixture retained at {work}; do not publish logs.') from None
    finally:
        for name in reversed(created):
            subprocess.run(['podman','stop','-t','2',name], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            subprocess.run(['podman','rm',name], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        subprocess.run(['podman','network','rm',network], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        print('PEER: isolated containers cleaned up; production untouched', flush=True)

if __name__ == '__main__':
    smoke()
