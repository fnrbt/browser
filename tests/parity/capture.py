#!/usr/bin/env python3
"""Capture Chromium (Playwright) + our browser renders for every parity case.

Reads cases.json, serves pages/ via a local HTTP server, captures both renders,
auto-crops both to the same content bbox (so zoom/pan matches across cells),
writes diff overlay, then writes results/run.json for report.py.
"""

import json
import os
import shutil
import socket
import subprocess
import sys
import threading
from collections import Counter
from http.server import HTTPServer, SimpleHTTPRequestHandler
from pathlib import Path

try:
    from playwright.sync_api import sync_playwright
except ImportError:
    sys.stderr.write("playwright missing: pip3 install playwright && playwright install chromium\n")
    sys.exit(2)

try:
    from PIL import Image, ImageChops
except ImportError:
    sys.stderr.write("Pillow missing: pip3 install Pillow\n")
    sys.exit(2)

ROOT = Path(__file__).parent.resolve()
PROJECT = Path(os.environ.get("PARITY_BROWSER_DIR", ROOT.parent.parent)).resolve()
CASES = json.loads((ROOT / "cases.json").read_text())["cases"]
PAGES = ROOT / "pages"
RESULTS = ROOT / "results"
CHROMIUM_FULL = RESULTS / "chromium-full"
OURS_FULL = RESULTS / "ours-full"
CHROMIUM = RESULTS / "chromium"
OURS = RESULTS / "ours"
DIFF = RESULTS / "diff"

WIDTH = 1920
HEIGHT = 1080
PIXEL_THRESHOLD = 40
CROP_PAD = 24
WAIT_MS = 200
ASYNC_CASES = set()  # case ids needing longer --wait


def free_port():
    s = socket.socket()
    s.bind(("127.0.0.1", 0))
    p = s.getsockname()[1]
    s.close()
    return p


class QuietHandler(SimpleHTTPRequestHandler):
    def log_message(self, *_a, **_k):
        pass


def serve_pages(port):
    os.chdir(PAGES)
    httpd = HTTPServer(("127.0.0.1", port), QuietHandler)
    threading.Thread(target=httpd.serve_forever, daemon=True).start()
    return httpd


def stem_of(c):
    if c.get("file"):
        return Path(c["file"]).stem
    return f"{c['id']:03d}_{c.get('slug', 'live')}"


def url_for(c, base_url):
    """Live cases provide an absolute `url`; local cases resolve via base_url."""
    if c.get("url"):
        return c["url"]
    return f"{base_url}/{c['file']}"


def capture_chromium(cases, base_url):
    with sync_playwright() as p:
        browser = p.chromium.launch(headless=True)
        # Force light mode so light-dark() returns the light branch and
        # @media (prefers-color-scheme: dark) does not match — our renderer
        # defaults to light, so this keeps the reference comparable.
        ctx = browser.new_context(
            viewport={"width": WIDTH, "height": HEIGHT},
            color_scheme="light",
        )
        page = ctx.new_page()
        for c in cases:
            out = CHROMIUM_FULL / (stem_of(c) + ".png")
            target = url_for(c, base_url)
            wait_ms = c.get("wait_ms", WAIT_MS)
            try:
                page.goto(target, wait_until="networkidle", timeout=30000)
                page.wait_for_timeout(wait_ms)
                page.screenshot(path=str(out), full_page=False)
                print(f"  chromium #{c['id']:03d} ok  {target}")
            except Exception as e:
                # Truncate to first line so cascade-noise stays short.
                msg = str(e).split("\n", 1)[0]
                print(f"  chromium #{c['id']:03d} FAIL: {msg}")
                # Reset page state so a half-finished navigation doesn't
                # poison every subsequent goto() with "interrupted by another
                # navigation" errors.
                try:
                    page.close()
                except Exception:
                    pass
                page = ctx.new_page()
        browser.close()


def capture_ours(cases, base_url):
    renders = PROJECT / "renders"
    renders.mkdir(exist_ok=True)
    browse_png = renders / "browse-initial.png"
    for c in cases:
        out = OURS_FULL / (stem_of(c) + ".png")
        target = url_for(c, base_url)
        wait = c.get("our_wait_ms")
        if wait is None:
            wait = 2000 if (c.get("url") or c["id"] in ASYNC_CASES) else 0
        if browse_png.exists():
            browse_png.unlink()
        wait_arg = ["--wait", str(wait)] if wait > 0 else []
        cmd = ["dotnet", "run", "--project", "app/App.fsproj", "--",
               "--browse", target] + wait_arg
        try:
            r = subprocess.run(cmd, cwd=str(PROJECT), capture_output=True, text=True, timeout=240)
            if browse_png.exists():
                shutil.copy2(browse_png, out)
                # Parse the browser's RENDER-COMPLETE completion symbol and flag a
                # capture that finished with webfonts requested but not applied —
                # that screenshot is showing fallback fonts and should not be trusted.
                comp = next((ln for ln in (r.stdout or "").splitlines()
                             if ln.startswith("RENDER-COMPLETE")), None)
                note = ""
                if comp:
                    fields = dict(tok.split("=", 1) for tok in comp.split()[1:] if "=" in tok)
                    faces = int(fields.get("facesRequested", 0))
                    fams = int(fields.get("familiesApplied", 0))
                    if faces > 0 and fams == 0:
                        note = f"  !! WEBFONTS NOT APPLIED (facesRequested={faces}, familiesApplied=0) — fallback fonts in shot"
                    elif faces > 0:
                        note = f"  (webfonts: {fams} family/families applied from {faces} face(s))"
                else:
                    note = "  (no RENDER-COMPLETE marker — old binary?)"
                print(f"  ours     #{c['id']:03d} ok  {target}{note}")
            else:
                tail = (r.stderr or r.stdout)[-400:]
                print(f"  ours     #{c['id']:03d} FAIL exit={r.returncode}\n{tail}")
        except subprocess.TimeoutExpired:
            print(f"  ours     #{c['id']:03d} FAIL timeout")


def detect_background(img):
    """Most common pixel = background. Sample on a stride for speed."""
    w, h = img.size
    px = img.load()
    counts = Counter()
    step = max(1, min(w, h) // 200)
    for y in range(0, h, step):
        for x in range(0, w, step):
            counts[px[x, y]] += 1
    return counts.most_common(1)[0][0]


def content_bbox(img, bg, tol=16):
    """Bounding box of pixels that differ from bg by more than tol per channel."""
    w, h = img.size
    px = img.load()
    minx, miny, maxx, maxy = w, h, -1, -1
    for y in range(h):
        for x in range(w):
            r, g, b = px[x, y]
            if abs(r - bg[0]) > tol or abs(g - bg[1]) > tol or abs(b - bg[2]) > tol:
                if x < minx: minx = x
                if y < miny: miny = y
                if x > maxx: maxx = x
                if y > maxy: maxy = y
    if maxx < 0:
        return None
    return (minx, miny, maxx + 1, maxy + 1)


def union_bbox(boxes):
    boxes = [b for b in boxes if b is not None]
    if not boxes:
        return None
    return (min(b[0] for b in boxes), min(b[1] for b in boxes),
            max(b[2] for b in boxes), max(b[3] for b in boxes))


def pad_bbox(bbox, pad, w, h):
    if bbox is None:
        return (0, 0, w, h)
    x0, y0, x1, y1 = bbox
    return (max(0, x0 - pad), max(0, y0 - pad),
            min(w, x1 + pad), min(h, y1 + pad))


def diff_image(a, b):
    """Red where any channel differs by more than PIXEL_THRESHOLD; otherwise show b."""
    if a.size != b.size:
        b = b.resize(a.size, Image.LANCZOS)
    w, h = a.size
    pa, pb = a.load(), b.load()
    out = Image.new("RGB", (w, h))
    po = out.load()
    diff_count = 0
    for y in range(h):
        for x in range(w):
            r1, g1, b1 = pa[x, y]
            r2, g2, b2 = pb[x, y]
            if abs(r1 - r2) <= PIXEL_THRESHOLD and abs(g1 - g2) <= PIXEL_THRESHOLD and abs(b1 - b2) <= PIXEL_THRESHOLD:
                po[x, y] = (r2, g2, b2)
            else:
                po[x, y] = (255, 0, 0)
                diff_count += 1
    return out, diff_count


def process_case(c):
    """Crop chromium/ours/diff to the same content bbox and compute metrics."""
    stem = stem_of(c)
    fc = CHROMIUM_FULL / f"{stem}.png"
    fo = OURS_FULL / f"{stem}.png"
    if not (fc.exists() and fo.exists()):
        return None
    chrom = Image.open(fc).convert("RGB")
    ours = Image.open(fo).convert("RGB").resize(chrom.size, Image.LANCZOS) if Image.open(fo).size != chrom.size else Image.open(fo).convert("RGB")
    w, h = chrom.size

    if c.get("crop"):
        x, y, cw, ch = c["crop"]
        bbox = (x, y, x + cw, y + ch)
    else:
        bg = detect_background(chrom)
        union = union_bbox([content_bbox(chrom, bg), content_bbox(ours, bg)])
        bbox = pad_bbox(union, CROP_PAD, w, h)

    chrom_c = chrom.crop(bbox)
    ours_c = ours.crop(bbox)
    diff_c, diff_count = diff_image(chrom_c, ours_c)
    cw, ch = chrom_c.size
    total = cw * ch
    pct = 100.0 * diff_count / total if total else 0.0
    chrom_c.save(CHROMIUM / f"{stem}.png")
    ours_c.save(OURS / f"{stem}.png")
    diff_c.save(DIFF / f"{stem}.png")
    return {"bbox": list(bbox), "crop_w": cw, "crop_h": ch,
            "diff_px": diff_count, "diff_pct": pct}


def main():
    args = sys.argv[1:]
    skip_ours = "--skip-ours" in args
    skip_chromium = "--skip-chromium" in args
    args = [a for a in args if not a.startswith("--")]
    only = set(int(a) for a in args) if args else set()
    cases = [c for c in CASES if not only or c["id"] in only]
    for d in (CHROMIUM_FULL, OURS_FULL, CHROMIUM, OURS, DIFF):
        d.mkdir(parents=True, exist_ok=True)

    port = free_port()
    httpd = serve_pages(port)
    base = f"http://127.0.0.1:{port}"
    print(f"serving {PAGES} on {base}")

    if not skip_chromium:
        print("\n== chromium ==")
        capture_chromium(cases, base)
    if not skip_ours:
        print("\n== ours ==")
        capture_ours(cases, base)

    print("\n== crop + diff ==")
    if only:
        existing = json.loads((RESULTS / "run.json").read_text()) if (RESULTS / "run.json").exists() else {"width": WIDTH, "height": HEIGHT, "results": []}
        results_by_id = {r["id"]: r for r in existing["results"]}
    else:
        results_by_id = {}

    for c in cases:
        m = process_case(c)
        stem = stem_of(c)
        ident = c.get("file") or c.get("url") or stem
        base = {"id": c["id"], "file": c.get("file"), "url": c.get("url"),
                "title": c["title"], "notes": c["notes"]}
        if m is None:
            print(f"  #{c['id']:03d}  ----        {ident}  (missing render)")
            entry = {**base, "bbox": None, "diff_px": None, "diff_pct": None,
                     "chromium": None, "ours": None, "diff": None}
        else:
            print(f"  #{c['id']:03d}  {m['diff_px']:7d}px  {m['diff_pct']:6.2f}%  "
                  f"crop={m['crop_w']}×{m['crop_h']}  {ident}")
            entry = {**base, "bbox": m["bbox"], "crop_w": m["crop_w"], "crop_h": m["crop_h"],
                     "diff_px": m["diff_px"], "diff_pct": m["diff_pct"],
                     "chromium": f"chromium/{stem}.png",
                     "ours": f"ours/{stem}.png",
                     "diff": f"diff/{stem}.png",
                     "chromium_full": f"chromium-full/{stem}.png",
                     "ours_full": f"ours-full/{stem}.png"}
        results_by_id[c["id"]] = entry

    run = {"width": WIDTH, "height": HEIGHT,
           "results": sorted(results_by_id.values(), key=lambda r: r["id"])}
    (RESULTS / "run.json").write_text(json.dumps(run, indent=2))
    httpd.shutdown()
    print(f"\nwrote {RESULTS / 'run.json'}")


if __name__ == "__main__":
    main()
