#!/usr/bin/env bash
# Pause matrix (docs/GC-RENDERING-MEASUREMENT.md, questions 2 and 4). The two-space copier rows
# (copier-*) are history: the collector is generational now, and they measure it with the default nursery. Run through tools/heavy.sh,
# after a build of experiments/fcs-renderer/FSharpLayoutCompiler. Strictly sequential.
#   run-matrix.sh <outdir> [runs]
set -u
OUT=$1; RUNS=${2:-5}
cd "$(dirname "$0")/../.."
mkdir -p "$OUT"
DLL=experiments/fcs-renderer/FSharpLayoutCompiler/bin/Debug/net10.0/FSharpLayoutCompiler.dll
SRC=experiments/gc-measure/FSharpGcGraphBench.fs
bench() { # label nursery-KB (empty: default) n stress heap
  local label=$1 young=$2 n=$3 stress=$4 heap=$5 run log
  for run in $(seq 1 "$RUNS"); do
    log=$OUT/$label.$run
    JS_HEAP_SIZE_MB=$heap JS_GC_STRESS=$stress JS_GC_PAUSE_LOG=$log.tsv env ${young:+JS_GC_NURSERY_KB=$young} \
      timeout 900 dotnet "$DLL" --benchmark-fsharp-layout-entry-many gcGraphBench "$n" "$SRC" > "$log.log" 2>&1
    echo "$label run $run exit=$? $(grep -ao 'elapsedMs=[0-9.]*\|checksum=[0-9-]*' "$log.log" | tr '\n' ' ') $(date +%T)"
  done
}
# n = text * 1000000 + sizes * 1000 + frames. Five steps, 10 / 50 / 100 / 200 / 500 MB.
M16=16777216
export JS_SNAPSHOT_AUTO=${JS_SNAPSHOT_AUTO:-0}
case "${MATRIX:-all}" in all|copier)
bench copier-text1 "" 1005010 $M16 1400
bench copier-text0 "" 5010 $M16 1400
bench copier-text8 "" 8005010 $M16 1400
;; esac
case "${MATRIX:-all}" in all|interval)
bench copier-int64 "" 1005020 $((M16 * 4)) 1400
;; esac
case "${MATRIX:-all}" in all|gen)
bench gen-young16 16384 1005020 0 1400
bench gen-young4 4096 1005020 0 1400
bench gen-young64 65536 1005020 0 1400
;; esac
