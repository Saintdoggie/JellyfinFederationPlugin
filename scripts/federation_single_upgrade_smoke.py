#!/usr/bin/env python3
"""Isolated 100 Mbps movie, 480p alternate and actual Jellyfin Web player.

Run once normally, then each case listed in --help. Chromium rate-limits
responses from the high-quality owner only, leaving the starter independent.
No credentials, media paths, playlists or signed playback URLs are printed.
"""
import argparse
import os
from pathlib import Path
from urllib.parse import urlsplit

from playwright.sync_api import sync_playwright
import federation_browser as fb
import federation_metadata_smoke as qa
from federation_handoff_smoke import transcode_logs
from federation_recovery_original_smoke import browser_routes
from federation_standby_smoke import smoke


# Observe the visible player, not a hidden candidate requesting its first frame.
MEASURE = """() => {
    const result = window.measure = { transitions: [], waits: 0, jumps: 0, maximum: 0, longest: 0, reserve: 0, rescueAt: null };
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
            const ranges = v.buffered;
            for (let i = 0; i < ranges.length; i++) {
                if (ranges.start(i) <= v.currentTime + 0.05 && ranges.end(i) > v.currentTime)
                    result.reserve = ranges.end(i) - v.currentTime;
            }
            if (v.videoHeight === 1080 && result.rescueAt == null &&
                document.querySelectorAll('.federation-adaptive-surface video').length > 1 &&
                result.transitions.at(-1)?.height === 1080) result.rescueAt = result.reserve;
            const drift = previous == null ? 0 : v.currentTime - previous - (now - previousWall) / 1000;
            if (v.videoHeight !== result.transitions.at(-1)?.height) {
                result.transitions.push({height:v.videoHeight, wall:(now - began)/1000, at:v.currentTime, drift});
            }
            if (Math.abs(drift) > 0.25) result.jumps++;
            if (drift < 0) result.longest = Math.max(result.longest, -drift);
            result.maximum = Math.max(result.maximum, v.currentTime);
            previous = v.currentTime; previousWall = now;
        }
        requestAnimationFrame(update);
    }
    requestAnimationFrame(update);
}"""


# Sample the sum of both elements after their mute/volume controls, before
# the output device. Keep the test inaudible. No audio is saved or transmitted.
SIGNAL = """async () => {
    const ctx = new AudioContext({sampleRate: 48000});
    await ctx.resume();
    const sink = ctx.createScriptProcessor(1024, 1, 1);
    const coverage = window.signalCoverage = {small: 0, large: 0, gapMs: 0};
    let gap = 0;
    const attached = new WeakSet();
    const monitor = new MutationObserver(() => {
        for (const v of document.querySelectorAll('.federation-adaptive-surface video')) {
            if (!attached.has(v)) {
                attached.add(v);
                ctx.createMediaElementSource(v).connect(sink);
            }
        }
    });
    monitor.observe(document.body, {childList:true, subtree:true});
    sink.onaudioprocess = e => {
        const input = e.inputBuffer.getChannelData(0);
        // A tone crosses zero periodically. Count complete silent windows.
        if (!input.some(v => Math.abs(v) > 0.003)) {
            if (coverage.small > 0) gap += input.length;
            return;
        }
        coverage.gapMs = Math.max(coverage.gapMs, Math.round(gap * 1000 / ctx.sampleRate));
        gap = 0;
        if (window.measure.transitions.at(-1)?.height === 480) coverage.small++;
        if (window.measure.transitions.at(-1)?.height === 1080) coverage.large++;
    };
    // Leave the output buffer at zero.
    sink.connect(ctx.destination);
}"""


def inspect_info(page, height, save):
    page.mouse.move(24, 30)
    page.locator('.federation-stream-info').click(timeout=5000)
    panel = page.locator('#federation-stream-info')
    panel.wait_for(state='visible')
    qa.check(panel.locator('dd').first.inner_text() == str(height) + 'p', 'Panel disagrees with visible picture')
    if height == 1080:
        qa.check(panel.locator('dd').last.inner_text() == '12 Mbps', 'Panel disagrees with the request limit')
    if save and os.environ.get('FEDERATION_QA_SHOTS'):
        dest = Path(os.environ['FEDERATION_QA_SHOTS'])
        bar = page.locator('.federation-adaptive-bar')
        for width, screen in ((1340, 840), (390, 820), (667, 320), (320, 600)):
            page.set_viewport_size({'width': width, 'height': screen})
            page.wait_for_timeout(150)
            qa.check(bar.evaluate('el=>el.scrollWidth <= el.clientWidth + 1'), 'Stream info overflows')
            qa.check(bar.locator('select').evaluate_all(
                'list => list.length === 2 && list.every(el => el.clientWidth >= 100)'),
                'Audio or subtitle choice squeezed to an unreadable width')
            bar.screenshot(path=dest / f'info{width}.png')
    page.keyboard.press('Escape')
    qa.check(panel.is_hidden(), 'Could not close stream info')


def spare(receiver, item):
    data = qa.request(receiver['base'], f'/Plugins/Federation/Adaptive/{item}/Sources', receiver['viewer'])
    return next(s['TrialHeadroomMbps'] for s in data['Sources'] if s['Height'] == 2160)


def second_viewer(browser, receiver, item, main):
    base = receiver['base']
    qa.check(spare(receiver, item) == 0, 'First viewer did not occupy the available upload')
    qa.request(base, '/Users/New', receiver['admin'], {'Name': 'qa-second'})
    page, _, errors = fb.signed_in_page(browser, base, 'qa-second')
    try:
        attempts = []
        page.on('request', lambda r: attempts.append(True) if r.method == 'POST' and
                urlsplit(r.url).path.lower().endswith('/adaptive/preparation') else None)
        fb.go(page, base, f'#/details?id={item}&serverId=' + page.evaluate('ApiClient.serverId()'))
        page.evaluate(MEASURE)
        page.locator('.itemDetailPage:not(.hide) button.btnPlay:visible').first.click()
        page.wait_for_function('window.measure.maximum > 6', timeout=16000)
        other = page.evaluate('window.measure')
        qa.check(not errors and not attempts and [s['height'] for s in other['transitions']] == [480],
                 'Second viewer attempted a competing upgrade')
        qa.check(spare(receiver, item) == 0 and main.evaluate('window.measure.transitions.at(-1).height') == 1080,
                 'Second play disturbed the running upgrade')
        main.mouse.move(30, 30)
        main.locator('.federation-adaptive-bar button').first.click(timeout=5000)
        qa.wait_for(lambda: spare(receiver, item) == 12, 'Trial reservation remained after closing the player', seconds=5)
        print('BUSY PASS second viewer stayed at 480p without competing for 1080p, stop freed 12 Mbps', flush=True)
    finally:
        page.context.close()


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
                if mode == 'saver':
                    page.evaluate("Object.defineProperty(navigator, 'connection', {value:{saveData:true}})")
                session = page.context.new_cdp_session(page)
                session.send('Network.enable')
                def set_rate(mbps):
                    return session.send('Network.emulateNetworkConditionsByRule', {
                        'offline': False, 'matchedNetworkConditions': [{
                            'urlPattern': friends[0]['host'] + '/*', 'downloadThroughput': mbps * 125000,
                            'uploadThroughput': -1, 'latency': 40}]
                    })['ruleIds'][0]
                rule = set_rate(rate)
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
                if mode == 'signal':
                    page.evaluate(SIGNAL)
                root.locator('button.btnPlay:visible').first.click(timeout=15000)
                page.wait_for_function('window.measure.maximum > 1', timeout=18000)
                if manual or mode == 'saver':
                    page.wait_for_function('window.measure.maximum > 8')
                elif mode == 'busy':
                    page.wait_for_function('window.measure.transitions.length === 2', timeout=30000)
                    second_viewer(browser, receiver, item, page)
                elif mode == 'extended':
                    # The owner sends the segments straight to the browser.
                    # Receiver progress must renew the correct reservation.
                    for when in (25, 55, 80, 102, 117):
                        page.wait_for_function(f'window.measure.maximum > {when}', timeout=50000)
                        qa.check(spare(receiver, item) == 0, f'Lost active reservation at {when} seconds')
                        qa.check(page.evaluate('window.measure.transitions.at(-1).height') == 1080, 'Upgrade lost')
                        print('EXTENDED PASS', when, 'seconds at 1080p with upload reserved', flush=True)
                elif mode in ('drop', 'recover'):
                    page.wait_for_function('window.measure.transitions.length === 2', timeout=30000)
                    set_rate(1)
                    if mode == 'recover':
                        page.wait_for_function('window.measure.rescueAt != null', timeout=36000)
                        set_rate(40)
                    page.wait_for_function('window.measure.maximum > 38', timeout=54000)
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
                if mode == 'signal':
                    signal = page.evaluate('window.signalCoverage')
                    print('TONE', signal, flush=True)
                    qa.check(min(signal['small'], signal['large']) > 90, 'Missing audio before or after the switch')
                    qa.check(signal['gapMs'] < 150, 'Long silence in the combined audio')
                heights = [s['height'] for s in result['transitions']]
                print('MANUAL' if manual else mode.upper(), rate, 'Mbps', 'requests', len(limited),
                      'preparations', len(preparations), 'budget', budgets, result, flush=True)
                qa.check(not errors, 'Browser exception')
                if manual or mode == 'saver':
                    qa.check(heights == [480] and not preparations, 'Manual selection or Data Saver started a trial')
                else:
                    qa.check(limited and budgets and max(budgets) <= 12_000_000, 'Expected shaped, capped owner output')
                    if mode in ('drop', 'recover'):
                        expected = [480, 1080, 480] if mode == 'drop' else [480, 1080]
                        qa.check(heights == expected and len(preparations) == 2, 'Unexpected quality changes')
                        qa.check(result['rescueAt'] is not None and result['rescueAt'] > 1, 'Did not prepare ahead')
                        qa.check(result['waits'] == 0 and result['jumps'] == 0, 'Visible delay during slowdown')
                    elif mode == 'fallback':
                        qa.check(heights == [480, 1080, 480] and len(preparations) == 2, 'Unexpected fallback or second promotion')
                        qa.check(result['jumps'] == 0, 'Fallback changed the running playback clock')
                    else:
                        qa.check(heights == ([480] if mode == 'slow' else [480, 1080])
                                 and len(preparations) == 1, 'Expected at most one promotion')
                        qa.check(result['waits'] == 0 and result['jumps'] == 0, 'Visible stall or jump')
                if mode in ('normal', 'saver'):
                    inspect_info(page, heights[-1], not manual and mode == 'normal')
                page.context.close()
            qa.check(not transcode_logs(receiver['config']), 'Receiver started a local conversion')
            qa.check(bool(transcode_logs(friends[0]['config'])) == (mode != 'saver'), 'Unexpected higher-quality owner conversion')
        finally:
            browser.close()
    print('PASS verified Web playback and owner conversion', flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    cases = parser.add_mutually_exclusive_group()
    for name in ('slow', 'fallback', 'drop', 'recover', 'busy', 'saver', 'signal', 'extended'):
        cases.add_argument('--' + name, dest='mode', action='store_const', const=name)
    case = parser.parse_args().mode or 'normal'
    smoke(recovery=lambda *data: check(*data, case), mode='Direct', isolated=True,
          alternate_encode=True, mkv=True, single_upgrade=True, signal=case == 'signal', extended=case == 'extended')
