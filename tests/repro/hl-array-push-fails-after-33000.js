// HL tier only (SUSPEND_TIER=hl): pushing onto one array in a loop threw
// "TypeError: Cannot read properties of undefined" at the 33,008th push, with no collection.
// Run: SUSPEND_TIER=hl SUSPEND_PROBE=<this file> dotnet run --no-build --project app/App.fsproj -- --suspend-conformance-test
// Expected "40000"; observed 2026-10-04 before the fix: "threw at 33008 len 33008 ...,33008".
// Cause: on this tier every `a.push(x)` allocates an argument array, so the receiver is
// relocated with doubled capacity, and at 32,768 elements that makes it a LARGE-layout array
// (JsLargeArrayHeader: the word at +4 is the 32-bit length). The named-read slow path
// (ic_slow_get, and obj_get_by_hash) read +4 of every array as the expando companion
// reference. A length that is a multiple of 8 and happens to be the heap offset of an
// object (33,008 after the runtime image grew) made `a.push` look up `push` on that
// unrelated object's shape and return garbage; `a.length` there read the 16-bit sentinel
// (65535). Fixed in js/Runtime/Builtins.fs (both paths test the large-layout sentinel).
var a = []; var i = 0;
try { for (i = 0; i < 40000; i++) a.push(1); }
catch (e) { log('threw at ' + i + ' len ' + a.length + ' typeof push ' + typeof a.push + ' ' + e.message) }
log(a.length);
