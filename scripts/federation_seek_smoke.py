#!/usr/bin/env python3
"""Check actual decoded frames while seeking a long-GOP movie in Jellyfin Web.

Use --mode Direct and --mode Proxy. Add --mkv to exercise HLS remuxes
and --burst to repeat skips. Two isolated owners share the same movie
with a third server. An ordinary viewer opens the merged title, pauses, seeks
both ways on the player controls and watches to the end. Requires Playwright.
"""
import argparse
from urllib.parse import urlsplit

import federation_browser
import federation_metadata_smoke as qa
from federation_recovery_original_smoke import browser_routes
from federation_standby_smoke import smoke


def watch(receiver, friends, item, movie, mode, burst):
    from playwright.sync_api import sync_playwright

    base = receiver['base']
    phase = 'sign in'
    with sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=federation_browser.chrome_path(), headless=True,
                                     args=['--autoplay-policy=no-user-gesture-required', browser_routes(friends)])
        try:
            page, _, errors = federation_browser.signed_in_page(browser, base, 'qa-viewer',
                                                               viewport={'width': 1280, 'height': 800})
            page.wait_for_function('window.__federationRecoveryManager && window.ApiClient.__federationLoadingHook')
            phase = 'open merged title'
            server = page.evaluate('ApiClient.serverId()')
            federation_browser.go(page, base, f'#/details?id={item}&serverId={server}')
            page.locator('.itemDetailPage:not(.hide)').first.wait_for()
            ranges, playlists, segments = [], [], []

            def observe(response):
                url = urlsplit(response.url)
                path = url.path.lower()
                if path.endswith('.m3u8'):
                    playlists.append(response.status)
                if response.status == 200 and '/hls1/' in path and path.endswith('.mp4'):
                    segments.append(url.netloc == urlsplit(base).netloc)
                if response.status == 206 and ('/videos/' in path or '/plugins/federation/' in path):
                    ranges.append(url.netloc == urlsplit(base).netloc)

            page.on('response', observe)
            phase = 'start playback'
            page.evaluate("""() => {
                const probe = window.frameProbe = { frames: 0, errors: 0, ended: 0 };
                document.addEventListener('play', event => {
                    const v = event.target;
                    if (v.tagName !== 'VIDEO' || v === probe.video) return;
                    probe.video = v;
                    v.addEventListener('error', () => probe.errors++);
                    v.addEventListener('ended', () => probe.ended++);
                    function frame(_, data) {
                        if (v !== probe.video || !v.isConnected) return;
                        probe.last = data.mediaTime;
                        probe.frames++;
                        v.requestVideoFrameCallback(frame);
                    }
                    v.requestVideoFrameCallback(frame);
                }, true);
            }""")
            page.locator('.itemDetailPage:not(.hide) button.btnPlay:visible').first.click()
            page.wait_for_function('frameProbe.last > 2')
            phase = 'pause and resume'
            at = page.evaluate('() => { frameProbe.video.pause(); return frameProbe.video.currentTime; }')
            page.wait_for_timeout(1200)
            qa.check(page.evaluate('t => frameProbe.video.paused && Math.abs(frameProbe.video.currentTime-t) < 0.15', at),
                     'Pause drift')
            page.evaluate('frameProbe.video.play()')
            page.wait_for_function('t => frameProbe.last > t + 0.5', arg=at)
            for target in (55, 12, 78, 39, 7):
                phase = f'seek to {target}s'
                page.mouse.move(15, 65)
                page.mouse.move(640, 745, steps=20)
                slider = page.locator('.osdPositionSlider:visible').first
                slider.wait_for()
                page.wait_for_timeout(350)  # let the controls slide into place
                box = slider.bounding_box()
                if burst and target == 12:
                    for intermediate in (23, 70, 43):
                        page.mouse.click(box['x'] + box['width'] * intermediate / 90, box['y'] + box['height'] / 2)
                        page.wait_for_timeout(170)
                before = page.evaluate('() => { frameProbe.start = performance.now(); return frameProbe.frames; }')
                page.mouse.click(box['x'] + box['width'] * target / 90, box['y'] + box['height'] / 2)
                # A player can advance its clock with a frozen picture.
                page.wait_for_function("""([before, t]) => !frameProbe.video.seeking && !frameProbe.video.paused
                    && frameProbe.frames >= before + 2 && Math.abs(frameProbe.last - t) < 1.2""",
                                       arg=[before, target], timeout=13000)
                elapsed = page.evaluate('Math.round(performance.now() - frameProbe.start)')
                print(f'SEEK PASS {mode} {target}s, displayed {page.evaluate("frameProbe.last"):.2f}s in {elapsed} ms', flush=True)
                page.wait_for_timeout(700)
            phase = 'play to end'
            page.wait_for_function('frameProbe.ended > 0', timeout=115000)
            qa.check(page.evaluate('frameProbe.ended === 1 && frameProbe.last > 89 && !frameProbe.errors')
                     and not errors, 'Playback did not finish cleanly')
            if movie.suffix == '.mkv':
                qa.check(playlists and segments and all(local == (mode == 'Proxy') for local in segments),
                         'Expected HLS remux on the selected route')
            else:
                qa.check(not playlists and ranges and all(local == (mode == 'Proxy') for local in ranges),
                         'Expected original byte ranges on the selected route')
            print(f'PLAYBACK PASS {mode} paused, resumed, sought five times and reached final second', flush=True)
        except Exception:
            raise RuntimeError(f'{mode} playback failed during {phase}') from None
        finally:
            browser.close()


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--mode', choices=['Direct', 'Proxy'], default='Direct')
    parser.add_argument('--mkv', action='store_true')
    parser.add_argument('--burst', action='store_true')
    args = parser.parse_args()
    smoke(recovery=lambda *fixture: watch(*fixture, args.mode, args.burst), mode=args.mode, isolated=True, mkv=args.mkv)
