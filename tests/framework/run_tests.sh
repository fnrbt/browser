#!/bin/bash
# Framework test runner: tests CDN and ESM pages with both JIT modes
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
PROJECT_DIR="$(cd "$SCRIPT_DIR/../.." && pwd)"
PAGES_DIR="$SCRIPT_DIR/pages"
RESULTS_DIR="$SCRIPT_DIR/results"
PORT=9878
CONTAINER_NAME="framework-test-server"
TIMEOUT=30  # seconds per test
BROWSE_WAIT=8  # seconds to wait for page to render before screenshot

# Colors
RED='\033[0;31m'
GREEN='\033[0;32m'
YELLOW='\033[1;33m'
NC='\033[0m'

mkdir -p "$RESULTS_DIR"/{cdn,esm}/{opt,baseline}

# Start nginx
start_server() {
    if podman ps --format '{{.Names}}' | grep -q "^${CONTAINER_NAME}$"; then
        echo "Server already running"
        return
    fi
    podman run -d --rm --name "$CONTAINER_NAME" \
        -p "${PORT}:80" \
        -v "${PAGES_DIR}:/usr/share/nginx/html:ro,Z" \
        docker.io/library/nginx:alpine
    for i in $(seq 1 10); do
        curl -sf "http://localhost:${PORT}/cdn/react_simple.html" >/dev/null 2>&1 && break
        sleep 0.5
    done
    echo "Server ready on port $PORT"
}

stop_server() {
    podman stop "$CONTAINER_NAME" 2>/dev/null || true
}

# Run a single test: run_test <mode> <jit> <page>
# mode: cdn or esm
# jit: opt or baseline
# page: filename like react_simple.html
run_test() {
    local mode="$1" jit="$2" page="$3"
    local name="${page%.html}"
    local url="http://localhost:${PORT}/${mode}/${page}"
    local result_dir="$RESULTS_DIR/${mode}/${jit}"
    local screenshot="$result_dir/${name}.png"
    local errlog="$result_dir/${name}.err"
    local status="UNKNOWN"

    # Build JIT flags
    local jit_flags=""
    if [ "$jit" = "baseline" ]; then
        jit_flags="--baseline"
    fi

    # Run browser in background with timeout
    timeout "${TIMEOUT}s" dotnet run --project "$PROJECT_DIR/app/App.fsproj" -- \
        $jit_flags --browse "$url" 2>"$errlog" &
    local pid=$!

    # Wait for page to load and render
    sleep "$BROWSE_WAIT"

    # Try to take screenshot
    if kill -0 "$pid" 2>/dev/null; then
        if timeout 10s dotnet fsi "$PROJECT_DIR/tools/browser-ctl.fsx" screenshot "$screenshot" --pid "$pid" 2>/dev/null; then
            status="SCREENSHOT"
        else
            status="NO_SCREENSHOT"
        fi
        # Send exit command
        timeout 5s dotnet fsi "$PROJECT_DIR/tools/browser-ctl.fsx" exit --pid "$pid" 2>/dev/null || true
        sleep 1
        kill "$pid" 2>/dev/null || true
        wait "$pid" 2>/dev/null || true
    else
        # Process already exited
        wait "$pid" 2>/dev/null
        local exit_code=$?
        if [ $exit_code -eq 124 ]; then
            status="TIMEOUT"
        else
            status="CRASH($exit_code)"
        fi
    fi

    # Check stderr for errors
    local errors=""
    if [ -f "$errlog" ] && [ -s "$errlog" ]; then
        # Look for JS errors, crashes, exceptions
        errors=$(grep -i -c "exception\|error\|crash\|segfault\|abort\|unhandled" "$errlog" 2>/dev/null || echo "0")
    fi

    # Check if screenshot has the status indicator
    local page_status=""
    if [ "$status" = "SCREENSHOT" ] && [ -f "$screenshot" ]; then
        # Check stderr for specific JS errors
        if grep -qi "PASS" "$errlog" 2>/dev/null; then
            page_status="(page:PASS)"
        fi
        if [ "$errors" -gt 0 ]; then
            status="SCREENSHOT(${errors}err)"
        fi
    fi

    echo "$status $page_status"
}

# Main
echo "=== Framework Test Runner ==="
echo "Building project first..."
dotnet build "$PROJECT_DIR/app/App.fsproj" -c Release --verbosity quiet 2>&1 | tail -5

echo ""
echo "Starting test server..."
start_server
trap stop_server EXIT

echo ""
echo "Running tests..."
echo ""

# Results table header
printf "%-30s %-20s %-20s\n" "TEST" "OPTIMIZING" "BASELINE"
printf "%-30s %-20s %-20s\n" "----" "----------" "--------"

# CDN tests
for page in $(ls "$PAGES_DIR/cdn/"*.html 2>/dev/null | sort); do
    name=$(basename "$page")
    label="cdn/${name%.html}"

    opt_result=$(run_test cdn opt "$name")
    base_result=$(run_test cdn baseline "$name")

    # Color code
    opt_color="$NC"
    base_color="$NC"
    [[ "$opt_result" == SCREENSHOT* ]] && opt_color="$GREEN"
    [[ "$opt_result" == CRASH* ]] || [[ "$opt_result" == TIMEOUT* ]] && opt_color="$RED"
    [[ "$base_result" == SCREENSHOT* ]] && base_color="$GREEN"
    [[ "$base_result" == CRASH* ]] || [[ "$base_result" == TIMEOUT* ]] && base_color="$RED"

    printf "%-30s ${opt_color}%-20s${NC} ${base_color}%-20s${NC}\n" "$label" "$opt_result" "$base_result"
done

# ESM tests
for page in $(ls "$PAGES_DIR/esm/"*.html 2>/dev/null | sort); do
    name=$(basename "$page")
    label="esm/${name%.html}"

    opt_result=$(run_test esm opt "$name")
    base_result=$(run_test esm baseline "$name")

    opt_color="$NC"
    base_color="$NC"
    [[ "$opt_result" == SCREENSHOT* ]] && opt_color="$GREEN"
    [[ "$opt_result" == CRASH* ]] || [[ "$opt_result" == TIMEOUT* ]] && opt_color="$RED"
    [[ "$base_result" == SCREENSHOT* ]] && base_color="$GREEN"
    [[ "$base_result" == CRASH* ]] || [[ "$base_result" == TIMEOUT* ]] && base_color="$RED"

    printf "%-30s ${opt_color}%-20s${NC} ${base_color}%-20s${NC}\n" "$label" "$opt_result" "$base_result"
done

echo ""
echo "Results saved in $RESULTS_DIR/"
echo "Screenshots + error logs in {cdn,esm}/{opt,baseline}/"
