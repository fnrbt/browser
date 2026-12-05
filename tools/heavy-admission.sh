# Sourced by heavy.sh. FD 8 serializes decisions; FD 9 leases the selected slot.
# A locked slot covers launch, including time before systemd registers the scope.
# A named live scope covers descendants that outlive the launcher/slot lease.
heavy_live_scopes() {
    systemctl --user list-units --no-legend --no-pager --plain \
        --state=activating,active,reloading,deactivating 'browser-heavy-*.scope'
}
heavy_available_gib() { awk '/^MemAvailable:/ { print int($2 / 1048576) }' /proc/meminfo; }

# 0 = admitted (slot + FD 9 retained), 1 = wait, 2 = accounting unavailable.
heavy_reserve() {
    local f i cap units unit rest total=0 available
    local -A held=()
    if [[ -n ${1:-} ]]; then flock -nx 8 || return 1; else flock -x 8 || return 2; fi
    # Inspect leases BEFORE scopes: a launcher can exit during the scan, leaving
    # its job running. The reverse order could miss that job in both snapshots.
    for f in "$lockDir"/slot[0-9]*; do
        [[ -f $f ]] || continue
        i=${f##*/slot}
        [[ $i =~ ^[0-9]+$ ]] || continue
        exec 9>>"$f" || return 2
        if ! flock -n 9; then
            # An older wrapper holds an empty slot file; wait rather than guess its cap.
            if ! read -r cap < "$f" || ! [[ $cap =~ ^[1-9][0-9]*$ ]]; then exec 9>&-; return 1; fi
            held[$i]=$cap
        fi
        exec 9>&-
    done
    units=$(heavy_live_scopes 8>&-) || return 2
    local -A growth=()
    while read -r unit rest; do
        [[ -n $unit ]] || continue
        [[ $unit =~ ^browser-heavy-([0-9]+)-([1-9][0-9]*)g\.scope$ ]] || return 2
        # (Saved: the next =~ test replaces BASH_REMATCH.)
        local unitSlot=${BASH_REMATCH[1]} unitCap=${BASH_REMATCH[2]}
        held[$unitSlot]=$unitCap
        # A running job's resident memory is already out of MemAvailable: charge only
        # the room it may still grow into (its cap minus what it uses now).
        local used
        used=$(systemctl --user show "$unit" -p MemoryCurrent --value 2>/dev/null)
        if [[ $used =~ ^[0-9]+$ ]]; then
            growth[$unitSlot]=$(( unitCap - used / 1073741824 ))
        fi
    done <<< "$units"
    for i in "${!held[@]}"; do
        cap=${growth[$i]-${held[$i]}}   # a lease with no scope yet: its full cap
        (( cap > 0 )) && ((total+=cap))
    done
    available=$(heavy_available_gib) || return 2
    [[ $available =~ ^[0-9]+$ ]] || return 2
    # HEAVY_EXTRA_GIB (default 6): memory the host can still give this VM (virtio
    # balloon). Overcommit is bounded: every job runs in a scope with no swap and is
    # killed at its cap, so an overcommitted job dies instead of swapping the machine.
    local extra=${HEAVY_EXTRA_GIB:-6}
    [[ $extra =~ ^[0-9]+$ ]] || extra=0
    (( total + capGiB + 1 <= available + extra )) || return 1
    for ((i=0; i<slots; i++)); do
        [[ ! ${held[$i]+taken} ]] || continue
        exec 9>>"$lockDir/slot$i" || return 2
        if flock -n 9; then
            printf '%s\n' "$capGiB" > "$lockDir/slot$i" || return 2
            slot=$i
            return 0
        fi
        exec 9>&-
    done
    return 1
} 8>>"$lockDir/admission"
