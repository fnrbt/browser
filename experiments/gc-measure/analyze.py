#!/usr/bin/env python3
"""Tables for docs/GC-RENDERING-MEASUREMENT.md from the pause logs of run-matrix.sh.
   analyze.py <dir> <label>...   bins every collection of every run of a label by live set."""
import csv, glob, statistics as st, sys
d = sys.argv[1]
BINS = [(0, 4), (4, 14), (14, 30), (30, 75), (75, 130), (130, 260), (260, 620)]
def pct(v, q):
    v = sorted(v); return v[min(len(v) - 1, int(q * len(v)))]
for label in sys.argv[2:]:
    runs = sorted(glob.glob(f"{d}/{label}.[0-9]*.tsv"))
    rows = []
    for r in runs:
        for x in csv.DictReader(open(r), delimiter="\t"):
            x = {k: float(v) for k, v in x.items()}; x["run"] = r; rows.append(x)
    print(f"## {label}: {len(runs)} runs, {len(rows)} collections")
    if not rows: continue
    key = "old_used" if max(x["old_used"] for x in rows) > 0 else "live"
    if key == "old_used":
        # Generational runs: what a collection promoted decides its pause. Churn = under 1 MiB.
        prev = {}
        for x in rows:
            x["promoted"] = x["old_used"] - prev.get(x["run"], 0); prev[x["run"]] = x["old_used"]
        churn = [x for x in rows if x["promoted"] < 1048576]
        promo = [x for x in rows if x["promoted"] >= 1048576]
        print("churn collections, by old size: old MiB | n | total p50 | p95 | p99 | worst | cards in range | scan (copy phase) p50")
        for lo, hi in BINS:
            b = [x for x in churn if lo <= x["old_used"] / 1048576 < hi]
            if not b: continue
            t = [x["total_us"] / 1000 for x in b]
            print(f"{lo}-{hi} | {len(b)} | {st.median(t):.2f} | {pct(t,.95):.2f} | {pct(t,.99):.2f} | {max(t):.2f} | "
                  f"{st.median(x['dirty_cards'] for x in b):.0f} | {st.median(x['t_copy_us'] for x in b)/1000:.2f}")
        if promo:
            ms = [x["total_us"] / 1000 for x in promo]; mib = [x["promoted"] / 1048576 for x in promo]
            print(f"promoting collections: n={len(promo)} promoted MiB p50={st.median(mib):.1f} pause p50={st.median(ms):.1f} "
                  f"worst={max(ms):.1f} ms/MiB p50={st.median(a/b for a,b in zip(ms,mib)):.2f}")
    print("live MiB bin | n | live | total p50 | p95 | worst | cpu p50 | roots | copy | ms/MiB | >16ms | >4ms | survived p50")
    for lo, hi in BINS:
        b = [x for x in rows if lo <= x[key] / 1048576 < hi]
        if not b: continue
        t = [x["total_us"] / 1000 for x in b]; c = [x["cpu_us"] / 1000 for x in b]
        l = st.median(x[key] for x in b) / 1048576
        copy = st.median(x["t_copy_us"] for x in b) / 1000
        surv = st.median(x["live"] + 0 for x in b) / 1048576
        print(f"{lo}-{hi} | {len(b)} | {l:.1f} | {st.median(t):.2f} | {pct(t,.95):.2f} | {max(t):.2f} | {st.median(c):.2f} | "
              f"{st.median(x['t_roots_us'] for x in b)/1000:.2f} | {copy:.2f} | {st.median(t)/max(l,.01):.2f} | "
              f"{100*sum(v>16 for v in t)/len(t):.0f}% | {100*sum(v>4 for v in t)/len(t):.0f}% | {surv:.1f}")
    print("per run: median total ms in the top bin")
    top = max(x[key] for x in rows) * 0.8
    print(" ".join(f"{st.median(x['total_us'] for x in rows if x['run']==r and x[key]>=top)/1000:.1f}" for r in runs
                   if any(x['run']==r and x[key]>=top for x in rows)))
