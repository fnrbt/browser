#!/usr/bin/env bash
# Open tests/repro/svg-use-path.html in a fresh headed browser at zoom 1, then:
# tools/heavy.sh -t 60 -m 1 bash tests/repro/svg-use-path.sh PID /tmp/use.png &
set -eu -o pipefail
pid=${1:?pass the control PID of the headed browser}
shot=${2:?pass an output PNG path}
ctl() { dotnet fsi tools/browser-ctl.fsx "$@" --pid "$pid"; }
check() {
    ctl screenshot "$shot" --viewport
    ffmpeg -loglevel error -threads 1 -i "$shot" -vf 'crop=96:88:0:0' -frames:v 1 -threads 1 -f rawvideo -pix_fmt rgb24 - |
    python3 -c '
import sys
b = sys.stdin.buffer.read()
blue, white = (0,0,255), (255,255,255)
for x,y,want,label in [(16,16,blue,"path interior"),(33,33,white,"triangle exterior"),
                        (44,16,white,"group origin"),(53,16,blue,"transformed group"),
                        (28,60,blue,"scaled symbol"),(8,80,(0,170,68) if sys.argv[1] == "after" else (255,0,0),"click target")]:
    i = 3*(96*y+x); got = tuple(b[i:i+3]); print(label, got)
    if got != want: sys.exit(f"{label} at ({x},{y}): expected {want}, got {got}")
' "$1"
}
check before
ctl click 16 16
ctl click 33 33
check after
