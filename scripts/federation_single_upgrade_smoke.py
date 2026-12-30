#!/usr/bin/env python3
"""Isolated 100 Mbps movie, 480p alternate and actual Jellyfin Web player.

Run once normally, then with --slow and --fallback. Chromium rate-limits
responses from the high-quality owner only, leaving the starter independent.
No credentials, media paths, playlists or signed playback URLs are printed.
"""
import argparse
from urllib.parse import urlsplit

from playwright.sync_api import sync_playwright
import federation_browser as fb
import federation_metadata_smoke as qa
from federation_handoff_smoke import transcode_logs
from federation_recovery_original_smoke import browser_routes
from federation_standby_smoke import smoke


# Observe the visible player, not a hidden candidate requesting its first frame.
MEASURE = """() => {
    const result = window.measure = { transitions: [], waits: 0, jumps: 0, maximum: 0 };
    const began = performance.now();
    const visible = v => v.style.visibility === 'visible' && v.closest('.federation-adaptive-surface');
    document.addEventListener('waiting', event => {
        const v = event.target;
        if (v.tagName === 'VIDEO' && visible(v) && v.currentTime > 0.5) result.waits++;
    }, true);
    let previous = null, previousWall = 0;
    function update(now) {
        const v = [...document.querySelectorAll('video')].find(el => visible(el) && !el.paused && el.readyState >= 2 && el.videoHeight);
        if (v) {
            const drift = previous == null ? 0 : v.currentTime - previous - (now - previousWall) / 1000;
            if (v.videoHeight !== result.transitions.at(-1)?.height) {
                result.transitions.push({height:v.videoHeight, wall:(now - began)/1000, at:v.currentTime, drift});
            }
            if (Math.abs(drift) > 0.25) result.jumps++;
            result.maximum = Math.max(result.maximum, v.currentTime);
            previous = v.currentTime; previousWall = now;
        }
        requestAnimationFrame(update);
    }
    requestAnimationFrame(update);
}"""


def check(receiver, friends, item, movie, mode):
    base, viewer = receiver['base'], receiver['viewer']
    source_info = qa.request(base, f'/Plugins/Federation/Adaptive/{item}/Sources', viewer)
    rows = source_info['Sources']
    by_height = {source['Height']: source for source in rows}
    qa.check(source_info['SingleUpgrade'] and set(by_height) == {480, 2160}
             and all(row['AutoEligible'] for row in rows), 'Two matching independent originals required')
    qa.check(95_000_000 < by_height[2160]['Bitrate'] < 105_000_000, 'Unexpected source bitrate')
    qa.check('FederationAdaptivePlayer' in qa.request(base, '/web/config.json')['plugins'], 'Player not registered')
    rate = 1 if mode == 'slow' else 16
    with sync_playwright() as pw:
        browser = pw.chromium.launch(executable_path=fb.chrome_path(), headless=True,
                                     args=['--autoplay-policy=no-user-gesture-required', browser_routes(friends)])
        try:
            for manual in ([False, True] if mode == 'normal' else [False]):
                page, _, errors = fb.signed_in_page(browser, base, 'qa-viewer')
                session = page.context.new_cdp_session(page)
                session.send('Network.enable')
                rule = session.send('Network.emulateNetworkConditionsByRule', {
                    'offline': False, 'matchedNetworkConditions': [{
                        'urlPattern': friends[0]['host'] + '/*', 'downloadThroughput': rate * 125000,
                        'uploadThroughput': -1, 'latency': 40}]
                })['ruleIds'][0]
                limited, preparations, budgets = [], [], []
                session.on('Network.requestWillBeSentExtraInfo', lambda e: limited.append(True)
                           if e.get('appliedNetworkConditionsId') == rule else None)

                def record(request):
                    path = urlsplit(request.url).path.lower()
                    if request.method != 'POST':
                        return
                    if path.endswith('/adaptive/preparation'):
                        preparations.append(True)
                    if path.endswith('/playbackinfo') and request.post_data_json.get('MediaSourceId') == by_height[2160]['Id']:
                        budgets.append(request.post_data_json.get('MaxStreamingBitrate'))

                page.on('request', record)
                fb.go(page, base, f'#/details?id={item}&serverId=' + page.evaluate('ApiClient.serverId()'))
                root = page.locator('.itemDetailPage:not(.hide)').first
                if manual:
                    root.locator('.selectVideo').first.select_option(by_height[480]['Id'])
                    page.wait_for_function("id => document.querySelector('.itemDetailPage:not(.hide) .selectSource')?.value === id",
                                           arg=by_height[480]['Id'])
                page.evaluate(MEASURE)
                root.locator('button.btnPlay:visible').first.click(timeout=15000)
                page.wait_for_function('window.measure.maximum > 1', timeout=18000)
                if manual:
                    page.wait_for_function('window.measure.maximum > 8')
                elif mode == 'fallback':
                    page.wait_for_function('window.measure.transitions.length === 2', timeout=30000)
                    page.wait_for_timeout(1200)
                    # Simulate a decoder failure. Real authorization, HLS and
                    # playback continue against the same two healthy owners.
                    page.evaluate("""() => [...document.querySelectorAll('.federation-adaptive-surface video')]
                        .find(v => v.style.visibility === 'visible').dispatchEvent(new Event('error'))""")
                    page.wait_for_function('window.measure.transitions.length === 3', timeout=24000)
                    page.wait_for_timeout(9000)
                else:
                    page.wait_for_function('window.measure.maximum > 35', timeout=50000)
                result = page.evaluate('window.measure')
                heights = [s['height'] for s in result['transitions']]
                print('MANUAL' if manual else mode.upper(), rate, 'Mbps', 'requests', len(limited),
                      'preparations', len(preparations), 'budget', budgets, result, flush=True)
                qa.check(not errors, 'Browser exception')
                if manual:
                    qa.check(heights == [480] and not preparations, 'Manual version was changed')
                else:
                    qa.check(limited and budgets and max(budgets) <= 12_000_000, 'Expected shaped, capped owner output')
                    if mode == 'fallback':
                        qa.check(heights == [480, 1080, 480] and len(preparations) == 2, 'Unexpected fallback or second promotion')
                        qa.check(result['jumps'] == 0, 'Fallback changed the running playback clock')
                    else:
                        qa.check(heights == ([480] if mode == 'slow' else [480, 1080])
                                 and len(preparations) == 1, 'Expected at most one promotion')
                        qa.check(result['waits'] == 0 and result['jumps'] == 0, 'Visible stall or jump')
                page.context.close()
            qa.check(not transcode_logs(receiver['config']), 'Receiver started a local conversion')
            qa.check(transcode_logs(friends[0]['config']), 'Higher-quality owner never converted')
        finally:
            browser.close()
    print('PASS verified Web playback and owner conversion', flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    cases = parser.add_mutually_exclusive_group()
    cases.add_argument('--slow', action='store_true')
    cases.add_argument('--fallback', action='store_true')
    args = parser.parse_args()
    case = 'slow' if args.slow else 'fallback' if args.fallback else 'normal'
    smoke(recovery=lambda *data: check(*data, case), mode='Direct', isolated=True,
          alternate_encode=True, mkv=True, single_upgrade=True)
