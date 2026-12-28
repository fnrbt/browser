// tools/heavy.sh -m 3 -t 180 node tools/js-tier-profit.mjs app/bin/Release/net10.0/App.dll
// Compare identical call batches after synchronous publication. Replay the shapes
// first with distinct functions so warm compilation never reuses the measured code.
import assert from 'node:assert/strict';
import {execFileSync, spawnSync} from 'node:child_process';
import {mkdtempSync, rmSync, writeFileSync} from 'node:fs';
import {tmpdir} from 'node:os';
import {join, resolve} from 'node:path';

const app = resolve(process.argv[2]);
const cases = [
    ['sum', 640, '20000', 's += i'],
    ['mask', 64, '200000', 's += i & 255'],
    ['dynamic-mask', 64, 'n', 's = (s + (i & 255)) | 0'],
    ['branch', 16, 'n', 'if ((i & 7) < 3) s = (s+i)|0; else s = (s-i)|0'],
    ['properties', 48, 'n', 's = (s + o.a + o.b) | 0'],
    ['array', 48, 'n', 's = (s + arr[i & 7]) | 0'],
    ['large-sum', 128, '30000', 's += i'],
];
let source = 'var start, ans, o={a:3,b:11}, arr=[2,3,5,7,11,13,17,19];\n';
const names = [];
for (let round = 0; round < 5; ++round) {
    for (const [name, calls, bound, body] of cases) {
        const fn = `f${names.length}`, call = `${fn}(200000,o,arr)`;
        names.push(name);
        source += `function ${fn}(n,o,arr){var s=${round};for(var i=0;i<${bound};i++){${body};}return s;}\n`;
        source += `${call};${call};${call};${call};\n`;
        if (round >= 2) source += `start=Date.now();for(var j=0;j<${calls};j++)ans=${call};console.log('RESULT ${names.length} '+ans+' '+(Date.now()-start));\n`;
    }
}
const dir = mkdtempSync(join(tmpdir(), 'tier-profit-'));
const file = join(dir, 'batch.js');
function results(text) {
    return [...text.matchAll(/^RESULT (\d+) (-?\d+) (\d+)$/gm)].map(([,id,value,ms]) => ({id:+id,value,ms:+ms}));
}
const answers = rows => rows.map(({id,value}) => [id,value]);
const median = values => {
    const a = values.sort((a,b) => a-b);
    return (a[Math.floor((a.length-1)/2)] + a[Math.floor(a.length/2)]) / 2;
};
try {
    writeFileSync(file, source);
    const oracle = answers(results(execFileSync(process.execPath,[file],{encoding:'utf8'})));
    assert.equal(oracle.length, cases.length*3);
    const runs = [];
    for (const promote of [false,true,true,false]) {
        const env = {...process.env, JS_HOT_TIER:promote?'1':'0', JS_HOT_CALL:'2', JS_HOT_BACKEDGE:'0',
            JS_TIER_TRACE:'1', JS_HOT_TIER_SYNC:'1', JS_SNAPSHOT_REQUIRED:'1', JS_BASELINE_EXEC_TIMEOUT_MS:'60000'};
        const child = spawnSync('dotnet',[app,'--baseline-run',file],{env,encoding:'utf8',timeout:90000});
        if (child.error) throw child.error;
        assert.equal(child.status,0,child.stderr.slice(-2000));
        const log = child.stdout + '\n' + child.stderr;
        const rows = results(log);
        assert.deepEqual(answers(rows),oracle);
        const costs = new Map();
        for (const [,id,us,bytes,clr,alloc] of log.matchAll(/^\[tier-compile\] tier_call_(\d+)\$.* total=(\d+)us bytes=(\d+) clr=(\d+)us alloc=(\d+)/gm)) {
            costs.set(+id,{us:+us,bytes:+bytes,clr:+clr,alloc:+alloc});
        }
        const enters = new Set([...log.matchAll(/^\[tier-enter\] call FuncId=(\d+) /gm)].map(m => +m[1]));
        assert.equal(costs.size,promote ? names.length : 0);
        assert.deepEqual(enters,new Set(costs.keys()));
        if (promote) console.log('first promotion (cold)',costs.get(1));
        for (const row of rows) {
            assert.equal(costs.has(row.id),promote);
            runs.push({...row,promote,...costs.get(row.id)});
        }
    }
    console.log('function calls baseline_ms optimized_ms compile_us clr_free_samples managed_B native_B break_even_calls');
    for (const [name,calls] of cases) {
        const rows = runs.filter(r => names[r.id-1] === name);
        const base = median(rows.filter(r => !r.promote).map(r=>r.ms));
        const opt = median(rows.filter(r => r.promote).map(r=>r.ms));
        const warm = rows.filter(r => r.promote && r.clr === 0);
        assert.ok(warm.length,`no CLR-free sample for ${name}`);
        const cost = median(warm.map(r=>r.us));
        // Date.now quantizes each batch endpoint. Don't extrapolate a marginal win.
        const payoff = base-opt > 2 ? Math.ceil(cost*calls/(1000*(base-opt))) : 'not demonstrated';
        console.log(name,calls,base,opt,cost,warm.length,median(warm.map(r=>r.alloc)),median(warm.map(r=>r.bytes)),payoff);
    }
} finally {
    rmSync(dir,{recursive:true,force:true});
}
