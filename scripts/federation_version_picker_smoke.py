#!/usr/bin/env python3
"""Two different encodes of one federated film, selected in Web and by an app profile.

Uses only an isolated receiver, two local owner containers and a generated film.
Requires a Release build and Playwright Chromium.
"""
from urllib.parse import urlsplit

import federation_browser as fb
import federation_metadata_smoke as qa
from federation_peer_smoke import no_redirect
from federation_recovery_original_smoke import browser_routes
from federation_standby_smoke import smoke


def versions(receiver, friends, item, movie):
    from playwright.sync_api import sync_playwright

    base = receiver['base']
    auth = {'Authorization': 'MediaBrowser Client="Jellyfin Android TV", Device="Sandbox", DeviceId="versions-tv", Version="1"'}
    login = qa.request(base, '/Users/AuthenticateByName', auth, {'Username': 'qa-viewer', 'Pw': ''})
    viewer = {'Authorization': 'MediaBrowser Token="' + login['AccessToken'] + '"'}
    profile = {'MaxStreamingBitrate': 80000000, 'TranscodingProfiles': [], 'SubtitleProfiles': [],
               'CodecProfiles': [], 'ContainerProfiles': [],
               'DirectPlayProfiles': [{'Type': 'Video', 'Container': 'mp4', 'VideoCodec': 'h264', 'AudioCodec': 'aac'}]}
    body = {'UserId': receiver['viewer_id'], 'DeviceProfile': profile, 'MaxStreamingBitrate': 80000000,
            'IsPlayback': True, 'EnableDirectStream': True, 'EnableDirectPlay': True}
    details = qa.request(base, f"/Items/{item}?userId={receiver['viewer_id']}", viewer)
    choices = details.get('MediaSources') or []
    qa.check(details.get('MediaSourceCount') == 2 and len(choices) == 3 and len({s['Id'] for s in choices}) == 3,
             'Expected Auto and both manual selectors for two files')
    qa.check(choices[0]['Id'] == item and choices[0]['Name'] == 'Auto', 'Auto is not the item selector')
    files = {720: (friends[0], movie), 480: (friends[1], movie.parent.parent / 'alternate' / movie.name)}
    manual = {s['MediaStreams'][0]['Height']: s for s in choices[1:]}
    qa.check(manual.keys() == files.keys(), 'Missing owner resolution')
    for height, (host, path) in files.items():
        choice = manual[height]
        qa.check(not choice.get('Path') and f'{height}p' in choice['Name'], 'The selector must be a labelled reference')
        for alias in [f"/Items/{choice['Id']}?userId={receiver['viewer_id']}",
                      f"/Users/{receiver['viewer_id']}/Items/{choice['Id']}"]:
            detail = qa.request(base, alias, viewer)
            qa.check(detail['Id'] == item and not detail.get('Path')
                     and all(not s.get('Path') for s in detail.get('MediaSources', []))
                     and any(s['Id'] == choice['Id'] for s in detail.get('MediaSources', [])),
                     'Version detail lookup failed or exposed a playable path')
        result = qa.request(base, f'/Items/{item}/PlaybackInfo', viewer, dict(body, MediaSourceId=choice['Id']))
        source = next(s for s in result['MediaSources'] if s['Id'] == choice['Id'])
        location = urlsplit(source['Path'])
        qa.check(source['SupportsDirectPlay'] and '(Auto)' not in source['Name']
                 and location.netloc == urlsplit(host['host']).netloc, 'Wrong app source')
        status, headers, _ = no_redirect(base, f"/Videos/{item}/stream?Static=true&MediaSourceId={choice['Id']}",
                                        {**viewer, 'Range': 'bytes=819200-827391'})
        target = urlsplit(headers.get('Location', ''))
        qa.check(status in (302, 307) and target.netloc == location.netloc, 'Static seek changed the selected owner')
        status, _, data = no_redirect(host['base'], target.path + '?' + target.query, {'Range': 'bytes=819200-827391'})
        with path.open('rb') as content:
            content.seek(819200)
            qa.check(status == 206 and len(data) == 8192 and data == content.read(8192), 'Seek returned the other file')
        print(f'PICKER PASS Android TV profile chose {height}p and received exact seek bytes', flush=True)

    with sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=fb.chrome_path(), headless=True,
                                     args=['--autoplay-policy=no-user-gesture-required', browser_routes(friends)])
        phase = 'sign in'
        try:
            for height, choice in manual.items():
                phase = f'open the {height}p selection'
                page, _, errors = fb.signed_in_page(browser, base, 'qa-viewer')
                fb.go(page, base, f'#/details?id={item}&serverId=' + page.evaluate('ApiClient.serverId()'))
                page.wait_for_function("""() => document.querySelector('.itemDetailPage:not(.hide) .selectVideo')
                    ?.dataset.federationCopyPicker === '1'""")
                root = page.locator('.itemDetailPage:not(.hide)').first
                qa.check(root.locator('.federation-version-count').first.text_content() == '2 versions',
                         'Auto counted as an additional file')
                picker = root.locator('.selectVideo').first
                qa.check(picker.locator('option').all_text_contents() == [s['Name'] for s in choices],
                         'Video choices differ from the item API')
                picker.select_option(choice['Id'])
                page.wait_for_function("id => document.querySelector('.itemDetailPage:not(.hide) .selectSource').value === id",
                                       arg=choice['Id'])
                starts = []

                def capture(request):
                    if request.method == 'POST' and urlsplit(request.url).path.lower().endswith('/playbackinfo'):
                        starts.append(request.post_data_json.get('MediaSourceId'))

                page.on('request', capture)
                phase = f'play {height}p and check decoded video'
                root.locator('button.btnPlay:visible').first.click()
                page.wait_for_function("""height => Array.from(document.querySelectorAll('video'))
                    .some(v => !v.paused && v.currentTime > 1 && v.readyState >= 2 && v.videoHeight === height)""",
                                       arg=height, timeout=20000)
                qa.check(starts == [choice['Id']] and not errors, 'Expected just the selected source to start')
                page.context.close()
                print(f'PICKER PASS Web selected and played {height}p from the Video dropdown', flush=True)
        except Exception:
            raise RuntimeError('Browser version picker failed during ' + phase) from None
        finally:
            browser.close()


if __name__ == '__main__':
    smoke(recovery=versions, mode='Direct', isolated=True, alternate_encode=True)
