// Reference pixels only: Node executes the pinned decoder, not the browser under test.
// Usage: node tools/wasm-avif-oracle.mjs /path/to/extracted/jsquash-avif-2.1.1/package
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { readFile } from 'node:fs/promises';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';

if (process.argv.length !== 3) throw new Error('Expected extracted @jsquash/avif package directory');
const pkg = name => pathToFileURL(resolve(process.argv[2], name));
const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');
const { name, version } = JSON.parse(await readFile(pkg('package.json'), 'utf8'));
assert.equal(name, '@jsquash/avif');
assert.equal(version, '2.1.1');
const bytes = await readFile(pkg('codec/dec/avif_dec.wasm'));
assert.equal(sha256(bytes), '5c35dde23dfd862088a49a6b8a9fe81f9f9a1a46aaa27de7efd7baa7611c4b47');
const source = await readFile(new URL('../app/assets/test-images/kimono.avif', import.meta.url));
assert.equal(sha256(source), '63412e0f67f37c8b6fcf0e8269a2afae0a017fa6a3a99d37d055c590b0be52d3');
const module = await WebAssembly.compile(bytes);
const { init, default: decode } = await import(pkg('decode.js'));
await init(module);
const { width, height, data } = await decode(source);
assert.equal(width, 722);
assert.equal(height, 1024);
assert.equal(data.byteLength, width * height * 4);
const hash = sha256(data);
assert.equal(hash, '5e58eb117a175dea0945589e952abd9ccc807a5cc9993306d43acf51d36bb1d6');
console.log(`PASS Node AVIF oracle: ${width}x${height}, ${data.byteLength} RGBA bytes, sha256=${hash}`);
