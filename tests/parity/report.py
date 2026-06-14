#!/usr/bin/env python3
"""Build results/report.html from results/run.json.

Convention (mirrors office/docs/word-parity-fixes.html):
  - One row per case, numbered # column.
  - Newest on top (highest id first); ids grow as new cases are appended.
  - Image columns Chromium | Ours | Diff use the SAME crop bbox, so any zoom
    or panning lines up across cells.
  - Each thumbnail links to the full uncropped screenshot for context.
"""

import datetime
import json
import os
from html import escape
from pathlib import Path

ROOT = Path(__file__).parent.resolve()
RESULTS = ROOT / "results"
RUN = RESULTS / "run.json"
DESCRIPTIONS = RESULTS / "descriptions.json"
UPDATED = RESULTS / "updated.json"
OUT = RESULTS / "report.html"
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
    """Append a cache-busting ?v=<mtime> so re-captured images (same filename)
    reload in the browser instead of serving a stale cached copy."""
    try:
        v = int(os.path.getmtime(RESULTS / rel))
    except OSError:
        return escape(rel)
    return f"{escape(rel)}?v={v}"


def img(rel, alt, full_rel=None):
    if rel is None:
        return '<div class="empty">no render</div>'
    src = bust(rel)
    if full_rel:
        return (f'<a href="{bust(full_rel)}" target="_blank" title="Open full 1920×1080 screenshot">'
                f'<img src="{src}" alt="{escape(alt)}"></a>')
    return f'<img src="{src}" alt="{escape(alt)}">'


def main():
    if not RUN.exists():
        raise SystemExit(f"missing {RUN}; run capture.py first")
    run = json.loads(RUN.read_text())
    descriptions = json.loads(DESCRIPTIONS.read_text()) if DESCRIPTIONS.exists() else {}
    updated = json.loads(UPDATED.read_text()) if UPDATED.exists() else {}
    results = sorted(run["results"], key=lambda r: r["id"], reverse=True)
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
        upd = updated.get(str(r["id"]))
        upd_badge = f'<span class="updated">updated {escape(upd)}</span>' if upd else ""
        desc = descriptions.get(str(r["id"]))
        if desc:
            low = desc.lower()
            if low.startswith("essentially identical"):
                dklass = "ok"
            elif "capture mismatch" in low or "different page" in low:
                dklass = "miss"
            elif desc.startswith(("Major", "Severe", "Theme", "Color", "Layout", "Wrong", "Bug reproduced")) \
                    or "missing" in low or "broken" in low or "collapse" in low or "did not" in low:
                dklass = "fail"
            else:
                dklass = "diff"
            diff_cell = f'<div class="desc {dklass}">{escape(desc)}</div>'
        else:
            diff_cell = '<div class="desc miss">—</div>'
        rows.append(f"""
      <tr>
        <td class="num">#{r['id']:03d}</td>
        <td class="case">
          <strong>{escape(r['title'])}</strong>
          <span class="meta">{escape(source)}</span>
          <span class="meta">{escape(r['notes'])}</span>
          <span class="meta">{escape(bbox_str)}</span>
          <span class="status {klass}">{label} · {metric}</span>
          {upd_badge}
        </td>
        <td class="render">{img(r.get('chromium'), 'chromium', r.get('chromium_full'))}<div class="caption">Chromium</div></td>
        <td class="render">{img(r.get('ours'), 'ours', r.get('ours_full'))}<div class="caption">Ours (--browse)</div></td>
        <td class="render">{img(r.get('diff'), 'diff')}<div class="caption">Red = ΔRGB &gt; ±{PIXEL_THRESHOLD}</div></td>
        <td class="diffcol">{diff_cell}</td>
      </tr>""")

    html = f"""<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <title>Render parity — browser-render vs Chromium</title>
  <style>
    :root {{
      color-scheme: light;
      font-family: system-ui, -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif;
      background: #f3f5f7;
      color: #17202a;
    }}
    body {{ margin: 0; padding: 24px; min-width: 2000px; }}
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
    table {{
      width: 100%; border-collapse: collapse; table-layout: fixed;
      background: #fff; border: 1px solid #d8dee6;
    }}
    th, td {{ vertical-align: top; border: 1px solid #d8dee6; padding: 10px; }}
    th {{ background: #e9edf2; text-align: left; font-size: 13px; font-weight: 700; }}
    td {{ font-size: 13px; line-height: 1.35; }}
    .num {{ width: 50px; font-family: ui-monospace, monospace; font-size: 14px; color: #6a7280; }}
    .case {{ width: 13%; }}
    .case strong {{ display: block; font-size: 14px; margin-bottom: 6px; }}
    .case .meta {{ display: block; color: #637083; font-size: 12px; margin-top: 4px; overflow-wrap: anywhere; }}
    .case .status {{ display: inline-block; margin-top: 10px; padding: 3px 10px; border-radius: 10px; font-weight: 600; font-size: 12px; }}
    .case .status.ok {{ background: #d6efdb; color: #1e5a2c; }}
    .case .status.near {{ background: #e2eef9; color: #1d4f86; }}
    .case .status.diff {{ background: #faecc8; color: #815a0c; }}
    .case .status.fail {{ background: #f7d4d4; color: #882020; }}
    .case .status.miss {{ background: #e0e0e0; color: #555; }}
    .case .updated {{ display: inline-block; margin-top: 8px; padding: 3px 9px; border-radius: 10px;
      font-weight: 600; font-size: 11px; background: #dbeafe; color: #1e40af; }}
    .render {{ width: 23%; }}
    .diffcol {{ width: 18%; }}
    .desc {{
      font-size: 13px; line-height: 1.45; padding: 8px 10px; border-radius: 6px;
      border: 1px solid transparent;
    }}
    .desc.ok {{ background: #eef8f0; border-color: #cde8d3; color: #1e5a2c; }}
    .desc.diff {{ background: #fdf6e4; border-color: #f0e2bf; color: #6b4e0c; }}
    .desc.fail {{ background: #fdeeee; border-color: #f3d2d2; color: #8a2222; }}
    .desc.miss {{ background: #efefef; border-color: #ddd; color: #555; }}
    .render img {{
      display: block; width: 100%; height: auto;
      border: 1px solid #d8dee6; background: #fff;
      image-rendering: pixelated;
    }}
    .render a {{ display: block; }}
    .render .empty {{
      width: 100%; aspect-ratio: 16 / 9; display: flex; align-items: center; justify-content: center;
      color: #888; background: #f0f1f4; border: 1px dashed #c4c8d0;
    }}
    .caption {{ margin-top: 6px; color: #6a7280; font-size: 12px; }}
  </style>
</head>
<body>
  <h1>Render parity — browser-render vs Chromium</h1>
  <p class="lede">
    Side-by-side parity table. Reference column is headless Chromium via Playwright;
    middle column is our browser run as <code>dotnet run -- --browse URL</code>;
    right column is a red-pixel diff. All three columns in a row share the SAME
    auto-detected content bbox, so zoom/pan matches across cells — click any
    thumbnail for the full 1920×1080 screenshot. Numbered for reference; newest
    case at the top. The rightmost <strong>Difference (observed)</strong> column is a
    human/LLM read of what actually differs between Chromium and Ours in each row —
    green = essentially a match, amber = layout/spacing differences, red = a
    substantive defect (missing/broken/wrong), grey = capture invalid. Rows re-captured
    after a fix carry a blue <span class="updated">updated …</span> badge with the time
    their <em>Ours</em> render was refreshed. Generated {escape(now)}.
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
        <th class="diffcol">Difference (observed)</th>
      </tr>
    </thead>
    <tbody>{''.join(rows)}
    </tbody>
  </table>
</body>
</html>
"""
    OUT.write_text(html)
    print(f"wrote {OUT}")


if __name__ == "__main__":
    main()
