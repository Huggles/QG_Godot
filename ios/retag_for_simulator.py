"""Retag every Mach-O member of a thin arm64 iOS static library as iOS Simulator (platform 2 -> 7)."""
import struct, sys
src, dst = sys.argv[1:3]
d = bytearray(open(src, 'rb').read())
assert d[:8] == b'!<arch>\n', 'not a thin archive'
p, done, old, other = 8, 0, 0, 0
while p + 60 <= len(d):
    name, size = d[p:p+16], int(d[p+48:p+58])
    b = p + 60
    if name.startswith(b'#1/'): b += int(name[3:])
    if d[b:b+4] == b'\xcf\xfa\xed\xfe':
        n, q, hit = struct.unpack_from('<I', d, b+16)[0], b+32, False
        for _ in range(n):
            cmd, sz = struct.unpack_from('<II', d, q)
            if cmd == 0x32 and struct.unpack_from('<I', d, q+8)[0] == 2:
                struct.pack_into('<I', d, q+8, 7); hit = True
            if cmd == 0x25: old += 1
            q += sz
        done += hit; other += not hit
    p += 60 + size; p += p & 1
open(dst, 'wb').write(d)
print(f'retagged {done}, untouched {other}, old-style version commands {old}')
