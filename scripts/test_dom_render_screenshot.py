#!/usr/bin/env python3
import argparse
import os
import re
import struct
import subprocess
import tempfile
import time
import zlib
from pathlib import Path


class ControlClient:
    def __init__(self, in_path: str, resp_path: str) -> None:
        self.fd_in = os.open(in_path, os.O_RDWR)
        self.fd_resp = os.open(resp_path, os.O_RDWR)

    def close(self) -> None:
        try:
            os.close(self.fd_in)
        except OSError:
            pass
        try:
            os.close(self.fd_resp)
        except OSError:
            pass

    def _read_exact(self, n: int, timeout: float = 5.0) -> bytes:
        deadline = time.time() + timeout
        out = b""
        while len(out) < n:
            if time.time() > deadline:
                raise TimeoutError(f"timeout reading {n} bytes (got {len(out)})")
            chunk = os.read(self.fd_resp, n - len(out))
            if not chunk:
                time.sleep(0.01)
                continue
            out += chunk
        return out

    def cmd(self, cmd_id: int, payload: bytes = b"") -> tuple[int, int, bytes]:
        pkt = struct.pack(">II", cmd_id, len(payload)) + payload
        os.write(self.fd_in, pkt)
        hdr = self._read_exact(12)
        resp_cmd, status, length = struct.unpack(">III", hdr)
        body = self._read_exact(length) if length else b""
        return resp_cmd, status, body


def wait_for_fifo_paths(proc: subprocess.Popen[str], timeout: float = 25.0) -> tuple[str, str]:
    pattern = re.compile(r"FIFOs:\s+(\S+)\s+\(in\),\s+(\S+)\s+\(resp\)")
    deadline = time.time() + timeout
    while time.time() < deadline:
        line = proc.stderr.readline()
        if not line:
            if proc.poll() is not None:
                raise RuntimeError("browser exited before FIFO paths were printed")
            continue
        m = pattern.search(line)
        if m:
            return m.group(1), m.group(2)
    raise TimeoutError("timed out waiting for FIFO paths")


def paeth_predictor(a: int, b: int, c: int) -> int:
    p = a + b - c
    pa = abs(p - a)
    pb = abs(p - b)
    pc = abs(p - c)
    if pa <= pb and pa <= pc:
        return a
    if pb <= pc:
        return b
    return c


def decode_png_rgb(png: bytes) -> tuple[int, int, bytes]:
    sig = b"\x89PNG\r\n\x1a\n"
    if not png.startswith(sig):
        raise ValueError("not a PNG")
    pos = len(sig)
    width = height = None
    idat = bytearray()

    while pos + 8 <= len(png):
        length = struct.unpack(">I", png[pos:pos + 4])[0]
        ctype = png[pos + 4:pos + 8]
        chunk = png[pos + 8:pos + 8 + length]
        pos += 12 + length
        if ctype == b"IHDR":
            width, height, bit_depth, color_type, comp, filt, interlace = struct.unpack(">IIBBBBB", chunk)
            if bit_depth != 8 or color_type != 2 or comp != 0 or filt != 0 or interlace != 0:
                raise ValueError("unsupported PNG format")
        elif ctype == b"IDAT":
            idat.extend(chunk)
        elif ctype == b"IEND":
            break

    if width is None or height is None:
        raise ValueError("missing IHDR")

    raw = zlib.decompress(bytes(idat))
    bpp = 3
    stride = width * bpp
    out = bytearray(height * stride)
    src = 0
    dst = 0

    for y in range(height):
        f = raw[src]
        src += 1
        row = bytearray(raw[src:src + stride])
        src += stride

        if f == 0:
            pass
        elif f == 1:
            for i in range(stride):
                left = row[i - bpp] if i >= bpp else 0
                row[i] = (row[i] + left) & 0xFF
        elif f == 2:
            for i in range(stride):
                up = out[dst - stride + i] if y > 0 else 0
                row[i] = (row[i] + up) & 0xFF
        elif f == 3:
            for i in range(stride):
                left = row[i - bpp] if i >= bpp else 0
                up = out[dst - stride + i] if y > 0 else 0
                row[i] = (row[i] + ((left + up) // 2)) & 0xFF
        elif f == 4:
            for i in range(stride):
                left = row[i - bpp] if i >= bpp else 0
                up = out[dst - stride + i] if y > 0 else 0
                up_left = out[dst - stride + i - bpp] if (y > 0 and i >= bpp) else 0
                row[i] = (row[i] + paeth_predictor(left, up, up_left)) & 0xFF
        else:
            raise ValueError(f"unsupported filter {f}")

        out[dst:dst + stride] = row
        dst += stride

    return width, height, bytes(out)


def sample_rgb(rgb: bytes, width: int, x: int, y: int) -> tuple[int, int, int]:
    off = (y * width + x) * 3
    return rgb[off], rgb[off + 1], rgb[off + 2]


def main() -> int:
    parser = argparse.ArgumentParser(description="Verify visible DOM mutation in screenshot")
    parser.add_argument("--app-dll", default="app/bin/Release/net10.0/App.dll")
    args = parser.parse_args()

    app_dll = Path(args.app_dll)
    if not app_dll.exists():
        print(f"error: app dll not found: {app_dll}")
        return 2

    with tempfile.TemporaryDirectory(prefix="browser-dom-shot-") as tmpdir:
        td = Path(tmpdir)
        html = """<!doctype html><html><body style="margin:0;background:#ffffff;">
<script>
var box = document.createElement('div');
if (box) {
  box.setAttribute('style', 'width:120px;height:90px;background:#00ff00;margin-left:20px;margin-top:20px;');
  box.textContent = 'ok';
  document.body.appendChild(box);
}
</script>
</body></html>"""
        page = td / "index.html"
        page.write_text(html, encoding="utf-8")

        proc = None
        client = None
        try:
            launch_error: Exception | None = None
            for _attempt in range(2):
                if proc is not None and proc.poll() is None:
                    try:
                        proc.terminate()
                        proc.wait(timeout=2)
                    except Exception:
                        proc.kill()
                proc = subprocess.Popen(
                    ["dotnet", str(app_dll), "--browse", str(page), "--control"],
                    stdin=subprocess.DEVNULL,
                    stdout=subprocess.DEVNULL,
                    stderr=subprocess.PIPE,
                    text=True,
                    bufsize=1,
                )
                try:
                    in_path, resp_path = wait_for_fifo_paths(proc)
                    launch_error = None
                    break
                except Exception as ex:
                    launch_error = ex
                    continue

            if launch_error is not None:
                raise launch_error

            client = ControlClient(in_path, resp_path)

            _, status, _ = client.cmd(2, str(page).encode("utf-8"))
            if status != 0:
                print("FAIL: navigate command failed")
                return 1

            _, status, png = client.cmd(1, b"\x01")
            if status != 0 or not png.startswith(b"\x89PNG\r\n\x1a\n"):
                print("FAIL: screenshot command failed")
                return 1

            out_png = Path("renders/dom-mutation-screenshot.png")
            out_png.parent.mkdir(parents=True, exist_ok=True)
            out_png.write_bytes(png)

            width, height, rgb = decode_png_rgb(png)
            # Inside JS-created green box at (20,20) with size 120x90.
            r, g, b = sample_rgb(rgb, width, 60, 60)
            print(f"sample(60,60) rgb=({r},{g},{b}) from {width}x{height}")
            if g > 200 and r < 40 and b < 40:
                print(f"PASS: DOM mutation visible in screenshot ({out_png})")
                return 0
            print(f"FAIL: expected green box after mutation, got rgb=({r},{g},{b})")
            return 1
        finally:
            if client is not None:
                try:
                    client.cmd(6)
                except Exception:
                    pass
                client.close()
            if proc.poll() is None:
                try:
                    proc.terminate()
                    proc.wait(timeout=2)
                except Exception:
                    proc.kill()
            if proc.stderr is not None:
                proc.stderr.close()


if __name__ == "__main__":
    raise SystemExit(main())
