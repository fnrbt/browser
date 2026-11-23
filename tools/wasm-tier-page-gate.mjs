// First-cut browser proof for WASM_TIER=baseline|cps.
//
// Usage (after building app/App.fsproj):
//   node tools/wasm-tier-page-gate.mjs app/bin/Debug/net10.0/App.dll
//   node tools/wasm-tier-page-gate.mjs app/bin/Debug/net10.0/App.dll --managed-only
//
// Each run serves tests/compat/test_wasm_tier.html on loopback, launches the
// real browser (`--browse`, optionally `--engine=vm`), and requires the page to
// report the tier this gate requested. The page infers the tier from a valid
// `i32.div_s` module that the first-cut baseline emitter must reject. Therefore
// a silent baseline->CPS fallback reports `WASM TIER PASS cps` under the
// baseline run and fails here; identical results alone could not show that.
//
// Success lines: PASS wasm tier page <managed|typed-vm> default|baseline|cps
// Exit 0 only when every requested combination passed.
import { spawn } from 'node:child_process';
import { access, mkdtemp, readFile, rm } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const app = resolve(process.argv[2] ?? 'app/bin/Debug/net10.0/App.dll');
const flags = new Set(process.argv.slice(3));
const installers = flags.has('--typed-only') ? ['typed-vm']
    : flags.has('--managed-only') ? ['managed'] : ['managed', 'typed-vm'];
const tiers = [
    { name: 'default', env: {}, expected: 'cps' },
    { name: 'baseline', env: { WASM_TIER: 'baseline' }, expected: 'baseline' },
    { name: 'cps', env: { WASM_TIER: 'cps' }, expected: 'cps' },
];
// Each fixture reports the tier it inferred; the gate compares that to the
// tier it requested. The import fixture is separate so neither page grows past
// the module/instance quotas of the near-limit tier page.
const fixtures = [
    { name: 'tier', file: 'test_wasm_tier.html', prefix: 'WASM TIER PASS ' },
    { name: 'imports', file: 'test_wasm_import_tier.html', prefix: 'WASM IMPORT TIER PASS ' },
];
for (const fixture of fixtures) {
    fixture.source = await readFile(join(here, '..', 'tests', 'compat', fixture.file));
}
const out = await mkdtemp(join(tmpdir(), 'wasm-tier-page-'));

if (installers.includes('typed-vm')) {
    // Existence only: the engine snapshot is tens of MB.
    const snapshot = join(dirname(app), 'js-runtime-blv4.fsharp+javascript.snap');
    try { await access(snapshot); }
    catch {
        throw new Error('Typed VM run needs the engine snapshot built with '
            + '`dotnet build app/App.fsproj -p:EngineSnapshot=true`: ' + snapshot);
    }
}

function runPage(fixture, installer, tier) {
    return new Promise((ok, fail) => {
        let reported = null;
        const server = createServer((req, res) => {
            if (req.method === 'GET' && (req.url === '/' || req.url === '/index.html')) {
                res.writeHead(200, { 'Content-Type': 'text/html' }).end(fixture.source);
            } else if (req.method === 'POST' && req.url === '/result') {
                const chunks = [];
                let size = 0;
                req.on('data', chunk => {
                    size += chunk.length;
                    if (size <= 4096) chunks.push(chunk);
                });
                req.on('end', () => {
                    reported = Buffer.concat(chunks).toString();
                    res.writeHead(204).end();
                });
            } else {
                res.writeHead(404).end();
            }
        });
        server.once('error', fail);
        server.listen(0, '127.0.0.1', () => {
            const url = 'http://127.0.0.1:' + server.address().port + '/';
            const env = { ...process.env, ...tier.env, WASM_TIER_TRACE: '1' };
            if (tier.name === 'default') delete env.WASM_TIER;
            const args = ['--browse', url, '--out', out, '--wait', '6000'];
            if (installer === 'typed-vm') args.unshift('--engine=vm');
            const child = spawn('dotnet', [app, ...args], { env });
            let stderr = '';
            let settled = false;
            const finish = error => {
                if (settled) return;
                settled = true;
                clearTimeout(timer);
                server.closeAllConnections();
                server.close();
                if (error) fail(error); else ok();
            };
            const timer = setTimeout(() => {
                child.kill('SIGKILL');
                finish(new Error(installer + '/' + tier.name + ' timed out'));
            }, 90000);
            child.stderr.on('data', chunk => { stderr += chunk; if (stderr.length > 65536) stderr = stderr.slice(-65536); });
            child.once('error', error => finish(error));
            child.once('close', code => {
                const expected = fixture.prefix + tier.expected;
                if (code !== 0) return finish(new Error(installer + '/' + tier.name + ' browser exited ' + code + '\n' + stderr));
                if (reported !== expected) {
                    return finish(new Error(installer + '/' + tier.name + ' page reported ' + JSON.stringify(reported)
                        + ', expected ' + JSON.stringify(expected) + '\n' + stderr));
                }
                // The managed browser compiles in-process, so the compiler's own
                // selection line is a second, independent witness that the path
                // that emitted was the forced one (and not CPS).
                if (installer === 'managed') {
                    if (!stderr.includes('[wasm-tier] selected=' + tier.expected)) {
                        return finish(new Error(installer + '/' + tier.name + ' emitted no selected=' + tier.expected
                            + ' trace line\n' + stderr));
                    }
                    for (const other of ['baseline', 'cps']) {
                        if (other !== tier.expected && stderr.includes('[wasm-tier] selected=' + other)) {
                            return finish(new Error(installer + '/' + tier.name + ' also emitted selected=' + other
                                + ' (silent tier fallback)\n' + stderr));
                        }
                    }
                }
                console.log('PASS wasm tier page ' + fixture.name + ' ' + installer + ' ' + tier.name);
                finish(null);
            });
        });
    });
}

try {
    for (const installer of installers) {
        for (const tier of tiers) {
            for (const fixture of fixtures) await runPage(fixture, installer, tier);
        }
    }
    console.log('PASS wasm tier page gate (' + installers.join(',') + ')');
} finally {
    await rm(out, { recursive: true, force: true });
}
