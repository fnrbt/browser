#!/usr/bin/env python3
"""Freeze existing public responses once, then run offline with a fresh HOME per site.

    python3 tools/site-replay-gate.py freeze github /path/to/browser-browser
    python3 tools/site-replay-gate.py freeze guardian /path/to/international-capture
    python3 tools/site-replay-gate.py freeze react /path/to/quick-start/seed
    tools/heavy.sh -t 240 -m 4 python3 tools/site-replay-gate.py run github guardian react &

Use --root DIR before the command for another corpus. No live capture or build.
The Guardian archive is international.html and assets.txt (one URL per line,
bodies in assets/ by basename). Its inline styles and navigation and the recorded
JS bundles run unmodified; unrecorded polyfills, images, ads, etc. stay offline.
"""

import argparse
import hashlib
from html.parser import HTMLParser
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
from urllib.parse import urljoin, urlsplit
from site_recording import key, manifest, seed_home


TOOLS = Path(__file__).resolve().parent
URL = {
    'github': 'https://github.com/torvalds/linux',
    'guardian': 'https://www.theguardian.com/international',
    'react': 'https://react.dev/learn',
}
HOSTS = {
    'github': {'github.githubassets.com', 'avatars.githubusercontent.com'},
    'react': {'react.dev', 'fonts.googleapis.com', 'fonts.gstatic.com'},
}


class Dependencies(HTMLParser):
    """Do not bless a cache whose page scripts or screen styles have been evicted."""
    def __init__(self, site, html):
        super().__init__()
        self.site = site
        self.required = set()
        self.feed(html)
        self.close()

    def handle_starttag(self, tag, attrs):
        attrs = dict(attrs)
        if tag == 'script':
            if 'nomodule' in attrs:
                return  # The module-capable browser skips legacy fallback scripts.
            ref = attrs.get('src')
        elif tag == 'link' and attrs.get('rel') == 'stylesheet' and attrs.get('media') != 'print':
            ref = attrs.get('href')
        else:
            return
        if ref:
            url = urljoin(URL[self.site], ref)
            if self.site == 'guardian' and url.startswith('https://assets.guim.co.uk/polyfill.io/'):
                return  # Not part of the publisher's assets.txt recording.
            self.required.add(url)


def resources(site, source):
    if site == 'guardian':
        yield URL[site], source / 'international.html', 'text/html'
        for url in (source / 'assets.txt').read_text().splitlines():
            if not url.startswith('https://assets.guim.co.uk/') or not url.endswith('.js'):
                raise ValueError(f'unexpected Guardian asset: {url}')
            yield url, source / 'assets' / url.split('/')[-1], 'application/javascript'
        return
    allowed = {URL[site]}
    if site == 'react':
        html = (source / (key(URL[site]) + '.data')).read_text()
        allowed.update(url for url in Dependencies(site, html).required
                       if url.startswith('https://www.googletagmanager.com/gtag/js?'))
    for path in source.glob('*.meta'):
        meta = json.loads(path.read_text())
        url = meta['Url']
        if url not in allowed and urlsplit(url).hostname not in HOSTS[site]:
            continue
        if path.stem != key(url):  # Only plain URL GETs, not request-body aliases.
            continue
        body = path.with_suffix('.data')
        if meta['StatusCode'] != 200 or body.stat().st_size != meta['Size']:
            raise ValueError(f'incomplete response: {url}')
        yield url, body, meta['ContentType']


def freeze(root, site, source):
    target = root / site
    if target.exists():
        raise ValueError(f'{target} already frozen; use a new --root')
    root.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=root) as tmp:
        staging = Path(tmp) / site
        seed = staging / 'seed'
        seed.mkdir(parents=True)
        urls = set()
        for url, body, media in resources(site, source):
            if url in urls or not body.stat().st_size:
                raise ValueError(f'duplicate or empty response: {url}')
            urls.add(url)
            name = key(url)
            shutil.copyfile(body, seed / (name + '.data'))
            meta = dict(Url=url, EffectiveUrl=url, StatusCode=200, ContentType=media, Size=body.stat().st_size)
            (seed / (name + '.meta')).write_text(json.dumps(meta, separators=(',', ':')))
        if URL[site] not in urls:
            raise ValueError(f'missing {URL[site]} in {source}')
        html = (seed / (key(URL[site]) + '.data')).read_text()
        required = Dependencies(site, html).required
        if not required or required - urls:
            raise ValueError(f'missing page dependencies: {sorted(required - urls)}')
        data = manifest(seed)
        (staging / 'seed.tsv').write_bytes(data)
        staging.rename(target)
        print(f'FROZEN {target} responses={len(urls)} sha256={hashlib.sha256(data).hexdigest()}')


def replay(root, site):
    source = root / site
    recorded = (source / 'seed.tsv').read_bytes()
    with tempfile.TemporaryDirectory(prefix=f'replay-{site}-') as tmp:
        home = Path(tmp)
        seed = home / '.cache/browser-browser'
        env = seed_home(source, home)
        print(f'REPLAY {site} sha256={hashlib.sha256(recorded).hexdigest()} url={URL[site]}', flush=True)
        env.update(REPLAY_SITE=site, REPLAY_URL=URL[site],
                   FROZEN_HTML=str(seed / (key(URL[site]) + '.data')), REACT_REPLAY_MEMORY='1')
        env.setdefault('PROBE_APP', str(TOOLS.parent / 'app/bin/Debug/net10.0'))
        # Offline HTTP mode is not a sandbox. Deny network to FSI and its worker too.
        result = subprocess.run(['timeout', '-k', '5', '90', 'bwrap', '--die-with-parent',
                                 '--unshare-net', '--bind', '/', '/', '--dev', '/dev', '--', 'dotnet', 'fsi',
                                 str(TOOLS / 'react-replay.fsx')], env=env)
        print(f'{"PASS" if result.returncode == 0 else "FAIL"} {site} exit={result.returncode}', flush=True)
        return result.returncode == 0


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--root', type=Path, default=Path.home() / 'Dev/site-replay')
    commands = parser.add_subparsers(dest='command', required=True)
    capture = commands.add_parser('freeze')
    capture.add_argument('site', choices=URL)
    capture.add_argument('source', type=Path)
    run = commands.add_parser('run')
    run.add_argument('sites', nargs='+', choices=URL)
    args = parser.parse_args()
    status = 0
    for site in ([args.site] if args.command == 'freeze' else args.sites):
        try:
            if args.command == 'freeze':
                freeze(args.root, site, args.source)
            elif not replay(args.root, site):
                status = max(status, 1)
        except (OSError, KeyError, ValueError) as error:
            print(f'ERROR {site}: {error}', file=sys.stderr)
            status = 2
    return status


if __name__ == '__main__':
    sys.exit(main())
