// tools/heavy.sh -t 180 -m 4 node tools/engine-fallback-page-test.mjs <App.dll>
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {mkdtemp, writeFile, readdir, rm} from 'node:fs/promises';
import {createServer} from 'node:http';
import {tmpdir} from 'node:os';
import {join, resolve} from 'node:path';

let pageOpened = false, scriptRan = false;
const server = createServer((req, res) => {
    if (req.url === '/') {
        pageOpened = true;
        res.writeHead(200, {'Content-Type': 'text/html'}).end(
            '<!doctype html><title>Fallback page</title><body>Fallback page<script>fetch("/script-ran")</script></body>');
    } else if (req.url === '/script-ran') {
        scriptRan = true;
        res.end('ok');
    } else res.writeHead(404).end();
});
const dir = await mkdtemp(join(tmpdir(), 'engine-fallback-'));
try {
    const snapshot = join(dir, 'unusable.snap');
    await writeFile(snapshot, 'not a snapshot');
    await new Promise((ok, fail) => { server.once('error', fail); server.listen(0, '127.0.0.1', ok); });
    const out = join(dir, 'renders');
    const child = spawn('dotnet', [resolve(process.argv[2]), '--engine=vm', '--browse',
        `http://127.0.0.1:${server.address().port}/`, '--wait', '2000', '--out', out], {
        env: {...process.env, JS_SNAPSHOT_LOAD: snapshot, JS_SNAPSHOT_REQUIRED: '0'}, stdio: ['ignore', 'pipe', 'pipe']
    });
    let log = '';
    for (const stream of [child.stdout, child.stderr]) stream.on('data', chunk => { log += chunk; });
    const timer = setTimeout(() => child.kill('SIGKILL'), 150000);
    try {
        const code = await new Promise((ok, fail) => { child.once('error', fail); child.once('close', ok); });
        assert.equal(code, 0, log.slice(-4000));
        assert.match(log, /engine image unusable:.*using \.NET engine/);
        assert.doesNotMatch(log, /Invalid engine worker readiness message/);
        assert.ok(pageOpened, 'browser did not request the page: ' + log.slice(-4000));
        assert.ok(scriptRan, 'page script did not run: ' + log.slice(-4000));
        assert.ok((await readdir(out)).some(name => name.endsWith('.png')), 'page was not rendered');
        console.log('PASS unusable engine snapshot: .NET opened, scripted and rendered the page');
    } finally { clearTimeout(timer); }
} finally { server.closeAllConnections(); server.close(); await rm(dir, {recursive: true, force: true}); }
