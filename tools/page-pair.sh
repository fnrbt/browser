#!/usr/bin/env bash
# Compare page rendering between two built apps: pixels must match, then timings are reported.
#
#   tools/heavy.sh -m 4 -t 900 bash tools/page-pair.sh \
#       BASEAPPDIR NEWAPPDIR EMPTY_OUTDIR [EXTRA_CASES_DIR] [ROUNDS] &
#
# EMPTY_OUTDIR must not exist yet. EXTRA_CASES_DIR holds NAME/page.html ("" for none).
# ROUNDS (default 3, at most 1000) is per leg; legs run base, new, new, base to balance order.
#
# Measured: document start, layout, translation and raster for open, scroll and (dashboard and
# table only) mutation frames. Medians pool both legs of an app and exclude warmup round 0.
# Hashing, pixel checks and JS evaluation are not timed.
# Compared: SHA-256 of the raw 1024x720 viewport framebuffer (scale 1) and the scroll offset per
# phase, plus the first frame as BGRA. Content outside the captured viewports is not compared.
# Each run gets its own empty HOME and cache, so no leg sees user settings or another leg's cache.
# Caveat: pages are script-free HTML loaded offline. Only page.html is copied, so subresources
# not inlined in it are missing. This does not measure network, page scripts or window display.
#
# Kept in EMPTY_OUTDIR, also on failure: cases/, one output directory per leg, logs/, summary.tsv.
set -euo pipefail
umask 077
shopt -s nullglob

die() { echo "page-pair: $*" >&2; exit 1; }

(( $# >= 3 && $# <= 5 )) ||
    die "usage: page-pair.sh BASEAPPDIR NEWAPPDIR EMPTY_OUTDIR [EXTRA_CASES_DIR] [ROUNDS]"
for tool in bwrap dotnet python3 diff; do
    command -v "$tool" >/dev/null || die "$tool is required"
done

declare -A app
app[base]=$(realpath -e -- "$1")
app[new]=$(realpath -e -- "$2")
for dir in "${app[@]}"; do
    [[ -f $dir/App.dll && -f $dir/App.runtimeconfig.json ]] || die "not a built app: $dir"
done
[[ ! -e $3 && ! -L $3 ]] || die "output already exists: $3"
out=$(realpath -m -- "$3")
extra=${4-}
if [[ -n $extra ]]; then
    extra=$(realpath -e -- "$extra")
    [[ -d $extra ]] || die "not a directory: $extra"
fi
rounds=${5-3}
[[ $rounds =~ ^[1-9][0-9]{0,3}$ ]] && (( rounds <= 1000 )) || die "ROUNDS must be 1..1000"

cd "$(dirname "$0")/.."
[[ -f tools/page-pair.fsx ]] || die "missing tools/page-pair.fsx"
sdk=$(dotnet --version)
root=$(dotnet --list-sdks | awk -v v="$sdk" '$1==v {print substr($2,2,length($2)-2)}')
[[ -f $root/$sdk/FSharp/fsc.dll ]] || die "F# compiler not found for SDK $sdk"

mkdir -- "$out"
mkdir "$out/cases" "$out/logs"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
export BROWSER_HTTP_CACHE_MODE=offline DOTNET_NOLOGO=1

# Same compiler invocation and layout as frame-bench.sh, once per app.
compile() {
    local side=$1 dir=${app[$1]}
    mkdir "$tmp/$side"
    dotnet "$root/$sdk/FSharp/fsc.dll" --nologo --targetprofile:netcore --optimize+ --nocopyfsharpcore \
        --lib:"$dir" --out:"$tmp/$side/PagePair.exe" tools/page-pair.fsx 2>&1 | tee "$out/logs/compile-$side.log" >&2 ||
        die "compiling against $side failed, see $out/logs/compile-$side.log"
    ln -s "$dir"/* "$tmp/$side/"
}

# run_page SIDE LOGNAME ARGS...: run the probe without network, in a new empty home.
# The rest of the environment, including any DOTNET_ROOT, is inherited.
run_page() {
    local side=$1 log=$out/logs/$2 home=$tmp/home-$2
    shift 2
    mkdir "$home" "$home/.cache" || return
    bwrap --die-with-parent --unshare-net --bind / / --dev /dev \
        --setenv HOME "$home" --setenv DOTNET_CLI_HOME "$home" --setenv XDG_CACHE_HOME "$home/.cache" -- \
        dotnet exec --runtimeconfig "${app[$side]}/App.runtimeconfig.json" "$tmp/$side/PagePair.exe" "$@" \
        </dev/null >"$log.tsv" 2>"$log.err"
}

copy_extra_cases() {
    local page dir name count=0
    for page in "$extra"/*/page.html; do
        dir=${page%/page.html}
        name=${dir##*/}
        [[ $name =~ ^[A-Za-z0-9][A-Za-z0-9._-]*$ ]] || die "unsupported case name: $name"
        [[ ! -L $dir && ! -L $page && -f $page ]] || die "not a regular file: $page"
        [[ ! -e $out/cases/$name ]] || die "case name is reserved: $name"
        mkdir "$out/cases/$name"
        cp -- "$page" "$out/cases/$name/page.html"
        count=$((count + 1))
    done
    (( count > 0 )) || die "no */page.html in $extra"
}

compile base
compile new
run_page base generate "$out/cases" || die "generating cases failed, see $out/logs/generate.err"
if [[ -n $extra ]]; then copy_extra_cases; fi

# Finish every leg and comparison before failing, so that all evidence is kept.
failed=0
for leg in base1 new1 new2 base2; do
    echo "page-pair: running $leg" >&2
    run_page "${leg%?}" "$leg" "$out/cases" "$out/$leg" "$rounds" || {
        echo "page-pair: $leg failed, see $out/logs/$leg.{tsv,err}" >&2
        failed=1
    }
done
for leg in new1 new2 base2; do
    diff -qr -- "$out/base1" "$out/$leg" 2>&1 | tee -a "$out/logs/diff.log" >&2 || failed=1
done
(( failed == 0 )) || die "failed legs or differing outputs; no timings reported, see $out"

python3 -I - "$out" "$rounds" <<'PY' | tee "$out/summary.tsv" || die "no valid summary, see $out/logs"
import math
import sys
from pathlib import Path
from statistics import median

out, rounds = Path(sys.argv[1]), int(sys.argv[2])
LEGS = ('base1', 'new1', 'new2', 'base2')
SUBPHASES = ('open.document', 'open.render')


def read_leg(leg):
    """Return {(case, phase): {round: ms}} after checking that every round is there once."""
    rows = {}
    for line in (out / 'logs' / f'{leg}.tsv').read_text().splitlines():
        if not line.startswith('PAGEPAIR\t'):
            continue
        _, case, number, phase, ms, _, _ = line.split('\t')
        number, ms = int(number), float(ms)
        times = rows.setdefault((case, phase), {})
        if number in times or not math.isfinite(ms) or ms < 0:
            sys.exit(f'{leg}: duplicate or invalid row: {line}')
        times[number] = ms
    for key, times in rows.items():
        if set(times) != set(range(rounds + 1)):
            sys.exit(f'{leg}: incomplete rounds for {key}: {sorted(times)}')
    return rows


cases = {path.name for path in (out / 'cases').iterdir()}
files = {case + suffix for case in cases for suffix in ('.sha256', '.first.bgra')}
required = {(case, phase) for case in cases for phase in ('open', *SUBPHASES)}
legs = {leg: read_leg(leg) for leg in LEGS}
for leg, rows in legs.items():
    if {path.name for path in (out / leg).iterdir()} != files:
        sys.exit(f'{leg}: output files do not match the cases')
    if {case for case, _ in rows} != cases or not required <= rows.keys():
        sys.exit(f'{leg}: missing or unexpected cases or phases')
    if rows.keys() != legs['base1'].keys():
        sys.exit(f'{leg}: phases differ from base1')


def pooled(side, key):
    return [ms for leg in LEGS if leg[:-1] == side
            for number, ms in legs[leg][key].items() if number > 0]


lines = ['case\tphase\tn_base\tn_new\tbase_median_ms\tnew_median_ms\tdelta_pct']
for case, phase in legs['base1']:
    if '.' in phase and phase not in SUBPHASES:
        continue
    base, new = pooled('base', (case, phase)), pooled('new', (case, phase))
    before, after = median(base), median(new)
    if before <= 0 or after <= 0:
        sys.exit(f'no valid measurement for {case} {phase}')
    delta = (after / before - 1) * 100
    lines.append(f'{case}\t{phase}\t{len(base)}\t{len(new)}\t{before:.3f}\t{after:.3f}\t{delta:+.2f}')
print('\n'.join(lines))
PY
echo "page-pair: all four legs match; results in $out" >&2
