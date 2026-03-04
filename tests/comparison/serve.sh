#!/bin/bash
# Start/stop podman nginx container serving test pages on port 9877
set -euo pipefail

PORT=${COMPARE_PORT:-9871}
CONTAINER_NAME="comparison-test-server"
PAGES_DIR="$(cd "$(dirname "$0")/pages" && pwd)"

case "${1:-}" in
  start)
    if podman ps --format '{{.Names}}' | grep -q "^${CONTAINER_NAME}$"; then
      echo "Already running"
      exit 0
    fi
    podman run -d --rm --name "$CONTAINER_NAME" \
      -p "${PORT}:80" \
      -v "${PAGES_DIR}:/usr/share/nginx/html:ro,Z" \
      docker.io/library/nginx:alpine
    echo "Serving pages at http://localhost:${PORT}/"
    # Wait for nginx to be ready
    for i in $(seq 1 10); do
      curl -sf "http://localhost:${PORT}/" >/dev/null 2>&1 && break
      sleep 0.3
    done
    ;;
  stop)
    podman stop "$CONTAINER_NAME" 2>/dev/null || true
    echo "Stopped"
    ;;
  *)
    echo "Usage: $0 {start|stop}"
    exit 1
    ;;
esac
