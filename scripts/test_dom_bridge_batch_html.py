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


def wait_for_fifo_paths(proc: subprocess.Popen[str], timeout: float = 30.0) -> tuple[str, str]:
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

        if f == 1:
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
        elif f != 0:
            raise ValueError(f"unsupported filter {f}")

        out[dst:dst + stride] = row
        dst += stride

    return width, height, bytes(out)


def sample_rgb(rgb: bytes, width: int, x: int, y: int) -> tuple[int, int, int]:
    off = (y * width + x) * 3
    return rgb[off], rgb[off + 1], rgb[off + 2]

def count_color_region(rgb: bytes, width: int, height: int, pred) -> tuple[int, tuple[int, int, int, int] | None]:
    count = 0
    min_x, min_y = width, height
    max_x, max_y = -1, -1
    stride = width * 3
    for y in range(height):
        row = y * stride
        for x in range(width):
            i = row + x * 3
            r, g, b = rgb[i], rgb[i + 1], rgb[i + 2]
            if pred(r, g, b):
                count += 1
                if x < min_x:
                    min_x = x
                if y < min_y:
                    min_y = y
                if x > max_x:
                    max_x = x
                if y > max_y:
                    max_y = y
    if count == 0:
        return 0, None
    return count, (min_x, min_y, max_x, max_y)


def main() -> int:
    parser = argparse.ArgumentParser(description="Batch bridge features in one HTML and validate rendering + click")
    parser.add_argument("--app-dll", default="app/bin/Release/net10.0/App.dll")
    args = parser.parse_args()

    app_dll = Path(args.app_dll)
    if not app_dll.exists():
        print(f"error: app dll not found: {app_dll}")
        return 2

    with tempfile.TemporaryDirectory(prefix="browser-dom-batch-") as tmpdir:
        td = Path(tmpdir)
        target = td / "target.html"
        target.write_text("<!doctype html><html><body><h1>TARGET</h1></body></html>", encoding="utf-8")

        page = td / "index.html"
        page.write_text(
            """<!doctype html><html><body style="margin:0;background:#fff;">
<div id="seed" style="width:100px;height:70px;background:#ff0000;margin-left:10px;margin-top:10px;"></div>
<script>
var seed = document.getElementById('seed');
if (seed) {
  seed.setAttribute('style', 'width:100px;height:70px;background:#00ff00;margin-left:10px;margin-top:10px;');
  seed.textContent = 'seed-updated';
}
var getById = document.getElementById;
var seedByCall = getById.call(document, 'seed');
if (seedByCall) {
  seedByCall.setAttribute('style', 'width:100px;height:70px;background:#00ff00;margin-left:10px;margin-top:10px;');
}

var panel = document.createElement('div');
if (panel) {
  panel.setAttribute('style', 'width:140px;height:80px;background:#0000ff;margin-left:150px;margin-top:10px;');
  panel.textContent = 'panel';
  document.body.appendChild(panel);
}

// Native-class style dispatch case: extracted methods called with explicit `this`.
var panel2 = document.createElement('div');
if (panel2 && panel) {
  var setAttr = panel2.setAttribute;
  setAttr.call(panel2, 'style', 'width:80px;height:50px;background:#0000ff;margin-left:320px;margin-top:10px;');
  var append = document.body.appendChild;
  append.call(document.body, panel2);
}

var link = document.createElement('a');
if (link) {
  link.setAttribute('href', 'target.html');
  link.setAttribute('style', 'display:block;width:150px;height:60px;background:#cccccc;margin-left:10px;margin-top:20px;font-size:24px;line-height:60px;padding-left:12px;');
  link.textContent = 'GO';
  document.body.appendChild(link);
}
</script>
</body></html>""",
            encoding="utf-8",
        )

        proc = None
        client = None
        try:
            launch_error: Exception | None = None
            in_path = ""
            resp_path = ""
            for _ in range(4):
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
                    time.sleep(0.15)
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

            out_png = Path("renders/dom-bridge-batch.png")
            out_png.parent.mkdir(parents=True, exist_ok=True)
            out_png.write_bytes(png)

            width, height, rgb = decode_png_rgb(png)
            seed_r, seed_g, seed_b = sample_rgb(rgb, width, 40, 40)      # green seed box
            panel_r, panel_g, panel_b = sample_rgb(rgb, width, 210, 100)     # first blue panel
            blue_count, blue_bbox = count_color_region(
                rgb, width, height, lambda r, g, b: b > 200 and r < 40 and g < 40
            )
            print(
                f"sample seed rgb=({seed_r},{seed_g},{seed_b}) "
                f"panel rgb=({panel_r},{panel_g},{panel_b}) "
                f"blue_count={blue_count} blue_bbox={blue_bbox}"
            )
            if not (seed_g > 200 and seed_r < 40 and seed_b < 40):
                print("FAIL: seed box was not mutated to green")
                return 1
            if not (panel_b > 200 and panel_r < 40 and panel_g < 40):
                print("FAIL: created panel is not visible as blue")
                return 1
            if blue_count < 15000:
                print("FAIL: expected two blue regions (prototype-dispatched panel2 missing)")
                return 1

            # Click around expected link region (layout can vary as features evolve).
            clicked = False
            for y in (170, 190, 210, 230, 250, 270):
                for x in (25, 50, 80, 110, 140):
                    _, status, body = client.cmd(12, f"{x},{y}".encode("utf-8"))
                    if status != 0 or body != b"1":
                        continue
                    _, status, url_body = client.cmd(3)
                    if status != 0:
                        continue
                    url = url_body.decode("utf-8", errors="replace")
                    if url.endswith("target.html"):
                        clicked = True
                        break
                if clicked:
                    break
            if not clicked:
                print("FAIL: could not activate JS-created link in batch page")
                return 1

            print(f"PASS: batch bridge HTML succeeded ({out_png})")
            return 0
        finally:
            if client is not None:
                try:
                    client.cmd(6)
                except Exception:
                    pass
                client.close()
            if proc is not None and proc.poll() is None:
                try:
                    proc.terminate()
                    proc.wait(timeout=2)
                except Exception:
                    proc.kill()
            if proc is not None and proc.stderr is not None:
                proc.stderr.close()


if __name__ == "__main__":
    raise SystemExit(main())
