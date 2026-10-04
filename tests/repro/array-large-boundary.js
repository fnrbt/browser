// Arrays around 2^23 (8,388,608) elements. There is no limit there: the reported "hang at
// the 8,388,609th push" was the 5,000 ms execution watchdog (js/Program.fs,
// withBaselineExecutionTimeout) - 8.4 million pushes take just over 5 s - whose
// Environment.Exit never returned while the JIT thread kept running. The watchdog now
// leaves with _exit(124).
// Too slow for a gate (about 15 s, and far longer under JS_GC_STRESS: every collection
// copies the 32 MB array). The fast boundary cases are in the conformance table
// (real-site-regressions: array-layout-boundary-65535, array-push-across-layout-boundary,
// array-length-assignment).
// Run:  JS_BASELINE_EXEC_TIMEOUT_MS=600000 dotnet app/bin/Debug/net10.0/App.dll --baseline-run tests/repro/array-large-boundary.js
// Expected (same as Node):
// RES 8388608 zatrue 8388610:pq 8388612:xyz 4:|z|p|q z|p 8388610:zpq 8388607:true:a 8388613:true:true 8388609:77 8388611:true 8388611:1 8388609:5:true 0:undefined:8388612
// RES pushed 8388609 last=8388608
function edge(n){ var r=[]; var a=new Array(n); r.push(a.length); a[n-1]='z'; a[0]='a'; r.push(a[n-1]+a[0]+(a[n-2]===undefined)); a.push('p'); a.push('q'); r.push(a.length+':'+a[n]+a[n+1]); var c=a.concat(['x','y']); r.push(c.length+':'+c[n+2]+c[n+3]+c[n-1]); var s=a.slice(n-2); r.push(s.length+':'+s.join('|')); r.push(a.slice(-3,-1).join('|')); var t=[], k=0; for(var v of a){ if(k>=n-1) t.push(v); k++ } r.push(k+':'+t.join('')); a.length=n-1; r.push(a.length+':'+(a[n-1]===undefined)+':'+a[0]); a.length=n+5; r.push(a.length+':'+(a[n+4]===undefined)+':'+(a[n-1]===undefined)); var f=new Array(n+1).fill(7); r.push(f.length+':'+f[n]+f[0]); var b=[]; b.length=n+3; r.push(b.length+':'+(b[n+2]===undefined)); b[n+2]=1; r.push(b.length+':'+b[n+2]); var d=[]; d[n]=5; r.push(d.length+':'+d[n]+':'+(d[n-1]===undefined)); r.push(a.indexOf('a')+':'+a.pop()+':'+a.length); return r.join(' ') }
console.log("RES "+edge(8388608));
var arr=[]; for(var i=0;i<8388609;i++){ arr.push(i); }
console.log("RES pushed "+arr.length+" last="+arr[8388608]);
