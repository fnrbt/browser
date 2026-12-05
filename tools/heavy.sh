#!/usr/bin/env bash
# Run a build or test under the machine-wide limit. EVERY dotnet build, test run, gate and sweep goes through this,
# from any worktree: per-job memory caps alone do not stop several jobs from adding up to more than the machine has.
#
#   tools/heavy.sh [-t seconds] [-m GiB] <command> [args...]
#
# At most HEAVY_SLOTS jobs (default 4) run at once, across all worktrees and agents; the others wait in line. A job starts
# only when MemAvailable plus HEAVY_EXTRA_GIB (default 6, balloon room) covers what admitted jobs may still grow
# (cap minus current use), its own cap, and 1 GiB of headroom. Each scope forbids swap;
# past its cap it is killed, not paged out. -t limits the run time once started (default 3600), -m the memory (default 8).
# Nested calls (a gate script that calls this) run directly inside the slot they already hold.
# --owned PARENT-PID SECONDS -m GiB command... (browser cold compiler): do not
# queue or create a sibling scope when already admitted. One process-group
# deadline covers admission, scope startup and the command, including parent death.
set -u

if [[ ${1:-} == --owned ]]; then
    [[ $# -ge 4 && $2 =~ ^[1-9][0-9]*$ && $3 =~ ^[1-9][0-9]*$ ]] || exit 2
    parent=$2 seconds=$3
    shift 3
    # The job keeps this PID across exec; the kernel kills it on owner death
    # even if the owner's entire cgroup (including the watchdog) is stopped.
    exec setpriv --pdeathsig KILL python3 "$(dirname "$0")/heavy-owned.py" \
        "$parent" "$seconds" bash "$0" -n -t "$seconds" "$@"
fi

# Per-machine settings (a sourced shell file, absent by default): HEAVY_SLOTS (jobs at once,
# default 4), HEAVY_EXTRA_GIB (balloon room, default 6), HEAVY_DEFAULT_GIB (cap when -m is
# not given, default 8). The environment wins over the file.
heavyConf=${HEAVY_CONF:-${XDG_CONFIG_HOME:-$HOME/.config}/browser-heavy.conf}
if [[ -f $heavyConf ]]; then
    eval "$(env -i bash -c 'source "$1" >/dev/null 2>&1; for v in HEAVY_SLOTS HEAVY_EXTRA_GIB HEAVY_DEFAULT_GIB; do [[ -n ${!v-} ]] && printf "%s=%q\n" "conf_$v" "${!v}"; done' _ "$heavyConf")"
    : "${HEAVY_SLOTS:=${conf_HEAVY_SLOTS-}}" "${HEAVY_EXTRA_GIB:=${conf_HEAVY_EXTRA_GIB-}}" "${HEAVY_DEFAULT_GIB:=${conf_HEAVY_DEFAULT_GIB-}}"
    [[ -n $HEAVY_SLOTS ]] || unset HEAVY_SLOTS
    [[ -n $HEAVY_EXTRA_GIB ]] || unset HEAVY_EXTRA_GIB
    [[ -n $HEAVY_DEFAULT_GIB ]] || unset HEAVY_DEFAULT_GIB
fi

timeoutSecs=3600
capGiB=${HEAVY_DEFAULT_GIB:-8}
nowait=
while getopts "nt:m:" opt; do
    case "$opt" in
        n) nowait=1 ;;
        t) timeoutSecs=$OPTARG ;;
        m) capGiB=$OPTARG ;;
        *) echo "usage: heavy.sh [-t seconds] [-m GiB] command..." >&2; exit 2 ;;
    esac
done
shift $((OPTIND - 1))
[ $# -gt 0 ] || { echo "usage: heavy.sh [-t seconds] [-m GiB] command..." >&2; exit 2; }

# The cgroup, not an environment flag (which can be missing or stale), owns
# the budget. Parent and nested commands share its MemoryMax, including swap
# prohibition; there is neither a second reservation nor a larger total cap.
if [[ $(</proc/self/cgroup) =~ (^|/)browser-heavy-[0-9]+-[1-9][0-9]*g\.scope(/|$) ]]; then
    exec "$@"
fi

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
    if heavy_reserve "$nowait"; then
        echo "heavy: slot $slot, cap $capGiB GiB: $*" >&2
        # Keep the lease through launch. Named scopes account for surviving descendants
        # even if they close the inherited descriptor and the scope leader exits.
        if [[ -n $nowait ]]; then
            # No inner timeout/process group: the owner controls this exact
            # group. The systemd deadline independently limits the scope.
            run=(-p RuntimeMaxSec="$timeoutSecs" --expand-environment=no -- "$@")
        else
            run=(-- timeout "$timeoutSecs" "$@")
        fi
        HEAVY_HELD=1 exec systemd-run --user --scope --collect --unit="browser-heavy-$slot-${capGiB}g.scope" \
            -q -p MemoryMax="${capGiB}G" -p MemorySwapMax=0 "${run[@]}"
    elif [[ $? == 2 ]]; then
        echo 'heavy: cannot account for active jobs; refusing launch' >&2
        exit 2
    fi
    if [[ -n $nowait ]]; then
        echo "heavy: no admission available for $capGiB GiB" >&2
        exit 75
    fi
    if [ -z "$announced" ]; then
        echo "heavy: waiting for a slot and room for $capGiB GiB beyond existing reservations: $*" >&2
    fi
    sleep 10
done
