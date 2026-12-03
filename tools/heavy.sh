#!/usr/bin/env bash
# Run a build or test under the machine-wide limit. EVERY dotnet build, test run, gate and sweep goes through this,
# from any worktree: per-job memory caps alone do not stop several jobs from adding up to more than the machine has.
#
#   tools/heavy.sh [-t seconds] [-m GiB] <command> [args...]
#
# At most HEAVY_SLOTS jobs (default 4) run at once, across all worktrees and agents; the others wait in line. A job starts
# only when MemAvailable covers all admitted caps, its own cap, and 2 GiB of headroom. Each scope forbids swap;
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

slots=${HEAVY_SLOTS:-4}
lockDir=/tmp/browser-heavy
mkdir -p "$lockDir" || exit 1
[[ $capGiB =~ ^[1-9][0-9]*$ && $slots =~ ^[1-9][0-9]*$ ]] || { echo 'heavy: cap and slots must be positive integers' >&2; exit 2; }
source "$(dirname "${BASH_SOURCE[0]}")/heavy-admission.sh" || exit 2

announced=
while :; do
    if heavy_reserve; then
        echo "heavy: slot $slot, cap $capGiB GiB: $*" >&2
        # Keep the lease through launch. Named scopes account for surviving descendants
        # even if they close the inherited descriptor and the scope leader exits.
        HEAVY_HELD=1 exec systemd-run --user --scope --collect --unit="browser-heavy-$slot-${capGiB}g.scope" \
            -q -p MemoryMax="${capGiB}G" -p MemorySwapMax=0 timeout "$timeoutSecs" "$@"
    elif [[ $? == 2 ]]; then
        echo 'heavy: cannot account for active jobs; refusing launch' >&2
        exit 2
    fi
    if [ -z "$announced" ]; then
        echo "heavy: waiting for a slot and room for $capGiB GiB beyond existing reservations: $*" >&2
    fi
    sleep 10
done
