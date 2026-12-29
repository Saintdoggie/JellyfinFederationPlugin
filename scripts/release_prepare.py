#!/usr/bin/env python3
"""Validate the complete version set before preparing a plugin release."""
import datetime
import hashlib
import json
from pathlib import Path
import re
import sys
import zipfile


def require(ok, message):
    if not ok:
        raise SystemExit(message)


def version(value):
    require(re.fullmatch(r'[0-9]+\.[0-9]+\.[0-9]+', value), 'Expected a three-part release tag')
    return tuple(map(int, value.split('.')))


def encode(data):
    return json.dumps(data, ensure_ascii=False, indent=2) + '\n'


def prepare(old, new, notes):
    require(version(new) > version(old), 'Version must increase')
    ts = datetime.datetime.now(datetime.timezone.utc).strftime('%Y-%m-%dT%H:%M:%SZ')
    edits = {}
    for name in ('JellyfinFederationPlugin.csproj', 'Plex/Jellyfin.Plugin.Federation.Plex.csproj',
                 'PlexPlugin/Jellyfin.Plugin.FederationPlex.csproj'):
        text = Path(name).read_text()
        for field in ('Version', 'AssemblyVersion', 'FileVersion'):
            suffix = '' if field == 'Version' else '.0'
            tag = f'<{field}>{old}{suffix}</{field}>'
            require(text.count(tag) == 1, f'Unexpected {field} in {name}')
            text = text.replace(tag, tag.replace(old, new))
        edits[name] = text
    for name, marker in [('Plex/INSTALL.md', f'**{old}**'), ('integrations/catalog.json', f'"maxHostVersion": "{old}"')]:
        text = Path(name).read_text()
        require(marker in text, f'Unexpected version in {name}')
        edits[name] = text.replace(marker, marker.replace(old, new))
    # Older READMEs advertised a stale tag. Update only the installation references.
    readme = Path('README.md').read_text()
    readme, found = re.subn(r'Jellyfin\.Plugin\.Federation\.Plex-\d+\.\d+\.\d+\.zip',
                            f'Jellyfin.Plugin.Federation.Plex-{new}.zip', readme)
    require(found == 1, 'Expected one Plex install reference')
    readme = re.sub(r'current release \(\d+\.\d+\.\d+,', f'current release ({new},', readme)
    edits['README.md'] = re.sub(r'Current release: \*\*\d+\.\d+\.\d+\*\*', f'Current release: **{new}**', readme)
    for name in ('meta.json', 'PlexPlugin/meta.json'):
        meta = json.loads(Path(name).read_text())
        require(meta['version'] in (old, old + '.0'), f'Unexpected version in {name}')
        meta.update(version=new + '.0', timestamp=ts, changelog=notes if name == 'meta.json' else f'Optional Plex integration for Federation {new}.')
        edits[name] = encode(meta)
    manifest = json.loads(Path('manifest.json').read_text())
    require(manifest and manifest[0].get('versions'), 'Missing core manifest')
    versions = manifest[0]['versions']
    require(versions[0]['version'] in (old, old + '.0'), 'Unexpected current manifest version')
    require(all(v['version'] not in (new, new + '.0') for v in versions), 'Duplicate release')
    versions.insert(0, dict(version=new + '.0', changelog=notes, targetAbi='12.0.0.0', timestamp=ts,
                            sourceUrl=f'https://github.com/Saintdoggie/JellyfinFederationPlugin/releases/download/{new}/Jellyfin.Federation.zip',
                            checksum='CHECKSUM_PENDING'))
    edits['manifest.json'] = encode(manifest)
    originals = {name: Path(name).read_bytes() for name in edits}
    written = []
    try:
        for name, text in edits.items():
            written.append(name)
            Path(name).write_text(text)
    except BaseException:
        for name in reversed(written):
            Path(name).write_bytes(originals[name])
        raise
    print('prepared', new, ts)


def archive(tag, filename, update):
    version(tag)
    manifest = json.loads(Path('manifest.json').read_text())
    entry = manifest[0]['versions'][0]
    require(entry['version'] == tag + '.0' and entry['sourceUrl'].endswith(f'/download/{tag}/Jellyfin.Federation.zip'), 'Wrong manifest target')
    expected = {'Jellyswarrm-MIT.txt', 'logo.png', 'meta.json', 'Jellyfin.Plugin.Federation.dll', 'native/LICENSE-msquic.txt',
                'native/linux-x64/libmsquic.so.2', 'native/linux-arm64/libmsquic.so.2'}
    expected.add('LICENSE')
    pinned = {}
    for line in Path('native/blood/SHA256SUMS').read_text().splitlines():
        digest, name = line.split()
        pinned[name] = digest
    expected.update(pinned)
    with zipfile.ZipFile(filename) as z:
        require(sorted(z.namelist()) == sorted(expected) and z.testzip() is None, 'Unexpected package contents')
        require(json.loads(z.read('meta.json'))['version'] == tag + '.0', 'Wrong archive version')
        for name, sha in pinned.items():
            require(hashlib.sha256(z.read(name)).hexdigest() == sha, f'Unverified helper file {name}')
        for name in expected - pinned.keys():
            source = Path('bin/Release/net10.0') / name if name.endswith('.dll') else Path(name)
            require(z.read(name) == source.read_bytes(), f'Archive differs from {source}')
    digest = hashlib.md5(Path(filename).read_bytes()).hexdigest()
    if update:
        require(entry['checksum'] == 'CHECKSUM_PENDING', 'Checksum was not pending')
        entry['checksum'] = digest
        Path('manifest.json').write_text(encode(manifest))
    else:
        require(entry['checksum'] == digest, 'Archive checksum differs from manifest')
    print(digest)


def verify_plex(tag, addin, standalone):
    version(tag)
    for filename, project, dll, extra in (
        (addin, 'Plex', 'Jellyfin.Plugin.Federation.Plex.dll', 'Plex/INSTALL.md'),
        (standalone, 'PlexPlugin', 'Jellyfin.Plugin.FederationPlex.dll', 'PlexPlugin/meta.json'),
    ):
        with zipfile.ZipFile(filename) as z:
            require(sorted(z.namelist()) == sorted([dll, Path(extra).name]) and z.testzip() is None, 'Unexpected Plex files')
            require(z.read(dll) == (Path(project) / 'bin/Release/net10.0' / dll).read_bytes(), 'Stale Plex binary')
            require(z.read(Path(extra).name) == Path(extra).read_bytes(), 'Stale Plex metadata')
    require(json.loads(Path('PlexPlugin/meta.json').read_text())['version'] == tag + '.0', 'Plex version mismatch')
    require(f'**{tag}**' in Path('Plex/INSTALL.md').read_text(), 'Plex install version mismatch')


if __name__ == '__main__':
    if len(sys.argv) == 5 and sys.argv[1] == 'prepare':
        prepare(*sys.argv[2:])
    elif len(sys.argv) == 5 and sys.argv[1] == 'verify-plex':
        verify_plex(*sys.argv[2:])
    elif len(sys.argv) == 4 and sys.argv[1] in ('checksum', 'verify'):
        archive(*sys.argv[2:], update=sys.argv[1] == 'checksum')
    else:
        raise SystemExit('Use prepare OLD NEW NOTES, checksum TAG ZIP, or verify TAG ZIP')
