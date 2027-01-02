#!/usr/bin/env python3
"""Measure play to decoded frame in three disposable Jellyfin servers.

Run at the root of the checkout with rootless Podman and tc netem on Linux.
This simulates a TV protocol exchange. No live server or account is required.
"""
import argparse
import gzip
import ipaddress
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import time
import urllib.parse
import zipfile

os.environ.setdefault('JELLYFIN_TEST_IMAGE', 'docker.io/jellyfin/jellyfin:12.4')
import federation_metadata_smoke as qa
import federation_standby_smoke as lab
from federation_peer_smoke import no_redirect


def run(*args):
    result = subprocess.run(args, text=True, capture_output=True, timeout=25)
    qa.check(result.returncode == 0, 'Check rootless Podman, nsenter and tc netem')
    return result.stdout.strip()


def namespace(name):
    qa.check(re.fullmatch(r'fed-standby-(one|two|receiver)-[a-f0-9]{10}', name), 'Unexpected fixture name')
    pid = run('podman', 'inspect', '--format', '{{.State.Pid}}', name)
    ns = '/proc/' + pid + '/ns/net'
    qa.check(int(pid) > 1 and os.readlink(ns) != os.readlink('/proc/self/ns/net'),
             'Refusing non-fixture network namespace')
    return ['podman', 'unshare', 'nsenter', '--net=' + ns]


def shape(peer, ms, rate):
    cmd = namespace(peer['name']) + ['tc', 'qdisc']
    run(*cmd, 'replace', 'dev', 'eth0', 'root', 'netem', 'delay', str(ms) + 'ms',
        'rate', str(rate) + 'mbit', 'limit', '2000')
    qa.check('netem' in run(*cmd, 'show', 'dev', 'eth0'), 'Traffic shaping did not take effect')


# Published host ports can skip the shaped interface. The test player enters
# the isolated receiver namespace. It never forwards the viewer login to an
# owner. Keep URLs out of command lines, exceptions and results.
PEER_READER = """
import http.client, sys
conn = http.client.HTTPConnection(sys.stdin.readline().strip(), 8096, timeout=35)
r = sys.stdin.readline().strip()
conn.request('GET', sys.stdin.read(), headers={'Range': r} if r else {})
response = conn.getresponse()
if response.status != (206 if r else 200): sys.exit(1)
sys.stdout.buffer.write(response.read(16 * 1024**2))
"""


class Routes:
    def __init__(self, receiver, friends, viewer):
        self.base = receiver['base']
        self.viewer = viewer
        self.friends = friends
        self.command = namespace(receiver['name']) + [sys.executable, '-c', PEER_READER]
        self.ips = []
        for peer in friends:
            ip = run('podman', 'inspect', '--format', '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}',
                     peer['name'])
            qa.check(ipaddress.ip_address(ip).is_private, 'Owner outside fixture network')
            self.ips.append(ip)

    def owner(self, url):
        return next((i for i, f in enumerate(self.friends) if url.startswith(f['host'] + '/')), None)

    def read_peer(self, index, path, byte_range=''):
        qa.check(path.startswith('/') and not path.startswith('//'), 'Unexpected peer path')
        payload = '\n'.join([self.ips[index], byte_range, path]).encode()
        p = subprocess.run(self.command, input=payload, capture_output=True, timeout=40)
        qa.check(p.returncode == 0, 'Peer transfer failed')
        return p.stdout

    def read(self, url, accept_gzip=False, stats=None):
        owner = self.owner(url)
        if owner is not None:
            return self.read_peer(owner, url[len(self.friends[owner]['host']):])
        path = url.removeprefix(self.base) if url.startswith(self.base + '/') else url
        qa.check(path.startswith('/') and not path.startswith('//'), 'Unrecognized fixture route')
        headers = {**self.viewer, 'Accept-Encoding': 'gzip' if accept_gzip else 'identity'}
        received, data = qa.request(self.base, path, headers, raw=True)
        coding = next((v for k, v in received.items() if k.lower() == 'content-encoding'), 'identity')
        qa.check(coding == 'identity' or (accept_gzip and coding == 'gzip'), 'Unexpected encoding')
        text = gzip.decompress(data) if coding == 'gzip' else data
        if stats is not None:
            stats.update(playlist_encoding=coding, wire_bytes=len(data), playlist_bytes=len(text))
        return text


def negotiate(receiver, item, viewer, mode):
    # Native apps can enable all three modes, send the rate twice and omit
    # IsPlayback. Retain the original forced-conversion control as well.
    direct = mode not in ('forced', 'resume')
    cap = 80_000_000 if mode in ('direct', 'tracks') else 3_000_000
    originals = [{'Container': 'mkv,mp4,mov,webm,ts,m4v', 'Type': 'Video', 'VideoCodec': 'h264,hevc,vp9,av1',
                  'AudioCodec': 'aac,mp3,ac3,eac3,opus,flac'}] if direct else []
    profiles = [{'Type': 'Video', 'Context': 'Streaming', 'Container': container,
                 'VideoCodec': 'h264', 'AudioCodec': 'aac', 'Protocol': 'hls', 'MaxAudioChannels': '2',
                 'CopyTimestamps': False, 'EnableSubtitlesInManifest': True} for container in ('ts', 'mp4')]
    profile = {'MaxStreamingBitrate': cap, 'MaxStaticBitrate': cap, 'DirectPlayProfiles': originals,
               'TranscodingProfiles': profiles, 'SubtitleProfiles': [], 'CodecProfiles': [], 'ContainerProfiles': []}
    body = {'UserId': receiver['viewer_id'], 'DeviceProfile': profile, 'MaxStreamingBitrate': cap,
            'EnableDirectPlay': direct, 'EnableDirectStream': direct, 'EnableTranscoding': True,
            'AllowVideoStreamCopy': direct, 'AllowAudioStreamCopy': direct, 'AutoOpenLiveStream': True}
    query = {'userId': receiver['viewer_id'], 'maxStreamingBitrate': cap}
    if mode == 'tracks':
        body.update(AudioStreamIndex=1, SubtitleStreamIndex=-1)
        query.update(audioStreamIndex=1, subtitleStreamIndex=-1)
    if mode == 'resume':
        body['StartTimeTicks'] = query['startTimeTicks'] = 452500000
    info = qa.request(receiver['base'], '/Items/' + item + '/PlaybackInfo?' + urllib.parse.urlencode(query),
                      viewer, body)
    source = next(s for s in info['MediaSources'] if s['Id'].replace('-', '') == item.replace('-', ''))
    return info, source, cap


def decode(receiver, data):
    result = subprocess.run(['podman', 'exec', '-i', receiver['name'], '/usr/lib/jellyfin-ffmpeg/ffmpeg',
                             '-v', 'error', '-nostdin', '-threads', '2', '-probesize', '256k', '-analyzeduration',
                             '200000', '-i', 'pipe:0', '-map', '0:v:0', '-frames:v', '1', '-f', 'framehash', 'pipe:1'],
                            input=data, capture_output=True, timeout=20)
    qa.check(result.returncode == 0 and re.search(rb'(?m)^0,\s+', result.stdout), 'Could not decode first video frame')


def urls(data):
    return [line.strip() for line in data.decode().splitlines() if line and not line.startswith('#')]


def play(receiver, item, movie, routes, stats, args):
    start = time.perf_counter()

    def now():
        return round(time.perf_counter() - start, 3)

    info, source, cap = negotiate(receiver, item, routes.viewer, args.mode)
    stats.update(info_s=now(), offers=len(info['MediaSources']), input_bps=source.get('Bitrate'))
    original = args.mode in ('direct', 'tracks') or (args.mode == 'limited' and not source.get('TranscodingUrl'))
    method = 'DirectPlay' if original else 'Transcode'
    if original:
        qa.check(source.get('SupportsDirectPlay'), 'No original available')
        byte_range = 'bytes=0-1048575'
        status, headers, data = no_redirect(routes.base, f"/Videos/{item}/stream?Static=true&MediaSourceId={source['Id']}",
                                            dict(routes.viewer, Range=byte_range))
        stats.update(redirect_s=now(), over_budget=(source.get('Bitrate') or 0) > cap)
        qa.check(status == 302, 'Expected a redirect to the authorized owner')
        target = headers['Location']
        owner = routes.owner(target)
        qa.check(owner is not None, 'The player could not reach the owner')
        data = routes.read_peer(owner, target[len(routes.friends[owner]['host']):], byte_range)
        with movie.open('rb') as expected:
            qa.check(len(data) == 1048576 and data == expected.read(1048576), 'Incorrect original range')
        stats.update(owner_direct=True, owner=owner + 1, first_mib_s=now())
        decode(receiver, data)
        stats.update(frame_s=now())
    else:
        master_url = source['TranscodingUrl']
        # The TV seeks in the timeline after opening the master.
        if args.mode == 'resume':
            master_url = re.sub(r'(?i)([?&])StartTimeTicks=\d+&', r'\1', master_url)
            master_url = re.sub(r'(?i)&StartTimeTicks=\d+$', '', master_url)
        master = urls(routes.read(master_url, args.gzip))
        stats.update(master_s=now(), variants=len(master))
        playlist = routes.read(master[0], args.gzip, stats)
        stats.update(playlist_s=now())
        chunks = urls(playlist)
        durations = [float(x) for x in re.findall(r'#EXTINF:([\d.]+)', playlist.decode())]
        position = 45.25 if args.mode == 'resume' else 0
        index = 0
        ends = durations[0]
        while ends <= position:
            index += 1
            ends += durations[index]
        qa.check(len(chunks) == len(durations) and len(chunks) >= index + args.segments, 'Missing VOD segments')
        owner = routes.owner(chunks[index])
        stats.update(owner_direct=owner is not None, owner=owner + 1 if owner is not None else None,
                     first_index=index, first_duration=durations[index], total_segments=len(chunks))
        remaining = ends - position
        stalls = 0.0
        for n in range(index, index + args.segments):
            data = routes.read(chunks[n])
            qa.check(data and data[0] == 0x47, 'Expected an MPEG-TS video segment')
            if n == index:
                stats.update(segment_s=now(), first_bytes=len(data))
                decode(receiver, data)
                stats.update(frame_s=now())
                end = stats['frame_s'] + remaining
            else:
                arrival = now()
                stalls += max(0, arrival - end)
                end = max(arrival, end) + durations[n]
                stats[f'seg{n-index+1}_s'] = arrival
        stats.update(buffer_margin_s=round(remaining + sum(durations[index+1:index+args.segments-1])
                                           - (now() - stats['frame_s']), 3), modeled_stall_s=round(stalls, 3))
    stats['method'] = method
    print('RESULT', json.dumps(stats), flush=True)
    session = {'ItemId': item, 'PlaySessionId': info['PlaySessionId'], 'MediaSourceId': source['Id'], 'PlayMethod': method}
    qa.request(routes.base, '/Sessions/Playing', routes.viewer, session, expected=204)
    qa.request(routes.base, '/Sessions/Playing/Stopped', routes.viewer, dict(session, PositionTicks=10000000), expected=204)


def test(receiver, friends, item, movie, args):
    header = {'Authorization': 'MediaBrowser Client="Moonfin for Android TV", Device="Fire TV Cube", DeviceId="qa-fire-cube", Version="3.1.1"'}
    session = qa.request(receiver['base'], '/Users/AuthenticateByName', header, {'Username': 'qa-viewer', 'Pw': ''})
    viewer = {'Authorization': 'MediaBrowser Token="' + session['AccessToken'] + '"',
              'User-Agent': 'Mozilla/5.0 (compatible; Moonfin/3.1.1)'}
    routes = Routes(receiver, friends, viewer)
    for ms, rate in args.link or [(7, 80), (135, 18), (175, 5)]:
        for index, peer in enumerate(friends):
            delay = args.alternate_ms if index == 1 and args.alternate_ms else ms
            shape(peer, delay, rate)
        start = time.perf_counter()
        routes.read_peer(0, '/System/Info/Public')
        measured = round(1000 * (time.perf_counter() - start))
        qa.check(measured >= ms * .80, 'The probe bypassed the shaped interface')
        print('PROBE', ms, measured, flush=True)
        for trial in range(args.trials):
            first, second = ms, args.alternate_ms or ms
            if args.reverse_after_warm and trial:
                # Move the bad route to the other owner after both metadata
                # and grants have been cached. Never shape the production host.
                if trial % 2:
                    second = args.reverse_after_warm
                else:
                    first = args.reverse_after_warm
                for peer, delay in zip(friends, (first, second)):
                    shape(peer, delay, rate)
            stats = dict(mode=args.mode, delay_ms=first, alternate_ms=second,
                         link_mbps=rate, http_probe_ms=measured if first == ms else None, trial=trial + 1)
            play(receiver, item, movie, routes, stats, args)
            if args.reverse_after_warm and trial:
                qa.check(stats.get('owner') == (1 if first == ms else 2), 'Auto chose the stalled owner')
            time.sleep(1)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('archive', type=Path)
    parser.add_argument('--link', type=int, action='append', nargs=2, metavar=('DELAY_MS', 'MBPS'))
    parser.add_argument('--trials', type=int, default=2)
    parser.add_argument('--alternate-ms', type=int, help='Override the second owner delay for a slow duplicate')
    parser.add_argument('--reverse-after-warm', type=int, metavar='SLOW_MS',
                        help='Warm both copies, then alternate the slow owner and require Auto to avoid it')
    parser.add_argument('--mode', choices=['forced', 'limited', 'direct', 'tracks', 'resume'], default='forced')
    parser.add_argument('--segments', type=int, choices=range(2, 21), default=3)
    parser.add_argument('--long-video', action='store_true', help='Use a two-hour synthetic playlist')
    parser.add_argument('--gzip', action=argparse.BooleanOptionalAction, default=True)
    args = parser.parse_args()
    if args.long_video and args.mode not in ('forced', 'resume'):
        parser.error('Use forced or resume with --long-video')
    if args.alternate_ms is not None and not 1 <= args.alternate_ms <= 10000:
        parser.error('Use 1 to 10000 ms for the second owner.')
    if not 1 <= args.trials <= 20 or any(not 1 <= ms <= 10000 or not 1 <= rate <= 10000 for ms, rate in args.link or []):
        parser.error('Use 1 to 20 trials, 1 to 10000 ms and 1 to 10000 Mbps.')
    if args.reverse_after_warm is not None:
        if (args.trials < 3 or args.alternate_ms is not None or not args.link
                or args.mode not in ('direct', 'tracks', 'limited') or args.long_video
                or not 1000 <= args.reverse_after_warm <= 10000
                or any(ms > 200 for ms, _ in args.link)):
            parser.error('Use 3+ trials, an explicit link of up to 200 ms, direct/tracks/limited mode and 1000–10000 ms for the slow owner.')
    with tempfile.TemporaryDirectory() as tmp:
        qa.REPO = Path(tmp)
        destination = qa.REPO/'bin/Release/net10.0/Jellyfin.Plugin.Federation.dll'
        destination.parent.mkdir(parents=True)
        with zipfile.ZipFile(args.archive) as archive:
            destination.write_bytes(archive.read(destination.name))
            print('VERSION', json.loads(archive.read('meta.json'))['version'], flush=True)
        tempfile.tempdir = tmp
        lab.smoke(recovery=lambda *params: test(*params, args), mkv=True, isolated=True, long_video=args.long_video)


if __name__ == '__main__':
    main()
