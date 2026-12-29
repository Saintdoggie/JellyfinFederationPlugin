#!/usr/bin/env python3
"""Two encodes, one title, one failed native play and a fresh Auto request."""
import argparse
import json
from urllib.parse import urlsplit

import federation_metadata_smoke as qa
from federation_peer_smoke import no_redirect
from federation_standby_smoke import smoke


def native_retry(receiver, friends, item, movie, offline, rescan):
    base = receiver['base']
    auth = {'Authorization': 'MediaBrowser Client="Jellyfin Android TV", Device="Sandbox", DeviceId="retry-tv", Version="1"'}
    login = qa.request(base, '/Users/AuthenticateByName', auth, {'Username': 'qa-viewer', 'Pw': ''})
    viewer = {'Authorization': 'MediaBrowser Token="' + login['AccessToken'] + '"'}
    profile = {'MaxStreamingBitrate': 80000000, 'TranscodingProfiles': [], 'SubtitleProfiles': [],
               'CodecProfiles': [], 'ContainerProfiles': [],
               'DirectPlayProfiles': [{'Type': 'Video', 'Container': 'mp4', 'VideoCodec': 'h264', 'AudioCodec': 'aac'}]}
    body = {'UserId': receiver['viewer_id'], 'DeviceProfile': profile, 'MaxStreamingBitrate': 80000000,
            'IsPlayback': True, 'EnableDirectStream': True, 'EnableDirectPlay': True}
    path = '/Items/' + item + '/PlaybackInfo'
    files = [movie, movie.parent.parent / 'alternate' / movie.name]
    qa.check(files[0].stat().st_size != files[1].stat().st_size, 'Copies must have different encodings')

    def select(info):
        source = next(s for s in info['MediaSources'] if s['Id'] == item)
        location = urlsplit(source['Path'])
        at = next(i for i, host in enumerate(friends) if urlsplit(host['host']).netloc == location.netloc)
        qa.check(source['SupportsDirectPlay'] and '/DirectStream/' in location.path, 'Expected playable owner source')
        return at, location

    def read(index, location):
        status, _, received = no_redirect(friends[index]['base'], location.path + '?' + location.query,
                                          {'Range': 'bytes=819200-827391'})
        with files[index].open('rb') as content:
            content.seek(819200)
            qa.check(status == 206 and len(received) == 8192 and received == content.read(8192), 'Wrong encoding or offset')

    original = qa.request(base, path, viewer, body)
    first, url = select(original)
    read(first, url)
    play = {'ItemId': item, 'PlaySessionId': original['PlaySessionId'], 'MediaSourceId': item,
            'PlayMethod': 'DirectPlay', 'AudioStreamIndex': 1, 'SubtitleStreamIndex': -1}
    ticks = 321234567
    qa.request(base, '/Sessions/Playing', viewer, play, expected=204)
    qa.request(base, '/Sessions/Playing/Progress', viewer, dict(play, PositionTicks=ticks), expected=204)
    if offline:
        qa.run(['podman', 'stop', '-t', '1', friends[first]['name']])
    if offline and rescan:
        for _ in range(3):
            qa.request(base, '/Plugins/Federation/Availability/Rescan', receiver['admin'], {})
        status, headers, received = no_redirect(base, f'/Videos/{item}/stream?Static=true&MediaSourceId={item}',
                                               {**viewer, 'Range': 'bytes=819200-827391'})
        qa.check(status == 503 and not headers.get('Location') and not headers.get('Content-Range'),
                 'Old offset must not redirect or switch encodings')
        if received:
            qa.check('json' in headers.get('Content-Type', '') and json.loads(received).get('status') == 503,
                     'Expected only a Jellyfin problem response')
        print('OLD OFFSET 503 would change owner False, error response only', flush=True)
    qa.request(base, '/Sessions/Playing/Stopped', viewer, dict(play, Failed=True, PositionTicks=ticks), expected=204)
    fresh = qa.request(base, path, viewer, dict(body, StartTimeTicks=ticks))
    other, url = select(fresh)
    qa.check(fresh['PlaySessionId'] != original['PlaySessionId'] and other != first, 'Fresh play selected failed owner')
    read(other, url)
    status, headers, _ = no_redirect(base, f'/Videos/{item}/stream?Static=true&MediaSourceId={item}',
                                     {**viewer, 'Range': 'bytes=819200-827391'})
    qa.check(status in (302, 307) and urlsplit(headers['Location']).netloc == url.netloc, 'Seek went to wrong owner')
    print(f'NATIVE RETRY PASS owner offline={offline}, new Auto selected other encode, exact range verified', flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--keep-online', action='store_true', help='Report a failure while the owner still answers')
    parser.add_argument('--rescan', action='store_true', help='Mark the owner offline and check the old offset before retry')
    args = parser.parse_args()
    smoke(recovery=lambda *fixture: native_retry(*fixture, not args.keep_online, args.rescan),
          mode='Direct', isolated=True, alternate_encode=True)
