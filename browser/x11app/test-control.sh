#!/bin/bash
# Test the control protocol by piping commands to the browser
set -e

PROJ="/home/dave/Dev/browser/browser/browser/x11app/X11App.fsproj"
OUT_DIR="/tmp/browser-control-test"
rm -rf "$OUT_DIR"
mkdir -p "$OUT_DIR"

PASS=0
FAIL=0

check_png() {
    local path="$1"
    local label="$2"
    if [ -f "$path" ]; then
        local size=$(stat -c%s "$path")
        local magic=$(xxd -l 4 -p "$path")
        if [ "$magic" = "89504e47" ] && [ "$size" -gt 100 ]; then
            echo "  PASS: $label ($size bytes, valid PNG)"
            PASS=$((PASS + 1))
        else
            echo "  FAIL: $label (bad PNG: magic=$magic size=$size)"
            FAIL=$((FAIL + 1))
        fi
    else
        echo "  FAIL: $label (file not created)"
        FAIL=$((FAIL + 1))
    fi
}

check_response() {
    local output="$1"
    local expected="$2"
    local label="$3"
    if echo "$output" | grep -q "$expected"; then
        echo "  PASS: $label"
        PASS=$((PASS + 1))
    else
        echo "  FAIL: $label (expected '$expected')"
        FAIL=$((FAIL + 1))
    fi
}

echo "=== Browser Control Protocol Tests ==="
echo ""

# ─────────────────────────────────────────────────────────────
echo "--- Test 1: Navigate to example.com, render, query state ---"
OUTPUT=$(dotnet run --project "$PROJ" -- --control --headless 2>/dev/null <<'EOF'
navigate https://example.com
render /tmp/browser-control-test/example.png
title
url
content-height
quit
EOF
)
echo "$OUTPUT"
check_png "$OUT_DIR/example.png" "example.com render"
check_response "$OUTPUT" "ok Example Domain" "navigate returns title"
check_response "$OUTPUT" "png-file" "render saves file"
check_response "$OUTPUT" "ok https://example.com" "url query"

echo ""

# ─────────────────────────────────────────────────────────────
echo "--- Test 2: Custom viewport size ---"
OUTPUT=$(dotnet run --project "$PROJ" -- --control --headless --width 640 --height 480 2>/dev/null <<'EOF'
navigate https://example.com
render /tmp/browser-control-test/example-small.png
quit
EOF
)
echo "$OUTPUT"
check_png "$OUT_DIR/example-small.png" "640x480 render"

echo ""

# ─────────────────────────────────────────────────────────────
echo "--- Test 3: Resize + scroll ---"
OUTPUT=$(dotnet run --project "$PROJ" -- --control --headless 2>/dev/null <<'EOF'
navigate https://example.com
resize 800 100
content-height
scroll 10
render /tmp/browser-control-test/scrolled.png
quit
EOF
)
echo "$OUTPUT"
check_png "$OUT_DIR/scrolled.png" "scrolled render"
check_response "$OUTPUT" "ok 10" "scroll position"

echo ""

# ─────────────────────────────────────────────────────────────
echo "--- Test 4: data: URL (inline HTML) ---"
OUTPUT=$(dotnet run --project "$PROJ" -- --control --headless 2>/dev/null <<'EOF'
navigate data:text/html,<html><head><title>Inline Test</title></head><body><h1>Hello</h1><p>Control protocol works!</p></body></html>
render /tmp/browser-control-test/inline.png
title
quit
EOF
)
echo "$OUTPUT"
check_png "$OUT_DIR/inline.png" "inline HTML render"
check_response "$OUTPUT" "ok Inline Test" "data: URL title"

echo ""

# ─────────────────────────────────────────────────────────────
echo "--- Test 5: load-html (multi-line stdin) ---"
OUTPUT=$(dotnet run --project "$PROJ" -- --control --headless 2>/dev/null <<'EOF'
load-html 5
<html>
<head><title>Loaded HTML</title></head>
<body><h1 style="color:red">Direct Load</h1>
<p>Sent via load-html command.</p>
</body></html>
render /tmp/browser-control-test/loaded.png
title
quit
EOF
)
echo "$OUTPUT"
check_png "$OUT_DIR/loaded.png" "load-html render"
check_response "$OUTPUT" "ok Loaded HTML" "load-html title"

echo ""

# ─────────────────────────────────────────────────────────────
echo "--- Test 6: Binary PNG to stdout ---"
dotnet run --project "$PROJ" -- --control --headless 2>/dev/null <<'EOF' > "$OUT_DIR/stdout-capture.bin"
navigate data:text/html,<h1>Binary PNG</h1>
render
quit
EOF

# Parse the binary output: lines of text, then "png <len>\n<png-bytes>"
# Extract the PNG from the mixed output
python3 -c "
import sys
data = open('$OUT_DIR/stdout-capture.bin', 'rb').read()
# Find 'png ' line
idx = data.find(b'png ')
if idx < 0:
    print('  FAIL: no png response found')
    sys.exit(1)
nl = data.index(b'\n', idx)
length = int(data[idx+4:nl])
png_start = nl + 1
png_data = data[png_start:png_start+length]
open('$OUT_DIR/from-stdout.png', 'wb').write(png_data)
print(f'  Extracted {length} byte PNG from stdout')
"
check_png "$OUT_DIR/from-stdout.png" "binary stdout PNG"

echo ""

# ─────────────────────────────────────────────────────────────
echo "--- Test 7: Error handling ---"
OUTPUT=$(dotnet run --project "$PROJ" -- --control --headless 2>/dev/null <<'EOF'
navigate
badcommand
resize abc def
scroll notanumber
quit
EOF
)
echo "$OUTPUT"
check_response "$OUTPUT" "error missing-url" "missing URL error"
check_response "$OUTPUT" "error unknown-command" "unknown command error"
check_response "$OUTPUT" "error invalid-dimensions" "bad resize error"
check_response "$OUTPUT" "error invalid-scroll" "bad scroll error"

echo ""

# ─────────────────────────────────────────────────────────────
echo "--- Test 8: Headed control mode (window + protocol) ---"
# This opens a real window briefly, navigates, captures PNG, then quits.
# The window should flash open and close quickly.
OUTPUT=$(dotnet run --project "$PROJ" -- --control https://example.com 2>/dev/null <<'EOF'
render /tmp/browser-control-test/headed.png
title
url
quit
EOF
)
echo "$OUTPUT"
check_png "$OUT_DIR/headed.png" "headed mode render"
check_response "$OUTPUT" "ok Example Domain" "headed title"
check_response "$OUTPUT" "ok https://example.com" "headed url"

echo ""

# ─────────────────────────────────────────────────────────────
echo "--- Test 9: Headed navigate via control ---"
OUTPUT=$(dotnet run --project "$PROJ" -- --control 2>/dev/null <<'EOF'
navigate data:text/html,<html><head><title>Headed Data</title></head><body><h1>Headed!</h1></body></html>
render /tmp/browser-control-test/headed-nav.png
title
quit
EOF
)
echo "$OUTPUT"
check_png "$OUT_DIR/headed-nav.png" "headed navigate render"
check_response "$OUTPUT" "ok Headed Data" "headed navigate title"

echo ""

# ─────────────────────────────────────────────────────────────
echo "=== Results ==="
echo "  Passed: $PASS"
echo "  Failed: $FAIL"
echo ""
echo "Output files:"
ls -lh "$OUT_DIR/"

if [ "$FAIL" -gt 0 ]; then
    exit 1
fi
