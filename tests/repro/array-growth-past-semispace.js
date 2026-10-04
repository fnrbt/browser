// RESOLVED (gc-stress-2). The engine's real maximum array size is what one young semispace
// (JS_HEAP_SIZE_MB/2 = 512 MB by default, no old generation) can hold next to the array it
// is copied from. Past that the allocation used to crash (`new Array(60000000)` then one
// push: SIGSEGV; `new Array(140000000)`: the script ended silently). A sized allocation
// (AllocBytes: arrays, long strings) that still does not fit after a collection now throws
// the engine's pre-built RangeError, which is catchable, and the script continues. Node
// allows both sizes, so this is a documented limit of this engine, not Node's answer; the
// RangeError is one shared object whose message is the DataView one.
// Run: JS_BASELINE_EXEC_TIMEOUT_MS=600000 dotnet app/bin/Debug/net10.0/App.dll --baseline-run tests/repro/array-growth-past-semispace.js
// Expected: "RES made 60000000 true", "RES threw RangeError: ...", "RES threw2 true", "RES alive 1000"
var a=new Array(60000000); console.log("RES made "+a.length+" "+(a[59999999]===undefined));
try { a.push(1); console.log("RES pushed "+a.length); } catch(e) { console.log("RES threw "+e); }
a=null; try { var b=new Array(140000000); console.log("RES made2 "+b.length) } catch(e) { console.log("RES threw2 "+(e instanceof RangeError)) }
var junk=[]; for(var i=0;i<1000;i++) junk.push({i:i}); console.log("RES alive "+junk.length);
