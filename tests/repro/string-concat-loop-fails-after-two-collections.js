// STATUS 2026-10-21 (iterators-and-reactdev on master 1ace125b): PASSES on both tiers (150000);
// conformance case gc-stress/string-built-by-concatenation-across-collections.
// A loop that builds or re-creates a large string fails once the allocation volume has
// caused two minor collections. Both tiers; also on master c05da8a6 (checked on a build of
// that commit), so it is not from the iterator / function-metadata work.
// Run: SUSPEND_PROBE=<this file> dotnet run --no-build --project app/App.fsproj -- --suspend-conformance-test
//      (add SUSPEND_TIER=hl for the HL tier)
// Node: "150000"
// Engine 2026-10-04, baseline: "PROBE error: Uncaught JavaScript exception ... value=undefined",
//   "PROBE minor-gcs: 2", "[post-run] typeErrors=1 typeErrorAborts=1"; a try/catch in the
//   script does not see it. HL tier: "value=TypeError name=undefined message=undefined".
//   7,000 iterations (one collection) pass; 10,000 (two) fail.
// Other shapes of the same thing:
//   var a='x'; while(a.length<200000) a+=a; var s; for(var i=0;i<3000;i++){ s=a+'y' } log(s.length)   // 2 collections, fails
//   var s=''; for(var i=0;i<60000;i++){ s+='a' } log(s.length)                                       // fails after 26
// Consequence for the HL conformance run: `same-named-accessor-on-many-objects` does such a
// loop there (accessors are not invoked on that tier, so `s+=objs[i].v` concatenates), and
// every case that runs after it in the same process then fails with a bare Error.
var s = '';
for (var i = 0; i < 10000; i++) { s += '[object Object]' }
log(s.length);
