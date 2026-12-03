#!/usr/bin/env bash
# Fresh headed tests/repro/svg-dashed-line.html at zoom 1, after its first paint:
# tools/heavy.sh -t 90 -m 1 bash tests/repro/svg-dashed-line.sh PID /tmp/dash &
set -euo pipefail
pid=${1:?pass the control PID of the headed browser}
out=${2:?pass an output prefix for the two viewport PNGs}
ctl() { dotnet fsi tools/browser-ctl.fsx "$@" --pid "$pid"; }
# Distances from x1=8 are measured along each line. For the shifted pattern,
# ink occupies [20,28) and [52,60); a zero or reversed offset misses x=64.
probes=('24 12 wide' '32 12 under' '12 32 under' '64 32 shifted' '56 32 under' '32 52 solid')
check() {
    local phase=$1 shot="$out-$1.png"
    ctl screenshot "$shot" --viewport || return 1
    ffmpeg -loglevel error -threads 1 -i "$shot" -vf 'crop=96:112:0:0' -frames:v 1 -threads 1 -f rawvideo -pix_fmt rgb24 - |
    python3 -c '
import sys
b = sys.stdin.buffer.read()
if len(b) != 96 * 112 * 3:
    sys.exit("expected a 96x112 viewport crop")
colors = {"wide": (0,0,255), "under": (255,204,0), "shifted": (0,128,0), "solid": (0,255,255), "unrecorded": (255,0,0)}
labels = {rgb: name for name, rgb in colors.items()}
def pixel(x, y):
    i = (96*y + x)*3
    rgb = tuple(b[i:i+3])
    return labels.get(rgb, str(rgb))
phase = sys.argv[1]
failed = False
for n, probe in enumerate(sys.argv[2:]):
    x, y, target = probe.split()
    paint = pixel(int(x), int(y))
    event = pixel(8, 68+8*n)
    expected_event = target if phase == "after" else "unrecorded"
    ok = (paint, event) == (target, expected_event)
    print(f"{phase} ({x},{y}): paint={paint}, click={event}; expected {target}/{expected_event}" + ("" if ok else " FAIL"))
    failed |= not ok
sys.exit(failed)
' "$phase" "${probes[@]}"
}
# Collect click evidence even if initial paint was wrong.
status=0
check before || status=1
for probe in "${probes[@]}"; do
    read -r x y target <<< "$probe"
    ctl click "$x" "$y"
done
check after || status=1
exit "$status"
