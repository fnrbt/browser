#!/usr/bin/env bash
# The engine oracle gate (docs/ARCHITECTURE-BOUNDARY.md, plan for item 5): documents through the .NET
# engine and the VM engine, display lists compared (App --engine-diff-batch).
#
#   tools/heavy.sh -t 1800 -m 2 tools/engine-oracle-gate.sh
#
#   1. builds the app with the VM engine's snapshot (-p:EngineSnapshot=true; minutes when the engine changed);
#   2. the sim suite's documents (written as cases while it runs, ENGINE_DIFF_DUMP): zero differing ops,
#      except what tests/engine-oracle/sim.allowlist allows;
#   3. the recorded page corpus (ENGINE_CORPUS_DIR, default ~/Dev/engine-corpus; recorded by
#      App --engine-record, outside the repository): first checked against tests/engine-oracle/corpus.sha256
#      (the allowlist is for that recording), then tests/engine-oracle/corpus.allowlist.
#
# An allowlist line is `case differing-ops`; a case may differ in that many ops and no more, and one that
# differs in fewer fails until the line is lowered (App --engine-diff-batch ... --update-allowlist).
# Exit 0 when both pass.
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
CORPUS="${ENGINE_CORPUS_DIR:-$HOME/Dev/engine-corpus}"
OUT="$(mktemp -d /tmp/engine-oracle.XXXXXX)"
APP="$ROOT/app/bin/Debug/net10.0/App.dll"

dotnet build app/App.fsproj -p:EngineSnapshot=true -m:1 > "$OUT/build.log" 2>&1 || { echo "engine-oracle: build failed ($OUT/build.log)"; exit 2; }
grep -E "engine-snapshot\]" "$OUT/build.log" | sed 's/^ *//'

ENGINE_DIFF_DUMP="$OUT/sim" dotnet "$APP" --sim-test > "$OUT/sim-test.log" 2>&1
echo "engine-oracle: sim suite wrote $(ls "$OUT/sim" | wc -l) cases"
dotnet "$APP" --engine-diff-batch "$OUT/sim" --allowlist tests/engine-oracle/sim.allowlist --out "$OUT/sim-lists" \
    > "$OUT/sim-diff.log" 2>&1
sim_status=$?
grep -E "FAIL|lowered|can be lowered|failing|VM engine:" "$OUT/sim-diff.log" | head -40

corpus_status=0
if [[ -d "$CORPUS" ]]; then
    if (cd "$CORPUS" && sha256sum --quiet -c "$ROOT/tests/engine-oracle/corpus.sha256"); then
        dotnet "$APP" --engine-diff-batch "$CORPUS" --allowlist tests/engine-oracle/corpus.allowlist --out "$OUT/corpus-lists" \
            > "$OUT/corpus-diff.log" 2>&1
        corpus_status=$?
        grep -E "^\[engine-diff\]|FAIL|can be lowered" "$OUT/corpus-diff.log" | head -40
    else
        echo "engine-oracle: the corpus at $CORPUS is not the recording tests/engine-oracle/corpus.sha256 names"
        corpus_status=2
    fi
else
    echo "engine-oracle: no corpus at $CORPUS (record it: App --engine-record <url> $CORPUS/<case>)"
    corpus_status=2
fi
echo "engine-oracle: sim=$sim_status corpus=$corpus_status logs=$OUT"
[[ $sim_status -eq 0 && $corpus_status -eq 0 ]]
