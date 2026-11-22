// Run under tools/heavy.sh: node tools/wasm-avif-page-gate.mjs <App.dll> <extracted @jsquash/avif package>
// Positive control: append --chrome-reference and pass an isolated headless Chrome executable instead of App.dll.
// Typed document process: append --typed-vm and pass App.dll with a matching engine snapshot. Allow 12 min for the bounded cold compile.
// The browser loads the unmodified package. The server only serves inputs and hashes posted pixels.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { access, mkdtemp, readFile, rm } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { createInterface } from 'node:readline';
import { dirname, join, resolve } from 'node:path';

const mode = process.argv[4], reference = mode === '--chrome-reference', typed = mode === '--typed-vm';
if (process.argv.length !== (reference || typed ? 5 : 4)) throw Error('Expected App.dll and extracted package directory, optionally --typed-vm or --chrome-reference');
const app = resolve(process.argv[2]), pkg = resolve(process.argv[3]);
if (typed) await access(join(dirname(app),'js-runtime-blv4.fsharp+javascript.snap'));
const meta = JSON.parse(await readFile(join(pkg,'package.json'),'utf8'));
assert.deepEqual([meta.name,meta.version], ['@jsquash/avif','2.1.1']);
const digest = bytes => createHash('sha256').update(bytes).digest('hex');
const image = await readFile(new URL('../app/assets/test-images/kimono.avif',import.meta.url));
assert.equal(digest(image),'63412e0f67f37c8b6fcf0e8269a2afae0a017fa6a3a99d37d055c590b0be52d3');
const files = new Map([['/kimono.avif',['image/avif',image]]]);
for (const name of ['decode.js','utils.js','codec/dec/avif_dec.js','codec/dec/avif_dec.wasm']) {
    const bytes = await readFile(join(pkg,name));
    if (name.endsWith('.wasm')) assert.equal(digest(bytes),'5c35dde23dfd862088a49a6b8a9fe81f9f9a1a46aaa27de7efd7baa7611c4b47');
    files.set('/package/'+name,[name.endsWith('.wasm')?'application/wasm':'text/javascript',bytes]);
}
files.set('/',['text/html','<!doctype html><title>AVIF pending</title><script type="module" src="/entry.js"></script>']);
files.set('/entry.js',['text/javascript',`import decode from './package/decode.js';
let stage='fetch input';
(async function () {
    const input=await (await fetch('/kimono.avif')).arrayBuffer();
    stage='package decode';
    const image=await decode(input);
    stage='verify geometry';
    if(image.width!==722||image.height!==1024||image.data.byteLength!==2957312) throw Error('Incorrect decoded image geometry');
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
let matched=false, failure;
const server=createServer(async(req,res)=>{
    try {
        const path=new URL(req.url,'http://localhost').pathname;
        console.log(req.method,path);
        if(req.method==='POST'&&path==='/rgba') {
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
    const child = reference
        ? spawn(app,['--headless','--disable-gpu','--no-first-run','--user-data-dir='+out,'--dump-dom','--virtual-time-budget=15000',url],{stdio:'inherit'})
        : spawn('dotnet',[app,...(typed ? ['--engine=vm','--vm-long-wasm-test','--vm-cold-wasm',join(pkg,'codec/dec/avif_dec.wasm')] : []),'--browse',url,'--out',out,'--wait',typed ? '35000' : '5000'],{stdio:typed ? ['inherit','inherit','pipe'] : 'inherit'});
    let supervised = false, prepared = false;
    if (typed) {
        createInterface({input:child.stderr}).on('line', line => {
            console.error(line);
            if (line.startsWith('[engine-vm] supervised Wasm test budget active')) supervised = true;
            if (line.startsWith('[engine-vm] prepared checked Wasm artifact')) prepared = true;
        });
    }
    const code=await new Promise((ok,fail)=>{child.once('error',fail);child.once('close',ok);});
    assert.equal(code,0,'Browser process failed');
    if (typed) {
        assert.ok(prepared,'Host did not prepare checked Wasm before document execution');
        assert.ok(supervised,'Typed document did not acknowledge the supervised Wasm budget');
    }
    assert.ok(matched,failure || 'Browser did not return the matching RGBA pixels');
    console.log(reference ? 'PASS Chrome reference AVIF decode' : typed ? 'PASS typed VM browser AVIF decode' : 'PASS browser AVIF decode');
} finally { server.closeAllConnections();server.close();await rm(out,{recursive:true,force:true}); }
