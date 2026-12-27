#!/usr/bin/env python3
"""Use tools/heavy.sh with Python 3.11+, playwright, pillow, psutil and bwrap on Linux.

  python tools/site-compat.py capture /path/to/run [--chrome /path/to/chrome] [--sites hn lobsters]
  python tools/site-compat.py reference /path/to/run
  python tools/site-compat.py compare /path/to/run
  python tools/site-compat.py soak /path/to/run --sites hn lobsters react --cycles 10 --hold 300

Only capture is online. Keep recordings private: these are real responses, not redistributable fixtures.
A completed run isn't a compatibility pass. Inspect the pairs, focus targets, errors and cache misses.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import signal
import socket
import subprocess
import sys
import tempfile
import time

from site_recording import manifest, seed_home

TOOLS = Path(__file__).resolve().parent
PROJECT = TOOLS.parent
PROBE = TOOLS / 'site-probe.js'
STAGES = {'initial': '', 'key': '.key', 'scroll1': '.scroll'}


def jobs(args):
    sites = {}
    for row in (PROJECT / 'tests/parity/sites.tsv').read_text().splitlines():
        if row and not row.startswith('#'):
            name, category, url = row.split('\t')
            sites[name] = url
    for name in args.sites or sites:
        if name not in sites:
            raise ValueError('unknown site: ' + name)
        source = args.root / 'recordings' / name
        for width, height in [(1280, 720), (390, 844)]:
            out = args.root / 'results' / name / str(width)
            if args.mode in ('reference', 'compare'):
                out.mkdir(parents=True, exist_ok=True)
            yield name, sites[name], source, out, width, height
            if args.mode in ('capture', 'soak'):
                break


def memory(process):
    import psutil
    children = process.children(recursive=True)
    rss = 0
    for child in children:
        try:
            rss += child.memory_info().rss
        except psutil.NoSuchProcess:
            pass
    return dict(shell_kib=process.memory_info().rss // 1024, children_kib=rss // 1024, children=len(children))


def run_browser(args, command, env, log):
    import psutil
    start = time.monotonic()
    peak = 0
    with log.open('wb') as output, psutil.Popen(command, env=env, stdout=output, stderr=subprocess.STDOUT,
                                               start_new_session=True) as proc:
        while proc.poll() is None:
            if time.monotonic() - start > args.timeout:
                os.killpg(proc.pid, signal.SIGKILL)
                proc.wait()
                return dict(status='timeout', peak_tree_kib=peak, elapsed_ms=round((time.monotonic()-start)*1000))
            try:
                sample = memory(proc)
                peak = max(peak, sample['shell_kib'] + sample['children_kib'])
            except psutil.NoSuchProcess:
                break
            time.sleep(0.1)
        code = proc.wait()
    return dict(status='complete' if not code else 'crash' if code < 0 else 'error', exit=code,
                elapsed_ms=round((time.monotonic()-start)*1000), peak_tree_kib=peak)


def pixel_diff(out, stage):
    from PIL import Image, ImageChops
    with Image.open(out / f'chrome-{stage}.png') as ref, Image.open(out / f'browse-{stage}.png') as test:
        if ref.size != test.size:
            raise ValueError(f'viewport mismatch: {ref.size} vs {test.size}')
        left, right = ref.convert('RGB'), test.convert('RGB')
        diff = ImageChops.difference(left, right)
        r, g, b = diff.split()
        hist = ImageChops.lighter(ImageChops.lighter(r, g), b).histogram()
        pair = Image.new('RGB', (left.width * 2, left.height))
        pair.paste(left)
        pair.paste(right, (left.width, 0))
        pair.save(out / f'pair-{stage}.png', compress_level=1)
        return round(100 * sum(hist[41:]) / sum(hist), 2)


def compare(args, site, url, source, out, width, height):
    digest = hashlib.sha256((source / 'seed.tsv').read_bytes()).hexdigest()
    chrome = json.loads((out / 'chrome.json').read_text())
    if digest != chrome['recording']:
        raise ValueError('reference used another recording')
    log = out / 'browser.log'
    for pattern in ['browse-*.png', 'pair-*.png', 'probe.json*', 'browser.json']:
        for stale in out.glob(pattern):
            stale.unlink()
    with tempfile.TemporaryDirectory() as home:
        env = seed_home(source, home)
        env.update(BROWSE_WIDTH=str(width), BROWSE_HEIGHT=str(height), BROWSER_PAGE_CONSOLE='1',
                   BROWSER_DUMP_SCRIPT=str(PROBE), BROWSER_TRACE_BROWSE_TIMING='1', BROWSER_HTTP_CACHE_TRACE='1')
        result = run_browser(args, [args.app, '--browse', url, '--wait', '700', '--out', out,
                             '--dump-dom', out / 'probe.json', '--key', 'Tab', '--scroll', '1'], env, log)
    text = log.read_text(errors='replace')
    result.update(site=site, width=width, recording=digest, reference_errors=len(chrome['errors']),
                  reference_misses=len(chrome['misses']), script_errors=text.count('[engine-vm] script error'),
                  cache_misses=text.count('[cache] miss '), diff_pct={})
    if result['status'] == 'complete':
        stages = {}
        try:
            for name, suffix in STAGES.items():
                result['diff_pct'][name] = pixel_diff(out, name)
                stages[name] = json.loads((out / ('probe.json' + suffix)).read_text())
            first, focused = stages['initial'], stages['key']
            ref = chrome['stages']
            result.update(focus_changed=focused['focus'] != first['focus'],
                          focus_matches=focused['focus'] == ref['key']['focus'] and (focused['focus'] is not None or focused['focus'] != first['focus']),
                          scroll_delta=stages['scroll1']['scroll'] - focused['scroll'],
                          reference_delta=ref['scroll1']['scroll'] - ref['key']['scroll'],
                          title_matches=bool(first['title']) and first['title'] == ref['initial']['title'])
        except (ValueError, KeyError, TypeError, OSError) as error:
            result.update(status='probe-error', error=str(error))
        (out / 'browser.json').write_text(json.dumps(dict(result, stages=stages), indent=2))
    return result


def soak(args):
    import psutil
    sys.path.insert(0, str(PROJECT / 'scripts'))
    from test_dom_control_js import ControlClient, wait_for_fifo_paths

    pages = list(jobs(args))
    with tempfile.TemporaryDirectory() as home, (args.root / 'soak.log').open('wb') as log:
        env = seed_home(pages[0][2], home)
        env.update(BROWSE_WIDTH='1280', BROWSE_HEIGHT='720', BROWSER_PAGE_CONSOLE='1')
        cache = Path(home) / '.cache/browser-browser'
        for site, url, source, *_ in pages[1:]:
            if manifest(source / 'seed') != (source / 'seed.tsv').read_bytes():
                raise ValueError('changed recording: ' + site)
            for path in (source / 'seed').glob('*'):
                target = cache / path.name
                if not target.exists():
                    target.write_bytes(path.read_bytes())
                elif path.suffix == '.data' and path.read_bytes() != target.read_bytes():
                    raise ValueError(f'conflicting response for {site}: {path.name}')
        start = time.monotonic()
        proc = psutil.Popen([args.app, '--browse', pages[0][1], '--control', '--out', args.root],
                            env=env, stdout=log, stderr=subprocess.STDOUT, start_new_session=True)
        client = None
        try:
            client = ControlClient(*wait_for_fifo_paths(proc))

            def call(cmd, payload=b''):
                echo, status, body = client.cmd(cmd, payload)
                if status or echo != cmd:
                    raise RuntimeError(f'control command {cmd} failed: {body[:200]!r}')
                return body

            def sample(site, url, phase):
                t = time.monotonic()
                # Navigation acknowledgements precede page loading. Require actual HTML and a frame.
                while not call(4):
                    if time.monotonic() - t > args.timeout:
                        raise TimeoutError('no document')
                    time.sleep(0.1)
                png = call(1, b'\x01')
                actual = call(3).decode()
                if actual != url or not png.startswith(b'\x89PNG'):
                    raise RuntimeError(f'expected {url}, got {actual}, screenshot bytes={len(png)}')
                return dict(site=site, phase=phase, status='frame', seconds=round(time.monotonic()-start, 2),
                            frame_ms=round((time.monotonic()-t)*1000), **memory(proc))

            for cycle in range(args.cycles):
                for index, (site, url, *_) in enumerate(pages):
                    if cycle or index:
                        call(2, url.encode())
                    yield sample(site, url, f'cycle-{cycle}')
            end = time.monotonic() + args.hold
            while time.monotonic() < end:
                time.sleep(min(10, max(0, end-time.monotonic())))
                yield sample(site, url, 'hold')
            call(6)
            yield dict(status='complete' if proc.wait(15) == 0 else 'error', exit=proc.returncode)
        except (TimeoutError, subprocess.TimeoutExpired, psutil.TimeoutExpired, OSError, RuntimeError) as error:
            code = proc.poll()
            yield dict(status='crash' if code is not None else 'timeout' if isinstance(error, TimeoutError) else 'error',
                       error=str(error), exit=code)
        finally:
            if client:
                client.close()
            if proc.poll() is None:
                os.killpg(proc.pid, signal.SIGKILL)
                proc.wait()


def rows(args):
    if args.mode == 'soak':
        yield from soak(args)
    elif args.mode == 'compare':
        for job in jobs(args):
            try:
                yield compare(args, *job)
            except (OSError, ValueError, KeyError) as exc:
                yield dict(site=job[0], width=job[4], status='input-error', error=str(exc))
    else:
        from site_chrome import chrome
        yield from chrome(args, jobs(args), PROBE.read_text())


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('mode', choices=['capture', 'reference', 'compare', 'soak'])
    parser.add_argument('root', type=Path)
    parser.add_argument('--sites', nargs='+')
    parser.add_argument('--app', type=Path, default=PROJECT / 'app/bin/Debug/net10.0/App')
    parser.add_argument('--chrome', default=os.getenv('CHROME'))
    parser.add_argument('--timeout', type=int, default=60)
    parser.add_argument('--cycles', type=int, default=10)
    parser.add_argument('--hold', type=int, default=300)
    args = parser.parse_args()
    if min(args.cycles, args.timeout) <= 0 or args.hold < 0:
        parser.error('cycles and timeout must be positive; hold must be nonnegative')
    if args.mode != 'capture' and any(name != 'lo' for _, name in socket.if_nameindex()):
        # Do not trust cache-only flags or request interception to cover every network path.
        os.execvp('bwrap', ['bwrap', '--die-with-parent', '--unshare-net', '--bind', '/', '/', '--dev', '/dev',
                            '--', sys.executable, *sys.argv])
    args.root = args.root.resolve()
    (args.root / 'recordings').mkdir(mode=0o700, exist_ok=True, parents=True)
    ok = True
    with (args.root / (args.mode + '.jsonl')).open('w') as out:
        for row in rows(args):
            line = json.dumps(row)
            print(line, file=out, flush=True)
            print(line, flush=True)
            ok &= row['status'] in ('ok', 'complete', 'frame')
    return 0 if ok else 1


if __name__ == '__main__':
    sys.exit(main())
