#!/bin/bash
# Run test levels individually with time and memory limits
# Usage: ./run_tests.sh [start_level] [end_level]

START=${1:-1}
END=${2:-45}
TIMEOUT=30        # seconds per level

PASSED=0
FAILED=0
ERRORS=""

for level in $(seq $START $END); do
    printf "Level %2d: " "$level"
    output=$(timeout $TIMEOUT dotnet run --project js --no-build -- --level "$level" 2>&1)
    rc=$?
    if [ $rc -eq 0 ]; then
        result=$(echo "$output" | grep -oP '\d+/\d+ passed' | tail -1)
        printf "OK  (%s)\n" "$result"
        PASSED=$((PASSED + 1))
    else
        if [ $rc -eq 124 ]; then
            printf "TIMEOUT (>${TIMEOUT}s)\n"
        elif [ $rc -eq 137 ] || [ $rc -eq 139 ]; then
            sig=$( [ $rc -eq 137 ] && echo "OOM/KILLED" || echo "SEGFAULT" )
            printf "CRASH (%s)\n" "$sig"
        else
            printf "FAIL (exit %d)\n" "$rc"
        fi
        echo "$output" | tail -5
        exit 1
    fi
done

echo ""
echo "Results: $PASSED passed, $FAILED failed (levels $START-$END)"
if [ -n "$ERRORS" ]; then
    echo "Failures:"
    printf "$ERRORS"
fi
exit $FAILED
