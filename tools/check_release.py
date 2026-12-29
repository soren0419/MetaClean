"""Test the published desktop archives. Run in a disposable CI workspace."""
import hashlib
import io
import platform
import plistlib
import shutil
import struct
import subprocess
import sys
import tempfile
import zipfile
import zlib
from pathlib import Path

VERSION = '1.0.1'
HASHES = {
    'Windows-x64': '7c6453311f1fc4296b2e4b61a994b31578979b8118ad8410bc881d6740052c0f',
    'macOS-AppleSilicon': 'a977ad90c03f223a89cfc38d17bce26b3397abf630c982e11ea1b2a81e8e0972',
    'macOS-Intel': 'cee8d078c809e1f71e2e15727d92c9a942654b4ecd5010fac87ee99bd9192a9c',
}
ROOT = Path(__file__).resolve().parents[1]


def run(*cmd):
    subprocess.run(cmd, check=True, cwd=ROOT)


def unpack(label, temp, archives=None):
    target = temp / label
    target.mkdir()
    name = f'MetaClean-{VERSION}-{label}.zip'
    if archives is None:
        archive = target / name
        url = f'https://github.com/soren0419/MetaClean/releases/download/v{VERSION}/{name}'
        run('curl', '--fail', '--silent', '--show-error', '--location', '--retry', '2',
            '--max-time', '120', '--output', archive, url)
    else:
        archive = archives / name
    if hashlib.sha256(archive.read_bytes()).hexdigest() != HASHES[label]:
        raise ValueError(f'Archive checksum mismatch for {name}')
    print('Verified SHA-256', name, flush=True)
    if sys.platform == 'darwin':
        run('ditto', '-x', '-k', archive, target)
    else:
        with zipfile.ZipFile(archive) as zipped:
            zipped.extractall(target)
    if label == 'Windows-x64':
        return target / 'MetaClean.exe'
    app = target / 'MetaClean.app'
    contents = app / 'Contents'
    info = plistlib.loads((contents / 'Info.plist').read_bytes())
    if info['CFBundleShortVersionString'] != VERSION or info['CFBundleIdentifier'] != 'app.metaclean.desktop':
        raise ValueError('Unexpected app metadata')
    binary = contents / 'MacOS' / info['CFBundleExecutable']
    if sys.platform == 'darwin':
        run('codesign', '--verify', '--deep', '--strict', '--verbose=2', app)
        cpu = 'arm64' if label == 'macOS-AppleSilicon' else 'x86_64'
        for path in [binary, *binary.parent.glob('*.dylib')]:
            run('lipo', path, '-verify_arch', cpu)
        print('Verified macOS bundle and architecture', label, flush=True)
    return binary


def read_name(stream):
    size = 0
    for shift in range(0, 35, 7):
        byte = stream.read(1)[0]
        size |= (byte & 127) << shift
        if byte < 128:
            return stream.read(size).decode()
    raise ValueError('Invalid .NET bundle name')


def load_release_code(binary, tests):
    # Read only named assemblies from the pinned .NET single-file bundle.
    data = binary.read_bytes()
    marker = bytes.fromhex('8b1202b96a612038727b930214d7a03213f5b9e6efae3318ee3b2dce24b36aae')
    offset, = struct.unpack_from('<Q', data, data.index(marker) - 8)
    stream = io.BytesIO(data)
    stream.seek(offset)
    major, minor, count = struct.unpack('<iii', stream.read(12))
    if (major, minor) != (6, 0):
        raise ValueError('Unexpected .NET bundle format')
    read_name(stream)
    stream.read(40)  # deps.json and runtimeconfig.json locations, flags
    wanted = {'MetaClean.dll', 'Core.dll', 'PdfSharp.dll'}
    for _ in range(count):
        pos, size, compressed, _kind = struct.unpack('<qqqB', stream.read(25))
        name = read_name(stream)
        if name not in wanted:
            continue
        raw = data[pos:pos + (compressed or size)]
        if compressed:
            raw = zlib.decompress(raw, -15)
        if len(raw) != size or not raw.startswith(b'MZ'):
            raise ValueError(f'Invalid assembly {name}')
        (tests / name).write_bytes(raw)
        wanted.remove(name)
    if wanted:
        raise ValueError(f'Missing assemblies {wanted}')
    print('Using release assemblies from', binary, flush=True)


def main():
    arm = platform.machine().lower() in ('arm64', 'aarch64')
    with tempfile.TemporaryDirectory() as folder:
        temp = Path(folder)
        if sys.platform == 'win32':
            binary = unpack('Windows-x64', temp)
        else:
            label = 'macOS-AppleSilicon' if arm else 'macOS-Intel'
            binary = unpack(label, temp)
            if sys.platform == 'darwin':
                # Both signatures can be checked on either Mac architecture.
                unpack('macOS-Intel' if arm else 'macOS-AppleSilicon', temp)
        if sys.platform in ('darwin', 'win32'):
            # Launch only on the matching OS and CPU. No private documents.
            proc = subprocess.Popen([binary], cwd=temp)
            try:
                status = proc.wait(timeout=12)
                raise RuntimeError(f'Application exited during launch: {status}')
            except subprocess.TimeoutExpired:
                print('Native launch passed: process remained active for 12 seconds.', flush=True)
            finally:
                if proc.poll() is None:
                    proc.terminate()
                    proc.wait(timeout=10)
        else:
            print('Linux: managed assemblies only, no native macOS launch.', flush=True)
        # The checks reference the app at build time. Match the pinned assembly
        # version before loading the binaries from the archived release.
        run('dotnet', 'build', 'Checks', '--configuration', 'Release', '-m:1',
            f'-p:ArchivedDesktopVersion={VERSION}')
        tests = temp / 'tests'
        shutil.copytree(ROOT / 'Checks/bin/Release/net10.0', tests)
        load_release_code(binary, tests)
        run('dotnet', tests / 'Checks.dll')


if __name__ == '__main__':
    main()
