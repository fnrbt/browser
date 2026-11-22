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
    for flag in ('JS_HOT_CALL', 'JS_HOT_BACKEDGE'):
        env.pop(flag, None)
    env['JS_TIER_TRACE'] = '1'
    if mode != 'off':
        env['JS_HOT_' + mode.upper()] = '30'
    p = subprocess.run(['dotnet', str(dll), '--baseline-run', str(SOURCE)], cwd=ROOT,
                       env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                       text=True, timeout=120)
    events = TRANSFER.findall(p.stdout)
    # FuncId 0 is script scope; promoting the script driver would not prove
    # the single-call accumulate frame entered the optimizer at its backedge.
    expected = [] if mode == 'off' else [(mode, '1' if mode == 'call' else '2')]
    if p.returncode or EXPECTED not in p.stdout.splitlines() or events != expected:
        raise SystemExit(f'{mode}: expected {expected} and {EXPECTED}, got {events}\n{p.stdout[-6000:]}')
    print(f'{mode}: {EXPECTED}; transfers={events}', flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('dll', type=Path)
    dll = parser.parse_args().dll.resolve()
    for mode in ('off', 'call', 'backedge'):
        run(dll, mode)
