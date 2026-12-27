#!/usr/bin/env bash
# Run in the app's dependency context: SDK FSI may preload a different FSharp.Core.
set -euo pipefail
cd "$(dirname "$0")/../.."
app=$(realpath "${PROBE_APP:-app/bin/Debug/net10.0}")
sdk=$(dotnet --version)
root=$(dotnet --list-sdks | awk -v v="$sdk" '$1==v {print substr($2,2,length($2)-2)}')
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
dotnet "$root/$sdk/FSharp/fsc.dll" --nologo --targetprofile:netcore --optimize+ --nocopyfsharpcore \
    --lib:"$app" --out:"$tmp/WebStorage.exe" tests/repro/web-storage.fsx
ln -s "$app"/* "$tmp/"
dotnet exec --runtimeconfig "$app/App.runtimeconfig.json" "$tmp/WebStorage.exe"
