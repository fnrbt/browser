"""python3 tools/heavy-owned-test.py PATH/TO/OUTPUT/tools/heavy.sh
Every payload runs via heavy.sh --owned. Run both outside admission and under
heavy.sh -m 1: the former must reserve a real slot, the latter must share it.
"""
import os
from pathlib import Path
import re
import signal
import subprocess
import sys
import tempfile
import time


launcher = str(Path(sys.argv[1]).resolve(strict=True))
scope = re.compile(r"/browser-heavy-\d+-(\d+)g\.scope(?:/|$)")
current = Path('/proc/self/cgroup').read_text().strip().removeprefix('0::')


def command(*args, owner=None, seconds=10):
    return ['bash', launcher, '--owned', str(os.getpid() if owner is None else owner),
            str(seconds), '-m', '1', '--', *args]


def wait_until(predicate, reason):
    end = time.monotonic() + 5
    while not predicate():
        if time.monotonic() >= end:
            raise TimeoutError(reason())
        time.sleep(.02)


def gone(pid):
    try:
        return Path(f'/proc/{pid}/stat').read_text().rsplit(')', 1)[1].split()[0] == 'Z'
    except FileNotFoundError:
        return True


with tempfile.TemporaryDirectory() as directory:
    os.chdir(directory)  # deployed launcher, neither application nor repository cwd
    # An env-only nested check would either skip accounting outside or try a
    # second admission inside. Check the actual cgroup and kernel limits.
    if scope.search(current):
        os.environ.pop('HEAVY_HELD', None)
        os.environ['HEAVY_SLOTS'] = '1'
    else:
        os.environ['HEAVY_HELD'] = '1'
    report = '''cgroup=$(</proc/self/cgroup); cgroup=${cgroup#0::}
                echo "$cgroup"; cd "/sys/fs/cgroup/$cgroup" && cat memory.max memory.swap.max'''
    child, memory, swap = subprocess.check_output(command('bash', '-ec', report), timeout=12, text=True).splitlines()
    match = scope.search(child)
    assert match and (child == current if scope.search(current) else match[1] == '1'), (current, child)
    assert int(memory) == int(match[1]) * 1024**3 and int(swap) == 0

    assert subprocess.run(command('true', owner=0x7fffffff), timeout=3).returncode == 125
    assert subprocess.run(command('/no/such/cold-compiler'), timeout=12).returncode != 0
    assert subprocess.run(command('bash', '-c', 'exit 42'), timeout=12).returncode == 42

    for mode in ('child killed', 'deadline', 'owner killed'):
        # Record a descendant as well: it must not outlive a killed compiler
        # leader, a killed browser, or a deadline, even when it ignores TERM.
        body = 'trap "" TERM; sleep 90 & echo "$$ $!" > ready; mv ready pids; wait'
        helper = ['bash', '-c', body]
        if mode == 'owner killed':
            # The test must survive SIGKILL of the process that launched the job.
            proc = subprocess.Popen([sys.executable, '-c',
                'import os,subprocess,sys; a=sys.argv[1:]; a[3]=str(os.getpid()); sys.exit(subprocess.call(a))',
                *command(*helper)])
        else:
            proc = subprocess.Popen(command(*helper, seconds=2 if mode == 'deadline' else 10))
        try:
            pids = Path('pids')
            wait_until(pids.exists, lambda: f'{mode}: helper did not start (exit={proc.poll()})')
            job = list(map(int, pids.read_text().split()))
            if mode == 'child killed':
                os.kill(job[0], signal.SIGKILL)
            elif mode == 'owner killed':
                proc.kill()
            assert proc.wait(timeout=5) != 0, mode
            wait_until(lambda: all(gone(pid) for pid in job),
                       lambda: f'{mode}: surviving PIDs {[pid for pid in job if not gone(pid)]}')
            print(f'PASS {mode}', flush=True)
            pids.unlink()
        finally:
            if proc.poll() is None:
                proc.kill()
                proc.wait()
    subprocess.run(command('true'), check=True, timeout=12)  # can admit again
    print('PASS owned compiler scope, startup failure, child exit, deadline and owner death')
