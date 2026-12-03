#!/usr/bin/env bash
# Fresh headed tests/repro/svg-css-clip.html at zoom 1, after its first paint:
# tools/heavy.sh -t 90 -m 1 bash tests/repro/svg-css-clip.sh PID /tmp/clip &
set -euo pipefail
pid=${1:?pass the control PID of the headed browser}
out=${2:?pass an output prefix for the two viewport PNGs}
ctl() { dotnet fsi tools/browser-ctl.fsx "$@" --pid "$pid"; }
check() {
    local phase=$1 shot="$out-$1.png"
    ctl screenshot "$shot" --viewport
    ffmpeg -loglevel error -threads 1 -i "$shot" -vf 'crop=144:80:0:0' -frames:v 1 -threads 1 -f rawvideo -pix_fmt rgb24 - |
    python3 -c '
import sys
b = sys.stdin.buffer.read()
colors = {"groupChild":(0,0,255), "under":(255,204,0), "trimPath":(0,128,0), "uncut":(0,255,255)}
def pixel(x, y):
    i = (144*y + x)*3
    return tuple(b[i:i+3])
for n, (x,y,target) in enumerate([(10,10,"groupChild"),(30,30,"under"),(58,10,"trimPath"),(78,30,"under"),(126,30,"uncut")]):
    painted, event = pixel(x,y), pixel(8,44+8*n)
    event_id = next((k for k,v in colors.items() if event == v), "unrecorded" if event == (255,0,0) else "unknown")
    print(f"{sys.argv[1]} ({x},{y}): paint={painted}, click={event_id} {event}", flush=True)
    expected_event = colors[target] if sys.argv[1] == "after" else (255,0,0)
    if painted != colors[target] or event != expected_event:
        sys.exit(f"expected paint={colors[target]} and click swatch={expected_event}")
' "$phase"
}
check before
ctl click 10 10
ctl click 30 30
ctl click 58 10
ctl click 78 30
ctl click 126 30
check after
