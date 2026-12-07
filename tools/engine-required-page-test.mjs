// tools/heavy.sh -t 180 -m 4 node tools/engine-required-page-test.mjs <App.dll>
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {mkdtemp, writeFile, rm} from 'node:fs/promises';
import {createServer} from 'node:http';
import {tmpdir} from 'node:os';
import {join, resolve} from 'node:path';

let pageOpened = false;
const server = createServer((req, res) => {
    pageOpened = true;
    res.writeHead(200, {'Content-Type': 'text/html'}).end('<!doctype html><title>Unexpected navigation</title>');
});
const dir = await mkdtemp(join(tmpdir(), 'engine-required-'));
try {
    const snapshot = join(dir, 'unusable.snap');
    await writeFile(snapshot, 'not a snapshot');
    await new Promise((ok, fail) => { server.once('error', fail); server.listen(0, '127.0.0.1', ok); });
    const child = spawn('dotnet', [resolve(process.argv[2]), '--browse',
        `http://127.0.0.1:${server.address().port}/`, '--out', dir], {
        env: {...process.env, JS_SNAPSHOT_LOAD: snapshot, JS_SNAPSHOT_REQUIRED: '0'}, stdio: ['ignore', 'pipe', 'pipe']
    });
    let log = '';
    for (const stream of [child.stdout, child.stderr]) stream.on('data', chunk => { log += chunk; });
    const timer = setTimeout(() => child.kill('SIGKILL'), 150000);
    try {
        const code = await new Promise((ok, fail) => { child.once('error', fail); child.once('close', ok); });
        assert.equal(code, 3, log.slice(-4000));
        assert.match(log, /\[engine-vm\] ERROR: engine image unusable:/);
        assert.ok(!pageOpened, 'browser navigated without an engine image: ' + log.slice(-4000));
        console.log('PASS unusable engine snapshot: browser refused to open the page');
    } finally { clearTimeout(timer); }
} finally { server.closeAllConnections(); server.close(); await rm(dir, {recursive: true, force: true}); }
