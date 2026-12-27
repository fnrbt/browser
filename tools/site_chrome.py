"""Capture public, anonymous GET responses. Replay them, not the live site, for references."""
from hashlib import sha256
import ipaddress
import json
from pathlib import Path
import socket
import tempfile
import time
from urllib.parse import urlsplit

from playwright.sync_api import Error, sync_playwright

from site_recording import key, manifest


# Keep the cache's plain GET representation. Never persist cookies, request headers or POST data.
HEADERS = {'content-type', 'content-language', 'access-control-allow-origin',
           'access-control-allow-credentials', 'cross-origin-resource-policy',
           'cross-origin-opener-policy', 'cross-origin-embedder-policy',
           'content-security-policy', 'referrer-policy', 'x-content-type-options', 'x-frame-options'}


def capture(browser, url, target):
    origins = {}
    responses = {}
    rejected = []
    size = 0

    def allow(route):
        request = route.request
        addr = urlsplit(request.url)
        hostname = addr.hostname
        if (not hostname or addr.scheme not in ('http', 'https') or addr.port not in (None, 80, 443)
                or request.method != 'GET' or request.resource_type == 'media' or len(responses) >= 500):
            rejected.append(request.url)
            return route.abort()
        if hostname not in origins:
            try:
                origins[hostname] = all(ipaddress.ip_address(row[4][0]).is_global
                                        for row in socket.getaddrinfo(hostname, 443))
            except socket.gaierror:
                origins[hostname] = False
        if not origins[hostname]:
            rejected.append(request.url)
            return route.abort()
        route.continue_()

    def finished(request):
        nonlocal size
        if request.method != 'GET' or request.url in responses or not request.url.startswith(('http:', 'https:')):
            return
        try:
            response = request.response()
            if not response or response.status in (301, 302, 303, 307, 308):
                return  # Store the final decoded body below, including its redirect aliases.
            if size >= 48 * 1024**2 or request.sizes()['responseBodySize'] > 8 * 1024**2:
                rejected.append(request.url)
                return
            body = response.body()
            headers = {k: v for k, v in response.headers.items() if k in HEADERS}
            size += len(body)
            current = request
            while current:
                responses.setdefault(current.url, (request.url, response.status, headers, body))
                current = current.redirected_from
        except Error:
            rejected.append(request.url)

    # Collect lazy and responsive resources for both viewports into one URL-keyed recording.
    for width, height in [(1280, 720), (390, 844)]:
        ctx = browser.new_context(viewport=dict(width=width, height=height), service_workers='block',
                                  color_scheme='light', accept_downloads=False)
        try:
            ctx.route('**/*', allow)
            ctx.route_web_socket('**/*', lambda ws: ws.close())
            ctx.on('requestfinished', finished)
            page = ctx.new_page()
            try:
                main = page.goto(url, wait_until='domcontentloaded', timeout=15000)
            except Error:
                if url not in responses:
                    raise
                main = None
            if main and not main.ok:
                raise ValueError(f'HTTP {main.status} {main.url}')
            page.wait_for_timeout(700)
            page.mouse.wheel(0, 200)
            page.wait_for_timeout(400)
            if url not in responses or responses[url][1] != 200 or 'html' not in responses[url][2].get('content-type', ''):
                raise ValueError(f'missing successful HTML for {url}')
        finally:
            ctx.close()
    with tempfile.TemporaryDirectory(dir=target.parent) as tmp:
        source = Path(tmp) / 'recording'
        seed = source / 'seed'
        seed.mkdir(parents=True)
        for address, (effective, status, headers, body) in responses.items():
            meta = dict(Url=address, EffectiveUrl=effective, StatusCode=status,
                        ContentType=headers.get('content-type', ''), Size=len(body), Headers=headers)
            path = seed / key(address)
            path.with_suffix('.meta').write_text(json.dumps(meta, separators=(',', ':')))
            path.with_suffix('.data').write_bytes(body)
        (source / 'seed.tsv').write_bytes(manifest(seed))
        (source / 'capture.json').write_text(json.dumps(dict(chrome=browser.version, url=url,
            recorded=time.time(), responses=len(responses), excluded=rejected), indent=2))
        source.rename(target)
    return dict(responses=len(responses), excluded=len(rejected), bytes=size)


def reference(browser, url, source, out, width, height, probe):
    seed = source / 'seed'
    errors, console, missed = [], [], []

    def respond(route):
        req = route.request
        path = seed / key(req.url)
        if req.method != 'GET' or not path.with_suffix('.meta').exists():
            missed.append(req.url)
            return route.abort()
        meta = json.loads(path.with_suffix('.meta').read_text())
        if meta['EffectiveUrl'] != req.url:
            return route.fulfill(status=302, headers={'location': meta['EffectiveUrl']})
        route.fulfill(status=meta['StatusCode'], headers=meta['Headers'], body=path.with_suffix('.data').read_bytes())

    ctx = browser.new_context(viewport=dict(width=width, height=height), service_workers='block',
                              color_scheme='light', accept_downloads=False)
    try:
        ctx.route('**/*', respond)
        page = ctx.new_page()
        page.on('pageerror', lambda err: errors.append(str(err)))
        page.on('console', lambda msg: console.append([msg.type, msg.text[:2048]]))
        page.set_default_timeout(15000)
        start = time.monotonic()
        # Playwright routes only the first URL in a redirect chain. Start at
        # the final document URL, the base used by the browser's cached response.
        document = json.loads((seed / key(url)).with_suffix('.meta').read_text())
        page.goto(document['EffectiveUrl'], wait_until='domcontentloaded')
        page.wait_for_timeout(700)
        stages = {}
        for name in ['initial', 'key', 'scroll1']:
            if name == 'key':
                page.keyboard.press('Tab')
                page.wait_for_timeout(100)
            if name == 'scroll1':
                page.evaluate('window.scrollBy({top:200,behavior:"instant"})')
                page.wait_for_timeout(100)
            page.screenshot(path=out / f'chrome-{name}.png')
            stages[name] = json.loads(page.evaluate(probe))
        return dict(stages=stages, elapsed_ms=round((time.monotonic()-start)*1000), errors=errors,
                    console=console, misses=missed, chrome=browser.version)
    finally:
        ctx.close()


def chrome(args, jobs, probe):
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(executable_path=args.chrome, headless=True,
            args=['--disable-background-networking', '--disable-dev-shm-usage'])
        for site, url, source, out, width, height in jobs:
            try:
                if args.mode == 'capture':
                    if source.exists():
                        raise FileExistsError(f'already recorded: {source}')
                    result = capture(browser, url, source)
                else:
                    if manifest(source / 'seed') != (source / 'seed.tsv').read_bytes():
                        raise ValueError('recording changed')
                    result = reference(browser, url, source, out, width, height, probe)
                    result['recording'] = sha256((source / 'seed.tsv').read_bytes()).hexdigest()
                    (out / 'chrome.json').write_text(json.dumps(result, indent=2))
                yield dict(site=site, width=width, status='ok', **{k: v for k, v in result.items()
                           if k not in ('console', 'stages', 'misses', 'errors')})
            except (OSError, ValueError, Error) as exc:
                yield dict(site=site, width=width, status='error', error=str(exc)[:500])
                if not browser.is_connected():
                    raise
        browser.close()
