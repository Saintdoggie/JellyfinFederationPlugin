#!/usr/bin/env python3
"""Test the standard and expanded layouts on two isolated Jellyfin servers."""

import os
from pathlib import Path
import shutil

from playwright.sync_api import sync_playwright

import federation_browser as fb
import federation_metadata_smoke as qa
from federation_ui_lab import Lab


def check_catalog(lab):
    receiver = lab.servers[1]
    url, viewer = receiver['base'], receiver['viewer']
    route = '/Plugins/Federation/ClientCatalog'
    previous = qa.request(url, route, viewer)
    compact = route + '?compact=true'
    data = qa.request(url, compact, viewer)
    expanded = {key: group['label'] for group in data['groups'] for key in group['ids']}
    qa.check(expanded == previous['items'] and len(expanded) >= 9, 'Grouped and classic IDs differ')
    qa.check(data['unavailableIds'] == previous['unavailableIds'], 'Availability changed')
    qa.check(data['idCount'] == len(expanded) + len(data['unavailableIds']), 'ID count differs')
    headers, _ = qa.request(url, compact, viewer, raw=True)
    etag = next(value for name, value in headers.items() if name.lower() == 'etag')
    qa.request(url, compact, {**viewer, 'If-None-Match': etag}, expected=304, raw=True)
    qa.request(url, route, {**viewer, 'If-None-Match': etag})
    qa.request(url, '/Plugins/Federation/GetRemoteLibraries?serverId=' + lab.friend_id, viewer, expected=403, raw=True)
    print('CATALOG PASS  identical IDs, labels, availability, separate validators, viewer denied admin retry')


def check_layout(browser, lab):
    receiver = lab.servers[1]
    base, viewer = receiver['base'], receiver['viewer']
    library = qa.request(base, '/UserViews?userId=' + receiver['viewer_id'], viewer)['Items'][0]['Id']
    admin, _, errors = fb.signed_in_page(browser, base, 'qa-admin', receiver['password'])
    fb.go(admin, base, '#/configurationpage?name=Jellyfin%20Federation')
    admin.locator('#fedTabAdvanced').click()
    layout = admin.locator('#fedChkJellyfinLayout')
    qa.check(not layout.is_checked(), 'Fixture needs server tabs at first')
    layout.check()
    qa.wait_for(lambda: qa.request(base, '/Plugins/Federation/ClientSettings')['useJellyfinLayout'], 'Setting did not save', 15)
    qa.check(not admin.locator('#fedChkTmdbCovers').is_checked(), 'Unexpected online opt-in')
    for width in (1280, 390, 320):
        admin.set_viewport_size({'width': width, 'height': 920})
        admin.wait_for_timeout(250)
        admin.locator('#fedPanelAdvanced').scroll_into_view_if_needed()
        qa.check(admin.evaluate('document.documentElement.scrollWidth <= innerWidth + 1'), 'Settings overflow')
        if os.environ.get('FEDERATION_QA_SHOTS'):
            admin.screenshot(path=Path(os.environ['FEDERATION_QA_SHOTS']) / f'layout-{width}.png')
    page, _, view_errors = fb.signed_in_page(browser, base, 'qa-viewer')
    try:
        qa.check(not page.locator('.federation-friend-latest,.federation-friend-popular,.federation-origin-filter').count(),
                 'Extra rows visible in standard Home')
        fb.go(page, base, '#/movies?topParentId=' + library)
        page.wait_for_function("document.querySelectorAll('.page:not(.hide) .itemsContainer .card[data-id]').length >= 16")
        qa.check(not page.locator('.federation-origin-filter,.federation-badge-corner,.federation-origin-hidden').count(),
                 'Grid was decorated or filtered')
        shared = next(r for r in Lab.movies(base, viewer) if r['Name'].startswith('QA Friend'))
        fb.go(page, base, '#/details?id=' + shared['Id'])
        page.locator('.itemDetailPage:not(.hide) .btnPlay').first.wait_for(state='visible')
        qa.check(not page.locator('.federation-source-tag').count(), 'Extra source chip visible')
        if os.environ.get('FEDERATION_QA_SHOTS'):
            page.screenshot(path=Path(os.environ['FEDERATION_QA_SHOTS']) / 'movie.png')
        admin.set_viewport_size({'width': 1280, 'height': 920})
        layout.uncheck()
        qa.wait_for(lambda: not qa.request(base, '/Plugins/Federation/ClientSettings')['useJellyfinLayout'], 'Setting did not revert', 15)
        page.reload()
        page.locator('.federation-source-tag').first.wait_for(state='visible')
        qa.check(not errors and not view_errors, 'Browser exception')
        print('LAYOUT PASS  combined grid, viewer details, layout toggle and mobile settings')
    finally:
        page.context.close()
        admin.context.close()


def check_destination(browser, lab):
    receiver = lab.servers[1]
    base, headers = receiver['base'], receiver['admin']
    def config():
        return qa.request(base, '/Plugins/Federation/Configuration', headers)
    settings = config()
    settings['LibraryMappings'][0]['AutoManaged'] = True
    qa.request(base, '/Plugins/Federation/Configuration', headers, settings)
    for name in ('Extra', 'Family'):
        (lab.work / receiver['name'] / name).mkdir()
        qa.request(base, f'/Library/VirtualFolders?name={name}&collectionType=movies&refreshLibrary=false',
                   headers, {'LibraryOptions': {'PathInfos': [{'Path': '/config/' + name}],
                            'EnableRealtimeMonitor': False, 'EnableInternetProviders': False}}, expected=204)
    candidates = qa.request(base, '/Plugins/Federation/LocalLibraries', headers)
    target = next(r for r in reversed(candidates[1:]) if r['name'] in ('Family', 'Extra'))
    page, _, errors = fb.signed_in_page(browser, base, 'qa-admin', receiver['password'])
    try:
        fb.go(page, base, '#/configurationpage?name=Jellyfin%20Federation')
        owner = lab.servers[0]
        qa.run(['podman', 'stop', '-t', '5', owner['name']])
        page.locator('#fedTabLibraries').click()
        page.locator('#fedCoverHeading').wait_for(state='visible')
        page.locator('#fedCoverHeading').click()
        qa.check('QA Native' in page.locator('#fedCoverRows').inner_text(), 'Missing poster summary')
        retry = page.locator('[data-fed-action="picker-retry"]').first
        retry.wait_for(state='visible')
        if os.environ.get('FEDERATION_QA_SHOTS'):
            page.locator('#fedPanelLibraries').screenshot(path=Path(os.environ['FEDERATION_QA_SHOTS']) / 'libraries.png')
        qa.check(config()['LibraryMappings'][0]['RemoteLibrarySources'], 'Outage discarded a saved library')
        qa.run(['podman', 'start', owner['name']])
        owner_url = 'http://' + qa.run(['podman', 'port', owner['name'], '8096/tcp'])
        # The public System/Info endpoint can respond during startup, while
        # authenticated plugin routes still return a temporary failure.
        qa.wait_for(lambda: qa.request(owner_url, '/Plugins/Federation/Configuration', owner['admin']),
                    'Owner plugin did not restart')
        with page.expect_response(lambda reply: '/GetRemoteLibraries?serverId=' in reply.url) as retried:
            retry.click()
        result = retried.value.json()
        qa.check([row['serverId'] for row in result['servers']] == [lab.friend_id], 'Retry returned the wrong server')
        qa.check(result['servers'][0].get('libraries'), 'Retry did not recover the owner libraries')
        page.locator('.fedPickDest').first.wait_for(state='visible')
        qa.check(page.locator('.fedPickLib').first.is_checked(), 'Selection lost on retry')
        print('RETRY PASS  real owner outage, saved selection and single-friend retry')
        page.locator('.fedPickDest').first.select_option(target['name'])
        qa.check(config()['LibraryMappings'][0]['LocalLibraryName'] == 'QA Native', 'Unsaved destination was applied')
        page.locator('#fedBtnSave').click()
        qa.wait_for(lambda: config()['LibraryMappings'][0]['LocalLibraryName'] == target['name'], 'Wrong destination after save', 30)
        qa.check(not errors, 'Library settings raised a browser error')
    finally:
        page.context.close()
    qa.request(base, '/Plugins/Federation/ProvisionLibraries', headers, {})
    qa.request(base, '/Plugins/Federation/Refresh', headers, {})
    def landed():
        films = qa.request(base, '/Items?Recursive=true&IncludeItemTypes=Movie&ParentId=' + target['id'], receiver['viewer'])['Items']
        return sum(f['Name'].startswith('QA Friend') for f in films) == 9
    qa.wait_for(landed, 'Imported items did not reach the selected library', 60)
    qa.run(['podman', 'restart', '-t', '8', receiver['name']])
    base = 'http://' + qa.run(['podman', 'port', receiver['name'], '8096/tcp'])
    qa.wait_for(config, 'Receiver failed to restart')
    qa.wait_for(landed, 'Imported items did not survive restart', 60)
    qa.check(config()['LibraryMappings'][0]['LocalLibraryName'] == target['name'], 'Destination lost on restart')
    print('DESTINATION PASS  explicit save, imported cards in selected folder, restart')


if __name__ == '__main__':
    lab = Lab()
    try:
        lab.up(isolated=True)
        check_catalog(lab)
        with sync_playwright() as pw:
            browser = fb.launch(pw)
            try:
                check_layout(browser, lab)
                check_destination(browser, lab)
            finally:
                browser.close()
    finally:
        lab.down()
        shutil.rmtree(lab.work, ignore_errors=True)
