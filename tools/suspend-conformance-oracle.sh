#!/usr/bin/env bash
# Re-checks every expected string of the suspension conformance table
# (app/src/Sim/SuspendConformanceTests.fs) against Node on the oracle machine.
# Each case runs in its own fresh `node` process (so global interference cases
# cannot leak), the log is read after microtasks drain, and the result is diffed
# against the table's expected column. Exit 0 only if every case matches.
# Usage: tools/suspend-conformance-oracle.sh [ssh-host]      (default host: dordev)
set -euo pipefail
export PATH="$HOME/.dotnet:$PATH" DOTNET_CLI_TELEMETRY_OPTOUT=1
HOST="${1:-dordev}"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

cd "$ROOT"
systemd-run --user --scope -q -p MemoryMax=10G -p MemorySwapMax=0 timeout 300 \
  dotnet run --no-build --project app/App.fsproj -- --suspend-conformance-dump "$WORK/cases.json" >/dev/null

# Remote driver: read the case list on stdin, run each in a child node, print results.
cat > "$WORK/driver.js" <<'JS'
const cp = require('child_process');
let input = '';
process.stdin.on('data', d => input += d);
process.stdin.on('end', () => {
  const cases = JSON.parse(input);
  const out = {};
  for (const c of cases) {
    const src = c.script + "\nsetTimeout(function(){ console.log(JSON.stringify(__log.join(','))); }, 0);";
    const r = cp.spawnSync(process.execPath, ['-e', src], { encoding: 'utf8', timeout: 15000 });
    out[c.name] = r.status === 0 ? JSON.parse(r.stdout.trim().split('\n').pop()) : 'NODE-ERROR: ' + (r.stderr || '').split('\n').slice(0, 3).join(' ');
  }
  console.log(JSON.stringify(out));
});
JS
# Ship driver + cases in one ssh call: driver as `node -e`, cases on stdin.
ssh -o BatchMode=yes "$HOST" "node -e \"\$(cat <<'REMOTE'
$(cat "$WORK/driver.js")
REMOTE
)\"" < "$WORK/cases.json" > "$WORK/node-out.json"

python3 - "$WORK/cases.json" "$WORK/node-out.json" <<'PY'
import json, sys
cases = json.load(open(sys.argv[1]))
node = json.load(open(sys.argv[2]))
bad = 0
for c in cases:
    got = node.get(c['name'])
    if got != c['expected']:
        bad += 1
        print("MISMATCH %-40s expected=%r node=%r" % (c['name'], c['expected'], got))
print("oracle: %d cases, %d mismatches" % (len(cases), bad))
sys.exit(1 if bad else 0)
PY
