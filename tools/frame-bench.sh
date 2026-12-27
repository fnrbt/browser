#!/usr/bin/env bash
# Compile outside the build tree: FSI loads the SDK's FSharp.Core, which can
# lack the task builder used by the browser's document session.
set -euo pipefail
cd "$(dirname "$0")/.."
app=$(realpath "${PROBE_APP:-app/bin/Debug/net10.0}")
sdk=$(dotnet --version)
root=$(dotnet --list-sdks | awk -v v="$sdk" '$1==v {print substr($2,2,length($2)-2)}')
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
dotnet "$root/$sdk/FSharp/fsc.dll" --nologo --targetprofile:netcore --optimize+ --nocopyfsharpcore \
    --lib:"$app" --out:"$tmp/FrameBench.exe" tools/frame-bench.fsx
ln -s "$app"/* "$tmp/"
# The worker keys the snapshot on every *.dll next to App.dll.
dotnet exec --runtimeconfig "$app/App.runtimeconfig.json" "$tmp/FrameBench.exe" "$@"
