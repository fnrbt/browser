#!/usr/bin/env bash
#
# THE SWEEP: the correctness gate for the FCS front-end.
#
#   .NET managed  (ground truth)  vs  typed-compiled
#
# Every row is run on both legs and their checksums compared. The recipe for a row - managed
# selector, F# entry point, iteration count, and THE EXACT SOURCE LIST - lives in sweep-rows.tsv
# next to this script.
#
# THE INVARIANT THIS GATE ENFORCES:
#
#   A row may FAIL LOUDLY. A row may NOT compute a WRONG NUMBER.
#
# A compiled leg that returns a checksum which differs from .NET is a silent miscompile: any WRONG
# row exits non-zero. A row the typed front-end refuses is reported as typed-FAIL.
#
# Rows run one after the other: at most one compile or run at a time. Run the script through
# tools/heavy.sh.
#
# A fifth column `stress` in sweep-rows.tsv also runs that row's typed leg under
# JS_GC_STRESS=65536 JS_GC_POISON=1 (counted as a row of its own, `<row> [gc-stress]`).
#
# usage:
#   sweep.sh                     # all rows, both legs
#   sweep.sh --row <selector>    # one row
#   sweep.sh --group <name>      # one source group (setctor | boxmodel | textlayout | constructs | repr | shared-object | exact | libops | render | collections | unicode)
#   sweep.sh --legs managed      # skip the typed leg
#   sweep.sh --iters <n>         # override the per-row iteration count
#   sweep.sh --verify-table      # check sweep-rows.tsv still matches Program.fs, then exit
#
set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
DLL="$SCRIPT_DIR/FSharpLayoutCompiler/bin/Debug/net10.0/FSharpLayoutCompiler.dll"
ROWS="$SCRIPT_DIR/sweep-rows.tsv"
PROGRAM_FS="$SCRIPT_DIR/FSharpLayoutCompiler/Program.fs"

TIMEOUT_MANAGED="${TIMEOUT_MANAGED:-300}"
TIMEOUT_COMPILED="${TIMEOUT_COMPILED:-900}"

# ---------------------------------------------------------------------------
# SOURCE GROUPS - the part that was missing from the tree.
# Paths are relative to the repo root ($ROOT), exactly as the harness takes them.
# ---------------------------------------------------------------------------
sources_for_group() {
    case "$1" in
        setctor)
            # Self-contained: FSharpSetConstructorBench.fs opens nothing but System.
            echo "experiments/fcs-renderer/src/FSharpSetConstructorBench.fs"
            ;;
        boxmodel)
            # The real engine corpus. Engine.fsproj is resolved through MSBuild
            # (ProjectResolve): evaluated <Compile> list + full reference closure.
            echo "engine/Engine.fsproj experiments/fcs-renderer/src/FSharpBoxModelBench.fs"
            ;;
        textlayout)
            # engine/TextLayout.fs line-breaking (layoutSegmentsWithBreak / buildLines) over the
            # real engine corpus, scored by FSharpTextLayoutBench.fs.
            echo "engine/Engine.fsproj experiments/fcs-renderer/src/FSharpTextLayoutBench.fs"
            ;;
        constructs)
            # Self-contained: FSharpTypedConstructsBench.fs opens nothing but System. The
            # constructs the typed front-end gained for plan step T8 (try/with, try/finally,
            # classes, lazy, Array.init, layered module-level values).
            echo "experiments/fcs-renderer/src/FSharpTypedConstructsBench.fs"
            ;;
        shared-object)
            echo "engine/SharedJsObject.fs experiments/fcs-renderer/src/FSharpSharedObjectBench.fs"
            ;;
        repr)
            # Self-contained: FSharpReprBench.fs opens System and System.Collections.Generic.
            # Every integer type x every container, with boundary values (one row per container;
            # repr-table.sh breaks a row down by type).
            echo "experiments/fcs-renderer/src/FSharpReprBench.fs"
            ;;
        unicode)
            # Self-contained: FSharpUnicodeBench.fs opens System. Every BMP code point through the
            # Char predicates and case mappings, String.ToUpper / ToLower / Trim, ignore-case.
            echo "experiments/fcs-renderer/src/FSharpUnicodeBench.fs"
            ;;
        collections)
            # Self-contained: FSharpCollectionsBench.fs opens System and System.Collections.Generic.
            # The hash tables and balanced trees: enumeration order, exceptions, big tables, GC.
            echo "experiments/fcs-renderer/src/FSharpCollectionsBench.fs"
            ;;
        exact)
            # Self-contained: FSharpExactBench.fs opens System and System.Collections.Generic.
            # Structural equality / comparison / hashing, Set / Map / Dictionary over structural
            # keys, wide aggregates, integers across collections, captures, mutable fields.
            echo "experiments/fcs-renderer/src/FSharpExactBench.fs"
            ;;
        libops)
            # Self-contained: FSharpLibraryOpsBench.fs opens System, System.Text and
            # System.Collections.Generic. The library operations the retired legacy check suites
            # named, run and compared with .NET, plus their shadowing fixtures as behaviour.
            echo "experiments/fcs-renderer/src/FSharpLibraryOpsBench.fs"
            ;;
        render)
            # The rendering fixes: real engine corpus, one row per fix, FSharpRenderFixesBench.fs.
            echo "engine/Engine.fsproj experiments/fcs-renderer/src/FSharpFontFixture.fs experiments/fcs-renderer/src/FSharpRenderFixesBench.fs"
            ;;
        *)
            printf 'sweep: unknown source group %s\n' "$1" >&2
            exit 2
            ;;
    esac
}

# ---------------------------------------------------------------------------
# Anti-drift: sweep-rows.tsv must still agree with Program.fs's dispatch table.
# A row table that silently rots is how we got here.
# ---------------------------------------------------------------------------
verify_table() {
    local group module derived expected status=0
    for pair in setctor:FSharpSetConstructorBench constructs:FSharpTypedConstructsBench repr:FSharpReprBench exact:FSharpExactBench libops:FSharpLibraryOpsBench collections:FSharpCollectionsBench unicode:FSharpUnicodeBench; do
        group="${pair%%:*}"; module="${pair##*:}"
        derived="$(paste -d'	' \
            <(grep -oP '^\s*\| "\K[a-z0-9-]+(?=" -> Browser\.'"$module"'\.)' "$PROGRAM_FS") \
            <(grep -oP '^\s*\| "[a-z0-9-]+" -> Browser\.'"$module"'\.\K[A-Za-z0-9]+' "$PROGRAM_FS"))"
        expected="$(grep -v '^#' "$ROWS" | awk -F'\t' -v g="$group" '$4==g {print $1"\t"$2}')"
        if [[ "$derived" != "$expected" ]]; then
            printf 'sweep: sweep-rows.tsv (%s) is out of sync with Program.fs.\n' "$group" >&2
            diff <(printf '%s\n' "$expected") <(printf '%s\n' "$derived") >&2
            status=1
        else
            printf 'sweep: row table matches Program.fs (%d %s rows)\n' "$(printf '%s\n' "$derived" | wc -l)" "$group"
        fi
    done
    return $status
}

FILTER_ROW=""
FILTER_GROUP=""
LEGS="managed,typed"
ITERS_OVERRIDE=""

while [[ $# -gt 0 ]]; do
    case "$1" in
        --row)   FILTER_ROW="$2"; shift 2 ;;
        --group) FILTER_GROUP="$2"; shift 2 ;;
        --legs)  LEGS="$2"; shift 2 ;;
        --iters) ITERS_OVERRIDE="$2"; shift 2 ;;
        --verify-table) verify_table; exit $? ;;
        *) printf 'sweep: unknown argument %s\n' "$1" >&2; exit 2 ;;
    esac
done

[[ -f "$DLL" ]] || { printf 'sweep: missing %s - build FSharpLayoutCompiler first\n' "$DLL" >&2; exit 2; }

verify_table || exit 1

cd "$ROOT"

want_leg() { [[ ",$LEGS," == *",$1,"* ]]; }

csum() { sed -n 's/.*checksum=\([-0-9][0-9]*\).*/\1/p' | tail -n 1; }

# A leg that produced no checksum failed loudly. Summarise WHY, in one line. The compiler
# reports its own refusals as `FSharpLayoutCompiler failed: <what> at file(line,col)`; a
# ClosureConvert/validation invariant and a raw .NET exception are the other shapes.
reason() {
    printf '%s' "$1" \
        | grep -aoiE "FSharpLayoutCompiler failed: [^\`]{0,240}|typed-lower: [^\`]{0,240}|typed-frontend: [^\`]{0,240}|ClosureConvert[^\`]{0,160}|[0-9]+ type error\(s\)|System\.[A-Za-z.]*Exception[^:]{0,80}" \
        | tail -n 1 | sed -E 's#/[^ ]*/([^/ ]+\([0-9]+,[0-9]+\))#\1#g; s#^FSharpLayoutCompiler failed: ##' | cut -c1-110
}

printf '%-52s %-14s %-14s\n' 'ROW' 'MANAGED' 'TYPED'
printf '%.0s-' {1..84}; printf '\n'

n_green=0; n_typed_fail=0; n_wrong=0; n_total=0
declare -a WRONG_ROWS=() TYPED_FAIL_ROWS=()

while IFS=$'\t' read -r selector entry iters group flags; do
    [[ -z "${selector:-}" || "$selector" == \#* ]] && continue
    [[ -n "$FILTER_ROW" && "$selector" != "$FILTER_ROW" ]] && continue
    [[ -n "$FILTER_GROUP" && "$group" != "$FILTER_GROUP" ]] && continue
    [[ -n "$ITERS_OVERRIDE" ]] && iters="$ITERS_OVERRIDE"

    read -r -a SOURCES <<< "$(sources_for_group "$group")"
    n_total=$((n_total + 1))

    MANAGED="-"; TYPED="-"; TYPED_REASON=""

    if want_leg managed; then
        MANAGED="$(timeout "$TIMEOUT_MANAGED" dotnet "$DLL" --benchmark-dotnet-layout "$selector" "$iters" 2>&1 | csum)"
        [[ -z "$MANAGED" ]] && MANAGED="FAIL"
    fi

    if want_leg typed; then
        OUT="$(timeout "$TIMEOUT_COMPILED" dotnet "$DLL" \
                 --benchmark-fsharp-layout-entry-many "$entry" "$iters" "${SOURCES[@]}" 2>&1)"
        TYPED="$(printf '%s' "$OUT" | csum)"
        if [[ -z "$TYPED" ]]; then
            TYPED="FAIL"; TYPED_REASON="$(reason "$OUT")"
        fi
    fi

    # A refusal is counted whatever the other leg did: an earlier version of this script counted a
    # typed refusal only when the (now deleted) legacy leg had passed, which hid two rows.
    if [[ "$MANAGED" == "FAIL" || "$TYPED" == "FAIL" ]]; then
        verdict="typed-fail"; n_typed_fail=$((n_typed_fail + 1))
        TYPED_FAIL_ROWS+=("$selector: managed=$MANAGED ${TYPED_REASON:-}")
    elif [[ "$MANAGED" != "-" && "$TYPED" != "-" && "$TYPED" != "$MANAGED" ]]; then
        verdict="WRONG"; n_wrong=$((n_wrong + 1)); WRONG_ROWS+=("$selector: managed=$MANAGED typed=$TYPED")
    else
        verdict="green"; n_green=$((n_green + 1))
    fi

    printf '%-52s %-14s %-14s %s\n' "$selector" "$MANAGED" "$TYPED" "$verdict"

    # A row whose fifth column is `stress` runs the typed leg a second time with a collection
    # every 64 KB of allocation and the evacuated space poisoned: what it guards went wrong only
    # when objects moved, and an ordinary run allocates too little to collect at the wrong place.
    if [[ "${flags:-}" == *stress* ]] && want_leg typed && [[ "$verdict" == "green" ]]; then
        OUT="$(JS_GC_STRESS=65536 JS_GC_POISON=1 timeout "$TIMEOUT_COMPILED" dotnet "$DLL" \
                 --benchmark-fsharp-layout-entry-many "$entry" "$iters" "${SOURCES[@]}" 2>&1)"
        STRESSED="$(printf '%s' "$OUT" | csum)"
        n_total=$((n_total + 1))
        if [[ -z "$STRESSED" ]]; then
            verdict="typed-fail"; n_typed_fail=$((n_typed_fail + 1)); STRESSED="FAIL"
            TYPED_FAIL_ROWS+=("$selector [gc-stress]: $(reason "$OUT")")
        elif [[ "$STRESSED" != "$MANAGED" ]]; then
            verdict="WRONG"; n_wrong=$((n_wrong + 1)); WRONG_ROWS+=("$selector [gc-stress]: managed=$MANAGED typed=$STRESSED")
        else
            verdict="green"; n_green=$((n_green + 1))
        fi
        printf '%-52s %-14s %-14s %s\n' "$selector [gc-stress]" "$MANAGED" "$STRESSED" "$verdict"
    fi
done < "$ROWS"

printf '%.0s-' {1..84}; printf '\n'
printf 'rows=%d  green=%d  typed-FAIL=%d  WRONG=%d\n' "$n_total" "$n_green" "$n_typed_fail" "$n_wrong"

if [[ ${#TYPED_FAIL_ROWS[@]} -gt 0 ]]; then
    printf '\ntyped leg refuses (loud):\n'
    printf '  %s\n' "${TYPED_FAIL_ROWS[@]}"
fi
if [[ ${#WRONG_ROWS[@]} -gt 0 ]]; then
    printf '\nWRONG ANSWERS (the typed leg returned a checksum that differs from .NET):\n'
    printf '  %s\n' "${WRONG_ROWS[@]}"
fi

# The gate: a WRONG answer fails the run. A loud refusal is reported and counted, and does not.
if [[ $n_wrong -gt 0 ]]; then
    printf '\nsweep: FAILED (%d wrong).\n' "$n_wrong"
    exit 1
fi
printf '\nsweep: zero wrong answers.\n'
exit 0
