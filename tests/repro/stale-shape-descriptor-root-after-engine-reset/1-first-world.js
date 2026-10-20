// RESOLVED on master by 85a57900 (initHeapState clears the shape blocks a re-initialized world abandons);
// this branch had found and fixed the same thing in resetEngineForTesting, dropped in favour of master's.
//
// Two scripts run one after the other in ONE process, each in a fresh engine
// (`resetEngineForTesting`), with a collection every 4096 bytes:
//
//     SUSPEND_RESET=1 JS_GC_STRESS=4096 JS_GC_POISON=1 JS_BASELINE_EXEC_TIMEOUT_MS=300000 SUSPEND_CASE_TIMEOUT_S=320 \
//     SUSPEND_PROBE=tests/repro/stale-shape-descriptor-root-after-engine-reset/1-first-world.js,tests/repro/stale-shape-descriptor-root-after-engine-reset/2-second-world.js \
//     dotnet run --no-build --project app/App.fsproj -- --suspend-conformance-test
//
// Expected (Node, each script alone): `1` and `0`.
// Before the fix the second script ended with `ReferenceError: Unresolved binding ... missingGlobalName=i`
// (in the whole conformance table: a segfault at `bind-push-assign-from-entries-across-collections`, which
// needed `symbol-keys-many-after-collection` earlier in the run; the 65536 failures recorded on master,
// `fifty-suspended-generators-under-stress` and `accessor-pair-defined-and-described-across-collections`
// after `many-accessors-on-one-object`, are the same thing: that gate is green with the fix).
//
// Cause. The collector treats the name-string field of EVERY descriptor slot of every shape block below
// `ShapeCount` as a root (Builtins.fs, createGcCollectBuiltin, the shape-table loop: `descSlotsPerShapeBlock`
// slots per block, not `PropCount`). `resetEngineForTesting` started the next world with shape ids from 0
// again but left the native shape table as it was, so a block whose new shape has fewer properties than
// the previous world's shape with the same index kept that world's name-string offsets in its unused
// slots. The collector followed them into the new world's heap. Whatever is at such an offset is read as
// an object header: a property slot holding a small integer n with n % 32 = 0 or 1 reads as a string or a
// dynamic-map header (low byte 0x01 / 0x09 pass `isValidForwardableHeader`), is "copied", and its first
// two words are overwritten with the forwarding marker (7, new offset). Here that slot was the global
// `i` (value 32) followed by `th`: `i` became the deleted-property sentinel 7 and `th` a reference to
// the bogus copy.
//
// Found with a temporary check in rewriteRoot32 that recorded the first root whose target is not an
// object: slot address 0x5400000B1524 = shape table (0x540000000000), block 709, a descriptor's name string.
// The world clone used for navigation (cloneRuntimeImage) already clears the blocks above the image.
var syms=[]; var o={}; for(var i=0;i<40;i++){ var s=Symbol('k'+i); syms.push(s); o[s]=i } log(1)
