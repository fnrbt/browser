// HAND-OVER (allocation words / Arr.create / method_arr_push; not fixed here).
// The engine's real maximum array size is what one young semispace (JS_HEAP_SIZE_MB/2 =
// 512 MB by default, no old generation) can hold next to the array it is copied from.
// Past that, growth is not an error - it is a crash:
//   - push that has to relocate: SIGSEGV (exit 139). Below: `new Array(60000000)` (240 MB,
//     which alone works and reports its length) followed by ONE push, whose relocation asks
//     Arr.create for 120,000,000 slots (480 MB) while the 240 MB source is still live.
//     Plain `a.push(i)` from empty runs clean to 40,000,000 elements (measured) and by the
//     same arithmetic reaches the same relocation at 67,106,817 (capacity 67,106,816 ->
//     134,213,632 = 537 MB); that run was not taken to the end.
//   - `new Array(140000000)` (560 MB): the script stops silently after printing "[object]",
//     exit 0, no exception.
// `a.length = n` for such n now throws a RangeError (js/Runtime/Builtins.fs, obj_set_prop:
// more than a quarter of a semispace). The same check belongs in the allocation path:
// AllocBytes (compiler/CodeGen/LowCodeGen.fs, `LowBuiltin("AllocBytes")`) collects when
// the block does not fit and then allocates regardless - it should raise the RangeError
// (js_throw_range_error) when the block still does not fit after the collection.
// Run: JS_BASELINE_EXEC_TIMEOUT_MS=600000 dotnet app/bin/Debug/net10.0/App.dll --baseline-run tests/repro/array-growth-past-semispace.js
// Expected: "RES made 60000000 true", then "RES pushed 60000001" or "RES threw RangeError..."
// Observed 2026-10-04: Segmentation fault, exit 139 (stdout is lost with the process).
var a=new Array(60000000); console.log("RES made "+a.length+" "+(a[59999999]===undefined));
try { a.push(1); console.log("RES pushed "+a.length); } catch(e) { console.log("RES threw "+e); }
