#!/usr/bin/env bash
# Census of real pages on the .NET build (docs/GC-RENDERING-MEASUREMENT.md, question 1).
# Run through tools/heavy.sh. usage: run-census.sh <outdir> <spec-page.html>
set -u
OUT=$1; SPEC=$2
cd "$(dirname "$0")/../.."
mkdir -p "$OUT"
SUSPEND_FILTER=__no_case__ dotnet run --no-build --project app/App.fsproj -- --suspend-conformance-test > /dev/null 2>&1
run() { # name url
  echo "== $1 $(date +%T)"
  BROWSE_GC_CENSUS=$OUT/census-$1.tsv JS_GC_PAUSE_LOG=$OUT/load-$1.tsv BROWSER_WAIT_EVENT_LOOP_BUDGET_MS=50 \
    timeout "${PAGE_TIMEOUT:-900}" dotnet run --no-build --project app/App.fsproj -- --browse "$2" --out "$OUT/render-$1" --wait 4000 > "$OUT/log-$1.txt" 2>&1
  echo "exit $? $(date +%T)"
}
[ "${ONLY:-}" = "" -o "${ONLY:-}" = lobsters ] && run lobsters https://lobste.rs
[ "${ONLY:-}" = "" -o "${ONLY:-}" = react ] && run react https://react.dev
[ "${ONLY:-}" = "" -o "${ONLY:-}" = wikipedia ] && PAGE_TIMEOUT=1500 run wikipedia https://en.wikipedia.org/wiki/World_War_II
[ "${ONLY:-}" = "" -o "${ONLY:-}" = spec ] && BROWSE_GC_CENSUS_LITE=1 PAGE_TIMEOUT=1500 run spec "$SPEC"
