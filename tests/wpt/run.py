#!/usr/bin/env python3
"""Run the pinned window-only WPT sample without a WPT checkout or another browser.

    bash tests/wpt/download.sh /tmp/wpt-cache
    tools/heavy.sh -t 300 -m 6 python3 tests/wpt/run.py /tmp/wpt-cache &

Requires the built App and, for reftests, ffmpeg. HTML and JS test sources
are served verbatim. JS variants use the window global only, no additional
META scripts. Reftests are static, single, exact matches. This is not a
wptrunner replacement. An exit code of 0 requires every subtest to pass.
"""
import argparse
from collections import Counter, defaultdict
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import subprocess
import tempfile
import threading
from urllib.parse import urlsplit

HERE = Path(__file__).resolve().parent
APP = HERE.parents[1] / 'app/bin/Debug/net10.0/App.dll'
WIDTH, HEIGHT = 800, 600
STATUSES = ('PASS', 'FAIL', 'TIMEOUT', 'NOTRUN', 'PRECONDITION_FAILED')


def page(path):
    return path.removesuffix('.js') + '.html' if path.endswith('.js') else path


def routes(root, cases, resources, harness):
    files = {}
    for path in resources:
        if path == 'resources/testharness.js' and harness == 'scoped':
            files[path] = (HERE / 'scoped.js').read_bytes()
        else:
            files[path] = (root / path).read_bytes()
    files['resources/testharnessreport.js'] = (HERE / 'report.js').read_bytes()
    for area, path, expected in cases:
        files[path] = (root / path).read_bytes()
        if area == 'css':
            if expected not in files:
                files[expected] = (root / expected).read_bytes()
        elif path.endswith('.js'):
            files[page(path)] = f'''<!doctype html><meta charset=utf-8><title>{path}</title>
<script src="/resources/testharness.js"></script>
<script src="/resources/testharnessreport.js"></script>
<div id="log"></div><script src="/{path}"></script>'''.encode()
    return files


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_GET(self):
        path = urlsplit(self.path).path.lstrip('/')
        body = self.server.files.get(path)
        if body is None:
            self.send_error(404)
            return
        if path.endswith('.asis'):
            # WPT raw HTTP fixtures include the status line and repeated headers.
            self.wfile.write(body)
            self.close_connection = True
            return
        mime = {'.html': 'text/html; charset=utf-8', '.js': 'text/javascript; charset=utf-8',
                '.json': 'application/json'}[Path(path).suffix]
        self.send_response(200)
        self.send_header('Content-Type', mime)
        self.send_header('Content-Length', str(len(body)))
        self.send_header('Cache-Control', 'no-store')
        self.end_headers()
        self.wfile.write(body)


def capture(args, origin, path, dump):
    dest = args.out / path
    dest.mkdir(parents=True, exist_ok=True)
    cmd = ['dotnet', args.app, '--browse', origin + page(path), '--wait', str(args.wait), '--out', dest]
    if dump:
        cmd.extend(['--dump-dom', dest / 'report.json'])
    env = dict(os.environ, BROWSER_DUMP_SCRIPT=str(HERE / 'dump.js'), BROWSER_PAGE_CONSOLE='1',
               BROWSE_WIDTH=str(WIDTH), BROWSE_HEIGHT=str(HEIGHT))
    with (dest / 'browser.log').open('wb') as log:
        subprocess.run(cmd, env=env, timeout=args.timeout, check=True, stdout=log, stderr=subprocess.STDOUT)
    return dest


def read_report(dest):
    data = json.loads((dest / 'report.json').read_text())
    if not isinstance(data, dict) or not isinstance(data.get('tests'), list) or 'error' not in data:
        raise ValueError('Missing harness report')
    for test in data['tests']:
        if not isinstance(test, dict) or test.get('status') not in STATUSES:
            raise ValueError(f'Invalid harness result: {test!r}')
    return data['tests'], data['error']


def pixels(dest):
    image = dest / 'browse-initial.png'
    rgb = subprocess.check_output(['ffmpeg', '-v', 'error', '-i', image, '-frames:v', '1',
                                   '-f', 'rawvideo', '-pix_fmt', 'rgb24', '-'], timeout=10)
    if len(rgb) != WIDTH * HEIGHT * 3:
        raise ValueError(f'Unexpected image size: {image}')
    return rgb


def compare(actual, reference, name):
    if reference.count(reference[:3]) == WIDTH * HEIGHT:
        raise ValueError(f'Blank reference: {name}')
    if actual == reference:
        return {'name': 'match ' + name, 'status': 'PASS'}
    offset = next(i for i, (a, b) in enumerate(zip(actual, reference)) if a != b)
    index = offset // 3
    start = index * 3
    message = (f'First mismatch at ({index % WIDTH}, {index // WIDTH}): '
               f'expected #{reference[start:start+3].hex()}, got #{actual[start:start+3].hex()}')
    return {'name': 'match ' + name, 'status': 'FAIL', 'message': message}


def run(args, origin, cases, revision):
    references = {}
    counts = defaultdict(Counter)
    report = {'revision': revision, 'harness': args.harness, 'wait_ms': args.wait, 'cases': []}
    for area, path, expected in cases:
        print(f'[{area}] {path}', flush=True)
        number = 1 if area == 'css' else int(expected)
        tests, error = [], None
        try:
            dest = capture(args, origin, path, area != 'css')
            if area == 'css':
                if expected not in references:
                    references[expected] = pixels(capture(args, origin, expected, False))
                tests.append(compare(pixels(dest), references[expected], expected))
            else:
                tests, error = read_report(dest)
        except (OSError, subprocess.SubprocessError, ValueError) as exc:
            error = str(exc)
        if len(tests) != number:
            error = (f'{error}; ' if error else '') + f'expected {number} subtests, received {len(tests)}'
            for i in range(len(tests), number):
                tests.append({'name': f'subtest #{i + 1}', 'status': 'NOTRUN', 'message': 'No result'})
        if error:
            print(f'  HARNESS_ERROR {error} (see {args.out / path / "browser.log"})')
            counts[area]['HARNESS_ERROR'] += 1
        for i, test in enumerate(tests, 1):
            status = test['status']
            counts[area][status] += 1
            name = test.get('name') or f'subtest #{i}'
            message = test.get('message')
            print(f'  {status} {name}' + (f': {message}' if message else ''))
        report['cases'].append({'area': area, 'path': path, 'error': error, 'tests': tests})
    total = sum(counts.values(), Counter())
    for area, values in [*counts.items(), ('total', total)]:
        print(area, *(f'{key}={values[key]}' for key in (*STATUSES, 'HARNESS_ERROR')))
    report['counts'] = counts
    (args.out / 'results.json').write_text(json.dumps(report, indent=2) + '\n')
    return int(total['PASS'] != total.total())


def main():
    revision, *lines = (HERE / 'cases.txt').read_text().splitlines()
    entries = [line.split() for line in lines if line and not line.startswith('#')]
    resources = [row[1] for row in entries if row[0] == 'resource']
    cases = [row for row in entries if row[0] != 'resource']
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('cache', type=Path, help='directory passed to download.sh')
    parser.add_argument('--app', type=Path, default=APP, help='path to App.dll')
    parser.add_argument('--area', choices=sorted({row[0] for row in cases}))
    parser.add_argument('--filter', default='', help='substring of upstream path')
    parser.add_argument('--harness', choices=('upstream', 'scoped'), default='upstream',
                        help='use scoped only to diagnose failures blocked by upstream testharness.js')
    parser.add_argument('--wait', type=int, default=300, help='milliseconds to pump page tasks before capture')
    parser.add_argument('--timeout', type=int, default=25, help='wall time limit in seconds per App process')
    parser.add_argument('--out', type=Path, help='new artifact directory (default: unique directory under cache)')
    args = parser.parse_args()
    cases = [row for row in cases if (not args.area or args.area == row[0]) and args.filter in row[1]]
    if not cases:
        parser.error('no matching cases')
    if not args.app.is_file():
        parser.error(f'build App first: {args.app} not found')
    try:
        files = routes(args.cache / revision, cases, resources, args.harness)
    except FileNotFoundError as exc:
        parser.error(f'{exc}; run bash tests/wpt/download.sh {args.cache}')
    if args.out is None:
        args.out = Path(tempfile.mkdtemp(prefix='run-', dir=args.cache))
    elif args.out.exists():
        parser.error(f'choose a new output directory: {args.out} exists')
    else:
        args.out.mkdir(parents=True)
    print(f'WPT {revision} harness={args.harness} artifacts={args.out}', flush=True)
    with ThreadingHTTPServer(('127.0.0.1', 0), Handler) as server:
        server.files = files
        threading.Thread(target=server.serve_forever, daemon=True).start()
        try:
            return run(args, f'http://127.0.0.1:{server.server_port}/', cases, revision)
        finally:
            server.shutdown()


if __name__ == '__main__':
    raise SystemExit(main())
