#!/usr/bin/env python3
"""Combine the chromium / ours / diff PNGs for a parity case into a single
labelled image, sized for visual triage by an LLM that reads images one at a
time.

Usage:
  python3 combine.py <id>                 # cropped row, all 3 panels, → stdout path
  python3 combine.py <id> --full          # use the uncropped 1920×1080 PNGs
  python3 combine.py <id> --pair          # only chromium | ours, drop the diff column
  python3 combine.py <id> --out PATH      # explicit output path
  python3 combine.py <id> --scale 2       # 2× upscale (nearest-neighbour) for small crops

The combined image has each cell labelled at the top, equal cell widths, and
a thin separator. Source PNGs are left untouched.
"""

import argparse
import json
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

LABEL_H = 24
PAD = 8
SEP = 2
BG = (245, 247, 249)
LABEL_BG = (233, 237, 242)
LABEL_FG = (40, 50, 60)
SEP_COLOR = (216, 222, 230)


def load_font():
    for path in [
        "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
        "/usr/share/fonts/TTF/DejaVuSans.ttf",
        "/usr/share/fonts/dejavu/DejaVuSans.ttf",
    ]:
        try:
            return ImageFont.truetype(path, 13)
        except OSError:
            continue
    return ImageFont.load_default()


def case(id_):
    run = json.loads(RUN.read_text())
    for r in run["results"]:
        if r["id"] == id_:
            return r
    raise SystemExit(f"no case #{id_} in run.json — run capture.py first")


def upscale(img, factor):
    if factor == 1:
        return img
    w, h = img.size
    return img.resize((w * factor, h * factor), Image.NEAREST)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("id", type=int)
    ap.add_argument("--full", action="store_true", help="use uncropped 1920×1080 PNGs")
    ap.add_argument("--pair", action="store_true", help="omit the diff column")
    ap.add_argument("--out", type=Path, default=None)
    ap.add_argument("--scale", type=int, default=1, help="upscale factor (nearest)")
    args = ap.parse_args()

    r = case(args.id)
    chrom_key = "chromium_full" if args.full else "chromium"
    ours_key = "ours_full" if args.full else "ours"
    chrom_rel = r.get(chrom_key)
    ours_rel = r.get(ours_key)
    diff_rel = r.get("diff")  # diff is always cropped
    if not chrom_rel or not ours_rel:
        raise SystemExit(f"missing renders for #{args.id}")

    panels = [
        ("Chromium reference", RESULTS / chrom_rel),
        ("Ours (--browse)", RESULTS / ours_rel),
    ]
    if not args.pair and diff_rel and not args.full:
        panels.append(("Diff (red = ΔRGB > ±40)", RESULTS / diff_rel))

    imgs = [(label, upscale(Image.open(p).convert("RGB"), args.scale)) for label, p in panels]
    w_max = max(img.size[0] for _, img in imgs)
    h_max = max(img.size[1] for _, img in imgs)
    cols = len(imgs)
    canvas_w = cols * w_max + (cols - 1) * SEP + 2 * PAD
    canvas_h = h_max + LABEL_H + 2 * PAD
    out = Image.new("RGB", (canvas_w, canvas_h), BG)
    draw = ImageDraw.Draw(out)
    font = load_font()

    for i, (label, img) in enumerate(imgs):
        x0 = PAD + i * (w_max + SEP)
        # label strip
        draw.rectangle([(x0, PAD), (x0 + w_max, PAD + LABEL_H)], fill=LABEL_BG)
        draw.text((x0 + 6, PAD + 4), f"#{args.id:03d}  {label}",
                  fill=LABEL_FG, font=font)
        # image (left-aligned within cell)
        out.paste(img, (x0, PAD + LABEL_H))
        # separator
        if i < cols - 1:
            sx = x0 + w_max
            draw.rectangle([(sx, PAD), (sx + SEP, PAD + LABEL_H + h_max)],
                           fill=SEP_COLOR)

    out_path = args.out or (RESULTS / "combined" / f"{args.id:03d}.png")
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out.save(out_path)
    print(out_path)


if __name__ == "__main__":
    main()
