"""Run under tools/heavy.sh: python3 scripts/check_b4_tiering.py path/to/Js.dll."""
import argparse
import os
from pathlib import Path
import re
import subprocess


ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / 'tests/bench/b4_tier_transitions.js'
EXPECTED = 'tier-result:2005000:25161756:1:8192:1'
TRANSFER = re.compile(r'^\[tier-enter\] (call|backedge) FuncId=(\d+)\b', re.MULTILINE)


def run(dll, mode):
    env = os.environ.copy()
    # This small fixture checks transfer semantics, not background compile speed.
    env.update(JS_HOT_TIER='0' if mode == 'off' else '1', JS_TIER_TRACE='1', JS_HOT_TIER_SYNC='1')
    expected = []
    for kind, fn in [('call', '1'), ('backedge', '2')]:
        enabled = mode in (kind, 'both')
        env['JS_HOT_' + kind.upper()] = '30' if enabled else '0'
        if enabled:
            expected.append((kind, fn))
    p = subprocess.run(['dotnet', str(dll), '--baseline-run', str(SOURCE)], cwd=ROOT,
                       env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                       text=True, timeout=120)
    events = TRANSFER.findall(p.stdout)
    # FuncId 0 is script scope; promoting the script driver would not prove
    # the single-call accumulate frame entered the optimizer at its backedge.
    if p.returncode or EXPECTED not in p.stdout.splitlines() or sorted(events) != sorted(expected):
        raise SystemExit(f'{mode}: expected {expected} and {EXPECTED}, got {events}\n{p.stdout[-6000:]}')
    print(f'{mode}: {EXPECTED}; transfers={events}', flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('dll', type=Path)
    dll = parser.parse_args().dll.resolve()
    for mode in ('off', 'call', 'backedge', 'both'):
        run(dll, mode)
