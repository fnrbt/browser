"""Exercise the Linux mailbox with actual encoded input, not a decoder stub."""

import fcntl
import mmap
import os
from pathlib import Path
import select
import struct
import subprocess
import sys
import tempfile
from collections import namedtuple


IMAGE, OPEN, NEXT, SEEK, RESET = range(1, 6)
OK, BGRA, PCM, EOF, NEED_INPUT = range(5)
VIDEO, AUDIO, DIRECT, MORE, PREMULTIPLY = 1, 2, 4, 8, 16
OUTPUT = 4096
INPUT = OUTPUT + 64 * 1024**2
Reply = namedtuple('Reply', 'status size w h tracks samples pts duration num den source_w source_h')


class Worker:
    def __init__(self, exe, parent_fd):
        fd = os.memfd_create('media', os.MFD_ALLOW_SEALING | os.MFD_CLOEXEC)
        try:
            os.ftruncate(fd, INPUT + 2 * 1024**2)
            fcntl.fcntl(fd, fcntl.F_ADD_SEALS,
                        fcntl.F_SEAL_GROW | fcntl.F_SEAL_SHRINK | fcntl.F_SEAL_SEAL)
            self.mail = mmap.mmap(fd, 0)
            args = [exe]
            if parent_fd or fd != 3:
                args.extend(['--parent-fd', str(fd)])
            self.proc = subprocess.Popen(args, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                         pass_fds=() if len(args) > 1 else (fd,))
            self.fd = fd
        except BaseException:
            os.close(fd)
            raise
        self.length = 0

    def close(self):
        self.proc.stdin.close()
        self.proc.stdout.close()
        os.close(self.fd)
        self.mail.close()
        assert self.proc.wait(timeout=5) == 0

    def append(self, data):
        offset = INPUT + self.length
        self.mail[offset:offset + len(data)] = data
        self.length += len(data)

    def load(self, data):
        self.length = 0
        self.append(data)

    def request(self, op, flags=0, seek=0):
        struct.pack_into('<IIIIq', self.mail, 0, 0x314D4252, op, self.length, flags, seek)
        self.proc.stdin.write(b'\x01')
        self.proc.stdin.flush()
        assert select.select([self.proc.stdout], [], [], 5)[0], 'mailbox timeout'
        assert self.proc.stdout.read(1) == b'\x01', 'worker exited'
        return Reply(*struct.unpack_from('<iIIIIIqqIIII', self.mail, 32))

    def pixel(self):
        return self.mail[OUTPUT:OUTPUT + 4]


def encode(path, *args):
    subprocess.run(['ffmpeg', '-v', 'error', '-nostdin', '-filter_complex_threads', '1',
                    *args, '-threads', '1', path], check=True, timeout=10)
    return path.read_bytes()


def images(w, root):
    w.load((Path(__file__).parent.parent / 'app/assets/test-images/kimono.avif').read_bytes())
    image = w.request(IMAGE)
    assert (image.status, image.w, image.h, image.size) == (BGRA, 722, 1024, 722 * 1024 * 4)
    assert w.pixel()[3] == 255
    w.load(encode(root / 'alpha.avif', '-f', 'lavfi', '-i', 'color=red@0.5:s=12x10,format=yuva444p',
                  '-filter_complex', '[0:v]split[c][a];[a]alphaextract[a]', '-map', '[c]', '-map', '[a]',
                  '-c:v', 'libaom-av1', '-cpu-used', '8', '-still-picture', '1', '-frames:v', '1'))
    assert w.request(IMAGE).status == BGRA
    b, g, r, a = w.pixel()
    assert b < 10 and g < 10 and r > 240 and 120 <= a <= 135
    assert w.request(IMAGE, PREMULTIPLY).status == BGRA
    assert abs(w.pixel()[2] - a) <= 5 and w.pixel()[3] == a
    for data in (b'not an image', b'#EXTM3U\n#EXTINF:10,\nfile:///not-media\n'):
        w.load(data)
        result = w.request(IMAGE)
        assert result.status < 0 and not result.size


def movies(w, root):
    movie = root / 'clip.mp4'
    w.load(encode(movie, '-f', 'lavfi', '-i', 'testsrc2=size=96x64:rate=10:duration=1.5',
                  '-f', 'lavfi', '-i', 'sine=frequency=440:duration=1.5:sample_rate=44100',
                  '-c:v', 'libx264', '-g', '5', '-c:a', 'aac', '-movflags', '+faststart'))
    result = w.request(OPEN)
    assert (result.status, result.w, result.h, result.tracks) == (OK, 96, 64, VIDEO | AUDIO)
    assert result.num == 10 * result.den and result.duration == 1500000
    video_pts, samples = [], 0
    while True:
        result = w.request(NEXT)
        if result.status == EOF:
            break
        if result.status == BGRA:
            video_pts.append(result.pts)
            assert result.size == 96 * 64 * 4 and w.pixel()[3] == 255
        else:
            assert result.status == PCM and result.size == result.samples * 4
            if not samples:
                stereo = struct.unpack_from('<200h', w.mail, OUTPUT)
                assert max(stereo) > 1000 and stereo[::2] == stereo[1::2]
            samples += result.samples
    assert video_pts == list(range(0, 1500000, 100000)) and 72000 <= samples <= 73200
    assert w.request(SEEK, seek=751000).status == OK
    first = {}
    while len(first) != 2:
        result = w.request(NEXT)
        assert result.status in (BGRA, PCM)
        first.setdefault(result.status, result.pts)
    assert first[BGRA] == 800000 and 751000 <= first[PCM] < 751025
    assert w.request(SEEK, seek=0).status == OK
    assert w.request(NEXT).pts == 0
    assert w.request(RESET).status == OK and w.request(NEXT).status < 0

    # Supply only an init segment, then append across atom and packet boundaries.
    frag = encode(root / 'fragments.mp4', '-i', movie, '-c', 'copy', '-movflags',
                  '+empty_moov+frag_keyframe+default_base_moof')
    pos = frag.index(b'moof') - 4
    w.load(frag[:pos])
    op, frames, before_end = OPEN, [], False
    while True:
        more = pos < len(frag)
        result = w.request(op, VIDEO | DIRECT | (MORE if more else 0))
        if result.status == NEED_INPUT:
            assert more
            w.append(frag[pos:pos + 997])
            pos = w.length
        elif op == OPEN:
            assert result.status == OK and result.tracks == VIDEO
            op = NEXT
        elif result.status == EOF:
            break
        else:
            assert result.status == BGRA
            frames.append(result.pts)
            before_end |= more
    assert before_end and len(frames) == 15 and frames == sorted(frames)
    assert w.request(RESET).status == OK

    # A sub-2KiB WebM must not wait for endStream to display its first frame.
    w.load(encode(root / 'alpha.webm', '-f', 'lavfi', '-i',
                  'color=red@0.5:s=40x22:r=5:d=1,format=yuva420p', '-c:v', 'libvpx-vp9',
                  '-cpu-used', '8', '-auto-alt-ref', '0'))
    flags = VIDEO | DIRECT | MORE | PREMULTIPLY
    assert w.request(OPEN, flags).status == OK
    for _ in range(5):
        assert w.request(NEXT, flags).status == BGRA
        _, _, r, a = w.pixel()
        assert 120 <= a <= 135 and abs(r - a) <= 5
    assert w.request(NEXT, flags).status == NEED_INPUT
    assert w.request(RESET).status == OK

    w.load(encode(root / 'short.ts', '-f', 'lavfi', '-i', 'color=blue:s=16x16:r=25:d=0.12',
                  '-c:v', 'libx264', '-g', '1', '-f', 'mpegts'))
    assert w.request(OPEN, VIDEO | DIRECT).status == OK
    assert w.request(NEXT).status == BGRA and w.pixel()[0] > 230
    assert w.request(RESET).status == OK

    w.load(encode(root / 'wide.mp4', '-f', 'lavfi', '-i', 'color=red:s=4098x16:r=1:d=1',
                  '-c:v', 'libx264', '-preset', 'ultrafast'))
    assert w.request(OPEN, VIDEO | DIRECT).status < 0


if __name__ == '__main__':
    with tempfile.TemporaryDirectory() as folder:
        for suite in (images, movies):
            worker = Worker(sys.argv[1], parent_fd=suite is movies)
            try:
                suite(worker, Path(folder))
            finally:
                worker.close()
            print(f'{suite.__name__}: ok')
