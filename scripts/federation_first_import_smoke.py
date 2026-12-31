#!/usr/bin/env python3
"""Isolated integration checks for friend setup, library previews, chapters and TV priority."""
import shutil
import federation_metadata_smoke as qa
from federation_ui_lab import Lab
import federation_browser as fb
from playwright.sync_api import sync_playwright


def pick(d, k):
    return d.get(k, d.get(k[0].lower() + k[1:]))

def extra(media, seed):
    text = media.parent / 'test-chapters.ffmeta'
    text.write_text(';FFMETADATA1\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=4000\ntitle=Opening\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=4000\nEND=8000\ntitle=Finale\n')
    qa.run(['ffmpeg', '-v', 'error', '-i', seed, '-i', text, '-map', '0', '-c', 'copy', '-map_chapters', '1', '-y', media / 'QA Chapters (2026) [imdbid-tt9988123].mkv'])
    return 1


def smoke():
    lab = Lab()
    try:
        lab.up(dedup=False, isolated=True, extra_movies=extra)
        owner, receiver = lab.servers
        base = receiver['base']
        admin = receiver['admin']
        viewer = receiver['viewer']

        def call(route, body=None, auth=admin, code=200):
            return qa.request(base, '/Plugins/Federation/' + route, auth, body, expected=code, raw=code != 200)

        def idle():
            qa.wait_for(lambda: not call('Sync/Status')['running'], 'Sync did not finish', seconds=45)
        idle()
        addr = {'Url': owner['host']}
        old = call('Friends')
        report = call('Friends/Check', addr)
        print('CHECK', [(pick(x, 'Label'), pick(x, 'Status')) for x in pick(report, 'Checks')], flush=True)
        compatible = any(pick(c, 'Label') == 'Federation' and pick(c, 'Status') == 'Passed'
                         for c in pick(report, 'Checks'))
        qa.check(compatible, 'Protocol not detected')
        qa.check(call('Friends')['outgoing'] == old['outgoing'], 'Check sent an invite')
        preview = {'LocalLibraryName': 'QA Native'}
        who = {'UserId': receiver['viewer_id'], 'ServerId': lab.friend_id, 'MappingName': 'QA Native', 'Search': 'QA Friend 01'}
        for route, body in [('Friends/Check', addr), ('UserPreview', who), ('ImportPreview', preview), ('Starter/Prioritize', {}), ('Starter/Series?serverId=x&remoteLibraryId=x&localLibraryName=x', None)]:
            call(route, body, viewer, 403)
        print('PASS viewer denied all admin operations', flush=True)
        report = call('UserPreview', who)
        rows = pick(report, 'Items')
        print('ACCESS', len(rows), pick(report, 'Message'), flush=True)
        qa.check(len(rows) == 1 and pick(rows[0], 'Play') and pick(rows[0], 'Browse'), 'Bad permissions result')
        p = call('ImportPreview', preview)
        print('PREVIEW', pick(p, 'Message'), pick(p, 'Complete'), pick(pick(p, 'Existing'), 'Count'), flush=True)
        qa.check(pick(p, 'Complete') and (not pick(pick(p, 'Removals'), 'Count')), 'Bad preview')
        for host in [owner, receiver]:
            title = next((x for x in lab.movies(host['base'], host['viewer']) if 'QA Chapters' in x['Name']))
            details = qa.request(host['base'], '/Items/' + title['Id'] + '?userId=' + host['viewer_id'], host['viewer'])
            chapters = [(c.get('StartPositionTicks'), c.get('Name')) for c in details.get('Chapters', [])]
            qa.check(chapters == [(0, 'Opening'), (40000000, 'Finale')], 'Missing or incorrect chapter times')
        with sync_playwright() as pw:
            browser = fb.launch(pw)
            try:
                page, _, errors = fb.signed_in_page(browser, base, 'qa-admin', receiver['password'])
                page.set_default_timeout(8500)
                fb.go(page, base, '#/configurationpage?name=Jellyfin%20Federation')
                page.locator('#fedNewFriendOpen').click()
                page.locator('#fedFriendUrl').fill(owner['host'])
                page.locator('#fedFriendUrl').press('Enter')
                page.locator('#fedFriendReport').get_by_text('Federation', exact=False).first.wait_for()
                page.locator('#fedTabLibraries').click()
                page.locator('#fedImportPreview summary').click()
                page.locator('#fedImportCheck').click()
                page.locator('#fedImportBreakdown li').first.wait_for()
                page.locator('#fedUserPreview summary').click()
                page.locator('#fedPreviewUser').select_option(value=receiver['viewer_id'])
                page.locator('#fedPreviewSearch').fill('QA Friend 01')
                page.locator('#fedPreviewCheck').click()
                page.locator('#fedPreviewRows li').first.wait_for()
                qa.check('Play allowed locally' in page.locator('#fedPreviewRows').inner_text(), 'Access panel disagrees with server')
                for width in [1340, 390]:
                    page.set_viewport_size({'width': width, 'height': 960})
                    page.wait_for_timeout(240)
                    qa.check(page.evaluate('document.documentElement.scrollWidth<=innerWidth+1'), 'Overflow')
                qa.check(not errors, 'Browser errors')
                print('PASS desktop and mobile preview panels', flush=True)
            finally:
                browser.close()
        shows = lab.work / owner['name'] / 'fixture-tv' / 'QA Journey (2026)' / 'Season 01'
        shows.mkdir(parents=True)
        for episode in range(1, 4):
            shutil.copy(lab.work / 'seed.mkv', shows / f'QA Journey - S01E{episode:02}.mkv')
        qa.request(owner['base'], '/Library/VirtualFolders?name=QA%20TV&collectionType=tvshows&refreshLibrary=true', owner['admin'], {'LibraryOptions': {'PathInfos': [{'Path': '/config/fixture-tv'}], 'EnableRealtimeMonitor': False, 'EnableInternetProviders': False}}, expected=204)

        def eps(host):
            return qa.request(host['base'], '/Items?Recursive=true&IncludeItemTypes=Episode', host['admin'])['Items']
        qa.wait_for(lambda: len(eps(owner)) == 3, 'Missing TV fixture', seconds=40)
        library_id = next((row['ItemId'] for row in qa.request(owner['base'], '/Library/VirtualFolders', owner['admin']) if row['Name'] == 'QA TV'))
        settings = call('Configuration')
        settings['LibraryMappings'].append({'LocalLibraryName': 'Episodes', 'MediaType': 'Series', 'Enabled': True, 'AutoProvision': True, 'RemoteLibrarySources': [{'ServerId': lab.friend_id, 'RemoteLibraryId': library_id}]})
        call('Configuration', settings)
        call('ProvisionLibraries', {})
        idle()
        data = call('Starter/Series?serverId=' + lab.friend_id + '&remoteLibraryId=' + library_id + '&localLibraryName=Episodes')
        items = pick(data, 'Items')
        print('SERIES', len(items), flush=True)
        qa.check(len(items) == 1, 'Unable to list shows')
        queued = call('Starter/Prioritize', {'ServerId': lab.friend_id, 'RemoteLibraryId': library_id, 'LocalLibraryName': 'Episodes', 'SeriesId': pick(items[0], 'Id')})
        print('PRIORITY', pick(queued, 'Success'), pick(queued, 'Message'), flush=True)
        qa.check(pick(queued, 'Success'), 'Priority rejected')
        qa.wait_for(lambda: len(eps(receiver)) == 3, 'Episodes missing', seconds=50)
        print('PASS all episodes imported', flush=True)
    finally:
        lab.down()
        shutil.rmtree(lab.work, ignore_errors=True)


if __name__ == '__main__':
    smoke()
