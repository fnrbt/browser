// First-cut browser proof for WASM_TIER=baseline|cps.
//
// Usage (after building app/App.fsproj):
//   node tools/wasm-tier-page-gate.mjs app/bin/Debug/net10.0/App.dll
//
// Each run serves tests/compat/test_wasm_tier.html on loopback, launches the
// browser (`--browse`), and requires the page to report the tier this gate
// requested (passed as ?tier=). The page can no longer infer the tier by
// rejection: baseline now admits the decoder's integer divisions and wide table
// signatures. Every run requires the compiler's own `[wasm-tier] selected=`
// trace on stderr; a silent baseline->CPS fallback emits the other tier and fails.
// Exit 0 only when every requested combination passed.
import { spawn } from 'node:child_process';
import { access, mkdtemp, readFile, rm } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const app = resolve(process.argv[2] ?? 'app/bin/Debug/net10.0/App.dll');
if (process.argv.length > 3) throw new Error('Usage: node tools/wasm-tier-page-gate.mjs [App.dll]');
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
    { name: 'async', file: 'test_wasm_async.html', prefix: 'WASM ASYNC PASS ' },
];
// test_wasm_async.html fetches this for compileStreaming / instantiateStreaming.
const addWasm = Buffer.from('0061736d0100000001070160027f7f017f030201000707010361646400000a09010700200020016a0b', 'hex');
for (const fixture of fixtures) {
    fixture.source = await readFile(join(here, '..', 'tests', 'compat', fixture.file));
}
const out = await mkdtemp(join(tmpdir(), 'wasm-tier-page-'));

// Existence only: the engine snapshot is tens of MB.
const snapshot = join(dirname(app), 'js-runtime-blv4.fsharp+javascript.snap');
try { await access(snapshot); }
catch {
    throw new Error('The VM needs the engine snapshot built with '
        + '`dotnet build app/App.fsproj -p:EngineSnapshot=true`: ' + snapshot);
}

const PROMOTION = /^\[wasm-tier\] (promote|enter) (call|backedge) FuncId=(\d+)(?: site=(\d+))?\b/gm;

// Isolated promotion controls. Each fixture is run
// with promotion off and with exactly one hot trigger enabled, and must
// report the same behavioral digest in both runs. The compiler's
// `[wasm-tier] enter ...` line is the independent witness that the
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

// step(i) increments a global and returns 3*i+1. run(n) calls step
// from n down to 1 in a single loop. count() reads the global so a replay
// across the live transfer cannot hide behind a correct final sum.
const loopModule = Buffer.from(
    '0061736d01000000010a0260017f017f6000017f0304030000010606017f0141000b070f020372756e000105636f756e740002' +
    '0a34031100230041016a2400200041036c41016a0b1b01017f03402001200010006a2101200041016b22000d000b20010b040023000b', 'hex');
const jsTransitions = await readFile(join(here, '..', 'tests', 'bench', 'b4_tier_transitions.js'), 'utf8');
const paired = {
    name: 'paired',
    source: `<!doctype html><script>
${jsTransitions}
var code = new Uint8Array([${loopModule.join(',')}]);
var functions = new WebAssembly.Instance(new WebAssembly.Module(code), {}).exports;
var answer = functions.run(25000);
fetch('/result', {method:'POST', body:[checksum,total,state.entries,state.steps,state.exits,answer,functions.count()].join(':')});
</script>`,
};

function runPage(job) {
    // job: { fixture, label, query, env, expectedReport, tier }
    // `tier` is the expected WASM_TIER selection (always 'baseline' for
    // promotion jobs); `expectedReport` is an exact page string.
    const { fixture, label, expectedReport } = job;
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
            const env = { ...process.env, ...job.env, WASM_TIER_TRACE: '1' };
            if (job.unsetTier) delete env.WASM_TIER;
            for (const flag of ['WASM_HOT_CALL', 'WASM_HOT_BACKEDGE']) {
                if (!(flag in job.env)) delete env[flag];
            }
            const child = spawn('dotnet', [app, '--browse', url, '--out', out, '--wait', '6000'], { env });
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
                finish(new Error(label + ' timed out'));
            }, 90000);
            child.stderr.on('data', chunk => { stderr += chunk; if (stderr.length > 65536) stderr = stderr.slice(-65536); });
            child.once('error', error => finish(error));
            child.once('close', code => {
                if (code !== 0) return finish(new Error(label + ' browser exited ' + code + '\n' + stderr));
                if (reported !== expectedReport) {
                    return finish(new Error(label + ' page reported ' + JSON.stringify(reported)
                        + ', expected ' + JSON.stringify(expectedReport) + '\n' + stderr));
                }
                // The compiler's own selection line proves which tier ran. It
                // must be present and must never name the other tier.
                if (!stderr.includes('[wasm-tier] selected=' + job.tier)) {
                    return finish(new Error(label + ' emitted no selected=' + job.tier
                        + ' trace line\n' + stderr));
                }
                for (const other of ['baseline', 'cps']) {
                    if (other !== job.tier && stderr.includes('[wasm-tier] selected=' + other)) {
                        return finish(new Error(label + ' also emitted selected=' + other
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
                if (job.trace === 'paired') {
                    for (const [kind, func] of [['call', 0], ['backedge', 1]]) {
                        if (!enters.some(e => e.kind === kind && e.func === func) ||
                            !stderr.includes('[tier-enter] ' + kind + ' FuncId=')) {
                            return finish(new Error(label + ' missing JS or Wasm ' + kind + ' entry\n' + stderr));
                        }
                    }
                } else if (job.trace === undefined) {
                    // Tier/import jobs make no promotion claim.
                } else if (job.trace === 'none') {
                    if (promotes.length || enters.length || (fixture === paired && stderr.includes('[tier-enter] '))) {
                        return finish(new Error(label + ' promoted while disabled: '
                            + JSON.stringify(events) + '\n' + stderr));
                    }
                } else {
                    if (!enters.length) {
                        return finish(new Error(label + ' never entered optimized code (no [wasm-tier] enter line)\n' + stderr));
                    }
                    if (promotes.length === 0) {
                        return finish(new Error(label + ' entered optimized code but published nothing\n' + stderr));
                    }
                    for (const event of enters) {
                        if (event.kind !== job.kind || event.func !== job.func
                            || (job.site !== undefined && event.site !== job.site)) {
                            return finish(new Error(label + ' entered the wrong site: '
                                + JSON.stringify(event) + '\n' + stderr));
                        }
                    }
                }
                console.log('PASS wasm tier page ' + fixture.name + ' ' + label);
                finish(null);
            });
        });
    });
}

try {
    for (const tier of tiers) {
        for (const fixture of fixtures) {
            await runPage({
                fixture, label: tier.name,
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
            fixture: job.fixture, label: job.fixture.name + '-' + job.mode,
            query: '?mode=' + job.mode,
            env: job.env, expectedReport: job.report, tier: 'baseline',
            trace: job.trace, kind: job.kind, func: job.func, site: job.site,
        });
    }
    // Both language packs in the same document. Wasm uses the actual page
    // policy, not lowered test thresholds. Exercise the JS entry controls too.
    for (const enabled of [false, true]) {
        await runPage({
            fixture: paired, label: enabled ? 'automatic' : 'baseline', query: '',
            env: enabled ? {JS_HOT_TIER:'1', JS_HOT_CALL:'30', JS_HOT_BACKEDGE:'30', JS_HOT_TIER_SYNC:'1', JS_TIER_TRACE:'1'}
                         : {JS_HOT_TIER:'0', JS_TIER_TRACE:'1', WASM_TIER:'baseline'},
            expectedReport: '2005000:25161756:1:8192:1:937562500:25000',
            tier: 'baseline', unsetTier: enabled, trace: enabled ? 'paired' : 'none',
        });
    }
    console.log('PASS wasm tier page gate');
} finally {
    await rm(out, { recursive: true, force: true });
}
