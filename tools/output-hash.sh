#!/usr/bin/env bash
# Hashes of everything the compiler emits, to prove a mechanical commit changed no output.
#
#   tools/heavy.sh -t 1800 -m 8 tools/output-hash.sh <outdir>     build first; writes <outdir>/{runtime,hl,fcs}.hashes
#   tools/output-hash.sh --compare <dirA> <dirB>                  exit 0 when every leg is identical
#
#   runtime  cold start: the runtime builtin batch and every compile of the start-up sequence
#   hl       all conformance cases on the HL tier: JS through the whole pipeline
#   fcs      typed-front-end compiles: one self-contained row, the repr group's first row, the engine text layout row
#
# Hashes come from the compiler's own [builtin-compile] / [compile-ir] lines, in compile order. Addresses are part of
# the code, so the runs are made with ASLR off (setarch -R). A difference in the COUNT or ORDER of
# lines is a difference too. Run this after a build, with no source edit in between (the runtime image is compiled cold).
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

if [[ "${1:-}" == "--compare" ]]; then
    status=0
    for leg in runtime hl fcs; do
        a="$2/$leg.hashes"; b="$3/$leg.hashes"
        if cmp -s "$a" "$b"; then
            printf '%-8s identical (%d hashes, sha %s)\n' "$leg" "$(wc -l < "$a")" "$(sha256sum < "$a" | cut -c1-12)"
        else
            printf '%-8s DIFFERENT: %s lines differ (%d vs %d hashes)\n' "$leg" \
                "$(diff "$a" "$b" | grep -c '^[<>]')" "$(wc -l < "$a")" "$(wc -l < "$b")"
            status=1
        fi
    done
    exit $status
fi

OUT="$1"; mkdir -p "$OUT"
APP=app/bin/Debug/net10.0/App.dll
FCS=experiments/fcs-renderer/FSharpLayoutCompiler/bin/Debug/net10.0/FSharpLayoutCompiler.dll
S=experiments/fcs-renderer/src
run() { setarch x86_64 -R env JS_SNAPSHOT_AUTO=0 JS_BUILTIN_COMPILE_PROFILE=1 JS_COMPILE_IR_TIMING=1 "$@"; }
hashes() {
    grep -E '\[(builtin-compile|compile-ir|code-hash)\].*(codeHash|hash)=[0-9A-F]+' "$1" |
        sed -E 's/.*code=([0-9]+) labels=([0-9]+).*codeHash=([0-9A-F]+).*/\1 \2 \3/;s/.*bytes=([0-9]+) labels=([0-9]+) hash=([0-9A-F]+).*/\1 \2 \3/'
}

if [[ "${2:-}" != "--fcs-only" ]]; then
    SUSPEND_FILTER=__no_case__ run dotnet "$APP" --suspend-conformance-test > "$OUT/runtime.log" 2>&1
    hashes "$OUT/runtime.log" > "$OUT/runtime.hashes"
    SUSPEND_TIER=hl run dotnet "$APP" --suspend-conformance-test > "$OUT/hl.log" 2>&1
    hashes "$OUT/hl.log" > "$OUT/hl.hashes"
fi
: > "$OUT/fcs.log"
fcs_row() {
    run dotnet "$FCS" --benchmark-fsharp-layout-entry-many "$@" >> "$OUT/fcs.log" 2>&1
}
while IFS=$'\t' read -r entry iters sources; do
    # shellcheck disable=SC2086
    fcs_row "$entry" "$iters" $sources
done < tools/output-hash-rows.tsv
# Only the FCS compiles: the runtime batch in these processes is the runtime leg's, at an address malloc moves. The
# process is multi-threaded, so malloc'd addresses in the code move between runs: the hash has them masked out.
grep -E '\[compile-ir\].*maskedHash=' "$OUT/fcs.log" | sed -E 's/.*code=([0-9]+) labels=([0-9]+).*maskedHash=([0-9A-F]+).*/\1 \2 \3/' > "$OUT/fcs.hashes"
wc -l "$OUT"/*.hashes
