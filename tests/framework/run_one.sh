#!/bin/bash
# Run a single framework test and report result
# Usage: ./run_one.sh <mode> <jit> <page> [wait_secs]
set -euo pipefail

MODE="$1"      # cdn or esm
JIT="$2"       # opt or baseline
PAGE="$3"      # e.g. react_simple.html
WAIT="${4:-8}"  # seconds to wait for render

PROJECT_DIR="$(cd "$(dirname "$0")/../.." && pwd)"
RESULTS_DIR="$(cd "$(dirname "$0")" && pwd)/results"
PORT=9878
NAME="${PAGE%.html}"

mkdir -p "$RESULTS_DIR/${MODE}/${JIT}"

URL="http://localhost:${PORT}/${MODE}/${PAGE}"
SCREENSHOT="$RESULTS_DIR/${MODE}/${JIT}/${NAME}.png"
ERRLOG="$RESULTS_DIR/${MODE}/${JIT}/${NAME}.err"

JIT_FLAGS=""
[ "$JIT" = "baseline" ] && JIT_FLAGS="--baseline"

# Kill any leftover browser instances from previous tests
pkill -f "App.fsproj.*--browse" 2>/dev/null || true
sleep 0.5

# Run browser
timeout 30s dotnet run --no-build --project "$PROJECT_DIR/app/App.fsproj" -- \
    $JIT_FLAGS --browse "$URL" 2>"$ERRLOG" &
PID=$!

sleep "$WAIT"

STATUS="UNKNOWN"
if kill -0 "$PID" 2>/dev/null; then
    # Try screenshot
    if timeout 10s dotnet fsi "$PROJECT_DIR/tools/browser-ctl.fsx" screenshot "$SCREENSHOT" --pid "$PID" 2>/dev/null; then
        STATUS="OK"
    else
        STATUS="NO_SHOT"
    fi
    # Exit
    timeout 5s dotnet fsi "$PROJECT_DIR/tools/browser-ctl.fsx" exit --pid "$PID" 2>/dev/null || true
    sleep 1
    kill "$PID" 2>/dev/null || true
    wait "$PID" 2>/dev/null || true
else
    wait "$PID" 2>/dev/null
    EC=$?
    if [ $EC -eq 124 ]; then
        STATUS="TIMEOUT"
    else
        STATUS="CRASH($EC)"
    fi
fi

# Check for errors in stderr
ERRS=0
if [ -f "$ERRLOG" ] && [ -s "$ERRLOG" ]; then
    ERRS=$(grep -ic "exception\|unhandled\|segfault\|abort\|stack overflow" "$ERRLOG" 2>/dev/null || echo "0")
fi

if [ "$ERRS" -gt 0 ] && [ "$STATUS" = "OK" ]; then
    STATUS="OK(${ERRS}err)"
fi

echo "$STATUS"
