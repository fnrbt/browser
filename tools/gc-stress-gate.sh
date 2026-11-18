#!/usr/bin/env bash
# The GC stress gate: the suspension conformance gate and --jsruntime-test with a
# collection forced every N bytes of allocation (JS_GC_STRESS) and the evacuated
# semispace poisoned after each collection (JS_GC_POISON).
#
#   tools/gc-stress-gate.sh            # N = 4096 (about 5.5 minutes)
#   tools/gc-stress-gate.sh 16384      # another interval (65536: 1.5 min, 16384: 2 min)
#   GC_STRESS_POISON=0 tools/gc-stress-gate.sh
#   GC_STRESS_NURSERY_KB=1024 tools/gc-stress-gate.sh 16384   # a 1 MiB nursery (JS_GC_NURSERY_KB)
#   GC_STRESS_FULL=4 tools/gc-stress-gate.sh 16384     # every 4th collection a full one (JS_GC_STRESS_FULL)
#
# A nursery collection never moves what is already in old space, so a reference to an old object
# that is in no root set (or a register that is not restored) survives it unchanged; GC_STRESS_FULL
# moves old space too and releases the evacuated half.
#
# The heap verifier runs (JS_GC_VERIFY=16: the walk of old space after every 16th collection, the
# per-slot checks at every one; GC_STRESS_VERIFY=<n> changes it, 0 turns it
# off): an old object holding a reference into the evacuated nursery fails the run at the
# collection that finds it. tools/gc-store-lint.sh runs first.
#
# The runtime snapshot must not be built under the knob (a snapshot written by a
# stressed run would bake whatever went wrong into the image every later run
# loads), so the first step is an unstressed run that makes sure a snapshot for the
# current sources exists. For the same reason do not edit a source file the
# snapshot is keyed on (js/Runtime, js/Compile/Compile.fs, compiler/...) while the
# gate runs: the next process would rebuild the snapshot under the knob.
#
# A stressed script runs many times slower than normal, so the per-script and
# per-case time limits are raised; nothing else about the gates changes.
#
# Exit 0 means: conformance exactly as without the knob, and --jsruntime-test with
# no failure other than the IC warm-up counter tests. Those assert an upper bound
# on slow-path calls; the two named-write ones fail without the knob too (a nursery
# collection keeps the inline caches; a full one empties them). Their VALUES must still be right:
# a failure whose "got" differs from its "expected" fails the gate.
# To find the cause of a failure use tools/gc-trap.sh (see CLAUDE.md).
set -uo pipefail
export PATH="$HOME/.dotnet:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"
INTERVAL="${1:-4096}"
POISON="${GC_STRESS_POISON:-1}"
OUT="${GC_STRESS_OUT:-$(mktemp -d)}"
if [ -n "${GC_STRESS_NURSERY_KB:-}" ]; then export JS_GC_NURSERY_KB="$GC_STRESS_NURSERY_KB"; fi
FULL="${GC_STRESS_FULL:-0}"
tools/gc-store-lint.sh || exit 2
# Reuse an enclosing heavy.sh scope instead of escaping its cap into a sibling scope.
# Keep the per-command timeout when heavy.sh detects a nested invocation.
run() { tools/heavy.sh -t "$1" -m 2 timeout "$@"; }
app() { run "$1" dotnet run --no-build --project app/App.fsproj -- "${@:2}"; }

# 1. A valid snapshot, built WITHOUT the knob.
SUSPEND_FILTER=__no_case__ app 900 --suspend-conformance-test > "$OUT/warm.log" 2>&1 || { echo "warm-up failed, see $OUT/warm.log"; exit 2; }

export JS_GC_VERIFY="${GC_STRESS_VERIFY:-16}" JS_GC_STRESS="$INTERVAL" JS_GC_STRESS_FULL="$FULL" JS_GC_POISON="$POISON" JS_BASELINE_EXEC_TIMEOUT_MS=300000 SUSPEND_CASE_TIMEOUT_S=320
status=0
app 3000 --suspend-conformance-test > "$OUT/conformance.log" 2>&1; c=$?
grep -a 'Suspend conformance:' "$OUT/conformance.log" || echo "conformance: no summary (exit $c), see $OUT/conformance.log"
grep -a '^CASE.*FAIL' "$OUT/conformance.log" | cut -c1-200
[ $c -eq 0 ] || status=1
app 3000 --jsruntime-test > "$OUT/jsruntime.log" 2>&1; j=$?
grep -a 'Results:' "$OUT/jsruntime.log" | tail -1 || echo "jsruntime: no summary (exit $j), see $OUT/jsruntime.log"
grep -a -A40 'Failed tests' "$OUT/jsruntime.log" | grep -a '^  - ' > "$OUT/jsruntime.failed" || true
cut -c1-160 "$OUT/jsruntime.failed"
[ $j -le 1 ] || status=1
grep -aq 'Results:' "$OUT/jsruntime.log" || status=1
# Anything but an IC counter test with the right value is a real failure.
unexpected="$(sed -E '/write IC (caches dynamic-map fields|slots are site-local): expected (.*), got \2; /d' "$OUT/jsruntime.failed")"
if [ -n "$unexpected" ]; then echo "jsruntime: failures other than the IC counter tests:"; echo "$unexpected" | cut -c1-200; status=1; fi
echo "gc-stress-gate: interval=$INTERVAL nursery-kb=${JS_GC_NURSERY_KB:-default} full-every=$FULL poison=$POISON conformance-exit=$c jsruntime-exit=$j status=$status logs=$OUT"
exit $status
