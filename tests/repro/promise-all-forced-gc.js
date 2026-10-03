// Promise.all over 50 pending promises with one forced minor collection before
// they are resolved: the result array reports a garbage length (2321 instead of
// 50 on 2026-10-03); with more collections in between the process dies with
// SIGSEGV. 16 promises, or no gc(), are fine. No async function is involved.
// Run: SUSPEND_PROBE=tests/repro/promise-all-forced-gc.js dotnet run --no-build --project app/App.fsproj -- --suspend-conformance-test
// Expected PROBE value: len=50
globalThis.__log = []; function log(x) { __log.push(String(x)); }
function gc() { try { __forceMinorGC() } catch (e) {} }
var rs=[]; var ps=[];
for(var i=0;i<50;i++) ps.push(new Promise(function(r){ rs.push(r) }));
Promise.all(ps).then(function(v){ log("len="+v.length) });
gc();
for(var k=0;k<50;k++) rs[k](k);
