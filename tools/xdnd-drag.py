#!/usr/bin/env python3
"""A minimal XDND drag source over the raw X11 protocol, to check the browser's file drops
headed (Xvfb has no file manager): drags files onto the window that advertises XdndAware,
at window point (x, y), serves the text/uri-list when asked, and prints the target's
XdndStatus and XdndFinished. The X server must accept connections without auth (Xvfb -ac).
Usage: tools/xdnd-drag.py :97 x y file...   (BROWSER_XDND_TRACE=1 logs the browser's side)"""
import socket, struct, sys, time, os, select
disp, wx, wy, files = sys.argv[1], int(sys.argv[2]), int(sys.argv[3]), sys.argv[4:]
s = socket.socket(socket.AF_UNIX); s.connect('/tmp/.X11-unix/X' + disp.lstrip(':'))
s.sendall(struct.pack('<cxHHHHxx', b'l', 11, 0, 0, 0))
def recv(n):
    b = b''
    while len(b) < n:
        c = s.recv(n - len(b))
        if not c: raise SystemExit('connection closed')
        b += c
    return b
head = recv(8); assert head[0] == 1, 'setup failed'
body = recv(struct.unpack('<H', head[6:8])[0] * 4)
rid_base, rid_mask = struct.unpack('<II', body[4:12])
vlen, nscreens, nformats = struct.unpack('<H', body[16:18])[0], body[20], body[21]
off = 32 + ((vlen + 3) & ~3) + 8 * nformats
root = struct.unpack('<I', body[off:off + 4])[0]
seq = 0
events = []
def req(data, reply=False):
    global seq
    s.sendall(data); seq += 1
    if not reply: return None
    while True:
        h = recv(32)
        if h[0] == 1:
            extra = recv(struct.unpack('<I', h[4:8])[0] * 4)
            return h + extra
        if h[0] == 0: raise SystemExit('X error %d' % h[1])
        events.append(h)
def pad(b): return b + b'\0' * ((4 - len(b) % 4) % 4)
def atom(name):
    n = name.encode()
    r = req(struct.pack('<BBHHxx', 16, 0, 2 + len(pad(n)) // 4, len(n)) + pad(n), True)
    return struct.unpack('<I', r[8:12])[0]
A = {n: atom(n) for n in ['XdndAware','XdndEnter','XdndPosition','XdndStatus','XdndDrop','XdndFinished','XdndLeave','XdndSelection','text/uri-list','XdndActionCopy']}
# The target: a child of the root with XdndAware.
r = req(struct.pack('<BxHI', 15, 2, root), True)
n = struct.unpack('<H', r[16:18])[0]
children = struct.unpack('<%dI' % n, r[32:32 + 4 * n])
target = None
for w in children:
    p = req(struct.pack('<BBHIIIII', 20, 0, 6, w, A['XdndAware'], 0, 0, 1), True)
    if struct.unpack('<I', p[8:12])[0] != 0: target = w
if not target: raise SystemExit('no XdndAware window')
t = req(struct.pack('<BxHIIhh', 40, 4, target, root, wx, wy), True)
rx, ry = struct.unpack('<hh', t[12:16])
src = rid_base | 1
req(struct.pack('<BBHIIhhHHHHII', 1, 0, 8, src, root, 0, 0, 1, 1, 0, 2, 0, 0))   # InputOnly window
req(struct.pack('<BxHIII', 22, 4, src, A['XdndSelection'], 0))                     # SetSelectionOwner
def client_message(kind, data):
    ev = struct.pack('<BBHII', 33, 32, 0, target, A[kind]) + struct.pack('<5I', *(data + [0] * (5 - len(data))))
    req(struct.pack('<BBHII', 25, 0, 11, target, 0) + ev)
def wait_event(pred, timeout=5.0):
    end = time.time() + timeout
    while time.time() < end:
        for i, e in enumerate(events):
            if e[0] == 0:
                print('X error code=%d major=%d' % (e[1], e[10])); events.pop(i); break
            if pred(e): return events.pop(i)
        if select.select([s], [], [], 0.1)[0]:
            events.append(recv(32))
    raise SystemExit('timeout waiting for an event')
client_message('XdndEnter', [src, 5 << 24, A['text/uri-list']])
client_message('XdndPosition', [src, 0, (rx << 16) | ry, 0, A['XdndActionCopy']])
st = wait_event(lambda e: e[0] & 0x7f == 33 and struct.unpack('<I', e[8:12])[0] == A['XdndStatus'])
print('status accept=%d' % (struct.unpack('<I', st[16:20])[0] & 1))
client_message('XdndDrop', [src, 0, 0])
sr = wait_event(lambda e: e[0] & 0x7f == 30)        # SelectionRequest
_, _, time_, owner, requestor, selection, tgt, prop, _ = struct.unpack('<BxHIIIIIII', sr)
uris = ''.join('file://' + os.path.abspath(f) + '\r\n' for f in files).encode()
req(struct.pack('<BBHIIIBxxxI', 18, 0, 6 + len(pad(uris)) // 4, requestor, prop, tgt, 8, len(uris)) + pad(uris))
ev = struct.pack('<BxHIIIII', 31, 0, time_, requestor, selection, tgt, prop) + b'\0' * 8
req(struct.pack('<BBHII', 25, 0, 11, requestor, 0) + ev)
fin = wait_event(lambda e: e[0] & 0x7f == 33 and struct.unpack('<I', e[8:12])[0] == A['XdndFinished'])
print('finished accepted=%d' % (struct.unpack('<I', fin[16:20])[0] & 1))
