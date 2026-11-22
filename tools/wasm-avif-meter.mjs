// See wasm-avif-meter.fsx for reproduction. The original Emscripten glue
// supplies every import. Wrap only its JS -> Wasm entry points, including the
// functions embind obtains from the exported table, to delimit budget scopes.
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { readFile } from 'node:fs/promises';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';

if (process.argv.length !== 4) throw Error('Expected extracted package directory and diagnostic Wasm');
const pkg = name => pathToFileURL(resolve(process.argv[2], name));
const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');
const manifest = JSON.parse(await readFile(pkg('package.json'), 'utf8'));
assert.equal(manifest.name, '@jsquash/avif');
assert.equal(manifest.version, '2.1.1');
assert.equal(sha256(await readFile(pkg('codec/dec/avif_dec.wasm'))), '5c35dde23dfd862088a49a6b8a9fe81f9f9a1a46aaa27de7efd7baa7611c4b47');
const source = await readFile(new URL('../app/assets/test-images/kimono.avif', import.meta.url));
assert.equal(sha256(source), '63412e0f67f37c8b6fcf0e8269a2afae0a017fa6a3a99d37d055c590b0be52d3');
const module = await WebAssembly.compile(await readFile(process.argv[3]));
const { init, default: decode } = await import(pkg('decode.js'));
const calls = [];
await init(module, { instantiateWasm(imports, receive) {
    const { exports } = new WebAssembly.Instance(module, imports);
    const { meter_depth: depth, meter_peak: peak, meter_entries: entries, meter_work: work, meter_loops: loops } = exports;
    function boundary(label, fn) {
        return (...args) => {
            const saved = depth.value;
            if (saved === 0n) {
                peak.value = entries.value = work.value = loops.value = 0n;
            }
            try {
                const result = fn(...args);
                assert.equal(depth.value, saved, 'unbalanced metered return');
                return result;
            } finally {
                // Wasm does not execute its epilogue on a JS exception or trap.
                // Restore the lexical depth at this JS boundary even on unwind.
                depth.value = saved;
                if (saved === 0n) calls.push({ label, entries: entries.value, loops: loops.value,
                    fuel: entries.value + loops.value, work: work.value, depth: peak.value });
            }
        };
    }
    const facade = Object.create(null);
    for (const [name, value] of Object.entries(exports)) {
        if (value instanceof WebAssembly.Table) {
            facade[name] = { get(index) {
                const target = value.get(index);
                return target && boundary(`${name}[${index}]`, target);
            } };
        } else facade[name] = typeof value === 'function' ? boundary(name, value) : value;
    }
    receive({ exports: facade });
    return facade;
} });
const { width, height, data } = await decode(source);
assert.equal(width, 722);
assert.equal(height, 1024);
assert.equal(data.byteLength, width * height * 4);
assert.equal(sha256(data), '5e58eb117a175dea0945589e952abd9ccc807a5cc9993306d43acf51d36bb1d6');
assert.ok(calls.length > 0);
console.log(`PASS reference pixels ${width}x${height} ${data.byteLength} RGBA bytes sha256=${sha256(data)}`);
console.log('call target entries loopIterations fuel work depth');
for (const [i, c] of calls.entries()) console.log(`${i+1} ${c.label} ${c.entries} ${c.loops} ${c.fuel} ${c.work} ${c.depth}`);
for (const key of ['entries','loops','fuel','work']) console.log(`total ${key}=${calls.reduce((n,c) => n+c[key], 0n)}`);
for (const [key, limit] of [['fuel',100000n],['work',100000n],['depth',32n]]) {
    const maximum = calls.reduce((a,b) => a[key] >= b[key] ? a : b);
    console.log(`per-call ${key} maximum=${maximum[key]} target=${maximum.label} current-limit=${limit} ${maximum[key] > limit ? 'EXCEEDS' : 'fits'}`);
}
