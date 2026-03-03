#!/bin/bash
# Compare rendering between our browser and Chromium
# Usage: ./compare.sh [test_name]
set -e
cd "$(dirname "$0")"

APPS_DIR="./apps"
SHOTS_DIR="./screenshots"
PORT=9876
BROWSER_ROOT="../.."

mkdir -p "$SHOTS_DIR"

# Start a simple HTTP server
python3 -m http.server $PORT --directory "$APPS_DIR" &>/dev/null &
SERVER_PID=$!
sleep 0.5
trap "kill $SERVER_PID 2>/dev/null" EXIT

if [ -n "$1" ]; then
    tests="$1"
else
    tests=$(ls "$APPS_DIR"/*.html 2>/dev/null | xargs -I{} basename {} .html)
fi

for name in $tests; do
    url="http://localhost:$PORT/${name}.html"
    echo "=== $name ==="

    # Chromium headless screenshot (1920x1080 to match our --browse)
    echo "  chromium..."
    chromium-browser \
        --headless=new \
        --disable-gpu \
        --no-sandbox \
        --window-size=1920,1080 \
        --screenshot="$SHOTS_DIR/${name}_chromium.png" \
        --hide-scrollbars \
        "$url" 2>/dev/null || echo "  chromium failed"

    # Our browser headless screenshot
    echo "  ours..."
    timeout 30 dotnet run --project "$BROWSER_ROOT/app/App.fsproj" -- \
        --browse "$url" --out "$SHOTS_DIR" 2>/dev/null || true
    # --browse saves as renders/page_NNNN.png; rename to our name
    latest=$(ls -t "$SHOTS_DIR"/page_*.png 2>/dev/null | head -1)
    if [ -n "$latest" ]; then
        mv "$latest" "$SHOTS_DIR/${name}_ours.png"
    else
        echo "  (no output from our browser)"
    fi

    echo ""
done

echo "Screenshots in $SHOTS_DIR/"
