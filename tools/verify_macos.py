"""Consistency checks for ad-hoc macOS builds, not a substitute for Gatekeeper."""
import hashlib
import plistlib
import struct
from pathlib import Path

def require(ok, message):
    if not ok:
        raise ValueError(message)

def slices(data):
    if data[:4] == b'\xca\xfe\xba\xbe':
        n, = struct.unpack_from('>I',data,4)
        for i in range(n):
            _,_,start,size,_ = struct.unpack_from('>IIIII',data,8+20*i)
            yield data[start:start+size]
    else:
        yield data

def verify_image(data, resources):
    require(data[:4] == b'\xcf\xfa\xed\xfe', 'Expected 64-bit Mach-O')
    count, = struct.unpack_from('<I',data,16)
    cmd_offset = 32
    for _ in range(count):
        cmd, size = struct.unpack_from('<II',data,cmd_offset)
        if cmd == 0x1d:
            start, length = struct.unpack_from('<II',data,cmd_offset+8)
            break
        cmd_offset += size
    else:
        raise ValueError('No LC_CODE_SIGNATURE')
    blob = data[start:start+length]
    magic,total,n = struct.unpack_from('>3I',blob)
    require(magic == 0xfade0cc0 and total <= length, 'Malformed signature header')
    slots = dict(struct.unpack_from('>II',blob,12+8*i) for i in range(n))
    cd = blob[slots[0]:]
    magic,_,_,flags,base,_,special,pages,limit = struct.unpack_from('>9I',cd)
    require(magic == 0xfade0c02 and limit == start and flags & 2, 'Unexpected ad-hoc signature')
    width, kind, _, power = struct.unpack_from('>4B',cd,36)
    algo = {1:'sha1', 2:'sha256', 3:'sha256', 4:'sha384'}[kind]
    block = 1 << power
    require((limit+block-1)//block == pages, 'Code size mismatch')
    def check(i, raw):
        pos = base + i*width
        digest = hashlib.new(algo,raw).digest()[:width]
        require(cd[pos:pos+width] == digest, f'Code directory hash mismatch at slot {i}')
    for i in range(pages):
        check(i,data[i*block:min(limit,(i+1)*block)])
    for i, path in resources.items():
        require(i <= special, 'Missing resource hash')
        check(-i,path.read_bytes())

def check_bundle(bundle):
    base = Path(bundle)/'Contents'
    info = base/'Info.plist'
    plist = plistlib.loads(info.read_bytes())
    main = base/'MacOS'/plist['CFBundleExecutable']
    resources = {1:info, 3:base/'_CodeSignature'/'CodeResources'}
    require(main.stat().st_mode & 0o111, 'Main executable lost permission bits')
    for path in [main, *main.parent.glob('*.dylib')]:
        for image in slices(memoryview(path.read_bytes())):
            verify_image(image,resources if path == main else {})
    print('Verified ad-hoc code pages and Info.plist / CodeResources hashes:', bundle)

if __name__ == '__main__':
    import sys
    check_bundle(sys.argv[1])
