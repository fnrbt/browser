#!/usr/bin/env python3
"""Cold page loads from a tools/site-compat.py capture (Linux, psutil, Pillow, bwrap).

Each sample starts a fresh browser with a private copy of the frozen cache.
Use normal --browse settling: --wait 0 can capture a blank navigation frame.
Wall and process-tree CPU end at RENDER-COMPLETE (initial PNG written), before
any DOM probe or teardown. --trace runs diagnostics instead of timing samples.
"""
import argparse
import hashlib
import importlib
import json
import os
from pathlib import Path
import re
import signal
import socket
import statistics
import subprocess
import sys
import tempfile
import time

from PIL import Image
import psutil

from tier_policies import POLICIES, tier_env

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'tools'))
compat = importlib.import_module('site-compat')


def cpu_ms(browser):
    # Linux reports reaped descendants in children_user/system. Include live
    # document workers too; the shell alone accounts for little of startup.
    total = 0
    for process in [browser, *browser.children(recursive=True)]:
        t = process.cpu_times()
        total += t.user + t.system + t.children_user + t.children_system
    return round(total * 1000)


def launch(command, env, timeout):
    def expired(*_):
        raise TimeoutError('browser exceeded time limit')

    start = time.monotonic()
    with subprocess.Popen(command, env=env, start_new_session=True, stdout=subprocess.PIPE,
                          stderr=subprocess.STDOUT) as proc:
        browser = psutil.Process(proc.pid)
        previous = signal.signal(signal.SIGALRM, expired)
        signal.alarm(timeout)
        try:
            lines = []
            for line in proc.stdout:
                if b'RENDER-COMPLETE' in line:
                    wall = round((time.monotonic() - start) * 1000, 1)
                    cpu = cpu_ms(browser)
                    break
                lines.append(line)
            else:
                raise RuntimeError(f'no initial render, exit={proc.wait()}')
            proc.stdout.read()
            if proc.wait():
                raise RuntimeError(f'browser exit={proc.returncode}')
            return wall, cpu, b''.join(lines).decode(errors='replace')
        finally:
            signal.alarm(0)
            signal.signal(signal.SIGALRM, previous)
            if proc.poll() is None:
                os.killpg(proc.pid, signal.SIGKILL)


def diagnostics(log):
    result = {}
    for kind in ('call', 'backedge'):
        result[kind] = {name: log.count(f'[tier-{tag}] {kind} FuncId=')
                        for name, tag in [('published', 'up'), ('entered', 'enter'), ('skipped', 'skip')]}
    costs = [int(us) for us in re.findall(r'\[tier-compile\] .*? total=(\d+)us', log)]
    result.update(compiles=len(costs), first_compile_us=costs[0] if costs else None,
                  later_compile_us=sum(costs[1:]))
    # The browser emits attribution before the final frame barrier. These are
    # diagnostic buckets, not a partition of total startup wall time.
    result['attribution_ms'] = {stage: float(ms) for stage, ms in re.findall(
        r'\[browse-attr\] (\S+) ms=([\d.]+)', log)}
    result['render_ms'] = {stage: int(ms) for stage, ms in re.findall(
        r'renderFrame\.(contentReady|renderSingleOnly|writePngOnly)=(\d+)ms', log)}
    result['cache_misses'] = log.count('[cache] miss ')
    return result


def sample(args, job, policy):
    _, url, source, out, width, height = job
    with tempfile.TemporaryDirectory() as home:
        env = tier_env(policy, args.trace)
        env.update((k, v) for k, v in compat.seed_home(source, home).items() if not k.startswith('JS_'))
        trace = '1' if args.trace else '0'
        env.update(BROWSE_WIDTH=str(width), BROWSE_HEIGHT=str(height), BROWSER_DUMP_SCRIPT=str(compat.PROBE),
                   BROWSER_TRACE_BROWSE_TIMING=trace, BROWSER_HTTP_CACHE_TRACE=trace)
        probe = Path(home) / 'probe.json'
        wall, cpu, log = launch([args.app, '--browse', url, '--out', home,
                                 '--dump-dom', probe], env, args.timeout)
        dom = json.loads(probe.read_text())
        with Image.open(Path(home) / 'browse-initial.png') as png:
            if png.size != (width, height) or png.convert('L').entropy() < 0.1:
                raise ValueError('wrong viewport or blank render')
        digest = hashlib.sha256((source / 'seed.tsv').read_bytes()).hexdigest()
        reference = out / 'chrome.json'
        if reference.exists():
            chrome = json.loads(reference.read_text())
            if chrome['recording'] != digest or dom['title'] != chrome['stages']['initial']['title']:
                raise ValueError('reference recording or page title mismatch')
        if not dom['title'] or not dom['links'] or not dom['chars'] or dom['height'] <= 0:
            raise ValueError('empty document')
        row = dict(recording=digest, ready=dom['ready'], links=dom['links'], chars=dom['chars'],
                   height=dom['height'], script_errors=log.count('[engine-vm] script error'),
                   tier_errors=log.count('[tier-error]'), vm_errors=log.count('[engine-vm] ERROR'))
        if args.trace:
            row.update(diagnostics(log))
        else:
            row.update(wall_ms=wall, cpu_ms=cpu)
        if row['script_errors'] or row['tier_errors'] or row['vm_errors']:
            errors = [line[:500] for line in log.splitlines()
                      if any(marker in line for marker in ('[engine-vm] script error', '[tier-error]', '[engine-vm] ERROR'))]
            row.update(status='error', error='page reported errors', details=errors[:3])
        elif dom['ready'] not in ('interactive', 'complete'):
            row.update(status='error', error='document still loading')
        return row


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--app', type=Path, required=True)
    parser.add_argument('--root', type=Path, required=True, help='site-compat run directory containing recordings/')
    parser.add_argument('--sites', nargs='+', default=['bbc', 'observable', 'lobsters'])
    parser.add_argument('--policies', nargs='+', choices=POLICIES, default=list(POLICIES))
    parser.add_argument('--rounds', type=int, default=2)
    parser.add_argument('--timeout', type=int, default=90)
    parser.add_argument('--trace', action='store_true')
    args = parser.parse_args()
    if min(args.rounds, args.timeout) <= 0:
        parser.error('rounds and timeout must be positive')
    if any(name != 'lo' for _, name in socket.if_nameindex()):
        os.execvp('bwrap', ['bwrap', '--die-with-parent', '--unshare-net', '--bind', '/', '/', '--dev', '/dev',
                            '--', sys.executable, *sys.argv])
    args.mode = 'startup'
    jobs = [job for job in compat.jobs(args) if job[4] == 1280]
    runs = {}
    ok = True
    for index in range(args.rounds):
        for job in jobs:
            for policy in args.policies[::1 if index % 2 == 0 else -1]:
                row = dict(kind='trace' if args.trace else 'sample', site=job[0], policy=policy,
                           round=index + 1, status='ok')
                try:
                    row.update(sample(args, job, policy))
                except (OSError, ValueError, KeyError, RuntimeError, psutil.Error) as exc:
                    row.update(status='error', error=str(exc))
                if row['status'] == 'ok':
                    runs.setdefault((job[0], policy), []).append(row)
                else:
                    ok = False
                print(json.dumps(row), flush=True)
    if not args.trace:
        for (site, policy), rows in runs.items():
            if len(rows) == args.rounds:
                medians = {key: statistics.median(r[key] for r in rows) for key in ('wall_ms', 'cpu_ms')}
                print(json.dumps(dict(kind='cold_median', site=site, policy=policy, rounds=args.rounds, **medians)))
    return 0 if ok else 1


if __name__ == '__main__':
    sys.exit(main())
