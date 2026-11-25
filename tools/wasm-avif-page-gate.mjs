// Run under tools/heavy.sh: node tools/wasm-avif-page-gate.mjs <App.dll> <extracted @jsquash/avif package>
// Positive control: append --chrome-reference and pass an isolated headless Chrome executable instead of App.dll.
// Ordinary page (the product path): append --typed-vm and pass App.dll with a matching engine snapshot. The
// browser loads the page like any other: the package's glue fetches the decoder and the document process compiles
// it in-process, off the page's thread (WebAssembly.instantiateStreaming), on the tier the browser chooses.
// --tier=baseline|cps|tierup forces one (tierup: baseline first, hot functions and loops to CPS; WASM_HOT_CALL
// and WASM_HOT_BACKEDGE from the environment, default 2000 and 20000). --runs=N repeats the browser N times
// and prints medians. Reported: compile_ms (the document's [wasm-page] compile line), first_decode_ms (the
// page's first decode() call: fetch of the binary, compile, instantiate and decode), second_decode_ms (a warm
// decode of the same image) and combined_ms = first_decode_ms (time to the first decoded image).
// Test harness only (append --harness to --typed-vm): the host prepares the module before the page runs, in a
// bounded child process (or, with --in-process, in the browser process), and the page links those units.
// Allow 12 min for the bounded cold compile.
// Baseline-only proof: append --typed-vm --harness --baseline-only. Both the cold producer and the document
// worker are forced to WASM_TIER=baseline with WASM_TIER_TRACE=1; the gate requires the prepared
// artifact to be tier-tagged baseline, requires the consumer to link those prepared units (not a
// fresh in-process compile), and fails on any selected=cps line. Typed runs time cold compilation
// plus the first package decode (including prepared linking, excluding browser startup and input fetch).
// In-process compile: append --typed-vm --in-process. The browser process compiles the module itself
// (--vm-inproc-wasm) with its own runtime settings instead of the bounded child; set WASM_COMPILE_PROFILE=1
// for the compile's CPU/GC pause/memory lines and WASM_INPROC_REPEAT=2 for a warm second compile. The gate
// samples the browser process's RSS (peak, and 5 s after the page passed).
// The browser loads the unmodified package. The server only serves inputs and hashes posted pixels.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { access, mkdtemp, readFile, rm } from 'node:fs/promises';
import { readFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { createInterface } from 'node:readline';
import { dirname, join, resolve } from 'node:path';

const flags = process.argv.slice(4);
for (const flag of flags) {
    if (!['--typed-vm', '--baseline-only', '--chrome-reference', '--in-process', '--harness'].includes(flag)
        && !/^--tier=(baseline|cps|tierup)$/.test(flag) && !/^--runs=\d+$/.test(flag))
        throw Error('Unknown option ' + flag);
}
if (new Set(flags).size !== flags.length) throw Error('Duplicate option');
const reference = flags.includes('--chrome-reference');
const baselineOnly = flags.includes('--baseline-only');
const typed = flags.includes('--typed-vm') || baselineOnly;
const harness = flags.includes('--harness');
if (reference && typed) throw Error('--chrome-reference cannot be combined with a typed mode');
if (baselineOnly && !harness) throw Error('--baseline-only requires --typed-vm --harness');
const inProcess = flags.includes('--in-process');
if (inProcess && !harness) throw Error('--in-process requires --typed-vm --harness');
if (harness && !flags.includes('--typed-vm')) throw Error('--harness requires --typed-vm');
const page = typed && !harness;
const tierFlag = flags.find(f => f.startsWith('--tier='));
const tier = tierFlag ? tierFlag.slice(7) : null;
if (tier && !page) throw Error('--tier applies to the ordinary page (--typed-vm without --harness)');
const runsFlag = flags.find(f => f.startsWith('--runs='));
const runs = runsFlag ? Number(runsFlag.slice(7)) : 1;
if (!(runs >= 1)) throw Error('--runs must be at least 1');
if (process.argv.length !== 4 + flags.length) throw Error('Unexpected trailing arguments');
const app = resolve(process.argv[2]), pkg = resolve(process.argv[3]);
if (typed) await access(join(dirname(app),'js-runtime-blv4.fsharp+javascript.snap'));
const meta = JSON.parse(await readFile(join(pkg,'package.json'),'utf8'));
assert.deepEqual([meta.name,meta.version], ['@jsquash/avif','2.1.1']);
const digest = bytes => createHash('sha256').update(bytes).digest('hex');
const image = await readFile(new URL('../app/assets/test-images/kimono.avif',import.meta.url));
assert.equal(digest(image),'63412e0f67f37c8b6fcf0e8269a2afae0a017fa6a3a99d37d055c590b0be52d3');
const files = new Map([['/kimono.avif',['image/avif',image]]]);
const pinned = new Map([
    ['decode.js','a459aad75db44a7e2834b954539de55e90a83e0f953d80129d24e2d2d47db1e5'],
    ['utils.js','e71535eeee820d68b68ece7c8af761c39f3ddec93d3d957d2f83b19191339e0d'],
    ['codec/dec/avif_dec.js','65d0fd2b2e415bf2712c329694dc2bc257fc54f02572c29d5c46212ae6dc6c3c'],
    ['codec/dec/avif_dec.wasm','5c35dde23dfd862088a49a6b8a9fe81f9f9a1a46aaa27de7efd7baa7611c4b47']]);
for (const [name, expected] of pinned) {
    const bytes = await readFile(join(pkg,name));
    assert.equal(digest(bytes),expected,'Unmodified glue/binary pin failed for '+name);
    if (name.endsWith('.wasm')) assert.equal(bytes.length,1170930,'Decoder binary size changed');
    files.set('/package/'+name,[name.endsWith('.wasm')?'application/wasm':'text/javascript',bytes]);
}
files.set('/',['text/html','<!doctype html><title>AVIF pending</title><script type="module" src="/entry.js"></script>']);
files.set('/entry.js',['text/javascript',`import decode from './package/decode.js';
let stage='fetch input';
const timing={};
(async function () {
    let started=Date.now();
    const input=await (await fetch('/kimono.avif')).arrayBuffer();
    timing.fetch_ms=Date.now()-started;
    stage='package decode';
    started=Date.now();
    const image=await decode(input);
    timing.decode_ms=Date.now()-started;
    timing.width=image.width; timing.height=image.height; timing.rgba_bytes=image.data.byteLength;
    // A warm decode, except in the harness: its supervised budget covers one.
    if(${!harness}) {
        started=Date.now();
        const again=await decode(input);
        timing.second_decode_ms=Date.now()-started;
        if(again.data.byteLength!==image.data.byteLength) throw Error('Second decode differs');
    }
    stage='verify geometry';
    if(image.width!==722||image.height!==1024||image.data.byteLength!==2957312) throw Error('Incorrect decoded image geometry');
    await fetch('/timing',{method:'POST',body:JSON.stringify(timing)});
    stage='upload pixels';
    const response=await fetch('/rgba',{method:'POST',body:image.data});
    if(!response.ok) throw Error('Pixel digest mismatch');
    document.title='AVIF PASS';
})().catch(async function(error){
    console.log('AVIF FAIL: '+error);
    await fetch('/failure',{method:'POST',body:stage+': '+String(error)});
    const binary=await (await fetch('/package/codec/dec/avif_dec.wasm')).arrayBuffer();
    console.log('AVIF binary validation: '+WebAssembly.validate(binary));
});`]);
const expected='5e58eb117a175dea0945589e952abd9ccc807a5cc9993306d43acf51d36bb1d6';
let matched=false, failure, timing;
const server=createServer(async(req,res)=>{
    try {
        const path=new URL(req.url,'http://localhost').pathname;
        console.log(req.method,path);
        if(req.method==='POST'&&path==='/timing') {
            const chunks=[]; let size=0;
            for await(const chunk of req){size+=chunk.length;if(size>1024)throw Error('Excess timing data');chunks.push(chunk);}
            timing=JSON.parse(Buffer.concat(chunks).toString());
            console.log('Browser timing '+Buffer.concat(chunks).toString());
            res.writeHead(204).end();
        } else if(req.method==='POST'&&path==='/rgba') {
            const hash=createHash('sha256'); let size=0;
            for await(const chunk of req){size+=chunk.length;if(size>2957312)throw Error('Excess pixel data');hash.update(chunk);}
            const got=hash.digest('hex'); matched=size===2957312&&got===expected;
            console.log('Browser RGBA bytes='+size+' sha256='+got);
            res.writeHead(matched?200:422).end();
        } else if(req.method==='POST'&&path==='/failure') {
            const chunks=[]; let size=0;
            for await(const chunk of req){size+=chunk.length;if(size>4096)throw Error('Excess diagnostic data');chunks.push(chunk);}
            failure=Buffer.concat(chunks).toString();
            console.error('Browser page failed:',failure);
            res.writeHead(204).end();
        } else if(req.method==='GET'&&files.has(path)) {
            const [type,body]=files.get(path);res.writeHead(200,{'Content-Type':type}).end(body);
        } else res.writeHead(404).end();
    } catch(error) { console.error(error.message);res.writeHead(400).end(); }
});
const median = values => { const s = [...values].sort((a, b) => a - b); const m = s.length >> 1; return s.length % 2 ? s[m] : (s[m - 1] + s[m]) / 2; };
const pageEnv = () => {
    const env = { ...process.env, WASM_PAGE_TRACE: process.env.WASM_PAGE_TRACE || '1' };
    if (tier === 'baseline' || tier === 'tierup') env.WASM_TIER = 'baseline';
    if (tier === 'cps') env.WASM_TIER = 'cps';
    if (tier === 'tierup') {
        env.WASM_HOT_CALL = process.env.WASM_HOT_CALL || '2000';
        env.WASM_HOT_BACKEDGE = process.env.WASM_HOT_BACKEDGE || '20000';
        env.WASM_TIER_TRACE = '1';
    }
    if (tier === 'baseline' || tier === 'cps') { delete env.WASM_HOT_CALL; delete env.WASM_HOT_BACKEDGE; }
    if (!tier) { delete env.WASM_TIER; delete env.WASM_HOT_CALL; delete env.WASM_HOT_BACKEDGE; }
    return env;
};
async function runOnce(out, url) {
    matched = false; failure = undefined; timing = undefined;
    const env = baselineOnly ? { ...process.env, WASM_TIER: 'baseline', WASM_TIER_TRACE: '1' } : page ? pageEnv() : process.env;
    const harnessArgs = harness ? ['--vm-long-wasm-test', inProcess ? '--vm-inproc-wasm' : '--vm-cold-wasm', join(pkg,'codec/dec/avif_dec.wasm')] : [];
    const child = reference
        ? spawn(app,['--headless','--disable-gpu','--no-first-run','--user-data-dir='+out,'--dump-dom','--virtual-time-budget=15000',url],{stdio:'inherit'})
        : spawn('dotnet',[app,...(typed ? ['--engine=vm', ...harnessArgs] : []),'--browse',url,'--out',out,'--wait',typed ? '35000' : '5000'],{stdio:typed ? ['inherit','inherit','pipe'] : 'inherit',env});
    const coldLines = [], pageCompiles = [];
    let supervised = false, prepared = false, coldProducer = null, preparedLine = null, consumerLine = null;
    let selectedBaseline = 0, selectedCps = 0, preparedConsumer = false, preparedSource = false, unsupported = null;
    let promotions = 0;
    let peakRss = 0, settledRss = 0, passedAt = 0;
    const rssMb = () => { try { return Number(readFileSync('/proc/'+child.pid+'/statm','utf8').split(' ')[1]) * 4 / 1024; } catch { return 0; } };
    const sampler = inProcess ? setInterval(() => {
        const rss = rssMb();
        peakRss = Math.max(peakRss, rss);
        if (!passedAt && matched) passedAt = Date.now();
        if (passedAt && !settledRss && Date.now() - passedAt >= 5000) settledRss = rss;
    }, 50) : null;
    if (typed) {
        createInterface({input:child.stderr}).on('line', line => {
            if (!line.startsWith('[wasm-tier] promote') && !line.startsWith('[wasm-tier] enter')) console.error(line);
            if (line.startsWith('[engine-vm] supervised Wasm test budget active')) supervised = true;
            if (line.startsWith('[engine-vm] prepared checked Wasm artifact')) { prepared = true; preparedLine = line; }
            if (line.startsWith('[wasm-cold] ')) { coldLines.push(line); coldProducer ??= line; }
            if (line.startsWith('[engine-vm] consuming prepared Wasm artifact')) { consumerLine = line; preparedConsumer = true; }
            if (line.startsWith('[wasm-page] ') && / compile /.test(line)) pageCompiles.push(line);
            if (line.startsWith('[wasm-tier] promote')) promotions++;
            if (line.startsWith('[wasm-tier] selected=baseline')) {
                selectedBaseline++;
                if (/\bsource=prepared\b/.test(line)) preparedSource = true;
            }
            if (line.startsWith('[wasm-tier] selected=cps')) selectedCps++;
            if (/WASM baseline unsupported/.test(line)) unsupported = line;
        });
    }
    const code=await new Promise((ok,fail)=>{child.once('error',fail);child.once('close',ok);});
    if (sampler) clearInterval(sampler);
    assert.equal(code,0,'Browser process failed');
    if (harness) {
        assert.ok(prepared,'Host did not prepare checked Wasm before document execution');
        assert.ok(supervised,'Typed document did not acknowledge the supervised Wasm budget');
    }
    if (page) {
        assert.ok(!prepared && !supervised && !preparedConsumer, 'An ordinary page used the prepared-artifact harness');
    }
    if (baselineOnly) {
        assert.match(coldProducer, /tier=baseline\b/, 'Cold producer did not compile on the baseline tier: ' + coldProducer);
        assert.match(coldProducer, /functions=929\b/, 'Cold producer did not compile all 929 entries: ' + coldProducer);
        assert.ok(preparedLine && /tier=baseline\b/.test(preparedLine), 'Prepared artifact is not tier-tagged baseline: ' + preparedLine);
        assert.ok(consumerLine && /tier=baseline\b/.test(consumerLine), 'Consumer did not report a baseline prepared artifact: ' + consumerLine);
        assert.match(consumerLine, /units=929\b/, 'Consumer materialized a subset of the decoder units: ' + consumerLine);
        assert.ok(preparedConsumer, 'Consumer never materialized the prepared baseline units');
        assert.ok(selectedBaseline > 0, 'No [wasm-tier] selected=baseline trace line');
        assert.ok(preparedSource, 'Baseline selection line did not name source=prepared');
        assert.equal(selectedCps, 0, 'A CPS compilation occurred in a baseline-only run');
        assert.equal(unsupported, null, 'Baseline rejected decoder code: ' + unsupported);
        console.log('Baseline witness: ' + coldProducer);
        console.log('Baseline witness: ' + preparedLine);
        console.log('Baseline witness: ' + consumerLine);
    }
    assert.ok(matched,failure || 'Browser did not return the matching RGBA pixels');
    if (!typed) return null;
    assert.ok(timing && Number.isFinite(timing.decode_ms), 'Page did not report first package decode timing');
    if (page) {
        const decoder = pageCompiles.find(l => /bytes=1170930\b/.test(l));
        assert.ok(decoder, 'The document did not report compiling the decoder: ' + pageCompiles.join(' | '));
        assert.ok(/async compile/.test(decoder), 'The decoder was not compiled asynchronously: ' + decoder);
        if (tier) assert.match(decoder, new RegExp('tier=' + (tier === 'tierup' ? 'baseline' : tier) + '\\b'), 'Compiled on another tier: ' + decoder);
        const compileMs = Number(/\bms=([\d.]+)/.exec(decoder)[1]);
        const result = { compile_ms: compileMs, first_decode_ms: timing.decode_ms, second_decode_ms: timing.second_decode_ms,
                         combined_ms: timing.decode_ms, promotions };
        console.log(`AVIF page run: tier=${/tier=(\w+)/.exec(decoder)[1]}${tier === 'tierup' ? '+tierup' : ''} compile_ms=${compileMs} ` +
            `first_decode_ms=${timing.decode_ms} second_decode_ms=${timing.second_decode_ms} promotions=${promotions}`);
        return result;
    }
    const cold = /\belapsed_ms=(\d+(?:\.\d+)?)\b/.exec(coldProducer ?? '');
    assert.ok(cold, 'Missing cold compiler timing: ' + coldProducer);
    const coldMs = Number(cold[1]);
    console.log(`AVIF latency: cold_compile_ms=${coldMs} first_package_decode_ms=${timing.decode_ms} combined_ms=${(coldMs + timing.decode_ms).toFixed(1)}`);
    if (inProcess && coldLines.length > 1)
        console.log('AVIF in-process repeat compiles: ' + coldLines.slice(1).map(l => /elapsed_ms=([\d.]+)/.exec(l)[1]).join(' '));
    if (inProcess) console.log(`AVIF in-process memory: browser_peak_rss_mb=${peakRss.toFixed(0)} browser_rss_5s_after_pass_mb=${settledRss.toFixed(0)}`);
    return { compile_ms: coldMs, first_decode_ms: timing.decode_ms, second_decode_ms: timing.second_decode_ms, combined_ms: coldMs + timing.decode_ms };
}
const out=await mkdtemp(join(tmpdir(),'wasm-avif-page-'));
try {
    await new Promise((ok,fail)=>{server.once('error',fail);server.listen(0,'127.0.0.1',ok);});
    const url='http://127.0.0.1:'+server.address().port+'/';
    const results = [];
    for (let i = 0; i < runs; i++) results.push(await runOnce(out, url));
    if (typed && runs > 1) {
        const m = key => median(results.map(r => r[key])).toFixed(1);
        console.log(`AVIF medians of ${runs}: compile_ms=${m('compile_ms')} first_decode_ms=${m('first_decode_ms')} ` +
            `second_decode_ms=${m('second_decode_ms')} combined_ms=${m('combined_ms')}`);
    }
    console.log(baselineOnly ? 'PASS baseline-only typed VM browser AVIF decode'
        : reference ? 'PASS Chrome reference AVIF decode' : page ? 'PASS typed VM browser AVIF decode (ordinary page)'
        : inProcess ? 'PASS typed VM browser AVIF decode (harness, in-process compile)' : typed ? 'PASS typed VM browser AVIF decode (harness)' : 'PASS browser AVIF decode');
} finally { server.closeAllConnections();server.close();await rm(out,{recursive:true,force:true}); }
