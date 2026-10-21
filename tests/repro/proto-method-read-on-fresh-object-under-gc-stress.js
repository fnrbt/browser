// STATUS 2026-10-21 (iterators-and-reactdev on master 1ace125b): PASSES at 65536 and 4096 (RES ctor=0 create=0 promise=0 map=0);
// conformance case gc-stress/proto-method-read-on-fresh-objects-across-collections.
// HAND-OVER (baseline named-read IC / rooting under GC; not fixed here).
// Reading a method that lives on the PROTOTYPE of a freshly constructed object now and
// then answers `undefined` when collections are frequent. Plain user code, no iterators:
// found while stress-testing the built-in iterators (their `it.next` reads failed the
// same way, while calling the saved `next` function on the same iterator objects -
// which exercises all of the iterator runtime but no prototype read - ran 40,000 clean).
//
// Run:  JS_GC_STRESS=65536 JS_GC_POISON=1 JS_BASELINE_EXEC_TIMEOUT_MS=600000 \
//       dotnet app/bin/Debug/net10.0/App.dll --baseline-run tests/repro/proto-method-read-on-fresh-object-under-gc-stress.js
// Expected: RES ctor=0 create=0 promise=0 map=0
// Observed 2026-10-04: RES ctor=1 create=124 promise=1 map=124
//   As four separate 40,000-iteration loops through the conformance probe (SUSPEND_PROBE,
//   same knobs): ctor=92 create=68 promise=47 map=65. With JS_GC_STRESS=4096 such loops
//   fail within 400 iterations, and so do `function* g(){ yield 1 } g().next()`
//   and `new Date(1000).getTime()` ("Cannot read properties of undefined" from the call).
//   `typeof new Date(5).getTime` and `typeof [1].values().next` did not fail at 65536.
//
// What it is not: the object is intact (own fields read back), and the same method read
// through a saved reference to the prototype works. Only the `obj.method` read on the new
// object misses, i.e. the prototype-hit path of the named-read IC (or the frame root that
// holds the receiver across the constructor's allocations) is the suspect.
function P(){ this.a = 1; }
P.prototype.then = function(){ return 1; };
var proto = { then: function(){ return 1; } };
var ctor = 0, create = 0, promise = 0, map = 0;
for (var i = 0; i < 40000; i++) {
  var p = new P(); if (typeof p.then !== 'function') ctor++;
  var q = Object.create(proto); if (typeof q.then !== 'function') create++;
  var r = Promise.resolve(i); if (typeof r.then !== 'function') promise++;
  var m = new Map(); if (typeof m.get !== 'function') map++;
}
'RES ctor=' + ctor + ' create=' + create + ' promise=' + promise + ' map=' + map;
