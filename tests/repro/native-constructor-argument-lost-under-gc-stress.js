// STATUS 2026-10-21 (iterators-and-reactdev on master 1ace125b): PASSES at 65536 and 4096 (RES regexp=0 promise=0 map=0);
// conformance case gc-stress/runtime-constructor-arguments-across-collections.
// HAND-OVER (baseline `new` of a runtime constructor under GC; not fixed here).
// `new C(arg)` where C is a constructor implemented in the runtime (RegExp, Promise, Map,
// Set, WeakMap, typed arrays) now and then runs the constructor with the argument missing
// when collections are frequent: the constructor sees `undefined` for its first parameter
// while `this` is intact. Found while stress-testing the Map / Set constructors: a probe
// inside the Map constructor recorded JsHeap.kind(init) = undefined on exactly the
// iterations where the resulting map was empty, and the map itself worked afterwards
// (`set` then stored entries), so the receiver is rooted and the argument is not.
// A constructor written in JS (`function F(x){ this.x=x }`, 20,000 x `new F({v:i})`) did
// not fail at 65536; it does at 4096.
//
// Run:  JS_GC_STRESS=65536 JS_GC_POISON=1 JS_BASELINE_EXEC_TIMEOUT_MS=600000 \
//       dotnet app/bin/Debug/net10.0/App.dll --baseline-run tests/repro/native-constructor-argument-lost-under-gc-stress.js
// Expected: RES regexp=0 promise=0 map=0
// Observed 2026-10-04: RES regexp=199 promise=199 map=198
//   As separate 30,000 / 20,000-iteration loops through the conformance probe
//   (SUSPEND_PROBE, same knobs): regexp=51 (source is not the pattern), promise=181
//   (executor never called), map=51..210 (empty map); `new Uint8Array([1,2,3])` in such a
//   loop ended the run without output.
var regexp = 0, promise = 0, map = 0, hit = 0;
var executor = function(resolve){ hit++; resolve(1); };
var o1 = { a: 1 }, o2 = { a: 2 };
var pairs = [[1, o1], [2, o2]];
var mapGet = Map.prototype.get;
for (var i = 0; i < 30000; i++) {
  var r = new RegExp('a' + (i & 3)); if (r.source !== 'a' + (i & 3)) regexp++;
  var before = hit; var p = new Promise(executor); if (hit !== before + 1) promise++;
  var m = new Map(pairs); if (mapGet.call(m, 2) !== o2) map++;
}
'RES regexp=' + regexp + ' promise=' + promise + ' map=' + map;
