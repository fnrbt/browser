#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
COMPILER_PROJECT="$SCRIPT_DIR/FSharpLayoutCompiler/FSharpLayoutCompiler.fsproj"
CONFIGURATION="${CONFIGURATION:-Debug}"
TFM="${TFM:-net10.0}"
COMPILER_DLL="$SCRIPT_DIR/FSharpLayoutCompiler/bin/$CONFIGURATION/$TFM/FSharpLayoutCompiler.dll"
RUN_FULL=1

case "${1:-}" in
    "")
        ;;
    --quick)
        RUN_FULL=0
        ;;
    --full)
        RUN_FULL=1
        ;;
    *)
        printf 'usage: %s [--quick|--full]\n' "$0" >&2
        exit 2
        ;;
esac

cd "$ROOT"

# FRONT-END: the DEFAULT one (typed). Until 2026-10-04 this script pinned the legacy front-end
# because the typed one refused every row; measured on that day the positions are reversed:
#
#   typed   6 of 11 rows match .NET (unicode-mini, bidi-ucd-sample, shaper-loose-api-probe and
#           the three opentype rows); the four shaper smoke rows and the full-stack smoke are
#           refused loudly (structural equality over `Tag of uint32` - Set<Tag>, `tag = x`).
#   legacy  0 of 11: loud failures and 300 s timeouts. (It used to return 3600 instead of 0 on
#           unicode-mini, and to pass shaper-loose-api-probe by luck: the 815 KB UCD byte[]
#           cannot be allocated, the allocator answered 0, and the probe happened not to read
#           it. The failed allocation is now a thrown error, on both rows.)
#
# Every row is run and reported; the script exits non-zero if any row failed or mismatched, so
# it is expected to exit 1 until the five refused rows are brought up. JS_FSHARP_TYPED_FRONTEND=0
# selects the legacy front-end.

dotnet build "$COMPILER_PROJECT" --no-restore --no-dependencies >/dev/null

if [[ ! -f "$COMPILER_DLL" ]]; then
    printf 'text-matrix: missing harness dll after build: %s\n' "$COMPILER_DLL" >&2
    exit 1
fi

extract_checksum() {
    sed -n 's/.*checksum=\([-0-9][0-9]*\).*/\1/p' | tail -n 1
}

run_and_checksum() {
    local label="$1"
    shift

    local output
    if ! output="$("$@" 2>&1)"; then
        printf '%s\n' "$output"
        printf 'text-matrix: %s failed\n' "$label" >&2
        return 1
    fi

    local checksum
    checksum="$(printf '%s\n' "$output" | extract_checksum)"
    if [[ -z "$checksum" ]]; then
        printf '%s\n' "$output"
        printf 'text-matrix: %s did not print checksum\n' "$label" >&2
        return 1
    fi

    printf '%s\n' "$checksum"
}

run_row_checked() {
    local label="$1"
    local managed_selector="$2"
    local fsharp_entry="$3"
    local iterations="$4"
    shift 4
    local sources=("$@")

    printf '[text-matrix] %s\n' "$label"

    local managed_checksum
    managed_checksum="$(
        run_and_checksum "$label managed" \
            dotnet "$COMPILER_DLL" \
                --benchmark-dotnet-layout "$managed_selector" "$iterations"
    )" || { printf '  managed leg failed\n'; return 1; }

    local fsharp_checksum
    fsharp_checksum="$(
        run_and_checksum "$label fsharp" \
            dotnet "$COMPILER_DLL" \
                --benchmark-fsharp-layout-entry-many "$fsharp_entry" "$iterations" "${sources[@]}"
    )" || { printf '  compiled leg failed: %s\n' "$(printf '%s' "$fsharp_checksum" | grep -aoE 'FSharpLayoutCompiler failed: .{0,200}' | tail -n 1)"; return 1; }

    printf '  managed=%s fsharp=%s\n' "$managed_checksum" "$fsharp_checksum"

    if [[ "$managed_checksum" != "$fsharp_checksum" ]]; then
        printf 'text-matrix: %s checksum mismatch\n' "$label" >&2
        return 1
    fi
}

FAILED_ROWS=()

# One row. A failure is recorded, not fatal: every row is always run.
run_row() {
    if ! run_row_checked "$@"; then
        FAILED_ROWS+=("$1")
    fi
}

TEXT_ENGINE_SOURCES=(
    ../rbt-text/unicode/src/Rbt.Unicode/Rbt.Unicode.Core.fsproj
    ../rbt-text/bidi/Rbt.Bidi.Core.fsproj
    ../rbt-text/shaper/Rbt.Shaper.Core.fsproj
    ../rbt-text/engine/Rbt.Text.Engine.fsproj
    "$SCRIPT_DIR/src/FSharpTextEngineBench.fs"
)

SHAPER_PUBLIC_SOURCES=(
    ../rbt-text/unicode/src/Rbt.Unicode/Rbt.Unicode.fsproj
    ../rbt-text/shaper/Rbt.Shaper.fsproj
    "$SCRIPT_DIR/src/FSharpShaperPublicBench.fs"
)

SHAPER_CORE_SOURCES=(
    ../rbt-text/unicode/src/Rbt.Unicode/Rbt.Unicode.Core.fsproj
    ../rbt-text/shaper/Rbt.Shaper.Core.fsproj
    "$SCRIPT_DIR/src/FSharpShaperLooseBench.fs"
)

OPENTYPE_CORE_SOURCES=(
    ../rbt-text/opentype/Rbt.OpenType.Core.fsproj
    "$SCRIPT_DIR/src/FSharpOpenTypeCoreBench.fs"
)

OPENTYPE_FULL_SOURCES=(
    ../rbt-text/opentype/Rbt.OpenType.Core.fsproj
    "$SCRIPT_DIR/src/FSharpOpenTypeCoreBench.fs"
    "$SCRIPT_DIR/src/FSharpOpenTypeCharStringBench.fs"
)

run_row \
    textengine-unicode-mini-conformance-failures \
    textengine-unicode-mini-conformance-failures \
    textEngineUnicodeMiniConformanceFailuresBench \
    1 \
    "${TEXT_ENGINE_SOURCES[@]}"

run_row \
    textengine-bidi-ucd-sample-conformance-failures \
    textengine-bidi-ucd-sample-conformance-failures \
    textEngineBidiUcdSampleConformanceFailuresBench \
    1 \
    "${TEXT_ENGINE_SOURCES[@]}"

run_row \
    shaper-parse-tiny-truetype-smoke \
    shaper-parse-tiny-truetype-smoke \
    shaperParseTinyTrueTypeSmokeBench \
    1 \
    "${SHAPER_PUBLIC_SOURCES[@]}"

run_row \
    shaper-parse-tiny-truetype-smoke-failure-mask \
    shaper-parse-tiny-truetype-smoke-failure-mask \
    shaperParseTinyTrueTypeSmokeFailureMaskBench \
    1 \
    "${SHAPER_PUBLIC_SOURCES[@]}"

run_row \
    shaper-loose-parse-tiny-truetype-smoke \
    shaper-loose-parse-tiny-truetype-smoke \
    shaperLooseParseTinyTrueTypeSmokeBench \
    1 \
    "${SHAPER_CORE_SOURCES[@]}"

run_row \
    shaper-loose-parse-tiny-truetype-smoke-failures \
    shaper-loose-parse-tiny-truetype-smoke-failures \
    shaperLooseParseTinyTrueTypeSmokeFailuresBench \
    1 \
    "${SHAPER_CORE_SOURCES[@]}"

run_row \
    shaper-loose-api-probe \
    shaper-loose-api-probe \
    shaperLooseApiProbeBench \
    1 \
    "${SHAPER_CORE_SOURCES[@]}"

run_row \
    opentype-full-smoke \
    opentype-full-smoke \
    openTypeFullSmokeBench \
    1 \
    "${OPENTYPE_FULL_SOURCES[@]}"

run_row \
    opentype-font-load-sfnt-core-tiny-truetype \
    opentype-font-load-sfnt-core-tiny-truetype \
    openTypeFontLoadSfntCoreTinyTrueTypeBench \
    1 \
    "${OPENTYPE_CORE_SOURCES[@]}"

run_row \
    opentype-binary-reader \
    opentype-binary-reader \
    openTypeBinaryReaderBench \
    1 \
    "${OPENTYPE_CORE_SOURCES[@]}"

if [[ "$RUN_FULL" -eq 1 ]]; then
    run_row \
        textengine-full-stack-smoke \
        textengine-full-stack-smoke \
        textEngineFullStackSmokeBench \
        1 \
        "${TEXT_ENGINE_SOURCES[@]}"
fi

if [[ ${#FAILED_ROWS[@]} -gt 0 ]]; then
    printf '[text-matrix] %d row(s) failed:\n' "${#FAILED_ROWS[@]}" >&2
    printf '  %s\n' "${FAILED_ROWS[@]}" >&2
    exit 1
fi
printf '[text-matrix] ok\n'
