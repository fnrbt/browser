// STATUS 2026-10-21: STILL FAILS ("undefined:5,0|1|3|4"), cause as below (not GC).
// A named (expando) property of an array is lost when `push` relocates the array.
// Run: SUSPEND_PROBE=<this file> dotnet run --no-build --project app/App.fsproj -- --suspend-conformance-test
// Node: "1:5,0|1|3|4|foo"   engine 2026-10-04: "undefined:5,0|1|3|4"
// Cause (js/Runtime/BuiltinRegistry.fs, method_arr_push and method_arr_push_ctx): the word
// at +4 of a small array is EITHER the expando companion object OR the reserved capacity
// as a Smi. The relocating branch writes the new capacity there
// (`store32i (newArr + 4L) (mkSmi newCap)`) without looking at what the old array had, so
// the companion reference is dropped. (The index-store growth path carries it over:
// "Preserve per-array companion pointer (+4 slot) on relocation" in Builtins.fs.)
// Not fixed here: carrying the companion over means the relocated array has no recorded
// capacity, and `push` then relocates on EVERY call that finds anything allocated behind
// the array (`a.push({})` in a loop becomes quadratic). The capacity needs a home that is
// not the companion word - a change to the array layout / growth code, which the GC work owns.
// Also lost the same way: the companion of an array that push promotes to the large layout
// (expandos of a large array live in its dynamic map, and nothing moves them there).
var a = ['x', 'y']; a.foo = 1; a[3] = 'z'; a.push('w');
log(a.foo + ':' + a.length);
log(Object.keys(a).join('|'));
