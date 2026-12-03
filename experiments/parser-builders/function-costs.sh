#!/usr/bin/env bash
# From the repository root, after a Release build of Js.dll:
# tools/heavy.sh -t 180 -m 3 bash experiments/parser-builders/function-costs.sh > /tmp/function-costs.log 2>&1 &
set -eu
here=$(cd "$(dirname "$0")" && pwd)
# No setup/build in measured intervals. Each row is a separate warmed process.
export DOTNET_TieredCompilation=0 DOTNET_gcServer=0
worker=(dotnet fsi --exec "$here/FunctionCosts.fsx")
size=${FUNCTION_GROUPS:-768}
rounds=${FUNCTION_ROUNDS:-2}
[[ $rounds =~ ^[1-9][0-9]*$ ]] || { echo 'FUNCTION_ROUNDS must be positive' >&2; exit 2; }

cat <<'EOF'
Synthetic ASCII bundle: varying body sizes, block-scoped locals, nested closures and arithmetic/object/array expressions. "sparse" enters a subset of parents and some of their children; "all" enters every parent and child. Each selected body is used once. Policy pairs have identical trace signatures and chosen UTF-16 units (innermost body owns its text).
Load includes lexing the whole file. First use = dispatch to an existing AST or span lookup + lex/parse + caching that AST. No lowering, execution, rendering or page interaction. Source stays rooted in both policies; eager retains every AST, lazy every summary and each requested AST. Timing includes natural .NET collections; allocation is cumulative on the parsing thread, not retained memory.
Post-GC managed delta is relative to the source/trace-only baseline. The "none" rows give load-only retention without forcing a GC between phases of any used workload. Linux RSS peaks are window high-water growth above the reset post-warm-up RSS, not peak live managed objects; heap-page reuse may yield zero growth. Compare raw paired rows across orders; no timing gates.
EOF
for ((r=1;r<=rounds;r++)); do
    printf '\nround=%d lexer-only control (token array discarded)\n' "$r"
    "${worker[@]}" lex none "$size"
    if ((r%2)); then policies=(eager lazy); else policies=(lazy eager); fi
    for use in none sparse all; do
        for p in "${policies[@]}"; do
            printf '\nround=%d\n' "$r"
            "${worker[@]}" "$p" "$use" "$size"
        done
    done
done

# Optional seed of the offline /learn replay (not a CDN download or the
# smaller vendored React production library). Names are recording cache keys.
if [[ -n ${FROZEN_REACT_SEED:-} ]]; then
    "${worker[@]}" coverage \
        "$FROZEN_REACT_SEED/0e1c15f253ae69e42dd1ff6ba0171efcf0bc992cb5eab5e80de945ea76a06b2b.data" \
        "$FROZEN_REACT_SEED/b0a3246924516fb25a7258d6516c720df6b15061d9b01db597be1d3c6919dcc9.data"
else
    echo 'Whole-chunk coverage probe skipped: set FROZEN_REACT_SEED to the offline /learn seed directory.'
fi
printf '%s\n' 'The slice is not the shipping JavaScript grammar. For frozen chunks 668/928, docs/evidence/react-svg-admission/react-post-frame.txt records the production call/span census. It cannot convert these synthetic costs into a frame, click, GC-pause or memory saving on React.'
