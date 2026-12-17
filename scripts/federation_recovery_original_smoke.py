#!/usr/bin/env python3
"""Disposable 3-server hard recovery. Run once with --mode Direct, once with --mode Proxy.

Optional --browser also exercises the real Web loader, player and Resume button
before the outage. It deliberately dispatches the media error event (a short
fixture may have buffered in full); the API stage really stops the selected host.
No live endpoints or supplied accounts. Uses only the standby smoke's sandbox.
"""
import argparse
from urllib.parse import parse_qs, urlsplit

import federation_metadata_smoke as qa
from federation_peer_smoke import no_redirect
from federation_standby_smoke import smoke


def browser_routes(friends):
    # The Direct gateway may be reached by redirect. Browser request routing
    # intercepts only the first hop, so map the sandbox hosts at resolution.
    rules = []
    for friend in friends:
        peer, published = urlsplit(friend['host']), urlsplit(friend['base'])
        qa.check(published.hostname == '127.0.0.1' and published.port, 'Expected a sandbox loopback port')
        rules.append(f'MAP {peer.hostname} {published.netloc}')
    return '--host-resolver-rules=' + ','.join(rules + ['MAP * ~NOTFOUND', 'EXCLUDE 127.0.0.1'])


def check_browser(receiver, friends, item):
    from playwright.sync_api import sync_playwright
    import federation_browser

    phase = 'launch'
    with sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=federation_browser.chrome_path(), headless=True,
                                     args=['--autoplay-policy=no-user-gesture-required', browser_routes(friends)])
        try:
            phase = 'web sign-in and plugin registration'
            page, _, _ = federation_browser.signed_in_page(browser, receiver['base'], 'qa-viewer')
            page.wait_for_function('window.__federationRecoveryManager && window.ApiClient.__federationLoadingHook')
            phase = 'standard Web playback'
            starts, stops, plans, negotiations = [], [], [], []

            def capture(request):
                if request.method != 'POST':
                    return
                path = urlsplit(request.url).path.lower()
                if path.endswith('/sessions/playing'):
                    starts.append(request.post_data_json)
                elif path.endswith('/sessions/playing/stopped'):
                    stops.append(request.post_data_json)
                elif path.endswith('/playback/recovery'):
                    plans.append(request.post_data_json)
                elif path.endswith('/playbackinfo'):
                    negotiations.append(request.post_data_json)

            page.on('request', capture)
            page.evaluate('id => window.__federationRecoveryManager.play({ids:[id],serverId:ApiClient.serverId()})', item)
            page.wait_for_function("Array.from(document.querySelectorAll('video')).some(v => v.currentTime > 5 && !v.paused)")
            phase = 'original error and offer'
            at = page.evaluate("""() => {
                const v = Array.from(document.querySelectorAll('video')).find(v => !v.paused);
                v.pause(); v.dispatchEvent(new Event('error')); return v.currentTime;
            }""")
            page.locator('#federation-recovery button').first.click(timeout=20000)
            phase = 'replacement at confirmed time'
            page.wait_for_function("at => Array.from(document.querySelectorAll('video')).some(v => v.currentTime > at + 1 && !v.paused)", arg=at, timeout=20000)
            phase = 'one stop, one fresh named start and matching confirmed position'
            qa.check(len(starts) == 2 and starts[0]['MediaSourceId'] == item and starts[1]['MediaSourceId']
                     and starts[1]['MediaSourceId'] != item and starts[1]['PlaySessionId']
                     and starts[1]['PlaySessionId'] != starts[0]['PlaySessionId'], 'Expected one new source and play session')
            qa.check(len(stops) == 1 and stops[0]['PlaySessionId'] == starts[0]['PlaySessionId'], 'Wrong old session stopped')
            qa.check(len(plans) == 2 and not plans[0].get('OfferId') and plans[1]['OfferId']
                     and not plans[0]['Slow'] and plans[0]['PlaySessionId'] == starts[0]['PlaySessionId'], 'Wrong offer redemption')
            ticks = plans[0]['PositionTicks']
            phase = 'exact position in offer, redemption and named negotiation'
            qa.check(0 < ticks <= round(at * 1e7) and at - ticks / 1e7 < 1 and ticks == plans[1]['PositionTicks'],
                     'Not the confirmed position')
            qa.check(len(negotiations) == 2 and negotiations[1]['MediaSourceId'] == starts[1]['MediaSourceId']
                     and negotiations[1]['StartTimeTicks'] == ticks, 'Expected one named negotiation')
            # Web reports the player's clock separately from the integer seek
            # request. It can differ by one 100 ns tick (49440240 -> 49440239).
            phase = 'reported player position and tracks'
            qa.check(abs(starts[1]['PositionTicks'] - ticks) <= 1, 'New play reported a different position')
            qa.check(starts[1]['AudioStreamIndex'] == starts[0]['AudioStreamIndex']
                     and starts[1].get('SubtitleStreamIndex', -1) == -1, 'Playback track changed')
            phase = 'discard one-play preset'
            qa.check(page.evaluate("""() => {
                const manager = window.__federationRecoveryManager;
                return !manager.currentItem(manager.getCurrentPlayer()).PresetMediaSource;
            }"""), 'Replay preset leaked into the playlist')
            print(f'RECOVERY PASS: Web event, one offer, one named negotiation, one stop and one new play at {ticks} ticks', flush=True)
        except Exception:
            raise RuntimeError('Web recovery failed at ' + phase) from None
        finally:
            browser.close()


def check(receiver, friends, item, movie, mode, browser):
    if browser:
        check_browser(receiver, friends, item)
    base, viewer = receiver['base'], receiver['viewer']
    profile = {'MaxStreamingBitrate': 80000000, 'TranscodingProfiles': [], 'SubtitleProfiles': [],
               'CodecProfiles': [], 'ContainerProfiles': [],
               'DirectPlayProfiles': [{'Type': 'Video', 'Container': 'mp4', 'VideoCodec': 'h264', 'AudioCodec': 'aac'}]}
    request = {'DeviceProfile': profile, 'UserId': receiver['viewer_id'], 'EnableDirectStream': True,
               'MaxStreamingBitrate': 80000000, 'IsPlayback': True, 'SubtitleStreamIndex': -1}
    path = '/Items/' + item + '/PlaybackInfo'
    endpoint = '/Plugins/Federation/Playback/Recovery'

    def running(host):
        return qa.run(['podman', 'inspect', '--format', '{{.State.Running}}', host['name']]) == 'true'

    def probe(source, offset):
        location = urlsplit(source['Path'])
        if mode == 'Direct':
            host = next(f for f in friends if urlsplit(f['host']).netloc == location.netloc)
            root = host['base']
            qa.check('/DirectStream/' in location.path, 'Expected direct item gateway')
        else:
            host = next(f for f in friends if f['id'] == parse_qs(location.query)['serverId'][0])
            root = base
            qa.check(location.path.endswith('/Federation/Stream'), 'Expected signed relay')
        status, _, received = no_redirect(root, location.path + '?' + location.query,
                                          {'Range': f'bytes={offset}-{offset + 8191}'})
        with movie.open('rb') as content:
            content.seek(offset)
            qa.check(status == 206 and len(received) == 8192 and received == content.read(8192), 'Original range not exact')
        return host

    info = qa.request(base, path, viewer, request)
    source = next(s for s in info['MediaSources'] if s['Id'] == item)
    origin = probe(source, 1024)
    audio = next(s['Index'] for s in source['MediaStreams'] if s['Type'] == 'Audio')
    play = {'ItemId': item, 'PlaySessionId': info['PlaySessionId'], 'MediaSourceId': item,
            'PlayMethod': 'DirectStream', 'AudioStreamIndex': audio, 'SubtitleStreamIndex': -1}
    qa.request(base, '/Sessions/Playing', viewer, play, expected=204)
    ticks = 321234567
    qa.request(base, '/Sessions/Playing/Progress', viewer, dict(play, PositionTicks=ticks), expected=204)
    qa.check(running(origin), 'Original owner not running before simulated outage')
    qa.run(['podman', 'stop', '-t', '1', origin['name']])
    qa.check(not running(origin), 'Failed to stop original owner')
    failed = {'ItemId': item, 'PlaySessionId': info['PlaySessionId'], 'PositionTicks': ticks,
              'AudioStreamIndex': audio, 'SubtitleStreamIndex': -1, 'Slow': False}
    offer = qa.request(base, endpoint, viewer, failed)
    qa.check(offer['StartTimeTicks'] == ticks and not offer['Automatic'], 'Not a manual resume at the confirmed time')
    named = offer['MediaSourceId']
    qa.check(named and named != item, 'Expected a named alternative')
    fresh = qa.request(base, path, viewer, dict(request, MediaSourceId=named, StartTimeTicks=ticks,
                                                AudioStreamIndex=offer['AudioStreamIndex']))
    qa.check(fresh['PlaySessionId'] != info['PlaySessionId'], 'Play session reused')
    confirm = dict(failed, OfferId=offer['OfferId'])
    qa.check(qa.request(base, endpoint, viewer, confirm) == offer, 'Offer changed during negotiation')
    qa.request(base, endpoint, viewer, confirm, expected=409)
    qa.request(base, '/Sessions/Playing/Stopped', viewer, dict(play, PositionTicks=ticks), expected=204)
    other = probe(next(s for s in fresh['MediaSources'] if s['Id'] == named), 819200)
    qa.check(other is not origin and running(other) and not running(origin), 'Wrong owner after outage')
    resumed = dict(play, PlaySessionId=fresh['PlaySessionId'], MediaSourceId=named,
                   AudioStreamIndex=offer['AudioStreamIndex'], PositionTicks=ticks)
    qa.request(base, '/Sessions/Playing', viewer, resumed, expected=204)
    qa.request(base, endpoint, viewer, dict(failed, PlaySessionId=fresh['PlaySessionId']), expected=409)
    qa.request(base, '/Sessions/Playing/Stopped', viewer, resumed, expected=204)
    print(f'RECOVERY PASS: {mode}, original owner stopped, fresh named play on surviving owner, exact 8192-byte ranges, no retry loop', flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--mode', choices=['Direct', 'Proxy'], default='Direct')
    parser.add_argument('--browser', action='store_true')
    args = parser.parse_args()
    # Isolate all three fixture servers without changing the shared standby test.
    original_run = qa.run

    def isolated_run(cmd):
        if cmd[:3] == ['podman', 'network', 'create']:
            cmd = cmd[:3] + ['--internal'] + cmd[3:]
        return original_run(cmd)

    qa.run = isolated_run
    smoke(recovery=lambda *fixture: check(*fixture, args.mode, args.browser), mode=args.mode)
