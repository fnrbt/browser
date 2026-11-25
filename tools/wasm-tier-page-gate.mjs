// First-cut browser proof for WASM_TIER=baseline|cps.
//
// Usage (after building app/App.fsproj):
//   node tools/wasm-tier-page-gate.mjs app/bin/Debug/net10.0/App.dll
//   node tools/wasm-tier-page-gate.mjs app/bin/Debug/net10.0/App.dll --managed-only
//
// Each run serves tests/compat/test_wasm_tier.html on loopback, launches the
// real browser (`--browse`, optionally `--engine=vm`), and requires the page to
// report the tier this gate requested (passed as ?tier=). The page itself can
// no longer infer the tier by rejection: baseline now admits the decoder's
// integer divisions and wide table signatures. The independent witness is the
// compiler's own `[wasm-tier] selected=` trace on stderr, required in every
// installer; a silent baseline->CPS fallback emits the other tier and fails.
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
    // A page module starts on the baseline tier unless WASM_TIER says otherwise.
    { name: 'default', env: {}, expected: 'baseline' },
    { name: 'baseline', env: { WASM_TIER: 'baseline' }, expected: 'baseline' },
    { name: 'cps', env: { WASM_TIER: 'cps' }, expected: 'cps' },
];
// Each fixture reports the tier it inferred; the gate compares that to the
// tier it requested. The import fixture is separate so neither page grows past
// the module/instance quotas of the near-limit tier page.
const fixtures = [
    { name: 'tier', file: 'test_wasm_tier.html', prefix: 'WASM TIER PASS ' },
    { name: 'imports', file: 'test_wasm_import_tier.html', prefix: 'WASM IMPORT TIER PASS ' },
    // Asynchronous compilation settles in later timer tasks: a headless managed
    // browse runs page timers only with an event-loop budget.
    { name: 'async', file: 'test_wasm_async.html', prefix: 'WASM ASYNC PASS ',
      env: { BROWSER_WAIT_EVENT_LOOP_BUDGET_MS: '50' } },
];
// test_wasm_async.html fetches this for compileStreaming / instantiateStreaming.
const addWasm = Buffer.from('0061736d0100000001070160027f7f017f030201000707010361646400000a09010700200020016a0b', 'hex');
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

const PROMOTION = /^\[wasm-tier\] (promote|enter) (call|backedge) FuncId=(\d+)(?: site=(\d+))?\b/gm;

// Opt-in promotion cases (WASM-ROADMAP milestones 4 and 5). Each fixture is run
// with promotion off and with exactly one hot trigger enabled, under both
// installers, and must report the same behavioral digest in both runs. The
// compiler's `[wasm-tier] enter ...` line is the independent witness that the
// optimized body actually executed; a publication line alone does not pass.
const promotionCases = [
    { fixture: { name: 'promote', file: 'test_wasm_promote.html',
                 source: await readFile(join(here, '..', 'tests', 'compat', 'test_wasm_promote.html')) },
      mode: 'off', report: 'WASM PROMOTE PASS off:2364:53:53:11',
      env: { WASM_TIER: 'baseline' }, trace: 'none' },
    { fixture: { name: 'promote', file: 'test_wasm_promote.html',
                 source: await readFile(join(here, '..', 'tests', 'compat', 'test_wasm_promote.html')) },
      mode: 'call', report: 'WASM PROMOTE PASS call:2364:53:53:11',
      env: { WASM_TIER: 'baseline', WASM_HOT_CALL: '12' },
      trace: 'enter', kind: 'call', func: 1 },
    { fixture: { name: 'osr', file: 'test_wasm_osr.html',
                 source: await readFile(join(here, '..', 'tests', 'compat', 'test_wasm_osr.html')) },
      mode: 'off', report: 'WASM OSR PASS off:-95:1:1:170:4294967265:2097151',
      env: { WASM_TIER: 'baseline' }, trace: 'none' },
    { fixture: { name: 'osr', file: 'test_wasm_osr.html',
                 source: await readFile(join(here, '..', 'tests', 'compat', 'test_wasm_osr.html')) },
      mode: 'backedge', report: 'WASM OSR PASS backedge:-95:1:1:170:4294967265:2097151',
      env: { WASM_TIER: 'baseline', WASM_HOT_BACKEDGE: '8' },
      trace: 'enter', kind: 'backedge', func: 1, site: 0 },
];

function runPage(job) {
    // job: { fixture, installer, label, query, env, expectedReport, tier }
    // `tier` is the expected WASM_TIER selection (always 'baseline' for
    // promotion jobs); `expectedReport` is an exact page string.
    const { fixture, installer, label, expectedReport } = job;
    return new Promise((ok, fail) => {
        let reported = null;
        const server = createServer((req, res) => {
            const path = req.url.split('?')[0];
            if (req.method === 'GET' && (path === '/' || path === '/index.html')) {
                res.writeHead(200, { 'Content-Type': 'text/html' }).end(fixture.source);
            } else if (req.method === 'GET' && path === '/add.wasm') {
                res.writeHead(200, { 'Content-Type': 'application/wasm' }).end(addWasm);
            } else if (req.method === 'POST' && path === '/result') {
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
            const url = 'http://127.0.0.1:' + server.address().port + '/' + job.query;
            const env = { ...process.env, ...(job.fixture.env || {}), ...job.env, WASM_TIER_TRACE: '1' };
            if (job.unsetTier) delete env.WASM_TIER;
            for (const flag of ['WASM_HOT_CALL', 'WASM_HOT_BACKEDGE']) {
                if (!(flag in job.env)) delete env[flag];
            }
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
                finish(new Error(installer + '/' + label + ' timed out'));
            }, 90000);
            child.stderr.on('data', chunk => { stderr += chunk; if (stderr.length > 65536) stderr = stderr.slice(-65536); });
            child.once('error', error => finish(error));
            child.once('close', code => {
                if (code !== 0) return finish(new Error(installer + '/' + label + ' browser exited ' + code + '\n' + stderr));
                if (reported !== expectedReport) {
                    return finish(new Error(installer + '/' + label + ' page reported ' + JSON.stringify(reported)
                        + ', expected ' + JSON.stringify(expectedReport) + '\n' + stderr));
                }
                // The compiler's own selection line proves which tier ran. It
                // must be present and must never name the other tier.
                if (!stderr.includes('[wasm-tier] selected=' + job.tier)) {
                    return finish(new Error(installer + '/' + label + ' emitted no selected=' + job.tier
                        + ' trace line\n' + stderr));
                }
                for (const other of ['baseline', 'cps']) {
                    if (other !== job.tier && stderr.includes('[wasm-tier] selected=' + other)) {
                        return finish(new Error(installer + '/' + label + ' also emitted selected=' + other
                            + ' (silent tier fallback)\n' + stderr));
                    }
                }
                // Independent execution witness: publication is not enough.
                const events = [...stderr.matchAll(PROMOTION)].map(m => ({
                    verb: m[1], kind: m[2], func: Number(m[3]),
                    site: m[4] === undefined ? null : Number(m[4]),
                }));
                const enters = events.filter(e => e.verb === 'enter');
                const promotes = events.filter(e => e.verb === 'promote');
                if (job.trace === undefined) {
                    // Tier/import jobs make no promotion claim.
                } else if (job.trace === 'none') {
                    if (promotes.length || enters.length) {
                        return finish(new Error(installer + '/' + label + ' promoted while disabled: '
                            + JSON.stringify(events) + '\n' + stderr));
                    }
                } else {
                    if (!enters.length) {
                        return finish(new Error(installer + '/' + label + ' never entered optimized code (no [wasm-tier] enter line)\n' + stderr));
                    }
                    if (promotes.length === 0) {
                        return finish(new Error(installer + '/' + label + ' entered optimized code but published nothing\n' + stderr));
                    }
                    for (const event of enters) {
                        if (event.kind !== job.kind || event.func !== job.func
                            || (job.site !== undefined && event.site !== job.site)) {
                            return finish(new Error(installer + '/' + label + ' entered the wrong site: '
                                + JSON.stringify(event) + '\n' + stderr));
                        }
                    }
                }
                console.log('PASS wasm tier page ' + fixture.name + ' ' + installer + ' ' + label);
                finish(null);
            });
        });
    });
}

try {
    for (const installer of installers) {
        for (const tier of tiers) {
            for (const fixture of fixtures) {
                await runPage({
                    fixture, installer, label: tier.name,
                    query: '?tier=' + tier.expected,
                    env: tier.env, expectedReport: fixture.prefix + tier.expected,
                    tier: tier.expected, unsetTier: tier.name === 'default',
                });
            }
        }
        // Promotion fixtures are a separate matrix: baseline tier only, one
        // hot trigger at a time, off vs on.
        for (const job of promotionCases) {
            await runPage({
                fixture: job.fixture, installer,
                label: job.fixture.name + '-' + job.mode,
                query: '?mode=' + job.mode,
                env: job.env, expectedReport: job.report, tier: 'baseline',
                trace: job.trace, kind: job.kind, func: job.func, site: job.site,
            });
        }
    }
    console.log('PASS wasm tier page gate (' + installers.join(',') + ')');
} finally {
    await rm(out, { recursive: true, force: true });
}
