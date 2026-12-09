#!/usr/bin/env bash
# usage: tools/gcsample/engine-symbols.sh <app dir> <out.map>
# Rebuilds the engine image in <app dir> (a copy of app/bin/Debug/net10.0) with JS_PERFMAP=1 and
# writes the perf map of its functions to <out.map>. The image is mapped at a fixed address, so the
# map names the engine's code in any later run of that image (stacks.py, report.py). Run it through
# tools/heavy.sh: it compiles the engine (about 5 minutes).
set -euo pipefail
app=$(cd "$1" && pwd); out=$2
repo=$(cd "$(dirname "$0")/../.." && pwd)
compiler="$repo/experiments/fcs-renderer/FSharpLayoutCompiler/bin/Debug/net10.0/FSharpLayoutCompiler.dll"
log=$(mktemp)
(cd "$app" && JS_PERFMAP=1 dotnet App.dll --build-engine-snapshot "$compiler" "$repo") > "$log" 2>&1 || { tail -20 "$log"; exit 1; }
map=$(grep -a -o '/tmp/perf-[0-9]*\.map' "$log" | tail -1)
cp "$map" "$out"
echo "engine symbols: $(wc -l < "$out") to $out"
rm -f "$log"
