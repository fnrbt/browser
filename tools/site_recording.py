"""Frozen response format shared by site replay and rendering parity."""
import hashlib
import json
import os
from pathlib import Path
import shutil


def key(url):
    return hashlib.sha256(url.encode()).hexdigest()


def manifest(seed):
    # Same URL<TAB>SHA256 format as the historical Quick Start seed.tsv.
    rows = []
    for path in seed.glob('*.meta'):
        url = json.loads(path.read_text())['Url']
        if path.stem != key(url):
            raise ValueError(f'wrong HTTP cache key for {url}')
        with path.with_suffix('.data').open('rb') as body:
            digest = hashlib.file_digest(body, 'sha256').hexdigest()
        rows.append(f'{url}\t{digest}\n')
    return ''.join(sorted(rows)).encode()


def seed_home(source, home):
    # The browser updates LastAccessed. Don't hardlink the frozen cache.
    seed = Path(home) / '.cache/browser-browser'
    shutil.copytree(source / 'seed', seed)
    recorded = (source / 'seed.tsv').read_bytes()
    if not recorded or manifest(seed) != recorded:
        raise ValueError(f'changed response set in {source}')
    env = dict(os.environ, HOME=str(home), DOTNET_CLI_HOME=str(home), DOTNET_NOLOGO='1',
               DOTNET_CLI_TELEMETRY_OPTOUT='1', DOTNET_PROCESSOR_COUNT='4',
               XDG_CACHE_HOME=str(seed.parent), XDG_DATA_HOME=str(Path(home) / '.local/share'),
               XDG_CONFIG_HOME=str(Path(home) / '.config'), BROWSER_HTTP_CACHE_MODE='offline',
               BROWSER_HTTP_TRACE_MODE='')
    capture_path = source / 'capture.json'
    if capture_path.exists():
        try:
            capture = json.loads(capture_path.read_text())
            recorded = capture.get('recorded')
            if isinstance(recorded, (int, float)) and recorded > 0:
                env['BROWSER_REPLAY_DATE_MS'] = str(round(float(recorded) * 1000))
        except (OSError, ValueError, TypeError):
            pass
    if 'DOTNET_ROOT' not in env and os.path.isdir('/home/dizzy/.dotnet'):
        env['DOTNET_ROOT'] = '/home/dizzy/.dotnet'
    return env
