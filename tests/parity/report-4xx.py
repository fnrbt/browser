#!/usr/bin/env python3
"""Side-by-side parity report scoped to a given id range.

Default range is 400–434 (the 512kb.club corpus). Run as:
  python3 tests/parity/report-4xx.py                  # 400-434
  python3 tests/parity/report-4xx.py 100 199          # custom range
Writes results/report-<lo>-<hi>.html.
"""

import datetime
import json
import sys
from html import escape
from pathlib import Path

ROOT = Path(__file__).parent.resolve()
RESULTS = ROOT / "results"
RUN = RESULTS / "run.json"
PIXEL_THRESHOLD = 40


def status(diff_px):
    if diff_px is None:
        return ("miss", "MISSING")
    if diff_px == 0:
        return ("ok", "EXACT")
    if diff_px < 200:
        return ("ok", "MATCH")
    if diff_px < 2000:
        return ("near", "NEAR")
    if diff_px < 20000:
        return ("diff", "DIFF")
    return ("fail", "FAIL")


def bust(rel):
    """Append ?v=<mtime> so a re-captured image is never served from browser cache.
    Without this, regenerating the report shows stale two-week-old screenshots."""
    if rel is None:
        return rel
    p = RESULTS / rel
    try:
        return f"{rel}?v={int(p.stat().st_mtime)}"
    except OSError:
        return rel


def img(rel, alt, full_rel=None):
    if rel is None:
        return '<div class="empty">no render</div>'
    src = escape(bust(rel))
    if full_rel:
        return (f'<a href="{escape(bust(full_rel))}" target="_blank" title="Open full 1920×1080 screenshot">'
                f'<img src="{src}" alt="{escape(alt)}"></a>')
    return f'<img src="{src}" alt="{escape(alt)}">'


def main():
    args = sys.argv[1:]
    lo, hi = (400, 434) if not args else (int(args[0]), int(args[1]))
    out = RESULTS / f"report-{lo}-{hi}.html"
    if not RUN.exists():
        raise SystemExit(f"missing {RUN}; run capture.py first")
    run = json.loads(RUN.read_text())
    results = [r for r in run["results"] if lo <= r["id"] <= hi]
    results.sort(key=lambda r: r["id"])  # ascending for the corpus subset
    now = datetime.datetime.now().strftime("%Y-%m-%d %H:%M")

    summary = {"EXACT": 0, "MATCH": 0, "NEAR": 0, "DIFF": 0, "FAIL": 0, "MISSING": 0}
    for r in results:
        summary[status(r.get("diff_px"))[1]] += 1

    rows = []
    for r in results:
        diff_px = r.get("diff_px")
        diff_pct = r.get("diff_pct")
        klass, label = status(diff_px)
        crop_w = r.get("crop_w")
        crop_h = r.get("crop_h")
        bbox = r.get("bbox")
        bbox_str = (f"crop {crop_w}×{crop_h} @ ({bbox[0]},{bbox[1]})"
                    if bbox else "no crop")
        metric = "—" if diff_px is None else f"{diff_px:,} px ({diff_pct:.2f}%)"
        source = r.get("file") or r.get("url") or ""
        rows.append(f"""
      <tr>
        <td class="num">#{r['id']:03d}</td>
        <td class="case">
          <strong>{escape(r['title'])}</strong>
          <span class="meta">{escape(source)}</span>
          <span class="meta">{escape(r['notes'])}</span>
          <span class="meta">{escape(bbox_str)}</span>
          <span class="status {klass}">{label} · {metric}</span>
        </td>
        <td class="render">{img(r.get('chromium'), 'chromium', r.get('chromium_full'))}<div class="caption">Chromium</div></td>
        <td class="render">{img(r.get('ours'), 'ours', r.get('ours_full'))}<div class="caption">Ours (--browse)</div></td>
        <td class="render">{img(r.get('diff'), 'diff')}<div class="caption">Red = ΔRGB &gt; ±{PIXEL_THRESHOLD}</div></td>
      </tr>""")

    html = f"""<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <title>Render parity {lo}–{hi}</title>
  <style>
    :root {{
      color-scheme: light;
      font-family: system-ui, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif;
      background: #f3f5f7; color: #17202a;
    }}
    body {{ margin: 0; padding: 24px; min-width: 1700px; }}
    h1 {{ margin: 0 0 6px; font-size: 22px; }}
    .lede {{ margin: 0 0 18px; color: #4b5563; max-width: 1100px; line-height: 1.45; }}
    .lede code {{ background: #e9edf2; padding: 1px 4px; border-radius: 3px; font-size: 12px; }}
    .summary {{ margin: 0 0 18px; display: flex; gap: 10px; flex-wrap: wrap; font-size: 13px; }}
    .summary span {{ padding: 4px 10px; border-radius: 12px; background: #e9edf2; }}
    .summary .ok {{ background: #d6efdb; color: #1e5a2c; }}
    .summary .near {{ background: #e2eef9; color: #1d4f86; }}
    .summary .diff {{ background: #faecc8; color: #815a0c; }}
    .summary .fail {{ background: #f7d4d4; color: #882020; }}
    .summary .miss {{ background: #e0e0e0; color: #555; }}
    table {{ width: 100%; border-collapse: collapse; table-layout: fixed; background: #fff; border: 1px solid #d8dee6; }}
    th, td {{ vertical-align: top; border: 1px solid #d8dee6; padding: 10px; }}
    th {{ background: #e9edf2; text-align: left; font-size: 13px; font-weight: 700; }}
    td {{ font-size: 13px; line-height: 1.35; }}
    .num {{ width: 60px; font-family: ui-monospace, monospace; font-size: 14px; color: #6a7280; }}
    .case {{ width: 16%; }}
    .case strong {{ display: block; font-size: 14px; margin-bottom: 6px; }}
    .case .meta {{ display: block; color: #637083; font-size: 12px; margin-top: 4px; overflow-wrap: anywhere; }}
    .case .status {{ display: inline-block; margin-top: 10px; padding: 3px 10px; border-radius: 10px; font-weight: 600; font-size: 12px; }}
    .case .status.ok {{ background: #d6efdb; color: #1e5a2c; }}
    .case .status.near {{ background: #e2eef9; color: #1d4f86; }}
    .case .status.diff {{ background: #faecc8; color: #815a0c; }}
    .case .status.fail {{ background: #f7d4d4; color: #882020; }}
    .case .status.miss {{ background: #e0e0e0; color: #555; }}
    .render {{ width: 28%; }}
    .render img {{ display: block; width: 100%; height: auto; border: 1px solid #d8dee6; background: #fff; image-rendering: pixelated; }}
    .render a {{ display: block; }}
    .render .empty {{ width: 100%; aspect-ratio: 16 / 9; display: flex; align-items: center; justify-content: center; color: #888; background: #f0f1f4; border: 1px dashed #c4c8d0; }}
    .caption {{ margin-top: 6px; color: #6a7280; font-size: 12px; }}
  </style>
</head>
<body>
  <h1>Render parity #{lo:03d}–#{hi:03d}</h1>
  <p class="lede">
    Side-by-side parity scoped to ids {lo}-{hi}. Reference column is headless
    Chromium via Playwright; middle column is our browser run as
    <code>dotnet run -- --browse URL</code>; right column is a red-pixel diff.
    All three columns share the same auto-cropped content bbox; click any
    thumbnail for the full 1920×1080 screenshot. Generated {escape(now)}.
  </p>
  <div class="summary">
    <span class="ok">EXACT {summary['EXACT']}</span>
    <span class="ok">MATCH {summary['MATCH']}</span>
    <span class="near">NEAR {summary['NEAR']}</span>
    <span class="diff">DIFF {summary['DIFF']}</span>
    <span class="fail">FAIL {summary['FAIL']}</span>
    <span class="miss">MISSING {summary['MISSING']}</span>
  </div>
  <table>
    <thead>
      <tr>
        <th class="num">#</th>
        <th class="case">Case</th>
        <th class="render">Chromium reference</th>
        <th class="render">Ours</th>
        <th class="render">Diff</th>
      </tr>
    </thead>
    <tbody>{''.join(rows)}
    </tbody>
  </table>
</body>
</html>
"""
    out.write_text(html)
    print(f"wrote {out}")


if __name__ == "__main__":
    main()
