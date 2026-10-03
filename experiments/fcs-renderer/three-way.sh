#!/usr/bin/env bash
# Three-way checksum oracle: .NET managed vs legacy-compiled vs typed-compiled.
# The typed front-end is the default (flag unset); legacy is the explicit opt-out
# JS_FSHARP_TYPED_FRONTEND=0.
# usage: three-way.sh <managed-selector> <fsharp-entry> [iterations] [sources...]
set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
DLL="$SCRIPT_DIR/FSharpLayoutCompiler/bin/Debug/net10.0/FSharpLayoutCompiler.dll"

ROW="$1"
ENTRY="$2"
ITERS="${3:-1000}"
shift 3 2>/dev/null || shift 2
SOURCES=("$@")
if [[ ${#SOURCES[@]} -eq 0 ]]; then
    SOURCES=("$SCRIPT_DIR/src/FSharpSetConstructorBench.fs")
fi

cd "$ROOT"

csum() { sed -n 's/.*checksum=\([-0-9][0-9]*\).*/\1/p' | tail -n 1; }

MANAGED="$(timeout 300 dotnet "$DLL" --benchmark-dotnet-layout "$ROW" "$ITERS" 2>&1 | csum)"
LEGACY_OUT="$(JS_FSHARP_TYPED_FRONTEND=0 timeout 900 dotnet "$DLL" --benchmark-fsharp-layout-entry-many "$ENTRY" "$ITERS" "${SOURCES[@]}" 2>&1)"
LEGACY="$(printf '%s' "$LEGACY_OUT" | csum)"
TYPED_OUT="$(env -u JS_FSHARP_TYPED_FRONTEND timeout 900 dotnet "$DLL" --benchmark-fsharp-layout-entry-many "$ENTRY" "$ITERS" "${SOURCES[@]}" 2>&1)"
TYPED="$(printf '%s' "$TYPED_OUT" | csum)"

[[ -z "$LEGACY" ]] && LEGACY="FAIL[$(printf '%s' "$LEGACY_OUT" | grep -iom1 -E '(Unhandled exception|System\.[A-Za-z.]*Exception|failwithf?).{0,70}' | tr -d '\n')]"
[[ -z "$TYPED" ]] && TYPED="FAIL[$(printf '%s' "$TYPED_OUT" | grep -iom1 -E '(Unhandled exception|System\.[A-Za-z.]*Exception|failwithf?).{0,70}' | tr -d '\n')]"

if [[ "$MANAGED" == "$LEGACY" && "$MANAGED" == "$TYPED" ]]; then
    printf 'GREEN  %-26s managed=%s legacy=%s typed=%s\n' "$ROW" "$MANAGED" "$LEGACY" "$TYPED"
else
    printf 'RED    %-26s managed=%s legacy=%s typed=%s\n' "$ROW" "$MANAGED" "$LEGACY" "$TYPED"
fi
