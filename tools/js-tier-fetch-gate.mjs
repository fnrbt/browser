// tools/heavy.sh -t 90 -m 4 node tools/js-tier-fetch-gate.mjs <App.dll>
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {mkdtemp, rm} from 'node:fs/promises';
import {createServer} from 'node:http';
import {tmpdir} from 'node:os';
import {join, resolve} from 'node:path';

// A real response stays pending until JS has observed both synchronous
// prefixes. Socket arrival order is deliberately *not* the ordering oracle.
const page=`<!doctype html><script>
var started = 0, resumed = 0;
async function fetchLayer(index) {
    var sum = 0;
    for (var i = 0; i < 100; i++) sum += i;
    var request = fetch('/data/' + index);
    started++;
    var value = await (await request).text();
    resumed++;
    return value + ':' + sum;
}
var a = fetchLayer(1), b = fetchLayer(2);
function syncControl(n) { return n + 1; }
if (syncControl(0) + syncControl(1) + syncControl(2) !== 6) throw new Error('synchronous control');
fetch('/returned/' + started + '/' + resumed);
Promise.all([a,b]).then(function(values) {
    fetch('/done/' + values.join(',') + '/' + resumed);
});
</script>`;
const pending = new Map();
let returned = false, done = false;
const server = createServer((req,res) => {
    if (req.url === '/') return res.writeHead(200,{'Content-Type':'text/html'}).end(page);
    const data = /^\/data\/([12])$/.exec(req.url);
    if (data) pending.set(data[1], res);
    else if (req.url === '/returned/2/0') { returned = true; res.end(); }
    else if (req.url === '/done/layer1:4950,layer2:4950/2') { done = true; res.end(); }
    else return res.writeHead(404).end();
    if (returned && pending.size === 2) {
        for (const [key, response] of pending) response.end('layer' + key);
        pending.clear();
    }
});
const out = await mkdtemp(join(tmpdir(),'js-tier-fetch-'));
try {
    await new Promise((ok,fail)=>{server.once('error',fail);server.listen(0,'127.0.0.1',ok);});
    const child=spawn('dotnet',[resolve(process.argv[2]),'--browse','http://127.0.0.1:'+server.address().port+'/', '--wait','2000','--out',out],{
        env:{...process.env,JS_HOT_CALL:'1',JS_HOT_BACKEDGE:'2',JS_TIER_TRACE:'1'},stdio:['ignore','pipe','pipe']});
    let log='';
    for (const stream of [child.stdout,child.stderr]) stream.on('data',chunk=>{log+=chunk;});
    const timer=setTimeout(()=>child.kill('SIGKILL'),30000);
    try {
        const code=await new Promise((ok,fail)=>{child.once('error',fail);child.once('close',ok);});
        assert.equal(code,0,log.slice(-2000));
        assert.ok(returned && done,'async fetch prefixes did not start/settle in order: '+log.slice(-2000));
        assert.match(log,/\[compile-baseline-v4\]/);
        assert.match(log,/^\[tier-enter\] call FuncId=2\b/m,'synchronous control did not enter CPS');
        assert.doesNotMatch(log,/^\[tier-up\] (?:call|backedge) FuncId=1\b/m,'async fetchLayer left baseline');
        console.log('PASS two async prefixes started real requests before settlement; both resumed with the correct response');
    } finally {clearTimeout(timer);}
} finally {server.closeAllConnections();server.close();await rm(out,{recursive:true,force:true});}
