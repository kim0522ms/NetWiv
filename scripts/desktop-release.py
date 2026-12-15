"""Validate and bundle the independent development-preview feed. Never publish."""
import argparse
import hashlib
import json
import re
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path

PACKAGES = ('NetWiv.Desktop', 'NetWiv.Desktop.Assets', 'NetWiv.Desktop.Services',
            'NetWiv.Desktop.Generators', 'NetWiv.Desktop.Extensions', 'NetWiv.Desktop.Integration',
            'NetWiv.Desktop.Bindings', 'NetWiv.Desktop.Blazor', 'NetWiv.Desktop.Windows',
            'NetWiv.Desktop.Linux', 'NetWiv.Desktop.MacOS', 'NetWiv.Desktop.Sdk',
            'NetWiv.Toolchain', 'NetWiv.Security.Vault')
NATIVE = {
    'NetWiv.Desktop.Windows': ('win-x64/native/WebView2Loader.dll',),
    'NetWiv.Desktop.MacOS': ('osx-arm64/native/libnetwiv-apple.dylib', 'osx-arm64/native/libdesktop-apple.dylib'),
    'NetWiv.Security.Vault': ('win-x64/native/libsodium.dll', 'linux-x64/native/libsodium.so', 'osx-arm64/native/libsodium.dylib'),
}
FORBIDDEN = re.compile(r'NetWiv\.(?:Core|Platform|Plugin|Cli|Build|Hosting|BlazorHybrid)(?:\.|$)|netwiv[_-]native|tauri|(?:^|[/_.-])(?:wry|tao|muda|stronghold)(?:[/_.-]|$)', re.I)


def version_from_tag(tag):
    number = r'(?:0|[1-9][0-9]*)'
    if not re.fullmatch(rf'v{number}\.{number}\.{number}(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?', tag):
        raise ValueError('Use a semantic version tag without build metadata.')
    version = tag[1:]
    if '-' in version and any(part.isdigit() and len(part) > 1 and part.startswith('0') for part in version.split('-', 1)[1].split('.')):
        raise ValueError('Numeric prerelease identifiers cannot have leading zeros.')
    return version


def release_version(repository, tag):
    version = version_from_tag(tag)
    api = repository / 'packages/desktop-api'
    package = json.loads((api / 'package.json').read_text(encoding='utf-8-sig'))
    lock = json.loads((api / 'package-lock.json').read_text(encoding='utf-8-sig'))
    declared = {
        'Directory.Build.props': ET.parse(repository / 'Directory.Build.props').findtext('PropertyGroup/Version'),
        'packages/desktop-api/package.json': package.get('version'),
        'packages/desktop-api/package-lock.json': lock.get('version'),
        'packages/desktop-api/package-lock.json packages[""]': lock.get('packages', {}).get('', {}).get('version'),
    }
    for source, value in declared.items():
        if value != version:
            raise ValueError(f'{source} declares {value!r}, expected {version} for {tag}.')
    return version


def validate_feed(feed, version, native):
    version_from_tag('v' + version)
    packages = sorted(feed.glob('*.nupkg'))
    if {item.name for item in packages} != {f'{identity}.{version}.nupkg' for identity in PACKAGES}:
        raise ValueError('The feed must contain exactly the independent package allowlist at one version.')
    for file in packages:
        with zipfile.ZipFile(file) as archive:
            names = archive.namelist()
            manifests = [name for name in names if name.endswith('.nuspec')]
            if len(manifests) != 1:
                raise ValueError('A package must contain one identity manifest.')
            metadata = ET.fromstring(archive.read(manifests[0]))
            for element in metadata.iter():
                element.tag = element.tag.split('}')[-1]
            identity = metadata.findtext('metadata/id')
            if identity not in PACKAGES or metadata.findtext('metadata/version') != version or file.name != f'{identity}.{version}.nupkg':
                raise ValueError('Package identity/version mismatch.')
            for dependency in metadata.findall('.//dependency'):
                if FORBIDDEN.search(dependency.attrib.get('id', '')):
                    raise ValueError('A retired runtime dependency reached the release feed.')
            for notice in ('NOTICE', 'LICENSE-APACHE'):
                if notice not in names or not archive.read(notice):
                    raise ValueError('A package is missing its license or attribution notice.')
            for name in names:
                if name.startswith(('lib/', 'runtimes/', 'tools/', 'analyzers/')) and FORBIDDEN.search(name):
                    raise ValueError('A retired runtime payload reached the release feed.')
            expected = {'runtimes/' + name for name in NATIVE.get(identity, ())}
            actual = {name for name in names if name.startswith('runtimes/') and '/native/' in name and not name.endswith('/')}
            if actual != expected:
                raise ValueError('Missing or unexpected native release payload.')
            for name in expected:
                content = archive.read(name)
                if not content:
                    raise ValueError('A native release payload is empty.')
                if not name.endswith('/WebView2Loader.dll'):
                    source = native / name
                    if not source.is_file() or source.read_bytes() != content:
                        raise ValueError('A native payload differs from its tested CI input.')
    return packages


def bundle(repository, feed, output, version, revision, native):
    if not re.fullmatch('[0-9a-f]{40}', revision):
        raise ValueError('A full public source revision is required.')
    packages = validate_feed(feed, version, native)
    files = {f'packages/{item.name}': item.read_bytes() for item in packages}
    for name in ('LICENSE-APACHE', 'NOTICE', 'THIRD-PARTY-NOTICES.md'):
        files[name] = (repository / name).read_bytes()
    files['README.md'] = (repository / 'docs/release-packages.md').read_bytes()
    files['SOURCE.txt'] = f'NetWiv {version} development preview\nSource commit: {revision}\n'.encode()
    files['SHA256SUMS'] = ''.join(f'{hashlib.sha256(data).hexdigest()}  {name}\n' for name, data in sorted(files.items())).encode()
    output.mkdir(parents=True, exist_ok=False)
    archive = output / f'NetWiv-{version}-packages.zip'
    with zipfile.ZipFile(archive, 'w', zipfile.ZIP_DEFLATED) as destination:
        for name, data in sorted(files.items()):
            destination.writestr(name, data)
    (output / 'SHA256SUMS').write_text(f'{hashlib.sha256(archive.read_bytes()).hexdigest()}  {archive.name}\n', encoding='utf-8')
    (output / 'release-notes.md').write_text(
        f'NetWiv {version} — independent development preview.\n\nSource commit: `{revision}`\n\n'
        'Contains only the independent .NET SDK, tooling, owned frontend resources and required native C ABI assets. '
        'The retired Core/Platform runtime and Rust adapter are excluded. Blazor is managed and untrimmed only.\n\n'
        'The workflow requires platform native managed/AOT, package-consumer and package lifecycle gates before creating this draft. '
        'Hosted jobs do not establish physical-device acceptance. Real-certificate signing, minimum-OS and complete platform acceptance '
        'remain separately bounded by the project documentation. This is not a GA declaration.\n\n'
        'Packages are not uploaded to NuGet.org. See the bundled README and notices.\n', encoding='utf-8')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest='command', required=True)
    tag = commands.add_parser('version'); tag.add_argument('tag')
    pack = commands.add_parser('bundle')
    for argument in ('feed', 'output', 'native'):
        pack.add_argument('--' + argument, type=Path, required=True)
    pack.add_argument('--version', required=True); pack.add_argument('--revision', required=True)
    args = parser.parse_args()
    repository = Path(__file__).resolve().parent.parent
    if args.command == 'version':
        print(release_version(repository, args.tag))
    else:
        bundle(repository, args.feed, args.output, args.version, args.revision, args.native)
