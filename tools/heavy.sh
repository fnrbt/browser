#!/usr/bin/env bash
# Run a build or test under the machine-wide limit. EVERY dotnet build, test run, gate and sweep goes through this,
# from any worktree: per-job memory caps alone do not stop several jobs from adding up to more than the machine has.
#
#   tools/heavy.sh [-t seconds] [-m GiB] <command> [args...]
#
# At most HEAVY_SLOTS jobs (default 3) run at once, across all worktrees and agents; the others wait in line. A job starts
# only when MemAvailable is at least its cap plus 2 GiB (other people's work on the machine counts) and it can never swap:
# past its cap it is killed, not paged out. -t limits the run time once started (default 3600), -m the memory (default 8).
# Nested calls (a gate script that calls this) run directly inside the slot they already hold.
set -u

timeoutSecs=3600
capGiB=8
while getopts "t:m:" opt; do
    case "$opt" in
        t) timeoutSecs=$OPTARG ;;
        m) capGiB=$OPTARG ;;
        *) echo "usage: heavy.sh [-t seconds] [-m GiB] command..." >&2; exit 2 ;;
    esac
done
shift $((OPTIND - 1))
[ $# -gt 0 ] || { echo "usage: heavy.sh [-t seconds] [-m GiB] command..." >&2; exit 2; }

[ -n "${HEAVY_HELD:-}" ] && exec "$@"

export PATH=$HOME/.dotnet:$PATH DOTNET_CLI_TELEMETRY_OPTOUT=1
# No build servers left behind after the job: they outlive its memory cap and add up across worktrees.
export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 UseSharedCompilation=false DOTNET_gcServer=0

slots=${HEAVY_SLOTS:-3}
lockDir=/tmp/browser-heavy
mkdir -p "$lockDir"

memAvailableGiB() { awk '/^MemAvailable:/ { print int($2 / 1048576) }' /proc/meminfo; }

announced=
while :; do
    for ((i = 0; i < slots; i++)); do
        exec 9> "$lockDir/slot$i"
        if flock -n 9; then
            if [ "$(memAvailableGiB)" -ge $((capGiB + 2)) ]; then
                echo "heavy: slot $i, $(memAvailableGiB) GiB available: $*" >&2
                # fd 9 is closed in the job: a process that outlives it must not keep the slot.
                HEAVY_HELD=1 systemd-run --user --scope -q -p MemoryMax="${capGiB}G" -p MemorySwapMax=0 \
                    timeout "$timeoutSecs" "$@" 9>&-
                exit $?
            fi
            flock -u 9
        fi
        exec 9>&-
    done
    if [ -z "$announced" ]; then
        echo "heavy: waiting for a slot and $((capGiB + 2)) GiB (have $(memAvailableGiB) GiB): $*" >&2
        announced=1
    fi
    sleep 10
done
