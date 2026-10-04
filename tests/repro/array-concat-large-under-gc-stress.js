// RESOLVED (gc-stress-2): arr_set relocated a small-layout array into twice its length; from 32,768
// elements that is a large-layout array, which it then filled through small-layout offsets. concat
// is back in the conformance case array-layout-boundary-65535.
// HAND-OVER (GC rooting of the concat builtin; not fixed here).
// concat of an array in the large layout (>= 65,535 elements) returns the right length but
// lost elements when collections are forced: the appended elements and the tail of the
// source read back as undefined. Without the knob the same script is correct, and so is a
// 1,000-element source under the knob. new Array / index writes / push / slice / for-of /
// fill / length assignment over the same boundary pass under the knob (conformance case
// real-site-regressions array-layout-boundary-65535, which leaves concat out for this reason;
// put `var c=a.concat(['x','y']); r.push(c.length+':'+c[n+2]+c[n+3]+c[n-1])` back into it
// when this passes).
// Run: JS_GC_STRESS=65536 JS_GC_POISON=1 SUSPEND_CASE_TIMEOUT_S=300 JS_BASELINE_EXEC_TIMEOUT_MS=300000 \
//      SUSPEND_PROBE=tests/repro/array-concat-large-under-gc-stress.js dotnet run --no-build --project app/App.fsproj -- --suspend-conformance-test
// Expected PROBE value (Node, and this engine without the knob): 1002:xyz,65538:xyz,65538:xyz
// See also tests/repro/array-push-concat-corruption.js.
globalThis.__log = []; function log(x) { __log.push(String(x)); }
function t(n){ var a=new Array(n); a[n-1]='z'; a[0]='a'; a.push('p'); a.push('q'); var c=a.concat(['x','y']); return c.length+':'+c[n+2]+c[n+3]+c[n-1]; }
log(t(998)); log(t(65534)); log(t(65534));
