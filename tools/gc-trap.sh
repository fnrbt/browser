#!/usr/bin/env bash
# GC trap mode: run the app with a collection forced every N bytes (JS_GC_STRESS)
# and the evacuated semispace made inaccessible after each collection
# (JS_GC_POISON=2), so the first access through a pointer the collector did not
# update faults at the instruction that holds it. The fault is reported by
# tools/gcfault (instruction pointer, registers, context, frame chain, code bytes)
# and mapped to JIT symbols and a disassembly of the faulting function here.
#
#   tools/gc-trap.sh 4096 --jsruntime-test
#   SUSPEND_PROBE=/path/script.js tools/gc-trap.sh 4096 --suspend-conformance-test
#   SUSPEND_FILTER=fifty-suspended tools/gc-trap.sh 1024 --suspend-conformance-test
#
# Needs gcc and objdump (Linux x86-64 only). DIS=<n> sets how many instructions
# before the fault are printed (default 40). GC_TRAP_OUT=<dir> keeps the log there.
# Like the stress gate, it first makes sure a runtime snapshot exists WITHOUT the knob.
set -uo pipefail
export PATH="$HOME/.dotnet:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"
INTERVAL="${1:?usage: tools/gc-trap.sh <interval> <app args...>}"; shift
OUT="${GC_TRAP_OUT:-$(mktemp -d)}"
LIB="$OUT/libgcfault.so"
gcc -O1 -shared -fPIC -o "$LIB" tools/gcfault/gcfault.c || exit 2
run() { local seconds=$1; shift; tools/heavy.sh -t "$seconds" -m 8 timeout "$seconds" "$@"; }
if [ "${GC_TRAP_SKIP_WARM:-0}" != 1 ]; then
  SUSPEND_PROBE= SUSPEND_FILTER=__no_case__ run 900 dotnet run --no-build --project app/App.fsproj -- --suspend-conformance-test > "$OUT/warm.log" 2>&1 || { echo "warm-up failed, see $OUT/warm.log"; exit 2; }
fi
JS_PERFMAP=1 JS_GC_FAULT_LIB="$LIB" JS_GC_STRESS="$INTERVAL" JS_GC_POISON=2 SUSPEND_FULL_ERRORS=1 \
  JS_BASELINE_EXEC_TIMEOUT_MS="${JS_BASELINE_EXEC_TIMEOUT_MS:-300000}" SUSPEND_CASE_TIMEOUT_S="${SUSPEND_CASE_TIMEOUT_S:-320}" \
  run "${GC_TRAP_TIMEOUT:-3000}" dotnet run --no-build --project app/App.fsproj -- "$@" > "$OUT/trap.log" 2>&1
code=$?
grep -a 'PROBE\|Suspend conformance:\|Results:\|^BEGIN\|^CASE.*FAIL\|gcfault\] [a-zS]' "$OUT/trap.log" | grep -av 'gcfault. code' | tail -12 | cut -c1-900
python3 tools/gcfault/symbolize.py "$OUT/trap.log"
echo "gc-trap: interval=$INTERVAL exit=$code log=$OUT/trap.log"
exit $code
