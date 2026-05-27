#!/usr/bin/env python3
"""Build a single tiled gallery image of all cases' chromium|ours|diff combines,
stacked vertically with a header per row. For visual triage at a glance.

Usage:
  python3 gallery.py                  # all cases, default
  python3 gallery.py 1 2 3 ...        # subset of ids
  python3 gallery.py --out PATH       # explicit output (default: results/gallery.png)
  python3 gallery.py --max-h 400      # cap each row's image height
"""

import argparse
import json
import subprocess
import sys
from pathlib import Path

try:
    from PIL import Image, ImageDraw, ImageFont
except ImportError:
    sys.stderr.write("Pillow missing: pip3 install Pillow\n")
    sys.exit(2)

ROOT = Path(__file__).resolve().parents[1]
RESULTS = ROOT / "results"
RUN = RESULTS / "run.json"
COMBINE = Path(__file__).parent / "combine.py"

ROW_HEADER_H = 28
ROW_GAP = 4
BG = (245, 247, 249)
HEADER_BG = (60, 70, 85)
HEADER_FG = (240, 244, 248)


def load_font(size):
    for path in [
        "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf",
        "/usr/share/fonts/TTF/DejaVuSans-Bold.ttf",
    ]:
        try:
            return ImageFont.truetype(path, size)
        except OSError:
            continue
    return ImageFont.load_default()


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("ids", nargs="*", type=int)
    ap.add_argument("--out", type=Path, default=RESULTS / "gallery.png")
    ap.add_argument("--max-h", type=int, default=320, help="cap each combined row's image height")
    args = ap.parse_args()

    if not RUN.exists():
        sys.exit(f"missing {RUN}; run capture.py first")
    run = json.loads(RUN.read_text())
    results = sorted(run["results"], key=lambda r: r["id"], reverse=True)
    if args.ids:
        wanted = set(args.ids)
        results = [r for r in results if r["id"] in wanted]

    panels = []
    font = load_font(14)
    for r in results:
        if r.get("chromium") is None:
            continue
        sub = subprocess.run(
            ["python3", str(COMBINE), str(r["id"])],
            check=True, capture_output=True, text=True,
        )
        path = Path(sub.stdout.strip())
        img = Image.open(path).convert("RGB")
        # Cap height — keep aspect ratio
        if img.size[1] > args.max_h:
            ratio = args.max_h / img.size[1]
            new_size = (int(img.size[0] * ratio), args.max_h)
            img = img.resize(new_size, Image.LANCZOS)
        diff_px = r.get("diff_px")
        diff_str = f"{diff_px:,} px" if diff_px is not None else "—"
        title = f"#{r['id']:03d}  {r['title']}   ·   {diff_str}"
        panels.append((title, img))

    if not panels:
        sys.exit("no panels")

    w = max(img.size[0] for _, img in panels)
    h = sum(img.size[1] + ROW_HEADER_H + ROW_GAP for _, img in panels)
    out = Image.new("RGB", (w, h), BG)
    draw = ImageDraw.Draw(out)
    y = 0
    for title, img in panels:
        draw.rectangle([(0, y), (w, y + ROW_HEADER_H)], fill=HEADER_BG)
        draw.text((10, y + 6), title, fill=HEADER_FG, font=font)
        y += ROW_HEADER_H
        out.paste(img, (0, y))
        y += img.size[1] + ROW_GAP

    args.out.parent.mkdir(parents=True, exist_ok=True)
    out.save(args.out)
    print(args.out)


if __name__ == "__main__":
    main()
