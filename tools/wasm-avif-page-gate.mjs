// Run under tools/heavy.sh: node tools/wasm-avif-page-gate.mjs <App.dll> <extracted @jsquash/avif package>
// Positive control: append --chrome-reference and pass an isolated headless Chrome executable instead of App.dll.
// Typed document process: append --typed-vm and pass App.dll with a matching engine snapshot. Allow 12 min for the bounded cold compile.
// Baseline-only proof: append --typed-vm --baseline-only. Both the cold producer and the document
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
    if (!['--typed-vm', '--baseline-only', '--chrome-reference', '--in-process'].includes(flag))
        throw Error('Unknown option ' + flag);
}
if (new Set(flags).size !== flags.length) throw Error('Duplicate option');
const reference = flags.includes('--chrome-reference');
const baselineOnly = flags.includes('--baseline-only');
const typed = flags.includes('--typed-vm') || baselineOnly;
if (reference && typed) throw Error('--chrome-reference cannot be combined with a typed mode');
if (baselineOnly && !flags.includes('--typed-vm')) throw Error('--baseline-only requires --typed-vm');
const inProcess = flags.includes('--in-process');
if (inProcess && !flags.includes('--typed-vm')) throw Error('--in-process requires --typed-vm');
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
const out=await mkdtemp(join(tmpdir(),'wasm-avif-page-'));
try {
    await new Promise((ok,fail)=>{server.once('error',fail);server.listen(0,'127.0.0.1',ok);});
    const url='http://127.0.0.1:'+server.address().port+'/';
    const env = baselineOnly ? { ...process.env, WASM_TIER: 'baseline', WASM_TIER_TRACE: '1' } : process.env;
    const child = reference
        ? spawn(app,['--headless','--disable-gpu','--no-first-run','--user-data-dir='+out,'--dump-dom','--virtual-time-budget=15000',url],{stdio:'inherit'})
        : spawn('dotnet',[app,...(typed ? ['--engine=vm','--vm-long-wasm-test',inProcess ? '--vm-inproc-wasm' : '--vm-cold-wasm',join(pkg,'codec/dec/avif_dec.wasm')] : []),'--browse',url,'--out',out,'--wait',typed ? '35000' : '5000'],{stdio:typed ? ['inherit','inherit','pipe'] : 'inherit',env});
    const coldLines = [];
    let supervised = false, prepared = false, coldProducer = null, preparedLine = null, consumerLine = null;
    let selectedBaseline = 0, selectedCps = 0, preparedConsumer = false, preparedSource = false, unsupported = null;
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
            console.error(line);
            if (line.startsWith('[engine-vm] supervised Wasm test budget active')) supervised = true;
            if (line.startsWith('[engine-vm] prepared checked Wasm artifact')) { prepared = true; preparedLine = line; }
            if (line.startsWith('[wasm-cold] ')) { coldLines.push(line); coldProducer ??= line; }
            if (line.startsWith('[engine-vm] consuming prepared Wasm artifact')) { consumerLine = line; preparedConsumer = true; }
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
    if (typed) {
        assert.ok(prepared,'Host did not prepare checked Wasm before document execution');
        assert.ok(supervised,'Typed document did not acknowledge the supervised Wasm budget');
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
    if (typed) {
        const cold = /\belapsed_ms=(\d+(?:\.\d+)?)\b/.exec(coldProducer ?? '');
        assert.ok(cold, 'Missing cold compiler timing: ' + coldProducer);
        assert.ok(timing && Number.isFinite(timing.decode_ms), 'Page did not report first package decode timing');
        const coldMs = Number(cold[1]);
        console.log(`AVIF latency: cold_compile_ms=${coldMs} first_package_decode_ms=${timing.decode_ms} combined_ms=${(coldMs + timing.decode_ms).toFixed(1)}`);
        if (inProcess && coldLines.length > 1)
            console.log('AVIF in-process repeat compiles: ' + coldLines.slice(1).map(l => /elapsed_ms=([\d.]+)/.exec(l)[1]).join(' '));
        if (inProcess) console.log(`AVIF in-process memory: browser_peak_rss_mb=${peakRss.toFixed(0)} browser_rss_5s_after_pass_mb=${settledRss.toFixed(0)}`);
    }
    console.log(baselineOnly ? 'PASS baseline-only typed VM browser AVIF decode'
        : reference ? 'PASS Chrome reference AVIF decode' : inProcess ? 'PASS typed VM browser AVIF decode (in-process compile)' : typed ? 'PASS typed VM browser AVIF decode' : 'PASS browser AVIF decode');
} finally { server.closeAllConnections();server.close();await rm(out,{recursive:true,force:true}); }
