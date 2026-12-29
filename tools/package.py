"""Package a self-contained desktop build. Run with Python 3.10+ and .NET 10 SDK."""
from pathlib import Path
import xml.etree.ElementTree as ET
import os, sys, shutil, struct, plistlib, subprocess, zipfile, tempfile, argparse

root = Path(__file__).resolve().parents[1]
version = ET.parse(root / 'Desktop/MetaClean.csproj').findtext('PropertyGroup/Version')
if not version:
    raise ValueError('Missing desktop version')
out = root / 'dist'
out.mkdir(exist_ok=True)
parser = argparse.ArgumentParser()
parser.add_argument("rid", choices=["osx-arm64", "osx-x64", "win-x64"])
parser.add_argument("--published", type=Path, help="Package an existing publish directory")
args = parser.parse_args()
rid = args.rid

def run(*args):
    subprocess.run(args, check=True, cwd=root)

def notices(folder):
    cache = Path(os.environ.get("NUGET_PACKAGES", Path.home()/".nuget"/"packages")).resolve()
    net = cache / ('microsoft.netcore.app.runtime.' + rid) / "10.0.16"
    sources = [net/'LICENSE.TXT', net/'THIRD-PARTY-NOTICES.TXT']
    platform = "win32" if rid == "win-x64" else "macos"
    for lib in [f"skiasharp.nativeassets.{platform}/2.88.9", f"harfbuzzsharp.nativeassets.{platform}/8.3.1.1"]:
        sources.extend(cache/lib/title for title in ('LICENSE.txt', 'THIRD-PARTY-NOTICES.txt'))
    if rid.startswith("win"):
        sources.append(cache/'avalonia.angle.windows.natives/2.1.25547.20250602/LICENSE')
    text = (root/'THIRD-PARTY.md').read_text(encoding='utf8')
    for p in sorted((root / 'licenses').iterdir()):
        text += "\n\n" + p.name + "\n" + p.read_text(encoding='utf8')
    for p in sources:
        text += "\n\n" + str(p.relative_to(cache)) + "\n" + p.read_text(encoding='utf-8-sig', errors='replace')
    (folder/'ThirdPartyNotices.txt').write_text(text, encoding='utf8')

with tempfile.TemporaryDirectory(dir=out) as temp:
    stage = Path(temp)
    if rid == 'win-x64':
        dest = stage
        props = ['-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
                 '-p:EnableCompressionInSingleFile=true']
    else:
        bundle = stage/'MetaClean.app'
        base = bundle/'Contents'
        dest = base/'MacOS'
        resources = base/'Resources'
        resources.mkdir(parents=True)
        props = ['-p:PublishSingleFile=true', '-p:EnableCompressionInSingleFile=true']
    if args.published:
        shutil.copytree(args.published, dest, dirs_exist_ok=True)
    else:
        run("dotnet", "publish", "Desktop", "-c", "Release", "-r", rid, "--self-contained", "-m:1",
            "-p:DebugType=None", *props, "-o", str(dest))
    if rid.startswith("osx"):
        plist = dict(CFBundleName='MetaClean', CFBundleDisplayName='净签', CFBundleExecutable='MetaClean',
            CFBundlePackageType='APPL', CFBundleIconFile='AppIcon.icns', CFBundleIdentifier='app.metaclean.desktop',
            CFBundleShortVersionString=version, CFBundleVersion='5', CFBundleInfoDictionaryVersion='6.0',
            LSMinimumSystemVersion='14.0', NSHighResolutionCapable=True,
            NSPrincipalClass='NSApplication', NSHumanReadableCopyright='MetaClean')
        (base/'Info.plist').write_bytes(plistlib.dumps(plist))
        png = (root/'Desktop/icon.png').read_bytes()
        (resources/'AppIcon.icns').write_bytes(struct.pack('>4sI4sI', b'icns',len(png)+16,b'ic09',len(png)+8)+png)
        (dest/'MetaClean').chmod(0o755)
        for p in dest.glob('*.dylib'):
            p.chmod(0o755)
        notices(resources)
        if sys.platform == "darwin":
            run("codesign","--force","--deep","--sign","-",str(bundle))
            run("codesign","--verify","--deep","--strict",str(bundle))
        else:
            run("rcodesign","sign",str(bundle))
            # rcodesign verify expects a CMS certificate. For ad-hoc signatures check
            # the code directory here. macOS builds additionally use codesign --verify.
            from verify_macos import check_bundle
            check_bundle(bundle)
    else:
        assert (dest/'MetaClean.exe').exists()
        notices(stage)
    label = {"win-x64":"Windows-x64","osx-arm64":"macOS-AppleSilicon","osx-x64":"macOS-Intel"}[rid]
    target = out / f'MetaClean-{version}-{label}.zip'
    with zipfile.ZipFile(target,'w',zipfile.ZIP_DEFLATED,compresslevel=6) as z:
        z.write(root/'使用说明.txt', '使用说明.txt')
        for p in sorted(stage.rglob('*')):
            if p.is_file():
                z.write(p, p.relative_to(stage))
    print(target)
