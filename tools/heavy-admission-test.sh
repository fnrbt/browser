#!/usr/bin/env bash
# Fake only capacity and systemd's unit listing; exercise real cross-process locks.
set -eu
lockDir=$(mktemp -d)
trap 'rm -rf "$lockDir"' EXIT
source "$(dirname "$0")/heavy-admission.sh"
slots=4 capGiB=6 free=8 fakeUnits=''
heavy_available_gib() { echo "$free"; }
heavy_live_scopes() { printf '%s\n' "$fakeUnits"; }
expect() { local want=$1 rc=0; ( heavy_reserve ) || rc=$?; [[ $rc == "$want" ]] || { echo "expected $want, got $rc" >&2; exit 1; }; }
# Launch two contenders concurrently. Winner keeps the lease until loser finishes.
mkfifo "$lockDir/release"
for id in 1 2; do
    (if heavy_reserve; then echo admitted > "$lockDir/result$id"; read -r _ < "$lockDir/release"; else echo "$?" > "$lockDir/result$id"; fi) &
done
while [[ ! -s $lockDir/result1 || ! -s $lockDir/result2 ]]; do sleep .01; done
[[ $(sort "$lockDir"/result? | paste -sd,) == 1,admitted ]]
echo go > "$lockDir/release"; wait
expect 0  # released, including failed command / cancelled launcher with no scope
fakeUnits='browser-heavy-0-6g.scope loaded active running child'
expect 1  # launcher gone, scope still alive
free=14; expect 0  # exact headroom, second slot fits
free=7; fakeUnits=''; expect 1  # external load alone prevents admission
free=8; (exec 9>"$lockDir/slot0"; flock 9; expect 1)  # unknown legacy lease
# A browser caller does not queue behind a stalled admission scan.
(exec 7>>"$lockDir/admission"; flock -x 7
 rc=0; (heavy_reserve 1) || rc=$?; [[ $rc == 1 ]])
heavy_live_scopes() { return 1; }; expect 2  # refuse to launch on accounting failure
echo 'PASS aggregate admission, release, surviving scope, headroom, legacy lease, accounting failure'
