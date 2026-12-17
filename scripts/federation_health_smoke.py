#!/usr/bin/env python3
"""Chrome check of the actual embedded admin page; offline synthetic fixture by default.

    /usr/bin/python3 scripts/federation_health_smoke.py
    /usr/bin/python3 scripts/federation_health_smoke.py --lab /path/to/lab.json

--lab uses the disposable pair held by federation_ui_lab.py, without starting or
stopping anything. No screenshots, credentials or health payloads are printed.
"""
import argparse
import json
from pathlib import Path
import shutil
from urllib.parse import urlsplit

from playwright.sync_api import sync_playwright, expect

HEALTH = '/Plugins/Federation/Health'
WIDTHS = (320, 768, 1024, 1440)


def offline(browser):
    page = browser.new_page(reduced_motion='reduce')
    errors = []
    page.on('pageerror', lambda e: errors.append(e.name))
    page.route('**/*', lambda route: route.abort())
    page.evaluate('''() => {
        const id = '21db93e1-baa9-4d83-bb37-f7941f747d1d';
        window.ApiClient = {accessToken: () => 'synthetic', getCurrentUserId: () => 'fixture', serverAddress: () => 'https://fixture.invalid'};
        window.healthCalls = [];
        window.fetch = async (url, options) => {
            const route = url.split('/Plugins/Federation/')[1];
            healthCalls.push(route);
            if (route === 'Configuration') return Response.json({RemoteServers: [{Id:id, Name:'private-synthetic', Kind:0, Enabled:true}]});
            if (route === 'Health') {
                if (window.failHealth) return new Response('private-error', {status:503});
                const capturedUtc = new Date().toISOString();
                const checkedUtc = new Date(Date.now() - 3600000).toISOString();
                return Response.json({capturedUtc, pluginVersion:'1.0.2', friends: [{
                    serverId:id, reachability:'Offline', stale:true, checkedUtc,
                    failures:[{category:'AccessDenied', atUtc:capturedUtc}], pluginVersion:'0.0.235',
                    throughput:{source:'Link', mbps:987.5, atUtc:new Date(Date.now() - 172800000).toISOString(), stale:true},
                    traffic:{activeStreams:16, gatewayStreams:12, uploadMbps:87.2}, reservedMbps:123
                }]});
            }
            return Response.json([]);
        };
    }''')
    source = (Path(__file__).resolve().parents[1] / 'Web/admin/configPage.html').read_text()
    page.set_content('<!doctype html><style>body{background:#151515;font:16px Arial}button{font:inherit}</style>' + source)
    return page, errors


def lab_page(browser, path):
    import federation_browser as fb
    from federation_peer_smoke import no_redirect
    from federation_ui_smoke import token
    lab = json.loads(path.read_text())
    receiver = lab['receiver']
    base = receiver['base']
    assert urlsplit(base).hostname in ('127.0.0.1', 'localhost', '::1') and receiver['name'].startswith('fed-ui-receiver-')
    viewer, _ = token(base, lab['viewer'])
    assert no_redirect(base, HEALTH, viewer)[0] == 403, 'ordinary viewer must be denied'
    admin, _ = token(base, lab['admin'], receiver['password'])
    status, headers, body = no_redirect(base, HEALTH, admin)
    assert status == 200 and 'no-store' in str(headers).lower()
    result = json.loads(body)
    friends = result.get('Friends', result.get('friends'))
    assert len(friends) == 1 and lab['friend_name'].encode() not in body and b'http' not in body
    page, _, errors = fb.signed_in_page(browser, base, lab['admin'], receiver['password'])
    fb.go(page, base, '#/configurationpage?name=Jellyfin%20Federation')
    return page, errors


def exercise(page, errors, synthetic):
    box = page.locator('#fedPanelFriends #fedHealth')
    summary = box.locator('summary')
    refresh = box.locator('#fedHealthRefresh')
    locate = box.locator('.fed-health-find').first
    expect(summary).to_contain_text('as of', timeout=15000)
    expect(box).not_to_have_attribute('open', '')
    summary.focus()
    page.keyboard.press('Enter')
    expect(locate).to_be_visible()
    page.keyboard.press('Tab')
    expect(refresh).to_be_focused()
    assert refresh.evaluate('el => parseFloat(getComputedStyle(el).outlineWidth) > 0')
    page.keyboard.press('Space')
    expect(summary).to_contain_text('as of')
    page.keyboard.press('Tab')
    expect(locate).to_be_focused()
    for width in WIDTHS:
        page.set_viewport_size({'width': width, 'height': 820})
        box.evaluate("box => box.scrollIntoView({block:'start'})")
        assert summary.evaluate("s => s.getBoundingClientRect().top >= document.querySelector('#federationConfigPage .fed-tabs').getBoundingClientRect().bottom - 1"), 'sticky tabs cover summary'
        assert box.evaluate('''box => {
            const rect = box.getBoundingClientRect();
            return rect.left >= -1 && rect.right <= innerWidth + 1 &&
                [...box.querySelectorAll('button,summary,dt,dd,h4,p')].every(el => {
                    const r = el.getBoundingClientRect();
                    return r.left >= rect.left && r.right <= rect.right + 1 && el.scrollWidth <= el.clientWidth + 1;
                });
        }'''), f'health overflow at {width}px'
    page.keyboard.press('Enter')
    expect(page.locator('#fedFriendList [data-fed-action="manage-friend"]').first).to_be_focused()
    if synthetic:
        expect(box).to_contain_text('Access denied')
        expect(box).not_to_contain_text('private-')
        page.evaluate('window.failHealth = true')
        refresh.press('Enter')
        expect(summary).to_contain_text('unavailable')
        expect(box).not_to_contain_text('private-')
        expect(locate).to_have_count(0)
        calls = page.evaluate('window.healthCalls')
        assert calls.count('Health') == 3 and not {'TestServer', 'TestAllServers', 'Availability/Rescan'}.intersection(calls)
    summary.press('Space')
    expect(refresh).not_to_be_visible()
    assert not errors, 'browser page errors'
    print('PASS: Federation health, ' + ('offline fixture' if synthetic else 'disposable Jellyfin pair') + ', 320/768/1024/1440 px, keyboard and refresh')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--lab', type=Path)
    args = parser.parse_args()
    with sync_playwright() as pw:
        chrome = shutil.which('google-chrome') or shutil.which('chromium')
        with pw.chromium.launch(executable_path=chrome, headless=True, args=['--disable-background-networking']) as browser:
            page, errors = lab_page(browser, args.lab) if args.lab else offline(browser)
            exercise(page, errors, not args.lab)
