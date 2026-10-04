#!/usr/bin/env bash
# The GC stress gate: the suspension conformance gate and --jsruntime-test with a
# collection forced every N bytes of allocation (JS_GC_STRESS) and the evacuated
# semispace poisoned after each collection (JS_GC_POISON).
#
#   tools/gc-stress-gate.sh            # N = 65536
#   tools/gc-stress-gate.sh 4096       # another interval
#   GC_STRESS_POISON=0 tools/gc-stress-gate.sh
#
# The runtime snapshot must not be built under the knob (a snapshot written by a
# stressed run would bake whatever went wrong into the image every later run
# loads), so the first step is an unstressed run that makes sure a snapshot for the
# current sources exists.
#
# A stressed script runs many times slower than normal, so the per-script and
# per-case time limits are raised; nothing else about the gates changes.
# Expected at 65536: conformance exactly as without the knob; jsruntime all but the
# two named-write IC counter tests (and, with poisoning, "function companion IC
# caches lazy prototype" - see CLAUDE.md).
set -uo pipefail
export PATH="$HOME/.dotnet:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"
INTERVAL="${1:-65536}"
POISON="${GC_STRESS_POISON:-1}"
OUT="${GC_STRESS_OUT:-$(mktemp -d)}"
run() { systemd-run --user --scope -q -p MemoryMax=8G -p MemorySwapMax=0 timeout "$@"; }
app() { run "$1" dotnet run --no-build --project app/App.fsproj -- "${@:2}"; }

# 1. A valid snapshot, built WITHOUT the knob.
SUSPEND_FILTER=__no_case__ app 900 --suspend-conformance-test > "$OUT/warm.log" 2>&1 || { echo "warm-up failed, see $OUT/warm.log"; exit 2; }

export JS_GC_STRESS="$INTERVAL" JS_GC_POISON="$POISON" JS_BASELINE_EXEC_TIMEOUT_MS=300000 SUSPEND_CASE_TIMEOUT_S=320
status=0
SUSPEND_RESET=1 app 3000 --suspend-conformance-test > "$OUT/conformance.log" 2>&1; c=$?
grep -a 'Suspend conformance:' "$OUT/conformance.log" || echo "conformance: no summary (exit $c), see $OUT/conformance.log"
grep -a '^CASE.*FAIL' "$OUT/conformance.log" | cut -c1-200
[ $c -eq 0 ] || status=1
app 3000 --jsruntime-test > "$OUT/jsruntime.log" 2>&1; j=$?
grep -a 'Results:' "$OUT/jsruntime.log" | tail -1 || echo "jsruntime: no summary (exit $j), see $OUT/jsruntime.log"
grep -a -A12 'Failed tests' "$OUT/jsruntime.log" | grep -a '^  - ' | cut -c1-160
[ $j -le 1 ] || status=1
echo "gc-stress-gate: interval=$INTERVAL poison=$POISON conformance-exit=$c jsruntime-exit=$j logs=$OUT"
exit $status
