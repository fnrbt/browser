"""Count specific x64 encoder signatures in the single code segment of a v14 snapshot."""
import collections
import hashlib
import mmap
import re
import struct
import sys

# Captured from storeBarrierBytes RAX RCX RCX and storeBarrierWideBytes RAX RCX.
signatures = {
    'W32 barrier': '493b8688faffff7240493b8698faffff7337493b8eb0fbffff732e4883e10775284889c14c29f148c1e90949038e58faffffc601014889c14c29f148c1e91549038ea8fbffffc60101',
    'W64 barrier': '493b8688faffff7231493b8698faffff73284889c14c29f148c1e90949038e58faffffc601014889c14c29f148c1e91549038ea8fbffffc60101',
    'jump over movabs rax,3': 'eb0a48b80300000000000000',
}
with open(sys.argv[1], 'rb') as src, mmap.mmap(src.fileno(), 0, access=mmap.ACCESS_READ) as image:
    if image[:12] != b'BLV4SNAP\x0e\0\0\0' or struct.unpack_from('<I', image, 52)[0] != 1:
        sys.exit('requires single-segment v14 snapshot')
    size, = struct.unpack_from('<Q', image, 64)
    start, end = 4096, 4096 + size
    if end > len(image):
        sys.exit('incomplete segment')
    print('snapshot', hashlib.sha256(image).hexdigest(), 'code bytes', size)
    leaves = {}
    for name, hexbytes in signatures.items():
        pattern = bytes.fromhex(hexbytes)
        prev, run, count = -1000, 0, 0
        runs = collections.Counter()
        for m in re.compile(re.escape(pattern)).finditer(image, start, end):
            if name.endswith('barrier') and m.end() < end and image[m.end()] == 0xc3:
                leaves[m.start()] = name
            if m.start() - prev > 48 and run:
                runs[run] += 1
                run = 0
            run += 1
            count += 1
            prev = m.end()
        runs[run] += 1
        print(name, 'sites', count, 'bytes', count * len(pattern))
        if name == 'W32 barrier':
            print('sites in runs of >=16 (<=48 intervening bytes)', sum(k*n for k, n in runs.items() if k >= 16))
    if leaves:
        calls = collections.Counter()
        for m in re.compile(b'\xe8').finditer(image, start, end - 4):
            target = m.end() + 4 + struct.unpack_from('<i', image, m.end())[0]
            if target in leaves:
                calls[leaves[target]] += 1
        # Exact rel32 destination + entire leaf signature; this is not a disassembler.
        print('barrier+ret signatures', dict(collections.Counter(leaves.values())))
        print('rel32 call signatures targeting leaves', dict(calls))
