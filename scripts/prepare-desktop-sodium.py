"""Prepare pinned libsodium C ABI assets on the matching supported host."""
import argparse
import hashlib
import platform
import shutil
import subprocess
import urllib.request
import zipfile
from pathlib import Path

VERSION = '1.0.22'
SOURCE_URL = f'https://download.libsodium.org/libsodium/releases/libsodium-{VERSION}.tar.gz'
SOURCE_SHA256 = 'adbdd8f16149e81ac6078a03aca6fc03b592b89ef7b5ed83841c086191be3349'
WINDOWS_URL = f'https://github.com/jedisct1/libsodium/releases/download/{VERSION}-RELEASE/libsodium-{VERSION}-msvc.zip'
WINDOWS_SHA256 = '3e03a726fac4bc09cb61d8f29d658ef7a5eca0811de59082130414f7ca2e4279'


def prepare(rid, output):
    hosts = {'win-x64': ('Windows', 'AMD64'), 'linux-x64': ('Linux', 'x86_64'), 'osx-arm64': ('Darwin', 'arm64')}
    if rid not in hosts or (platform.system(), platform.machine()) != hosts[rid]:
        raise ValueError('Build this asset on its supported native host architecture.')
    output = output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    windows = rid == 'win-x64'
    archive = output / ('source.zip' if windows else 'source.tar.gz')
    with urllib.request.urlopen(WINDOWS_URL if windows else SOURCE_URL, timeout=120) as response:
        data = response.read(64 * 1024 * 1024 + 1)
    if len(data) > 64 * 1024 * 1024 or hashlib.sha256(data).hexdigest() != (WINDOWS_SHA256 if windows else SOURCE_SHA256):
        raise ValueError('Pinned libsodium download checksum mismatch.')
    archive.write_bytes(data)
    destination = output / 'runtimes' / rid / 'native'
    destination.mkdir(parents=True)
    if windows:
        with zipfile.ZipFile(archive) as package:
            (destination / 'libsodium.dll').write_bytes(package.read('libsodium/x64/Release/v143/dynamic/libsodium.dll'))
    else:
        subprocess.run(['tar', '-xzf', str(archive), '-C', str(output)], check=True)
        source = output / f'libsodium-{VERSION}'
        install = output / 'install'
        subprocess.run(['./configure', '--enable-shared', '--disable-static', f'--prefix={install}'], cwd=source, check=True)
        subprocess.run(['make', '-j2'], cwd=source, check=True)
        subprocess.run(['make', 'check', '-j2'], cwd=source, check=True)
        subprocess.run(['make', 'install'], cwd=source, check=True)
        name = 'libsodium.dylib' if rid == 'osx-arm64' else 'libsodium.so'
        shutil.copyfile(install / 'lib' / name, destination / name)
    print(f'Prepared pinned libsodium {VERSION} C ABI asset for {rid}.')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('rid', choices=['win-x64', 'linux-x64', 'osx-arm64'])
    parser.add_argument('output', type=Path)
    args = parser.parse_args()
    prepare(args.rid, args.output)
