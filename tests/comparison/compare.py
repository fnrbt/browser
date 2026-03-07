#!/usr/bin/env python3
"""Compare our browser's rendering against Chromium using Playwright."""

import os
import sys
import glob
import subprocess
import time
import shutil
from pathlib import Path

try:
    from playwright.sync_api import sync_playwright
except ImportError:
    print("Error: playwright not installed. Run: pip3 install playwright && playwright install chromium")
    sys.exit(1)

try:
    from PIL import Image
except ImportError:
    print("Error: PIL not installed. Run: pip3 install Pillow")
    sys.exit(1)

SCRIPT_DIR = Path(__file__).parent.resolve()
PAGES_DIR = SCRIPT_DIR / "pages"
RESULTS_DIR = SCRIPT_DIR / "results"
CHROMIUM_DIR = RESULTS_DIR / "chromium"
OURS_DIR = RESULTS_DIR / "ours"
DIFFS_DIR = RESULTS_DIR / "diffs"
PROJECT_DIR = SCRIPT_DIR.parent.parent
PORT = int(os.environ.get("COMPARE_PORT", "9871"))
BASE_URL = f"http://localhost:{PORT}"
WIDTH = 1920
HEIGHT = 1080
PIXEL_THRESHOLD = 40  # Per-channel difference threshold (0-255)
TIMEOUT_SECS = 30  # Max time to wait for our browser per page


def ensure_dirs():
    for d in [CHROMIUM_DIR, OURS_DIR, DIFFS_DIR]:
        d.mkdir(parents=True, exist_ok=True)


def get_test_pages():
    pages = sorted(PAGES_DIR.glob("*.html"))
    if not pages:
        print(f"No HTML files found in {PAGES_DIR}")
        sys.exit(1)
    return pages


def capture_chromium(pages):
    """Capture screenshots of all pages using Playwright Chromium."""
    results = {}
    with sync_playwright() as p:
        browser = p.chromium.launch(headless=True)
        context = browser.new_context(viewport={"width": WIDTH, "height": HEIGHT})
        page = context.new_page()

        for html_file in pages:
            name = html_file.stem
            url = f"{BASE_URL}/{html_file.name}"
            out_path = CHROMIUM_DIR / f"{name}.png"

            try:
                page.goto(url, wait_until="networkidle", timeout=30000)
                # Extra wait for JS rendering
                page.wait_for_timeout(1000)
                page.screenshot(path=str(out_path), full_page=False)
                results[name] = str(out_path)
                print(f"  Chromium: {name} OK")
            except Exception as e:
                print(f"  Chromium: {name} FAILED - {e}")
                results[name] = None

        browser.close()
    return results


def capture_ours(pages):
    """Capture screenshots using our browser in --browse mode.

    --browse renders the page headlessly, saves renders/browse-initial.png, and exits.
    """
    results = {}
    renders_dir = PROJECT_DIR / "renders"
    browse_png = renders_dir / "browse-initial.png"

    for html_file in pages:
        name = html_file.stem
        url = f"{BASE_URL}/{html_file.name}"
        out_path = OURS_DIR / f"{name}.png"

        try:
            # Remove previous render
            if browse_png.exists():
                browse_png.unlink()

            # Run our browser headless — it renders, saves PNG, and exits
            # Pages with async JS (setTimeout, etc.) get a --wait flag
            cmd = ["dotnet", "run", "--project", "app/App.fsproj", "--",
                   "--browse", url]
            if "async" in name or "event" in name:
                cmd += ["--wait", "2000"]
            result = subprocess.run(
                cmd,
                cwd=str(PROJECT_DIR),
                capture_output=True, text=True,
                timeout=120,
            )

            if browse_png.exists():
                # Copy render to results
                shutil.copy2(str(browse_png), str(out_path))
                results[name] = str(out_path)
                print(f"  Ours: {name} OK")
            elif result.returncode != 0:
                stderr = result.stderr[-300:] if result.stderr else ""
                print(f"  Ours: {name} FAILED - exit code {result.returncode}: {stderr}")
                results[name] = None
            else:
                print(f"  Ours: {name} FAILED - no render output")
                results[name] = None

        except subprocess.TimeoutExpired:
            print(f"  Ours: {name} FAILED - timeout (120s)")
            results[name] = None
        except Exception as e:
            print(f"  Ours: {name} FAILED - {e}")
            results[name] = None

    return results


def compute_diff(chromium_path, ours_path, diff_path):
    """Compute pixel diff between two images. Returns similarity percentage."""
    img_c = Image.open(chromium_path).convert("RGB")
    img_o = Image.open(ours_path).convert("RGB")

    # Resize ours to match chromium if different dimensions
    if img_o.size != img_c.size:
        img_o = img_o.resize(img_c.size, Image.LANCZOS)

    px_c = img_c.load()
    px_o = img_o.load()
    w, h = img_c.size

    diff_img = Image.new("RGB", (w, h))
    px_d = diff_img.load()

    matching = 0
    total = w * h

    for y in range(h):
        for x in range(w):
            rc, gc, bc = px_c[x, y]
            ro, go, bo = px_o[x, y]

            dr = abs(rc - ro)
            dg = abs(gc - go)
            db = abs(bc - bo)

            if dr <= PIXEL_THRESHOLD and dg <= PIXEL_THRESHOLD and db <= PIXEL_THRESHOLD:
                matching += 1
                px_d[x, y] = (ro, go, bo)  # Show original pixel
            else:
                # Highlight difference in red
                px_d[x, y] = (255, 0, 0)

    diff_img.save(diff_path)
    return (matching / total) * 100 if total > 0 else 0


def main():
    ensure_dirs()
    pages = get_test_pages()

    print(f"\nFound {len(pages)} test pages\n")

    # Step 1: Chromium screenshots
    print("Capturing Chromium screenshots...")
    chromium = capture_chromium(pages)

    # Step 2: Our browser screenshots
    print("\nCapturing our browser screenshots...")
    ours = capture_ours(pages)

    # Step 3: Compute diffs
    print("\nComputing diffs...\n")

    results = []
    for html_file in pages:
        name = html_file.stem
        c_path = chromium.get(name)
        o_path = ours.get(name)

        if c_path and o_path:
            diff_path = DIFFS_DIR / f"{name}.png"
            similarity = compute_diff(c_path, o_path, str(diff_path))
            status = "PASS" if similarity >= 70 else "DIFF" if similarity >= 30 else "FAIL"
            results.append((name, similarity, status))
        elif c_path and not o_path:
            results.append((name, 0.0, "CRASH"))
        elif not c_path and o_path:
            results.append((name, None, "CHROMIUM_ERR"))
        else:
            results.append((name, None, "BOTH_ERR"))

    # Print results table
    print(f"{'Page':<30} {'Similarity':>12} {'Status':>10}")
    print("-" * 55)
    for name, sim, status in results:
        sim_str = f"{sim:.1f}%" if sim is not None else "N/A"
        print(f"{name:<30} {sim_str:>12} {status:>10}")

    print(f"\nResults saved to {RESULTS_DIR}/")

    # Summary
    total = len(results)
    passed = sum(1 for _, _, s in results if s == "PASS")
    diff = sum(1 for _, _, s in results if s == "DIFF")
    failed = sum(1 for _, _, s in results if s == "FAIL")
    crashed = sum(1 for _, _, s in results if s == "CRASH")
    print(f"\nSummary: {passed} pass, {diff} diff, {failed} fail, {crashed} crash / {total} total")

    return 0 if crashed == 0 and failed == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
