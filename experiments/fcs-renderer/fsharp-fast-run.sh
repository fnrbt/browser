#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
CONFIGURATION="${CONFIGURATION:-Debug}"
TFM="${TFM:-net10.0}"

HARNESS_PROJ="$SCRIPT_DIR/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj"
HARNESS_BIN="$SCRIPT_DIR/FSharpLayoutCompiler/bin/$CONFIGURATION/$TFM"
JS_BIN="$ROOT/js/bin/$CONFIGURATION/$TFM"
COMPILER_BIN="$ROOT/compiler/bin/$CONFIGURATION/$TFM"

usage() {
  cat >&2 <<'EOF'
Usage:
  fsharp-fast-run.sh <FSharpLayoutCompiler args...>

Fast iteration path for F# CPS compiler work:
  - reuses the already-built FSharpLayoutCompiler harness
  - rebuilds Js.fsproj by default, which also rebuilds Compiler.fsproj
  - copies fresh Js/Compiler/Asm/Unicode assemblies into the harness bin
  - runs FSharpLayoutCompiler.dll directly

Environment:
  FSHARP_REBUILD_HARNESS=1   rebuild the harness once before running
  FSHARP_FAST_BUILD_JS=0     build/copy only compiler/Compiler.fsproj outputs
  FSHARP_FAST_SKIP_BUILD=1   skip assembly build/copy, just run the harness
  JS_FSHARP_TYPED_FRONTEND=0
                         opt out of the typed FCS front-end (the default) and use the
                         legacy untyped one, for the entry-based commands
  JS_FSHARP_TOP_FUNCTION_SHAPES=0
                         disable top-level shape inference for diagnostics only
                         (legacy front-end only)
  JS_HL_OPT_MAX_PASSES=2
                         opt into extra HighLang optimization passes for perf runs
  JS_FSHARP_EXPAND_PROJECT_REFERENCES=1
                         inline ProjectReference sources when expanding .fsproj inputs
                         (default: only that project's Compile items)
  CONFIGURATION=Debug     build configuration
  TFM=net10.0             target framework
EOF
}

if [[ $# -eq 0 ]]; then
  usage
  exit 2
fi

if [[ ! -f "$HARNESS_BIN/FSharpLayoutCompiler.dll" || "${FSHARP_REBUILD_HARNESS:-0}" == "1" ]]; then
  dotnet build "$HARNESS_PROJ" --no-restore --no-dependencies
fi

copy_if_present() {
  local src_dir="$1"
  local name="$2"
  for ext in dll pdb deps.json runtimeconfig.json xml; do
    if [[ -f "$src_dir/$name.$ext" ]]; then
      cp "$src_dir/$name.$ext" "$HARNESS_BIN/"
    fi
  done
}

if [[ "${FSHARP_FAST_SKIP_BUILD:-0}" != "1" ]]; then
  if [[ "${FSHARP_FAST_BUILD_JS:-1}" == "1" ]]; then
    dotnet build "$ROOT/js/Js.fsproj" --no-restore
    copy_if_present "$JS_BIN" Asm
    copy_if_present "$JS_BIN" Compiler
    copy_if_present "$JS_BIN" Js
    copy_if_present "$JS_BIN" Unicode
  else
    dotnet build "$ROOT/compiler/Compiler.fsproj" --no-restore
    copy_if_present "$COMPILER_BIN" Asm
    copy_if_present "$COMPILER_BIN" Compiler
  fi
fi

export JS_SNAPSHOT_ALLOW_STALE="${JS_SNAPSHOT_ALLOW_STALE:-1}"
export JS_FSHARP_FAST_ITERATION="${JS_FSHARP_FAST_ITERATION:-1}"

exec dotnet "$HARNESS_BIN/FSharpLayoutCompiler.dll" "$@"
