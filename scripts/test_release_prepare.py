import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
FILES = ['JellyfinFederationPlugin.csproj', 'Plex/Jellyfin.Plugin.Federation.Plex.csproj',
         'PlexPlugin/Jellyfin.Plugin.FederationPlex.csproj', 'Plex/INSTALL.md', 'integrations/catalog.json',
         'PlexPlugin/meta.json', 'meta.json', 'manifest.json', 'README.md']


class ReleasePreparation(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = Path(folder.name)
        for name in FILES:
            (self.root / name).parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(ROOT / name, self.root / name)
        self.old = self.get('meta.json')['version'].removesuffix('.0')

    def get(self, name):
        return json.loads((self.root / name).read_text())

    def prepare(self):
        return subprocess.run([sys.executable, '-I', ROOT / 'scripts/release_prepare.py', 'prepare', self.old,
                               '99.4.3', 'Example release'], cwd=self.root, capture_output=True, text=True)

    def test_four_part_plugin_and_three_part_asset(self):
        previous = self.get('manifest.json')[0]['versions']
        result = self.prepare()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.get('meta.json')['version'], '99.4.3.0')
        self.assertEqual(self.get('PlexPlugin/meta.json')['version'], '99.4.3.0')
        versions = self.get('manifest.json')[0]['versions']
        self.assertEqual(versions[1:], previous)
        self.assertEqual(versions[0]['version'], '99.4.3.0')
        self.assertIn('/99.4.3/', versions[0]['sourceUrl'])
        self.assertIn('Plex-99.4.3.zip', (self.root / 'README.md').read_text())

    def test_inconsistent_manifest_changes_nothing(self):
        (self.root / 'manifest.json').write_text('[]')
        before = [(self.root / name).read_bytes() for name in FILES]
        self.assertNotEqual(self.prepare().returncode, 0)
        self.assertEqual(before, [(self.root / name).read_bytes() for name in FILES])
