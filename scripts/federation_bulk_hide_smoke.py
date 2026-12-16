#!/usr/bin/env python3
"""Check the incoming bulk hide in real Jellyfin Web and on both disposable servers."""
import os
from pathlib import Path
import urllib.parse
import uuid

from playwright.sync_api import sync_playwright
import federation_browser as fb
import federation_metadata_smoke as qa
from federation_ui_lab import Lab

HIDDEN = '/Plugins/Federation/HiddenItems'
CATALOG = '/Plugins/Federation/BrowseLocalItems'


def smoke():
    lab = Lab()
    try:
        lab.up()
        friend, receiver = lab.servers
        base, admin, viewer = (receiver[k] for k in ('base', 'admin', 'viewer'))
        viewer_movies = lambda: {row['Id'] for row in lab.movies(base, viewer)}
        friend_movies = lambda: {row['Id'] for row in lab.movies(friend['base'], friend['admin'])}
        original_viewer, original_friend = viewer_movies(), friend_movies()
        incoming = qa.request(base, CATALOG + '?incoming=true', admin)['items']
        local = qa.request(base, CATALOG, admin)['items'][0]
        qa.check(len(incoming) >= 7, 'Expected enough incoming catalog items for three pages')
        qa.request(base, HIDDEN + '/HideBatch', viewer, {'ItemIds': [incoming[0]['id']]}, expected=403, raw=True)
        for invalid in ([], ['not-an-id'], [str(uuid.uuid4())] * 201):
            qa.request(base, HIDDEN + '/HideBatch', admin, {'ItemIds': invalid}, expected=400, raw=True)
        other = uuid.uuid4().hex
        reject = qa.request(base, HIDDEN + '/HideBatch', admin, {'ItemIds': [local['id'], other]})
        qa.check(not reject['hiddenItemIds'] and set(reject['unavailableItemIds']) == {local['id'], other},
                 'A local or missing movie ID was accepted')
        with sync_playwright() as p, fb.launch(p) as browser:
            page, _, errors = fb.signed_in_page(browser, base, 'qa-admin', receiver['password'],
                                               viewport={'width': 400, 'height': 800})
            # Exercise real server offsets on a small fixture; drive the explicit Next
            # button instead of whichever intersection callback fires first.
            def small_page(route):
                parsed = urllib.parse.urlsplit(route.request.url)
                params = dict(urllib.parse.parse_qsl(parsed.query))
                params['limit'] = '3'
                route.continue_(url=parsed._replace(query=urllib.parse.urlencode(params)).geturl())
            page.route('**/BrowseLocalItems?*', small_page)
            page.evaluate("() => { window.IntersectionObserver = class { observe() {} disconnect() {} }; }")
            fb.go(page, base, '#/configurationpage?name=Jellyfin%20Federation')
            page.locator('#fedTabCatalog').click()
            cards = page.locator('#fedCatalogGrid .fed-catalog-card')
            picked = []
            for i in range(3):
                card = cards.nth(i * 3)
                card.wait_for()
                card.focus()
                card.press('Space')
                qa.check(card.get_attribute('aria-pressed') == 'true', 'Keyboard selection did not stick')
                picked.append(card.get_attribute('data-id'))
                if i < 2:
                    page.locator('[data-fed-action="catalog-load-more"]').click()
            # Replacing the visible results must not remove picks from earlier pages.
            with page.expect_response(lambda response: 'BrowseLocalItems' in response.url and 'query=' in response.url):
                page.locator('#fedCatalogSearch').fill('QA Friend')
                page.locator('[data-fed-action="catalog-search"]').click()
            page.locator('#fedCatalogReview summary').click()
            qa.check(page.locator('#fedCatalogReview li').count() == 3, 'Review lost picks after paging and searching')
            width = page.evaluate('document.documentElement.scrollWidth')
            qa.check(width <= 400, f'Mobile dashboard overflowed horizontally: {width}px')
            if shot := os.environ.get('FEDERATION_QA_SHOTS'):
                Path(shot).mkdir(parents=True, exist_ok=True)
                page.screenshot(path=str(Path(shot) / 'bulk-hide-mobile.png'))
            with page.expect_response(lambda response: response.url.endswith(HIDDEN + '/HideBatch')) as batch:
                page.locator('[data-fed-action="catalog-hide-incoming"]').click()
            qa.check(set(batch.value.json()['hiddenItemIds']) == set(picked), 'The hide batch did not contain exactly the picks')
            page.wait_for_function("document.querySelector('#fedCatalogSelectedCount').textContent === '0 selected'")
            qa.check(not errors, 'Browser errors: ' + '; '.join(errors[:3]))
            page.context.close()
        prior_keys = {row['key'] for row in qa.request(base, HIDDEN, admin)}
        qa.check(len(prior_keys) == 3, 'Three exact hide keys were not saved')
        repeated = qa.request(base, HIDDEN + '/HideBatch', admin, {'ItemIds': picked + picked[:1]})
        qa.check(len(repeated['hiddenItemIds']) == 3 and set(repeated['hiddenItemIds']) == set(picked)
                 and not repeated['unavailableItemIds'], 'Retry did not confirm already-hidden IDs without duplicates')
        settings = qa.request(base, '/Plugins/Federation/Configuration', admin)
        qa.request(base, '/Plugins/Federation/Configuration', admin, settings)
        qa.check({row['key'] for row in qa.request(base, HIDDEN, admin)} == prior_keys, 'Settings save discarded hidden titles')
        qa.check(viewer_movies() == original_viewer - set(picked), 'Viewer catalog did not hide exactly the selected movies')
        qa.check(friend_movies() == original_friend, 'The source library changed')
        qa.request(base, '/Plugins/Federation/Refresh', admin, {})
        qa.check(viewer_movies() == original_viewer - set(picked), 'A refresh brought back hidden movies')
        for key in prior_keys:
            qa.request(base, HIDDEN + '/Unhide', admin, {'Key': key})
        qa.check(not qa.request(base, HIDDEN, admin), 'Unhide did not clear the hide list')
        def restored():
            qa.request(base, '/Plugins/Federation/Refresh', admin, {})
            return viewer_movies() == original_viewer
        qa.wait_for(restored, 'The three movies did not return after undo and refresh')
        print('PASS: selected three movies across three pages using the keyboard; search kept picks; one exact batch; rejected non-admin, local and invalid IDs; source unchanged; refresh kept hides; undo restored all three.', flush=True)
    finally:
        lab.down()


if __name__ == '__main__':
    smoke()
