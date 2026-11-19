#!/usr/bin/env bash
# The small-heap gate: a 4 MB JS heap (2 MB semispaces), so a real "nursery full"
# happens within a fraction of a second of script.
#
#   tools/gc-small-heap-gate.sh            # every script in tests/gc-small-heap
#   tools/gc-small-heap-gate.sh closures   # those whose name contains the argument
#
# Two things are checked (tests/gc-small-heap/README.md):
#   - every allocation site collects when the nursery is full and the script still
#     computes the right value (the inline bump allocations of the baseline tier
#     had no limit check: they wrote past the end of the semispace);
#   - a heap that really is exhausted - an allocation larger than the nursery, more
#     live data than a semispace holds - ends the process with a message and exit
#     code 134 ("FATAL: JS heap out of memory: ..."), never with a write past the heap.
# The runtime snapshot is built for the default heap, so each script runs with a
# cold start (JS_SNAPSHOT_AUTO=0, about a minute each).
set -uo pipefail
export PATH="$HOME/.dotnet:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
cd "$ROOT"
FILTER="${1:-}"
OUT="${GC_SMALL_HEAP_OUT:-$(mktemp -d)}"
HEAP_MB="${GC_SMALL_HEAP_MB:-4}"
status=0; ran=0
for js in tests/gc-small-heap/*.js; do
  name="$(basename "$js" .js)"
  case "$name" in *"$FILTER"*) ;; *) continue ;; esac
  expect="$(cat "${js%.js}.expect")"
  log="$OUT/$name.log"
  # A script may run longer than the 5 s baseline budget (old-space-full-to-its-last-page: some
  # 10,000 collections, about 45 s); the 600 s limit below still bounds it. The conformance
  # runner's 30 s per-case timer also covers the cold runtime build (21-27 s with
  # JS_SNAPSHOT_AUTO=0), so it is raised too: under load the case passed the 30 s mark.
  JS_BASELINE_EXEC_TIMEOUT_MS="${JS_BASELINE_EXEC_TIMEOUT_MS:-300000}" \
  SUSPEND_CASE_TIMEOUT_S="${SUSPEND_CASE_TIMEOUT_S:-590}" \
  JS_HEAP_SIZE_MB="$HEAP_MB" JS_SNAPSHOT_AUTO=0 SUSPEND_FULL_ERRORS=1 SUSPEND_PROBE="$js" \
    systemd-run --user --scope -q -p MemoryMax=8G -p MemorySwapMax=0 timeout 600 \
    dotnet run --no-build --project app/App.fsproj -- --suspend-conformance-test > "$log" 2>&1
  code=$?
  ran=$((ran + 1))
  case "$expect" in
    "value: "*)
      want="${expect#value: }"
      got="$(grep -a '^PROBE value: ' "$log" | head -1 | sed 's/^PROBE value: //')"
      slots="$(grep -a '^PROBE array-slots-scanned: ' "$log" | head -1 | sed 's/^PROBE array-slots-scanned: //')"
      maxslots=""; [ -f "${js%.js}.max-slots" ] && maxslots="$(tr -d ' \n' < "${js%.js}.max-slots")"
      if [ $code -ne 0 ] || [ "$got" != "$want" ]; then echo "FAIL $name: exit=$code got='$got' expected='$want' (see $log)"; status=1
      elif [ -n "$maxslots" ] && { [ -z "$slots" ] || [ "$slots" -gt "$maxslots" ]; }; then
        echo "FAIL $name: the collector scanned ${slots:-?} array elements as references, at most $maxslots expected (raw data must not be scanned; see $log)"; status=1
      else echo "PASS $name ($(grep -a '^PROBE minor-gcs' "$log" | sed 's/PROBE //'), array-slots-scanned ${slots:-?})"; fi ;;
    "fatal: "*)
      want="${expect#fatal: }"
      if [ $code -eq 134 ] && grep -aq "FATAL: JS heap out of memory: $want" "$log"; then echo "PASS $name (clean out-of-memory exit)"
      else echo "FAIL $name: exit=$code, expected exit 134 with 'FATAL: JS heap out of memory: $want' (see $log)"; status=1; fi ;;
    *) echo "FAIL $name: bad .expect file"; status=1 ;;
  esac
done
echo "gc-small-heap-gate: heap=${HEAP_MB}MB scripts=$ran status=$status logs=$OUT"
exit $status
