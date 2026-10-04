#!/usr/bin/env bash
#
# THE (INTEGER TYPE x CONTAINER) TABLE.
#
# src/FSharpReprBench.fs has one function per (integer type, container): `cell<Container><Type>`.
# This script runs every one of them on .NET (the oracle) and through the typed front-end and
# prints a container-by-type matrix:
#
#     ok        the compiled checksum equals .NET
#     WRONG     the compiled leg returned a different number (a silent miscompile)
#     refused   the compiled leg failed loudly (no checksum)
#
# The sweep (sweep.sh, group `repr`) gates one row per container; this is the breakdown.
#
# usage: repr-table.sh [--iters N] [--cells Regex] [--out results.tsv]
#
set -uo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
DLL="$SCRIPT_DIR/FSharpLayoutCompiler/bin/Debug/net10.0/FSharpLayoutCompiler.dll"
SRC="experiments/fcs-renderer/src/FSharpReprBench.fs"
ITERS=77; FILTER='.'; OUT=""
while [[ $# -gt 0 ]]; do
    case "$1" in
        --iters) ITERS="$2"; shift 2 ;;
        --cells) FILTER="$2"; shift 2 ;;
        --out)   OUT="$2"; shift 2 ;;
        *) printf 'repr-table: unknown argument %s\n' "$1" >&2; exit 2 ;;
    esac
done
cd "$ROOT"
TYPES=(I8 U8 I16 U16 I32 U32 I64 U64)
declare -A ORACLE STATUS
while read -r name sum; do ORACLE["$name"]="$sum"; done < <(
    dotnet "$DLL" --repr-cells-dotnet "$ITERS" 2>&1 | sed -n 's/^repr-cell name=\([A-Za-z0-9]*\) checksum=\(-\{0,1\}[0-9]*\)$/\1 \2/p')
[[ ${#ORACLE[@]} -gt 0 ]] || { echo "repr-table: the .NET leg produced no cells" >&2; exit 2; }
containers=()
while read -r c; do containers+=("$c"); done < <(
    printf '%s\n' "${!ORACLE[@]}" | sed -n 's/^cell\(.*\)I32$/\1/p' | sort)
n_wrong=0; n_refused=0; n_ok=0
[[ -n "$OUT" ]] && : > "$OUT"
# The compiled leg, all cells in one process (one type-check). A crash ends that process; any
# cell it did not report is then run on its own, so one bad cell cannot hide the others.
declare -A GOT WHY
remaining=()
for c in "${containers[@]}"; do for t in "${TYPES[@]}"; do
    [[ "cell$c$t" =~ $FILTER ]] && remaining+=("cell$c$t")
done; done
while [[ ${#remaining[@]} -gt 0 ]]; do
    pattern="^($(IFS='|'; printf '%s' "${remaining[*]}"))\$"
    started=""
    while IFS= read -r line; do
        name="$(sed -n 's/^repr-cell[-a-z]* name=\([A-Za-z0-9]*\).*/\1/p' <<< "$line")"
        [[ -z "$name" ]] && continue
        if [[ "$line" == repr-cell-start* ]]; then started="$name"
        elif [[ "$line" == *" checksum="* ]]; then GOT["$name"]="${line##* checksum=}"; started=""
        else GOT["$name"]=""; WHY["$name"]="${line#* refused=}"; started=""; fi
    done < <(env -u JS_FSHARP_TYPED_FRONTEND timeout 3000 dotnet "$DLL" --repr-cells-compiled "$ITERS" "$pattern" "$SRC" 2>/dev/null | grep -a '^repr-cell')
    # A cell that was started and never reported took the process down with it.
    if [[ -n "$started" ]]; then GOT["$started"]=""; WHY["$started"]="crashed the process (no checksum)"; fi
    next=()
    for name in "${remaining[@]}"; do [[ -z "${GOT[$name]+x}" ]] && next+=("$name"); done
    # No progress at all (the process died before its first cell): leave the rest to the
    # one-process-per-cell path below.
    [[ ${#next[@]} -eq ${#remaining[@]} ]] && break
    remaining=("${next[@]+"${next[@]}"}")
done
for c in "${containers[@]}"; do
    for t in "${TYPES[@]}"; do
        name="cell$c$t"
        [[ "$name" =~ $FILTER ]] || continue
        if [[ -z "${GOT[$name]+x}" ]]; then
            out="$(env -u JS_FSHARP_TYPED_FRONTEND timeout 300 dotnet "$DLL" --benchmark-fsharp-layout-entry-many "$name" "$ITERS" "$SRC" 2>&1)"
            GOT["$name"]="$(printf '%s' "$out" | sed -n 's/.*checksum=\([-0-9][0-9]*\).*/\1/p' | tail -n 1)"
            WHY["$name"]="$(printf '%s' "$out" | grep -aoE "typed-lower: [^\`]{0,200}|FSharpLayoutCompiler failed: [^\`]{0,200}|ClosureConvert[^\`]{0,160}|System\.[A-Za-z.]*Exception[^\n]{0,120}" | tail -n 1)"
            [[ -z "${GOT[$name]}" && -z "${WHY[$name]}" ]] && WHY["$name"]="crashed (no output)"
        fi
        got="${GOT[$name]}"
        if [[ -z "$got" ]]; then
            STATUS["$name"]="refused"; n_refused=$((n_refused + 1))
            why="$(printf '%s' "${WHY[$name]:-}" | sed -E 's#/[^ ]*/([^/ ]+\([0-9]+,[0-9]+\))#\1#g' | cut -c1-220)"
        elif [[ "$got" == "${ORACLE[$name]}" ]]; then
            STATUS["$name"]="ok"; n_ok=$((n_ok + 1)); why=""
        else
            STATUS["$name"]="WRONG"; n_wrong=$((n_wrong + 1)); why="dotnet=${ORACLE[$name]} typed=$got"
        fi
        [[ -n "$OUT" ]] && printf '%s\t%s\t%s\t%s\n' "$c" "$t" "${STATUS[$name]}" "$why" >> "$OUT"
    done
done
printf '%-13s' 'CONTAINER'; for t in "${TYPES[@]}"; do printf '%-9s' "$t"; done; printf '\n'
for c in "${containers[@]}"; do
    line="$(printf '%-13s' "$c")"; any=0
    for t in "${TYPES[@]}"; do
        s="${STATUS[cell$c$t]:-}"; [[ -n "$s" ]] && any=1
        line+="$(printf '%-9s' "${s:--}")"
    done
    [[ $any -eq 1 ]] && printf '%s\n' "$line"
done
printf 'cells: ok=%d WRONG=%d refused=%d\n' "$n_ok" "$n_wrong" "$n_refused"
[[ $n_wrong -eq 0 ]]
