// NOT ROOT-CAUSED. HL tier only: the process dies (exit 139) with a collection every 4096 bytes and poisoning.
// Run: SUSPEND_TIER=hl JS_GC_STRESS=4096 JS_GC_POISON=1 JS_BASELINE_EXEC_TIMEOUT_MS=600000 SUSPEND_CASE_TIMEOUT_S=600 \
//      SUSPEND_PROBE=<this file> dotnet run --no-build --project app/App.fsproj -- --suspend-conformance-test
// Expected (Node; baseline tier under the same knobs): "ctor=0 create=0 promise=0 map=0"
// Observed 2026-10-21: exit 139, no PROBE line. Each of the four loops alone passes on HL; the same script
// passes in trap mode (JS_GC_POISON=2, tools/gc-trap.sh 4096) - so the memory read is not in the evacuated
// space: suspect an uninitialized read of freshly allocated memory (poison left from two collections ago)
// rather than a stale reference. It also crashes with this branch's change to the HL named-read lowering
// (baseline_named_get) reverted. Conformance case gc-stress/proto-method-read-on-fresh-objects-across-collections
// is HlSkip for this.
function P(){ this.a = 1; } P.prototype.then = function(){ return 1; }; var proto = { then: function(){ return 1; } }; var ctor = 0, create = 0, promise = 0, map = 0; for (var i = 0; i < 3000; i++) { var p = new P(); if (typeof p.then !== 'function') ctor++; var q = Object.create(proto); if (typeof q.then !== 'function') create++; var r = Promise.resolve(i); if (typeof r.then !== 'function') promise++; var m = new Map(); if (typeof m.get !== 'function') map++; } log('ctor=' + ctor + ' create=' + create + ' promise=' + promise + ' map=' + map)
