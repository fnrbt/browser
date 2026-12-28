#!/usr/bin/env python3
"""Compare Linux page compilation in-process, via managed apphost and via NativeAOT.

Run under tools/heavy.sh with --app App --managed PATH --native PATH (Node and
psutil required). Each sample loads an offline file in a fresh App and home.
Cold ends at RENDER-COMPLETE. The DOM probe then calls the same page's JS for
fixed warmup and timed batches. CPU is cumulative through each marker, including
all descendants; worker CPU is a subset, not an additional cost.
"""
import argparse
import json
import os
from pathlib import Path
import signal
from statistics import median
import subprocess
import tempfile
import time

import psutil

from bench_tier_sustained import WORK, workload_source
from tier_policies import tier_env


def workload(folder, name, batches):
    body, finish = workload_source(name)
    code = body + f'''
var coldResult = runBatch(1, 0);
function measureBatches() {{
    var answers = [], times = [];
    for (var i = 0; i < {batches}; i++) {{
        var start = Date.now();
        var answer = runBatch({WORK[name]}, i);
        times.push(Date.now() - start);
        answers.push(answer);
    }}
    {finish}
    return {{answers: answers, times: times}};
}}
'''
    oracle = subprocess.check_output(['node', '-e', code + '''
console.log(JSON.stringify([String(coldResult), measureBatches().answers]));
'''], timeout=30)
    page = folder / 'index.html'
    page.write_text('''<!doctype html><title>RJS benchmark</title><p id="answer"></p><script>
''' + code + '''
document.getElementById('answer').textContent = String(coldResult);
</script>''')
    probe = folder / 'probe.js'
    probe.write_text("JSON.stringify([document.getElementById('answer').textContent, measureBatches()])")
    return page, probe, json.loads(oracle)


def cpu(browser, worker):
    total = worker_cpu = worker_rss = 0
    pids = []
    for process in [browser, *browser.children(recursive=True)]:
        t = process.cpu_times()
        seconds = t.user + t.system + t.children_user + t.children_system
        total += seconds
        if '--mempipe-fd' in process.cmdline():
            if not worker or not worker.samefile(process.exe()):
                raise RuntimeError(f'unexpected worker: {process.exe()}')
            pids.append(process.pid)
            worker_cpu += seconds
            worker_rss += process.memory_info().rss
    if worker and not pids:
        raise RuntimeError(f'no running MemPipe worker for {worker}')
    return round(total * 1000), round(worker_cpu * 1000), sorted(pids), round(worker_rss / 2**20, 1)


def launch(command, env, timeout, mode, worker):
    def expired(*_):
        raise TimeoutError('browser exceeded time limit')

    start = time.monotonic()
    with subprocess.Popen(command, env=env, start_new_session=True, stdout=subprocess.PIPE,
                          stderr=subprocess.STDOUT, text=True, errors='replace') as proc:
        previous = signal.signal(signal.SIGALRM, expired)
        signal.alarm(timeout)
        try:
            browser = psutil.Process(proc.pid)
            cold = end = None
            lines = []
            for line in proc.stdout:
                lines.append(line)
                if line.strip() == 'RENDER-COMPLETE':
                    wall = round((time.monotonic() - start) * 1000, 1)
                    cold = cpu(browser, worker)
                    for pid in cold[2]:
                        managed = 'libcoreclr.so' in Path(f'/proc/{pid}/maps').read_text()
                        if managed != (mode == 'managed'):
                            raise RuntimeError(f'{mode}: unexpected CoreCLR mapping, pid={pid}')
                elif line.startswith('Wrote DOM dump '):
                    end = cpu(browser, worker)
            log = ''.join(lines)
            if (proc.wait() or not cold or not end or cold[2] != end[2] or
                    any(error in log for error in ('[tier-error]', '[engine-vm] ERROR', '[engine-vm] script error'))):
                raise RuntimeError(f'exit={proc.returncode} cold={cold} end={end}\n{log[-4000:]}')
            return dict(cold_wall_ms=wall, cold_cpu_ms=cold[0], cold_worker_cpu_ms=cold[1],
                        total_cpu_ms=end[0], total_worker_cpu_ms=end[1],
                        cold_worker_mib=cold[3], end_worker_mib=end[3]), cold[2]
        finally:
            signal.alarm(0)
            signal.signal(signal.SIGALRM, previous)
            if proc.poll() is None:
                os.killpg(proc.pid, signal.SIGKILL)


def sample(args, mode, worker, page, probe, expected):
    with tempfile.TemporaryDirectory() as home:
        env = tier_env('both', False)
        env['RBT_USE_RJS_WORKER'] = '0'
        env.pop('RBT_RJS_WORKER_PATH', None)
        if worker:
            env.update(RBT_USE_RJS_WORKER='shared', RBT_RJS_WORKER_PATH=str(worker))
        env.update(HOME=home, DOTNET_CLI_HOME=home, XDG_CACHE_HOME=home + '/.cache',
                   XDG_CONFIG_HOME=home + '/.config', XDG_DATA_HOME=home + '/.local/share',
                   BROWSER_HTTP_CACHE_MODE='offline', BROWSE_WIDTH='1280', BROWSE_HEIGHT='720',
                   BROWSER_DUMP_SCRIPT=str(probe))
        dump = Path(home) / 'result.json'
        # Keep the document alive for the second CPU snapshot while App exports HTML.
        command = [args.app, '--browse', page.as_uri(), '--out', home, '--dump-dom', dump,
                   '--dump-html', Path(home) / 'page.html']
        metrics, pids = launch(command, env, args.timeout, mode, worker)
        cold, result = json.loads(dump.read_text())
        times = result['times']
        if ([cold, result['answers']] != expected or len(times) != args.warmup + args.batches
                or any(t < 0 for t in times)):
            raise RuntimeError(f'{mode}: expected {expected}, got {cold}, {result}')
        metrics.update(warmup_ms=sum(times[:args.warmup]), sustained_ms=sum(times[args.warmup:]))
        return metrics, dict(worker_pids=pids, checksums=result['answers'], batches_ms=times)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for flag in ('app', 'managed', 'native'):
        parser.add_argument('--' + flag, type=lambda path: Path(path).resolve(strict=True), required=True)
    parser.add_argument('--workloads', nargs='+', choices=list(WORK), default=['framework'])
    parser.add_argument('--warmup', type=int, default=2)
    parser.add_argument('--batches', type=int, default=3)
    parser.add_argument('--rounds', type=int, default=1)
    parser.add_argument('--timeout', type=int, default=90)
    args = parser.parse_args()
    if min(args.warmup, args.batches, args.rounds, args.timeout) < 1:
        parser.error('warmup, batches, rounds and timeout must be positive')
    modes = [('inprocess', None), ('managed', args.managed), ('native', args.native)]
    with tempfile.TemporaryDirectory(prefix='rjs-bench-') as folder:
        for name in args.workloads:
            inputs = workload(Path(folder), name, args.warmup + args.batches)
            runs = {mode: [] for mode, _ in modes}
            for turn in range(args.rounds):
                for mode, worker in modes[::(-1 if turn % 2 else 1)]:
                    metrics, details = sample(args, mode, worker, *inputs)
                    runs[mode].append(metrics)
                    print(json.dumps(dict(kind='sample', workload=name, mode=mode, round=turn + 1,
                                          **metrics, **details)), flush=True)
            for mode, samples in runs.items():
                medians = {key: median(row[key] for row in samples) for key in samples[0]}
                print(json.dumps(dict(kind='median', workload=name, mode=mode, rounds=args.rounds,
                                      work_per_batch=WORK[name], warmup=args.warmup, batches=args.batches,
                                      **medians)), flush=True)


if __name__ == '__main__':
    main()
