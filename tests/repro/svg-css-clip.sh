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
    ffmpeg -loglevel error -threads 1 -i "$shot" -vf 'crop=352:120:0:0' -frames:v 1 -threads 1 -f rawvideo -pix_fmt rgb24 - |
    python3 -c '
import sys
b = sys.stdin.buffer.read()
colors = {"groupChild":(0,0,255), "under":(255,204,0), "trimPath":(0,128,0), "uncut":(0,255,255), "islands":(0,255,0)}
def pixel(x, y):
    i = (352*y + x)*3
    return tuple(b[i:i+3])
control = pixel(236,16)
if control != (127,102,128): sys.exit(f"expected #0000ff80 over gold, got {control}")
half = pixel(154,16)
for x, label in [(264,"0.5"), (280,"50%"), (296,"inline +.5")]:
    if pixel(x,16) != half: sys.exit(f"{label} differs from .5: {pixel(x,16)} vs {half}")
quarter = pixel(328,16)
if quarter == half or quarter != pixel(312,16): sys.exit(f"fill alpha multiplication: {pixel(312,16)} vs {quarter}")
print(f"{sys.argv[1]} half={half} quarter={quarter}", flush=True)
for n, (x,y,target) in enumerate([(10,10,"groupChild"),(30,30,"under"),(58,10,"trimPath"),(78,30,"under"),(126,30,"uncut"),(154,16,"islands"),(164,16,"islands"),(174,16,"islands"),(188,16,"under"),(204,16,"islands")]):
    painted, event = pixel(x,y), pixel(8,44+8*n)
    event_id = next((k for k,v in colors.items() if event == v), "unrecorded" if event == (255,0,0) else "unknown")
    print(f"{sys.argv[1]} ({x},{y}): paint={painted}, click={event_id} {event}", flush=True)
    expected_event = colors[target] if sys.argv[1] == "after" else (255,0,0)
    expected_paint = control if target == "islands" else colors[target]
    # Fractional opacity and the 8-bit alpha control may quantize half a step differently.
    paint_ok = all(abs(a-b) <= 1 for a,b in zip(painted, expected_paint)) if target == "islands" else painted == expected_paint
    if not paint_ok or event != expected_event:
        sys.exit(f"expected paint={expected_paint} and click swatch={expected_event}")
' "$phase"
}
check before
ctl click 10 10
ctl click 30 30
ctl click 58 10
ctl click 78 30
ctl click 126 30
ctl click 154 16
ctl click 164 16
ctl click 174 16
ctl click 188 16
ctl click 204 16
check after
