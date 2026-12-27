#!/usr/bin/env bash
# Usage: bash tests/wpt/download.sh /path/to/cache
# Only fetch source files. The test run itself needs no internet access.
set -euo pipefail
cache=${1:?pass the directory to cache WPT sources in}
manifest=$(dirname "$0")/cases.txt
read -r revision < "$manifest"
mkdir -p "$cache"
stage=$(mktemp -d "$cache/.wpt.XXXXXX")
trap 'rm -rf "$stage"' EXIT
args=()
while read -r path; do
    [[ -s $cache/$revision/$path ]] && continue
    args+=(-o "$stage/$path" "https://raw.githubusercontent.com/web-platform-tests/wpt/$revision/$path")
done < <(awk 'NR > 1 && NF && $1 !~ /^#/ {print $2; if ($1 == "css") print $3}' "$manifest" | sort -u)
if ((${#args[@]})); then
    curl --fail-early --create-dirs --max-time 30 --parallel --parallel-max 4 -fsSL "${args[@]}"
    mkdir -p "$cache/$revision"
    cp -R "$stage/." "$cache/$revision/"
fi
echo "WPT sources: $cache/$revision"
