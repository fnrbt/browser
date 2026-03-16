#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
LODASH_JS="${LODASH_JS:-$ROOT/lodash.core.min.js}"
CASES_JS="$ROOT/tests/compat/lodash_cross_section.js"
BUNDLE_JS="${TMPDIR:-/tmp}/lodash_cross_section.bundle.js"
NODE_OUT="${TMPDIR:-/tmp}/lodash_cross_section.node.out"
ENGINE_OUT="${TMPDIR:-/tmp}/lodash_cross_section.engine.out"
NODE_RAW="${TMPDIR:-/tmp}/lodash_cross_section.node.raw"
ENGINE_RAW="${TMPDIR:-/tmp}/lodash_cross_section.engine.raw"

if ! command -v node >/dev/null 2>&1; then
  echo "error: node not found in PATH" >&2
  exit 2
fi

if [[ ! -f "$LODASH_JS" ]]; then
  echo "error: lodash bundle not found at $LODASH_JS" >&2
  exit 2
fi

cat "$LODASH_JS" "$CASES_JS" > "$BUNDLE_JS"

node "$BUNDLE_JS" > "$NODE_RAW" 2>&1 || true
grep '^CASE ' "$NODE_RAW" > "$NODE_OUT" || true

dotnet run --project "$ROOT/js" --no-build -- --run "$BUNDLE_JS" > "$ENGINE_RAW" 2>&1 || true
grep '^CASE ' "$ENGINE_RAW" > "$ENGINE_OUT" || true

node_count=$(wc -l < "$NODE_OUT" | tr -d ' ')
engine_count=$(wc -l < "$ENGINE_OUT" | tr -d ' ')

echo "node cases:   $node_count"
echo "engine cases: $engine_count"

if ! diff -u "$NODE_OUT" "$ENGINE_OUT"; then
  echo "\nMismatch detected. Full outputs:" >&2
  echo "- node cases:   $NODE_OUT" >&2
  echo "- engine cases: $ENGINE_OUT" >&2
  echo "- node raw:     $NODE_RAW" >&2
  echo "- engine raw:   $ENGINE_RAW" >&2
  exit 1
fi

echo "Lodash cross-section matches Node."
