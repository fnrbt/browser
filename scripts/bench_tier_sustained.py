#!/usr/bin/env python3
"""Compare async tier policies on repeated JS batches in a single world per workload.

Run under tools/heavy.sh. JSON lines include cold process wall and CPU (including
background compilation), plus JS wall for equal-sized batches. --trace adds a
separate untimed execution for each workload/policy, never a timed trace sample.
--trials isolates each promotion after seven warmup batches. It reports five-batch
medians and retests the subset beating its paired baseline by more than 3%.
"""
import argparse
import json
from pathlib import Path
import re
import resource
from statistics import median
import subprocess
import tempfile
import time

from bench_b4_standard_js import read_source, repo_root
from tier_policies import POLICIES, tier_env


BENCH = repo_root() / 'tests/bench'
# Fixed work, never a time target that changes the input across policies.
WORK = {'framework': 1536, 'compute': 6_000_000, 'richards': 32, 'deltablue': 24}
RESULT = re.compile(r'^batch (\d+) (\d+) (-?\d+)$', re.MULTILINE)
ENTER = re.compile(r'^\[tier-enter\] (call|backedge) FuncId=(\d+)(?: siteId=(\d+))? ', re.MULTILINE)


def workload_source(name):
    if name in ('richards', 'deltablue'):
        octane = BENCH / 'third_party/octane'
        code = read_source(octane / 'base.js') + '\n' + read_source(octane / f'{name}.js')
        # Keep Octane's correctness assertions. Its runs return void, so also
        # compare scheduler counts / planner progress with Node after each batch.
        if name == 'richards':
            code += '''
var counts = 0;
var schedule = Scheduler.prototype.schedule;
Scheduler.prototype.schedule = function() {
    schedule.call(this);
    counts = this.queueCount * 1024 + this.holdCount;
};
'''
            result = 'counts'
        else:
            result = 'planner.currentMark'
        code += f'''
function alert(message) {{ throw new Error(message); }}
var bench = BenchmarkSuite.suites[0].benchmarks[0];
var setup = bench.Setup, run = bench.run, tearDown = bench.TearDown;
setup();
function runBatch(iterations) {{
    var total = 0;
    for (var i = 0; i < iterations; i++) {{
        run();
        total += {result};
    }}
    return total;
}}
'''
        finish = 'tearDown();'
    else:
        code = read_source(BENCH / f'tier_{name}.js')
        finish = ''
    return code, finish


def source(name, batches, trials=False):
    code, finish = workload_source(name)
    body = f'''
    var startTime = Date.now();
    var answer = runBatch({WORK[name]}, batch);
    var elapsed = Date.now() - startTime;
    console.log('batch ' + batch + ' ' + elapsed + ' ' + answer);
'''
    if trials:
        return code + f'''
var batch = 0;
function nextSample() {{{body}
    batch++;
    return elapsed;
}}
'''
    return code + f'''
for (var batch = 0; batch < {batches}; batch++) {{{body}}}
{finish}
'''


def child_cpu_ms():
    usage = resource.getrusage(resource.RUSAGE_CHILDREN)
    return (usage.ru_utime + usage.ru_stime) * 1000


def execute(command, env, batches, oracle=None):
    cpu = child_cpu_ms()
    start = time.perf_counter()
    # Background tier trace lines must not interleave with JS batch output.
    proc = subprocess.run(command, cwd=repo_root(), env=env, text=True, capture_output=True, timeout=90)
    log = proc.stderr + '\n' + proc.stdout
    wall = (time.perf_counter() - start) * 1000
    cpu = child_cpu_ms() - cpu
    rows = RESULT.findall(proc.stdout)
    answers = [int(value) for _, _, value in rows]
    if batches is None:
        batches = len(rows)
    if (proc.returncode or '[tier-error]' in log or
            [int(index) for index, _, _ in rows] != list(range(batches)) or
            (oracle is not None and answers != oracle)):
        raise SystemExit(f'{command}: exit={proc.returncode}, expected {oracle}, got {answers}\n{log[-6000:]}')
    return answers, [int(ms) for _, ms, _ in rows], wall, cpu, log


def emit(kind, name, policy, **data):
    print(json.dumps(dict(kind=kind, workload=name, policy=policy, **data)), flush=True)


def sizes(log):
    entries = {}
    for fn, size in re.findall(r'^\[tier-compile\] (\S+) .*?\bbytes=(\d+)', log, re.MULTILINE):
        entries[fn] = entries.get(fn, 0) + int(size)
    shared = sum(map(int, re.findall(r'^\[tier-helper\] bytes=(\d+)', log, re.MULTILINE)))
    return dict(entry_bytes=entries, shared_bytes=shared, emitted_bytes=sum(entries.values()) + shared)


def engine(args, path, env):
    command = [args.app, '--baseline-run', path]
    if args.worker:
        env['RBT_RJS_WORKER_PATH'] = str(args.worker)
        command.append('--rjs-worker')
    return command


def trials(args, name, path, policy):
    env = tier_env(policy, True)
    env['JS_BASELINE_EXEC_TIMEOUT_MS'] = '60000'
    path.write_text(source(name, 0, trials=True))
    answers, _, _, _, log = execute([*engine(args, path, env), '--tier-trials'], env, None)
    windows = re.search(r'^\[tier-window\] (\d+) (\d+) (\d+)$', log, re.MULTILINE)
    rows = re.findall(r'^\[tier-trial\] (\d+) (-?\d+) (\d+) (\d+) (true|false)$', log, re.MULTILINE)
    if not windows or len(answers) != 22 + 10 * len(rows):
        raise SystemExit(f'{name}: incomplete tier trials: {log[-2000:]}')
    path.write_text(source(name, len(answers)))
    execute(['node', path], None, len(answers), answers)
    for fn, loop, off, on, keep in rows:
        emit('entry', name, policy, function=int(fn), site=None if loop == '-1' else int(loop),
             off_ms=int(off), on_ms=int(on), selected=keep == 'true')
    baseline, all_on, selected = map(int, windows.groups())
    emit('trials', name, policy, baseline_ms=baseline, all_ms=all_on, selected_ms=selected, **sizes(log))


def measure(args, name, path):
    batches = args.warmup + args.batches
    path.write_text(source(name, batches))
    oracle = execute(['node', path], None, batches)[0]

    def run(policy, trace):
        env = tier_env(policy, trace)
        env['JS_BASELINE_EXEC_TIMEOUT_MS'] = '60000'
        return execute(engine(args, path, env), env, batches, oracle)

    samples = {policy: [] for policy in args.policies}
    for turn in range(args.rounds):
        for policy in args.policies[::(-1 if turn % 2 else 1)]:
            _, times, wall, cpu, _ = run(policy, False)
            metrics = dict(process_wall_ms=round(wall, 2), process_cpu_ms=round(cpu, 2),
                           warmup_ms=sum(times[:args.warmup]), sustained_ms=sum(times[args.warmup:]))
            samples[policy].append(metrics)
            emit('sample', name, policy, round=turn + 1, warmup_batches_ms=times[:args.warmup],
                 sustained_batches_ms=times[args.warmup:], **metrics)
    for policy, runs in samples.items():
        emit('median', name, policy, rounds=args.rounds, work_per_batch=WORK[name],
             warmup=args.warmup, batches=args.batches,
             **{key: median(run[key] for run in runs) for key in runs[0]})
    if args.trace:
        for policy in args.policies:
            log = run(policy, True)[-1]
            entries = ENTER.findall(log)
            for kind, threshold in zip(('call', 'backedge'), POLICIES[policy]):
                if threshold == 0 and (f'[tier-up] {kind} ' in log or any(e[0] == kind for e in entries)):
                    raise SystemExit(f'{name}: disabled {kind} tier active under {policy}')
            emit('trace', name, policy, **sizes(log), compiles=log.count('[tier-compile]'),
                 call_published=log.count('[tier-up] call '),
                 osr_published=log.count('[tier-up] backedge '),
                 call_entered=[int(fn) for kind, fn, _ in entries if kind == 'call'],
                 osr_entered=[dict(function=int(fn), site=int(site))
                              for kind, fn, site in entries if kind == 'backedge'])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--app', type=Path, required=True)
    parser.add_argument('--worker', type=lambda p: Path(p).resolve(strict=True),
                        help='compile the workload through this RJS worker instead of in-process')
    parser.add_argument('--rounds', type=int, default=2)
    parser.add_argument('--policies', nargs='+', choices=list(POLICIES), default=list(POLICIES))
    parser.add_argument('--workloads', nargs='+', choices=list(WORK), default=list(WORK))
    parser.add_argument('--warmup', type=int, default=5)
    parser.add_argument('--batches', type=int, default=5)
    parser.add_argument('--trace', action='store_true')
    parser.add_argument('--trials', action='store_true', help='run isolated per-entry trials instead of policy rounds')
    args = parser.parse_args()
    if min(args.warmup, args.batches, args.rounds) < 1:
        parser.error('warmup, batches and rounds must be positive')
    args.app = args.app.resolve()
    with tempfile.TemporaryDirectory(prefix='tier-sustained-') as folder:
        for name in args.workloads:
            path = Path(folder) / f'{name}.js'
            if args.trials:
                for policy in args.policies:
                    trials(args, name, path, policy)
            else:
                measure(args, name, path)


if __name__ == '__main__':
    main()
