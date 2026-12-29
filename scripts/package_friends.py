"""Package tested plugin binaries and the optional Linux helper."""
import hashlib
import json
from pathlib import Path
import sys
import zipfile

ROOT = Path(__file__).resolve().parents[1]
TAG = json.loads((ROOT / 'meta.json').read_text())['version'].removesuffix('.0')

OUT = ROOT / 'artifacts/friends/release'
BIN = Path('bin/Release/net10.0')
URL = f'https://github.com/Saintdoggie/JellyfinFederationPlugin/releases/download/{TAG}/'


def archive(name, files):
    with zipfile.ZipFile(OUT / name, 'w') as z:
        for path, data in sorted(files.items()):
            info = zipfile.ZipInfo(path, (2026, 12, 28, 12, 0, 0))
            info.create_system = 3
            info.external_attr = (0o100755 if path.endswith('/federation-pack') else 0o100644) << 16
            z.writestr(info, data, compress_type=zipfile.ZIP_DEFLATED)
    with zipfile.ZipFile(OUT / name) as z:
        if z.testzip() or sorted(z.namelist()) != sorted(files) or any(z.read(k) != v for k, v in files.items()):
            raise ValueError(f'Failed verification for {name}')
    return OUT / name


def package(helper, sdk):
    OUT.mkdir(exist_ok=True, parents=True)
    files = {name: (ROOT / name).read_bytes() for name in [
        'logo.png', 'LICENSE', 'Jellyswarrm-MIT.txt', 'native/LICENSE-msquic.txt',
        'native/linux-x64/libmsquic.so.2', 'native/linux-arm64/libmsquic.so.2']}
    for name in ['Jellyfin.Plugin.Federation.dll', 'meta.json']:
        files[name] = (ROOT / BIN / name).read_bytes()
    meta = json.loads(files['meta.json'])
    if meta['version'] != TAG + '.0':
        raise ValueError('Run a clean Release build first')
    files['native/linux-x64/federation-pack'] = helper.read_bytes()
    for name in ['LICENSE', 'UNICODE-LICENSE.txt', 'THIRD-PARTY-NOTICES.md']:
        files['native/blood/' + name] = (sdk / name).read_bytes()
    files['native/rust/RUST-NOTICES.html.txt'] = (OUT.parent / 'RUST-NOTICES.html.txt').read_bytes()
    for line in (ROOT / 'native/blood/SHA256SUMS').read_text().splitlines():
        expected, path = line.split()
        if hashlib.sha256(files[path]).hexdigest() != expected:
            raise ValueError(f'Unexpected native artifact {path}')
    core = archive('Jellyfin.Federation.zip', files)

    addin = 'Jellyfin.Plugin.Federation.Plex.dll'
    install = (ROOT / 'Plex/INSTALL.md').read_text()
    if f'**{TAG}**' not in install:
        raise ValueError('Unexpected Plex install instructions')
    manual = archive(f'Jellyfin.Plugin.Federation.Plex-{TAG}.zip', {
        addin: (ROOT / 'Plex' / BIN / addin).read_bytes(), 'INSTALL.md': install.encode()})
    standalone = 'Jellyfin.Plugin.FederationPlex.dll'
    plex = json.loads((ROOT / 'PlexPlugin/meta.json').read_text())
    if plex['version'] != meta['version']:
        raise ValueError('Plex and core versions differ')
    separate = archive('Jellyfin.FederationPlex.zip', {
        standalone: (ROOT / 'PlexPlugin' / BIN / standalone).read_bytes(),
        'meta.json': (ROOT / 'PlexPlugin/meta.json').read_bytes()})

    manifest = ROOT / 'manifest.json'
    entries = json.loads(manifest.read_text())
    for data, asset in [(meta, core), (plex, separate)]:
        item = next((row for row in entries if row['guid'] == data['guid']), None)
        if not item:
            item = {k: data[k] for k in ['guid', 'name', 'overview', 'description', 'owner', 'category']}
            item['versions'] = []
            entries.append(item)
        version = {k: data[k] for k in ['version', 'changelog', 'targetAbi', 'timestamp']}
        version.update(sourceUrl=URL + asset.name, checksum=hashlib.md5(asset.read_bytes()).hexdigest())
        if item['versions'] and item['versions'][0]['version'] == data['version']:
            if item['versions'][0]['checksum'] != 'CHECKSUM_PENDING' and item['versions'][0] != version:
                raise ValueError('Published package changed. Bump the version first.')
            item['versions'][0] = version
        else:
            item['versions'].insert(0, version)
    manifest.write_text(json.dumps(entries, ensure_ascii=False, indent=2) + '\n')
    (OUT / manifest.name).write_bytes(manifest.read_bytes())
    (OUT / 'SHA256SUMS.txt').write_text(''.join(
        hashlib.sha256(p.read_bytes()).hexdigest() + '  ' + p.name + '\n' for p in [core, separate, manual, manifest]))


if __name__ == '__main__':
    if len(sys.argv) != 3:
        raise SystemExit('Usage: package_friends.py FEDERATION_PACK BLOOD_SDK_DIRECTORY')
    package(Path(sys.argv[1]), Path(sys.argv[2]))
