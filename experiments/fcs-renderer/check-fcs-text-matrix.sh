#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
COMPILER_PROJECT="experiments/fcs-renderer/FcsLayoutCompiler/FcsLayoutCompiler.fsproj"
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

dotnet build "$COMPILER_PROJECT" --no-restore >/dev/null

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

run_row() {
    local label="$1"
    local managed_selector="$2"
    local fcs_entry="$3"
    local iterations="$4"
    shift 4
    local sources=("$@")

    printf '[text-matrix] %s\n' "$label"

    local managed_checksum
    managed_checksum="$(
        run_and_checksum "$label managed" \
            dotnet run --no-build --project "$COMPILER_PROJECT" -- \
                --benchmark-dotnet-layout "$managed_selector" "$iterations"
    )"

    local fcs_checksum
    fcs_checksum="$(
        run_and_checksum "$label fcs" \
            dotnet run --no-build --project "$COMPILER_PROJECT" -- \
                --benchmark-fcs-layout-entry-many "$fcs_entry" "$iterations" "${sources[@]}"
    )"

    printf '  managed=%s fcs=%s\n' "$managed_checksum" "$fcs_checksum"

    if [[ "$managed_checksum" != "$fcs_checksum" ]]; then
        printf 'text-matrix: %s checksum mismatch\n' "$label" >&2
        return 1
    fi
}

TEXT_ENGINE_SOURCES=(
    ../text/engine/Text.Engine.fsproj
    experiments/fcs-renderer/src/FcsTextEngineBench.fs
)

SHAPER_PUBLIC_SOURCES=(
    ../text/shaper/Shaper.fsproj
    experiments/fcs-renderer/src/FcsTextEngineBench.fs
)

SHAPER_CORE_SOURCES=(
    ../text/shaper/Shaper.Core.fsproj
    experiments/fcs-renderer/src/FcsShaperLooseBench.fs
)

OPENTYPE_CORE_SOURCES=(
    ../text/opentype/OpenType.Core.fsproj
    experiments/fcs-renderer/src/FcsOpenTypeCoreBench.fs
)

OPENTYPE_FULL_SOURCES=(
    ../text/opentype/OpenType.Core.fsproj
    experiments/fcs-renderer/src/FcsOpenTypeCoreBench.fs
    experiments/fcs-renderer/src/FcsOpenTypeCharStringBench.fs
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

printf '[text-matrix] ok\n'
