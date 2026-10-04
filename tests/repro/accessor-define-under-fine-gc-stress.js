// RESOLVED (gc-stress-2): the getter and setter read out of the descriptor were parked in scratch
// root slots with 64-bit stores, which the raw-integer classification (compiler/CodeGen/LowCodeGen.fs,
// computeRawIntegerVRegs) did not count as a JS-value use - so they were in no stack map and went
// stale at the next allocation of the definition. Passes at 512, 4096 and 65536.
// HAND-OVER (GC rooting of hand-written builtins; not fixed here).
// Defining an accessor WITH a setter loses or corrupts the pair when a collection lands
// inside the definition. Passes at JS_GC_STRESS=65536 and 4096, fails at 512, and fails
// with no knob at all when the first real collection happens to land there
// (`for 4e6: o={}; Object.defineProperty(o,'v',{get(){..},set(x){..}}); o.v=i` threw
// "Cannot read properties of undefined" at i=2,033,321 = first exhaustion of the 512 MB
// semispace; the same loop with a getter only, or with a data property, runs 4e6 clean).
//
// Run:  JS_GC_STRESS=512 JS_GC_POISON=1 JS_BASELINE_EXEC_TIMEOUT_MS=600000 \
//       dotnet app/bin/Debug/net10.0/App.dll --baseline-run tests/repro/accessor-define-under-fine-gc-stress.js
// Expected: RES none done i=30000
// Observed 2026-10-04: RES threw at i=1 stage=3 ... desc get=object set=function read threw
//   (the property slot that held the getter now holds some other object).
// On the tree before the accessor-table change (every setter also written to the global
// overflow table) the same command fails earlier: i=0 stage=0, get=undefined set=undefined,
// at 512 AND at 4096 - so the fault predates that change and the table only hid part of it.
//
// Suspects, in the order the definition runs (js/Runtime/Builtins.fs):
//  - objDefineOwnPropertyByNameFlags: `value` (the getter), `setter`, `liveNameStr` are read
//    into locals before objSetNamedObjectPropEnsureCapacity (allocates) and are used after it
//    (objSetNamedObjectPropCommit value ..., obj_set_accessor_setter ... setter).
//  - createHiddenSlotSetBuiltin: `objHdr` / `hiddenRefSlot` (raw addresses of the object) are
//    taken before `obj_create 2L` (allocates the hidden storage) and written through after
//    it (`writeBarrier objHdr hiddenRefNow`, `hiddenRefSlot *<- ...`); `liveValue` likewise.
//    obj_set_accessor_setter now reads the slot back through its rooted copy of the object
//    and falls back to the overflow table when the write did not land, so a lost hidden
//    write no longer loses the setter - but the getter corruption above is not covered.
var N=30000; var i=0; var stage=0; var o; var info="none";
function mk(){ var o={}; Object.defineProperty(o,'v',{get(){return 5},set(x){this._v=x},configurable:true}); return o; }
function run(){
  for(i=0;i<N;i++){ stage=0; o=mk(); stage=2; o.v=i; stage=3; if(o._v!==i){ info="lost write at i="+i+" _v="+o._v; return; } if(o.v!==5){ info="bad read at i="+i; return; } }
}
try { run(); } catch(e) {
  info="threw at i="+i+" stage="+stage+" e="+e;
  try{ var d=Object.getOwnPropertyDescriptor(o,'v'); info+=" desc get="+typeof (d&&d.get)+" set="+typeof (d&&d.set); }catch(e2){ info+=" gopd threw" }
  try{ info+=" read="+o.v }catch(e3){ info+=" read threw" }
  try{ o.v=1; info+=" rewrite ok _v="+o._v }catch(e4){ info+=" rewrite threw" }
}
console.log("RES "+info+" done i="+i);
