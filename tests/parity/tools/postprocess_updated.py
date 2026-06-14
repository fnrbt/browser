#!/usr/bin/env python3
"""After a partial re-capture, find which candidate rows actually changed
(new ours-full != backed-up old ours-full), regenerate their combined images,
and stamp results/updated.json with the refresh time for those rows.

Run AFTER capture.py finishes. Reads /tmp/candidate_ids.json and the backups
in /tmp/ours_backup/{id}.png written before the re-capture.
"""
import json, os, subprocess, sys, datetime
from pathlib import Path
from PIL import Image, ImageChops

ROOT = Path(__file__).resolve().parents[1]
RESULTS = ROOT / "results"
BACKUP = Path("/tmp/ours_backup")
CAND = Path("/tmp/candidate_ids.json")

def changed(a: Path, b: Path) -> bool:
    if not a.exists() or not b.exists():
        return True
    ia, ib = Image.open(a).convert("RGB"), Image.open(b).convert("RGB")
    if ia.size != ib.size:
        return True
    return ImageChops.difference(ia, ib).getbbox() is not None

def main():
    ids = json.loads(CAND.read_text())
    run = json.loads((RESULTS / "run.json").read_text())
    by = {r["id"]: r for r in run["results"]}
    stamp = datetime.datetime.now().strftime("%Y-%m-%d %H:%M")

    updated = {}
    upath = RESULTS / "updated.json"
    if upath.exists():
        updated = json.loads(upath.read_text())

    changed_ids, unchanged_ids, missing_ids = [], [], []
    for i in ids:
        r = by.get(i)
        if not r or not r.get("ours_full"):
            missing_ids.append(i); continue
        new = RESULTS / r["ours_full"]
        old = BACKUP / f"{i}.png"
        if changed(new, old):
            changed_ids.append(i)
            updated[str(i)] = stamp
            subprocess.run([sys.executable, str(ROOT / "tools" / "combine.py"), str(i)],
                           check=False, stdout=subprocess.DEVNULL)
        else:
            unchanged_ids.append(i)

    upath.write_text(json.dumps(updated, indent=2))
    print("changed:", changed_ids)
    print("unchanged:", unchanged_ids)
    print("missing render:", missing_ids)
    print(f"stamped {len(changed_ids)} rows updated @ {stamp}")
    json.dump(changed_ids, open("/tmp/changed_ids.json", "w"))

if __name__ == "__main__":
    main()
