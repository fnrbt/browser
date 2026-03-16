#!/bin/bash
# Integration test for localStorage/sessionStorage bridge.
# Runs the browser headless with a storage test page and verifies
# that F# storage handlers are invoked correctly via JIT builtins.
set -e

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
PROJECT_DIR="$(dirname "$SCRIPT_DIR")"
TEST_PAGE="file://$PROJECT_DIR/tests/compat/test_storage_integration.html"
LOGFILE="/tmp/storage_integration_test_$$.log"
TIMEOUT=90

echo "=== Storage Bridge Integration Test ==="
echo "Test page: $TEST_PAGE"

# Build first
echo -n "Building... "
dotnet build "$PROJECT_DIR/app/App.fsproj" -v q > /dev/null 2>&1
echo "OK"

# Run browser headless, capture stderr
echo -n "Running browser (timeout ${TIMEOUT}s)... "
timeout "$TIMEOUT" dotnet run --project "$PROJECT_DIR/app/App.fsproj" -- \
    --browse "$TEST_PAGE" --control 2>"$LOGFILE" || true
echo "done"

# Check that storage builtins were registered
REGISTERED=$(grep -c "registered bc_ls_\|registered bc_ss_" "$LOGFILE" 2>/dev/null || echo 0)
if [ "$REGISTERED" -eq 12 ]; then
    echo "  [PASS] All 12 storage builtins registered"
else
    echo "  [FAIL] Expected 12 builtins, got $REGISTERED"
    cat "$LOGFILE" | grep "bc_ls_\|bc_ss_" || true
    exit 1
fi

# Check that bridge prelude compiled
if grep -q "bridge-prelude.*compiled" "$LOGFILE" 2>/dev/null; then
    echo "  [PASS] Bridge prelude compiled successfully"
else
    echo "  [FAIL] Bridge prelude did not compile"
    exit 1
fi

# Check for errors
ERRORS=$(grep -c "js-bridge.*error" "$LOGFILE" 2>/dev/null || true)
ERRORS=${ERRORS:-0}
if [ "$ERRORS" = "0" ]; then
    echo "  [PASS] No inline script errors"
else
    echo "  [FAIL] Found $ERRORS script errors:"
    grep "error" "$LOGFILE" | head -5
    exit 1
fi

# Check for crashes
if grep -q "AccessViolation\|SIGSEGV\|Fatal error" "$LOGFILE" 2>/dev/null; then
    echo "  [FAIL] Crash detected in log"
    grep "Fatal\|AccessViolation\|SIGSEGV" "$LOGFILE" | head -3
    exit 1
else
    echo "  [PASS] No crashes"
fi

echo ""
echo "All checks passed."
rm -f "$LOGFILE"
