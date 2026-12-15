import importlib.util
import json
import tempfile
import unittest
import zipfile
from pathlib import Path

spec = importlib.util.spec_from_file_location('desktop_release', Path(__file__).with_name('desktop-release.py'))
release = importlib.util.module_from_spec(spec)
spec.loader.exec_module(release)


class ReleaseVersionTests(unittest.TestCase):
    def test_repository_versions_match(self):
        repository = Path(__file__).resolve().parent.parent
        package = repository / 'packages/desktop-api/package.json'
        version = json.loads(package.read_text(encoding='utf-8-sig'))['version']
        self.assertEqual(release.release_version(repository, 'v' + version), version)

    def test_tag_requires_all_source_versions(self):
        version = '1.2.3-preview.1'
        tag = 'v' + version
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            api = root / 'packages/desktop-api'
            api.mkdir(parents=True)
            for stale in (None, 'props', 'package', 'lock', 'root'):
                with self.subTest(stale=stale):
                    def value(field):
                        return '1.2.2' if field == stale else version

                    props = f'<Project><PropertyGroup><Version>{value("props")}</Version></PropertyGroup></Project>'
                    (root / 'Directory.Build.props').write_text(props, encoding='utf-8')
                    (api / 'package.json').write_text(json.dumps({'version': value('package')}), encoding='utf-8')
                    lock = {'version': value('lock'), 'packages': {'': {'version': value('root')}}}
                    (api / 'package-lock.json').write_text(json.dumps(lock), encoding='utf-8')
                    if stale is None:
                        self.assertEqual(release.release_version(root, tag), version)
                        with self.assertRaises(ValueError):
                            release.release_version(root, 'v1.2.3')
                    else:
                        with self.assertRaisesRegex(ValueError, '1.2.2'):
                            release.release_version(root, tag)


class DesktopReleaseTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.feed = self.root / 'feed'; self.feed.mkdir()
        self.version = '1.2.3-preview.1'
        for identity in release.PACKAGES:
            self.package(identity)

    def package(self, identity, dependency=None, omit=None, extra=None):
        path = self.feed / f'{identity}.{self.version}.nupkg'
        with zipfile.ZipFile(path, 'w') as archive:
            dependencies = '' if dependency is None else f'<dependencies><dependency id="{dependency}" version="1.0.0"/></dependencies>'
            archive.writestr(identity + '.nuspec', f'<package><metadata><id>{identity}</id><version>{self.version}</version>{dependencies}</metadata></package>')
            for notice in ('NOTICE', 'LICENSE-APACHE'):
                if notice != omit:
                    archive.writestr(notice, 'Synthetic license fixture')
            for asset in release.NATIVE.get(identity, ()):
                name = 'runtimes/' + asset
                source = self.root / name
                source.parent.mkdir(parents=True, exist_ok=True)
                source.write_bytes(b'Synthetic ABI test data')
                if name != omit:
                    archive.writestr(name, source.read_bytes())
            if extra:
                archive.writestr(extra, 'Synthetic unexpected payload')

    def test_versions(self):
        self.assertEqual(release.version_from_tag('v1.2.3-preview.1'), self.version)
        for value in ('classic-v1.2.3', '1.2.3', 'v01.2.3', 'v1.2.3-preview.01', 'v1.2.3+private', 'v1.2'):
            with self.assertRaises(ValueError):
                release.version_from_tag(value)

    def test_complete_allowlist(self):
        self.assertEqual(len(release.validate_feed(self.feed, self.version, self.root)), 14)

    def test_reject_retired_package_and_dependency(self):
        self.package('NetWiv.Core')
        with self.assertRaises(ValueError):
            release.validate_feed(self.feed, self.version, self.root)
        (self.feed / f'NetWiv.Core.{self.version}.nupkg').unlink()
        self.package('NetWiv.Desktop', dependency='NetWiv.Core')
        with self.assertRaises(ValueError):
            release.validate_feed(self.feed, self.version, self.root)

    def test_missing_apple_asset_fails_closed(self):
        self.package('NetWiv.Desktop.MacOS', omit='runtimes/osx-arm64/native/libnetwiv-apple.dylib')
        with self.assertRaises(ValueError):
            release.validate_feed(self.feed, self.version, self.root)

    def test_native_input_must_match_and_cannot_add_intel(self):
        (self.root / 'runtimes/osx-arm64/native/libnetwiv-apple.dylib').write_bytes(b'Different input')
        with self.assertRaises(ValueError):
            release.validate_feed(self.feed, self.version, self.root)
        self.package('NetWiv.Desktop.MacOS', extra='runtimes/osx-x64/native/libnetwiv-apple.dylib')
        with self.assertRaises(ValueError):
            release.validate_feed(self.feed, self.version, self.root)

    def test_licenses_and_retired_payload_are_required_boundaries(self):
        self.package('NetWiv.Desktop', omit='NOTICE')
        with self.assertRaises(ValueError):
            release.validate_feed(self.feed, self.version, self.root)
        self.package('NetWiv.Desktop', extra='lib/net8.0/NetWiv.Core.dll')
        with self.assertRaises(ValueError):
            release.validate_feed(self.feed, self.version, self.root)


if __name__ == '__main__':
    unittest.main()
