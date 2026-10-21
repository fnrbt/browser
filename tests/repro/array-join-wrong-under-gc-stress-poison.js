// STATUS 2026-10-21 (iterators-and-reactdev on master 1ace125b): PASSES at 4096 with poisoning (0), the nested variant too;
// conformance case gc-stress/array-join-of-integers-across-collections.
// Array.prototype.join / toString return corrupted text when a collection happens inside
// method_arr_join (BuiltinRegistry.fs). Suspected cause, not verified: it keeps element strings in a temporary array
// addressed by pre-collection offsets and follows forwarding headers, which poisoning erases.
// Integers only - no number formatting involved. Expected log: 0.
// Run: JS_GC_STRESS=4096 JS_GC_POISON=1 (observed 136); with the nested-array variant
// [1234567,[7654321,1111111],2222222,3333333].toString() it also fails at 65536 (observed 5).
var bad=0; for (var i=0;i<3000;i++){ var s=[1234567,7654321,1111111,2222222,3333333].join(); if(s!=="1234567,7654321,1111111,2222222,3333333") bad++; } log(bad)
