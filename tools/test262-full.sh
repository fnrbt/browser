#!/usr/bin/env bash
# Full test262 run on both tiers, then the side-by-side report.
#
#   BASELINE_JOBS=2 HL_JOBS=3 tools/test262-full.sh      (workers per tier; HL compiles about 4x slower)
#
# Raw results go to ~/Dev/logs/test262/<stamp>/ (results-<tier>.tsv, disagree.tsv, status.md, run logs).
# Each tier is one heavy.sh job holding its workers. Copy status.md to docs/TEST262-STATUS.md and,
# to move the regression baseline, the pass-<tier>.txt files to tests/test262/.
# Needs an up-to-date build (dotnet build app/App.fsproj, through tools/heavy.sh).
set -u
cd "$(dirname "$0")/.."
stamp=$(date +%Y%m%d-%H%M%S)
out=$HOME/Dev/logs/test262/$stamp
mkdir -p "$out"
app=app/bin/Debug/net10.0/App
start=$(date +%s)
for tier in baseline hl; do
    if [[ $tier == hl ]]; then jobs=${HL_JOBS:-3}; else jobs=${BASELINE_JOBS:-2}; fi
    tools/heavy.sh -t 14400 -m $((4 * jobs + 4)) "$app" --test262 --tier "$tier" --jobs "$jobs" --out "$out" \
        --write-pass-list "$out/pass-$tier.txt" > "$out/run-$tier.log" 2>&1 &
done
wait
end=$(date +%s)
echo "wall (both tiers in parallel): $((end - start)) s" | tee "$out/wall.txt"
tools/heavy.sh -t 600 -m 4 "$app" --test262-report --baseline "$out/results-baseline.tsv" --hl "$out/results-hl.tsv" \
    --out "$out/status.md" --disagree "$out/disagree.tsv"
grep -h '^test262 .* scenarios' "$out"/run-*.log
echo "results in $out"
