#!/usr/bin/env python3
"""Offline, disposable two-Jellyfin check for cover repairs with merging off."""

import base64
import shutil

import federation_metadata_smoke as qa
from federation_ui_lab import Lab

DONOR = 'Northern Lights'
TARGET = 'Norhtern.Lights.2023.2160p.WEB-DL.HEVC-GRP.mkv'
SEQUEL = 'Northern Lights 2'
TAGGED = 'Disc_05_t09 [imdbid-tt9988234]'
ENCODE = 'Norhtern.Lights.2023.1080pWEBRipX264.AAC2.0.[Group].mkv'
TRANSLATED = 'Lumières du nord'
MISSING = 'Untitled'
MATCHED = [TARGET, TAGGED, ENCODE, TRANSLATED, MISSING]
TITLES = [DONOR, SEQUEL, *MATCHED]


def fixture(parent, seed):
    for index, title in enumerate(TITLES):
        folder = parent / f'QA Fixture {index}'
        folder.mkdir()
        shutil.copy(seed, folder / 'film.mkv')
        provider = '<uniqueid type="imdb" default="true">tt9988234</uniqueid>' if not index else ''
        original = '<originaltitle>Crown of the North</originaltitle>' if title in (DONOR, TRANSLATED, MISSING) else ''
        (folder / 'film.nfo').write_text(f'<movie><title>{title}</title>{original}<year>2023</year>{provider}</movie>')
        size = '200x300' if not index else '320x180'
        qa.run(['ffmpeg', '-v', 'error', '-f', 'lavfi', '-i', f'color=c=blue:s={size}',
                '-frames:v', '1', '-y', folder / 'poster.jpg'])
    return len(TITLES)


def smoke():
    lab = Lab()
    try:
        lab.up(dedup=False, isolated=True, extra_movies=fixture)
        receiver = lab.servers[1]
        base, admin, viewer = receiver['base'], receiver['admin'], receiver['viewer']
        def films():
            rows = lab.movies(base, viewer)
            return {r['Name']: r for r in rows if r['Name'] in TITLES}
        def image(item):
            return qa.request(base, '/Items/' + item['Id'] + '/Images/Primary', viewer, raw=True)[1]
        def refresh():
            qa.request(base, '/Plugins/Federation/Refresh', admin, {})
            qa.wait_for(lambda: not qa.request(base, '/Plugins/Federation/Sync/Status', admin)['running'], 'Sync incomplete')
        def marker(row):
            return row['ProviderIds'].get('FederationPrimaryImageTag', '')
        refresh()
        rows = films()
        qa.check(set(rows) == set(TITLES), 'Expected independent movie cards for all fixture titles')
        for name in MATCHED:
            qa.check(marker(rows[name]).startswith('matched:'), 'Frame won over a permitted poster for ' + name)
            qa.check('Imdb' not in rows[name]['ProviderIds'], 'Artwork changed the movie identity')
            qa.check(image(rows[name]) == image(rows[DONOR]), 'Wrong poster bytes for ' + name)
        qa.check(not marker(rows[SEQUEL]).startswith('matched:'), 'Sequel borrowed another poster')
        poster = image(rows[DONOR])
        qa.check(poster == image(rows[TARGET]) and poster != image(rows[SEQUEL]), 'Wrong poster bytes')
        def summary():
            reports = qa.request(base, '/Plugins/Federation/Sync/Status', admin)['covers']
            return next(row for row in reports if row['library'] == 'QA Native')
        qa.check(summary()['matched'] == len(MATCHED) and summary()['online'] == 0, 'Incorrect local poster count')
        qa.request(base, '/Plugins/Federation/Sync/Status', viewer, expected=403, raw=True)
        keys = {name: r['Id'] for name, r in rows.items()}
        refresh()
        qa.check({name: r['Id'] for name, r in films().items()} == keys, 'A title changed identity')
        qa.check(image(rows[TARGET]) == poster, 'Poster lost on refresh')
        # Jellyfin keeps the previous provider IDs on a manual image replacement.
        custom = lab.work / 'custom.jpg'
        qa.run(['ffmpeg', '-v', 'error', '-f', 'lavfi', '-i', 'color=c=red:s=200x300',
                '-frames:v', '1', '-y', custom])
        qa.request(base, '/Items/' + keys[TARGET] + '/Images/Primary',
                   {**admin, 'Content-Type': 'image/jpeg'}, base64.b64encode(custom.read_bytes()), expected=204)
        replaced = image(rows[TARGET])
        qa.check(replaced != poster, 'Manual poster did not install')
        refresh()
        qa.check(image(rows[TARGET]) == replaced, 'Manual poster was replaced during refresh')
        qa.check(summary()['matched'] == len(MATCHED) - 1, 'The dashboard still counted a manual replacement as borrowed')
        print('COVERS PASS  compact encodes, bracketed IDs, translated and missing names, independent IDs, sequel rejected, manual poster preserved')
    finally:
        lab.down()
        shutil.rmtree(lab.work, ignore_errors=True)


if __name__ == '__main__':
    smoke()
