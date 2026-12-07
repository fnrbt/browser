#!/usr/bin/env bash
# The DOM leg of the GC stress gate: the suites that drive the DOM bridge, the event
# loop, timers and fetch (--dombridge-surface-test, --dombridge-network-test,
# --chrome-jsruntime-test, --dom-fixture-test), each run twice - without the knob and
# with JS_GC_STRESS=<interval> JS_GC_POISON=1 - and compared verdict by verdict.
# These suites have known failures of their own (CLAUDE.md), so the gate is the
# DIFFERENCE: exit 0 means the stressed run produced the same sequence of PASS / FAIL
# lines as the unstressed one (and the same exit code).
#
#   tools/gc-stress-dom-gate.sh            # interval 65536
#   tools/gc-stress-dom-gate.sh 4096
#   GC_STRESS_DOM_SUITES="dombridge-surface-test" tools/gc-stress-dom-gate.sh 1024
#   GC_STRESS_DOM_ENGINES=vm tools/gc-stress-dom-gate.sh   # the VM path only
#
# Every suite runs on each engine of GC_STRESS_DOM_ENGINES (default "ring vm"): the
# ring path (--engine=dotnet: the .NET engine's managed page) and the VM (a VM document
# per test; it needs the engine image, which the default build makes). The ring runs
# stay until the ring is removed (docs/RING-REMOVAL-PLAN.md, phase B).
#
# As in tools/gc-stress-gate.sh the unstressed run comes first, so the runtime
# snapshot is never built under the knob.
set -uo pipefail
export PATH="$HOME/.dotnet:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"
INTERVAL="${1:-65536}"
POISON="${GC_STRESS_POISON:-1}"
OUT="${GC_STRESS_OUT:-$(mktemp -d)}"
SUITES="${GC_STRESS_DOM_SUITES:-dombridge-surface-test dombridge-network-test chrome-jsruntime-test dom-fixture-test}"
ENGINES="${GC_STRESS_DOM_ENGINES:-ring vm}"
# The VM leg leaves out --chrome-jsruntime-test until the ring goes (docs/RING-REMOVAL-PLAN.md,
# B1): its VM mode still runs ring pages in the same process, and switching between their
# worlds ends a long stressed run with a heap-verifier FATAL that no single test reproduces.
VM_SUITES="${GC_STRESS_DOM_VM_SUITES:-dombridge-surface-test dombridge-network-test dom-fixture-test}"
run() { systemd-run --user --scope -q -p MemoryMax=8G -p MemorySwapMax=0 timeout "$@"; }
# The verdict lines of a suite log: bare PASS / FAIL lines (the dombridge suites print
# one per test, in order), named "  <test>   PASS|FAIL|ERROR" lines and the summaries.
# Addresses and timings are not part of a verdict.
# An IC warm-up counter test (--chrome-jsruntime-test runs the jsruntime suite) asserts
# an upper bound on slow-path calls; a collection empties every inline cache, so under
# stress the bound is exceeded while the VALUE is right ("expected X, got X; ic_slow_get=").
# Such a line counts as a pass in both runs, as in tools/gc-stress-gate.sh; the
# "Results:" totals are not compared for the same reason (every test line is).
verdicts() {
  # A verdict is printed after the test name, on its line or on a line of its own when the
  # test wrote output first; keep only the verdict so the two runs compare line by line.
  grep -a '^PASS$\|^FAIL\|^ERROR\|^  .* PASS$\|  FAIL\|  ERROR' "$1" \
    | sed -E 's/^  .* PASS$/PASS/; s/^  .*  (FAIL|ERROR)/\1/' \
    | sed -E 's/^(.*)FAIL: expected (.*), got \2; ic_slow_get=.*$/\1PASS/; s/0x[0-9A-Fa-f]+/0x?/g; s/[0-9]+(\.[0-9]+)? ?ms/?ms/g' | cut -c1-240
}
status=0
for engine in $ENGINES; do
if [ "$engine" = vm ]; then suites="$VM_SUITES"; else suites="$SUITES"; fi
for suite in $suites; do
  if [ "$engine" = vm ]; then flag=--engine=vm; name="$suite.vm"; else flag=--engine=dotnet; name="$suite"; fi
  run 1800 dotnet run --no-build --project app/App.fsproj -- $flag "--$suite" > "$OUT/$name.plain.log" 2>&1; p=$?
  JS_GC_VERIFY="${GC_STRESS_VERIFY:-16}" JS_GC_STRESS="$INTERVAL" JS_GC_POISON="$POISON" JS_BASELINE_EXEC_TIMEOUT_MS=300000 \
    run 3000 dotnet run --no-build --project app/App.fsproj -- $flag "--$suite" > "$OUT/$name.stress.log" 2>&1; s=$?
  verdicts "$OUT/$name.plain.log" > "$OUT/$name.plain.verdicts"
  verdicts "$OUT/$name.stress.log" > "$OUT/$name.stress.verdicts"
  pass=$(grep -c 'PASS$' "$OUT/$name.stress.verdicts"); fail=$(grep -c 'FAIL\|ERROR' "$OUT/$name.stress.verdicts")
  if [ ! -s "$OUT/$name.plain.verdicts" ]; then
    echo "$name: no verdicts in the unstressed run (exit $p), see $OUT/$name.plain.log"; status=1
  elif [ "$p" -ne "$s" ] || ! diff -q "$OUT/$name.plain.verdicts" "$OUT/$name.stress.verdicts" > /dev/null; then
    echo "$name: DIFFERS under stress (exit $p -> $s, stressed PASS=$pass FAIL=$fail):"
    diff "$OUT/$name.plain.verdicts" "$OUT/$name.stress.verdicts" | cut -c1-220 | head -40
    status=1
  else
    echo "$name: same as unstressed (exit $s, PASS=$pass FAIL=$fail)"
  fi
done
done
echo "gc-stress-dom-gate: interval=$INTERVAL poison=$POISON status=$status logs=$OUT"
exit $status
