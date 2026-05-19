#!/bin/sh
# Build vid-decoder via podman and extract a single static musl binary.
# Requires: podman. No host ffmpeg/dev libs needed.

set -e
cd "$(dirname "$0")"

podman build -t vid-decoder-build -f Containerfile .

CID=$(podman create vid-decoder-build)
trap "podman rm '$CID' >/dev/null" EXIT

podman cp "$CID":/vid-decoder ./vid-decoder
chmod +x ./vid-decoder
rm -rf libs

printf '%s\n' "Built static ./vid-decoder"
