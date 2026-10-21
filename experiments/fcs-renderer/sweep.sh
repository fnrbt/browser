#!/usr/bin/env bash
#
# THE SWEEP: the three-way correctness gate for the FCS front-ends.
#
#   .NET managed  (ground truth)  vs  legacy-compiled  vs  typed-compiled
#
# Every row is run on all three legs and their checksums compared. The recipe for a row -
# managed selector, F# entry point, iteration count, and THE EXACT SOURCE LIST - lives in
# sweep-rows.tsv next to this script. It used to live nowhere: two agents in a row had to guess
# the source lists, both guessed wrong, and one concluded the typed leg was "broken" when it had
# simply been handed the wrong sources. Hence this file.
#
# THE INVARIANT THIS GATE ENFORCES:
#
#   A row may FAIL LOUDLY. A row may NOT compute a WRONG NUMBER.
#
# The typed front-end is incomplete, so it still refuses some rows outright - that is acceptable
# and is reported as FAIL. What is never acceptable is a leg that returns a checksum which
# differs from .NET: that is a silent miscompile. Any WRONG row exits non-zero.
#
# The legacy front-end is complete and must stay that way: a legacy FAIL is also an error.
# (Two explicit, printed lists qualify that: BASELINE_LEGACY_FAIL, rows legacy has always refused,
# and KNOWN_LEGACY_WRONG, rows on which legacy is a confirmed miscompile. Neither applies to the
# typed leg.)
#
# WHICH FRONT-END IS WHICH (plan step T8, stage 1): the typed front-end is the DEFAULT. The typed
# leg therefore runs with JS_FSHARP_TYPED_FRONTEND *unset* - it gates what a plain invocation
# does - and the legacy leg runs with the explicit opt-out JS_FSHARP_TYPED_FRONTEND=0.
#
# usage:
#   sweep.sh                     # all rows, three legs
#   sweep.sh --row <selector>    # one row
#   sweep.sh --group <name>      # one source group (setctor | boxmodel | textlayout | constructs | repr | exact | libops)
#   sweep.sh --legs managed,legacy      # skip the typed leg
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
        repr)
            # Self-contained: FSharpReprBench.fs opens System and System.Collections.Generic.
            # Every integer type x every container, with boundary values (one row per container;
            # repr-table.sh breaks a row down by type).
            echo "experiments/fcs-renderer/src/FSharpReprBench.fs"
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
    for pair in setctor:FSharpSetConstructorBench constructs:FSharpTypedConstructsBench repr:FSharpReprBench exact:FSharpExactBench libops:FSharpLibraryOpsBench; do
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
LEGS="managed,legacy,typed"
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

# Rows the LEGACY (complete) front-end already refuses on the committed baseline
# (e225749d + MSBuild reference resolution). These are pre-existing LOUD failures - legacy
# genuinely cannot do Environment/Regex/etc. - NOT regressions. A legacy failure on any row
# NOT in this set is a regression and trips the gate. Re-derive by running the sweep and
# reading the "LEGACY leg failed" section.
BASELINE_LEGACY_FAIL="
environment-default
empty-mini-layered-two-cons-pattern
option-isnone-qualified-tuple
regex-replace
function-arg-root-preservation
function-arg-record-field-after-helper
function-arg-escaped-local-direct-call
textlayout
textlayout-segments0-count
try-with-message-rethrow
try-finally
class-cursor
lazy-once
collection-init
top-level-init-order
box-scalars
compare-structural
eq-list-ops
exception-values
gc-integer-slots
map-structural
mutable-fields
repr-class
repr-generic
repr-lazy
repr-listeq
repr-mapkey
repr-maporder
repr-nested
repr-option
repr-record
repr-set
repr-setorder
repr-sort
repr-toplevel
set-structural
sort-structural
very-wide-record
wide-record
string-of-chars
string-case
ops-strings
ops-parse-convert
ops-list
ops-array
ops-set-map
ops-option
ops-scalar
ops-float
ops-shadow
"
# After `textlayout-segments0-count`, six `constructs` rows (2026-10-04): the legacy front-end
# has no lowering for `ex.Message`, try/finally, a property setter, a mutable captured by a
# `lazy` thunk, List.init, or a module-level value initialised through a function that reads
# another one. Loud refusals.
# The rest are `repr` / `exact` rows (2026-10-04, integer representation and F# value
# semantics): the legacy front-end refuses them loudly - classes, Set / Map operations,
# structural comparison, `ref`, exception declarations, 40-field records. These rows gate the
# TYPED front-end; the legacy one is not being extended.
# `string-of-chars` and `string-case` (2026-10-04, added with the one-call String(char[]) builtin
# and the ToLower / ToUpper fast paths): the legacy front-end refuses both rows ("HighLang
# semantic validation failed"). It never passed them - they are new.
# The `ops-*` rows (group libops, 2026-10-21) gate the typed front-end on the library operations the
# retired legacy check suites named; the legacy front-end refuses nine of the ten (Array.rev,
# AddressOf, Array2D.length2, List.fold as a value, unbox, a user union with a case `None`, ...).
is_baseline_legacy_fail() { [[ $'\n'"$BASELINE_LEGACY_FAIL"$'\n' == *$'\n'"$1"$'\n'* ]]; }

# Rows on which the LEGACY front-end is known to compute a WRONG NUMBER. This is not a tolerance:
# it is a list of confirmed legacy miscompiles, printed on every run, on rows that exist to gate
# the TYPED front-end. The typed leg is still held to the .NET checksum on these rows, and a
# legacy wrong answer on any row NOT listed here still fails the gate.
#
#   repr-* / eq-* / capture-scalars / dict-structural / hash-structural / printf-format: the
#   representation and value-semantics defects the typed front-end was fixed for on 2026-10-04,
#   which the legacy front-end still has - signed integers kept to 29 bits in record / union
#   fields, int64 cut to 32 bits in tuple / list / option / array slots and closure captures,
#   8- and 16-bit arithmetic that does not wrap, unions compared by tag and records by
#   reference, sprintf with one conversion at most. experiments/fcs-renderer/repr-table.sh shows
#   the same cells per integer type.
#
#   array-bounds: the legacy front-end has no array bounds check - an index out of range reads a
#   sentinel (and a write stores past the array) instead of throwing IndexOutOfRangeException.
#
#   try-with-*: the legacy front-end lowers `failwith` to the constant 0 without throwing
#   (Program.fs FSharpCoreFailWith), so a `try .. with` around it never runs its handler and the
#   body carries on with 0. The typed front-end throws. Legacy is not being fixed - it is being
#   deleted (plan step T8) - and these rows are the evidence for why.
KNOWN_LEGACY_WRONG="
try-with-failwith
try-with-float-state
try-with-unwind
capture-scalars
dict-structural
eq-collections
eq-record
eq-union
hash-structural
printf-format
repr-arith
repr-array
repr-bits
repr-closure
repr-dictkey
repr-dictval
repr-hash
repr-hashset
repr-list
repr-mapval
repr-refcell
repr-resizearray
repr-result
repr-stack
repr-tofloat
repr-tostring
repr-trywith
repr-tuple
repr-union
repr-voption
array-bounds
"
is_known_legacy_wrong() { [[ $'\n'"$KNOWN_LEGACY_WRONG"$'\n' == *$'\n'"$1"$'\n'* ]]; }

printf '%-52s %-12s %-14s %-14s\n' 'ROW' 'MANAGED' 'LEGACY' 'TYPED'
printf '%.0s-' {1..96}; printf '\n'

n_green=0; n_typed_fail=0; n_legacy_baseline=0; n_legacy_regress=0; n_wrong=0; n_total=0; n_legacy_wrong_known=0
declare -a WRONG_ROWS=() LEGACY_REGRESS_ROWS=() TYPED_FAIL_ROWS=() LEGACY_WRONG_KNOWN_ROWS=()

while IFS=$'\t' read -r selector entry iters group; do
    [[ -z "${selector:-}" || "$selector" == \#* ]] && continue
    [[ -n "$FILTER_ROW" && "$selector" != "$FILTER_ROW" ]] && continue
    [[ -n "$FILTER_GROUP" && "$group" != "$FILTER_GROUP" ]] && continue
    [[ -n "$ITERS_OVERRIDE" ]] && iters="$ITERS_OVERRIDE"

    read -r -a SOURCES <<< "$(sources_for_group "$group")"
    n_total=$((n_total + 1))

    MANAGED="-"; LEGACY="-"; TYPED="-"

    if want_leg managed; then
        MANAGED="$(timeout "$TIMEOUT_MANAGED" dotnet "$DLL" --benchmark-dotnet-layout "$selector" "$iters" 2>&1 | csum)"
        [[ -z "$MANAGED" ]] && MANAGED="FAIL"
    fi

    if want_leg legacy; then
        OUT="$(JS_FSHARP_TYPED_FRONTEND=0 timeout "$TIMEOUT_COMPILED" dotnet "$DLL" \
                 --benchmark-fsharp-layout-entry-many "$entry" "$iters" "${SOURCES[@]}" 2>&1)"
        LEGACY="$(printf '%s' "$OUT" | csum)"
        if [[ -z "$LEGACY" ]]; then
            LEGACY="FAIL"; LEGACY_REASON="$(reason "$OUT")"
        fi
    fi

    if want_leg typed; then
        OUT="$(env -u JS_FSHARP_TYPED_FRONTEND timeout "$TIMEOUT_COMPILED" dotnet "$DLL" \
                 --benchmark-fsharp-layout-entry-many "$entry" "$iters" "${SOURCES[@]}" 2>&1)"
        TYPED="$(printf '%s' "$OUT" | csum)"
        if [[ -z "$TYPED" ]]; then
            TYPED="FAIL"; TYPED_REASON="$(reason "$OUT")"
        fi
    fi

    # Classify. A checksum that differs from managed is a WRONG ANSWER - the one thing this gate
    # exists to forbid (PROBLEM 1: "exit non-zero if ANY row produces a wrong number, as opposed
    # to a loud failure"). A missing checksum is a loud failure: acceptable for the TYPED leg
    # (incomplete by design), and acceptable for the LEGACY leg ONLY if it is a known baseline
    # refusal - a new legacy refusal is a regression.
    row_wrong=0; legacy_wrong_known=0
    if [[ "$MANAGED" != "FAIL" && "$MANAGED" != "-" ]]; then
        if [[ "$LEGACY" != "FAIL" && "$LEGACY" != "-" && "$LEGACY" != "$MANAGED" ]]; then
            if is_known_legacy_wrong "$selector"; then legacy_wrong_known=1; else row_wrong=1; fi
        fi
        [[ "$TYPED"  != "FAIL" && "$TYPED"  != "-" && "$TYPED"  != "$MANAGED" ]] && row_wrong=1
    fi

    if [[ $row_wrong -eq 1 ]]; then
        verdict="WRONG"; n_wrong=$((n_wrong + 1)); WRONG_ROWS+=("$selector: managed=$MANAGED legacy=$LEGACY typed=$TYPED")
    elif [[ $legacy_wrong_known -eq 1 && "$TYPED" == "FAIL" ]]; then
        # Legacy is wrong and typed refuses: nothing on this row is right. Count the refusal.
        verdict="typed-fail"; n_typed_fail=$((n_typed_fail + 1)); TYPED_FAIL_ROWS+=("$selector: ${TYPED_REASON:-}")
        LEGACY_WRONG_KNOWN_ROWS+=("$selector: managed=$MANAGED legacy=$LEGACY")
    elif [[ $legacy_wrong_known -eq 1 ]]; then
        verdict="legacy-WRONG(known)"; n_legacy_wrong_known=$((n_legacy_wrong_known + 1))
        LEGACY_WRONG_KNOWN_ROWS+=("$selector: managed=$MANAGED legacy=$LEGACY typed=$TYPED")
    elif [[ "$LEGACY" == "FAIL" ]] && ! is_baseline_legacy_fail "$selector"; then
        verdict="LEGACY-REGRESSION"; n_legacy_regress=$((n_legacy_regress + 1)); LEGACY_REGRESS_ROWS+=("$selector: ${LEGACY_REASON:-}")
    elif [[ "$LEGACY" == "FAIL" ]]; then
        verdict="legacy-fail(baseline)"; n_legacy_baseline=$((n_legacy_baseline + 1))
    elif [[ "$TYPED" == "FAIL" ]]; then
        verdict="typed-fail"; n_typed_fail=$((n_typed_fail + 1)); TYPED_FAIL_ROWS+=("$selector: ${TYPED_REASON:-}")
    else
        verdict="green"; n_green=$((n_green + 1))
    fi

    printf '%-52s %-12s %-14s %-14s %s\n' "$selector" "$MANAGED" "$LEGACY" "$TYPED" "$verdict"
done < "$ROWS"

printf '%.0s-' {1..96}; printf '\n'
printf 'rows=%d  green=%d  typed-FAIL=%d  legacy-fail(baseline)=%d  legacy-WRONG(known)=%d  legacy-REGRESSION=%d  WRONG=%d\n' \
    "$n_total" "$n_green" "$n_typed_fail" "$n_legacy_baseline" "$n_legacy_wrong_known" "$n_legacy_regress" "$n_wrong"

if [[ ${#LEGACY_WRONG_KNOWN_ROWS[@]} -gt 0 ]]; then
    printf '\nLEGACY front-end computes a WRONG NUMBER (known legacy miscompiles - see KNOWN_LEGACY_WRONG):\n'
    printf '  %s\n' "${LEGACY_WRONG_KNOWN_ROWS[@]}"
fi

if [[ ${#TYPED_FAIL_ROWS[@]} -gt 0 ]]; then
    printf '\ntyped leg refuses (loud, acceptable - the front-end is incomplete):\n'
    printf '  %s\n' "${TYPED_FAIL_ROWS[@]}"
fi
if [[ ${#LEGACY_REGRESS_ROWS[@]} -gt 0 ]]; then
    printf '\nLEGACY REGRESSION (a row not in the baseline set now refuses - NOT acceptable):\n'
    printf '  %s\n' "${LEGACY_REGRESS_ROWS[@]}"
fi
if [[ ${#WRONG_ROWS[@]} -gt 0 ]]; then
    printf '\nWRONG ANSWERS (a leg returned a checksum that differs from .NET):\n'
    printf '  %s\n' "${WRONG_ROWS[@]}"
fi

# The gate: WRONG answers, or a legacy REGRESSION, fail the build. Loud typed refusals and the
# known baseline legacy refusals do not.
if [[ $n_wrong -gt 0 || $n_legacy_regress -gt 0 ]]; then
    printf '\nsweep: FAILED (%d wrong, %d legacy regressions).\n' "$n_wrong" "$n_legacy_regress"
    exit 1
fi
printf '\nsweep: zero wrong answers.\n'
exit 0
