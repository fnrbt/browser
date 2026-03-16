#!/bin/bash
# Run all framework tests with both JIT modes, capture screenshots + errors
set -euo pipefail

PROJECT="$(cd "$(dirname "$0")/../.." && pwd)"
RESULTS="$(cd "$(dirname "$0")" && pwd)/results"
PORT=9878

mkdir -p "$RESULTS"/{cdn,esm}/{opt,baseline}

echo "=== Framework Test Runner ==="
echo ""

run_test() {
    local mode="$1" jit="$2" page="$3"
    local name="${page%.html}"
    local url="http://localhost:${PORT}/${mode}/${page}"
    local out="$RESULTS/${mode}/${jit}"

    local jit_flags=""
    [ "$jit" = "baseline" ] && jit_flags="--baseline"

    # Run and capture exit code + stderr
    local ec=0
    timeout 45s dotnet run --no-build --project "$PROJECT/app/App.fsproj" -- \
        $jit_flags --browse "$url" 2>"$out/${name}.err" || ec=$?

    # Copy screenshot if it exists
    if [ -f "$PROJECT/renders/browse-initial.png" ]; then
        cp "$PROJECT/renders/browse-initial.png" "$out/${name}.png"
        rm -f "$PROJECT/renders/browse-initial.png"
    fi

    # Determine status
    if [ $ec -eq 124 ]; then
        echo "TIMEOUT"
    elif [ $ec -ne 0 ]; then
        echo "CRASH($ec)"
    elif [ -f "$out/${name}.png" ]; then
        # Check for errors in stderr
        local errs=$(grep -ic "exception\|unhandled\|segfault\|stack overflow" "$out/${name}.err" 2>/dev/null || echo "0")
        if [ "$errs" -gt 0 ]; then
            echo "OK(${errs}err)"
        else
            echo "OK"
        fi
    else
        echo "NO_RENDER"
    fi
}

# Header
printf "%-30s %-15s %-15s\n" "TEST" "OPTIMIZING" "BASELINE"
printf "%-30s %-15s %-15s\n" "---" "---" "---"

# CDN tests
for page in $(ls "$(dirname "$0")/pages/cdn/"*.html 2>/dev/null | sort | xargs -n1 basename); do
    label="cdn/${page%.html}"
    opt=$(run_test cdn opt "$page")
    base=$(run_test cdn baseline "$page")
    printf "%-30s %-15s %-15s\n" "$label" "$opt" "$base"
done

# ESM tests
for page in $(ls "$(dirname "$0")/pages/esm/"*.html 2>/dev/null | sort | xargs -n1 basename); do
    label="esm/${page%.html}"
    opt=$(run_test esm opt "$page")
    base=$(run_test esm baseline "$page")
    printf "%-30s %-15s %-15s\n" "$label" "$opt" "$base"
done

echo ""
echo "Done. Screenshots + error logs in: $RESULTS/"
