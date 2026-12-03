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
    while read -r unit rest; do
        [[ -n $unit ]] || continue
        [[ $unit =~ ^browser-heavy-([0-9]+)-([1-9][0-9]*)g\.scope$ ]] || return 2
        held[${BASH_REMATCH[1]}]=${BASH_REMATCH[2]}
    done <<< "$units"
    for cap in "${held[@]}"; do ((total+=cap)); done
    available=$(heavy_available_gib) || return 2
    [[ $available =~ ^[0-9]+$ ]] || return 2
    # Deliberately charge the full caps; MemAvailable already discounts some
    # resident pages. This may queue early but never assumes RSS is reclaimable.
    (( total + capGiB + 2 <= available )) || return 1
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
