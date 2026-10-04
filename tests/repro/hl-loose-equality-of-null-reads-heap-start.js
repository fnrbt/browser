// RESOLVED (compiler/CodeGen/LowCodeGen.fs, LowJsOp JsEq / JsNe: any non-zero tag and the zero word are immediates).
// HL tier only: `null == null` (and `false == false`, `q ??= v` with q null, `q != null`) answered
// wrongly whenever the first words of the heap looked like a NaN.
// Run: SUSPEND_TIER=hl JS_GC_STRESS=1024 JS_GC_POISON=1 SUSPEND_PROBE=<this file> dotnet run --no-build --project app/App.fsproj -- --suspend-conformance-test
// Expected (Node): "8:1:2"   before the fix: "null:1:1"
// Cause: the bit-equal fast path of the optimizing tier's loose (in)equality tested bit 0 only to
// tell an immediate from a heap reference, so null (2) and false (4) went on to the "is it a heap
// number, is it NaN" test: the tag byte was read at heap offset 2 / 4 (the reserved first word of
// the heap, zero = "number") and the double at offset 6 / 8, i.e. the first object of semispace 0.
// With that space evacuated and poisoned (0xFFFFFFF8 words) the double is a NaN and the comparison
// is "not equal". In the conformance run the poison is left behind by the gc-stress cases, so the
// result depended on how many collections had happened before the case
// (shadowed-intrinsics/for-in-and-destructuring-defaults-with-patched-object-keys: 'ab:567null:0').
// Same code on master 1aeedf9d (the file is untouched by the iterator work); it passed there by parity.
(function(){ var q=null; var r = (q == null) ? 8 : q; var t=(q===null)?1:2; var v=(q!=null)?1:2; log(r+':'+t+':'+v) })()
