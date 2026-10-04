#!/usr/bin/env bash
#
# THROUGHPUT TABLE: compiled (typed front-end) vs .NET, per row.
#
# Each row runs RUNS times (default 3) on each leg at an iteration count chosen so that the run
# is at least a second of work on the faster leg; the table prints the median runs/s of each leg,
# the ratio, and whether the checksums agree. A run shorter than MIN_MS (default 1000) is flagged
# `short`: its number is dominated by start-up (module initialisation, first-call costs) and is
# not a throughput. The compiled leg's time is the run of the compiled entry only - lowering and
# compilation are reported by the harness separately and are not included.
#
# usage:
#   throughput.sh                 # every row
#   throughput.sh --row <name>    # one row (repeatable)
#   throughput.sh --runs <n>
#   throughput.sh --out <file>    # also write the table as TSV
#
# Compare numbers only within one session: the machine is shared and the absolute numbers move
# with its load; the ratio is what the table is for.
set -uo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
DLL="$SCRIPT_DIR/FSharpLayoutCompiler/bin/Debug/net10.0/FSharpLayoutCompiler.dll"
RUNS=3
MIN_MS="${MIN_MS:-1000}"
OUT=""
declare -a ONLY=()
while [[ $# -gt 0 ]]; do
    case "$1" in
        --row)  ONLY+=("$2"); shift 2 ;;
        --runs) RUNS="$2"; shift 2 ;;
        --out)  OUT="$2"; shift 2 ;;
        *) printf 'throughput: unknown argument %s\n' "$1" >&2; exit 2 ;;
    esac
done
[[ -f "$DLL" ]] || { printf 'throughput: missing %s - build FSharpLayoutCompiler first\n' "$DLL" >&2; exit 2; }
cd "$ROOT"

S="experiments/fcs-renderer/src"
ENG="engine/Engine.fsproj"
TE="../rbt-text/unicode/src/Rbt.Unicode/Rbt.Unicode.Core.fsproj ../rbt-text/bidi/Rbt.Bidi.Core.fsproj ../rbt-text/shaper/Rbt.Shaper.Core.fsproj ../rbt-text/engine/Rbt.Text.Engine.fsproj $S/FSharpTextEngineBench.fs"
SP="../rbt-text/unicode/src/Rbt.Unicode/Rbt.Unicode.fsproj ../rbt-text/shaper/Rbt.Shaper.fsproj $S/FSharpShaperPublicBench.fs"
SC="../rbt-text/unicode/src/Rbt.Unicode/Rbt.Unicode.Core.fsproj ../rbt-text/shaper/Rbt.Shaper.Core.fsproj $S/FSharpShaperLooseBench.fs"
OC="../rbt-text/opentype/Rbt.OpenType.Core.fsproj $S/FSharpOpenTypeCoreBench.fs"
OF="$OC $S/FSharpOpenTypeCharStringBench.fs"

# The four shaper parse rows run at 6000 iterations, which is NOT a second of .NET work (they are
# flagged `short`): each iteration parses a fresh font, the shaper caches per font identity
# (Rbt.Shaper `pipelineFontCache`, keyed by PhysicalHash), and the compiled leg's Dictionary and
# identity-hash table are linear, so its time is quadratic in the iteration count - 60000
# iterations take 110 s. Raise the count when those are hash tables.
# label | managed selector | compiled entry | iterations | sources
ROWS="
boxmodel|boxmodel|boxModelBench|10000000|$ENG $S/FSharpBoxModelBench.fs
textlayout|textlayout|textLayoutBench|150000|$ENG $S/FSharpTextLayoutBench.fs
unicode-mini|textengine-unicode-mini-conformance-failures|textEngineUnicodeMiniConformanceFailuresBench|2000000|$TE
bidi-ucd-sample|textengine-bidi-ucd-sample-conformance-failures|textEngineBidiUcdSampleConformanceFailuresBench|60000|$TE
full-stack-smoke|textengine-full-stack-smoke|textEngineFullStackSmokeBench|3000|$TE
shaper-parse-tiny|shaper-parse-tiny-truetype-smoke|shaperParseTinyTrueTypeSmokeBench|6000|$SP
shaper-parse-tiny-mask|shaper-parse-tiny-truetype-smoke-failure-mask|shaperParseTinyTrueTypeSmokeFailureMaskBench|6000|$SP
shaper-loose-parse|shaper-loose-parse-tiny-truetype-smoke|shaperLooseParseTinyTrueTypeSmokeBench|6000|$SC
shaper-loose-failures|shaper-loose-parse-tiny-truetype-smoke-failures|shaperLooseParseTinyTrueTypeSmokeFailuresBench|6000|$SC
shaper-loose-api-probe|shaper-loose-api-probe|shaperLooseApiProbeBench|5000000|$SC
opentype-full-smoke|opentype-full-smoke|openTypeFullSmokeBench|30000|$OF
opentype-font-load|opentype-font-load-sfnt-core-tiny-truetype|openTypeFontLoadSfntCoreTinyTrueTypeBench|250000|$OC
opentype-binary-reader|opentype-binary-reader|openTypeBinaryReaderBench|15000000|$OC
"
TOK_ITERS=1000
HTML_SRC="engine/Dom.fs engine/ParserCombinators.fs engine/HtmlParser.fs $S/FSharpHtmlRealParserBench.fs"
CSS_SRC="engine/ParserCombinators.fs engine/CssParser.fs $S/FSharpCssRealParserBench.fs"

want() {
    [[ ${#ONLY[@]} -eq 0 ]] && return 0
    local r; for r in "${ONLY[@]}"; do [[ "$r" == "$1" ]] && return 0; done; return 1
}
# "<rate> <elapsedMs> <checksum>" from a harness line
fields() { sed -n 's/.*elapsedMs=\([0-9.]*\) \(runs\|parses\)PerSec=\([0-9.]*\).*checksum=\(-\{0,1\}[0-9]*\).*/\3 \1 \4/p' | tail -n 1; }
median() { sort -g | awk '{a[NR]=$1} END { if (NR==0) print "-"; else print a[int((NR+1)/2)] }'; }

printf '%-24s %10s %14s %14s %7s  %s\n' ROW ITERS '.NET runs/s' 'typed runs/s' 'ratio' 'notes'
printf '%.0s-' {1..92}; printf '\n'
[[ -n "$OUT" ]] && printf 'row\titers\tdotnet\ttyped\tratio\tnotes\n' > "$OUT"

report() { # label iters  net-lines  typed-lines   (each line: rate ms checksum)
    local label="$1" iters="$2" net="$3" typed="$4" notes=""
    local nr tr nc tc nms tms ratio
    nr="$(printf '%s\n' "$net" | awk 'NF{print $1}' | median)"; tr="$(printf '%s\n' "$typed" | awk 'NF{print $1}' | median)"
    nc="$(printf '%s\n' "$net" | awk 'NF{print $3}' | sort -u | tr '\n' ' ')"; tc="$(printf '%s\n' "$typed" | awk 'NF{print $3}' | sort -u | tr '\n' ' ')"
    nms="$(printf '%s\n' "$net" | awk 'NF{print $2}' | median)"; tms="$(printf '%s\n' "$typed" | awk 'NF{print $2}' | median)"
    if [[ "$nr" == "-" || "$tr" == "-" ]]; then ratio="-"; notes="LEG FAILED"
    else
        ratio="$(awk -v t="$tr" -v n="$nr" 'BEGIN{ if (n>0) printf "%.1f%%", 100*t/n; else print "-" }')"
        [[ "$nc" != "$tc" ]] && notes="CHECKSUM MISMATCH net=[$nc] typed=[$tc]"
        awk -v a="$nms" -v b="$tms" -v m="$MIN_MS" 'BEGIN{exit !(a<m || b<m)}' && notes="$notes short(net=${nms}ms typed=${tms}ms)"
    fi
    printf '%-24s %10s %14s %14s %7s  %s\n' "$label" "$iters" "$nr" "$tr" "$ratio" "$notes"
    [[ -n "$OUT" ]] && printf '%s\t%s\t%s\t%s\t%s\t%s\n' "$label" "$iters" "$nr" "$tr" "$ratio" "$notes" >> "$OUT"
}

while IFS='|' read -r label sel entry iters sources; do
    [[ -z "${label:-}" ]] && continue
    want "$label" || continue
    read -r -a SRC <<< "$sources"
    net=""; typed=""
    for ((k = 0; k < RUNS; k++)); do
        net+="$(timeout 600 dotnet "$DLL" --benchmark-dotnet-layout "$sel" "$iters" 2>&1 | fields)"$'\n'
        typed+="$(timeout 900 dotnet "$DLL" --benchmark-fsharp-layout-entry-many "$entry" "$iters" "${SRC[@]}" 2>&1 | fields)"$'\n'
    done
    report "$label" "$iters" "$net" "$typed"
done <<< "$ROWS"

if want tokenizeHtml || want tokenizeCss; then
    read -r -a HS <<< "$HTML_SRC"; read -r -a CS <<< "$CSS_SRC"
    nh=""; nc=""; th=""; tc=""
    for ((k = 0; k < RUNS; k++)); do
        o="$(timeout 600 dotnet "$DLL" --benchmark-dotnet-tokenizers "$TOK_ITERS" 2>&1)"
        nh+="$(printf '%s\n' "$o" | grep -a 'parser=html-tokenize ' | fields)"$'\n'
        nc+="$(printf '%s\n' "$o" | grep -a 'parser=css-tokenize ' | fields)"$'\n'
        want tokenizeHtml && th+="$(timeout 900 dotnet "$DLL" --benchmark-fsharp-parser-entry-many tokenizeHtmlBench html "$TOK_ITERS" "${HS[@]}" 2>&1 | fields)"$'\n'
        want tokenizeCss && tc+="$(timeout 900 dotnet "$DLL" --benchmark-fsharp-parser-entry-many tokenizeCssBench css "$TOK_ITERS" "${CS[@]}" 2>&1 | fields)"$'\n'
    done
    want tokenizeHtml && report tokenizeHtml "$TOK_ITERS" "$nh" "$th"
    want tokenizeCss && report tokenizeCss "$TOK_ITERS" "$nc" "$tc"
fi
