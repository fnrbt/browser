// STATUS 2026-10-21 (iterators-and-reactdev on master 1ace125b): PASSES at 65536 with poisoning, value identical to Node;
// the order-dependent segfault was the stale shape-table roots after an engine reset (master 85a57900).
// NOT ROOT-CAUSED. This script, as ONE case of the suspension conformance table (it was the
// case `array-index-own-property-reflection`, in category plain-baseline-gaps, right after
// `compound-computed-key-evaluated-once`), ended the GC stress gate with a segfault (exit 139):
//   JS_GC_STRESS=65536 JS_GC_POISON=1 JS_BASELINE_EXEC_TIMEOUT_MS=300000 SUSPEND_CASE_TIMEOUT_S=320 \
//   SUSPEND_RESET=1 dotnet run --no-build --project app/App.fsproj -- --suspend-conformance-test
// Observed 2026-10-04 (three runs, same place): the process dies while this case runs.
//   - It needs the earlier cases: with SUSPEND_FROM=190 (`catch-rethrow-then-outer-catch-returns`
//     first) it dies, with SUSPEND_FROM=192 it passes and the run completes - although
//     SUSPEND_RESET=1 gives every case a fresh world.
//   - Alone (SUSPEND_PROBE or SUSPEND_FILTER, same knobs) it passes, also with
//     JS_GC_STRESS = 32, 64, 96, 128, 160, 200, 256, 320, 384, 512, 1024, 4096 (up to 97 collections).
//   - Split into the two cases now in the table (`array-index-own-property-hasown-and-in`,
//     `array-index-own-property-descriptors`) nothing fails.
// So what is fatal is a collection at one particular point of this script that only that
// run's allocation history reaches; which point, and whether it is in the code this script
// exercises (obj_get_prop_flags / js_in / the descriptor builtin for arrays, the hole
// literal) or one of the frame-root faults described in
// proto-method-read-on-fresh-object-under-gc-stress.js, is not established.
// To reproduce: put the script back as one case at that position and run the command above.
// Node: "true:true:false:true:true,false:true,false:true:false:true:true:true,false:false:3,1:truetruetrue,2,3:truefalsefalse,true,true:false,true:false"
var a=[1,2,3]; log(a.hasOwnProperty(0)+':'+a.hasOwnProperty(2)+':'+a.hasOwnProperty(3)+':'+a.hasOwnProperty('1')+':'+a.hasOwnProperty('length')); var h=[,1]; log(h.hasOwnProperty(0)+':'+h.hasOwnProperty(1)); log((0 in h)+':'+(1 in h)+':'+(2 in h)+':'+('1' in h)+':'+('length' in h)+':'+('push' in h)); var d=[1,2,3]; delete d[1]; log((1 in d)+':'+d.hasOwnProperty(1)+':'+d.length); var g=Object.getOwnPropertyDescriptor(a,0); log(g.value+':'+g.writable+g.enumerable+g.configurable); log(Object.getOwnPropertyDescriptor(a,'1').value); var l=Object.getOwnPropertyDescriptor(a,'length'); log(l.value+':'+l.writable+l.enumerable+l.configurable); log(Object.getOwnPropertyDescriptor([,1],0)===undefined); a.foo=1; log(a.hasOwnProperty('foo')+':'+a.hasOwnProperty('bar')); log([1].propertyIsEnumerable(0)+':'+[1].propertyIsEnumerable(1))
